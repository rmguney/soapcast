using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Soapcast.Remote;

/// <summary>The SSAP WebSocket API of webOS smart TVs (wss on 3001, ws on 3000 for older firmware). The first
/// connection shows a pairing prompt on the TV; the client key it returns is kept. Buttons and the cursor go through
/// the TV's pointer socket, which only takes relative moves, so this remote offers a touchpad rather than taps at
/// screen positions.</summary>
public sealed class WebOsRemote(string name, string address, ISecretStore store, int wsPort = 3000, int wssPort = 3001) : IPointerRemote
{
    // The registration manifest the open-source webOS clients send. Newer firmware rejects the signed form; the
    // unsigned form is then sent instead.
    const string Signature = "eyJhbGdvcml0aG0iOiJSU0EtU0hBMjU2Iiwia2V5SWQiOiJ0ZXN0LXNpZ25pbmctY2VydCIsInNpZ25hdHVyZVZlcnNpb24iOjF9.hrVRgjCwXVvE2OOSpDZ58hR+59aFNwYDyjQgKk3auukd7pcegmE2CzPCa0bJ0ZsRAcKkCTJrWo5iDzNhMBWRyaMOv5zWSrthlf7G128qvIlpMT0YNY+n/FaOHE73uLrS/g7swl3/qH/BGFG2Hu4RlL48eb3lLKqTt2xKHdCs6Cd4RMfJPYnzgvI4BNrFUKsjkcu+WD4OO2A27Pq1n50cMchmcaXadJhGrOqH5YmHdOCj5NSHzJYrsW0HPlpuAx/ECMeIZYDh6RMqaFM2DXzdKX9NmmyqzJ3o/0lkk/N97gfVRLW5hA29yeAwaCViZNCP8iC9aO0q9fQojoa7NQnAtw==";
    static readonly string[] Permissions = ["LAUNCH", "LAUNCH_WEBAPP", "APP_TO_APP", "CLOSE", "TEST_OPEN", "TEST_PROTECTED", "CONTROL_AUDIO", "CONTROL_DISPLAY", "CONTROL_INPUT_JOYSTICK", "CONTROL_INPUT_MEDIA_RECORDING", "CONTROL_INPUT_MEDIA_PLAYBACK", "CONTROL_INPUT_TV", "CONTROL_POWER", "CONTROL_TV_SCREEN", "READ_APP_STATUS", "READ_CURRENT_CHANNEL", "READ_INPUT_DEVICE_LIST", "READ_NETWORK_STATE", "READ_RUNNING_APPS", "READ_TV_CHANNEL_LIST", "WRITE_NOTIFICATION_TOAST", "READ_POWER_STATE", "READ_COUNTRY_INFO", "CONTROL_INPUT_TEXT", "CONTROL_MOUSE_AND_KEYBOARD", "READ_INSTALLED_APPS", "READ_SETTINGS"];
    static readonly string[] SignedPermissions = ["TEST_SECURE", "CONTROL_INPUT_TEXT", "CONTROL_MOUSE_AND_KEYBOARD", "READ_INSTALLED_APPS", "READ_LGE_SDX", "READ_NOTIFICATIONS", "SEARCH", "WRITE_SETTINGS", "WRITE_NOTIFICATION_ALERT", "CONTROL_POWER", "READ_CURRENT_CHANNEL", "READ_RUNNING_APPS", "READ_UPDATE_INFO", "UPDATE_FROM_REMOTE_APP", "READ_LGE_TV_INPUT_EVENTS", "READ_TV_CURRENT_TIME"];

    WsChannel? ws, pointer;
    CancellationTokenSource? loop;
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode>> pending = new();
    int nextId;
    bool playing;

    public string Name => name;
    string KeyKey => $"webos:{address}";

