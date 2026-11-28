using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Soapcast.App;

/// <summary>Keeps the process (relay, libVLC remux, TV connection) alive while casting, with a Stop action.</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
internal sealed class CastService : Service
{
    const string Channel = "cast";
    const string ActionStop = "app.soapcast.STOP";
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
        if (intent?.Action == ActionStop)
        {
            _ = Task.Run(async () =>
            {
                if (AppState.Session is { } s) await s.StopAsync();
                StopSelf();
            });
            return StartCommandResult.NotSticky;
        }
        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        nm.CreateNotificationChannel(new NotificationChannel(Channel, "Casting", NotificationImportance.Low));
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var stop = PendingIntent.GetService(this, 1, new Intent(this, typeof(CastService)).SetAction(ActionStop),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var n = new Notification.Builder(this, Channel)
            .SetContentTitle("Soapcast")
            .SetContentText(intent?.GetStringExtra("text") ?? "Casting")
            .SetSmallIcon(Resource.Drawable.ic_launcher_monochrome)
            .SetContentIntent(open)
            .SetOngoing(true)
            .AddAction(new Notification.Action.Builder(null, "Stop", stop).Build())
            .Build();
        StartForeground(1, n, ForegroundService.TypeMediaPlayback);
        if (wake is null)
        {
            wake = ((PowerManager)GetSystemService(PowerService)!).NewWakeLock(WakeLockFlags.Partial, "soapcast:cast");
            wake!.Acquire();
        }
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        if (wake?.IsHeld == true) wake.Release();
        wake = null;
        base.OnDestroy();
    }
}
