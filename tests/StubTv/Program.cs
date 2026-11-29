// Local stub TVs for checking the Android build over `adb reverse`.
// Usage: dotnet run -- <screen.h264> [quiet]   (an Annex B H.264 stream, such as a screenrecord --output-format=h264 capture)
using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

if (args.FirstOrDefault(a => a != "quiet") is not { } samplePath || !File.Exists(samplePath))
{
    Console.Error.WriteLine("usage: StubTv <screen.h264> [quiet]");
    Environment.Exit(2);
    return;
}
var sample = File.ReadAllBytes(samplePath);
// "quiet": send the screen once and then nothing, like a TV whose picture doesn't change.
var quiet = args.Contains("quiet");
void Log(string s) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");

_ = Task.Run(() => Adb(5555));
_ = Task.Run(() => Tizen(8001));
using var cert = ServerCert();
_ = Task.Run(() => AtvPair(6467));
_ = Task.Run(() => AtvRemote(6466));
_ = Task.Run(() => Wss(8002, TizenTls));
_ = Task.Run(() => Wss(3001, WebOs));
Log($"stub TVs up: adb 5555{(quiet ? " (quiet screen)" : "")}, tizen ws 8001 / wss 8002, webos wss 3001, atv 6467/6466");
await Task.Delay(Timeout.Infinite);

async Task Wss(int port, Func<string, System.Net.WebSockets.WebSocket, Task> handler)
{
    var l = new TcpListener(IPAddress.Loopback, port); l.Start();
    while (true)
    {
        var c = await l.AcceptTcpClientAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                var ssl = new SslStream(c.GetStream(), false);
                await ssl.AuthenticateAsServerAsync(cert);
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n") && await ssl.ReadAsync(one) == 1) head.Append((char)one[0]);
                var lines = head.ToString().Split("\r\n");
                var key = lines.First(x => x.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await ssl.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
                await handler(lines[0].Split(' ')[1], System.Net.WebSockets.WebSocket.CreateFromStream(ssl, new System.Net.WebSockets.WebSocketCreationOptions { IsServer = true }));
            }
            catch (Exception e) { Log($"wss {port}: {e.Message}"); }
        });
    }
}

static async Task<string?> WsRecv(System.Net.WebSockets.WebSocket ws)
{
    var buf = new byte[65536];
    using var ms = new MemoryStream();
    while (true)
    {
        var r = await ws.ReceiveAsync(buf, default);
        if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) return null;
        ms.Write(buf, 0, r.Count);
        if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
    }
}

static Task WsSend(System.Net.WebSockets.WebSocket ws, string s) =>
    ws.SendAsync(Encoding.UTF8.GetBytes(s), System.Net.WebSockets.WebSocketMessageType.Text, true, default);

async Task TizenTls(string path, System.Net.WebSockets.WebSocket ws)
{
    Log($"tizen wss: {path}");
    await WsSend(ws, """{"event":"ms.channel.connect","data":{"token":"stubtoken2"}}""");
    while (await WsRecv(ws) is { } m) Log($"tizen wss: {m}");
}

async Task WebOs(string path, System.Net.WebSockets.WebSocket ws)
{
    if (path == "/pointer")
    {
        while (await WsRecv(ws) is { } f) Log($"webos pointer: {f.Replace("\n", " | ")}");
        return;
    }
    while (await WsRecv(ws) is { } m)
    {
        var n = System.Text.Json.Nodes.JsonNode.Parse(m)!;
        var type = n["type"]!.ToString();
        if (type == "register")
        {
            var signed = n["payload"]!["manifest"]!["signed"] is not null;
            Log($"webos: register ({(signed ? "signed" : "unsigned")} manifest)");
            if (signed) { await WsSend(ws, """{"type":"error","id":"register_0","error":"signature rejected"}"""); continue; }
            await WsSend(ws, """{"type":"response","id":"register_0","payload":{"pairingType":"PROMPT"}}""");
            await WsSend(ws, """{"type":"registered","id":"register_0","payload":{"client-key":"stubkey"}}""");
        }
        else if (type == "request")
        {
            var uri = n["uri"]!.ToString();
            Log($"webos: {uri} {n["payload"]?.ToJsonString()}");
            var payload = uri.EndsWith("getPointerInputSocket") ? """{"socketPath":"wss://localhost:3001/pointer","returnValue":true}""" : """{"returnValue":true}""";
            await WsSend(ws, $$"""{"type":"response","id":"{{n["id"]}}","payload":{{payload}}}""");
        }
    }
}

