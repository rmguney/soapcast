using System.Text.RegularExpressions;
using Android.Content;
using Android.Provider;
using Microsoft.Win32.SafeHandles;
using AUri = Android.Net.Uri;

namespace Soapcast.App;

internal sealed record Handoff(MediaSource Source, TimeSpan StartAt, List<SubtitleOption> Subtitles, IAsyncDisposable? Owned);

/// <summary>Turns "open with" / "share" intents into a <see cref="MediaSource"/>. Understands the extras common
/// Android video players accept: <c>title</c>, <c>position</c>/<c>startfrom</c> (ms), <c>headers</c> (name, value
/// pairs), <c>subs</c> + <c>subs.name</c>, and <c>subtitles_location</c>.</summary>
internal static partial class Intake
{
    [GeneratedRegex(@"(https?|rtsps?|rtmps?|mms)://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex LinkRx();

    public static bool CanHandle(Intent? i) => i?.Data is not null || i?.Action == Intent.ActionSend;

    public static Handoff Read(Context ctx, Intent intent)
    {
        var uri = intent.Data;
        if (intent.Action == Intent.ActionSend)
        {
            uri = intent.GetParcelableExtra(Intent.ExtraStream) as AUri;
            if (uri is null && LinkRx().Match(intent.GetStringExtra(Intent.ExtraText) ?? "") is { Success: true } m)
                uri = AUri.Parse(m.Value);
        }
        if (uri is null) throw new InvalidOperationException("no link or file in what was shared");
        return FromUri(ctx, uri, intent);
    }

    public static Handoff FromLink(Context ctx, string text)
    {
        var m = LinkRx().Match(text.Trim());
        if (!m.Success) throw new InvalidOperationException("that isn't a link");
        return FromUri(ctx, AUri.Parse(m.Value)!, null);
    }

    static Handoff FromUri(Context ctx, AUri uri, Intent? intent)
    {
        var title = intent?.GetStringExtra("title");
        var mime = intent?.Type;
        var headers = Headers(intent?.GetStringArrayExtra("headers"));
        var start = TimeSpan.FromMilliseconds(Math.Max(Millis(intent, "position"), Millis(intent, "startfrom")));
        var subs = ProvidedSubtitles(intent);

        if (uri.Scheme is "content" or "file")
        {
            var (server, name, type) = OpenLocal(ctx, uri, mime);
            return new Handoff(new MediaSource(server.Url, title ?? Path.GetFileNameWithoutExtension(name), null, type, name), start, subs, server);
        }
        return new Handoff(new MediaSource(new Uri(uri.ToString()!), title, headers, mime), start, subs, null);
    }

    /// <summary>Opens the file once and keeps the descriptor for the session: a shared document's read grant can end
    /// when the sending app's screen closes.</summary>
    static (LocalFileServer Server, string Name, string Type) OpenLocal(Context ctx, AUri uri, string? mime)
    {
        string name;
        SafeFileHandle handle;
        long? length = null;
        if (uri.Scheme == "file")
        {
            var path = uri.Path ?? throw new InvalidOperationException("no file path");
            name = Path.GetFileName(path);
            handle = File.OpenHandle(path);
        }
        else
        {
            var cr = ctx.ContentResolver!;
            name = DisplayName(cr, uri) ?? "video";
            mime ??= cr.GetType(uri);
            var pfd = cr.OpenFileDescriptor(uri, "r") ?? throw new InvalidOperationException("the file couldn't be opened");
            if (pfd.StatSize >= 0) length = pfd.StatSize;
            handle = new SafeFileHandle(pfd.DetachFd(), ownsHandle: true);
            pfd.Close();
        }
        try { length ??= RandomAccess.GetLength(handle); }
        catch (Exception) { handle.Dispose(); throw new InvalidOperationException("this file can't be read from any position (a pipe or stream): save it to the phone first"); }
        var type = mime is { } t && t.Contains('/') && !t.EndsWith("/*") ? t : MediaPlan.ContentTypeFor(name);
        return (new LocalFileServer(handle, name, type, length), name, type);
    }

    static string? DisplayName(ContentResolver cr, AUri uri)
    {
        try
        {
            using var c = cr.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            if (c is not null && c.MoveToFirst() && !c.IsNull(0)) return c.GetString(0);
        }
        catch (Exception e) { Soapcast.Log.W($"file name: {e.Message}"); }
        return uri.LastPathSegment;
    }

    static long Millis(Intent? i, string key) => i?.Extras?.Get(key) is Java.Lang.Number n ? n.LongValue() : 0;

    static Dictionary<string, string>? Headers(string[]? pairs)
    {
        if (pairs is null || pairs.Length < 2) return null;
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i + 1 < pairs.Length; i += 2) d[pairs[i]] = pairs[i + 1];
        return d;
    }

    static List<SubtitleOption> ProvidedSubtitles(Intent? i)
    {
        var list = new List<SubtitleOption>();
        if (i is null) return list;
        var uris = i.GetParcelableArrayExtra("subs")?.OfType<AUri>().ToArray() ?? [];
        var names = i.GetStringArrayExtra("subs.name") ?? [];
        for (int k = 0; k < uris.Length; k++)
        {
            var name = k < names.Length ? names[k] : uris[k].LastPathSegment;
            list.Add(new SubtitleOption("sending app", uris[k].ToString()!, GuessLang(name), k + 1, name));
        }
        if (i.GetStringExtra("subtitles_location") is { Length: > 0 } loc)
        {
            var url = loc.Contains("://") ? loc : "file://" + loc;
            list.Add(new SubtitleOption("sending app", url, GuessLang(Path.GetFileName(loc)), list.Count + 1, Path.GetFileName(loc)));
        }
        return list;
    }

    /// <summary>"Movie.en.srt" or "en" → "eng"; anything else is "und".</summary>
    static string GuessLang(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "und";
        var parts = Path.GetFileNameWithoutExtension(name).Split(['.', '_', '-', ' ']);
        foreach (var p in parts.Reverse())
            if (p.Length is 2 or 3 && Soapcast.Languages.Normalize(p) is { } c && Soapcast.Languages.ToBcp47(c) != c) return c;
        return "und";
    }

    public static Task<byte[]> ReadLocalAsync(Context ctx, Uri uri, CancellationToken ct) => Task.Run(() =>
    {
        if (uri.Scheme == "file") return File.ReadAllBytes(uri.LocalPath);
        using var s = ctx.ContentResolver!.OpenInputStream(AUri.Parse(uri.ToString())!) ?? throw new IOException("can't open the subtitle");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }, ct);
}
