using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Soapcast;

public sealed record SsdpHit(Uri Location);

/// <summary>Minimal SSDP (UPnP discovery) client: multicast M-SEARCH, unicast answers.</summary>
public static class Ssdp
{
    static readonly IPEndPoint Group = new(IPAddress.Parse("239.255.255.250"), 1900);

    public static async Task<List<SsdpHit>> SearchAsync(string searchTarget, TimeSpan wait, IPAddress? bind = null, CancellationToken ct = default)
    {
        var hits = new Dictionary<string, SsdpHit>();
        using var udp = new UdpClient(new IPEndPoint(bind ?? IPAddress.Any, 0));
        udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
        var msg = Encoding.ASCII.GetBytes(
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            $"MX: {Math.Max(1, (int)wait.TotalSeconds - 1)}\r\n" +
            $"ST: {searchTarget}\r\n" +
            "USER-AGENT: soapcast UPnP/1.1\r\n\r\n");
        // UDP is lossy: send the search three times, as most control points do.
        for (int i = 0; i < 3; i++) await udp.SendAsync(msg, Group, ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            while (true)
            {
                var r = await udp.ReceiveAsync(timeout.Token);
                if (Parse(Encoding.ASCII.GetString(r.Buffer)) is { } hit)
                    hits.TryAdd(hit.Location.ToString(), hit);
            }
        }
        catch (OperationCanceledException) { }
        return hits.Values.ToList();
    }

    public static SsdpHit? Parse(string response)
    {
        var lines = response.Split("\r\n");
        if (lines.Length == 0 || !lines[0].Contains(" 200 ")) return null;
        string? H(string name) => lines.Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(p => p[1].Trim()).FirstOrDefault();
        var loc = H("LOCATION");
        if (loc is null || !Uri.TryCreate(loc, UriKind.Absolute, out var uri)) return null;
        return new SsdpHit(uri);
    }
}
