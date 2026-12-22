using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using GlassWeather.Core;
using GlassWeather.Core.Storage;
using GlassWeather.Core.Text;
using Microsoft.Win32;
using static GlassWeather.Settings.Ui;

namespace GlassWeather.Settings.Pages;

internal sealed class GeneralPage(SettingsContext ctx) : Page(ctx)
{
    private const string AppId = "io.github.glassweather.widget";
    private const string RunKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly ComboBox language = new() { MinWidth = 180 };
    private readonly ComboBox temp = new() { MinWidth = 150 }, wind = new() { MinWidth = 150 }, pressure = new() { MinWidth = 150 }, clock = new() { MinWidth = 150 };
    private readonly ComboBox layer = new() { MinWidth = 150 }, hotkey = new() { MinWidth = 150 };
    private CheckBox locked = null!, clickThrough = null!, fade = null!, notify = null!, autostart = null!, startMenu = null!, desktop = null!;
    private readonly TextBlock clickThroughNote = Hint(Tr.T("gen.clickThrough.onlyTop"));
    private readonly TextBlock hotkeyStatus = StatusLine(), startupStatus = StatusLine(), dataStatus = StatusLine();

    protected override void Build(StackPanel page)
    {
        locked = Toggle(Owner); clickThrough = Toggle(Owner); fade = Toggle(Owner); notify = Toggle(Owner);
        autostart = Toggle(Owner); startMenu = Toggle(Owner); desktop = Toggle(Owner);
        page.Children.Add(Title(Owner, Tr.T("page.general")));

        // ---- language
        var g = Group(page, Tr.T("gen.group.language"));
        var system = Languages.Detect(Languages.PreferredUiLanguages());
        var langTemplate = new DataTemplate(typeof(LangItem)) { VisualTree = new FrameworkElementFactory(typeof(LangLabel)) };
        language.ItemTemplate = langTemplate;
        language.Items.Add(new ComboBoxItem { Content = AutoLanguageItem(system), ContentTemplate = langTemplate, Tag = Languages.Auto });
        foreach (var l in Languages.All)
            language.Items.Add(new ComboBoxItem
            {
                Content = new LangItem("", l.Name, "", XmlLanguage.GetLanguage(l.Culture), new FontFamily(UiFonts.WpfStack(UiFonts.Text, l))),
                ContentTemplate = langTemplate,
                Tag = l.Code,
            });
        Add(g, Setting(Tr.T("gen.language"), language));
        language.SelectionChanged += async (_, _) => { if (!Ctx.Rendering && Value(language) is { } v) await Ctx.Safe(() => Ctx.Save(new { language = v })); };

        // ---- units
        g = Group(page, Tr.T("gen.group.units"));
        Fill(temp, Units.TempUnits);
        Fill(wind, Units.WindUnits);
        Fill(pressure, Units.PressureUnits);
        Fill(clock, Units.Clocks);
        Add(g, Setting(Tr.T("gen.units.temp"), temp));
        Add(g, Setting(Tr.T("gen.units.wind"), wind));
        Add(g, Setting(Tr.T("gen.units.pressure"), pressure));
        Add(g, Setting(Tr.T("gen.units.clock"), clock));
        foreach (var (box, key) in new[] { (temp, "temp"), (wind, "wind"), (pressure, "pressure"), (clock, "clock") })
            box.SelectionChanged += async (_, _) =>
            {
                if (!Ctx.Rendering && Value(box) is { } v) await Ctx.Safe(() => Ctx.Save(new { units = new Dictionary<string, string> { [key] = v } }));
            };

        // ---- widget
        g = Group(page, Tr.T("gen.group.widget"));
        layer.Items.Add(new ComboBoxItem { Content = Tr.T("gen.layer.desktop"), Tag = "desktop" });
        layer.Items.Add(new ComboBoxItem { Content = Tr.T("gen.layer.top"), Tag = "top" });
        Add(g, Setting(Tr.T("gen.layer"), layer));
        layer.SelectionChanged += async (_, _) => { if (!Ctx.Rendering && Value(layer) is { } v) await Ctx.Safe(() => Ctx.Save(new { layer = v })); };
        Add(g, Setting(Tr.T("gen.locked"), locked));
        locked.Click += async (_, _) => await Ctx.Safe(() => Ctx.Save(new { positionLocked = locked.IsChecked == true }, render: false));
        Add(g, Setting(Tr.T("gen.clickThrough"), clickThrough, clickThroughNote));
        clickThrough.Click += async (_, _) => await Ctx.Safe(() => Ctx.Save(new { clickThrough = clickThrough.IsChecked == true }));
        Add(g, Setting(Tr.T("gen.fade"), fade, indent: 20));
        fade.Click += async (_, _) => await Ctx.Safe(() => Ctx.Save(new { glass = new { fadeLocked = fade.IsChecked == true } }, render: false));

        foreach (var h in Hotkey.All) hotkey.Items.Add(new ComboBoxItem { Content = h.Label, Tag = h.Id });
        hotkey.Items.Add(new ComboBoxItem { Content = Tr.T("gen.hotkey.none"), Tag = Hotkey.None });
        Add(g, Setting(Tr.T("gen.hotkey"), hotkey, hotkeyStatus));
        hotkey.SelectionChanged += async (_, _) => { if (!Ctx.Rendering && Value(hotkey) is { } v) await Ctx.Safe(() => SetHotkey(v)); };
        Add(g, Setting(Tr.T("gen.notify"), notify, Hint(Tr.T("gen.notify.hint"))));
        notify.Click += async (_, _) => await Ctx.Safe(() => Ctx.Save(new { notify = notify.IsChecked == true }, render: false));

        // ---- startup
        g = Group(page, Tr.T("gen.group.startup"));
        Add(g, Setting(Tr.T("gen.autostart"), autostart));
        autostart.Click += async (_, _) => await Ctx.Safe(SetAutostart);
        Add(g, Setting(Tr.T("gen.startMenu"), startMenu));
        startMenu.Click += async (_, _) => await Ctx.Safe(() => SetShortcut("startmenu", startMenu.IsChecked == true));
        Add(g, Setting(Tr.T("gen.desktop"), desktop, startupStatus));
        desktop.Click += async (_, _) => await Ctx.Safe(() => SetShortcut("desktop", desktop.IsChecked == true));

        // ---- data
        g = Group(page, Tr.T("gen.group.data"));
        var buttons = new WrapPanel();
        foreach (var b in new[] { Btn(Tr.T("gen.export"), Export), Btn(Tr.T("gen.import"), Import), Btn(Tr.T("gen.openFolder"), OpenData) })
        {
            b.Margin = new(8, 0, 0, 0);
            buttons.Children.Add(b);
        }
        Add(g, Setting(Tr.T("gen.config"), buttons, dataStatus));
        Add(g, Setting(Tr.T("gen.diag"), Btn(Tr.T("gen.diag.copy"), CopyDiagnostics)));
        // only for the setup's copy: the portable zip is removed by deleting its folder, a build has nothing to remove
        if (AppInstall.Kind == InstallKind.Installed)
            Add(g, Setting(Tr.T("gen.uninstall"), Btn(Tr.T("gen.uninstall.button"), () => Uninstaller.RunAsync(Ctx))));
    }

