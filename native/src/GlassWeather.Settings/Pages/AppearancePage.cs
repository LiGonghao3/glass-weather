using System.Windows.Controls;
using GlassWeather.Core;
using GlassWeather.Core.Text;
using static GlassWeather.Settings.Ui;

namespace GlassWeather.Settings.Pages;

internal sealed class AppearancePage(SettingsContext ctx) : Page(ctx)
{
    private static readonly (string Id, double Min, double Max, double Step, double Default)[] Glass =
    [
        ("blur", 0, 14, 0.5, 4), ("refraction", 0, 2, 0.05, 1), ("dispersion", 0, 0.4, 0.01, 0.14), ("tint", 0, 0.3, 0.01, 0.07), ("dark", 0, 0.8, 0.01, 0.35),
    ];

    private StackPanel? glass;
    private ComboBox? theme;

    protected override void Build(StackPanel page)
    {
        page.Children.Add(Title(Owner, Tr.T("page.appearance")));
        glass = Group(page, Tr.T("look.group.glass"));
        // the settings window's own light / dark mode (the widget is glass and follows the desktop)
        var window = Group(page, Tr.T("look.group.window"));
        theme = Select(("auto", Tr.T("look.theme.auto")), ("light", Tr.T("look.theme.light")), ("dark", Tr.T("look.theme.dark")));
        theme.SelectionChanged += async (_, _) => { if (!Ctx.Rendering && Value(theme) is { } v) await Ctx.Safe(() => Ctx.Save(new { settingsTheme = v })); };
        Add(window, Setting(Tr.T("look.theme"), theme));
    }

    // one row per slider, like every other setting; reset on a row of its own at the end, on the right
    public override void Render() => Quiet(() =>
    {
        if (glass == null) return;
        if (theme != null) Select(theme, Cfg.Text("settingsTheme") is "light" or "dark" ? Cfg.Text("settingsTheme")! : "auto");
        glass.Children.Clear();
        foreach (var (id, min, max, step, def) in Glass)
        {
            var key = id;
            var label = id switch
            {
                "blur" => Tr.T("look.blur"), "refraction" => Tr.T("look.refraction"), "dispersion" => Tr.T("look.dispersion"),
                "tint" => Tr.T("look.tint"), _ => Tr.T("look.dark"),
            };
            Add(glass, SliderSetting(Ctx, label, min, max, step, Cfg.Get("glass").Num(id) ?? def,
                v => Ctx.Save(new { glass = new Dictionary<string, double> { [key] = v } }, render: false)));
        }
        var reset = Btn(Tr.T("look.reset"), async () =>
        {
            await Ctx.Save(new { glass = Glass.ToDictionary(x => x.Id, x => x.Default) }, render: false);
            Render();
        });
        reset.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
        Add(glass, reset);
    });
}
