using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using static GlassSpike.Native;

namespace GlassSpike;

[StructLayout(LayoutKind.Sequential)]
struct GlassParams
{
    public Vector2 WinPosPhys, OutSize;
    public Vector2 WinPhys; public float HasSrc, DpiScale;
    public Vector2 Dir; public float Sigma, Step;
    public Vector2 Win, Center;
    public Vector2 Half, Scale;
    public float Radius, Bezel, Refract, Dispersion;
    public float Tint, Opacity, Dark, Pad0;
}

// D3D11 + DirectComposition renderer for one window. Glass passes are the WebGL pipeline ported 1:1
// (crop -> blur H -> blur V -> composite); text is drawn with Direct2D/DirectWrite on the same back buffer.
internal sealed class GlassRenderer : IDisposable
{
    public readonly ID3D11Device Device;
    public readonly ID3D11DeviceContext Ctx;
    public readonly IDXGIAdapter1 Adapter;
    readonly ID3D11Multithread _mt;
    readonly IDXGIFactory2 _factory;
    readonly IDCompositionDevice _dcomp;
    readonly IDCompositionTarget _target;
    readonly IDCompositionVisual _visual;
    IDXGISwapChain1 _swap = null!;
    IDXGISwapChain2 _swap2 = null!;
    public nint FrameWait { get; private set; }
    ID3D11RenderTargetView? _backRtv;

    readonly ID3D11VertexShader _vs;
    readonly ID3D11PixelShader _psCrop, _psBlur, _psGlass;
    readonly ID3D11Buffer _cb;
    readonly ID3D11SamplerState _sampler;
    (ID3D11Texture2D tex, ID3D11RenderTargetView rtv, ID3D11ShaderResourceView srv)[] _half = [];
    int _w, _h, _bw, _bh;

    // Direct2D / DirectWrite for the card text
    readonly ID2D1Factory1 _d2dFactory;
    readonly ID2D1Device _d2dDevice;
    readonly ID2D1DeviceContext _d2d;
    ID2D1Bitmap1? _d2dTarget;
    readonly IDWriteFactory _dw;
    readonly IDWriteTextFormat _big, _small;
    readonly ID2D1SolidColorBrush _white;

    public float BlurPx = 4, Refraction = 1, Dispersion = 0.14f, Tint = 0.07f, Dark = 0.35f;

    public GlassRenderer(IDXGIAdapter1 adapter, nint hwnd, int w, int h)
    {
        Adapter = adapter;
        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            [Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0, Vortice.Direct3D.FeatureLevel.Level_10_1], out Device, out Ctx).CheckError();
        _mt = Ctx.QueryInterface<ID3D11Multithread>();
        _mt.SetMultithreadProtected(true);
        _factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

        using var dxgiDevice = Device.QueryInterface<IDXGIDevice>();
        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcomp.CreateTargetForHwnd(hwnd, true, out _target).CheckError();
        _dcomp.CreateVisual(out _visual).CheckError();

