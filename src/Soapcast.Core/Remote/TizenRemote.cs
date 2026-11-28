using System.Text;
using System.Text.Json.Nodes;

namespace Soapcast.Remote;

/// <summary>The WebSocket remote API of Tizen-based smart TVs (ws on 8001, wss on 8002,
/// <c>/api/v2/channels/samsung.remote.control</c>). The first connection shows an "allow" prompt on the TV; the
/// token it then hands out is kept so later connections go straight through.</summary>
public sealed class TizenRemote(string name, string address, ISecretStore store, string clientName = "Soapcast", int wsPort = 8001, int wssPort = 8002) : IRemote
{
    static readonly HashSet<string> StartupNoise = ["ed.edenTV.update", "ms.voiceApp.hide", "ms.remote.touchEnable", "ms.remote.touchDisable"];

    WsChannel? ws;
    CancellationTokenSource? loop;
    bool imeStarted, playing;

    public string Name => name;
    string TokenKey => $"tizen:{address}";

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        var nameB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(clientName));
        var token = store.Get(TokenKey);
        Exception? last = null;
        foreach (var (scheme, port) in new[] { ("wss", wssPort), ("ws", wsPort) })
        {
            // The name goes in as plain base64, as the reference clients send it.
            var url = $"{scheme}://{address}:{port}/api/v2/channels/samsung.remote.control?name={nameB64}";
            if (scheme == "wss" && token is not null) url += "&token=" + Uri.EscapeDataString(token);
            try
            {
                ws = await WsChannel.ConnectAsync(new Uri(url), ct);
                await AwaitConnectEvent(ws, ct);
                loop = new CancellationTokenSource();
                _ = Task.Run(() => ReadLoop(ws, loop.Token));
                return;
            }
            catch (UnauthorizedAccessException) { throw; }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                last = e;
                if (ws is not null) { await ws.DisposeAsync(); ws = null; }
            }
        }
        throw new InvalidOperationException($"{name} didn't accept a remote connection: {last?.Message}", last);
    }

    /// <summary>Waits (up to the TV prompt's lifetime) for <c>ms.channel.connect</c>, keeping the token it carries.</summary>
    async Task AwaitConnectEvent(WsChannel c, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(60));
        while (true)
        {
            var msg = await c.ReceiveAsync(t.Token) ?? throw new InvalidOperationException("the TV closed the connection");
            var ev = JsonNode.Parse(msg)?["event"]?.GetValue<string>();
            if (ev == "ms.channel.connect")
            {
                if (JsonNode.Parse(msg)?["data"]?["token"]?.ToString() is { Length: > 0 } tok) store.Set(TokenKey, tok);
                return;
            }
            if (ev == "ms.channel.unauthorized")
            {
                // A token the TV no longer accepts would fail every time: drop it so the next try prompts again.
                store.Set(TokenKey, null);
                throw new UnauthorizedAccessException($"{name} refused this phone (declined on the TV?)");
            }
            if (ev is null || !StartupNoise.Contains(ev)) throw new InvalidOperationException($"unexpected event {ev}");
        }
    }

    async Task ReadLoop(WsChannel c, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && await c.ReceiveAsync(ct) is { } msg)
            {
                var ev = JsonNode.Parse(msg)?["event"]?.GetValue<string>();
                if (ev is "ms.remote.imeStart" or "ms.remote.imeEnd") imeStarted = false;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.W($"{name}: remote connection lost: {e.Message}"); }
    }

    static string KeyName(RemoteKey k, ref bool playing) => k switch
    {
        RemoteKey.Up => "KEY_UP", RemoteKey.Down => "KEY_DOWN", RemoteKey.Left => "KEY_LEFT", RemoteKey.Right => "KEY_RIGHT",
        RemoteKey.Ok or RemoteKey.Enter => "KEY_ENTER", RemoteKey.Back => "KEY_RETURN", RemoteKey.Home => "KEY_HOME",
        RemoteKey.Menu => "KEY_MENU", RemoteKey.VolumeUp => "KEY_VOLUP", RemoteKey.VolumeDown => "KEY_VOLDOWN",
        RemoteKey.Mute => "KEY_MUTE", RemoteKey.Power => "KEY_POWER",
        // No play/pause toggle key: alternate between the two.
        RemoteKey.PlayPause => (playing = !playing) ? "KEY_PLAY" : "KEY_PAUSE",
        _ => "",
    };

    WsChannel Open => ws is { IsOpen: true } c ? c : throw new InvalidOperationException($"not connected to {name}");

    public async Task KeyAsync(RemoteKey key, CancellationToken ct = default)
    {
        var k = KeyName(key, ref playing);
        if (k.Length == 0) { Log.W($"{name} has no {key} key"); return; }
        await Open.SendAsync(Command(new JsonObject
        {
            ["Cmd"] = "Click", ["DataOfCmd"] = k, ["Option"] = "false", ["TypeOfRemote"] = "SendRemoteKey",
        }), ct);
    }

    public async Task TextAsync(string text, CancellationToken ct = default)
    {
        if (!imeStarted)
        {
            // Some TVs only accept text after this broadcast.
            await Open.SendAsync(new JsonObject
            {
                ["method"] = "ms.channel.emit",
                ["params"] = new JsonObject { ["event"] = "custom.remote.textReceived", ["to"] = "broadcast" },
            }.ToJsonString(), ct);
            imeStarted = true;
        }
        await Open.SendAsync(Command(new JsonObject
        {
            ["Cmd"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), ["DataOfCmd"] = "base64", ["TypeOfRemote"] = "SendInputString",
        }), ct);
        await Open.SendAsync(Command(new JsonObject { ["TypeOfRemote"] = "SendInputEnd" }), ct);
    }

    internal static string Command(JsonObject p) => new JsonObject { ["method"] = "ms.remote.control", ["params"] = p }.ToJsonString();

    public async ValueTask DisposeAsync()
    {
        loop?.Cancel();
        if (ws is not null) await ws.DisposeAsync();
        ws = null;
    }
}
