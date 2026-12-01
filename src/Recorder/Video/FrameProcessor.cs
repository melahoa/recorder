using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Recorder.Video;

/// <summary>GPU side of the pipeline: scales captured frames into a fixed-size canvas (letterboxed,
/// so source size changes never reach the encoder) and converts the canvas to NV12 (BT.709, limited range).</summary>
public sealed class FrameProcessor : IDisposable
{
    private const string Hlsl = @"
Texture2D tex : register(t0);
SamplerState samp : register(s0);
struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VSOut VS(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}
float4 PS_Copy(VSOut i) : SV_Target { return float4(tex.Sample(samp, i.uv).rgb, 1); }
float PS_Y(VSOut i) : SV_Target
{
    float3 c = tex.Sample(samp, i.uv).rgb;
    return dot(c, float3(0.182586, 0.614231, 0.062007)) + 0.0627451;
}
float2 PS_UV(VSOut i) : SV_Target
{
    float3 c = tex.Sample(samp, i.uv).rgb;
    float u = dot(c, float3(-0.100644, -0.338572, 0.439216)) + 0.5019608;
    float v = dot(c, float3(0.439216, -0.398942, -0.040274)) + 0.5019608;
    return float2(u, v);
}";

    private readonly GpuDevice _gpu;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _psCopy, _psY, _psUV;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11Texture2D _canvas;
    private readonly ID3D11RenderTargetView _canvasRtv;
    private readonly ID3D11ShaderResourceView _canvasSrv;
    private ID3D11Texture2D? _source;
    private ID3D11ShaderResourceView? _sourceSrv;
    private int _sourceW, _sourceH;
    private readonly Dictionary<IntPtr, (ID3D11RenderTargetView y, ID3D11RenderTargetView uv)> _nv12Views = new();

    public int Width { get; }
    public int Height { get; }

    public FrameProcessor(GpuDevice gpu, int width, int height)
    {
        _gpu = gpu;
        Width = width;
        Height = height;
        var dev = gpu.Device;

        _vs = dev.CreateVertexShader(Compile("VS", "vs_5_0").Span);
        _psCopy = dev.CreatePixelShader(Compile("PS_Copy", "ps_5_0").Span);
        _psY = dev.CreatePixelShader(Compile("PS_Y", "ps_5_0").Span);
        _psUV = dev.CreatePixelShader(Compile("PS_UV", "ps_5_0").Span);
        _sampler = dev.CreateSamplerState(SamplerDescription.LinearClamp);

        _canvas = dev.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        });
        _canvasRtv = dev.CreateRenderTargetView(_canvas);
        _canvasSrv = dev.CreateShaderResourceView(_canvas);
        gpu.Context.ClearRenderTargetView(_canvasRtv, new Color4(0, 0, 0, 1));
    }

    private static ReadOnlyMemory<byte> Compile(string entry, string profile) =>
        Compiler.Compile(Hlsl, entry, "recorder.hlsl", profile, ShaderFlags.OptimizationLevel3, EffectFlags.None);

    /// <summary>Draw the captured frame into the canvas, scaled to fit with black bars.</summary>
    public void UpdateCanvas(ID3D11Texture2D frame, int contentW, int contentH)
    {
        var ctx = _gpu.Context;
        if (_source == null || _sourceW != contentW || _sourceH != contentH)
        {
            _sourceSrv?.Dispose();
            _source?.Dispose();
            _source = _gpu.Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)contentW,
                Height = (uint)contentH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            });
            _sourceSrv = _gpu.Device.CreateShaderResourceView(_source);
            _sourceW = contentW;
            _sourceH = contentH;
        }

        var desc = frame.Description;
        int cw = Math.Min(contentW, (int)desc.Width), ch = Math.Min(contentH, (int)desc.Height);
        ctx.CopySubresourceRegion(_source, 0, 0, 0, 0, frame, 0, new Box(0, 0, 0, cw, ch, 1));

        float scale = Math.Min((float)Width / contentW, (float)Height / contentH);
        float vw = MathF.Round(contentW * scale), vh = MathF.Round(contentH * scale);
        float vx = MathF.Floor((Width - vw) / 2), vy = MathF.Floor((Height - vh) / 2);

        ctx.ClearRenderTargetView(_canvasRtv, new Color4(0, 0, 0, 1));
        Draw(_canvasRtv, _sourceSrv!, _psCopy, new Viewport(vx, vy, vw, vh));
    }

    /// <summary>Convert the canvas into an NV12 texture owned by the encoder's frame pool.</summary>
    public void ConvertToNv12(ID3D11Texture2D nv12)
    {
        if (!_nv12Views.TryGetValue(nv12.NativePointer, out var views))
        {
            var y = _gpu.Device.CreateRenderTargetView(nv12, new RenderTargetViewDescription(RenderTargetViewDimension.Texture2D, Format.R8_UNorm));
            var uv = _gpu.Device.CreateRenderTargetView(nv12, new RenderTargetViewDescription(RenderTargetViewDimension.Texture2D, Format.R8G8_UNorm));
            views = (y, uv);
            _nv12Views[nv12.NativePointer] = views;
        }
        Draw(views.y, _canvasSrv, _psY, new Viewport(0, 0, Width, Height));
        Draw(views.uv, _canvasSrv, _psUV, new Viewport(0, 0, Width / 2, Height / 2));
    }

    private void Draw(ID3D11RenderTargetView rtv, ID3D11ShaderResourceView srv, ID3D11PixelShader ps, Viewport vp)
    {
        var ctx = _gpu.Context;
        ctx.OMSetRenderTargets(rtv, null);
        ctx.RSSetViewport(vp);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_vs);
        ctx.PSSetShader(ps);
        ctx.PSSetSampler(0, _sampler);
        ctx.PSSetShaderResource(0, srv);
        ctx.Draw(3, 0);
        ctx.PSSetShaderResource(0, null!);
        ctx.OMSetRenderTargets((ID3D11RenderTargetView)null!, null);
    }

    public void Dispose()
    {
        foreach (var v in _nv12Views.Values) { v.y.Dispose(); v.uv.Dispose(); }
        _nv12Views.Clear();
        _sourceSrv?.Dispose();
        _source?.Dispose();
        _canvasSrv.Dispose();
        _canvasRtv.Dispose();
        _canvas.Dispose();
        _sampler.Dispose();
        _psUV.Dispose();
        _psY.Dispose();
        _psCopy.Dispose();
        _vs.Dispose();
    }
}
