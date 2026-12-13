using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GlassWeather.Settings;

// Colours of src/settings/settings.css (the :root variables and the prefers-color-scheme: dark override) and the
// window backdrop: the Electron settings window used backgroundMaterial 'mica' with semi-transparent cards on top.
internal static class SettingsTheme
{
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi")] private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);
    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int Left, Right, Top, Bottom; }

    /// <summary>Whether the settings window is dark: its own setting (settingsTheme: auto / light / dark), auto following
    /// the Windows app mode.</summary>
    public static bool IsDark(string? mode) => mode switch { "dark" => true, "light" => false, _ => Dark };

    /// <summary>Light or dark title bar and Mica for the window (also when it changes while the window is open).</summary>
    public static void UseDarkFrame(Window window, bool dark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0) return;
        var value = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref value, sizeof(int));
    }

    public static bool Dark => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "AppsUseLightTheme", 1) is 0;

    private static Color Rgba(byte r, byte g, byte b, double a) => Color.FromArgb((byte)Math.Round(a * 255), r, g, b);
    private static Color Hex(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    // The Windows 11 elevation border: the brush runs over the bottom 3 px (flipped, so it is measured from the bottom
    // whatever the height); the last px is the bottom colour, the rest of the edge the top colour.
    private static LinearGradientBrush Edge(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute, StartPoint = new(0, 0), EndPoint = new(0, 3),
            RelativeTransform = new ScaleTransform(1, -1, .5, .5),
            GradientStops = { new(bottom, .33), new(top, 1) },
        };
        brush.Freeze();
        return brush;
    }

    public static void Apply(ResourceDictionary resources, bool dark)
    {
        var colors = dark
            ? new Dictionary<string, Color>
            {
                ["Card"] = Rgba(255, 255, 255, .05), ["Line"] = Rgba(255, 255, 255, .08), ["Fg"] = Hex(0xf2f2f5), ["Fg2"] = Hex(0xa4a7ae),
                ["Accent"] = Hex(0x4ca2ff), ["AccentFg"] = Hex(0x06121f), ["Input"] = Rgba(255, 255, 255, .06), ["Hover"] = Rgba(255, 255, 255, .06),
                ["Ok"] = Hex(0x5fd38a), ["Err"] = Hex(0xff8a78), ["Warn"] = Hex(0xffb648), ["Fallback"] = Hex(0x202020),
                ["Menu"] = Hex(0x2c2c2c), ["CheckOff"] = Rgba(255, 255, 255, .06), ["CheckEdge"] = Hex(0x9a9a9a), ["TrackOff"] = Hex(0x4a4a4a),
                ["Placeholder"] = Rgba(242, 242, 245, .45),
            }
            : new Dictionary<string, Color>
            {
                ["Card"] = Rgba(255, 255, 255, .62), ["Line"] = Rgba(0, 0, 0, .08), ["Fg"] = Hex(0x1b1b1f), ["Fg2"] = Hex(0x5c5f66),
                ["Accent"] = Hex(0x0a66d8), ["AccentFg"] = Hex(0xffffff), ["Input"] = Rgba(255, 255, 255, .85), ["Hover"] = Rgba(0, 0, 0, .05),
                ["Ok"] = Hex(0x128a3a), ["Err"] = Hex(0xc4321f), ["Warn"] = Hex(0xb26a00), ["Fallback"] = Hex(0xf3f3f3),
                ["Menu"] = Hex(0xf9f9f9), ["CheckOff"] = Hex(0xffffff), ["CheckEdge"] = Hex(0x767676), ["TrackOff"] = Hex(0xdcdcdc),
                ["Placeholder"] = Rgba(27, 27, 31, .45),
            };
        // inputs (text, password, the drop-down box): the bottom line, and the fill under the pointer and while typing
        colors["InputBottom"] = dark ? Rgba(255, 255, 255, .35) : Rgba(0, 0, 0, .25);
        colors["InputHover"] = dark ? Rgba(255, 255, 255, .085) : Rgba(249, 249, 249, .7);
        colors["InputFocus"] = dark ? Rgba(30, 30, 30, .7) : Hex(0xffffff);
        // slider thumb (Windows 11): a disc in the control fill with a hairline edge, the accent dot inside
        colors["SliderKnob"] = dark ? Hex(0x454545) : Hex(0xffffff);
        colors["SliderKnobEdge"] = dark ? Rgba(255, 255, 255, .09) : Rgba(0, 0, 0, .1);
        colors["MenuLine"] = colors["Line"];
        colors["StarOn"] = Hex(0xf5b301);
        colors["BannerBg"] = Rgba(255, 159, 10, .18);
        colors["BannerLine"] = Rgba(255, 159, 10, .45);
        // confirmation dialog: the dimmed window behind it, and the button of an action that cannot be undone
        colors["Scrim"] = Rgba(0, 0, 0, dark ? .45 : .3);
        colors["Danger"] = Hex(0xc42b1c);
        // .sources .share i { background: color-mix(in srgb, var(--accent) 35%, transparent) }
        // a row lifted while it moves (the locations list): the card over the window colour, opaque, so the row it passes
        // does not show through
        var (card, under) = (colors["Card"], colors["Fallback"]);
        byte Over(byte top, byte bottom) => (byte)Math.Round(top * card.A / 255.0 + bottom * (1 - card.A / 255.0));
        colors["CardLifted"] = Color.FromRgb(Over(card.R, under.R), Over(card.G, under.G), Over(card.B, under.B));
        var a = colors["Accent"];
        colors["ShareFill"] = Color.FromArgb((byte)(255 * .35), a.R, a.G, a.B);
        // buttons (design/foundations.md section 1, after the Windows 11 control fills): the hover and pressed fills
        // replace the rest fill; subtle buttons (ghost, icon, star) have no rest fill; the accent button goes a step
        // lighter on hover and darker on press
        colors["ButtonHover"] = dark ? Rgba(255, 255, 255, .08) : Rgba(249, 249, 249, .5);
        colors["ButtonPressed"] = dark ? Rgba(255, 255, 255, .03) : Rgba(249, 249, 249, .3);
        colors["SubtleHover"] = dark ? Rgba(255, 255, 255, .06) : Rgba(0, 0, 0, .04);
        colors["SubtlePressed"] = dark ? Rgba(255, 255, 255, .04) : Rgba(0, 0, 0, .025);
        resources["MenuShadow"] = dark ? .5 : .16;   // drop shadow of pop-ups (drop-down lists, tool tips): stronger on dark
        colors["ScrollThumb"] = dark ? Rgba(255, 255, 255, .5) : Rgba(0, 0, 0, .45);
        colors["AccentHover"] = Color.FromArgb((byte)(255 * .9), a.R, a.G, a.B);
        colors["AccentPressed"] = Color.FromArgb((byte)(255 * .8), a.R, a.G, a.B);
        foreach (var (key, color) in colors)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }
        // button edges: a hairline whose bottom is a little darker (lighter in dark mode), so the button sits on the card
        resources["ButtonEdge"] = Edge(dark ? Rgba(255, 255, 255, .09) : Rgba(0, 0, 0, .06), dark ? Rgba(255, 255, 255, .07) : Rgba(0, 0, 0, .16));
        resources["AccentEdge"] = Edge(Rgba(255, 255, 255, .08), Rgba(0, 0, 0, dark ? .14 : .4));
    }

    // Mica behind the whole client area (Windows 11 22H2+). Elsewhere a plain background in the same tone.
    [DllImport("user32")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    /// <summary>The app icon at about <paramref name="size"/> device-independent px: the frame of icon.ico that fits the
    /// screen's scale best.</summary>
    public static ImageSource AppIcon(Visual visual, double size)
    {
        var want = size * VisualTreeHelper.GetDpi(visual).DpiScaleX;
        var decoder = new IconBitmapDecoder(new Uri("pack://application:,,,/GlassWeather.Settings;component/Assets/icon.ico"),
            BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        return decoder.Frames.OrderBy(f => f.PixelWidth < want ? 1 : 0).ThenBy(f => Math.Abs(f.PixelWidth - want)).First();
    }

    /// <summary>How far a maximised window with a custom frame hangs off the screen on each side (the resize frame and
    /// its padding), in device-independent px.</summary>
    public static Thickness MaximizedOverhang(Visual visual)
    {
        var dpi = (uint)Math.Round(96 * VisualTreeHelper.GetDpi(visual).DpiScaleX);
        var px = GetSystemMetricsForDpi(32 /*SM_CXFRAME*/, dpi) + GetSystemMetricsForDpi(92 /*SM_CXPADDEDBORDER*/, dpi);
        var dip = px * 96.0 / dpi;
        return new(dip);
    }

    /// <summary>Mica behind the whole window. False where Windows has no Mica (before Windows 11 22H2): the window keeps
    /// its plain background and the system title bar.</summary>
    public static bool UseBackdrop(Window window, bool dark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var immersiveDark = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref immersiveDark, sizeof(int));
        var mica = 2; /*DWMSBT_MAINWINDOW*/
        var ok = Environment.OSVersion.Version.Build >= 22621 &&
                 DwmSetWindowAttribute(hwnd, 38 /*DWMWA_SYSTEMBACKDROP_TYPE*/, ref mica, sizeof(int)) == 0;
        if (ok)
        {
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
            if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target) target.BackgroundColor = Colors.Transparent;
            window.Background = Brushes.Transparent;
            return true;
        }
        window.SetResourceReference(Control.BackgroundProperty, "Fallback");
        return false;
    }
}
