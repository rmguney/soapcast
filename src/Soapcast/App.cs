using Android.Content;

namespace Soapcast.App;

// Process-wide setup and the in-app log; the cast sheet can close and reopen mid-cast.
internal static class App
{
    static bool ready;
    static readonly Queue<string> lines = new();
    public static event Action? LogChanged;

    public static string LogText
    {
        get { lock (lines) return string.Join("\n", lines); }
    }

    public static void Init(Context c)
    {
        CrashLog.Install(c);
        if (ready) return;
        ready = true;
        var app = c.ApplicationContext!;
        Soapcast.Log.Sink = (level, msg) =>
        {
            if (level == 'E') Android.Util.Log.Error("soapcast", msg);
            else if (level == 'W') Android.Util.Log.Warn("soapcast", msg);
            else Android.Util.Log.Info("soapcast", msg);
            lock (lines)
            {
                lines.Enqueue($"{DateTime.Now:HH:mm:ss} {msg}");
                while (lines.Count > 200) lines.Dequeue();
            }
            LogChanged?.Invoke();
        };
        Soapcast.Languages.DisplayName = Ui.LanguageName;
        AppState.Engine ??= new VlcEngine();
        new Settings(app).ImportSourcesFile(app);
    }
}

// Where the current video is; read back by the app that handed it over.
internal sealed class Playback
{
    public TimeSpan StartAt, Position;
    public TimeSpan? Duration;
    public bool Paused;
    public TimeSpan ResumePoint => CastSession.ResumePoint(Position, StartAt);
}
