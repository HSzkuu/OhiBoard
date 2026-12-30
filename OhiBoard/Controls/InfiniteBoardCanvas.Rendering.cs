using System.Buffers;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public sealed partial class InfiniteBoardCanvas
{
    #region Hardware-Accelerated DrawingVisual Rendering & Faithful 6-Brush Vector Engine

    public void RedrawAll()
    {
        UpdateWorldTransformNow();
        _dirtyBg = true;
        _dirtyImages = true;
        _dirtyCommittedSync = true;
        _dirtyOverlay = true;
        ScheduleRender();
    }

    private void RedrawBackground() { _dirtyBg = true; ScheduleRender(); }
    private void RedrawOverlay() { _dirtyOverlay = true; ScheduleRender(); }

    private void DrawOverlayVisualNow()
    {
        using DrawingContext dc = _overlayVisual.RenderOpen();

        if (_selectedImage != null && CurrentTool == BoardTool.PanSelect)
        {
            Rect r = GetImageScreenRect(_selectedImage);
            Rect outer = GetImageOuterScreenRect(_selectedImage);

            // Rotated dashed selection border hugs the image cleanly at any 0°..360° angle!
            if (Math.Abs(_selectedImage.RotationDegrees % 360.0) > 0.05)
            {
                dc.PushTransform(new RotateTransform(_selectedImage.RotationDegrees, r.Left + r.Width * 0.5, r.Top + r.Height * 0.5));
                dc.DrawRectangle(null, OverlayBorderPen, r);
                dc.Pop();
            }
            else
            {
                dc.DrawRectangle(null, OverlayBorderPen, r);
            }

            // Bottom-Right proportional resize handle
            dc.DrawEllipse(OverlayBlueBrush, OverlayWhitePen, outer.BottomRight, 14, 14);

            // Top-Right delete handle
            Point delPt = new Point(outer.Right, outer.Top);
            dc.DrawEllipse(OverlayRedBrush, OverlayWhitePen, delPt, 14, 14);
            dc.DrawLine(OverlayWhitePen, new Point(delPt.X - 5, delPt.Y - 5), new Point(delPt.X + 5, delPt.Y + 5));
            dc.DrawLine(OverlayWhitePen, new Point(delPt.X + 5, delPt.Y - 5), new Point(delPt.X - 5, delPt.Y + 5));

            // Top-Left Layer Toggle Pill (click to switch image Above / Below ink!)
            Rect layerPill = GetImageLayerPillRect(outer);
            dc.DrawRoundedRectangle(
                _selectedImage.IsAboveStrokes ? OverlayLayerTopBrush : OverlayLayerBottomBrush,
                OverlayWhitePen, layerPill, 11, 11);
            string layerTextStr = _selectedImage.IsAboveStrokes ? "↑ 笔迹上方" : "↓ 笔迹下方";
            var layerFt = new FormattedText(layerTextStr, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, YaHeiTypeface, 11.5, Brushes.White, 1.0);
            dc.DrawText(layerFt, new Point(layerPill.Left + (layerPill.Width - layerFt.Width) * 0.5, layerPill.Top + (layerPill.Height - layerFt.Height) * 0.5));

            // Top-Center Free 360° Rotation Handle (drag = free 360°, tap = +90°)
            Point rotPt = new Point(outer.Left + outer.Width * 0.5, outer.Top - 28);
            dc.DrawLine(OverlayBlueLinePen, new Point(rotPt.X, outer.Top), rotPt);
            dc.DrawEllipse(OverlayBlueBrush, OverlayWhitePen, rotPt, 14, 14);
            var rotText = new FormattedText("↻", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, SegoeTypeface, 15, Brushes.White, 1.0);
            dc.DrawText(rotText, new Point(rotPt.X - rotText.Width * 0.5, rotPt.Y - rotText.Height * 0.5));

            // Live angle badge while rotating (or whenever angle != 0°)
            if (_imageDragMode == ImageDragMode.RotateTop || Math.Abs(_selectedImage.RotationDegrees % 360.0) > 0.1)
            {
                double deg = ((_selectedImage.RotationDegrees % 360.0) + 360.0) % 360.0;
                var degFt = new FormattedText($"{deg:0.#}°", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, SegoeTypeface, 11.5, Brushes.White, 1.0);
                Rect badgeRect = new Rect(rotPt.X + 20, rotPt.Y - 11, degFt.Width + 12, 22);
                dc.DrawRoundedRectangle(OverlayAnglePillBrush, null, badgeRect, 7, 7);
                dc.DrawText(degFt, new Point(badgeRect.Left + 6, badgeRect.Top + (badgeRect.Height - degFt.Height) * 0.5));
            }
        }

        if (_eraserIndicatorScreen.HasValue)
        {
            Point pt = _eraserIndicatorScreen.Value;
            Brush? fill = _renderBackend.OwnsFullCanvasPresentation
                ? null
                : (_eraserIndicatorIsPalm ? OverlayPalmFill : OverlayEraserFill);
            dc.DrawEllipse(fill,
                           _eraserIndicatorIsPalm ? OverlayPalmRingPen : OverlayEraserRingPen,
                           pt, _eraserIndicatorRadiusPx, _eraserIndicatorRadiusPx);

            if (_eraserIndicatorIsPalm)
            {
                var label = new FormattedText("手掌擦", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, YaHeiTypeface, 12, OverlayLabelBrush, 1.0);
                dc.DrawText(label, new Point(pt.X - label.Width * 0.5, pt.Y - label.Height * 0.5));
            }
        }

        if (_laserTrail.Count > 0)
        {
            long now = Stopwatch.GetTimestamp();
            for (int i = 1; i < _laserTrail.Count; i++)
            {
                double age = (now - _laserTrail[i].Ticks) * InvTimestampFreqMs;
                double life = 1.0 - age / 850.0;
                if (life <= 0) continue;
                byte alpha = (byte)Math.Clamp((int)(life * 220), 0, 220);
                var glowPen = GetCachedPen(Color.FromArgb((byte)(alpha / 2), 239, 68, 68), 9.0 * life + 2.0, 0);
                var corePen = GetCachedPen(Color.FromArgb(alpha, 255, 235, 235), 3.2 * life + 0.8, 0);
                dc.DrawLine(glowPen, _laserTrail[i - 1].Pt, _laserTrail[i].Pt);
                dc.DrawLine(corePen, _laserTrail[i - 1].Pt, _laserTrail[i].Pt);
            }

            var head = _laserTrail[^1];
            double headAge = (now - head.Ticks) * InvTimestampFreqMs;
            if (headAge < 350.0)
            {
                dc.DrawEllipse(LaserHaloBrush, null, head.Pt, 14, 14);
                dc.DrawEllipse(LaserCoreBrush, null, head.Pt, 6.5, 6.5);
                dc.DrawEllipse(Brushes.White, null, head.Pt, 2.8, 2.8);
            }
        }
    }

    private void PushLaserPoint(Point screenPt)
    {
        long now = Stopwatch.GetTimestamp();
        if (_laserTrail.Count == 0 || (screenPt - _laserTrail[^1].Pt).Length >= 2.0)
        {
            _laserTrail.Add((screenPt, now));
            if (_laserTrail.Count > 48) _laserTrail.RemoveAt(0);
        }

        if (_laserFadeTimer == null)
        {
            _laserFadeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _laserFadeTimer.Tick += (_, _) =>
            {
                long t = Stopwatch.GetTimestamp();
                _laserTrail.RemoveAll(p => (t - p.Ticks) * InvTimestampFreqMs > 850.0);
                RedrawOverlay();
                if (_laserTrail.Count == 0) _laserFadeTimer.Stop();
            };
        }
        if (!_laserFadeTimer.IsEnabled) _laserFadeTimer.Start();
        RedrawOverlay();
    }

    private static void DrawBackgroundForPage(DrawingContext dc, BoardPage page, double width, double height, double offsetX, double offsetY, double zoom)
    {
        if (width <= 0 || height <= 0) return;

        dc.DrawRectangle(GetCachedBrush(page.BackgroundColor), null, new Rect(0, 0, width, height));

        if (page.Pattern == BackgroundPattern.None) return;

        double lum = 0.299 * page.BackgroundColor.R + 0.587 * page.BackgroundColor.G + 0.114 * page.BackgroundColor.B;
        Color lineColor = lum < 128 ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(42, 30, 41, 59);
        Color strongColor = lum < 128 ? Color.FromArgb(95, 255, 255, 255) : Color.FromArgb(90, 30, 41, 59);
        Color accentColor = lum < 128 ? Color.FromArgb(90, 248, 113, 113) : Color.FromArgb(90, 220, 38, 38);

        var linePen = GetCachedPen(lineColor, 1.0, 0);
        var strongPen = GetCachedPen(strongColor, 1.5, 0);
        var dashedPen = GetCachedPen(lineColor, 1.0, 2);
        var accentPen = GetCachedPen(accentColor, 1.2, 0);

        switch (page.Pattern)
        {
            case BackgroundPattern.Grid:
            case BackgroundPattern.Coordinate:
            {
                double cell = ChooseAdaptiveStep(50.0, zoom) * zoom;
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawLine(linePen, new Point(0, 0), new Point(cell, 0));
                    tdc.DrawLine(linePen, new Point(0, 0), new Point(0, cell));
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, offsetX, offsetY, cell, cell);

                if (page.Pattern == BackgroundPattern.Coordinate)
                {
                    if (offsetX >= 0 && offsetX <= width)
                        dc.DrawLine(strongPen, new Point(offsetX, 0), new Point(offsetX, height));
                    if (offsetY >= 0 && offsetY <= height)
                        dc.DrawLine(strongPen, new Point(0, offsetY), new Point(width, offsetY));
                }
                break;
            }
            case BackgroundPattern.Dots:
            {
                double cell = ChooseAdaptiveStep(40.0, zoom) * zoom;
                double r = Math.Clamp(1.6 * Math.Sqrt(zoom), 1.1, 3.0);
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, cell, cell));
                    tdc.DrawEllipse(GetCachedBrush(strongColor), null, new Point(cell * 0.5, cell * 0.5), r, r);
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, offsetX - cell * 0.5, offsetY - cell * 0.5, cell, cell);
                break;
            }
            case BackgroundPattern.MiGrid:
            {
                double worldCell = 140.0 * zoom < 45 ? 280.0 : 140.0;
                double cell = worldCell * zoom;
                double half = cell * 0.5;
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawRectangle(null, strongPen, new Rect(0, 0, cell, cell));
                    tdc.DrawLine(dashedPen, new Point(half, 0), new Point(half, cell));
                    tdc.DrawLine(dashedPen, new Point(0, half), new Point(cell, half));
                    tdc.DrawLine(dashedPen, new Point(0, 0), new Point(cell, cell));
                    tdc.DrawLine(dashedPen, new Point(cell, 0), new Point(0, cell));
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, offsetX, offsetY, cell, cell);
                break;
            }
            case BackgroundPattern.FourLine:
            {
                double gap = 28.0 * zoom;
                double blockH = gap * 5.0;
                double tileW = 128.0;
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, tileW, blockH));
                    tdc.DrawLine(linePen, new Point(0, 0), new Point(tileW, 0));
                    tdc.DrawLine(dashedPen, new Point(0, gap), new Point(tileW, gap));
                    tdc.DrawLine(accentPen, new Point(0, gap * 2), new Point(tileW, gap * 2));
                    tdc.DrawLine(linePen, new Point(0, gap * 3), new Point(tileW, gap * 3));
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, 0, offsetY, tileW, blockH);
                break;
            }
        }
    }

    private static void DrawTiledPattern(DrawingContext dc, DrawingGroup tile, double width, double height, double ox, double oy, double cellW, double cellH)
    {
        if (cellW < 2 || cellH < 2) return;
        double vx = ox % cellW;
        double vy = oy % cellH;
        var brush = new DrawingBrush(tile)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(vx, vy, cellW, cellH),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, cellW, cellH),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        brush.Freeze();
        dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
    }

    private static double ChooseAdaptiveStep(double baseStep, double zoom)
    {
        double step = baseStep;
        while (step * zoom < 22.0) step *= 2.0;
        while (step * zoom > 110.0) step *= 0.5;
        return step;
    }

    private static void DrawImagesInWorldSpace(DrawingContext dc, BoardPage page, bool aboveStrokes)
    {
        foreach (var img in page.Images)
        {
            if (img.IsAboveStrokes != aboveStrokes) continue;
            if (Math.Abs(img.RotationDegrees) > 0.01)
            {
                var rot = new RotateTransform(img.RotationDegrees, img.X + img.Width * 0.5, img.Y + img.Height * 0.5);
                dc.PushTransform(rot);
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
                dc.Pop();
            }
            else
            {
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
            }
        }
    }

    private static void DrawContentForPage(DrawingContext dc, BoardPage page, double width, double height, double offsetX, double offsetY, double zoom)
    {
        if (width <= 0 || height <= 0) return;

        Rect visibleWorld = new Rect(-offsetX / zoom, -offsetY / zoom, width / zoom, height / zoom);
        var transform = new MatrixTransform(new Matrix(zoom, 0, 0, zoom, offsetX, offsetY));
        transform.Freeze();
        dc.PushTransform(transform);

        // 1. Images below strokes
        foreach (var img in page.Images)
        {
            if (img.IsAboveStrokes) continue;
            if (Math.Abs(img.RotationDegrees) > 0.01)
            {
                var rot = new RotateTransform(img.RotationDegrees, img.X + img.Width * 0.5, img.Y + img.Height * 0.5);
                dc.PushTransform(rot);
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
                dc.Pop();
            }
            else
            {
                if (!img.AxisBounds.IntersectsWith(visibleWorld)) continue;
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
            }
        }

        // 2. Vector ink strokes
        foreach (var s in page.Strokes)
        {
            if (s.Points.Count == 0) continue;
            if (!s.Bounds.IsEmpty && !s.Bounds.IntersectsWith(visibleWorld)) continue;
            DrawSingleStroke(dc, s);
        }

        // 3. Images positioned above strokes
        foreach (var img in page.Images)
        {
            if (!img.IsAboveStrokes) continue;
            if (Math.Abs(img.RotationDegrees) > 0.01)
            {
                var rot = new RotateTransform(img.RotationDegrees, img.X + img.Width * 0.5, img.Y + img.Height * 0.5);
                dc.PushTransform(rot);
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
                dc.Pop();
            }
            else
            {
                if (!img.AxisBounds.IntersectsWith(visibleWorld)) continue;
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
            }
        }

        dc.Pop();
    }

    private static SolidColorBrush GetCachedBrush(Color c)
    {
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (!BrushCache.TryGetValue(key, out var b))
        {
            if (BrushCache.Count > 512) BrushCache.Clear();
            b = new SolidColorBrush(c);
            b.Freeze();
            BrushCache[key] = b;
        }
        return b;
    }

    private static Pen GetCachedPen(Color c, double thickness, int styleKey)
    {
        uint colorKey = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        int thickQ = Math.Max(1, (int)Math.Round(thickness * 4.0));
        var key = (colorKey, thickQ, styleKey);
        if (!PenCache.TryGetValue(key, out var pen))
        {
            if (PenCache.Count > 1024) PenCache.Clear();
            bool isHi = styleKey == 1;
            pen = new Pen(GetCachedBrush(c), thickness)
            {
                StartLineCap = isHi ? PenLineCap.Flat : PenLineCap.Round,
                EndLineCap = isHi ? PenLineCap.Flat : PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };

            switch (styleKey)
            {
                case 2: // Geometry Dashed brush
                    pen.DashStyle = new DashStyle(new[] { 4.2, 2.8 }, 0);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 10: // Chalk main body dry-grain (Flat DashCap = ~8x fewer Direct2D triangles per dash!)
                    pen.DashStyle = new DashStyle(new[] { 1.7, 0.32, 0.95, 0.25, 2.2, 0.28 }, 0);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 11: // Chalk bristle strand A
                    pen.DashStyle = new DashStyle(new[] { 0.85, 0.55, 1.4, 0.45, 0.5, 0.6 }, 0.3);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 12: // Chalk bristle strand B
                    pen.DashStyle = new DashStyle(new[] { 0.55, 0.65, 1.1, 0.5, 1.7, 0.45 }, 0.9);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 13: // Chalk fine dust highlight
                    pen.DashStyle = new DashStyle(new[] { 0.35, 0.75, 0.6, 0.55, 0.9, 0.8 }, 0.5);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 14: // Chalk soft dust halo
                    pen.DashStyle = new DashStyle(new[] { 1.4, 0.42, 0.8, 0.35 }, 0.2);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 20: // Pencil graphite tooth A (Flat DashCap = crisp graphite grain & ~8x faster GPU tessellation)
                    pen.DashStyle = new DashStyle(new[] { 2.0, 0.30, 0.9, 0.26, 1.4, 0.32 }, 0);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 21: // Pencil graphite tooth B
                    pen.DashStyle = new DashStyle(new[] { 0.8, 0.52, 1.3, 0.44, 0.55, 0.55 }, 0.6);
                    pen.DashCap = PenLineCap.Flat;
                    break;
            }

            pen.Freeze();
            PenCache[key] = pen;
        }
        return pen;
    }

    private static Color WithAlpha(Color c, double opacity)
    {
        byte a = (byte)Math.Clamp((int)Math.Round(c.A * opacity), 1, 255);
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    private static void DrawBrushDot(DrawingContext dc, StrokeItem s, StrokePoint pt)
    {
        Point p = new Point(pt.X, pt.Y);
        double r = Math.Max(0.75, s.BaseThickness * 0.5 * pt.Pressure);
        if (s.Brush == BrushStyle.Chalk)
        {
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.32)), null, p, r * 1.22, r * 1.18);
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.78)), null, p, r * 0.92, r * 0.90);
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.55)), null, new Point(p.X + r * 0.25, p.Y - r * 0.18), r * 0.45, r * 0.42);
        }
        else if (s.Brush == BrushStyle.Pencil)
        {
            double pr = r * 0.80;
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.65)), null, p, pr, pr);
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.38)), null, new Point(p.X + pr * 0.25, p.Y + pr * 0.2), pr * 0.65, pr * 0.65);
        }
        else
        {
            dc.DrawEllipse(GetCachedBrush(s.Color), null, p, r, r);
        }
    }

    /// <summary>
    /// Renders freehand point slice [startIdx..endIdx] identically for both chunked live drawing and finalized strokes!
    /// Guarantees pixel-for-pixel visual identity with ZERO jump on pen-up!
    /// </summary>
    private static void DrawFreehandRange(DrawingContext dc, StrokeItem s, int startIdx, int endIdx, bool capStart, bool capEnd)
    {
        if (endIdx < startIdx || startIdx >= s.Points.Count) return;
        endIdx = Math.Min(endIdx, s.Points.Count - 1);

        if (startIdx == endIdx)
        {
            DrawBrushDot(dc, s, s.Points[startIdx]);
            return;
        }

        if (s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            StreamGeometry ribbon = BuildVariableWidthRibbonRange(s, startIdx, endIdx, capStart, capEnd);
            dc.DrawGeometry(GetCachedBrush(s.Color), null, ribbon);
            return;
        }

        StreamGeometry geom = BuildExactSplineRange(s, startIdx, endIdx);
        DrawTexturedGeometry(dc, s, geom);
    }

    private static void DrawSingleStroke(DrawingContext dc, StrokeItem s)
    {
        if (s.Points.Count == 0) return;

        if (s.ShapeKind == BoardTool.Rectangle && s.Points.Count >= 2)
        {
            var a = s.Points[0];
            var b = s.Points[^1];
            dc.DrawRectangle(null, GetShapePen(s), new Rect(new Point(a.X, a.Y), new Point(b.X, b.Y)));
            return;
        }
        if (s.ShapeKind == BoardTool.Ellipse && s.Points.Count >= 2)
        {
            var a = s.Points[0];
            var b = s.Points[^1];
            double cx = (a.X + b.X) * 0.5;
            double cy = (a.Y + b.Y) * 0.5;
            dc.DrawEllipse(null, GetShapePen(s), new Point(cx, cy), Math.Abs(b.X - a.X) * 0.5, Math.Abs(b.Y - a.Y) * 0.5);
            return;
        }
        if (s.ShapeKind is BoardTool.Line or BoardTool.Arrow && s.Points.Count >= 2)
        {
            StreamGeometry shapeGeom = s.CachedGeometry ?? BuildStrokeGeometry(s);
            dc.DrawGeometry(null, GetShapePen(s), shapeGeom);
            return;
        }

        if (s.Points.Count == 1)
        {
            DrawBrushDot(dc, s, s.Points[0]);
            return;
        }

        if (s.IsHighlighter)
        {
            StreamGeometry hiGeom = s.CachedGeometry ?? BuildStrokeGeometry(s);
            dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 1), hiGeom);
            return;
        }

        // Phase 2.3: For ultra-long freehand strokes (>1500 pts, e.g. 100k-pt marathon), render in 256-pt chunks
        // to avoid giant monolithic StreamGeometry GPU tessellation spikes!
        if (s.Points.Count > 1500 && s.CachedGeometry == null)
        {
            int last = s.Points.Count - 1;
            const int chunkLen = 256;
            for (int start = 0; start < last; start += chunkLen)
            {
                int end = Math.Min(last, start + chunkLen);
                DrawFreehandRange(dc, s, start, end, capStart: start == 0, capEnd: end == last);
            }
            return;
        }

        if (s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            StreamGeometry ribbon = s.CachedGeometry ?? BuildVariableWidthRibbonRange(s, 0, s.Points.Count - 1, true, true);
            dc.DrawGeometry(GetCachedBrush(s.Color), null, ribbon);
            return;
        }

        StreamGeometry geom = s.CachedGeometry ?? BuildStrokeGeometry(s);
        DrawTexturedGeometry(dc, s, geom);
    }

    private static Pen GetShapePen(StrokeItem s)
    {
        return s.Brush switch
        {
            BrushStyle.Dashed => GetCachedPen(s.Color, s.BaseThickness, 2),
            BrushStyle.Chalk => GetCachedPen(WithAlpha(s.Color, 0.88), s.BaseThickness, 0),
            BrushStyle.Pencil => GetCachedPen(WithAlpha(s.Color, 0.78), s.BaseThickness * 0.82, 0),
            _ => GetCachedPen(s.Color, s.BaseThickness, 0)
        };
    }

    private static void DrawTexturedGeometry(DrawingContext dc, StrokeItem s, StreamGeometry geom)
    {
        switch (s.Brush)
        {
            case BrushStyle.Dashed:
                dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 2), geom);
                break;

            case BrushStyle.Chalk:
            {
                // Continuous zero-gap dry chalk (soft wide dust halo + crisp rich chalk core, NO dashed holes!):
                // Fixes strokes breaking into dots on save/reload AND renders even faster than dashed pens on all GPUs!
                double w = s.BaseThickness;
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.25), w * 1.18, 0), geom);
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.88), w * 0.90, 0), geom);
                break;
            }

            case BrushStyle.Pencil:
            {
                // Continuous zero-gap textured graphite pencil (soft graphite base + crisp dark lead core)
                double w = Math.Max(1.0, s.BaseThickness * 0.82);
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.28), w * 1.08, 0), geom);
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.78), w * 0.78, 0), geom);
                break;
            }

            default:
                dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 0), geom);
                break;
        }
    }

    private static StreamGeometry BuildStrokeGeometry(StrokeItem s)
    {
        if (!s.IsHighlighter && s.ShapeKind == BoardTool.Pen && s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            return BuildVariableWidthRibbonRange(s, 0, s.Points.Count - 1, true, true);
        }

        if (s.ShapeKind == BoardTool.Line && s.Points.Count >= 2)
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(s.Points[0].X, s.Points[0].Y), false, false);
                ctx.LineTo(new Point(s.Points[^1].X, s.Points[^1].Y), true, false);
            }
            geom.Freeze();
            return geom;
        }

        if (s.ShapeKind == BoardTool.Arrow && s.Points.Count >= 2)
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                Point p0 = new Point(s.Points[0].X, s.Points[0].Y);
                Point p1 = new Point(s.Points[^1].X, s.Points[^1].Y);
                ctx.BeginFigure(p0, false, false);
                ctx.LineTo(p1, true, false);

                Vector dir = p1 - p0;
                if (dir.Length > 2.0)
                {
                    dir.Normalize();
                    double headLen = Math.Max(16.0, s.BaseThickness * 4.2);
                    double angle = 28.0 * Math.PI / 180.0;
                    Vector left = RotateVector(-dir, angle) * headLen;
                    Vector right = RotateVector(-dir, -angle) * headLen;
                    ctx.BeginFigure(p1 + left, false, false);
                    ctx.LineTo(p1, true, true);
                    ctx.LineTo(p1 + right, true, true);
                }
            }
            geom.Freeze();
            return geom;
        }

        return BuildExactSplineRange(s, 0, s.Points.Count - 1);
    }

    /// <summary>
    /// Clamped Catmull-Rom cubic Bezier spline that passes 100% THROUGH EVERY SINGLE WRITTEN POINT!
    /// Never shrinks tiny characters, never rounds away sharp Chinese character corners/hooks!
    /// </summary>
    private static StreamGeometry BuildExactSplineRange(StrokeItem s, int startIdx, int endIdx)
    {
        var geom = new StreamGeometry();
        var pts = s.Points;
        int n = pts.Count;
        if (n == 0 || endIdx < startIdx) { geom.Freeze(); return geom; }
        endIdx = Math.Min(endIdx, n - 1);

        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(pts[startIdx].X, pts[startIdx].Y), false, false);

            if (endIdx - startIdx == 1)
            {
                ctx.LineTo(new Point(pts[endIdx].X, pts[endIdx].Y), true, true);
            }
            else
            {
                const double tension = 0.16;
                for (int i = startIdx; i < endIdx; i++)
                {
                    var p0 = pts[Math.Max(0, i - 1)];
                    var p1 = pts[i];
                    var p2 = pts[i + 1];
                    var p3 = pts[Math.Min(n - 1, i + 2)];

                    double segDx = p2.X - p1.X;
                    double segDy = p2.Y - p1.Y;
                    double segLen = Math.Sqrt(segDx * segDx + segDy * segDy);
                    if (segLen < ActiveSplineStraightFastPathPx)
                    {
                        ctx.LineTo(new Point(p2.X, p2.Y), true, true);
                        continue;
                    }

                    double maxHandle = segLen * 0.34;
                    double t1x = (p2.X - p0.X) * tension;
                    double t1y = (p2.Y - p0.Y) * tension;
                    double t1Len = Math.Sqrt(t1x * t1x + t1y * t1y);
                    if (t1Len > maxHandle && t1Len > 1e-4)
                    {
                        double k = maxHandle / t1Len;
                        t1x *= k;
                        t1y *= k;
                    }

                    double t2x = (p3.X - p1.X) * tension;
                    double t2y = (p3.Y - p1.Y) * tension;
                    double t2Len = Math.Sqrt(t2x * t2x + t2y * t2y);
                    if (t2Len > maxHandle && t2Len > 1e-4)
                    {
                        double k = maxHandle / t2Len;
                        t2x *= k;
                        t2y *= k;
                    }

                    ctx.BezierTo(
                        new Point(p1.X + t1x, p1.Y + t1y),
                        new Point(p2.X - t2x, p2.Y - t2y),
                        new Point(p2.X, p2.Y),
                        true, true);
                }
            }
        }
        geom.Freeze();
        return geom;
    }

    /// <summary>
    /// Exact-pass-through variable-width ribbon for Calligraphy & BrushPen.
    /// Passes strictly through the user's actual written points (NO Chaikin shrinking/distortion!)
    /// with crisp rounded outward caps and faithful corner preservation.
    /// </summary>
    private static StreamGeometry BuildVariableWidthRibbonRange(StrokeItem s, int startIdx, int endIdx, bool capStart, bool capEnd)
    {
        var geom = new StreamGeometry { FillRule = FillRule.Nonzero };
        var pts = s.Points;
        int n = pts.Count;
        if (n == 0 || endIdx < startIdx) { geom.Freeze(); return geom; }
        endIdx = Math.Min(endIdx, n - 1);

        int count = endIdx - startIdx + 1;
        if (count == 1)
        {
            var p = pts[startIdx];
            double r = Math.Max(0.65, s.BaseThickness * 0.5 * p.Pressure);
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(p.X - r, p.Y), true, true);
                ctx.ArcTo(new Point(p.X + r, p.Y), new Size(r, r), 0, true, SweepDirection.Counterclockwise, false, false);
                ctx.ArcTo(new Point(p.X - r, p.Y), new Size(r, r), 0, true, SweepDirection.Counterclockwise, false, false);
            }
            geom.Freeze();
            return geom;
        }

        // Build exact-pass-through spine: keep EVERY written point untouched, insert 1 midpoint ONLY on long segments (>9px)
        var spine = new List<StrokePoint>(count + count / 2);
        spine.Add(pts[startIdx]);
        for (int i = startIdx; i < endIdx; i++)
        {
            var p1 = pts[i];
            var p2 = pts[i + 1];
            double dx = p2.X - p1.X;
            double dy = p2.Y - p1.Y;
            if (dx * dx + dy * dy > 81.0) // > 9px: interpolate smooth Catmull-Rom midpoint without moving p1 or p2!
            {
                var p0 = pts[Math.Max(0, i - 1)];
                var p3 = pts[Math.Min(n - 1, i + 2)];
                double mx = 0.5 * (p1.X + p2.X) + 0.0625 * ((p1.X - p0.X) - (p3.X - p2.X));
                double my = 0.5 * (p1.Y + p2.Y) + 0.0625 * ((p1.Y - p0.Y) - (p3.Y - p2.Y));
                spine.Add(new StrokePoint(mx, my, (p1.Pressure + p2.Pressure) * 0.5f));
            }
            spine.Add(p2);
        }

        int m = spine.Count;
        var leftPts = ArrayPool<Point>.Shared.Rent(m);
        var rightPts = ArrayPool<Point>.Shared.Rent(m);
        try
        {
            double lastNx = 0, lastNy = 1;

            for (int i = 0; i < m; i++)
            {
                double tx, ty;
                if (i == 0)
                {
                    tx = spine[1].X - spine[0].X;
                    ty = spine[1].Y - spine[0].Y;
                }
                else if (i == m - 1)
                {
                    tx = spine[m - 1].X - spine[m - 2].X;
                    ty = spine[m - 1].Y - spine[m - 2].Y;
                }
                else
                {
                    // Average normalized incoming & outgoing directions so sharp corners stay crisp without collapsing
                    double dx1 = spine[i].X - spine[i - 1].X;
                    double dy1 = spine[i].Y - spine[i - 1].Y;
                    double l1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                    double dx2 = spine[i + 1].X - spine[i].X;
                    double dy2 = spine[i + 1].Y - spine[i].Y;
                    double l2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);

                    if (l1 > 1e-4 && l2 > 1e-4)
                    {
                        tx = dx1 / l1 + dx2 / l2;
                        ty = dy1 / l1 + dy2 / l2;
                    }
                    else
                    {
                        tx = spine[i + 1].X - spine[i - 1].X;
                        ty = spine[i + 1].Y - spine[i - 1].Y;
                    }
                }

                double len = Math.Sqrt(tx * tx + ty * ty);
                double nx, ny;
                if (len > 1e-4)
                {
                    nx = -ty / len;
                    ny = tx / len;
                    lastNx = nx;
                    lastNy = ny;
                }
                else
                {
                    nx = lastNx;
                    ny = lastNy;
                }

                double hw = Math.Max(0.45, s.BaseThickness * 0.5 * spine[i].Pressure);
                leftPts[i] = new Point(spine[i].X + nx * hw, spine[i].Y + ny * hw);
                rightPts[i] = new Point(spine[i].X - nx * hw, spine[i].Y - ny * hw);
            }

            double startR = Math.Max(0.45, s.BaseThickness * 0.5 * spine[0].Pressure);
            double endR = Math.Max(0.45, s.BaseThickness * 0.5 * spine[m - 1].Pressure);

            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(rightPts[0], true, true);
                if (capStart)
                    ctx.ArcTo(leftPts[0], new Size(startR, startR), 0, false, SweepDirection.Counterclockwise, false, false);
                else
                    ctx.LineTo(leftPts[0], false, false);

                for (int i = 1; i < m; i++)
                {
                    ctx.LineTo(leftPts[i], false, false);
                }

                if (capEnd)
                    ctx.ArcTo(rightPts[m - 1], new Size(endR, endR), 0, false, SweepDirection.Counterclockwise, false, false);
                else
                    ctx.LineTo(rightPts[m - 1], false, false);

                for (int i = m - 2; i >= 0; i--)
                {
                    ctx.LineTo(rightPts[i], false, false);
                }
            }
        }
        finally
        {
            ArrayPool<Point>.Shared.Return(leftPts);
            ArrayPool<Point>.Shared.Return(rightPts);
        }

        geom.Freeze();
        return geom;
    }

    private static Vector RotateVector(Vector v, double radians)
    {
        double c = Math.Cos(radians);
        double s = Math.Sin(radians);
        return new Vector(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    #endregion
}
