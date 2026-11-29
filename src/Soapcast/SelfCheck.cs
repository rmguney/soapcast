using System.Net;
using System.Runtime.CompilerServices;
using Android.Content;

namespace Soapcast.App;

// Also started by --ez selfcheck true on the launch intent. It only looks: TVs are discovered but never contacted
// beyond that, and no setting is changed.
internal static class SelfCheck
{
    public static async IAsyncEnumerable<CheckResult> RunAsync(Context ctx, Settings settings, [EnumeratorCancellation] CancellationToken ct)
    {
        var lan = Net.WifiAddress();
        yield return lan is null
            ? new("wi-fi", CheckState.Fail, "no Wi-Fi address: TVs can't reach the phone")
            : new("wi-fi", CheckState.Pass, "connected");

        yield return Doctor.Root(await AppState.Root.AvailableAsync());

        if (lan is not null)
            yield return await Doctor.RelayBindingAsync(lan, CastSession.DefaultRelayPort, AppState.Http, IPAddress.Loopback, ct);

        AppState.Engine ??= new VlcEngine();
        yield return await Doctor.PlayerAsync(AppState.Engine, ctx.CacheDir!.AbsolutePath, ct);

        var sources = settings.Sources;
        if (!sources.HasCatalog && sources.Subtitles.Count == 0)
            yield return new("sources", CheckState.Info, "none set (Settings → Sources)");
        if (sources.HasCatalog && Uri.TryCreate(sources.CatalogSearch, UriKind.Absolute, out var cat))
            yield return await Doctor.HostAsync("title catalog", cat, AppState.Http, ct);
        foreach (var s in sources.Subtitles)
            if (Uri.TryCreate(s.Url, UriKind.Absolute, out var u))
                yield return await Doctor.HostAsync($"subtitles {s.Name}", u, AppState.Http, ct);

        if (lan is not null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var found = await Discovery.FindAsync(ctx, settings.KodiHosts, cts.Token);
            var kinds = found.GroupBy(CastSession.KindOf).Select(g => $"{g.Key} {g.Count()}");
            yield return found.Count == 0
                ? new("tv discovery", CheckState.Warn, "no TVs answered (is the TV on, on the same Wi-Fi?)")
                : new("tv discovery", CheckState.Pass, $"found {string.Join(", ", kinds)}");
        }

        yield return CrashLog.FilePath is { } p && File.Exists(p)
            ? new("crash log", CheckState.Warn, $"last written {File.GetLastWriteTime(p):yyyy-MM-dd HH:mm}, see {p}")
            : new("crash log", CheckState.Pass, "no crashes recorded");
    }
}
