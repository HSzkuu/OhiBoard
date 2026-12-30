using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Models;
using OhiBoard.Rendering.Ink;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace OhiBoard.Rendering.Direct3D11;

/// <summary>
/// Manages GPU memory for the D3D11 ink renderer across 3 levels:
/// - L0: Dynamic live vertex/index buffers (active strokes, incremental updates)
/// - L1: Dynamic committed batch vertex/index buffers (fast batched draw of visible uncached strokes)
/// - L2: 512x512 world-space GPU Tile Cache with strict LRU VRAM budget (default 96 MiB on iGPU)
/// - Image texture cache for 360° rotated BoardImageItems
/// </summary>
internal sealed class GpuInkResources : IDisposable
{
    public const double TileWorldSize = 512.0;
    public const int TilePixelSize = 512; // 512x512 RGBA8 = 1.0 MiB per baked GPU tile
    public const int MinStrokesToBakeTile = 24;
    private const int InitialBatchVertCap = 131_072;  // 4 MiB
    private const int InitialBatchIndexCap = 393_216; // 1.5 MiB
    private const int QuadVertCap = 2048;

    private sealed class GpuTileEntry
    {
        public readonly long Key;
        public readonly int TileX;
        public readonly int TileY;
        public readonly List<GpuStrokeMesh> Strokes = new();
        public ID3D11Texture2D? Texture;
        public ID3D11RenderTargetView? Rtv;
        public ID3D11ShaderResourceView? Srv;
        public bool Dirty = true;
        public long LastUsedFrame;

        public bool IsBaked => Texture != null && Rtv != null && Srv != null;

        public GpuTileEntry(long key, int tx, int ty)
        {
            Key = key;
            TileX = tx;
            TileY = ty;
        }

        public void ReleaseGpu()
        {
            Srv?.Dispose(); Srv = null;
            Rtv?.Dispose(); Rtv = null;
            Texture?.Dispose(); Texture = null;
            Dirty = true;
        }
    }

    private sealed class GpuImageEntry
    {
        public required ID3D11Texture2D Texture;
        public required ID3D11ShaderResourceView Srv;
        public long LastUsedFrame;

        public void Dispose()
        {
            Srv.Dispose();
            Texture.Dispose();
        }
    }

    private readonly D3D11DeviceHost _host;
    private ID3D11Buffer _batchVb;
    private ID3D11Buffer _batchIb;
    private int _batchVbCap;
    private int _batchIbCap;

    private ID3D11Buffer _quadVb;
    private ID3D11Buffer _quadIb;

    // L1 committed meshes + L2 spatial tile table
    private readonly Dictionary<StrokeItem, GpuStrokeMesh> _committedMeshes = new();
    private readonly Dictionary<StrokeItem, List<long>> _strokeToTiles = new();
    private readonly Dictionary<long, GpuTileEntry> _tiles = new();
    private readonly Dictionary<BitmapSource, GpuImageEntry> _imageTextures = new();

    private long _frameCounter;
    private int _bakedTileCount;
    private long _tileBudgetBytes = 96L * 1024 * 1024; // Default 96 MiB (adaptive per hardware tier)
    private bool _disposed;

    // Reusable per-frame scratch lists (0 GC allocs per render frame!)
    private readonly List<GpuStrokeMesh> _drawScratch = new(512);
    private readonly HashSet<StrokeItem> _seenStrokeScratch = new();
    private readonly List<GpuTileEntry> _visibleTilesScratch = new(64);
    private readonly List<GpuTileEntry> _evictScratch = new(64);

    public GpuInkResources(D3D11DeviceHost host)
    {
        _host = host;
        _batchVbCap = InitialBatchVertCap;
        _batchIbCap = InitialBatchIndexCap;
        _batchVb = CreateDynamicBuffer(_host.Device, _batchVbCap * Unsafe.SizeOf<InkVertex>(), BindFlags.VertexBuffer);
        _batchIb = CreateDynamicBuffer(_host.Device, _batchIbCap * sizeof(uint), BindFlags.IndexBuffer);
        _quadVb = CreateDynamicBuffer(_host.Device, QuadVertCap * Unsafe.SizeOf<QuadVertex>(), BindFlags.VertexBuffer);
        _quadIb = CreateQuadIndexBuffer(_host.Device, QuadVertCap / 4);
    }

