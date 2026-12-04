using static Edgehop.Input.NativeMethods;

namespace Edgehop.Input;

/// <summary>Toggle keys whose state follows control to a client (protocol v4, <c>Enter</c>).</summary>
[Flags]
public enum LockKeys : byte
{
    None = 0,
    CapsLock = 1,
    NumLock = 2,
    All = CapsLock | NumLock,
}

/// <summary>
/// The server's idea of the lock-key state the user wants: seeded from Windows, then flipped on every
/// press it sees, whether the key stays here or goes to a client (the client was synced on <c>Enter</c>,
/// so both stay equal). Hook thread only; allocation-free, so the hook callback can call
/// <see cref="OnKey"/>.
/// </summary>
public sealed class LockKeyTracker
{
    private LockKeys _held; // keys that are down: repeats don't toggle

    public LockKeys State { get; private set; }

    public void Seed(LockKeys state)
    {
        State = state;
        _held = LockKeys.None;
    }

    /// <summary>A key event that isn't injected. Toggles on the press, not on repeats or the release.</summary>
    public void OnKey(uint vk, bool down)
    {
        var key = ToLockKey(vk);
        if (key == LockKeys.None)
            return;

        if (!down)
        {
            _held &= ~key;
            return;
        }

        if ((_held & key) != 0)
            return; // auto-repeat

        _held |= key;
        State ^= key;
    }

    /// <summary>Sets the given keys to <paramref name="actual"/> (keys that aren't synced follow this computer).</summary>
    public void Adopt(LockKeys actual, LockKeys keys) => State = (State & ~keys) | (actual & keys);

    public static LockKeys ToLockKey(uint vk) => vk switch
    {
        VK_CAPITAL => LockKeys.CapsLock,
        VK_NUMLOCK => LockKeys.NumLock,
        _ => LockKeys.None,
    };

    /// <summary>
    /// The keys to tap so a computer whose state is <paramref name="current"/> ends up with
    /// <paramref name="wanted"/>, for the keys in <paramref name="synced"/> only.
    /// </summary>
    public static LockKeys TapsNeeded(LockKeys current, LockKeys wanted, LockKeys synced) => (current ^ wanted) & synced & LockKeys.All;

    /// <summary>This computer's lock-key state. <c>GetKeyState</c>'s toggle bit, on the calling thread.</summary>
    public static LockKeys ReadCurrent() =>
        (IsKeyToggled(VK_CAPITAL) ? LockKeys.CapsLock : LockKeys.None) | (IsKeyToggled(VK_NUMLOCK) ? LockKeys.NumLock : LockKeys.None);
}