    private sealed record LangItem(string Prefix, string Native, string Suffix, XmlLanguage NativeLang, FontFamily NativeFont)
    {
        public override string ToString() => Prefix + Native + Suffix;
    }

    // Data-templated TextBlock so ComboBoxItem.Content stays plain data (a UIElement in Content breaks WPF's SelectionBoxItem).
    private sealed class LangLabel : TextBlock
    {
        public LangLabel()
        {
            DataContextChanged += (_, _) => Apply();
            Loaded += (_, _) => Apply();
        }

        private void Apply()
        {
            Inlines.Clear();
            if (DataContext is not LangItem item) return;
            if (item.Prefix.Length > 0) Inlines.Add(new Run(item.Prefix));
            if (item.Native.Length > 0) Inlines.Add(new Run(item.Native) { Language = item.NativeLang, FontFamily = item.NativeFont });
            if (item.Suffix.Length > 0) Inlines.Add(new Run(item.Suffix));
        }
    }

    private static LangItem AutoLanguageItem(Language system)
    {
        var full = Tr.T("gen.language.auto", ("name", system.Name));
        var idx = full.IndexOf(system.Name, StringComparison.Ordinal);
        var nativeLang = XmlLanguage.GetLanguage(system.Culture);
        var nativeFont = new FontFamily(UiFonts.WpfStack(UiFonts.Text, system));
        return idx < 0
            ? new(full, "", "", nativeLang, nativeFont)
            : new(full[..idx], system.Name, full[(idx + system.Name.Length)..], nativeLang, nativeFont);
    }

