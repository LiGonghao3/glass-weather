using System.Diagnostics;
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
internal sealed class DesktopCapture : IDisposable
{
    readonly ID3D11Device _dev;
    readonly ID3D11DeviceContext _ctx;
    readonly ID3D11Multithread _mt;
    readonly Func<RECT> _interest;          // desktop rect (physical) whose changes matter
    readonly Action _changed;
    readonly Thread _thread;
    readonly ManualResetEventSlim _enabled = new(false), _stopping = new(false);
    readonly Action<string> _log;
    volatile bool _stop;

    IDXGIOutput1? _output;
    IDXGIOutputDuplication? _dup;
    bool _needFull = true;
    RawRect[] _dirty = new RawRect[64];
    OutduplMoveRect[] _moves = new OutduplMoveRect[16];

    public ID3D11Texture2D? Copy { get; private set; }
    public ID3D11ShaderResourceView? CopySrv { get; private set; }
    public RECT OutputRect { get; private set; }   // desktop coordinates of the duplicated output
    public int Turns { get; private set; }        // a rotated screen: its image comes unrotated (ScreenRotation)
    public bool HasFrame { get; private set; }

    // stats (read by the logger)
    public long Acquired, Relevant, Timeouts, Lost;
    public long LastPresentQpc;                    // QPC of the newest relevant desktop frame

    public DesktopCapture(ID3D11Device dev, ID3D11DeviceContext ctx, Func<RECT> interest, Action changed, Action<string> log)
    {
        _dev = dev; _ctx = ctx; _interest = interest; _changed = changed;
        _log = log;
        _mt = ctx.QueryInterface<ID3D11Multithread>();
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
                    LastPresentQpc = info.LastPresentTime;
                    HasFrame = true;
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

    bool CopyChanged(ID3D11Texture2D tex, OutduplFrameInfo info)
    {
        var desc = tex.Description;
        var I = _interest();
        // interest rect relative to the output, grown a bit (refraction samples up to ~26 px beyond the card)
        var (ix0, iy0, ix1, iy1) = ScreenRotation.ToImage(I.Left - OutputRect.Left - 64, I.Top - OutputRect.Top - 64,
            I.Right - OutputRect.Left + 64, I.Bottom - OutputRect.Top + 64, OutputRect.Width, OutputRect.Height, Turns);
        bool hit(int l, int t, int rr, int b) => l < ix1 && rr > ix0 && t < iy1 && b > iy0;

        _mt.Enter();
        try
        {
            if (Copy == null || Copy.Description.Width != desc.Width || Copy.Description.Height != desc.Height)
            {
                CopySrv?.Dispose(); Copy?.Dispose();
                Copy = _dev.CreateTexture2D(new Texture2DDescription(desc.Format, desc.Width, desc.Height, 1, 1, BindFlags.ShaderResource));
                CopySrv = _dev.CreateShaderResourceView(Copy);
                _needFull = true;
            }
            if (_needFull)
            {
                _ctx.CopyResource(Copy, tex);
                _needFull = false;
                return true;
            }

            bool relevant = false;
            uint meta = info.TotalMetadataBufferSize;
            if (meta == 0) return false;
            // move rects first (they describe where content came from), then dirty rects
            if (_moves.Length * 24 < meta) _moves = new OutduplMoveRect[meta / 24 + 1];
            if (_dup!.GetFrameMoveRects((uint)(_moves.Length * 24), _moves, out uint moveBytes).Success)
            {
                for (int i = 0; i < moveBytes / 24; i++)
                {
                    var d = _moves[i].DestinationRect;
                    _ctx.CopySubresourceRegion(Copy, 0, (uint)d.Left, (uint)d.Top, 0, tex, 0, new Box(d.Left, d.Top, 0, d.Right, d.Bottom, 1));
                    relevant |= hit(d.Left, d.Top, d.Right, d.Bottom);
                }
            }
            if (_dirty.Length * 16 < meta) _dirty = new RawRect[meta / 16 + 1];
            if (_dup.GetFrameDirtyRects((uint)(_dirty.Length * 16), _dirty, out uint dirtyBytes).Success)
            {
                for (int i = 0; i < dirtyBytes / 16; i++)
                {
                    var d = _dirty[i];
                    _ctx.CopySubresourceRegion(Copy, 0, (uint)d.Left, (uint)d.Top, 0, tex, 0, new Box(d.Left, d.Top, 0, d.Right, d.Bottom, 1));
                    relevant |= hit(d.Left, d.Top, d.Right, d.Bottom);
                }
            }
            return relevant;
        }
        finally { _mt.Leave(); }
    }

    public void Dispose()
    {
        _stop = true;
        _stopping.Set();
        _enabled.Set();
        _thread.Join();
        _enabled.Dispose();
        _stopping.Dispose();
        _dup?.Dispose(); CopySrv?.Dispose(); Copy?.Dispose(); _mt.Dispose();
    }
}
