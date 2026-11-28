using System.Net.WebSockets;
using System.Text;

namespace Soapcast.Remote;

/// <summary>A text WebSocket to a TV. TVs serve their remote APIs with self-signed certificates, so certificate checks
/// are off for this one connection only (never for the app's shared HTTP client).</summary>
internal sealed class WsChannel : IAsyncDisposable
{
    readonly ClientWebSocket ws = new();
    readonly SemaphoreSlim sendLock = new(1, 1);

    public static async Task<WsChannel> ConnectAsync(Uri uri, CancellationToken ct)
    {
        var c = new WsChannel();
        if (uri.Scheme == "wss") c.ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(8));
        try { await c.ws.ConnectAsync(uri, t.Token); }
        catch { c.ws.Dispose(); throw; }
        return c;
    }

    public bool IsOpen => ws.State == WebSocketState.Open;

    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        await sendLock.WaitAsync(ct);
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct); }
        finally { sendLock.Release(); }
    }

    /// <summary>The next whole text message, or null once the socket closed.</summary>
    public async Task<string?> ReceiveAsync(CancellationToken ct = default)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, t.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        ws.Dispose();
    }
}
