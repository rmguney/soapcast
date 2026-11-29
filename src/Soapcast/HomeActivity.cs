using Android.Content;
using Android.Content.PM;
using Android.Views;
using Soapcast.Remote;
using AUri = Android.Net.Uri;

namespace Soapcast.App;

[Activity(Label = "Soapcast", MainLauncher = true, Exported = true, Theme = "@style/Soapcast", LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
public sealed class HomeActivity : Activity
{
    LinearLayout tvs = null!, nowBox = null!;
    TextView note = null!, nowLine = null!;
    readonly CancellationTokenSource cts = new();
    Settings settings = null!;
    List<ITarget> targets = [];
    string? pendingTv;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        App.Init(this);
        settings = new Settings(this);
        BuildUi();
        Ui.StyleBars(this, Ui.Bg);
        _ = Refresh(false);
        if (Intent?.GetBooleanExtra("selfcheck", false) == true) Dialogs.SelfCheck(this);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.GetBooleanExtra("selfcheck", false) == true) Dialogs.SelfCheck(this);
    }

    protected override void OnResume()
    {
        base.OnResume();
        var s = AppState.Session;
        nowBox.Visibility = s?.Target is null ? ViewStates.Gone : ViewStates.Visible;
        if (s?.Target is { } t) nowLine.Text = $"{s.DisplayName} on {t.Name}";
    }

    protected override void OnDestroy()
    {
        cts.Cancel();
        base.OnDestroy();
    }

    async Task Refresh(bool fresh)
    {
        note.Text = "Searching the Wi-Fi for TVs…";
        try { targets = await Discovery.CachedAsync(this, fresh, cts.Token); }
        catch (Exception e) { Soapcast.Log.W($"discovery: {e.Message}"); targets = []; }
        ShowTvs();
    }

    void ShowTvs()
    {
        tvs.RemoveAllViews();
        note.Text = targets.Count > 0 ? "" : Net.WifiAddress() is null ? "Connect to the TV's Wi-Fi to see TVs." : "No TVs found on this Wi-Fi.";
        foreach (var tv in targets.GroupBy(t => t.Address))
        {
            var cast = tv.OrderBy(CastSession.KindOf).First();
            var remotes = RemoteCatalog.For(tv);
            var card = Ui.Card(this);
            var head = Ui.Row(this);
            head.SetGravity(GravityFlags.CenterVertical);
            var icon = new ImageView(this) { Background = Ui.Shape(this, Ui.KeyFace, 14) };
            icon.SetImageResource(Resource.Drawable.ic_tv);
            icon.ImageTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.Accent);
            icon.SetScaleType(ImageView.ScaleType.Center);
            head.AddView(icon, new LinearLayout.LayoutParams(Ui.Dp(this, 48), Ui.Dp(this, 48)) { RightMargin = Ui.Dp(this, 12) });
            var names = new LinearLayout(this) { Orientation = Orientation.Vertical };
            names.AddView(Ui.Text(this, cast.Name, 18, Ui.Fg, bold: true));
            var kinds = string.Join(" · ", tv.Select(t => KindName(CastSession.KindOf(t))).Distinct());
            names.AddView(Ui.Text(this, remotes.Count == 0 ? $"{kinds} · casting only" : kinds, 13, Ui.Muted));
            head.AddView(names, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
            if (settings.KodiHosts.Any(h => h.Address == tv.Key)) head.AddView(Ui.Link(this, "Forget", () => Forget(tv.Key, cast.Name)));
            card.AddView(head);
            var buttons = Ui.Row(this);
            if (remotes.Count > 0) buttons.AddView(Ui.Primary(this, "Remote", () => RemoteActivity.Open(this, remotes), Resource.Drawable.ic_remote), Ui.Weighted(this));
            buttons.AddView(Ui.Secondary(this, "Play a video", () => PickVideo(cast), Resource.Drawable.ic_play), Ui.Weighted(this));
            card.AddView(buttons, Ui.Full(this, 10, 0));
            tvs.AddView(card, Ui.Full(this, 6, 6));
        }
    }

    void Forget(string address, string name) =>
        new AlertDialog.Builder(this).SetMessage($"Forget {name}?")!
            .SetPositiveButton("Forget", (_, _) =>
            {
                var list = settings.KodiHosts;
                list.RemoveAll(h => h.Address == address);
                settings.KodiHosts = list;
                targets.RemoveAll(t => t.Address == address);
                ShowTvs();
                _ = Refresh(true);
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();

    static string KindName(TargetKind k) => k switch
    {
        TargetKind.Kodi => "Kodi",
        TargetKind.Dlna => "DLNA",
        TargetKind.Roku => "Roku",
        _ => "Google Cast",
    };

    void PickVideo(ITarget? tv)
    {
        pendingTv = tv is null ? null : MainActivity.Label(tv);
        new AlertDialog.Builder(this).SetTitle("Play a video")!.SetItems(["Choose a video file", "Paste a link"], (_, e) =>
        {
            if (e.Which == 0)
                StartActivityForResult(new Intent(Intent.ActionOpenDocument).AddCategory(Intent.CategoryOpenable).SetType("video/*"), 3);
            else PasteLink();
        })!.Show();
    }

    void PasteLink()
    {
        var clip = (ClipboardManager?)GetSystemService(ClipboardService);
        var copied = Intake.FindLink(clip?.PrimaryClip?.GetItemAt(0)?.Text);
        var field = Ui.Field(this, "Video link", copied);
        field.SetSingleLine(true);
        new AlertDialog.Builder(this).SetTitle("Paste a link")!.SetView(Ui.Padded(this, field))!
            .SetPositiveButton("Open", (_, _) =>
            {
                if (Intake.FindLink(field.Text) is { } link) Launch(AUri.Parse(link)!);
                else Ui.Toast(this, "That isn't a link");
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == 3 && resultCode == Result.Ok && data?.Data is { } uri) Launch(uri);
    }

    void Launch(AUri uri) => StartActivity(new Intent(this, typeof(MainActivity)).SetAction(Intent.ActionView).SetData(uri)
        .PutExtra("tv", pendingTv).AddFlags(ActivityFlags.GrantReadUriPermission));

    void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var top = Ui.Row(this);
        top.SetGravity(GravityFlags.CenterVertical);
        var logo = new ImageView(this);
        logo.SetImageResource(Resource.Mipmap.ic_launcher);
        top.AddView(logo, new LinearLayout.LayoutParams(Ui.Dp(this, 36), Ui.Dp(this, 36)) { RightMargin = Ui.Dp(this, 10) });
        top.AddView(Ui.Text(this, "Soapcast", 16, Ui.Accent, bold: true), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        top.AddView(Ui.Round(this, Resource.Drawable.ic_settings, "Settings", () => StartActivity(new Intent(this, typeof(SettingsActivity))), Ui.Surface, Ui.Fg),
            new LinearLayout.LayoutParams(Ui.Dp(this, 44), Ui.Dp(this, 44)));
        root.AddView(top);

        nowBox = Ui.Card(this);
        nowBox.Visibility = ViewStates.Gone;
        nowBox.AddView(Ui.Label(this, "Now playing"));
        nowLine = Ui.Text(this, "", 15, Ui.Fg, bold: true);
        nowBox.AddView(nowLine);
        nowBox.AddView(Ui.Primary(this, "Open controls", () => StartActivity(new Intent(this, typeof(MainActivity)))), Ui.Full(this, 10, 0));
        root.AddView(nowBox, Ui.Full(this, 16, 0));

        var titleRow = Ui.Row(this);
        titleRow.SetGravity(GravityFlags.CenterVertical);
        titleRow.AddView(Ui.Text(this, "Your TVs", 28, Ui.Fg, bold: true), new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        titleRow.AddView(Ui.Link(this, "Search again", () => _ = Refresh(true)));
        root.AddView(titleRow, Ui.Full(this, 16, 4));
        note = Ui.Text(this, "", 14, Ui.Muted);
        root.AddView(note);
        tvs = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.AddView(tvs);
        root.AddView(Ui.Outline(this, "Add a TV", () => Dialogs.AddTv(this, () => _ = Refresh(true)), Resource.Drawable.ic_plus), Ui.Full(this, 10, 0));
        root.AddView(Ui.Secondary(this, "Play a video", () => PickVideo(null), Resource.Drawable.ic_play), Ui.Full(this, 10, 0));
        var hint = Ui.Text(this, "Or share a video to Soapcast from any app.", 13, Ui.Muted);
        hint.Gravity = GravityFlags.CenterHorizontal;
        root.AddView(hint, Ui.Full(this, 18, 0));

        var scroll = new ScrollView(this);
        scroll.SetBackgroundColor(Ui.Bg);
        scroll.AddView(root);
        scroll.SetOnApplyWindowInsetsListener(new Ui.Insets(Ui.Dp(this, 20)));
        SetContentView(scroll);
    }
}
