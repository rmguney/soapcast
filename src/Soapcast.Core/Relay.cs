using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Soapcast;

/// <summary>The one port a TV talks to. Serves the video (proxied from the source, or from libVLC's loopback output,
/// with byte ranges) and the chosen subtitle (WebVTT and SRT). Every path carries a random per-session token, and the
/// app firewalls the port to the chosen TV when it has root.</summary>
public sealed class Relay : IAsyncDisposable
{
    readonly TcpListener listener;
    readonly HttpClient http;
    readonly CancellationTokenSource cts = new();
    Task? loop;

    public IPAddress Address { get; }
    public int Port { get; }
    public string Token { get; private set; } = NewToken();

    /// <summary>Where /v is proxied from. Null = 404.</summary>
    public Uri? Upstream { get; set; }
    /// <summary>Headers the sending app asked for, sent with every upstream request.</summary>
    public IReadOnlyDictionary<string, string>? UpstreamHeaders { get; set; }
    /// <summary>Content-Type to send for /v (sources don't always send a useful one).</summary>
    public string ContentType { get; set; } = "video/mp4";
    /// <summary>True while /v is a live libVLC remux (no byte ranges, no seeking).</summary>
    public bool Live { get; set; }
    public string? Vtt { get; set; }
    public string? Srt { get; set; }

    public Relay(IPAddress address, int port, HttpClient http)
    {
        Address = address;
        Port = port;
        this.http = http;
        listener = new TcpListener(address, port);
    }

    public Uri VideoUrl => new($"http://{Address}:{Port}/{Token}/v");
    public Uri VttUrl => new($"http://{Address}:{Port}/{Token}/s.vtt");
    public Uri SrtUrl => new($"http://{Address}:{Port}/{Token}/s.srt");

    /// <summary>New token for a new session, so a TV from an earlier session can't keep pulling.</summary>
    public void Rotate() => Token = NewToken();

    static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();

    public void Start()
    {
        listener.Start();
        loop = Task.Run(AcceptLoop);
        Log.I($"relay listening on {Address}:{Port}");
    }

    async Task AcceptLoop()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { Log.W($"relay accept: {e.Message}"); continue; }
            _ = Task.Run(() => Handle(c));
        }
    }

    async Task Handle(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true;
        var ns = client.GetStream();
        try
        {
            var head = await HttpWire.ReadAsync(ns, cts.Token);
            if (head is null) return;
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            Log.I($"relay {remote} {head.Method} {head.Path.Replace(Token, "…")} {head.Headers.GetValueOrDefault("range")}");

            if (head.Method == "OPTIONS") { await HttpWire.WriteAsync(ns, 204, "No Content", null, 0); return; }
            if (head.Method is not ("GET" or "HEAD") || !head.Path.StartsWith($"/{Token}/")) { await HttpWire.NotFound(ns); return; }
            switch (head.Path[(Token.Length + 2)..])
            {
                case "v": await Proxy(ns, head); break;
                case "s.vtt": await Text(ns, head.Method, Vtt, "text/vtt; charset=utf-8"); break;
                case "s.srt": await Text(ns, head.Method, Srt, "application/x-subrip; charset=utf-8"); break;
                default: await HttpWire.NotFound(ns); break;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or HttpRequestException) { }
        catch (Exception e) { Log.W($"relay: {e.GetType().Name}: {e.Message}"); }
    }

    async Task Text(NetworkStream ns, string method, string? text, string type)
    {
        if (text is null) { await HttpWire.NotFound(ns); return; }
        var body = Encoding.UTF8.GetBytes(text);
        await HttpWire.WriteAsync(ns, 200, "OK", type, body.Length);
        if (method == "GET") await ns.WriteAsync(body, cts.Token);
    }

    async Task Proxy(NetworkStream ns, HttpHead head)
    {
        if (Upstream is null) { await HttpWire.NotFound(ns); return; }
        var range = Live ? null : head.Headers.GetValueOrDefault("range");
        using var req = new HttpRequestMessage(head.Method == "HEAD" ? HttpMethod.Head : HttpMethod.Get, Upstream);
        if (!Live && UpstreamHeaders is not null)
            foreach (var (k, v) in UpstreamHeaders) req.Headers.TryAddWithoutValidation(k, v);
        if (range is not null) req.Headers.TryAddWithoutValidation("Range", range);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var extra = new StringBuilder();
        // DLNA renderers ask for these; other receivers ignore them.
        extra.Append("transferMode.dlna.org: Streaming\r\n");
        extra.Append(Live
            ? "contentFeatures.dlna.org: DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n"
            : "contentFeatures.dlna.org: DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n");
        // The CaptionInfo extension: renderers that support it fetch the subtitle from this header.
        if (Srt is not null) extra.Append($"CaptionInfo.sec: {SrtUrl}\r\n");
        if (resp.Content.Headers.ContentRange is { } cr) extra.Append($"Content-Range: {cr}\r\n");
        if (resp.Headers.AcceptRanges.Count > 0 || resp.StatusCode == HttpStatusCode.PartialContent) extra.Append("Accept-Ranges: bytes\r\n");
        await HttpWire.WriteAsync(ns, (int)resp.StatusCode, resp.ReasonPhrase ?? "OK", ContentType, resp.Content.Headers.ContentLength, extra.ToString());
        if (head.Method == "HEAD") return;
        await using var body = await resp.Content.ReadAsStreamAsync(cts.Token);
        await body.CopyToAsync(ns, 1 << 16, cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        listener.Stop();
        if (loop is not null) { try { await loop; } catch { } }
        cts.Dispose();
    }
}
