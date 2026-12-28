using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using OhiBoard.Models;

namespace OhiBoard.Controls;

public partial class BrushPickerStrip : UserControl
{
    private BrushStyle _selected = BrushStyle.Calligraphy;
    private Color _previewColor = Colors.White;

    public event Action<BrushStyle>? BrushSelected;

    private sealed record BrushOption(BrushStyle Style, string Name, string Desc);

    private static readonly BrushOption[] Options =
    [
        new(BrushStyle.Calligraphy, "钢笔", "速度压感笔锋"),
        new(BrushStyle.BrushPen, "毛笔", "书法粗细收锋"),
        new(BrushStyle.Monoline, "单线", "均匀流畅矢量"),
        new(BrushStyle.Chalk, "粉笔", "黑板干湿颗粒"),
        new(BrushStyle.Pencil, "铅笔", "6B 石墨素描"),
        new(BrushStyle.Dashed, "虚线", "几何辅助虚线")
    ];

    public BrushPickerStrip()
    {
        InitializeComponent();
        Rebuild();
    }

    public void Configure(BrushStyle selected, Color previewColor)
    {
        _selected = selected;
        _previewColor = previewColor;
        Rebuild();
    }

    private void Rebuild()
    {
        if (BrushGrid == null) return;
        BrushGrid.Children.Clear();

        var activeOpt = Options.FirstOrDefault(o => o.Style == _selected) ?? Options[0];
        if (ActiveBrushDesc != null)
        {
            ActiveBrushDesc.Text = $"{activeOpt.Name} · {activeOpt.Desc}";
        }

        // Choose dark swatch well when pen color is light (e.g. white/yellow on blackboard),
        // or soft light slate well when pen color is dark/saturated.
        double lum = 0.299 * _previewColor.R + 0.587 * _previewColor.G + 0.114 * _previewColor.B;
        Color strokeColor = _previewColor;
        Color wellBg = lum > 175 ? Color.FromRgb(26, 46, 39) : Color.FromRgb(241, 245, 249);

        foreach (var opt in Options)
        {
            bool isSelected = opt.Style == _selected;
            var card = new Border
            {
                Margin = new Thickness(2.5),
                Padding = new Thickness(4, 4, 4, 4),
                CornerRadius = new CornerRadius(9),
                Background = isSelected ? new SolidColorBrush(Color.FromRgb(239, 246, 255)) : new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = isSelected ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(isSelected ? 1.6 : 1),
                Cursor = Cursors.Hand,
                ToolTip = $"{opt.Name}：{opt.Desc}"
            };

            var stack = new StackPanel();
            var previewWell = new Border
            {
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(wellBg),
                ClipToBounds = true,
                Child = BuildPreviewCanvas(opt.Style, strokeColor)
            };
            stack.Children.Add(previewWell);

            stack.Children.Add(new TextBlock
            {
                Text = opt.Name,
                FontSize = 10.5,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isSelected ? new SolidColorBrush(Color.FromRgb(29, 78, 216)) : new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            });

            card.Child = stack;
            var captured = opt.Style;
            card.MouseLeftButtonUp += (_, _) =>
            {
                _selected = captured;
                Rebuild();
                BrushSelected?.Invoke(captured);
            };

            BrushGrid.Children.Add(card);
        }
    }

