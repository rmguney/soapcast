using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;

namespace Soapcast.App;

/// <summary>Opened by another app with a video ("Open with", "Share", or a player app's external-player option), by
/// a pasted link, or from the launcher. Finds the title and subtitles, lists the TVs on the Wi-Fi plus Miracast and
/// this phone, plays, and on back hands the position to the sending app the way Android video players do.</summary>
[Activity(Label = "Soapcast", MainLauncher = true, Exported = true, Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["http", "https", "content", "file", "rtsp", "rtmp"], DataMimeType = "video/*")]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["http", "https", "content", "file"],
    DataMimeTypes = ["application/x-mpegURL", "application/vnd.apple.mpegurl", "application/dash+xml"])]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["rtsp", "rtsps", "rtmp", "rtmps", "mms"])]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["http", "https"], DataHost = "*",
    // Links without a MIME type, by file extension. Android's pattern matcher stops at the first dot it can, so each
    // extension is listed for paths with up to three more dots.
    DataPathPatterns = [
        ".*\\\\.mkv",
        ".*\\\\..*\\\\.mkv",
        ".*\\\\..*\\\\..*\\\\.mkv",
        ".*\\\\..*\\\\..*\\\\..*\\\\.mkv",
        ".*\\\\.mp4",
        ".*\\\\..*\\\\.mp4",
        ".*\\\\..*\\\\..*\\\\.mp4",
        ".*\\\\..*\\\\..*\\\\..*\\\\.mp4",
        ".*\\\\.m4v",
        ".*\\\\..*\\\\.m4v",
        ".*\\\\..*\\\\..*\\\\.m4v",
        ".*\\\\..*\\\\..*\\\\..*\\\\.m4v",
        ".*\\\\.webm",
        ".*\\\\..*\\\\.webm",
        ".*\\\\..*\\\\..*\\\\.webm",
        ".*\\\\..*\\\\..*\\\\..*\\\\.webm",
        ".*\\\\.avi",
        ".*\\\\..*\\\\.avi",
        ".*\\\\..*\\\\..*\\\\.avi",
        ".*\\\\..*\\\\..*\\\\..*\\\\.avi",
        ".*\\\\.mov",
        ".*\\\\..*\\\\.mov",
        ".*\\\\..*\\\\..*\\\\.mov",
        ".*\\\\..*\\\\..*\\\\..*\\\\.mov",
        ".*\\\\.ts",
        ".*\\\\..*\\\\.ts",
        ".*\\\\..*\\\\..*\\\\.ts",
        ".*\\\\..*\\\\..*\\\\..*\\\\.ts",
        ".*\\\\.m3u8",
        ".*\\\\..*\\\\.m3u8",
        ".*\\\\..*\\\\..*\\\\.m3u8",
        ".*\\\\..*\\\\..*\\\\..*\\\\.m3u8",
        ".*\\\\.mpd",
        ".*\\\\..*\\\\.mpd",
        ".*\\\\..*\\\\..*\\\\.mpd",
        ".*\\\\..*\\\\..*\\\\..*\\\\.mpd"])]
