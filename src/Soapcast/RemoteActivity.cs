using Android.Content;
using Android.Content.PM;
using Android.Views;
using Soapcast.Remote;

namespace Soapcast.App;

/// <summary>Remote control for the TVs on the Wi-Fi. Picks the richest mode the connection offers (live screen,
/// touchpad, gesture pad) and keeps the simpler controls and the phone keyboard underneath. Nothing contacts a TV
/// until the user picks one.</summary>
[Activity(Exported = false, Theme = "@android:style/Theme.DeviceDefault.NoActionBar", LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden,
    WindowSoftInputMode = SoftInput.AdjustResize)]
public sealed class RemoteActivity : Activity
{
    enum Mode { Screen, Touchpad, Pad }

    Settings settings = null!;
    PrefsStore store = null!;
    readonly CancellationTokenSource cts = new();
    LinearLayout pickBox = null!, controlBox = null!, modeRow = null!;
    ScrollView pickScroll = null!;
    FrameLayout surfaceBox = null!;
    TextView title = null!, note = null!;
    EditText typed = null!;
    IRemote? remote;
    bool screenMode;
    H264View? screen;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        settings = new Settings(this);
        store = new PrefsStore(this);
        BuildUi();
        Ui.StyleBars(this);
        _ = ListTvs();
    }

    async Task ListTvs()
    {
        pickBox.RemoveAllViews();
        pickBox.AddView(Ui.Text(this, "Searching the Wi-Fi for TVs…", 14, Ui.Muted));
        List<RemoteOption> options;
        try { options = RemoteCatalog.For(await Discovery.FindAsync(this, settings.KodiHosts, cts.Token)); }
        catch (Exception e) { Soapcast.Log.W($"remote discovery: {e.Message}"); options = []; }
        pickBox.RemoveAllViews();
        foreach (var o in options) pickBox.AddView(Ui.Primary(this, o.Label, () => _ = Connect(o)), Ui.Spaced(this));
        if (options.Count == 0) pickBox.AddView(Ui.Text(this, Net.WifiAddress() is null ? "Connect to the TV's Wi-Fi." : "No TVs found on this Wi-Fi.", 14, Ui.Muted));
        var row = Row();
        row.AddView(Ui.Secondary(this, "Search again", () => _ = ListTvs()), Ui.Spaced(this, true));
        row.AddView(Ui.Secondary(this, "Add by address", AddByAddress), Ui.Spaced(this, true));
        pickBox.AddView(row);
    }

    void AddByAddress()
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var addr = Ui.Field(this, "TV address (IP)");
        var kinds = Enum.GetValues<RemoteKind>();
        var kind = new Spinner(this)
        {
            Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerDropDownItem, kinds.Select(RemoteOption.Describe).ToList()),
        };
        box.AddView(addr);
        box.AddView(kind);
        new AlertDialog.Builder(this).SetTitle("Add a TV")!.SetView(Padded(box))!
            .SetPositiveButton("Connect", (_, _) =>
            {
                var a = addr.Text?.Trim() ?? "";
                if (a.Length == 0) return;
                _ = Connect(new RemoteOption(a, a, kinds[Math.Max(0, kind.SelectedItemPosition)]));
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    async Task Connect(RemoteOption o)
    {
        await Disconnect();
        var r = RemoteCatalog.Create(o, AppState.Http, store);
        title.Text = o.Label;
        note.Text = o.Kind switch
        {
            RemoteKind.Adb => "Connecting… accept \"allow debugging\" on the TV if it asks. ADB gives this phone full control of the TV.",
            RemoteKind.Tizen or RemoteKind.WebOs => "Connecting… accept the prompt on the TV if one appears.",
            _ => "Connecting…",
        };
        try
        {
            if (r is ICodePairing { IsPaired: false } p && !await PairWithCode(p, o)) { await r.DisposeAsync(); note.Text = ""; return; }
            await r.ConnectAsync(cts.Token);
        }
        catch (Exception e)
        {
            Soapcast.Log.W($"remote connect: {e.GetType().Name}: {e.Message}");
            note.Text = e is System.OperationCanceledException ? "Couldn't connect: the TV didn't answer in time." : $"Couldn't connect: {e.Message}";
            await r.DisposeAsync();
            return;
        }
        remote = r;
        note.Text = "";
        pickScroll.Visibility = ViewStates.Gone;
        controlBox.Visibility = ViewStates.Visible;
        ShowModes();
    }

    async Task<bool> PairWithCode(ICodePairing p, RemoteOption o)
    {
        note.Text = "Asking the TV for a pairing code…";
        await p.StartPairingAsync(cts.Token);
        while (true)
        {
            var code = await AskCode(o.TvName);
            if (code is null) return false;
            try { await p.FinishPairingAsync(code, cts.Token); return true; }
            catch (ArgumentException e) { Toast(e.Message); }
        }
    }

    Task<string?> AskCode(string tv)
    {
        var tcs = new TaskCompletionSource<string?>();
        var input = Ui.Field(this, "Code shown on the TV");
        input.SetSingleLine(true);
        input.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextFlagCapCharacters;
        new AlertDialog.Builder(this).SetTitle($"Pair with {tv}")!.SetView(Padded(input))!
            .SetPositiveButton("Pair", (_, _) => tcs.TrySetResult(input.Text))!
            .SetNegativeButton("Cancel", (_, _) => tcs.TrySetResult(null))!
            .SetOnCancelListener(new CancelListener(() => tcs.TrySetResult(null)))!
            .Show();
        return tcs.Task;
    }

    sealed class CancelListener(Action a) : Java.Lang.Object, IDialogInterfaceOnCancelListener
    {
        public void OnCancel(IDialogInterface? d) => a();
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
        if (remote is not null) await remote.DisposeAsync();
        remote = null;
    }

    void ShowModes()
    {
        var r = remote!;
        var modes = new List<Mode>();
        if (r is IScreenRemote) modes.Add(Mode.Screen);
        if (r is IPointerRemote) modes.Add(Mode.Touchpad);
        modes.Add(Mode.Pad);
        modeRow.RemoveAllViews();
        if (modes.Count > 1)
            foreach (var m in modes)
                modeRow.AddView(Ui.Secondary(this, m switch { Mode.Screen => "Live screen", Mode.Touchpad => "Touchpad", _ => "Pad" }, () => SetMode(m)), Ui.Spaced(this, true));
        SetMode(modes[0]);
    }

    void SetMode(Mode m)
    {
        StopScreen();
        screenMode = m == Mode.Screen;
        surfaceBox.RemoveAllViews();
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

    void SendText()
    {
        var text = typed.Text ?? "";
        if (text.Length == 0) return;
        typed.Text = "";
        Send(r => r.TextAsync(text));
    }

    void ConfirmPower() =>
        new AlertDialog.Builder(this).SetMessage("Turn the TV off?")!
            .SetPositiveButton("Turn off", (_, _) => Send(r => r.KeyAsync(RemoteKey.Power)))!
            .SetNegativeButton("Cancel", (_, _) => { })!.Show();

    void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        var pad = Ui.Dp(this, 16);
        root.SetPadding(pad, pad, pad, pad);
        root.SetBackgroundColor(Ui.Bg);

        title = Ui.Text(this, "Remote control", 20, Ui.Fg, bold: true);
        note = Ui.Text(this, "", 13, Ui.Muted);
        root.AddView(title);
        root.AddView(note);

        pickBox = new LinearLayout(this) { Orientation = Orientation.Vertical };
        pickScroll = new ScrollView(this);
        pickScroll.AddView(pickBox);
        root.AddView(pickScroll, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        controlBox = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        modeRow = Row();
        controlBox.AddView(modeRow);
        surfaceBox = new FrameLayout(this);
        controlBox.AddView(surfaceBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        View K(int icon, string label, RemoteKey key) => Ui.Key(this, icon, label, () => Send(r => r.KeyAsync(key)));
        var keys1 = Row();
        keys1.AddView(K(Resource.Drawable.ic_key_back, "Back", RemoteKey.Back), Ui.KeyLayout(this));
        keys1.AddView(K(Resource.Drawable.ic_key_home, "Home", RemoteKey.Home), Ui.KeyLayout(this));
        keys1.AddView(K(Resource.Drawable.ic_key_menu, "Menu", RemoteKey.Menu), Ui.KeyLayout(this));
        keys1.AddView(K(Resource.Drawable.ic_key_play_pause, "Play or pause", RemoteKey.PlayPause), Ui.KeyLayout(this));
        controlBox.AddView(keys1);
        var keys2 = Row();
        keys2.AddView(K(Resource.Drawable.ic_key_vol_down, "Volume down", RemoteKey.VolumeDown), Ui.KeyLayout(this));
        keys2.AddView(K(Resource.Drawable.ic_key_mute, "Mute", RemoteKey.Mute), Ui.KeyLayout(this));
        keys2.AddView(K(Resource.Drawable.ic_key_vol_up, "Volume up", RemoteKey.VolumeUp), Ui.KeyLayout(this));
        keys2.AddView(Ui.Key(this, Resource.Drawable.ic_key_power, "Power", ConfirmPower, Ui.PowerRed), Ui.KeyLayout(this));
        controlBox.AddView(keys2);

        var typeRow = Row();
        typeRow.SetGravity(GravityFlags.CenterVertical);
        typed = Ui.Field(this, "Type on the TV");
        typed.SetSingleLine(true);
        typed.ImeOptions = Android.Views.InputMethods.ImeAction.Send;
        typed.EditorAction += (_, e) => { SendText(); e.Handled = true; };
        typeRow.AddView(typed, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        typeRow.AddView(Ui.Key(this, Resource.Drawable.ic_key_send, "Send text", SendText, Ui.Amber, Ui.OnAmber), Ui.KeyLayout(this, square: true));
        typeRow.AddView(K(Resource.Drawable.ic_key_backspace, "Delete", RemoteKey.Delete), Ui.KeyLayout(this, square: true));
        typeRow.AddView(K(Resource.Drawable.ic_key_enter, "Enter", RemoteKey.Enter), Ui.KeyLayout(this, square: true));
        controlBox.AddView(typeRow);
        controlBox.AddView(Ui.Secondary(this, "Other TV", () => _ = BackToList()), Ui.Spaced(this));
        root.AddView(controlBox, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));

        root.SetOnApplyWindowInsetsListener(new Insets());
        SetContentView(root);
    }

    async Task BackToList()
    {
        await Disconnect();
        controlBox.Visibility = ViewStates.Gone;
        pickScroll.Visibility = ViewStates.Visible;
        title.Text = "Remote control";
    }

    public override bool OnKeyDown(Keycode keyCode, KeyEvent? e)
    {
        // The phone's volume keys turn the TV's volume while a TV is connected.
        if (remote is not null && keyCode is Keycode.VolumeUp or Keycode.VolumeDown)
        {
            Send(r => r.KeyAsync(keyCode == Keycode.VolumeUp ? RemoteKey.VolumeUp : RemoteKey.VolumeDown));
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
        cts.Cancel();
        _ = Disconnect();
        base.OnDestroy();
    }

    sealed class Insets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
            int pad = (int)(16 * v.Resources!.DisplayMetrics!.Density);
            v.SetPadding(bars.Left + pad, bars.Top + pad, bars.Right + pad, bars.Bottom + pad);
            return WindowInsets.Consumed!;
        }
    }

    LinearLayout Row() => new(this) { Orientation = Orientation.Horizontal };
    void Toast(string s) => RunOnUiThread(() => Android.Widget.Toast.MakeText(this, s, ToastLength.Short)!.Show());

    View Padded(View v)
    {
        var f = new FrameLayout(this);
        f.SetPadding(Ui.Dp(this, 20), Ui.Dp(this, 8), Ui.Dp(this, 20), 0);
        f.AddView(v);
        return f;
    }
}

/// <summary>Pairing keys and tokens in app-private preferences (excluded from backups).</summary>
internal sealed class PrefsStore(Context ctx) : ISecretStore
{
    readonly ISharedPreferences p = ctx.GetSharedPreferences("remote", FileCreationMode.Private)!;
    public string? Get(string key) => p.GetString(key, null);
    public void Set(string key, string? value) => p.Edit()!.PutString(key, value)!.Apply();
}
