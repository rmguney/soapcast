namespace Soapcast.Remote;

/// <summary>Roku's External Control Protocol: <c>POST /keypress/{key}</c>, and text as one <c>Lit_</c> key per
/// character.</summary>
public sealed class RokuRemote(RokuDevice device, HttpClient http) : IRemote
{
    public string Name => device.Name;

    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    static string Key(RemoteKey k) => k switch
    {
        RemoteKey.Up => "Up", RemoteKey.Down => "Down", RemoteKey.Left => "Left", RemoteKey.Right => "Right",
        RemoteKey.Ok => "Select", RemoteKey.Back => "Back", RemoteKey.Home => "Home", RemoteKey.Menu => "Info",
        RemoteKey.PlayPause => "Play", RemoteKey.VolumeUp => "VolumeUp", RemoteKey.VolumeDown => "VolumeDown",
        RemoteKey.Mute => "VolumeMute", RemoteKey.Power => "PowerOff", RemoteKey.Delete => "Backspace",
        _ => "Enter",
    };

    Task Press(string key, CancellationToken ct) => Post($"keypress/{key}", ct);

    async Task Post(string path, CancellationToken ct)
    {
        using var resp = await http.PostAsync(new Uri($"http://{device.Address}:{device.Port}/{path}"), null, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"{device.Name} refused the command (HTTP {(int)resp.StatusCode}); check that the TV allows network control");
    }

    public Task KeyAsync(RemoteKey key, CancellationToken ct = default) => Press(Key(key), ct);

    public Task TextAsync(string text, CancellationToken ct = default) =>
        TypeByKeys.SendAsync(text, async c => { await Press("Lit_" + Literal(c), ct); return true; });

    /// <summary>Form-style encoding (space as +), as the reference ECP clients send characters.</summary>
    internal static string Literal(char c) => c == ' ' ? "+" : Uri.EscapeDataString(c.ToString());

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Kodi's JSON-RPC Input and Application methods, over the same web server used for playback.</summary>
public sealed class KodiRemote(KodiHost host, HttpClient http) : IRemote
{
    readonly KodiTarget rpc = new(host, http);

    public string Name => host.Name;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (!await rpc.PingAsync(ct)) throw new InvalidOperationException($"{host.Name} didn't answer (check the address and login)");
    }

    public async Task KeyAsync(RemoteKey key, CancellationToken ct = default)
    {
        switch (key)
        {
            case RemoteKey.VolumeUp: await rpc.Call("Application.SetVolume", new() { ["volume"] = "increment" }, ct); return;
            case RemoteKey.VolumeDown: await rpc.Call("Application.SetVolume", new() { ["volume"] = "decrement" }, ct); return;
            case RemoteKey.Mute: await rpc.Call("Application.SetMute", new() { ["mute"] = "toggle" }, ct); return;
            case RemoteKey.PlayPause:
                if (await rpc.PlayerId() is int p) await rpc.Call("Player.PlayPause", new() { ["playerid"] = p, ["play"] = "toggle" }, ct);
                return;
            case RemoteKey.Power or RemoteKey.Delete:
                Log.W($"Kodi has no {key} key");
                return;
        }
        var method = key switch
        {
            RemoteKey.Up => "Input.Up", RemoteKey.Down => "Input.Down", RemoteKey.Left => "Input.Left",
            RemoteKey.Right => "Input.Right", RemoteKey.Back => "Input.Back", RemoteKey.Home => "Input.Home",
            RemoteKey.Menu => "Input.ContextMenu",
            _ => "Input.Select",
        };
        await rpc.Call(method, null, ct);
    }

    public async Task TextAsync(string text, CancellationToken ct = default) =>
        await rpc.Call("Input.SendText", new() { ["text"] = text, ["done"] = true }, ct);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
