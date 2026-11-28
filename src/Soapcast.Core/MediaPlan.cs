namespace Soapcast;

/// <summary>One elementary stream of the source, as libVLC reports it. <see cref="Codec"/> is the lower-case,
/// trimmed fourcc ("h264", "hevc", "mp4a", "a52", "eac3", "dts", "opus").</summary>
public sealed record SourceTrack(string Kind, string Codec, int Channels = 0);

public enum PlanKind
{
    /// <summary>The TV plays the original file through the relay; seeking is native.</summary>
    Direct,
    /// <summary>libVLC rewraps the video untouched (and converts the audio when needed).</summary>
    Remux,
    /// <summary>libVLC re-encodes the video too (H.264 720p): heavy for a phone, last resort.</summary>
    TranscodeVideo,
}

public enum TargetKind { Cast, Dlna, Kodi, Roku }

/// <param name="Mux">"ts" or "mkv" for the libVLC output (ignored for Direct).</param>
public sealed record MediaPlan(PlanKind Kind, bool TranscodeAudio, string Mux, string Reason)
{
    public bool UsesVlc => Kind != PlanKind.Direct;
    public string LiveContentType => Mux == "ts" ? "video/mp2t" : "video/x-matroska";

    /// <param name="mustRemux">The source isn't one plain HTTP file (a playlist, RTSP...), so it can't be passed on as is.</param>
    public static MediaPlan For(TargetKind target, string? fileName, IReadOnlyList<SourceTrack> tracks, bool audioPassthrough, bool mustRemux = false)
    {
        var plan = target switch
        {
            TargetKind.Kodi => new(PlanKind.Direct, false, "ts", "Kodi plays the original file"),
            TargetKind.Dlna => ForDlna(fileName, tracks, audioPassthrough),
            TargetKind.Roku => ForRoku(fileName, tracks, audioPassthrough),
            _ => ForCast(fileName, tracks, audioPassthrough),
        };
        return mustRemux && plan.Kind == PlanKind.Direct
            ? plan with { Kind = PlanKind.Remux, Reason = "a playlist or live stream: libVLC turns it into one stream" }
            : plan;
    }

    static string Ext(string? f) => Path.GetExtension(f ?? "").TrimStart('.').ToLowerInvariant();

    /// <summary>Google Cast Default Media Receiver (developers.google.com/cast/docs/media): MP4/WebM/TS, H.264/HEVC/VP9,
    /// AAC/MP3/Opus/FLAC, AC-3/E-AC-3 passthrough only, never DTS; HEVC never in TS. MKV isn't official but is what
    /// VLC's own Chromecast output sends, so HEVC goes out as MKV and H.264 as the official TS. libVLC 3 can't mux
    /// HEVC into fragmented MP4 (timestamp errors).</summary>
    public static MediaPlan ForCast(string? fileName, IReadOnlyList<SourceTrack> tracks, bool audioPassthrough)
    {
        var ext = Ext(fileName);
        var video = tracks.FirstOrDefault(t => t.Kind == "video");
        var audio = tracks.FirstOrDefault(t => t.Kind == "audio");
        var mux = video?.Codec is "hevc" or "hvc1" or "hev1" ? "mkv" : "ts";
        bool videoOk = video is null || video.Codec is "h264" or "avc1" or "hevc" or "hvc1" or "hev1" or "vp9" or "vp8";
        bool audioOk = audio is null || CastAudioOk(audio, audioPassthrough);
        bool containerOk = ext is "mp4" or "m4v" or "mov" || (ext == "webm" && video?.Codec is null or "vp9" or "vp8");
        if (tracks.Count == 0) return new MediaPlan(PlanKind.Remux, true, "mkv", "source not probed: remux with AAC audio to be safe");
        if (!videoOk) return new MediaPlan(PlanKind.TranscodeVideo, true, "ts", $"video {video!.Codec} isn't playable on Cast");
        if (containerOk && audioOk) return new MediaPlan(PlanKind.Direct, false, mux, $"{ext} with {video?.Codec}/{audio?.Codec} plays as is");
        return new MediaPlan(PlanKind.Remux, !audioOk, mux,
            !audioOk ? $"audio {audio!.Codec} ({audio.Channels} ch) needs AAC" : $"{ext} container needs rewrapping");
    }

