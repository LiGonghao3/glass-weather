using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GlassWeather.Core;
using GlassWeather.Core.Geo;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Text;
using static GlassWeather.Settings.Ui;

namespace GlassWeather.Settings.Pages;

internal sealed class SourcesPage(SettingsContext ctx) : Page(ctx)
{
    // order of the weight sliders (settings.js SOURCE_LABELS)
    private static readonly string[] WeightIds =
        ["qw", "hko", "nws", "dwd", "metar", "om_best", "om_ecmwf", "om_gfs", "om_icon", "om_jma", "om_ukmo", "om_mf", "om_gem", "om_cma", "om_knmi", "om_dmi", "om_metno", "om_ch", "om_it"];

    private readonly ComboBox location = new() { MinWidth = 140 };
    private readonly StackPanel horizonTabs = new();
    private readonly StackPanel table = new() { Margin = new(0, 6, 0, 0) };
    private readonly TextBlock clearStatus = StatusLine();
    private readonly ComboBox refresh = new() { MinWidth = 120 };
    private readonly Border qwState = new() { CornerRadius = new(6), Padding = new(10, 6, 10, 6), Margin = new(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock qwStateText = new() { FontSize = 12.5 };
    private readonly TextBox qwHost = Input("abc1234xyz.re.qweatherapi.com");
    private readonly PasswordBox qwKey = new();
    private readonly TextBlock qwStatus = StatusLine();
    private readonly StackPanel providers = new();
    private readonly StackPanel weights = new() { Margin = new(0, 4, 0, 0) };
    private string horizon = "now";
    private string? locationId;

    protected override void Build(StackPanel page)
    {
        page.Children.Add(Title(Owner, Tr.T("page.sources")));

        // ---- blend weights
        var g = Group(page, Tr.T("src.group.weights"));
        var body = Add(g, new StackPanel());
        var head = new DockPanel { LastChildFill = false };
        var loc = new StackPanel { Orientation = Orientation.Horizontal };
        loc.Children.Add(new TextBlock { Text = Tr.T("src.location"), VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) });
        loc.Children.Add(location);
        DockPanel.SetDock(loc, Dock.Left);
        head.Children.Add(loc);
        body.Children.Add(head);
        location.SelectionChanged += (_, _) => { if (!Ctx.Rendering && location.SelectedItem is ComboBoxItem { Tag: string id }) { locationId = id; RenderTable(); } };
        horizonTabs.Margin = new(0, 10, 0, 0);
        body.Children.Add(horizonTabs);
        body.Children.Add(table);
        body.Children.Add(Row(Btn(Tr.T("src.clear"), ClearLearning)));
        body.Children.Add(clearStatus);

        // ---- refresh
        g = Group(page, Tr.T("src.group.refresh"));
        foreach (var m in new[] { 10, 15, 30 })
            refresh.Items.Add(new ComboBoxItem { Content = Tr.Plural("common.minutes", m), Tag = m.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Add(g, Setting(Tr.T("src.refresh"), refresh));
        refresh.SelectionChanged += async (_, _) =>
        {
            if (!Ctx.Rendering && Value(refresh) is { } v) await Ctx.Safe(() => Ctx.Save(new { refreshMinutes = int.Parse(v, System.Globalization.CultureInfo.InvariantCulture) }, render: false));
        };

        // ---- QWeather
        g = Group(page, Tr.Maybe("src.qw") ?? "QWeather");
        var qw = Add(g, new StackPanel());
        qw.Children.Add(Hint(Tr.T("qw.desc"), new(0)));
        qwState.Child = qwStateText;
        qwState.SetResourceReference(Border.BackgroundProperty, "Hover");
        qw.Children.Add(qwState);
        qwHost.SpellCheck.IsEnabled = false;
        qw.Children.Add(Field("API Host", qwHost, Link(Tr.T("qw.host.where"), "https://console.qweather.com/setting")));
        qwKey.PasswordChanged += (_, _) => KeyHint();
        qwKey.Loaded += (_, _) => KeyHint();
        qw.Children.Add(Field("API Key", qwKey, Run(Tr.T("qw.key.where"))));
        qw.Children.Add(Row(Btn(Tr.T("qw.test"), TestQw), Btn(Tr.T("common.save"), SaveQw, "PrimaryButton"), Btn(Tr.T("qw.clearKey"), ClearQw, "GhostButton")));
        qw.Children.Add(qwStatus);

        // ---- local services
        g = Group(page, Tr.T("src.group.local"));
        Add(g, providers, new(0));

        // ---- advanced
        g = Group(page, null);
        Add(g, Details(Tr.T("src.weights"), Hint(Tr.T("src.weights.hint"), new(0, 0, 0, 6)), weights));
    }

    public override void Render()
    {
        RenderTable();
        RenderQw();
        RenderProviders();
        Quiet(() =>
        {
            Select(refresh, ((int)(Cfg.Num("refreshMinutes") ?? 15)).ToString(System.Globalization.CultureInfo.InvariantCulture));
            weights.Children.Clear();
            foreach (var id in WeightIds)
            {
                var key = id;
                weights.Children.Add(SliderRow(Ctx, SettingsContext.SourceName(id, id), 0, 3, 0.1, Cfg.Get("weights").Num(id) ?? 1,
                    v => Ctx.Save(new { weights = new Dictionary<string, double> { [key] = v } }, render: false)));
            }
        });
    }

    public override void CacheChanged() => RenderTable();

    // ------------------------------------------------------------------ weights table
    private void RenderTable()
    {
        var home = Ctx.HomeId();
        var states = Cfg.Get("locations").Rows().Select(l => (Id: l.Text("id") ?? "", Name: PlaceNames.Display(l), Home: l.Text("id") == home)).ToList();
        Quiet(() =>
        {
            horizonTabs.Children.Clear();
            horizonTabs.Children.Add(Tabs(Owner, [("now", Tr.T("src.horizon.now")), ("h48", Tr.T("src.horizon.h48")), ("d37", Tr.T("src.horizon.d37"))],
                horizon, h => { horizon = h; RenderTable(); }));
            if (!states.Any(s => s.Id == locationId)) locationId = (states.FirstOrDefault(s => s.Home) is { Id.Length: > 0 } h ? h : states.FirstOrDefault()).Id;
            location.Items.Clear();
            foreach (var s in states)
            {
                var item = new ComboBoxItem { Content = (s.Home ? "★ " : "") + s.Name, Tag = s.Id };
                location.Items.Add(item);
                if (s.Id == locationId) location.SelectedItem = item;
            }
        });

        table.Children.Clear();
        var r = Ctx.Cache.Get(locationId ?? "");
        var src = r.Get("sources").Rows().ToArray();
        if (src.Length == 0) { table.Children.Add(Hint(Tr.T("src.noData"), new(0, 8, 0, 0))); return; }
        var now = horizon == "now";
        double ShareOf(JsonElement s) => (now ? s.Num("share") : s.Get("shares").Num(horizon)) ?? 0;
        var shown = src.Where(s => s.Text("status") != "na").OrderByDescending(ShareOf).ToArray();
        var na = src.Where(s => s.Text("status") == "na").ToArray();
        var units = Ctx.Units;
        table.Children.Add(SourceRow(Cell(Tr.T("src.col.source")), Cell(now ? Tr.T("src.col.temp") : ""), Cell(Tr.T("src.col.weight")), Cell(Tr.T("src.col.status")), head: true));
        foreach (var s in shown)
        {
            var share = ShareOf(s);
            var status = s.Text("status") ?? "";
            var (text, brush) = status switch
            {
                "ok" => (Tr.T("status.ok"), "Fg2"),
                "stale" => (Tr.T("status.stale", ("n", Math.Round(s.Num("ageMin") ?? 0))), "Warn"),
                "failed" => (Tr.T("status.failed"), "Err"),
                "rejected" => (Tr.T("status.rejected"), "Warn"),
                _ => ("", "Fg2"),
            };
            var name = new StackPanel();
            name.Children.Add(new TextBlock { Text = SettingsContext.SourceName(s.Text("source"), s.Text("label")), TextTrimming = TextTrimming.CharacterEllipsis });
            if (now && s.Get("obs") is { ValueKind: JsonValueKind.Object } o)
            {
                var dz = o.Num("dz") ?? 0;
                var parts = new[]
                {
                    o.NonEmpty("station"), units.DistanceText(o.Num("distKm") ?? 0),
                    dz != 0 ? Tr.T("src.obs.height", ("dz", (dz > 0 ? "+" : "−") + Tr.Num(Math.Abs(dz)))) : null,
                    Tr.T("common.minAgo", ("n", Math.Round(o.Num("ageMin") ?? 0))),
                };
                name.Children.Add(Wrap(Tr.T("src.obs", ("where", string.Join(" · ", parts.OfType<string>()))), 11, "Fg2"));
            }
            if (BiasLine(s.Get("bias"), units) is { } bias) name.Children.Add(Wrap(bias, 11, "Fg2"));
            var temp = now && s.Num("temp") is { } t && status != "failed" ? Tr.Num(units.TempValue(t), 1) + "°" : "";
            var statusCell = Cell(text, brush, 11.5);
            var error = s.Text("error");
            if (status is "failed" or "stale" && !string.IsNullOrEmpty(error)) statusCell.ToolTip = EngineText.Error(error);
            var noShare = now || !s.Flag("ok") ? "—" : s.Num("weight") == 0 && s.Get("obs").ValueKind != JsonValueKind.Object ? Tr.T("src.share.none") : Tr.T("src.share.noPeriod");
            table.Children.Add(SourceRow(name, Cell(temp, status == "failed" ? "Err" : null), ShareBar(share, share > 0 ? Tr.Num(share * 100, 1) + "%" : noShare), statusCell));
        }
        if (now && r.Get("current") is { ValueKind: JsonValueKind.Object } c && c.Num("temp") is { } ft)
            table.Children.Add(SourceRow(Cell(Tr.T("src.total"), bold: true), Cell(Tr.Num(units.TempValue(ft), 1) + "°", bold: true),
                Cell("±" + Tr.Num(units.TempDelta(c.Num("spread") ?? 0), 1) + "°", bold: true), Cell(Tr.Plural("src.count", c.Num("n") ?? 0), bold: true), last: na.Length == 0));
        if (na.Length > 0)
            table.Children.Add(Wrap(Tr.T("src.na", ("list", string.Join(Tr.T("common.listSep"), na.Select(s => SettingsContext.SourceName(s.Text("source"), s.Text("label")))))),
                11.5, "Fg2", new(0, 8, 0, 0)));
    }

    // One line per source: 订正 气温 −0.3° · 降水概率 −12%（VMMC 14 km）. Learning, off and unknown height are not spelled out
    // one by one: "learning" when nothing is active yet, otherwise only the active parts.
    private static string? BiasLine(JsonElement b, Units units)
    {
        if (b.ValueKind != JsonValueKind.Object) return null;
        var status = b.Text("status");
        if (status == "none") return Tr.T("src.bias.none");
        var where = b.NonEmpty("station") is { } st ? $"{st} {units.DistanceText(b.Num("distKm") ?? 0)}" : null;
        var parts = new List<string>();
        // value is subtracted from the forecast: +0.8 means it ran 0.8° warm there, so it is lowered by 0.8°
        if (status == "active") parts.Add(Tr.T("src.bias.temp", ("v", Signed(units.TempDelta(-(b.Num("value") ?? 0))))));
        var p = b.Get("pop");
        if (p.Text("status") == "active")
            parts.Add(Math.Abs(p.Num("value") ?? 0) < 0.05 ? Tr.T("src.bias.popCalibrated") : Tr.T("src.bias.pop", ("v", Signed(-(p.Num("value") ?? 0), 0))));
        if (parts.Count == 0)
            return status == "learning" || p.Text("status") == "learning" ? Tr.T("src.bias.learning") : null;
        var line = string.Join(" · ", parts);
        return where != null ? Tr.T("src.bias.line", ("parts", line), ("where", where)) : Tr.T("src.bias.lineShort", ("parts", line));
    }

    private static string Signed(double v, int decimals = 1)
    {
        var r = Math.Round(v, decimals, MidpointRounding.AwayFromZero);
        return r == 0 ? "±" + Tr.Num(0, decimals) : (r > 0 ? "+" : "−") + Tr.Num(Math.Abs(r), decimals);
    }

    // the widget forgets its in-memory stores when it sees `biasClearedAt` change; the files are removed here too,
    // so it also works while the widget is not running
    private async Task ClearLearning()
    {
        if (!Ctx.Offscreen && MessageBox.Show(Owner, Tr.T("src.clear.confirm"), Tr.T("src.clear"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        var dir = Path.Combine(Ctx.Config.Profile, "bias");
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        await Ctx.Save(new { biasClearedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, render: false);
        Status(clearStatus, Tr.T("src.cleared"), "Ok");
    }

    // ------------------------------------------------------------------ QWeather
    private void RenderQw()
    {
        var q = Cfg.Get("qweather");
        var host = q.Text("host") ?? "";
        var hasKey = q.Flag("keyEnc");
        if (!qwHost.IsKeyboardFocusWithin) qwHost.Text = host;
        qwKey.Tag = hasKey ? Tr.T("qw.key.saved") : Tr.T("qw.key.placeholder");
        KeyHint();
        var (text, brush) = host.Length > 0 && hasKey ? (Tr.T("qw.state.on"), "Ok")
            : hasKey ? (Tr.T("qw.state.noHost"), "Warn")
            : host.Length > 0 ? (Tr.T("qw.state.noKey"), "Warn")
            : (Tr.T("qw.state.off"), "Fg2");
        qwStateText.Text = text;
        qwStateText.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private void KeyHint()
    {
        qwKey.ApplyTemplate();
        if (qwKey.Template?.FindName("Hint", qwKey) is TextBlock hint)
        {
            hint.Text = qwKey.Tag as string ?? "";
            hint.Visibility = qwKey.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async Task<(bool Ok, string Text)> TryQw(string host, string key)
    {
        try { return (true, await Ctx.Weather.TestQWeatherAsync(new(host, key), Ctx.Token)); }
        catch (QWeatherException e) { return (false, (e.Status > 0 ? $"HTTP {e.Status} · " : "") + EngineText.Error(e.Message)); }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or TaskCanceledException) { return (false, EngineText.Error(e.Message)); }
    }

    private async Task TestQw()
    {
        Status(qwStatus, Tr.T("qw.testing"), "Fg2");
        var host = QWeather.NormalizeHost(qwHost.Text);
        var key = qwKey.Password.Trim();
        var saved = Cfg.Get("qweather");
        if (host.Length == 0 && (saved.Text("host") ?? "").Length == 0) { Status(qwStatus, Tr.T("qw.needHost"), "Err"); return; }
        if (key.Length == 0 && !saved.Flag("keyEnc")) { Status(qwStatus, Tr.T("qw.needKey"), "Err"); return; }
        var (ok, text) = await TryQw(host.Length > 0 ? host : saved.Text("host")!, key.Length > 0 ? key : Ctx.Config.GetQWeatherKey());
        Status(qwStatus, ok ? Tr.T("qw.ok", ("sample", text)) : Tr.T("qw.failed", ("reason", text)), ok ? "Ok" : "Err");
    }

    private async Task SaveQw()
    {
        var host = QWeather.NormalizeHost(qwHost.Text);
        var key = qwKey.Password.Trim();
        await Ctx.Config.SetQWeatherAsync(host, key.Length > 0 ? key : null, Ctx.Token);
        qwKey.Password = "";
        RenderQw();
        if (host.Length == 0 || !Cfg.Get("qweather").Flag("keyEnc")) { Status(qwStatus, Tr.T("qw.saved"), "Fg2"); return; }
        Status(qwStatus, Tr.T("qw.testing"), "Fg2");
        var (ok, text) = await TryQw(host, Ctx.Config.GetQWeatherKey());
        Status(qwStatus, ok ? Tr.T("qw.ok", ("sample", text)) : Tr.T("qw.savedFailed", ("reason", text)), ok ? "Ok" : "Err");
    }

    private async Task ClearQw()
    {
        await Ctx.Config.SetQWeatherKeyAsync(null, Ctx.Token);
        RenderQw();
        Status(qwStatus, Tr.T("qw.keyCleared"), "Fg2");
    }

    // ------------------------------------------------------------------ local services
    private void RenderProviders()
    {
        providers.Children.Clear();
        var locations = Cfg.Get("locations").Rows().ToArray();
        foreach (var p in Ctx.Weather.PublicProviderInfo(Cfg.Get("providers")))
        {
            var here = locations.Where(l => p.Bbox.Any(b => l.Num("lat") is { } la && l.Num("lon") is { } lo && la >= b[0] && la <= b[1] && lo >= b[2] && lo <= b[3]))
                .Select(l => PlaceNames.Display(l)).ToArray();
            var toggle = Toggle(Owner);
            toggle.IsChecked = p.Enabled;
            var id = p.Id;
            toggle.Click += async (_, _) => await Ctx.Safe(() => Ctx.Save(new { providers = new Dictionary<string, object> { [id] = new { enabled = toggle.IsChecked == true } } }));
            var coverage = Tr.Maybe("coverage." + p.Id) is { } c ? Tr.Fill(c, [("km", Metar.MaxKm)]) : p.CoverageText;
            var line = Hint(Run(coverage + " · "), Link(Tr.T("src.website"), p.Homepage));
            if (here.Length > 0) line.Inlines.Add(Run(" · " + Tr.T("src.appliesTo", ("names", string.Join(Tr.T("common.listSep"), here)))));
            Add(providers, Setting(SettingsContext.SourceName(p.Id, p.Label), toggle, line));
        }
    }

    // ------------------------------------------------------------------ blocks
    private static Border SourceRow(FrameworkElement name, FrameworkElement temp, FrameworkElement share, FrameworkElement status, bool head = false, bool last = false)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new() { Width = new(1.5, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(52) });
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        foreach (var e in new[] { name, temp, share, status }) e.VerticalAlignment = VerticalAlignment.Center;
        Put(g, name, 0, new(0, 0, 10, 0));
        Put(g, temp, 1, new(0, 0, 10, 0));
        Put(g, share, 2, new(0, 0, 10, 0));
        Put(g, status, 3, new(0));
        if (head) foreach (var t in new[] { name, temp, share, status }.OfType<TextBlock>()) { t.FontSize = 11.5; t.SetResourceReference(TextBlock.ForegroundProperty, "Fg2"); }
        var row = new Border { Child = g, Padding = new(0, 5, 0, 5), BorderThickness = new(0, 0, 0, last ? 0 : 1) };
        row.SetResourceReference(Border.BorderBrushProperty, "Line");
        return row;
    }

    private static Grid ShareBar(double share, string label)
    {
        var g = new Grid { Height = 16, ClipToBounds = true };
        var back = new Border { CornerRadius = new(4) };
        back.SetResourceReference(Border.BackgroundProperty, "Hover");
        g.Children.Add(back);
        var fillHost = new Grid();
        var w = Math.Clamp(Math.Round(share * 100) / 100, 0, 1);
        fillHost.ColumnDefinitions.Add(new() { Width = new(w, GridUnitType.Star) });
        fillHost.ColumnDefinitions.Add(new() { Width = new(1 - w, GridUnitType.Star) });
        var fill = new Border { CornerRadius = new(4, 0, 0, 4) };
        fill.SetResourceReference(Border.BackgroundProperty, "ShareFill");
        fillHost.Children.Add(fill);
        g.Children.Add(fillHost);
        g.Children.Add(new TextBlock { Text = label, FontSize = 11, Margin = new(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return g;
    }
}
