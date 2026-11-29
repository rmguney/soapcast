using System.Net;
using System.Net.Sockets;

namespace Soapcast;

public interface IVlcEngine
{
    Task<(IReadOnlyList<SourceTrack> Tracks, TimeSpan? Duration)> ProbeAsync(Uri source, IReadOnlyList<string> options, CancellationToken ct);
    void StartStreamOut(Uri source, IReadOnlyList<string> options, string soutChain, TimeSpan startAt);
    /// <summary>Waits until libVLC has released its port.</summary>
    Task StopStreamOutAsync();
    /// <summary>Reset by StartStreamOut.</summary>
    bool Failed { get; }
}

/// <summary>False when root isn't available or the script failed.</summary>
public interface IRootShell
{
    Task<bool> RunAsync(string script);
}

public sealed class CastSession(HttpClient http, IVlcEngine vlc, IRootShell? root, IPAddress? lanAddress,
    int relayPort = CastSession.DefaultRelayPort, int vlcPort = 39381) : IAsyncDisposable
{
    public const int DefaultRelayPort = 39380;

    /// <summary>The Wi-Fi address TVs reach the relay on; null until there is Wi-Fi.</summary>
    public IPAddress? LanAddress { get; set; } = lanAddress;
    public MediaSource? Source { get; private set; }
    public StreamFacts? Facts { get; private set; }
    public NameGuess? Guess { get; private set; }
    public TitleId? Title { get; private set; }
    public List<SubtitleOption> Subtitles { get; private set; } = [];
    public SubtitleOption? ChosenSubtitle { get; private set; }
    public IReadOnlyList<SourceTrack> Tracks { get; private set; } = [];
    public TimeSpan? Duration { get; private set; }
    public MediaPlan? Plan { get; private set; }
    // Tests replace it to skip the minute-long DLNA wait.
    internal TimeProvider Clock { get; init; } = TimeProvider.System;
    public ITarget? Target { get; private set; }
    /// <summary>Where the current (live) stream started in the source; 0 for direct playback.</summary>
    public TimeSpan StreamStart { get; private set; }
    public bool FirewallApplied { get; private set; }
    public SourceConfig Sources { get; set; } = SourceConfig.Empty;
    /// <summary>For subtitles handed over as content:// or file:// URIs.</summary>
    public Func<Uri, CancellationToken, Task<byte[]>>? ReadLocal { get; set; }
    /// <summary>Released with the session, such as the loopback server of a local file.</summary>
    public IAsyncDisposable? Owned { get; set; }

    List<SubtitleOption> provided = [];
    SubtitleText? chosenText;
    int liveRuns;
    Relay? relay;

    public async Task PrepareAsync(MediaSource source, CancellationToken ct = default)
    {
        Source = source;
        var probe = vlc.ProbeAsync(source.Url, source.VlcOptions(), ct);
        Facts = await StreamProbe.GetFactsAsync(http, source, ct);
        Guess = NameGuess.Parse(Facts.FileName ?? "");
        // A title from the sending app is cleaner than a file name; keep the file name's year and episode.
        if (source.Title is { Length: > 0 } given)
        {
            var g = NameGuess.Parse(given);
            Guess = g with { Year = g.Year ?? Guess.Year, Season = g.Season ?? Guess.Season, Episode = g.Episode ?? Guess.Episode };
        }
        Log.I($"name: {Guess}");
        if (Facts.IsWebPage) Log.W("this link is a web page, not a video");
        if (!Sources.HasCatalog) Title = null;
        else if (Guess.Title.Count(char.IsLetter) < 2) { Log.W("no usable name: use \"Wrong title?\" to search"); Title = null; }
        else Title = await new TitleCatalog(http, Sources.CatalogSearch!).ResolveAsync(Guess, ct);
        Log.I($"title: {Title?.ToString() ?? "not found"}");
        await RefreshSubtitlesAsync(ct);
        try { (Tracks, Duration) = await probe; }
        catch (Exception e) { Log.W($"probe: {e.Message}"); }
        Log.I($"tracks: {string.Join(", ", Tracks.Select(t => $"{t.Kind}:{t.Codec}{(t.Channels > 0 ? $"/{t.Channels}ch" : "")}"))}");
    }

    public void SetProvidedSubtitles(IEnumerable<SubtitleOption> subs)
    {
        var old = provided;
        provided = subs.ToList();
        Subtitles = [.. provided, .. Subtitles.Where(s => !old.Contains(s))];
    }

    public async Task SetTitleAsync(TitleId t, CancellationToken ct = default)
    {
        Title = t;
        await RefreshSubtitlesAsync(ct);
    }

    public async Task RefreshSubtitlesAsync(CancellationToken ct = default)
    {
        List<SubtitleOption> found = Title is null || Sources.Subtitles.Count == 0 ? []
            : await new SubtitleFinder(http, Sources.Subtitles).FindAsync(Title, Facts, ct: ct);
        Subtitles = [.. provided, .. found];
        Log.I($"subtitles: {Subtitles.Count} in {Subtitles.Select(s => s.Lang).Distinct().Count()} languages");
    }

    public async Task ChooseSubtitleAsync(SubtitleOption? o, CancellationToken ct = default)
    {
        ChosenSubtitle = o;
        chosenText = null;
        if (o is not null)
        {
            var url = new Uri(o.Url);
            var bytes = url.Scheme is "http" or "https" ? await http.GetByteArrayAsync(url, ct)
                : ReadLocal is { } read ? await read(url, ct)
                : throw new InvalidOperationException($"can't read {url.Scheme} subtitles");
            chosenText = SubtitleText.Parse(SubtitleText.Decode(bytes, o.Lang));
            Log.I($"subtitle {o.Label}: {chosenText.Cues.Count} cues");
        }
        UpdateRelaySubtitle();
    }

    public string? SubtitleSrt(TimeSpan offset = default) => chosenText?.ToSrt(offset);

    void UpdateRelaySubtitle()
    {
        if (relay is null) return;
        relay.Vtt = chosenText?.ToVtt(StreamStart);
        relay.Srt = chosenText?.ToSrt(StreamStart);
    }

    public async Task StartAsync(ITarget target, TimeSpan startAt, bool audioPassthrough, CancellationToken ct = default)
    {
        if (Source is null) throw new InvalidOperationException("nothing to play");
        if (Facts?.IsWebPage == true) throw new InvalidOperationException("this link is a web page, not a video");
        if (Target is not null && Target != target) await StopAsync();
        Target = target;
        var kind = KindOf(target);
        Plan = MediaPlan.For(kind, Facts?.FileName, Tracks, audioPassthrough, Source.NeedsRemux);
        Log.I($"plan: {Describe(Plan)} ({Plan.Reason})");

        if (LanAddress is null) throw new InvalidOperationException("connect to the TV's Wi-Fi first");
        if (relay is not null && !relay.Address.Equals(LanAddress)) { await relay.DisposeAsync(); relay = null; }
        if (relay is null)
        {
            relay = new Relay(LanAddress, relayPort, http);
            relay.Start();
        }
        relay.Rotate();
        relay.Client = IPAddress.TryParse(target.Address, out var tv) ? tv.MapToIPv4() : null;
        FirewallApplied = root is not null && await root.RunAsync(Firewall.Lock(relayPort, target.Address));
        if (!FirewallApplied) Log.I($"no root, so no firewall rule: the relay serves only {target.Address}");

        Fallbacks = 0;
        while (true)
        {
            string? failure;
            try
            {
                await PlayFromAsync(startAt, ct);
                failure = kind == TargetKind.Kodi ? null : await WatchStartAsync(kind, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is not OperationCanceledException)
            {
                failure = e.Message;
            }
            if (failure is null) return;
            var next = kind == TargetKind.Kodi ? null : Plan.Next();
            Log.W($"{target.Name}: {failure}");
            if (next is null) throw new InvalidOperationException($"{target.Name} couldn't play this stream: {failure}");
            Plan = next;
            Fallbacks++;
            Log.I($"fallback {Fallbacks}: {Describe(Plan)} ({Plan.Reason})");
        }
    }

    public int Fallbacks { get; private set; }

    /// <summary>Handing back 0 when nothing played would reset the sending app's resume point.</summary>
    public static TimeSpan ResumePoint(TimeSpan played, TimeSpan given) => played > TimeSpan.Zero ? played : given;

    public static TargetKind KindOf(ITarget t) => t switch
    {
        KodiTarget => TargetKind.Kodi,
        DlnaTarget => TargetKind.Dlna,
        RokuTarget => TargetKind.Roku,
        _ => TargetKind.Cast,
    };

    static string Describe(MediaPlan p) => p.Kind switch
    {
        PlanKind.Direct => "Direct",
        PlanKind.Remux => $"Remux {p.Mux}{(p.TranscodeAudio ? " + AAC" : "")}",
        _ => $"Transcode H.264 {p.Mux}",
    };

    // Null when playing or still buffering; otherwise why the TV rejected it.
    async Task<string?> WatchStartAsync(TargetKind kind, CancellationToken ct)
    {
        var start = Clock.GetUtcNow();
        var idleLimit = kind == TargetKind.Dlna ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(12);
        var total = kind == TargetKind.Dlna ? TimeSpan.FromSeconds(75) : TimeSpan.FromSeconds(45);
        while (Clock.GetUtcNow() - start < total)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500), Clock, ct);
            var s = await Target!.StatusAsync();
            switch (s?.State)
            {
                case "Playing" or "Paused": return null;
                case "Error": return "the TV reported a playback error";
                // DLNA TVs can hold the first load behind an on-screen "allow this device?" prompt.
                case "Idle" or "Finished" when Clock.GetUtcNow() - start > idleLimit:
                    return "the TV stopped right after loading";
            }
        }
        return null; // still buffering: a slow source, not a format problem
    }

    async Task PlayFromAsync(TimeSpan at, CancellationToken ct)
    {
        var plan = Plan!;
        // Same token for the whole session: a TV that loads late (e.g. after an "allow" prompt) still finds it.
        if (plan.UsesVlc)
        {
            StreamStart = at;
            await vlc.StopStreamOutAsync();
            // A fresh loopback port per restart, so a stream-out still shutting down can't block the new one.
            var port = vlcPort + (liveRuns++ % 8);
            vlc.StartStreamOut(Source!.Url, Source.VlcOptions(), plan.SoutChain(port), at);
            relay!.Upstream = new Uri($"http://127.0.0.1:{port}/live");
            relay.ContentType = plan.LiveContentType;
            relay.Live = true;
            if (!await WaitForPort(port, TimeSpan.FromSeconds(30), ct) || vlc.Failed)
                throw new InvalidOperationException("libVLC couldn't start converting this stream");
            await Task.Delay(1500, ct);
            if (vlc.Failed) throw new InvalidOperationException("libVLC failed while converting this stream");
        }
        else
        {
            StreamStart = TimeSpan.Zero;
            await vlc.StopStreamOutAsync();
            relay!.Upstream = Source!.Url;
            relay.UpstreamHeaders = Source.Headers;
            relay.ContentType = MediaPlan.ContentTypeFor(Facts?.FileName);
            relay.Live = false;
        }
        UpdateRelaySubtitle();
        await Target!.PlayAsync(new PlayRequest(
            relay.VideoUrl, relay.ContentType, plan.UsesVlc, DisplayName,
            chosenText is null ? null : relay.VttUrl, chosenText is null ? null : relay.SrtUrl, ChosenSubtitle?.Lang,
            Duration, at), ct);
    }

    static async Task<bool> WaitForPort(int port, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until && !ct.IsCancellationRequested)
        {
            try
            {
                using var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port, ct);
                return true;
            }
            catch (SocketException) { await Task.Delay(300, ct); }
        }
        return false;
    }

    /// <summary>Position in the source (adds the live stream's start offset).</summary>
    public async Task<TargetStatus?> StatusAsync()
    {
        if (Target is null) return null;
        var s = await Target.StatusAsync();
        if (s is null) return null;
        return s with { Position = s.Position + StreamStart, Duration = Duration ?? (Plan?.UsesVlc == true ? null : s.Duration) };
    }

    public async Task SeekAsync(TimeSpan to, CancellationToken ct = default)
    {
        if (Target is null || Plan is null) return;
        if (Plan.UsesVlc) await PlayFromAsync(to, ct); // a live remux can't seek
        else await Target.SeekAsync(to);
    }

    public Task PauseAsync() => Target?.PauseAsync() ?? Task.CompletedTask;
    public Task ResumeAsync() => Target?.ResumeAsync() ?? Task.CompletedTask;

    public async Task StopAsync()
    {
        if (Target is { } t)
        {
            Target = null;
            // An unreachable TV must not keep the stream-out, relay and firewall rule alive.
            try { await t.StopAsync(); }
            catch (Exception e) { Log.Caught($"{t.Name}: stop", e); }
            finally { await t.DisposeAsync(); }
        }
        await vlc.StopStreamOutAsync();
        if (relay is not null) { await relay.DisposeAsync(); relay = null; }
        if (FirewallApplied && root is not null) await root.RunAsync(Firewall.Remove());
        FirewallApplied = false;
    }

    public string DisplayName => Title?.Name ?? (Guess?.Title is { Length: > 0 } r ? r : null) ?? Source?.Title ?? Facts?.FileName ?? "Video";

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (Owned is not null) { await Owned.DisposeAsync(); Owned = null; }
    }
}
