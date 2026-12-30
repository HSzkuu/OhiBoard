using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OhiBoard.Models;

public enum BoardTool
{
    Pen,
    Highlighter,
    Eraser,
    PanSelect,
    Laser,
    Line,
    Arrow,
    Rectangle,
    Ellipse
}

public enum BrushStyle
{
    Calligraphy, // 钢笔 / 圆珠笔（真实速度压感笔锋）
    BrushPen,    // 毛笔（大幅粗细变化与收笔笔锋）
    Monoline,    // 单线笔（均匀流畅矢量线）
    Chalk,       // 粉笔（黑板干湿颗粒质感）
    Pencil,      // 铅笔（6B 石墨素描质感）
    Dashed       // 虚线笔（数学/几何辅助线）
}

public enum BackgroundPattern
{
    None,
    Grid,
    Dots,
    MiGrid,      // 米字格
    FourLine,    // 英语四线三格
    Coordinate   // 坐标系
}

public struct StrokePoint
{
    public double X;
    public double Y;
    public float Pressure; // 0.3..1.5 width multiplier (from stylus pressure or drawing velocity)

    public StrokePoint(double x, double y, float pressure = 1.0f)
    {
        X = x;
        Y = y;
        Pressure = pressure;
    }
}

public sealed class StrokeItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public Color Color { get; set; } = Colors.White;
    public double BaseThickness { get; set; } = 4.0;
    public bool IsHighlighter { get; set; }
    public BoardTool ShapeKind { get; set; } = BoardTool.Pen; // Pen/Highlighter for freehand, or Line/Arrow/Rectangle/Ellipse
    public BrushStyle Brush { get; set; } = BrushStyle.Monoline;
    public int TextureSeed { get; set; } = Random.Shared.Next(1, 100000);
    public List<StrokePoint> Points { get; } = new();

    public const int SnapshotChunkSize = 1024;
    internal StrokePoint[]? FrozenSnapshotPoints;
    internal int FrozenSnapshotCount;
    private List<StrokePoint[]>? _frozenPointChunks;
    private int _frozenChunkPointCursor;
    private double _incMinX = double.MaxValue, _incMinY = double.MaxValue;
    private double _incMaxX = double.MinValue, _incMaxY = double.MinValue;
    private int _boundsPointCount;
    internal int SpatialQueryStamp;
    public long RenderOrder;

    /// <summary>
    /// Appends a point while incrementally maintaining Bounds in O(1) and sealing completed 1024-pt
    /// immutable snapshot chunks (<=24 KB each, ZERO LOH allocations even for 100,000-pt strokes!).
    /// </summary>
    public void AddPoint(StrokePoint pt)
    {
        int prevCount = Points.Count;
        Points.Add(pt);

        if (prevCount == 0 || _boundsPointCount != prevCount)
        {
            if (prevCount == 0)
            {
                _incMinX = _incMaxX = pt.X;
                _incMinY = _incMaxY = pt.Y;
                _boundsPointCount = 1;
                double pad = BaseThickness * 2.0 + 4.0;
                Bounds = new Rect(_incMinX - pad, _incMinY - pad, pad * 2, pad * 2);
            }
            else
            {
                // Fallback if Points was mutated externally without AddPoint
                _boundsPointCount = 0;
            }
        }
        else
        {
            if (pt.X < _incMinX) _incMinX = pt.X;
            if (pt.X > _incMaxX) _incMaxX = pt.X;
            if (pt.Y < _incMinY) _incMinY = pt.Y;
            if (pt.Y > _incMaxY) _incMaxY = pt.Y;
            _boundsPointCount = prevCount + 1;
            double pad = BaseThickness * 2.0 + 4.0;
            Bounds = new Rect(_incMinX - pad, _incMinY - pad, (_incMaxX - _incMinX) + pad * 2, (_incMaxY - _incMinY) + pad * 2);
        }

        // Seal completed 1024-pt chunks incrementally during writing so pen-up is strictly O(1)!
        if (Points.Count - _frozenChunkPointCursor >= SnapshotChunkSize)
        {
            SealAvailableFullChunks();
        }
    }

    private void SealAvailableFullChunks()
    {
        _frozenPointChunks ??= new List<StrokePoint[]>(4);
        while (Points.Count - _frozenChunkPointCursor >= SnapshotChunkSize)
        {
            var chunk = new StrokePoint[SnapshotChunkSize];
            Points.CopyTo(_frozenChunkPointCursor, chunk, 0, SnapshotChunkSize);
            _frozenPointChunks.Add(chunk);
            _frozenChunkPointCursor += SnapshotChunkSize;
        }
    }

    /// <summary>
    /// Invalidates any sealed chunk at or after modifiedFromIndex (e.g. after calligraphic exit taper).
    /// </summary>
    public void InvalidateTailSnapshotChunk(int modifiedFromIndex)
    {
        if (modifiedFromIndex < 0) modifiedFromIndex = 0;
        if (_frozenPointChunks != null && modifiedFromIndex < _frozenChunkPointCursor)
        {
            int keepChunks = modifiedFromIndex / SnapshotChunkSize;
            if (keepChunks < _frozenPointChunks.Count)
            {
                _frozenPointChunks.RemoveRange(keepChunks, _frozenPointChunks.Count - keepChunks);
                _frozenChunkPointCursor = keepChunks * SnapshotChunkSize;
            }
        }
        FrozenSnapshotPoints = null;
        FrozenSnapshotCount = 0;
    }

    /// <summary>
    /// O(1) segmented immutable snapshot chunks (<=24 KB each, zero LOH).
    /// On pen-up of a 40,000-pt stroke, copies ONLY the remaining <1024 tail points!
    /// </summary>
    public IReadOnlyList<StrokePoint[]> GetOrCreateSnapshotChunks()
    {
        int n = Points.Count;
        if (n == 0) return Array.Empty<StrokePoint[]>();
        if (_frozenPointChunks != null && _frozenChunkPointCursor == n)
        {
            return _frozenPointChunks;
        }

        // If points shrunk externally, rebuild cleanly
        if (_frozenPointChunks != null && _frozenChunkPointCursor > n)
        {
            _frozenPointChunks.Clear();
            _frozenChunkPointCursor = 0;
        }

        _frozenPointChunks ??= new List<StrokePoint[]>(Math.Max(1, (n + SnapshotChunkSize - 1) / SnapshotChunkSize));
        // If previous last chunk was a partial tail (e.g. stroke was extended after earlier seal), re-seal that partial tail
        if (_frozenPointChunks.Count > 0 && _frozenPointChunks[^1].Length < SnapshotChunkSize)
        {
            _frozenChunkPointCursor -= _frozenPointChunks[^1].Length;
            _frozenPointChunks.RemoveAt(_frozenPointChunks.Count - 1);
        }

        SealAvailableFullChunks();
        int rem = n - _frozenChunkPointCursor;
        if (rem > 0)
        {
            var tail = new StrokePoint[rem];
            Points.CopyTo(_frozenChunkPointCursor, tail, 0, rem);
            _frozenPointChunks.Add(tail);
            _frozenChunkPointCursor = n;
        }
        return _frozenPointChunks;
    }

    public StrokePoint[] GetOrCreateSnapshotPoints()
    {
        int n = Points.Count;
        if (FrozenSnapshotPoints != null && FrozenSnapshotCount == n)
        {
            return FrozenSnapshotPoints;
        }
        var arr = new StrokePoint[n];
        Points.CopyTo(arr);
        FrozenSnapshotPoints = arr;
        FrozenSnapshotCount = n;
        return arr;
    }

    public Rect Bounds { get; private set; } = Rect.Empty;
    public StreamGeometry? CachedGeometry { get; set; }

    /// <summary>
    /// O(1) fast path when Bounds was already maintained incrementally via AddPoint().
    /// </summary>
    public void EnsureBoundsReady()
    {
        if (Points.Count > 0 && _boundsPointCount == Points.Count && !Bounds.IsEmpty)
            return;
        RecomputeBounds();
    }

    public void RecomputeBounds()
    {
        if (Points.Count == 0)
        {
            Bounds = Rect.Empty;
            _boundsPointCount = 0;
            _incMinX = _incMinY = double.MaxValue;
            _incMaxX = _incMaxY = double.MinValue;
            return;
        }
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < Points.Count; i++)
        {
            var p = Points[i];
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        _incMinX = minX;
        _incMinY = minY;
        _incMaxX = maxX;
        _incMaxY = maxY;
        _boundsPointCount = Points.Count;
        double pad = BaseThickness * 2.0 + 4.0;
        Bounds = new Rect(minX - pad, minY - pad, (maxX - minX) + pad * 2, (maxY - minY) + pad * 2);
    }

    public bool HitTest(Point worldPt, double eraserRadius)
    {
        if (Bounds.IsEmpty) RecomputeBounds();
        Rect expanded = Bounds;
        expanded.Inflate(eraserRadius, eraserRadius);
        if (!expanded.Contains(worldPt)) return false;

        double rSq = (eraserRadius + BaseThickness * 0.6) * (eraserRadius + BaseThickness * 0.6);

        if (ShapeKind == BoardTool.Rectangle && Points.Count >= 2)
        {
            var a = Points[0];
            var b = Points[^1];
            Rect r = new Rect(new Point(a.X, a.Y), new Point(b.X, b.Y));
            return DistToSegmentSq(worldPt, r.TopLeft, r.TopRight) <= rSq ||
                   DistToSegmentSq(worldPt, r.TopRight, r.BottomRight) <= rSq ||
                   DistToSegmentSq(worldPt, r.BottomRight, r.BottomLeft) <= rSq ||
                   DistToSegmentSq(worldPt, r.BottomLeft, r.TopLeft) <= rSq;
        }

        if (ShapeKind == BoardTool.Ellipse && Points.Count >= 2)
        {
            var a = Points[0];
            var b = Points[^1];
            double cx = (a.X + b.X) * 0.5;
            double cy = (a.Y + b.Y) * 0.5;
            double rx = Math.Max(1.0, Math.Abs(b.X - a.X) * 0.5);
            double ry = Math.Max(1.0, Math.Abs(b.Y - a.Y) * 0.5);
            double nx = (worldPt.X - cx) / rx;
            double ny = (worldPt.Y - cy) / ry;
            double d = Math.Sqrt(nx * nx + ny * ny);
            double tol = (eraserRadius + BaseThickness) / Math.Min(rx, ry);
            return Math.Abs(d - 1.0) <= Math.Max(tol, 0.12);
        }

        if (Points.Count == 1)
        {
            double dx = worldPt.X - Points[0].X;
            double dy = worldPt.Y - Points[0].Y;
            return dx * dx + dy * dy <= rSq;
        }

        for (int i = 0; i < Points.Count - 1; i++)
        {
            if (DistToSegmentSq(worldPt, new Point(Points[i].X, Points[i].Y), new Point(Points[i + 1].X, Points[i + 1].Y)) <= rSq)
            {
                return true;
            }
        }
        return false;
    }

    public bool HitTestSegment(Point segA, Point segB, double radius)
    {
        if (Points.Count == 0) return false;
        double effR = radius + BaseThickness * 0.5;
        double minX = Math.Min(segA.X, segB.X) - effR;
        double maxX = Math.Max(segA.X, segB.X) + effR;
        double minY = Math.Min(segA.Y, segB.Y) - effR;
        double maxY = Math.Max(segA.Y, segB.Y) + effR;
        if (Bounds.IsEmpty) RecomputeBounds();
        if (Bounds.Right < minX || Bounds.Left > maxX || Bounds.Bottom < minY || Bounds.Top > maxY) return false;

        double rSq = effR * effR;
        if (ShapeKind == BoardTool.Rectangle && Points.Count >= 2)
        {
            Rect r = new Rect(new Point(Points[0].X, Points[0].Y), new Point(Points[^1].X, Points[^1].Y));
            Point tl = r.TopLeft, tr = r.TopRight, br = r.BottomRight, bl = r.BottomLeft;
            return SegmentToSegmentDistSq(segA, segB, tl, tr) <= rSq
                || SegmentToSegmentDistSq(segA, segB, tr, br) <= rSq
                || SegmentToSegmentDistSq(segA, segB, br, bl) <= rSq
                || SegmentToSegmentDistSq(segA, segB, bl, tl) <= rSq;
        }
        if (ShapeKind == BoardTool.Ellipse && Points.Count >= 2)
        {
            var a = Points[0];
            var b = Points[^1];
            double cx = (a.X + b.X) * 0.5;
            double cy = (a.Y + b.Y) * 0.5;
            double rx = Math.Abs(b.X - a.X) * 0.5;
            double ry = Math.Abs(b.Y - a.Y) * 0.5;
            const int segs = 36;
            Point prev = new Point(cx + rx, cy);
            for (int i = 1; i <= segs; i++)
            {
                double ang = 2.0 * Math.PI * i / segs;
                Point cur = new Point(cx + rx * Math.Cos(ang), cy + ry * Math.Sin(ang));
                if (SegmentToSegmentDistSq(segA, segB, prev, cur) <= rSq) return true;
                prev = cur;
            }
            return false;
        }
        if (Points.Count == 1)
        {
            return DistToSegmentSq(new Point(Points[0].X, Points[0].Y), segA, segB) <= rSq;
        }

        for (int i = 0; i < Points.Count - 1; i++)
        {
            Point p0 = new Point(Points[i].X, Points[i].Y);
            Point p1 = new Point(Points[i + 1].X, Points[i + 1].Y);
            // Fast per-segment AABB reject before exact segment-segment distance
            if (Math.Max(p0.X, p1.X) < minX || Math.Min(p0.X, p1.X) > maxX ||
                Math.Max(p0.Y, p1.Y) < minY || Math.Min(p0.Y, p1.Y) > maxY)
            {
                continue;
            }
            if (SegmentToSegmentDistSq(segA, segB, p0, p1) <= rSq) return true;
        }
        return false;
    }

    public static double PointToSegmentDistSq(Point p, Point a, Point b) => DistToSegmentSq(p, a, b);

    public static double SegmentToSegmentDistSq(Point p1, Point q1, Point p2, Point q2)
    {
        double d1x = q1.X - p1.X, d1y = q1.Y - p1.Y;
        double d2x = q2.X - p2.X, d2y = q2.Y - p2.Y;
        double rx = p1.X - p2.X, ry = p1.Y - p2.Y;
        double a = d1x * d1x + d1y * d1y;
        double e = d2x * d2x + d2y * d2y;
        double f = d2x * rx + d2y * ry;

        double s, t;
        if (a <= 1e-9 && e <= 1e-9)
        {
            return rx * rx + ry * ry;
        }
        if (a <= 1e-9)
        {
            s = 0.0;
            t = Math.Clamp(f / e, 0.0, 1.0);
        }
        else
        {
            double c = d1x * rx + d1y * ry;
            if (e <= 1e-9)
            {
                t = 0.0;
                s = Math.Clamp(-c / a, 0.0, 1.0);
            }
            else
            {
                double b = d1x * d2x + d1y * d2y;
                double denom = a * e - b * b;
                s = denom > 1e-9 ? Math.Clamp((b * f - c * e) / denom, 0.0, 1.0) : 0.0;
                t = (b * s + f) / e;
                if (t < 0.0)
                {
                    t = 0.0;
                    s = Math.Clamp(-c / a, 0.0, 1.0);
                }
                else if (t > 1.0)
                {
                    t = 1.0;
                    s = Math.Clamp((b - c) / a, 0.0, 1.0);
                }
            }
        }

        double cx = (p1.X + d1x * s) - (p2.X + d2x * t);
        double cy = (p1.Y + d1y * s) - (p2.Y + d2y * t);
        return cx * cx + cy * cy;
    }

    private static double DistToSegmentSq(Point p, Point a, Point b)
    {
        double vx = b.X - a.X;
        double vy = b.Y - a.Y;
        double wx = p.X - a.X;
        double wy = p.Y - a.Y;
        double lenSq = vx * vx + vy * vy;
        if (lenSq < 1e-6) return wx * wx + wy * wy;
        double t = Math.Clamp((wx * vx + wy * vy) / lenSq, 0.0, 1.0);
        double px = a.X + t * vx - p.X;
        double py = a.Y + t * vy - p.Y;
        return px * px + py * py;
    }
}

