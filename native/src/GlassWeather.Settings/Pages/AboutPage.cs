using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using GlassWeather.Core;
using GlassWeather.Core.Storage;
using GlassWeather.Core.Text;
using static GlassWeather.Settings.Ui;

namespace GlassWeather.Settings.Pages;

internal sealed class AboutPage(SettingsContext ctx) : Page(ctx)
{
    // Attribution the licences and terms ask for, plus every keyless service the widget reads: Open-Meteo CC BY 4.0, its
    // place search GeoNames CC BY 4.0, OpenStreetMap ODbL.
    private static readonly (string Name, string Note, string Url)[] Credits =
    [
        ("Open-Meteo", "CC BY 4.0", "https://open-meteo.com"),
        ("GeoNames", "CC BY 4.0", "https://www.geonames.org"),
        ("OpenStreetMap", "© OpenStreetMap contributors · ODbL", "https://www.openstreetmap.org/copyright"),
        ("NOAA / NWS · Aviation Weather Center", "", "https://www.weather.gov"),
        ("DWD · Bright Sky", "", "https://brightsky.dev"),
        ("HKO", "", "https://www.hko.gov.hk"),
        ("WMO Severe Weather Information Centre · CAP", "", "https://severeweather.wmo.int"),
    ];

    // API platforms are listed only while the user has a key for one, in the wording each one's terms ask for
    // (OpenWeather: "Weather data provided by OpenWeather"; Tomorrow.io: "Powered by Tomorrow.io").
    private static readonly (string Id, string Name, string Note, string Url)[] Platforms =
    [
        ("qw", "QWeather", "", "https://www.qweather.com"),
        ("owm", "OpenWeather", "Weather data provided by OpenWeather", "https://openweathermap.org"),
        ("tio", "Tomorrow.io", "Powered by Tomorrow.io", "https://www.tomorrow.io"),
        ("wapi", "WeatherAPI.com", "Powered by WeatherAPI.com", "https://www.weatherapi.com"),
    ];

    private StackPanel? credits;
    private Button? updateButton;
    private CheckBox? autoUpdate;
    private readonly TextBlock updateStatus = StatusLine();
    private string updateState = "idle";
    private bool checkRequested;

    private const double AppIconSize = 44;

    protected override void Build(StackPanel page)
    {
        page.Children.Add(Title(Owner, Tr.T("page.about")));
        var g = Group(page, null);
        // the app icon beside the name and version
        var header = Add(g, new Grid());
        header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var icon = new Image { Width = AppIconSize, Height = AppIconSize, VerticalAlignment = VerticalAlignment.Center };
        icon.Source = SettingsTheme.AppIcon(Owner, AppIconSize);
        Put(header, icon, 0, new(0, 0, 14, 0));
        var head = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        Put(header, head, 1, new(0));
        var appTitle = new TextBlock { Text = "Glass Weather", FontSize = Ramp.Subtitle, FontWeight = FontWeights.SemiBold };
        ApplyOpticalFont(appTitle, Ramp.Subtitle);
        head.Children.Add(appTitle);
        head.Children.Add(Hint(Tr.T("about.version", ("v", CrashReport.AppVersion))));
        if (AppInstall.Kind != InstallKind.None)
        {
            // updates of the setup / portable copy: the widget checks and downloads (Updater), this row shows its state
            updateButton = new Button { Content = Tr.T("about.update.check") };
            updateButton.Click += async (_, _) => await Ctx.Safe(UpdateClicked);
            Add(g, Setting(Tr.T("about.update"), updateButton, updateStatus));
            autoUpdate = Toggle(Owner);
            autoUpdate.Click += async (_, _) => await Ctx.Safe(() => Ctx.Save(new { autoUpdate = autoUpdate.IsChecked == true }, render: false));
            Add(g, Setting(Tr.T("about.update.auto"), autoUpdate));
        }
        if (CrashReport.Read(Ctx.Config.Profile, DateTimeOffset.Now) is { Reported: false } crash) AddCrash(g, crash);
        Add(g, Wrap(Tr.T("about.capture"), Ramp.Body));

        credits = Group(page, Tr.T("about.group.data"));
    }