static byte[] Msg(uint cmd, uint a0, uint a1, byte[]? d = null)
{
    d ??= [];
    var b = new byte[24 + d.Length];
    BinaryPrimitives.WriteUInt32LittleEndian(b, cmd);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), a0);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8), a1);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), (uint)d.Length);
    uint sum = 0; foreach (var x in d) sum += x;
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), sum);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), cmd ^ 0xffffffff);
    d.CopyTo(b, 24);
    return b;
}

async Task Adb(int port)
{
    const uint CNXN = 0x4e584e43, AUTH = 0x48545541, OPEN = 0x4e45504f, OKAY = 0x59414b4f, CLSE = 0x45534c43, WRTE = 0x45545257;
    var l = new TcpListener(IPAddress.Loopback, port); l.Start();
    while (true)
    {
        var c = await l.AcceptTcpClientAsync();
        _ = Task.Run(async () =>
        {
            var ns = c.GetStream();
            var wl = new SemaphoreSlim(1, 1);
            async Task W(byte[] m) { await wl.WaitAsync(); try { await ns.WriteAsync(m); } finally { wl.Release(); } }
            async Task<(uint, uint, uint, byte[])> R()
            {
                var h = new byte[24]; await ns.ReadExactlyAsync(h);
                var d = new byte[BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(12))]; await ns.ReadExactlyAsync(d);
                return (BinaryPrimitives.ReadUInt32LittleEndian(h), BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(4)), BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(8)), d);
            }
            try
            {
                await R();
                var token = RandomNumberGenerator.GetBytes(20);
                await W(Msg(AUTH, 1, 0, token)); await R();
                await W(Msg(AUTH, 1, 0, token)); var pub = await R();
                Log($"adb: phone sent its key ({pub.Item4.Length} bytes); accepting as if the user allowed it");
                await W(Msg(CNXN, 0x01000000, 4096, Encoding.UTF8.GetBytes("device::ro.product.name=stub;\0")));
                uint next = 100;
                var closed = new HashSet<uint>();
                var acks = new Dictionary<uint, SemaphoreSlim>();
                while (true)
                {
                    var (cmd, a0, a1, d) = await R();
                    if (cmd == OPEN)
                    {
                        var dest = Encoding.UTF8.GetString(d).TrimEnd('\0');
                        var remote = next++;
                        Log($"adb open: {dest}");
                        await W(Msg(OKAY, remote, a0));
                        if (dest == "shell:") continue;
                        var ack = acks[a0] = new SemaphoreSlim(0);
                        _ = Task.Run(async () =>
                        {
                            if (dest == "exec:wm size") { await W(Msg(WRTE, remote, a0, Encoding.UTF8.GetBytes("Physical size: 1920x1080\n"))); await ack.WaitAsync(); }
                            else if (dest.Contains("screenrecord"))
                            {
                                for (int loop = 0; loop < (quiet ? 1 : 1000) && !closed.Contains(a0); loop++)
                                {
                                    for (int off = 0; off < sample.Length && !closed.Contains(a0); off += 4096)
                                    {
                                        await W(Msg(WRTE, remote, a0, sample[off..Math.Min(sample.Length, off + 4096)]));
                                        await ack.WaitAsync(TimeSpan.FromSeconds(5));
                                    }
                                    await Task.Delay(1500);
                                }
                                while (quiet && !closed.Contains(a0)) await Task.Delay(200);
                                Log("adb: screen stream closed by the phone");
                            }
                            await W(Msg(CLSE, remote, a0));
                        });
                    }
                    else if (cmd == OKAY && acks.TryGetValue(a0, out var s)) s.Release();
                    else if (cmd == WRTE) { Log($"adb input: {Encoding.UTF8.GetString(d).Trim()}"); await W(Msg(OKAY, a1, a0)); }
                    else if (cmd == CLSE) closed.Add(a0);
                }
            }
            catch (Exception e) { Log($"adb: connection ended ({e.GetType().Name})"); }
        });
    }
}

