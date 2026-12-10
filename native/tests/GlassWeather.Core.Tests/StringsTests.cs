using System.Text.Json;
using System.Text.RegularExpressions;
using GlassWeather.Core.Text;
using Xunit;

namespace GlassWeather.Core.Tests;

// docs/settings-i18n.md 5.6: every language has exactly the keys of Simplified Chinese with the same placeholders, every key
// the code asks for exists, and the interface code no longer carries Chinese text of its own.
[Collection("Tr")]
public sealed class StringsTests
{
    private static readonly string Src = FindSrc();
    private static readonly Regex Placeholder = new(@"\{(\w+)\}");
    private static readonly Regex KeyUse = new(@"Tr\.(T|Plural|Maybe)\(""([^""]+)""");
    private static readonly Regex Literal = new(@"@?""(?:[^""\\\n]|\\.)*""");
    private static readonly Regex Cjk = new(@"[぀-ヿ㐀-鿿가-힯]");

    // Chinese that is data, not interface text: patterns that read Chinese warning titles, and the AQI word the compact card drops
    private static readonly HashSet<string> DataLiterals =
    [
        "\"(?<=色)(预警|預警|警告)(信号|信號)?$\"", "\"污染\"", "\"县\"", "\"区\"", "\"市\"", "\"旗\"", "\"天气\"",
    ];

    private static string FindSrc()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "native", "GlassWeather.sln"))) return Path.Combine(dir.FullName, "native", "src");
        throw new DirectoryNotFoundException("native/src");
    }

    private static Dictionary<string, string> Load(string code)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Src, "GlassWeather.Core", "Text", "strings", code + ".json")));
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
    }

    private static string[] Holes(string text) => Placeholder.Matches(text).Select(m => m.Groups[1].Value).Distinct().Order().ToArray();

    public static TheoryData<string> Codes => [.. Languages.All.Select(l => l.Code)
        .Where(c => File.Exists(Path.Combine(Src, "GlassWeather.Core", "Text", "strings", c + ".json")))];

    [Theory]
    [MemberData(nameof(Codes))]
    public void SameKeysAndPlaceholdersAsSource(string code)
    {
        var source = Load("zh-Hans");
        var table = Load(code);
        Assert.Empty(source.Keys.Except(table.Keys));
        Assert.Empty(table.Keys.Except(source.Keys));
        // a translation keeps every placeholder of the source and may use the extra ones the code also passes (English shows
        // which: "Until {mon} {day}, {time}" where Chinese needs no month)
        var english = Load("en");
        foreach (var (key, text) in source)
        {
            var mine = Holes(table[key]);
            Assert.True(Holes(text).All(mine.Contains), $"{code} {key} drops a placeholder: {table[key]}");
            Assert.True(mine.All(h => Holes(text).Contains(h) || Holes(english[key]).Contains(h)), $"{code} {key} uses an unknown placeholder: {table[key]}");
        }
        Assert.All(table, p => Assert.False(string.IsNullOrWhiteSpace(p.Value) && p.Key != "card.aqi.separator", $"{code} {p.Key} is empty"));
    }

    [Fact]
    public void EmbeddedTablesMatchTheFiles()
    {
        foreach (var code in Codes) Assert.Equal(Load(code).Count, Tr.Table(code).Count);
    }

    [Fact]
    public void EveryKeyTheCodeUsesExists()
    {
        var source = Load("zh-Hans");
        var missing = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Src, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            foreach (Match m in KeyUse.Matches(File.ReadAllText(file)))
            {
                var key = m.Groups[2].Value;
                if (key.EndsWith('.')) continue;   // a prefix completed at run time ("src." + id)
                var ok = m.Groups[1].Value == "Plural" ? source.ContainsKey(key + ".other") : source.ContainsKey(key);
                if (!ok) missing.Add($"{Path.GetFileName(file)}: {key}");
            }
        Assert.Empty(missing);
    }

    [Fact]
    public void NoUnusedKeys()
    {
        var source = Load("zh-Hans");
        var used = new HashSet<string>(StringComparer.Ordinal);
        var prefixes = new HashSet<string>(StringComparer.Ordinal)
        {
            "wx.", "src.", "src.short.", "place.kind.", "alert.type.", "alert.level.",
            "coverage.", "credit.", "aqi.", "err.", "unit.name.", "unit.short.",
            "unit.wind.", "unit.pressure.", "unit.distance.", "wind.", "uv.",
        };
        foreach (var file in Directory.EnumerateFiles(Src, "*.cs", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
            foreach (Match m in KeyUse.Matches(File.ReadAllText(file)))
            {
                var key = m.Groups[2].Value;
                if (key.EndsWith('.')) prefixes.Add(key);
                else if (m.Groups[1].Value == "Plural") { used.Add(key + ".one"); used.Add(key + ".other"); }
                else used.Add(key);
            }
        var unused = source.Keys.Where(k => !used.Contains(k) && !prefixes.Any(p => k.StartsWith(p, StringComparison.Ordinal))).ToArray();
        Assert.Empty(unused);
    }

    [Fact]
    public void InterfaceCodeHasNoChineseText()
    {
        var found = new List<string>();
        foreach (var project in new[] { "GlassWeather.Settings", "GlassWeather.Widget" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Src, project), "*.cs", SearchOption.AllDirectories)
                         .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
                foreach (var (line, i) in File.ReadLines(file).Select((l, i) => (l, i)))
                {
                    var code = line.Split("//")[0];
                    foreach (Match m in Literal.Matches(code))
                        if (Cjk.IsMatch(m.Value) && !DataLiterals.Contains(m.Value)) found.Add($"{Path.GetFileName(file)}:{i + 1} {m.Value}");
                    foreach (Match m in Regex.Matches(code, @"'(.)'"))
                        if (Cjk.IsMatch(m.Value) && !DataLiterals.Contains($"\"{m.Groups[1].Value}\"")) found.Add($"{Path.GetFileName(file)}:{i + 1} {m.Value}");
                }
        Assert.Empty(found);
    }
}

[Collection("Tr")]
public sealed class LanguageTests
{
    [Theory]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("zh-SG", "zh-Hans")]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-HK", "zh-Hant")]
    [InlineData("zh-Hant-MO", "zh-Hant")]
    [InlineData("en-GB", "en")]
    [InlineData("ja-JP", "ja")]
    [InlineData("de-AT", "de")]
    [InlineData("fr-CA", "fr")]
    [InlineData("es-MX", "es")]
    [InlineData("ko-KR", "ko")]
    public void MatchesWindowsLanguageTags(string tag, string code) => Assert.Equal(code, Languages.Detect([tag]).Code);

    [Fact]
    public void FirstSupportedPreferenceWinsAndEnglishIsTheLastResort()
    {
        Assert.Equal("de", Languages.Detect(["nl-NL", "de-DE", "en-US"]).Code);
        Assert.Equal("en", Languages.Detect(["nl-NL", "pt-BR"]).Code);
    }

    [Fact]
    public void ConfigValueOverridesDetection()
    {
        Assert.Equal("ja", Languages.Resolve("ja").Code);
        Assert.Contains(Languages.Resolve("auto"), Languages.All);
        Assert.Contains(Languages.Resolve("xx"), Languages.All);
    }

    [Fact]
    public void PluralFormsFollowTheLanguage()
    {
        Assert.Equal("one", Tr.PluralForm("en", 1));
        Assert.Equal("other", Tr.PluralForm("en", 0));
        Assert.Equal("one", Tr.PluralForm("fr", 0));
        Assert.Equal("other", Tr.PluralForm("fr", 2));
        Assert.Equal("other", Tr.PluralForm("ja", 1));
    }

    [Fact]
    public void LooksUpFillsAndFallsBack()
    {
        var before = Tr.Current.Code;
        try
        {
            Tr.Use("en");
            Assert.Equal("Added Home", Tr.T("loc.added", ("name", "Home")));
            Assert.Equal("5 sources", Tr.Plural("src.count", 5));
            Assert.Equal("1 source", Tr.Plural("src.count", 1));
            Assert.Equal("no.such.key", Tr.T("no.such.key"));
            Assert.Null(Tr.Maybe("no.such.key"));
            Tr.Use("zh-Hans");
            Assert.Equal("已添加：家", Tr.T("loc.added", ("name", "家")));
            Tr.Use("de");
            Assert.Equal("12,5", Tr.Num(12.5, 1));
        }
        finally { Tr.Use(before); }
    }
}

