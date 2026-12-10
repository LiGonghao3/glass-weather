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

    private readonly StackPanel sliders = new();

    protected override void Build(StackPanel page)
    {
        page.Children.Add(Title(Owner, Tr.T("page.appearance")));
        var g = Group(page, Tr.T("look.group.glass"));
        var body = Add(g, new StackPanel());
        body.Children.Add(sliders);
        body.Children.Add(Row(Btn(Tr.T("look.reset"), async () =>
        {
            await Ctx.Save(new { glass = Glass.ToDictionary(x => x.Id, x => x.Default) }, render: false);
            Render();
        })));
    }

    public override void Render() => Quiet(() =>
    {
        sliders.Children.Clear();
        foreach (var (id, min, max, step, def) in Glass)
        {
            var key = id;
            var label = id switch
            {
                "blur" => Tr.T("look.blur"), "refraction" => Tr.T("look.refraction"), "dispersion" => Tr.T("look.dispersion"),
                "tint" => Tr.T("look.tint"), _ => Tr.T("look.dark"),
            };
            sliders.Children.Add(SliderRow(Ctx, label, min, max, step, Cfg.Get("glass").Num(id) ?? def,
                v => Ctx.Save(new { glass = new Dictionary<string, double> { [key] = v } }, render: false)));
        }
    });
}
