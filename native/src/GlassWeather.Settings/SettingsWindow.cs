using System.IO;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using GlassWeather.Core;
using GlassWeather.Core.Storage;
using GlassWeather.Core.Text;
using GlassWeather.Settings.Pages;

namespace GlassWeather.Settings;

// The settings window: a navigation column and one page at a time (docs/settings-i18n.md sections 3–4).
// Texts come from GlassWeather.Core/Text/strings; the window rebuilds itself when the language changes.
internal sealed class SettingsWindow : Window
{
    private static readonly (string Id, string Glyph)[] Nav =
        [("locations", ""), ("sources", ""), ("appearance", ""), ("general", ""), ("about", "")];

    private readonly SettingsContext ctx;
    private readonly List<FileSystemWatcher> watchers = [];
    private readonly Dictionary<string, Page> pages = [];
    private readonly StackPanel nav = new();
    private readonly Canvas navOverlay = new() { IsHitTestVisible = false };
    private readonly Border indicator = new() { Width = 3, Height = IndicatorHeight, CornerRadius = Radii.NavIndicator, Visibility = Visibility.Hidden };
    private const double IndicatorHeight = 16;
    private readonly SlidingIndicator slide;
    private readonly ScrollViewer scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly StackPanel content = new() { MaxWidth = 720, Margin = new(28, 24, 28, 40) };
    private readonly Border banner = new() { Padding = new(12, 10, 12, 10), Margin = new(0, 0, 0, 14), CornerRadius = Radii.Card, BorderThickness = new(1) };
    private readonly TextBlock bannerText = Ui.Wrap("", Ramp.Body);
    private readonly ContentControl pageHost = new();
    private readonly Grid dialogLayer = new() { Visibility = Visibility.Collapsed };
    private string current = "locations";
    private readonly Grid root = new();
    // the window's own title bar, shown when Mica reaches into it (UseMicaTitleBar); otherwise Windows draws one
    private readonly StackPanel titleBar = new() { Orientation = Orientation.Horizontal, Height = 32, Margin = new(16, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Image titleIcon = new() { Width = 16, Height = 16, Margin = new(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock titleText = new() { FontSize = Ramp.Caption, VerticalAlignment = VerticalAlignment.Center };

    public SettingsWindow(ConfigStore config, bool offscreen = false, string? page = null, string? language = null)
    {
        ctx = new SettingsContext(config, offscreen, this);
        slide = new SlidingIndicator(indicator, Orientation.Vertical);
        Tr.Use(language ?? config.Data.Text("language"));
        if (page != null && Nav.Any(n => n.Id == page)) current = page;
        Width = 860; Height = 640; MinWidth = 640; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/GlassWeather.Settings;component/SettingsTheme.xaml") });
        dark = SettingsTheme.IsDark(config.Data.Text("settingsTheme"));
        SettingsTheme.Apply(Resources, dark);
        // the Windows app mode changing while the window follows it
        SystemEvents.UserPreferenceChanged += OnSystemTheme;
        Closed += (_, _) => SystemEvents.UserPreferenceChanged -= OnSystemTheme;
        SetResourceReference(BackgroundProperty, "Fallback");
        SetResourceReference(ForegroundProperty, "Fg");
        FontSize = Ramp.Body;
        SourceInitialized += (_, _) =>
        {
            Icon = SettingsTheme.AppIcon(this, 16);
            if (SettingsTheme.UseBackdrop(this, dark) && !offscreen) UseMicaTitleBar();
        };

        banner.SetResourceReference(Border.BackgroundProperty, "BannerBg");
        banner.SetResourceReference(Border.BorderBrushProperty, "BannerLine");
        banner.Child = bannerText;
        content.Children.Add(banner);
        content.Children.Add(pageHost);
        scroller.Content = content;
        FadeScrollBarWhenIdle();

        var root = this.root;
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
        titleBar.Children.Add(titleIcon);
        titleBar.Children.Add(titleText);
        titleText.SetResourceReference(TextBlock.FontFamilyProperty, "SmallFont");
        root.Children.Add(titleBar);
        Grid.SetColumnSpan(titleBar, 2);
        root.ColumnDefinitions.Add(new() { Width = new(200) });
        root.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        // the navigation and, over it, the selected-page bar
        var navHost = new Grid();
        navHost.Children.Add(nav);
        navHost.Children.Add(navOverlay);
        navOverlay.Children.Add(indicator);
        indicator.SetResourceReference(Border.BackgroundProperty, "Accent");
        Ui.Put(root, navHost, 0, new(8, 12, 8, 12));
        Ui.Put(root, scroller, 1, new(0));
        Grid.SetRow(navHost, 1);
        Grid.SetRow(scroller, 1);
        Grid.SetColumnSpan(dialogLayer, 2);
        Grid.SetRowSpan(dialogLayer, 2);
        dialogLayer.SetResourceReference(Panel.BackgroundProperty, "Scrim");
        root.Children.Add(dialogLayer);
        Content = root;

        ctx.ShowError = message => ShowBanner(message, error: true);
        ctx.Confirmer = Confirm;
        ctx.OptionConfirmer = ConfirmOption;
        ctx.Saved += AfterSave;
        ctx.LoadCache();
        Rebuild();

        if (!offscreen && Directory.Exists(config.Profile))
        {
            // weather updates from the widget, and toggles changed from the tray or the card
            Watch("weather-cache.json", () => { ctx.LoadCache(); if (pages.TryGetValue(current, out var p)) p.CacheChanged(); return Task.CompletedTask; });
            // (only when it differs from what this window holds: its own saves come back here too, and rendering the page again
            // would cut short the motion they started)
            Watch("config.json", async () =>
            {
                var before = config.Data;
                await config.ReloadAsync(ctx.Token);
                if (!System.Text.Json.JsonElement.DeepEquals(before, config.Data)) AfterSave();
            });
            // the widget's update checks (Updater): the About page shows their state
            Watch("update.json", () => { if (current == "about" && pages.TryGetValue(current, out var p)) p.Render(); return Task.CompletedTask; });
        }
        Closed += (_, _) => { foreach (var w in watchers) w.Dispose(); ctx.Dispose(); };
    }

    private bool dark;
    private int dialogShown;

    /// <summary>Opened by Windows' "Uninstall" (Installed apps): the uninstall dialog right away; cancelling it closes the window.</summary>
    public void UninstallOnOpen() => ContentRendered += async (_, _) =>
    {
        if (!await Uninstaller.RunAsync(ctx)) Close();
    };

    /// <summary>Stops watching the profile folder, so it can be deleted.</summary>
    public void StopWatching()
    {
        foreach (var w in watchers) w.Dispose();
        watchers.Clear();
    }

    private void OnSystemTheme(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General) Dispatcher.BeginInvoke(ApplyTheme);
    }

    // light / dark: every brush is a DynamicResource, so replacing them recolours the open window
    private void ApplyTheme()
    {
        var next = SettingsTheme.IsDark(ctx.Cfg.Text("settingsTheme"));
        if (next == dark) return;
        dark = next;
        SettingsTheme.Apply(Resources, dark);
        SettingsTheme.UseDarkFrame(this, dark);
    }

    private void AfterSave()
    {
        ApplyTheme();
        if (!ctx.Offscreen && Tr.Use(ctx.Cfg.Text("language"))) { Rebuild(); return; }
        RenderBanner();
        if (pages.TryGetValue(current, out var page)) page.Render();
    }

    // Everything that carries text is rebuilt from scratch when the language changes.
    private void Rebuild()
    {
        var lang = Tr.Current;
        Title = Tr.T("app.settingsTitle");
        titleText.Text = Title;
        Language = XmlLanguage.GetLanguage(lang.Culture);
        FontFamily = new FontFamily(UiFonts.WpfStack(UiFonts.Text, lang));
        Resources["SmallFont"] = new FontFamily(UiFonts.WpfStack(UiFonts.Small, lang));
        Resources["TextFont"] = FontFamily;
        Resources["DisplayFont"] = new FontFamily(UiFonts.WpfStack(UiFonts.Display, lang));
        pages.Clear();
        nav.Children.Clear();
        foreach (var (id, glyph) in Nav)
        {
            var item = new RadioButton { Style = (Style)FindResource("NavItem"), GroupName = "nav", IsChecked = id == current, Tag = glyph };
            item.Content = id switch
            {
                "locations" => Tr.T("page.locations"), "sources" => Tr.T("page.sources"), "appearance" => Tr.T("page.appearance"),
                "general" => Tr.T("page.general"), _ => Tr.T("page.about"),
            };
            var target = id;
            // build the page first, so building it does not eat the first frames of the slide
            item.Checked += (_, _) => { MoveIndicator(item, animate: true); Show(target); EnterPage(); };
            nav.Children.Add(item);
        }
        RenderBanner();
        Show(current);
        // place the bar once the items have their positions
        Dispatcher.BeginInvoke(() =>
        {
            if (nav.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true) is { } selected) MoveIndicator(selected, animate: false);
        }, DispatcherPriority.Loaded);
        // build the other pages while the window is idle, so the first visit to a page does not stall the slide
        foreach (var (id, _) in Nav) Dispatcher.BeginInvoke(() => { if (!pages.ContainsKey(id)) _ = Page(id).View; }, DispatcherPriority.ApplicationIdle);
    }

    // the bar sits vertically centred on the item
    private void MoveIndicator(FrameworkElement item, bool animate) =>
        slide.MoveTo(item.TranslatePoint(new Point(0, 0), navOverlay).Y + (item.ActualHeight - IndicatorHeight) / 2, IndicatorHeight, animate);

    private Page Page(string id)
    {
        if (pages.TryGetValue(id, out var page)) return page;
        page = id switch
        {
            "locations" => new LocationsPage(ctx), "sources" => new SourcesPage(ctx), "appearance" => new AppearancePage(ctx),
            "general" => new GeneralPage(ctx), _ => new AboutPage(ctx),
        };
        return pages[id] = page;
    }

    // The main scroll bar shows while the page scrolls or the pointer moves over it, and fades out a moment after
    // (Motion.ScrollIdle), unless the pointer is on the bar (design/foundations.md section 3.4).
    // Mica runs up behind the title bar, as in the Windows 11 apps: the system frame and its buttons stay (drawn by
    // Windows over the backdrop), the title row is the window's own, and the client area starts at the top edge.
    private void UseMicaTitleBar()
    {
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = titleBar.Height, GlassFrameThickness = new Thickness(-1), UseAeroCaptionButtons = true,
            ResizeBorderThickness = SystemParameters.WindowResizeBorderThickness, NonClientFrameEdges = System.Windows.Shell.NonClientFrameEdges.None,
        });
        titleIcon.Source = SettingsTheme.AppIcon(this, 16);
        titleBar.Visibility = Visibility.Visible;
        void Fit() => root.Margin = WindowState == WindowState.Maximized ? SettingsTheme.MaximizedOverhang(this) : new Thickness(0);
        StateChanged += (_, _) => Fit();
        Fit();
    }

