using System.Windows;
using GlassWeather.Core.Text;

namespace GlassWeather.Settings;

// design/typography.md (sizes) and design/foundations.md (radii). Every text size and corner radius of the settings window is named here (colours are in
// SettingsTheme.cs); pages, Ui.cs and SettingsTheme.xaml only refer to these (StringsTests.SettingsSizesComeFromDesign).

/// <summary>A text size. A struct rather than a double, so the helpers in Ui.cs cannot be handed a bare number.</summary>
internal readonly record struct TypeSize(double Px)
{
    public static implicit operator double(TypeSize s) => s.Px;
}

/// <summary>The Windows 11 type ramp (shared with the widget's context menu through <see cref="FluentType"/>).</summary>
internal static class Ramp
{
    public static readonly TypeSize
        Caption = new(FluentType.Caption),   // hints, field names, status lines, tables, chips
        Body = new(FluentType.Body),         // everything else; SemiBold for group titles
        Subtitle = new(FluentType.Subtitle), // dialog titles, the app name on the about page
        Title = new(FluentType.Title),       // page titles
        Icon = new(FluentType.Icon),         // icon glyphs and the ★
        IconSmall = new(FluentType.IconSmall);
}

/// <summary>Corner radii, after Windows 11: controls 4, cards and anything floating 8; tracks are fully round.</summary>
internal static class Radii
{
    public static readonly CornerRadius
        Control = new(4),               // buttons, inputs, drop-downs and their items, navigation items, chips, check boxes
        ControlTop = new(4, 4, 0, 0),   // tabs
        ControlLeft = new(4, 0, 0, 4),  // the filled part of a share bar
        Card = new(8),                  // setting groups, row buttons, the banner, drop-down popups, the confirmation dialog
        ToggleTrack = new(10),          // half the toggle's height
        SliderTrack = new(2),           // half the slider track's height
        NavIndicator = new(1.5);        // half the selected-page bar's width
}

/// <summary>Motion (design/foundations.md). Skipped when Windows has animations turned off.</summary>
internal static class Motion
{
    /// <summary>The selected-page bar sliding to the new page: the leading end goes first and the bar stretches on the
    /// way, then settles at its own length (like the Windows 11 navigation view).</summary>
    public static readonly TimeSpan NavIndicator = TimeSpan.FromMilliseconds(300);

    /// <summary>Share of the distance each end has covered halfway through: the leading end 3/4, the trailing end 1/4.</summary>
    public const double NavLead = .75, NavTrail = .25;
}
