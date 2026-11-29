using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Soapcast;
using Soapcast.Remote;
using Xunit;
using Xunit.Abstractions;

sealed class MemStore : ISecretStore
{
    public readonly Dictionary<string, string> D = [];
    public string? Get(string key) => D.GetValueOrDefault(key);
    public void Set(string key, string? value) { if (value is null) D.Remove(key); else D[key] = value; }
}

static class Net
{
    // Annex B units SPS, PPS, IDR, then slices, with both start code lengths; the payloads never form 00 00 01.
    public static byte[] ScreenSample()
    {
        var o = new List<byte>();
        void Unit(byte[] start, byte header, int len) { o.AddRange(start); o.Add(header); for (var i = 0; i < len; i++) o.Add((byte)(0x11 + i % 0xee)); }
        Unit([0, 0, 0, 1], 0x67, 12);
        Unit([0, 0, 0, 1], 0x68, 4);
        Unit([0, 0, 1], 0x65, 900);
        for (var n = 0; n < 6; n++) Unit([0, 0, 1], 0x41, 40 + n);
        return [.. o];
    }

    public static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    public static HttpListener Ws(int port, Func<string, WebSocket, Task> handler)
    {
        var l = new HttpListener();
        l.Prefixes.Add($"http://localhost:{port}/");
        l.Start();
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await l.GetContextAsync(); } catch { break; }
                if (!ctx.Request.IsWebSocketRequest) { ctx.Response.StatusCode = 400; ctx.Response.Close(); continue; }
                var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                _ = Task.Run(() => handler(ctx.Request.Url!.PathAndQuery, ws));
            }
        });
        return l;
    }

    public static TcpListener Wss(int port, X509Certificate2 cert, Func<string, WebSocket, Task> handler)
    {
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(); } catch { break; }
                _ = Task.Run(async () =>
                {
                    var ssl = new SslStream(c.GetStream(), false);
                    await ssl.AuthenticateAsServerAsync(cert);
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n") && await ssl.ReadAsync(one) == 1) head.Append((char)one[0]);
                    var lines = head.ToString().Split("\r\n");
                    var path = lines[0].Split(' ')[1];
                    var key = lines.First(x => x.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
                    var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
                    var ws = WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions { IsServer = true });
                    await handler(path, ws);
                });
            }
        });
        return l;
    }

    public static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=stub-tv", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pkcs12), null);
    }

    public static async Task<string?> Recv(WebSocket ws)
    {
        var buf = new byte[65536];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, CancellationToken.None);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    public static Task Send(WebSocket ws, string s) => ws.SendAsync(Encoding.UTF8.GetBytes(s), WebSocketMessageType.Text, true, CancellationToken.None);
}

public class AdbTests(ITestOutputHelper o)
{
    [Fact]
    public void PublicKeyMatchesAdbsOwnEncoding()
    {
        // The PC's adb key pair is the reference: our encoding of its public half must equal what adb wrote.
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android");
        var priv = Path.Combine(dir, "adbkey");
        if (!File.Exists(priv)) { o.WriteLine("no adbkey on this machine: skipped"); return; }
        using var rsa = RSA.Create();
        rsa.ImportFromPem(File.ReadAllText(priv));
        var ours = Encoding.UTF8.GetString(AdbClient.PublicKeyPayload(rsa, "x@y")).Split(' ')[0];
        var adbs = File.ReadAllText(priv + ".pub").Split(' ')[0];
        Assert.Equal(adbs, ours);
    }

    [Fact]
    public void SplitsTheScreenStream()
    {
        var data = Net.ScreenSample();
        var split = new AnnexB();
        var nals = split.Push(data).ToList();
        nals.Add(split.Flush()!);
        Assert.Equal(data, nals.SelectMany(n => n).ToArray());
        var types = nals.Select(n => n[(n[2] == 0 ? 4 : 3)] & 0x1f).ToList();
        Assert.Equal([7, 8, 5], types.Take(3));
        Assert.Contains(1, types);
    }

    // Authenticates like a device that doesn't know the key yet: signature, then public key.
    sealed class StubAdbd
    {
        public readonly TcpListener L = new(IPAddress.Loopback, 0);
        public readonly List<string> ShellInput = [];
        public readonly List<string> Opened = [];
        public bool SignatureVerified;
        public byte[] Screen = [];
        public int Port => ((IPEndPoint)L.LocalEndpoint).Port;