    private static Canvas BuildPreviewCanvas(BrushStyle style, Color color)
    {
        var canvas = new Canvas { Width = 72, Height = 24, HorizontalAlignment = HorizontalAlignment.Center };
        var brush = new SolidColorBrush(color);
        brush.Freeze();

        switch (style)
        {
            case BrushStyle.Calligraphy:
            {
                // Tapered fountain pen S-ribbon
                var ribbon = new Path
                {
                    Fill = brush,
                    Data = Geometry.Parse("M 8,16 C 18,6 28,6 36,12 C 44,18 54,17 64,8 C 56,19 44,21 35,14 C 27,8 18,9 8,16 Z")
                };
                canvas.Children.Add(ribbon);
                break;
            }
            case BrushStyle.BrushPen:
            {
                // Lush calligraphy brush flourish with bold ink start and razor tail
                var ribbon = new Path
                {
                    Fill = brush,
                    Data = Geometry.Parse("M 7,14 C 12,5 25,4 36,11 C 46,17 55,16 65,7 C 56,20 44,22 33,15 C 24,10 15,12 10,18 C 7,19 6,16 7,14 Z")
                };
                canvas.Children.Add(ribbon);
                break;
            }
            case BrushStyle.Monoline:
            {
                var p = new Path
                {
                    Stroke = brush,
                    StrokeThickness = 2.6,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Data = Geometry.Parse("M 9,16 C 21,6 30,6 36,12 C 42,18 52,18 63,8")
                };
                canvas.Children.Add(p);
                break;
            }
            case BrushStyle.Chalk:
            {
                // Multi-strand dry-grain chalk preview
                var halo = new Path
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(72, color.R, color.G, color.B)),
                    StrokeThickness = 5.4,
                    StrokeDashArray = [1.4, 0.5, 0.8, 0.4],
                    StrokeDashCap = PenLineCap.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Data = Geometry.Parse("M 9,15 C 21,7 31,7 36,12 C 42,17 52,17 63,9")
                };
                var body = new Path
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(195, color.R, color.G, color.B)),
                    StrokeThickness = 3.2,
                    StrokeDashArray = [1.2, 0.4, 0.7, 0.3, 1.8, 0.35],
                    StrokeDashCap = PenLineCap.Round,
                    Data = Geometry.Parse("M 9,15 C 21,7 31,7 36,12 C 42,17 52,17 63,9")
                };
                var strand = new Path
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(155, color.R, color.G, color.B)),
                    StrokeThickness = 1.4,
                    StrokeDashArray = [0.6, 0.6, 1.1, 0.5],
                    StrokeDashCap = PenLineCap.Round,
                    RenderTransform = new TranslateTransform(0, 1.6),
                    Data = Geometry.Parse("M 10,15 C 21,7 31,7 36,12 C 42,17 52,17 62,9")
                };
                canvas.Children.Add(halo);
                canvas.Children.Add(body);
                canvas.Children.Add(strand);
                break;
            }
            case BrushStyle.Pencil:
            {
                // Fine translucent 6B graphite sketch preview
                var core = new Path
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(160, color.R, color.G, color.B)),
                    StrokeThickness = 2.0,
                    StrokeDashArray = [1.8, 0.3, 0.9, 0.25],
                    StrokeDashCap = PenLineCap.Round,
                    Data = Geometry.Parse("M 9,16 C 21,6 30,6 36,12 C 42,18 52,18 63,8")
                };
                var grain = new Path
                {
                    Stroke = new SolidColorBrush(Color.FromArgb(95, color.R, color.G, color.B)),
                    StrokeThickness = 1.2,
                    StrokeDashArray = [0.6, 0.55, 1.0, 0.5],
                    StrokeDashCap = PenLineCap.Round,
                    RenderTransform = new TranslateTransform(0.7, 0.8),
                    Data = Geometry.Parse("M 9,16 C 21,6 30,6 36,12 C 42,18 52,18 63,8")
                };
                canvas.Children.Add(core);
                canvas.Children.Add(grain);
                break;
            }
            case BrushStyle.Dashed:
            {
                var p = new Path
                {
                    Stroke = brush,
                    StrokeThickness = 2.4,
                    StrokeDashArray = [3.2, 2.2],
                    StrokeDashCap = PenLineCap.Round,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Data = Geometry.Parse("M 9,16 C 21,6 30,6 36,12 C 42,18 52,18 63,8")
                };
                canvas.Children.Add(p);
                break;
            }
        }

        return canvas;
    }
}