public sealed class BoardImageItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public BitmapSource Image { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double RotationDegrees { get; set; }

    public bool IsAboveStrokes { get; set; } = false;

    // Cached lossless PNG bytes so moving/rotating an image or repeated auto-saves never re-encode the same photo!
    internal sealed class PngCacheSlot(BitmapSource owner, byte[] bytes)
    {
        public readonly BitmapSource Owner = owner;
        public readonly byte[] Bytes = bytes;
    }

    internal volatile PngCacheSlot? CachedPng;

    internal byte[]? TryGetCachedPng(BitmapSource owner)
    {
        var slot = CachedPng;
        return slot != null && ReferenceEquals(slot.Owner, owner) ? slot.Bytes : null;
    }

    internal void SetCachedPng(BitmapSource owner, byte[] bytes)
    {
        CachedPng = new PngCacheSlot(owner, bytes);
    }

    public BoardImageItem(BitmapSource image, double x, double y, double width, double height)
    {
        Image = image;
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public Rect AxisBounds => new(X, Y, Width, Height);

    public bool HitTest(Point worldPt)
    {
        Point local = ToLocal(worldPt);
        return local.X >= 0 && local.X <= Width && local.Y >= 0 && local.Y <= Height;
    }

    public Point ToLocal(Point worldPt)
    {
        double cx = X + Width * 0.5;
        double cy = Y + Height * 0.5;
        double dx = worldPt.X - cx;
        double dy = worldPt.Y - cy;
        if (Math.Abs(RotationDegrees) > 0.01)
        {
            double rad = -RotationDegrees * Math.PI / 180.0;
            double cos = Math.Cos(rad);
            double sin = Math.Sin(rad);
            double rx = dx * cos - dy * sin;
            double ry = dx * sin + dy * cos;
            dx = rx;
            dy = ry;
        }
        return new Point(dx + Width * 0.5, dy + Height * 0.5);
    }
}

public interface IBoardUndoAction
{
    void Undo(BoardPage page);
    void Redo(BoardPage page);
    long EstimatedBytes => 256;
}

public sealed class AddStrokeAction : IBoardUndoAction
{
    private readonly StrokeItem _stroke;
    public StrokeItem Stroke => _stroke;
    public AddStrokeAction(StrokeItem stroke) => _stroke = stroke;
    public long EstimatedBytes => 128 + _stroke.Points.Count * 24L;
    public void Undo(BoardPage page) => page.Strokes.Remove(_stroke);
    public void Redo(BoardPage page) => page.Strokes.Add(_stroke);
}

public sealed class RemoveStrokesAction : IBoardUndoAction
{
    private readonly List<StrokeItem> _removed;
    public IReadOnlyList<StrokeItem> Removed => _removed;
    public RemoveStrokesAction(List<StrokeItem> removed) => _removed = removed;
    public long EstimatedBytes => EstimateStrokesBytes(_removed);
    public void Undo(BoardPage page)
    {
        if (_removed.Count == 0) return;
        var existing = new HashSet<StrokeItem>(page.Strokes);
        foreach (var s in _removed)
        {
            if (existing.Add(s)) page.Strokes.Add(s);
        }
    }
    public void Redo(BoardPage page)
    {
        if (_removed.Count == 0) return;
        var remSet = new HashSet<StrokeItem>(_removed);
        page.Strokes.RemoveAll(s => remSet.Contains(s));
    }

