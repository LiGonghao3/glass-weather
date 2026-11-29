using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GlassWeather.Core;
using GlassWeather.Core.Geo;
using GlassWeather.Core.Providers;
using GlassWeather.Core.Storage;
using Microsoft.Win32;

namespace GlassWeather.Settings;

// WPF port of the original Electron settings page: src/settings/settings.html (structure and wording),
// settings.css (look, via SettingsTheme.xaml) and settings.js (behaviour). Keep the three in step with it:
// texts are copied verbatim, sections and controls are in the same order.
internal sealed class SettingsWindow : Window
{
    private const string AppId = "io.github.glassweather.widget";
    private const string RunKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";

    // settings.js SOURCE_LABELS and GLASS
    private static readonly (string Id, string Label)[] SourceLabels =
    [
        ("qw", "和风天气"), ("hko", "香港天文台"), ("nws", "美国国家气象局 NWS"), ("dwd", "德国气象局 DWD（Bright Sky）"), ("metar", "机场实况（METAR）"),
        ("om_best", "Open-Meteo 最优匹配（重复意见，默认不计票）"), ("om_ecmwf", "ECMWF IFS"), ("om_gfs", "NOAA GFS / HRRR"), ("om_icon", "DWD ICON"),
        ("om_jma", "日本气象厅 JMA"), ("om_ukmo", "英国气象局 UKMO"), ("om_mf", "法国气象局 ARPEGE/AROME"), ("om_gem", "加拿大环境部 GEM"),
        ("om_cma", "中国气象局 GRAPES（仅大陆）"), ("om_knmi", "荷兰 KNMI HARMONIE（欧洲）"), ("om_dmi", "丹麦 DMI HARMONIE（欧洲）"),
        ("om_metno", "挪威 MET Nordic（北欧）"), ("om_ch", "瑞士 ICON-CH（阿尔卑斯）"), ("om_it", "意大利 ICON-2I（意大利）"),
    ];
    private static readonly (string Id, string Label, double Min, double Max, double Step, double Default)[] GlassControls =
    [
        ("blur", "模糊强度", 0, 14, 0.5, 4), ("refraction", "边缘折射", 0, 2, 0.05, 1), ("dispersion", "色散", 0, 0.4, 0.01, 0.14),
        ("tint", "白色着色", 0, 0.3, 0.01, 0.07), ("dark", "亮背景压暗", 0, 0.8, 0.01, 0.35),
    ];
    private static readonly (string Id, string Label)[] Horizons = [("now", "现在"), ("h48", "48 小时内"), ("d37", "3–7 天")];

    private readonly ConfigStore config;
    private readonly bool offscreen;
    private readonly WeatherClient weather = new();
    private readonly CancellationTokenSource stop = new();
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly StackPanel main = new() { MaxWidth = 640, Margin = new(20, 18, 20, 40) };
    private JsonElement cache;
    private string? renaming;
    private string srcHorizon = "now";
    private string? srcLocId;
    private bool rendering;

    // controls that are re-rendered
    private readonly Border banner = new() { Padding = new(12, 10, 12, 10), Margin = new(0, 0, 0, 12), CornerRadius = new(10), BorderThickness = new(1) };
    private readonly TextBlock bannerText = Wrap("", 12.5);
    private readonly StackPanel locList = new();
    private readonly StackPanel searchPane = new(), coordPane = new() { Visibility = Visibility.Collapsed };
    private readonly TextBox locSearch = Input("城市、区县、街道、小区或地点，如：北京、五山街道、广州塔");
    private readonly StackPanel locResults = new() { Margin = new(0, 6, 0, 0) };
    private readonly TextBox cName = Input("家"), cPair = Input("23.1291, 113.2644　或　23°7′45″N 113°15′52″E　或　北纬23度7分45秒 东经113度15分52秒");
    private readonly TextBox cLat = Input("23.1291 / 23°7′45″N"), cLon = Input("113.2644 / 113°15′52″E");
    private readonly TextBlock cPreview = StatusLine();
    private readonly Border qwState = new() { CornerRadius = new(8), Padding = new(10, 6, 10, 6), Margin = new(0, 4, 0, 2) };
    private readonly TextBlock qwStateText = Wrap("", 12.5);
    private readonly TextBox qwHost = Input("例如 abc1234xyz.re.qweatherapi.com");
    private readonly PasswordBox qwKey = new();
    private readonly TextBlock qwStatus = StatusLine();
    private readonly StackPanel provList = new() { Margin = new(0, 6, 0, 2) };
    private readonly ComboBox srcLoc = new() { MinWidth = 120 };
    private readonly StackPanel srcTabs = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel sources = new() { Margin = new(0, 8, 0, 0) };
    private readonly StackPanel weights = new() { Margin = new(0, 6, 0, 10) };
    private readonly TextBlock biasStatus = StatusLine();
    private readonly ComboBox refresh = Select(("10", "10 分钟"), ("15", "15 分钟"), ("30", "30 分钟"));
    private readonly StackPanel glassCtl = new() { Margin = new(0, 6, 0, 10) };
    private readonly CheckBox fadeLocked = Check("开启鼠标穿透时，鼠标移到卡片上卡片淡出");
    private readonly ComboBox layer = Select(("desktop", "在桌面上（推荐）：在所有窗口下面，显示桌面时可见"), ("top", "始终置顶：在所有窗口上面"));
    private readonly CheckBox positionLocked = Check("锁定位置（防止误拖动；点击、切换地点不受影响）");
    private readonly CheckBox clickThrough = Check("鼠标穿透（只在\"始终置顶\"时有效：鼠标可以点到卡片下面的东西）");
    private readonly CheckBox autostart = Check("开机自动启动");
    private readonly CheckBox scStart = Check("在开始菜单中显示（可以在开始菜单里搜索 Glass Weather 启动）");
    private readonly CheckBox scDesktop = Check("桌面快捷方式");
    private readonly TextBlock scStatus = StatusLine(), cfgStatus = StatusLine();

