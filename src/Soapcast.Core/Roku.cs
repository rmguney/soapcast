using System.Globalization;
using System.Xml.Linq;

namespace Soapcast;

public sealed record RokuDevice(string Name, string Address, int Port = 8060);

public static class RokuDiscovery
{
    public static async Task<List<RokuDevice>> FindAsync(HttpClient http, TimeSpan wait, System.Net.IPAddress? bind = null, CancellationToken ct = default)
    {
        var hits = await Ssdp.SearchAsync("roku:ecp", wait, bind, ct);
        var list = new List<RokuDevice>();
        foreach (var h in hits.GroupBy(h => h.Location.Host).Select(g => g.First()))
        {
            var name = "Roku";
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                var info = XDocument.Parse(await http.GetStringAsync(new Uri(h.Location, "query/device-info"), cts.Token));
                name = info.Root?.Element("user-device-name")?.Value is { Length: > 0 } n ? n
                     : info.Root?.Element("friendly-device-name")?.Value ?? name;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Xml.XmlException) { }
            list.Add(new RokuDevice(name, h.Location.Host, h.Location.Port));
        }
        return list;
    }
}

/// <summary>Roku over its External Control Protocol, using the built-in "Play on Roku" media player (channel 15985).
/// Limits: no subtitles, and no seek other than restarting a live remux.</summary>
public sealed class RokuTarget(RokuDevice device, HttpClient http) : ITarget
{
    public RokuDevice Device => device;
    public string Name => device.Name;
    public string Address => device.Address;
    Uri Ecp(string path) => new($"http://{device.Address}:{device.Port}/{path}");

    async Task Post(string path, CancellationToken ct = default)
    {
        using var resp = await http.PostAsync(Ecp(path), null, ct);
        resp.EnsureSuccessStatusCode();
    }

    public static string LaunchPath(PlayRequest r)
    {
        var fmt = r.ContentType switch { "video/mp4" => "mp4", "video/x-matroska" => "mkv", "video/mp2t" => "ts", _ => "mp4" };
        return $"input/15985?t=v&u={Uri.EscapeDataString(r.VideoUrl.ToString())}&videoName={Uri.EscapeDataString(r.Title)}&videoFormat={fmt}&k=(null)";
    }

    public Task PlayAsync(PlayRequest r, CancellationToken ct = default) => Post(LaunchPath(r), ct);
    public Task PauseAsync() => Post("keypress/Play");
    public Task ResumeAsync() => Post("keypress/Play");
    public Task SeekAsync(TimeSpan to) => Task.CompletedTask;
    public async Task StopAsync() { try { await Post("keypress/Back"); } catch (Exception e) { Log.W($"roku stop: {e.Message}"); } }

    public async Task<TargetStatus?> StatusAsync()
    {
        try
        {
            var x = XDocument.Parse(await http.GetStringAsync(Ecp("query/media-player")));
            var p = x.Root;
            var state = p?.Attribute("state")?.Value switch
            {
                "play" => "Playing", "pause" => "Paused", "buffer" or "startup" => "Buffering",
                "close" or "stop" => "Finished", "error" => "Error", var s => s ?? "Idle",
            };
            return new TargetStatus(state, Ms(p?.Element("position")?.Value) ?? TimeSpan.Zero, Ms(p?.Element("duration")?.Value));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            Log.W($"roku status: {e.Message}");
            return null;
        }
    }

    static TimeSpan? Ms(string? s) => s is not null && long.TryParse(s.Replace(" ms", "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
        ? TimeSpan.FromMilliseconds(v) : null;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
