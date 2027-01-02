using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using GlassWeather.Core;
using GlassWeather.Core.Notify;
using GlassWeather.Core.Display;
using GlassWeather.Core.Storage;
using GlassWeather.Core.Text;
using static GlassWeather.Widget.Native;

namespace GlassWeather.Widget;

internal sealed class WidgetWindow : IDisposable
{
    private const nint PassTimer = 1, LayerTimer = 2, SettleTimer = 3;
    // Show desktop (Win+D) on 25H2 is an animation: the foreground event arrives while windows are still being minimised
    // and cloaked, so the z-order check at that moment still finds an app window above Progman and the widget stayed
    // hidden until the 1 s fallback timer. After any foreground / minimise / cloak event the check is now repeated every
    // SettleMs for SettleChecks rounds (bounded and event-triggered, not a standing poll; HANDOVER 4.4 / 6.2).
    private const uint SettleMs = 30;
    private const int SettleChecks = 25;
    private int settleLeft;
    private const uint DispatchMessageId = WM_APP + 4, TrayMessage = WM_APP + 5;
    private const uint WmHotkey = 0x0312, WmPowerBroadcast = 0x0218, WmSessionChange = 0x02B1;
    private const int WindowLock = 7, WindowUnlock = 8;
    private const string WidgetClass = "GlassWeatherWidget";

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32")] private static extern unsafe bool SystemParametersInfo(uint action, uint param, void* data, uint policy);
    [DllImport("wtsapi32")] private static extern bool WTSRegisterSessionNotification(nint window, int scope);
    [DllImport("wtsapi32")] private static extern bool WTSUnRegisterSessionNotification(nint window);

    private readonly CardState state;
    private readonly WidgetOptions options;
    private readonly Action wake;
    private readonly WndProc proc;
    private readonly WinEventProc onForeground;
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly nint hook, minimizeHook, cloakHook, reorderHook;
    private readonly ShellTray? tray;
    private readonly ConcurrentQueue<Action> actions = new();
    private IReadOnlyList<WeatherLocationState> locations = [];
    private CardView view = CardView.Empty;
    private PanelGeometry panel = PanelGeometry.Empty;
    private GlassStyle style = GlassStyle.Default;
    private float scale = 1;
    private Layer layer;
    private bool locked, clickThrough, passThrough, lifted, settingZ, hidden = true, suspended;
    private Hotkey? hotkey;
    private bool reserveExpanded;
    // Where the window's top was before opening moved the card up, to go back to when it closes; null once the user has
    // put the card somewhere else. slideTo is its top while open.
    private int? restTop;
    private int slideTo;
    private float slidHeight;
    private bool moving, dragged, blocked;
    private POINT cursorStart;
    private int windowStartX, windowStartY;
    private float grabX, grabY;
    private (CardAction Action, int City) pressed;
    private long lastWheel;
    private long? fixtureTime;
    private int displayRevision, captureAllowed, shrinkQueued;
    private bool destroyed;

    public nint Hwnd { get; }
    public float Scale => Volatile.Read(ref scale);
    public int DisplayRevision => Volatile.Read(ref displayRevision);
    public bool CaptureAllowed => Volatile.Read(ref captureAllowed) == 1;
    public bool IsVisible => !Volatile.Read(ref hidden);
    public RECT Rect { get { GetWindowRect(Hwnd, out var r); return r; } }
    public CardView View => Volatile.Read(ref view);
    public GlassStyle Style => Volatile.Read(ref style);
    public event Action<JsonElement>? Persist;
    public event Action<NativePosition>? PositionChanged;
    public event Action<string>? ViewLocation;
    public event Action? Refresh, OpenSettings, OpenUpdate, Resume, AgeChanged;

    public WidgetWindow(WidgetOptions options, CardState state, Action wake, JsonElement configuration)
    {
        this.options = options;
        this.state = state;
        reserveExpanded = state.Expanded || options.Shots != null;
        this.wake = wake;
        ReadSettings(configuration);
        layer = options.Layer ?? layer;
        locked = options.Locked ?? locked;
        clickThrough = options.ClickThrough ?? clickThrough;
        proc = ProcessMessage;
        onForeground = OnForeground;

        var inst = GetModuleHandle(0);
        Register(WidgetClass, proc, inst);
        Hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP | WS_EX_LAYERED,
            WidgetClass, "Glass Weather", WS_POPUP, 0, 0, (int)CardState.WinW, (int)WindowHeight, 0, 0, inst, 0);
        if (Hwnd == 0) throw new InvalidOperationException($"CreateWindowEx failed ({Marshal.GetLastWin32Error()}).");
        SetLayeredWindowAttributes(Hwnd, 0, 255, LWA_ALPHA);
        // The glass must not sample itself. Left out of desktop duplication only, the card still shows in screenshots and
        // recordings. The attribute is undocumented: where Windows refuses it, leave the card out of every capture
        // (NVIDIA App then refuses to record the desktop).
        if (!ExcludeFromDesktopDuplication(Hwnd)) SetWindowDisplayAffinity(Hwnd, WDA_EXCLUDEFROMCAPTURE);
        scale = Math.Max(96, GetDpiForWindow(Hwnd)) / 96f;

        if (options.Shots == null)
        {
            hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, onForeground, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            minimizeHook = SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND, 0, onForeground, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            cloakHook = SetWinEventHook(EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED, 0, onForeground, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            // Progman being raised over the widget is a z-order change: react to it at once (measured: the desktop
            // covers the widget ~37 ms after Win+D; with only the settle checks it stayed covered ~30 ms more)
            reorderHook = SetWinEventHook(EVENT_OBJECT_REORDER, EVENT_OBJECT_REORDER, 0, onForeground, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            WTSRegisterSessionNotification(Hwnd, 0);
            if (!options.Isolated)
            {
                tray = new ShellTray(Hwnd, TrayMessage);
                ApplyHotkey();
            }
        }
    }

    private static void Register(string name, WndProc handler, nint inst)
    {
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(handler),
            hInstance = inst, hCursor = LoadCursor(0, 32512), lpszClassName = name
        };
        if (RegisterClassEx(ref wc) == 0) throw new InvalidOperationException($"RegisterClassEx failed ({Marshal.GetLastWin32Error()}).");
    }