    public SettingsWindow(ConfigStore config, bool offscreen = false)
    {
        this.config = config;
        this.offscreen = offscreen;
        Title = "Glass Weather 设置";
        Width = 560; Height = 760; MinWidth = 480; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/GlassWeather.Settings;component/SettingsTheme.xaml") });
        var dark = SettingsTheme.Dark;
        SettingsTheme.Apply(Resources, dark);
        SetResourceReference(BackgroundProperty, "Fallback");
        SetResourceReference(ForegroundProperty, "Fg");
        FontFamily = (FontFamily)Resources["TextFont"];
        FontSize = 13.5;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SourceInitialized += (_, _) => SettingsTheme.UseBackdrop(this, dark);

        Build();
        LoadCacheNow();
        RenderAll();
        RenderSliders();
        RenderShortcuts();
        Content = new ScrollViewer { Content = main, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        if (!offscreen && Directory.Exists(config.Profile))
        {
            // weather updates from the widget (onWeather) and toggles changed from the tray or the card (onConfig)
            Watch("weather-cache.json", () => { LoadCacheNow(); RenderSources(); });
            Watch("config.json", async () =>
            {
                await config.ReloadAsync(stop.Token);
                RenderSliders(); RenderBanner();
            });
        }
        Closed += (_, _) => { foreach (var w in watchers) w.Dispose(); stop.Cancel(); };
    }

    // ------------------------------------------------------------------ page structure (settings.html)
    private void Build()
    {
        banner.SetResourceReference(Border.BackgroundProperty, "BannerBg");
        banner.SetResourceReference(Border.BorderBrushProperty, "BannerLine");
        banner.Child = bannerText;
        main.Children.Add(banner);
        main.Children.Add(new TextBlock { Text = "设置", FontFamily = (FontFamily)Resources["DisplayFont"], FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new(2, 4, 2, 16) });

        // ---- 我的地点
        var s = Section("我的地点");
        s.Children.Add(Hint("卡片上点击右上角的小圆点或滚动滚轮切换地点，圆点顺序就是这里的顺序。★ 是常用地点：开机后默认显示它，每 15 分钟刷新一次；其他地点每小时刷新一次，切换过去时如果数据超过 15 分钟会立即刷新。所有地点都按坐标查询，精度相同。"));
        s.Children.Add(locList);
        s.Children.Add(Tabs(new[] { ("search", "搜索地名"), ("coord", "输入坐标") }, "search", tab =>
        {
            searchPane.Visibility = tab == "search" ? Visibility.Visible : Visibility.Collapsed;
            coordPane.Visibility = tab == "coord" ? Visibility.Visible : Visibility.Collapsed;
        }));
        var searchButton = Btn("搜索", DoSearch);
        searchPane.Children.Add(FillRow(locSearch, searchButton));
        searchPane.Children.Add(locResults);
        locSearch.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await Safe(DoSearch); };
        s.Children.Add(searchPane);
        coordPane.Children.Add(Field("名称", cName));
        coordPane.Children.Add(Field("坐标（可以整段粘贴）", cPair));
        coordPane.Children.Add(Grid2(Field("或分别填写纬度", cLat), Field("经度", cLon)));
        coordPane.Children.Add(cPreview);
        coordPane.Children.Add(Row(Btn("添加", AddCoord, "PrimaryButton")));
        coordPane.Children.Add(Hint("支持的格式：十进制（23.1291）、度分（23°7.75′）、度分秒（23°7′45″），可以用 N/S/E/W 或北纬/南纬/东经/西经，也可以用负数表示南纬和西经，全角符号也行。中国大陆的地图（高德、腾讯、微信、谷歌等）显示的坐标都有几百米的规定偏移，这里会自动换算回真实位置；其他地方的坐标按原样使用。"));
        foreach (var box in new[] { cPair, cLat, cLon }) box.TextChanged += (_, _) => Preview();
        s.Children.Add(coordPane);

        // ---- 数据源
        s = Section("数据源");
        s.Children.Add(InlineField("查看地点", srcLoc));
        srcLoc.SelectionChanged += (_, _) => { if (!rendering && srcLoc.SelectedItem is ComboBoxItem { Tag: string id }) { srcLocId = id; RenderSources(); } };
        s.Children.Add(srcTabs);
        s.Children.Add(sources);
        s.Children.Add(Hint(Run("卡片上的每个数字都是多源融合的结果。下表是各数据源所占的权重，从高到低排列，可以切换查看\"现在\"\"48 小时内\"\"3–7 天\"：区域高分辨率模型通常只算 2–3 天，所以远期的权重分配会不一样。未来两栏是这段时间里气温权重的平均值，已经算上本地成绩加权。目前用的是"),
            Bold("测试权重"), Run("：预报各家等权（中国气象局 GRAPES 不参与）；\"现在\"里带测站位置的实测（机场、天文台等）和预报一样各算一票，测站的高差会先换算掉。"),
            Bold("本地订正"), Run("：每个预报源的气温会减去它在最近机场（200 km 内）最近几周的平均偏差，按高差打折，6 天以后不订正；在那里表现好的源，气温权重也会略高一些。刚开始需要学习两天左右，越远的时段越久，最长约一周；超过一周没有新数据时，旧的订正会逐渐减弱。"),
            Bold("降水概率"), Run("：各家的逐小时降水概率普遍偏高，会按最近机场实际报告降水的频率逐家校准（7 天以内）。校准后的意思是\"附近机场在这一小时报告降水的可能性\"，美国和加拿大的微量降水也算。每天的降水概率和晴雨图标不变。")));
        s.Children.Add(Row(Btn("清除学习数据", ClearLearning, "GhostButton")));
        s.Children.Add(biasStatus);
        s.Children.Add(Details("高级：手动调整权重倍率", Hint("倍率会乘在系统权重上；设为 0 表示停用这个数据源。一般不需要调整。"), weights));
        s.Children.Add(InlineField("常用地址刷新间隔", refresh));
        refresh.SelectionChanged += async (_, _) => { if (!rendering && Value(refresh) is { } v) await Safe(() => Save(new { refreshMinutes = int.Parse(v, CultureInfo.InvariantCulture) })); };

        // ---- 数据源 API
        s = Section("数据源 API");
        s.Children.Add(H3("和风天气"));
        s.Children.Add(Hint(Run("可选。不填也能用（只用免费的 Open-Meteo）；填好后多一个预报源，有数据的地点还会多出分钟级降水。"), Bold("两项都要填才会启用"),
            Run("：Key 证明是你，Host 是和风分配给你账号的专属请求地址。")));
        qwState.Child = qwStateText;
        s.Children.Add(qwState);
        qwHost.SpellCheck.IsEnabled = false;
        s.Children.Add(Field("API Host", qwHost, required: true,
            sub: [Run("在 "), Link("控制台 → 设置", "https://console.qweather.com/setting"), Run(" 里，每个账号都不一样")]));
        qwKey.PasswordChanged += (_, _) => KeyHint();
        qwKey.Loaded += (_, _) => KeyHint();
        s.Children.Add(Field("API Key", qwKey, required: true,
            sub: [Run("在 控制台 → 项目管理 → 你的项目 → 凭据 里（认证方式选 API KEY）。加密保存在本机")]));
        s.Children.Add(Row(Btn("测试连接", TestQw), Btn("保存", SaveQw, "PrimaryButton"), Btn("清除 Key", ClearQw, "GhostButton")));
        s.Children.Add(qwStatus);
        s.Children.Add(H3("其他平台（当地推荐）"));
        s.Children.Add(Hint("可选，用来提升当地的精度。只会用在覆盖范围内的地点上，范围外不会发出请求。以下平台都免费、不需要 Key。"));
        s.Children.Add(provList);
        s.Children.Add(Details("规划中的平台", Hint("英国气象局 Met Office DataHub（英国，需免费 Key）"), Hint("法国气象局 Météo-France（法国，需免费账号）"),
            Hint("挪威气象局 MET Norway（北欧，需要在请求中提供联系方式）"), Hint("韩国气象厅 KMA（韩国，需免费 Key）"), Hint("台湾交通部中央气象署（台湾，需免费授权码）")));

        // ---- 玻璃效果
        s = Section("玻璃效果");
        s.Children.Add(glassCtl);
        s.Children.Add(fadeLocked);
        fadeLocked.Click += async (_, _) => await Safe(() => Save(new { glass = new { fadeLocked = fadeLocked.IsChecked == true } }));
        s.Children.Add(AlignLeft(Btn("恢复默认", async () =>
        {
            await Save(new { glass = GlassControls.ToDictionary(g => g.Id, g => g.Default) });
            RenderSliders();
        }, "GhostButton")));

        // ---- 其他
        s = Section("其他");
        s.Children.Add(InlineField("显示层级", layer));
        layer.SelectionChanged += async (_, _) =>
        {
            if (rendering || Value(layer) is not { } v) return;
            clickThrough.IsEnabled = v == "top";
            await Safe(() => Save(new { layer = v }, renderAll: false));
        };
        s.Children.Add(positionLocked);
        positionLocked.Click += async (_, _) => await Safe(() => Save(new { positionLocked = positionLocked.IsChecked == true }));
        s.Children.Add(clickThrough);
        clickThrough.Click += async (_, _) => await Safe(() => Save(new { clickThrough = clickThrough.IsChecked == true }));
        s.Children.Add(autostart);
        autostart.Click += async (_, _) => await Safe(SetAutostart);
        s.Children.Add(scStart);
        scStart.Click += async (_, _) => await Safe(() => SetShortcut("startmenu", scStart.IsChecked == true));
        s.Children.Add(scDesktop);
        scDesktop.Click += async (_, _) => await Safe(() => SetShortcut("desktop", scDesktop.IsChecked == true));
        s.Children.Add(scStatus);
        s.Children.Add(Row(Btn("导出配置…", Export), Btn("导入配置…", Import), Btn("打开数据文件夹", OpenData, "GhostButton"), Btn("复制诊断信息", CopyDiagnostics, "GhostButton")));
        s.Children.Add(cfgStatus);
        s.Children.Add(Hint("配置（地点、权重、外观）保存在 %APPDATA%\\glass-weather，与程序文件分开，更新或移动程序都不会丢；每次保存都会留一份备份。导出的文件不含 API Key（Key 只能在本机账户下解密），换电脑后需要重新填一次。"));
        s.Children.Add(Hint("小组件只在托盘里运行，不占任务栏。快捷键 Ctrl+Alt+W 显示或隐藏小组件；托盘里点了「退出」以后，可以从开始菜单或桌面快捷方式重新打开，已经在运行时再打开会直接把小组件显示出来。锁定后鼠标会穿透卡片，只有右上角的锁按钮和小圆点可以操作；解锁后可以拖动、点击展开。注意：为了实现玻璃折射，小组件不会出现在截图和屏幕共享里。"));
    }

