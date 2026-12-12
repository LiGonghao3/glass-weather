using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GlassWeather.Settings;

/// <summary>
/// The accent bar of a selection (the navigation column, a tab row) that slides to the new item (design/foundations.md
/// section 3a). The bar is an element on a Canvas; it is described by its two ends along one axis. Moving, the leading end
/// starts at once on a fast-out curve, the trailing end follows a little later on the same curve, so the bar stretches on
/// the way and settles at the new item's length. Driven per frame, so a new target mid-slide continues from where it is.
/// </summary>
internal sealed class SlidingIndicator(FrameworkElement bar, Orientation axis)
{
    private double near = double.NaN, far;               // the ends now (top/bottom or left/right)
    private double fromNear, fromFar, toNear, toFar;
    private TimeSpan? started;
    private bool running;

    /// <summary>Puts the bar over [start, start + length]; slides there when it is already shown and animations are on.</summary>
    public void MoveTo(double start, double length, bool animate)
    {
        bar.Visibility = Visibility.Visible;
        toNear = start; toFar = start + length;
        if (!animate || double.IsNaN(near) || !SystemParameters.ClientAreaAnimation || (near == toNear && far == toFar))
        {
            Stop();
            Apply(toNear, toFar);
            return;
        }
        fromNear = near; fromFar = far;
        started = null;   // the clock starts on the next frame, so a busy first frame does not swallow the start
        if (!running) { CompositionTarget.Rendering += OnFrame; running = true; }
    }

    /// <summary>The target moved (its item was laid out again, a tab turned SemiBold): a slide under way keeps going
    /// to the new place, otherwise the bar just goes there.</summary>
    public void Retarget(double start, double length)
    {
        if (!running) { MoveTo(start, length, animate: false); return; }
        toNear = start; toFar = start + length;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        started ??= now;
        var t = (now - started.Value).TotalMilliseconds;
        var forward = toNear > fromNear || (toNear == fromNear && toFar > fromFar);
        // the leading end is the far end moving forward, the near end moving back
        var lead = Progress(t, 0, Motion.SlideLead.TotalMilliseconds);
        var trail = Progress(t, Motion.SlideTrailDelay.TotalMilliseconds, Motion.SlideTrail.TotalMilliseconds);
        var n = Lerp(fromNear, toNear, forward ? trail : lead);
        var f = Lerp(fromFar, toFar, forward ? lead : trail);
        Apply(n, f);
        if (lead >= 1 && trail >= 1) Stop();
    }

    private static double Progress(double t, double delay, double duration) =>
        Motion.FastOut(Math.Clamp((t - delay) / duration, 0, 1));

    private static double Lerp(double a, double b, double p) => a + (b - a) * p;

    private void Apply(double n, double f)
    {
        near = n; far = f;
        if (axis == Orientation.Vertical) { Canvas.SetTop(bar, n); bar.Height = Math.Max(0, f - n); }
        else { Canvas.SetLeft(bar, n); bar.Width = Math.Max(0, f - n); }
    }

    private void Stop()
    {
        if (!running) return;
        CompositionTarget.Rendering -= OnFrame;
        running = false;
    }
}
