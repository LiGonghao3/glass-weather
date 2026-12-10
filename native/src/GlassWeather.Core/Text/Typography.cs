namespace GlassWeather.Core.Text;

/// <summary>
/// The Windows 11 type ramp (design/foundations.md), shared by the settings window and the widget's context menu so
/// both read like system UI. Sizes are device-independent pixels. The card on the glass has its own ramp (Widget CardType).
/// </summary>
public static class FluentType
{
    public const double Caption = 12, Body = 14, Subtitle = 20, Title = 28;
    /// <summary>Icon glyphs (Segoe Fluent Icons): the usual size, and the one inside small buttons and check marks.</summary>
    public const double Icon = 16, IconSmall = 14;
}

/// <summary>
/// Built-in Windows font families and optical-size mapping (design/foundations.md section 1). Every font name used by
/// the widget and settings window comes from here or <see cref="Languages"/>.
/// </summary>
public static class UiFonts
{
    public const string
        Small = "Segoe UI Variable Small",
        Text = "Segoe UI Variable Text",
        Display = "Segoe UI Variable Display",
        FallbackLatin = "Segoe UI",
        Kana = "Yu Gothic UI",
        Hangul = "Malgun Gothic",
        Bopomofo = "Microsoft JhengHei UI",
        Icons = "Segoe Fluent Icons",
        IconsFallback = "Segoe MDL2 Assets",
        IconStack = "Segoe Fluent Icons, Segoe MDL2 Assets";

    /// <summary>Segoe UI Variable optical master for a given pixel size: Small (&lt;= 12), Text (13–19), Display (&gt;= 20).</summary>
    public static string OpticalFamily(double px) => px <= 12 ? Small : px < 20 ? Text : Display;

    /// <summary>WPF composite FontFamily string for one optical master and one language.</summary>
    public static string WpfStack(string opticalFamily, Language language) =>
        $"{opticalFamily}, {FallbackLatin}, {language.Fonts}";
}
