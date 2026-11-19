using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.DXGI;
using static GlassSpike.Native;

namespace GlassSpike;

internal sealed class Options
{
    public Layer Layer = Layer.Top;
    public bool Layered = true;        // WS_EX_LAYERED so WS_EX_TRANSPARENT can make the margin click-through
    public bool PassThrough = true;    // toggle WS_EX_TRANSPARENT outside the card
    public int? X, Y;
    public string? Shot;               // save one rendered frame as BMP after 2 s, then keep running
    public int ExitAfterSec;           // 0 = run until closed
    public int BgFps = 60;             // max background-driven refreshes per second (0 = every desktop frame)
    public bool Exclude = true;        // WDA_EXCLUDEFROMCAPTURE (off only to screenshot the real screen)
    public bool Diag;
    public bool BgWake = true;         // re-render when the background behind the card changes
    public static Options Parse(string[] args)
    {
        var o = new Options();
        foreach (var a in args)
        {
            if (a.StartsWith("--layer=")) o.Layer = Enum.Parse<Layer>(a[8..], true);
            else if (a == "--no-layered") o.Layered = false;
            else if (a == "--no-passthrough") o.PassThrough = false;
            else if (a.StartsWith("--pos=")) { var p = a[6..].Split(','); o.X = int.Parse(p[0]); o.Y = int.Parse(p[1]); }
            else if (a.StartsWith("--shot=")) o.Shot = a[7..];
            else if (a.StartsWith("--exit-after=")) o.ExitAfterSec = int.Parse(a[13..]);
            else if (a.StartsWith("--bg-fps=")) o.BgFps = int.Parse(a[9..]);
            else if (a == "--no-bg-wake") o.BgWake = false;
            else if (a == "--no-exclude") o.Exclude = false;
            else if (a == "--diag") o.Diag = true;
        }
        return o;
    }
}

internal static class Log
{
    static readonly object L = new();
    static string _path = "";
    public static void Init(string path) { _path = path; File.WriteAllText(path, ""); }
    public static void Write(string s)
    {
        lock (L) File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} {s}{Environment.NewLine}");
    }
}

internal static class Program
{
    [DllImport("kernel32")] static extern uint WaitForSingleObjectEx(nint h, uint ms, bool alertable);

    static volatile bool _running = true;
    static int _dirty = 1;
    static readonly AutoResetEvent Wake = new(false);
    static void Poke() { Interlocked.Exchange(ref _dirty, 1); Wake.Set(); }

    [STAThread]
    static int Main(string[] args)
    {
        var o = Options.Parse(args);
        Log.Init(Path.Combine(AppContext.BaseDirectory, "spike.log"));
        Log.Write($"GlassSpike start {Environment.OSVersion.Version} args: {string.Join(' ', args)}");
        try { return Run(o); }
        catch (Exception e) { Log.Write("FATAL " + e); return 1; }
    }

    // the DXGI output (and its adapter) under a desktop point
    static (IDXGIAdapter1 adapter, IDXGIOutput1 output)? OutputAt(IDXGIFactory1 f, POINT p)
    {
        for (uint a = 0; f.EnumAdapters1(a, out var ad).Success; a++)
        {
            for (uint i = 0; ad.EnumOutputs(i, out var o).Success; i++)
            {
                var d = o.Description.DesktopCoordinates;
                if (p.X >= d.Left && p.X < d.Right && p.Y >= d.Top && p.Y < d.Bottom) return (ad, o.QueryInterface<IDXGIOutput1>());
                o.Dispose();
            }
            ad.Dispose();
        }
        return null;
    }

    static int Run(Options o)
    {
        var state = new CardState();
        var win = new WidgetWindow(o, state, Poke);
        var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        var r0 = win.Rect;
        var found = OutputAt(factory, new POINT { X = r0.Left + r0.Width / 2, Y = r0.Top + r0.Height / 2 })
                    ?? throw new InvalidOperationException("no DXGI output under the window");
        var adapterLuid = found.adapter.Description1.Luid;
        Log.Write($"adapter {found.adapter.Description1.Description} output {found.output.Description.DeviceName}");

        var renderer = new GlassRenderer(found.adapter, win.Hwnd, r0.Width, r0.Height);
        var capture = new DesktopCapture(renderer.Device, renderer.Ctx, () => win.Rect, () => { if (o.BgWake) Poke(); }) { MaxFps = o.BgFps };
        capture.Start(found.output);

        int pendW = 0, pendH = 0;
        win.SizeChanged += (w, h) => { Volatile.Write(ref pendW, w); Volatile.Write(ref pendH, h); Poke(); };
        string curOutput = found.output.Description.DeviceName;
        win.Moved += () =>
        {
            var r = win.Rect;
            var f = OutputAt(factory, new POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 });
            if (f is { } x && x.output.Description.DeviceName != curOutput)
            {
                if (x.adapter.Description1.Luid.Equals(adapterLuid)) { curOutput = x.output.Description.DeviceName; capture.SetOutput(x.output); }
                else Log.Write("window moved to an output on another adapter (not handled in the spike)");
            }
            Poke();
        };