        string src = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Shaders", "Glass.hlsl"));
        _vs = Device.CreateVertexShader(Compiler.Compile(src, "VS", "Glass.hlsl", "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span);
        _psCrop = Device.CreatePixelShader(Compiler.Compile(src, "PS_Crop", "Glass.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span);
        _psBlur = Device.CreatePixelShader(Compiler.Compile(src, "PS_Blur", "Glass.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span);
        _psGlass = Device.CreatePixelShader(Compiler.Compile(src, "PS_Glass", "Glass.hlsl", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).Span);
        _cb = Device.CreateBuffer((uint)Marshal.SizeOf<GlassParams>(), BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
        _sampler = Device.CreateSamplerState(SamplerDescription.LinearClamp);

        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded, DebugLevel.None);
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
        _d2d = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _d2d.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;   // ClearType needs an opaque target
        _dw = DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared);
        _big = _dw.CreateTextFormat("Segoe UI Variable Display", null!, FontWeight.Light, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 64, "zh-cn");
        _small = _dw.CreateTextFormat("Microsoft YaHei UI", null!, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, 15, "zh-cn");
        _white = _d2d.CreateSolidColorBrush(new Color4(1, 1, 1, 0.95f));

        CreateSwapChain(w, h);
        _visual.SetContent(_swap).CheckError();
        _target.SetRoot(_visual).CheckError();
        _dcomp.Commit().CheckError();
    }

    void CreateSwapChain(int w, int h)
    {
        _w = w; _h = h;
        var desc = new SwapChainDescription1
        {
            Width = (uint)w, Height = (uint)h, Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput, BufferCount = 2, Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential, AlphaMode = Vortice.DXGI.AlphaMode.Premultiplied,
            Flags = SwapChainFlags.FrameLatencyWaitableObject,
        };
        _swap = _factory.CreateSwapChainForComposition(Device, desc, null);
        _swap2 = _swap.QueryInterface<IDXGISwapChain2>();
        _swap2.MaximumFrameLatency = 1;
        FrameWait = _swap2.FrameLatencyWaitableObject;
        CreateTargets();
    }

    void CreateTargets()
    {
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        _backRtv = Device.CreateRenderTargetView(back);
        using var surf = _swap.GetBuffer<IDXGISurface>(0);
        _d2dTarget = _d2d.CreateBitmapFromDxgiSurface(surf, new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96,
            BitmapOptions.Target | BitmapOptions.CannotDraw));
        _d2d.Target = _d2dTarget;

        foreach (var t in _half) { t.srv.Dispose(); t.rtv.Dispose(); t.tex.Dispose(); }
        _bw = Math.Max(2, (int)MathF.Round(_w * 0.5f)); _bh = Math.Max(2, (int)MathF.Round(_h * 0.5f));
        _half = new (ID3D11Texture2D, ID3D11RenderTargetView, ID3D11ShaderResourceView)[3];
        for (int i = 0; i < 3; i++)
        {
            var tex = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)_bw, (uint)_bh, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));
            _half[i] = (tex, Device.CreateRenderTargetView(tex), Device.CreateShaderResourceView(tex));
        }
    }

    public void Resize(int w, int h)
    {
        if (w == _w && h == _h) return;
        _mt.Enter();
        try
        {
            _d2d.Target = null; _d2dTarget?.Dispose(); _d2dTarget = null;
            _backRtv?.Dispose(); _backRtv = null;
            Ctx.ClearState(); Ctx.Flush();
            _swap.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
            _w = w; _h = h;
            CreateTargets();
        }
        finally { _mt.Leave(); }
    }

    void Pass(ID3D11PixelShader ps, ID3D11RenderTargetView rtv, int vw, int vh, ID3D11ShaderResourceView? t0, ID3D11ShaderResourceView? t1, ref GlassParams p)
    {
        Ctx.UpdateSubresource(in p, _cb);
        Ctx.OMSetRenderTargets(rtv);
        Ctx.RSSetViewport(0, 0, vw, vh);
        Ctx.PSSetShader(ps);
        Ctx.PSSetShaderResources(0, [t0!, t1!]);
        Ctx.Draw(4, 0);
        Ctx.PSSetShaderResources(0, [null!, null!]);
    }