        public StubAdbd() { L.Start(); _ = Task.Run(Serve); }

        static async Task<(uint Cmd, uint A0, uint A1, byte[] Data)> Read(NetworkStream ns)
        {
            var h = new byte[24];
            await ns.ReadExactlyAsync(h);
            var len = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(12));
            var d = new byte[len];
            await ns.ReadExactlyAsync(d);
            uint sum = 0;
            foreach (var b in d) sum += b;
            Assert.Equal(sum, BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(16)));
            return (BinaryPrimitives.ReadUInt32LittleEndian(h), BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4)), BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(8)), d);
        }

        static Task Write(NetworkStream ns, uint cmd, uint a0, uint a1, byte[]? d = null) => ns.WriteAsync(AdbClient.Encode(cmd, a0, a1, d ?? [])).AsTask();

        async Task Serve()
        {
            using var c = await L.AcceptTcpClientAsync();
            var ns = c.GetStream();
            var m = await Read(ns);
            Assert.Equal(AdbClient.Cnxn, m.Cmd);
            var token = RandomNumberGenerator.GetBytes(20);
            await Write(ns, AdbClient.Auth, 1, 0, token);
            var sig = (await Read(ns)).Data;
            await Write(ns, AdbClient.Auth, 1, 0, token);
            var pub = await Read(ns);
            Assert.Equal(3u, pub.A0);
            Assert.Equal(0, pub.Data[^1]);
            var b64 = Encoding.UTF8.GetString(pub.Data).TrimEnd('\0').Split(' ')[0];
            var key = Convert.FromBase64String(b64);
            var n = new BigInteger(key.AsSpan(8, 256), isUnsigned: true, isBigEndian: false);
            var e = BinaryPrimitives.ReadUInt32LittleEndian(key.AsSpan(8 + 512));
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = n.ToByteArray(true, true), Exponent = new BigInteger(e).ToByteArray(true, true) });
            SignatureVerified = rsa.VerifyHash(token, sig, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);
            await Write(ns, AdbClient.Cnxn, 0x01000000, 4096, Encoding.UTF8.GetBytes("device::ro.product.name=stub;\0"));

            uint nextRemote = 100;
            var shells = new HashSet<uint>();
            while (true)
            {
                (uint Cmd, uint A0, uint A1, byte[] Data) msg;
                try { msg = await Read(ns); } catch { return; }
                if (msg.Cmd == AdbClient.Open)
                {
                    var dest = Encoding.UTF8.GetString(msg.Data).TrimEnd('\0');
                    lock (Opened) Opened.Add(dest);
                    var remote = nextRemote++;
                    await Write(ns, AdbClient.Okay, remote, msg.A0);
                    if (dest == "shell:") { shells.Add(msg.A0); continue; }
                    var output = dest == "exec:wm size" ? Encoding.UTF8.GetBytes("Physical size: 1920x1080\nOverride size: 1280x720\n")
                        : dest.Contains("screenrecord") ? Screen : [];
                    for (int off = 0; off < output.Length; off += 4096)
                    {
                        await Write(ns, AdbClient.Wrte, remote, msg.A0, output[off..Math.Min(output.Length, off + 4096)]);
                        var ok = await Read(ns);
                        Assert.Equal(AdbClient.Okay, ok.Cmd);
                    }
                    await Write(ns, AdbClient.Clse, remote, msg.A0);
                }
                else if (msg.Cmd == AdbClient.Wrte && shells.Contains(msg.A0))
                {
                    lock (ShellInput) ShellInput.Add(Encoding.UTF8.GetString(msg.Data));
                    await Write(ns, AdbClient.Okay, msg.A1, msg.A0);
                }
            }
        }
    }

    [Fact]
    public async Task ControlsAndStreamsThroughAStubDevice()
    {
        var stub = new StubAdbd { Screen = Net.ScreenSample() };
        var store = new MemStore();
        await using var r = new AdbRemote("Stub", "127.0.0.1", store, stub.Port);
        await r.ConnectAsync();
        Assert.True(stub.SignatureVerified);
        Assert.True(store.D.ContainsKey("adb:key"));
        Assert.Equal((1280, 720), r.ScreenSize);
        await r.KeyAsync(RemoteKey.Up);
        await r.TextAsync("hi there");
        await r.TapAsync(10, 20);
        await r.SwipeAsync(1, 2, 3, 4, TimeSpan.FromMilliseconds(250));
        using var screen = await r.OpenScreenAsync(1280, 720);
        using var ms = new MemoryStream();
        await screen.CopyToAsync(ms);
        Assert.Equal(stub.Screen, ms.ToArray());
        await Task.Delay(200);
        var typed = string.Concat(stub.ShellInput);
        Assert.Contains("input keyevent 19\n", typed);
        Assert.Contains("input text 'hi%sthere'\n", typed);
        Assert.Contains("input tap 10 20\n", typed);
        Assert.Contains("input swipe 1 2 3 4 250\n", typed);
        Assert.Contains("pkill -f '[b]it-rate 4000017'\n", typed);
        Assert.Contains(stub.Opened, d => d.Contains("screenrecord --output-format=h264 --size 1280x720"));
    }

    [Fact]
    public void QuietStreamStillShowsItsLastUnit()
    {
        var data = Net.ScreenSample();
        var split = new AnnexB();
        var units = split.Push(data).ToList();
        var last = split.Flush();
        Assert.NotNull(last);
        Assert.Equal(data, units.SelectMany(u => u).Concat(last!).ToArray());
        Assert.Null(split.Flush());
    }

    [Fact]
    public void ShellTextIsQuoted() => Assert.Equal("'it'\\''s%sok'", AdbRemote.ShellText("it's oké"));
}

