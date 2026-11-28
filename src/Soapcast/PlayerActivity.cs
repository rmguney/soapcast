using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using LibVLCSharp.Platforms.Android;
using LibVLCSharp.Shared;
using VideoView = LibVLCSharp.Platforms.Android.VideoView;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Soapcast.App;

/// <summary>Full-screen libVLC player on the phone, with the chosen subtitle. Used for "Play on this phone" and for
/// Miracast (the system mirrors this screen to the TV). Tap: pause/resume. Back: returns the position.</summary>
[Activity(Exported = false, Theme = "@android:style/Theme.DeviceDefault.NoActionBar.Fullscreen",
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout)]
public sealed class PlayerActivity : Activity
{
    VideoView? video;
    MediaPlayer? player;
    TextView? overlay;
    Handler? ui;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        var frame = new FrameLayout(this);
        video = new VideoView(this);
        frame.AddView(video);
        overlay = new TextView(this) { TextSize = 14 };
        overlay.SetTextColor(Android.Graphics.Color.White);
        overlay.SetShadowLayer(4, 0, 0, Android.Graphics.Color.Black);
        overlay.SetPadding(32, 24, 32, 24);
        frame.AddView(overlay, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, GravityFlags.Bottom | GravityFlags.Start));
        SetContentView(frame);

        var url = Intent!.GetStringExtra("url")!;
        var options = Intent.GetStringArrayExtra("options") ?? [];
        var sub = Intent.GetStringExtra("sub");
        var start = TimeSpan.FromMilliseconds(Intent.GetLongExtra("start", 0));
        player = new MediaPlayer(AppState.Vlc);
        video.MediaPlayer = player;
        using var media = new Media(AppState.Vlc, new Uri(url), [.. options, $":start-time={start.TotalSeconds:0.###}"]);
        if (sub is not null) media.AddSlave(MediaSlaveType.Subtitle, 4, new Uri("file://" + sub));
        player.EncounteredError += (_, _) => RunOnUiThread(() => Toast.MakeText(this, "Playback error", ToastLength.Long)!.Show());
        player.Play(media);

        frame.Click += (_, _) => { if (player is not null) player.Pause(); ShowOverlay(); };
        ui = new Handler(Looper.MainLooper!);
        ShowOverlay();
        if (Intent.GetBooleanExtra("mirrored", false))
            Toast.MakeText(this, "Keep the phone on while mirroring", ToastLength.Long)!.Show();
    }

    void ShowOverlay()
    {
        if (overlay is null || player is null || ui is null) return;
        ui.RemoveCallbacksAndMessages(null);
        var until = DateTime.UtcNow.AddSeconds(4);
        void Tick()
        {
            if (player is null || overlay is null) return;
            var t = TimeSpan.FromMilliseconds(Math.Max(0, player.Time));
            var d = TimeSpan.FromMilliseconds(Math.Max(0, player.Length));
            overlay.Text = $"{(player.IsPlaying ? "▶" : "❚❚")}  {t:h\\:mm\\:ss} / {d:h\\:mm\\:ss}";
            overlay.Visibility = DateTime.UtcNow < until || !player.IsPlaying ? ViewStates.Visible : ViewStates.Gone;
            ui?.PostDelayed(Tick, 500);
        }
        ui.Post(Tick);
    }

    void SavePosition()
    {
        if (player is null) return;
        AppState.LocalPosition = TimeSpan.FromMilliseconds(Math.Max(0, player.Time));
        AppState.LocalDuration = player.Length > 0 ? TimeSpan.FromMilliseconds(player.Length) : null;
    }

    public override void OnBackPressed()
    {
        SavePosition();
        SetResult(Result.Ok);
        Finish();
    }

    protected override void OnDestroy()
    {
        SavePosition();
        ui?.RemoveCallbacksAndMessages(null);
        var p = player;
        player = null;
        if (video is not null) video.MediaPlayer = null;
        if (p is not null) Task.Run(() => { p.Stop(); p.Dispose(); });
        base.OnDestroy();
    }
}