public sealed class UnitsTests
{
    [Theory]
    [InlineData("US", "f", "mph", "inhg")]
    [InlineData("GB", "c", "mph", "hpa")]
    [InlineData("CN", "c", "bft", "hpa")]
    [InlineData("TW", "c", "bft", "hpa")]
    [InlineData("DE", "c", "kmh", "hpa")]
    [InlineData("JP", "c", "kmh", "hpa")]
    public void AutoFollowsTheRegion(string region, string temp, string wind, string pressure) =>
        Assert.Equal(new Units(temp, wind, pressure), Units.ForRegion(region));

    [Fact]
    public void ConfigOverridesAutoAndIgnoresUnknownValues()
    {
        using var doc = JsonDocument.Parse("""{ "temp": "f", "wind": "auto", "pressure": "bogus" }""");
        Assert.Equal(new Units("f", "kmh", "hpa"), Units.From(doc.RootElement, "DE"));
    }

    [Fact]
    public void Conversions()
    {
        var u = new Units("f", "mph", "inhg");
        Assert.Equal(212, u.TempValue(100), 6);
        Assert.Equal(-40, u.TempValue(-40), 6);
        Assert.Equal(1.8, u.TempDelta(1), 6);
        Assert.Equal(62.137, u.WindValue(100), 3);
        Assert.Equal(29.92, u.PressureValue(1013.25), 2);
        Assert.Equal("mi", u.Distance);
        Assert.Equal(27.778, new Units("c", "ms", "hpa").WindValue(100), 3);
        Assert.Equal(54, Math.Round(new Units("c", "kn", "hpa").WindValue(100)));
        Assert.Equal(760, Math.Round(new Units("c", "kmh", "mmhg").PressureValue(1013.25)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5.9, 1)]
    [InlineData(12, 3)]
    [InlineData(61.9, 7)]
    [InlineData(120, 12)]
    public void BeaufortMatchesTheEngine(double kmh, int force) => Assert.Equal(force, Units.BeaufortOf(kmh));
}
