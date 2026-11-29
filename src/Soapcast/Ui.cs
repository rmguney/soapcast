using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Orientation = Android.Widget.Orientation;

namespace Soapcast.App;

internal static class Ui
{
    public static readonly Color Bg = Color.ParseColor("#070912");
    public static readonly Color Surface = Color.ParseColor("#10131F");
    public static readonly Color KeyFace = Color.ParseColor("#161A28");
    public static readonly Color KeyEdge = Color.ParseColor("#232838");
    public static readonly Color Accent = Color.ParseColor("#F7B2C8");
    public static readonly Color OnAccent = Color.ParseColor("#3A1222");
    public static readonly Color Fg = Color.ParseColor("#FFF0F4");
    public static readonly Color Muted = Color.ParseColor("#A6ABBA");
    public static readonly Color PowerRed = Color.ParseColor("#A8344C");
    public static readonly Color Scrim = Color.Argb(150, 0, 0, 0);
    static readonly ColorStateList Ripple = ColorStateList.ValueOf(Color.Argb(70, 247, 178, 200));

    public static int Dp(Context c, float v) => (int)(v * c.Resources!.DisplayMetrics!.Density);

    public static GradientDrawable Shape(Context c, Color fill, float radius, Color? stroke = null, float strokeWidth = 1)
    {
        var g = new GradientDrawable();
        g.SetColor(fill);
        g.SetCornerRadius(Dp(c, radius));
        if (stroke is { } s) g.SetStroke(Dp(c, strokeWidth), s);
        return g;
    }

    static Drawable Touchable(Drawable shape) => new RippleDrawable(Ripple, shape, null);

    public static ImageButton Round(Context c, int icon, string label, Action onClick, Color fill, Color tint)
    {
        var b = new ImageButton(c) { Background = Touchable(Shape(c, fill, 100)), ContentDescription = label, TooltipText = label };
        b.SetImageResource(icon);
        b.ImageTintList = ColorStateList.ValueOf(tint);
        b.SetScaleType(ImageView.ScaleType.Center);
        b.Click += (_, _) => onClick();
        return b;
    }

    public static TextView Text(Context c, string s, int sp, Color color, bool bold = false)
    {
        var t = new TextView(c) { Text = s, TextSize = sp };
        t.SetTextColor(color);
        if (bold) t.SetTypeface(null, TypefaceStyle.Bold);
        t.SetPadding(0, Dp(c, 2), 0, Dp(c, 2));
        return t;
    }

    public static TextView Label(Context c, string s)
    {
        var t = Text(c, s.ToUpperInvariant(), 13, Muted, bold: true);
        t.LetterSpacing = 0.04f;
        t.SetPadding(0, Dp(c, 14), 0, Dp(c, 8));
        return t;
    }

    public static TextView Link(Context c, string s, Action onClick)
    {
        var t = Text(c, s, 14, Accent, bold: true);
        t.SetPadding(Dp(c, 8), Dp(c, 12), Dp(c, 8), Dp(c, 12));
        t.Background = Touchable(Shape(c, Color.Transparent, 12));
        t.Click += (_, _) => onClick();
        return t;
    }

    public static Button Primary(Context c, string s, Action onClick, int? icon = null) =>
        Base(c, s, onClick, Shape(c, Accent, 16), OnAccent, icon);

    public static Button Secondary(Context c, string s, Action onClick, int? icon = null) =>
        Base(c, s, onClick, Shape(c, KeyFace, 16), Fg, icon);

    public static Button Outline(Context c, string s, Action onClick, int? icon = null) =>
        Base(c, s, onClick, Shape(c, Color.Transparent, 18, KeyEdge, 1.5f), Accent, icon);

    static Button Base(Context c, string s, Action onClick, Drawable shape, Color text, int? icon)
    {
        var b = new Button(c) { Text = s, Background = Touchable(shape), StateListAnimator = null, TextSize = 15 };
        b.SetAllCaps(false);
        b.SetTextColor(text);
        b.SetTypeface(null, TypefaceStyle.Bold);
        b.SetMinHeight(Dp(c, 52));
        b.SetMinimumHeight(Dp(c, 52));
        b.SetPadding(Dp(c, 12), 0, Dp(c, 12), 0);
        b.SetMinWidth(0);
        b.SetMinimumWidth(0);
        if (icon is { } i)
        {
            var d = c.GetDrawable(i)!.Mutate();
            d.SetBounds(0, 0, Dp(c, 20), Dp(c, 20));
            d.SetTint(text);
            b.SetCompoundDrawables(d, null, null, null);
            b.CompoundDrawablePadding = Dp(c, 8);
            b.Gravity = GravityFlags.Center;
        }
        b.Click += (_, _) => onClick();
        return b;
    }

