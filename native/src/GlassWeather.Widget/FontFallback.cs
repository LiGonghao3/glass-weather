using System.Runtime.InteropServices;
using System.Text;
using GlassWeather.Core.Text;
using Vortice.DirectWrite;

namespace GlassWeather.Widget;

/// <summary>
/// DirectWrite font selection and per-language fallback shared by the card and the context menu (design/foundations.md).
/// Picks the matching Segoe UI Variable optical master (falling back to Segoe UI on Windows 10), maps Kana/Hangul/Bopomofo
/// and Han ranges to modern CJK UI fonts, and keeps mixed-script strings (e.g. a Chinese alert in Japanese/Korean UI) in
/// one coherent typeface instead of mixing two fonts inside the same word.
/// </summary>
internal sealed class WidgetFonts : IDisposable
{
    private static readonly UnicodeRange[] KanaRanges =
    [
        new() { First = 0x3040, Last = 0x30FF },
        new() { First = 0x31F0, Last = 0x31FF },
        new() { First = 0xFF65, Last = 0xFF9F },
    ];
    private static readonly UnicodeRange[] HangulRanges =
    [
        new() { First = 0x1100, Last = 0x11FF },
        new() { First = 0x3130, Last = 0x318F },
        new() { First = 0xA960, Last = 0xA97F },
        new() { First = 0xAC00, Last = 0xD7AF },
        new() { First = 0xD7B0, Last = 0xD7FF },
    ];
    private static readonly UnicodeRange[] BopomofoRanges =
    [
        new() { First = 0x3100, Last = 0x312F },
        new() { First = 0x31A0, Last = 0x31BF },
    ];
    private static readonly UnicodeRange[] HanAndCjkRanges =
    [
        new() { First = 0x2E80, Last = 0x2FDF },
        new() { First = 0x3000, Last = 0x303F },
        new() { First = 0x3400, Last = 0x4DBF },
        new() { First = 0x4E00, Last = 0x9FFF },
        new() { First = 0xF900, Last = 0xFAFF },
        new() { First = 0xFE30, Last = 0xFE4F },
        new() { First = 0xFF00, Last = 0xFF64 },
        new() { First = 0xFFA0, Last = 0xFFEF },
        new() { First = 0x20000, Last = 0x2FA1F },
    ];
    private static readonly string[] HanCandidateLanguages = ["zh-Hans", "zh-Hant", "ja"];

    private readonly IDWriteFactory write;
    private readonly IDWriteFactory2? factory2;
    private readonly IDWriteFontCollection systemFonts;
    private readonly Dictionary<string, bool> installed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IDWriteFont?> regularFace = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IDWriteFontFallback?> fallbacks = new(StringComparer.Ordinal);

    public string IconFamily { get; }

    public WidgetFonts(IDWriteFactory write)
    {
        this.write = write;
        factory2 = write.QueryInterfaceOrNull<IDWriteFactory2>();
        systemFonts = write.GetSystemFontCollection(false);
        IconFamily = HasFont(UiFonts.Icons) ? UiFonts.Icons : UiFonts.IconsFallback;
    }

    public string PrimaryFamily(TextSize size)
    {
        var optical = UiFonts.OpticalFamily(size.Px);
        return HasFont(optical) ? optical : UiFonts.FallbackLatin;
    }

    /// <summary>
    /// Chooses the language fallback for one string: Kana -> ja, Hangul -> ko, and pure Han text that the current
    /// language's primary CJK font cannot fully cover -> the first CJK language whose font covers every Han character.
    /// </summary>
    public Language ResolveLanguage(string? text, Language ui)
    {
        if (string.IsNullOrEmpty(text)) return ui;
        var hasHigh = false;
        foreach (var ch in text) if (ch >= 0x1100) { hasHigh = true; break; }
        if (!hasHigh) return ui;

        var hasHan = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = (uint)rune.Value;
            if (IsKana(cp)) return Languages.Get("ja");
            if (IsHangul(cp)) return Languages.Get("ko");
            if (IsHan(cp)) hasHan = true;
        }
        if (!hasHan) return ui;