    internal static long EstimateStrokesBytes(List<StrokeItem> list)
    {
        long bytes = 128;
        for (int i = 0; i < list.Count; i++) bytes += 128 + list[i].Points.Count * 24L;
        return bytes;
    }
}

public sealed class ReplaceStrokesAction : IBoardUndoAction
{
    private readonly List<StrokeItem> _removed;
    private readonly List<StrokeItem> _added;
    public IReadOnlyList<StrokeItem> Removed => _removed;
    public IReadOnlyList<StrokeItem> Added => _added;

    public ReplaceStrokesAction(List<StrokeItem> removed, List<StrokeItem> added)
    {
        _removed = removed;
        _added = added;
    }

    public long EstimatedBytes => RemoveStrokesAction.EstimateStrokesBytes(_removed) + RemoveStrokesAction.EstimateStrokesBytes(_added);

    public void Undo(BoardPage page)
    {
        if (_added.Count > 0)
        {
            var addedSet = new HashSet<StrokeItem>(_added);
            page.Strokes.RemoveAll(s => addedSet.Contains(s));
        }
        if (_removed.Count > 0)
        {
            var existing = new HashSet<StrokeItem>(page.Strokes);
            foreach (var r in _removed)
            {
                if (existing.Add(r)) page.Strokes.Add(r);
            }
        }
    }

