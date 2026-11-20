using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using static GlassWeather.Widget.Native;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using DWFactoryType = Vortice.DirectWrite.FactoryType;

namespace GlassWeather.Widget;

// One row of the menu. Segments turns the row into a segmented control (one choice of several, e.g. the layer).
internal sealed record MenuItem(int Id, string Text, string? Glyph = null, bool Checked = false, bool Enabled = true,
    string? Hint = null, bool Separator = false, (int Id, string Text)[]? Segments = null, int Selected = -1)
{
    public static MenuItem Line { get; } = new(0, "", Separator: true);
}

// A Windows 11 style context menu drawn by us: acrylic backdrop (DWMSBT_TRANSIENTWINDOW), rounded corners and shadow
// from DWM, Fluent icons, accent check marks, system light/dark theme; on Windows 10 an opaque surface in the same tone.
// Show() is modal like TrackPopupMenu(TPM_RETURNCMD): it returns the chosen id, or 0 when dismissed.
internal sealed class ContextMenu
{
    private const string ClassName = "GlassWeatherContextMenu";
    private const float Pad = 4, ItemH = 32, LineH = 9, SegmentH = 40, IconX = 14, TextX = 42, RightPad = 14, Radius = 4;
    private static readonly Lazy<ID2D1Factory> D2D = new(() => D2D1.D2D1CreateFactory<ID2D1Factory>(D2DFactoryType.SingleThreaded));
    private static readonly Lazy<IDWriteFactory> Write = new(() => DWrite.DWriteCreateFactory<IDWriteFactory>(DWFactoryType.Shared));
    private static readonly WndProc Proc = WindowProc;
    private static bool registered;
    private static ContextMenu? active;

