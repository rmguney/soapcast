using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Sharpcaster;
using Sharpcaster.Models;
using Sharpcaster.Models.Media;

namespace Soapcast;

public sealed record PlayRequest(
    Uri VideoUrl, string ContentType, bool Live, string Title,
    Uri? SubtitleVtt, Uri? SubtitleSrt, string? SubtitleLang,
    TimeSpan? Duration, TimeSpan StartAt);

public sealed record TargetStatus(string State, TimeSpan Position, TimeSpan? Duration)
{
    public bool Ended => State is "Finished";
}

public interface ITarget : IAsyncDisposable
{
    string Name { get; }
    /// <summary>IPv4 address the TV pulls from (for the firewall rule).</summary>
    string Address { get; }
    Task PlayAsync(PlayRequest r, CancellationToken ct = default);
    Task PauseAsync();
    Task ResumeAsync();
    /// <summary>Native seek; only used when the stream is the original file (not a live remux).</summary>
    Task SeekAsync(TimeSpan to);
    Task StopAsync();
    Task<TargetStatus?> StatusAsync();
}

/// <summary>Google Cast TV or dongle, driven over CastV2 by SharpCaster with the Default Media Receiver.</summary>
public sealed class ChromecastTarget(ChromecastReceiver receiver) : ITarget
{
    const string DefaultMediaReceiver = "CC1AD845";
    ChromecastClient? client;

    public string Name => receiver.Name;
    public string Address => receiver.DeviceUri.Host;

    /// <summary>Connects (or reconnects after a dropped connection) and joins the Default Media Receiver session if it
    /// is already running, so controls keep working after Wi-Fi hiccups.</summary>
    async Task<ChromecastClient> Client(bool launch = false)
    {
        if (client is not null && !dropped) return client;
        if (client is not null) { try { await client.DisconnectAsync(); } catch { } }
        var c = new ChromecastClient();
        c.Disconnected += (_, _) => { dropped = true; Log.W($"cast: connection to {Name} dropped"); };
        await c.ConnectChromecast(receiver);
        dropped = false;
        client = c;
        if (!launch) await c.LaunchApplicationAsync(DefaultMediaReceiver, true);
        return c;
    }
    bool dropped;

    public async Task PlayAsync(PlayRequest r, CancellationToken ct = default)
    {
        var client = await Client(launch: true);
        await client.LaunchApplicationAsync(DefaultMediaReceiver, false);
        var media = new Media
        {
            ContentUrl = r.VideoUrl.ToString(),
            ContentId = r.VideoUrl.ToString(),
            ContentType = r.ContentType,
            StreamType = StreamType.Buffered,
            Duration = r.Duration is { } d ? Math.Max(0, (d - (r.Live ? r.StartAt : TimeSpan.Zero)).TotalSeconds) : null,
            Metadata = new MediaMetadata { MetadataType = MetadataType.Movie, Title = r.Title },
        };
        int[] active = [];
        if (r.SubtitleVtt is not null)
        {
            media.Tracks =
            [
                new Track
                {
                    TrackId = 1, Type = TrackType.TEXT, Subtype = TextTrackType.SUBTITLES,
                    TrackContentId = r.SubtitleVtt.ToString(), TrackContentType = "text/vtt",
                    Language = Languages.ToBcp47(r.SubtitleLang ?? "und"), Name = Languages.DisplayName(r.SubtitleLang ?? "und"),
                },
            ];
            active = [1];
        }
        var status = await client.MediaChannel.LoadAsync(media, true, active);
        Log.I($"cast load: {status?.PlayerState} {status?.IdleReason}");
        if (status?.IdleReason == "ERROR") throw new InvalidOperationException("the TV couldn't load the stream");
        if (!r.Live && r.StartAt > TimeSpan.FromSeconds(1)) await client.MediaChannel.SeekAsync(r.StartAt.TotalSeconds);
    }

    public async Task PauseAsync() => await (await Client()).MediaChannel.PauseAsync();
    public async Task ResumeAsync() => await (await Client()).MediaChannel.PlayAsync();
    public async Task SeekAsync(TimeSpan to) => await (await Client()).MediaChannel.SeekAsync(to.TotalSeconds);
    public async Task StopAsync()
    {
        if (client is null) return;
        try { await (await Client()).MediaChannel.StopAsync(); } catch (Exception e) { Log.W($"cast stop: {e.Message}"); }
    }

    public async Task<TargetStatus?> StatusAsync()
    {
        if (client is null) return null;
        MediaStatus? s;
        try { s = await (await Client()).MediaChannel.GetMediaStatusAsync(); }
        catch (Exception e) { Log.W($"cast status: {e.Message}"); dropped = true; return null; }
        if (s is null) return new TargetStatus("Idle", TimeSpan.Zero, null);
        var state = s.PlayerState == PlayerStateType.Idle
            ? s.IdleReason switch { "FINISHED" => "Finished", "ERROR" => "Error", _ => "Idle" }
            : s.PlayerState.ToString();
        var dur = s.Media?.Duration is double d && d > 0 ? TimeSpan.FromSeconds(d) : (TimeSpan?)null;
        return new TargetStatus(state, TimeSpan.FromSeconds(s.CurrentTime), dur);
    }

    public async ValueTask DisposeAsync()
    {
        if (client is null) return;
        try { await client.DisconnectAsync(); } catch { }
        client = null;
    }
}