    public static TextView Chip(Context c, string s, bool selected, Action onClick)
    {
        var t = Text(c, s, 14, selected ? OnAccent : Fg, bold: selected);
        t.Gravity = GravityFlags.Center;
        t.SetPadding(Dp(c, 16), 0, Dp(c, 16), 0);
        t.SetMinHeight(Dp(c, 40));
        t.Background = Touchable(selected ? Shape(c, Accent, 20) : Shape(c, Color.Transparent, 20, KeyEdge));
        if (selected)
        {
            var d = c.GetDrawable(Resource.Drawable.ic_check)!.Mutate();
            d.SetBounds(0, 0, Dp(c, 16), Dp(c, 16));
            d.SetTint(OnAccent);
            t.SetCompoundDrawables(d, null, null, null);
            t.CompoundDrawablePadding = Dp(c, 6);
        }
        t.Click += (_, _) => onClick();
        return t;
    }

    public static LinearLayout Tile(Context c, int icon, string title, string? sub, bool highlight, Action onClick)
    {
        var box = new LinearLayout(c) { Orientation = Orientation.Vertical, Clickable = true };
        box.SetPadding(Dp(c, 14), Dp(c, 14), Dp(c, 14), Dp(c, 14));
        box.Background = Touchable(highlight ? Shape(c, Surface, 20, Accent, 2) : Shape(c, Surface, 20));
        box.SetMinimumHeight(Dp(c, 104));
        var img = new ImageView(c);
        img.SetImageResource(icon);
        img.ImageTintList = ColorStateList.ValueOf(highlight ? Accent : Fg);
        box.AddView(img, new LinearLayout.LayoutParams(Dp(c, 28), Dp(c, 28)));
        box.AddView(new View(c), new LinearLayout.LayoutParams(1, 0, 1f));
        var name = Text(c, title, 16, Fg, bold: true);
        name.SetMaxLines(2);
        name.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        box.AddView(name);
        if (sub is not null) box.AddView(Text(c, sub, 12, Muted));
        box.ContentDescription = sub is null ? title : $"{title}, {sub}";
        box.Click += (_, _) => onClick();
        return box;
    }

    public static LinearLayout Card(Context c)
    {
        var box = new LinearLayout(c) { Orientation = Orientation.Vertical, Background = Shape(c, Surface, 22) };
        box.SetPadding(Dp(c, 16), Dp(c, 16), Dp(c, 16), Dp(c, 16));
        return box;
    }

    public static LinearLayout Row(Context c) => new(c) { Orientation = Orientation.Horizontal };

    public static LinearLayout.LayoutParams Weighted(Context c, float gap = 5)
    {
        var lp = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f);
        lp.SetMargins(Dp(c, gap), Dp(c, gap), Dp(c, gap), Dp(c, gap));
        return lp;
    }

    public static LinearLayout.LayoutParams Full(Context c, float top = 5, float bottom = 5)
    {
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.SetMargins(0, Dp(c, top), 0, Dp(c, bottom));
        return lp;
    }

    public static EditText Field(Context c, string hint, string? text = null)
    {
        var e = new EditText(c) { Hint = hint, Text = text ?? "" };
        e.SetTextColor(Fg);
        e.SetHintTextColor(Muted);
        e.BackgroundTintList = ColorStateList.ValueOf(Accent);
        return e;
    }

    public static View Padded(Context c, View v)
    {
        var f = new FrameLayout(c);
        f.SetPadding(Dp(c, 20), Dp(c, 8), Dp(c, 20), 0);
        f.AddView(v);
        return f;
    }

    public static void Toast(Android.App.Activity a, string s) =>
        a.RunOnUiThread(() => Android.Widget.Toast.MakeText(a, s, ToastLength.Long)!.Show());

    public static string Time(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    public static void StyleBars(Android.App.Activity a, Color status)
    {
        var w = a.Window!;
#pragma warning disable CA1422 // still honoured below Android 15, where bars aren't edge to edge
        w.SetStatusBarColor(status);
        w.SetNavigationBarColor(Bg);
#pragma warning restore CA1422
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
            w.InsetsController?.SetSystemBarsAppearance(0,
                (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars));
    }

    // The typed insets API needs Android 11; Android 10 has the older system-window insets.
    static (int Left, int Top, int Right, int Bottom) BarInsets(WindowInsets w)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
            var b = w.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
            return (b.Left, b.Top, b.Right, b.Bottom);
        }
#pragma warning disable CA1422
        return (w.SystemWindowInsetLeft, w.SystemWindowInsetTop, w.SystemWindowInsetRight, w.SystemWindowInsetBottom);
#pragma warning restore CA1422
    }

#pragma warning disable CA1422
    static WindowInsets ConsumedInsets(WindowInsets w) =>
        OperatingSystem.IsAndroidVersionAtLeast(30) ? WindowInsets.Consumed! : w.ConsumeSystemWindowInsets()!;
#pragma warning restore CA1422

    public sealed class Insets(int margin, bool top = true) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var bars = BarInsets(insets);
            v.SetPadding(bars.Left + margin, (top ? bars.Top : 0) + margin, bars.Right + margin, bars.Bottom + margin);
            return ConsumedInsets(insets);
        }
    }

    public static string LanguageName(string code)
    {
        if (code == "und") return "Unknown language";
        var name = new Java.Util.Locale(code).GetDisplayLanguage(Java.Util.Locale.Default);
        if (string.IsNullOrEmpty(name) || name == code) return code;
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}
