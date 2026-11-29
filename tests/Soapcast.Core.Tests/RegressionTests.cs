using System.Net;
using System.Net.Sockets;
using System.Text;
using Soapcast;
using Xunit;

// One test per bug that was found on a device and fixed.
public class RegressionTests
{
    // Like some real TVs, fails any request whose header isn't spelled "SOAPACTION".
    sealed class StubRenderer : IDisposable
    {
        readonly TcpListener l = new(IPAddress.Loopback, 0);
        public readonly List<string> Actions = [];
        public int Rejected;
        public Func<int, string> StateAt = _ => "STOPPED";
        int polls;
        public int Polls => polls;
        public int Port => ((IPEndPoint)l.LocalEndpoint).Port;

        public StubRenderer()
        {
            l.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = await l.AcceptTcpClientAsync(); } catch { return; }
                    using (c) await Serve(c.GetStream());
                }
            });
        }

        async Task Serve(NetworkStream ns)
        {
            var buf = new byte[1 << 16];
            int n = 0;
            string req;
            while (true)
            {
                var r = await ns.ReadAsync(buf.AsMemory(n));
                if (r == 0) return;
                n += r;
                req = Encoding.UTF8.GetString(buf, 0, n);
                var h = req.IndexOf("\r\n\r\n");
                if (h < 0) continue;
                var cl = req.Split("\r\n").FirstOrDefault(x => x.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                if (cl is null || Encoding.UTF8.GetByteCount(req) - h - 4 >= int.Parse(cl.Split(':')[1])) break;
            }
            var header = req.Split("\r\n").FirstOrDefault(x => x.StartsWith("SOAPACTION:", StringComparison.Ordinal));
            if (header is null)
            {
                Interlocked.Increment(ref Rejected);
                await ns.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                return;
            }
            var action = header.Split('#')[1].TrimEnd('"');
            lock (Actions) Actions.Add(action);
            var inner = action switch
            {
                "GetTransportInfo" => $"<CurrentTransportState>{StateAt(Interlocked.Increment(ref polls))}</CurrentTransportState>",
                "GetPositionInfo" => "<TrackDuration>1:00:00</TrackDuration><RelTime>0:00:01</RelTime>",
                _ => "",
            };
            var body = Encoding.UTF8.GetBytes($"<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:{action}Response xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">{inner}</u:{action}Response></s:Body></s:Envelope>");
            await ns.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
            await ns.WriteAsync(body);
        }

        public void Dispose() => l.Stop();
    }

    sealed class InstantClock : TimeProvider
    {
        DateTimeOffset now = DateTimeOffset.UnixEpoch;
        readonly Lock gate = new();
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                lock (gate) now += dueTime;
                ThreadPool.QueueUserWorkItem(_ => callback(state));
            }
            return new NoTimer();
        }
        sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    sealed class NoVlc : IVlcEngine
    {
        public Task<(IReadOnlyList<SourceTrack> Tracks, TimeSpan? Duration)> ProbeAsync(Uri s, IReadOnlyList<string> o, CancellationToken ct) =>
            Task.FromResult<(IReadOnlyList<SourceTrack>, TimeSpan?)>(([new("video", "h264"), new("audio", "mp4a", 2)], TimeSpan.FromMinutes(60)));
        public void StartStreamOut(Uri source, IReadOnlyList<string> o, string chain, TimeSpan at) { }
        public Task StopStreamOutAsync() => Task.CompletedTask;
        public bool Failed => false;
    }

    sealed class CountingHandler : HttpMessageHandler
    {
        public int Media, Catalog;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.RequestUri!.Host == "catalog.test")
            {
                Interlocked.Increment(ref Catalog);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"metas\":[]}") });
            }
            Interlocked.Increment(ref Media);
            throw new HttpRequestException("connection refused");
        }
    }

    static CastSession Session(HttpClient http, IVlcEngine? vlc = null, TimeProvider? clock = null)
    {
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        return new CastSession(http, vlc ?? new NoVlc(), null, IPAddress.Loopback, port, port + 1) { Clock = clock ?? TimeProvider.System };
    }

    [Fact]
    public void BackWithNothingPlayedHandsBackTheGivenPosition()
    {
        var given = TimeSpan.FromMinutes(42);
        Assert.Equal(given, CastSession.ResumePoint(TimeSpan.Zero, given));
        Assert.Equal(TimeSpan.FromMinutes(50), CastSession.ResumePoint(TimeSpan.FromMinutes(50), given));
        Assert.Equal(TimeSpan.Zero, CastSession.ResumePoint(TimeSpan.Zero, TimeSpan.Zero));
    }

    [Fact]
    public async Task IndexOnlyLinkWithServerDownSkipsTheTitleLookup()
    {
        var h = new CountingHandler();
        using var http = new HttpClient(h);
        await using var s = Session(http);
        s.Sources = new SourceConfig("http://catalog.test/{type}/{query}.json", []);
        await s.PrepareAsync(new MediaSource(new Uri("http://127.0.0.1:9/0123456789abcdef0123456789abcdef01234567/0")));
        Assert.True(h.Media > 0);
        Assert.Equal(0, h.Catalog);
        Assert.Null(s.Title);
        Assert.NotEqual("0", s.DisplayName);
    }

    [Fact]
    public async Task FileNameLinkWithServerDownStillLooksUpTheTitle()
    {
        var h = new CountingHandler();
        using var http = new HttpClient(h);
        await using var s = Session(http);
        s.Sources = new SourceConfig("http://catalog.test/{type}/{query}.json", []);
        await s.PrepareAsync(new MediaSource(new Uri("http://127.0.0.1:9/0123456789abcdef/My.Holiday.Film.2019.1080p.mkv")));
        Assert.True(h.Catalog > 0);
        Assert.Equal("My Holiday Film", s.Guess!.Title);
    }

    [Fact]
    public async Task DlnaSendsUpperCaseSoapAction()
    {
        using var tv = new StubRenderer();
        using var http = new HttpClient();
        var t = new DlnaTarget(new DlnaDevice("Stub", "127.0.0.1", new Uri($"http://127.0.0.1:{tv.Port}/ctl"), "uuid:x"), http);
        await t.PlayAsync(new PlayRequest(new Uri("http://127.0.0.1:1/t/v"), "video/mp4", false, "Video", null, null, null, null, TimeSpan.Zero));
        Assert.Equal(0, tv.Rejected);
        Assert.Contains("SetAVTransportURI", tv.Actions);
    }

    [Fact]
    public async Task DlnaWaitsOutTheAllowPrompt()
    {
        // The TV sits at STOPPED for 40 s while it asks "allow this device?", then plays. The old 10 s window gave
        // up here and stepped down to formats the TV never asked for.
        using var tv = new StubRenderer { StateAt = poll => poll * 1.5 < 40 ? "STOPPED" : "PLAYING" };
        using var http = new HttpClient();
        await using var s = Session(http, clock: new InstantClock());
        SetPrepared(s);
        var target = new DlnaTarget(new DlnaDevice("Stub", "127.0.0.1", new Uri($"http://127.0.0.1:{tv.Port}/ctl"), "uuid:x"), http);
        await s.StartAsync(target, TimeSpan.Zero, false);
        Assert.Equal(0, s.Fallbacks);
        Assert.Equal(1, tv.Actions.Count(a => a == "SetAVTransportURI"));
        Assert.True(tv.Polls > 10 / 1.5);
    }

    sealed class RecordingTv(int rejectFirst) : ITarget
    {
        public readonly List<Uri> Urls = [];
        public string Name => "tv";
        public string Address => "127.0.0.1";
        public Task PlayAsync(PlayRequest r, CancellationToken ct = default) { Urls.Add(r.VideoUrl); return Task.CompletedTask; }
        public Task<TargetStatus?> StatusAsync() => Task.FromResult<TargetStatus?>(new(Urls.Count > rejectFirst ? "Playing" : "Error", TimeSpan.Zero, null));
        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public Task SeekAsync(TimeSpan to) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class ListeningVlc : IVlcEngine
    {
        readonly List<TcpListener> open = [];
        public Task<(IReadOnlyList<SourceTrack> Tracks, TimeSpan? Duration)> ProbeAsync(Uri s, IReadOnlyList<string> o, CancellationToken ct) =>
            new NoVlc().ProbeAsync(s, o, ct);
        public void StartStreamOut(Uri source, IReadOnlyList<string> o, string chain, TimeSpan at)
        {
            var l = new TcpListener(IPAddress.Loopback, int.Parse(chain.Split("127.0.0.1:")[1].Split('/')[0]));
            l.Start();
            open.Add(l);
        }
        public Task StopStreamOutAsync() => Task.CompletedTask;
        public bool Failed => false;
    }

    [Fact]
    public async Task RelayLinkStaysTheSameAcrossFallbacks()
    {
        // A TV that loads late (after its prompt) must still find the link it was given first.
        using var http = new HttpClient();
        await using var s = Session(http, new ListeningVlc());
        SetPrepared(s);
        var tv = new RecordingTv(rejectFirst: 2);
        await s.StartAsync(tv, TimeSpan.Zero, false);
        Assert.Equal(3, tv.Urls.Count);
        Assert.Single(tv.Urls.Select(u => u.Segments[1]).Distinct());
    }

    sealed class GoneTv : ITarget
    {
        public bool Disposed;
        public string Name => "gone";
        public string Address => "127.0.0.1";
        public Task PlayAsync(PlayRequest r, CancellationToken ct = default) => Task.CompletedTask;
        public Task<TargetStatus?> StatusAsync() => Task.FromResult<TargetStatus?>(new("Playing", TimeSpan.Zero, null));
        public Task PauseAsync() => Task.CompletedTask;
        public Task ResumeAsync() => Task.CompletedTask;
        public Task SeekAsync(TimeSpan to) => Task.CompletedTask;
        public Task StopAsync() => throw new HttpRequestException("no route to host");
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    sealed class CountingVlc : IVlcEngine
    {
        public int Stops;
        public Task<(IReadOnlyList<SourceTrack> Tracks, TimeSpan? Duration)> ProbeAsync(Uri s, IReadOnlyList<string> o, CancellationToken ct) =>
            new NoVlc().ProbeAsync(s, o, ct);
        public void StartStreamOut(Uri source, IReadOnlyList<string> o, string chain, TimeSpan at) { }
        public Task StopStreamOutAsync() { Stops++; return Task.CompletedTask; }
        public bool Failed => false;
    }

    [Fact]
    public async Task StopWithTheTvGoneStillReleasesEverything()
    {
        using var http = new HttpClient();
        var vlc = new CountingVlc();
        await using var s = Session(http, vlc);
        SetPrepared(s);
        var tv = new GoneTv();
        await s.StartAsync(tv, TimeSpan.Zero, false);
        await s.StopAsync();
        Assert.Null(s.Target);
        Assert.True(tv.Disposed);
        Assert.True(vlc.Stops > 0);
    }

    [Fact]
    public async Task RelayServesOnlyTheChosenTv()
    {
        // Without root there is no firewall rule: another device on the LAN must get nothing, even with the link.
        using var http = new HttpClient();
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        await using var relay = new Relay(IPAddress.Loopback, port, http) { Srt = "1\n00:00:01,000 --> 00:00:02,000\nx\n" };
        relay.Start();
        relay.Client = IPAddress.Parse("192.0.2.7");
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync(relay.SrtUrl));
        relay.Client = IPAddress.Loopback;
        Assert.Contains("00:00:01,000", await http.GetStringAsync(relay.SrtUrl));
    }

    static void SetPrepared(CastSession s)
    {
        typeof(CastSession).GetProperty("Source")!.SetValue(s, new MediaSource(new Uri("http://127.0.0.1:1/a.mp4")));
        typeof(CastSession).GetProperty("Facts")!.SetValue(s, new StreamFacts("a.mp4", null, null, "video/mp4"));
        typeof(CastSession).GetProperty("Tracks")!.SetValue(s, new List<SourceTrack> { new("video", "h264"), new("audio", "mp4a", 2) });
    }
}
