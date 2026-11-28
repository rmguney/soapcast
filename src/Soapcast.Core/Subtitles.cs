using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Soapcast;

/// <summary>One subtitle file. <see cref="Lang"/> is ISO 639-2/T ("deu", "eng") or "und" when unknown;
/// <see cref="Source"/> is the subtitle source's name, or the sending app's for subtitles it handed over.</summary>
public sealed record SubtitleOption(string Source, string Url, string Lang, int Rank, string? Name = null)
{
    public string Label => Name ?? $"{Source} #{Rank}";
}

public sealed class SubtitleFinder(HttpClient http, IReadOnlyList<SubtitleSource> sources)
{
    /// <summary>Queries every source in parallel and returns every language, each in source order and then each
    /// source's own ranking (they sort file-name and hash matches first).</summary>
    public async Task<List<SubtitleOption>> FindAsync(TitleId title, StreamFacts? facts, int perSourcePerLang = 8,
        CancellationToken ct = default)
    {
        var extra = new List<string>();
        if (facts?.MovieHash is { } h) extra.Add("videoHash=" + Uri.EscapeDataString(h));
        if (facts?.FileSize is { } sz) extra.Add("videoSize=" + sz);
        if (facts?.FileName is { } fn) extra.Add("filename=" + Uri.EscapeDataString(fn));
        var suffix = extra.Count > 0 ? "/" + string.Join("&", extra) : "";

        var tasks = sources.Select(async src =>
        {
            var url = $"{src.Url.TrimEnd('/')}/subtitles/{title.Type}/{title.Id}{suffix}.json";
            var list = new List<SubtitleOption>();
            try
            {
                using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
                if (!doc.RootElement.TryGetProperty("subtitles", out var subs)) return list;
                var counts = new Dictionary<string, int>();
                foreach (var s in subs.EnumerateArray())
                {
                    var lang = Languages.Normalize(s.TryGetProperty("lang", out var l) ? l.GetString() : null) ?? "und";
                    var u = s.TryGetProperty("url", out var uu) ? uu.GetString() : null;
                    if (string.IsNullOrEmpty(u)) continue;
                    counts[lang] = counts.GetValueOrDefault(lang) + 1;
                    if (counts[lang] > perSourcePerLang) continue;
                    list.Add(new SubtitleOption(src.Name, u, lang, counts[lang]));
                }
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException)
            {
                Log.W($"{src.Name}: {e.Message}");
            }
            return list;
        }).ToList();
        var results = await Task.WhenAll(tasks);
        return results.SelectMany((r, si) => r.Select(o => (o, si)))
            .OrderBy(x => x.o.Lang, StringComparer.Ordinal).ThenBy(x => x.si).ThenBy(x => x.o.Rank)
            .Select(x => x.o).ToList();
    }
}

public sealed record Cue(TimeSpan Start, TimeSpan End, string Text);

/// <summary>Parsed subtitle cues, written back out as WebVTT (Google Cast) or SRT (DLNA, Kodi, the local player), optionally shifted.</summary>
public sealed partial class SubtitleText(List<Cue> cues)
{
    public IReadOnlyList<Cue> Cues => cues;

