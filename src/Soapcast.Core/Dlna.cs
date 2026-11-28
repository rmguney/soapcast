using System.Globalization;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace Soapcast;

/// <summary>A UPnP/DLNA media renderer (most smart TVs, many Android TVs and some speakers).</summary>
/// <param name="Manufacturer">From the device description; used to suggest a remote-control protocol.</param>
public sealed record DlnaDevice(string Name, string Address, Uri AvTransportControl, string Udn, string Manufacturer = "");

public static class DlnaDiscovery
{
    const string RendererType = "urn:schemas-upnp-org:device:MediaRenderer:1";
    const string AvTransport = "urn:schemas-upnp-org:service:AVTransport:";

    public static async Task<List<DlnaDevice>> FindAsync(HttpClient http, TimeSpan wait, System.Net.IPAddress? bind = null, CancellationToken ct = default)
    {
        var hits = await Ssdp.SearchAsync(RendererType, wait, bind, ct);
        var tasks = hits.Select(async h =>
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                var xml = await http.GetStringAsync(h.Location, cts.Token);
                return ParseDescription(xml, h.Location);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
            {
                Log.W($"dlna description {h.Location.Host}: {e.Message}");
                return null;
            }
        });
        var devices = (await Task.WhenAll(tasks)).OfType<DlnaDevice>();
        return devices.GroupBy(d => d.Udn).Select(g => g.First()).ToList();
    }

    public static DlnaDevice? ParseDescription(string xml, Uri location)
    {
        var doc = XDocument.Parse(xml);
        XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
        var baseUrl = doc.Root?.Element(ns + "URLBase")?.Value is { Length: > 0 } b && Uri.TryCreate(b, UriKind.Absolute, out var bu) ? bu : location;
        foreach (var dev in doc.Descendants(ns + "device"))
        {
            var svc = dev.Element(ns + "serviceList")?.Elements(ns + "service")
                .FirstOrDefault(s => (s.Element(ns + "serviceType")?.Value ?? "").StartsWith(AvTransport, StringComparison.Ordinal));
            var ctl = svc?.Element(ns + "controlURL")?.Value;
            if (ctl is null) continue;
            var name = dev.Element(ns + "friendlyName")?.Value?.Trim();
            return new DlnaDevice(
                string.IsNullOrEmpty(name) ? location.Host : name,
                location.Host,
                new Uri(baseUrl, ctl),
                dev.Element(ns + "UDN")?.Value?.Trim() ?? location.ToString(),
                dev.Element(ns + "manufacturer")?.Value?.Trim() ?? "");
        }
        return null;
    }
}

/// <summary>Drives a DLNA renderer's AVTransport service over SOAP. Subtitles go two ways, since renderers differ: the
/// CaptionInfo extension (DIDL-Lite <c>sec:</c> elements plus the relay's CaptionInfo.sec header) and a generic text/srt
/// resource. Renderers that support neither play without the subtitle.</summary>
public sealed class DlnaTarget(DlnaDevice device, HttpClient http) : ITarget
{
    const string Svc = "urn:schemas-upnp-org:service:AVTransport:1";
    bool sawPlaying;
    TimeSpan? knownDuration;

    public DlnaDevice Device => device;
    public string Name => device.Name;
    public string Address => device.Address;

