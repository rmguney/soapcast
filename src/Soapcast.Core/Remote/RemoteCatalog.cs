namespace Soapcast.Remote;

public enum RemoteKind { Roku, Kodi, Tizen, WebOs, AndroidTv, Adb }

public sealed record RemoteOption(string TvName, string Address, RemoteKind Kind, KodiHost? Kodi = null, int Port = 0)
{
    public string Label => $"{TvName} · {Describe(Kind)}";

    public static string Describe(RemoteKind k) => k switch
    {
        RemoteKind.Roku => "Roku",
        RemoteKind.Kodi => "Kodi",
        RemoteKind.Tizen => "Tizen TV remote",
        RemoteKind.WebOs => "webOS TV remote",
        RemoteKind.AndroidTv => "Google TV / Android TV remote",
        _ => "Android ADB (live screen)",
    };
}

/// <summary>Turns discovered TVs into remote-control options. It only looks at what discovery already read; nothing
/// here contacts a TV, so no TV shows a prompt until the user picks an option.</summary>
public static class RemoteCatalog
{
    public static List<RemoteOption> For(IEnumerable<ITarget> targets)
    {
        var list = new List<RemoteOption>();
        foreach (var t in targets)
        {
            switch (t)
            {
                case RokuTarget r: list.Add(new(r.Name, r.Address, RemoteKind.Roku, Port: r.Device.Port)); break;
                case KodiTarget k: list.Add(new(k.Name, k.Address, RemoteKind.Kodi, k.Host)); break;
                case DlnaTarget d:
                    var maker = d.Device.Manufacturer;
                    if (maker.Contains("Samsung", StringComparison.OrdinalIgnoreCase)) list.Add(new(d.Name, d.Address, RemoteKind.Tizen));
                    else if (maker.StartsWith("LG", StringComparison.OrdinalIgnoreCase)) list.Add(new(d.Name, d.Address, RemoteKind.WebOs));
                    break;
                case ChromecastTarget c:
                    list.Add(new(c.Name, c.Address, RemoteKind.AndroidTv));
                    list.Add(new(c.Name, c.Address, RemoteKind.Adb));
                    break;
            }
        }
        // A TV that speaks its own remote protocol isn't an Android TV, even when it also takes Google Cast.
        var ownProtocol = list.Where(o => o.Kind is RemoteKind.Tizen or RemoteKind.WebOs).Select(o => o.Address).ToHashSet();
        return list.Where(o => !(o.Kind is RemoteKind.AndroidTv or RemoteKind.Adb && ownProtocol.Contains(o.Address)))
            .DistinctBy(o => (o.Address, o.Kind)).ToList();
    }

    public static IRemote Create(RemoteOption o, HttpClient http, ISecretStore store) => o.Kind switch
    {
        RemoteKind.Roku => new RokuRemote(new RokuDevice(o.TvName, o.Address, o.Port > 0 ? o.Port : 8060), http),
        RemoteKind.Kodi => new KodiRemote(o.Kodi ?? new KodiHost(o.TvName, o.Address), http),
        RemoteKind.Tizen => new TizenRemote(o.TvName, o.Address, store),
        RemoteKind.WebOs => new WebOsRemote(o.TvName, o.Address, store),
        RemoteKind.AndroidTv => new AtvRemote(o.TvName, o.Address, store),
        _ => new AdbRemote(o.TvName, o.Address, store, o.Port > 0 ? o.Port : 5555),
    };
}