    public int CommittedMeshCount => _committedMeshes.Count;
    public int BakedTileCount => _bakedTileCount;
    public double EstimatedVramMb => (_bakedTileCount * (TilePixelSize * TilePixelSize * 4.0)
        + _batchVbCap * 32.0 + _batchIbCap * 4.0) / (1024.0 * 1024.0);

    public void SetTileBudgetMb(double budgetMb)
    {
        _tileBudgetBytes = (long)(Math.Clamp(budgetMb, 32.0, 256.0) * 1024.0 * 1024.0);
        EnforceTileVramBudget();
    }

    public void ClearAllCommitted()
    {
        _committedMeshes.Clear();
        _strokeToTiles.Clear();
        foreach (var tile in _tiles.Values) tile.ReleaseGpu();
        _tiles.Clear();
        _bakedTileCount = 0;
    }

    public void AddCommittedMesh(GpuStrokeMesh mesh)
    {
        if (mesh.VertexCount == 0 || mesh.IndexCount == 0) return;
        if (_committedMeshes.ContainsKey(mesh.Owner))
        {
            RemoveCommittedStroke(mesh.Owner);
        }

        _committedMeshes[mesh.Owner] = mesh;
        var b = mesh.WorldBounds;
        if (b.IsEmpty) return;

        int minTx = (int)Math.Floor(b.Left / TileWorldSize);
        int maxTx = (int)Math.Floor(b.Right / TileWorldSize);
        int minTy = (int)Math.Floor(b.Top / TileWorldSize);
        int maxTy = (int)Math.Floor(b.Bottom / TileWorldSize);

        // Cap tile fan-out for gigantic canvas-spanning strokes (they stay on L1 vector draw cleanly)
        if ((long)(maxTx - minTx + 1) * (maxTy - minTy + 1) > 24)
        {
            long key = MakeTileKey(minTx, minTy);
            var tile = GetOrCreateTile(key, minTx, minTy);
            tile.Strokes.Add(mesh);
            tile.Dirty = true;
            _strokeToTiles[mesh.Owner] = [key];
            return;
        }

        var keys = new List<long>((maxTx - minTx + 1) * (maxTy - minTy + 1));
        for (int ty = minTy; ty <= maxTy; ty++)
        {
            for (int tx = minTx; tx <= maxTx; tx++)
            {
                long key = MakeTileKey(tx, ty);
                var tile = GetOrCreateTile(key, tx, ty);
                tile.Strokes.Add(mesh);
                tile.Dirty = true;
                keys.Add(key);
            }
        }
        _strokeToTiles[mesh.Owner] = keys;
    }

    public void RemoveCommittedStroke(StrokeItem stroke)
    {
        _committedMeshes.Remove(stroke);
        if (_strokeToTiles.TryGetValue(stroke, out var keys))
        {
            for (int i = 0; i < keys.Count; i++)
            {
                if (_tiles.TryGetValue(keys[i], out var tile))
                {
                    for (int k = tile.Strokes.Count - 1; k >= 0; k--)
                    {
                        if (ReferenceEquals(tile.Strokes[k].Owner, stroke))
                        {
                            tile.Strokes.RemoveAt(k);
                            tile.Dirty = true;
                            break;
                        }
                    }
                    if (tile.Strokes.Count == 0)
                    {
                        if (tile.IsBaked) _bakedTileCount = Math.Max(0, _bakedTileCount - 1);
                        tile.ReleaseGpu();
                        _tiles.Remove(keys[i]);
                    }
                }
            }
            _strokeToTiles.Remove(stroke);
        }
    }

    public void NextFrame() => _frameCounter++;

