using System.Net;
using System.Net.Sockets;
using Soapcast;
using Xunit;

public class DoctorTests
{
    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Fact]
    public void TestWavIsAOneSecondPcmFile()
    {
        var w = Doctor.TestWav();
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(w, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(w, 8, 4));
        Assert.Equal(44 + 16000, w.Length);
        Assert.Equal(w.Length - 8, BitConverter.ToInt32(w, 4));
    }

    [Fact]
    public async Task RelayBoundToOneAddressPasses()
    {
        using var http = new HttpClient();
        var r = await Doctor.RelayBindingAsync(IPAddress.Loopback, FreePort(), http, IPAddress.Parse("127.0.0.2"), default);
        Assert.Equal(CheckState.Pass, r.State);
    }

    [Fact]
    public async Task ListenerOnAllAddressesFails()
    {
        using var http = new HttpClient();
        var port = FreePort();
        var any = new TcpListener(IPAddress.Any, port);
        any.Start();
        try
        {
            var r = await Doctor.RelayBindingAsync(IPAddress.Loopback, port, http, IPAddress.Parse("127.0.0.2"), default);
            Assert.Equal(CheckState.Fail, r.State);
        }
        finally { any.Stop(); }
    }

    [Fact]
    public async Task HostOnIpv4OnlyReportsIpv6WithoutRoute()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllBytesAsync(path, new byte[10]);
        await using var server = new LocalFileServer(File.OpenHandle(path), "x.bin", "application/octet-stream");
        using var http = new HttpClient();
        var url = new Uri($"http://localhost:{server.Url.Port}/any/path?q=1");
        var r = await Doctor.HostAsync("subtitles", url, http, default);
        Assert.Equal(CheckState.Pass, r.State);
        Assert.Contains("IPv4 ok", r.Detail);
        if (r.Detail.Contains("IPv6")) Assert.Contains("IPv6 no route", r.Detail);
    }

    [Fact]
    public async Task UnresolvableHostFails()
    {
        using var http = new HttpClient();
        var r = await Doctor.HostAsync("catalog", new Uri("http://nothing.invalid/x"), http, default);
        Assert.Equal(CheckState.Fail, r.State);
    }

    sealed class FetchingVlc : IVlcEngine
    {
        public async Task<(IReadOnlyList<SourceTrack> Tracks, TimeSpan? Duration)> ProbeAsync(Uri s, IReadOnlyList<string> o, CancellationToken ct)
        {
            using var http = new HttpClient();
            var b = await http.GetByteArrayAsync(s, ct);
            return System.Text.Encoding.ASCII.GetString(b, 0, 4) == "RIFF"
                ? ([new("audio", "s16l", 1)], TimeSpan.FromSeconds(1)) : ([], null);
        }
        public void StartStreamOut(Uri source, IReadOnlyList<string> o, string chain, TimeSpan at) { }
        public Task StopStreamOutAsync() => Task.CompletedTask;
        public bool Failed => false;
    }

    [Fact]
    public async Task PlayerCheckServesTheGeneratedFile()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var r = await Doctor.PlayerAsync(new FetchingVlc(), dir, default);
        Assert.Equal(CheckState.Pass, r.State);
        Assert.Empty(Directory.GetFiles(dir));
    }
}
