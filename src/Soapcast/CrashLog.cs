using System.Text.RegularExpressions;
using Android.Content;
using Android.Runtime;

namespace Soapcast.App;

// Nothing is sent anywhere. Long URL path segments (relay tokens, stream ids) are blanked.
internal static partial class CrashLog
{
    const long MaxBytes = 256 * 1024;
    static string? path;

    public static string? FilePath => path;

    public static void Install(Context c)
    {
        if (path is not null) return;
        path = System.IO.Path.Combine(c.FilesDir!.AbsolutePath, "crash.log");
        AndroidEnvironment.UnhandledExceptionRaiser += (_, e) => Write("crash", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Write("crash", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => Write("unobserved task exception", e.Exception);
    }

    static void Write(string kind, Exception? e)
    {
        var text = Redact($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {kind}: {e}");
        Android.Util.Log.Error("soapcast", text);
        if (path is null) return;
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Delete(path);
            File.AppendAllText(path, text + "\n\n");
        }
        catch (IOException) { }
    }

    public static string Redact(string s) => LongSegment().Replace(s, "…");

    [GeneratedRegex(@"(?<=/)[A-Za-z0-9_-]{16,}(?=[/?#\s]|$)")]
    private static partial Regex LongSegment();
}
