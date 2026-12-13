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
        ToggleKnob = new(7),
        SliderThumb = new(10),          // the 20 px slider disc            // the knob: round at 12 and 14 px, a pill when pressed (16 x 14)
        SliderTrack = new(2),           // half the slider track's height
        NavIndicator = new(1.5),        // half the selected-page bar's width
        FocusRing = new(7),             // the keyboard focus ring, 3 px outside a control (Control + 3)
        ScrollThumb = new(3);           // half the widened scroll thumb (6 px)
}

/// <summary>Motion (design/foundations.md section 3a). Skipped when Windows has animations turned off.</summary>
internal static class Motion
{
    /// <summary>A selection bar sliding to the new item (<see cref="SlidingIndicator"/>): the leading end moves at once
    /// over <see cref="SlideLead"/>, the trailing end starts <see cref="SlideTrailDelay"/> later and takes
    /// <see cref="SlideTrail"/>, so the bar stretches on the way.</summary>
    public static readonly TimeSpan SlideLead = TimeSpan.FromMilliseconds(280),
        SlideTrailDelay = TimeSpan.FromMilliseconds(50),
        SlideTrail = TimeSpan.FromMilliseconds(280);

    /// <summary>Rows sliding to their new places after a reorder (the locations list), on <see cref="FastOut"/>.</summary>
    public static readonly Duration Reorder = new(TimeSpan.FromMilliseconds(280));

    /// <summary>A deleted row (the locations list): it fades out over <see cref="RemoveFade"/>; its height closes over
    /// <see cref="RemoveClose"/>, starting <see cref="RemoveCloseDelay"/> in, so the fade reads before the gap shuts.</summary>
    public static readonly Duration RemoveFade = new(TimeSpan.FromMilliseconds(150)), RemoveClose = new(TimeSpan.FromMilliseconds(260));
    public static readonly TimeSpan RemoveCloseDelay = TimeSpan.FromMilliseconds(70);

    /// <summary>A button changing state (rest, hover, back): the fills cross-fade. Pressing is instant
    /// (<see cref="ButtonPress"/>), so the press shows on the same frame.</summary>
    public static readonly Duration ButtonFade = new(TimeSpan.FromMilliseconds(83)), ButtonPress = new(TimeSpan.Zero);

    /// <summary>The scroll thumb widening under the pointer, and the main scroll bar fading in and out
    /// (<see cref="ScrollIdle"/> after the last scroll).</summary>
    public static readonly Duration ScrollWiden = new(TimeSpan.FromMilliseconds(150)), ScrollFade = new(TimeSpan.FromMilliseconds(200));
    public static readonly TimeSpan ScrollIdle = TimeSpan.FromMilliseconds(1200);

    /// <summary>A page coming in after a navigation click: it rises <see cref="PageRise"/> px over
    /// <see cref="PageEnter"/> and fades in over <see cref="PageFade"/>.</summary>
    public static readonly Duration PageEnter = new(TimeSpan.FromMilliseconds(280)), PageFade = new(TimeSpan.FromMilliseconds(180));
    public const double PageRise = 16;

    /// <summary>An expander opening (the content slides open, the chevron turns over) and closing (shorter).</summary>
    public static readonly Duration Expand = new(TimeSpan.FromMilliseconds(280)), Collapse = new(TimeSpan.FromMilliseconds(200));

    /// <summary>A drop-down list opening: it drops 6 px into place and fades in.</summary>
    public static readonly Duration MenuDrop = new(TimeSpan.FromMilliseconds(200)), MenuFade = new(TimeSpan.FromMilliseconds(120));

    /// <summary>The confirmation dialog: the card settles from <see cref="DialogScale"/> over <see cref="DialogIn"/> while it
    /// and the dim fade in (<see cref="MenuFade"/>); closing fades both out over <see cref="DialogOut"/>.</summary>
    public static readonly Duration DialogIn = new(TimeSpan.FromMilliseconds(250)), DialogOut = new(TimeSpan.FromMilliseconds(120));
    public const double DialogScale = 1.05;

    /// <summary>A toggle switch's knob moving to the other end (shorter: it travels 20 px).</summary>
    public static readonly Duration Toggle = new(TimeSpan.FromMilliseconds(250));

    /// <summary><see cref="FastOut"/> for WPF animations.</summary>
    public static readonly System.Windows.Media.Animation.IEasingFunction FastOutEase = (FastOutEasing)new FastOutEasing().GetAsFrozen();

    private sealed class FastOutEasing : System.Windows.Media.Animation.EasingFunctionBase
    {
        public FastOutEasing() => EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn;   // EaseIn: EaseInCore is used as is
        protected override double EaseInCore(double normalizedTime) => FastOut(normalizedTime);
        protected override System.Windows.Freezable CreateInstanceCore() => new FastOutEasing();
    }

    /// <summary>Fast out, slow in: cubic-bezier(0.2, 0.8, 0.2, 1). About a fifth of the way in the first frame, so the bar
    /// leaves with the click without jumping, then a long settle. (0.1, 0.9, …) covered 40 % in one frame and read as a jump.</summary>
    public static double FastOut(double x) => CubicBezier(x, .2, .8, .2, 1);

    private static double CubicBezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        static double At(double t, double a, double b) => 3 * a * (1 - t) * (1 - t) * t + 3 * b * (1 - t) * t * t + t * t * t;
        double lo = 0, hi = 1, u = x;
        for (var i = 0; i < 30; i++)   // bisection on x(t); 30 steps is far below a pixel
        {
            u = (lo + hi) / 2;
            if (At(u, x1, x2) < x) lo = u; else hi = u;
        }
        return At(u, y1, y2);
    }
}