    public void Initialize(NativePosition? pos)
    {
        if (options.Shots != null)
        {
            scale = 1;
            SetWindowPos(Hwnd, 0, 0, 0, (int)CardState.WinW, (int)CardState.WinH, SWP_NOZORDER | SWP_NOACTIVATE);
            return;
        }
        if (options.Position is { } explicitPosition)
            Place(explicitPosition.X, explicitPosition.Y);
        else if (!options.ResetPosition && pos is { } saved)
            Place((int)saved.X, (int)saved.Y);
        else PlaceDefault();
        if (!ValidPosition()) PlaceDefault();
        FitHeight();
        if (state.Expanded)
        {
            state.SetExpanded(true, immediate: true);
            StartSlide();
            Slide();
        }
        SetVisible(options.Show != false);
    }

    public void Dispatch(Action action)
    {
        if (Volatile.Read(ref destroyed)) return;
        actions.Enqueue(action);
        PostMessage(Hwnd, DispatchMessageId, 0, 0);
    }

    public void UpdatePanel(PanelGeometry geometry) => Volatile.Write(ref panel, geometry);
    public void Close() => PostMessage(Hwnd, WM_CLOSE, 0, 0);

    public void CompactSettled()
    {
        if (!Volatile.Read(ref reserveExpanded) || state.Expanded || state.CardH != CardState.CARD_H_COMPACT ||
            Interlocked.Exchange(ref shrinkQueued, 1) != 0) return;
        Dispatch(() =>
        {
            Interlocked.Exchange(ref shrinkQueued, 0);
            if (state.Expanded || moving || !reserveExpanded) return;
            Slide();
            if (restTop != null && !ValidPosition()) PlaceDefault();   // the screen it stood on has changed meanwhile
            restTop = null;
            Volatile.Write(ref reserveExpanded, false);
            var rect = Rect;
            Place(rect.Left, rect.Top);
        });
    }

    private void Publish(CardView v)
    {
        Volatile.Write(ref view, v);
        wake();
    }

    public void SetLocations(IReadOnlyList<WeatherLocationState> newLocations, int? initialIndex = null, long? demoTime = null)
    {
        if (demoTime != null) fixtureTime = demoTime;
        var lastId = view.Page.Location?.Location.Id;
        locations = newLocations;
        var index = initialIndex ?? view.Page.Selected;
        if (initialIndex == null && lastId != null)
        {
            for (var i = 0; i < locations.Count; i++) if (locations[i].Location.Id == lastId) { index = i; break; }
        }
        index = Math.Clamp(index, 0, Math.Max(0, locations.Count - 1));
        var page = NewPage(index);
        var same = page.Location?.Location.Id == lastId;
        Publish(view with
        {
            Page = page, Previous = same ? view.Previous : null,
            Vertical = same ? view.Vertical : 0, Horizontal = same && page.Location == view.Page.Location ? view.Horizontal : 0
        });
    }

