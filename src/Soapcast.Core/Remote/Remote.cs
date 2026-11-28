namespace Soapcast.Remote;

public enum RemoteKey
{
    Up, Down, Left, Right, Ok, Back, Home, Menu,
    PlayPause, VolumeUp, VolumeDown, Mute, Power, Delete, Enter,
}

/// <summary>Where pairing keys and tokens are kept (app-private storage on the phone).</summary>
public interface ISecretStore
{
    string? Get(string key);
    void Set(string key, string? value);
}

/// <summary>A connection to one TV's remote-control interface. What else it can do shows in the interfaces it adds
/// (pointer, touch, live screen, code pairing); the remote screen picks its richest mode from those.</summary>
public interface IRemote : IAsyncDisposable
{
    string Name { get; }

    /// <summary>Connects, pairing on first use. May wait for the user to accept a prompt on the TV.</summary>
    Task ConnectAsync(CancellationToken ct = default);
    Task KeyAsync(RemoteKey key, CancellationToken ct = default);
    /// <summary>Types text into the focused field (or sends it key by key where whole strings aren't supported).</summary>
    Task TextAsync(string text, CancellationToken ct = default);
}

public interface IPointerRemote : IRemote
{
    Task MoveAsync(int dx, int dy, CancellationToken ct = default);
    Task ClickAsync(CancellationToken ct = default);
    Task ScrollAsync(int dx, int dy, CancellationToken ct = default);
}

public interface ITouchRemote : IRemote
{
    /// <summary>The TV screen size the touch coordinates refer to.</summary>
    (int Width, int Height) ScreenSize { get; }
    Task TapAsync(int x, int y, CancellationToken ct = default);
    Task SwipeAsync(int x1, int y1, int x2, int y2, TimeSpan duration, CancellationToken ct = default);
}

public interface IScreenRemote : ITouchRemote
{
    /// <summary>A raw H.264 (Annex B) stream of the TV screen at <paramref name="width"/> x <paramref name="height"/>.
    /// It ends when the connection closes or <paramref name="ct"/> is cancelled.</summary>
    Task<Stream> OpenScreenAsync(int width, int height, CancellationToken ct = default);

    /// <summary>Ends the capture on the TV (it can outlive a closed stream while the picture doesn't change).</summary>
    Task StopScreenAsync(CancellationToken ct = default);
}

/// <summary>A remote that pairs by a code the TV shows, which the user types on the phone.</summary>
public interface ICodePairing
{
    bool IsPaired { get; }
    Task StartPairingAsync(CancellationToken ct = default);
    Task FinishPairingAsync(string code, CancellationToken ct = default);
}

/// <summary>Android key codes (KeyEvent), which ADB's input command and the Android TV remote protocol share.</summary>
public static class AndroidKeys
{
    public static int Code(RemoteKey k) => k switch
    {
        RemoteKey.Up => 19, RemoteKey.Down => 20, RemoteKey.Left => 21, RemoteKey.Right => 22, RemoteKey.Ok => 23,
        RemoteKey.Back => 4, RemoteKey.Home => 3, RemoteKey.Menu => 82, RemoteKey.PlayPause => 85,
        RemoteKey.VolumeUp => 24, RemoteKey.VolumeDown => 25, RemoteKey.Mute => 164, RemoteKey.Power => 26,
        RemoteKey.Delete => 67, _ => 66,
    };
}

/// <summary>Key text input for remotes without a text API: letters, digits and space as single key presses.</summary>
public static class TypeByKeys
{
    public static async Task SendAsync(string text, Func<char, Task<bool>> sendChar)
    {
        foreach (var c in text)
            if (!await sendChar(c)) Log.W($"remote: can't type '{c}' on this TV");
    }
}