    private static void Fill(ComboBox box, string[] units)
    {
        box.Items.Add(new ComboBoxItem { Tag = "auto" });
        foreach (var u in units) box.Items.Add(new ComboBoxItem { Content = UnitName(u), Tag = u });
    }

    // "Automatic (°F)": what it stands for depends on the chosen language, which may change while the page is open
    private static void SelectUnit(ComboBox box, string? value, string auto)
    {
        box.SelectedIndex = -1;   // the closed box takes over a changed text only when it is selected again
        ((ComboBoxItem)box.Items[0]).Content = Tr.T("gen.units.auto", ("unit", UnitName(auto)));
        Select(box, value ?? "auto");
    }

    private static string UnitName(string unit) => unit switch
    {
        "c" => "°C", "f" => "°F", "kmh" => "km/h", "ms" => "m/s", "mph" => "mph", "kn" => Tr.T("unit.name.kn"), "bft" => Tr.T("unit.name.bft"),
        "hpa" => "hPa", "inhg" => "inHg", "mmhg" => "mmHg", "12" => Tr.T("unit.name.h12"), "24" => Tr.T("unit.name.h24"), _ => unit,
    };

    public override void Render() => Quiet(() =>
    {
        Select(language, Languages.All.Any(l => l.Code == Cfg.Text("language")) ? Cfg.Text("language")! : Languages.Auto);
        var units = Cfg.Get("units");
        var auto = Units.Auto(Cfg.Text("language"));
        SelectUnit(temp, units.Text("temp"), auto.Temp);
        SelectUnit(wind, units.Text("wind"), auto.Wind);
        SelectUnit(pressure, units.Text("pressure"), auto.Pressure);
        SelectUnit(clock, units.Text("clock"), auto.Clock);
        // "normal" was removed (2026-11-21); an old config with it behaves as desktop
        var top = Cfg.Text("layer") == "top";
        Select(layer, top ? "top" : "desktop");
        Select(hotkey, Hotkey.From(Cfg.Text("hotkey"))?.Id ?? Hotkey.None);
        locked.IsChecked = Cfg.Flag("positionLocked");
        clickThrough.IsChecked = Cfg.Flag("clickThrough");
        clickThrough.IsEnabled = top;
        clickThroughNote.Visibility = top ? Visibility.Collapsed : Visibility.Visible;
        fade.IsChecked = Cfg.Get("glass").Boolean("fadeLocked") != false;
        fade.IsEnabled = top && Cfg.Flag("clickThrough");
        notify.IsChecked = Cfg.Boolean("notify") != false;
        autostart.IsChecked = AutostartEnabled();
        startMenu.IsChecked = File.Exists(ShortcutPath("startmenu"));
        desktop.IsChecked = File.Exists(ShortcutPath("desktop"));
    });

    [DllImport("user32")] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32")] private static extern bool UnregisterHotKey(nint window, int id);

    // Tried out here first: the widget registers it a moment after the save, and could not say that another program has it.
    private async Task SetHotkey(string id)
    {
        if (Hotkey.From(id) is { } wanted && wanted != Hotkey.From(Cfg.Text("hotkey")))
        {
            if (!RegisterHotKey(0, 1, wanted.Modifiers, wanted.Key))
            {
                Render();
                Status(hotkeyStatus, Tr.T("gen.hotkey.taken", ("hotkey", wanted.Label)), "Err");
                return;
            }
            UnregisterHotKey(0, 1);
        }
        Status(hotkeyStatus, "", "Fg");
        await Ctx.Save(new { hotkey = id });
    }

