using System.Diagnostics;
using System.Runtime.InteropServices;
using static GlassSpike.Native;

namespace GlassSpike;

internal static class NativeUi
{
    public const uint MF_STRING = 0, MF_CHECKED = 0x8, MF_SEPARATOR = 0x800, TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 0x2;
    public const uint SPI_GETDRAGFULLWINDOWS = 0x26, SPI_SETDRAGFULLWINDOWS = 0x25;
    [DllImport("user32")] public static extern nint CreatePopupMenu();
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool AppendMenu(nint menu, uint flags, nint id, string? text);
    [DllImport("user32")] public static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint tpm);
    [DllImport("user32")] public static extern bool DestroyMenu(nint menu);
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string name);
    [DllImport("user32")] public static extern unsafe bool SystemParametersInfo(uint action, uint uiParam, void* pv, uint winIni);
}

internal enum Layer { Desktop, Normal, Top }

// The widget window. Interaction model taken from Rainmeter (Library/Skin.cpp):
//  - the card returns HTCAPTION, so Windows' own move loop (SC_MOVE) does the dragging: it captures the mouse,
//    follows the cursor across monitors and DPI changes, and ends on button-up — nothing is polled;
//  - position, click threshold and lock are enforced in WM_WINDOWPOSCHANGING (Rainmeter snaps there too);
//  - a press that never moved the window is a click.
// Outside the card (shadow margin, area below a compact card) the window turns WS_EX_TRANSPARENT so clicks reach
// whatever is underneath; a short timer turns it back once the cursor is over the card or has left the window.
internal sealed class WidgetWindow
{
    const nint TIMER_PASSTHROUGH = 1, TIMER_LAYER = 2;
    readonly Options _o;
    readonly CardState _s;
    readonly Action _wake;
    readonly WndProc _proc;            // keep the delegate alive
    readonly WinEventProc _fgProc;
    readonly uint _msgTaskbarCreated;
    nint _menuOwner;

    public nint Hwnd { get; private set; }
    public float Scale { get; private set; } = 1;
    public Layer Layer;
    public bool Locked;
    bool _lifted, _zSelf, _passThrough;

    // drag state (inside the SC_MOVE modal loop)
    bool _inMove, _dragging, _blocked;
    POINT _startCursor; int _startX, _startY; float _grabX, _grabY;   // grab point in logical px

    public string[] Cities = ["广州 · 天河", "香港 · 天文台", "北京 · 海淀"];
    public int City;
    long _lastWheel;
    public event Action<int, int>? SizeChanged;   // physical w, h
    public event Action? Moved;

    public WidgetWindow(Options o, CardState s, Action wake)
    {
        _o = o; _s = s; _wake = wake; Layer = o.Layer;
        _proc = WndProcImpl; _fgProc = OnForeground;
        _msgTaskbarCreated = NativeUi.RegisterWindowMessage("TaskbarCreated");

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(0), hCursor = LoadCursor(0, 32512), lpszClassName = "GlassSpikeWidget",
        };   // no CS_DBLCLKS: a fast second click is just another click, never a "maximize" double-click
        RegisterClassEx(ref wc);
        int ex = WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP | (o.Layered ? WS_EX_LAYERED : 0);
        var wa = WorkAreaAt(new POINT());
        Hwnd = CreateWindowEx(ex, "GlassSpikeWidget", "Glass Weather (spike)", WS_POPUP,
            0, 0, (int)CardState.WinW, (int)CardState.WinH, 0, 0, wc.hInstance, 0);
        if (Hwnd == 0) throw new InvalidOperationException("CreateWindowEx failed " + Marshal.GetLastWin32Error());
        if (o.Layered) SetLayeredWindowAttributes(Hwnd, 0, 255, LWA_ALPHA);
        bool excluded = o.Exclude && SetWindowDisplayAffinity(Hwnd, WDA_EXCLUDEFROMCAPTURE);
        Log.Write($"window created ex=0x{ex:X} excludeFromCapture={excluded}");

        // initial size/position for the monitor we land on (default: top-right of the primary work area, like main.js)
        Scale = GetDpiForWindow(Hwnd) / 96f;
        int w = (int)MathF.Round(CardState.WinW * Scale), h = (int)MathF.Round(CardState.WinH * Scale);
        int x = wa.Right - w + (int)((CardState.PAD - 24) * Scale), y = wa.Top + (int)((24 - CardState.PAD) * Scale);
        if (o.X != null) { x = o.X.Value; y = o.Y ?? y; }
        SetWindowPos(Hwnd, 0, x, y, w, h, SWP_NOZORDER | SWP_NOACTIVATE);
        Scale = GetDpiForWindow(Hwnd) / 96f;

        SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _fgProc, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        _menuOwner = CreateWindowEx(WS_EX_TOOLWINDOW, "GlassSpikeWidget", null, WS_POPUP, 0, 0, 0, 0, 0, 0, wc.hInstance, 0);
    }

    public RECT Rect { get { GetWindowRect(Hwnd, out var r); return r; } }

    public void Show()
    {
        ShowWindow(Hwnd, 4 /* SW_SHOWNOACTIVATE */);
        ApplyLayer();
        SetTimer(Hwnd, TIMER_LAYER, 1000, 0);
    }

    // ------------------------------------------------------------------ layer (desktop / normal / top)
    void Z(nint after)
    {
        _zSelf = true;
        SetWindowPos(Hwnd, after, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        _zSelf = false;
    }

    public void ApplyLayer()
    {
        _lifted = false;
        switch (Layer)
        {
            case Layer.Top: Z(HWND_TOPMOST); break;
            case Layer.Normal: Z(HWND_NOTOPMOST); Z(HWND_TOP); break;
            default: Z(HWND_NOTOPMOST); PlaceAboveDesktop(); break;
        }
        Log.Write($"layer {Layer}");
    }

    // A window "really on screen" for z-order purposes: visible, not cloaked (suspended UWP / other virtual desktop),
    // not one of ours.
    unsafe bool OnScreen(nint h)
    {
        if (h == Hwnd || h == _menuOwner || !IsWindowVisible(h)) return false;
        int cloaked = 0;
        return DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, &cloaked, 4) != 0 || cloaked == 0;
    }
    static bool IsTopmost(nint h) => (GetWindowLong(h, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    // Right above the desktop window (Progman): below every normal window, above wallpaper and icons.
    // HWND_BOTTOM does exactly that: Windows never puts a normal window below the desktop window, so "bottom" lands
    // directly above Progman (verified on 25H2: the next window down is Progman). This is what Rainmeter does.
    // Inserting after "the window above Progman" does NOT work: SetWindowPos relative to another process's window
    // fails with ERROR_ACCESS_DENIED here (and that window changes all the time anyway).
    void PlaceAboveDesktop()
    {
        Z(1 /*HWND_BOTTOM*/);
        if (_o.Diag) Log.Write($"placeAboveDesktop: next window down is {ClassName(GetWindow(Hwnd, 2))}");
    }


    // "Show desktop" (Win+D, the taskbar corner) raises the desktop window above all normal windows. Detect it from the
    // z-order, not from the foreground class (on 24H2+ the foreground is ForegroundStaging / XamlExplorerHostIslandWindow
    // then): the desktop is shown when the first on-screen, non-topmost window from the top is Progman.
    bool DesktopShown()
    {
        var progman = FindWindow("Progman", null);
        for (nint h = GetWindow(Hwnd, 0 /*GW_HWNDFIRST*/); h != 0; h = GetWindow(h, 2))
        {
            if (h == progman) return true;
            if (!OnScreen(h) || IsTopmost(h)) continue;
            return false;
        }
        return false;
    }

    // Re-evaluated on every foreground change (event) and by a 1 s fallback timer; a few dozen GetWindow calls.
    public void CheckDesktopLayer(string why)
    {
        if (Layer != Layer.Desktop || _inMove) return;
        bool shown = DesktopShown();
        if (shown && !_lifted) { _lifted = true; Z(HWND_TOPMOST); Log.Write($"desktop shown -> lifted ({why})"); }
        else if (!shown && _lifted) { _lifted = false; Z(HWND_NOTOPMOST); PlaceAboveDesktop(); Log.Write($"desktop hidden -> back above desktop ({why})"); }
    }

    void OnForeground(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (_o.Diag) Log.Write($"foreground -> {ClassName(hwnd)}");
        CheckDesktopLayer("foreground");
    }

    // ------------------------------------------------------------------ hit testing
    bool InCard(float lx, float ly)
    {
        float x = CardState.PAD, y = CardState.PAD, w = CardState.CARD_W, h = _s.CardH, r = CardState.RADIUS;
        if (lx < x || ly < y || lx > x + w || ly > y + h) return false;
        float cx = Math.Clamp(lx, x + r, x + w - r), cy = Math.Clamp(ly, y + r, y + h - r);
        return (lx - cx) * (lx - cx) + (ly - cy) * (ly - cy) <= r * r;
    }
    bool InDots(float lx, float ly) => lx > CardState.PAD + CardState.CARD_W - 64 && lx < CardState.PAD + CardState.CARD_W - 8 && ly > CardState.PAD + 8 && ly < CardState.PAD + 36;

    (float x, float y) Local(POINT p) { var r = Rect; return ((p.X - r.Left) / Scale, (p.Y - r.Top) / Scale); }

    int _lastHt = -99;
    void SetPassThrough(bool on)
    {
        if (_passThrough == on) return;
        _passThrough = on;
        if (_o.Diag) Log.Write("passthrough " + on);
        int ex = GetWindowLong(Hwnd, GWL_EXSTYLE);
        SetWindowLong(Hwnd, GWL_EXSTYLE, on ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT);
        if (on) SetTimer(Hwnd, TIMER_PASSTHROUGH, 10, 0); else KillTimer(Hwnd, TIMER_PASSTHROUGH);
    }

    void SetHover(bool on)
    {
        if (_s.Hover == on) return;
        _s.Hover = on; _s.HoverChangedQpc = Stopwatch.GetTimestamp();
        _wake();
    }

    void Track(bool nonClient)
    {
        var t = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = TME_LEAVE | (nonClient ? TME_NONCLIENT : 0), hwndTrack = Hwnd };
        TrackMouseEvent(ref t);
    }

    // ------------------------------------------------------------------ window procedure
    unsafe nint WndProcImpl(nint hwnd, uint msg, nint wp, nint lp)
    {
        if (hwnd != Hwnd) return DefWindowProc(hwnd, msg, wp, lp);   // menu owner
        if (_o.Diag && msg != WM_NCHITTEST && msg != WM_NCMOUSEMOVE && msg != WM_MOUSEMOVE && msg != WM_SETCURSOR && msg != WM_TIMER
            && (msg is >= 0x200 and <= 0x20E || msg is >= 0xA0 and <= 0xA9 || msg == WM_MOUSEACTIVATE || msg == WM_SYSCOMMAND || msg is WM_ENTERSIZEMOVE or WM_EXITSIZEMOVE or 0x215 /*CAPTURECHANGED*/))
            Log.Write($"msg 0x{msg:X} wp 0x{(long)wp:X}");
        switch (msg)
        {
            case WM_MOUSEACTIVATE: return MA_NOACTIVATE;

            case WM_NCHITTEST:
            {
                if (_inMove) return HTCAPTION;
                var (lx, ly) = Local(new POINT { X = LoWord(lp), Y = HiWord(lp) });
                if (InCard(lx, ly)) { var ht = InDots(lx, ly) ? HTCLIENT : HTCAPTION; if (_o.Diag && ht != _lastHt) Log.Write("hittest " + ht); _lastHt = ht; return ht; }
                if (_o.Diag && _lastHt != HTTRANSPARENT) Log.Write("hittest transparent"); _lastHt = HTTRANSPARENT;
                if (_o.PassThrough) SetPassThrough(true);
                return HTTRANSPARENT;
            }

            case WM_TIMER when wp == TIMER_LAYER: CheckDesktopLayer("timer"); return 0;
            case WM_TIMER when wp == TIMER_PASSTHROUGH:
            {
                GetCursorPos(out var c); var r = Rect;
                bool inWin = c.X >= r.Left && c.X < r.Right && c.Y >= r.Top && c.Y < r.Bottom;
                var (lx, ly) = Local(c);
                if (!inWin || InCard(lx, ly)) SetPassThrough(false);
                return 0;
            }

            case WM_NCMOUSEMOVE: SetHover(true); Track(true); return 0;
            case WM_MOUSEMOVE: SetHover(true); Track(false); return 0;
            case WM_NCMOUSELEAVE:
            case WM_MOUSELEAVE:
            {
                GetCursorPos(out var c); var (lx, ly) = Local(c);
                if (!InCard(lx, ly)) SetHover(false);
                return 0;
            }

            // Start the system move loop ourselves (like WPF's DragMove): DefWindowProc does not do it for a
            // WS_EX_NOACTIVATE window, because it first tries to activate the window.
            case WM_NCLBUTTONDOWN when wp == HTCAPTION:
                Log.Write("nc lbutton down");
                return RunMoveLoop(hwnd, WM_SYSCOMMAND, SC_MOVE | HTCAPTION, lp);
            case WM_SYSCOMMAND when ((int)wp & 0xFFF0) == SC_MOVE:
                Log.Write($"syscommand move 0x{(int)wp:X}");
                return _inMove ? DefWindowProc(hwnd, msg, wp, lp) : RunMoveLoop(hwnd, msg, wp, lp);

            case WM_WINDOWPOSCHANGING:
            {
                var p = (WINDOWPOS*)lp;
                if (Layer == Layer.Desktop && !_lifted && !_zSelf) p->flags |= SWP_NOZORDER;   // nobody else reorders us
                if (_inMove && (p->flags & SWP_NOMOVE) == 0) ConstrainMove(p);
                return 0;
            }
            case WM_WINDOWPOSCHANGED:
            {
                var p = (WINDOWPOS*)lp;
                if (_dragging) { _s.DragMove(p->x / Scale, p->y / Scale); _wake(); }
                if ((p->flags & SWP_NOMOVE) == 0) Moved?.Invoke();
                return 0;
            }

            case WM_DPICHANGED:
            {
                Scale = HiWord(wp) / 96f;
                var r = (RECT*)lp;
                SetWindowPos(Hwnd, 0, r->Left, r->Top, r->Width, r->Height, SWP_NOZORDER | SWP_NOACTIVATE);
                Log.Write($"dpi changed -> {Scale * 100:0}% size {r->Width}x{r->Height}");
                SizeChanged?.Invoke(r->Width, r->Height);
                return 0;
            }

            case WM_LBUTTONUP:   // client area = the dots
                City = (City + 1) % Cities.Length; Log.Write("dots click -> city " + City); _wake();
                return 0;

            case WM_MOUSEWHEEL:
            {
                long now = Environment.TickCount64;
                if (now - _lastWheel < 350) return 0;
                _lastWheel = now;
                int dir = HiWord(wp) < 0 ? 1 : -1;
                City = ((City + dir) % Cities.Length + Cities.Length) % Cities.Length; Log.Write("wheel -> city " + City); _wake();
                return 0;
            }

            case WM_NCRBUTTONDOWN: return 0;     // no system menu
            case WM_CONTEXTMENU: return 0;
            case WM_NCRBUTTONUP:
            case WM_RBUTTONUP: ShowMenu(); return 0;

            case WM_DISPLAYCHANGE: Log.Write("display change"); Moved?.Invoke(); return 0;
            case WM_DESTROY: PostQuitMessage(0); return 0;
        }
        if (msg == _msgTaskbarCreated && msg != 0) { Log.Write("explorer restarted -> re-apply layer"); ApplyLayer(); return 0; }
        return DefWindowProc(hwnd, msg, wp, lp);
    }

    // ------------------------------------------------------------------ dragging
    unsafe nint RunMoveLoop(nint hwnd, uint msg, nint wp, nint lp)
    {
        GetCursorPos(out _startCursor);
        var r = Rect; _startX = r.Left; _startY = r.Top;
        _grabX = (_startCursor.X - r.Left) / Scale; _grabY = (_startCursor.Y - r.Top) / Scale;
        _inMove = true; _dragging = false; _blocked = false;
        SetPassThrough(false);

        // the move loop only moves the real window when "show window contents while dragging" is on (Rainmeter does this too)
        int full = 0; NativeUi.SystemParametersInfo(NativeUi.SPI_GETDRAGFULLWINDOWS, 0, &full, 0);
        if (full == 0) NativeUi.SystemParametersInfo(NativeUi.SPI_SETDRAGFULLWINDOWS, 1, null, 0);
        var t0 = Stopwatch.GetTimestamp();
        try { DefWindowProc(hwnd, msg, wp, lp); }       // modal: returns on button-up / Esc
        finally
        {
            if (full == 0) NativeUi.SystemParametersInfo(NativeUi.SPI_SETDRAGFULLWINDOWS, 0, null, 0);
            _inMove = false;
        }
        if (_dragging)
        {
            _dragging = false; _s.DragEnd(); SnapToWorkArea();
            Log.Write($"drag end at {Rect.Left},{Rect.Top} ({Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0} ms)");
        }
        else OnClick();
        _wake();
        return 0;
    }

    unsafe void ConstrainMove(WINDOWPOS* p)
    {
        GetCursorPos(out var c);
        float dx = c.X - _startCursor.X, dy = c.Y - _startCursor.Y;
        if (!_dragging)
        {
            bool far = MathF.Sqrt(dx * dx + dy * dy) >= 4 * Scale;
            if (far && Locked)
            {
                if (!_blocked) { _blocked = true; _s.Shake(); _wake(); Log.Write("drag blocked: position locked"); }
            }
            else if (far) { _dragging = true; _s.DragBegin(_startX / Scale, _startY / Scale); Log.Write("drag start"); }
            if (!_dragging) { p->x = _startX; p->y = _startY; return; }
        }
        // keep the grabbed point of the card under the cursor, in logical px (stays right across DPI changes)
        p->x = (int)MathF.Round(c.X - _grabX * Scale);
        p->y = (int)MathF.Round(c.Y - _grabY * Scale);
    }

    // same rule as snapAndSave() in main.js: card edges within 18 px of the work area (+10 px margin) snap to it
    void SnapToWorkArea()
    {
        var r = Rect;
        var a = WorkAreaAt(new POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 });
        float s = Scale, M = 10 * s, S = 18 * s, pad = CardState.PAD * s, cw = CardState.CARD_W * s;
        float l = r.Left + pad, t = r.Top + pad, rr = r.Left + pad + cw;
        int x = r.Left, y = r.Top;
        if (MathF.Abs(l - (a.Left + M)) < S) x = (int)(a.Left + M - pad);
        if (MathF.Abs(rr - (a.Right - M)) < S) x = (int)(a.Right - M - cw - pad);
        if (MathF.Abs(t - (a.Top + M)) < S) y = (int)(a.Top + M - pad);
        if (x != r.Left || y != r.Top) SetWindowPos(Hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    void OnClick()
    {
        GetCursorPos(out var c); var (lx, ly) = Local(c);
        if (ly - CardState.PAD < CardState.CARD_H_COMPACT || !_s.Expanded)
        {
            _s.SetExpanded(!_s.Expanded);
            Log.Write("click -> expanded " + _s.Expanded);
            if (_s.Expanded) EnsureOnScreen(CardState.CARD_H_MAX);
        }
    }

    void EnsureOnScreen(float cardH)
    {
        var r = Rect; float s = Scale;
        var a = WorkAreaAt(new POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 });
        float bottom = r.Top + (CardState.PAD + cardH) * s;
        if (bottom > a.Bottom - 8 * s)
        {
            int y = (int)MathF.Max(a.Top + 8 * s - CardState.PAD * s, a.Bottom - 8 * s - (cardH + CardState.PAD) * s);
            SetWindowPos(Hwnd, 0, r.Left, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }
    }

    void ShowMenu()
    {
        var m = NativeUi.CreatePopupMenu();
        NativeUi.AppendMenu(m, Layer == Layer.Desktop ? NativeUi.MF_CHECKED : 0, 1, "在桌面上");
        NativeUi.AppendMenu(m, Layer == Layer.Normal ? NativeUi.MF_CHECKED : 0, 2, "普通窗口");
        NativeUi.AppendMenu(m, Layer == Layer.Top ? NativeUi.MF_CHECKED : 0, 3, "始终置顶");
        NativeUi.AppendMenu(m, NativeUi.MF_SEPARATOR, 0, null);
        NativeUi.AppendMenu(m, Locked ? NativeUi.MF_CHECKED : 0, 4, "锁定位置");
        NativeUi.AppendMenu(m, NativeUi.MF_SEPARATOR, 0, null);
        NativeUi.AppendMenu(m, 0, 9, "退出原型");
        GetCursorPos(out var c);
        // a popup menu needs a foreground owner to close properly; the widget itself never activates
        NativeUi.SetForegroundWindow(_menuOwner);
        int cmd = NativeUi.TrackPopupMenuEx(m, NativeUi.TPM_RETURNCMD | NativeUi.TPM_RIGHTBUTTON, c.X, c.Y, _menuOwner, 0);
        PostMessage(_menuOwner, 0, 0, 0);
        NativeUi.DestroyMenu(m);
        switch (cmd)
        {
            case 1: Layer = Layer.Desktop; ApplyLayer(); break;
            case 2: Layer = Layer.Normal; ApplyLayer(); break;
            case 3: Layer = Layer.Top; ApplyLayer(); break;
            case 4: Locked = !Locked; Log.Write("locked " + Locked); break;
            case 9: DestroyWindow(Hwnd); break;
        }
    }
}