async Task Tizen(int port)
{
    var l = new HttpListener();
    l.Prefixes.Add($"http://localhost:{port}/");
    l.Start();
    while (true)
    {
        var ctx = await l.GetContextAsync();
        if (!ctx.Request.IsWebSocketRequest) { ctx.Response.StatusCode = 400; ctx.Response.Close(); continue; }
        Log($"tizen: {ctx.Request.Url!.PathAndQuery}");
        var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
        _ = Task.Run(async () =>
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes("""{"event":"ms.channel.connect","data":{"token":"stubtoken"}}"""), System.Net.WebSockets.WebSocketMessageType.Text, true, default);
            var buf = new byte[65536];
            while (true)
            {
                var r = await ws.ReceiveAsync(buf, default);
                if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                Log($"tizen: {Encoding.UTF8.GetString(buf, 0, r.Count)}");
            }
        });
    }
}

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
static byte[] Ok(byte[] body) => [.. V(1, 2), .. V(2, 200), .. body];
static async Task<byte[]> ReadFrame(Stream s)
{
    ulong len = 0;
    for (int shift = 0; ; shift += 7) { int b = s.ReadByte(); if (b < 0) throw new EndOfStreamException(); len |= (ulong)(b & 0x7f) << shift; if (b < 0x80) break; }
    var buf = new byte[len]; await s.ReadExactlyAsync(buf); return buf;
}

async Task<SslStream> Tls(TcpListener l)
{
    var c = await l.AcceptTcpClientAsync();
    var ssl = new SslStream(c.GetStream(), false, (_, _, _, _) => true);
    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, ClientCertificateRequired = true });
    return ssl;
}

async Task AtvPair(int port)
{
    var l = new TcpListener(IPAddress.Loopback, port); l.Start();
    while (true)
    {
        try
        {
            using var s = await Tls(l);
            var client = new X509Certificate2(s.RemoteCertificate!).GetRSAPublicKey()!.ExportParameters(false);
            var server = cert.GetRSAPublicKey()!.ExportParameters(false);
            static byte[] T(byte[] b) { int i = 0; while (i < b.Length - 1 && b[i] == 0) i++; return b[i..]; }
            byte[] tail = [0x4c, 0x7e];
            var h = SHA256.HashData([.. T(client.Modulus!), .. T(client.Exponent!), .. T(server.Modulus!), .. T(server.Exponent!), .. tail]);
            await ReadFrame(s); await s.WriteAsync(Frame(Ok(F(11, []))));
            await ReadFrame(s); await s.WriteAsync(Frame(Ok(F(20, []))));
            await ReadFrame(s); await s.WriteAsync(Frame(Ok(F(31, []))));
            Log($"atv: pairing code to type on the phone: {h[0]:X2}4C7E");
            var secret = await ReadFrame(s);
            Log($"atv: secret {(secret.AsSpan().IndexOf(h) >= 0 ? "MATCHES" : "does NOT match")}");
            await s.WriteAsync(Frame(Ok(F(41, []))));
        }
        catch (Exception e) { Log($"atv pair: {e.Message}"); }
    }
}

async Task AtvRemote(int port)
{
    var l = new TcpListener(IPAddress.Loopback, port); l.Start();
    while (true)
    {
        try
        {
            using var s = await Tls(l);
            Log("atv: remote connected with the paired certificate");
            await s.WriteAsync(Frame(F(1, V(1, 622))));
            await ReadFrame(s);
            await s.WriteAsync(Frame(F(2, V(1, 622))));
            await ReadFrame(s);
            await s.WriteAsync(Frame(F(40, V(1, 1))));
            await s.WriteAsync(Frame(F(22, F(2, V(1, 5)))));
            while (true) Log($"atv: message {Convert.ToHexString(await ReadFrame(s))}");
        }
        catch (Exception e) { Log($"atv remote: {e.Message}"); }
    }
}
