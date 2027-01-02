using System.Numerics;
using System.Runtime.InteropServices;
using GlassWeather.Core.Display;
using Vortice.D3DCompiler;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using static GlassWeather.Widget.Native;

namespace GlassWeather.Widget;

[StructLayout(LayoutKind.Sequential)]
struct GlassParams
{
    public Vector2 WinPosPhys, OutSize;
    public Vector2 WinPhys; public float HasSrc, DpiScale;
    public Vector2 Dir; public float Sigma, Step;
    public Vector2 Win, Center;
    public Vector2 Half, Scale;
    public float Radius, Bezel, Refract, Dispersion;
    public float Tint, Opacity, Dark, Turns;
    public Vector2 PressCenter, PressHalf;
    public Vector2 RippleAt; public float Press, PressTop;
    public float PressRadius, RippleFront, RippleFade, Unused;
}

// D3D11 + DirectComposition renderer for one window. Glass passes are the WebGL pipeline ported 1:1
// (crop -> blur H -> blur V -> composite); text is drawn with Direct2D/DirectWrite on the same back buffer.
internal sealed class GlassRenderer : IDisposable
{
    internal static readonly Vortice.Direct3D.FeatureLevel[] Levels =
        [Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0, Vortice.Direct3D.FeatureLevel.Level_10_1];

    public readonly ID3D11Device Device;
    public readonly ID3D11DeviceContext Ctx;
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
    private (int X, int Y, int W, int H, float Blur, nint Surface, long Time)? backdrop;

    // --shot --backdrop: a picture instead of the desktop
    private (ID3D11Texture2D Tex, ID3D11ShaderResourceView Srv, byte[] Px, int W, int H, int Turns)? picture;

    // Direct2D / DirectWrite for the card text
    readonly ID2D1Factory1 _d2dFactory;
    readonly ID2D1Device _d2dDevice;
    readonly ID2D1DeviceContext _d2d;
    ID2D1Bitmap1? _d2dTarget;
    readonly CardPainter _card;
    public List<string>? Overflows { get => _card.Overflows; set => _card.Overflows = value; }

    // The card's text, icons and panels are drawn into this layer only when they change (content, size, jelly,
    // a running animation). Frames caused by the background alone just composite it: a video wallpaper or a game
    // behind the card used to redraw every glyph 60 times a second.
    ID2D1Bitmap1? _cardLayer;
    CardView? _cardView;
    (float H, float Op, float Ox, float Oy, float Sx, float Sy, float Scale, float Press) _cardKey;
    bool _cardAnimating = true;

    internal static readonly Lazy<(byte[] Vs, byte[] Crop, byte[] Blur, byte[] Glass, byte[] Differs)> Bytecode = new(() =>
    {
        string src = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Shaders", "Glass.hlsl"));
        byte[] C(string entry, string profile) => Compiler.Compile(src, entry, "Glass.hlsl", profile, ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
        return (C("VS", "vs_5_0"), C("PS_Crop", "ps_5_0"), C("PS_Blur", "ps_5_0"), C("PS_Glass", "ps_5_0"), C("PS_Differs", "ps_5_0"));
    });

    public GlassRenderer(IDXGIAdapter1? adapter, nint hwnd, int w, int h)
    {
        D3D11.D3D11CreateDevice(adapter, adapter == null ? DriverType.Warp : DriverType.Unknown, DeviceCreationFlags.BgraSupport,
            Levels, out Device, out Ctx).CheckError();
        _factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

        using var dxgiDevice = Device.QueryInterface<IDXGIDevice>();
        _dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcomp.CreateTargetForHwnd(hwnd, true, out _target).CheckError();
        _dcomp.CreateVisual(out _visual).CheckError();

        var code = Bytecode.Value;
        _vs = Device.CreateVertexShader(code.Vs);
        _psCrop = Device.CreatePixelShader(code.Crop);
        _psBlur = Device.CreatePixelShader(code.Blur);
        _psGlass = Device.CreatePixelShader(code.Glass);
        _cb = Device.CreateBuffer((uint)Marshal.SizeOf<GlassParams>(), BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0);
        _sampler = Device.CreateSamplerState(SamplerDescription.LinearClamp);

        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.SingleThreaded, DebugLevel.None);
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
        _d2d = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _d2d.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;   // ClearType needs an opaque target
        _card = new CardPainter(_d2d, _d2dFactory);

        CreateSwapChain(w, h);
        _visual.SetContent(_swap).CheckError();
        _target.SetRoot(_visual).CheckError();
        _dcomp.Commit().CheckError();
    }

