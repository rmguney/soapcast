using Android.Content;
using Android.Graphics;
using Android.Views;
using Soapcast.Remote;

namespace Soapcast.App;

/// <summary>A remote's direction pad: press an arrow or the OK centre, or swipe anywhere for the arrows.</summary>
internal sealed class GesturePad : View
{
    readonly Action<RemoteKey> key;
    readonly Paint ring = new(PaintFlags.AntiAlias), edge = new(PaintFlags.AntiAlias), ok = new(PaintFlags.AntiAlias),
        chevron = new(PaintFlags.AntiAlias), label = new(PaintFlags.AntiAlias), lit = new(PaintFlags.AntiAlias);
    float downX, downY;
    RemoteKey? pressed;

    public GesturePad(Context c, Action<RemoteKey> key) : base(c)
    {
        this.key = key;
        ContentDescription = "Direction pad";
        ring.Color = Ui.KeyFace;
        edge.Color = Ui.KeyEdge;
        edge.SetStyle(Paint.Style.Stroke);
        edge.StrokeWidth = Ui.Dp(c, 1.5f);
        ok.Color = Ui.Amber;
        lit.Color = Color.Argb(70, 242, 165, 65);
        chevron.Color = Ui.Fg;
        chevron.SetStyle(Paint.Style.Stroke);
        chevron.StrokeWidth = Ui.Dp(c, 3);
        chevron.StrokeCap = Paint.Cap.Round;
        chevron.StrokeJoin = Paint.Join.Round;
        label.Color = Ui.OnAmber;
        label.TextAlign = Paint.Align.Center;
        label.TextSize = Ui.Dp(c, 18);
        label.FakeBoldText = true;
    }

    (float Cx, float Cy, float R) Geometry() =>
        (Width / 2f, Height / 2f, Math.Min(Math.Min(Width, Height) / 2f - Ui.Dp(Context!, 12), Ui.Dp(Context!, 150)));

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        var (cx, cy, r) = Geometry();
        if (r <= 0) return;
        canvas.DrawCircle(cx, cy, r, ring);
        canvas.DrawCircle(cx, cy, r, edge);
        float inner = r * 0.38f, arm = r * 0.72f, s = Ui.Dp(Context!, 9);
        if (pressed is { } p && p != RemoteKey.Ok)
        {
            float start = p switch { RemoteKey.Right => -45, RemoteKey.Down => 45, RemoteKey.Left => 135, _ => 225 };
            canvas.DrawArc(cx - r, cy - r, cx + r, cy + r, start, 90, true, lit);
        }
        canvas.DrawCircle(cx, cy, inner, ok);
        if (pressed == RemoteKey.Ok) canvas.DrawCircle(cx, cy, inner, lit);
        canvas.DrawText("OK", cx, cy - (label.Descent() + label.Ascent()) / 2, label);
        void Chevron(float x, float y, float dx, float dy)
        {
            using var path = new Android.Graphics.Path();
            path.MoveTo(x - dx * s - dy * s, y - dy * s - dx * s);
            path.LineTo(x, y);
            path.LineTo(x - dx * s + dy * s, y - dy * s + dx * s);
            canvas.DrawPath(path, chevron);
        }
        Chevron(cx, cy - arm - s / 2, 0, -1);
        Chevron(cx, cy + arm + s / 2, 0, 1);
        Chevron(cx - arm - s / 2, cy, -1, 0);
        Chevron(cx + arm + s / 2, cy, 1, 0);
    }

    /// <summary>The key under a point: OK in the centre, an arrow in the ring's quarters.</summary>
    RemoteKey At(float x, float y)
    {
        var (cx, cy, r) = Geometry();
        float dx = x - cx, dy = y - cy;
        if (Math.Sqrt(dx * dx + dy * dy) < r * 0.38f) return RemoteKey.Ok;
        return Math.Abs(dx) > Math.Abs(dy) ? (dx > 0 ? RemoteKey.Right : RemoteKey.Left) : (dy > 0 ? RemoteKey.Down : RemoteKey.Up);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                downX = e.GetX();
                downY = e.GetY();
                pressed = At(downX, downY);
                Invalidate();
                return true;
            case MotionEventActions.Up or MotionEventActions.Cancel:
                float dx = e.GetX() - downX, dy = e.GetY() - downY, min = Ui.Dp(Context!, 30);
                var k = Math.Abs(dx) < min && Math.Abs(dy) < min ? At(downX, downY)
                    : Math.Abs(dx) > Math.Abs(dy) ? (dx > 0 ? RemoteKey.Right : RemoteKey.Left) : (dy > 0 ? RemoteKey.Down : RemoteKey.Up);
                pressed = null;
                Invalidate();
                if (e.ActionMasked == MotionEventActions.Up)
                {
                    key(k);
                    PerformHapticFeedback(FeedbackConstants.VirtualKey);
                }
                return true;
        }
        return true;
    }
}

