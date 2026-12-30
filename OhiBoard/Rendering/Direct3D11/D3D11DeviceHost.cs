using System.Numerics;
using System.Runtime.InteropServices;
using OhiBoard.Rendering.Ink;
using OhiBoard.Rendering.Shaders;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace OhiBoard.Rendering.Direct3D11;

[StructLayout(LayoutKind.Sequential, Pack = 16)]
internal struct BgConstants
{
    public Vector4 BgColor;
    public Vector4 LineColor;
    public Vector4 ViewportParams; // xy = OffsetPx, z = Zoom * DpiScale, w = PatternId
    public Vector4 ScreenSize;     // xy = Width, Height, z = DpiScale, w = 0
}

[StructLayout(LayoutKind.Sequential, Pack = 16)]
internal struct FrameConstants
{
    public Matrix4x4 ViewProjection;
    public Vector4 ViewportInfo;   // x = Zoom * DpiScale, y = PixelWidth, z = PixelHeight, w = 0
}

/// <summary>
/// Owns the Vortice D3D11 hardware device, immediate context, DXGI factory, compiled HLSL pipelines,
/// premultiplied-alpha blend state, and stencil-masked highlighter depth/stencil states.
/// Completely independent of WPF D3D9Ex / D3DImage!
/// </summary>
internal sealed class D3D11DeviceHost : IDisposable
{
    private bool _disposed;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IDXGIFactory2 Factory { get; }
    public string AdapterName { get; }
    public bool IsHardware { get; }

    public ID3D11VertexShader BgVs { get; }
    public ID3D11PixelShader BgPs { get; }

    public ID3D11VertexShader InkVs { get; }
    public ID3D11PixelShader InkPs { get; }
    public ID3D11InputLayout InkLayout { get; }

    public ID3D11VertexShader QuadVs { get; }
    public ID3D11PixelShader QuadPs { get; }
    public ID3D11InputLayout QuadLayout { get; }

    public ID3D11Buffer BgConstantBuffer { get; }
    public ID3D11Buffer FrameConstantBuffer { get; }

    public ID3D11BlendState PremultipliedBlendState { get; }
    public ID3D11BlendState StraightAlphaBlendState { get; }
    public ID3D11RasterizerState NoCullRasterizer { get; }
    public ID3D11SamplerState LinearClampSampler { get; }
    public ID3D11DepthStencilState DepthDisabledState { get; }
    public ID3D11DepthStencilState HighlighterStencilState { get; }

    private D3D11DeviceHost(
        ID3D11Device device,
        ID3D11DeviceContext context,
        IDXGIFactory2 factory,
        string adapterName,
        bool isHardware)
    {
        Device = device;
        Context = context;
        Factory = factory;
        AdapterName = adapterName;
        IsHardware = isHardware;

        // Compile embedded HLSL SM 5.0 shaders via built-in d3dcompiler_47.dll
        byte[] bgVsCode = InkShaders.Compile(InkShaders.BackgroundHlsl, "BgVS", "vs_5_0", "Bg.hlsl");
        byte[] bgPsCode = InkShaders.Compile(InkShaders.BackgroundHlsl, "BgPS", "ps_5_0", "Bg.hlsl");
        BgVs = device.CreateVertexShader(bgVsCode);
        BgPs = device.CreatePixelShader(bgPsCode);

        byte[] inkVsCode = InkShaders.Compile(InkShaders.InkHlsl, "InkVS", "vs_5_0", "Ink.hlsl");
        byte[] inkPsCode = InkShaders.Compile(InkShaders.InkHlsl, "InkPS", "ps_5_0", "Ink.hlsl");
        InkVs = device.CreateVertexShader(inkVsCode);
        InkPs = device.CreatePixelShader(inkPsCode);
        InkLayout = device.CreateInputLayout(
            [
                new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
                new InputElementDescription("TEXCOORD", 1, Format.R32_Float, 16, 0),
                new InputElementDescription("TEXCOORD", 2, Format.R32_Float, 20, 0),
                new InputElementDescription("COLOR", 0, Format.R32_UInt, 24, 0),
                new InputElementDescription("TEXCOORD", 3, Format.R32_UInt, 28, 0)
            ],
            inkVsCode);

        byte[] quadVsCode = InkShaders.Compile(InkShaders.QuadHlsl, "QuadVS", "vs_5_0", "Quad.hlsl");
        byte[] quadPsCode = InkShaders.Compile(InkShaders.QuadHlsl, "QuadPS", "ps_5_0", "Quad.hlsl");
        QuadVs = device.CreateVertexShader(quadVsCode);
        QuadPs = device.CreatePixelShader(quadPsCode);
        QuadLayout = device.CreateInputLayout(
            [
                new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0),
                new InputElementDescription("COLOR", 0, Format.R32_UInt, 16, 0)
            ],
            quadVsCode);

