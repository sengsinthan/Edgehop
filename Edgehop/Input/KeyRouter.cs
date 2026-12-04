namespace Edgehop.Input;

public enum KeyTarget : byte
{
    None = 0,

    /// <summary>Let the key through to this computer.</summary>
    Local,

    /// <summary>Suppress locally and forward to the client.</summary>
    Remote,

    /// <summary>Suppress and drop: the client already released it when control left.</summary>
    Swallow,
}

/// <summary>
/// Decides where each key event goes. A key-up (and auto-repeat) always follows its key-down,
/// even if control switched while the key was held, so neither computer ends up with a stuck key.
/// Used only on the hook thread; allocation-free.
/// </summary>
public sealed class KeyRouter
{
    private readonly KeyTarget[] _held = new KeyTarget[256];

    /// <summary>Volume mute, down and up, next and previous track, stop, play/pause (VK 0xAD–0xB3).</summary>
    public static bool IsMediaKey(uint vk) => vk is >= NativeMethods.VK_VOLUME_MUTE and <= NativeMethods.VK_MEDIA_PLAY_PAUSE;

    public KeyTarget Down(uint vk, bool remote)
    {
        if (vk > 255)
            return remote ? KeyTarget.Remote : KeyTarget.Local;

        ref var target = ref _held[vk];
        if (target == KeyTarget.None)
            target = remote ? KeyTarget.Remote : KeyTarget.Local;
        return target; // auto-repeat keeps the original destination
    }

    public KeyTarget Up(uint vk, bool remote)
    {
        if (vk > 255)
            return remote ? KeyTarget.Remote : KeyTarget.Local;

        ref var target = ref _held[vk];
        var result = target == KeyTarget.None ? (remote ? KeyTarget.Remote : KeyTarget.Local) : target;
        target = KeyTarget.None;
        return result;
    }

    /// <summary>
    /// Control returned to this computer and the client released everything, so keys still held
    /// for the client must not reach this computer or the client when they come up.
    /// </summary>
    public void OnLeave()
    {
        for (var i = 0; i < _held.Length; i++)
        {
            if (_held[i] == KeyTarget.Remote)
                _held[i] = KeyTarget.Swallow;
        }
    }

    public void Reset() => Array.Clear(_held);
}
