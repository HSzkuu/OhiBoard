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

    public Rect Bounds { get; private set; } = Rect.Empty;
    public StreamGeometry? CachedGeometry { get; set; }

    public void RecomputeBounds()
    {
        if (Points.Count == 0)
        {
            Bounds = Rect.Empty;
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
}

public sealed class AddStrokeAction : IBoardUndoAction
{
    private readonly StrokeItem _stroke;
    public AddStrokeAction(StrokeItem stroke) => _stroke = stroke;
    public void Undo(BoardPage page) => page.Strokes.Remove(_stroke);
    public void Redo(BoardPage page) => page.Strokes.Add(_stroke);
}

public sealed class RemoveStrokesAction : IBoardUndoAction
{
    private readonly List<StrokeItem> _removed;
    public RemoveStrokesAction(List<StrokeItem> removed) => _removed = removed;
    public void Undo(BoardPage page)
    {
        foreach (var s in _removed)
        {
            if (!page.Strokes.Contains(s)) page.Strokes.Add(s);
        }
    }
    public void Redo(BoardPage page)
    {
        foreach (var s in _removed) page.Strokes.Remove(s);
    }
}

public sealed class ReplaceStrokesAction : IBoardUndoAction
{
    private readonly List<StrokeItem> _removed;
    private readonly List<StrokeItem> _added;

    public ReplaceStrokesAction(List<StrokeItem> removed, List<StrokeItem> added)
    {
        _removed = removed;
        _added = added;
    }

    public void Undo(BoardPage page)
    {
        foreach (var a in _added) page.Strokes.Remove(a);
        foreach (var r in _removed)
        {
            if (!page.Strokes.Contains(r)) page.Strokes.Add(r);
        }
    }

    public void Redo(BoardPage page)
    {
        foreach (var r in _removed) page.Strokes.Remove(r);
        foreach (var a in _added)
        {
            if (!page.Strokes.Contains(a)) page.Strokes.Add(a);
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
    public Color BackgroundColor { get; set; } = (Color)ColorConverter.ConvertFromString("#1B4332");
    public BackgroundPattern Pattern { get; set; } = BackgroundPattern.None;

    // Infinite canvas camera transform: screen = world * Zoom + (OffsetX, OffsetY)
    public double OffsetX { get; set; } = 0;
    public double OffsetY { get; set; } = 0;
    public double Zoom { get; set; } = 1.0;

    public List<StrokeItem> Strokes { get; } = new();
    public List<BoardImageItem> Images { get; } = new();

    public Stack<IBoardUndoAction> UndoStack { get; } = new();
    public Stack<IBoardUndoAction> RedoStack { get; } = new();

    public void PushUndo(IBoardUndoAction action)
    {
        UndoStack.Push(action);
        RedoStack.Clear();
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