    /// <summary>
    /// Renders all visible committed strokes using L2 512x512 GPU tiles for dense regions (O(tiles)!)
    /// and L1 batched dynamic vertex/index draw for sparse/zoomed-in regions.
    /// </summary>
    public void RenderCommittedVisible(
        ID3D11RenderTargetView mainRtv,
        ID3D11DepthStencilView? mainDsv,
        double offsetX,
        double offsetY,
        double zoom,
        double dpiScale,
        int pixelW,
        int pixelH,
        bool isInteractivelyZooming)
    {
        if (_committedMeshes.Count == 0) return;

        double invScale = 1.0 / Math.Max(0.01, zoom * dpiScale);
        double leftW = -offsetX * dpiScale * invScale;
        double topW = -offsetY * dpiScale * invScale;
        double rightW = leftW + pixelW * invScale;
        double bottomW = topW + pixelH * invScale;

        int minTx = (int)Math.Floor(leftW / TileWorldSize);
        int maxTx = (int)Math.Floor(rightW / TileWorldSize);
        int minTy = (int)Math.Floor(topW / TileWorldSize);
        int maxTy = (int)Math.Floor(bottomW / TileWorldSize);

        // Use L2 tile cache whenever zoom <= 1.65 (at high zoom >1.65x, draw crisp direct L1 vectors!)
        bool allowTileCache = zoom * dpiScale <= 2.2;
        int maxBakesThisFrame = isInteractivelyZooming ? 1 : 4;
        int bakesDone = 0;

        _visibleTilesScratch.Clear();
        _drawScratch.Clear();
        _seenStrokeScratch.Clear();

        foreach (var tile in _tiles.Values)
        {
            if (tile.TileX < minTx || tile.TileX > maxTx || tile.TileY < minTy || tile.TileY > maxTy)
                continue;
            if (tile.Strokes.Count == 0) continue;

            tile.LastUsedFrame = _frameCounter;

            // Check if this tile qualifies for L2 baking (dense tile without cross-tile giant strokes)
            bool canBake = allowTileCache && tile.Strokes.Count >= MinStrokesToBakeTile;
            if (canBake && (!tile.IsBaked || tile.Dirty) && bakesDone < maxBakesThisFrame)
            {
                BakeTile(tile);
                bakesDone++;
            }

            if (allowTileCache && tile.IsBaked && !tile.Dirty)
            {
                _visibleTilesScratch.Add(tile);
            }
            else
            {
                for (int i = 0; i < tile.Strokes.Count; i++)
                {
                    var m = tile.Strokes[i];
                    if (_seenStrokeScratch.Add(m.Owner))
                    {
                        _drawScratch.Add(m);
                    }
                }
            }
        }

        if (bakesDone > 0)
        {
            EnforceTileVramBudget();
        }

        // Restore main render target & viewport after any tile bakes
        _host.Context.OMSetRenderTargets(mainRtv, mainDsv);
        _host.Context.RSSetViewport(new Viewport(0, 0, pixelW, pixelH));
        _host.UpdateFrameConstants(offsetX, offsetY, zoom, dpiScale, pixelW, pixelH);

        // 1. Blit L2 cached 512x512 tiles in O(tiles) single-quad draws!
        if (_visibleTilesScratch.Count > 0)
        {
            BlitTiles(_visibleTilesScratch);
        }

        // 2. Draw remaining visible L1 vector strokes sorted by RenderOrder in batched draw calls!
        if (_drawScratch.Count > 0)
        {
            _drawScratch.Sort((a, b) => a.RenderOrder.CompareTo(b.RenderOrder));
            DrawStrokeBatch(_drawScratch, mainDsv);
        }
    }

    /// <summary>
    /// Renders active L0 live strokes directly on top of committed strokes in 1 batched draw call!
    /// </summary>
    public void RenderLiveMeshes(IReadOnlyList<GpuStrokeMesh> liveMeshes, ID3D11DepthStencilView? mainDsv)
    {
        if (liveMeshes.Count == 0) return;
        DrawStrokeBatch(liveMeshes, mainDsv);
    }

