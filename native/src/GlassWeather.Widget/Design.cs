using GlassWeather.Core;
using GlassWeather.Core.Text;
using Vortice.Mathematics;

namespace GlassWeather.Widget;

// design/typography.md (sizes) and design/foundations.md (colours). Every text size and colour the widget draws with is named in this file; the rest of the widget
// only refers to these names (StringsTests.WidgetSizesAndColoursComeFromDesign).

/// <summary>A text size in device-independent pixels. A struct rather than a float, so a bare number cannot be passed
/// where a size is expected: every size has to come from <see cref="CardType"/> or <see cref="MenuType"/>.</summary>
internal readonly record struct TextSize(float Px);

/// <summary>Type ramp of the card on the glass: a display pair for the temperature, then five steps one pixel apart.</summary>
internal static class CardType
{
    public static readonly TextSize
        Display = new(58),      // current temperature
        DisplayUnit = new(34),  // the ° after it
        Title = new(16),        // place name, empty-state titles, detail tile values
        Body = new(13),         // condition, alert titles, hourly and daily temperatures
        Callout = new(12),      // nowcast line, compact metric values, empty-state text, toast
        Caption = new(11),      // block headings, tags, alert time and issuer, hours, source footer
        Small = new(10);        // metric names and notes, units, chart axis, precipitation chances
    public const float DisplayTracking = -2, HeadingTracking = .3f;

    /// <summary>Han, kana and hangul blur below 11 px at 100 % scaling, where Latin at 10 px stays crisp.</summary>
    public static readonly TextSize CjkMinimum = Caption;

    /// <summary>The size a string is drawn at: <paramref name="size"/>, raised to <see cref="CjkMinimum"/> when the
    /// string contains CJK characters.</summary>
    public static TextSize For(TextSize size, string text)
    {
        if (size.Px >= CjkMinimum.Px) return size;
        foreach (var ch in text)
            if ((int)ch is >= 0x1100 and <= 0x11FF or >= 0x2E80 and <= 0x9FFF or >= 0xAC00 and <= 0xD7AF or >= 0xF900 and <= 0xFAFF)
                return CjkMinimum;
        return size;
    }
}

/// <summary>The context menu follows the system ramp, like the settings window.</summary>
internal static class MenuType
{
    public static readonly TextSize Body = new((float)FluentType.Body), Caption = new((float)FluentType.Caption),
        Icon = new((float)FluentType.Icon), IconSmall = new((float)FluentType.IconSmall);
}

internal static class Palette
{
    public static readonly Color4 Transparent = new(0, 0, 0, 0);

    // ---- text and fills on the glass: white, layered by opacity
    public static readonly Color4 White = Rgb(0xffffff), Fg2 = Rgb(0xffffff, .72f), Fg3 = Rgb(0xffffff, .5f);
    public static readonly Color4 Chip = Rgb(0xffffff, .14f), ChipHover = Rgb(0xffffff, .24f), DotTrack = Rgb(0xffffff, .12f);
    public static readonly Color4 Hairline = Rgb(0xffffff, .16f), BlockFill = Rgb(0xffffff, .08f), BlockEdge = Rgb(0xffffff, .10f);
    public static readonly Color4 Shadow = Rgb(0, .22f), KnobShadow = Rgb(0, .25f), ToastFill = Rgb(0, .45f);
    // ---- meaning
    public static readonly Color4 Blue = Rgb(0x8fd0ff), BlueDeep = Rgb(0x3b9dff), Error = Rgb(0xffb4a8), TagFill = Rgb(0xff9f0a, .35f);

    // ---- hues of the data scales (temperature, air quality, warning level)
    private const uint Red = 0xff453a, Orange = 0xff9f0a, Yellow = 0xffd60a, Green = 0x4cd964, Mint = 0x64d2a0,
        Cyan = 0x5ac8fa, Indigo = 0x5e5ce6, Purple = 0xbf5af2, Maroon = 0xa2324a, Gray = 0x8e8e93, Accent = 0x3b9dff;
    private static readonly (int Temperature, uint Color)[] TemperatureStops =
        [(-10, Indigo), (0, Cyan), (12, Mint), (20, Yellow), (28, Orange), (36, Red)];

    public static Color4 Fade(Color4 c, float alpha) => new(c.R, c.G, c.B, c.A * alpha);

    public static Color4 TemperatureColor(double t)
    {
        if (t <= TemperatureStops[0].Temperature) return Rgb(TemperatureStops[0].Color);
        for (var i = 1; i < TemperatureStops.Length; i++)
        {
            var (lo, a) = TemperatureStops[i - 1];
            var (hi, b) = TemperatureStops[i];
            if (t > hi) continue;
            var k = (t - lo) / (hi - lo);
            uint Channel(int shift) => (uint)WeatherJson.Round(((a >> shift) & 255) * (1 - k) + ((b >> shift) & 255) * k);
            return Rgb((Channel(16) << 16) | (Channel(8) << 8) | Channel(0));
        }
        return Rgb(TemperatureStops[^1].Color);
    }

    public static Color4 Aqi(double? aqi) => Rgb(aqi switch
    {
        null => Gray, <= 50 => Green, <= 100 => Yellow, <= 150 => Orange, <= 200 => Red, <= 300 => Purple, _ => Maroon
    });

    public static Color4 WarningColor(string? level, float alpha = 1) => Rgb(level switch
    {
        "red" => Red, "orange" => Orange, "yellow" => Yellow, "blue" => Accent, _ => Gray
    }, alpha);

    /// <summary>The context menu: system-like colours for light and dark mode. The accent matches the settings window.</summary>
    public static class Menu
    {
        public static Color4 Fg(bool dark) => dark ? Rgb(0xffffff) : Rgb(0x1b1b1b);
        public static Color4 Fg2(bool dark) => dark ? Rgb(0xffffff, .62f) : Rgb(0, .55f);
        public static Color4 Disabled(bool dark) => dark ? Rgb(0xffffff, .36f) : Rgb(0, .36f);
        public static Color4 HotFill(bool dark) => dark ? Rgb(0xffffff, .08f) : Rgb(0, .055f);
        public static Color4 Line(bool dark) => dark ? Rgb(0xffffff, .09f) : Rgb(0, .08f);
        public static Color4 Surface(bool dark) => dark ? Rgb(0x2b2b2b) : Rgb(0xf9f9f9);
        public static Color4 Accent(bool dark) => dark ? Rgb(0x4ca2ff) : Rgb(0x0a66d8);
        public static Color4 OnAccent => White;
    }

    private static Color4 Rgb(uint rgb, float alpha = 1) =>
        new(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, alpha);
}
