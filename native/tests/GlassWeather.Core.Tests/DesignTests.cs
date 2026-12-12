using System.Text.RegularExpressions;
using GlassWeather.Core.Text;
using Xunit;

namespace GlassWeather.Core.Tests;

// design/typography.md and design/foundations.md: text sizes, colours and corner radii are named in one place per program (Widget/Design.cs,
// Settings/Design.cs, Settings/SettingsTheme.cs) and nowhere else, so the scales cannot drift apart again.
public sealed class DesignTests
{
    private static readonly string Src = FindSrc();

    private static string FindSrc()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "native", "GlassWeather.sln"))) return Path.Combine(dir.FullName, "native", "src");
        throw new DirectoryNotFoundException("native/src");
    }

    private static List<string> Scan(string project, string pattern, Regex rule, params string[] allowed)
    {
        var found = new List<string>();
        var sep = Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Src, project), pattern, SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}") && !allowed.Contains(Path.GetFileName(f))))
            foreach (var (line, i) in File.ReadLines(file).Select((l, i) => (l, i)))
            {
                var code = pattern == "*.cs" ? line.Split("//")[0] : line;
                if (rule.IsMatch(code)) found.Add($"{Path.GetFileName(file)}:{i + 1} {line.Trim()}");
            }
        return found;
    }

    [Fact]
    public void WidgetSizesAndColoursComeFromDesign()
    {
        // sizes are TextSize, so a bare number does not compile; what is left to catch is making new ones
        var rule = new Regex(@"new\s+(Color4|TextSize)\s*\(|CreateTextFormat\([^;]*,\s*[\d.]+f?\s*,\s*Tr\.");
        Assert.Empty(Scan("GlassWeather.Widget", "*.cs", rule, "Design.cs"));
    }

    [Fact]
    public void SettingsSizesComeFromDesign()
    {
        var code = new Regex(@"FontSize\s*=\s*[\d.]|CornerRadius\s*=\s*new|new\s+(TypeSize|CornerRadius)\s*\(");
        var colours = new Regex(@"Color\.From|Colors\.|new\s+SolidColorBrush|#[0-9A-Fa-f]{6}\b");
        var markup = new Regex(@"FontSize=""[\d.]|""FontSize""\s+Value=""[\d.]|CornerRadius=""[\d.]|""#[0-9A-Fa-f]{6,8}""");
        var found = Scan("GlassWeather.Settings", "*.cs", code, "Design.cs");
        found.AddRange(Scan("GlassWeather.Settings", "*.cs", colours, "SettingsTheme.cs"));
        found.AddRange(Scan("GlassWeather.Settings", "*.xaml", markup));
        Assert.Empty(found);
    }

    [Fact]
    public void FontNamesComeFromTypography()
    {
        var fontNames = new Regex(@"""[^""]*(Segoe UI|Segoe Fluent|Segoe MDL2|Microsoft YaHei|Microsoft JhengHei|Yu Gothic|Malgun Gothic)[^""]*""");
        var found = Scan("GlassWeather.Widget", "*.cs", fontNames);
        found.AddRange(Scan("GlassWeather.Settings", "*.cs", fontNames));
        Assert.Empty(found);
    }

    [Fact]
    public void OpticalFamilyAndFallbackChainsCoverAllLanguages()
    {
        Assert.Equal(UiFonts.Small, UiFonts.OpticalFamily(10));
        Assert.Equal(UiFonts.Small, UiFonts.OpticalFamily(12));
        Assert.Equal(UiFonts.Text, UiFonts.OpticalFamily(13));
        Assert.Equal(UiFonts.Text, UiFonts.OpticalFamily(14));
        Assert.Equal(UiFonts.Text, UiFonts.OpticalFamily(16));
        Assert.Equal(UiFonts.Display, UiFonts.OpticalFamily(20));
        Assert.Equal(UiFonts.Display, UiFonts.OpticalFamily(58));

        foreach (var lang in Languages.All)
        {
            Assert.Equal(4, lang.CjkFonts.Count);
            Assert.Equal(4, lang.CjkFonts.Distinct().Count());
            var stack = UiFonts.WpfStack(UiFonts.Text, lang);
            Assert.StartsWith($"{UiFonts.Text}, {UiFonts.FallbackLatin}, {lang.CjkFonts[0]}", stack);
        }
        Assert.Equal("Microsoft YaHei UI", Languages.Get("zh-Hans").CjkFonts[0]);
        Assert.Equal("Microsoft JhengHei UI", Languages.Get("zh-Hant").CjkFonts[0]);
        Assert.Equal("Yu Gothic UI", Languages.Get("ja").CjkFonts[0]);
        Assert.Equal("Malgun Gothic", Languages.Get("ko").CjkFonts[0]);
    }
}
