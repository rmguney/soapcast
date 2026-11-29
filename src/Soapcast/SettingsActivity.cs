using Android.Content.PM;
using Android.Graphics;
using Android.Views;

namespace Soapcast.App;

[Activity(Label = "Settings", Exported = false, Theme = "@style/Soapcast",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
public sealed class SettingsActivity : Activity
{
    TextView log = null!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        App.Init(this);
        var settings = new Settings(this);
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };

        var top = Ui.Row(this);
        top.SetGravity(GravityFlags.CenterVertical);
        top.AddView(Ui.Round(this, Resource.Drawable.ic_key_back, "Back", Finish, Ui.Surface, Ui.Fg),
            new LinearLayout.LayoutParams(Ui.Dp(this, 44), Ui.Dp(this, 44)) { RightMargin = Ui.Dp(this, 12) });
        top.AddView(Ui.Text(this, "Settings", 24, Ui.Fg, bold: true));
        root.AddView(top);

        root.AddView(Ui.Label(this, "Subtitles and titles"));
        root.AddView(Ui.Secondary(this, "Sources", () => Dialogs.Sources(this)), Ui.Full(this, 0, 0));

        root.AddView(Ui.Label(this, "Sound"));
        var passthrough = new Switch(this) { Text = "Dolby passthrough (AV receiver or soundbar)", Checked = settings.AudioPassthrough, TextSize = 15 };
        passthrough.SetTextColor(Ui.Fg);
        passthrough.ThumbTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.Accent);
        passthrough.SetMinHeight(Ui.Dp(this, 52));
        passthrough.CheckedChange += (_, e) => settings.AudioPassthrough = e.IsChecked;
        root.AddView(passthrough);

        root.AddView(Ui.Label(this, "Troubleshooting"));
        root.AddView(Ui.Secondary(this, "Self-check", () => Dialogs.SelfCheck(this)), Ui.Full(this, 0, 5));
        log = Ui.Text(this, "", 11, Ui.Muted);
        log.Typeface = Typeface.Monospace;
        log.SetTextIsSelectable(true);
        log.Visibility = ViewStates.Gone;
        Button? toggle = null;
        toggle = Ui.Secondary(this, "Show log", () =>
        {
            var show = log.Visibility != ViewStates.Visible;
            log.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
            toggle!.Text = show ? "Hide log" : "Show log";
            if (show) ShowLog();
        });
        root.AddView(toggle, Ui.Full(this, 5, 5));
        root.AddView(log);

        var scroll = new ScrollView(this);
        scroll.SetBackgroundColor(Ui.Bg);
        scroll.AddView(root);
        scroll.SetOnApplyWindowInsetsListener(new Ui.Insets(Ui.Dp(this, 20)));
        SetContentView(scroll);
        Ui.StyleBars(this, Ui.Bg);
        App.LogChanged += OnLog;
    }

    void OnLog() => RunOnUiThread(() => { if (log.Visibility == ViewStates.Visible) ShowLog(); });

    void ShowLog() => log.Text = App.LogText is { Length: > 0 } text ? text : "Nothing logged yet.";

    protected override void OnDestroy()
    {
        App.LogChanged -= OnLog;
        base.OnDestroy();
    }
}
