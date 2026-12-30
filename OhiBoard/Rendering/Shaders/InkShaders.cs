using System.Runtime.InteropServices;
using System.Text;

namespace OhiBoard.Rendering.Shaders;

/// <summary>
/// Embedded HLSL SM 5.0 shaders for the OhiBoard D3D11 GPU Ink Engine, compiled at startup via Windows'
/// built-in d3dcompiler_47.dll (zero extra native DLLs, works offline on Win10 19044+ &amp; Win11).
/// Includes:
///   1) Background + Pattern shader (Grid / Dots / Ruled / TianZiGe in 1 GPU triangle)
///   2) Unified 6-Brush Ink shader (Monoline, Calligraphy, BrushPen, Chalk noise, Pencil grain, Dashed, Highlighter + analytical SDF AA)
///   3) Textured Quad shader (360° rotated BoardImageItem &amp; L2 512x512 GPU tile blits)
/// </summary>
internal static class InkShaders
{
    private const uint D3DCOMPILE_OPTIMIZATION_LEVEL3 = (1 << 15);

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi)]
    private static extern int D3DCompile(
        [In] byte[] pSrcData,
        nuint srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);

    [ComImport, Guid("8BA5FB08-5195-40E2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3DBlob
    {
        [PreserveSig] IntPtr GetBufferPointer();
        [PreserveSig] nuint GetBufferSize();
    }

    public static byte[] Compile(string hlsl, string entryPoint, string profile, string debugName = "OhiBoard.hlsl")
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(
            srcBytes,
            (nuint)srcBytes.Length,
            debugName,
            IntPtr.Zero,
            IntPtr.Zero,
            entryPoint,
            profile,
            D3DCOMPILE_OPTIMIZATION_LEVEL3,
            0,
            out IntPtr codePtr,
            out IntPtr errPtr);

        try
        {
            if (hr < 0 || codePtr == IntPtr.Zero)
            {
                string errMsg = "Unknown HLSL compile error";
                if (errPtr != IntPtr.Zero)
                {
                    var errBlob = (ID3DBlob)Marshal.GetObjectForIUnknown(errPtr);
                    errMsg = Marshal.PtrToStringAnsi(errBlob.GetBufferPointer(), (int)errBlob.GetBufferSize()) ?? errMsg;
                }
                throw new InvalidOperationException($"HLSL compile failed ({entryPoint}/{profile}, hr=0x{hr:X8}): {errMsg}");
            }

            var blob = (ID3DBlob)Marshal.GetObjectForIUnknown(codePtr);
            int size = (int)blob.GetBufferSize();
            byte[] bytecode = new byte[size];
            Marshal.Copy(blob.GetBufferPointer(), bytecode, 0, size);
            return bytecode;
        }
        finally
        {
            if (codePtr != IntPtr.Zero) Marshal.Release(codePtr);
            if (errPtr != IntPtr.Zero) Marshal.Release(errPtr);
        }
    }

    /// <summary>
    /// 1) Background + Infinite Canvas Pattern Shader (Grid, Dots, Ruled, TianZiGe) — 1 full-screen triangle.
    /// </summary>
    public const string BackgroundHlsl = @"
cbuffer BgConstants : register(b0)
{
    float4 BgColor;        // RGBA 0..1
    float4 LineColor;      // Subtle grid/line RGBA 0..1
    float4 ViewportParams; // xy = OffsetX, OffsetY (px); z = Zoom * DpiScale; w = PatternId (0=None,1=Grid,2=Dots,3=Ruled,4=TianZiGe)
    float4 ScreenSize;     // xy = PixelWidth, PixelHeight; z = DpiScale; w = 0
};

struct VSOut
{
    float4 Pos : SV_POSITION;
};

VSOut BgVS(uint vid : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.Pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float4 BgPS(VSOut inp) : SV_TARGET
{
    float4 col = BgColor;
    int pat = (int)(ViewportParams.w + 0.5);
    if (pat == 0) return float4(col.rgb, 1.0);

    float scale = max(0.01, ViewportParams.z);
    float2 world = (inp.Pos.xy - ViewportParams.xy) / scale;
    float pxWorld = 1.0 / scale;

    float mask = 0.0;
    if (pat == 1) // Grid (40 world units)
    {
        float gridStep = 40.0;
        float2 g = abs(frac(world / gridStep + 0.5) - 0.5) * gridStep;
        float d = min(g.x, g.y);
        mask = 1.0 - smoothstep(pxWorld * 0.45, pxWorld * 1.25, d);
    }
    else if (pat == 2) // Dots (32 world units)
    {
        float gridStep = 32.0;
        float2 g = (frac(world / gridStep + 0.5) - 0.5) * gridStep;
        float d = length(g);
        float r = max(1.6, pxWorld * 1.2);
        mask = 1.0 - smoothstep(r - pxWorld * 0.6, r + pxWorld * 0.6, d);
    }
    else if (pat == 3) // Ruled lines (44 world units)
    {
        float gridStep = 44.0;
        float gy = abs(frac(world.y / gridStep + 0.5) - 0.5) * gridStep;
        mask = 1.0 - smoothstep(pxWorld * 0.5, pxWorld * 1.35, gy);
    }
    else if (pat == 4) // TianZiGe (120 world units outer box + dashed inner cross)
    {
        float gridStep = 120.0;
        float2 cell = frac(world / gridStep) * gridStep;
        float outerD = min(min(cell.x, gridStep - cell.x), min(cell.y, gridStep - cell.y));
        float outerM = 1.0 - smoothstep(pxWorld * 0.6, pxWorld * 1.5, outerD);

        float2 mid = abs(cell - gridStep * 0.5);
        float innerX = (1.0 - smoothstep(pxWorld * 0.4, pxWorld * 1.1, mid.x)) * step(0.5, frac(cell.y / 12.0));
        float innerY = (1.0 - smoothstep(pxWorld * 0.4, pxWorld * 1.1, mid.y)) * step(0.5, frac(cell.x / 12.0));
        mask = max(outerM, max(innerX, innerY) * 0.55);
    }

    float3 rgb = lerp(col.rgb, LineColor.rgb, mask * LineColor.a);
    return float4(rgb, 1.0);
}
";

    /// <summary>
    /// 2) Unified 6-Brush + Highlighter GPU Ink Shader with world-space ViewProjection matrix and analytical AA.
    /// </summary>
    public const string InkHlsl = @"
cbuffer FrameConstants : register(b0)
{
    row_major float4x4 ViewProjection;
    float4 ViewportInfo; // x = Zoom * DpiScale, y = PixelWidth, z = PixelHeight, w = 0
};

struct VSIn
{
    float2 Position  : POSITION;
    float2 TexCoord  : TEXCOORD0;
    float  HalfWidth : TEXCOORD1;
    float  Pressure  : TEXCOORD2;
    uint   Color     : COLOR0;
    uint   Flags     : TEXCOORD3;
};

struct VSOut
{
    float4 Pos       : SV_POSITION;
    float2 TexCoord  : TEXCOORD0;
    float  HalfWidth : TEXCOORD1;
    float  Pressure  : TEXCOORD2;
    float4 Color     : COLOR0;
    nointerpolation uint Flags : TEXCOORD3;
};

float4 UnpackColor(uint c)
{
    return float4(
        (float)(c & 0xFFu),
        (float)((c >> 8) & 0xFFu),
        (float)((c >> 16) & 0xFFu),
        (float)((c >> 24) & 0xFFu)
    ) / 255.0;
}

VSOut InkVS(VSIn inp)
{
    VSOut o;
    o.Pos = mul(float4(inp.Position.x, inp.Position.y, 0.0, 1.0), ViewProjection);
    o.TexCoord = inp.TexCoord;
    o.HalfWidth = inp.HalfWidth;
    o.Pressure = inp.Pressure;
    o.Color = UnpackColor(inp.Color);
    o.Flags = inp.Flags;
    return o;
}

float Hash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float ValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = Hash21(i);
    float b = Hash21(i + float2(1.0, 0.0));
    float c = Hash21(i + float2(0.0, 1.0));
    float d = Hash21(i + float2(1.0, 1.0));
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float4 InkPS(VSOut inp) : SV_TARGET
{
    uint brush = inp.Flags & 0xFu;
    bool isHighlighter = (inp.Flags & 0x10u) != 0u;
    float seed = (float)((inp.Flags >> 8) & 0xFFFFu) * 0.0137;

    float vAbs = abs(inp.TexCoord.y);
    // Zoom-invariant analytical edge anti-aliasing (~1.2 screen pixels)
    float aa = max(fwidth(vAbs) * 1.15, 0.02);
    float edgeAlpha = 1.0 - smoothstep(1.0 - aa, 1.0 + aa * 0.35, vAbs);
    if (edgeAlpha <= 0.002) discard;

    float alpha = inp.Color.a * edgeAlpha;

    if (!isHighlighter)
    {
        if (brush == 3u) // Chalk: dry procedural grain + rough edge crumble
        {
            float2 np = float2(inp.TexCoord.x * 0.42 + seed, inp.TexCoord.y * inp.HalfWidth * 0.42 + seed * 1.7);
            float n1 = ValueNoise(np);
            float n2 = ValueNoise(np * 2.7 + 11.3);
            float grain = n1 * 0.65 + n2 * 0.35;
            float crumble = smoothstep(0.22 + vAbs * 0.45, 0.72, grain);
            alpha *= lerp(0.32, 0.96, crumble);
        }
        else if (brush == 4u) // Pencil: crisp graphite paper tooth + pressure opacity
        {
            float2 np = float2(inp.TexCoord.x * 0.85 + seed, inp.TexCoord.y * inp.HalfWidth * 0.85 + seed * 2.1);
            float tooth = ValueNoise(np) * 0.55 + ValueNoise(np * 3.1) * 0.45;
            float pFactor = saturate(0.55 + inp.Pressure * 0.42);
            alpha *= pFactor * lerp(0.42, 1.0, smoothstep(0.20, 0.82, tooth));
        }
        else if (brush == 5u) // Dashed: crisp cumulative-length dash pattern
        {
            float dashLen = max(12.0, inp.HalfWidth * 4.4);
            float gapLen = max(8.0, inp.HalfWidth * 2.6);
            float period = dashLen + gapLen;
            float phase = fmod(inp.TexCoord.x, period);
            float dAA = max(fwidth(inp.TexCoord.x) * 1.1, 0.5);
            float dashMask = smoothstep(0.0, dAA, phase) * (1.0 - smoothstep(dashLen - dAA, dashLen + dAA, phase));
            if (dashMask <= 0.01) discard;
            alpha *= dashMask;
        }
    }

    // Premultiplied alpha output (works identically for direct SwapChain & L2 offscreen tile blending!)
    return float4(inp.Color.rgb * alpha, alpha);
}
";

    /// <summary>
    /// 3) Textured Quad Shader for 360° rotated BoardImageItem sprites and L2 512x512 GPU tile blits.
    /// </summary>
    public const string QuadHlsl = @"
cbuffer FrameConstants : register(b0)
{
    row_major float4x4 ViewProjection;
    float4 ViewportInfo;
};

Texture2D QuadTex : register(t0);
SamplerState LinearClamp : register(s0);

struct VSIn
{
    float2 Position : POSITION;
    float2 Uv       : TEXCOORD0;
    uint   Color    : COLOR0;
};

struct VSOut
{
    float4 Pos   : SV_POSITION;
    float2 Uv    : TEXCOORD0;
    float4 Color : COLOR0;
};

float4 UnpackColor(uint c)
{
    return float4(
        (float)(c & 0xFFu),
        (float)((c >> 8) & 0xFFu),
        (float)((c >> 16) & 0xFFu),
        (float)((c >> 24) & 0xFFu)
    ) / 255.0;
}

VSOut QuadVS(VSIn inp)
{
    VSOut o;
    o.Pos = mul(float4(inp.Position.x, inp.Position.y, 0.0, 1.0), ViewProjection);
    o.Uv = inp.Uv;
    o.Color = UnpackColor(inp.Color);
    return o;
}

float4 QuadPS(VSOut inp) : SV_TARGET
{
    float4 tex = QuadTex.Sample(LinearClamp, inp.Uv);
    return tex * inp.Color;
}
";
}
