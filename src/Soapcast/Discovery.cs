using Android.Content;
using Microsoft.Extensions.Logging.Abstractions;
using Sharpcaster;
using Zeroconf;

namespace Soapcast.App;

// Google Cast over mDNS (no Play Services).
internal static class Discovery
{
    static Task<List<ITarget>>? search;
    static DateTime searchAt;

    // Home and the cast sheet share one search, even one still running; a TV found a minute ago is still there.
    // Called on the main thread only.
    public static Task<List<ITarget>> CachedAsync(Context ctx, bool refresh, CancellationToken ct)
    {
        if (refresh || search is null || search.IsFaulted || DateTime.UtcNow - searchAt > TimeSpan.FromMinutes(2))
        {
            var app = ctx.ApplicationContext!;
            searchAt = DateTime.UtcNow;
            search = FindAsync(app, new Settings(app).KodiHosts, CancellationToken.None);
        }
        return search.WaitAsync(ct);
    }

    public static async Task<List<ITarget>> FindAsync(Context ctx, IEnumerable<KodiHost> savedKodi, CancellationToken ct)
    {
        var mlock = Net.Multicast(ctx);
        mlock?.Acquire();
        try
        {
            var cast = FindCast();
            var kodi = FindKodi(ct);
            var bind = Net.WifiAddress();
            var dlna = Safe(() => DlnaDiscovery.FindAsync(AppState.Http, TimeSpan.FromSeconds(4), bind, ct), "dlna");
            var roku = Safe(() => RokuDiscovery.FindAsync(AppState.Http, TimeSpan.FromSeconds(4), bind, ct), "roku");
            await Task.WhenAll(cast, kodi, dlna, roku);
            var targets = new List<ITarget>();
            targets.AddRange(cast.Result);
            // A TV can be both a Cast device and a DLNA renderer: list both, DLNA is the fallback.
            targets.AddRange(dlna.Result.Select(d => new DlnaTarget(d, AppState.Http)));
            targets.AddRange(roku.Result.Select(r => new RokuTarget(r, AppState.Http)));
            var kodiHosts = kodi.Result.ToList();
            foreach (var k in savedKodi)
            {
                // saved entries carry the login; they replace an anonymous mDNS hit on the same address
                kodiHosts.RemoveAll(h => h.Address == k.Address);
                kodiHosts.Add(k);
            }
            targets.AddRange(kodiHosts.Select(k => new KodiTarget(k, AppState.Http)));
            return targets;
        }
        finally { mlock?.Release(); }
    }

    static async Task<List<T>> Safe<T>(Func<Task<List<T>>> f, string what)
    {
        try { return await f(); }
        catch (Exception e) { Soapcast.Log.W($"{what} discovery: {e.Message}"); return []; }
    }

    static async Task<List<ITarget>> FindCast()
    {
        try
        {
            using var locator = new ChromecastLocator(NullLogger<ChromecastLocator>.Instance);
            var found = await locator.FindReceiversAsync(TimeSpan.FromSeconds(4));
            return found.GroupBy(r => r.DeviceUri.Host).Select(g => (ITarget)new ChromecastTarget(g.First())).ToList();
        }
        catch (Exception e)
        {
            Soapcast.Log.W($"cast discovery: {e.Message}");
            return [];
        }
    }

    static async Task<List<KodiHost>> FindKodi(CancellationToken ct)
    {
        try
        {
            var hosts = await ZeroconfResolver.ResolveAsync("_xbmc-jsonrpc-h._tcp.local.", TimeSpan.FromSeconds(3), cancellationToken: ct);
            return hosts.Where(h => h.IPAddress is not null).Select(h =>
            {
                var port = h.Services.Values.FirstOrDefault()?.Port ?? 8080;
                return new KodiHost(string.IsNullOrEmpty(h.DisplayName) ? "Kodi" : h.DisplayName, h.IPAddress, port);
            }).ToList();
        }
        catch (Exception e)
        {
            Soapcast.Log.W($"kodi discovery: {e.Message}");
            return [];
        }
    }
}