[IntentFilter([Intent.ActionSend], Categories = [Intent.CategoryDefault], DataMimeTypes = ["text/plain", "video/*"])]
public sealed class MainActivity : Activity
{
    Settings settings = null!;
    TextView title = null!, info = null!, status = null!, log = null!;
    EditText link = null!;
    Button fixTitle = null!;
    Spinner langs = null!, subs = null!;
    LinearLayout targetsBox = null!, nowPlaying = null!;
    SeekBar seek = null!;
    Button pauseBtn = null!;
    readonly List<string?> langItems = [];
    readonly List<SubtitleOption> subItems = [];
    List<ITarget> targets = [];
    readonly Queue<string> logLines = new();
    CancellationTokenSource cts = new();
    Intent? waitingForPermission;
    TimeSpan startAt;
    TimeSpan lastPosition;
    TimeSpan? lastDuration;
    bool userSeeking, paused, preparing;
    Handler? poll;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        settings = new Settings(this);
        Soapcast.Log.Sink = (level, msg) =>
        {
            if (level == 'E') Android.Util.Log.Error("soapcast", msg);
            else if (level == 'W') Android.Util.Log.Warn("soapcast", msg);
            else Android.Util.Log.Info("soapcast", msg);
            RunOnUiThread(() => AppendLog(msg));
        };
        Soapcast.Languages.DisplayName = Ui.LanguageName;
        AppState.Engine ??= new VlcEngine();
        BuildUi();
        Ui.StyleBars(this);
        settings.ImportSourcesFile(this);
        if ((int)Build.VERSION.SdkInt >= 33 && CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.PostNotifications], 1);
        HandleIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (Intake.CanHandle(intent)) { Intent = intent; HandleIntent(intent); }
    }

    void HandleIntent(Intent? intent)
    {
        if (!Intake.CanHandle(intent))
        {
            if (AppState.Session?.Target is not null) { ShowSession(AppState.Session); StartPolling(); }
            else
            {
                title.Text = "No video open";
                info.Text = "Share or open a video with Soapcast, or paste a link.";
            }
            _ = RefreshTargets();
            return;
        }
        _ = Open(() => Intake.Read(this, intent!), intent);
        _ = RefreshTargets();
    }

    async Task Open(Func<Handoff> read, Intent? intent)
    {
        preparing = true;
        title.Text = "Looking up…";
        info.Text = "";
        Handoff h;
        try { h = read(); }
        catch (UnauthorizedAccessException) when (intent is not null)
        {
            waitingForPermission = intent;
            RequestPermissions((int)Build.VERSION.SdkInt >= 33 ? [Android.Manifest.Permission.ReadMediaVideo] : [Android.Manifest.Permission.ReadExternalStorage], 2);
            title.Text = "No video open";
            info.Text = "Allow access to videos to open this file.";
            preparing = false;
            return;
        }
        catch (Exception e)
        {
            title.Text = "No video open";
            info.Text = $"Couldn't open this: {e.Message}";
            preparing = false;
            return;
        }
        if (AppState.Session is { } old)
        {
            // The same video handed over again while it plays: keep the running session.
            if (old.Target is not null && old.Source?.Url == h.Source.Url)
            {
                if (h.Owned is not null) await h.Owned.DisposeAsync();
                preparing = false;
                ShowSession(old);
                return;
            }
            await StopPlayback();
            await old.DisposeAsync();
        }
        startAt = h.StartAt;
        lastPosition = TimeSpan.Zero;
        lastDuration = null;
        var s = AppState.Session = new CastSession(AppState.Http, AppState.Engine!, AppState.Root, Net.WifiAddress())
        {
            Sources = settings.Sources,
            ReadLocal = (u, ct) => Intake.ReadLocalAsync(this, u, ct),
            Owned = h.Owned,
        };
        s.SetProvidedSubtitles(h.Subtitles);
        info.Text = h.Source.FileName ?? h.Source.Url.ToString();
        try { await s.PrepareAsync(h.Source, cts.Token); }
        catch (Exception e) { Soapcast.Log.E($"prepare: {e.Message}"); }
        preparing = false;
        ShowSession(s);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == 2 && waitingForPermission is { } i && grantResults.All(g => g == Permission.Granted))
        {
            waitingForPermission = null;
            _ = Open(() => Intake.Read(this, i), null);
        }
    }

    void ShowSession(CastSession s)
    {
        title.Text = s.Title?.Name is { } n ? (s.Title.Year is { } y ? $"{n} ({y})" : n) + EpisodeSuffix(s) : s.DisplayName + EpisodeSuffix(s);
        var trk = string.Join(" · ", s.Tracks.Select(t => t.Kind == "audio" && t.Channels > 0 ? $"{t.Codec} {t.Channels}ch" : t.Codec));
        var lines = new List<string>();
        if (s.Facts?.FileName is { } fn) lines.Add(fn);
        if (trk.Length > 0 || s.Duration is not null) lines.Add($"{trk}{(s.Duration is { } d ? $" · {Fmt(d)}" : "")}");
        if (s.Facts?.IsWebPage == true) lines.Add("This link is a web page, not a video.");
        if (!s.Sources.HasCatalog && s.Sources.Subtitles.Count == 0) lines.Add("No sources set: Settings → Sources.");
        info.Text = string.Join("\n", lines);
        fixTitle.Visibility = s.Sources.HasCatalog ? ViewStates.Visible : ViewStates.Gone;

        langItems.Clear();
        langItems.Add(null);
        langItems.AddRange(s.Subtitles.Select(o => o.Lang).Distinct().OrderBy(Ui.LanguageName, StringComparer.CurrentCultureIgnoreCase));
        var labels = langItems.Select(l => l is null ? "No subtitles" : $"{Ui.LanguageName(l)} ({s.Subtitles.Count(o => o.Lang == l)})").ToList();
        langs.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, labels);
        var want = s.ChosenSubtitle?.Lang ?? settings.LastLanguage;
        langs.SetSelection(Math.Max(0, langItems.IndexOf(want)));
        ShowSubtitles(s);
    }

    void ShowSubtitles(CastSession s)
    {
        var lang = LangAt(langs.SelectedItemPosition);
        subItems.Clear();
        if (lang is not null) subItems.AddRange(s.Subtitles.Where(o => o.Lang == lang));
        subs.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, subItems.Select(o => o.Label).ToList());
        subs.Visibility = subItems.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
        subs.SetSelection(Math.Max(0, s.ChosenSubtitle is null ? 0 : subItems.IndexOf(s.ChosenSubtitle)));
    }

    string? LangAt(int i) => i >= 0 && i < langItems.Count ? langItems[i] : null;

    static string EpisodeSuffix(CastSession s) => s.Guess is { IsEpisode: true } r ? $" · S{r.Season:00}E{r.Episode:00}" : "";

    async Task RefreshTargets()
    {
        targetsBox.RemoveAllViews();
        targetsBox.AddView(Ui.Text(this, "Searching the Wi-Fi for TVs…", 14, Ui.Muted));
        try { targets = await Discovery.FindAsync(this, settings.KodiHosts, cts.Token); }
        catch (Exception e) { Soapcast.Log.W($"discovery: {e.Message}"); targets = []; }
        targetsBox.RemoveAllViews();
        var last = settings.LastTarget;
        foreach (var t in targets.OrderBy(t => Label(t) == last ? 0 : 1).ThenBy(t => CastSession.KindOf(t)))
        {
            var kind = CastSession.KindOf(t) switch
            {
                TargetKind.Kodi => "Kodi",
                TargetKind.Dlna => "DLNA",
                TargetKind.Roku => "Roku (no subtitles)",
                _ => "Google Cast",
            };
            targetsBox.AddView(Ui.Primary(this, $"▶  {t.Name}  ·  {kind}", () => _ = PlayOn(t)), Ui.Spaced(this));
        }
        if (targets.Count == 0)
            targetsBox.AddView(Ui.Text(this, Net.WifiAddress() is null ? "Connect to the TV's Wi-Fi." : "No TVs found on this Wi-Fi.", 14, Ui.Muted));
    }

    static string Label(ITarget t) => $"{CastSession.KindOf(t)}:{t.Name}";

    async Task PlayOn(ITarget t)
    {
        var s = AppState.Session;
        if (s?.Source is null || preparing) { Toast("Open a video first"); return; }
        try
        {
            s.LanAddress = Net.WifiAddress();
            SetStatus(CastSession.KindOf(t) == TargetKind.Dlna
                ? $"Starting on {t.Name}… accept the prompt on the TV if one appears"
                : $"Starting on {t.Name}…");
            // Foreground first: a fallback to a slower format can take a minute.
            CastService.Start(this, $"{title.Text} → {t.Name}");
            await ApplySubtitleChoice(s);
            await s.StartAsync(t, lastPosition > TimeSpan.Zero ? lastPosition : startAt, settings.AudioPassthrough, cts.Token);
            settings.LastTarget = Label(t);
            var how = s.Plan!.Kind switch
            {
                PlanKind.Direct => "original file",
                PlanKind.Remux => s.Plan.TranscodeAudio ? $"rewrapped as {s.Plan.Mux}, audio → AAC" : $"rewrapped as {s.Plan.Mux}",
                _ => "converted to H.264 720p (heavy)",
            } + (s.Fallbacks > 0 ? $", after {s.Fallbacks} fallback{(s.Fallbacks > 1 ? "s" : "")}" : "");
            SetStatus($"Playing on {t.Name} ({how}){(s.FirewallApplied ? "" : " · relay open to the Wi-Fi (no root)")}");
            nowPlaying.Visibility = ViewStates.Visible;
            paused = false;
            pauseBtn.Text = "Pause";
            StartPolling();
        }
        catch (Exception e)
        {
            Soapcast.Log.E($"play on {t.Name}: {e.Message}");
            await StopPlayback();
            SetStatus($"Couldn't start on {t.Name}: {e.Message}");
        }
    }

    async Task ApplySubtitleChoice(CastSession s)
    {
        var pick = LangAt(langs.SelectedItemPosition) is not null && subs.SelectedItemPosition >= 0 && subs.SelectedItemPosition < subItems.Count
            ? subItems[subs.SelectedItemPosition] : null;
        if (pick != s.ChosenSubtitle || (pick is not null && s.SubtitleSrt() is null))
        {
            try { await s.ChooseSubtitleAsync(pick, cts.Token); }
            catch (Exception e) { Soapcast.Log.W($"subtitle download: {e.GetType().Name}: {e.Message} {e.InnerException?.Message}"); Toast("Subtitle download failed; playing without"); await s.ChooseSubtitleAsync(null); }
        }
    }

    void StartPolling()
    {
        poll ??= new Handler(Looper.MainLooper!);
        poll.RemoveCallbacksAndMessages(null);
        async void Tick()
        {
            var s = AppState.Session;
            if (s?.Target is null) return;
            var st = await s.StatusAsync();
            if (st is not null)
            {
                lastPosition = st.Position;
                lastDuration = st.Duration ?? s.Duration;
                if (!userSeeking && lastDuration is { } d && d > TimeSpan.Zero)
                {
                    seek.Max = (int)d.TotalSeconds;
                    seek.Progress = (int)st.Position.TotalSeconds;
                }
                status.Text = $"{st.State} · {Fmt(st.Position)}{(lastDuration is { } dd ? " / " + Fmt(dd) : "")} · {s.Target?.Name}";
                if (st.Ended) { SetStatus("Finished"); await StopPlayback(); return; }
            }
            poll?.PostDelayed(Tick, 1000);
        }
        poll.Post(Tick);
    }

    async Task StopPlayback()
    {
        poll?.RemoveCallbacksAndMessages(null);
        if (AppState.Session is { } s) await s.StopAsync();
        CastService.Stop(this);
        nowPlaying.Visibility = ViewStates.Gone;
    }

    async Task SeekTo(TimeSpan to)
    {
        if (AppState.Session is not { Target: not null } s) return;
        if (to < TimeSpan.Zero) to = TimeSpan.Zero;
        SetStatus($"Seeking to {Fmt(to)}…");
        try { await s.SeekAsync(to, cts.Token); lastPosition = to; }
        catch (Exception e) { Soapcast.Log.E($"seek: {e.Message}"); }
    }

    void PlayHere(bool mirrored)
    {
        var s = AppState.Session;
        if (s?.Source is null) { Toast("Open a video first"); return; }
        _ = Task.Run(async () =>
        {
            await ApplySubtitleChoice(s);
            string? subFile = null;
            if (s.SubtitleSrt() is { } srt)
            {
                subFile = System.IO.Path.Combine(CacheDir!.AbsolutePath, "subtitle.srt");
                await File.WriteAllTextAsync(subFile, srt);
            }
            RunOnUiThread(() =>
            {
                var i = new Intent(this, typeof(PlayerActivity))
                    .PutExtra("url", s.Source.Url.ToString())
                    .PutExtra("options", s.Source.VlcOptions().ToArray())
                    .PutExtra("sub", subFile)
                    .PutExtra("start", (long)(lastPosition > TimeSpan.Zero ? lastPosition : startAt).TotalMilliseconds)
                    .PutExtra("mirrored", mirrored);
                StartActivityForResult(i, 7);
            });
        });
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == 7) { lastPosition = AppState.LocalPosition; lastDuration = AppState.LocalDuration ?? lastDuration; }
    }

    async Task StartMiracast()
    {
        var ok = await Miracast.EnableAsync();
        Toast(ok ? "Pick the TV, then come back and tap Play here (mirrored)"
                 : "Turn on wireless display (⋮ menu), pick the TV, then come back");
        Miracast.OpenCastSettings(this);
    }

    /// <summary>Hands the sending app the position, in both extra styles Android video players use. When nothing
    /// played, it gets back the position it sent, so its resume point survives.</summary>
    void Finish(bool withResult)
    {
        if (withResult)
        {
            var pos = (long)(lastPosition > TimeSpan.Zero ? lastPosition : startAt).TotalMilliseconds;
            var dur = (long)(lastDuration ?? AppState.Session?.Duration ?? TimeSpan.Zero).TotalMilliseconds;
            SetResult(Result.Ok, new Intent().PutExtra("extra_position", pos).PutExtra("extra_duration", dur)
                .PutExtra("position", (int)pos).PutExtra("duration", (int)dur));
        }
        Finish();
    }

    public override void OnBackPressed() => Finish(withResult: true);

    protected override void OnDestroy()
    {
        poll?.RemoveCallbacksAndMessages(null);
        if (AppState.Session?.Target is null) cts.Cancel();
        base.OnDestroy();
    }

    void FixTitleDialog()
    {
        var s = AppState.Session;
        if (s is null || !s.Sources.HasCatalog) return;
        var input = Ui.Field(this, "Title", s.Guess?.Title);
        new AlertDialog.Builder(this).SetTitle("Search title")!.SetView(Padded(input))!
            .SetPositiveButton("Search", async (_, _) =>
            {
                var type = s.Guess?.IsEpisode == true ? "series" : "movie";
                var hits = await new TitleCatalog(AppState.Http, s.Sources.CatalogSearch!).SearchAsync(type, input.Text ?? "", cts.Token);
                if (hits.Count == 0) { Toast("Nothing found"); return; }
                var labels = hits.Take(12).Select(h => h.ToString()).ToArray();
                new AlertDialog.Builder(this).SetTitle("Pick the title")!.SetItems(labels, async (_, e) =>
                {
                    var h = hits[e.Which];
                    var id = s.Guess is { IsEpisode: true } r ? h with { Id = $"{h.Id}:{r.Season}:{r.Episode}" } : h;
                    await s.SetTitleAsync(id, cts.Token);
                    ShowSession(s);
                })!.Show();
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    void SourcesDialog()
    {
        var cfg = settings.Sources;
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var catalog = Ui.Field(this, "Search URL with {type} and {query}", cfg.CatalogSearch);
        var subsField = Ui.Field(this, "name | URL, one per line", string.Join("\n", cfg.Subtitles.Select(x => $"{x.Name} | {x.Url}")));
        subsField.SetMinLines(3);
        subsField.Gravity = GravityFlags.Top | GravityFlags.Start;
        box.AddView(Ui.Text(this, "Title catalog", 13, Ui.Accent, bold: true));
        box.AddView(catalog);
        box.AddView(Ui.Text(this, "Subtitle sources", 13, Ui.Accent, bold: true));
        box.AddView(subsField);
        box.AddView(Ui.Text(this, "Or copy sources.json to Android/data/app.soapcast/files.", 12, Ui.Muted));
        new AlertDialog.Builder(this).SetTitle("Sources")!.SetView(Padded(box))!
            .SetPositiveButton("Save", (_, _) =>
            {
                var list = (subsField.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.Split('|', 2, StringSplitOptions.TrimEntries))
                    .Select(p => p.Length == 2 ? new SubtitleSource(p[0], p[1]) : new SubtitleSource(new Uri(p[0], UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(p[0]).Host : p[0], p[0]))
                    .Where(x => x.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)).ToList();
                var url = catalog.Text?.Trim();
                var next = new SourceConfig(string.IsNullOrEmpty(url) ? null : url, list);
                settings.Sources = next;
                if (AppState.Session is { } s) { s.Sources = next; _ = RefreshSubtitles(s); }
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    async Task RefreshSubtitles(CastSession s)
    {
        await s.RefreshSubtitlesAsync(cts.Token);
        RunOnUiThread(() => ShowSession(s));
    }

    void AddKodiDialog()
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var name = Ui.Field(this, "Name (e.g. Living room)");
        var addr = Ui.Field(this, "IP address");
        var port = Ui.Field(this, "Port", "8080");
        port.InputType = Android.Text.InputTypes.ClassNumber;
        var user = Ui.Field(this, "User", "kodi");
        var pass = Ui.Field(this, "Password");
        pass.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationPassword;
        foreach (var v in new View[] { name, addr, port, user, pass }) box.AddView(v);
        box.AddView(Ui.Text(this, "In Kodi: Settings → Services → Control → allow HTTP control.", 13, Ui.Muted));
        new AlertDialog.Builder(this).SetTitle("Add a Kodi TV")!.SetView(Padded(box))!
            .SetPositiveButton("Save", async (_, _) =>
            {
                var host = new KodiHost(string.IsNullOrWhiteSpace(name.Text) ? $"Kodi {addr.Text}" : name.Text!, addr.Text?.Trim() ?? "",
                    int.TryParse(port.Text, out var p) ? p : 8080, user.Text ?? "", pass.Text ?? "");
                var ok = await new KodiTarget(host, AppState.Http).PingAsync(cts.Token);
                Toast(ok ? $"{host.Name} answered" : $"{host.Name} didn't answer (saved anyway)");
                var list = settings.KodiHosts;
                list.RemoveAll(h => h.Address == host.Address);
                list.Add(host);
                settings.KodiHosts = list;
                await RefreshTargets();
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var pad = Ui.Dp(this, 18);
        root.SetPadding(pad, pad, pad, pad);

        var brand = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var icon = new ImageView(this);
        icon.SetImageResource(Resource.Mipmap.ic_launcher);
        brand.AddView(icon, new LinearLayout.LayoutParams(Ui.Dp(this, 36), Ui.Dp(this, 36)) { RightMargin = Ui.Dp(this, 10) });
        var brandName = Ui.Text(this, "Soapcast", 15, Ui.Amber, bold: true);
        brandName.Gravity = GravityFlags.CenterVertical;
        brand.AddView(brandName, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, Ui.Dp(this, 36)));
        root.AddView(brand);

        title = Ui.Text(this, "No video open", 22, Ui.Fg, bold: true);
        title.SetPadding(0, Ui.Dp(this, 12), 0, Ui.Dp(this, 2));
        info = Ui.Text(this, "", 13, Ui.Muted);
        root.AddView(title);
        root.AddView(info);
        var linkRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        link = Ui.Field(this, "Paste a video link");
        link.SetSingleLine(true);
        linkRow.AddView(link, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        linkRow.AddView(Ui.Secondary(this, "Open", OpenLink));
        root.AddView(linkRow);
        fixTitle = Ui.Secondary(this, "Wrong title?", FixTitleDialog);
        root.AddView(fixTitle, Ui.Spaced(this));

        root.AddView(Ui.Header(this, "Subtitles"));
        langs = new Spinner(this);
        langs.ItemSelected += (_, e) =>
        {
            if (AppState.Session is not { } s) return;
            if (LangAt(e.Position) is { } l) settings.LastLanguage = l;
            ShowSubtitles(s);
        };
        root.AddView(langs);
        subs = new Spinner(this) { Visibility = ViewStates.Gone };
        root.AddView(subs);

        root.AddView(Ui.Header(this, "Play on"));
        targetsBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.AddView(targetsBox);
        var row = Row();
        row.AddView(Ui.Secondary(this, "Search again", () => _ = RefreshTargets()), Ui.Spaced(this, true));
        row.AddView(Ui.Secondary(this, "Add Kodi TV", AddKodiDialog), Ui.Spaced(this, true));
        root.AddView(row);
        var row2 = Row();
        row2.AddView(Ui.Secondary(this, "Screen mirroring", () => _ = StartMiracast()), Ui.Spaced(this, true));
        row2.AddView(Ui.Secondary(this, "Play here (mirrored)", () => PlayHere(true)), Ui.Spaced(this, true));
        root.AddView(row2);
        root.AddView(Ui.Secondary(this, "Play on this phone", () => PlayHere(false)), Ui.Spaced(this));
        root.AddView(Ui.Secondary(this, "Remote control", () => StartActivity(new Intent(this, typeof(RemoteActivity)))), Ui.Spaced(this));

        nowPlaying = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        nowPlaying.AddView(Ui.Header(this, "Now playing"));
        status = Ui.Text(this, "", 14, Ui.Fg);
        nowPlaying.AddView(status);
        seek = new SeekBar(this);
        seek.ProgressTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.Amber);
        seek.ThumbTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.Accent);
        seek.StartTrackingTouch += (_, _) => userSeeking = true;
        seek.StopTrackingTouch += (_, e) => { userSeeking = false; _ = SeekTo(TimeSpan.FromSeconds(seek.Progress)); };
        nowPlaying.AddView(seek);
        var ctl = Row();
        ctl.AddView(Ui.Secondary(this, "−30 s", () => _ = SeekTo(lastPosition - TimeSpan.FromSeconds(30))), Ui.Spaced(this, true));
        pauseBtn = Ui.Secondary(this, "Pause", () => _ = TogglePause());
        ctl.AddView(pauseBtn, Ui.Spaced(this, true));
        ctl.AddView(Ui.Secondary(this, "+30 s", () => _ = SeekTo(lastPosition + TimeSpan.FromSeconds(30))), Ui.Spaced(this, true));
        ctl.AddView(Ui.Secondary(this, "Stop", () => _ = StopPlayback()), Ui.Spaced(this, true));
        nowPlaying.AddView(ctl);
        root.AddView(nowPlaying);

        root.AddView(Ui.Primary(this, "Done", () => Finish(withResult: true)), Ui.Spaced(this));

        root.AddView(Ui.Header(this, "Settings"));
        var srow = Row();
        srow.AddView(Ui.Secondary(this, "Sources", SourcesDialog), Ui.Spaced(this, true));
        root.AddView(srow);
        var pt = Ui.Check(this, "Dolby passthrough (AV receiver or soundbar)", settings.AudioPassthrough);
        pt.CheckedChange += (_, e) => settings.AudioPassthrough = e.IsChecked;
        root.AddView(pt);

        log = Ui.Text(this, "", 11, Ui.Muted);
        log.Typeface = Typeface.Monospace;
        log.Visibility = ViewStates.Gone;
        Button? logToggle = null;
        logToggle = Ui.Secondary(this, "Show log", () =>
        {
            var show = log.Visibility != ViewStates.Visible;
            log.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            logToggle!.Text = show ? "Hide log" : "Show log";
        });
        root.AddView(logToggle, Ui.Spaced(this));
        root.AddView(log);

        var scroll = new ScrollView(this);
        scroll.AddView(root);
        scroll.SetBackgroundColor(Ui.Bg);
        scroll.SetOnApplyWindowInsetsListener(new Insets());
        SetContentView(scroll);
    }

    void OpenLink()
    {
        var text = link.Text ?? "";
        if (string.IsNullOrWhiteSpace(text)) { Toast("Paste a video link first"); return; }
        _ = Open(() => Intake.FromLink(this, text), null);
    }

    async Task TogglePause()
    {
        if (AppState.Session is not { Target: not null } s) return;
        if (paused) await s.ResumeAsync(); else await s.PauseAsync();
        paused = !paused;
        pauseBtn.Text = paused ? "Play" : "Pause";
    }

    sealed class Insets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
            v.SetPadding(bars.Left, bars.Top, bars.Right, bars.Bottom);
            return WindowInsets.Consumed!;
        }
    }

    void AppendLog(string msg)
    {
        logLines.Enqueue($"{DateTime.Now:HH:mm:ss} {msg}");
        while (logLines.Count > 14) logLines.Dequeue();
        log.Text = string.Join("\n", logLines);
    }

    void SetStatus(string s) { status.Text = s; Soapcast.Log.I(s); }
    void Toast(string s) => RunOnUiThread(() => Android.Widget.Toast.MakeText(this, s, ToastLength.Long)!.Show());
    static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    LinearLayout Row() => new(this) { Orientation = Orientation.Horizontal };

    View Padded(View v)
    {
        var f = new FrameLayout(this);
        f.SetPadding(Ui.Dp(this, 20), Ui.Dp(this, 8), Ui.Dp(this, 20), 0);
        f.AddView(v);
        return f;
    }
}
