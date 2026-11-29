using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Soapcast;
using Xunit;

public class DlnaTests
{
    const string Description = """
        <?xml version="1.0"?>
        <root xmlns="urn:schemas-upnp-org:device-1-0">
          <device>
            <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
            <friendlyName>[TV] Living Room</friendlyName>
            <manufacturer>Samsung Electronics</manufacturer>
            <modelName>Model 1000</modelName>
            <UDN>uuid:1234</UDN>
            <serviceList>
              <service><serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType><controlURL>/upnp/control/RenderingControl1</controlURL></service>
              <service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType><controlURL>/upnp/control/AVTransport1</controlURL></service>
            </serviceList>
          </device>
        </root>
        """;

    [Fact]
    public void ParsesRendererDescription()
    {
        var d = DlnaDiscovery.ParseDescription(Description, new Uri("http://192.0.2.50:9197/dmr"))!;
        Assert.Equal("[TV] Living Room", d.Name);
        Assert.Equal("http://192.0.2.50:9197/upnp/control/AVTransport1", d.AvTransportControl.ToString());
        Assert.Equal("192.0.2.50", d.Address);
    }

    [Fact]
    public void ParsesSsdpAnswer()
    {
        var hit = Ssdp.Parse("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: http://192.0.2.50:9197/dmr\r\nST: urn:schemas-upnp-org:device:MediaRenderer:1\r\nSERVER: Samsung UPnP/1.0\r\n\r\n")!;
        Assert.Equal("http://192.0.2.50:9197/dmr", hit.Location.ToString());
        Assert.Null(Ssdp.Parse("NOTIFY * HTTP/1.1\r\n\r\n"));
    }

    [Fact]
    public void DidlCarriesSamsungAndGenericSubtitles()
    {
        var r = new PlayRequest(new Uri("http://192.0.2.2:39380/t/v"), "video/x-matroska", false, "A & B",
            new Uri("http://192.0.2.2:39380/t/s.vtt"), new Uri("http://192.0.2.2:39380/t/s.srt"), "tur", TimeSpan.FromMinutes(90), TimeSpan.Zero);
        var didl = DlnaTarget.Didl(r);
        XDocument.Parse(didl); // throws if the DIDL isn't well-formed XML
        Assert.Contains("A &amp; B", didl);
        Assert.Contains("sec:CaptionInfoEx sec:type=\"srt\">http://192.0.2.2:39380/t/s.srt<", didl);
        Assert.Contains("protocolInfo=\"http-get:*:text/srt:*\"", didl);
        Assert.Contains("duration=\"1:30:00.000\"", didl);
    }

    [Theory]
    [InlineData("0:14:33", 873.0)]
    [InlineData("01:36:36.500", 5796.5)]
    [InlineData("NOT_IMPLEMENTED", -1.0)]
    public void ParsesUpnpTime(string s, double seconds)
    {
        var t = DlnaTarget.ParseHms(s);
        if (seconds < 0) Assert.Null(t); else Assert.Equal(seconds, t!.Value.TotalSeconds, 3);
    }

