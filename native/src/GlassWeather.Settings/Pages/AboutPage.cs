using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using GlassWeather.Core.Text;
using static GlassWeather.Settings.Ui;

namespace GlassWeather.Settings.Pages;

internal sealed class AboutPage(SettingsContext ctx) : Page(ctx)
{
    // Attribution the licences ask for (Open-Meteo CC BY 4.0, OpenStreetMap ODbL), plus every service the widget reads.
    private static readonly (string Name, string Note, string Url)[] Credits =
    [
        ("Open-Meteo", "CC BY 4.0", "https://open-meteo.com"),
        ("OpenStreetMap", "© OpenStreetMap contributors · ODbL", "https://www.openstreetmap.org/copyright"),
        ("NOAA / NWS · Aviation Weather Center", "", "https://www.weather.gov"),
        ("DWD · Bright Sky", "", "https://brightsky.dev"),
        ("HKO", "", "https://www.hko.gov.hk"),
        ("QWeather", "", "https://www.qweather.com"),
        ("WMO Severe Weather Information Centre · CAP", "", "https://severeweather.wmo.int"),
    ];

    protected override void Build(StackPanel page)
    {
        page.Children.Add(Title(Owner, Tr.T("page.about")));
        var g = Group(page, null);
        var head = Add(g, new StackPanel());
        var appTitle = new TextBlock { Text = "Glass Weather", FontSize = Ramp.Subtitle, FontWeight = FontWeights.SemiBold };
        ApplyOpticalFont(appTitle, Ramp.Subtitle);
        head.Children.Add(appTitle);
        head.Children.Add(Hint(Tr.T("about.version", ("v", Version()))));
        Add(g, Setting(Tr.T("about.hotkey"), new TextBlock { Text = "Ctrl+Alt+W" }));
        Add(g, Wrap(Tr.T("about.capture"), Ramp.Body));

        g = Group(page, Tr.T("about.group.data"));
        foreach (var (name, note, url) in Credits)
        {
            var label = Tr.Maybe("credit." + name) ?? name;
            Add(g, Setting(label, null, Hint(note.Length > 0 ? [Run(note + " · "), Link(url.Replace("https://", ""), url)] : [Link(url.Replace("https://", ""), url)])));
        }
    }

    private static string Version()
    {
        var v = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = v.IndexOf('+');
        return plus > 0 ? v[..Math.Min(v.Length, plus + 8)] : v;
    }
}
