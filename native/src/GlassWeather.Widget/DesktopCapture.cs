using System.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Vortice;
using GlassWeather.Core.Display;
using GlassWeather.Core.Storage;
using static GlassWeather.Widget.Native;

namespace GlassWeather.Widget;

// DXGI Desktop Duplication of ONE output, on a background thread.
// Keeps a persistent GPU copy of the whole output (only dirty/move rects are copied per frame, GPU->GPU), so the
// renderer can crop "what is behind the window" at any window position without waiting for a new desktop frame.
// It only wakes the renderer when a changed rect touches the area around the window. Our own windows are excluded
// from the duplicated image by WCA_EXCLUDED_FROM_DDA (WidgetWindow).
// A changed rect alone is not enough: drawing the card makes Windows report the card's own place as changed, with the same
// pixels behind it as before, and waking for that redrew a still card 59 times a second (Windows 11 26300). So the area is
// also compared with the copy, pixel by pixel (PixelDifference).
// It has a D3D device of its own: AcquireNextFrame keeps its device locked while it waits for a frame, and on a shared
// device the renderer then stood still, for seconds, whenever nothing on the desktop changed. The copy is a texture both
// devices open; its keyed mutex keeps the GPU from reading it half written.
internal sealed class DesktopCapture : IDisposable
{
    readonly ID3D11Device _dev;
    readonly ID3D11DeviceContext _ctx;
    readonly ID3D11Device _renderer;
    readonly PixelDifference _difference;
    readonly Func<RECT> _interest;          // desktop rect (physical) whose changes matter
    readonly Action _changed;
    readonly Thread _thread;
    readonly ManualResetEventSlim _enabled = new(false), _stopping = new(false);
    readonly Action<string> _log;
    volatile bool _stop;

    // Copy, its views and its stamp belong together: both threads hold this while they queue work on the copy
    readonly Lock _gate = new();
    ID3D11Texture2D? _copy;
    ID3D11ShaderResourceView? _copySrv;
    IDXGIKeyedMutex? _writing, _reading;

    IDXGIOutput1? _output;
    IDXGIOutputDuplication? _dup;
    bool _needFull = true;
    RawRect[] _dirty = new RawRect[64];
    OutduplMoveRect[] _moves = new OutduplMoveRect[16];

    public ID3D11ShaderResourceView? CopySrv { get; private set; }   // for the renderer, between BeginRead and EndRead
    public RECT OutputRect { get; private set; }   // desktop coordinates of the duplicated output
    public int Turns { get; private set; }        // a rotated screen: its image comes unrotated (ScreenRotation)
    public bool HasFrame { get; private set; }
    public bool DeviceLost { get; private set; }  // for good: the renderer has to start over

    // stats (read by the logger)
    public long Acquired, Relevant, Timeouts, Lost;
    public long CopyQpc;                           // QPC of the newest desktop frame in the copy