    static SubtitleText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>UTF-8 (with or without BOM) or UTF-16 when marked; otherwise the legacy code page older subtitle
    /// files in that language use.</summary>
    public static string Decode(byte[] b, string lang)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(b); }
        catch (DecoderFallbackException) { }
        return Encoding.GetEncoding(Languages.LegacyCodePage(lang)).GetString(b);
    }

    [GeneratedRegex(@"^\s*((?:\d+:)?\d{1,2}:\d{2}[,.]\d{1,3})\s*-->\s*((?:\d+:)?\d{1,2}:\d{2}[,.]\d{1,3})")]
    private static partial Regex TimingLine();
    [GeneratedRegex(@"\{\\[^}]*\}")]
    private static partial Regex AssTags();
    [GeneratedRegex(@"</?font[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex FontTags();

    public static SubtitleText Parse(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return text.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase) || text.Contains("\nDialogue:")
            ? new SubtitleText(ParseAss(text))
            : new SubtitleText(ParseSrtOrVtt(text));
    }

    static List<Cue> ParseSrtOrVtt(string text)
    {
        var cues = new List<Cue>();
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var m = TimingLine().Match(lines[i]);
            if (!m.Success) continue;
            var body = new StringBuilder();
            int j = i + 1;
            for (; j < lines.Length && lines[j].Trim().Length > 0; j++)
            {
                if (TimingLine().IsMatch(lines[j])) break;
                if (body.Length > 0) body.Append('\n');
                body.Append(FontTags().Replace(lines[j].TrimEnd(), ""));
            }
            if (body.Length > 0) cues.Add(new Cue(Time(m.Groups[1].Value), Time(m.Groups[2].Value), body.ToString()));
            i = j - 1;
        }
        return cues;
    }

    static List<Cue> ParseAss(string text)
    {
        var cues = new List<Cue>();
        foreach (var raw in text.Split('\n'))
        {
            if (!raw.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
            var f = raw["Dialogue:".Length..].Split(',', 10);
            if (f.Length < 10) continue;
            var body = AssTags().Replace(f[9], "").Replace("\\N", "\n").Replace("\\n", "\n").Replace("\\h", " ").Trim();
            if (body.Length == 0) continue;
            cues.Add(new Cue(Time(f[1].Trim()), Time(f[2].Trim()), body));
        }
        return cues.OrderBy(c => c.Start).ToList();
    }

    /// <summary>Accepts h:mm:ss,fff / hh:mm:ss.fff / mm:ss.fff / h:mm:ss.cc (ASS centiseconds).</summary>
    internal static TimeSpan Time(string s)
    {
        s = s.Replace(',', '.');
        var dot = s.LastIndexOf('.');
        var frac = dot >= 0 ? s[(dot + 1)..] : "0";
        var hms = (dot >= 0 ? s[..dot] : s).Split(':');
        int h = 0, m, sec;
        if (hms.Length == 3) { h = int.Parse(hms[0]); m = int.Parse(hms[1]); sec = int.Parse(hms[2]); }
        else { m = int.Parse(hms[0]); sec = int.Parse(hms[1]); }
        var ms = int.Parse(frac.PadRight(3, '0')[..3]);
        return new TimeSpan(0, h, m, sec, ms);
    }

    /// <summary>Cues shifted back by <paramref name="offset"/> (for a stream restarted at that position); cues that end
    /// before zero are dropped.</summary>
    IEnumerable<Cue> Shifted(TimeSpan offset) => cues
        .Select(c => c with { Start = c.Start - offset, End = c.End - offset })
        .Where(c => c.End > TimeSpan.Zero)
        .Select(c => c.Start < TimeSpan.Zero ? c with { Start = TimeSpan.Zero } : c);

    public string ToVtt(TimeSpan offset = default)
    {
        var sb = new StringBuilder("WEBVTT\n\n");
        foreach (var c in Shifted(offset))
            sb.Append(Fmt(c.Start, '.')).Append(" --> ").Append(Fmt(c.End, '.')).Append('\n').Append(c.Text).Append("\n\n");
        return sb.ToString();
    }

    public string ToSrt(TimeSpan offset = default)
    {
        var sb = new StringBuilder();
        int n = 1;
        foreach (var c in Shifted(offset))
            sb.Append(n++).Append('\n').Append(Fmt(c.Start, ',')).Append(" --> ").Append(Fmt(c.End, ',')).Append('\n').Append(c.Text).Append("\n\n");
        return sb.ToString();
    }

    static string Fmt(TimeSpan t, char sep) =>
        $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}{sep}{t.Milliseconds:000}";
}
