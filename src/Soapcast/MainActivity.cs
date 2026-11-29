using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Soapcast.Remote;

namespace Soapcast.App;

// The cast sheet: other apps hand videos to this component, so its name stays. No task affinity, so the app icon
// always opens Home rather than a sheet left in Soapcast's task.
[Activity(Label = "Soapcast", Exported = true, Theme = "@style/Soapcast.Sheet", LaunchMode = LaunchMode.SingleTop, TaskAffinity = "",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout, WindowSoftInputMode = SoftInput.AdjustResize)]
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
    TextView title = null!, info = null!, status = null!, fixTitle = null!, subFile = null!, playLine = null!;
    LinearLayout pickBox = null!, chips = null!, grid = null!, playBox = null!;
    SeekBar seek = null!;
    ImageButton pauseBtn = null!;
    Button done = null!;
    List<ITarget> targets = [];
    bool searching, userSeeking, preparing, statusFailing;
    string? pickedLang;
    bool subtitleChosen;
    SubtitleOption? pickedSub;
    readonly CancellationTokenSource cts = new();
    Intent? waitingForPermission;
    Handler? poll;
    string? preferredTv;
    static Playback Play => AppState.Play;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        App.Init(this);
        settings = new Settings(this);
        BuildUi();
        Ui.StyleBars(this, Color.Transparent);
        if (OperatingSystem.IsAndroidVersionAtLeast(33) && CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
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
            if (AppState.Session is { Source: not null } s) { ShowSession(s); if (s.Target is not null) StartPolling(); }
            else { StartActivity(new Intent(this, typeof(HomeActivity))); Finish(); return; }
        }
        else
        {
            preferredTv = intent!.GetStringExtra("tv");
            _ = Open(() => Intake.Read(this, intent), intent);
        }
        _ = RefreshTargets(false);
    }

    async Task Open(Func<Handoff> read, Intent? intent)
    {
        preparing = true;
        ShowPicking(true);
        title.Text = "Looking up…";
        chips.RemoveAllViews();
        subFile.Visibility = ViewStates.Gone;
        info.Text = "";
        status.Text = "";
        Handoff h;
        try { h = read(); }
        catch (UnauthorizedAccessException) when (intent is not null)
        {
            waitingForPermission = intent;
            RequestPermissions(OperatingSystem.IsAndroidVersionAtLeast(33) ? [Android.Manifest.Permission.ReadMediaVideo] : [Android.Manifest.Permission.ReadExternalStorage], 2);
            title.Text = "No video open";
            info.Text = "Allow access to videos to open this file.";
            preparing = false;
            return;
        }
        catch (Exception e)
        {
            Soapcast.Log.E($"open: {e.GetType().Name}: {e.Message}");
            title.Text = "No video open";
            info.Text = $"Couldn't open this: {e.Message}";
            preparing = false;
            return;
        }
        if (AppState.Session is { } old)
        {
            if (old.Target is not null && old.Source?.Url == h.Source.Url)
            {
                if (h.Owned is not null) await h.Owned.DisposeAsync();
                preparing = false;
                ShowSession(old);
                StartPolling();
                return;
            }
            await StopPlayback();
            await old.DisposeAsync();
        }
        AppState.Play = new Playback { StartAt = h.StartAt };
        var app = ApplicationContext!;
        var s = AppState.Session = new CastSession(AppState.Http, AppState.Engine!, AppState.Root, Net.WifiAddress())
        {
            Sources = settings.Sources,
            ReadLocal = (u, ct) => Intake.ReadLocalAsync(app, u, ct),
            Owned = h.Owned,
        };
        s.SetProvidedSubtitles(h.Subtitles);
        info.Text = h.Source.FileName ?? h.Source.Url.ToString();
        try { await s.PrepareAsync(h.Source, cts.Token); }
        catch (Exception e) { Soapcast.Log.E($"prepare: {e.Message}"); }
        preparing = false;
        ResetSubtitlePick();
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
        var trk = string.Join(" · ", s.Tracks.Select(t => t.Kind == "audio" && t.Channels > 0 ? $"{t.Codec} {t.Channels}ch" : t.Codec).Distinct());
        var lines = new List<string>();
        var length = Known(s.Duration);
        if (trk.Length > 0 || length is not null) lines.Add(string.Join(" · ", new[] { trk, length is { } d ? Ui.Time(d) : "" }.Where(x => x.Length > 0)));
        if (Play.StartAt > TimeSpan.Zero) lines.Add($"Resumes at {Ui.Time(Play.StartAt)}");
        if (s.Facts?.IsWebPage == true) lines.Add("This link is a web page, not a video.");
        if (!s.Sources.HasCatalog && s.Sources.Subtitles.Count == 0) lines.Add("No subtitle sources yet: add them in Settings.");
        info.Text = string.Join("\n", lines);
        fixTitle.Visibility = s.Sources.HasCatalog ? ViewStates.Visible : ViewStates.Gone;
        if (!subtitleChosen)
        {
            var want = s.ChosenSubtitle?.Lang ?? settings.LastLanguage;
            if (want is not null && s.Subtitles.Any(o => o.Lang == want)) PickLanguage(s, want);
            subtitleChosen = true;
        }
        ShowChips(s);
        if (s.Target is not null) ShowPlaying(s);
        else ShowPicking(true);
    }

    void ResetSubtitlePick()
    {
        subtitleChosen = false;
        pickedLang = null;
        pickedSub = null;
    }

    void PickLanguage(CastSession s, string? lang)
    {
        pickedLang = lang;
        pickedSub = lang is null ? null : s.ChosenSubtitle?.Lang == lang ? s.ChosenSubtitle : s.Subtitles.FirstOrDefault(o => o.Lang == lang);
        if (lang is not null) settings.LastLanguage = lang;
        ShowChips(s);
    }

    void ShowChips(CastSession s)
    {
        chips.RemoveAllViews();
        var langs = s.Subtitles.GroupBy(o => o.Lang).OrderByDescending(g => g.Key == pickedLang).ThenByDescending(g => g.Count()).Select(g => g.Key).ToList();
        foreach (var l in langs.Take(3))
            chips.AddView(Ui.Chip(this, Ui.LanguageName(l), l == pickedLang, () => PickLanguage(s, l)), ChipSpacing());
        chips.AddView(Ui.Chip(this, langs.Count == 0 ? "None found" : "Off", pickedLang is null, () => PickLanguage(s, null)), ChipSpacing());
        if (langs.Count > 3) chips.AddView(Ui.Chip(this, "More…", false, () => MoreLanguages(s, langs)), ChipSpacing());
        var files = pickedLang is null ? 0 : s.Subtitles.Count(o => o.Lang == pickedLang);
        subFile.Visibility = files > 1 ? ViewStates.Visible : ViewStates.Gone;
        subFile.Text = $"{pickedSub?.Label} · change ({files})";
    }

    LinearLayout.LayoutParams ChipSpacing()
    {
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent);
        lp.RightMargin = Ui.Dp(this, 8);
        return lp;
    }

    void MoreLanguages(CastSession s, List<string> langs)
    {
        var sorted = langs.OrderBy(Ui.LanguageName, StringComparer.CurrentCultureIgnoreCase).ToList();
        var labels = sorted.Select(l => $"{Ui.LanguageName(l)} ({s.Subtitles.Count(o => o.Lang == l)})").ToArray();
        new AlertDialog.Builder(this).SetTitle("Subtitle language")!
            .SetItems(labels, (_, e) => PickLanguage(s, sorted[e.Which]))!.Show();
    }

    void ChooseFile()
    {
        if (AppState.Session is not { } s || pickedLang is null) return;
        var files = s.Subtitles.Where(o => o.Lang == pickedLang).ToList();
        new AlertDialog.Builder(this).SetTitle($"{Ui.LanguageName(pickedLang)} subtitles")!
            .SetItems(files.Select(o => o.Label).ToArray(), (_, e) => { pickedSub = files[e.Which]; ShowChips(s); })!.Show();
    }

    static TimeSpan? Known(TimeSpan? t) => t > TimeSpan.Zero ? t : null;

    static string EpisodeSuffix(CastSession s) => s.Guess is { IsEpisode: true } r ? $" · S{r.Season:00}E{r.Episode:00}" : "";

    async Task RefreshTargets(bool fresh)
    {
        searching = true;
        ShowTiles();
        try { targets = await Discovery.CachedAsync(this, fresh, cts.Token); }
        catch (Exception e) { Soapcast.Log.W($"discovery: {e.Message}"); targets = []; }
        searching = false;
        ShowTiles();
    }

    void ShowTiles()
    {
        grid.RemoveAllViews();
        var prefer = preferredTv ?? settings.LastTarget;
        var tiles = new List<View>();
        foreach (var t in targets.OrderBy(t => Label(t) == prefer ? 0 : 1).ThenBy(CastSession.KindOf))
        {
            var kind = CastSession.KindOf(t) switch
            {
                TargetKind.Kodi => "Kodi",
                TargetKind.Dlna => "DLNA",
                TargetKind.Roku => "Roku · no subtitles",
                _ => "Google Cast",
            };
            var first = Label(t) == prefer;
            tiles.Add(Ui.Tile(this, Resource.Drawable.ic_tv, t.Name, first ? $"{kind} · last" : kind, first, () => _ = PlayOn(t)));
        }
        if (searching) tiles.Add(Ui.Tile(this, Resource.Drawable.ic_tv, "Searching…", "TVs on this Wi-Fi", false, () => { }));
        tiles.Add(Ui.Tile(this, Resource.Drawable.ic_phone, "This phone", null, false, () => PlayHere(false)));
        tiles.Add(Ui.Tile(this, Resource.Drawable.ic_mirror, "Mirror screen", null, false, MirrorDialog));
        for (int i = 0; i < tiles.Count; i += 2)
        {
            var row = Ui.Row(this);
            row.AddView(tiles[i], Ui.Weighted(this));
            if (i + 1 < tiles.Count) row.AddView(tiles[i + 1], Ui.Weighted(this));
            else row.AddView(new View(this), Ui.Weighted(this));
            grid.AddView(row);
        }
        if (!searching && targets.Count == 0)
        {
            var none = Ui.Text(this, Net.WifiAddress() is null ? "Connect to the TV's Wi-Fi to see TVs." : "No TVs found on this Wi-Fi.", 14, Ui.Muted);
            none.SetPadding(Ui.Dp(this, 5), Ui.Dp(this, 6), Ui.Dp(this, 5), 0);
            grid.AddView(none);
        }
    }

    internal static string Label(ITarget t) => $"{CastSession.KindOf(t)}:{t.Name}";

    async Task PlayOn(ITarget t)
    {
        var s = AppState.Session;
        if (s?.Source is null || preparing) { Ui.Toast(this, "Wait until the video is looked up"); return; }
        try
        {
            s.LanAddress = Net.WifiAddress();
            SetStatus(CastSession.KindOf(t) == TargetKind.Dlna
                ? $"Starting on {t.Name}… accept the prompt on the TV if one appears"
                : $"Starting on {t.Name}…");
            // Foreground first: a fallback to a slower format can take a minute.
            CastService.Start(this, $"{title.Text} → {t.Name}");
            await ApplySubtitleChoice(s);
            await s.StartAsync(t, Play.ResumePoint, settings.AudioPassthrough, cts.Token);
            settings.LastTarget = Label(t);
            var how = s.Plan!.Kind switch
            {
                PlanKind.Direct => "original file",
                PlanKind.Remux => s.Plan.TranscodeAudio ? $"rewrapped as {s.Plan.Mux}, audio → AAC" : $"rewrapped as {s.Plan.Mux}",
                _ => "converted to H.264 720p (heavy)",
            } + (s.Fallbacks > 0 ? $", after {s.Fallbacks} fallback{(s.Fallbacks > 1 ? "s" : "")}" : "");
            SetStatus($"Playing on {t.Name} ({how})");
            Play.Paused = false;
            ShowPlaying(s);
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
        if (pickedSub != s.ChosenSubtitle || (pickedSub is not null && s.SubtitleSrt() is null))
        {
            try { await s.ChooseSubtitleAsync(pickedSub, cts.Token); }
            catch (Exception e)
            {
                Soapcast.Log.W($"subtitle download: {e.GetType().Name}: {e.Message} {e.InnerException?.Message}");
                Ui.Toast(this, "Subtitle download failed; playing without");
                await s.ChooseSubtitleAsync(null);
            }
        }
    }

    void ShowPicking(bool on)
    {
        pickBox.Visibility = on ? ViewStates.Visible : ViewStates.Gone;
        playBox.Visibility = on ? ViewStates.Gone : ViewStates.Visible;
    }

    void ShowPlaying(CastSession s)
    {
        ShowPicking(false);
        pauseBtn.SetImageResource(Play.Paused ? Resource.Drawable.ic_play : Resource.Drawable.ic_pause);
        pauseBtn.ContentDescription = Play.Paused ? "Play" : "Pause";
        UpdateLine(s);
    }

    void UpdateLine(CastSession s)
    {
        playLine.Text = $"{s.Target?.Name} · {Ui.Time(Play.Position)}{(Known(Play.Duration) is { } d ? " of " + Ui.Time(d) : "")}";
        done.Text = CallingActivity is null ? "Done" : $"Back to your app at {Ui.Time(Play.ResumePoint)}";
    }

    void StartPolling()
    {
        poll ??= new Handler(Looper.MainLooper!);
        poll.RemoveCallbacksAndMessages(null);
        // async void: an exception here would crash the app, so every await is guarded.
        async void Tick()
        {
            var s = AppState.Session;
            if (s?.Target is null) return;
            TargetStatus? st;
            try { st = await s.StatusAsync(); statusFailing = false; }
            catch (Exception e)
            {
                if (!statusFailing) Soapcast.Log.Caught("status", e);
                statusFailing = true;
                st = null;
            }
            if (st is not null)
            {
                Play.Position = st.Position;
                Play.Duration = Known(st.Duration) ?? Known(s.Duration);
                if (!userSeeking && Play.Duration is { } d && d > TimeSpan.Zero)
                {
                    seek.Max = (int)d.TotalSeconds;
                    seek.Progress = (int)st.Position.TotalSeconds;
                }
                UpdateLine(s);
                if (st.Ended)
                {
                    SetStatus("Finished");
                    try { await StopPlayback(); } catch (Exception e) { Soapcast.Log.Caught("stop", e); }
                    return;
                }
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
        ShowPicking(true);
    }

    async Task SeekTo(TimeSpan to)
    {
        if (AppState.Session is not { Target: not null } s) return;
        if (to < TimeSpan.Zero) to = TimeSpan.Zero;
        SetStatus($"Seeking to {Ui.Time(to)}…");
        try { await s.SeekAsync(to, cts.Token); Play.Position = to; }
        catch (Exception e) { Soapcast.Log.E($"seek: {e.Message}"); }
    }

    async Task TogglePause()
    {
        if (AppState.Session is not { Target: not null } s) return;
        try { if (Play.Paused) await s.ResumeAsync(); else await s.PauseAsync(); }
        catch (Exception e)
        {
            Soapcast.Log.Caught("pause", e);
            Ui.Toast(this, "The TV didn't answer");
            return;
        }
        Play.Paused = !Play.Paused;
        ShowPlaying(s);
    }

    void OpenRemote()
    {
        if (AppState.Session?.Target is not { } t) return;
        RemoteActivity.Open(this, RemoteCatalog.For(targets.Where(x => x.Address == t.Address).Append(t)));
    }

    void PlayHere(bool mirrored)
    {
        var s = AppState.Session;
        if (s?.Source is null || preparing) { Ui.Toast(this, "Wait until the video is looked up"); return; }
        Task.Run(async () =>
        {
            await ApplySubtitleChoice(s);
            string? subPath = null;
            if (s.SubtitleSrt() is { } srt)
            {
                subPath = System.IO.Path.Combine(CacheDir!.AbsolutePath, "subtitle.srt");
                await File.WriteAllTextAsync(subPath, srt);
            }
            RunOnUiThread(() =>
            {
                var i = new Intent(this, typeof(PlayerActivity))
                    .PutExtra("url", s.Source.Url.ToString())
                    .PutExtra("options", s.Source.VlcOptions().ToArray())
                    .PutExtra("sub", subPath)
                    .PutExtra("start", (long)Play.ResumePoint.TotalMilliseconds)
                    .PutExtra("mirrored", mirrored);
                StartActivityForResult(i, 7);
            });
        }).Forget("play here");
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == 7) { Play.Position = AppState.LocalPosition; Play.Duration = AppState.LocalDuration ?? Play.Duration; }
    }

    void MirrorDialog()
    {
        new AlertDialog.Builder(this).SetTitle("Mirror screen")!
            .SetMessage("For a TV that isn't listed: turn on screen mirroring to it, then come back and tap Play here.")!
            .SetPositiveButton("Play here", (_, _) => PlayHere(true))!
            .SetNeutralButton("Open cast settings", async (_, _) =>
            {
                var ok = await Miracast.EnableAsync();
                if (!ok) Ui.Toast(this, "Turn on wireless display (⋮ menu) and pick the TV");
                Miracast.OpenCastSettings(this);
            })!.Show();
    }

    // Both extra styles Android video players use.
    void FinishWithPosition()
    {
        var pos = (long)Play.ResumePoint.TotalMilliseconds;
        var dur = (long)(Play.Duration ?? AppState.Session?.Duration ?? TimeSpan.Zero).TotalMilliseconds;
        SetResult(Result.Ok, new Intent().PutExtra("extra_position", pos).PutExtra("extra_duration", dur)
            .PutExtra("position", (int)pos).PutExtra("duration", (int)dur));
        Finish();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (AppState.Session is { Source: not null } s && !preparing) ShowSession(s);
    }

    public override void OnBackPressed() => FinishWithPosition();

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
        new AlertDialog.Builder(this).SetTitle("Which title is it?")!.SetView(Ui.Padded(this, input))!
            .SetPositiveButton("Search", async (_, _) =>
            {
                var type = s.Guess?.IsEpisode == true ? "series" : "movie";
                List<TitleId> hits;
                try { hits = await new TitleCatalog(AppState.Http, s.Sources.CatalogSearch!).SearchAsync(type, input.Text ?? "", cts.Token); }
                catch (Exception e) { Soapcast.Log.Caught("title search", e); hits = []; }
                if (hits.Count == 0) { Ui.Toast(this, "Nothing found"); return; }
                var labels = hits.Take(12).Select(h => h.ToString()).ToArray();
                new AlertDialog.Builder(this).SetTitle("Pick the title")!.SetItems(labels, async (_, e) =>
                {
                    var h = hits[e.Which];
                    var id = s.Guess is { IsEpisode: true } r ? h with { Id = $"{h.Id}:{r.Season}:{r.Episode}" } : h;
                    try { await s.SetTitleAsync(id, cts.Token); }
                    catch (Exception ex) { Soapcast.Log.Caught("set title", ex); }
                    ResetSubtitlePick();
                    ShowSession(s);
                })!.Show();
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    void BuildUi()
    {
        var root = new FrameLayout(this);
        root.SetBackgroundColor(Ui.Scrim);
        root.Click += (_, _) => FinishWithPosition();

        var body = new LinearLayout(this) { Orientation = Orientation.Vertical, Clickable = true };
        body.SetOnApplyWindowInsetsListener(new Ui.Insets(Ui.Dp(this, 20), top: false));
        var handle = new View(this) { Background = Ui.Shape(this, Ui.KeyEdge, 2) };
        body.AddView(handle, new LinearLayout.LayoutParams(Ui.Dp(this, 40), Ui.Dp(this, 4)) { Gravity = GravityFlags.CenterHorizontal, BottomMargin = Ui.Dp(this, 10) });

        var head = Ui.Row(this);
        var headText = new LinearLayout(this) { Orientation = Orientation.Vertical };
        title = Ui.Text(this, "No video open", 22, Ui.Fg, bold: true);
        info = Ui.Text(this, "", 14, Ui.Muted);
        fixTitle = Ui.Link(this, "Not this title?", FixTitleDialog);
        fixTitle.SetPadding(0, Ui.Dp(this, 6), 0, Ui.Dp(this, 6));
        fixTitle.Visibility = ViewStates.Gone;
        headText.AddView(title);
        headText.AddView(info);
        headText.AddView(fixTitle, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        head.AddView(headText, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        head.AddView(Ui.Round(this, Resource.Drawable.ic_settings, "Settings", () => StartActivity(new Intent(this, typeof(SettingsActivity))), Ui.Surface, Ui.Fg),
            new LinearLayout.LayoutParams(Ui.Dp(this, 44), Ui.Dp(this, 44)) { LeftMargin = Ui.Dp(this, 12) });
        body.AddView(head);
        status = Ui.Text(this, "", 13, Ui.Muted);
        body.AddView(status);

        pickBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        pickBox.AddView(Ui.Label(this, "Subtitles"));
        chips = Ui.Row(this);
        var chipScroll = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        chipScroll.AddView(chips);
        pickBox.AddView(chipScroll);
        subFile = Ui.Link(this, "", ChooseFile);
        subFile.SetPadding(0, Ui.Dp(this, 8), 0, 0);
        subFile.TextSize = 13;
        subFile.Visibility = ViewStates.Gone;
        pickBox.AddView(subFile, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent));
        pickBox.AddView(Ui.Label(this, "Tap where to play"));
        grid = new LinearLayout(this) { Orientation = Orientation.Vertical };
        pickBox.AddView(grid, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { LeftMargin = -Ui.Dp(this, 5), RightMargin = -Ui.Dp(this, 5) });
        var again = Ui.Link(this, "Search again", () => _ = RefreshTargets(true));
        pickBox.AddView(again, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.CenterHorizontal });
        body.AddView(pickBox);

        playBox = Ui.Card(this);
        playBox.Visibility = ViewStates.Gone;
        playLine = Ui.Text(this, "", 14, Ui.Muted);
        playBox.AddView(playLine);
        seek = new SeekBar(this);
        seek.ProgressTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.Accent);
        seek.ThumbTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.Accent);
        seek.ProgressBackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.KeyEdge);
        seek.StartTrackingTouch += (_, _) => userSeeking = true;
        seek.StopTrackingTouch += (_, _) => { userSeeking = false; _ = SeekTo(TimeSpan.FromSeconds(seek.Progress)); };
        playBox.AddView(seek, Ui.Full(this, 10, 10));
        var ctl = Ui.Row(this);
        ctl.SetGravity(GravityFlags.CenterVertical);
        var size = new LinearLayout.LayoutParams(Ui.Dp(this, 48), Ui.Dp(this, 48)) { RightMargin = Ui.Dp(this, 8) };
        var back30 = Ui.Secondary(this, "−30", () => _ = SeekTo(Play.Position - TimeSpan.FromSeconds(30)));
        var fwd30 = Ui.Secondary(this, "+30", () => _ = SeekTo(Play.Position + TimeSpan.FromSeconds(30)));
        back30.ContentDescription = "Back 30 seconds";
        fwd30.ContentDescription = "Forward 30 seconds";
        ctl.AddView(back30, new LinearLayout.LayoutParams(Ui.Dp(this, 56), Ui.Dp(this, 48)) { RightMargin = Ui.Dp(this, 8) });
        pauseBtn = Ui.Round(this, Resource.Drawable.ic_pause, "Pause", () => _ = TogglePause(), Ui.Accent, Ui.OnAccent);
        ctl.AddView(pauseBtn, new LinearLayout.LayoutParams(Ui.Dp(this, 56), Ui.Dp(this, 56)) { RightMargin = Ui.Dp(this, 8) });
        ctl.AddView(fwd30, new LinearLayout.LayoutParams(Ui.Dp(this, 56), Ui.Dp(this, 48)));
        ctl.AddView(new View(this), new LinearLayout.LayoutParams(0, 1, 1f));
        ctl.AddView(Ui.Round(this, Resource.Drawable.ic_remote, "Remote", OpenRemote, Ui.KeyFace, Ui.Fg), size);
        ctl.AddView(Ui.Round(this, Resource.Drawable.ic_stop, "Stop on the TV", () => _ = StopPlayback(), Ui.KeyFace, Ui.Fg),
            new LinearLayout.LayoutParams(Ui.Dp(this, 48), Ui.Dp(this, 48)));
        playBox.AddView(ctl);
        done = Ui.Primary(this, "Done", () => FinishWithPosition());
        playBox.AddView(done, Ui.Full(this, 14, 0));
        body.AddView(playBox, Ui.Full(this, 12, 0));

        var scroll = new ScrollView(this);
        var corners = Ui.Dp(this, 28);
        var sheetBg = new Android.Graphics.Drawables.GradientDrawable();
        sheetBg.SetColor(Ui.Bg);
        sheetBg.SetCornerRadii([corners, corners, corners, corners, 0, 0, 0, 0]);
        scroll.Background = sheetBg;
        scroll.SetPadding(0, Ui.Dp(this, 12), 0, 0);
        scroll.AddView(body);
        root.AddView(scroll, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom) { TopMargin = Ui.Dp(this, 48) });
        SetContentView(root);
    }

    void SetStatus(string s) { status.Text = s; Soapcast.Log.I(s); }
}
