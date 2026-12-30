using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using OhiBoard.Models;

namespace OhiBoard.Rendering.Ink;

/// <summary>
/// Compact 32-byte GPU vertex for all 6 brush styles, highlighter, and geometric shapes.
/// World-space Position is transformed on the GPU via ViewProjection matrix (O(1) pan &amp; zoom).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct InkVertex
{
    /// <summary>World-space position (X, Y).</summary>
    public Vector2 Position;

    /// <summary>X = cumulative path arc length in world units; Y = signed cross-stroke coordinate [-1, +1] (cap distance &gt; 1).</summary>
    public Vector2 TexCoord;

    /// <summary>Local stroke half-width in world units (used in PS for zoom-invariant analytical AA).</summary>
    public float HalfWidth;

    /// <summary>Normalized stylus/velocity pressure.</summary>
    public float Pressure;

    /// <summary>Packed R8G8B8A8 color.</summary>
    public uint Color;

    /// <summary>
    /// Packed shader flags:
    /// bits 0..3   : BrushStyle (0=Monoline, 1=Calligraphy, 2=BrushPen, 3=Chalk, 4=Pencil, 5=Dashed)
    /// bit  4      : IsHighlighter
    /// bits 8..23  : TextureSeed (16-bit)
    /// </summary>
    public uint Flags;

    public static uint PackColor(Color c)
        => (uint)c.R | ((uint)c.G << 8) | ((uint)c.B << 16) | ((uint)c.A << 24);

    public static uint PackFlags(BrushStyle brush, bool isHighlighter, int textureSeed)
    {
        uint b = (uint)((int)brush & 0xF);
        uint hi = isHighlighter ? 0x10u : 0u;
        uint seed = (uint)(textureSeed & 0xFFFF) << 8;
        return b | hi | seed;
    }
}

/// <summary>
/// 20-byte GPU vertex for rotated BoardImageItem quads and L2 512x512 cached tile blits.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct QuadVertex
{
    public Vector2 Position;
    public Vector2 Uv;
    public uint Color;
}

/// <summary>
/// Immutable CPU-side tessellated triangle mesh for a committed stroke, ready for batched GPU upload
/// or L2 tile baking. Created in O(1) on pen-up by sealing the active LiveStrokeMeshBuilder!
/// </summary>
internal sealed class GpuStrokeMesh
{
    public required StrokeItem Owner { get; init; }
    public required InkVertex[] Vertices { get; init; }
    public required int VertexCount { get; init; }
    public required uint[] Indices { get; init; }
    public required int IndexCount { get; init; }
    public required bool IsHighlighter { get; init; }
    public required long RenderOrder { get; init; }
    public required System.Windows.Rect WorldBounds { get; init; }
}