    /// <summary>
    /// Renders BoardImageItem sprites (either below-ink or above-ink pass) with exact 360° world-space rotation!
    /// </summary>
    public void RenderImages(IReadOnlyList<D3D11ImageDrawItem> images, bool aboveStrokes)
    {
        if (images.Count == 0) return;

        var ctx = _host.Context;
        ctx.IASetInputLayout(_host.QuadLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_host.QuadVs);
        ctx.VSSetConstantBuffer(0, _host.FrameConstantBuffer);
        ctx.PSSetShader(_host.QuadPs);
        ctx.PSSetSampler(0, _host.LinearClampSampler);
        ctx.OMSetBlendState(_host.StraightAlphaBlendState);
        ctx.OMSetDepthStencilState(_host.DepthDisabledState);

        Span<QuadVertex> quad = stackalloc QuadVertex[4];
        for (int i = 0; i < images.Count; i++)
        {
            var img = images[i];
            if (img.IsAboveStrokes != aboveStrokes) continue;

            var tex = GetOrUploadImageTexture(img.Bitmap);
            if (tex == null) continue;
            tex.LastUsedFrame = _frameCounter;

            float cx = (float)(img.X + img.Width * 0.5);
            float cy = (float)(img.Y + img.Height * 0.5);
            float hw = (float)(img.Width * 0.5);
            float hh = (float)(img.Height * 0.5);
            float rad = (float)(img.RotationDegrees * Math.PI / 180.0);
            float cos = MathF.Cos(rad);
            float sin = MathF.Sin(rad);

            Vector2 Rotate(float lx, float ly) => new(cx + lx * cos - ly * sin, cy + lx * sin + ly * cos);

            quad[0] = new QuadVertex { Position = Rotate(-hw, -hh), Uv = new Vector2(0, 0), Color = 0xFFFFFFFFu };
            quad[1] = new QuadVertex { Position = Rotate(hw, -hh), Uv = new Vector2(1, 0), Color = 0xFFFFFFFFu };
            quad[2] = new QuadVertex { Position = Rotate(hw, hh), Uv = new Vector2(1, 1), Color = 0xFFFFFFFFu };
            quad[3] = new QuadVertex { Position = Rotate(-hw, hh), Uv = new Vector2(0, 1), Color = 0xFFFFFFFFu };

            UploadQuadVertices(quad);
            ctx.IASetVertexBuffer(0, _quadVb, (uint)Unsafe.SizeOf<QuadVertex>());
            ctx.IASetIndexBuffer(_quadIb, Format.R32_UInt, 0);
            ctx.PSSetShaderResource(0, tex.Srv);
            ctx.DrawIndexed(6, 0, 0);
        }

        // Unbind SRV cleanly
        ctx.PSSetShaderResource(0, null!);
    }

    public void PruneUnusedImageTextures()
    {
        List<BitmapSource>? stale = null;
        foreach (var kv in _imageTextures)
        {
            if (_frameCounter - kv.Value.LastUsedFrame > 180)
            {
                stale ??= new List<BitmapSource>();
                stale.Add(kv.Key);
            }
        }
        if (stale != null)
        {
            for (int i = 0; i < stale.Count; i++)
            {
                if (_imageTextures.TryGetValue(stale[i], out var e))
                {
                    e.Dispose();
                    _imageTextures.Remove(stale[i]);
                }
            }
        }
    }

    private void BakeTile(GpuTileEntry tile)
    {
        if (!tile.IsBaked)
        {
            var desc = new Texture2DDescription(
                Format.B8G8R8A8_UNorm,
                TilePixelSize,
                TilePixelSize,
                mipLevels: 1,
                arraySize: 1,
                bindFlags: BindFlags.RenderTarget | BindFlags.ShaderResource);
            tile.Texture = _host.Device.CreateTexture2D(desc);
            tile.Rtv = _host.Device.CreateRenderTargetView(tile.Texture);
            tile.Srv = _host.Device.CreateShaderResourceView(tile.Texture);
            _bakedTileCount++;
        }

        var ctx = _host.Context;
        ctx.OMSetRenderTargets(tile.Rtv!);
        ctx.ClearRenderTargetView(tile.Rtv!, new Color4(0f, 0f, 0f, 0f));
        ctx.RSSetViewport(new Viewport(0, 0, TilePixelSize, TilePixelSize));

        // Orthogonal projection mapping [tileX*512 .. (tileX+1)*512, tileY*512 .. (tileY+1)*512] -> NDC [-1..1, +1..-1]
        float wx0 = (float)(tile.TileX * TileWorldSize);
        float wy0 = (float)(tile.TileY * TileWorldSize);
        float invW = (float)(2.0 / TileWorldSize);
        var vp = new Matrix4x4(
            invW, 0f, 0f, 0f,
            0f, -invW, 0f, 0f,
            0f, 0f, 1f, 0f,
            -wx0 * invW - 1f, 1f + wy0 * invW, 0f, 1f);
        _host.UpdateFrameConstantsMatrix(vp, (float)(TilePixelSize / TileWorldSize), TilePixelSize, TilePixelSize);

        tile.Strokes.Sort((a, b) => a.RenderOrder.CompareTo(b.RenderOrder));
        DrawStrokeBatch(tile.Strokes, mainDsv: null);
        tile.Dirty = false;
    }

