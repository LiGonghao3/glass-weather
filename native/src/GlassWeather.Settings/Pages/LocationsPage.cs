using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Input;
using GlassWeather.Core;
using GlassWeather.Core.Geo;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Text;
using static GlassWeather.Settings.Ui;

namespace GlassWeather.Settings.Pages;

internal sealed class LocationsPage(SettingsContext ctx) : Page(ctx)
{
    private readonly StackPanel list = new();
    private readonly StackPanel searchPane = new(), coordPane = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox search = Input(Tr.T("loc.search.placeholder"));
    private readonly StackPanel results = new() { Margin = new(0, 6, 0, 0) };
    private readonly TextBox cName = Input(Tr.T("loc.coord.namePlaceholder")), cPair = Input("23.1291, 113.2644");
    private readonly TextBlock cPreview = StatusLine();
    private string? renaming;
    private CancellationTokenSource? searchCts;
    private readonly HashSet<string> resolving = [];

    protected override void Build(StackPanel page)
    {
        page.Children.Add(Title(Owner, Tr.T("page.locations")));
        page.Children.Add(list);

        var add = Group(page, Tr.T("loc.add"));
        var body = Add(add, new StackPanel());
        body.Children.Add(Tabs(Owner, [("search", Tr.T("loc.tab.search")), ("coord", Tr.T("loc.tab.coord"))], "search", tab =>
        {
            searchPane.Visibility = tab == "search" ? Visibility.Visible : Visibility.Collapsed;
            coordPane.Visibility = tab == "coord" ? Visibility.Visible : Visibility.Collapsed;
        }));
        searchPane.Children.Add(FillRow(search, Btn(Tr.T("loc.search.button"), DoSearch)));
        searchPane.Children.Add(results);
        search.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await Ctx.Safe(DoSearch); };
        body.Children.Add(searchPane);