    public void Redo(BoardPage page)
    {
        if (_removed.Count > 0)
        {
            var remSet = new HashSet<StrokeItem>(_removed);
            page.Strokes.RemoveAll(s => remSet.Contains(s));
        }
        if (_added.Count > 0)
        {
            var existing = new HashSet<StrokeItem>(page.Strokes);
            foreach (var a in _added)
            {
                if (existing.Add(a)) page.Strokes.Add(a);
            }
        }
    }
}

public sealed class ClearPageAction : IBoardUndoAction
{
    private readonly List<StrokeItem> _strokes;
    private readonly List<BoardImageItem> _images;
    public ClearPageAction(List<StrokeItem> strokes, List<BoardImageItem> images)
    {
        _strokes = new List<StrokeItem>(strokes);
        _images = new List<BoardImageItem>(images);
    }
    public long EstimatedBytes => RemoveStrokesAction.EstimateStrokesBytes(_strokes) + _images.Count * 512L;
    public void Undo(BoardPage page)
    {
        page.Strokes.AddRange(_strokes);
        page.Images.AddRange(_images);
    }
    public void Redo(BoardPage page)
    {
        page.Strokes.Clear();
        page.Images.Clear();
    }
}

public sealed class AddImageAction : IBoardUndoAction
{
    private readonly BoardImageItem _img;
    public AddImageAction(BoardImageItem img) => _img = img;
    public void Undo(BoardPage page) => page.Images.Remove(_img);
    public void Redo(BoardPage page) => page.Images.Add(_img);
}

public sealed class RemoveImageAction : IBoardUndoAction
{
    private readonly BoardImageItem _img;
    public RemoveImageAction(BoardImageItem img) => _img = img;
    public void Undo(BoardPage page) => page.Images.Add(_img);
    public void Redo(BoardPage page) => page.Images.Remove(_img);
}

public sealed class BoardPage
{
    public Guid Id { get; } = Guid.NewGuid();
    public long Revision { get; private set; }
    public long StructuralMutationRevision { get; private set; }
    internal long CachedSnapshotRevision = -1;
    internal long CachedSnapshotMutationRevision = -1;
    internal object? CachedPageSnapshot;
    public Color BackgroundColor { get; set; } = (Color)ColorConverter.ConvertFromString("#1B4332");
    public BackgroundPattern Pattern { get; set; } = BackgroundPattern.None;

