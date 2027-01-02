using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using GlassWeather.Core;
using GlassWeather.Core.Storage;
using SharpGen.Runtime;
using Vortice.DXGI;
using static GlassWeather.Widget.Native;

namespace GlassWeather.Widget;

internal sealed class GraphicsHost(WidgetWindow window, CardState card, WidgetOptions options, Action<string> log, Action<Exception> failed) : IDisposable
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
            if (options.Shots is { } film && options.Film != null) RenderFilm(options.Film, film);
            else if (options.Shots is { } path) RenderShots(path);
            else RenderWindow();
        }
        catch (Exception ex)
        {
            log("Graphics initialization failed: " + ex);
            failed(ex);
            Environment.ExitCode = 1;
        }
        finally { if (!shutdown.IsCancellationRequested) window.Close(); }
    }

    private void RenderShots(string path)
    {
        Directory.CreateDirectory(path);
        var rect = window.Rect;
        using var adapter = FindAdapter(AtCard(rect));
        // over a picture (README images): 200 %, with --pos as the window's place in the picture
        var scale = options.Backdrop == null ? 1 : 2;
        if (scale > 1)
        {
            var at = options.Position ?? default;
            rect = new RECT { Left = at.X, Top = at.Y, Right = at.X + rect.Width * scale, Bottom = at.Y + rect.Height * scale };
        }
        using var renderer = new GlassRenderer(adapter?.Adapter, window.Hwnd, rect.Width, rect.Height);
        if (options.Backdrop != null) renderer.SetBackdrop(options.Backdrop, options.BackdropTurns);
        var overflows = new List<string>();
        renderer.Overflows = overflows;
        foreach (var expanded in new[] { false, true })
        {
            card.SetExpanded(expanded, immediate: true);
            var shot = Path.Combine(path, expanded ? "expanded.bmp" : "compact.bmp");
            renderer.Render(card, window.View, rect, null, scale, window.Style, Stopwatch.GetTimestamp(), 1, shot, out var panel);
            if (expanded && panel.MaxVertical(card.OpenH) > 0)
                renderer.Render(card, window.View with { Vertical = panel.MaxVertical(card.OpenH) }, rect, null, scale, window.Style,
                    Stopwatch.GetTimestamp(), 1, Path.Combine(path, "expanded-scrolled.bmp"), out _);
        }
        File.WriteAllLines(Path.Combine(path, "overflows.txt"), overflows.Distinct());
    }

    // The README's animations (design/tools/readme-shots.py): the real card physics and glass, at a fixed pace instead of
    // the screen's. The file: { scale, fps, frames: [{ x, y, drag, expanded, backdrop?, press?, click?, row?, scroll? }] }, x and y being the window's
    // place in the picture, press the depth of the warnings block (0, 1, 2),
    // click where on the panel it is clicked ([x, y]), row the warning under the pointer and scroll how far the panel is scrolled. Writes one BMP of the window per frame.
    private void RenderFilm(string script, string path)
    {
        const int substeps = 4;
        Directory.CreateDirectory(path);
        using var doc = JsonDocument.Parse(File.ReadAllText(script));
        var scale = (float)doc.RootElement.Num("scale")!.Value;
        var step = 1 / (doc.RootElement.Num("fps")!.Value * substeps);
        int width = (int)(CardState.WinW * scale), height = (int)(CardState.WinH * scale);
        using var adapter = FindAdapter(AtCard(window.Rect));
        using var renderer = new GlassRenderer(adapter?.Adapter, window.Hwnd, width, height);
        double clock = 0, x = 0, y = 0;
        card.Clock = () => clock;
        var dragging = false;
        var index = 0;
        foreach (var frame in doc.RootElement.Get("frames").Rows())
        {
            double toX = frame.Num("x")!.Value, toY = frame.Num("y")!.Value;
            if (frame.Text("backdrop") is { } picture) renderer.SetBackdrop(picture);
            card.SetExpanded(frame.Flag("expanded"), immediate: index == 0);
            if (index == 0) (x, y) = (toX, toY);
            card.SetPress((float)(frame.Num("press") ?? 0));
            if (frame.Get("click").Rows().ToArray() is [var clickX, var clickY]) card.StartRipple((float)clickX.GetDouble(), (float)clickY.GetDouble());
            if (frame.Flag("drag") != dragging)
            {
                dragging = !dragging;
                if (dragging) card.DragBegin((float)x, (float)y, scale);
                else card.DragEnd();
            }
            for (var i = 1; i <= substeps; i++)
            {
                clock += step;
                if (dragging) card.DragMove((float)(x + (toX - x) * i / substeps), (float)(y + (toY - y) * i / substeps), scale);
                card.Step((float)step);
            }
            (x, y) = (toX, toY);
            int left = (int)Math.Round(x), top = (int)Math.Round(y);
            var view = window.View with { Vertical = (float)(frame.Num("scroll") ?? 0) };
            if (frame.Num("row") is { } row) view = view with { ButtonHover = CardAction.Warning, LinkHover = (int)row };
            renderer.Render(card, view, new RECT { Left = left, Top = top, Right = left + width, Bottom = top + height }, null, scale,
                window.Style, (long)(clock * Stopwatch.Frequency), (float)step * substeps, Path.Combine(path, $"{index++:D4}.bmp"), out _);
        }
    }

    private void RenderWindow()
    {
        var failures = 0;
        var repeats = new RepeatLog(log);
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                while (!window.IsVisible && !shutdown.IsCancellationRequested) request.WaitOne();
                if (shutdown.IsCancellationRequested) return;
                RenderOutput(ref failures, repeats.Write);
            }
            catch (SharpGenException ex)
            {
                if (shutdown.IsCancellationRequested) return;
                // Desktop changes and driver resets can invalidate the D3D device, swap chain and DXGI output together.
                // Never give up: a driver reset, a long lock or an RDP session can take a while. Back off to 5 s.
                repeats.Write($"Rebuilding graphics after 0x{ex.ResultCode.Code:X8}");
                failures = Math.Min(failures + 1, 20);
                shutdown.Token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(Math.Min(250 * failures, 5000)));
            }
        }
    }

    private void RenderOutput(ref int failures, Action<string> repeated)
    {
        var rect = window.Rect;
        var monitor = MonitorFromPoint(AtCard(rect), MONITOR_DEFAULTTONEAREST);
        var revision = window.DisplayRevision;
        using var binding = FindAdapter(AtCard(rect));
        using var renderer = new GlassRenderer(binding?.Adapter, window.Hwnd, rect.Width, rect.Height);
        using var capture = binding == null ? null
            : new DesktopCapture(binding.Adapter, renderer.Device, CaptureRect, Wake, repeated);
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
            if (shutdown.IsCancellationRequested || capture?.DeviceLost == true) return;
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
            window.HeightChanged();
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
        Y = rect.Top + (int)((CardState.PAD + card.CardH / 2) * window.Scale)   // the height now: an opening card is still on its way up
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
        // the nearest one: the middle of a card hanging over the edge of the desktop is on no screen
        var monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
            {
                using (output)
                {
                    var d = output.Description;
                    if (d.AttachedToDesktop && d.Monitor == monitor)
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
