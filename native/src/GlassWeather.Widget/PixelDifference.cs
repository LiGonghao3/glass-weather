using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace GlassWeather.Widget;

// Tells whether two images differ inside a rectangle, by even one level of one colour of one pixel. The GPU does it: the
// pixel shader throws equal pixels away and an occlusion query counts the others, so no image travels to the CPU.
internal sealed class PixelDifference : IDisposable
{
    readonly ID3D11DeviceContext _ctx;
    readonly IDXGIDevice2 _dxgi;
    readonly ID3D11VertexShader _vs;
    readonly ID3D11PixelShader _ps;
    readonly ID3D11Query _count;
    readonly AutoResetEvent _done = new(false);

    public PixelDifference(ID3D11Device dev, ID3D11DeviceContext ctx)
    {
        _ctx = ctx;
        _dxgi = dev.QueryInterface<IDXGIDevice2>();
        var code = GlassRenderer.Bytecode.Value;
        _vs = dev.CreateVertexShader(code.Vs);
        _ps = dev.CreatePixelShader(code.Differs);
        _count = dev.CreateQuery(new QueryDescription { QueryType = QueryType.Occlusion });
    }

    /// <summary>Queues the comparison; the images may be overwritten right after.</summary>
    public void Start(ID3D11ShaderResourceView a, ID3D11ShaderResourceView b, RawRect area)
    {
        _ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        _ctx.VSSetShader(_vs);
        _ctx.PSSetShader(_ps);
        _ctx.PSSetShaderResources(0, [a, b]);
        _ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        _ctx.RSSetViewport(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
        _ctx.Begin(_count);
        _ctx.Draw(4, 0);
        _ctx.End(_count);
        _ctx.PSSetShaderResources(0, [null!, null!]);
    }

    /// <summary>Waits for the answer, asleep until the GPU is done. Without one (the GPU hangs or was reset) it is "yes".</summary>
    public bool Found()
    {
        _dxgi.EnqueueSetEvent(_done.SafeWaitHandle.DangerousGetHandle());   // also sends the queued work off
        ulong pixels;
        do
        {
            if (!_done.WaitOne(500)) return true;
        }
        while (!_ctx.GetData(_count, out pixels));   // an event left over from a wait given up earlier
        return pixels > 0;
    }

    public void Dispose()
    {
        _count.Dispose(); _ps.Dispose(); _vs.Dispose(); _dxgi.Dispose(); _done.Dispose();
    }
}
