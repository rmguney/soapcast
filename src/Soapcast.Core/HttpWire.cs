using System.Net.Sockets;
using System.Text;

namespace Soapcast;

internal sealed record HttpHead(string Method, string Path, Dictionary<string, string> Headers);

/// <summary>The few bits of HTTP/1.1 the relay and the local file server need (one request per connection).</summary>
internal static class HttpWire
{
    public static async Task<HttpHead?> ReadAsync(NetworkStream ns, CancellationToken ct)
    {
        var buf = new byte[8192];
        int n = 0;
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(15));
        while (n < buf.Length)
        {
            var r = await ns.ReadAsync(buf.AsMemory(n), t.Token);
            if (r == 0) return null;
            n += r;
            var s = Encoding.ASCII.GetString(buf, 0, n);
            var end = s.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0) continue;
            var lines = s[..end].Split("\r\n");
            var req = lines[0].Split(' ');
            if (req.Length < 2) return null;
            var headers = lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0].Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First()[1].Trim());
            return new HttpHead(req[0], req[1].Split('?')[0], headers);
        }
        return null;
    }

    /// <summary>Writes a response head. Every response carries the CORS headers Google Cast receivers require.</summary>
    public static async Task WriteAsync(NetworkStream ns, int code, string reason, string? type, long? length, string? extra = null)
    {
        var sb = new StringBuilder($"HTTP/1.1 {code} {reason}\r\n");
        if (type is not null) sb.Append($"Content-Type: {type}\r\n");
        if (length is not null) sb.Append($"Content-Length: {length}\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: Range, Content-Type\r\n");
        sb.Append("Access-Control-Expose-Headers: Content-Length, Content-Range, Accept-Ranges, contentFeatures.dlna.org, CaptionInfo.sec\r\n");
        sb.Append("Cache-Control: no-store\r\nConnection: close\r\n");
        if (extra is not null) sb.Append(extra);
        sb.Append("\r\n");
        await ns.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    public static Task NotFound(NetworkStream ns) => WriteAsync(ns, 404, "Not Found", "text/plain", 0);

    /// <summary>A single "bytes=a-b", "bytes=a-" or "bytes=-n" range against a known length; null when absent or
    /// unsatisfiable.</summary>
    public static (long From, long To)? ParseRange(string? header, long length)
    {
        if (header is null || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || length <= 0) return null;
        var spec = header[6..].Split(',')[0].Trim().Split('-');
        if (spec.Length != 2) return null;
        long from, to;
        if (spec[0].Length == 0)
        {
            if (!long.TryParse(spec[1], out var suffix) || suffix <= 0) return null;
            from = Math.Max(0, length - suffix);
            to = length - 1;
        }
        else
        {
            if (!long.TryParse(spec[0], out from)) return null;
            to = spec[1].Length == 0 || !long.TryParse(spec[1], out var t) ? length - 1 : Math.Min(t, length - 1);
        }
        return from <= to && from < length ? (from, to) : null;
    }
}
