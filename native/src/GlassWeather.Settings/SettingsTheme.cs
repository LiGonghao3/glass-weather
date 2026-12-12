using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace GlassWeather.Settings;

// Colours of src/settings/settings.css (the :root variables and the prefers-color-scheme: dark override) and the
// window backdrop: the Electron settings window used backgroundMaterial 'mica' with semi-transparent cards on top.
internal static class SettingsTheme
{
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi")] private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);
    [StructLayout(LayoutKind.Sequential)] private struct Margins { public int Left, Right, Top, Bottom; }

    public static bool Dark => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
        "AppsUseLightTheme", 1) is 0;

    private static Color Rgba(byte r, byte g, byte b, double a) => Color.FromArgb((byte)Math.Round(a * 255), r, g, b);
    private static Color Hex(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    public static void Apply(ResourceDictionary resources, bool dark)
    {
        var colors = dark
            ? new Dictionary<string, Color>
            {
                ["Card"] = Rgba(40, 40, 46, .6), ["Line"] = Rgba(255, 255, 255, .08), ["Fg"] = Hex(0xf2f2f5), ["Fg2"] = Hex(0xa4a7ae),
                ["Accent"] = Hex(0x4ca2ff), ["AccentFg"] = Hex(0x06121f), ["Input"] = Rgba(20, 20, 24, .7), ["Hover"] = Rgba(255, 255, 255, .06),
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
        colors["InputBottom"] = Rgba(0, 0, 0, .25);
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
        foreach (var (key, color) in colors)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[key] = brush;
        }
    }

    // Mica behind the whole client area (Windows 11 22H2+). Elsewhere a plain background in the same tone.
    public static void UseBackdrop(Window window, bool dark)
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
        }
        else window.SetResourceReference(Control.BackgroundProperty, "Fallback");
    }
}
