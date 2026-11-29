using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Soapcast.App;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
internal sealed class CastService : Service
{
    const string Channel = "cast";
    const string ActionStop = "app.soapcast.STOP";
    const string ActionPause = "app.soapcast.PAUSE";
    string text = "Casting";
    PowerManager.WakeLock? wake;

    public static void Start(Context ctx, string text)
    {
        var i = new Intent(ctx, typeof(CastService)).PutExtra("text", text);
        ctx.StartForegroundService(i);
    }

    public static void Stop(Context ctx) => ctx.StopService(new Intent(ctx, typeof(CastService)));

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        App.Init(this);
        if (intent?.Action == ActionPause)
        {
            Task.Run(async () =>
            {
                if (AppState.Session is not { Target: not null } s) return;
                if (AppState.Play.Paused) await s.ResumeAsync(); else await s.PauseAsync();
                AppState.Play.Paused = !AppState.Play.Paused;
                Post();
            }).Forget("pause from notification");
            return StartCommandResult.NotSticky;
        }
        if (intent?.Action == ActionStop)
        {
            Task.Run(async () =>
            {
                if (AppState.Session is { } s) await s.StopAsync();
                StopSelf();
            }).Forget("stop from notification");
            return StartCommandResult.NotSticky;
        }
        text = intent?.GetStringExtra("text") ?? text;
        Post();
        if (wake is null)
        {
            wake = ((PowerManager)GetSystemService(PowerService)!).NewWakeLock(WakeLockFlags.Partial, "soapcast:cast");
            wake!.Acquire();
        }
        return StartCommandResult.NotSticky;
    }

    void Post()
    {
        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        nm.CreateNotificationChannel(new NotificationChannel(Channel, "Casting", NotificationImportance.Low));
        var pause = PendingIntent.GetService(this, 2, new Intent(this, typeof(CastService)).SetAction(ActionPause),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var stop = PendingIntent.GetService(this, 1, new Intent(this, typeof(CastService)).SetAction(ActionStop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var n = new Notification.Builder(this, Channel)
            .SetContentTitle("Soapcast")
            .SetContentText(text)
            .SetSmallIcon(Resource.Drawable.ic_launcher_monochrome)
            .SetContentIntent(open)
            .SetOngoing(true)
            .AddAction(new Notification.Action.Builder(null, AppState.Play.Paused ? "Play" : "Pause", pause).Build())
            .AddAction(new Notification.Action.Builder(null, "Stop", stop).Build())
            .Build();
        StartForeground(1, n, ForegroundService.TypeMediaPlayback);
    }

    public override void OnDestroy()
    {
        if (wake?.IsHeld == true) wake.Release();
        wake = null;
        base.OnDestroy();
    }
}
