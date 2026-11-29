using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Views;
using Soapcast.Remote;

namespace Soapcast.App;

// Opened for one TV the user picked; nothing contacts a TV before that.
[Activity(Exported = false, Theme = "@style/Soapcast", LaunchMode = LaunchMode.SingleTop, ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class RemoteActivity : Activity
{
    enum Mode { Screen, Touchpad, Pad }

    static readonly Color Online = Color.ParseColor("#9FD9B0");
    static readonly Color Offline = Color.ParseColor("#E5566F");

    PrefsStore store = null!;
    readonly CancellationTokenSource cts = new();
    readonly List<(Mode Mode, Button Tab)> tabs = [];
    RemoteOption option = null!;
    LinearLayout controlBox = null!, modeRow = null!, failBox = null!;
    FrameLayout surfaceBox = null!;
    ScrollView pairScroll = null!;
    TextView note = null!, hint = null!, failTitle = null!, failText = null!;
    View dot = null!, power = null!;
    EditText typed = null!, code = null!;
    TaskCompletionSource<string?>? codeWait;
    IRemote? remote;
    bool screenMode;
    H264View? screen;

    public static void Open(Activity a, IReadOnlyList<RemoteOption> options)
    {
        void Start(RemoteOption o) => a.StartActivity(new Intent(a, typeof(RemoteActivity))
            .PutExtra("name", o.TvName).PutExtra("address", o.Address).PutExtra("kind", o.Kind.ToString()).PutExtra("port", o.Port));
        if (options.Count == 0) { Ui.Toast(a, "Soapcast has no remote for this TV"); return; }
        if (options.Count == 1) { Start(options[0]); return; }
        new AlertDialog.Builder(a).SetTitle("Remote for " + options[0].TvName)!
            .SetItems(options.Select(o => RemoteOption.Describe(o.Kind)).ToArray(), (_, e) => Start(options[e.Which]))!.Show();
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        App.Init(this);
        var settings = new Settings(this);
        store = new PrefsStore(this);
        var address = Intent!.GetStringExtra("address") ?? "";
        var kind = Enum.TryParse<RemoteKind>(Intent.GetStringExtra("kind"), out var k) ? k : RemoteKind.Roku;
        option = new RemoteOption(Intent.GetStringExtra("name") ?? address, address, kind,
            kind == RemoteKind.Kodi ? settings.KodiHosts.FirstOrDefault(h => h.Address == address) : null, Intent.GetIntExtra("port", 0));
        BuildUi();
        Ui.StyleBars(this, Ui.Bg);
        _ = Connect(option);
    }

    async Task Connect(RemoteOption o)
    {
        await Disconnect();
        Show(null);
        var r = RemoteCatalog.Create(o, AppState.Http, store);
        note.Text = o.Kind switch
        {
            RemoteKind.Adb => "Connecting… accept \"allow debugging\" on the TV if it asks. ADB gives this phone full control of the TV.",
            RemoteKind.Tizen or RemoteKind.WebOs => "Connecting… accept the prompt on the TV if one appears.",
            _ => "Connecting…",
        };
        try
        {
            if (r is ICodePairing { IsPaired: false } p && !await PairWithCode(p))
            {
                await r.DisposeAsync();
                ShowFailed("Not paired", "Pairing was cancelled.");
                return;
            }
            await r.ConnectAsync(cts.Token);
        }
        catch (Exception e)
        {
            Soapcast.Log.W($"remote connect: {e.GetType().Name}: {e.Message}");
            ShowFailed("Couldn't connect", e is System.OperationCanceledException or HttpRequestException or System.Net.Sockets.SocketException
                ? "The TV didn't answer. Check that it is on and on the same Wi-Fi."
                : e.Message);
            await r.DisposeAsync();
            return;
        }
        remote = r;
        Show(controlBox);
        ShowModes();
    }

    async Task<bool> PairWithCode(ICodePairing p)
    {
        note.Text = "Asking the TV for a pairing code…";
        await p.StartPairingAsync(cts.Token);
        while (true)
        {
            var entered = await AskCode();
            if (entered is null) return false;
            try { await p.FinishPairingAsync(entered, cts.Token); return true; }
            catch (ArgumentException e) { Toast(e.Message); }
        }
    }

    Task<string?> AskCode()
    {
        codeWait = new TaskCompletionSource<string?>();
        code.Text = "";
        Show(pairScroll);
        code.RequestFocus();
        return codeWait.Task;
    }

    void Show(View? box)
    {
        foreach (var v in new View[] { controlBox, pairScroll, failBox }) v.Visibility = v == box ? ViewStates.Visible : ViewStates.Gone;
        note.Text = "";
        var connected = box == controlBox;
        dot.Background = Ui.Shape(this, connected ? Online : Offline, 5);
        dot.ContentDescription = connected ? "Connected" : "Not connected";
        power.Visibility = connected ? ViewStates.Visible : ViewStates.Gone;
    }

    void ShowFailed(string title, string message)
    {
        Show(failBox);
        failTitle.Text = title;
        failText.Text = message;
    }

    void StopScreen()
    {
        if (screen is null) return;
        screen.Stop();
        screen = null;
        if (remote is IScreenRemote sr) Send(_ => sr.StopScreenAsync());
    }

    async Task Disconnect()
    {
        StopScreen();
        var r = remote;
        remote = null;
        if (r is not null)
        {
            try { await r.DisposeAsync(); }
            catch (Exception e) { Soapcast.Log.Caught("remote close", e); }
        }
    }

    void ShowModes()
    {
        var r = remote!;
        var modes = new List<Mode>();
        if (r is IScreenRemote) modes.Add(Mode.Screen);
        if (r is IPointerRemote) modes.Add(Mode.Touchpad);
        modes.Add(Mode.Pad);
        modeRow.RemoveAllViews();
        tabs.Clear();
        modeRow.Visibility = modes.Count > 1 ? ViewStates.Visible : ViewStates.Gone;
        foreach (var m in modes)
        {
            var tab = new Button(this) { Text = m switch { Mode.Screen => "Live screen", Mode.Touchpad => "Touchpad", _ => "Pad" }, TextSize = 14, StateListAnimator = null };
            tab.SetAllCaps(false);
            tab.SetMinHeight(Ui.Dp(this, 40));
            tab.SetMinimumHeight(Ui.Dp(this, 40));
            tab.Click += (_, _) => SetMode(m);
            tabs.Add((m, tab));
            modeRow.AddView(tab, new LinearLayout.LayoutParams(0, Ui.Dp(this, 40), 1f));
        }
        SetMode(modes[0]);
    }

    void SetMode(Mode m)
    {
        StopScreen();
        screenMode = m == Mode.Screen;
        foreach (var (mode, tab) in tabs)
        {
            var on = mode == m;
            tab.Background = Ui.Shape(this, on ? Ui.KeyEdge : Color.Transparent, 10);
            tab.SetTextColor(on ? Ui.Fg : Ui.Muted);
            tab.SetTypeface(null, on ? TypefaceStyle.Bold : TypefaceStyle.Normal);
        }
        surfaceBox.RemoveAllViews();
        hint.Visibility = m == Mode.Touchpad ? ViewStates.Gone : ViewStates.Visible;
        hint.Text = m == Mode.Screen ? "Tap and swipe on the TV's screen" : "Tap an arrow or swipe on the pad";
        switch (m)
        {
            case Mode.Screen when remote is IScreenRemote sr: StartScreen(sr); break;
            case Mode.Touchpad when remote is IPointerRemote pr: surfaceBox.AddView(new Touchpad(this, pr, Send)); break;
            default: surfaceBox.AddView(new GesturePad(this, k => Send(r => r.KeyAsync(k)))); break;
        }
    }

    void StartScreen(IScreenRemote sr)
    {
        var (w, h) = sr.ScreenSize;
        int sw = 1280, sh = Math.Max(16, (int)Math.Round(1280.0 * h / w / 16) * 16);
        screen = new H264View(this);
        screen.Failed += msg => RunOnUiThread(() => { Toast($"Live screen stopped: {msg}"); SetMode(Mode.Pad); });
        var view = new ScreenTouch(this, screen, sr, sw, sh, Send);
        surfaceBox.AddView(view);
        _ = Task.Run(async () =>
        {
            try
            {
                var stream = await sr.OpenScreenAsync(sw, sh, cts.Token);
                RunOnUiThread(() => screen.Play(stream, sw, sh));
            }
            catch (Exception e) { RunOnUiThread(() => { Toast($"No live screen: {e.Message}"); SetMode(Mode.Pad); }); }
        });
    }

    void Send(Func<IRemote, Task> action)
    {
        if (remote is not { } r) return;
        _ = Task.Run(async () =>
        {
            try { await action(r); }
            catch (Exception e)
            {
                Soapcast.Log.W($"remote: {e.GetType().Name}: {e.Message}");
                Toast(e is System.OperationCanceledException or TimeoutException ? "The TV didn't answer in time." : e.Message);
            }
        });
    }

    void Key(RemoteKey k) => Send(r => r.KeyAsync(k));

    void SendText()
    {
        var text = typed.Text ?? "";
        if (text.Length == 0) return;
        typed.Text = "";
        Send(r => r.TextAsync(text));
    }

    void ConfirmPower() =>
        new AlertDialog.Builder(this).SetMessage($"Turn {option.TvName} off?")!
            .SetPositiveButton("Turn off", (_, _) => Key(RemoteKey.Power))!
            .SetNegativeButton("Cancel", (_, _) => { })!.Show();

    ImageButton Pill(int icon, string label, Action click, int w, int h, Color fill, Color tint)
    {
        var b = Ui.Round(this, icon, label, click, fill, tint);
        b.LayoutParameters = new LinearLayout.LayoutParams(Ui.Dp(this, w), Ui.Dp(this, h));
        return b;
    }

    void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(Ui.Bg);

        var head = Ui.Row(this);
        head.SetGravity(GravityFlags.CenterVertical);
        head.AddView(Pill(Resource.Drawable.ic_chevron_left, "Back to Soapcast", Finish, 44, 44, Ui.Surface, Ui.Fg));
        var names = new LinearLayout(this) { Orientation = Orientation.Vertical };
        names.SetPadding(Ui.Dp(this, 10), 0, Ui.Dp(this, 10), 0);
        var nameRow = Ui.Row(this);
        nameRow.SetGravity(GravityFlags.CenterVertical);
        var name = Ui.Text(this, option.TvName, 18, Ui.Fg, bold: true);
        name.SetSingleLine(true);
        name.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        nameRow.AddView(name, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent, 0f));
        dot = new View(this) { Background = Ui.Shape(this, Offline, 5) };
        nameRow.AddView(dot, new LinearLayout.LayoutParams(Ui.Dp(this, 10), Ui.Dp(this, 10)) { LeftMargin = Ui.Dp(this, 8) });
        names.AddView(nameRow);
        names.AddView(Ui.Text(this, RemoteOption.Describe(option.Kind), 13, Ui.Muted));
        head.AddView(names, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        power = Pill(Resource.Drawable.ic_key_power, "Turn the TV off", ConfirmPower, 44, 44, Ui.PowerRed, Ui.Fg);
        head.AddView(power);
        root.AddView(head);
        note = Ui.Text(this, "", 13, Ui.Muted);
        root.AddView(note, Ui.Full(this, 8, 0));

        controlBox = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        modeRow = Ui.Row(this);
        modeRow.Background = Ui.Shape(this, Ui.Surface, 14);
        modeRow.SetPadding(Ui.Dp(this, 4), Ui.Dp(this, 4), Ui.Dp(this, 4), Ui.Dp(this, 4));
        controlBox.AddView(modeRow, Ui.Full(this, 4, 8));
        surfaceBox = new FrameLayout(this) { Background = Ui.Shape(this, Ui.Bg, 18), ClipToOutline = true };
        controlBox.AddView(surfaceBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
        hint = Ui.Text(this, "", 13, Ui.Muted);
        hint.Gravity = GravityFlags.CenterHorizontal;
        controlBox.AddView(hint, Ui.Full(this, 4, 8));

        var keys = Ui.Row(this);
        keys.Background = Ui.Shape(this, Ui.Surface, 32);
        keys.SetPadding(Ui.Dp(this, 6), Ui.Dp(this, 6), Ui.Dp(this, 6), Ui.Dp(this, 6));
        void Spread(LinearLayout row, View v, bool last)
        {
            row.AddView(v);
            if (!last) row.AddView(new View(this), new LinearLayout.LayoutParams(0, 1, 1f));
        }
        Spread(keys, Pill(Resource.Drawable.ic_key_back, "Back", () => Key(RemoteKey.Back), 74, 52, Ui.KeyFace, Ui.Fg), false);
        Spread(keys, Pill(Resource.Drawable.ic_key_home, "Home", () => Key(RemoteKey.Home), 74, 52, Ui.KeyFace, Ui.Fg), false);
        Spread(keys, Pill(Resource.Drawable.ic_key_menu, "Menu", () => Key(RemoteKey.Menu), 74, 52, Ui.KeyFace, Ui.Fg), false);
        Spread(keys, Pill(Resource.Drawable.ic_key_play_pause, "Play or pause", () => Key(RemoteKey.PlayPause), 74, 52, Ui.KeyFace, Ui.Fg), true);
        controlBox.AddView(keys, Ui.Full(this, 0, 10));

        var volume = Ui.Row(this);
        volume.SetGravity(GravityFlags.CenterVertical);
        volume.Background = Ui.Shape(this, Ui.Surface, 30, Ui.KeyEdge);
        volume.SetPadding(Ui.Dp(this, 6), Ui.Dp(this, 5), Ui.Dp(this, 6), Ui.Dp(this, 5));
        Spread(volume, Pill(Resource.Drawable.ic_minus, "Volume down", () => Key(RemoteKey.VolumeDown), 96, 48, Color.Transparent, Ui.Fg), false);
        Spread(volume, Pill(Resource.Drawable.ic_key_mute, "Mute", () => Key(RemoteKey.Mute), 48, 48, Ui.KeyFace, Ui.Fg), false);
        Spread(volume, Pill(Resource.Drawable.ic_plus, "Volume up", () => Key(RemoteKey.VolumeUp), 96, 48, Color.Transparent, Ui.Fg), true);
        controlBox.AddView(volume, Ui.Full(this, 0, 10));

        var typeBar = Ui.Row(this);
        typeBar.SetGravity(GravityFlags.CenterVertical);
        typeBar.Background = Ui.Shape(this, Ui.Surface, 28, Ui.KeyEdge);
        typeBar.SetPadding(Ui.Dp(this, 18), Ui.Dp(this, 4), Ui.Dp(this, 4), Ui.Dp(this, 4));
        typed = Ui.Field(this, "Type on the TV");
        typed.Background = null;
        typed.SetSingleLine(true);
        typed.ImeOptions = Android.Views.InputMethods.ImeAction.Send;
        typed.EditorAction += (_, e) => { SendText(); e.Handled = true; };
        typeBar.AddView(typed, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        typeBar.AddView(Pill(Resource.Drawable.ic_key_backspace, "Delete", () => Key(RemoteKey.Delete), 44, 44, Color.Transparent, Ui.Muted));
        typeBar.AddView(Pill(Resource.Drawable.ic_key_enter, "Enter", () => Key(RemoteKey.Enter), 44, 44, Color.Transparent, Ui.Muted));
        typeBar.AddView(Pill(Resource.Drawable.ic_key_send, "Send text", SendText, 46, 46, Ui.Accent, Ui.OnAccent));
        controlBox.AddView(typeBar, Ui.Full(this, 0, 0));
        root.AddView(controlBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        var pairBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        pairBox.SetGravity(GravityFlags.Center);
        var tv = new LinearLayout(this) { Orientation = Orientation.Vertical, Background = Ui.Shape(this, Color.Black, 14, Ui.KeyFace, 6) };
        tv.SetGravity(GravityFlags.Center);
        foreach (var line in new[] { Ui.Text(this, "On the TV", 12, Ui.Muted), Ui.Text(this, "A 6-character code", 18, Ui.Fg, bold: true) })
        {
            line.Gravity = GravityFlags.CenterHorizontal;
            tv.AddView(line);
        }
        pairBox.AddView(tv, new LinearLayout.LayoutParams(Ui.Dp(this, 240), Ui.Dp(this, 140)) { Gravity = GravityFlags.CenterHorizontal, BottomMargin = Ui.Dp(this, 20) });
        pairBox.AddView(Ui.Text(this, $"Pair with {option.TvName}", 24, Ui.Fg, bold: true), Ui.Full(this, 0, 6));
        pairBox.AddView(Ui.Text(this, "Type the code from the TV screen. Pairing happens once; the phone keeps the key.", 15, Ui.Muted), Ui.Full(this, 0, 16));
        pairBox.AddView(Ui.Text(this, "Code shown on the TV", 13, Ui.Muted, bold: true));
        code = Ui.Field(this, "");
        code.SetSingleLine(true);
        code.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextFlagCapCharacters | Android.Text.InputTypes.TextFlagNoSuggestions;
        code.TextSize = 22;
        code.LetterSpacing = 0.18f;
        code.SetTypeface(null, TypefaceStyle.Bold);
        code.Background = Ui.Shape(this, Ui.Surface, 16, Ui.Accent, 2);
        code.BackgroundTintList = null;
        code.SetPadding(Ui.Dp(this, 18), Ui.Dp(this, 12), Ui.Dp(this, 18), Ui.Dp(this, 12));
        pairBox.AddView(code, Ui.Full(this, 4, 20));
        pairBox.AddView(Ui.Primary(this, "Pair", () => codeWait?.TrySetResult(code.Text)), Ui.Full(this, 0, 4));
        var cancel = Ui.Link(this, "Cancel", () => codeWait?.TrySetResult(null));
        cancel.Gravity = GravityFlags.CenterHorizontal;
        pairBox.AddView(cancel, Ui.Full(this, 0, 0));
        pairScroll = new ScrollView(this) { FillViewport = true, Visibility = ViewStates.Gone };
        pairScroll.AddView(pairBox);
        root.AddView(pairScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        failBox = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        failBox.SetGravity(GravityFlags.Center);
        var failIcon = new ImageView(this) { Background = Ui.Shape(this, Ui.Surface, 48) };
        failIcon.SetImageResource(Resource.Drawable.ic_tv);
        failIcon.ImageTintList = Android.Content.Res.ColorStateList.ValueOf(Ui.Muted);
        failIcon.SetScaleType(ImageView.ScaleType.Center);
        failBox.AddView(failIcon, new LinearLayout.LayoutParams(Ui.Dp(this, 96), Ui.Dp(this, 96)) { Gravity = GravityFlags.CenterHorizontal, BottomMargin = Ui.Dp(this, 16) });
        failTitle = Ui.Text(this, "", 22, Ui.Fg, bold: true);
        failTitle.Gravity = GravityFlags.CenterHorizontal;
        failBox.AddView(failTitle, Ui.Full(this, 0, 6));
        failText = Ui.Text(this, "", 15, Ui.Muted);
        failText.Gravity = GravityFlags.CenterHorizontal;
        failBox.AddView(failText, Ui.Full(this, 0, 24));
        failBox.AddView(Ui.Primary(this, "Try again", () => _ = Connect(option)), Ui.Full(this, 0, 0));
        root.AddView(failBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        root.SetOnApplyWindowInsetsListener(new Ui.Insets(Ui.Dp(this, 16)));
        SetContentView(root);
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        if (remote is not null && keyCode is Keycode.VolumeUp or Keycode.VolumeDown)
        {
            Key(keyCode == Keycode.VolumeUp ? RemoteKey.VolumeUp : RemoteKey.VolumeDown);
            return true;
        }
        return base.OnKeyDown(keyCode, e);
    }

    protected override void OnPause()
    {
        // Don't keep the TV capturing while the remote isn't on screen.
        StopScreen();
        base.OnPause();
    }

    protected override void OnResume()
    {
        base.OnResume();
        if (screenMode && remote is IScreenRemote && screen is null) SetMode(Mode.Screen);
    }

    protected override void OnDestroy()
    {
        codeWait?.TrySetResult(null);
        cts.Cancel();
        _ = Disconnect();
        base.OnDestroy();
    }

    void Toast(string s) => Ui.Toast(this, s);
}

// Excluded from backups.
internal sealed class PrefsStore(Context ctx) : ISecretStore
{
    readonly ISharedPreferences p = ctx.GetSharedPreferences("remote", FileCreationMode.Private)!;
    public string? Get(string key) => p.GetString(key, null);
    public void Set(string key, string? value) => p.Edit()!.PutString(key, value)!.Apply();
}