    internal static JsonObject Manifest(bool signed)
    {
        static JsonArray Arr(IEnumerable<string> s) => new(s.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        var m = new JsonObject { ["appVersion"] = "1.1", ["manifestVersion"] = 1 };
        if (signed)
        {
            m["permissions"] = Arr(Permissions);
            m["signatures"] = new JsonArray(new JsonObject { ["signature"] = Signature, ["signatureVersion"] = 1 });
            m["signed"] = new JsonObject
            {
                ["appId"] = "com.lge.test",
                ["created"] = "20140509",
                ["localizedAppNames"] = new JsonObject { [""] = "LG Remote App", ["ko-KR"] = "리모컨 앱", ["zxx-XX"] = "ЛГ Rэмotэ AПП" },
                ["localizedVendorNames"] = new JsonObject { [""] = "LG Electronics" },
                ["permissions"] = Arr(SignedPermissions),
                ["serial"] = "2f930e2d2cfe083771f68e4fe7bb07",
                ["vendorId"] = "com.lge",
            };
        }
        else m["permissions"] = Arr(Permissions.Concat(SignedPermissions).Distinct().Order(StringComparer.Ordinal));
        return m;
    }

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        Exception? last = null;
        foreach (var url in new[] { $"wss://{address}:{wssPort}/", $"ws://{address}:{wsPort}/" })
        {
            try { ws = await WsChannel.ConnectAsync(new Uri(url), ct); break; }
            catch (Exception e) when (!ct.IsCancellationRequested) { last = e; }
        }
        if (ws is null) throw new InvalidOperationException($"{name} didn't accept a remote connection: {last?.Message}", last);

        await ws.SendAsync(new JsonObject { ["id"] = "hello", ["type"] = "hello", ["payload"] = new JsonObject() }.ToJsonString(), ct);
        await ws.SendAsync(Request("get_sys_info", "system/getSystemInfo", null), ct);
        // Signed manifest, then unsigned; a stored key the TV no longer accepts is dropped for a fresh prompt.
        var attempts = (store.Get(KeyKey) is not null ? new[] { (true, true), (false, true) } : [])
            .Concat([(true, false), (false, false)]).ToList();
        for (int i = 0; ; i++)
        {
            var (signed, withKey) = attempts[i];
            var payload = new JsonObject { ["forcePairing"] = false, ["manifest"] = Manifest(signed), ["pairingType"] = "PROMPT" };
            if (withKey && store.Get(KeyKey) is { } key) payload["client-key"] = key;
            await ws.SendAsync(new JsonObject { ["type"] = "register", ["id"] = "register_0", ["payload"] = payload }.ToJsonString(), ct);
            if (await AwaitRegistered(ct)) break;
            if (i == attempts.Count - 1) throw new InvalidOperationException($"{name} refused the pairing");
            if (withKey && !attempts[i + 1].Item2) store.Set(KeyKey, null);
        }
        loop = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoop(ws, loop.Token));
        var sock = await RequestAsync("com.webos.service.networkinput/getPointerInputSocket", null, ct);
        var path = sock?["socketPath"]?.GetValue<string>() ?? throw new InvalidOperationException("no pointer socket");
        pointer = await WsChannel.ConnectAsync(new Uri(path), ct);
    }

    /// <summary>True once registered (the TV may first answer with a prompt notice and wait up to two minutes);
    /// false when the TV rejects the manifest.</summary>
    async Task<bool> AwaitRegistered(CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(130));
        while (await ws!.ReceiveAsync(t.Token) is { } msg)
        {
            var n = JsonNode.Parse(msg);
            if (n?["id"]?.ToString() != "register_0") continue;
            switch (n["type"]?.GetValue<string>())
            {
                case "registered":
                    if (n["payload"]?["client-key"]?.ToString() is { Length: > 0 } key) store.Set(KeyKey, key);
                    return true;
                case "error":
                    return false;
            }
        }
        throw new InvalidOperationException("the TV closed the connection during pairing");
    }

    async Task ReadLoop(WsChannel c, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && await c.ReceiveAsync(ct) is { } msg)
            {
                var n = JsonNode.Parse(msg);
                if (n?["id"]?.ToString() is { } id && pending.TryRemove(id, out var tcs))
                {
                    if (n["type"]?.GetValue<string>() == "error") tcs.TrySetException(new InvalidOperationException($"{name}: {n["error"]}"));
                    else tcs.TrySetResult(n["payload"] ?? new JsonObject());
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException) { Log.W($"{name}: remote connection lost: {e.Message}"); }
        foreach (var p in pending.Values) p.TrySetCanceled();
    }

    static string Request(string id, string uri, JsonObject? payload) =>
        new JsonObject { ["id"] = id, ["type"] = "request", ["uri"] = "ssap://" + uri, ["payload"] = payload ?? new JsonObject() }.ToJsonString();

    async Task<JsonNode?> RequestAsync(string uri, JsonObject? payload, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref nextId).ToString();
        var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        await (ws ?? throw new InvalidOperationException($"not connected to {name}")).SendAsync(Request(id, uri, payload), ct);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        await using var _ = t.Token.Register(() => tcs.TrySetCanceled());
        return await tcs.Task;
    }

    Task Pointer(string frame, CancellationToken ct) =>
        (pointer ?? throw new InvalidOperationException($"not connected to {name}")).SendAsync(frame, ct);

    internal static string Button(string b) => $"type:button\nname:{b}\n\n";

    public async Task KeyAsync(RemoteKey key, CancellationToken ct = default)
    {
        switch (key)
        {
            case RemoteKey.VolumeUp: await RequestAsync("audio/volumeUp", null, ct); return;
            case RemoteKey.VolumeDown: await RequestAsync("audio/volumeDown", null, ct); return;
            case RemoteKey.Power: await ws!.SendAsync(Request("off", "system/turnOff", null), ct); return;
            case RemoteKey.PlayPause:
                playing = !playing;
                await RequestAsync(playing ? "media.controls/play" : "media.controls/pause", null, ct);
                return;
            case RemoteKey.Delete: await RequestAsync("com.webos.service.ime/deleteCharacters", new JsonObject { ["count"] = 1 }, ct); return;
            case RemoteKey.Enter: await RequestAsync("com.webos.service.ime/sendEnterKey", null, ct); return;
        }
        await Pointer(Button(key switch
        {
            RemoteKey.Up => "UP", RemoteKey.Down => "DOWN", RemoteKey.Left => "LEFT", RemoteKey.Right => "RIGHT",
            RemoteKey.Back => "BACK", RemoteKey.Home => "HOME", RemoteKey.Menu => "MENU", RemoteKey.Mute => "MUTE",
            _ => "ENTER",
        }), ct);
    }

    public async Task TextAsync(string text, CancellationToken ct = default) =>
        await RequestAsync("com.webos.service.ime/insertText", new JsonObject { ["text"] = text, ["replace"] = 0 }, ct);

    public Task MoveAsync(int dx, int dy, CancellationToken ct = default) => Pointer($"type:move\ndx:{dx}\ndy:{dy}\ndown:0\n\n", ct);
    public Task ClickAsync(CancellationToken ct = default) => Pointer("type:click\n\n", ct);
    public Task ScrollAsync(int dx, int dy, CancellationToken ct = default) => Pointer($"type:scroll\ndx:{dx}\ndy:{dy}\n\n", ct);

    public async ValueTask DisposeAsync()
    {
        loop?.Cancel();
        if (pointer is not null) await pointer.DisposeAsync();
        if (ws is not null) await ws.DisposeAsync();
        pointer = ws = null;
    }
}
