using System.Net;
using System.Net.Sockets;
using System.Text;
using Soapcast;
using Xunit;

public class NameGuessTests
{
    [Theory]
    [InlineData("My.Holiday.Film.1968.1080p.x264.mp4", "My Holiday Film", 1968, null, null)]
    [InlineData("My.Holiday.Film.1968.2160p.4K.x265.10bit.AAC5.1-[Family].mkv", "My Holiday Film", 1968, null, null)]
    [InlineData("Garden.Diary.S05E14.Spring.720p.mkv", "Garden Diary", null, 5, 14)]
    [InlineData("Garden Diary (2022) S01E01 First Seeds 1080p.mkv", "Garden Diary", 2022, 1, 1)]
    [InlineData("1999.2019.1080p.mkv", "1999", 2019, null, null)]
    [InlineData("1999.1080p.mkv", "1999", null, null, null)]
    [InlineData("Cooking at Home 3x09 Bread.mkv", "Cooking at Home", null, 3, 9)]
    [InlineData("[Camera] Birthday Party (2023) [2160p].mkv", "Birthday Party", 2023, null, null)]
    public void Parses(string name, string title, int? year, int? s, int? e)
    {
        var r = NameGuess.Parse(name);
        Assert.Equal(title, r.Title);
        Assert.Equal(year, r.Year);
        Assert.Equal(s, r.Season);
        Assert.Equal(e, r.Episode);
    }
}

public class SubtitleTextTests
{
    const string Srt = "1\r\n00:00:01,500 --> 00:00:03,000\r\n<font color=\"#fff\">Merhaba</font> dünya\r\n\r\n2\r\n00:01:02,000 --> 00:01:04,250\r\nİkinci satır\r\nşğıçöü\r\n\r\n";

    [Fact]
    public void SrtToVtt()
    {
        var t = SubtitleText.Parse(Srt);
        Assert.Equal(2, t.Cues.Count);
        var vtt = t.ToVtt();
        Assert.StartsWith("WEBVTT\n\n00:00:01.500 --> 00:00:03.000\nMerhaba dünya\n", vtt);
        Assert.Contains("00:01:02.000 --> 00:01:04.250\nİkinci satır\nşğıçöü", vtt);
    }

