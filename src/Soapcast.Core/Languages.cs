namespace Soapcast;

/// <summary>Language codes as subtitle sources send them, normalised to ISO 639-2/T ("deu", not "ger" or "de").
/// Self-contained tables: the Android release build runs with invariant globalization.</summary>
public static class Languages
{
    static readonly Dictionary<string, string> TwoToThree = new()
    {
        ["af"] = "afr", ["ar"] = "ara", ["az"] = "aze", ["be"] = "bel", ["bg"] = "bul", ["bn"] = "ben", ["bs"] = "bos",
        ["ca"] = "cat", ["cs"] = "ces", ["cy"] = "cym", ["da"] = "dan", ["de"] = "deu", ["el"] = "ell", ["en"] = "eng",
        ["eo"] = "epo", ["es"] = "spa", ["et"] = "est", ["eu"] = "eus", ["fa"] = "fas", ["fi"] = "fin", ["fr"] = "fra",
        ["ga"] = "gle", ["gl"] = "glg", ["he"] = "heb", ["hi"] = "hin", ["hr"] = "hrv", ["hu"] = "hun", ["hy"] = "hye",
        ["id"] = "ind", ["is"] = "isl", ["it"] = "ita", ["ja"] = "jpn", ["ka"] = "kat", ["kk"] = "kaz", ["km"] = "khm",
        ["ko"] = "kor", ["ku"] = "kur", ["lt"] = "lit", ["lv"] = "lav", ["mk"] = "mkd", ["ml"] = "mal", ["mn"] = "mon",
        ["ms"] = "msa", ["my"] = "mya", ["nb"] = "nob", ["ne"] = "nep", ["nl"] = "nld", ["nn"] = "nno", ["no"] = "nor",
        ["pl"] = "pol", ["pt"] = "por", ["ro"] = "ron", ["ru"] = "rus", ["si"] = "sin", ["sk"] = "slk", ["sl"] = "slv",
        ["sq"] = "sqi", ["sr"] = "srp", ["sv"] = "swe", ["sw"] = "swa", ["ta"] = "tam", ["te"] = "tel", ["th"] = "tha",
        ["tl"] = "tgl", ["tr"] = "tur", ["uk"] = "ukr", ["ur"] = "urd", ["uz"] = "uzb", ["vi"] = "vie", ["zh"] = "zho",
    };

    static readonly Dictionary<string, string> BibliographicToTerminology = new()
    {
        ["alb"] = "sqi", ["arm"] = "hye", ["baq"] = "eus", ["bur"] = "mya", ["chi"] = "zho", ["cze"] = "ces",
        ["dut"] = "nld", ["fre"] = "fra", ["geo"] = "kat", ["ger"] = "deu", ["gre"] = "ell", ["ice"] = "isl",
        ["mac"] = "mkd", ["may"] = "msa", ["per"] = "fas", ["rum"] = "ron", ["slo"] = "slk", ["wel"] = "cym",
    };

    static readonly Dictionary<string, string> ThreeToTwo =
        TwoToThree.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);

    /// <summary>"de", "DEU", "de-AT" and "ger" all become "deu". Unknown codes, including a source's own
    /// regional variants, pass through lower-cased.</summary>
    public static string? Normalize(string? code)
    {
        var c = code?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(c)) return null;
        var dash = c.IndexOfAny(['-', '_']);
        if (dash > 0) c = c[..dash];
        if (c.Length == 2) return TwoToThree.GetValueOrDefault(c, c);
        return BibliographicToTerminology.GetValueOrDefault(c, c);
    }

    /// <summary>The two-letter code where there is one (Google Cast text tracks take BCP 47 tags).</summary>
    public static string ToBcp47(string code) => ThreeToTwo.GetValueOrDefault(code, code);

    /// <summary>Human-readable name for a code. The app sets this to the platform's localised language names.</summary>
    public static Func<string, string> DisplayName { get; set; } = code => code;

    /// <summary>The Windows code page older subtitle files in this language usually use when they aren't UTF-8.</summary>
    public static int LegacyCodePage(string? code) => code switch
    {
        "tha" => 874,
        "jpn" => 932,
        "zho" => 936,
        "kor" => 949,
        "bos" or "ces" or "hrv" or "hun" or "pol" or "ron" or "slk" or "slv" or "sqi" => 1250,
        "bel" or "bul" or "kaz" or "mkd" or "rus" or "srp" or "ukr" => 1251,
        "ell" => 1253,
        "aze" or "tur" => 1254,
        "heb" => 1255,
        "ara" or "fas" or "urd" => 1256,
        "est" or "lav" or "lit" => 1257,
        "vie" => 1258,
        _ => 1252,
    };
}