    private CardPage NewPage(int index) => new(locations.Count > index ? locations[index] : null, index,
        locations.Count, fixtureTime ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public void RefreshAge()
    {
        if (!state.Expanded || !view.Page.Current.HasValue() || hidden) return;
        Publish(view with { Page = NewPage(view.Page.Selected) });
        AgeChanged?.Invoke();
    }

    private void SelectCity(int index, int direction = 0)
    {
        if (locations.Count < 2) return;
        index = (index % locations.Count + locations.Count) % locations.Count;
        if (index == view.Page.Selected) return;
        if (direction == 0) direction = index > view.Page.Selected ? 1 : -1;
        var current = NewPage(index);
        Publish(view with
        {
            Page = current, Previous = view.Page, SwitchedAt = Stopwatch.GetTimestamp(),
            Direction = direction, Vertical = 0, Horizontal = 0
        });
        Persist?.Invoke(WeatherJson.ToJson(new { cityIndex = index }));
        if (current.Location is { } loc) ViewLocation?.Invoke(loc.Location.Id);
    }

    // Returns true when the card's text has to be laid out again (language or units changed).
    private bool ReadSettings(JsonElement config)
    {
        var language = Tr.Use(config.Text("language"));
        var units = Units.From(config.Get("units"), Units.Auto(config.Text("language")));
        var unitsChanged = units != CardContent.Units;
        CardContent.Units = units;
        layer = WidgetOptions.ReadLayer(config.Text("layer"));
        locked = config.Flag("positionLocked");
        clickThrough = config.Flag("clickThrough");
        hotkey = Hotkey.From(config.Text("hotkey"));
        Volatile.Write(ref style, GlassStyle.FromConfig(config.Get("glass")));
        return language || unitsChanged;
    }

    // a copy running on a test profile leaves the keyboard to the user's own widget
    private void ApplyHotkey()
    {
        if (options.Isolated) return;
        UnregisterHotKey(Hwnd, 1);
        if (hotkey != null) RegisterHotKey(Hwnd, 1, hotkey.Modifiers | 0x4000, hotkey.Key);   // MOD_NOREPEAT
    }

    public void ApplyConfig(JsonElement config)
    {
        var oldLayer = layer;
        var oldHotkey = hotkey;
        if (ReadSettings(config)) SetLocations(locations);
        if (layer != oldLayer && IsVisible) ApplyLayer();
        if (hotkey != oldHotkey) ApplyHotkey();
        UpdatePassThrough();
        wake();
    }

    public void ApplyCommands(WidgetOptions command, bool requestShow)
    {
        if (command.Layer is { } desired) SetLayer(desired);
        if (command.Locked is { } lockPosition) SetLocked(lockPosition);
        if (command.ClickThrough is { } pass) SetClickThrough(pass);
        if (command.Expanded is { } expanded) Expand(expanded);
        if (command.ResetPosition) ResetPosition();
        if (command.Position is { } p) { Place(p.X, p.Y); Refit(moved: true); }
        if (command.Show != null || requestShow) SetVisible(command.Show ?? true);
        if (command.Menu is { } kind)
        {
            var r = Rect;
            ShowMenu(kind == "tray", new POINT { X = r.Left + (int)((CardState.PAD + 60) * Scale), Y = r.Top + (int)((CardState.PAD + 40) * Scale) });
        }
    }

    private void SetLayer(Layer value)
    {
        layer = value;
        if (IsVisible) ApplyLayer();
        UpdatePassThrough();
        Persist?.Invoke(WeatherJson.ToJson(new { layer = value.ToString().ToLowerInvariant() }));
    }

    private void SetLocked(bool value)
    {
        locked = value;
        Persist?.Invoke(WeatherJson.ToJson(new { positionLocked = value }));
    }

    private void SetClickThrough(bool value)
    {
        clickThrough = value;
        UpdatePassThrough();
        Persist?.Invoke(WeatherJson.ToJson(new { clickThrough = value }));
    }

    public void SetVisible(bool visible)
    {
        if (options.Shots != null || visible == IsVisible) return;
        Volatile.Write(ref hidden, !visible);
        ShowWindow(Hwnd, visible ? 4 : 0);
        if (visible)
        {
            ApplyLayer();
            SetTimer(Hwnd, LayerTimer, 1000, 0);
        }
        else
        {
            KillTimer(Hwnd, LayerTimer);
            SetPassThrough(false);
            ClearHover();
        }
        UpdatePassThrough();
        UpdateCaptureAllowed();
        AgeChanged?.Invoke();
        wake();
    }

    private void Z(nint after)
    {
        settingZ = true;
        try { SetWindowPos(Hwnd, after, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER); }
        finally { settingZ = false; }
    }

    private void ApplyLayer()
    {
        lifted = false;
        switch (layer)
        {
            case Layer.Top: Z(HWND_TOPMOST); break;
            default: Z(HWND_NOTOPMOST); Z(1); CheckDesktop(); break;
        }
    }

    private void CheckDesktop()
    {
        if (layer != Layer.Desktop || moving || hidden || Peeking()) return;
        var desktop = FindWindow("Progman", null);
        bool shown = false;
        for (var hwnd = GetWindow(Hwnd, 0); hwnd != 0; hwnd = GetWindow(hwnd, 2))
        {
            if (hwnd == desktop) { shown = true; break; }
            if (!OnScreen(hwnd) || (GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0) continue;
            break;
        }
        if (shown == lifted) return;
        lifted = shown;
        if (shown) Z(HWND_TOPMOST);
        else { Z(HWND_NOTOPMOST); Z(1); }
    }

    private unsafe bool OnScreen(nint hwnd)
    {
        if (hwnd == Hwnd || !IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;
        int cloaked = 0;
        return DwmGetWindowAttribute(hwnd, 14, &cloaked, sizeof(int)) != 0 || cloaked == 0;
    }

    private void OnForeground(nint hook, uint ev, nint hwnd, int obj, int child, uint thread, uint time)
    {
        // cloak events also come for child objects; only whole windows can change what covers the desktop
        if (ev is EVENT_OBJECT_CLOAKED or EVENT_OBJECT_UNCLOAKED && (obj != 0 || child != 0)) return;
        if (ev == EVENT_OBJECT_REORDER)
        {
            // frequent (any z-order change anywhere): only the cheap check, no settle rounds
            if (layer == Layer.Desktop && !hidden) CheckDesktop();
            return;
        }
        CheckDesktop();
        UpdateCaptureAllowed();
        if (layer == Layer.Desktop && !hidden)
        {
            settleLeft = SettleChecks;
            SetTimer(Hwnd, SettleTimer, SettleMs, 0);
        }
    }

    private void UpdateCaptureAllowed()
    {
        var can = IsVisible && !suspended && options.Shots == null && !IsCovered();
        if (Interlocked.Exchange(ref captureAllowed, can ? 1 : 0) != (can ? 1 : 0)) wake();
    }

    private bool IsCovered()
    {
        var r = Rect;
        var pad = (int)(CardState.PAD * Scale);
        var x = r.Left + pad;
        var y = r.Top + pad;
        var right = x + (int)(CardState.CARD_W * Scale);
        var bottom = y + (int)(state.TargetH * Scale);
        for (var h = GetWindow(Hwnd, GW_HWNDPREV); h != 0; h = GetWindow(h, GW_HWNDPREV))
        {
            if (!OnScreen(h) || (GetWindowLong(h, GWL_EXSTYLE) & (WS_EX_LAYERED | WS_EX_TRANSPARENT)) != 0 ||
                ClassName(h) is "Progman" or "WorkerW") continue;
            if (GetWindowRect(h, out var cover) && cover.Left <= x && cover.Top <= y && cover.Right >= right && cover.Bottom >= bottom)
                return true;
        }
        return false;
    }

    private (float X, float Y) Local(POINT p)
    {
        var r = Rect;
        return ((p.X - r.Left) / Scale - CardState.PAD, (p.Y - r.Top) / Scale - CardState.PAD);
    }

    private bool InCard(float x, float y)
    {
        var h = state.CardH;
        const float w = CardState.CARD_W, r = CardState.RADIUS;
        if (x < 0 || y < 0 || x >= w || y >= h) return false;
        var dx = x - Math.Clamp(x, r, w - r);
        var dy = y - Math.Clamp(y, r, h - r);
        return dx * dx + dy * dy <= r * r;
    }

    private (CardAction Action, int City) Hit(float x, float y)
    {
        var count = view.Page.Count;
        var dotLeft = CardContent.DotsLeft(count);
        if (count > 1 && new CardBounds(dotLeft + 2, 12, count * 14, 26).Contains(x, y))
            return (CardAction.City, (int)((x - dotLeft - 2) / 14));
        if (view.Page.Location == null && InCard(x, y)) return (CardAction.Settings, -1);
        var layout = Volatile.Read(ref panel);
        if (state.Expanded && layout.Page == view.Page && layout.Height != 0 && y >= CardState.CARD_H_COMPACT && y < state.CardH)
        {
            var footer = layout.FooterY + CardState.CARD_H_COMPACT - Math.Clamp(view.Vertical, 0, layout.MaxVertical(state.OpenH));
            if (new CardBounds(PanelGeometry.RefreshX, footer, 28, 28).Contains(x, y)) return (CardAction.Refresh, -1);
            if (new CardBounds(PanelGeometry.SettingsX, footer, 28, 28).Contains(x, y)) return (CardAction.Settings, -1);
            var panelY = y - CardState.CARD_H_COMPACT + Math.Clamp(view.Vertical, 0, layout.MaxVertical(state.OpenH));
            if (layout.Links is { } links)
                for (var i = 0; i < links.Count; i++)
                    if (links[i].Bounds.Contains(x, panelY)) return (CardAction.Link, i);
            // nothing can be clicked while clicks pass through the card, so nothing is pressed either
            if (layout.Warnings is { } warnings && !(layer == Layer.Top && clickThrough))
                for (var i = 0; i < warnings.Count; i++)
                    if (warnings[i].Url.Length > 0 && warnings[i].Bounds.Contains(x, panelY)) return (CardAction.Warning, i);
        }
        return (CardAction.None, -1);
    }

    private void HoverAt(float x, float y)
    {
        var on = InCard(x, y);
        var count = view.Page.Count;
        var dots = on && count > 1 && new CardBounds(CardContent.DotsLeft(count) - 2, 10, count * 14 + 8, 30).Contains(x, y);
        var hit = on ? Hit(x, y) : (CardAction.None, -1);
        var dot = hit.Item1 == CardAction.City ? hit.Item2 : -1;
        var link = hit.Item1 is CardAction.Link or CardAction.Warning ? hit.Item2 : -1;
        Press(hit.Item1 == CardAction.Warning ? 1 : 0);
        state.SetPointerOpacity(on && layer == Layer.Top && clickThrough && Style.FadeLocked ? .22f : 1);   // before Publish wakes the renderer
        if (view.Hover != on || view.DotsHover != dots || view.DotHover != dot || view.ButtonHover != hit.Item1 || view.LinkHover != link)
            Publish(view with { Hover = on, DotsHover = dots, DotHover = dot, ButtonHover = hit.Item1, LinkHover = link });
    }

    // the warnings block: 0 at rest, 1 under the pointer, 2 held down
    private float press;
    private void Press(float depth)
    {
        if (press == depth) return;
        press = depth;
        state.SetPress(depth, AnimationsOn());
        wake();
    }

    private void ClearHover()
    {
        HoverAt(-1, -1);
        wake();
    }

    private void UpdatePassThrough()
    {
        if (hidden) { SetPassThrough(false); return; }
        GetCursorPos(out var p);
        var (x, y) = Local(p);
        bool inWindow = InWindow(p);
        SetPassThrough(layer == Layer.Top && clickThrough || inWindow && !InCard(x, y));
        if (!moving) HoverAt(x, y);
        wake();
    }

    private bool InWindow(POINT p)
    {
        var r = Rect;
        return p.X >= r.Left && p.X < r.Right && p.Y >= r.Top && p.Y < r.Bottom;
    }

    private void SetPassThrough(bool enabled)
    {
        if (enabled == passThrough) return;
        passThrough = enabled;
        int ex = GetWindowLong(Hwnd, GWL_EXSTYLE);
        SetWindowLong(Hwnd, GWL_EXSTYLE, enabled ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT);
        // 10 ms while the cursor crosses the transparent margin; the permanent top-layer click-through only needs
        // main.js's 40 ms (it just fades the card under the pointer)
        if (enabled) SetTimer(Hwnd, PassTimer, layer == Layer.Top && clickThrough ? 40u : 10u, 0);
        else KillTimer(Hwnd, PassTimer);
    }

    private void Track(bool nonClient)
    {
        var t = new TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
            dwFlags = TME_LEAVE | (nonClient ? TME_NONCLIENT : 0), hwndTrack = Hwnd };
        TrackMouseEvent(ref t);
    }

    private void Wheel(nint wp, nint lp)
    {
        // Chromium's deltaY for one notch is 100 px; WHEEL_DELTA is 120. Keep the Electron scroll distance.
        var delta = -HiWord(wp) * 100f / 120f;
        if (delta == 0) return;
        var (x, y) = Local(new POINT { X = LoWord(lp), Y = HiWord(lp) });
        if (y >= CardState.CARD_H_COMPACT && state.Expanded && InCard(x, y))
        {
            var layout = Volatile.Read(ref panel);
            if (layout.Page != view.Page) return;
            var localY = y - CardState.CARD_H_COMPACT + Math.Clamp(view.Vertical, 0, layout.MaxVertical(state.OpenH));
            if (layout.Hours.Contains(x, localY))
                Publish(view with { Horizontal = Math.Clamp(view.Horizontal + delta, 0, layout.MaxHorizontal) });
            else Publish(view with { Vertical = Math.Clamp(view.Vertical + delta, 0, layout.MaxVertical(state.OpenH)) });
            HoverAt(x, y);
            return;
        }
        var now = Environment.TickCount64;
        if (now - lastWheel < 350) return;
        lastWheel = now;
        var dir = Math.Sign(delta);
        SelectCity(view.Page.Selected + dir, dir);
    }

    private void Activate((CardAction Action, int City) hit)
    {
        switch (hit.Action)
        {
            case CardAction.City: SelectCity(hit.City); break;
            case CardAction.Refresh: Refresh?.Invoke(); break;
            case CardAction.Settings: OpenSettings?.Invoke(); break;
            case CardAction.Link when Volatile.Read(ref panel).Links is { } links && hit.City < links.Count: Browse(links[hit.City].Url); break;
        }
    }

    // Web addresses only: the ones of warnings come from the network (AlertService.PageOf checks them, a cache file could be older)
    private static void Browse(string url)
    {
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose(); }
        catch (Exception) { }   // no default browser: the click does nothing
    }

    private unsafe nint ProcessMessage(nint hwnd, uint msg, nint wp, nint lp)
    {
        if (hwnd != Hwnd) return DefWindowProc(hwnd, msg, wp, lp);
        if (msg == taskbarCreated && msg != 0)
        {
            tray?.Add();
            if (IsVisible) ApplyLayer();
            return 0;
        }
        switch (msg)
        {
            case DispatchMessageId:
                while (actions.TryDequeue(out var action)) action();
                return 0;
            case TrayMessage:
                if ((uint)lp == WM_LBUTTONUP) SetVisible(!IsVisible);
                else if ((uint)lp == WM_RBUTTONUP) ShowMenu(true);
                else if ((uint)lp == NIN_BALLOONUSERCLICK && balloon is BalloonKind.Update or BalloonKind.Crash) OpenUpdate?.Invoke();
                else if ((uint)lp == NIN_BALLOONUSERCLICK && balloon == BalloonKind.Weather) Peek();
                return 0;
            case WmHotkey: SetVisible(!IsVisible); return 0;
            case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
            case WM_NCHITTEST:
            {
                if (moving) return HTCAPTION;
                if (layer == Layer.Top && clickThrough) return HTTRANSPARENT;
                var (nx, ny) = Local(new POINT { X = LoWord(lp), Y = HiWord(lp) });
                if (InCard(nx, ny)) return Hit(nx, ny).Action is CardAction.None or CardAction.Warning ? HTCAPTION : HTCLIENT;   // the card can be dragged by its warnings
                SetPassThrough(true);
                return HTTRANSPARENT;
            }
            case WM_SETCURSOR when LoWord(lp) == HTCLIENT:
                SetCursor(LoadCursor(0, 32649));
                return 1;
            case WM_SETCURSOR when LoWord(lp) == HTCAPTION && press > 0:
                SetCursor(LoadCursor(0, 32649));
                return 1;
            case WM_TIMER when wp == PassTimer:
                GetCursorPos(out var p);
                var (hx, hy) = Local(p);
                if (layer == Layer.Top && clickThrough) HoverAt(hx, hy);
                else if (!InWindow(p) || InCard(hx, hy)) { SetPassThrough(false); HoverAt(hx, hy); }
                return 0;
            case WM_TIMER when wp == LayerTimer: CheckDesktop(); UpdateCaptureAllowed(); return 0;
            case WM_TIMER when wp == SettleTimer:
                CheckDesktop();
                if (--settleLeft <= 0 || layer != Layer.Desktop || hidden) { KillTimer(Hwnd, SettleTimer); UpdateCaptureAllowed(); }
                return 0;
            case WM_NCMOUSEMOVE:
            case WM_MOUSEMOVE:
                if (moving) return 0;
                GetCursorPos(out var cursor);
                var (x, y) = Local(cursor);
                HoverAt(x, y);
                Track(msg == WM_NCMOUSEMOVE);
                return 0;
            case WM_NCMOUSELEAVE:
            case WM_MOUSELEAVE:
                if (!moving)
                {
                    UpdatePassThrough();
                    // another window now covers the card under the pointer (a page just opened): nothing stays pressed
                    GetCursorPos(out var left);
                    if (!(layer == Layer.Top && clickThrough) && WindowFromPoint(left) != Hwnd) HoverAt(-1, -1);
                }
                return 0;
            case WM_LBUTTONDOWN:
                GetCursorPos(out var down);
                var (dx, dy) = Local(down);
                pressed = Hit(dx, dy);
                if (pressed.Action != CardAction.None) SetCapture(Hwnd);
                return 0;
            case WM_LBUTTONUP:
                GetCursorPos(out var up);
                var (ux, uy) = Local(up);
                var hit = Hit(ux, uy);
                var isClick = hit == pressed;
                pressed = default;
                ReleaseCapture();
                if (isClick) Activate(hit);
                return 0;
            case 0x0215: pressed = default; return 0;  // WM_CAPTURECHANGED
            case WM_NCLBUTTONDOWN when wp == HTCAPTION: return MoveLoop(hwnd, WM_SYSCOMMAND, SC_MOVE | HTCAPTION, lp);
            case WM_SYSCOMMAND when ((int)wp & 0xFFF0) == SC_MOVE:
                return moving ? DefWindowProc(hwnd, msg, wp, lp) : MoveLoop(hwnd, msg, wp, lp);
            case WM_WINDOWPOSCHANGING:
            {
                var pos = (WINDOWPOS*)lp;
                if (layer == Layer.Desktop && !settingZ) pos->flags |= SWP_NOZORDER;
                if (moving && (pos->flags & SWP_NOMOVE) == 0) ConstrainMove(pos);
                return 0;
            }
            case WM_WINDOWPOSCHANGED:
            {
                var pos = (WINDOWPOS*)lp;
                if (dragged) state.DragMove(pos->x, pos->y, Scale);
                if (!moving) UpdateCaptureAllowed();
                wake();
                return DefWindowProc(hwnd, msg, wp, lp);
            }
            case WM_DPICHANGED:
            {
                Volatile.Write(ref scale, Math.Max(1, (int)(ushort)HiWord(wp)) / 96f);
                var r = *(RECT*)lp;
                if (moving)
                {
                    GetCursorPos(out var at);
                    var x0 = (int)MathF.Round(at.X - grabX * Scale);
                    var y0 = (int)MathF.Round(at.Y - grabY * Scale);
                    SetWindowPos(Hwnd, 0, x0, y0, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                }
                else
                {
                    SetWindowPos(Hwnd, 0, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE);
                    Refit(moved: true);
                }
                wake();
                return 0;
            }
            case WM_MOUSEWHEEL: Wheel(wp, lp); return 0;
            case WM_NCRBUTTONDOWN:
            case WM_CONTEXTMENU: return 0;
            case WM_NCRBUTTONUP:
            case WM_RBUTTONUP: ShowMenu(false); return 0;
            case WM_DISPLAYCHANGE:
                Interlocked.Increment(ref displayRevision);
                if (!moving)
                {
                    var lost = !ValidPosition();
                    if (lost) PlaceDefault();
                    Refit(moved: lost);
                }
                UpdateCaptureAllowed();
                wake();
                return 0;
            case WM_SETTINGCHANGE:
                // a theme, wallpaper or taskbar change must not move the card (main.js never did)
                if (!moving) FitHeight();
                UpdateCaptureAllowed();
                wake();   // the open card may have a new height
                return 0;
            case WmPowerBroadcast:
                if (wp == 4) Sleep(true);
                else if (wp is 7 or 18) Sleep(false);
                return 1;
            case WmSessionChange:
                if (wp == WindowLock) Sleep(true);
                else if (wp == WindowUnlock) Sleep(false);
                return 0;
            case WM_DESTROY:
                Volatile.Write(ref destroyed, true);
                PostQuitMessage(0);
                return 0;
        }
        return DefWindowProc(hwnd, msg, wp, lp);
    }

    private void Sleep(bool value)
    {
        if (suspended == value) return;
        suspended = value;
        if (!value) { Interlocked.Increment(ref displayRevision); Resume?.Invoke(); }
        UpdateCaptureAllowed();
        wake();
    }

    private unsafe nint MoveLoop(nint hwnd, uint msg, nint wp, nint lp)
    {
        GetCursorPos(out cursorStart);
        var r = Rect;
        windowStartX = r.Left;
        windowStartY = r.Top;
        grabX = (cursorStart.X - r.Left) / Scale;
        grabY = (cursorStart.Y - r.Top) / Scale;
        var (downX, downY) = Local(cursorStart);
        var target = InCard(downX, downY) ? Hit(downX, downY) : (CardAction.None, -1);
        var page = target.Item1 == CardAction.Warning && Volatile.Read(ref panel).Warnings is { } warnings ? warnings[target.Item2].Url : null;
        if (page != null) Press(2);
        moving = true;
        dragged = blocked = false;
        SetPassThrough(false);

        int movingContents = 0;
        var known = SystemParametersInfo(0x26, 0, &movingContents, 0);
        var temporary = known && movingContents == 0 && SystemParametersInfo(0x25, 1, null, 0);
        try { DefWindowProc(hwnd, msg, wp, lp); }
        finally
        {
            if (temporary) SystemParametersInfo(0x25, 0, null, 0);
            moving = false;
        }
        if (dragged)
        {
            dragged = false;
            state.DragEnd();
            restTop = null;   // it stays where the user put it
            FitHeight();
            Snap();
            SavePosition();
        }
        else if (!blocked && GetAsyncKeyState(0x1B) >= 0)
        {
            GetCursorPos(out var end);
            var (x, y) = Local(end);
            if (page != null)
            {
                if (InCard(x, y) && Hit(x, y) == target)
                {
                    var layout = Volatile.Read(ref panel);
                    if (AnimationsOn()) state.StartRipple(x, y - CardState.CARD_H_COMPACT + Math.Clamp(view.Vertical, 0, layout.MaxVertical(state.OpenH)));
                    Press(1);
                    Browse(page);
                }
            }
            else if (InCard(x, y) && (y < CardState.CARD_H_COMPACT || !state.Expanded)) Expand(!state.Expanded);
        }
        Slide();   // the steps left out while the button was down
        UpdatePassThrough();
        UpdateCaptureAllowed();
        wake();
        return 0;
    }

    private unsafe void ConstrainMove(WINDOWPOS* p)
    {
        GetCursorPos(out var cursor);
        if (!dragged)
        {
            var dx = (float)cursor.X - cursorStart.X;
            var dy = (float)cursor.Y - cursorStart.Y;
            var far = dx * dx + dy * dy >= 16 * Scale * Scale;
            if (far && locked && !blocked)
            {
                blocked = true;
                Press(0);
                state.Shake();
                Publish(view with { ToastAt = Stopwatch.GetTimestamp() });
            }
            else if (far && !locked)
            {
                dragged = true;
                Press(0);
                state.DragBegin(windowStartX, windowStartY, Scale);
            }
            if (!dragged) { p->x = windowStartX; p->y = windowStartY; return; }
        }
        p->x = (int)MathF.Round(cursor.X - grabX * Scale);
        p->y = (int)MathF.Round(cursor.Y - grabY * Scale);
    }

    private void Expand(bool expanded)
    {
        if (state.Expanded == expanded) return;
        if (expanded)
        {
            Volatile.Write(ref reserveExpanded, true);
            var rect = Rect;
            Place(rect.Left, rect.Top);
            FitHeight();
            StartSlide();
        }
        state.SetExpanded(expanded);
        UpdateCaptureAllowed();
        Persist?.Invoke(WeatherJson.ToJson(new { expanded }));
        AgeChanged?.Invoke();
        wake();
    }

    private float WindowHeight => reserveExpanded ? CardState.WinH : CardState.CompactWinH;
    private void Place(int x, int y) => SetWindowPos(Hwnd, 0, x, y,
        (int)MathF.Round(CardState.WinW * Scale), (int)MathF.Round(WindowHeight * Scale), SWP_NOZORDER | SWP_NOACTIVATE);

    private void PlaceDefault()
    {
        var a = WorkAreaAt(new POINT());
        var s = Scale;
        Place((int)(a.Right - (24 + CardState.CARD_W + CardState.PAD) * s), (int)(a.Top + (24 - CardState.PAD) * s));
    }

    private void ResetPosition()
    {
        PlaceDefault();
        Refit(moved: true);
        SavePosition();
    }

    private void SavePosition()
    {
        var r = Rect;
        PositionChanged?.Invoke(new(r.Left, r.Top, (int)MathF.Round(Scale * 96)));
    }

    private void Snap()
    {
        var r = Rect;
        var a = WorkAreaAt(new POINT { X = r.Left + r.Width / 2, Y = r.Top + (int)(state.TargetH * Scale / 2) });
        var s = Scale;
        var left = r.Left + CardState.PAD * s;
        var top = r.Top + CardState.PAD * s;
        var right = left + CardState.CARD_W * s;
        int x = r.Left, y = r.Top;
        if (MathF.Abs(left - a.Left - 10 * s) <= 18 * s) x = (int)(a.Left + (10 - CardState.PAD) * s);
        if (MathF.Abs(right - a.Right + 10 * s) <= 18 * s) x = (int)(a.Right - (10 + CardState.CARD_W + CardState.PAD) * s);
        if (MathF.Abs(top - a.Top - 10 * s) <= 18 * s) y = (int)(a.Top + (10 - CardState.PAD) * s);
        if (x != r.Left || y != r.Top) Place(x, y);
    }

    private RECT WorkArea()
    {
        var r = Rect;
        return WorkAreaAt(new POINT { X = r.Left + r.Width / 2, Y = r.Top + (int)((CardState.PAD + CardState.CARD_H_COMPACT / 2) * Scale) });
    }

    // the opened card is no higher than the screen it is on
    private void FitHeight()
    {
        if (options.Shots == null)
            state.OpenH = CardPlacement.OpenHeight(WorkArea().Height, Scale, CardState.CARD_H_MAX, CardState.CARD_H_LEAST);
    }

    // the window was put somewhere else (not by dragging) or its screen changed: an open card fits there at once
    private void Refit(bool moved)
    {
        if (moved) restTop = null;
        FitHeight();
        if (!state.Expanded) return;
        StartSlide();
        var r = Rect;
        if (slideTo != r.Top) Place(r.Left, slideTo);
    }

    // An opened card that would run past the bottom of the work area moves up while it grows, and back down as it closes.
    private void StartSlide()
    {
        restTop ??= Rect.Top;   // opened again while still closing: the first place counts
        var a = WorkArea();
        var pad = CardState.PAD * Scale;
        slideTo = (int)MathF.Round(CardPlacement.OpenTop(restTop.Value + pad, state.OpenH, a.Top, a.Bottom, Scale) - pad);
    }

    private void Slide()
    {
        if (restTop is not { } rest || moving) return;
        var top = (int)MathF.Round(CardPlacement.SlideTop(rest, slideTo, state.CardH, CardState.CARD_H_COMPACT, state.OpenH));
        var r = Rect;
        if (top != r.Top) Place(r.Left, top);
    }

    /// <summary>Called by the render thread after each step of the card's height.</summary>
    public void HeightChanged()
    {
        if (slidHeight == state.CardH) return;
        slidHeight = state.CardH;
        Dispatch(Slide);
    }

    // main.js validPosition(): the compact card must lie mostly inside some monitor's work area
    private bool ValidPosition()
    {
        var r = Rect;
        var s = Scale;
        float x = r.Left + CardState.PAD * s, y = r.Top + CardState.PAD * s, w = CardState.CARD_W * s;
        var a = WorkAreaAt(new POINT { X = (int)(x + w / 2), Y = (int)(y + CardState.CARD_H_COMPACT * s / 2) });
        return x + 40 * s > a.Left && x + w - 40 * s < a.Right && y + 20 * s > a.Top && y < a.Bottom - 20 * s;
    }

    // main.js widgetMenuItems() + buildTray(): same labels and order
    private void ShowMenu(bool fromTray, POINT? at = null)
    {
        var layers = new[] { (10, Tr.T("menu.layer.desktop")), (11, Tr.T("menu.layer.top")) };
        var pass = new MenuItem(3, Tr.T("menu.clickThrough"), "", clickThrough && layer == Layer.Top, layer == Layer.Top,
            layer == Layer.Top ? null : Tr.T("menu.clickThrough.hint"));
        var items = fromTray
            ? new List<MenuItem>
            {
                new(6, IsVisible ? Tr.T("menu.hide") : Tr.T("menu.show"), IsVisible ? "" : "", Hint: hotkey?.Label),
                new(1, Tr.T("menu.refresh"), ""),
                MenuItem.Line,
                new(2, Tr.T("menu.lockPosition"), "", locked),
                new(0, Tr.T("menu.layer"), "", Segments: layers, Selected: (int)layer),
                pass,
                MenuItem.Line,
                new(5, Tr.T("menu.settings"), ""),
                new(8, Tr.T("menu.autostart"), "", Autostart.Enabled(options), !options.Isolated),
                new(4, Tr.T("menu.resetPosition"), ""),
                MenuItem.Line,
                new(7, Tr.T("menu.quit"), ""),
            }
            : new List<MenuItem>
            {
                new(1, Tr.T("menu.refresh"), ""),
                new(2, Tr.T("menu.lockPosition"), "", locked),
                new(0, Tr.T("menu.layer"), "", Segments: layers, Selected: (int)layer),
                pass,
                new(4, Tr.T("menu.resetPosition"), ""),
                MenuItem.Line,
                new(5, Tr.T("menu.settings"), ""),
                new(6, Tr.T("menu.hide"), "", Hint: hotkey?.Label),
            };
        POINT cursor;
        if (at is { } p) cursor = p; else GetCursorPos(out cursor);
        var cmd = ContextMenu.Show(items, cursor, sticky: at != null);
        switch (cmd)
        {
            case 1: Refresh?.Invoke(); break;
            case 2: SetLocked(!locked); break;
            case 3: SetClickThrough(!clickThrough); break;
            case 4: ResetPosition(); break;
            case 5: OpenSettings?.Invoke(); break;
            case 6: SetVisible(!IsVisible); break;
            case 7: Close(); break;
            case 8:
                var on = !Autostart.Enabled(options);
                Autostart.Set(options, on);
                Persist?.Invoke(WeatherJson.ToJson(new { autostart = on }));
                break;
            case >= 10 and <= 11: SetLayer((Layer)(cmd - 10)); break;
        }
    }

    // Windows 11 puts new tray icons in the ^ overflow, where users don't find them: say so once (main.js showTrayHintOnce)
    public void ShowTrayHintOnce(bool alreadyShown)
    {
        if (alreadyShown || tray == null || options.Isolated || hotkey is not { } keys) return;
        hintTimer = new System.Threading.Timer(_ => Dispatch(() =>
        {
            balloon = BalloonKind.Hint;
            tray.Balloon(Tr.T("tray.runningTitle", ("app", "Glass Weather")),
                Tr.T("tray.hint", ("hotkey", keys.Label)));
            Persist?.Invoke(WeatherJson.ToJson(new { trayHintShown = true }));
        }), null, 3000, Timeout.Infinite);
    }
    private System.Threading.Timer? hintTimer;

    // A downloaded update, as a Windows notification from the tray icon; clicking it opens the settings window's About page.
    public void NotifyUpdate(string version)
    {
        if (tray == null) return;
        balloon = BalloonKind.Update;
        tray.Balloon(Tr.T("tray.update.title", ("v", version)), Tr.T("tray.update.text"));
    }

    /// <summary>The last run crashed; clicking the notification opens the About page, where it can be reported. False
    /// without a tray icon. Any thread.</summary>
    public bool NotifyCrash()
    {
        if (tray == null) return false;
        Dispatch(() =>
        {
            balloon = BalloonKind.Crash;
            tray.Balloon(Tr.T("tray.crash.title"), Tr.T("tray.crash.text"));
        });
        return true;
    }

    /// <summary>A weather notification about the home location; clicking it brings the opened card to the front.</summary>
    public void NotifyWeather(Notice notice)
    {
        var index = HomeIndex;
        if (tray == null || index < 0) return;
        var (title, text) = CardContent.Notice(notice, NewPage(index));
        balloon = BalloonKind.Weather;
        tray.Balloon(title, text);
    }

    private int HomeIndex => locations.TakeWhile(l => !l.IsHome).Count() is var i && i < locations.Count ? i : -1;

    // The card usually lies under other windows: show it opened, on the home location and above them, until the time is up
    // and the mouse is off it; then it goes back to how it was.
    private const int PeekMs = 10_000;
    private long peekUntil;      // Environment.TickCount64; 0 = not peeking
    private bool peekOpened;

    private void Peek()
    {
        SetVisible(true);
        if (HomeIndex is >= 0 and var home && home != view.Page.Selected) SelectCity(home);
        peekOpened |= !state.Expanded;
        Expand(true);
        if (layer != Layer.Desktop) return;
        peekUntil = Environment.TickCount64 + PeekMs;
        lifted = true;
        Z(HWND_TOPMOST);
        UpdateCaptureAllowed();
    }

    // true while the peek holds the card in front; ends it when it is over
    private bool Peeking()
    {
        if (peekUntil == 0) return false;
        GetCursorPos(out var p);
        var (x, y) = Local(p);
        if (Environment.TickCount64 < peekUntil || InCard(x, y)) return true;
        peekUntil = 0;
        if (peekOpened) Expand(false);
        peekOpened = false;
        return false;
    }

    // the last balloon shown, so a click on the tray hint does not open the update page; not reset when it times out,
    // since the notification can still be clicked later in the notification centre
    private enum BalloonKind { None, Hint, Update, Crash, Weather }
    private BalloonKind balloon;
    private const uint NIN_BALLOONUSERCLICK = 0x405;

    public void Dispose()
    {
        hintTimer?.Dispose();
        tray?.Dispose();
        if (hook != 0) UnhookWinEvent(hook);
        if (minimizeHook != 0) UnhookWinEvent(minimizeHook);
        if (cloakHook != 0) UnhookWinEvent(cloakHook);
        if (reorderHook != 0) UnhookWinEvent(reorderHook);
        if (!options.Isolated) UnregisterHotKey(Hwnd, 1);
        WTSUnRegisterSessionNotification(Hwnd);
        if (!destroyed) DestroyWindow(Hwnd);
    }
}