    public DesktopCapture(IDXGIAdapter1 adapter, ID3D11Device renderer, Func<RECT> interest, Action changed, Action<string> log)
    {
        _renderer = renderer; _interest = interest; _changed = changed;
        _log = log;
        // a few commands per frame: a worker thread of the driver's own costs more (2 % of a core) than it saves
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.PreventInternalThreadingOptimizations, GlassRenderer.Levels, out _dev, out _ctx).CheckError();
        _difference = new PixelDifference(_dev, _ctx);
        _thread = new Thread(Run) { IsBackground = true, Name = "dda", Priority = ThreadPriority.AboveNormal };
    }

    public void Start(IDXGIOutput1 output)
    {
        _output = output;
        var rect = output.Description.DesktopCoordinates;
        OutputRect = new RECT { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };
        Turns = Math.Max(0, (int)output.Description.Rotation - 1);   // DXGI_MODE_ROTATION: 0 unspecified, 1 identity, 2 = 90° ...
        _thread.Start();
    }

    public void SetEnabled(bool enabled)
    {
        if (enabled) _enabled.Set();
        else _enabled.Reset();
    }

    void Run()
    {
        // The desktop can be out of reach for hours (a remote session, an exclusive full-screen game): wait longer after
        // each failure, and don't write the same line each time (_log is a RepeatLog).
        var failures = 0;
        void Retry(string message)
        {
            _log(message);
            if (_dev.DeviceRemovedReason.Failure) { DeviceLost = _stop = true; _changed(); return; }
            _stopping.Wait(RepeatLog.RetryDelay(++failures));
        }
        while (!_stop)
        {
            if (!_enabled.IsSet)
            {
                _dup?.Dispose();
                _dup = null;
                _enabled.Wait();
                if (_stop) break;
            }
            if (_dup == null)
            {
                try { _dup = _output!.DuplicateOutput(_dev); _needFull = true; }
                catch (Exception e) { Retry("Desktop duplication unavailable: " + e.Message); continue; }
            }

            var r = _dup.AcquireNextFrame(500, out var info, out var res);
            if (r.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code) { Timeouts++; failures = 0; continue; }
            if (r.Failure)
            {
                Lost++;
                _dup.Dispose(); _dup = null;
                Retry($"Desktop duplication lost (0x{r.Code:X8}).");
                continue;
            }
            failures = 0;
            try
            {
                if (info.LastPresentTime == 0) continue;     // pointer-only update
                Acquired++;
                using var tex = res!.QueryInterface<ID3D11Texture2D>();
                bool relevant = CopyChanged(tex, info);
                if (relevant)
                {
                    Relevant++;
                    _changed();
                }
            }
            catch (SharpGen.Runtime.SharpGenException e)
            {
                _log("Desktop frame copy failed: " + e.Message);
                _needFull = true;
                _changed();
            }
            finally
            {
                res?.Dispose();
                try { _dup?.ReleaseFrame(); } catch { }
            }
            // Cap how often we take desktop frames: DXGI accumulates and coalesces the dirty rects in between, so
            // nothing is lost, it just arrives at most MaxFps times per second (a 279 Hz monitor + a video
            // wallpaper would otherwise wake us on every refresh).
            if (MaxFps > 0) PreciseSleep.Until(_lastAcquire + Stopwatch.Frequency / MaxFps);
            _lastAcquire = Stopwatch.GetTimestamp();
        }
    }

    public int MaxFps = 60;
    long _lastAcquire;

    /// <summary>The renderer may read CopySrv, HasFrame and CopyQpc until EndRead.</summary>
    public void BeginRead() { _gate.Enter(); }
    public void EndRead() { _gate.Exit(); }

    /// <summary>Around the draw that samples CopySrv, inside BeginRead: the GPU finishes writing the copy first.</summary>
    public void AcquireCopy() => _reading!.AcquireSync(0, MutexWait);
    public void ReleaseCopy() => _reading!.ReleaseSync(0);
    const int MutexWait = 1000;   // never used up (_gate lets one side in at a time), unless the GPU hangs

    void CreateCopy(Texture2DDescription desc)
    {
        DisposeCopy();
        try
        {
            _copy = _dev.CreateTexture2D(new Texture2DDescription(desc.Format, desc.Width, desc.Height, 1, 1,
                BindFlags.ShaderResource | BindFlags.RenderTarget, miscFlags: ResourceOptionFlags.SharedKeyedMutex));
            _copySrv = _dev.CreateShaderResourceView(_copy);
            _writing = _copy.QueryInterface<IDXGIKeyedMutex>();
            using var shared = _copy.QueryInterface<IDXGIResource>();
            using var theirs = _renderer.OpenSharedResource<ID3D11Texture2D>(shared.SharedHandle);
            _reading = theirs.QueryInterface<IDXGIKeyedMutex>();
            CopySrv = _renderer.CreateShaderResourceView(theirs);
            _needFull = true;
        }
        catch { DisposeCopy(); throw; }   // never half a copy: the next frame tries again
    }

    void DisposeCopy()
    {
        HasFrame = false;
        CopySrv?.Dispose(); _reading?.Dispose(); _writing?.Dispose(); _copySrv?.Dispose(); _copy?.Dispose();
        CopySrv = null; _reading = null; _writing = null; _copySrv = null; _copy = null;
    }

    // Brings the copy up to date; true when the picture around the window really changed.
    bool CopyChanged(ID3D11Texture2D tex, OutduplFrameInfo info)
    {
        var desc = tex.Description;
        lock (_gate)
        {
            if (_copy == null || _copy.Description.Width != desc.Width || _copy.Description.Height != desc.Height) CreateCopy(desc);
            uint meta = info.TotalMetadataBufferSize;
            if (meta == 0 && !_needFull) return false;

            _writing!.AcquireSync(0, MutexWait);
            try
            {
                if (_needFull)
                {
                    _ctx.CopyResource(_copy!, tex);
                    CopyQpc = info.LastPresentTime;
                    _needFull = false;
                    return HasFrame = true;
                }

                if (_moves.Length * 24 < meta) _moves = new OutduplMoveRect[meta / 24 + 1];
                if (_dirty.Length * 16 < meta) _dirty = new RawRect[meta / 16 + 1];
                int moves = _dup!.GetFrameMoveRects((uint)(_moves.Length * 24), _moves, out uint moveBytes).Success ? (int)moveBytes / 24 : 0;
                int dirty = _dup.GetFrameDirtyRects((uint)(_dirty.Length * 16), _dirty, out uint dirtyBytes).Success ? (int)dirtyBytes / 16 : 0;

                // Interest rect relative to the output, grown a bit (refraction samples up to ~26 px beyond the card). Read
                // inside the gate: a card that grows or moves is then drawn either from this copy or after this check.
                var I = _interest();
                var (ix0, iy0, ix1, iy1) = ScreenRotation.ToImage(I.Left - OutputRect.Left - 64, I.Top - OutputRect.Top - 64,
                    I.Right - OutputRect.Left + 64, I.Bottom - OutputRect.Top + 64, OutputRect.Width, OutputRect.Height, Turns);
                var around = new RawRect(Math.Max(ix0, 0), Math.Max(iy0, 0), Math.Min(ix1, (int)desc.Width), Math.Min(iy1, (int)desc.Height));
                bool hit(RawRect r) => r.Left < around.Right && r.Right > around.Left && r.Top < around.Bottom && r.Bottom > around.Top;

                bool touched = false;
                for (int i = 0; i < moves; i++) touched |= hit(_moves[i].DestinationRect);
                for (int i = 0; i < dirty; i++) touched |= hit(_dirty[i]);
                if (touched)
                {
                    using var image = _dev.CreateShaderResourceView(tex);
                    _difference.Start(image, _copySrv!, around);
                }

                // move rects first (they describe where content came from), then dirty rects
                for (int i = 0; i < moves; i++) CopyRect(tex, _moves[i].DestinationRect);
                for (int i = 0; i < dirty; i++) CopyRect(tex, _dirty[i]);
                CopyQpc = info.LastPresentTime;
                if (!touched) return false;
            }
            finally { _writing.ReleaseSync(0); }   // also sends the queued work off
        }
        return _difference.Found();   // outside the gate: the renderer can go on
    }

    void CopyRect(ID3D11Texture2D tex, RawRect r) =>
        _ctx.CopySubresourceRegion(_copy!, 0, (uint)r.Left, (uint)r.Top, 0, tex, 0, new Box(r.Left, r.Top, 0, r.Right, r.Bottom, 1));

    public void Dispose()
    {
        _stop = true;
        _stopping.Set();
        _enabled.Set();
        _thread.Join();
        _enabled.Dispose();
        _stopping.Dispose();
        _dup?.Dispose(); DisposeCopy(); _difference.Dispose(); _ctx.Dispose(); _dev.Dispose();
    }
}