/// <summary>The phone as a trackpad for the TV's cursor: drag to move, tap to click, two fingers to scroll. Moves
/// are batched so the TV gets a steady stream of small steps rather than one message per touch event.</summary>
internal sealed class Touchpad : TextView
{
    readonly IPointerRemote remote;
    readonly Action<Func<IRemote, Task>> send;
    float lastX, lastY, downX, downY, accX, accY;
    bool moved, twoFingers;
    long lastSent;

    public Touchpad(Context c, IPointerRemote remote, Action<Func<IRemote, Task>> send) : base(c)
    {
        this.remote = remote;
        this.send = send;
        Text = "Drag to move · tap to click · two fingers to scroll";
        Gravity = GravityFlags.Center;
        SetTextColor(Ui.Muted);
        Background = Ui.Panel(c);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                lastX = downX = e.GetX();
                lastY = downY = e.GetY();
                moved = twoFingers = false;
                return true;
            case MotionEventActions.PointerDown:
                twoFingers = true;
                return true;
            case MotionEventActions.Move:
                accX += e.GetX() - lastX;
                accY += e.GetY() - lastY;
                lastX = e.GetX();
                lastY = e.GetY();
                if (Math.Abs(lastX - downX) + Math.Abs(lastY - downY) > Ui.Dp(Context!, 8)) moved = true;
                var now = Environment.TickCount64;
                if (now - lastSent >= 30) Flush(now);
                return true;
            case MotionEventActions.Up:
                Flush(Environment.TickCount64);
                if (!moved && !twoFingers) send(_ => remote.ClickAsync());
                return true;
        }
        return true;
    }

    void Flush(long now)
    {
        int dx = (int)accX, dy = (int)accY;
        if (dx == 0 && dy == 0) return;
        accX -= dx;
        accY -= dy;
        lastSent = now;
        if (twoFingers) { int sy = Math.Sign(dy); if (sy != 0) send(_ => remote.ScrollAsync(0, -sy)); }
        else send(_ => remote.MoveAsync(dx, dy));
    }
}

/// <summary>The live TV screen: taps tap the TV at the same spot, drags swipe.</summary>
internal sealed class ScreenTouch : FrameLayout
{
    readonly ITouchRemote remote;
    readonly Action<Func<IRemote, Task>> send;
    readonly H264View video;
    readonly float aspect;
    float downX, downY;
    long downAt;

    public ScreenTouch(Context c, H264View video, ITouchRemote remote, int streamW, int streamH, Action<Func<IRemote, Task>> send) : base(c)
    {
        this.remote = remote;
        this.send = send;
        this.video = video;
        aspect = (float)streamW / streamH;
        SetBackgroundColor(Color.Black);
        AddView(video, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent, GravityFlags.Center));
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        // Letterbox the video to the TV's aspect ratio so touch positions map one to one.
        int vw = w, vh = (int)(w / aspect);
        if (vh > h) { vh = h; vw = (int)(h * aspect); }
        Post(() => video.LayoutParameters = new LayoutParams(vw, vh, GravityFlags.Center));
    }

    (int X, int Y) ToTv(float x, float y)
    {
        var (tw, th) = remote.ScreenSize;
        float left = video.Left, top = video.Top;
        float fx = Math.Clamp((x - left) / Math.Max(1, video.Width), 0, 1), fy = Math.Clamp((y - top) / Math.Max(1, video.Height), 0, 1);
        return ((int)(fx * (tw - 1)), (int)(fy * (th - 1)));
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                downX = e.GetX();
                downY = e.GetY();
                downAt = Environment.TickCount64;
                return true;
            case MotionEventActions.Up:
                var a = ToTv(downX, downY);
                var b = ToTv(e.GetX(), e.GetY());
                var ms = Math.Clamp(Environment.TickCount64 - downAt, 80, 1500);
                if (Math.Abs(e.GetX() - downX) + Math.Abs(e.GetY() - downY) < Ui.Dp(Context!, 10)) send(_ => remote.TapAsync(a.X, a.Y));
                else send(_ => remote.SwipeAsync(a.X, a.Y, b.X, b.Y, TimeSpan.FromMilliseconds(ms)));
                return true;
        }
        return true;
    }
}