    /// <summary>Screenshots only: refracts this uncompressed 24-bit BMP instead of the desktop. With turns, the GPU gets it
    /// the way Windows hands out a rotated screen; the result must look the same (native/README.md, --backdrop-turns).</summary>
    public void SetBackdrop(string path, int turns = 0)
    {
        var file = File.ReadAllBytes(path);
        int offset = BitConverter.ToInt32(file, 10), w = BitConverter.ToInt32(file, 18), h = BitConverter.ToInt32(file, 22);
        if (file[0] != 'B' || file[1] != 'M' || h <= 0 || BitConverter.ToInt16(file, 28) != 24)
            throw new InvalidDataException("--backdrop expects an uncompressed 24-bit BMP");
        var px = new byte[w * h * 4];
        var row = (w * 3 + 3) & ~3;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int from = offset + (h - 1 - y) * row + x * 3, to = (y * w + x) * 4;   // BMP rows are bottom-up
                px[to] = file[from]; px[to + 1] = file[from + 1]; px[to + 2] = file[from + 2]; px[to + 3] = 255;
            }
        var (tw, th) = turns % 2 == 0 ? (w, h) : (h, w);
        var image = px;
        if (turns != 0)
        {
            image = new byte[px.Length];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var (tx, ty, _, _) = ScreenRotation.ToImage(x, y, x + 1, y + 1, w, h, turns);
                    px.AsSpan((y * w + x) * 4, 4).CopyTo(image.AsSpan((ty * tw + tx) * 4));
                }
        }
        var tex = Device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)tw, (uint)th, 1, 1, BindFlags.ShaderResource));
        Ctx.UpdateSubresource(image, tex, 0, (uint)tw * 4, 0);
        picture?.Srv.Dispose(); picture?.Tex.Dispose();
        backdrop = null;   // a new view may get the old one's address
        picture = (tex, Device.CreateShaderResourceView(tex), px, w, h, turns);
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
        backdrop = null;
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        _backRtv = Device.CreateRenderTargetView(back);
        using var surf = _swap.GetBuffer<IDXGISurface>(0);
        _d2dTarget = _d2d.CreateBitmapFromDxgiSurface(surf, new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96,
            BitmapOptions.Target | BitmapOptions.CannotDraw));
        _d2d.Target = _d2dTarget;

        _cardLayer?.Dispose();
        _cardLayer = _d2d.CreateBitmap(new SizeI(_w, _h), 0, 0, new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target));
        _cardAnimating = true;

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
        _d2d.Target = null; _d2dTarget?.Dispose(); _d2dTarget = null;
        _backRtv?.Dispose(); _backRtv = null;
        Ctx.ClearState(); Ctx.Flush();
        _swap.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
        _w = w; _h = h;
        CreateTargets();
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
    public bool Render(CardState s, CardView view, RECT win, DesktopCapture? capture, float scale,
        GlassStyle style, long now, float delta, string? shot, out PanelGeometry panel)
    {
        bool animated;
        capture?.BeginRead();
        try
        {
            panel = _card.Prepare(view, scale, _d2dTarget!);   // first: Direct2D leaves its own state on the device
            Ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            Ctx.VSSetShader(_vs);
            Ctx.VSSetConstantBuffer(0, _cb);
            Ctx.PSSetConstantBuffer(0, _cb);
            Ctx.PSSetSampler(0, _sampler);

            var outRect = picture is { } pic ? new RECT { Right = pic.W, Bottom = pic.H } : capture?.OutputRect ?? win;
            var screen = picture?.Srv ?? (capture?.HasFrame == true ? capture.CopySrv : null);
            float W = _w / scale, H = _h / scale;
            var p = new GlassParams
            {
                WinPosPhys = new Vector2(win.Left - outRect.Left, win.Top - outRect.Top),
                OutSize = new Vector2(Math.Max(1, outRect.Width), Math.Max(1, outRect.Height)),
                WinPhys = new Vector2(_w, _h), HasSrc = screen != null ? 1 : 0, DpiScale = scale,
                Turns = picture?.Turns ?? capture?.Turns ?? 0,
            };
            float sigma = style.Blur * scale * 0.5f;
            var key = (win.Left - outRect.Left, win.Top - outRect.Top, _w, _h, sigma,
                screen?.NativePointer ?? 0, screen != null ? capture?.CopyQpc ?? 0 : 0);
            if (backdrop != key)
            {
                // Hover and text animations reuse the blurred desktop while the crop is unchanged.
                var live = screen != null && picture == null;
                if (live) capture!.AcquireCopy();
                Pass(_psCrop, _half[2].rtv, _bw, _bh, screen, null, ref p);
                if (live) capture!.ReleaseCopy();
                p.Sigma = sigma; p.Step = MathF.Max(1, sigma / 5);
                p.Dir = new Vector2(1f / _bw, 0);
                Pass(_psBlur, _half[1].rtv, _bw, _bh, _half[2].srv, null, ref p);
                p.Dir = new Vector2(0, 1f / _bh);
                Pass(_psBlur, _half[0].rtv, _bw, _bh, _half[1].srv, null, ref p);
                backdrop = key;
            }

            float h = s.CardH;
            p.Win = new Vector2(W, H);
            p.Center = new Vector2(CardState.PAD + CardState.CARD_W / 2 + s.Ox, CardState.PAD + h / 2 + s.Oy);
            p.Half = new Vector2(CardState.CARD_W / 2, h / 2);
            p.Scale = new Vector2(s.Sx, s.Sy);
            p.Radius = CardState.RADIUS; p.Bezel = CardState.BEZEL;
            p.Refract = style.Refraction;
            p.Dispersion = style.Dispersion + Math.Clamp(s.Speed / 2200f, 0, 1) * 0.35f;
            p.Tint = style.Tint; p.Dark = style.Dark; p.Opacity = s.Opacity;
            if (panel.WarningBlock is { Height: > 0 } block && h > CardState.CARD_H_COMPACT)
            {
                // relative to the middle of the card, like the shader's shapes
                var top = CardState.CARD_H_COMPACT - Math.Clamp(view.Vertical, 0, panel.MaxVertical(s.OpenH)) - h / 2;
                p.PressCenter = new Vector2(block.X + block.Width / 2 - CardState.CARD_W / 2, top + block.Y + block.Height / 2);
                p.PressHalf = new Vector2(block.Width, block.Height) / 2 * s.PressScale;
                p.PressRadius = CardPainter.BlockRadius; p.PressTop = CardState.CARD_H_COMPACT - h / 2;
                p.Press = s.Press;
                p.RippleAt = new Vector2(s.RippleX - CardState.CARD_W / 2, top + s.RippleY);
                p.RippleFront = (1 - (1 - s.Ripple) * (1 - s.Ripple)) * block.Width; p.RippleFade = 1 - s.Ripple;
            }
            Ctx.ClearRenderTargetView(_backRtv!, Palette.Transparent);
            Pass(_psGlass, _backRtv!, _w, _h, _half[0].srv, _half[2].srv, ref p);
            Ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);

            // text, transformed like the card element (CSS: translate(ox,oy) scale(sx,sy) around the card centre)
            var c = new Vector2(CardState.CARD_W / 2, h / 2);
            var m = Matrix3x2.CreateTranslation(-c) * Matrix3x2.CreateScale(s.Sx, s.Sy)
                * Matrix3x2.CreateTranslation(c + new Vector2(CardState.PAD + s.Ox, CardState.PAD + s.Oy)) * Matrix3x2.CreateScale(scale);
            var cardKey = (s.CardH, s.Opacity, s.Ox, s.Oy, s.Sx, s.Sy, scale, s.Press);
            if (_cardAnimating || shot != null || !ReferenceEquals(view, _cardView) || cardKey != _cardKey)
            {
                _d2d.Target = _cardLayer;
                _d2d.BeginDraw();
                _d2d.Clear(Palette.Transparent);
                animated = _card.Draw(view, s, m, now, delta);
                _d2d.EndDraw().CheckError();
                _d2d.Target = _d2dTarget;
                _cardView = view; _cardKey = cardKey; _cardAnimating = animated;
            }
            else animated = false;
            _d2d.BeginDraw();
            _d2d.Transform = Matrix3x2.Identity;
            _d2d.DrawImage(_cardLayer!, Vector2.Zero, null, Vortice.Direct2D1.InterpolationMode.NearestNeighbor, Vortice.Direct2D1.CompositeMode.SourceOver);
            _d2d.EndDraw().CheckError();
            if (shot != null) SaveBackBuffer(shot, (int)MathF.Round((h + CardState.PAD * 2) * scale), win);
        }
        finally { capture?.EndRead(); }
        _swap.Present(1, PresentFlags.None).CheckError();
        return animated;
    }

    // debug aid: the window is excluded from screen capture, so save what we render (over mid-grey, or the
    // --backdrop picture) as a BMP
    unsafe void SaveBackBuffer(string path, int visibleHeight, RECT win)
    {
        using var back = _swap.GetBuffer<ID3D11Texture2D>(0);
        var d = back.Description;
        using var staging = Device.CreateTexture2D(new Texture2DDescription(d.Format, d.Width, d.Height, 1, 1, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read));
        Ctx.CopyResource(staging, back);
        var map = Ctx.Map(staging, 0, MapMode.Read);
        int w = (int)d.Width, h = Math.Min(visibleHeight, (int)d.Height), stride = w * 4;
        var px = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            byte* row = (byte*)map.DataPointer + y * map.RowPitch;
            for (int x = 0; x < w; x++)
            {
                byte b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2], a = row[x * 4 + 3];
                int o = (h - 1 - y) * stride + x * 4;   // BMP rows are bottom-up
                byte ub = 128, ug = 128, ur = 128;
                if (picture is { } under)
                {
                    int i = (Math.Clamp(win.Top + y, 0, under.H - 1) * under.W + Math.Clamp(win.Left + x, 0, under.W - 1)) * 4;
                    ub = under.Px[i]; ug = under.Px[i + 1]; ur = under.Px[i + 2];
                }
                // the bright rim can be brighter than its alpha: clamp like the compositor does
                byte Over(byte c, byte below) => (byte)Math.Min(255, c + ((255 - a) * below + 127) / 255);
                px[o] = Over(b, ub); px[o + 1] = Over(g, ug); px[o + 2] = Over(r, ur); px[o + 3] = 255;
            }
        }
        Ctx.Unmap(staging, 0);
        using var f = File.Create(path);
        using var bw = new BinaryWriter(f);
        bw.Write((ushort)0x4D42); bw.Write(54 + px.Length); bw.Write(0); bw.Write(54);
        bw.Write(40); bw.Write(w); bw.Write(h); bw.Write((ushort)1); bw.Write((ushort)32); bw.Write(0); bw.Write(px.Length);
        bw.Write(2835); bw.Write(2835); bw.Write(0); bw.Write(0);
        bw.Write(px);
    }

    public void Dispose()
    {
        foreach (var t in _half) { t.srv.Dispose(); t.rtv.Dispose(); t.tex.Dispose(); }
        picture?.Srv.Dispose(); picture?.Tex.Dispose();
        _card.Dispose();
        _cardLayer?.Dispose();
        _d2d.Target = null; _d2dTarget?.Dispose(); _d2d.Dispose(); _d2dDevice.Dispose(); _d2dFactory.Dispose();
        _backRtv?.Dispose(); CloseHandle(FrameWait); _swap2.Dispose(); _swap.Dispose();
        _visual.Dispose(); _target.Dispose(); _dcomp.Dispose();
        _sampler.Dispose(); _cb.Dispose(); _psGlass.Dispose(); _psBlur.Dispose(); _psCrop.Dispose(); _vs.Dispose();
        _factory.Dispose(); Ctx.Dispose(); Device.Dispose();
    }
}
