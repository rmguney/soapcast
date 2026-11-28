using System.Text.RegularExpressions;

namespace Soapcast;

/// <summary>Title, year and episode guessed from a file name such as <c>My.Holiday.Film.2019.1080p.mp4</c> or
/// <c>Show.Name.S02E03.720p.mkv</c>.</summary>
public sealed partial record NameGuess(string Title, int? Year, int? Season, int? Episode)
{
    public bool IsEpisode => Season is not null && Episode is not null;

    [GeneratedRegex(@"\.(mkv|mp4|m4v|avi|webm|mov|ts|wmv|flv|mpg|mpeg)$", RegexOptions.IgnoreCase)]
    private static partial Regex Extension();
    [GeneratedRegex(@"\bS(\d{1,2})[ ._-]?E(\d{1,3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex SxxEyy();
    [GeneratedRegex(@"\b(\d{1,2})x(\d{2,3})\b")]
    private static partial Regex NxNN();
    [GeneratedRegex(@"(?<![0-9])(19[2-9]\d|20[0-4]\d)(?![0-9])")]
    private static partial Regex YearRx();
    [GeneratedRegex(@"\b(2160p|1080p|1080i|720p|576p|480p|4k|uhd|hdr\d*|x264|x265|h\.?264|h\.?265|hevc|avc|10bit|aac\d?(\.\d)?|ac3|dts|ddp?\d?(\.\d)?|atmos|extended|unrated|imax)\b", RegexOptions.IgnoreCase)]
    private static partial Regex QualityToken();
    [GeneratedRegex(@"\[[^\]]*\]|\{[^}]*\}")]
    private static partial Regex Bracketed();
    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();

    public static NameGuess Parse(string name)
    {
        var s = Extension().Replace(name.Trim(), "");
        s = Bracketed().Replace(s, " ");
        s = s.Replace('.', ' ').Replace('_', ' ');
        int cut = s.Length;
        int? season = null, episode = null, year = null;

        var ep = SxxEyy().Match(s);
        if (!ep.Success) ep = NxNN().Match(s);
        if (ep.Success)
        {
            season = int.Parse(ep.Groups[1].Value);
            episode = int.Parse(ep.Groups[2].Value);
            cut = Math.Min(cut, ep.Index);
        }
        // The year is the first plausible year that doesn't start the name, so "1999 2019 1080p" gives title 1999,
        // year 2019, and "1999 1080p" gives title 1999 with no year.
        var y = YearRx().Matches(s).FirstOrDefault(m => m.Index > 0 && m.Index < cut);
        if (y is not null)
        {
            year = int.Parse(y.Value);
            cut = y.Index;
        }
        var q = QualityToken().Match(s);
        if (q.Success && q.Index > 0) cut = Math.Min(cut, q.Index);

        var title = s[..cut].Replace('(', ' ').Replace(')', ' ').Trim(' ', '-', '[', ']');
        title = Spaces().Replace(title, " ");
        if (title.Length == 0) title = Spaces().Replace(s, " ").Trim();
        return new NameGuess(title, year, season, episode);
    }
}
