using Android.Content;

namespace Soapcast.App;

// Only the system's Cast screen may scan and connect (CONFIGURE_WIFI_DISPLAY is signature-level), so the app switches
// wireless display on as root and opens that screen for the user to pick the TV. Output is 720p30 H.264, re-encoded by
// the phone.
internal static class Miracast
{
    public static Task<bool> EnableAsync() => AppState.Root.RunAsync("settings put global wifi_display_on 1");

    public static void OpenCastSettings(Context ctx)
    {
        try { ctx.StartActivity(new Intent("android.settings.CAST_SETTINGS").AddFlags(ActivityFlags.NewTask)); }
        catch (ActivityNotFoundException) { ctx.StartActivity(new Intent(Android.Provider.Settings.ActionSettings).AddFlags(ActivityFlags.NewTask)); }
    }
}