        coordPane.Children.Add(Field(Tr.T("loc.coord.name"), cName));
        coordPane.Children.Add(Field(Tr.T("loc.coord.value"), cPair, Run(Tr.T("loc.coord.formats"))));
        coordPane.Children.Add(cPreview);
        coordPane.Children.Add(Row(Btn(Tr.T("loc.coord.add"), AddCoord, "PrimaryButton")));
        cPair.TextChanged += (_, _) => Preview();
        body.Children.Add(coordPane);
    }

    public override void Render()
    {
        list.Children.Clear();
        var rows = Cfg.Get("locations").Rows().ToArray();
        var group = Group(list, null);
        if (rows.Length == 0)
        {
            Add(group, Wrap(Tr.T("loc.empty"), Ramp.Body, "Fg2"));
            return;
        }
        var home = Ctx.HomeId();
        for (var i = 0; i < rows.Length; i++) Add(group, Item(rows[i], i, rows.Length, home), new(10, 8, 12, 8)).Tag = rows[i].Text("id");
        rowGroup = group;
        if (reorderFrom != null) SlideRows(group);
        if (!Ctx.Offscreen) BackfillMissingNames(rows);
    }

    // ------------------------------------------------------------------ reorder motion
    // Moving a place up or down rebuilds the list. The rows' places before the rebuild are noted (Move); after it each row
    // starts where it was and slides to its new place on the fast-out curve (design/foundations.md section 3a). The row
    // that was moved is lifted: drawn above the others with an opaque card fill, so the one it passes slides underneath.
    private StackPanel? rowGroup;
    private Dictionary<string, double>? reorderFrom;
    private string? reorderLead;

    private Dictionary<string, double> RowPlaces() =>
        rowGroup == null ? [] : rowGroup.Children.OfType<Border>()
            .Where(b => b.Child is FrameworkElement { Tag: string } && b.ActualHeight > 0)
            .ToDictionary(b => (string)((FrameworkElement)b.Child).Tag, b => b.TranslatePoint(new Point(0, 0), rowGroup).Y);

    private void SlideRows(StackPanel group)
    {
        var from = reorderFrom!;
        var lead = reorderLead;
        reorderFrom = null; reorderLead = null;
        if (!SystemParameters.ClientAreaAnimation) return;
        group.UpdateLayout();   // the new places, before the first frame shows them
        foreach (var row in group.Children.OfType<Border>())
        {
            if (row.Child is not FrameworkElement { Tag: string id } || !from.TryGetValue(id, out var was)) continue;
            var delta = was - row.TranslatePoint(new Point(0, 0), group).Y;
            if (Math.Abs(delta) < .5) continue;
            var move = new TranslateTransform(0, delta);
            row.RenderTransform = move;
            if (id == lead)
            {
                Panel.SetZIndex(row, 1);
                row.SetResourceReference(Border.BackgroundProperty, "CardLifted");
            }
            var slide = new DoubleAnimation(0, Motion.Reorder) { EasingFunction = Motion.FastOutEase };
            slide.Completed += (_, _) => { row.ClearValue(Border.BackgroundProperty); Panel.SetZIndex(row, 0); row.RenderTransform = null; };
            move.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    private Grid Item(JsonElement l, int index, int count, string? home)
    {
        var id = l.Text("id") ?? "";
        var isHome = id == home;
        var grid = new Grid();
        foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });

        var star = Ctx.IconButton(isHome ? "" : "", isHome ? Tr.T("loc.home") : Tr.T("loc.setHome"), () => Ctx.Save(new { homeId = id }));
        if (isHome) star.SetResourceReference(Control.ForegroundProperty, "StarOn");
        Put(grid, star, 0, new(0, 0, 8, 0));

        var shownName = PlaceNames.Display(l);
        var main = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (renaming == id)
        {
            var box = new TextBox { Text = shownName, MaxLength = 24, Padding = new(6, 2, 6, 2), MinWidth = 80 };
            box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
            box.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Enter) await Ctx.Safe(() => CommitRename(id, box.Text));
                if (e.Key == Key.Escape) { renaming = null; Render(); }
            };
            box.LostKeyboardFocus += async (_, _) => { if (renaming == id) await Ctx.Safe(() => CommitRename(id, box.Text)); };
            main.Children.Add(box);
        }
        else main.Children.Add(new TextBlock { Text = shownName, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        var desc = l.Text("desc") ?? "";
        var lat = l.Num("lat") ?? 0; var lon = l.Num("lon") ?? 0;
        main.Children.Add(Small($"{desc}{(desc.Length > 0 ? " · " : "")}{CoordinateParser.ToDms(lat, CoordinateAxis.Latitude)} {CoordinateParser.ToDms(lon, CoordinateAxis.Longitude)}"));
        Put(grid, main, 1, new(0, 0, 8, 0));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(Ctx.IconButton("\uE70F", Tr.T("loc.rename"), () => { renaming = id; Render(); return Task.CompletedTask; }));
        var up = Ctx.IconButton("", Tr.T("loc.moveUp"), () => Move(index, -1)); up.IsEnabled = index > 0;
        var down = Ctx.IconButton("", Tr.T("loc.moveDown"), () => Move(index, 1)); down.IsEnabled = index < count - 1;
        actions.Children.Add(up);
        actions.Children.Add(down);
        actions.Children.Add(Ctx.IconButton("", Tr.T("loc.delete"), () => Delete(id)));
        Put(grid, actions, 2, new(0));
        return grid;
    }

    private Task AddLocation(object loc)
    {
        var rows = Cfg.Get("locations").Rows().ToList();
        var id = "l" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x") + Guid.NewGuid().ToString("N")[..3];
        rows.Add(WeatherJson.ToJson(loc).With(("id", id)));
        return rows.Count == 1 ? Ctx.Save(new { locations = rows, homeId = id }) : Ctx.Save(new { locations = rows });
    }

    private Task CommitRename(string id, string text)
    {
        renaming = null;
        var name = text.Trim();
        if (name.Length == 0) { Render(); return Task.CompletedTask; }
        // User-renamed locations become custom names and stop translating automatically.
        return Ctx.Save(new { locations = Cfg.Get("locations").Rows().Select(l => l.Text("id") == id
            ? l.With(("name", name), ("customName", true)).Without("names", "osmId") : l).ToArray() });
    }

    private Task Move(int i, int step)
    {
        var rows = Cfg.Get("locations").Rows().ToArray();
        if (i + step < 0 || i + step >= rows.Length) return Task.CompletedTask;
        reorderFrom = RowPlaces();
        reorderLead = rows[i].Text("id");
        (rows[i], rows[i + step]) = (rows[i + step], rows[i]);
        return Ctx.Save(new { locations = rows });
    }

    private async Task Delete(string id)
    {
        await FadeOutRow(id);
        var rows = Cfg.Get("locations").Rows().Where(l => l.Text("id") != id).ToArray();
        await (id == Ctx.HomeId() ? Ctx.Save(new { locations = rows, homeId = rows.FirstOrDefault().Text("id") }) : Ctx.Save(new { locations = rows }));
    }

    // A deleted place fades out, then its row closes up and the rows below rise into the gap; the list is saved and
    // rebuilt after that, with every row already where the rebuild puts it (design/foundations.md section 3a).
    private Task FadeOutRow(string id)
    {
        var row = rowGroup?.Children.OfType<Border>().FirstOrDefault(b => b.Child is FrameworkElement { Tag: string t } && t == id);
        if (row == null || row.ActualHeight <= 0 || !SystemParameters.ClientAreaAnimation) return Task.CompletedTask;
        var done = new TaskCompletionSource();
        row.IsHitTestVisible = false;
        row.ClipToBounds = true;
        row.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, Motion.RemoveFade) { EasingFunction = Motion.FastOutEase });
        var close = new DoubleAnimation(row.ActualHeight, 0, Motion.RemoveClose) { BeginTime = Motion.RemoveCloseDelay, EasingFunction = Motion.FastOutEase };
        close.Completed += (_, _) => done.TrySetResult();
        row.BeginAnimation(FrameworkElement.HeightProperty, close);
        return done.Task;
    }

    private async Task DoSearch()
    {
        var q = search.Text.Trim();
        if (q.Length == 0) return;
        searchCts?.Cancel();
        searchCts?.Dispose();
        var cts = searchCts = CancellationTokenSource.CreateLinkedTokenSource(Ctx.Token);
        results.Children.Clear();
        results.Children.Add(Hint(Tr.T("loc.searching")));
        IReadOnlyList<SearchPlace> found;
        try { found = await Ctx.Weather.SearchAsync(q, Ctx.Config.QWeatherCredentials(), cts.Token); }
        catch (OperationCanceledException) when (!Ctx.Token.IsCancellationRequested) { return; }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or QWeatherException or InvalidOperationException or TaskCanceledException)
        {
            results.Children.Clear();
            var line = StatusLine();
            Status(line, EngineText.Error(e.Message), "Err");
            results.Children.Add(line);
            return;
        }
        if (cts.IsCancellationRequested) return;
        results.Children.Clear();
        if (found.Count == 0) { results.Children.Add(Hint(Tr.T("loc.notFound"))); return; }
        foreach (var x in found)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            Put(grid, new TextBlock { Text = x.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }, 0, new(0, 0, 8, 0));
            // the kind first (university, station, district …), so places of the same name are easy to tell apart
            var small = Small(string.Join(" · ", new[] { x.Kind == null ? null : Tr.Maybe("place.kind." + x.Kind) ?? x.Kind, x.Desc.Length > 0 ? x.Desc : null,
                $"{x.Lat.ToString("F4", CultureInfo.InvariantCulture)}, {x.Lon.ToString("F4", CultureInfo.InvariantCulture)}" }.OfType<string>()));
            small.VerticalAlignment = VerticalAlignment.Center;
            Put(grid, small, 1, new(0));
            var row = new Button { Style = (Style)Owner.FindResource("RowButton"), Content = grid };
            var place = x;
            row.Click += async (_, _) => await Ctx.Safe(async () =>
            {
                var payload = new Dictionary<string, object?>
                {
                    ["name"] = place.Name, ["lat"] = place.Lat, ["lon"] = place.Lon, ["desc"] = place.Desc, ["kind"] = "search"
                };
                if (place.Names is { Count: > 0 }) payload["names"] = place.Names;
                if (place.OsmId is { Length: > 0 }) payload["osmId"] = place.OsmId;
                if (place.GeoId is > 0) payload["geoId"] = place.GeoId.Value;
                await AddLocation(payload);
                results.Children.Clear();
                var line = StatusLine();
                Status(line, Tr.T("loc.added", ("name", place.Name)), "Ok");
                results.Children.Add(line);
                search.Text = "";
            });
            results.Children.Add(row);
        }
    }

    private void BackfillMissingNames(JsonElement[] rows)
    {
        var lang = Tr.Current.Code;
        foreach (var row in rows)
        {
            if (!PlaceNames.NeedsLookup(row, lang) || row.Text("id") is not { Length: > 0 } id || !resolving.Add(id + ":" + lang)) continue;
            var lat = row.Num("lat"); var lon = row.Num("lon");
            var name = row.Text("name") ?? ""; var osmId = row.Text("osmId");
            var geoId = row.Num("geoId") is { } gid && gid is > 0 and <= int.MaxValue ? (int)gid : (int?)null;
            if (lat is not { } la || lon is not { } lo) continue;
            _ = BackfillOneAsync(id, la, lo, name, osmId, geoId, lang);
        }
    }

    private async Task BackfillOneAsync(string id, double lat, double lon, string name, string? osmId, int? geoId, string lang)
    {
        // the widget may be looking the same place up right now
        using var claim = PlaceNameClaims.TryClaim(Ctx.Config.Profile, id, lang);
        if (claim == null) return;
        try
        {
            var resolved = await Ctx.Weather.ResolvePlaceNamesAsync(lat, lon, name, osmId, geoId, lang, Ctx.Token);
            if (resolved is not { Count: > 0 } || Ctx.Token.IsCancellationRequested) return;
            await Ctx.Save(new
            {
                locations = Cfg.Get("locations").Rows().Select(l =>
                {
                    if (l.Text("id") != id || l.Flag("customName")) return l;
                    var merged = new Dictionary<string, string>(PlaceNames.ReadNames(l.Get("names")) ?? new Dictionary<string, string>());
                    foreach (var (k, v) in resolved) merged[k] = v;
                    return l.With(("names", merged));
                }).ToArray()
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or JsonException or IOException or UnauthorizedAccessException) { }
    }

    private (double Lat, double Lon)? Preview()
    {
        var text = cPair.Text.Trim();
        if (text.Length == 0) { Status(cPreview, "", "Fg"); return null; }
        var (loc, error) = CoordinateParser.Pair(text);
        if (loc is not { } c) { Status(cPreview, EngineText.Error(error), "Err"); return null; }
        var real = MapOffset.ToReal(c.Lat, c.Lon);
        Status(cPreview, $"→ {real.Lat.ToString("F6", CultureInfo.InvariantCulture)}, {real.Lon.ToString("F6", CultureInfo.InvariantCulture)}", "Ok");
        return (real.Lat, real.Lon);
    }

    private async Task AddCoord()
    {
        if (Preview() is not { } r)
        {
            if (cPreview.Visibility != Visibility.Visible) Status(cPreview, Tr.T("loc.coord.empty"), "Err");
            return;
        }
        var name = cName.Text.Trim();
        if (name.Length == 0)
            name = Tr.T("loc.coord.defaultName", ("lat", r.Lat.ToString("F3", CultureInfo.InvariantCulture)), ("lon", r.Lon.ToString("F3", CultureInfo.InvariantCulture)));
        await AddLocation(new { name, lat = r.Lat, lon = r.Lon, desc = "", kind = "coord" });
        cName.Text = cPair.Text = "";
        Status(cPreview, Tr.T("loc.added", ("name", name)), "Ok");
    }
}
