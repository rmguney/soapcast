using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Soapcast;

/// <summary>Serves one local file (a phone file or a document another app shared) on loopback, with byte ranges, so
/// the rest of the pipeline (probe, relay, libVLC) treats it like any HTTP video. Reads are positional, so the
/// parallel range requests TVs make don't share a file position. The handle stays open for the whole session, because
/// a shared document's read grant can end when the sending app's screen closes.</summary>
public sealed class LocalFileServer : IAsyncDisposable
{
    readonly SafeFileHandle file;
    readonly long length;
    readonly string contentType;
    readonly TcpListener listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource cts = new();
    readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
    readonly string fileName;
    Task? loop;

    public LocalFileServer(SafeFileHandle file, string fileName, string contentType, long? length = null)
    {
        this.file = file;
        this.fileName = fileName;
        this.contentType = contentType;
        this.length = length ?? RandomAccess.GetLength(file);
        listener.Start();
        loop = Task.Run(AcceptLoop);
    }

    public Uri Url => new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/{token}/{Uri.EscapeDataString(fileName)}");

    async Task AcceptLoop()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (Exception e) { Log.W($"local file accept: {e.Message}"); continue; }
            _ = Task.Run(() => Handle(c));
        }
    }

    async Task Handle(TcpClient client)
    {
        using var _ = client;
        var ns = client.GetStream();
        try
        {
            var head = await HttpWire.ReadAsync(ns, cts.Token);
            if (head is null) return;
            if (head.Method is not ("GET" or "HEAD") || !head.Path.StartsWith($"/{token}/")) { await HttpWire.NotFound(ns); return; }
            var range = HttpWire.ParseRange(head.Headers.GetValueOrDefault("range"), length);
            var (from, to) = range ?? (0, length - 1);
            var count = Math.Max(0, to - from + 1);
            var extra = "Accept-Ranges: bytes\r\n" + (range is null ? "" : $"Content-Range: bytes {from}-{to}/{length}\r\n");
            await HttpWire.WriteAsync(ns, range is null ? 200 : 206, range is null ? "OK" : "Partial Content", contentType, count, extra);
            if (head.Method == "HEAD") return;
            var buf = new byte[1 << 16];
            for (long pos = from; pos <= to;)
            {
                var n = await RandomAccess.ReadAsync(file, buf.AsMemory(0, (int)Math.Min(buf.Length, to - pos + 1)), pos, cts.Token);
                if (n == 0) break;
                await ns.WriteAsync(buf.AsMemory(0, n), cts.Token);
                pos += n;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException) { }
        catch (Exception e) { Log.W($"local file: {e.GetType().Name}: {e.Message}"); }
    }

    public async ValueTask DisposeAsync()
    {
        cts.Cancel();
        listener.Stop();
        if (loop is not null) { try { await loop; } catch { } }
        file.Dispose();
        cts.Dispose();
    }
}
