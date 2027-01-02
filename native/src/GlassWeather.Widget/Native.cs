using System.Runtime.InteropServices;

namespace GlassWeather.Widget;

// The Win32 window uses physical pixels with per-monitor V2 DPI awareness.
internal static unsafe class Native
{
    public delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);
    public delegate void WinEventProc(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; public readonly int Width => Right - Left; public readonly int Height => Bottom - Top; }
    [StructLayout(LayoutKind.Sequential)] public struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] public struct WINDOWPOS { public nint hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }
    [StructLayout(LayoutKind.Sequential)] public struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }
    [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [StructLayout(LayoutKind.Sequential)] public struct WINDOWCOMPOSITIONATTRIBDATA { public int Attrib; public nint Data; public nuint Size; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEX
    {
        public uint cbSize, style; public nint lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public nint hIconSm;
    }

    public const uint WS_POPUP = 0x80000000;
    public const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000,
        WS_EX_NOREDIRECTIONBITMAP = 0x200000, WS_EX_NOACTIVATE = 0x08000000;
    public const int GWL_EXSTYLE = -20;

    public const uint WM_DESTROY = 0x2, WM_CLOSE = 0x10, WM_SETCURSOR = 0x20, WM_MOUSEACTIVATE = 0x21, WM_WINDOWPOSCHANGING = 0x46,
        WM_WINDOWPOSCHANGED = 0x47, WM_CONTEXTMENU = 0x7B, WM_DISPLAYCHANGE = 0x7E, WM_NCHITTEST = 0x84, WM_NCMOUSEMOVE = 0xA0,
        WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONUP = 0xA2, WM_NCLBUTTONDBLCLK = 0xA3, WM_NCRBUTTONDOWN = 0xA4, WM_NCRBUTTONUP = 0xA5,
        WM_KEYDOWN = 0x100, WM_SYSCOMMAND = 0x112, WM_TIMER = 0x113, WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202,
        WM_RBUTTONUP = 0x205, WM_MOUSEWHEEL = 0x20A, WM_MOVING = 0x216, WM_ENTERSIZEMOVE = 0x231, WM_EXITSIZEMOVE = 0x232,
        WM_NCMOUSELEAVE = 0x2A2, WM_MOUSELEAVE = 0x2A3, WM_DPICHANGED = 0x2E0, WM_SETTINGCHANGE = 0x1A, WM_APP = 0x8000;

    [DllImport("user32")] private static extern bool SystemParametersInfo(uint action, uint param, void* data, uint policy);
    [DllImport("user32")] public static extern nint WindowFromPoint(POINT p);

    /// <summary>Windows' "Animation effects" setting.</summary>
    public static bool AnimationsOn()
    {
        int on = 1;
        return !SystemParametersInfo(0x1042, 0, &on, 0) || on != 0;
    }

    public const int HTTRANSPARENT = -1, HTNOWHERE = 0, HTCLIENT = 1, HTCAPTION = 2;
    public const int SC_MOVE = 0xF010, MA_NOACTIVATE = 3;
    public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20,
        SWP_SHOWWINDOW = 0x40, SWP_NOOWNERZORDER = 0x200, SWP_NOSENDCHANGING = 0x400;
    public const uint TME_LEAVE = 0x2, TME_NONCLIENT = 0x10;
    public const uint LWA_ALPHA = 0x2;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    public const int WCA_EXCLUDED_FROM_DDA = 24;
    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const uint EVENT_SYSTEM_FOREGROUND = 0x3, WINEVENT_OUTOFCONTEXT = 0, WINEVENT_SKIPOWNPROCESS = 2;
    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x16, EVENT_SYSTEM_MINIMIZEEND = 0x17;
    public const uint EVENT_OBJECT_CLOAKED = 0x8017, EVENT_OBJECT_UNCLOAKED = 0x8018, EVENT_OBJECT_REORDER = 0x8004;
    public const int GW_HWNDPREV = 3;
    public static readonly nint HWND_TOPMOST = -1, HWND_NOTOPMOST = -2, HWND_TOP = 0;

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateWindowEx(int exStyle, string cls, string? name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32", EntryPoint = "DefWindowProcW")] public static extern nint DefWindowProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32", EntryPoint = "GetMessageW")] public static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] public static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32", EntryPoint = "DispatchMessageW")] public static extern nint DispatchMessage(ref MSG msg);
    [DllImport("user32")] public static extern void PostQuitMessage(int code);
    [DllImport("user32")] public static extern bool PostMessage(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32")] public static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32")] public static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32", SetLastError = true)] public static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32")] public static extern bool GetWindowRect(nint hwnd, out RECT r);
    [DllImport("user32")] public static extern int GetWindowLong(nint hwnd, int idx);
    [DllImport("user32")] public static extern int SetWindowLong(nint hwnd, int idx, int value);
    [DllImport("user32")] public static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32")] public static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
    [DllImport("user32")] private static extern bool SetWindowCompositionAttribute(nint hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);
    [DllImport("user32")] public static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32")] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] public static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] public static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] public static extern bool ReleaseCapture();
    [DllImport("user32")] public static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32", SetLastError = true)] public static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32")] public static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("dwmapi")] public static extern int DwmGetWindowAttribute(nint hwnd, int attr, int* value, int size);
    [DllImport("user32")] public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT t);
    [DllImport("user32")] public static extern nint SetTimer(nint hwnd, nint id, uint ms, nint proc);
    [DllImport("user32")] public static extern bool KillTimer(nint hwnd, nint id);
    [DllImport("user32")] public static extern nint MonitorFromPoint(POINT p, uint flags);
    [DllImport("user32")] public static extern bool GetMonitorInfo(nint mon, ref MONITORINFO mi);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern nint FindWindow(string? cls, string? name);
    [DllImport("user32")] public static extern nint GetWindow(nint hwnd, int cmd);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetClassName(nint hwnd, char* buf, int max);
    [DllImport("user32")] public static extern nint SetWinEventHook(uint min, uint max, nint mod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32")] public static extern nint LoadCursor(nint inst, nint id);
    [DllImport("user32")] public static extern nint SetCursor(nint cur);
    [DllImport("user32")] public static extern short GetAsyncKeyState(int vk);
    [DllImport("kernel32")] public static extern nint GetModuleHandle(nint name);
    [DllImport("kernel32")] public static extern bool CloseHandle(nint handle);
    [DllImport("dwmapi")] public static extern int DwmSetWindowAttribute(nint hwnd, int attr, int* value, int size);

    public static bool ExcludeFromDesktopDuplication(nint hwnd)
    {
        int on = 1;
        var data = new WINDOWCOMPOSITIONATTRIBDATA { Attrib = WCA_EXCLUDED_FROM_DDA, Data = (nint)(&on), Size = sizeof(int) };
        return SetWindowCompositionAttribute(hwnd, ref data);
    }

    public static string ClassName(nint hwnd)
    {
        if (hwnd == 0) return "";
        char* buf = stackalloc char[128];
        int n = GetClassName(hwnd, buf, 128);
        return new string(buf, 0, Math.Max(0, n));
    }

    public static short LoWord(nint v) => (short)(v & 0xFFFF);
    public static short HiWord(nint v) => (short)((v >> 16) & 0xFFFF);

    // GW_DEBUG_WORKAREA=left,top,right,bottom (debug only): behave as on a screen with this work area
    private static readonly int[]? DebugWorkArea = Environment.GetEnvironmentVariable("GW_DEBUG_WORKAREA") is { Length: > 0 } text
        ? Array.ConvertAll(text.Split(','), int.Parse) : null;

    public static RECT WorkAreaAt(POINT p)
    {
        if (DebugWorkArea is [var left, var top, var right, var bottom]) return new() { Left = left, Top = top, Right = right, Bottom = bottom };
        var mi = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfo(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST), ref mi);
        return mi.rcWork;
    }
}