        if (CoversAllHan(ui.CjkFonts[0], text)) return ui;
        foreach (var code in HanCandidateLanguages)
        {
            var candidate = Languages.Get(code);
            if (candidate.Code != ui.Code && CoversAllHan(candidate.CjkFonts[0], text)) return candidate;
        }
        return ui;
    }

    public IDWriteTextFormat CreateFormat(TextSize size, FontWeight weight, Language language, bool wrap = false)
    {
        var format = write.CreateTextFormat(PrimaryFamily(size), null!, weight, FontStyle.Normal,
            FontStretch.Normal, size.Px, language.Culture);
        format.WordWrapping = wrap ? WordWrapping.Wrap : WordWrapping.NoWrap;
        if (FallbackFor(language) is { } fallback)
        {
            using var f1 = format.QueryInterfaceOrNull<IDWriteTextFormat1>();
            if (f1 != null) f1.FontFallback = fallback;
        }
        return format;
    }

    public IDWriteTextFormat CreateIconFormat(TextSize size) =>
        write.CreateTextFormat(IconFamily, null!, FontWeight.Normal, FontStyle.Normal,
            FontStretch.Normal, size.Px, Tr.Current.Culture);

    private bool HasFont(string family)
    {
        if (installed.TryGetValue(family, out var ok)) return ok;
        ok = systemFonts.FindFamilyName(family, out _);
        installed[family] = ok;
        return ok;
    }

    private bool CoversAllHan(string family, string text)
    {
        if (RegularFace(family) is not { } font) return false;
        foreach (var rune in text.EnumerateRunes())
        {
            var cp = (uint)rune.Value;
            if (IsHan(cp) && !font.HasCharacter(cp)) return false;
        }
        return true;
    }

    private IDWriteFont? RegularFace(string family)
    {
        if (regularFace.TryGetValue(family, out var cached)) return cached;
        IDWriteFont? face = null;
        if (systemFonts.FindFamilyName(family, out var index))
        {
            using var fontFamily = systemFonts.GetFontFamily(index);
            face = fontFamily.GetFirstMatchingFont(FontWeight.Normal, FontStretch.Normal, FontStyle.Normal);
        }
        regularFace[family] = face;
        return face;
    }

    private IDWriteFontFallback? FallbackFor(Language language)
    {
        if (fallbacks.TryGetValue(language.Code, out var cached)) return cached;
        if (factory2 == null) return fallbacks[language.Code] = null;

        using var builder = factory2.CreateFontFallbackBuilder();
        AddMapping(builder, KanaRanges, [UiFonts.Kana]);
        AddMapping(builder, HangulRanges, [UiFonts.Hangul]);
        AddMapping(builder, BopomofoRanges, [UiFonts.Bopomofo]);
        AddMapping(builder, HanAndCjkRanges, language.CjkFonts);
        using var systemFallback = factory2.SystemFontFallback;
        builder.AddMappings(systemFallback);
        var built = builder.CreateFontFallback();
        fallbacks[language.Code] = built;
        return built;
    }

    private unsafe void AddMapping(IDWriteFontFallbackBuilder builder, UnicodeRange[] ranges, IReadOnlyList<string> families)
    {
        var present = families.Where(HasFont).ToArray();
        if (present.Length == 0) return;
        var ptrs = new IntPtr[present.Length];
        try
        {
            for (var i = 0; i < present.Length; i++) ptrs[i] = Marshal.StringToHGlobalUni(present[i]);
            fixed (IntPtr* p = ptrs)
                builder.AddMapping(ranges, (uint)ranges.Length, (IntPtr)p, (uint)ptrs.Length, null, null, null, 1.0f);
        }
        finally
        {
            foreach (var ptr in ptrs) if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
        }
    }

    private static bool IsKana(uint cp) =>
        cp is (>= 0x3040 and <= 0x30FF) or (>= 0x31F0 and <= 0x31FF) or (>= 0xFF65 and <= 0xFF9F);

    private static bool IsHangul(uint cp) =>
        cp is (>= 0x1100 and <= 0x11FF) or (>= 0x3130 and <= 0x318F) or (>= 0xA960 and <= 0xA97F)
            or (>= 0xAC00 and <= 0xD7AF) or (>= 0xD7B0 and <= 0xD7FF);

    private static bool IsHan(uint cp) =>
        cp is (>= 0x3400 and <= 0x4DBF) or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF)
            or (>= 0x20000 and <= 0x2FA1F);

    public void Dispose()
    {
        foreach (var f in fallbacks.Values) f?.Dispose();
        foreach (var f in regularFace.Values) f?.Dispose();
        systemFonts.Dispose();
        factory2?.Dispose();
    }
}