    public void Touch() => Revision++;
    public void MarkStructuralMutation()
    {
        StructuralMutationRevision++;
        Revision++;
    }

    // Infinite canvas camera transform: screen = world * Zoom + (OffsetX, OffsetY)
    public double OffsetX { get; set; } = 0;
    public double OffsetY { get; set; } = 0;
    public double Zoom { get; set; } = 1.0;

    public List<StrokeItem> Strokes { get; } = new();
    public List<BoardImageItem> Images { get; } = new();

    public const int MaxUndoActions = 120;
    public const long MaxUndoMemoryBytes = 16L * 1024 * 1024; // 16 MB per page memory-bounded undo history

    public Stack<IBoardUndoAction> UndoStack { get; } = new();
    public Stack<IBoardUndoAction> RedoStack { get; } = new();

    public long EstimateUndoMemoryBytes()
    {
        long total = 0;
        foreach (var a in UndoStack) total += a.EstimatedBytes;
        return total;
    }

    public void PushUndo(IBoardUndoAction action)
    {
        UndoStack.Push(action);
        RedoStack.Clear();

        if (UndoStack.Count > MaxUndoActions || EstimateUndoMemoryBytes() > MaxUndoMemoryBytes)
        {
            TrimUndoHistoryToBudget();
        }
    }