public class TvRemoteTests
{
    [Fact]
    public async Task TizenPairsKeepsTokenAndSends()
    {
        var port = Net.FreePort();
        var got = new List<string>();
        string? path = null;
        using var l = Net.Ws(port, async (p, ws) =>
        {
            path = p;
            await Net.Send(ws, """{"event":"ms.channel.connect","data":{"token":"T123"}}""");
            while (await Net.Recv(ws) is { } m) lock (got) got.Add(m);
        });
        var store = new MemStore();
        await using var r = new TizenRemote("TV", "localhost", store, "Soapcast", port, Net.FreePort());
        await r.ConnectAsync();
        Assert.Equal("T123", store.Get("tizen:localhost"));
        Assert.Equal("/api/v2/channels/samsung.remote.control?name=U29hcGNhc3Q=", path);
        await r.KeyAsync(RemoteKey.Up);
        await r.TextAsync("hé");
        await Task.Delay(300);
        var key = JsonNode.Parse(got[0])!;
        Assert.Equal("ms.remote.control", key["method"]!.ToString());
        Assert.Equal("KEY_UP", key["params"]!["DataOfCmd"]!.ToString());
        Assert.Equal("SendRemoteKey", key["params"]!["TypeOfRemote"]!.ToString());
        Assert.Equal("ms.channel.emit", JsonNode.Parse(got[1])!["method"]!.ToString());
        var text = JsonNode.Parse(got[2])!["params"]!;
        Assert.Equal("SendInputString", text["TypeOfRemote"]!.ToString());
        Assert.Equal("hé", Encoding.UTF8.GetString(Convert.FromBase64String(text["Cmd"]!.ToString())));
        Assert.Equal("SendInputEnd", JsonNode.Parse(got[3])!["params"]!["TypeOfRemote"]!.ToString());
    }

    [Fact]
    public async Task TizenUsesTlsAndItsStoredToken()
    {
        using var cert = Net.SelfSigned();
        var wss = Net.FreePort();
        string? path = null;
        var got = new List<string>();
        var l = Net.Wss(wss, cert, async (p, ws) =>
        {
            path = p;
            await Net.Send(ws, """{"event":"ms.channel.connect","data":{"token":"T2"}}""");
            while (await Net.Recv(ws) is { } m) lock (got) got.Add(m);
        });
        var store = new MemStore();
        store.Set("tizen:127.0.0.1", "T1");
        await using (var r = new TizenRemote("TV", "127.0.0.1", store, "Soapcast", Net.FreePort(), wss))
        {
            await r.ConnectAsync();
            await r.KeyAsync(RemoteKey.Back);
            await Task.Delay(200);
        }
        l.Stop();
        Assert.EndsWith("&token=T1", path);
        Assert.Equal("T2", store.Get("tizen:127.0.0.1"));
        Assert.Contains("KEY_RETURN", got[0]);
    }

