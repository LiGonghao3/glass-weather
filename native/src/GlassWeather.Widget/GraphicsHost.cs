using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.DXGI;
using static GlassWeather.Widget.Native;

namespace GlassWeather.Widget;

internal sealed class GraphicsHost(WidgetWindow window, CardState card, WidgetOptions options, Action<string> log) : IDisposable
{
    [DllImport("kernel32")] private static extern uint WaitForSingleObjectEx(nint handle, uint ms, bool alertable);

    private readonly AutoResetEvent request = new(true);
    private readonly CancellationTokenSource shutdown = new();
    private Thread? thread;
    private string? requestedShot;

    public void Start()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "Glass Weather render" };
        thread.Start();
    }

    public void Wake() => request.Set();
    public void Snapshot(string path) { Interlocked.Exchange(ref requestedShot, path); Wake(); }

    private void Run()
    {
        try
        {
            if (options.Shots is { } path) RenderShots(path);
            else RenderWindow();
        }
        catch (Exception ex)
        {
            log("Graphics initialization failed: " + ex);
            Environment.ExitCode = 1;
        }
        finally { if (!shutdown.IsCancellationRequested) window.Close(); }
    }

    private void RenderShots(string path)
    {
        Directory.CreateDirectory(path);
        var rect = window.Rect;
        using var adapter = FindAdapter(AtCard(rect));
        using var renderer = new GlassRenderer(adapter?.Adapter, window.Hwnd, rect.Width, rect.Height);
        var overflows = new List<string>();
        renderer.Overflows = overflows;
        foreach (var expanded in new[] { false, true })
        {
            card.SetExpanded(expanded, immediate: true);
            var shot = Path.Combine(path, expanded ? "expanded.bmp" : "compact.bmp");
            renderer.Render(card, window.View, rect, null, 1, window.Style, Stopwatch.GetTimestamp(), 1, shot, out var panel);
            if (expanded && panel.MaxVertical > 0)
                renderer.Render(card, window.View with { Vertical = panel.MaxVertical }, rect, null, 1, window.Style,
                    Stopwatch.GetTimestamp(), 1, Path.Combine(path, "expanded-scrolled.bmp"), out _);
        }
        File.WriteAllLines(Path.Combine(path, "overflows.txt"), overflows.Distinct());
    }

    private void RenderWindow()
    {
        var failures = 0;
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                while (!window.IsVisible && !shutdown.IsCancellationRequested) request.WaitOne();
                if (shutdown.IsCancellationRequested) return;
                RenderOutput(ref failures);
            }
            catch (SharpGenException ex)
            {
                if (shutdown.IsCancellationRequested) return;
                // Desktop changes and driver resets can invalidate the D3D device, swap chain and DXGI output together.
                // Never give up: a driver reset, a long lock or an RDP session can take a while. Back off to 5 s.
                log($"Rebuilding graphics after 0x{ex.ResultCode.Code:X8}");
                failures = Math.Min(failures + 1, 20);
                shutdown.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Min(250 * failures, 5000)));
            }
        }
    }

    private void RenderOutput(ref int failures)
    {
        var rect = window.Rect;
        var monitor = MonitorFromPoint(AtCard(rect), MONITOR_DEFAULTTONEAREST);
        var revision = window.DisplayRevision;
        using var binding = FindAdapter(AtCard(rect));
        using var renderer = new GlassRenderer(binding?.Adapter, window.Hwnd, rect.Width, rect.Height);
        using var capture = binding == null ? null
            : new DesktopCapture(renderer.Device, renderer.Ctx, CaptureRect, Wake, log);
        if (capture != null)
        {
            capture.MaxFps = options.BackgroundFps;
            capture.Start(binding!.Output);
            capture.SetEnabled(window.CaptureAllowed);
        }

        var animating = false;
        var last = Stopwatch.GetTimestamp();
        while (!shutdown.IsCancellationRequested)
        {
            if (!animating && !request.WaitOne(0))
            {
                request.WaitOne();
                last = Stopwatch.GetTimestamp();
            }
            else request.WaitOne(0);
            if (shutdown.IsCancellationRequested) return;
            capture?.SetEnabled(window.CaptureAllowed);
            if (!window.IsVisible) { animating = false; continue; }

            rect = window.Rect;
            if (window.DisplayRevision != revision || MonitorFromPoint(AtCard(rect), MONITOR_DEFAULTTONEAREST) != monitor) return;
            renderer.Resize(rect.Width, rect.Height);
            WaitForSingleObjectEx(renderer.FrameWait, 100, true);
            var now = Stopwatch.GetTimestamp();
            var delta = (float)Math.Clamp(Stopwatch.GetElapsedTime(last, now).TotalSeconds, 1d / 240, .05);
            last = now;
            animating = card.Step(delta);
            var shot = Interlocked.Exchange(ref requestedShot, null);
            animating |= renderer.Render(card, window.View, rect, window.CaptureAllowed ? capture : null,
                window.Scale, window.Style, now, delta, shot, out var panel);
            window.UpdatePanel(panel);
            if (!animating) window.CompactSettled();
            failures = 0;
        }
    }

    private POINT AtCard(RECT rect) => new()
    {
        X = rect.Left + rect.Width / 2,
        Y = rect.Top + (int)((CardState.PAD + card.TargetH / 2) * window.Scale)
    };

    private RECT CaptureRect()
    {
        var rect = window.Rect;
        rect.Bottom = rect.Top + (int)((card.TargetH + 2 * CardState.PAD) * window.Scale);
        return rect;
    }

    private sealed record OutputBinding(IDXGIAdapter1 Adapter, IDXGIOutput1 Output) : IDisposable
    {
        public void Dispose() { Output.Dispose(); Adapter.Dispose(); }
    }

    private static OutputBinding? FindAdapter(POINT pt)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                using (output)
                {
                    var d = output.Description;
                    var r = d.DesktopCoordinates;
                    if (d.AttachedToDesktop && pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom)
                        return new(adapter, output.QueryInterface<IDXGIOutput1>());
                }
            }
            adapter.Dispose();
        }
        return null;
    }

    public void Dispose()
    {
        shutdown.Cancel();
        Wake();
        thread?.Join();
        request.Dispose();
        shutdown.Dispose();
    }
}
