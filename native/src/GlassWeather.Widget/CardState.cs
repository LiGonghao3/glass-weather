using System.Diagnostics;

namespace GlassWeather.Widget;

// Card animation state. The UI thread sets targets and feeds drag samples; the render thread steps the physics.
// Constants are copied from src/renderer/app.js (frame()) so the motion matches the Electron widget.
internal sealed class CardState
{
    public const float PAD = 28, CARD_W = 340, CARD_H_COMPACT = 176, CARD_H_MAX = 600, CARD_H_LEAST = 240, RADIUS = 28, BEZEL = 26;
    public static float WinW => CARD_W + PAD * 2;
    public static float WinH => CARD_H_MAX + PAD * 2;
    public static float CompactWinH => CARD_H_COMPACT + PAD * 2;

    readonly object _lock = new();

    /// <summary>Seconds, for the speed of a drag. Only --film replaces it, to render at its own pace.</summary>
    internal Func<double> Clock = () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    // targets (UI thread)
    float _targetH = CARD_H_COMPACT, _openH = CARD_H_MAX, _targetOpacity = 1;
    bool _expanded;
    bool _dragging;
    double _lastSampleT; float _lastX, _lastY; bool _haveSample;
    float _velX, _velY;              // logical px / s, written by drag samples, decayed by Step

    // animated (render thread)
    public float CardH = CARD_H_COMPACT, Opacity = 1;
    public float Ox, Oy, Sx = 1, Sy = 1;
    float _vox, _voy, _vsx, _vsy;
    public float Speed;

    // The warnings block, a button in the glass (design/foundations.md 1.2): Press is 0 at rest, 1 under the pointer, 2 held
    // down; a click sends a ripple from (RippleX, RippleY), panel coordinates, and Ripple is its age from 0 to 1 (over).
    public const float PressShrink = .015f, RippleSeconds = .55f;
    public float Press, Ripple = 1, RippleX, RippleY;
    float _vpress, _targetPress;
    public float PressScale => 1 - PressShrink * Press;

    /// <param name="animate">False when Windows' animation effects are off: the block changes at once.</param>
    public void SetPress(float target, bool animate = true)
    {
        lock (_lock)
        {
            _targetPress = target;
            if (!animate) { Press = target; _vpress = 0; }
        }
    }

    public void StartRipple(float x, float y) { lock (_lock) { RippleX = x; RippleY = y; Ripple = 0; } }

    public bool Expanded { get { lock (_lock) return _expanded; } }

    public void SetExpanded(bool v, bool immediate = false)
    {
        lock (_lock)
        {
            _expanded = v;
            _targetH = v ? _openH : CARD_H_COMPACT;
            if (immediate) CardH = _targetH;
        }
    }

    /// <summary>Height of the opened card: CARD_H_MAX, less on a screen too low for it (WidgetWindow.FitHeight).</summary>
    public float OpenH
    {
        get { lock (_lock) return _openH; }
        set { lock (_lock) { _openH = value; if (_expanded) _targetH = value; } }
    }
    public float TargetH { get { lock (_lock) return _targetH; } }
    public void SetPointerOpacity(float opacity) { lock (_lock) _targetOpacity = opacity; }

    public void DragBegin(float x, float y, float scale) { lock (_lock) { _dragging = true; _haveSample = false; Feed(x, y, scale); } }
    public void DragMove(float x, float y, float scale) { lock (_lock) Feed(x, y, scale); }
    public void DragEnd() { lock (_lock) { _dragging = false; } }

    // locked position: the "shake" from app.js onDragBlocked
    public void Shake()
    {
        lock (_lock) _velX += 900;
        _ = Task.Delay(90).ContinueWith(_ => { lock (_lock) _velX -= 1500; });
    }

    // Deltas are converted on the current monitor so a DPI change never creates an artificial velocity.
    void Feed(float x, float y, float scale)
    {
        double t = Clock();
        if (_haveSample)
        {
            double dt = Math.Max(0.001, t - _lastSampleT);
            _velX = (float)(_velX * 0.6 + (x - _lastX) / (scale * dt) * 0.4);
            _velY = (float)(_velY * 0.6 + (y - _lastY) / (scale * dt) * 0.4);
        }
        _lastX = x; _lastY = y; _lastSampleT = t; _haveSample = true;
    }

    static float Clamp(float v, float a, float b) => v < a ? a : v > b ? b : v;

    // returns true while something is still moving
    public bool Step(float dt)
    {
        dt = Math.Min(0.05f, dt);
        bool animating = false;
        float targetH, targetOp, vx, vy; bool dragging;
        lock (_lock)
        {
            targetH = _targetH; targetOp = _targetOpacity; dragging = _dragging;
            if (!dragging) { var d = MathF.Exp(-dt * 10); _velX *= d; _velY *= d; }
            vx = _velX; vy = _velY;
        }

        if (MathF.Abs(targetH - CardH) > 0.3f) { CardH += (targetH - CardH) * (1 - MathF.Exp(-dt * 14)); animating = true; }
        else CardH = targetH;
        if (MathF.Abs(targetOp - Opacity) > 0.005f) { Opacity += (targetOp - Opacity) * (1 - MathF.Exp(-dt * 12)); animating = true; }
        else Opacity = targetOp;

        lock (_lock)
        {
            if (Press != _targetPress)
            {
                animating = true;
                for (var i = 0; i < 2; i++) Spring(ref Press, ref _vpress, _targetPress, 500, 34, dt / 2);
                if (MathF.Abs(Press - _targetPress) < .004f && MathF.Abs(_vpress) < .05f) { Press = _targetPress; _vpress = 0; }
            }
            if (Ripple < 1) { Ripple = Math.Min(1, Ripple + dt / RippleSeconds); animating = true; }
        }

        const float k = 220, c = 15;
        float tox = Clamp(-vx * 0.006f, -10, 10), toy = Clamp(-vy * 0.006f, -10, 10);
        float ax = MathF.Abs(vx) / 2500, ay = MathF.Abs(vy) / 2500;
        float tsx = 1 + Clamp(ax, 0, 1) * 0.05f - Clamp(ay, 0, 1) * 0.025f;
        float tsy = 1 + Clamp(ay, 0, 1) * 0.05f - Clamp(ax, 0, 1) * 0.025f;
        Spring(ref Ox, ref _vox, tox, k, c, dt);
        Spring(ref Oy, ref _voy, toy, k, c, dt);
        Spring(ref Sx, ref _vsx, tsx, k, c, dt);
        Spring(ref Sy, ref _vsy, tsy, k, c, dt);
        bool jelly = MathF.Abs(Ox) + MathF.Abs(Oy) + MathF.Abs(Sx - 1) + MathF.Abs(Sy - 1) + MathF.Abs(_vox) + MathF.Abs(_voy) > 0.02f;
        if (!jelly) { Ox = Oy = 0; Sx = Sy = 1; _vox = _voy = _vsx = _vsy = 0; }
        Speed = MathF.Sqrt(vx * vx + vy * vy);
        return animating || jelly || dragging || Speed > 5;
    }

    static void Spring(ref float x, ref float v, float target, float k, float c, float dt)
    {
        float a = k * (target - x) - c * v; v += a * dt; x += v * dt;
    }
}