    private void FadeScrollBarWhenIdle()
    {
        var idle = new DispatcherTimer { Interval = Motion.ScrollIdle };
        ScrollBar? bar = null;
        var shown = false;
        void Fade(bool show)
        {
            if (bar == null || shown == show) return;
            shown = show;
            bar.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(show ? 1 : 0, Motion.ScrollFade));
        }
        void Wake() { Fade(true); idle.Stop(); idle.Start(); }
        idle.Tick += (_, _) => { if (bar?.IsMouseOver == true) return; idle.Stop(); Fade(false); };
        scroller.Loaded += (_, _) =>
        {
            bar = scroller.Template.FindName("PART_VerticalScrollBar", scroller) as ScrollBar;
            if (bar != null) { bar.Opacity = 0; shown = false; }
        };
        scroller.ScrollChanged += (_, e) => { if (e.VerticalChange != 0 || e.ExtentHeightChange != 0) Wake(); };
        scroller.MouseMove += (_, _) => Wake();
    }

    // The new page rises a little and fades in (design/foundations.md section 3a), on the same fast-out curve as the bar.
    private void EnterPage()
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        var rise = new TranslateTransform(0, Motion.PageRise);
        pageHost.RenderTransform = rise;
        pageHost.Opacity = 0;   // until the fade's first frame: no frame of the new page shown in full before it fades in
        rise.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(0, Motion.PageEnter) { EasingFunction = Motion.FastOutEase });
        pageHost.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, Motion.PageFade) { EasingFunction = Motion.FastOutEase });
    }

    private void Show(string id)
    {
        current = id;
        var page = Page(id);
        var built = page.IsBuilt;
        pageHost.Content = page.View;   // builds and renders on the first visit
        if (built) page.Render();
        scroller.ScrollToTop();
    }

    private void RenderBanner()
    {
        var msg = ctx.Config.Recovered switch
        {
            "backup" => Tr.T("banner.backup"),
            "defaults" => Tr.T("banner.defaults"),
            _ => "",
        };
        ShowBanner(msg, error: false);
    }

    private void ShowBanner(string message, bool error)
    {
        bannerText.Text = message;
        bannerText.SetResourceReference(TextBlock.ForegroundProperty, error ? "Err" : "Fg");
        banner.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // A confirmation inside the window in the settings style, not a system message box: the window dims, a card shows a
    // title, the message, the action and Cancel. Cancel is the blue button and has the focus, so Enter does not confirm by
    // accident; the action is a plain button. Esc cancels.
    // Clicking the dimmed area does nothing: one of the two buttons has to be chosen.
    private async Task<bool> Confirm(string title, string message, string action) =>
        (await Dialog(title, message, action, null)).Ok;

    // the same dialog with a check box under the message (off by default), e.g. "also delete locations and settings"
    private Task<(bool Ok, bool Option)> ConfirmOption(string title, string message, string action, string option) =>
        Dialog(title, message, action, option);

    private Task<(bool Ok, bool Option)> Dialog(string title, string message, string action, string? option)
    {
        var done = new TaskCompletionSource<(bool, bool)>();
        var previous = Keyboard.FocusedElement as IInputElement;
        var ok = new Button { Content = action, MinWidth = 96 };
        var cancel = new Button { Content = Tr.T("common.cancel"), MinWidth = 96, Margin = new(8, 0, 0, 0), Style = (Style)FindResource("PrimaryButton") };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 24, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var heading = new TextBlock { Text = title, FontSize = Ramp.Subtitle, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        var body = new StackPanel();
        body.Children.Add(heading);
        body.Children.Add(Ui.Wrap(message, Ramp.Body, "Fg", new(0, 12, 0, 0)));
        var check = option == null ? null : new CheckBox { Content = option, Margin = new(0, 16, 0, 0) };
        if (check != null) body.Children.Add(check);
        body.Children.Add(buttons);

        var card = new Border
        {
            Width = 420, Padding = new(24, 22, 24, 22), CornerRadius = Radii.Card, BorderThickness = new(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = body,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 28, ShadowDepth = 6, Opacity = .3 }
        };
        card.SetResourceReference(Border.BackgroundProperty, "Menu");
        card.SetResourceReference(Border.BorderBrushProperty, "MenuLine");
        KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);

        EventHandler? closed = null;
        void Close(bool result)
        {
            if (done.Task.IsCompleted) return;
            Closed -= closed;
            card.IsHitTestVisible = false;
            previous?.Focus();
            // the dim and the card fade out together; a dialog opened meanwhile keeps the layer
            var shown = ++dialogShown;
            void Gone() { if (shown != dialogShown) return; dialogLayer.Children.Clear(); dialogLayer.Visibility = Visibility.Collapsed; }
            if (!SystemParameters.ClientAreaAnimation) Gone();
            else
            {
                var fade = new System.Windows.Media.Animation.DoubleAnimation(0, Motion.DialogOut);
                fade.Completed += (_, _) => Gone();
                dialogLayer.BeginAnimation(OpacityProperty, fade);
            }
            done.SetResult((result, result && check?.IsChecked == true));
        }
        ok.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        card.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(false); } };
        closed = (_, _) => Close(false);
        Closed += closed;

        dialogLayer.Children.Clear();
        dialogLayer.Children.Add(card);
        dialogLayer.Visibility = Visibility.Visible;
        ++dialogShown;
        // Windows 11 content dialog: the dim fades in, the card settles from 105 % while it fades in
        dialogLayer.BeginAnimation(OpacityProperty, null);
        dialogLayer.Opacity = 1;
        if (SystemParameters.ClientAreaAnimation)
        {
            var scale = new ScaleTransform(Motion.DialogScale, Motion.DialogScale);
            card.RenderTransform = scale;
            card.RenderTransformOrigin = new Point(.5, .5);
            var settle = new System.Windows.Media.Animation.DoubleAnimation(1, Motion.DialogIn) { EasingFunction = Motion.FastOutEase };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, settle);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, settle);
            card.Opacity = 0;
            card.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, Motion.MenuFade));
            dialogLayer.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, Motion.MenuFade));
        }
        Dispatcher.BeginInvoke(() => cancel.Focus(), DispatcherPriority.Input);
        return done.Task;
    }

    private void Watch(string file, Func<Task> onChange)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += async (_, _) => { timer.Stop(); await ctx.Safe(onChange); };
        var w = new FileSystemWatcher(ctx.Config.Profile, file) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
        void Changed(object? _, FileSystemEventArgs __) => Dispatcher.BeginInvoke(() => { timer.Stop(); timer.Start(); });
        w.Changed += Changed; w.Created += Changed; w.Renamed += (s, e) => Changed(s, e);
        w.EnableRaisingEvents = true;
        watchers.Add(w);
    }
}