    [Fact]
    public async Task DrivesStubRenderer()
    {
        var actions = new List<(string Action, string Body)>();
        var state = "NO_MEDIA_PRESENT";
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync();
                var ns = c.GetStream();
                var buf = new byte[1 << 16];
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
                var soapAction = req.Split("\r\n").First(x => x.StartsWith("SOAPACTION:", StringComparison.Ordinal)).Split('#')[1].TrimEnd('"');
                var body = req[(req.IndexOf("\r\n\r\n") + 4)..];
                lock (actions) actions.Add((soapAction, body));
                if (soapAction == "Play") state = "PLAYING";
                if (soapAction == "Pause") state = "PAUSED_PLAYBACK";
                if (soapAction == "Stop") state = "STOPPED";
                var inner = soapAction switch
                {
                    "GetTransportInfo" => $"<CurrentTransportState>{state}</CurrentTransportState><CurrentTransportStatus>OK</CurrentTransportStatus>",
                    "GetPositionInfo" => "<Track>1</Track><TrackDuration>1:36:36</TrackDuration><RelTime>0:14:33</RelTime>",
                    _ => "",
                };
                var resp = $"<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:{soapAction}Response xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">{inner}</u:{soapAction}Response></s:Body></s:Envelope>";
                var bytes = Encoding.UTF8.GetBytes(resp);
                await ns.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"));
                await ns.WriteAsync(bytes);
            }
        });

        using var http = new HttpClient();
        var dev = new DlnaDevice("Stub TV", "127.0.0.1", new Uri($"http://127.0.0.1:{port}/ctl"), "uuid:x");
        var t = new DlnaTarget(dev, http);
        await t.PlayAsync(new PlayRequest(new Uri("http://192.0.2.2:39380/t/v"), "video/mp4", false, "Movie",
            null, new Uri("http://192.0.2.2:39380/t/s.srt"), "tur", TimeSpan.FromMinutes(96), TimeSpan.FromMinutes(14)));
        var st = await t.StatusAsync();
        await t.PauseAsync();
        Assert.Equal("Paused", (await t.StatusAsync())!.State);
        await t.ResumeAsync();
        await t.StopAsync();
        Assert.Equal("Finished", (await t.StatusAsync())!.State);

        var names = actions.Select(a => a.Action).ToList();
        Assert.Equal(["Stop", "SetAVTransportURI", "Play"], names.Take(3));
        Assert.Contains("Seek", names);
        var set = actions.First(a => a.Action == "SetAVTransportURI").Body;
        Assert.Contains("<CurrentURI>http://192.0.2.2:39380/t/v</CurrentURI>", set);
        Assert.Contains("CaptionInfoEx", set);
        Assert.Contains("<Target>0:14:00</Target>", actions.First(a => a.Action == "Seek").Body);
        Assert.Equal("Playing", st!.State);
        Assert.Equal(TimeSpan.FromSeconds(873), st.Position);
        l.Stop();
    }

    [Fact]
    public async Task RelaySendsDlnaAndSamsungHeaders()
    {
        var up = new TcpListener(IPAddress.Loopback, 0);
        up.Start();
        var upPort = ((IPEndPoint)up.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await up.AcceptTcpClientAsync();
                var ns = c.GetStream();
                await ns.ReadAsync(new byte[4096]);
                await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 3\r\n\r\nabc"));
            }
        });
        using var http = new HttpClient();
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        await using var relay = new Relay(IPAddress.Loopback, port, http) { Upstream = new Uri($"http://127.0.0.1:{upPort}/x"), Srt = "1\n00:00:01,000 --> 00:00:02,000\nx\n" };
        relay.Start();
        var req = new HttpRequestMessage(HttpMethod.Get, relay.VideoUrl);
        req.Headers.TryAddWithoutValidation("getcontentFeatures.dlna.org", "1");
        req.Headers.TryAddWithoutValidation("getCaptionInfo.sec", "1");
        var resp = await http.SendAsync(req);
        Assert.Equal("Streaming", resp.Headers.GetValues("transferMode.dlna.org").Single());
        Assert.StartsWith("DLNA.ORG_OP=01", resp.Headers.GetValues("contentFeatures.dlna.org").Single());
        Assert.Equal(relay.SrtUrl.ToString(), resp.Headers.GetValues("CaptionInfo.sec").Single());
        up.Stop();
    }
}

public class PlanChainTests
{
    static SourceTrack V(string c) => new("video", c);
    static SourceTrack A(string c, int ch = 2) => new("audio", c, ch);

    [Fact]
    public void StepsDownToTranscode()
    {
        var p = MediaPlan.ForCast("a.mp4", [V("h264"), A("mp4a")], false);
        Assert.Equal(PlanKind.Direct, p.Kind);
        p = p.Next()!;
        Assert.Equal((PlanKind.Remux, true, "ts"), (p.Kind, p.TranscodeAudio, p.Mux));
        p = p.Next()!;
        Assert.Equal(PlanKind.TranscodeVideo, p.Kind);
        Assert.Null(p.Next());
        Assert.True(MediaPlan.ForCast("a.mkv", [V("hevc"), A("mp4a")], false).Next()!.TranscodeAudio);
    }

