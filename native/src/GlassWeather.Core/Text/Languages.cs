using System.Globalization;
using System.Runtime.InteropServices;

namespace GlassWeather.Core.Text;

/// <summary>A supported interface language (docs/settings-i18n.md section 5).</summary>
/// <param name="Code">Key in config (`language`) and the strings file name.</param>
/// <param name="Name">The language's own name, shown in the language list.</param>
/// <param name="Culture">Culture for numbers, dates and DirectWrite / WPF text.</param>
/// <param name="CjkFonts">Ordered CJK UI fallback fonts after Segoe UI, so Han characters take this language's glyph shapes and foreign CJK still falls back to clean UI fonts.</param>
public sealed record Language(string Code, string Name, string Culture, IReadOnlyList<string> CjkFonts)
{
    public string Fonts => string.Join(", ", CjkFonts);
}

public static class Languages
{
    public const string Auto = "auto";

    public static IReadOnlyList<Language> All { get; } =
    [
        new("zh-Hans", "简体中文", "zh-CN", ["Microsoft YaHei UI", "Microsoft JhengHei UI", "Yu Gothic UI", "Malgun Gothic"]),
        new("zh-Hant", "繁體中文", "zh-TW", ["Microsoft JhengHei UI", "Microsoft YaHei UI", "Yu Gothic UI", "Malgun Gothic"]),
        new("en", "English", "en-US", ["Microsoft YaHei UI", "Yu Gothic UI", "Microsoft JhengHei UI", "Malgun Gothic"]),
        new("ja", "日本語", "ja-JP", ["Yu Gothic UI", "Microsoft YaHei UI", "Microsoft JhengHei UI", "Malgun Gothic"]),
        new("ko", "한국어", "ko-KR", ["Malgun Gothic", "Microsoft YaHei UI", "Yu Gothic UI", "Microsoft JhengHei UI"]),
        new("de", "Deutsch", "de-DE", ["Microsoft YaHei UI", "Yu Gothic UI", "Microsoft JhengHei UI", "Malgun Gothic"]),
        new("fr", "Français", "fr-FR", ["Microsoft YaHei UI", "Yu Gothic UI", "Microsoft JhengHei UI", "Malgun Gothic"]),
        new("es", "Español", "es-ES", ["Microsoft YaHei UI", "Yu Gothic UI", "Microsoft JhengHei UI", "Malgun Gothic"]),
    ];

    public static Language Get(string code) => All.FirstOrDefault(l => l.Code == code) ?? All[2];

    /// <summary>The language for a config value: a supported code as is, anything else (auto, unknown) from Windows.</summary>
    public static Language Resolve(string? setting) =>
        All.FirstOrDefault(l => l.Code == setting) ?? Detect(PreferredUiLanguages());

    /// <summary>First match in the user's preferred display languages; English when none is supported.</summary>
    public static Language Detect(IEnumerable<string> preferred)
    {
        foreach (var tag in preferred)
            if (Match(tag) is { } l) return l;
        return Get("en");
    }

    internal static Language? Match(string tag)
    {
        var t = tag.Trim().Replace('_', '-').ToLowerInvariant();
        if (t.Length < 2) return null;
        if (t == "zh" || t.StartsWith("zh-", StringComparison.Ordinal))
            return Get(t.Contains("-hant", StringComparison.Ordinal) || t is "zh-tw" or "zh-hk" or "zh-mo" ? "zh-Hant" : "zh-Hans");
        var primary = t.Split('-')[0];
        return All.FirstOrDefault(l => l.Code == primary);
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserPreferredUILanguages(uint flags, out uint count, char[]? buffer, ref uint size);

    public static IReadOnlyList<string> PreferredUiLanguages()
    {
        const uint MUI_LANGUAGE_NAME = 0x8;
        try
        {
            uint size = 0;
            if (OperatingSystem.IsWindows() && GetUserPreferredUILanguages(MUI_LANGUAGE_NAME, out _, null, ref size) && size > 0)
            {
                var buffer = new char[size];
                if (GetUserPreferredUILanguages(MUI_LANGUAGE_NAME, out _, buffer, ref size))
                    return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return [CultureInfo.CurrentUICulture.Name];
    }
}

/// <summary>The language place search asks for: results are shown, so they follow the interface (docs/settings-i18n.md 5.5).
/// Weather requests stay as they are: their text is not shown, and a cached forecast must not depend on the language.</summary>
public static class RequestLanguage
{
    /// <summary>HTTP Accept-Language for Nominatim.</summary>
    public static string Accept(string code) => code switch
    {
        "zh-Hans" => "zh-CN,zh,en", "zh-Hant" => "zh-TW,zh-Hant,zh,en", "en" => "en", _ => code + ",en"
    };

    /// <summary>QWeather `lang` (it has zh and zh-hant).</summary>
    public static string QWeather(string code) => code switch { "zh-Hans" => "zh", "zh-Hant" => "zh-hant", _ => code };

    /// <summary>Open-Meteo geocoding `language` (one Chinese).</summary>
    public static string OpenMeteo(string code) => code.StartsWith("zh", StringComparison.Ordinal) ? "zh" : code;

    /// <summary>Photon `lang`: only de, en, fr exist; Spanish falls back to en (Latin script), others null (local names).</summary>
    public static string? Photon(string code) => code is "de" or "en" or "fr" ? code : code == "es" ? "en" : null;
}
