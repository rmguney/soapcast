using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;

namespace Soapcast;

/// <summary>A video handed over by another app: its URL plus what that app said about it (title, HTTP headers to send,
/// MIME type). Local files are served on loopback first (see <see cref="LocalFileServer"/>), so this is always a URL.</summary>
public sealed record MediaSource(Uri Url, string? Title = null, IReadOnlyDictionary<string, string>? Headers = null,
    string? MimeType = null, string? FileName = null)
{
    static readonly string[] PlaylistMimes = ["application/x-mpegurl", "application/vnd.apple.mpegurl", "audio/mpegurl", "application/dash+xml"];

    /// <summary>HLS or DASH: a playlist of segments, not one file.</summary>
    public bool IsPlaylist =>
        Url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
        Url.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase) ||
        (MimeType is { } m && PlaylistMimes.Contains(m.ToLowerInvariant()));

    public bool IsHttp => Url.Scheme is "http" or "https";

    /// <summary>The relay can only pass on a single HTTP file byte for byte; playlists and other protocols (RTSP, RTMP,
    /// UDP...) go through libVLC, which reads them and sends the TV one continuous stream.</summary>
    public bool NeedsRemux => IsPlaylist || !IsHttp;

    /// <summary>libVLC input options for the headers the sending app asked for.</summary>
    public IReadOnlyList<string> VlcOptions()
    {
        var o = new List<string>();
        if (Headers is null) return o;
        foreach (var (k, v) in Headers)
        {
            if (k.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) o.Add($":http-user-agent={v}");
            else if (k.Equals("Referer", StringComparison.OrdinalIgnoreCase)) o.Add($":http-referrer={v}");
        }
        return o;
    }

    public void ApplyHeaders(HttpRequestMessage req)
    {
        if (Headers is null) return;
        foreach (var (k, v) in Headers) req.Headers.TryAddWithoutValidation(k, v);
    }
}

/// <summary>What the source's server says about the file. <see cref="MovieHash"/> is the 64-bit hash subtitle
/// databases match files with.</summary>
public sealed record StreamFacts(string? FileName, long? FileSize, string? MovieHash, string? ContentType)
{
    public static readonly StreamFacts None = new(null, null, null, null);

    public bool IsWebPage => ContentType is { } t && (t.StartsWith("text/html") || t.StartsWith("application/xhtml"));
}

/// <summary>Reads file name, size, type and movie hash with two small range requests (the first and last 64 KiB),
/// the way any player would touch the file. Works for any HTTP server that supports byte ranges.</summary>
public static class StreamProbe
{
    const int Chunk = 64 * 1024;

    public static async Task<StreamFacts> GetFactsAsync(HttpClient http, MediaSource s, CancellationToken ct = default)
    {
        var name = s.FileName ?? NameFromUrl(s.Url);
        if (!s.IsHttp || s.IsPlaylist) return new StreamFacts(name, null, null, s.MimeType);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var (head, size, type, disposition) = await ReadRange(http, s, 0, Chunk - 1, cts.Token);
            name = s.FileName ?? disposition ?? name;
            type = s.MimeType ?? type;
            if (name is not null && !Path.HasExtension(name) && ExtensionFor(type) is { } ext) name += ext;
            string? hash = null;
            if (size is >= Chunk * 2 && head.Length == Chunk)
            {
                var (tail, _, _, _) = await ReadRange(http, s, size.Value - Chunk, size.Value - 1, cts.Token);
                if (tail.Length == Chunk) hash = MovieHash(size.Value, head, tail);
            }
            return new StreamFacts(name, size, hash, type);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            Log.W($"stream facts: {e.Message}");
            return new StreamFacts(name, null, null, s.MimeType);
        }
    }

    static async Task<(byte[] Data, long? Size, string? Type, string? FileName)> ReadRange(HttpClient http, MediaSource s, long from, long to, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, s.Url);
        s.ApplyHeaders(req);
        req.Headers.Range = new RangeHeaderValue(from, to);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var h = resp.Content.Headers;
        long? size = resp.StatusCode == HttpStatusCode.PartialContent ? h.ContentRange?.Length : h.ContentLength;
        var file = h.ContentDisposition?.FileNameStar ?? h.ContentDisposition?.FileName?.Trim('"');
        var type = h.ContentType?.MediaType?.ToLowerInvariant();
        if (resp.StatusCode != HttpStatusCode.PartialContent && from > 0) return ([], size, type, file);
        // A server without range support sends the whole file: read only what was asked for.
        await using var body = await resp.Content.ReadAsStreamAsync(ct);
        var want = (int)(to - from + 1);
        var buf = new byte[want];
        int n = 0;
        while (n < want)
        {
            var r = await body.ReadAsync(buf.AsMemory(n), ct);
            if (r == 0) break;
            n += r;
        }
        return (n == want ? buf : buf[..n], size, type, file);
    }

    /// <summary>File size plus the 64-bit little-endian word sums of the first and last 64 KiB, as 16 hex digits.</summary>
    public static string MovieHash(long size, ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail)
    {
        ulong sum = (ulong)size;
        for (int i = 0; i + 8 <= head.Length; i += 8) sum += BinaryPrimitives.ReadUInt64LittleEndian(head[i..]);
        for (int i = 0; i + 8 <= tail.Length; i += 8) sum += BinaryPrimitives.ReadUInt64LittleEndian(tail[i..]);
        return sum.ToString("x16");
    }

    /// <summary>The last path segment, when it looks like a file name rather than an id or index.</summary>
    public static string? NameFromUrl(Uri u)
    {
        var last = Uri.UnescapeDataString(u.Segments.LastOrDefault()?.Trim('/') ?? "");
        return last.Count(char.IsLetter) >= 2 ? last : null;
    }

    static string? ExtensionFor(string? type) => type switch
    {
        "video/mp4" => ".mp4",
        "video/webm" => ".webm",
        "video/x-matroska" => ".mkv",
        "video/mp2t" => ".ts",
        "video/quicktime" => ".mov",
        "video/x-msvideo" => ".avi",
        _ => null,
    };
}