    private void BlitTiles(List<GpuTileEntry> tiles)
    {
        var ctx = _host.Context;
        ctx.IASetInputLayout(_host.QuadLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_host.QuadVs);
        ctx.VSSetConstantBuffer(0, _host.FrameConstantBuffer);
        ctx.PSSetShader(_host.QuadPs);
        ctx.PSSetSampler(0, _host.LinearClampSampler);
        ctx.OMSetBlendState(_host.PremultipliedBlendState);
        ctx.OMSetDepthStencilState(_host.DepthDisabledState);

        Span<QuadVertex> quad = stackalloc QuadVertex[4];
        for (int i = 0; i < tiles.Count; i++)
        {
            var t = tiles[i];
            if (t.Srv == null) continue;
            float x0 = (float)(t.TileX * TileWorldSize);
            float y0 = (float)(t.TileY * TileWorldSize);
            float x1 = x0 + (float)TileWorldSize;
            float y1 = y0 + (float)TileWorldSize;

            quad[0] = new QuadVertex { Position = new Vector2(x0, y0), Uv = new Vector2(0, 0), Color = 0xFFFFFFFFu };
            quad[1] = new QuadVertex { Position = new Vector2(x1, y0), Uv = new Vector2(1, 0), Color = 0xFFFFFFFFu };
            quad[2] = new QuadVertex { Position = new Vector2(x1, y1), Uv = new Vector2(1, 1), Color = 0xFFFFFFFFu };
            quad[3] = new QuadVertex { Position = new Vector2(x0, y1), Uv = new Vector2(0, 1), Color = 0xFFFFFFFFu };

            UploadQuadVertices(quad);
            ctx.IASetVertexBuffer(0, _quadVb, (uint)Unsafe.SizeOf<QuadVertex>());
            ctx.IASetIndexBuffer(_quadIb, Format.R32_UInt, 0);
            ctx.PSSetShaderResource(0, t.Srv);
            ctx.DrawIndexed(6, 0, 0);
        }
        ctx.PSSetShaderResource(0, null!);
    }

