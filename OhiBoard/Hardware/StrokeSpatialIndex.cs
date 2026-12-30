using System.Windows;
using OhiBoard.Models;

namespace OhiBoard.Hardware;

/// <summary>
/// Phase 3.1 World-Space Spatial Hash Grid for O(1) eraser candidate lookup on 5,000–10,000+ stroke boards.
/// Features:
/// - 256px world-space grid cells
/// - Large-stroke overflow list (>64 cells) so ultra-long strokes never bloat the hash table
/// - Generation-stamp deduplication (ZERO HashSet allocations per eraser move!)
/// - Swept capsule query (prevPt -> currPt + radius) to eliminate fast-swipe skip gaps
/// </summary>
public sealed class StrokeSpatialIndex
{
    public const double CellSize = 256.0;
    private const double InvCellSize = 1.0 / CellSize;
    private const int MaxCellsPerStroke = 64;

    private readonly struct CellSpan
    {
        public readonly int MinX;
        public readonly int MaxX;
        public readonly int MinY;
        public readonly int MaxY;
        public readonly bool IsLarge;

        public CellSpan(int minX, int maxX, int minY, int maxY, bool isLarge)
        {
            MinX = minX;
            MaxX = maxX;
            MinY = minY;
            MaxY = maxY;
            IsLarge = isLarge;
        }
    }

    private readonly Dictionary<long, List<StrokeItem>> _cells = new(256);
    private readonly Dictionary<StrokeItem, CellSpan> _spans = new(256);
    private readonly List<StrokeItem> _largeStrokes = new();
    private int _queryStamp;

    public int Count => _spans.Count;

    private static long PackCellKey(int gx, int gy) => ((long)gx << 32) | (uint)gy;

    private static int ToCell(double coord) => (int)Math.Floor(coord * InvCellSize);

    public void Clear()
    {
        _cells.Clear();
        _spans.Clear();
        _largeStrokes.Clear();
    }

    public void Rebuild(IReadOnlyList<StrokeItem> strokes)
    {
        Clear();
        for (int i = 0; i < strokes.Count; i++)
        {
            Insert(strokes[i]);
        }
    }

    public void Insert(StrokeItem stroke)
    {
        if (_spans.ContainsKey(stroke)) return;
        if (stroke.Bounds.IsEmpty && stroke.Points.Count > 0) stroke.RecomputeBounds();
        Rect b = stroke.Bounds;
        if (b.IsEmpty) return;

        int minX = ToCell(b.Left);
        int maxX = ToCell(b.Right);
        int minY = ToCell(b.Top);
        int maxY = ToCell(b.Bottom);

        long cellCount = (long)(maxX - minX + 1) * (maxY - minY + 1);
        if (cellCount > MaxCellsPerStroke || cellCount <= 0)
        {
            _largeStrokes.Add(stroke);
            _spans[stroke] = new CellSpan(minX, maxX, minY, maxY, isLarge: true);
            return;
        }

        for (int gx = minX; gx <= maxX; gx++)
        {
            for (int gy = minY; gy <= maxY; gy++)
            {
                long key = PackCellKey(gx, gy);
                if (!_cells.TryGetValue(key, out var list))
                {
                    list = new List<StrokeItem>(4);
                    _cells[key] = list;
                }
                list.Add(stroke);
            }
        }
        _spans[stroke] = new CellSpan(minX, maxX, minY, maxY, isLarge: false);
    }

    public void Remove(StrokeItem stroke)
    {
        if (!_spans.TryGetValue(stroke, out var span)) return;
        _spans.Remove(stroke);

        if (span.IsLarge)
        {
            _largeStrokes.Remove(stroke);
            return;
        }

        for (int gx = span.MinX; gx <= span.MaxX; gx++)
        {
            for (int gy = span.MinY; gy <= span.MaxY; gy++)
            {
                long key = PackCellKey(gx, gy);
                if (_cells.TryGetValue(key, out var list))
                {
                    list.Remove(stroke);
                    if (list.Count == 0) _cells.Remove(key);
                }
            }
        }
    }