    // ---- autostart and shortcuts; never touched for a test profile
    private bool Isolated => !Installation.SameFolder(Ctx.Config.Profile, Installation.DefaultProfile);
    private static string WidgetExe => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "GlassWeather.Widget.exe"));

    private bool AutostartEnabled() => Isolated ? Cfg.Flag("autostart") : Registry.GetValue(RunKey, AppId, null) is string { Length: > 0 };

    private async Task SetAutostart()
    {
        var on = autostart.IsChecked == true;
        if (!Isolated)
        {
            using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (on)
            {
                if (!File.Exists(WidgetExe)) { autostart.IsChecked = false; Status(startupStatus, Tr.T("gen.noExe"), "Err"); return; }
                run.SetValue(AppId, $"\"{WidgetExe}\"");
            }
            else run.DeleteValue(AppId, throwOnMissingValue: false);
        }
        await Ctx.Save(new { autostart = on }, render: false);
    }

    private static string ShortcutPath(string where) => Path.Combine(where == "desktop"
        ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Start Menu", "Programs"), "Glass Weather.lnk");

    private Task SetShortcut(string where, bool on)
    {
        var file = ShortcutPath(where);
        try
        {
            if (Isolated) throw new InvalidOperationException(Tr.T("gen.isolated"));
            if (on)
            {
                if (!File.Exists(WidgetExe)) throw new FileNotFoundException(Tr.T("gen.noExe"));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell");
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic link = shell.CreateShortcut(file);
                link.TargetPath = WidgetExe;
                link.WorkingDirectory = Path.GetDirectoryName(WidgetExe);
                link.IconLocation = WidgetExe + ",0";
                link.Description = Tr.T("app.description");
                link.Save();
            }
            else if (File.Exists(file)) File.Delete(file);
            Status(startupStatus, "", "Fg");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Status(startupStatus, Tr.T("common.failed", ("reason", e.Message)), "Err");
        }
        Render();
        return Task.CompletedTask;
    }

    // ---- configuration file
    private async Task Export()
    {
        var dialog = new SaveFileDialog
        {
            Title = Tr.T("gen.export.title"), Filter = "JSON|*.json",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            FileName = $"glass-weather-{DateTime.Now:yyyy-MM-dd}.json",
        };
        if (dialog.ShowDialog(Owner) != true) return;
        try
        {
            await File.WriteAllTextAsync(dialog.FileName, JsonSerializer.Serialize(Ctx.Config.ExportData(),
                new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), Ctx.Token);
            Status(dataStatus, Tr.T("gen.exported"), "Ok");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status(dataStatus, Tr.T("common.failed", ("reason", e.Message)), "Err"); }
    }

    private async Task Import()
    {
        var dialog = new OpenFileDialog { Title = Tr.T("gen.import.title"), Filter = "JSON|*.json" };
        if (dialog.ShowDialog(Owner) != true) return;
        JsonElement obj;
        try { using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(dialog.FileName, Ctx.Token)); obj = doc.RootElement.Clone(); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { Status(dataStatus, Tr.T("gen.importInvalid"), "Err"); return; }
        var r = await Ctx.Config.ImportAsync(obj, Ctx.Token);
        if (r.Ok) { Ctx.Refresh(); Status(dataStatus, Tr.T("gen.imported"), "Ok"); }
        else Status(dataStatus, Tr.T("common.failed", ("reason", EngineText.Error(r.Error))), "Err");
    }

    private Task OpenData()
    {
        Directory.CreateDirectory(Ctx.Config.Profile);
        Process.Start(new ProcessStartInfo(Ctx.Config.Profile) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    }

    private Task CopyDiagnostics()
    {
        try
        {
            Clipboard.SetText(NativeLog.Diagnostics(Ctx.Config));
            Status(dataStatus, Tr.T("gen.diag.copied"), "Ok");
        }
        catch (System.Runtime.InteropServices.COMException) { Status(dataStatus, Tr.T("common.failed", ("reason", Tr.T("err.clipboard"))), "Err"); }
        return Task.CompletedTask;
    }
}