        // ---- render thread: sleeps until something changes; while animating it is paced by the swap chain (vsync)
        long frames = 0, renderTicks = 0, latencySum = 0, latencyN = 0, lastBgQpc = 0, hoverLatSum = 0, hoverLatN = 0, lastHoverQpc = 0;
        if (o.Shot != null) _ = Task.Delay(2000).ContinueWith(_ => { renderer.ShotPath = o.Shot; Poke(); });
        var rt = new Thread(() =>
        {
            long last = Stopwatch.GetTimestamp();
            while (_running)
            {
                long now = Stopwatch.GetTimestamp();
                bool anim = state.Step((float)((now - last) / (double)Stopwatch.Frequency));
                last = now;
                bool dirty = Interlocked.Exchange(ref _dirty, 0) == 1;
                if (!anim && !dirty && renderer.ShotPath == null) { Wake.WaitOne(1000); last = Stopwatch.GetTimestamp(); continue; }

                int w = Volatile.Read(ref pendW), h = Volatile.Read(ref pendH);
                if (w > 0) { renderer.Resize(w, h); Volatile.Write(ref pendW, 0); }
                WaitForSingleObjectEx(renderer.FrameWait, 100, true);

                long t0 = Stopwatch.GetTimestamp();
                renderer.Render(state, win.Rect, capture.OutputRect, capture.HasFrame ? capture.CopySrv : null, win.Scale,
                    "23°", win.Cities[win.City] + " · 多云");
                long t1 = Stopwatch.GetTimestamp();
                frames++; renderTicks += t1 - t0;
                long bg = capture.LastPresentQpc;
                if (bg != 0 && bg != lastBgQpc) { lastBgQpc = bg; latencySum += t1 - bg; latencyN++; }
                long hq = state.HoverChangedQpc;
                if (hq != 0 && hq != lastHoverQpc) { lastHoverQpc = hq; hoverLatSum += t1 - hq; hoverLatN++; }
            }
        }) { IsBackground = true, Name = "render", Priority = ThreadPriority.AboveNormal };
        rt.Start();

        // ---- stats every 5 s
        var proc = Process.GetCurrentProcess();
        var cpu0 = proc.TotalProcessorTime; var wall0 = Stopwatch.GetTimestamp(); long f0 = 0, acq0 = 0, rel0 = 0;
        var statTimer = new Timer(_ =>
        {
            proc.Refresh();
            var cpu = proc.TotalProcessorTime; long wall = Stopwatch.GetTimestamp();
            double secs = (wall - wall0) / (double)Stopwatch.Frequency;
            double cpuPct = (cpu - cpu0).TotalSeconds / secs * 100;
            long f = Interlocked.Read(ref frames);
            Log.Write($"stats {secs:0.0}s: frames {f - f0} ({(f - f0) / secs:0.0} fps), cpu {cpuPct:0.00}% of one core, ws {proc.WorkingSet64 / 1048576.0:0.0} MB, private {proc.PrivateMemorySize64 / 1048576.0:0.0} MB, " +
                      $"dda acquired {capture.Acquired - acq0} relevant {capture.Relevant - rel0} lost {capture.Lost}, " +
                      $"render cpu {(f > 0 ? renderTicks * 1000.0 / Stopwatch.Frequency / f : 0):0.00} ms/frame, " +
                      $"bg->present {(latencyN > 0 ? latencySum * 1000.0 / Stopwatch.Frequency / latencyN : 0):0.0} ms (n={latencyN}), " +
                      $"hover->present {(hoverLatN > 0 ? hoverLatSum * 1000.0 / Stopwatch.Frequency / hoverLatN : 0):0.0} ms (n={hoverLatN})");
            cpu0 = cpu; wall0 = wall; f0 = f; acq0 = capture.Acquired; rel0 = capture.Relevant;
        }, null, 5000, 5000);

        win.Show();
        if (o.ExitAfterSec > 0) _ = Task.Delay(o.ExitAfterSec * 1000).ContinueWith(_ => PostMessage(win.Hwnd, WM_CLOSE, 0, 0));

        while (GetMessage(out var msg, 0, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessage(ref msg); }

        _running = false; Wake.Set(); rt.Join(1000);
        statTimer.Dispose();
        capture.Dispose(); renderer.Dispose();
        Log.Write("exit");
        return 0;
    }
}
