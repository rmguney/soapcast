using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Soapcast;
using Xunit;

public class KodiTests
{
    [Fact]
    public async Task PlayAddSubtitlePauseSeekStatusStop()
    {
        var calls = new List<JsonNode>();
        string? auth = null;
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        var active = false;
        JsonNode SetActive(bool a) { active = a; return "OK"; }
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync();
                var ns = c.GetStream();
                var buf = new byte[65536];
                int n = 0;
                string req;
                while (true)
                {
                    n += await ns.ReadAsync(buf.AsMemory(n));
                    req = Encoding.UTF8.GetString(buf, 0, n);
                    var h = req.IndexOf("\r\n\r\n");
                    if (h < 0) continue;
                    var len = int.Parse(req.Split("\r\n").First(x => x.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1]);
                    if (Encoding.UTF8.GetByteCount(req) - h - 4 >= len) break;
                }
                auth = req.Split("\r\n").FirstOrDefault(x => x.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
                var body = JsonNode.Parse(req[(req.IndexOf("\r\n\r\n") + 4)..])!;
                lock (calls) calls.Add(body);
                var method = body["method"]!.GetValue<string>();
                JsonNode? result = method switch
                {
                    "Player.Open" => SetActive(true),
                    "Player.GetActivePlayers" => active ? new JsonArray(new JsonObject { ["playerid"] = 1, ["type"] = "video" }) : new JsonArray(),
                    "Player.GetProperties" => new JsonObject
                    {
                        ["speed"] = 1,
                        ["time"] = new JsonObject { ["hours"] = 0, ["minutes"] = 14, ["seconds"] = 33, ["milliseconds"] = 0 },
                        ["totaltime"] = new JsonObject { ["hours"] = 1, ["minutes"] = 36, ["seconds"] = 36, ["milliseconds"] = 0 },
                    },
                    "Player.Stop" => SetActive(false),
                    "JSONRPC.Ping" => "pong",
                    _ => "OK",
                };
                var resp = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = body["id"]!.GetValue<int>(), ["result"] = result }.ToJsonString();
                var bytes = Encoding.UTF8.GetBytes(resp);
                await ns.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                await ns.WriteAsync(bytes);
            }
        });

        using var http = new HttpClient();
        var k = new KodiTarget(new KodiHost("Stub", "127.0.0.1", port, "kodi", "secret"), http);
        Assert.True(await k.PingAsync());
        Assert.Equal("Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("kodi:secret")), auth);

        await k.PlayAsync(new PlayRequest(new Uri("http://192.0.2.2:39380/tok/v"), "video/x-matroska", false, "T",
            new Uri("http://192.0.2.2:39380/tok/s.vtt"), new Uri("http://192.0.2.2:39380/tok/s.srt"), "tur", null, TimeSpan.FromMinutes(14)));
        await k.PauseAsync();
        await k.ResumeAsync();
        await k.SeekAsync(TimeSpan.FromSeconds(3725.5));
        var st = await k.StatusAsync();
        await k.StopAsync();

        JsonNode Call(string m) { lock (calls) return calls.Last(c => c["method"]!.GetValue<string>() == m); }
        var open = Call("Player.Open")["params"]!;
        Assert.Equal("http://192.0.2.2:39380/tok/v", open["item"]!["file"]!.GetValue<string>());
        Assert.Equal(14, open["options"]!["resume"]!["minutes"]!.GetValue<int>());
        Assert.Equal("http://192.0.2.2:39380/tok/s.srt", Call("Player.AddSubtitle")["params"]!["subtitle"]!.GetValue<string>());
        var pp = calls.Where(c => c["method"]!.GetValue<string>() == "Player.PlayPause").Select(c => c["params"]!["play"]!.GetValue<bool>()).ToList();
        Assert.Equal([false, true], pp);
        var seek = Call("Player.Seek")["params"]!["value"]!["time"]!;
        Assert.Equal(1, seek["hours"]!.GetValue<int>());
        Assert.Equal(2, seek["minutes"]!.GetValue<int>());
        Assert.Equal(5, seek["seconds"]!.GetValue<int>());
        Assert.Equal(500, seek["milliseconds"]!.GetValue<int>());
        Assert.Equal("Playing", st!.State);
        Assert.Equal(new TimeSpan(0, 14, 33), st.Position);
        Assert.Equal(new TimeSpan(1, 36, 36), st.Duration);
        Assert.Equal(1, Call("Player.Stop")["params"]!["playerid"]!.GetValue<int>());
        l.Stop();
    }
}