/// <summary>Kodi (TV-side player, any Android TV or box it can be installed on), driven over JSON-RPC on its web
/// server. Kodi 20+ for <c>Player.AddSubtitle</c>.</summary>
public sealed class KodiTarget : ITarget
{
    readonly HttpClient http;
    readonly Uri rpc;
    int id;

    public KodiTarget(KodiHost host, HttpClient http)
    {
        Host = host;
        this.http = http;
        rpc = new Uri($"http://{host.Address}:{host.Port}/jsonrpc");
    }

    public KodiHost Host { get; }
    public string Name => Host.Name;
    public string Address => Host.Address;

    internal async Task<JsonNode?> Call(string method, Dictionary<string, object>? args = null, CancellationToken ct = default)
    {
        var payload = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++id, ["method"] = method };
        if (args is not null) payload["params"] = JsonSerializer.SerializeToNode(args, SoapcastJson.Default.DictionaryStringObject);
        using var req = new HttpRequestMessage(HttpMethod.Post, rpc) { Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json") };
        if (!string.IsNullOrEmpty(Host.User))
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Host.User}:{Host.Password}")));
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("Kodi refused the user name or password");
        resp.EnsureSuccessStatusCode();
        var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (node?["error"] is { } err) throw new InvalidOperationException($"Kodi {method}: {err["message"]}");
        return node?["result"];
    }

    internal async Task<int?> PlayerId()
    {
        var r = await Call("Player.GetActivePlayers");
        return r is JsonArray a && a.Count > 0 ? a[0]?["playerid"]?.GetValue<int>() : null;
    }

    public async Task PlayAsync(PlayRequest r, CancellationToken ct = default)
    {
        var options = r.StartAt > TimeSpan.FromSeconds(1)
            ? new Dictionary<string, object> { ["resume"] = KodiTime(r.StartAt) }
            : new Dictionary<string, object>();
        await Call("Player.Open", new Dictionary<string, object>
        {
            ["item"] = new Dictionary<string, object> { ["file"] = r.VideoUrl.ToString() },
            ["options"] = options,
        }, ct);
        if (r.SubtitleSrt is null) return;
        // The player shows up once the stream has started; give a slow source time.
        for (int i = 0; i < 60 && !ct.IsCancellationRequested; i++)
        {
            if (await PlayerId() is int pid)
            {
                await Call("Player.AddSubtitle", new Dictionary<string, object> { ["playerid"] = pid, ["subtitle"] = r.SubtitleSrt.ToString() }, ct);
                return;
            }
            await Task.Delay(1000, ct);
        }
        Log.W("Kodi didn't start playing within 60 s; subtitle not added");
    }

    public async Task PauseAsync() { if (await PlayerId() is int p) await Call("Player.PlayPause", new Dictionary<string, object> { ["playerid"] = p, ["play"] = false }); }
    public async Task ResumeAsync() { if (await PlayerId() is int p) await Call("Player.PlayPause", new Dictionary<string, object> { ["playerid"] = p, ["play"] = true }); }
    public async Task SeekAsync(TimeSpan to)
    {
        if (await PlayerId() is int p)
            await Call("Player.Seek", new Dictionary<string, object> { ["playerid"] = p, ["value"] = new Dictionary<string, object> { ["time"] = KodiTime(to) } });
    }
    public async Task StopAsync() { try { if (await PlayerId() is int p) await Call("Player.Stop", new Dictionary<string, object> { ["playerid"] = p }); } catch (Exception e) { Log.W($"kodi stop: {e.Message}"); } }

    public async Task<TargetStatus?> StatusAsync()
    {
        try
        {
            if (await PlayerId() is not int p) return new TargetStatus("Idle", TimeSpan.Zero, null);
            var r = await Call("Player.GetProperties", new Dictionary<string, object> { ["playerid"] = p, ["properties"] = new[] { "time", "totaltime", "speed" } });
            var speed = r?["speed"]?.GetValue<int>() ?? 0;
            return new TargetStatus(speed == 0 ? "Paused" : "Playing", FromKodi(r?["time"]), FromKodi(r?["totaltime"]));
        }
        catch (Exception e) { Log.W($"kodi status: {e.Message}"); return null; }
    }

    static Dictionary<string, object> KodiTime(TimeSpan t) => new()
    {
        ["hours"] = (int)t.TotalHours, ["minutes"] = t.Minutes, ["seconds"] = t.Seconds, ["milliseconds"] = t.Milliseconds,
    };

    static TimeSpan FromKodi(JsonNode? n) => n is null ? TimeSpan.Zero
        : new TimeSpan(0, n["hours"]?.GetValue<int>() ?? 0, n["minutes"]?.GetValue<int>() ?? 0, n["seconds"]?.GetValue<int>() ?? 0, n["milliseconds"]?.GetValue<int>() ?? 0);

    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try { return (await Call("JSONRPC.Ping", null, ct))?.GetValue<string>() == "pong"; }
        catch (Exception e) { Log.W($"kodi ping: {e.Message}"); return false; }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A Kodi TV the user added (or that was found by Zeroconf). Kodi's defaults: port 8080, user "kodi".</summary>
public sealed record KodiHost(string Name, string Address, int Port = 8080, string User = "kodi", string Password = "");
