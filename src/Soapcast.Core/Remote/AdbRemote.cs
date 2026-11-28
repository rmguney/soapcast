using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Soapcast.Remote;

/// <summary>Full control of an Android-based TV or box with network debugging turned on: the live screen (the system's
/// own <c>screenrecord</c> streaming raw H.264), taps, swipes, keys and text (the system's <c>input</c> command).
/// ADB grants complete control of the TV, so the phone's key stays in app-private storage.</summary>
public sealed partial class AdbRemote(string name, string address, ISecretStore store, int port = 5555) : IScreenRemote
{
    AdbClient? adb;
    AdbStream? shell;
    readonly SemaphoreSlim shellLock = new(1, 1);

    public string Name => name;
    public (int Width, int Height) ScreenSize { get; private set; } = (1920, 1080);

    [GeneratedRegex(@"(\d+)x(\d+)")]
    private static partial Regex SizeRx();

    RSA Key()
    {
        var rsa = RSA.Create();
        if (store.Get("adb:key") is { } saved)
        {
            rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(saved), out _);
            return rsa;
        }
        rsa.KeySize = 2048;
        store.Set("adb:key", Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()));
        return rsa;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        using var key = Key();
        adb = await AdbClient.ConnectAsync(address, port, key, TimeSpan.FromSeconds(60), ct);
        Log.I($"{name}: ADB {adb.Banner}");
        // "Override size" (when set) is what apps and input coordinates use; otherwise the physical size.
        var sizes = SizeRx().Matches(await adb.ExecAsync("wm size", ct));
        if (sizes.Count > 0)
        {
            var m = sizes[^1];
            ScreenSize = (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        }
        shell = await adb.OpenAsync("shell:", ct);
        _ = Task.Run(() => shell.CopyToAsync(Stream.Null));
        await StopScreenAsync(ct);
    }

    async Task Run(string command, CancellationToken ct)
    {
        var s = shell ?? throw new InvalidOperationException($"not connected to {name}");
        await shellLock.WaitAsync(ct);
        try { await s.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), ct); }
        finally { shellLock.Release(); }
    }

    public Task KeyAsync(RemoteKey key, CancellationToken ct = default) => Run($"input keyevent {AndroidKeys.Code(key)}", ct);

    /// <summary><c>input text</c> takes one shell word with spaces as %s; anything outside printable ASCII is
    /// dropped, since the command can't type it.</summary>
    public Task TextAsync(string text, CancellationToken ct = default) => Run("input text " + ShellText(text), ct);

    internal static string ShellText(string text)
    {
        var sb = new StringBuilder("'");
        foreach (var c in text)
        {
            if (c == ' ') sb.Append("%s");
            else if (c == '\'') sb.Append("'\\''");
            else if (c is >= '!' and <= '~') sb.Append(c);
        }
        return sb.Append('\'').ToString();
    }

    public Task TapAsync(int x, int y, CancellationToken ct = default) => Run($"input tap {x} {y}", ct);

    public Task SwipeAsync(int x1, int y1, int x2, int y2, TimeSpan duration, CancellationToken ct = default) =>
        Run($"input swipe {x1} {y1} {x2} {y2} {(int)duration.TotalMilliseconds}", ct);

    // An unusual bit rate marks our own capture, so stopping it can't touch anything else recording on the TV.
    const string Marker = "4000017";

    /// <summary>Restarts screenrecord when it reaches its time limit (older versions cap a recording at three
    /// minutes; each run starts with fresh SPS/PPS, so the decoder carries on). A screenrecord that fails (a screen
    /// that is off, a closed stream it writes to) ends the loop.</summary>
    public async Task<Stream> OpenScreenAsync(int width, int height, CancellationToken ct = default)
    {
        if (adb is null) throw new InvalidOperationException($"not connected to {name}");
        // At most 60 runs (three hours), a second apart, so even a screenrecord that keeps exiting cleanly
        // (a screen that is off, say) can't spin on the TV.
        var cmd = $"n=0; while [ $n -lt 60 ] && screenrecord --output-format=h264 --size {width}x{height} --bit-rate {Marker} -; do n=$((n+1)); sleep 1; done";
        return await adb.OpenAsync("exec:" + cmd, ct);
    }

    /// <summary>The bracket keeps pkill from matching its own command line.</summary>
    public Task StopScreenAsync(CancellationToken ct = default) => Run($"pkill -f '[b]it-rate {Marker}'", ct);

    public async ValueTask DisposeAsync()
    {
        if (shell is not null)
        {
            try { await StopScreenAsync(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
            await shell.DisposeAsync();
        }
        if (adb is not null) await adb.DisposeAsync();
        shell = null;
        adb = null;
    }
}
