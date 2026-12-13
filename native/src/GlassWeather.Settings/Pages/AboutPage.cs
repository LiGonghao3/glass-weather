using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using GlassWeather.Core;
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
        head.Children.Add(Hint(Tr.T("about.version", ("v", Version()))));
        Add(g, Setting(Tr.T("about.hotkey"), new TextBlock { Text = "Ctrl+Alt+W" }));
        Add(g, Wrap(Tr.T("about.capture"), Ramp.Body));

        credits = Group(page, Tr.T("about.group.data"));
    }

    public override void Render()
    {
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

    private bool HasKey(string id) => id == "qw" ? Cfg.Get("qweather").Flag("keyEnc") : Cfg.Get("apiKeys").Flag(id);

    private static string Version()
    {
        var v = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = v.IndexOf('+');
        return plus > 0 ? v[..Math.Min(v.Length, plus + 8)] : v;
    }
}
