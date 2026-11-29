using Android.Graphics;
using Android.Views;
using Soapcast.Remote;

namespace Soapcast.App;

internal static class Dialogs
{
    public static void SelfCheck(Activity a)
    {
        var settings = new Settings(a);
        var text = Ui.Text(a, "", 12, Ui.Fg);
        text.Typeface = Typeface.Monospace;
        text.SetTextIsSelectable(true);
        var sv = new ScrollView(a);
        sv.AddView(Ui.Padded(a, text));
        var cts = new CancellationTokenSource();
        var dialog = new AlertDialog.Builder(a).SetTitle("Self-check")!.SetView(sv)!
            .SetPositiveButton("Close", (_, _) => { })!.Create()!;
        dialog.DismissEvent += (_, _) => cts.Cancel();
        dialog.Show();
        async Task Run()
        {
            Soapcast.Log.I("self-check: start");
            await foreach (var r in Soapcast.App.SelfCheck.RunAsync(a, settings, cts.Token))
            {
                Soapcast.Log.I($"self-check: {r}");
                a.RunOnUiThread(() => text.Append((text.Text!.Length > 0 ? "\n" : "") + r));
            }
            Soapcast.Log.I("self-check: done");
            a.RunOnUiThread(() => text.Append("\n\ndone"));
        }
        _ = AppState.Vlc; // libVLC must first load on the main thread (see AppState.Vlc)
        Task.Run(Run).Forget("self-check");
    }

    public static void Sources(Activity a)
    {
        var settings = new Settings(a);
        var cfg = settings.Sources;
        var box = new LinearLayout(a) { Orientation = Orientation.Vertical };
        var catalog = Ui.Field(a, "Search URL with {type} and {query}", cfg.CatalogSearch);
        var subsField = Ui.Field(a, "name | URL, one per line", string.Join("\n", cfg.Subtitles.Select(x => $"{x.Name} | {x.Url}")));
        subsField.SetMinLines(3);
        subsField.Gravity = GravityFlags.Top | GravityFlags.Start;
        box.AddView(Ui.Text(a, "Title catalog", 13, Ui.Accent, bold: true));
        box.AddView(catalog);
        box.AddView(Ui.Text(a, "Subtitle sources", 13, Ui.Accent, bold: true));
        box.AddView(subsField);
        box.AddView(Ui.Text(a, "Or copy sources.json to Android/data/app.soapcast/files.", 12, Ui.Muted));
        new AlertDialog.Builder(a).SetTitle("Sources")!.SetView(Ui.Padded(a, box))!
            .SetPositiveButton("Save", (_, _) =>
            {
                var list = (subsField.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.Split('|', 2, StringSplitOptions.TrimEntries))
                    .Select(p => p.Length == 2 ? new SubtitleSource(p[0], p[1]) : new SubtitleSource(new Uri(p[0], UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(p[0]).Host : p[0], p[0]))
                    .Where(x => x.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)).ToList();
                var url = catalog.Text?.Trim();
                var next = new SourceConfig(string.IsNullOrEmpty(url) ? null : url, list);
                settings.Sources = next;
                if (AppState.Session is { } s)
                {
                    s.Sources = next;
                    s.RefreshSubtitlesAsync().Forget("subtitles");
                }
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    public static void AddTv(Activity a, Action kodiSaved)
    {
        var remoteKinds = new[] { RemoteKind.Roku, RemoteKind.Tizen, RemoteKind.WebOs, RemoteKind.AndroidTv, RemoteKind.Adb };
        var labels = remoteKinds.Select(RemoteOption.Describe).Prepend("Kodi (play and remote)").ToArray();
        new AlertDialog.Builder(a).SetTitle("Add a TV")!.SetItems(labels, (_, e) =>
        {
            if (e.Which == 0) AddKodi(a, kodiSaved);
            else RemoteByAddress(a, remoteKinds[e.Which - 1]);
        })!.Show();
    }

    static void RemoteByAddress(Activity a, RemoteKind kind)
    {
        var addr = Ui.Field(a, "TV address (IP)");
        addr.SetSingleLine(true);
        new AlertDialog.Builder(a).SetTitle(RemoteOption.Describe(kind))!.SetView(Ui.Padded(a, addr))!
            .SetPositiveButton("Connect", (_, _) =>
            {
                var ip = addr.Text?.Trim() ?? "";
                if (ip.Length > 0) RemoteActivity.Open(a, [new RemoteOption(ip, ip, kind)]);
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }

    static void AddKodi(Activity a, Action saved)
    {
        var settings = new Settings(a);
        var box = new LinearLayout(a) { Orientation = Orientation.Vertical };
        var name = Ui.Field(a, "Name (e.g. Living room)");
        var addr = Ui.Field(a, "IP address");
        var port = Ui.Field(a, "Port", "8080");
        port.InputType = Android.Text.InputTypes.ClassNumber;
        var user = Ui.Field(a, "User", "kodi");
        var pass = Ui.Field(a, "Password");
        pass.InputType = Android.Text.InputTypes.ClassText | Android.Text.InputTypes.TextVariationPassword;
        foreach (var v in new View[] { name, addr, port, user, pass }) box.AddView(v);
        box.AddView(Ui.Text(a, "In Kodi: Settings → Services → Control → allow HTTP control.", 13, Ui.Muted));
        new AlertDialog.Builder(a).SetTitle("Add a Kodi TV")!.SetView(Ui.Padded(a, box))!
            .SetPositiveButton("Save", async (_, _) =>
            {
                var host = new KodiHost(string.IsNullOrWhiteSpace(name.Text) ? $"Kodi {addr.Text}" : name.Text!, addr.Text?.Trim() ?? "",
                    int.TryParse(port.Text, out var p) ? p : 8080, user.Text ?? "", pass.Text ?? "");
                bool ok;
                try { ok = await new KodiTarget(host, AppState.Http).PingAsync(); }
                catch (Exception e) { Soapcast.Log.Caught("kodi ping", e); ok = false; }
                Ui.Toast(a, ok ? $"{host.Name} answered" : $"{host.Name} didn't answer (saved anyway)");
                var list = settings.KodiHosts;
                list.RemoveAll(h => h.Address == host.Address);
                list.Add(host);
                settings.KodiHosts = list;
                saved();
            })!.SetNegativeButton("Cancel", (_, _) => { })!.Show();
    }
}