    private void TrimUndoHistoryToBudget()
    {
        // Stack.ToArray() yields newest-first; keep newest actions within both count & byte budgets (always keep >= 1)
        var newestFirst = UndoStack.ToArray();
        int keep = 0;
        long bytes = 0;
        for (int i = 0; i < newestFirst.Length && keep < MaxUndoActions; i++)
        {
            long b = newestFirst[i].EstimatedBytes;
            if (keep > 0 && bytes + b > MaxUndoMemoryBytes) break;
            bytes += b;
            keep++;
        }
        if (keep == newestFirst.Length) return;
        UndoStack.Clear();
        for (int i = keep - 1; i >= 0; i--)
        {
            UndoStack.Push(newestFirst[i]);
        }
    }
}

public sealed class CapturedSnapshot
{
    public Guid Id { get; } = Guid.NewGuid();
    public BitmapSource Thumbnail { get; set; }
    public BitmapSource FullImage { get; set; }
    public DateTime CapturedAt { get; set; } = DateTime.Now;
    public string Label { get; set; } = "";
    public string FilePath { get; set; } = "";
    public int PixelWidth { get; set; }
    public int PixelHeight { get; set; }

    public CapturedSnapshot(BitmapSource fullImage, BitmapSource thumbnail, string label, string filePath = "")
    {
        FullImage = fullImage;
        Thumbnail = thumbnail;
        Label = label;
        FilePath = filePath;
        PixelWidth = fullImage.PixelWidth;
        PixelHeight = fullImage.PixelHeight;
    }
}
