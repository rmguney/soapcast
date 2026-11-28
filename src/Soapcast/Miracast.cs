using Android.Content;

namespace Soapcast.App;

/// <summary>Miracast (Wi-Fi Display) for TVs that take screen mirroring but none of the casting protocols. Android
/// only lets the system's Cast screen scan and connect (CONFIGURE_WIFI_DISPLAY is signature-level), so the app switches
/// wireless display on as root and opens that screen; the user picks the TV there, then plays on the phone while it's
/// mirrored. Output is 720p30 H.264, re-encoded by the phone.</summary>
internal static class Miracast
{
    public static Task<bool> EnableAsync() => AppState.Root.RunAsync("settings put global wifi_display_on 1");

    public static void OpenCastSettings(Context ctx)
    {
        try { ctx.StartActivity(new Intent("android.settings.CAST_SETTINGS").AddFlags(ActivityFlags.NewTask)); }
        catch (ActivityNotFoundException) { ctx.StartActivity(new Intent(Android.Provider.Settings.ActionSettings).AddFlags(ActivityFlags.NewTask)); }
    }
}