    // card geometry is logical px; winPos/outRect are physical desktop coordinates
    public void Render(CardState s, RECT win, RECT outRect, ID3D11ShaderResourceView? screen, float scale, string tempText, string subText)
    {
        _mt.Enter();
        try
        {
            Ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            Ctx.VSSetShader(_vs);
            Ctx.VSSetConstantBuffer(0, _cb);
            Ctx.PSSetConstantBuffer(0, _cb);
            Ctx.PSSetSampler(0, _sampler);

            float W = _w / scale, H = _h / scale;
            var p = new GlassParams
            {
                WinPosPhys = new Vector2(win.Left - outRect.Left, win.Top - outRect.Top),
                OutSize = new Vector2(outRect.Width, outRect.Height),
                WinPhys = new Vector2(_w, _h), HasSrc = screen != null ? 1 : 0, DpiScale = scale,
            };
            Pass(_psCrop, _half[2].rtv, _bw, _bh, screen, null, ref p);

            float sigma = BlurPx * scale * 0.5f;
            p.Sigma = sigma; p.Step = MathF.Max(1, sigma / 5);
            p.Dir = new Vector2(1f / _bw, 0);
            Pass(_psBlur, _half[1].rtv, _bw, _bh, _half[2].srv, null, ref p);
            p.Dir = new Vector2(0, 1f / _bh);
            Pass(_psBlur, _half[0].rtv, _bw, _bh, _half[1].srv, null, ref p);

            float h = s.CardH;
            p.Win = new Vector2(W, H);
            p.Center = new Vector2(CardState.PAD + CardState.CARD_W / 2 + s.Ox, CardState.PAD + h / 2 + s.Oy);
            p.Half = new Vector2(CardState.CARD_W / 2, h / 2);
            p.Scale = new Vector2(s.Sx, s.Sy);
            p.Radius = CardState.RADIUS; p.Bezel = CardState.BEZEL;
            p.Refract = Refraction;
            p.Dispersion = Dispersion + Math.Clamp(s.Speed / 2200f, 0, 1) * 0.35f;
            p.Tint = Tint; p.Dark = Dark; p.Opacity = s.Opacity;
            Ctx.ClearRenderTargetView(_backRtv!, new Color4(0, 0, 0, 0));
            Pass(_psGlass, _backRtv!, _w, _h, _half[0].srv, _half[2].srv, ref p);
            Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);

            // text, transformed like the card element (CSS: translate(ox,oy) scale(sx,sy) around the card centre)
            var c = new Vector2(CardState.PAD + CardState.CARD_W / 2, CardState.PAD + h / 2);
            var m = Matrix3x2.CreateTranslation(-c) * Matrix3x2.CreateScale(s.Sx, s.Sy) * Matrix3x2.CreateTranslation(c + new Vector2(s.Ox, s.Oy)) * Matrix3x2.CreateScale(scale);
            _d2d.BeginDraw();
            _d2d.Transform = m;
            _white.Opacity = s.Opacity;
            _d2d.DrawText(tempText, _big, new Rect(CardState.PAD + 22, CardState.PAD + 18, 200, 80), _white);
            _d2d.DrawText(subText, _small, new Rect(CardState.PAD + 24, CardState.PAD + 104, 300, 24), _white);
            _d2d.EndDraw();
            if (ShotPath != null) { try { SaveBackBuffer(ShotPath); } catch (Exception e) { Log.Write("shot failed " + e.Message); } ShotPath = null; }
        }
        finally { _mt.Leave(); }
        _swap.Present(1, PresentFlags.None);
    }

    public volatile string? ShotPath;

    // debug aid: the window is excluded from screen capture, so save what we render (over mid-grey) as a BMP
    unsafe void SaveBackBuffer(string path)
    {
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        var d = back.Description;
        using var staging = Device.CreateTexture2D(new Texture2DDescription(d.Format, d.Width, d.Height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        Ctx.CopyResource(staging, back);
        var map = Ctx.Map(staging, 0, MapMode.Read);
        int w = (int)d.Width, h = (int)d.Height, stride = w * 4;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            byte* row = (byte*)map.DataPointer + y * map.RowPitch;
            for (int x = 0; x < w; x++)
            {
                byte b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2], a = row[x * 4 + 3];
                int o = (h - 1 - y) * stride + x * 4;   // BMP rows are bottom-up
                px[o] = (byte)(b + (255 - a) * 128 / 255); px[o + 1] = (byte)(g + (255 - a) * 128 / 255);
                px[o + 2] = (byte)(r + (255 - a) * 128 / 255); px[o + 3] = 255;
            }
        }
        Ctx.Unmap(staging, 0);
        using var f = File.Create(path);
        using var bw = new BinaryWriter(f);
        bw.Write((ushort)0x4D42); bw.Write(54 + px.Length); bw.Write(0); bw.Write(54);
        bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((ushort)1); bw.Write((ushort)32); bw.Write(0); bw.Write(px.Length);
        bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
        bw.Write(px);
        Log.Write($"shot saved {path} {w}x{h}");
    }

    public void Dispose()
    {
        foreach (var t in _half) { t.srv.Dispose(); t.rtv.Dispose(); t.tex.Dispose(); }
        _white.Dispose(); _big.Dispose(); _small.Dispose(); _dw.Dispose();
        _d2d.Target = null; _d2dTarget?.Dispose(); _d2d.Dispose(); _d2dDevice.Dispose(); _d2dFactory.Dispose();
        _backRtv?.Dispose(); _swap2.Dispose(); _swap.Dispose();
        _visual.Dispose(); _target.Dispose(); _dcomp.Dispose();
        _sampler.Dispose(); _cb.Dispose(); _psGlass.Dispose(); _psBlur.Dispose(); _psCrop.Dispose(); _vs.Dispose();
        _factory.Dispose(); _mt.Dispose(); Ctx.Dispose(); Device.Dispose();
    }
}