    // The last crash (Core/Storage/CrashReport): the row goes away once reported, and the same crash is not offered again.
    private void AddCrash(StackPanel group, CrashReport crash)
    {
        Grid? row = null;
        var note = Hint($"{crash.Time.ToLocalTime().ToString("d", Tr.Culture)} {Ctx.Units.TimeText(crash.Time.ToLocalTime())} · {crash.Error}");
        var report = new Button { Content = Tr.T("about.crash.report") };
        report.Click += async (_, _) => await Ctx.Safe(async () =>
        {
            if (!Ctx.Offscreen) Process.Start(new ProcessStartInfo(crash.IssueUrl(Tr.T("about.crash.question"))) { UseShellExecute = true })?.Dispose();
            CrashReport.MarkReported(Ctx.Config.Profile, crash);
            report.IsEnabled = false;   // no second one while the row fades
            if (row!.Parent is not Border line) return;
            await FadeOut(line);
            group.Children.Remove(line);
        });
        row = Add(group, Setting(Tr.T("about.crash"), report, note));
    }

    public override void Render()
    {
        RenderUpdate();
        if (credits == null) return;
        credits.Children.Clear();
        var shown = Credits.Select(c => (c.Name, c.Note, c.Url))
            .Concat(Platforms.Where(p => HasKey(p.Id)).Select(p => (p.Name, p.Note, p.Url)));
        foreach (var (name, note, url) in shown)
        {
            var label = Tr.Maybe("credit." + name) ?? name;
            Add(credits, Setting(label, null, Hint(note.Length > 0 ? [Run(note + " · "), Link(url.Replace("https://", ""), url)] : [Link(url.Replace("https://", ""), url)])));
        }
    }

    // <profile>\update.json, written by the widget: idle | checking | latest | ready (+ available) | failed
    private void RenderUpdate()
    {
        if (updateButton == null || autoUpdate == null) return;
        Quiet(() => autoUpdate.IsChecked = Cfg.Boolean("autoUpdate") != false);
        string? available = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Ctx.Config.Profile, "update.json")));
            updateState = doc.RootElement.Text("state") ?? "idle";
            available = doc.RootElement.Text("available");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { updateState = "idle"; }
        // "latest" and "failed" also come from the daily check: show them only as the answer to a click here
        var (text, brush) = updateState switch
        {
            "checking" => (Tr.T("about.update.checking"), "Fg2"),
            "ready" => (Tr.T("about.update.ready", ("v", available ?? "")), "Ok"),
            "notDownloaded" => (Tr.T("about.update.notDownloaded", ("v", available ?? "")), "Err"),
            "latest" when checkRequested => (Tr.T("about.update.latest"), "Ok"),
            "failed" when checkRequested => (Tr.T("about.update.failed"), "Err"),
            _ => ("", "Fg"),
        };
        Status(updateStatus, text, brush);
        var ready = updateState == "ready";
        updateButton.Content = ready ? Tr.T("about.update.restart") : Tr.T("about.update.check");
        if (ready) updateButton.Style = (Style)Owner.FindResource("PrimaryButton");
        else updateButton.ClearValue(FrameworkElement.StyleProperty);
        updateButton.IsEnabled = updateState != "checking";
    }

    private async Task UpdateClicked()
    {
        var profile = Ctx.Config.Profile;
        if (updateState == "ready")
        {
            // the widget hands the update to Velopack and exits; Velopack closes this window, updates and starts the widget.
            // With no widget running, starting it applies the downloaded update (VelopackApp.Run).
            if (!await WidgetChannel.SendAsync(profile, "--apply-update") && Installation.Root is { } root)
                Process.Start(new ProcessStartInfo(Path.Combine(root, "current", "GlassWeather.Widget.exe")) { UseShellExecute = false })?.Dispose();
            return;
        }
        checkRequested = true;
        if (await WidgetChannel.SendAsync(profile, "--check-update")) Status(updateStatus, Tr.T("about.update.checking"), "Fg2");
        else Status(updateStatus, Tr.T("about.update.failed"), "Err");
    }

    private bool HasKey(string id) => id == "qw" ? Cfg.Get("qweather").Flag("keyEnc") : Cfg.Get("apiKeys").Flag(id);
}