    [Fact]
    public async Task TizenDeclinedIsReported()
    {
        var port = Net.FreePort();
        using var l = Net.Ws(port, async (_, ws) => { await Net.Send(ws, """{"event":"ms.channel.unauthorized"}"""); await Net.Recv(ws); });
        var store = new MemStore();
        store.Set("tizen:localhost", "old");
        await using var r = new TizenRemote("TV", "localhost", store, "Soapcast", port, Net.FreePort());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => r.ConnectAsync());
        Assert.Null(store.Get("tizen:localhost"));
    }

    [Fact]
    public async Task WebOsDropsAStaleKeyAndPairsAgain()
    {
        var port = Net.FreePort();
        var seen = new List<(bool Signed, string? Key)>();
        using var l = Net.Ws(port, async (p, ws) =>
        {
            if (p == "/pointer") { while (await Net.Recv(ws) is not null) { } return; }
            while (await Net.Recv(ws) is { } m)
            {
                var n = JsonNode.Parse(m)!;
                if (n["type"]!.ToString() == "register")
                {
                    var key = n["payload"]!["client-key"]?.ToString();
                    lock (seen) seen.Add((n["payload"]!["manifest"]!["signed"] is not null, key));
                    if (key is not null) { await Net.Send(ws, """{"type":"error","id":"register_0","error":"bad key"}"""); continue; }
                    await Net.Send(ws, """{"type":"registered","id":"register_0","payload":{"client-key":"NEW"}}""");
                }
                else if (n["type"]!.ToString() == "request")
                    await Net.Send(ws, $$$"""{"type":"response","id":"{{{n["id"]}}}","payload":{"socketPath":"ws://localhost:{{{port}}}/pointer","returnValue":true}}""");
            }
        });
        var store = new MemStore();
        store.Set("webos:localhost", "STALE");
        await using var r = new WebOsRemote("TV", "localhost", store, port, Net.FreePort());
        await r.ConnectAsync();
        Assert.Equal([(true, "STALE"), (false, "STALE"), (true, null)], seen);
        Assert.Equal("NEW", store.Get("webos:localhost"));
    }

    [Fact]
    public async Task WebOsFallsBackToUnsignedPairsAndUsesThePointerSocket()
    {
        var port = Net.FreePort();
        var requests = new List<JsonNode>();
        var pointer = new List<string>();
        int registers = 0;
        using var l = Net.Ws(port, async (p, ws) =>
        {
            if (p == "/pointer") { while (await Net.Recv(ws) is { } f) lock (pointer) pointer.Add(f); return; }
            while (await Net.Recv(ws) is { } m)
            {
                var n = JsonNode.Parse(m)!;
                var type = n["type"]!.ToString();
                if (type == "register")
                {
                    registers++;
                    if (n["payload"]!["manifest"]!["signed"] is not null) { await Net.Send(ws, """{"type":"error","id":"register_0","error":"bad signature"}"""); continue; }
                    await Net.Send(ws, """{"type":"response","id":"register_0","payload":{"pairingType":"PROMPT"}}""");
                    await Net.Send(ws, """{"type":"registered","id":"register_0","payload":{"client-key":"K1"}}""");
                }
                else if (type == "request")
                {
                    lock (requests) requests.Add(n);
                    var payload = n["uri"]!.ToString().EndsWith("getPointerInputSocket")
                        ? $$"""{"socketPath":"ws://localhost:{{port}}/pointer","returnValue":true}""" : """{"returnValue":true}""";
                    await Net.Send(ws, $$"""{"type":"response","id":"{{n["id"]}}","payload":{{payload}}}""");
                }
            }
        });
        var store = new MemStore();
        await using var r = new WebOsRemote("TV", "localhost", store, port, Net.FreePort());
        await r.ConnectAsync();
        Assert.Equal(2, registers);
        Assert.Equal("K1", store.Get("webos:localhost"));
        await r.KeyAsync(RemoteKey.Up);
        await r.MoveAsync(3, -2);
        await r.ClickAsync();
        await r.TextAsync("hello");
        await r.KeyAsync(RemoteKey.VolumeUp);
        await Task.Delay(300);
        Assert.Equal(["type:button\nname:UP\n\n", "type:move\ndx:3\ndy:-2\ndown:0\n\n", "type:click\n\n"], pointer);
        Assert.Contains(requests, n => n["uri"]!.ToString() == "ssap://com.webos.service.ime/insertText" && n["payload"]!["text"]!.ToString() == "hello");
        Assert.Contains(requests, n => n["uri"]!.ToString() == "ssap://audio/volumeUp");
    }

    [Fact]
    public void UnsignedManifestMergesPermissions()
    {
        var m = WebOsRemote.Manifest(false);
        Assert.Null(m["signed"]);
        var perms = m["permissions"]!.AsArray().Select(x => x!.ToString()).ToList();
        Assert.Contains("CONTROL_MOUSE_AND_KEYBOARD", perms);
        Assert.Contains("TEST_SECURE", perms);
        Assert.Equal(perms.Distinct().Count(), perms.Count);
    }

    [Fact]
    public async Task RokuSendsKeysAndLiteralText()
    {
        var port = Net.FreePort();
        var paths = new List<string>();
        var l = new HttpListener();
        l.Prefixes.Add($"http://localhost:{port}/");
        l.Start();
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                try { var c = await l.GetContextAsync(); lock (paths) paths.Add(c.Request.HttpMethod + " " + c.Request.RawUrl); c.Response.Close(); }
                catch { break; }
            }
        });
        using var http = new HttpClient();
        await using var r = new RokuRemote(new RokuDevice("Roku", "localhost", port), http);
        await r.KeyAsync(RemoteKey.Ok);
        await r.KeyAsync(RemoteKey.Mute);
        await r.TextAsync("a b");
        l.Stop();
        Assert.Equal(["POST /keypress/Select", "POST /keypress/VolumeMute", "POST /keypress/Lit_a", "POST /keypress/Lit_+", "POST /keypress/Lit_b"], paths);
    }

    [Fact]
    public async Task RokuConnectChecksTheTvIsThere()
    {
        using var http = new HttpClient();
        await using var none = new RokuRemote(new RokuDevice("Roku", "localhost", Net.FreePort()), http);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => none.ConnectAsync());
        var port = Net.FreePort();
        var l = new HttpListener();
        l.Prefixes.Add($"http://localhost:{port}/");
        l.Start();
        string? asked = null;
        _ = Task.Run(async () => { var c = await l.GetContextAsync(); asked = c.Request.RawUrl; c.Response.Close(); });
        await using var r = new RokuRemote(new RokuDevice("Roku", "localhost", port), http);
        await r.ConnectAsync();
        l.Stop();
        Assert.Equal("/query/device-info", asked);
    }

    [Fact]
    public async Task KodiSendsInputAndVolume()
    {
        var port = Net.FreePort();
        var calls = new List<JsonNode>();
        var l = new HttpListener();
        l.Prefixes.Add($"http://localhost:{port}/");
        l.Start();
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                try
                {
                    var c = await l.GetContextAsync();
                    var body = JsonNode.Parse(await new StreamReader(c.Request.InputStream).ReadToEndAsync())!;
                    lock (calls) calls.Add(body);
                    var result = body["method"]!.ToString() == "JSONRPC.Ping" ? "\"pong\"" : "\"OK\"";
                    var bytes = Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{body["id"]}},"result":{{result}}}""");
                    c.Response.ContentType = "application/json";
                    await c.Response.OutputStream.WriteAsync(bytes);
                    c.Response.Close();
                }
                catch { break; }
            }
        });
        using var http = new HttpClient();
        await using var r = new KodiRemote(new KodiHost("Kodi", "localhost", port), http);
        await r.ConnectAsync();
        await r.KeyAsync(RemoteKey.Up);
        await r.KeyAsync(RemoteKey.VolumeDown);
        await r.TextAsync("abc");
        l.Stop();
        Assert.Equal(["JSONRPC.Ping", "Input.Up", "Application.SetVolume", "Input.SendText"], calls.Select(c => c["method"]!.ToString()));
        Assert.Equal("decrement", calls[2]["params"]!["volume"]!.ToString());
        Assert.Equal("abc", calls[3]["params"]!["text"]!.ToString());
    }

    [Fact]
    public void CatalogSuggestsByWhatDiscoveryRead()
    {
        using var http = new HttpClient();
        var tizen = new DlnaTarget(new DlnaDevice("A", "192.0.2.5", new Uri("http://192.0.2.5/ctl"), "u1", "Samsung Electronics"), http);
        var webos = new DlnaTarget(new DlnaDevice("B", "192.0.2.6", new Uri("http://192.0.2.6/ctl"), "u2", "LG Electronics."), http);
        var plain = new DlnaTarget(new DlnaDevice("C", "192.0.2.7", new Uri("http://192.0.2.7/ctl"), "u3", "Other"), http);
        var roku = new RokuTarget(new RokuDevice("R", "192.0.2.8", 8060), http);
        var opts = RemoteCatalog.For([tizen, webos, plain, roku]);
        Assert.Equal([RemoteKind.Tizen, RemoteKind.WebOs, RemoteKind.Roku], opts.Select(x => x.Kind));
    }
}

public class AtvRemoteTests
{
    static X509Certificate2 ServerCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=stub-tv", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pkcs12), null);
    }

    static byte[] Frame(byte[] body) { var ms = new MemoryStream(); Varint(ms, (ulong)body.Length); ms.Write(body); return ms.ToArray(); }
    static void Varint(Stream s, ulong v) { while (v >= 0x80) { s.WriteByte((byte)(v | 0x80)); v >>= 7; } s.WriteByte((byte)v); }

    static byte[] F(int field, byte[] inner) { var ms = new MemoryStream(); Varint(ms, (ulong)((field << 3) | 2)); Varint(ms, (ulong)inner.Length); ms.Write(inner); return ms.ToArray(); }
    static byte[] V(int field, ulong v) { var ms = new MemoryStream(); Varint(ms, (ulong)(field << 3)); Varint(ms, v); return ms.ToArray(); }
    static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    static byte[] Ok(params byte[][] body) => Cat([V(1, 2), V(2, 200), .. body]);

    static async Task<SslStream> AcceptTls(TcpListener l, X509Certificate2 cert)
    {
        var c = await l.AcceptTcpClientAsync();
        var ssl = new SslStream(c.GetStream(), false, (_, _, _, _) => true);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, ClientCertificateRequired = true });
        return ssl;
    }

    static async Task<byte[]> ReadFrame(Stream s)
    {
        ulong len = 0;
        for (int shift = 0; ; shift += 7) { int b = s.ReadByte(); len |= (ulong)(b & 0x7f) << shift; if (b < 0x80) break; }
        var buf = new byte[len];
        await s.ReadExactlyAsync(buf);
        return buf;
    }

    static string Code(RSAParameters client, RSAParameters server, ushort tail)
    {
        static byte[] T(byte[] b) { int i = 0; while (i < b.Length - 1 && b[i] == 0) i++; return b[i..]; }
        var tailBytes = new[] { (byte)(tail >> 8), (byte)tail };
        var h = SHA256.HashData(Cat(T(client.Modulus!), T(client.Exponent!), T(server.Modulus!), T(server.Exponent!), tailBytes));
        return $"{h[0]:X2}{tail:X4}";
    }

    [Fact]
    public async Task PairsByCodeThenSendsKeysAndText()
    {
        using var cert = ServerCert();
        var pairL = new TcpListener(IPAddress.Loopback, 0); pairL.Start();
        var remoteL = new TcpListener(IPAddress.Loopback, 0); remoteL.Start();
        int pairPort = ((IPEndPoint)pairL.LocalEndpoint).Port, remotePort = ((IPEndPoint)remoteL.LocalEndpoint).Port;
        byte[]? secretGot = null;
        X509Certificate2? clientCert = null;
        var pairing = Task.Run(async () =>
        {
            using var s = await AcceptTls(pairL, cert);
            clientCert = new X509Certificate2(s.RemoteCertificate!);
            Assert.True(ProtoFields(await ReadFrame(s)).ContainsKey(10));
            await s.WriteAsync(Frame(Ok(F(11, []))));
            Assert.True(ProtoFields(await ReadFrame(s)).ContainsKey(20));
            await s.WriteAsync(Frame(Ok(F(20, []))));
            Assert.True(ProtoFields(await ReadFrame(s)).ContainsKey(30));
            await s.WriteAsync(Frame(Ok(F(31, []))));
            var secret = ProtoFields(await ReadFrame(s))[40];
            secretGot = ProtoFields(secret)[1];
            await s.WriteAsync(Frame(Ok(F(41, []))));
        });
        var received = new List<byte[]>();
        var remoteSide = Task.Run(async () =>
        {
            using var s = await AcceptTls(remoteL, cert);
            await s.WriteAsync(Frame(F(1, V(1, 622))));
            received.Add(await ReadFrame(s));
            await s.WriteAsync(Frame(F(2, V(1, 622))));
            received.Add(await ReadFrame(s));
            await s.WriteAsync(Frame(F(40, V(1, 1))));
            await s.WriteAsync(Frame(F(22, F(2, V(1, 5)))));
            received.Add(await ReadFrame(s));
            received.Add(await ReadFrame(s));
        });

        var store = new MemStore();
        await using var r = new AtvRemote("TV", "127.0.0.1", store, "Soapcast", pairPort, remotePort);
        Assert.False(r.IsPaired);
        await r.StartPairingAsync();
        using var mine = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(store.Get("atv:cert")!), null);
        var code = Code(mine.GetRSAPublicKey()!.ExportParameters(false), cert.GetRSAPublicKey()!.ExportParameters(false), 0x1a2b);
        await Assert.ThrowsAsync<ArgumentException>(() => r.FinishPairingAsync(((Convert.ToInt32(code[..2], 16) + 1) % 256).ToString("X2") + code[2..]));
        await r.FinishPairingAsync(code.ToLowerInvariant());
        await pairing;
        Assert.True(r.IsPaired);
        Assert.Equal(mine.Thumbprint, clientCert!.Thumbprint);
        Assert.NotNull(secretGot);
        Assert.Equal(AtvRemote.PairingSecret(mine.GetRSAPublicKey()!.ExportParameters(false), cert.GetRSAPublicKey()!.ExportParameters(false), code), secretGot);

        await r.ConnectAsync();
        await Task.Delay(200);
        await r.KeyAsync(RemoteKey.Up);
        await r.TextAsync("hi");
        await remoteSide;
        var configure = ProtoFields(ProtoFields(received[0])[1]);
        Assert.Equal(615UL & 622UL, Num(configure, 1));
        Assert.Equal(615UL & 622UL, Num(ProtoFields(ProtoFields(received[1])[2]), 1));
        var key = ProtoFields(ProtoFields(received[2])[10]);
        Assert.Equal(19UL, Num(key, 1));
        Assert.Equal(3UL, Num(key, 2));
        var edit = ProtoFields(ProtoFields(received[3])[21]);
        Assert.Equal(5UL, Num(edit, 2));
        var info = ProtoFields(edit[3]);
        Assert.Equal(1UL, Num(info, 1));
        var field = ProtoFields(info[2]);
        Assert.Equal("hi", Encoding.UTF8.GetString(field[3]));
        Assert.Equal(2UL, Num(field, 1));
    }

    static ulong Num(Dictionary<int, byte[]> f, int field) { int i = 0; return Read(f[field], ref i); }

    static ulong Read(byte[] b, ref int i) { ulong v = 0; for (int s = 0; ; s += 7) { var x = b[i++]; v |= (ulong)(x & 0x7f) << s; if (x < 0x80) return v; } }

    static Dictionary<int, byte[]> ProtoFields(byte[] b)
    {
        var d = new Dictionary<int, byte[]>();
        int i = 0;
        while (i < b.Length)
        {
            var key = Read(b, ref i);
            int field = (int)(key >> 3);
            if ((key & 7) == 0) { int s = i; Read(b, ref i); d[field] = b[s..i]; }
            else { var n = (int)Read(b, ref i); d[field] = b[i..(i + n)]; i += n; }
        }
        return d;
    }
}
