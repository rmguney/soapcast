using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Soapcast;

public enum CheckState { Pass, Warn, Fail, Info }

public sealed record CheckResult(string Name, CheckState State, string Detail)
{
    public override string ToString() => $"{State.ToString().ToUpperInvariant(),-4}  {Name}: {Detail}";
}

/// <summary>Nothing here changes the phone's settings, the network or a TV.</summary>
public static class Doctor
{
    public static CheckResult Root(bool granted) => granted
        ? new("root", CheckState.Pass, "granted: during a cast the relay port is firewalled to that TV")
        : new("root", CheckState.Info, "not granted: no firewall rule, but during a cast the relay serves only that TV, with the session token");

    /// <summary>The relay must answer on the Wi-Fi address (TVs pull from it) and on nothing else.</summary>
    public static async Task<CheckResult> RelayBindingAsync(IPAddress lan, int port, HttpClient http, IPAddress elsewhere, CancellationToken ct)
    {
        Relay? mine = null;
        try
        {
            try { mine = new Relay(lan, port, http); mine.Start(); }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) { mine = null; }
            var onLan = await CanConnectAsync(new IPEndPoint(lan, port), TimeSpan.FromSeconds(3), ct);
            var onOther = await CanConnectAsync(new IPEndPoint(elsewhere, port), TimeSpan.FromSeconds(3), ct);
            var state = onLan && !onOther ? CheckState.Pass : CheckState.Fail;
            return new("relay", state, $"port {port} {(onLan ? "answers" : "does not answer")} on the Wi-Fi address, " +
                $"{(onOther ? "but also" : "not")} on {elsewhere}{(mine is null ? " (checked the running cast)" : "")}");
        }
        finally { if (mine is not null) await mine.DisposeAsync(); }
    }

    /// <summary>Checks each IP family as well as HTTP: the app's client tries IPv4 first because many networks hand
    /// out IPv6 addresses with no route.</summary>
    public static async Task<CheckResult> HostAsync(string name, Uri url, HttpClient http, CancellationToken ct)
    {
        var origin = new Uri(url.GetLeftPart(UriPartial.Authority) + "/");
        IPAddress[] addrs;
        try { addrs = await Dns.GetHostAddressesAsync(origin.Host, ct); }
        catch (SocketException e) { return new(name, CheckState.Fail, $"{origin.Host}: no DNS answer ({e.SocketErrorCode})"); }
        var families = new List<string>();
        foreach (var (family, label) in new[] { (AddressFamily.InterNetwork, "IPv4"), (AddressFamily.InterNetworkV6, "IPv6") })
        {
            var a = addrs.FirstOrDefault(x => x.AddressFamily == family);
            if (a is null) continue;
            var ok = await CanConnectAsync(new IPEndPoint(a, origin.Port), TimeSpan.FromSeconds(4), ct);
            families.Add($"{label} {(ok ? "ok" : "no route")}");
        }
        string answer;
        bool answered;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var resp = await http.GetAsync(origin, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            answered = true;
            answer = $"HTTP {(int)resp.StatusCode}";
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            answered = false;
            answer = e is OperationCanceledException ? "HTTP timed out" : $"HTTP failed: {e.Message}";
        }
        return new(name, answered ? CheckState.Pass : CheckState.Fail, $"{origin.Host}: {string.Join(", ", families)}; {answer}");
    }

    /// <summary>Served by the loopback file server the way local videos are; nothing is downloaded.</summary>
    public static async Task<CheckResult> PlayerAsync(IVlcEngine vlc, string tempDir, CancellationToken ct)
    {
        var path = Path.Combine(tempDir, "self-check.wav");
        try
        {
            await File.WriteAllBytesAsync(path, TestWav(), ct);
            await using var server = new LocalFileServer(File.OpenHandle(path), "self-check.wav", "audio/wav");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var (tracks, duration) = await vlc.ProbeAsync(server.Url, [], cts.Token);
            var audio = tracks.FirstOrDefault(t => t.Kind == "audio");
            return audio is null
                ? new("player", CheckState.Fail, $"libVLC opened the test file but found no audio track ({tracks.Count} tracks)")
                : new("player", CheckState.Pass, $"libVLC read the test file: {audio.Codec}, {duration?.TotalSeconds:0.0} s");
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return new("player", CheckState.Fail, $"{e.GetType().Name}: {e.Message}");
        }
        finally { try { File.Delete(path); } catch (IOException e) { Log.Caught("self-check cleanup", e); } }
    }

    public static byte[] TestWav()
    {
        const int rate = 8000, samples = rate;
        var wav = new byte[44 + samples * 2];
        var s = wav.AsSpan();
        "RIFF"u8.CopyTo(s);
        BinaryPrimitives.WriteInt32LittleEndian(s[4..], wav.Length - 8);
        "WAVEfmt "u8.CopyTo(s[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(s[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(s[22..], 1);
        BinaryPrimitives.WriteInt32LittleEndian(s[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(s[28..], rate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(s[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(s[34..], 16);
        "data"u8.CopyTo(s[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[40..], samples * 2);
        for (int i = 0; i < samples; i++)
            BinaryPrimitives.WriteInt16LittleEndian(s[(44 + i * 2)..], (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / rate)));
        return wav;
    }

    static async Task<bool> CanConnectAsync(IPEndPoint ep, TimeSpan timeout, CancellationToken ct)
    {
        using var s = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await s.ConnectAsync(ep, cts.Token); return true; }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }
}