    /// <summary>DLNA renderers usually play MKV/MP4/TS with H.264/HEVC and AAC/AC-3 as they are; DTS and TrueHD are the
    /// usual failures (many recent TVs dropped DTS). Anything that fails gets the fallback chain, rewrapped as MPEG-TS,
    /// the container every DLNA TV knows.</summary>
    public static MediaPlan ForDlna(string? fileName, IReadOnlyList<SourceTrack> tracks, bool audioPassthrough)
    {
        var ext = Ext(fileName);
        var video = tracks.FirstOrDefault(t => t.Kind == "video");
        var audio = tracks.FirstOrDefault(t => t.Kind == "audio");
        bool videoOk = video is null || video.Codec is "h264" or "avc1" or "hevc" or "hvc1" or "hev1" or "vp9" or "mp4v" or "mpgv" or "mp2v";
        bool audioOk = audio is null || audio.Codec is "mp4a" or "aac" or "mpga" or "mp3" or "a52" or "ac3" or "eac3" or "opus" or "vorb" or "flac" or "araw" or "lpcm";
        bool containerOk = ext is "mp4" or "m4v" or "mkv" or "ts" or "m2ts" or "avi" or "mov" or "webm";
        if (tracks.Count == 0) return new MediaPlan(PlanKind.Direct, false, "ts", "source not probed: try the original file first");
        if (!videoOk) return new MediaPlan(PlanKind.TranscodeVideo, true, "ts", $"video {video!.Codec} is unusual for TVs");
        if (containerOk && audioOk) return new MediaPlan(PlanKind.Direct, false, "ts", $"{ext} with {video?.Codec}/{audio?.Codec} plays as is on most TVs");
        return new MediaPlan(PlanKind.Remux, !audioOk, "ts", !audioOk ? $"audio {audio!.Codec} needs AAC" : $"{ext} container needs rewrapping");
    }

    /// <summary>Roku's media player: MP4/MKV/MOV, H.264/HEVC (4K models), AAC/MP3/AC-3 (E-AC-3 passthrough), no DTS.</summary>
    public static MediaPlan ForRoku(string? fileName, IReadOnlyList<SourceTrack> tracks, bool audioPassthrough)
    {
        var ext = Ext(fileName);
        var video = tracks.FirstOrDefault(t => t.Kind == "video");
        var audio = tracks.FirstOrDefault(t => t.Kind == "audio");
        bool videoOk = video is null || video.Codec is "h264" or "avc1" or "hevc" or "hvc1" or "hev1" or "vp9";
        bool audioOk = audio is null || audio.Codec is "mp4a" or "aac" or "mpga" or "mp3" or "a52" or "ac3" or "flac" || (audio.Codec == "eac3" && audioPassthrough);
        bool containerOk = ext is "mp4" or "m4v" or "mkv" or "mov";
        if (tracks.Count == 0) return new MediaPlan(PlanKind.Direct, false, "mkv", "source not probed: try the original file first");
        if (!videoOk) return new MediaPlan(PlanKind.TranscodeVideo, true, "mkv", $"video {video!.Codec} isn't playable on Roku");
        if (containerOk && audioOk) return new MediaPlan(PlanKind.Direct, false, "mkv", $"{ext} with {video?.Codec}/{audio?.Codec} plays as is");
        return new MediaPlan(PlanKind.Remux, !audioOk, "mkv", !audioOk ? $"audio {audio!.Codec} needs AAC" : $"{ext} container needs rewrapping");
    }

    /// <summary>The next, more compatible plan when a TV rejects this one, or null when nothing is left to try:
    /// original file → rewrap with AAC audio → H.264 720p transcode.</summary>
    public MediaPlan? Next() => Kind switch
    {
        PlanKind.Direct => new MediaPlan(PlanKind.Remux, true, Mux, "the TV rejected the original file: rewrapping with AAC audio"),
        PlanKind.Remux when !TranscodeAudio => this with { TranscodeAudio = true, Reason = "the TV rejected the audio: converting to AAC" },
        PlanKind.Remux => new MediaPlan(PlanKind.TranscodeVideo, true, "ts", "the TV rejected the video: converting to H.264 720p"),
        _ => null,
    };

    /// <summary>libVLC stream-out chain. The HTTP output is bound to loopback; the relay is what the TV talks to.</summary>
    public string SoutChain(int vlcPort, string path = "/live")
    {
        var parts = new List<string>();
        if (Kind == PlanKind.TranscodeVideo || TranscodeAudio)
        {
            var t = new List<string>();
            if (Kind == PlanKind.TranscodeVideo)
                t.Add("vcodec=h264,venc=x264{preset=veryfast,crf=23},vb=0,maxwidth=1280,maxheight=720,fps=30");
            if (TranscodeAudio || Kind == PlanKind.TranscodeVideo)
                t.Add("acodec=mp4a,ab=192,channels=2,samplerate=48000");
            parts.Add("transcode{" + string.Join(",", t) + "}");
        }
        parts.Add($"http{{mux={Mux},mime={LiveContentType},dst=127.0.0.1:{vlcPort}{path}}}");
        return "#" + string.Join(":", parts);
    }

    public static string ContentTypeFor(string? fileName) =>
        Path.GetExtension(fileName ?? "").ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            ".ts" or ".m2ts" => "video/mp2t",
            ".avi" => "video/x-msvideo",
            _ => "video/mp4",
        };

    static bool CastAudioOk(SourceTrack a, bool passthrough) => a.Codec switch
    {
        "mp4a" or "aac" => a.Channels <= 2, // multichannel AAC fails on some receivers: convert to stereo
        "mpga" or "mp3" or "opus" or "vorb" or "flac" => true,
        "a52" or "ac3" or "eac3" => passthrough, // passthrough only, needs an AV receiver/soundbar on HDMI
        _ => false, // DTS, TrueHD, PCM variants
    };
}
