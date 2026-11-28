using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;

namespace Soapcast.App;

/// <summary>Dark theme in the icon's palette: amber and cream on dark brown.</summary>
internal static class Ui
{
    public static readonly Color Bg = Color.ParseColor("#17120C");
    public static readonly Color Card = Color.ParseColor("#2B2117");
    public static readonly Color Amber = Color.ParseColor("#F2A541");
    public static readonly Color Accent = Color.ParseColor("#F5B661");
    public static readonly Color Fg = Color.ParseColor("#FFF3DD");
    public static readonly Color OnAmber = Color.ParseColor("#2A1B08");
    public static readonly Color Muted = Color.ParseColor("#B3A084");
    public static readonly Color KeyFace = Color.ParseColor("#33281D");
    public static readonly Color KeyEdge = Color.ParseColor("#4A3B2B");
    public static readonly Color PowerRed = Color.ParseColor("#9E3324");

    public static int Dp(Context c, float v) => (int)(v * c.Resources!.DisplayMetrics!.Density);

    /// <summary>A remote-control key: a raised rounded face with a drawn icon, and a press ripple.</summary>
    public static View Key(Context c, int icon, string label, Action onClick, Color? face = null, Color? iconColor = null)
    {
        var shape = new GradientDrawable();
        shape.SetColor(face ?? KeyFace);
        shape.SetStroke(Dp(c, 1), face is null ? KeyEdge : Color.Argb(90, 0, 0, 0));
        shape.SetCornerRadius(Dp(c, 22));
        var b = new ImageButton(c)
        {
            Background = new RippleDrawable(ColorStateList.ValueOf(Color.Argb(80, 242, 165, 65)), shape, null),
            ContentDescription = label,
            Elevation = Dp(c, 3),
        };
        b.SetImageResource(icon);
        b.ImageTintList = ColorStateList.ValueOf(iconColor ?? Fg);
        b.SetScaleType(ImageView.ScaleType.Center);
        b.TooltipText = label;
        b.Click += (_, _) => { b.PerformHapticFeedback(FeedbackConstants.VirtualKey); onClick(); };
        return b;
    }

    public static Drawable Panel(Context c)
    {
        var g = new GradientDrawable();
        g.SetColor(Card);
        g.SetCornerRadius(Dp(c, 18));
        return g;
    }

    public static LinearLayout.LayoutParams KeyLayout(Context c, bool square = false)
    {
        var lp = square ? new LinearLayout.LayoutParams(Dp(c, 52), Dp(c, 52)) : new LinearLayout.LayoutParams(0, Dp(c, 56), 1f);
        lp.SetMargins(Dp(c, 4), Dp(c, 5), Dp(c, 4), Dp(c, 5));
        return lp;
    }

    static Drawable Pill(Context c, Color fill)
    {
        var shape = new GradientDrawable();
        shape.SetColor(fill);
        shape.SetCornerRadius(Dp(c, 14));
        return new RippleDrawable(ColorStateList.ValueOf(Color.Argb(70, 242, 165, 65)), shape, null);
    }

    public static TextView Text(Context c, string s, int sp, Color color, bool bold = false)
    {
        var t = new TextView(c) { Text = s, TextSize = sp };
        t.SetTextColor(color);
        if (bold) t.SetTypeface(null, TypefaceStyle.Bold);
        t.SetPadding(0, Dp(c, 2), 0, Dp(c, 2));
        return t;
    }

    public static TextView Header(Context c, string s)
    {
        var t = Text(c, s, 13, Accent, bold: true);
        t.SetPadding(0, Dp(c, 20), 0, Dp(c, 6));
        return t;
    }

    public static Button Primary(Context c, string s, Action onClick)
    {
        var b = Base(c, s, onClick, Amber, OnAmber);
        b.TextAlignment = TextAlignment.ViewStart;
        b.TextSize = 15;
        b.SetPadding(Dp(c, 16), Dp(c, 12), Dp(c, 16), Dp(c, 12));
        return b;
    }

    public static Button Secondary(Context c, string s, Action onClick)
    {
        var b = Base(c, s, onClick, Card, Fg);
        b.TextAlignment = TextAlignment.Center;
        b.TextSize = 13;
        b.SetPadding(Dp(c, 10), Dp(c, 8), Dp(c, 10), Dp(c, 8));
        return b;
    }

    static Button Base(Context c, string s, Action onClick, Color fill, Color text)
    {
        var b = new Button(c) { Text = s, Background = Pill(c, fill), StateListAnimator = null };
        b.SetAllCaps(false);
        b.SetTextColor(text);
        b.SetMinHeight(0);
        b.SetMinimumHeight(0);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static LinearLayout.LayoutParams Spaced(Context c, bool weighted = false)
    {
        var lp = weighted ? new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f)
                          : new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.SetMargins(weighted ? Dp(c, 3) : 0, Dp(c, 3), weighted ? Dp(c, 3) : 0, Dp(c, 3));
        return lp;
    }

    public static EditText Field(Context c, string hint, string? text = null)
    {
        var e = new EditText(c) { Hint = hint, Text = text ?? "" };
        e.SetTextColor(Fg);
        e.SetHintTextColor(Muted);
        e.BackgroundTintList = ColorStateList.ValueOf(Amber);
        return e;
    }

    public static CheckBox Check(Context c, string s, bool on)
    {
        var x = new CheckBox(c) { Text = s, Checked = on };
        x.SetTextColor(Fg);
        x.ButtonTintList = ColorStateList.ValueOf(Amber);
        return x;
    }

    public static void StyleBars(Android.App.Activity a)
    {
        var w = a.Window!;
#pragma warning disable CA1422 // still honoured below Android 15, where bars aren't edge to edge
        w.SetStatusBarColor(Bg);
        w.SetNavigationBarColor(Bg);
#pragma warning restore CA1422
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            w.InsetsController?.SetSystemBarsAppearance(0,
                (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars));
    }

    /// <summary>Localised language name from the platform ("Deutsch", "Español"), capitalised.</summary>
    public static string LanguageName(string code)
    {
        if (code == "und") return "Unknown language";
        var name = new Java.Util.Locale(code).GetDisplayLanguage(Java.Util.Locale.Default);
        if (string.IsNullOrEmpty(name) || name == code) return code;
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}
