using System.Text.Json;

namespace Soapcast;

/// <summary>A title id as the catalog and subtitle sources share it: <c>abc123</c> for a movie, <c>abc123:2:3</c>
/// for an episode.</summary>
public sealed record TitleId(string Type, string Id, string Name, int? Year)
{
    public override string ToString() => Year is null ? $"{Name} ({Id})" : $"{Name} ({Year}) ({Id})";
}

/// <summary>Title search against a catalog that answers <paramref name="searchUrl"/> (with <c>{type}</c> = movie or
/// series and <c>{query}</c> filled in) with <c>{"metas":[{"id","name","year"}]}</c>.</summary>
public sealed class TitleCatalog(HttpClient http, string searchUrl)
{
    public async Task<TitleId?> ResolveAsync(NameGuess r, CancellationToken ct = default)
    {
        var type = r.IsEpisode ? "series" : "movie";
        var hits = await SearchAsync(type, r.Title, ct);
        if (hits.Count == 0 && !r.IsEpisode)
        {
            // Some "movies" are specials or mis-tagged series: try the other type before giving up.
            hits = await SearchAsync("series", r.Title, ct);
            type = hits.Count > 0 ? "series" : type;
        }
        if (hits.Count == 0) return null;
        var pick = Pick(hits, r);
        var id = r.IsEpisode ? $"{pick.Id}:{r.Season}:{r.Episode}" : pick.Id;
        return new TitleId(type, id, pick.Name, pick.Year);
    }

    public async Task<List<TitleId>> SearchAsync(string type, string query, CancellationToken ct = default)
    {
        var list = new List<TitleId>();
        if (string.IsNullOrWhiteSpace(query)) return list;
        var url = searchUrl.Replace("{type}", type).Replace("{query}", Uri.EscapeDataString(query.Trim()));
        try
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
            if (!doc.RootElement.TryGetProperty("metas", out var metas)) return list;
            foreach (var m in metas.EnumerateArray())
            {
                var id = m.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                if (string.IsNullOrEmpty(id)) continue;
                var name = m.TryGetProperty("name", out var n) ? n.GetString() ?? id : id;
                list.Add(new TitleId(type, id, name, YearOf(m)));
            }
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException) { Log.W($"catalog search: {e.Message}"); }
        return list;
    }

    static int? YearOf(JsonElement m)
    {
        foreach (var key in new[] { "year", "releaseInfo" })
        {
            if (!m.TryGetProperty(key, out var v)) continue;
            var s = v.ValueKind == JsonValueKind.Number ? v.GetInt32().ToString() : v.GetString();
            if (s is { Length: >= 4 } && int.TryParse(s[..4], out var y)) return y;
        }
        return null;
    }

    /// <summary>Prefers an exact name match with the right year, then the right year, then the exact name, then the
    /// catalog's own order.</summary>
    internal static TitleId Pick(List<TitleId> hits, NameGuess r)
    {
        static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var want = Norm(r.Title);
        bool YearOk(TitleId t) => r.Year is null || t.Year is null || Math.Abs(t.Year.Value - r.Year.Value) <= 1;
        return hits.FirstOrDefault(t => Norm(t.Name) == want && YearOk(t) && r.Year is not null && t.Year is not null)
            ?? hits.FirstOrDefault(t => r.Year is not null && t.Year is not null && YearOk(t))
            ?? hits.FirstOrDefault(t => Norm(t.Name) == want)
            ?? hits[0];
    }
}
