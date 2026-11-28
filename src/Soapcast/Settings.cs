using System.Text.Json;
using Android.Content;

namespace Soapcast.App;

/// <summary>Local preferences (never backed up): sources, last subtitle language, audio passthrough, saved Kodi TVs.</summary>
internal sealed class Settings(Context ctx)
{
    readonly ISharedPreferences p = ctx.GetSharedPreferences("soapcast", FileCreationMode.Private)!;

    /// <summary>The subtitle language picked last time, offered first when a new video has it.</summary>
    public string? LastLanguage
    {
        get => p.GetString("lastLanguage", null);
        set => p.Edit()!.PutString("lastLanguage", value)!.Apply();
    }

    public SourceConfig Sources
    {
        get => SourceConfig.Parse(p.GetString("sources", null));
        set => p.Edit()!.PutString("sources", value.ToJson())!.Apply();
    }

    /// <summary>Send AC3/E-AC3 untouched (only for TVs on an AV receiver or soundbar that decodes Dolby).</summary>
    public bool AudioPassthrough
    {
        get => p.GetBoolean("passthrough", false);
        set => p.Edit()!.PutBoolean("passthrough", value)!.Apply();
    }

    public List<KodiHost> KodiHosts
    {
        get
        {
            var json = p.GetString("kodi", null);
            if (string.IsNullOrEmpty(json)) return [];
            try { return JsonSerializer.Deserialize(json, SoapcastJson.Default.ListKodiHost) ?? []; }
            catch (JsonException) { return []; }
        }
        set => p.Edit()!.PutString("kodi", JsonSerializer.Serialize(value, SoapcastJson.Default.ListKodiHost))!.Apply();
    }

    public string? LastTarget
    {
        get => p.GetString("lastTarget", null);
        set => p.Edit()!.PutString("lastTarget", value)!.Apply();
    }

    /// <summary>Imports <c>sources.json</c> from the app's external files folder when it changed since the last import,
    /// so sources can be set up by copying one file to the phone.</summary>
    public void ImportSourcesFile(Context c)
    {
        var dir = c.GetExternalFilesDir(null);
        if (dir is null) return;
        var path = System.IO.Path.Combine(dir.AbsolutePath, "sources.json");
        if (!File.Exists(path)) return;
        var stamp = File.GetLastWriteTimeUtc(path).Ticks;
        if (p.GetLong("sourcesFileStamp", 0) == stamp) return;
        var cfg = SourceConfig.Parse(File.ReadAllText(path));
        Sources = cfg;
        p.Edit()!.PutLong("sourcesFileStamp", stamp)!.Apply();
        Soapcast.Log.I($"sources imported: catalog {(cfg.HasCatalog ? "set" : "none")}, {cfg.Subtitles.Count} subtitle sources");
    }
}