    // ------------------------------------------------------------------ rendering (settings.js render*)
    private JsonElement Cfg => config.Data;
    private string? HomeId()
    {
        var list = Cfg.Get("locations").Rows().ToArray();
        var home = Cfg.Text("homeId");
        return list.Any(l => l.Text("id") == home) ? home : list.FirstOrDefault().Text("id");
    }

    private void RenderAll() { RenderBanner(); RenderLocations(); RenderQw(); RenderProviders(); RenderSources(); }

    private void RenderBanner()
    {
        var msg = config.Recovered switch
        {
            "backup" => "配置文件损坏，已从自动备份恢复。损坏的文件保留在 %APPDATA%\\glass-weather 里。",
            "defaults" => "配置文件损坏且没有可用的备份，当前是默认设置。损坏的文件保留在 %APPDATA%\\glass-weather 里（config.json.corrupt-…），可以用「导入配置」恢复之前导出的文件。",
            _ => "",
        };
        bannerText.Text = msg;
        banner.Visibility = msg.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderLocations()
    {
        locList.Children.Clear();
        var list = Cfg.Get("locations").Rows().ToArray();
        var hid = HomeId();
        if (list.Length == 0)
        {
            locList.Children.Add(Wrap("还没有添加地点。用下面的搜索或坐标添加，第一个添加的地点会成为常用地点。", 12.5, "Fg2", new(2, 4, 2, 4)));
            return;
        }
        for (var i = 0; i < list.Length; i++)
        {
            var l = list[i];
            var id = l.Text("id") ?? "";
            var index = i;
            var grid = new Grid();
            foreach (var w in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto })
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w });

            var star = new Button { Content = id == hid ? "★" : "☆", Style = (Style)Resources["StarButton"], ToolTip = id == hid ? "常用地点" : "设为常用地点", VerticalAlignment = VerticalAlignment.Center };
            if (id == hid) star.SetResourceReference(ForegroundProperty, "StarOn");
            star.Click += async (_, _) => await Safe(() => Save(new { homeId = id }));
            Put(grid, star, 0, new(0, 0, 8, 0));

            var mainCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            if (renaming == id)
            {
                var box = new TextBox { Text = l.Text("name") ?? "", MaxLength = 24, Padding = new(6, 2, 6, 2), MinWidth = 80 };
                box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
                box.KeyDown += async (_, e) =>
                {
                    if (e.Key == Key.Enter) await Safe(() => CommitRename(box.Text));
                    if (e.Key == Key.Escape) { renaming = null; RenderLocations(); }
                };
                mainCol.Children.Add(box);
            }
            else mainCol.Children.Add(new TextBlock { Text = l.Text("name") ?? "", FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            var desc = l.Text("desc") ?? "";
            var lat = l.Num("lat") ?? 0; var lon = l.Num("lon") ?? 0;
            mainCol.Children.Add(Small($"{desc}{(desc.Length > 0 ? " · " : "")}{CoordinateParser.ToDms(lat, CoordinateAxis.Latitude)} {CoordinateParser.ToDms(lon, CoordinateAxis.Longitude)}"));
            Put(grid, mainCol, 1, new(0, 0, 8, 0));

            Put(grid, Chip(l.Text("kind") == "coord" ? "坐标" : "搜索"), 2, new(0, 0, 8, 0));
            var renameButton = Btn(renaming == id ? "确定" : "改名", async () =>
            {
                if (renaming == id) await CommitRename(FindRename()?.Text ?? "");
                else { renaming = id; RenderLocations(); }
            }, "SmallButton");
            Put(grid, renameButton, 3, new(0, 0, 8, 0));
            var up = Arrow(Btn("↑", () => Move(index, -1), "SmallButton"), 0xd13438); up.IsEnabled = i > 0;
            var down = Arrow(Btn("↓", () => Move(index, 1), "SmallButton"), 0x1a73c8); down.IsEnabled = i < list.Length - 1;
            Put(grid, up, 4, new(0, 0, 8, 0));
            Put(grid, down, 5, new(0, 0, 8, 0));
            Put(grid, Btn("删除", () => Delete(id), "SmallButton"), 6, new(0));

            var item = new Border { Child = grid, BorderThickness = new(1), CornerRadius = new(8), Padding = new(10, 7, 10, 7), Margin = new(0, 0, 0, 6) };
            item.SetResourceReference(Border.BorderBrushProperty, "Line");
            locList.Children.Add(item);
        }
    }

    // In the Electron page Chromium drew ↑/↓ from the colour emoji font (↑ red, ↓ blue); keep that look.
    private static Button Arrow(Button b, uint rgb)
    {
        b.FontFamily = new FontFamily("Segoe UI Emoji, Segoe UI Symbol");
        b.Foreground = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        return b;
    }