    [Fact]
    public void DlnaPlaysMkvAc3DirectButConvertsDts()
    {
        Assert.Equal(PlanKind.Direct, MediaPlan.ForDlna("a.mkv", [V("hevc"), A("a52", 6)]).Kind);
        var dts = MediaPlan.ForDlna("a.mkv", [V("hevc"), A("dts", 6)]);
        Assert.Equal((PlanKind.Remux, true, "ts"), (dts.Kind, dts.TranscodeAudio, dts.Mux));
        Assert.Contains("mux=ts,mime=video/mp2t", dts.SoutChain(1));
    }
}

public class FallbackTests
{
    sealed class PickyTv(int rejectFirst) : ITarget
    {
        public readonly List<string> Loads = [];
        int loads;
        public string Name => "picky"; public string Address => "127.0.0.1";
        public Task PlayAsync(PlayRequest r, CancellationToken ct = default) { Loads.Add($"{r.ContentType} live={r.Live}"); loads++; return Task.CompletedTask; }
        public Task<TargetStatus?> StatusAsync() => Task.FromResult<TargetStatus?>(new(loads > rejectFirst ? "Playing" : "Error", TimeSpan.Zero, null));
        public Task PauseAsync() => Task.CompletedTask; public Task ResumeAsync() => Task.CompletedTask;
        public Task SeekAsync(TimeSpan to) => Task.CompletedTask; public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class FakeVlc : IVlcEngine
    {
        public readonly List<string> Chains = [];
        readonly List<TcpListener> listeners = [];
        public Task<(IReadOnlyList<SourceTrack> Tracks, TimeSpan? Duration)> ProbeAsync(Uri s, IReadOnlyList<string> o, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyList<SourceTrack>, TimeSpan?)>(([new("video", "h264"), new("audio", "mp4a", 2)], TimeSpan.FromMinutes(90)));
        public void StartStreamOut(Uri source, IReadOnlyList<string> o, string chain, TimeSpan at)
        {
            Chains.Add(chain);
            var port = int.Parse(chain.Split("127.0.0.1:")[1].Split('/')[0]);
            var l = new TcpListener(IPAddress.Loopback, port); // the session uses a fresh port per restart
            try { l.Start(); listeners.Add(l); } catch (SocketException) { }
        }
        public Task StopStreamOutAsync() => Task.CompletedTask;
        public bool Failed => false;
    }

    [Fact]
    public async Task StepsDownUntilTheTvPlays()
    {
        Log.Sink = (_, m) => Console.WriteLine(m);
        using var http = new HttpClient();
        var vlc = new FakeVlc();
        var free = new TcpListener(IPAddress.Loopback, 0); free.Start(); var p1 = ((IPEndPoint)free.LocalEndpoint).Port; free.Stop();
        await using var s = new CastSession(http, vlc, null, IPAddress.Loopback, p1, p1 + 1);
        typeof(CastSession).GetProperty("Source")!.SetValue(s, new MediaSource(new Uri("http://127.0.0.1:1/a.mp4")));
        typeof(CastSession).GetProperty("Facts")!.SetValue(s, new StreamFacts("a.mp4", null, null, "video/mp4"));
        typeof(CastSession).GetProperty("Tracks")!.SetValue(s, new List<SourceTrack> { new("video", "h264"), new("audio", "mp4a", 2) });
        var tv = new PickyTv(rejectFirst: 2);
        await s.StartAsync(tv, TimeSpan.Zero, false);
        Assert.Equal(2, s.Fallbacks);
        Assert.Equal(PlanKind.TranscodeVideo, s.Plan!.Kind);
        Assert.Equal(["video/mp4 live=False", "video/mp2t live=True", "video/mp2t live=True"], tv.Loads);
        Assert.Contains("transcode{acodec=mp4a", vlc.Chains[0]);
        Assert.Contains("vcodec=h264", vlc.Chains[1]);
    }
}