    [Fact]
    public void ShiftDropsPastCues()
    {
        var t = SubtitleText.Parse(Srt);
        var vtt = t.ToVtt(TimeSpan.FromSeconds(60));
        Assert.DoesNotContain("Merhaba", vtt);
        Assert.Contains("00:00:02.000 --> 00:00:04.250", vtt);
        Assert.StartsWith("1\n00:00:02,000 --> 00:00:04,250", t.ToSrt(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public void DecodesCp1254Turkish()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(1254, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
            .GetBytes("1\n00:00:01,000 --> 00:00:02,000\nŞapkalı ığdır çöğü\n");
        var s = SubtitleText.Decode(bytes, "tur");
        Assert.Contains("Şapkalı ığdır çöğü", s);
    }

    [Fact]
    public void DecodesUtf8Bom() => Assert.Equal("İ", SubtitleText.Decode([0xEF, 0xBB, 0xBF, 0xC4, 0xB0], "tur"));

    [Fact]
    public void ParsesVttAndAss()
    {
        var vtt = SubtitleText.Parse("WEBVTT\n\n01:02.500 --> 01:04.000 align:start\nHello\n");
        Assert.Equal(TimeSpan.FromMilliseconds(62500), vtt.Cues[0].Start);
        var ass = SubtitleText.Parse("[Script Info]\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\nDialogue: 0,0:00:05.10,0:00:07.00,Default,,0,0,0,,{\\i1}Hi,{\\i0} there\\Nline two\n");
        Assert.Equal("Hi, there\nline two", ass.Cues[0].Text);
        Assert.Equal(TimeSpan.FromMilliseconds(5100), ass.Cues[0].Start);
    }
}

public class MediaPlanTests
{
    static SourceTrack V(string c) => new("video", c);
    static SourceTrack A(string c, int ch = 2) => new("audio", c, ch);

    [Fact] public void Mp4H264AacIsDirect() => Assert.Equal(PlanKind.Direct, MediaPlan.ForCast("a.mp4", [V("h264"), A("mp4a")], false).Kind);
    [Fact] public void MkvHevcAacIsRemuxWithoutAudio()
    {
        var p = MediaPlan.ForCast("a.mkv", [V("hevc"), A("mp4a")], false);
        Assert.Equal(PlanKind.Remux, p.Kind);
        Assert.False(p.TranscodeAudio);
        Assert.Equal("#http{mux=mkv,mime=video/x-matroska,dst=127.0.0.1:11481/live}", p.SoutChain(11481));
        Assert.Equal("ts", MediaPlan.ForCast("a.mkv", [V("h264"), A("mp4a")], false).Mux);
    }
    [Fact] public void Ac3NeedsAacUnlessPassthrough()
    {
        Assert.True(MediaPlan.ForCast("a.mkv", [V("hevc"), A("a52", 6)], false).TranscodeAudio);
        Assert.False(MediaPlan.ForCast("a.mkv", [V("hevc"), A("a52", 6)], true).TranscodeAudio);
        Assert.Equal(PlanKind.Direct, MediaPlan.ForCast("a.mp4", [V("h264"), A("eac3", 6)], true).Kind);
    }
    [Fact] public void DtsAlwaysConverted() => Assert.True(MediaPlan.ForCast("a.mkv", [V("h264"), A("dts", 6)], true).TranscodeAudio);
    [Fact] public void MultichannelAacConverted() => Assert.Equal(PlanKind.Remux, MediaPlan.ForCast("a.mp4", [V("hevc"), A("mp4a", 6)], false).Kind);
    [Fact] public void XvidIsVideoTranscode()
    {
        var p = MediaPlan.ForCast("a.avi", [V("mp4v"), A("mpga")], false);
        Assert.Equal(PlanKind.TranscodeVideo, p.Kind);
        Assert.Contains("vcodec=h264", p.SoutChain(1));
    }
    [Fact] public void KodiDirectUnlessPlaylist()
    {
        Assert.Equal(PlanKind.Direct, MediaPlan.For(TargetKind.Kodi, "a.mkv", [V("hevc"), A("dts", 6)], false).Kind);
        Assert.Equal(PlanKind.Remux, MediaPlan.For(TargetKind.Kodi, "a.m3u8", [V("h264"), A("mp4a")], false, true).Kind);
    }
}

public class FirewallTests
{
    [Fact]
    public void LockAllowsOnlyTarget()
    {
        var s = Firewall.Lock(39380, "192.0.2.50");
        Assert.Contains("iptables -w -A soapcast -s 192.0.2.50 -p tcp --dport 39380 -j RETURN", s);
        Assert.Contains("ip6tables -w -A soapcast -p tcp --dport 39380 -j DROP", s);
        Assert.DoesNotContain("ip6tables -w -A soapcast -s", s);
        Assert.DoesNotContain("; rm", Firewall.Lock(1, "1.2.3.4; rm -rf /"));
        Assert.DoesNotContain("-s 1.2.3.4; rm", Firewall.Lock(1, "1.2.3.4; rm -rf /"));
    }
}

public class StreamTests
{
    [Fact]
    public void NamesFromUrls()
    {
        Assert.Null(StreamProbe.NameFromUrl(new Uri("http://127.0.0.1:8000/11ea02584fa6351956f35671962ab46354d99060/0")));
        Assert.Equal("Some.Movie.1968.2160p.mkv", StreamProbe.NameFromUrl(new Uri("http://127.0.0.1:8000/65fc91/Some.Movie.1968.2160p.mkv")));
        Assert.Equal("a b [x].mkv", StreamProbe.NameFromUrl(new Uri("http://h/a%20b%20%5Bx%5D.mkv")));
    }

    [Fact]
    public void ClassifiesSources()
    {
        Assert.True(new MediaSource(new Uri("https://h/live/index.m3u8")).NeedsRemux);
        Assert.True(new MediaSource(new Uri("https://h/play"), MimeType: "application/dash+xml").IsPlaylist);
        Assert.True(new MediaSource(new Uri("rtsp://h/cam")).NeedsRemux);
        Assert.False(new MediaSource(new Uri("https://h/a.mkv")).NeedsRemux);
        var s = new MediaSource(new Uri("https://h/a.mkv"), Headers: new Dictionary<string, string> { ["Referer"] = "https://h/", ["User-Agent"] = "X" });
        Assert.Equal([":http-referrer=https://h/", ":http-user-agent=X"], s.VlcOptions().Order());
    }

    [Fact]
    public void MovieHashMatchesReference()
    {
        // Reference: size 131072 of zero bytes hashes to the size alone.
        Assert.Equal("0000000000020000", StreamProbe.MovieHash(131072, new byte[65536], new byte[65536]));
        var head = new byte[65536]; head[0] = 1;
        var tail = new byte[65536]; tail[8] = 2;
        Assert.Equal("0000000000020003", StreamProbe.MovieHash(131072, head, tail));
    }

    [Fact]
    public async Task ReadsFactsOverRanges()
    {
        var data = new byte[300_000];
        new Random(1).NextBytes(data);
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "x.bin");
        await File.WriteAllBytesAsync(path, data);
        await using var server = new LocalFileServer(File.OpenHandle(path), "Some Movie 2001.mkv", "video/x-matroska");
        using var http = new HttpClient();
        var f = await StreamProbe.GetFactsAsync(http, new MediaSource(server.Url));
        Assert.Equal("Some Movie 2001.mkv", f.FileName);
        Assert.Equal(data.Length, f.FileSize);
        Assert.Equal(StreamProbe.MovieHash(data.Length, data.AsSpan(0, 65536), data.AsSpan(data.Length - 65536)), f.MovieHash);
        Assert.Equal("video/x-matroska", f.ContentType);
        var req = new HttpRequestMessage(HttpMethod.Get, server.Url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(null, 10);
        var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        Assert.Equal(data[^10..], await resp.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public void PicksYearMatch()
    {
        var hits = new List<TitleId> { new("movie", "tt1", "Harbor", 2021), new("movie", "tt2", "Harbor", 1984) };
        Assert.Equal("tt2", TitleCatalog.Pick(hits, new NameGuess("Harbor", 1984, null, null)).Id);
        Assert.Equal("tt1", TitleCatalog.Pick(hits, new NameGuess("Harbor", null, null, null)).Id);
    }

    [Fact]
    public void ForcedRemuxForPlaylists()
    {
        var p = MediaPlan.For(TargetKind.Cast, "a.mp4", [new("video", "h264"), new("audio", "mp4a", 2)], false, mustRemux: true);
        Assert.Equal(PlanKind.Remux, p.Kind);
        Assert.False(p.TranscodeAudio);
    }
}

public class LanguageTests
{
    [Theory]
    [InlineData("tr", "tur")]
    [InlineData("TUR", "tur")]
    [InlineData("ger", "deu")]
    [InlineData("pt-BR", "por")]
    [InlineData("pob", "pob")]
    [InlineData("", null)]
    public void Normalizes(string code, string? want) => Assert.Equal(want, Languages.Normalize(code));

    [Fact]
    public void ParsesListsAndCodePages()
    {
        Assert.Equal("de", Languages.ToBcp47("deu"));
        Assert.Equal(1251, Languages.LegacyCodePage("rus"));
        Assert.Equal(1252, Languages.LegacyCodePage("und"));
    }

    [Fact]
    public void DecodesCp1251Russian()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(1251).GetBytes("Привет");
        Assert.Equal("Привет", SubtitleText.Decode(bytes, "rus"));
    }

    [Fact]
    public void ParsesSourceConfig()
    {
        var c = SourceConfig.Parse("""{"catalogSearch":"https://c/{type}/{query}.json","subtitles":[{"name":"A","url":"https://a"},{"name":"B","url":""}]}""");
        Assert.True(c.HasCatalog);
        Assert.Single(c.Subtitles);
        Assert.Equal(c.CatalogSearch, SourceConfig.Parse(c.ToJson()).CatalogSearch);
        Assert.Same(SourceConfig.Empty, SourceConfig.Parse("not json"));
    }
}

public class RelayTests
{
    [Fact]
    public async Task ProxiesRangeAndServesSubtitleWithCors()
    {
        var data = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        var up = new TcpListener(IPAddress.Loopback, 0);
        up.Start();
        var upPort = ((IPEndPoint)up.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await up.AcceptTcpClientAsync();
                var ns = c.GetStream();
                var buf = new byte[4096];
                var n = await ns.ReadAsync(buf);
                var head = Encoding.ASCII.GetString(buf, 0, n);
                var range = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                if (range is null)
                {
                    await ns.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nAccept-Ranges: bytes\r\n\r\n"));
                    await ns.WriteAsync(data);
                }
                else
                {
                    var r = range.Split('=')[1].Split('-');
                    int a = int.Parse(r[0]), b = int.Parse(r[1]);
                    await ns.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 206 Partial Content\r\nContent-Length: {b - a + 1}\r\nContent-Range: bytes {a}-{b}/{data.Length}\r\nAccept-Ranges: bytes\r\n\r\n"));
                    await ns.WriteAsync(data.AsMemory(a, b - a + 1));
                }
            }
        });
        using var http = new HttpClient();
        var port = FreePort();
        await using var relay = new Relay(IPAddress.Loopback, port, http) { Upstream = new Uri($"http://127.0.0.1:{upPort}/x"), Vtt = "WEBVTT\n\n" };
        relay.Start();

        var req = new HttpRequestMessage(HttpMethod.Get, relay.VideoUrl);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 199);
        var resp = await http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
        Assert.Equal("*", resp.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Equal(data.Skip(100).Take(100), await resp.Content.ReadAsByteArrayAsync());
        Assert.Equal("bytes 100-199/1000", resp.Content.Headers.ContentRange!.ToString());

        var full = await http.GetByteArrayAsync(relay.VideoUrl);
        Assert.Equal(data, full);

        var vtt = await http.GetAsync(relay.VttUrl);
        Assert.Equal("text/vtt", vtt.Content.Headers.ContentType!.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(relay.SrtUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"http://127.0.0.1:{port}/wrongtoken/v")).StatusCode);
        up.Stop();
    }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
}
