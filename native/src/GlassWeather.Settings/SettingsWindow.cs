using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GlassWeather.Core;
using GlassWeather.Core.Geo;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Storage;
using Microsoft.Win32;

namespace GlassWeather.Settings;

internal sealed class SettingsWindow : Window
{
    private readonly ConfigStore config;
    private readonly WeatherClient weather = new();
    private readonly CancellationTokenSource stop = new();
    private readonly StackPanel content = new() { MaxWidth = 640, Margin = new(20, 18, 20, 40) };
    private readonly StackPanel locations = new();
    private readonly StackPanel results = new();
    private readonly StackPanel platforms = new();
    private readonly StackPanel report = new();
    private readonly TextBlock status = Text("", 12);
    private readonly TextBlock keyStatus = Text("", 12);
    private readonly TextBlock banner = Text("", 12.5);
    private readonly TextBox search = Input("城市、区县、街道、小区或地点");
    private readonly TextBox coordinateName = Input("家");
    private readonly TextBox coordinatePair = Input("23.1291, 113.2644");
    private readonly TextBox latitude = Input("23.1291 / 23°7′45″N");
    private readonly TextBox longitude = Input("113.2644 / 113°15′52″E");
    private readonly ComboBox region = Choices("中国大陆", "其他地区");
    private readonly TextBlock coordinatePreview = Text("", 12.5);
    private readonly TextBox host = Input("例如 abc1234xyz.re.qweatherapi.com");
    private readonly PasswordBox key = new() { Margin = new(0, 4, 0, 0) };
    private readonly ComboBox sourceLocation = new() { MinWidth = 160, DisplayMemberPath = "Name" };
    private readonly ComboBox horizon = Choices("现在", "48 小时内", "第 3–7 天");
    private readonly ComboBox refresh = Choices("10 分钟", "15 分钟", "30 分钟");
    private readonly ComboBox layer = Choices("在桌面上（推荐）", "普通窗口", "始终置顶");
    private readonly CheckBox fade = Check("开启鼠标穿透时，鼠标移到卡片上卡片淡出");
    private readonly CheckBox positionLock = Check("锁定位置（防止误拖动）");
    private readonly CheckBox pass = Check("鼠标穿透（只在「始终置顶」时有效）");
    private readonly List<(string Key, Slider Slider, TextBlock Value, double Default)> glass = [];
    private readonly FileSystemWatcher? cacheWatcher;
    private readonly Brush outline;
    private readonly Brush card;
    private bool loading;
    private JsonElement cache;

    public SettingsWindow(ConfigStore config)
    {
        this.config = config;
        Title = "Glass Weather 设置";
        Width = 680;
        Height = 800;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI");
        FontSize = 13.5;
        var dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;
        outline = new SolidColorBrush(dark ? Color.FromArgb(22, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0));
        card = new SolidColorBrush(dark ? Color.FromArgb(160, 40, 40, 46) : Color.FromArgb(180, 255, 255, 255));
        Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        content.Children.Add(banner);
        content.Children.Add(Text("设置", 24, FontWeights.SemiBold, new(2, 4, 0, 16)));
        BuildLocations();
        BuildProviders();
        BuildSources();
        BuildAppearance();
        BuildOther();
        Render();
        if (Directory.Exists(config.Profile))
        {
            cacheWatcher = new FileSystemWatcher(config.Profile, "weather-cache.json");
            cacheWatcher.Changed += CacheChanged;
            cacheWatcher.Created += CacheChanged;
            cacheWatcher.Renamed += CacheChanged;
            cacheWatcher.EnableRaisingEvents = true;
        }
        Loaded += async (_, _) => await LoadCache();
        Closed += (_, _) => { cacheWatcher?.Dispose(); stop.Cancel(); stop.Dispose(); };
    }

    private StackPanel Section(string title)
    {
        var section = new StackPanel();
        section.Children.Add(Text(title, 14.5, FontWeights.SemiBold, new(0, 0, 0, 6)));
        content.Children.Add(new Border { Child = section, Background = card, BorderBrush = outline, BorderThickness = new(1),
            CornerRadius = new(12), Padding = new(16, 14, 16, 14), Margin = new(0, 0, 0, 12) });
        return section;
    }

