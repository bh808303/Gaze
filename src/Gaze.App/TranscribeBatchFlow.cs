using Gaze.Core;
namespace Gaze.App;

// UI-thread coordinator; native clipboard and window lifetime are injected boundaries.
// runSave executes disk/ZIP work and must report back on the UI thread. The host runs it in the
// background, because the UI thread also services the global input hooks. The default is inline.
internal sealed class TranscribeBatchFlow(TranscribeSession session, Action<IReadOnlyList<TranscribeCapture>> publish,
    Action<IReadOnlyList<TranscribeCapture>> zip, Action<bool> close, OutputStore? output = null,
    Action<Action, Action<Exception?>>? runSave = null, Func<string, bool>? confirmDiscard = null, Action? changed = null)
{
    private bool publishing, confirming;
    private bool persistenceFailed;
    private bool retryArchive;
    internal TranscribeSession Session => session;
    internal string Status { get; private set; } = "Clipboard unchanged";
    internal bool NeedsRetry { get; private set; }
    internal bool Closed { get; private set; }
    // Close arrived during a save; it takes effect when that save finishes.
    internal bool ClosePending { get; private set; }
    internal bool Busy => publishing || confirming;
    internal int Generation { get; private set; }
    // Built once with the saved archive and reused for the clipboard, including its retries.
    internal byte[]? PreparedArchive { get; private set; }
    internal bool CanZip => !Closed && !Busy && session.Count > 0;
    internal bool Accept(byte[] bytes, string title, int generation)
    {
        if (Closed || Busy || persistenceFailed || generation != Generation) return false;
        if (!session.AddCapture(bytes, title))
        {
            Status = session.LastCaptureRejection is TranscribeCaptureRejection.CountLimit or TranscribeCaptureRejection.ByteLimit
                ? $"Batch limit: {session.Limits.MaxCount} images / {(session.Limits.MaxPngBytes == 29_000_000 ? "29 MB" : "256 MiB")}. Use Next Batch or ZIP before capturing more."
                : "Capture rejected: no usable image. Try capturing again.";
            return false;
        }
        retryArchive = false; Retry(); return true;
    }
    internal void Undo() { if (Closed || Busy || persistenceFailed) return; Generation++; session.Undo(); retryArchive = false; Retry(); }
    internal void NextBatch() { if (Closed || Busy || persistenceFailed) return; Generation++; session.NextBatch(); retryArchive = false; Retry(); }
    internal void Retry() => Publish(retryArchive);
    internal void Zip() { if (CanZip) Publish(true); }
    private void Publish(bool archive)
    {
        if (Closed || Busy) return;
        retryArchive = archive;
        if (!archive) PreparedArchive = null;
        publishing = true;
        IReadOnlyList<TranscribeCapture> captures = session.Captures.ToArray();
        if (output == null || !output.NeedsSave(captures, archive)) { Finish(captures, archive, null); return; }
        Status = "Saving to Output…";
        var bytes = PreparedArchive;
        void Save()
        {
            output.SaveCaptures(captures);
            if (archive) output.SaveZip(captures, bytes ??= TranscribeArchive.Create(captures));
        }
        void Saved(Exception? error) { if (archive) PreparedArchive = bytes; Finish(captures, archive, error); }
        if (runSave != null) { runSave(Save, Saved); return; }
        Exception? failure = null;
        try { Save(); } catch (Exception error) { failure = error; }
        Saved(failure);
    }
    private void Finish(IReadOnlyList<TranscribeCapture> captures, bool archive, Exception? saveError)
    {
        bool success = false;
        persistenceFailed = saveError != null;
        try
        {
            if (saveError != null) Fail("Output save failed; Retry before capturing, Undo or Next Batch. ", saveError);
            else
            {
                if (archive) zip(captures); else publish(captures);
                NeedsRetry = false;
                Status = session.Count == 0 ? "Batch empty; owned clipboard offering cleared" : "Clipboard current";
                success = true;
            }
        }
        catch (Exception error) { Fail("Clipboard error; retry current batch. ", error); }
        finally { publishing = false; }
        if (archive && success) { CloseNow(true); return; }
        if (ClosePending) ResolveClose();
        if (!Closed) changed?.Invoke();
    }
    private void Fail(string message, Exception error) { NeedsRetry = true; Status = message + error.Message; }
    internal void Close()
    {
        if (Closed || confirming) return;
        ClosePending = true;
        if (publishing) return;
        // Finish resolves the pending close, now or when a background save reports back.
        if (persistenceFailed) Retry(); else ResolveClose();
    }
    private void ResolveClose()
    {
        ClosePending = false;
        if (persistenceFailed)
        {
            // An unreachable Output folder must not trap the session: only explicit consent discards.
            confirming = true;
            try { if (confirmDiscard?.Invoke(Status) != true) return; }
            finally { confirming = false; }
            if (Closed) return;
        }
        CloseNow(false);
    }
    private void CloseNow(bool exported)
    {
        ClosePending = false; PreparedArchive = null; Closed = true; Generation++; close(exported);
    }
}
