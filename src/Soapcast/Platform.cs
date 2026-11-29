using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Android.Content;
using Android.Net.Wifi;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using Media = LibVLCSharp.Shared.Media;

namespace Soapcast.App;

internal static class AppState
{
    public static readonly HttpClient Http = new(new SocketsHttpHandler { ConnectCallback = ConnectIpv4First })
    {
        Timeout = Timeout.InfiniteTimeSpan, // the relay streams for hours; per-call timeouts use tokens
        DefaultRequestHeaders = { { "User-Agent", "soapcast" } },
    };

    // Many home networks hand out IPv6 addresses without a working IPv6 route; a plain connect can then stall on the
    // AAAA address.
    static async ValueTask<Stream> ConnectIpv4First(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        var addrs = IPAddress.TryParse(host, out var lit) ? [lit] : await Dns.GetHostAddressesAsync(host, ct);
        Exception? last = null;
        foreach (var a in addrs.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
        {
            var s = new Socket(a.AddressFamily, SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            using var one = CancellationTokenSource.CreateLinkedTokenSource(ct);
            one.CancelAfter(TimeSpan.FromSeconds(6));
            try
            {
                await s.ConnectAsync(new IPEndPoint(a, ctx.DnsEndPoint.Port), one.Token);
                return new NetworkStream(s, ownsSocket: true);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                s.Dispose();
                last = e;
            }
        }
        throw new HttpRequestException($"couldn't connect to {host}:{ctx.DnsEndPoint.Port}", last);
    }

    static LibVLC? vlc;
    // First use must be on the main thread: from a pool thread the loader can't find the APK's libc++_shared.so and
    // libVLC fails to start.
    public static LibVLC Vlc
    {
        get
        {
            if (vlc is not null) return vlc;
            Core.Initialize();
            vlc = new LibVLC("--no-stats", "--network-caching=3000", "--http-reconnect");
            return vlc;
        }
    }

    public static VlcEngine? Engine;
    public static CastSession? Session;
    public static Playback Play = new();
    public static readonly RootShell Root = new();
    // For the result the sending app reads back after local playback.
    public static TimeSpan LocalPosition;
    public static TimeSpan? LocalDuration;
}

internal sealed class VlcEngine : IVlcEngine
{
    MediaPlayer? sout;
    Media? probe;

    public async Task<(IReadOnlyList<SourceTrack> Tracks, TimeSpan? Duration)> ProbeAsync(Uri source, IReadOnlyList<string> options, CancellationToken ct)
    {
        // Disposing a Media right after Parse crashes libVLC 3 (its parser thread still holds it): keep the last one.
        probe?.Dispose();
        var media = probe = new Media(AppState.Vlc, source, [.. options]);
        var status = await media.Parse(MediaParseOptions.ParseNetwork, 30000, ct);
        Soapcast.Log.I($"probe: {status}");
        var tracks = media.Tracks.Select(t => new SourceTrack(
            t.TrackType switch { TrackType.Video => "video", TrackType.Audio => "audio", _ => "text" },
            Codec(t.Codec),
            t.TrackType == TrackType.Audio ? (int)t.Data.Audio.Channels : 0)).Where(t => t.Kind != "text").ToList();
        return (tracks, media.Duration > 0 ? TimeSpan.FromMilliseconds(media.Duration) : null);
    }

    static string Codec(uint fourcc)
    {
        var s = new string([(char)(fourcc & 0xff), (char)((fourcc >> 8) & 0xff), (char)((fourcc >> 16) & 0xff), (char)(fourcc >> 24)]);
        s = s.Trim().ToLowerInvariant();
        return s switch { "vp90" => "vp9", "vp80" => "vp8", _ => s };
    }

    public void StartStreamOut(Uri source, IReadOnlyList<string> options, string soutChain, TimeSpan startAt)
    {
        StopStreamOut();
        Soapcast.Log.I($"sout from {startAt:hh\\:mm\\:ss}: {soutChain}");
        var media = new Media(AppState.Vlc, source,
            [.. options, ":sout=" + soutChain, ":sout-keep", ":no-sout-spu", ":no-video-title-show", $":start-time={startAt.TotalSeconds:0.###}"]);
        Failed = false;
        sout = new MediaPlayer(media);
        sout.EncounteredError += (_, _) => { Failed = true; Soapcast.Log.E("libVLC stream-out error"); };
        sout.EndReached += (_, _) => Soapcast.Log.I("libVLC stream-out reached the end");
        media.Dispose();
        sout.Play();
    }

    public bool Failed { get; private set; }

    void StopStreamOut() => _ = StopStreamOutAsync();

    public async Task StopStreamOutAsync()
    {
        var p = sout;
        sout = null;
        if (p is null) return;
        // Stop can block while libVLC tears down the HTTP output.
        var stop = Task.Run(() => { p.Stop(); p.Dispose(); });
        await Task.WhenAny(stop, Task.Delay(5000));
    }
}

internal sealed class RootShell : IRootShell
{
    bool? available;

    public async Task<bool> AvailableAsync() => available ??= await Exec("id -u") is (0, var o) && o.Trim() == "0";

    public async Task<bool> RunAsync(string script)
    {
        if (!await AvailableAsync()) return false;
        var (code, output) = await Exec(script);
        if (code != 0) Soapcast.Log.W($"root script exit {code}: {output.Trim()}");
        return code == 0;
    }

    public async Task<(int Code, string Output)> Exec(string script)
    {
        // The timeout covers the reads too: a su that never answers must not hang the caller.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo("su", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
            p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync(cts.Token);
            var stderr = p.StandardError.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return (p.ExitCode, await stdout + await stderr);
        }
        catch (OperationCanceledException)
        {
            try { p?.Kill(); } catch (InvalidOperationException) { }
            return (-1, "su didn't answer in 20 s");
        }
        catch (Exception e)
        {
            return (-1, e.Message);
        }
        finally { p?.Dispose(); }
    }
}

internal static class Net
{
    public static IPAddress? WifiAddress()
    {
        var nics = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderBy(n => n.Name.StartsWith("wlan") ? 0 : 1);
        foreach (var n in nics)
            foreach (var a in n.GetIPProperties().UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                    return a.Address;
        return null;
    }

    public static WifiManager.MulticastLock? Multicast(Context ctx)
    {
        var wifi = (WifiManager?)ctx.GetSystemService(Context.WifiService);
        var l = wifi?.CreateMulticastLock("soapcast-discovery");
        l?.SetReferenceCounted(false);
        return l;
    }
}