    public void QueryPoint(Point worldPt, double radius, List<StrokeItem> results)
        => QuerySegment(worldPt, worldPt, radius, results);

    /// <summary>
    /// Queries all candidate strokes whose bounds may intersect the swept capsule (p0 -> p1, radius).
    /// Zero allocations when reusing the caller's results list!
    /// </summary>
    public void QuerySegment(Point p0, Point p1, double radius, List<StrokeItem> results)
    {
        results.Clear();
        if (_spans.Count == 0) return;

        int stamp = unchecked(++_queryStamp);
        if (stamp == 0)
        {
            // Wraparound safety: clear stamps on all tracked strokes (once every ~2 billion queries)
            foreach (var s in _spans.Keys) s.SpatialQueryStamp = 0;
            stamp = ++_queryStamp;
        }

        double pad = Math.Max(1.0, radius) + 4.0;
        double left = Math.Min(p0.X, p1.X) - pad;
        double right = Math.Max(p0.X, p1.X) + pad;
        double top = Math.Min(p0.Y, p1.Y) - pad;
        double bottom = Math.Max(p0.Y, p1.Y) + pad;
        Rect queryRect = new Rect(left, top, right - left, bottom - top);

        int minX = ToCell(left);
        int maxX = ToCell(right);
        int minY = ToCell(top);
        int maxY = ToCell(bottom);

        for (int gx = minX; gx <= maxX; gx++)
        {
            for (int gy = minY; gy <= maxY; gy++)
            {
                if (!_cells.TryGetValue(PackCellKey(gx, gy), out var list)) continue;
                for (int i = 0; i < list.Count; i++)
                {
                    var s = list[i];
                    if (s.SpatialQueryStamp == stamp) continue;
                    s.SpatialQueryStamp = stamp;
                    if (!s.Bounds.IsEmpty && s.Bounds.IntersectsWith(queryRect))
                    {
                        results.Add(s);
                    }
                }
            }
        }

        for (int i = 0; i < _largeStrokes.Count; i++)
        {
            var s = _largeStrokes[i];
            if (s.SpatialQueryStamp == stamp) continue;
            s.SpatialQueryStamp = stamp;
            if (!s.Bounds.IsEmpty && s.Bounds.IntersectsWith(queryRect))
            {
                results.Add(s);
            }
        }
    }

    /// <summary>
    /// Queries all candidate strokes intersecting an arbitrary world-space rectangle (used by Direct2D GPU
    /// dirty-rect eraser redraw, pan edge-strip fill, and viewport culling). Zero allocations when reusing results!
    /// </summary>
    public void QueryRect(Rect queryRect, List<StrokeItem> results)
    {
        results.Clear();
        if (_spans.Count == 0 || queryRect.IsEmpty || queryRect.Width <= 0 || queryRect.Height <= 0) return;

        int stamp = unchecked(++_queryStamp);
        if (stamp == 0)
        {
            foreach (var s in _spans.Keys) s.SpatialQueryStamp = 0;
            stamp = ++_queryStamp;
        }

        int minX = ToCell(queryRect.Left);
        int maxX = ToCell(queryRect.Right);
        int minY = ToCell(queryRect.Top);
        int maxY = ToCell(queryRect.Bottom);

        for (int gx = minX; gx <= maxX; gx++)
        {
            for (int gy = minY; gy <= maxY; gy++)
            {
                if (_cells.TryGetValue(PackCellKey(gx, gy), out var list))
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var s = list[i];
                        if (s.SpatialQueryStamp == stamp) continue;
                        s.SpatialQueryStamp = stamp;
                        if (!s.Bounds.IsEmpty && s.Bounds.IntersectsWith(queryRect))
                        {
                            results.Add(s);
                        }
                    }
                }
            }
        }

        for (int i = 0; i < _largeStrokes.Count; i++)
        {
            var s = _largeStrokes[i];
            if (s.SpatialQueryStamp == stamp) continue;
            s.SpatialQueryStamp = stamp;
            if (!s.Bounds.IsEmpty && s.Bounds.IntersectsWith(queryRect))
            {
                results.Add(s);
            }
        }
    }
}
