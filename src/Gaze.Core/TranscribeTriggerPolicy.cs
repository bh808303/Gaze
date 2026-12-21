namespace Gaze.Core;

public enum TranscribeTrigger { MiddleMouse = 0, PrintScreen = 1 }
public readonly record struct TranscribeRoute(bool Consume, int Message = 0);

// Pure physical-pair ownership. Cancellation discards capture, not its owned release.
public sealed class TranscribeTriggerPolicy
{
    private readonly TranscribeTrigger trigger;
    // Windows auto-repeats a held key at least every second or so. A later key-down means the
    // release was never delivered (UAC, lock screen), so it is a new press rather than a repeat.
    private const long StaleHoldMilliseconds = 2000;
    private long? lastDown;
    private bool active = true, held, owned, canceled, escapeOwned;
    public TranscribeTriggerPolicy(TranscribeTrigger trigger = TranscribeTrigger.MiddleMouse, bool printScreenHeld = false)
    {
        if (!Enum.IsDefined(trigger)) throw new ArgumentOutOfRangeException(nameof(trigger));
        this.trigger = trigger; held = printScreenHeld;
    }
    public bool NeedsRelease => owned || escapeOwned;
    public TranscribeRoute Mouse(int message)
    {
        if (!active) return default;
        if (trigger == TranscribeTrigger.MiddleMouse)
            return message is 0x207 or 0x208 ? new(true, message) : message == 0x200 ? new(false, message) : default;
        return message == 0x200 && owned && !canceled ? new(false, message) : default;
    }
    public TranscribeRoute Key(int key, bool down, bool modified = false, long time = 0)
    {
        if (key == 27)
        {
            if (escapeOwned) { if (!down) escapeOwned = false; return new(true); }
            if (active && down && owned && !canceled) { escapeOwned = true; Cancel(); return new(true, -1); }
            return default;
        }
        if (key != 44 || trigger != TranscribeTrigger.PrintScreen) return default;
        if (down)
        {
            bool repeat = held && (lastDown is not { } last || time - last <= StaleHoldMilliseconds);
            lastDown = time;
            if (repeat) return new(owned);
            bool abandoned = owned && !canceled;
            held = true; owned = false;
            if (!active) return default;
            if (modified) return new(false, abandoned ? -1 : 0);
            owned = true; canceled = false; return new(true, 0x207);
        }
        held = false; lastDown = null;
        if (!owned) return default;
        owned = false;
        return new(true, active && !canceled ? 0x208 : 0);
    }
    public void Cancel() => canceled = true;
    public void Stop() { active = false; Cancel(); }
}