    private unsafe void DrawStrokeBatch(IReadOnlyList<GpuStrokeMesh> meshes, ID3D11DepthStencilView? mainDsv)
    {
        int totalVerts = 0;
        int totalIndices = 0;
        for (int i = 0; i < meshes.Count; i++)
        {
            totalVerts += meshes[i].VertexCount;
            totalIndices += meshes[i].IndexCount;
        }
        if (totalVerts == 0 || totalIndices == 0) return;

        EnsureBatchCapacity(totalVerts, totalIndices);

        var ctx = _host.Context;
        var vbMap = ctx.Map(_batchVb, 0, MapMode.WriteDiscard);
        var ibMap = ctx.Map(_batchIb, 0, MapMode.WriteDiscard);
        int vCursor = 0;
        int iCursor = 0;
        try
        {
            InkVertex* dstV = (InkVertex*)vbMap.DataPointer;
            uint* dstI = (uint*)ibMap.DataPointer;

            for (int mIdx = 0; mIdx < meshes.Count; mIdx++)
            {
                var m = meshes[mIdx];
                if (m.VertexCount == 0 || m.IndexCount == 0) continue;

                fixed (InkVertex* srcV = m.Vertices)
                {
                    Buffer.MemoryCopy(srcV, dstV + vCursor, (long)(_batchVbCap - vCursor) * sizeof(InkVertex), (long)m.VertexCount * sizeof(InkVertex));
                }

                uint baseV = (uint)vCursor;
                var srcI = m.Indices;
                int ic = m.IndexCount;
                for (int k = 0; k < ic; k++)
                {
                    dstI[iCursor + k] = srcI[k] + baseV;
                }

                vCursor += m.VertexCount;
                iCursor += ic;
            }
        }
        finally
        {
            ctx.Unmap(_batchVb, 0);
            ctx.Unmap(_batchIb, 0);
        }

        ctx.IASetInputLayout(_host.InkLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.IASetVertexBuffer(0, _batchVb, (uint)Unsafe.SizeOf<InkVertex>());
        ctx.IASetIndexBuffer(_batchIb, Format.R32_UInt, 0);
        ctx.VSSetShader(_host.InkVs);
        ctx.VSSetConstantBuffer(0, _host.FrameConstantBuffer);
        ctx.PSSetShader(_host.InkPs);
        ctx.OMSetBlendState(_host.PremultipliedBlendState);

        // Fast path: if NO highlighters or no DSV, draw ENTIRE batch in ONE SINGLE GPU DrawIndexed call!
        bool anyHighlighter = false;
        if (mainDsv != null)
        {
            for (int i = 0; i < meshes.Count; i++)
            {
                if (meshes[i].IsHighlighter) { anyHighlighter = true; break; }
            }
        }

        if (!anyHighlighter)
        {
            ctx.OMSetDepthStencilState(_host.DepthDisabledState);
            ctx.DrawIndexed((uint)iCursor, 0, 0);
            return;
        }

        // Mixed opaque + stencil-masked highlighter runs: coalesce consecutive opaque strokes into 1 draw call,
        // and draw each highlighter stroke with a unique stencil ref (1..255) so self-overlapping joints NEVER double-darken!
        uint stencilRef = 1;
        int idxOffset = 0;
        int opaqueRunStart = 0;
        int opaqueRunCount = 0;

        for (int i = 0; i < meshes.Count; i++)
        {
            var m = meshes[i];
            if (m.VertexCount == 0 || m.IndexCount == 0) continue;

            if (!m.IsHighlighter)
            {
                if (opaqueRunCount == 0) opaqueRunStart = idxOffset;
                opaqueRunCount += m.IndexCount;
            }
            else
            {
                if (opaqueRunCount > 0)
                {
                    ctx.OMSetDepthStencilState(_host.DepthDisabledState);
                    ctx.DrawIndexed((uint)opaqueRunCount, (uint)opaqueRunStart, 0);
                    opaqueRunCount = 0;
                }

                if (stencilRef == 1 || stencilRef > 250)
                {
                    ctx.ClearDepthStencilView(mainDsv!, DepthStencilClearFlags.Stencil, 1f, 0);
                    stencilRef = 1;
                }
                ctx.OMSetDepthStencilState(_host.HighlighterStencilState, stencilRef++);
                ctx.DrawIndexed((uint)m.IndexCount, (uint)idxOffset, 0);
            }

            idxOffset += m.IndexCount;
        }

        if (opaqueRunCount > 0)
        {
            ctx.OMSetDepthStencilState(_host.DepthDisabledState);
            ctx.DrawIndexed((uint)opaqueRunCount, (uint)opaqueRunStart, 0);
        }
        ctx.OMSetDepthStencilState(_host.DepthDisabledState);
    }

    private void EnforceTileVramBudget()
    {
        long bytesPerTile = TilePixelSize * TilePixelSize * 4L;
        long maxTiles = Math.Max(8, _tileBudgetBytes / bytesPerTile);
        if (_bakedTileCount <= maxTiles) return;

        _evictScratch.Clear();
        foreach (var t in _tiles.Values)
        {
            if (t.IsBaked) _evictScratch.Add(t);
        }
        _evictScratch.Sort((a, b) => a.LastUsedFrame.CompareTo(b.LastUsedFrame));

        int toEvict = (int)(_bakedTileCount - (maxTiles * 8 / 10));
        for (int i = 0; i < _evictScratch.Count && i < toEvict; i++)
        {
            _evictScratch[i].ReleaseGpu();
            _bakedTileCount = Math.Max(0, _bakedTileCount - 1);
        }
    }

    private GpuTileEntry GetOrCreateTile(long key, int tx, int ty)
    {
        if (!_tiles.TryGetValue(key, out var tile))
        {
            tile = new GpuTileEntry(key, tx, ty);
            _tiles[key] = tile;
        }
        return tile;
    }

    private static long MakeTileKey(int tx, int ty) => ((long)tx << 32) | (uint)ty;

    private void EnsureBatchCapacity(int neededVerts, int neededIndices)
    {
        if (neededVerts > _batchVbCap)
        {
            _batchVb.Dispose();
            _batchVbCap = Math.Max(neededVerts, _batchVbCap * 2);
            _batchVb = CreateDynamicBuffer(_host.Device, _batchVbCap * Unsafe.SizeOf<InkVertex>(), BindFlags.VertexBuffer);
        }
        if (neededIndices > _batchIbCap)
        {
            _batchIb.Dispose();
            _batchIbCap = Math.Max(neededIndices, _batchIbCap * 2);
            _batchIb = CreateDynamicBuffer(_host.Device, _batchIbCap * sizeof(uint), BindFlags.IndexBuffer);
        }
    }

    private unsafe void UploadQuadVertices(ReadOnlySpan<QuadVertex> quad)
    {
        var map = _host.Context.Map(_quadVb, 0, MapMode.WriteDiscard);
        try
        {
            fixed (QuadVertex* src = quad)
            {
                Buffer.MemoryCopy(src, map.DataPointer.ToPointer(), QuadVertCap * sizeof(QuadVertex), quad.Length * sizeof(QuadVertex));
            }
        }
        finally
        {
            _host.Context.Unmap(_quadVb, 0);
        }
    }

    private GpuImageEntry? GetOrUploadImageTexture(BitmapSource bmp)
    {
        if (_imageTextures.TryGetValue(bmp, out var existing)) return existing;
        try
        {
            BitmapSource src = bmp;
            if (src.Format != PixelFormats.Bgra32 && src.Format != PixelFormats.Pbgra32)
            {
                var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                conv.Freeze();
                src = conv;
            }
            int w = Math.Max(1, src.PixelWidth);
            int h = Math.Max(1, src.PixelHeight);
            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            src.CopyPixels(pixels, stride, 0);

            unsafe
            {
                fixed (byte* p = pixels)
                {
                    var desc = new Texture2DDescription(Format.B8G8R8A8_UNorm, (uint)w, (uint)h, mipLevels: 1, arraySize: 1, bindFlags: BindFlags.ShaderResource);
                    var initData = new SubresourceData(p, (uint)stride);
                    var tex = _host.Device.CreateTexture2D(desc, initData);
                    var srv = _host.Device.CreateShaderResourceView(tex);
                    var entry = new GpuImageEntry { Texture = tex, Srv = srv, LastUsedFrame = _frameCounter };
                    _imageTextures[bmp] = entry;
                    return entry;
                }
            }
        }
        catch
        {
            return null;
        }
    }

    private static ID3D11Buffer CreateDynamicBuffer(ID3D11Device device, int byteSize, BindFlags bind)
        => device.CreateBuffer(new BufferDescription((uint)Math.Max(64, byteSize), bind, ResourceUsage.Dynamic, CpuAccessFlags.Write));

    private static unsafe ID3D11Buffer CreateQuadIndexBuffer(ID3D11Device device, int quadCount)
    {
        uint[] idx = new uint[quadCount * 6];
        for (int q = 0; q < quadCount; q++)
        {
            uint bv = (uint)(q * 4);
            int bi = q * 6;
            idx[bi] = bv; idx[bi + 1] = bv + 1; idx[bi + 2] = bv + 2;
            idx[bi + 3] = bv; idx[bi + 4] = bv + 2; idx[bi + 5] = bv + 3;
        }
        fixed (uint* p = idx)
        {
            return device.CreateBuffer(
                new BufferDescription((uint)(idx.Length * sizeof(uint)), BindFlags.IndexBuffer, ResourceUsage.Immutable),
                new SubresourceData(p));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearAllCommitted();
        foreach (var img in _imageTextures.Values) img.Dispose();
        _imageTextures.Clear();
        _quadIb.Dispose();
        _quadVb.Dispose();
        _batchIb.Dispose();
        _batchVb.Dispose();
    }
}

internal readonly struct D3D11ImageDrawItem
{
    public BitmapSource Bitmap { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Width { get; init; }
    public double Height { get; init; }
    public double RotationDegrees { get; init; }
    public bool IsAboveStrokes { get; init; }
}