        BgConstantBuffer = device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<BgConstants>(),
            BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write));

        FrameConstantBuffer = device.CreateBuffer(new BufferDescription(
            (uint)Marshal.SizeOf<FrameConstants>(),
            BindFlags.ConstantBuffer,
            ResourceUsage.Dynamic,
            CpuAccessFlags.Write));

        // Premultiplied alpha blending (src * 1 + dst * (1 - srcA))
        var pmBlend = new BlendDescription();
        pmBlend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        PremultipliedBlendState = device.CreateBlendState(pmBlend);

        // Straight alpha blending (for non-premultiplied BGRA images)
        var saBlend = new BlendDescription();
        saBlend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.SourceAlpha,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        StraightAlphaBlendState = device.CreateBlendState(saBlend);

        var rast = new RasterizerDescription(CullMode.None, FillMode.Solid)
        {
            ScissorEnable = false,
            MultisampleEnable = false,
            AntialiasedLineEnable = false
        };
        NoCullRasterizer = device.CreateRasterizerState(rast);

        LinearClampSampler = device.CreateSamplerState(new SamplerDescription(
            Filter.MinMagMipLinear,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp,
            TextureAddressMode.Clamp));

        DepthDisabledState = device.CreateDepthStencilState(new DepthStencilDescription(false, DepthWriteMask.Zero, ComparisonFunction.Always));

        // Stencil-masked highlighter: only writes each pixel ONCE per stroke ID -> ZERO dark overlap seams at corners!
        var hiStencil = new DepthStencilDescription(false, DepthWriteMask.Zero, ComparisonFunction.Always)
        {
            StencilEnable = true,
            StencilReadMask = 0xFF,
            StencilWriteMask = 0xFF,
            FrontFace = new DepthStencilOperationDescription(
                StencilOperation.Keep,
                StencilOperation.Keep,
                StencilOperation.Replace,
                ComparisonFunction.NotEqual),
            BackFace = new DepthStencilOperationDescription(
                StencilOperation.Keep,
                StencilOperation.Keep,
                StencilOperation.Replace,
                ComparisonFunction.NotEqual)
        };
        HighlighterStencilState = device.CreateDepthStencilState(hiStencil);
    }

    public static D3D11DeviceHost? TryCreate()
    {
        try
        {
            FeatureLevel[] levels =
            [
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1,
                FeatureLevel.Level_10_0
            ];

            ID3D11Device? dev;
            ID3D11DeviceContext? ctx;
            bool isHardware = true;
            var res = D3D11.D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                levels,
                out dev,
                out ctx);

            if (res.Failure || dev == null || ctx == null)
            {
                isHardware = false;
                res = D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Warp,
                    DeviceCreationFlags.BgraSupport,
                    levels,
                    out dev,
                    out ctx);
                if (res.Failure || dev == null || ctx == null) return null;
            }

            using var dxgiDev = dev.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDev.GetAdapter();
            string name = adapter.Description.Description.Trim('\0', ' ');
            var factory = adapter.GetParent<IDXGIFactory2>();
            return new D3D11DeviceHost(dev, ctx, factory, name, isHardware);
        }
        catch
        {
            return null;
        }
    }

    public bool IsDeviceRemoved()
    {
        if (_disposed) return true;
        try { return Device.DeviceRemovedReason.Failure; }
        catch { return true; }
    }

    public void UpdateFrameConstants(double offsetX, double offsetY, double zoom, double dpiScale, int pixelW, int pixelH)
    {
        float scale = (float)(zoom * dpiScale);
        float ox = (float)(offsetX * dpiScale);
        float oy = (float)(offsetY * dpiScale);
        float w = Math.Max(1f, pixelW);
        float h = Math.Max(1f, pixelH);

        // World -> Screen Pixel -> NDC [-1..1, +1..-1] in one row-major matrix!
        // sx = wx * scale + ox  => ndcX = (sx / w) * 2 - 1 = wx * (2*scale/w) + (2*ox/w - 1)
        // sy = wy * scale + oy  => ndcY = 1 - (sy / h) * 2 = wy * (-2*scale/h) + (1 - 2*oy/h)
        var vp = new Matrix4x4(
            2f * scale / w, 0f, 0f, 0f,
            0f, -2f * scale / h, 0f, 0f,
            0f, 0f, 1f, 0f,
            2f * ox / w - 1f, 1f - 2f * oy / h, 0f, 1f);

        UpdateFrameConstantsMatrix(vp, scale, pixelW, pixelH);
    }

    public void UpdateFrameConstantsMatrix(in Matrix4x4 viewProj, float effectiveScale, int pixelW, int pixelH)
    {
        var fc = new FrameConstants
        {
            ViewProjection = viewProj,
            ViewportInfo = new Vector4(effectiveScale, pixelW, pixelH, 0f)
        };
        var mapped = Context.Map(FrameConstantBuffer, 0, MapMode.WriteDiscard);
        try
        {
            Marshal.StructureToPtr(fc, mapped.DataPointer, false);
        }
        finally
        {
            Context.Unmap(FrameConstantBuffer, 0);
        }
    }

    public void UpdateBgConstants(in BgConstants bg)
    {
        var mapped = Context.Map(BgConstantBuffer, 0, MapMode.WriteDiscard);
        try
        {
            Marshal.StructureToPtr(bg, mapped.DataPointer, false);
        }
        finally
        {
            Context.Unmap(BgConstantBuffer, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        HighlighterStencilState.Dispose();
        DepthDisabledState.Dispose();
        LinearClampSampler.Dispose();
        NoCullRasterizer.Dispose();
        StraightAlphaBlendState.Dispose();
        PremultipliedBlendState.Dispose();
        FrameConstantBuffer.Dispose();
        BgConstantBuffer.Dispose();
        QuadLayout.Dispose();
        QuadPs.Dispose();
        QuadVs.Dispose();
        InkLayout.Dispose();
        InkPs.Dispose();
        InkVs.Dispose();
        BgPs.Dispose();
        BgVs.Dispose();
        Factory.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