    private TextBox? FindRename() => locList.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
        .SelectMany(g => g.Children.OfType<StackPanel>()).SelectMany(p => p.Children.OfType<TextBox>()).FirstOrDefault();

    private void RenderQw()
    {
        var q = Cfg.Get("qweather");
        var host = q.Text("host") ?? "";
        var hasKey = q.Flag("keyEnc");
        if (!qwHost.IsKeyboardFocusWithin) qwHost.Text = host;
        qwKey.Tag = hasKey ? "✓ 已保存（留空保持不变，粘贴新的则替换）" : "粘贴 API Key";
        KeyHint();
        var (text, kind) = host.Length > 0 && hasKey ? ("✓ 和风已启用", "Ok")
            : hasKey ? ("⚠ Key 已保存，但还缺 API Host，和风目前没有启用", "Warn")
            : host.Length > 0 ? ("⚠ Host 已保存，但还缺 API Key，和风目前没有启用", "Warn")
            : ("未启用：目前只用免费的 Open-Meteo", "Fg");
        qwStateText.Text = text;
        qwStateText.SetResourceReference(TextBlock.ForegroundProperty, kind);
        qwState.SetResourceReference(Border.BackgroundProperty, "Hover");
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

    private void RenderProviders()
    {
        provList.Children.Clear();
        var locations = Cfg.Get("locations").Rows().ToArray();
        foreach (var p in weather.PublicProviderInfo(Cfg.Get("providers")))
        {
            var here = locations.Where(l => p.Bbox.Any(b => l.Num("lat") is { } la && l.Num("lon") is { } lo && la >= b[0] && la <= b[1] && lo >= b[2] && lo <= b[3]))
                .Select(l => l.Text("name")).ToArray();
            var box = new CheckBox { IsChecked = p.Enabled, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
            var id = p.Id;
            box.Click += async (_, _) => await Safe(() => Save(new { providers = new Dictionary<string, object> { [id] = new { enabled = box.IsChecked == true } } }));
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(box);
            head.Children.Add(new TextBlock { Text = p.Label, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) });
            head.Children.Add(Wrap(p.Recommend, 11.5, "Fg2"));
            ((TextBlock)head.Children[2]).VerticalAlignment = VerticalAlignment.Center;
            var card = new StackPanel();
            card.Children.Add(head);
            card.Children.Add(Meta(Run($"覆盖：{p.CoverageText} · 免 Key · "), Link("官网", p.Homepage)));
            card.Children.Add(Meta(Run(here.Length > 0 ? $"适用于你的地点：{string.Join("、", here)}" : "你目前的地点都不在覆盖范围内")));
            var item = new Border { Child = card, BorderThickness = new(1), CornerRadius = new(8), Padding = new(10, 8, 10, 8), Margin = new(0, 0, 0, 6) };
            item.SetResourceReference(Border.BorderBrushProperty, "Line");
            provList.Children.Add(item);
        }

        TextBlock Meta(params Inline[] inlines)
        {
            var t = Wrap("", 11.5, "Fg2", new(24, 3, 0, 0));
            t.Inlines.Clear();
            t.Inlines.AddRange(inlines);
            return t;
        }
    }

    private void RenderSources()
    {
        rendering = true;
        try
        {
            srcTabs.Children.Clear();
            srcTabs.Children.Add(Tabs(Horizons, srcHorizon, h => { srcHorizon = h; RenderSources(); }));
            var states = WeatherStates();
            if (!states.Any(w => w.Id == srcLocId)) srcLocId = (states.FirstOrDefault(w => w.IsHome) ?? states.FirstOrDefault())?.Id;
            srcLoc.Items.Clear();
            foreach (var w in states)
            {
                var item = new ComboBoxItem { Content = (w.IsHome ? "★ " : "") + w.Name, Tag = w.Id };
                srcLoc.Items.Add(item);
                if (w.Id == srcLocId) srcLoc.SelectedItem = item;
            }
        }
        finally { rendering = false; }

        sources.Children.Clear();
        var r = cache.Get(srcLocId ?? "");
        var src = r.Get("sources").Rows().ToArray();
        if (src.Length == 0) { sources.Children.Add(Hint("暂无数据")); return; }
        double ShareOf(JsonElement s) => (srcHorizon == "now" ? s.Num("share") : s.Get("shares").Num(srcHorizon)) ?? 0;
        var shown = src.Where(s => s.Text("status") != "na").OrderByDescending(ShareOf).ToArray();
        var na = src.Where(s => s.Text("status") == "na").ToArray();
        var now = srcHorizon == "now";
        var head = now ? "当前气温" : srcHorizon == "h48" ? "未来 48 小时（逐小时）" : "第 3–7 天（逐日）";
        sources.Children.Add(SourceRow(Cell("数据源"), Cell(now ? "气温" : ""), Cell(head + "权重"), Cell("状态"), head: true));
        foreach (var s in shown)
        {
            var share = ShareOf(s);
            var status = s.Text("status") ?? "";
            var (txt, cls) = status switch
            {
                "ok" => ("正常", ""), "stale" => ("未采集到，沿用旧数据", "warn"), "failed" => ("未采集到", "bad"),
                "rejected" => ("偏差过大，已剔除", "warn"), "na" => ("此地点不适用", "muted"), _ => ("", ""),
            };
            var detail = status == "stale" ? $"{Js(s.Num("ageMin") ?? 0)} 分钟前" : status is "failed" or "na" ? s.Text("error") ?? "" : "";
            var name = new StackPanel();
            name.Children.Add(new TextBlock { Text = s.Text("label") ?? "", TextTrimming = TextTrimming.CharacterEllipsis });
            if (now && s.Get("obs") is { ValueKind: JsonValueKind.Object } o)
            {
                var dz = o.Num("dz") ?? 0;
                name.Children.Add(Wrap($"实测{(o.Text("station") is { Length: > 0 } st ? " " + st : "")} · {Js(o.Num("distKm") ?? 0)} km" +
                    $"{(dz != 0 ? $" · 高差 {(dz > 0 ? "+" : "")}{Js(dz)} m" : "")} · {Js(o.Num("ageMin") ?? 0)} 分钟前", 11, "Fg2", lineHeight: 1.4));
            }
            if (BiasLine(s.Get("bias")) is { } biasLine) name.Children.Add(Wrap(biasLine, 11, "Fg2", lineHeight: 1.4));
            var temp = now && s.Num("temp") is { } t && status != "failed" ? t.ToString("F1", CultureInfo.InvariantCulture) + "°" : "";
            var statusText = txt + (detail.Length > 0 && status == "stale" ? $"（{detail}）" : "");
            var tempCell = Cell(temp, cls == "bad" ? "Err" : null);
            var stCell = Cell(statusText, cls switch { "bad" => "Err", "warn" => "Warn", _ => "Fg2" }, 11.5);
            if (detail.Length > 0) stCell.ToolTip = detail;
            // one decimal: over 48 hours the shares of 8 sources differ by about one point
            var noShare = now || !s.Flag("ok") ? "—" : s.Num("weight") == 0 && s.Get("obs").ValueKind != JsonValueKind.Object ? "不参与" : "无此时段";
            var row = SourceRow(name, tempCell, ShareBar(share, share > 0 ? (share * 100).ToString("F1", CultureInfo.InvariantCulture) + "%" : noShare), stCell);
            if (cls == "muted") row.Opacity = .7;
            sources.Children.Add(row);
        }
        if (now && r.Get("current") is { ValueKind: JsonValueKind.Object } c && c.Num("temp") is { } ft)
            sources.Children.Add(SourceRow(Cell("融合结果", bold: true), Cell(ft.ToString("F1", CultureInfo.InvariantCulture) + "°", bold: true),
                Cell($"±{(c.Num("spread") ?? 0).ToString("F1", CultureInfo.InvariantCulture)}°", bold: true), Cell($"{Js(c.Num("n") ?? 0)} 个源参与", bold: true), last: na.Length == 0));
        if (na.Length > 0)
            sources.Children.Add(Wrap("此地点不适用：" + string.Join("、", na.Select(s => s.Text("label"))), 11.5, "Fg2", new(0, 8, 0, 0), lineHeight: 1.6));
    }

    // the 数据源 panel's local correction line for one source (fuse.js report `bias`: temperature from bias.js, `bias.pop`
    // from popcal.js). One line: 本地订正 气温 −0.3° · 降水概率 −12 个百分点（VMMC · 13.7 km · 200 个样本）
    private static string? BiasLine(JsonElement b)
    {
        if (b.ValueKind != JsonValueKind.Object) return null;
        var status = b.Text("status");
        if (status == "none") return "本地订正：无（200 km 内没有发布报文的机场）";
        var n = b.Num("n") ?? 0;
        var where = b.NonEmpty("station") is { } st
            ? $"{st} · {Js(b.Num("distKm") ?? 0)} km" + (n > 0 ? $" · {Js(n)} 个样本" : "") : "";
        // value is subtracted from the forecast: +0.8 means it ran 0.8° warm there, so it is lowered by 0.8°
        var temp = status switch
        {
            "active" => $"气温 {Signed(-(b.Num("value") ?? 0))}°", "learning" => "气温学习中", "off" => "气温不订正",
            "height" => "气温不订正（海拔暂时未知）", _ => null,
        };
        var p = b.Get("pop");
        var pop = p.Text("status") switch
        {
            // value: mean lowering over the next 24 h; 0 when those hours are already at 0 % (nothing to lower)
            "active" => Math.Abs(p.Num("value") ?? 0) < 0.05 ? "降水概率已校准" : $"降水概率 {Signed(-(p.Num("value") ?? 0))} 个百分点",
            "learning" => "降水概率学习中",
            "off" => "降水概率不订正", _ => null,
        };
        if (status == "learning" && p.Text("status") is null or "learning")
            return $"本地订正：学习中{(where.Length > 0 ? $"（{where}）" : "")}";
        var parts = string.Join(" · ", new[] { temp, pop }.OfType<string>());
        return parts.Length == 0 ? null : $"本地订正 {parts}{(where.Length > 0 ? $"（{where}）" : "")}";
    }

    private static string Signed(double v)
    {
        var r = Math.Round(v, 1, MidpointRounding.AwayFromZero);
        return r == 0 ? "±0.0" : (r > 0 ? "+" : "−") + Math.Abs(r).ToString("F1", CultureInfo.InvariantCulture);
    }

    // 清除学习数据: the widget forgets its in-memory stores when it sees `biasClearedAt` change (service ClearLearningAsync);
    // the files are removed here too, so it also works while the widget is not running
    private async Task ClearLearning()
    {
        if (!offscreen && MessageBox.Show(this, "清除后，各地点的本地订正要重新学习，需要两天到一周。确定清除吗？", "清除学习数据",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var dir = Path.Combine(config.Profile, "bias");
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        await Save(new { biasClearedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, renderAll: false);
        Status(biasStatus, "已清除学习数据，下次刷新起重新学习", "Ok");
    }

    private void RenderSliders()
    {
        rendering = true;
        try
        {
            weights.Children.Clear();
            foreach (var (id, label) in SourceLabels)
                weights.Children.Add(SliderRow(label, 0, 3, 0.1, Cfg.Get("weights").Num(id) ?? 1, v => Save(new { weights = new Dictionary<string, double> { [id] = v } }, renderAll: false)));
            glassCtl.Children.Clear();
            foreach (var (id, label, min, max, step, def) in GlassControls)
                glassCtl.Children.Add(SliderRow(label, min, max, step, Cfg.Get("glass").Num(id) ?? def, v => Save(new { glass = new Dictionary<string, double> { [id] = v } }, renderAll: false)));
            fadeLocked.IsChecked = Cfg.Get("glass").Boolean("fadeLocked") != false;
            autostart.IsChecked = AutostartEnabled();
            // "normal" was removed (2026-11-21); an old config with it behaves as desktop
            Select(layer, Cfg.Text("layer") == "top" ? "top" : "desktop");
            positionLocked.IsChecked = Cfg.Flag("positionLocked");
            clickThrough.IsChecked = Cfg.Flag("clickThrough");
            clickThrough.IsEnabled = (Cfg.Text("layer") ?? "desktop") == "top";
            Select(refresh, Js(Cfg.Num("refreshMinutes") ?? 15));
        }
        finally { rendering = false; }
    }

    private void RenderShortcuts()
    {
        scStart.IsChecked = File.Exists(ShortcutPath("startmenu"));
        scDesktop.IsChecked = File.Exists(ShortcutPath("desktop"));
    }

    // ------------------------------------------------------------------ actions
    private async Task Save<T>(T patch, bool renderAll = true)
    {
        await config.SetAsync(WeatherJson.ToJson(patch), stop.Token);
        if (renderAll) RenderAll();
    }

    private Task AddLocation(object loc)
    {
        var list = Cfg.Get("locations").Rows().ToList();
        var id = "l" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x") + Guid.NewGuid().ToString("N")[..3];
        var entry = WeatherJson.ToJson(loc).With(("id", id));
        list.Add(entry);
        return list.Count == 1 ? Save(new { locations = list, homeId = id }) : Save(new { locations = list });
    }

    private Task CommitRename(string text)
    {
        var id = renaming;
        renaming = null;
        var name = text.Trim();
        if (name.Length == 0 || id == null) { RenderLocations(); return Task.CompletedTask; }
        return Save(new { locations = Cfg.Get("locations").Rows().Select(l => l.Text("id") == id ? l.With(("name", name)) : l).ToArray() });
    }

    private Task Move(int i, int step)
    {
        var list = Cfg.Get("locations").Rows().ToArray();
        if (i + step < 0 || i + step >= list.Length) return Task.CompletedTask;
        (list[i], list[i + step]) = (list[i + step], list[i]);
        return Save(new { locations = list });
    }

    private Task Delete(string id)
    {
        var list = Cfg.Get("locations").Rows().Where(l => l.Text("id") != id).ToArray();
        return id == HomeId() ? Save(new { locations = list, homeId = list.FirstOrDefault().Text("id") }) : Save(new { locations = list });
    }

    private async Task DoSearch()
    {
        var q = locSearch.Text.Trim();
        if (q.Length == 0) return;
        locResults.Children.Clear();
        locResults.Children.Add(Hint("搜索中…"));
        IReadOnlyList<SearchPlace> found;
        try { found = await weather.SearchAsync(q, config.QWeatherCredentials(), stop.Token); }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or QWeatherException or InvalidOperationException or TaskCanceledException)
        {
            locResults.Children.Clear();
            locResults.Children.Add(Status(new TextBlock(), e.Message, "Err"));
            return;
        }
        locResults.Children.Clear();
        if (found.Count == 0) { locResults.Children.Add(Hint("没有找到。换个说法、加上区名试试，或者切到「输入坐标」。")); return; }
        foreach (var x in found)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Put(grid, new TextBlock { Text = x.Name, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }, 0, new(0, 0, 8, 0));
            // what kind of place it is first (大学 / 小区 / 车站 / 行政区 …), so places of the same name are easy to tell apart
            var small = Small(string.Join(" · ", new[] { x.Kind, x.Desc.Length > 0 ? x.Desc : null,
                $"{x.Lat.ToString("F4", CultureInfo.InvariantCulture)}, {x.Lon.ToString("F4", CultureInfo.InvariantCulture)}" }.OfType<string>()));
            small.VerticalAlignment = VerticalAlignment.Center;
            Put(grid, small, 1, new(0, 0, 8, 0));
            if (!string.IsNullOrEmpty(x.Source)) Put(grid, Chip(x.Source), 2, new(0));
            var row = new Button { Style = (Style)Resources["RowButton"], Content = grid };
            var place = x;
            row.Click += async (_, _) => await Safe(async () =>
            {
                await AddLocation(new { name = place.Name, lat = place.Lat, lon = place.Lon, desc = place.Desc, kind = "search" });
                locResults.Children.Clear();
                locResults.Children.Add(Status(StatusLine(), $"已添加：{place.Name}", "Ok"));
                locSearch.Text = "";
            });
            locResults.Children.Add(row);
        }
    }

    private (double Lat, double Lon)? ReadCoords(out string? error)
    {
        error = null;
        if (cPair.Text.Trim().Length > 0)
        {
            var (loc, err) = CoordinateParser.Pair(cPair.Text.Trim());
            error = err;
            return loc is { } c ? (c.Lat, c.Lon) : null;
        }
        string la = cLat.Text.Trim(), lo = cLon.Text.Trim();
        if (la.Length == 0 && lo.Length == 0) return null;
        var a = CoordinateParser.Angle(la, CoordinateAxis.Latitude);
        var b = CoordinateParser.Angle(lo, CoordinateAxis.Longitude);
        if (a.Error != null) { error = "纬度" + a.Error; return null; }
        if (b.Error != null) { error = "经度" + b.Error; return null; }
        return (a.Value!.Value, b.Value!.Value);
    }

    private (double Lat, double Lon)? Preview()
    {
        var r = ReadCoords(out var error);
        if (r == null) { Status(cPreview, error ?? "", error == null ? "Fg" : "Err"); return null; }
        var (lat, lon) = r.Value;
        var real = MapOffset.ToReal(lat, lon);
        (lat, lon) = (real.Lat, real.Lon);
        Status(cPreview, $"→ {lat.ToString("F6", CultureInfo.InvariantCulture)}, {lon.ToString("F6", CultureInfo.InvariantCulture)}（{CoordinateParser.ToDms(lat, CoordinateAxis.Latitude)} {CoordinateParser.ToDms(lon, CoordinateAxis.Longitude)}）", "Ok");
        return (lat, lon);
    }

    private async Task AddCoord()
    {
        var r = Preview();
        if (r == null) { if (cPreview.Text.Length == 0) Status(cPreview, "请先输入坐标", "Err"); return; }
        var (lat, lon) = r.Value;
        var name = cName.Text.Trim();
        if (name.Length == 0) name = $"坐标 {lat.ToString("F3", CultureInfo.InvariantCulture)}, {lon.ToString("F3", CultureInfo.InvariantCulture)}";
        await AddLocation(new { name, lat, lon, desc = "", kind = "coord" });
        foreach (var box in new[] { cName, cPair, cLat, cLon }) box.Text = "";
        Status(cPreview, $"已添加：{name}", "Ok");
    }

    private static string NormHost(string h) => QWeather.NormalizeHost(h);

    private async Task<(bool Ok, string Text)> TryQw(string host, string key)
    {
        try { return (true, await weather.TestQWeatherAsync(new(host, key), stop.Token)); }
        catch (QWeatherException e) { return (false, $"{(e.Status > 0 ? $"（HTTP {e.Status}）" : "")}：{e.Message}"); }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or TaskCanceledException) { return (false, "：" + e.Message); }
    }

    private async Task TestQw()
    {
        Status(qwStatus, "测试中…", "Fg");
        var host = NormHost(qwHost.Text);
        var key = qwKey.Password.Trim();
        var saved = Cfg.Get("qweather");
        if (host.Length == 0 && (saved.Text("host") ?? "").Length == 0) { Status(qwStatus, "请先填 API Host", "Err"); return; }
        if (key.Length == 0 && !saved.Flag("keyEnc")) { Status(qwStatus, "请先填 API Key", "Err"); return; }
        var (ok, text) = await TryQw(host.Length > 0 ? host : saved.Text("host")!, key.Length > 0 ? key : config.GetQWeatherKey());
        Status(qwStatus, ok ? $"连接成功：{text}" : $"失败{text}", ok ? "Ok" : "Err");
    }

    private async Task SaveQw()
    {
        var host = NormHost(qwHost.Text);
        var key = qwKey.Password.Trim();
        await config.SetQWeatherAsync(host, key.Length > 0 ? key : null, stop.Token);
        qwKey.Password = "";
        RenderAll();
        if (host.Length == 0 || !Cfg.Get("qweather").Flag("keyEnc"))
        {
            Status(qwStatus, $"已保存，但还缺 {(host.Length == 0 ? "API Host" : "API Key")}，和风暂未启用", "Err");
            return;
        }
        Status(qwStatus, "已保存，正在测试连接…", "Fg");
        var (ok, text) = await TryQw(host, config.GetQWeatherKey());
        Status(qwStatus, ok ? $"已保存并连接成功：{text}。正在刷新天气…" : $"已保存，但连接失败{text}", ok ? "Ok" : "Err");
    }

    private async Task ClearQw()
    {
        await config.SetQWeatherKeyAsync(null, stop.Token);
        RenderAll();
        Status(qwStatus, "已清除 Key", "Fg");
    }

    // ---- autostart and shortcuts (src/main.js applyAutostart / writeShortcut); never touched for a test profile
    private static string DefaultProfile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "glass-weather");
    private bool Isolated => !string.Equals(Path.GetFullPath(config.Profile).TrimEnd('\\'), DefaultProfile.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    private static string WidgetExe => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "GlassWeather.Widget.exe"));

    private bool AutostartEnabled() => Isolated ? Cfg.Flag("autostart") : Registry.GetValue(RunKey, AppId, null) is string { Length: > 0 };

    private async Task SetAutostart()
    {
        var on = autostart.IsChecked == true;
        if (!Isolated)
        {
            using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (on)
            {
                if (!File.Exists(WidgetExe)) { autostart.IsChecked = false; Status(scStatus, "失败：找不到 GlassWeather.Widget.exe", "Err"); return; }
                run.SetValue(AppId, $"\"{WidgetExe}\"");
            }
            else run.DeleteValue(AppId, throwOnMissingValue: false);
        }
        await Save(new { autostart = on }, renderAll: false);
    }

    private static string ShortcutPath(string where) => Path.Combine(where == "desktop"
        ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Start Menu", "Programs"), "Glass Weather.lnk");

    private Task SetShortcut(string where, bool on)
    {
        var file = ShortcutPath(where);
        try
        {
            if (Isolated) throw new InvalidOperationException("测试配置下不会修改快捷方式");
            if (on)
            {
                if (!File.Exists(WidgetExe)) throw new FileNotFoundException("找不到 GlassWeather.Widget.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("创建失败");
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic link = shell.CreateShortcut(file);
                link.TargetPath = WidgetExe;
                link.WorkingDirectory = Path.GetDirectoryName(WidgetExe);
                link.IconLocation = WidgetExe + ",0";
                link.Description = "Glass Weather 液态玻璃天气小组件";
                link.Save();
            }
            else if (File.Exists(file)) File.Delete(file);
            Status(scStatus, on ? "已创建快捷方式" : "已删除快捷方式", "Ok");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Status(scStatus, "失败：" + e.Message, "Err");
        }
        RenderShortcuts();
        return Task.CompletedTask;
    }

    private async Task Export()
    {
        var dialog = new SaveFileDialog
        {
            Title = "导出配置", Filter = "JSON|*.json",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            FileName = $"glass-weather-配置-{DateTime.Now:yyyy-MM-dd}.json",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await File.WriteAllTextAsync(dialog.FileName, JsonSerializer.Serialize(config.ExportData(), new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), stop.Token);
            Status(cfgStatus, $"已导出到 {dialog.FileName}", "Ok");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status(cfgStatus, $"导出失败：{e.Message}", "Err"); }
    }

    private async Task Import()
    {
        var dialog = new OpenFileDialog { Title = "导入配置", Filter = "JSON|*.json" };
        if (dialog.ShowDialog(this) != true) return;
        JsonElement obj;
        try { using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(dialog.FileName, stop.Token)); obj = doc.RootElement.Clone(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { Status(cfgStatus, "导入失败：文件不是有效的 JSON", "Err"); return; }
        var r = await config.ImportAsync(obj, stop.Token);
        if (r.Ok) { RenderAll(); RenderSliders(); Status(cfgStatus, "已导入，正在刷新天气…", "Ok"); }
        else Status(cfgStatus, $"导入失败：{r.Error}", "Err");
    }

    private Task OpenData()
    {
        Directory.CreateDirectory(config.Profile);
        Process.Start(new ProcessStartInfo(config.Profile) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    }

    private Task CopyDiagnostics()
    {
        try
        {
            Clipboard.SetText(NativeLog.Diagnostics(config));
            Status(cfgStatus, "诊断信息已复制到剪贴板（不含 API Key、坐标和地名），可以直接贴到 GitHub issue 里", "Ok");
        }
        catch (System.Runtime.InteropServices.COMException) { Status(cfgStatus, "复制失败", "Err"); }
        return Task.CompletedTask;
    }

    private async Task Safe(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            Status(cfgStatus, e.Message, "Err");
        }
    }

    // ------------------------------------------------------------------ data
    private sealed record LocState(string Id, string Name, bool IsHome);
    private List<LocState> WeatherStates()
    {
        var hid = HomeId();
        return Cfg.Get("locations").Rows().Select(l => new LocState(l.Text("id") ?? "", l.Text("name") ?? "", l.Text("id") == hid)).ToList();
    }

    private void LoadCacheNow()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(config.Profile, "weather-cache.json")));
            cache = doc.RootElement.Clone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private void Watch(string file, Func<Task> onChange)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += async (_, _) => { timer.Stop(); await Safe(onChange); };
        var w = new FileSystemWatcher(config.Profile, file) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        void Changed(object? _, FileSystemEventArgs __) => Dispatcher.BeginInvoke(() => { timer.Stop(); timer.Start(); });
        w.Changed += Changed; w.Created += Changed; w.Renamed += (s, e) => Changed(s, e);
        w.EnableRaisingEvents = true;
        watchers.Add(w);
    }
    private void Watch(string file, Action onChange) => Watch(file, () => { onChange(); return Task.CompletedTask; });

    // JS Number#toString for the values shown here (13.7, -103, 40, 0.14)
    private static string Js(double v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ building blocks (settings.css)
    private StackPanel Section(string title)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = title, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 6) });
        var card = new Border { Child = panel, BorderThickness = new(1), CornerRadius = new(12), Padding = new(16, 14, 16, 14), Margin = new(0, 0, 0, 12) };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        main.Children.Add(card);
        return panel;
    }

    private static TextBlock H3(string text) => new() { Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new(0, 14, 0, 2) };

    private static TextBlock Wrap(string text, double size, string? brush = null, Thickness? margin = null, double lineHeight = 1.5)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = margin ?? new Thickness(0),
            LineHeight = Math.Round(size * lineHeight), LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
        if (brush != null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    // .hint { color: var(--fg2); font-size: 12px; margin: 4px 0 10px }
    private static TextBlock Hint(string text) => Wrap(text, 12, "Fg2", new(0, 4, 0, 10));
    private static TextBlock Hint(params Inline[] inlines)
    {
        var t = Hint("");
        t.Inlines.Clear();
        t.Inlines.AddRange(inlines);
        return t;
    }
    private static Run Run(string text) => new(text);
    private static Bold Bold(string text) => new(new Run(text));
    private Hyperlink Link(string text, string url)
    {
        var link = new Hyperlink(new Run(text));
        link.Click += (_, _) => { if (url.StartsWith("https://", StringComparison.Ordinal)) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); };
        return link;
    }

    // small: font-size smaller (≈ 0.83em), --fg2, ellipsis
    private static TextBlock Small(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11.25, TextTrimming = TextTrimming.CharacterEllipsis };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        return t;
    }

    // .kind / .src / .req chips
    private static Border Chip(string text, double size = 10.5)
    {
        var t = new TextBlock { Text = text, FontSize = size };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        var b = new Border { Child = t, CornerRadius = new(6), Padding = new(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(Border.BackgroundProperty, "Hover");
        return b;
    }

    private static TextBox Input(string placeholder) => new() { Tag = placeholder };
    private static CheckBox Check(string text) => new() { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, Margin = new(0, 8, 0, 8) };
    private static TextBlock StatusLine() => new() { FontSize = 12.5, Margin = new(0, 8, 0, 0), MinHeight = 18, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Status(TextBlock t, string text, string brush)
    {
        t.Text = text;
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        if (t.Margin == default) { t.FontSize = 12.5; t.Margin = new(0, 8, 0, 0); t.MinHeight = 18; t.TextWrapping = TextWrapping.Wrap; }
        return t;
    }

    private static ComboBox Select(params (string Value, string Text)[] options)
    {
        var box = new ComboBox();
        foreach (var (value, text) in options) box.Items.Add(new ComboBoxItem { Content = text, Tag = value });
        box.SelectedIndex = 0;
        return box;
    }
    private static void Select(ComboBox box, string value)
    {
        foreach (ComboBoxItem item in box.Items) if (item.Tag as string == value) { box.SelectedItem = item; return; }
    }
    private static string? Value(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private Button Btn(string text, Func<Task> action, string? style = null)
    {
        var b = new Button { Content = text };
        if (style != null) b.Style = (Style)Resources[style];
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await Safe(action); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    // label { display: block; font-size: 12px; color: var(--fg2); margin: 8px 0 0 } + input { display: block; margin-top: 4px }
    private StackPanel Field(string title, FrameworkElement control, bool required = false, Inline[]? sub = null)
    {
        var p = new StackPanel { Margin = new(0, 8, 0, 0) };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        var label = new TextBlock { Text = title, FontSize = 12 };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        head.Children.Add(label);
        if (required)
        {
            var chip = Chip("必填");
            chip.CornerRadius = new(5);
            chip.Padding = new(5, 0, 5, 0);
            chip.Margin = new(4, 0, 0, 0);
            head.Children.Add(chip);
        }
        p.Children.Add(head);
        control.Margin = new(0, 4, 0, 0);
        p.Children.Add(control);
        if (sub != null)
        {
            var t = Wrap("", 11.5, "Fg2", new(0, 3, 0, 0));
            t.Inlines.Clear();
            t.Inlines.AddRange(sub);
            p.Children.Add(t);
        }
        return p;
    }

    // label.inline { display: inline-flex; align-items: center; gap: 8px }
    private static StackPanel InlineField(string title, FrameworkElement control, double top = 8)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(0, top, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        var label = new TextBlock { Text = title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new(0, 0, 8, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        p.Children.Add(label);
        control.VerticalAlignment = VerticalAlignment.Center;
        p.Children.Add(control);
        return p;
    }

    // .row { display: flex; gap: 8px; align-items: center; margin-top: 8px; flex-wrap: wrap }
    private static WrapPanel Row(params FrameworkElement[] items)
    {
        var row = new WrapPanel { Margin = new(0, 8, -8, 0) };
        foreach (var item in items)
        {
            item.Margin = new(0, 0, 8, 0);
            item.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(item);
        }
        return row;
    }
    // .row input { flex: 1; min-width: 160px }: the input takes the rest of the line, the button stays on its right
    private static Grid FillRow(FrameworkElement fill, FrameworkElement right)
    {
        var g = new Grid { Margin = new(0, 8, 0, 0) };
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 160 });
        g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        fill.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        Put(g, fill, 0, new(0, 0, 8, 0));
        Put(g, right, 1, new(0));
        return g;
    }
    private static FrameworkElement AlignLeft(FrameworkElement e) { e.HorizontalAlignment = HorizontalAlignment.Left; return e; }

    private static Grid Grid2(FrameworkElement a, FrameworkElement b)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new());
        g.ColumnDefinitions.Add(new());
        a.Margin = new(a.Margin.Left, a.Margin.Top, 4, 0);
        b.Margin = new(4, b.Margin.Top, 0, 0);
        Put(g, a, 0, a.Margin);
        Put(g, b, 1, b.Margin);
        return g;
    }

    private static void Put(Grid g, UIElement e, int column, Thickness margin)
    {
        if (e is FrameworkElement f) f.Margin = margin;
        Grid.SetColumn(e, column);
        g.Children.Add(e);
    }

    // .tabs { display: flex; gap: 4px; margin: 12px 0 2px; border-bottom: 1px solid var(--border) }
    private Border Tabs(IEnumerable<(string Id, string Label)> tabs, string selected, Action<string> onSelect)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var group = Guid.NewGuid().ToString("N");
        foreach (var (id, label) in tabs)
        {
            var tab = new RadioButton { Content = label, GroupName = group, IsChecked = id == selected, Style = (Style)Resources["TabButton"] };
            var value = id;
            tab.Checked += (_, _) => onSelect(value);
            row.Children.Add(tab);
        }
        var border = new Border { Child = row, BorderThickness = new(0, 0, 0, 1), Margin = new(0, 12, 0, 2) };
        border.SetResourceReference(Border.BorderBrushProperty, "Line");
        return border;
    }

    // <details><summary> (accent, 12.5px, a disclosure triangle)
    private static StackPanel Details(string summary, params UIElement[] content)
    {
        var panel = new StackPanel { Margin = new(0, 10, 0, 0) };
        var body = new StackPanel { Visibility = Visibility.Collapsed };
        foreach (var c in content) body.Children.Add(c);
        var head = new TextBlock { FontSize = 12.5, Cursor = Cursors.Hand, Text = "▶ " + summary };
        head.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        head.MouseLeftButtonUp += (_, _) =>
        {
            var open = body.Visibility != Visibility.Visible;
            body.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            head.Text = (open ? "▼ " : "▶ ") + summary;
        };
        panel.Children.Add(head);
        panel.Children.Add(body);
        return panel;
    }

    // .sl { display: grid; grid-template-columns: 150px 1fr 44px; gap: 10px; font-size: 12.5px }
    private Grid SliderRow(string label, double min, double max, double step, double value, Func<double, Task> onChange)
    {
        var g = new Grid { Margin = new(0, 1, 0, 1) };
        g.ColumnDefinitions.Add(new() { Width = new(150) });
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(44) });
        var name = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var output = new TextBlock { Text = Js(value), FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        output.SetResourceReference(TextBlock.ForegroundProperty, "Fg2");
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, SmallChange = step, LargeChange = step, TickFrequency = step, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
        Put(g, name, 0, new(0, 0, 10, 0));
        Put(g, slider, 1, new(0, 0, 10, 0));
        Put(g, output, 2, new(0));
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        debounce.Tick += async (_, _) => { debounce.Stop(); await Safe(() => onChange(Math.Round(slider.Value / step) * step is var v ? Math.Round(v, 4) : v)); };
        slider.ValueChanged += (_, e) =>
        {
            output.Text = Js(Math.Round(e.NewValue, 4));
            if (rendering) return;
            debounce.Stop(); debounce.Start();
        };
        return g;
    }

    // .sources .s { grid: minmax(0,1.4fr) 52px minmax(0,1fr) minmax(0,1.2fr); gap: 10px; padding: 5px 0; border-bottom }
    private static Border SourceRow(FrameworkElement name, FrameworkElement temp, FrameworkElement share, FrameworkElement status, bool head = false, bool last = false)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new() { Width = new(1.4, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(52) });
        g.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new() { Width = new(1.2, GridUnitType.Star) });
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

    private static TextBlock Cell(string text, string? brush = null, double size = 12.5, bool bold = false)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        if (brush != null) t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    // .share { height: 16px; border-radius: 4px; background: var(--hover) } i { width: N% } em { 11px; padding-left: 6px }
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
