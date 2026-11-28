using System.Text.Json;

namespace Soapcast;

/// <summary>A subtitle source that answers <c>{Url}/subtitles/{type}/{id}[/{extra}].json</c> with
/// <c>{"subtitles":[{"id","url","lang"}]}</c>.</summary>
public sealed record SubtitleSource(string Name, string Url);

/// <summary>Where titles and subtitles are looked up. Nothing is built in: the user adds sources in the app or copies
/// a <c>sources.json</c> to the phone (see <c>config/sources.example.json</c>). Without sources the app still casts,
/// just without the title lookup and online subtitles.</summary>
public sealed record SourceConfig(string? CatalogSearch, List<SubtitleSource> Subtitles)
{
    public static readonly SourceConfig Empty = new(null, []);

    public bool HasCatalog => !string.IsNullOrWhiteSpace(CatalogSearch);

    public static SourceConfig Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        try
        {
            var c = JsonSerializer.Deserialize(json, SoapcastJson.Default.SourceConfig);
            return c is null ? Empty : c with { Subtitles = c.Subtitles?.Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList() ?? [] };
        }
        catch (JsonException e) { Log.W($"sources: {e.Message}"); return Empty; }
    }

    public string ToJson() => JsonSerializer.Serialize(this, SoapcastJson.Default.SourceConfig);
}