    private void BuildLocations()
    {
        var section = Section("我的地点");
        section.Children.Add(Hint("点击卡片右上角的小圆点或者滚轮切换地点。★ 是常用地点，其他地点每小时刷新一次。"));
        section.Children.Add(locations);
        var tabs = new TabControl { Margin = new(0, 10, 0, 0) };
        var searchPane = new StackPanel { Margin = new(8) };
        searchPane.Children.Add(Dock(search, Button("搜索", Search)));
        searchPane.Children.Add(results);
        search.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await Safely(Search); };
        tabs.Items.Add(new TabItem { Header = "搜索地名", Content = searchPane });

        var coordPane = new StackPanel { Margin = new(8) };
        Field(coordPane, "名称", coordinateName);
        Field(coordPane, "坐标（可以整段粘贴）", coordinatePair);
        var pair = new UniformPair();
        Field(pair.Left, "或分别填写纬度", latitude);
        Field(pair.Right, "经度", longitude);
        coordPane.Children.Add(pair.Row);
        coordPane.Children.Add(coordinatePreview);
        coordPane.Children.Add(Row(Text("区域", 12), region, Button("添加", AddCoordinates)));
        coordPane.Children.Add(Hint("支持十进制、度分、度分秒，可以使用 N/S/E/W 或北纬/南纬/东经/西经，以及全角符号。"));
        foreach (var input in new[] { coordinatePair, latitude, longitude })
            input.TextChanged += (_, _) => PreviewCoordinates();
        tabs.Items.Add(new TabItem { Header = "输入坐标", Content = coordPane });
        section.Children.Add(tabs);
    }

    private void BuildProviders()
    {
        var section = Section("数据源 API");
        section.Children.Add(Text("和风天气（中国大陆推荐）", 13, FontWeights.SemiBold));
        section.Children.Add(Hint("可选。Host 和 Key 都已配置时启用。"));
        section.Children.Add(keyStatus);
        Field(section, "API Host", host);
        Field(section, "API Key", key);
        section.Children.Add(Row(Button("测试连接", TestKey), Button("保存", SaveKey), Button("清除 Key", ClearKey)));
        section.Children.Add(Text("其他平台（当地推荐）", 13, FontWeights.SemiBold, new(0, 14, 0, 5)));
        section.Children.Add(platforms);
    }

    private void BuildSources()
    {
        var section = Section("数据源");
        section.Children.Add(Row(Text("查看地点", 12), sourceLocation, horizon));
        sourceLocation.SelectionChanged += (_, _) => DrawSources();
        horizon.SelectionChanged += (_, _) => DrawSources();
        section.Children.Add(report);
        var weights = new StackPanel();
        var ids = new[] { "qw", "om_best", "om_cma", "om_ecmwf", "om_gfs", "om_icon", "om_jma", "om_ukmo", "om_mf", "om_gem",
            "om_knmi", "om_dmi", "om_metno", "om_ch", "om_it", "hko", "nws", "dwd", "metar" };
        var fieldValues = new Dictionary<string, TextBox>();
        foreach (var id in ids)
        {
            var name = id.StartsWith("om_", StringComparison.Ordinal) ? OpenMeteo.Model(id).Label :
                (id == "qw" ? "和风天气" : weather.PublicProviderInfo().First(p => p.Id == id).Label);
            var input = new TextBox { MinWidth = 70, Text = (config.Data.Get("weights").Num(id) ?? 1).ToString(CultureInfo.InvariantCulture) };
            weights.Children.Add(Dock(Text(name, 12.5), input));
            fieldValues.Add(id, input);
        }
        weights.Children.Add(Button("保存权重", async () =>
        {
            var patch = new Dictionary<string, double>();
            foreach (var (id, input) in fieldValues)
            {
                if (!double.TryParse(input.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    !double.IsFinite(number) || number < 0)
                    throw new InvalidOperationException("权重倍率应为大于或等于 0 的数字。");
                if (number != (config.Data.Get("weights").Num(id) ?? 1)) patch[id] = number;
            }
            if (patch.Count > 0) await Save(new { weights = patch });
        }));
        section.Children.Add(new Expander { Header = "高级：手动调整权重倍率", Content = weights, Margin = new(0, 10, 0, 6) });
        section.Children.Add(Row(Text("常用地址刷新间隔", 12), refresh));
        refresh.SelectionChanged += async (_, _) =>
        {
            if (!loading && refresh.SelectedIndex >= 0)
                await Safely(() => Save(new { refreshMinutes = new[] { 10, 15, 30 }[refresh.SelectedIndex] }));
        };
    }

    private void BuildAppearance()
    {
        var section = Section("玻璃效果");
        var controls = new (string Key, string Name, double Max, double Step, double Default)[]
        {
            ("blur", "模糊强度", 14, .5, 4), ("refraction", "边缘折射", 2, .05, 1),
            ("dispersion", "色散", .4, .01, .14), ("tint", "白色着色", .3, .01, .07), ("dark", "亮背景压暗", .8, .01, .35)
        };
        foreach (var (id, label, max, step, initial) in controls)
        {
            var slider = new Slider { Minimum = 0, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true };
            var value = Text("", 12.5);
            value.Width = 50;
            var name = Text(label, 12.5);
            name.Width = 150;
            var row = new DockPanel { Margin = new(0, 2, 0, 2) };
            DockPanel.SetDock(name, System.Windows.Controls.Dock.Left); DockPanel.SetDock(value, System.Windows.Controls.Dock.Right);
            row.Children.Add(name); row.Children.Add(value); row.Children.Add(slider);
            section.Children.Add(row);
            glass.Add((id, slider, value, initial));
            slider.ValueChanged += (_, e) => value.Text = e.NewValue.ToString("0.##", CultureInfo.InvariantCulture);
            slider.PreviewMouseLeftButtonUp += async (_, _) => await Safely(SaveGlass);
            slider.KeyUp += async (_, e) =>
            {
                if (e.Key is Key.Left or Key.Right or Key.Home or Key.End or Key.Up or Key.Down) await Safely(SaveGlass);
            };
        }
        section.Children.Add(fade);
        fade.Click += async (_, _) => await Safely(SaveGlass);
        section.Children.Add(Button("恢复默认", () => Save(new { glass = new { blur = 4, refraction = 1, dispersion = .14, tint = .07, dark = .35, fadeLocked = true } })));
    }

    private void BuildOther()
    {
        var section = Section("其他");
        section.Children.Add(Row(Text("显示层级", 12), layer));
        section.Children.Add(positionLock);
        section.Children.Add(pass);
        layer.SelectionChanged += async (_, _) =>
        {
            if (!loading && layer.SelectedIndex >= 0)
                await Safely(() => Save(new { layer = new[] { "desktop", "normal", "top" }[layer.SelectedIndex] }));
        };
        positionLock.Click += async (_, _) => await Safely(() => Save(new { positionLocked = positionLock.IsChecked == true }));
        pass.Click += async (_, _) => await Safely(() => Save(new { clickThrough = pass.IsChecked == true }));
        section.Children.Add(Row(Button("导出配置…", Export), Button("导入配置…", Import)));
        section.Children.Add(Row(Button("打开数据文件夹", () =>
        {
            Directory.CreateDirectory(config.Profile);
            Process.Start(new ProcessStartInfo(config.Profile) { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        }), Button("复制诊断信息", () => { Clipboard.SetText(NativeLog.Diagnostics(config)); status.Text = "已复制诊断信息"; return Task.CompletedTask; })));
        section.Children.Add(status);
    }

    private void Render()
    {
        loading = true;
        try
        {
            var data = config.Data;
            banner.Text = config.Recovered switch
            {
                "backup" => "配置已从备份恢复。",
                "defaults" => "配置文件损坏且没有可用的备份，当前使用默认设置。",
                "unreadable" => "配置暂时无法读取。改动会在文件恢复可读后保存。",
                _ => ""
            };
            banner.Visibility = banner.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            DrawLocations();
            if (!host.IsKeyboardFocusWithin) host.Text = data.Get("qweather").Text("host") ?? "";
            keyStatus.Text = data.Get("qweather").Flag("keyEnc") ? "已保存 API Key" : "未保存 API Key";
            DrawPlatforms();
            foreach (var entry in glass)
                entry.Slider.Value = data.Get("glass").Num(entry.Key) ?? entry.Default;
            fade.IsChecked = data.Get("glass").Boolean("fadeLocked") != false;
            positionLock.IsChecked = data.Flag("positionLocked");
            pass.IsChecked = data.Flag("clickThrough");
            layer.SelectedIndex = data.Text("layer") switch { "normal" => 1, "top" => 2, _ => 0 };
            pass.IsEnabled = layer.SelectedIndex == 2;
            refresh.SelectedIndex = data.Num("refreshMinutes") switch { 10 => 0, 30 => 2, _ => 1 };
        }
        finally { loading = false; }
    }

    private void DrawLocations()
    {
        var rows = config.Data.Get("locations").Rows().ToList();
        var preferred = config.Data.Text("homeId");
        if (rows.All(l => l.Text("id") != preferred)) preferred = rows.FirstOrDefault().Text("id");
        var selected = (sourceLocation.SelectedItem as WeatherLocation)?.Id;
        sourceLocation.ItemsSource = config.WeatherPreferences().Locations;
        sourceLocation.SelectedItem = config.WeatherPreferences().Locations.FirstOrDefault(l => l.Id == selected) ??
            config.WeatherPreferences().Locations.FirstOrDefault();
        locations.Children.Clear();
        if (rows.Count == 0) locations.Children.Add(Hint("还没有添加地点。第一个添加的地点会成为常用地点。"));
        for (var i = 0; i < rows.Count; i++)
        {
            var index = i;
            var city = rows[i];
            var id = city.Text("id");
            var edit = new TextBox { Text = city.Text("name") ?? "", MaxLength = 24, MinWidth = 160, ToolTip = "编辑名称后按 Enter 保存" };
            async Task Rename()
            {
                var name = edit.Text.Trim();
                if (name.Length == 0) return;
                var list = config.Data.Get("locations").Rows().Select(l => l.Text("id") == id ? l.With(("name", name)) : l).ToArray();
                await Save(new { locations = list });
            }
            edit.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await Safely(Rename); };
            var title = new StackPanel();
            title.Children.Add(edit);
            var la = city.Num("lat");
            var lo = city.Num("lon");
            if (la is { } lat && lo is { } lon)
                title.Children.Add(Hint($"{CoordinateParser.ToDms(lat, CoordinateAxis.Latitude)} {CoordinateParser.ToDms(lon, CoordinateAxis.Longitude)} · {(city.Text("region") == "CN" ? "大陆" : "其他")}"));
            var up = Button("↑", () => Move(index, -1)); up.IsEnabled = index > 0;
            var down = Button("↓", () => Move(index, 1)); down.IsEnabled = index + 1 < rows.Count;
            var controls = Row(Button(id == preferred ? "★" : "☆", () => Save(new { homeId = id })), Button("改名", Rename), up, down,
                Button("删除", async () =>
                {
                    var remaining = config.Data.Get("locations").Rows().Where(l => l.Text("id") != id).ToArray();
                    await Save(new { locations = remaining, homeId = id == preferred ? remaining.FirstOrDefault().Text("id") : preferred });
                }));
            locations.Children.Add(new Border { Child = Dock(title, controls), BorderBrush = outline, BorderThickness = new(1),
                CornerRadius = new(8), Padding = new(8, 5, 8, 1), Margin = new(0, 0, 0, 6) });
        }
    }

    private Task Move(int i, int step)
    {
        var rows = config.Data.Get("locations").Rows().ToArray();
        if (i < 0 || i >= rows.Length || i + step < 0 || i + step >= rows.Length) return Task.CompletedTask;
        (rows[i], rows[i + step]) = (rows[i + step], rows[i]);
        return Save(new { locations = rows });
    }

    private async Task Search()
    {
        var text = search.Text.Trim();
        if (text.Length == 0) return;
        results.Children.Clear();
        results.Children.Add(Hint("搜索中…"));
        var entries = await weather.SearchAsync(text, config.QWeatherCredentials(), stop.Token);
        results.Children.Clear();
        if (entries.Count == 0) results.Children.Add(Hint("没有找到。换个说法、加上区名，或者切到「输入坐标」。"));
        foreach (var place in entries)
            results.Children.Add(Button($"{place.Name} · {place.Desc} · {place.Lat:F4}, {place.Lon:F4}", async () =>
            {
                await Add(place.Name, new(place.Lat, place.Lon), place.Region, place.Desc, "search");
                results.Children.Clear();
                results.Children.Add(Hint("已添加：" + place.Name));
                search.Clear();
            }));
    }

    private Coordinates? PreviewCoordinates()
    {
        var (location, error) = ReadCoordinates();
        if (location == null)
        {
            coordinatePreview.Text = error ?? "";
            return null;
        }
        var (lat, lon) = location.Value;
        coordinatePreview.Text = $"→ {lat:F6}, {lon:F6}（{CoordinateParser.ToDms(lat, CoordinateAxis.Latitude)} {CoordinateParser.ToDms(lon, CoordinateAxis.Longitude)}）";
        var mainland = lat is > 18 and < 54 && lon is > 73 and < 135 &&
            !(lat < 22.6 && lon is > 113.5 and < 114.5) && !(lon is > 119.3 and < 122.5 && lat is > 21.8 and < 25.5);
        region.SelectedIndex = mainland ? 0 : 1;
        return location;
    }

    private (Coordinates? Location, string? Error) ReadCoordinates()
    {
        if (!string.IsNullOrWhiteSpace(coordinatePair.Text)) return CoordinateParser.Pair(coordinatePair.Text);
        if (string.IsNullOrWhiteSpace(latitude.Text) && string.IsNullOrWhiteSpace(longitude.Text)) return (null, null);
        var lat = CoordinateParser.Angle(latitude.Text, CoordinateAxis.Latitude);
        var lon = CoordinateParser.Angle(longitude.Text, CoordinateAxis.Longitude);
        if (lat.Error != null) return (null, "纬度" + lat.Error);
        if (lon.Error != null) return (null, "经度" + lon.Error);
        return (new(lat.Value!.Value, lon.Value!.Value), null);
    }

    private async Task AddCoordinates()
    {
        var (loc, error) = ReadCoordinates();
        if (loc is not { } xy) { coordinatePreview.Text = error ?? "请先输入坐标"; return; }
        var name = coordinateName.Text.Trim();
        if (name.Length == 0) name = $"坐标 {xy.Lat:F3}, {xy.Lon:F3}";
        await Add(name, xy, region.SelectedIndex == 0 ? "CN" : "OTHER", "", "coord");
        coordinatePair.Clear(); coordinateName.Clear(); latitude.Clear(); longitude.Clear();
        coordinatePreview.Text = "已添加：" + name;
    }

    private Task Add(string name, Coordinates xy, string region, string desc, string kind)
    {
        var rows = config.Data.Get("locations").Rows().ToList();
        var id = "l" + Guid.NewGuid().ToString("N");
        rows.Add(WeatherJson.ToJson(new { id, name, lat = xy.Lat, lon = xy.Lon, region, desc, kind }));
        return rows.Count == 1 ? Save(new { locations = rows, homeId = id }) : Save(new { locations = rows });
    }

    private async Task TestKey()
    {
        var k = key.Password.Trim();
        if (k.Length == 0) k = config.GetQWeatherKey();
        var endpoint = QWeather.NormalizeHost(host.Text);
        if (endpoint.Length == 0 || k.Length == 0) { keyStatus.Text = "请填写 Host 和 Key"; return; }
        keyStatus.Text = "正在测试连接…";
        try { keyStatus.Text = await weather.TestQWeatherAsync(new(endpoint, k), stop.Token); }
        catch (Exception e) when (e is QWeatherException or HttpRequestException or TimeoutException) { keyStatus.Text = e.Message; }
    }

    private async Task SaveKey()
    {
        var value = key.Password.Trim();
        await config.SetQWeatherAsync(QWeather.NormalizeHost(host.Text), value.Length == 0 ? null : value, stop.Token);
        key.Clear();
        Render();
    }

    private async Task ClearKey()
    {
        await config.SetQWeatherKeyAsync(null, stop.Token);
        key.Clear();
        Render();
    }

    private void DrawPlatforms()
    {
        platforms.Children.Clear();
        foreach (var provider in weather.PublicProviderInfo(config.Data.Get("providers")))
        {
            var control = Check(provider.Label + " · " + provider.Recommend);
            control.IsChecked = provider.Enabled;
            control.ToolTip = "仅覆盖" + provider.CoverageText;
            control.Click += async (_, _) => await Safely(() => Save(new
            {
                providers = new Dictionary<string, object> { [provider.Id] = new { enabled = control.IsChecked == true } }
            }));
            platforms.Children.Add(control);
        }
    }

    private void CacheChanged(object sender, FileSystemEventArgs e) => Dispatcher.BeginInvoke(new Action(async () => await LoadCache()));

    private async Task LoadCache()
    {
        if (stop.IsCancellationRequested) return;
        try
        {
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(config.Profile, "weather-cache.json"), stop.Token));
            cache = doc.RootElement.Clone();
            DrawSources();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException) { }
    }

    private void DrawSources()
    {
        report.Children.Clear();
        if (sourceLocation.SelectedItem is not WeatherLocation loc) return;
        var result = cache.Get(loc.Id);
        if (!result.HasValue()) { report.Children.Add(Hint("暂无数据")); return; }
        var period = horizon.SelectedIndex switch { 1 => "h48", 2 => "d37", _ => null };
        double Share(JsonElement source) => (period == null ? source.Num("share") : source.Get("shares").Num(period)) ?? 0;
        foreach (var source in result.Get("sources").Rows().OrderByDescending(Share))
        {
            var state = source.Text("status") switch
            {
                "ok" => "正常", "stale" => "沿用旧数据", "failed" => "未采集到", "na" => "不适用", "rejected" => "已剔除", _ => ""
            };
            var temp = period == null && source.Num("temp") is { } t ? $"{t:F1}°" : "";
            var line = Text($"{source.Text("label")}    {temp}    {Share(source):P0}    {state}", 12.5, margin: new(0, 4, 0, 4));
            line.ToolTip = source.Text("error");
            report.Children.Add(line);
        }
        if (result.Flag("testWeights")) report.Children.Add(Hint("测试权重"));
    }

    private Task SaveGlass()
    {
        if (loading) return Task.CompletedTask;
        var patch = glass.ToDictionary(g => g.Key, g => (object)g.Slider.Value);
        patch["fadeLocked"] = fade.IsChecked == true;
        return Save(new { glass = patch }, refreshUi: false);
    }

    private async Task Export()
    {
        var dialog = new SaveFileDialog { FileName = "GlassWeather-config.json", Filter = "JSON 配置|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        await File.WriteAllTextAsync(dialog.FileName, JsonSerializer.Serialize(config.ExportData(), new JsonSerializerOptions { WriteIndented = true }), stop.Token);
        status.Text = "已导出配置";
    }

    private async Task Import()
    {
        var dialog = new OpenFileDialog { Filter = "JSON 配置|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(dialog.FileName, stop.Token));
        var result = await config.ImportAsync(doc.RootElement, stop.Token);
        status.Text = result.Ok ? "已导入，正在刷新天气…" : result.Error;
        if (result.Ok) Render();
    }

    private async Task Save<T>(T patch, bool refreshUi = true)
    {
        await config.SetAsync(WeatherJson.ToJson(patch), stop.Token);
        if (refreshUi) Render();
    }

    private async Task Safely(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            status.Text = e.Message;
        }
    }

    private Button Button(string name, Func<Task> action)
    {
        var button = new Button { Content = name, Padding = new(9, 4, 9, 4), Margin = new(0, 2, 4, 2) };
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await Safely(action); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private static CheckBox Check(string text) => new() { Content = text, Margin = new(0, 4, 0, 4) };
    private static TextBox Input(string tooltip) => new() { ToolTip = tooltip, Padding = new(7, 4, 7, 4), Margin = new(0, 3, 0, 4) };
    private static ComboBox Choices(params string[] options) => new() { ItemsSource = options, SelectedIndex = 0, MinWidth = 95 };
    private static TextBlock Text(string value, double size, FontWeight? weight = null, Thickness? margin = null) =>
        new() { Text = value, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Margin = margin ?? new Thickness(0), TextWrapping = TextWrapping.Wrap };
    private static TextBlock Hint(string value) => Text(value, 12, margin: new(0, 4, 0, 8));
    private static void Field(Panel panel, string title, FrameworkElement control)
    {
        panel.Children.Add(Text(title, 12, margin: new(0, 4, 0, 0)));
        panel.Children.Add(control);
    }
    private static DockPanel Dock(UIElement fill, UIElement right)
    {
        var dock = new DockPanel();
        DockPanel.SetDock(right, System.Windows.Controls.Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(fill);
        return dock;
    }
    private static WrapPanel Row(params FrameworkElement[] items)
    {
        var row = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 5, 0, 3) };
        foreach (var item in items)
        {
            item.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(item);
        }
        return row;
    }
    private sealed class UniformPair
    {
        public Grid Row { get; } = new();
        public StackPanel Left { get; } = new() { Margin = new(0, 0, 4, 0) };
        public StackPanel Right { get; } = new() { Margin = new(4, 0, 0, 0) };
        public UniformPair()
        {
            Row.ColumnDefinitions.Add(new());
            Row.ColumnDefinitions.Add(new());
            Grid.SetColumn(Right, 1);
            Row.Children.Add(Left);
            Row.Children.Add(Right);
        }
    }
}
