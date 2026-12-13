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
        ["qw", "owm", "tio", "wapi", "hko", "nws", "dwd", "metar", "om_best", "om_ecmwf", "om_gfs", "om_icon", "om_jma", "om_ukmo", "om_mf", "om_gem", "om_cma", "om_knmi", "om_dmi", "om_metno", "om_ch", "om_it"];

    private readonly ComboBox location = new() { MinWidth = 140 };
    private readonly StackPanel horizonTabs = new();
    private readonly Dictionary<string, CheckBox> providerToggles = [];
    private readonly StackPanel table = new() { Margin = new(0, 6, 0, 0) };
    private readonly TextBlock clearStatus = StatusLine();
    private readonly ComboBox refresh = new() { MinWidth = 120 };
    private readonly StackPanel providers = new();
    private readonly StackPanel weights = new() { Margin = new(0, 4, 0, 0) };
    private readonly List<PlatformRow> platforms = [];
    private string horizon = "now";
    private string? locationId;

    // API platforms: id, name when there is no `src.{id}`, where the key is made, where the prices are
    private static readonly (string Id, string Label, string KeyUrl, string PriceUrl)[] Platforms =
    [
        ("qw", "QWeather", "https://console.qweather.com/", "https://dev.qweather.com/docs/finance/pricing/"),
        ("owm", OpenWeatherMap.Label, "https://home.openweathermap.org/api_keys", "https://openweathermap.org/price"),
        ("tio", Tomorrow.Label, "https://app.tomorrow.io/development/keys", "https://www.tomorrow.io/weather-api/"),
        ("wapi", WeatherApi.Label, "https://www.weatherapi.com/my/", "https://www.weatherapi.com/pricing.aspx"),
    ];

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
        // built once (not in RenderTable), so the underline slides from the old tab to the new one
        horizonTabs.Children.Add(Tabs(Owner, [("now", Tr.T("src.horizon.now")), ("h48", Tr.T("src.horizon.h48")), ("d37", Tr.T("src.horizon.d37"))],
            horizon, h => { horizon = h; RenderTable(); }));
        body.Children.Add(horizonTabs);
        body.Children.Add(table);
        body.Children.Add(Row(Btn(Tr.T("src.openLearning"), OpenLearning), Btn(Tr.T("src.clear"), ClearLearning, "GhostButton")));
        body.Children.Add(clearStatus);

        // ---- API platforms: the user's own key, worldwide
        g = Group(page, Tr.T("src.group.api"));
        Add(g, Hint(Tr.T("src.api.hint"), new(0)), new(16, 10, 16, 10));
        foreach (var (id, label, keyUrl, priceUrl) in Platforms)
        {
            var row = new PlatformRow(this, id, SettingsContext.SourceName(id, label), keyUrl, priceUrl);
            platforms.Add(row);
            Add(g, row.View);
        }

        // ---- local services: official, no key, used where they cover the place
        g = Group(page, Tr.T("src.group.local"));
        Add(g, Hint(Tr.T("src.local.hint"), new(0)), new(16, 10, 16, 10));
        Add(g, providers, new(0));

        // ---- refresh
        g = Group(page, Tr.T("src.group.refresh"));
        foreach (var m in new[] { 10, 15, 30 })
            refresh.Items.Add(new ComboBoxItem { Content = Tr.Plural("common.minutes", m), Tag = m.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Add(g, Setting(Tr.T("src.refresh"), refresh));
        refresh.SelectionChanged += async (_, _) =>
        {
            if (!Ctx.Rendering && Value(refresh) is { } v) await Ctx.Safe(() => Ctx.Save(new { refreshMinutes = int.Parse(v, System.Globalization.CultureInfo.InvariantCulture) }, render: false));
        };

        // ---- advanced
        g = Group(page, null);
        Add(g, Details(Owner, Tr.T("src.weights"), Hint(Tr.T("src.weights.hint"), new(0, 0, 0, 6)), weights), new(0));
    }

    public override void Render()
    {
        RenderTable();
        foreach (var p in platforms) p.Render();
        RenderProviders();
        Quiet(() =>
        {
            Select(refresh, ((int)(Cfg.Num("refreshMinutes") ?? 15)).ToString(System.Globalization.CultureInfo.InvariantCulture));
        });
        RenderWeights(force: true);
    }

    public override void CacheChanged()
    {
        RenderTable();
        RenderWeights(force: false);
    }

    // Weight multipliers only for the sources that take part somewhere: used at one of the places (in the last results),
    // an API platform with a key, or a multiplier already changed (so it can be put back). No results yet: all of them.
    private string shownWeights = "";

    private void RenderWeights(bool force)
    {
        var used = Ctx.Cache.ValueKind == JsonValueKind.Object
            ? Ctx.Cache.EnumerateObject().SelectMany(r => r.Value.Get("sources").Rows())
                .Where(s => s.Text("status") is { } st && st != "na").Select(s => s.Text("source")).OfType<string>().ToHashSet()
            : [];
        var saved = Cfg.Get("weights");
        var ids = used.Count == 0 ? WeightIds : WeightIds.Where(id => used.Contains(id) || platforms.Any(p => p.Id == id && p.Configured) ||
            (saved.Num(id) is { } w && w != 1)).ToArray();
        var key = string.Join(",", ids);
        if (!force && key == shownWeights) return;
        shownWeights = key;
        Quiet(() =>
        {
            weights.Children.Clear();
            foreach (var id in ids)
            {
                var weightId = id;
                weights.Children.Add(SliderRow(Ctx, SettingsContext.SourceName(id, Platforms.FirstOrDefault(p => p.Id == id).Label ?? id), 0, 3, 0.1,
                    saved.Num(id) ?? 1, v => Ctx.Save(new { weights = new Dictionary<string, double> { [weightId] = v } }, render: false)));
            }
        });
    }

    // the screenshot tool opens a platform's key editor this way (tools/settings-shot --edit=<id>)
    internal void EditPlatform(string id) => platforms.FirstOrDefault(p => p.Id == id)?.Edit(true);

    // ------------------------------------------------------------------ weights table
    private void RenderTable()
    {
        var home = Ctx.HomeId();
        var states = Cfg.Get("locations").Rows().Select(l => (Id: l.Text("id") ?? "", Name: PlaceNames.Display(l), Home: l.Text("id") == home)).ToList();
        Quiet(() =>
        {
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
                name.Children.Add(Wrap(KeepUnits(Tr.T("src.obs", ("where", string.Join(" · ", parts.OfType<string>())))), Ramp.Caption, "Fg2"));
            }
            if (BiasLine(s.Get("bias"), units) is { } bias) name.Children.Add(Wrap(KeepUnits(bias), Ramp.Caption, "Fg2"));
            var temp = now && s.Num("temp") is { } t && status != "failed" ? Tr.Num(units.TempValue(t), 1) + "°" : "";
            var statusCell = Cell(text, brush, Ramp.Caption);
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
                Ramp.Caption, "Fg2", new(0, 8, 0, 0)));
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

    // "14 km", "17 分钟前": a number stays on the line of the word after it (no-break space instead of a space)
    private static string KeepUnits(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"(?<=\d) (?=\S)", "\u00A0");

    private static string Signed(double v, int decimals = 1)
    {
        var r = Math.Round(v, decimals, MidpointRounding.AwayFromZero);
        return r == 0 ? "±" + Tr.Num(0, decimals) : (r > 0 ? "+" : "−") + Tr.Num(Math.Abs(r), decimals);
    }

    private string LearningDir => Path.Combine(Ctx.Config.Profile, "bias");

    private Task OpenLearning()
    {
        Directory.CreateDirectory(LearningDir);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LearningDir) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    }

    // the widget forgets its in-memory stores when it sees `biasClearedAt` change; the files are removed here too,
    // so it also works while the widget is not running
    private async Task ClearLearning()
    {
        // two steps in the window's own dialog: what it costs, then a last warning
        if (!await Ctx.Confirm(Tr.T("src.clear"), Tr.T("src.clear.confirm"), Tr.T("common.continue")) ||
            !await Ctx.Confirm(Tr.T("src.clear"), Tr.T("src.clear.confirm2"), Tr.T("src.clear.yes")))
            return;
        try { if (Directory.Exists(LearningDir)) Directory.Delete(LearningDir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        await Ctx.Save(new { biasClearedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, render: false);
        Status(clearStatus, Tr.T("src.cleared"), "Ok");
    }

    // ------------------------------------------------------------------ API platforms
    // One row per platform. Saved: name, state, links and test / change / remove. The inputs show only while adding or
    // changing a key, so a saved key is never an empty box with a hint in it.
    private sealed class PlatformRow
    {
        private readonly SourcesPage page;
        private readonly string id;
        private readonly string name;
        public string Id => id;
        private readonly TextBlock state = Cell("", size: Ramp.Caption);
        private readonly StackPanel actions = new() { Orientation = Orientation.Horizontal };
        private readonly Button add, test, change, remove;
        private readonly StackPanel editor = new() { Visibility = Visibility.Collapsed };
        private readonly TextBox host = Input("abc1234xyz.re.qweatherapi.com");
        private readonly PasswordBox key = new();
        private readonly TextBlock status = StatusLine();
        private bool editing;

        public StackPanel View { get; } = new();
        private bool IsQw => id == "qw";
        private SettingsContext Ctx => page.Ctx;

        public PlatformRow(SourcesPage page, string id, string name, string keyUrl, string priceUrl)
        {
            this.page = page;
            state.VerticalAlignment = VerticalAlignment.Center;
            state.Margin = new(8, 0, 0, 0);
            this.id = id;
            this.name = name;
            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
            title.Children.Add(state);
            var line = Hint(Run((IsQw ? Tr.T("api.feat.qw") : Tr.T("api.feat.forecast")) + " · "), Link(Tr.T("api.getKey"), keyUrl), Run(" · "),
                Link(Tr.T("api.pricing"), priceUrl));
            var left = new StackPanel();
            left.Children.Add(title);
            line.Margin = new(0, 2, 0, 0);
            left.Children.Add(line);
            add = page.Btn(Tr.T("api.add"), () => { Edit(true); return Task.CompletedTask; });
            test = page.Btn(Tr.T("qw.test"), Test);
            change = page.Btn(Tr.T("api.change"), () => { Edit(true); return Task.CompletedTask; }, "GhostButton");
            remove = page.Btn(Tr.T("api.remove"), Remove, "GhostButton");
            foreach (var b in new[] { add, test, change, remove }) { b.Margin = new(6, 0, 0, 0); actions.Children.Add(b); }
            View.Children.Add(FillRow(left, actions));
            ((FrameworkElement)View.Children[0]).Margin = new(0);

            if (IsQw)
            {
                host.SpellCheck.IsEnabled = false;
                editor.Children.Add(Field("API Host", host, Link(Tr.T("api.host.where"), "https://dev.qweather.com/docs/configuration/api-config/")));
            }
            key.PasswordChanged += (_, _) => KeyHint();
            key.Loaded += (_, _) => KeyHint();
            editor.Children.Add(Field("API Key", key));
            editor.Children.Add(Row(page.Btn(Tr.T("common.save"), Save, "PrimaryButton"), page.Btn(Tr.T("common.cancel"), () => { Edit(false); return Task.CompletedTask; }, "GhostButton")));
            View.Children.Add(editor);
            View.Children.Add(status);
        }

        private string SavedHost => page.Cfg.Get("qweather").Text("host") ?? "";
        private bool HasKey => IsQw ? page.Cfg.Get("qweather").Flag("keyEnc") : page.Cfg.Get("apiKeys").Flag(id);
        public bool Configured => HasKey && (!IsQw || SavedHost.Length > 0);

        public void Render()
        {
            var (text, brush) = Configured ? (Tr.T("qw.state.on"), "Ok")
                : IsQw && HasKey ? (Tr.T("qw.state.noHost"), "Warn")
                : IsQw && SavedHost.Length > 0 ? (Tr.T("qw.state.noKey"), "Warn")
                : (Tr.T("qw.state.off"), "Fg2");
            state.Text = "· " + text;
            state.SetResourceReference(TextBlock.ForegroundProperty, brush);
            var known = HasKey || (IsQw && SavedHost.Length > 0);
            add.Visibility = !known && !editing ? Visibility.Visible : Visibility.Collapsed;
            test.Visibility = Configured && !editing ? Visibility.Visible : Visibility.Collapsed;
            change.Visibility = known && !editing ? Visibility.Visible : Visibility.Collapsed;
            remove.Visibility = known && !editing ? Visibility.Visible : Visibility.Collapsed;
            editor.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            key.Tag = HasKey ? Tr.T("api.key.keep") : Tr.T("qw.key.placeholder");
            KeyHint();
        }

        public void Edit(bool on)
        {
            editing = on;
            key.Password = "";
            if (on && IsQw) host.Text = SavedHost;
            if (on) status.Visibility = Visibility.Collapsed;
            Render();
            if (on) (IsQw && SavedHost.Length == 0 ? host : (Control)key).Focus();
        }

        private void KeyHint()
        {
            key.ApplyTemplate();
            if (key.Template?.FindName("Hint", key) is TextBlock hint)
            {
                hint.Text = key.Tag as string ?? "";
                hint.Visibility = key.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private async Task Save()
        {
            var newKey = key.Password.Trim();
            if (IsQw)
            {
                var h = QWeather.NormalizeHost(host.Text);
                if (h.Length == 0) { Status(status, Tr.T("qw.needHost"), "Err"); return; }
                if (newKey.Length == 0 && !HasKey) { Status(status, Tr.T("qw.needKey"), "Err"); return; }
                await Ctx.Config.SetQWeatherAsync(h, newKey.Length > 0 ? newKey : null, Ctx.Token);
            }
            else
            {
                if (newKey.Length == 0 && !HasKey) { Status(status, Tr.T("qw.needKey"), "Err"); return; }
                if (newKey.Length > 0) await Ctx.Config.SetApiKeyAsync(id, newKey, Ctx.Token);
            }
            Edit(false);
            await Test();
        }

        private async Task Remove()
        {
            if (!await Ctx.Confirm(Tr.T("api.remove.title", ("name", name)), Tr.T("api.remove.confirm"), Tr.T("api.remove"))) return;
            if (IsQw) await Ctx.Config.SetQWeatherAsync("", "", Ctx.Token);
            else await Ctx.Config.SetApiKeyAsync(id, null, Ctx.Token);
            editing = false;
            Render();
            Status(status, Tr.T("api.removed"), "Fg2");
        }

        private async Task Test()
        {
            if (!Configured) { Render(); return; }
            Status(status, Tr.T("qw.testing"), "Fg2");
            string? sample = null, reason = null;
            try
            {
                sample = IsQw ? await Ctx.Weather.TestQWeatherAsync(new(SavedHost, Ctx.Config.GetQWeatherKey()), Ctx.Token)
                    : await Ctx.Weather.TestApiKeyAsync(id, Ctx.Config.GetApiKey(id), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Ctx.Token);
            }
            catch (QWeatherException e) { reason = (e.Status > 0 ? $"HTTP {e.Status} · " : "") + EngineText.Error(e.Message); }
            catch (Exception e) when (e is InvalidOperationException or HttpRequestException or TimeoutException or TaskCanceledException or JsonException)
            {
                reason = EngineText.Error(e.Message);
            }
            Status(status, sample != null ? Tr.T("qw.ok", ("sample", sample)) : Tr.T("qw.failed", ("reason", reason ?? "")), sample != null ? "Ok" : "Err");
        }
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
            // the switch outlives the rebuild its own save causes, so its knob keeps sliding
            if (!providerToggles.TryGetValue(p.Id, out var toggle))
            {
                var id = p.Id;
                var made = toggle = providerToggles[id] = Toggle(Owner);
                made.Click += async (_, _) => await Ctx.Safe(() => Ctx.Save(new { providers = new Dictionary<string, object> { [id] = new { enabled = made.IsChecked == true } } }));
            }
            (toggle.Parent as Panel)?.Children.Remove(toggle);
            toggle.IsChecked = p.Enabled;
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
        if (head) foreach (var t in new[] { name, temp, share, status }.OfType<TextBlock>()) { t.FontSize = Ramp.Caption; ApplyOpticalFont(t, Ramp.Caption); t.SetResourceReference(TextBlock.ForegroundProperty, "Fg2"); }
        var row = new Border { Child = g, Padding = new(0, 5, 0, 5), BorderThickness = new(0, 0, 0, last ? 0 : 1) };
        row.SetResourceReference(Border.BorderBrushProperty, "Line");
        return row;
    }

    private static Grid ShareBar(double share, string label)
    {
        var g = new Grid { Height = 16, ClipToBounds = true };
        var back = new Border { CornerRadius = Radii.Control };
        back.SetResourceReference(Border.BackgroundProperty, "Hover");
        g.Children.Add(back);
        var fillHost = new Grid();
        var w = Math.Clamp(Math.Round(share * 100) / 100, 0, 1);
        fillHost.ColumnDefinitions.Add(new() { Width = new(w, GridUnitType.Star) });
        fillHost.ColumnDefinitions.Add(new() { Width = new(1 - w, GridUnitType.Star) });
        var fill = new Border { CornerRadius = Radii.ControlLeft };
        fill.SetResourceReference(Border.BackgroundProperty, "ShareFill");
        fillHost.Children.Add(fill);
        g.Children.Add(fillHost);
        var barLabel = new TextBlock { Text = label, FontSize = Ramp.Caption, Margin = new(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        ApplyOpticalFont(barLabel, Ramp.Caption);
        g.Children.Add(barLabel);
        return g;
    }
}