    [DllImport("user32")] private static extern nint BeginPaint(nint hwnd, out PAINT ps);
    [DllImport("user32")] private static extern bool EndPaint(nint hwnd, ref PAINT ps);
    [DllImport("user32")] private static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] private static extern bool IsWindow(nint hwnd);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("dwmapi")] private static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS m);
    [StructLayout(LayoutKind.Sequential)] private struct MARGINS { public int L, R, T, B; }
    [StructLayout(LayoutKind.Sequential)] private struct PAINT { public nint hdc; public int erase; public RECT rc; public int restore, incUpdate; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] reserved; }

    private readonly IReadOnlyList<MenuItem> items;
    private readonly float[] tops;
    private readonly float width, height;
    private readonly bool dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
    private readonly bool acrylic = Environment.OSVersion.Version.Build >= 22621;
    private readonly string iconFont;
    private readonly Color4 accent;
    private nint hwnd;
    private float scale = 1;
    private int hot = -1, hotSegment = -1, result;
    private bool done, sticky;
    private ID2D1HwndRenderTarget? target;

    private ContextMenu(IReadOnlyList<MenuItem> items)
    {
        this.items = items;
        iconFont = HasFont("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        accent = AccentColor();
        tops = new float[items.Count];
        float y = Pad, w = 240;
        for (var i = 0; i < items.Count; i++)
        {
            tops[i] = y;
            var it = items[i];
            y += it.Separator ? LineH : it.Segments != null ? SegmentH : ItemH;
            if (it.Separator) continue;
            var text = Measure(it.Text, 13.5f);
            var extra = it.Segments != null ? it.Segments.Sum(s => Measure(s.Text, 12.5f) + 20) + 8
                : (it.Hint != null ? Measure(it.Hint, 12) + 16 : 0) + (it.Checked ? 26 : 0);
            w = MathF.Max(w, TextX + text + 16 + extra + RightPad);
        }
        width = MathF.Ceiling(w);
        height = MathF.Ceiling(y + Pad);
    }

    // sticky (debug only): stay open without focus, e.g. when opened by a command rather than a click
    public static int Show(IReadOnlyList<MenuItem> items, POINT at, bool sticky = false)
    {
        if (active != null) return 0;
        var menu = new ContextMenu(items) { sticky = sticky };
        active = menu;
        try { return menu.Run(at); }
        finally { active = null; }
    }

    private int Run(POINT at)
    {
        var inst = GetModuleHandle(0);
        if (!registered)
        {
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), style = 0x00020000 /*CS_DROPSHADOW*/,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(Proc), hInstance = inst, hCursor = LoadCursor(0, 32512), lpszClassName = ClassName,
            };
            RegisterClassEx(ref wc);
            registered = true;
        }
        var monitor = MonitorFromPoint(at, MONITOR_DEFAULTTONEAREST);
        scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96f : 1;
        int w = (int)MathF.Ceiling(width * scale), h = (int)MathF.Ceiling(height * scale);
        // open below-right of the cursor; flip when that would leave the work area (the tray menu opens up-left)
        var area = WorkAreaAt(at);
        int x = at.X + w > area.Right ? at.X - w : at.X, y = at.Y + h > area.Bottom ? at.Y - h : at.Y;
        x = Math.Clamp(x, area.Left, Math.Max(area.Left, area.Right - w));
        y = Math.Clamp(y, area.Top, Math.Max(area.Top, area.Bottom - h));

        hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_TOPMOST, ClassName, "Glass Weather menu", WS_POPUP, x, y, w, h, 0, 0, inst, 0);
        if (hwnd == 0) return 0;
        unsafe
        {
            int on = dark ? 1 : 0, round = 2 /*DWMWCP_ROUND*/, backdrop = 3 /*DWMSBT_TRANSIENTWINDOW*/;
            DwmSetWindowAttribute(hwnd, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, &on, sizeof(int));
            DwmSetWindowAttribute(hwnd, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, &round, sizeof(int));
            if (acrylic && DwmSetWindowAttribute(hwnd, 38 /*DWMWA_SYSTEMBACKDROP_TYPE*/, &backdrop, sizeof(int)) == 0)
            {
                var m = new MARGINS { L = -1, R = -1, T = -1, B = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref m);
            }
        }
        ShowWindow(hwnd, 5 /*SW_SHOW*/);
        SetForegroundWindow(hwnd);
        SetFocus(hwnd);
        while (!done && IsWindow(hwnd) && GetMessage(out var msg, 0, 0, 0) > 0)
        {
            if (msg.message == 0x0012 /*WM_QUIT*/) { PostQuitMessage((int)msg.wParam); break; }
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        target?.Dispose();
        if (IsWindow(hwnd)) DestroyWindow(hwnd);
        return result;
    }

    private void Close(int id) { result = id; done = true; PostMessage(hwnd, 0, 0, 0); }

    private static nint WindowProc(nint hwnd, uint msg, nint wp, nint lp)
    {
        var m = active;
        if (m == null || m.hwnd != hwnd) return DefWindowProc(hwnd, msg, wp, lp);
        switch (msg)
        {
            case 0x000F: m.Paint(); return 0;                                   // WM_PAINT
            case 0x0014: return 1;                                              // WM_ERASEBKGND
            case 0x0006 when ((int)wp & 0xFFFF) == 0 && !m.sticky: m.Close(0); return 0;   // WM_ACTIVATE / WA_INACTIVE
            case WM_MOUSEMOVE: m.Hover(LoWord(lp) / m.scale, HiWord(lp) / m.scale); m.TrackLeave(); return 0;
            case WM_MOUSELEAVE: m.SetHot(-1, -1); return 0;
            case WM_LBUTTONUP: m.Hover(LoWord(lp) / m.scale, HiWord(lp) / m.scale); m.Activate(); return 0;
            case WM_RBUTTONUP: return 0;
            case WM_KEYDOWN: m.Key((int)wp); return 0;
            case WM_DPICHANGED: m.scale = HiWord(wp) / 96f; InvalidateRect(hwnd, 0, false); return 0;
        }
        return DefWindowProc(hwnd, msg, wp, lp);
    }

    private void TrackLeave()
    {
        var t = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE, hwndTrack = hwnd };
        TrackMouseEvent(ref t);
    }

    private void Hover(float x, float y)
    {
        int index = -1, segment = -1;
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var h = it.Separator ? LineH : it.Segments != null ? SegmentH : ItemH;
            if (it.Separator || y < tops[i] || y >= tops[i] + h) continue;
            index = i;
            if (it.Segments != null)
            {
                var rects = SegmentRects(it, tops[i]);
                for (var s = 0; s < rects.Length; s++) if (rects[s].Contains(new Vector2(x, y))) segment = s;
            }
            break;
        }
        SetHot(index, segment);
    }

    private void SetHot(int index, int segment)
    {
        if (index == hot && segment == hotSegment) return;
        hot = index; hotSegment = segment;
        InvalidateRect(hwnd, 0, false);
    }

    private void Activate()
    {
        if (hot < 0) return;
        var it = items[hot];
        if (!it.Enabled || it.Separator) return;
        if (it.Segments != null) { if (hotSegment >= 0) Close(it.Segments[hotSegment].Id); return; }
        Close(it.Id);
    }

    private void Key(int vk)
    {
        switch (vk)
        {
            case 0x1B: Close(0); break;                                         // Esc
            case 0x0D: case 0x20: Activate(); break;                            // Enter, Space
            case 0x26: Step(-1); break;                                         // Up
            case 0x28: Step(1); break;                                          // Down
            case 0x25: case 0x27:                                               // Left, Right: move inside the segmented row
                if (hot >= 0 && items[hot].Segments is { } segs)
                {
                    var start = hotSegment >= 0 ? hotSegment : Math.Max(0, items[hot].Selected);
                    SetHot(hot, Math.Clamp(start + (vk == 0x27 ? 1 : -1), 0, segs.Length - 1));
                }
                break;
        }
    }

    private void Step(int dir)
    {
        var i = hot;
        for (var n = 0; n < items.Count; n++)
        {
            i = ((i < 0 ? (dir > 0 ? -1 : items.Count) : i) + dir + items.Count) % items.Count;
            if (!items[i].Separator && items[i].Enabled) { SetHot(i, items[i].Segments != null ? Math.Max(0, items[i].Selected) : -1); return; }
        }
    }

    // ------------------------------------------------------------------ drawing
    private Color4 Fg => dark ? new Color4(1, 1, 1, 1) : new Color4(0.106f, 0.106f, 0.106f, 1);
    private Color4 Fg2 => dark ? new Color4(1, 1, 1, .62f) : new Color4(0, 0, 0, .55f);
    private Color4 Disabled => dark ? new Color4(1, 1, 1, .36f) : new Color4(0, 0, 0, .36f);
    private Color4 HotFill => dark ? new Color4(1, 1, 1, .08f) : new Color4(0, 0, 0, .055f);
    private Color4 LineColor => dark ? new Color4(1, 1, 1, .09f) : new Color4(0, 0, 0, .08f);
    private Color4 Surface => dark ? new Color4(.17f, .17f, .17f, 1) : new Color4(.976f, .976f, .976f, 1);

    private void Paint()
    {
        BeginPaint(hwnd, out var ps);
        try
        {
            GetWindowRect(hwnd, out var r);
            var size = new SizeI(r.Width, r.Height);
            if (target == null)
            {
                target = D2D.Value.CreateHwndRenderTarget(
                    new RenderTargetProperties(new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied)),
                    new HwndRenderTargetProperties { Hwnd = hwnd, PixelSize = size, PresentOptions = PresentOptions.None });
                target.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            }
            else target.Resize(size);
            target.Dpi = new Size(96 * scale, 96 * scale);
            target.BeginDraw();
            target.Clear(acrylic ? new Color4(0, 0, 0, 0) : Surface);
            using var brush = target.CreateSolidColorBrush(Fg);
            for (var i = 0; i < items.Count; i++) DrawItem(items[i], tops[i], i == hot, brush);
            target.EndDraw();
        }
        finally { EndPaint(hwnd, ref ps); }
    }

    private void DrawItem(MenuItem it, float top, bool isHot, ID2D1SolidColorBrush brush)
    {
        var t = target!;
        if (it.Separator)
        {
            brush.Color = LineColor;
            t.FillRectangle(new Rect(Pad + 8, top + 4, width - 2 * Pad - 16, 1), brush);
            return;
        }
        var h = it.Segments != null ? SegmentH : ItemH;
        if (isHot && it.Enabled && it.Segments == null)
        {
            brush.Color = HotFill;
            t.FillRoundedRectangle(Round(new Rect(Pad, top + 1, width - 2 * Pad, h - 2), Radius), brush);
        }
        var color = it.Enabled ? Fg : Disabled;
        if (it.Glyph != null) Text(it.Glyph, IconX, top, 18, h, 16, color, brush, iconFont);
        Text(it.Text, TextX, top, width - TextX - RightPad, h, 13.5f, color, brush);

        if (it.Segments != null)
        {
            var rects = SegmentRects(it, top);
            for (var s = 0; s < rects.Length; s++)
            {
                var selected = s == it.Selected;
                var rr = Round(rects[s], 5);
                if (selected) { brush.Color = accent; t.FillRoundedRectangle(rr, brush); }
                else if (isHot && s == hotSegment) { brush.Color = HotFill; t.FillRoundedRectangle(rr, brush); }
                else { brush.Color = LineColor; t.DrawRoundedRectangle(rr, brush, 1); }
                Text(it.Segments[s].Text, rects[s].Left, rects[s].Top, rects[s].Width, rects[s].Height, 12.5f,
                    selected ? new Color4(1, 1, 1, 1) : Fg, brush, align: TextAlignment.Center);
            }
            return;
        }
        var right = width - RightPad;
        if (it.Checked)
        {
            Text("", right - 16, top, 16, h, 14, it.Enabled ? accent : Disabled, brush, iconFont);
            right -= 26;
        }
        if (it.Hint != null)
            Text(it.Hint, TextX, top, right - TextX, h, 12, it.Enabled ? Fg2 : Disabled, brush, align: TextAlignment.Trailing);
    }

    private static RoundedRectangle Round(Rect r, float radius) =>
        new(new System.Drawing.RectangleF(r.Left, r.Top, r.Width, r.Height), radius, radius);

    // the choices sit right-aligned in the row, sized to their text
    private Rect[] SegmentRects(MenuItem it, float top)
    {
        var segs = it.Segments!;
        var widths = segs.Select(s => Measure(s.Text, 12.5f) + 20).ToArray();
        var x = width - RightPad + 4 - widths.Sum() - 4 * (segs.Length - 1);
        var rects = new Rect[segs.Length];
        for (var i = 0; i < segs.Length; i++) { rects[i] = new Rect(x, top + 6, widths[i], SegmentH - 12); x += widths[i] + 4; }
        return rects;
    }

    private void Text(string text, float x, float y, float w, float h, float size, Color4 color, ID2D1SolidColorBrush brush,
        string family = "Segoe UI Variable Text", TextAlignment align = TextAlignment.Leading)
    {
        using var format = Write.Value.CreateTextFormat(family, null!, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");
        format.TextAlignment = align;
        format.ParagraphAlignment = ParagraphAlignment.Center;
        format.WordWrapping = WordWrapping.NoWrap;
        brush.Color = color;
        target!.DrawText(text, format, new Rect(x, y, MathF.Max(1, w), h), brush, DrawTextOptions.None);
    }

    private static float Measure(string text, float size)
    {
        using var format = Write.Value.CreateTextFormat("Segoe UI Variable Text", null!, FontWeight.Normal, FontStyle.Normal, FontStretch.Normal, size, "zh-CN");
        using var layout = Write.Value.CreateTextLayout(text, format, 1000, 100);
        return layout.Metrics.WidthIncludingTrailingWhitespace;
    }

    private static bool HasFont(string family)
    {
        using var fonts = Write.Value.GetSystemFontCollection(false);
        return fonts.FindFamilyName(family, out _);
    }

    // the user's accent colour (Settings > Personalization > Colors), as the menus of Windows itself use it
    private Color4 AccentColor()
    {
        if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null) is int abgr)
        {
            float r = (abgr & 0xFF) / 255f, g = ((abgr >> 8) & 0xFF) / 255f, b = ((abgr >> 16) & 0xFF) / 255f;
            // the same lighter accent Windows uses on dark surfaces
            return dark ? new Color4(r + (1 - r) * .35f, g + (1 - g) * .35f, b + (1 - b) * .35f, 1) : new Color4(r, g, b, 1);
        }
        return dark ? new Color4(.30f, .64f, 1, 1) : new Color4(0, .37f, .72f, 1);
    }
}
