namespace Soapcast;

/// <summary>IPv6 is closed entirely for the port since TVs are reached on IPv4. After Remove the port is closed
/// only by the app not listening.</summary>
public static class Firewall
{
    public const string Chain = "soapcast";

    public static string Lock(int port, string? allowIpv4)
    {
        var lines = new List<string>();
        foreach (var t in new[] { "iptables", "ip6tables" })
        {
            lines.Add($"{t} -w -N {Chain} 2>/dev/null");
            lines.Add($"{t} -w -F {Chain}");
            lines.Add($"{t} -w -A {Chain} -i lo -j RETURN");
            if (t == "iptables" && allowIpv4 is not null && IsIpv4(allowIpv4))
                lines.Add($"{t} -w -A {Chain} -s {allowIpv4} -p tcp --dport {port} -j RETURN");
            lines.Add($"{t} -w -A {Chain} -p tcp --dport {port} -j DROP");
            lines.Add($"{t} -w -C INPUT -j {Chain} 2>/dev/null || {t} -w -I INPUT 1 -j {Chain}");
        }
        return string.Join("\n", lines);
    }

    public static string Remove() => string.Join("\n", new[] { "iptables", "ip6tables" }.SelectMany(t => new[]
    {
        $"{t} -w -D INPUT -j {Chain} 2>/dev/null",
        $"{t} -w -F {Chain} 2>/dev/null",
        $"{t} -w -X {Chain} 2>/dev/null",
    })) + "\ntrue";

    static bool IsIpv4(string s) => System.Net.IPAddress.TryParse(s, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
}