    async Task<XElement> Soap(string action, string args, CancellationToken ct = default)
    {
        var body =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            $"<s:Body><u:{action} xmlns:u=\"{Svc}\"><InstanceID>0</InstanceID>{args}</u:{action}></s:Body></s:Envelope>";
        using var req = new HttpRequestMessage(HttpMethod.Post, device.AvTransportControl)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/xml"),
        };
        req.Content.Headers.ContentType!.CharSet = "\"utf-8\"";
        // Spelled in capitals on purpose: some renderers answer UPnP 402 "Invalid Args" to "SOAPAction" and only accept
        // "SOAPACTION"; the rest treat header names case-insensitively, as HTTP requires.
        req.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{Svc}#{action}\"");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        using var resp = await http.SendAsync(req, cts.Token);
        var text = await resp.Content.ReadAsStringAsync(cts.Token);
        if (!resp.IsSuccessStatusCode)
        {
            var code = TryFault(text);
            throw new InvalidOperationException($"{device.Name} {action}: HTTP {(int)resp.StatusCode}{(code is null ? "" : $" UPnP error {code}")}");
        }
        return XDocument.Parse(text).Descendants().First(e => e.Name.LocalName == action + "Response");
    }

    static string? TryFault(string xml)
    {
        try { return XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode")?.Value; }
        catch (System.Xml.XmlException) { return null; }
    }

    public static string Didl(PlayRequest r)
    {
        var url = SecurityElement.Escape(r.VideoUrl.ToString());
        var flags = r.Live ? "DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000"
                           : "DLNA.ORG_OP=01;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000";
        var dur = r.Duration is { } d && !r.Live ? $" duration=\"{Hms(d)}.000\"" : "";
        var sb = new StringBuilder();
        sb.Append("<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" ")
          .Append("xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" xmlns:sec=\"http://www.sec.co.kr/\" xmlns:dlna=\"urn:schemas-dlna-org:metadata-1-0/\">")
          .Append("<item id=\"soapcast\" parentID=\"0\" restricted=\"1\">")
          .Append("<dc:title>").Append(SecurityElement.Escape(r.Title)).Append("</dc:title>")
          .Append("<upnp:class>object.item.videoItem.movie</upnp:class>")
          .Append($"<res protocolInfo=\"http-get:*:{r.ContentType}:{flags}\"{dur}>{url}</res>");
        if (r.SubtitleSrt is { } srt)
        {
            var s = SecurityElement.Escape(srt.ToString());
            sb.Append($"<sec:CaptionInfoEx sec:type=\"srt\">{s}</sec:CaptionInfoEx><sec:CaptionInfo sec:type=\"srt\">{s}</sec:CaptionInfo>");
            sb.Append($"<res protocolInfo=\"http-get:*:text/srt:*\">{s}</res>");
        }
        sb.Append("</item></DIDL-Lite>");
        return sb.ToString();
    }

    public async Task PlayAsync(PlayRequest r, CancellationToken ct = default)
    {
        sawPlaying = false;
        knownDuration = r.Duration is { } d ? (r.Live ? d - r.StartAt : d) : null;
        try { await Soap("Stop", "", ct); } catch (Exception e) { Log.I($"dlna stop before load: {e.Message}"); }
        var meta = SecurityElement.Escape(Didl(r));
        await Soap("SetAVTransportURI", $"<CurrentURI>{SecurityElement.Escape(r.VideoUrl.ToString())}</CurrentURI><CurrentURIMetaData>{meta}</CurrentURIMetaData>", ct);
        // Some renderers need a moment between loading and Play (UPnP error 701 "transition not available").
        for (int i = 0; ; i++)
        {
            try { await Soap("Play", "<Speed>1</Speed>", ct); break; }
            catch (InvalidOperationException e) when (i < 5) { Log.I($"dlna play retry: {e.Message}"); await Task.Delay(800, ct); }
        }
        if (!r.Live && r.StartAt > TimeSpan.FromSeconds(1))
        {
            // Seeking only works once the renderer is actually playing.
            for (int i = 0; i < 30 && !ct.IsCancellationRequested; i++)
            {
                if ((await StatusAsync())?.State == "Playing") { await SeekAsync(r.StartAt); break; }
                await Task.Delay(1000, ct);
            }
        }
    }

    public Task PauseAsync() => Soap("Pause", "");
    public Task ResumeAsync() => Soap("Play", "<Speed>1</Speed>");
    public Task SeekAsync(TimeSpan to) => Soap("Seek", $"<Unit>REL_TIME</Unit><Target>{Hms(to)}</Target>");
    public async Task StopAsync() { try { await Soap("Stop", ""); } catch (Exception e) { Log.W($"dlna stop: {e.Message}"); } }

    public async Task<TargetStatus?> StatusAsync()
    {
        try
        {
            var t = await Soap("GetTransportInfo", "");
            var state = t.Elements().FirstOrDefault(e => e.Name.LocalName == "CurrentTransportState")?.Value ?? "";
            var p = await Soap("GetPositionInfo", "");
            var rel = ParseHms(p.Elements().FirstOrDefault(e => e.Name.LocalName == "RelTime")?.Value);
            var dur = ParseHms(p.Elements().FirstOrDefault(e => e.Name.LocalName == "TrackDuration")?.Value);
            if (dur is { } dd && dd > TimeSpan.Zero) knownDuration = dd;
            var mapped = state switch
            {
                "PLAYING" => "Playing",
                "PAUSED_PLAYBACK" or "PAUSED_RECORDING" => "Paused",
                "TRANSITIONING" => "Buffering",
                "STOPPED" or "NO_MEDIA_PRESENT" => sawPlaying ? "Finished" : "Idle",
                _ => state,
            };
            if (mapped == "Playing") sawPlaying = true;
            return new TargetStatus(mapped, rel ?? TimeSpan.Zero, knownDuration);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException or System.Xml.XmlException)
        {
            Log.W($"dlna status: {e.Message}");
            return null;
        }
    }

    public static string Hms(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";

    public static TimeSpan? ParseHms(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s.StartsWith("NOT_IMPLEMENTED")) return null;
        var p = s.Split(':');
        if (p.Length != 3) return null;
        return int.TryParse(p[0], out var h) && int.TryParse(p[1], out var m) && double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var sec)
            ? new TimeSpan(h, m, 0) + TimeSpan.FromSeconds(sec) : null;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
