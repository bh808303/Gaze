using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace Gaze.Core;

public static class OutputFiles
{
    public static bool Includes(OutputCategory category, string path) =>
        (category == OutputCategory.Screenshots ? new[] { ".png", ".zip" } : new[] { ".mp4" })
        .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static void Clean(string root, OutputCategory category, Func<string, bool> confirm, Action<string> recycle)
    {
        var directory = OutputStore.Folder(root, category);
        // Do not traverse a redirected category directory or recycle redirected files.
        if (!Directory.Exists(directory)) return;
        using var identity = PinDirectory(directory);
        var files = Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(p => Includes(category, p) && !IsLink(p)).ToArray();
        if (files.Length == 0 || !confirm($"Move {files.Length} {category} files to the Recycle Bin?\n\n{directory}\n\nOnly matching top-level files will be recycled.")) return;
        foreach (var file in files)
        {
            identity.Verify();
            if (File.Exists(file) && !IsLink(file)) recycle(file);
        }
    }

    // Junctions and symlinks have the name-surrogate bit in their reparse tag. Other tags,
    // such as those on every OneDrive file and folder, do not redirect to another location.
    public static bool IsLinkTag(uint attributes, uint tag) =>
        (attributes & (uint)FileAttributes.ReparsePoint) != 0 && (tag & 0x20000000) != 0;

    private static bool IsLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return false;
        using var handle = Open(path, ReadAttributes);
        return handle.IsInvalid || IsLink(handle);
    }
    private static bool IsLink(SafeFileHandle handle)
    {
        if (GetFileInformationByHandleEx(handle, 9, out AttributeTagInfo info, 8)) return IsLinkTag(info.Attributes, info.ReparseTag);
        // File systems without tag queries: any reparse point counts as a link.
        return !GetFileInformationByHandle(handle, out var basic) || (basic.Attributes & (uint)FileAttributes.ReparsePoint) != 0;
    }

    private const uint ReadAttributes = 0x80, ListDirectory = 0x1;
    // OPEN_REPARSE_POINT inspects the object itself. Delete sharing is withheld.
    private static SafeFileHandle Open(string path, uint access) =>
        CreateFileW(path, access, 0x1 | 0x2, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);

    // Hold the category directory through the modal confirmation and the last recycle callback.
    // Share modes only bind handles with data access, so it is opened with FILE_LIST_DIRECTORY;
    // that blocks renaming or deleting it. Parents, which may themselves be links chosen by the
    // user and may not be listable, are compared by identity before each file instead.
    private static DirectoryHandles PinDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows())
            throw new IOException("Safe output cleanup requires Windows directory handles.");
        var handles = new DirectoryHandles();
        try
        {
            for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
            {
                bool category = handles.Items.Count == 0;
                var handle = Open(current.FullName, category ? ReadAttributes | ListDirectory : ReadAttributes);
                handles.Items.Add(handle);
                handles.Paths.Add(current.FullName);
                if (handle.IsInvalid) throw new IOException("Output directory identity could not be secured; cleanup refused.");
                if (category && IsLink(handle)) throw new IOException("Output category is a linked directory; cleanup refused.");
            }
            handles.Verify();
            return handles;
        }
        catch { handles.Dispose(); throw; }
    }

    private sealed class DirectoryHandles : IDisposable
    {
        internal readonly List<SafeFileHandle> Items = [];
        internal readonly List<string> Paths = [];
        internal void Verify()
        {
            for (var i = 0; i < Items.Count; i++)
            {
                using var current = Open(Paths[i], ReadAttributes);
                if (current.IsInvalid || !SameObject(Items[i], current))
                    throw new IOException("Output directory changed; cleanup refused.");
            }
        }
        public void Dispose() { for (var i = Items.Count - 1; i >= 0; i--) Items[i].Dispose(); }
    }

    private static bool SameObject(SafeFileHandle original, SafeFileHandle current)
    {
        if (GetFileInformationByHandleEx(original, 18, out FileIdInfo a, 24)
            && GetFileInformationByHandleEx(current, 18, out FileIdInfo b, 24)) return a.Equals(b);
        return SameBasicIdentity(original, current);
    }
    // FAT, exFAT and some network file systems do not support 128-bit file IDs.
    private static bool SameBasicIdentity(SafeFileHandle original, SafeFileHandle current) =>
        GetFileInformationByHandle(original, out var a) && GetFileInformationByHandle(current, out var b)
        && a.Volume == b.Volume && a.IndexHigh == b.IndexHigh && a.IndexLow == b.IndexLow;

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTagInfo { public uint Attributes; public uint ReparseTag; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { public ulong Volume; public ulong Low; public ulong High; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct BasicInfo
    {
        public uint Attributes; public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out BasicInfo information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,
        int informationClass, out AttributeTagInfo information, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle,
        int informationClass, out FileIdInfo information, uint size);
}
