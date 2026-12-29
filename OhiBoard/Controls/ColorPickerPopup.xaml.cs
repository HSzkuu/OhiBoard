using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OhiBoard.Models;

namespace OhiBoard.Controls;

public partial class ColorPickerPopup : UserControl
{
    private double _hue = 150.0; // 0..360
    private double _sat = 0.6;   // 0..1
    private double _val = 0.26;  // 0..1
    private bool _draggingSv;
    private bool _draggingHue;
    private Color _currentColor = Colors.White;
    private Button? _paletteToggleBtn;

    public event Action<Color>? ColorSelected;
    public event Action<BackgroundPattern>? PatternSelected;

    public ColorPickerPopup()
    {
        InitializeComponent();
        BuildPatternButtons();
        SizeChanged += (_, _) => UpdatePaletteVisuals();
        Loaded += (_, _) => UpdatePaletteVisuals();
    }

    public void Configure(string title, Color currentColor, string[] presets, bool showPatterns, BackgroundPattern currentPattern = BackgroundPattern.None)
    {
        TitleText.Text = title;
        PatternSection.Visibility = showPatterns ? Visibility.Visible : Visibility.Collapsed;
        // Always collapse Level-3 full HSV palette on open so Level-2 menu stays slim and crisp!
        CustomPaletteSection.Visibility = Visibility.Collapsed;

        PresetPanel.Children.Clear();
        foreach (string hex in presets)
        {
            Color c = (Color)ColorConverter.ConvertFromString(hex);
            var btn = new Button
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(3, 2, 3, 2),
                Background = new SolidColorBrush(c),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 15, 23, 42)),
                BorderThickness = new Thickness(1.4),
                Cursor = Cursors.Hand,
                Tag = c,
                ToolTip = hex
            };
            btn.Template = CreateSwatchTemplate();
            btn.Click += (_, _) => SetFromColor(c, notify: true);
            PresetPanel.Children.Add(btn);
        }

        // Level-3 Palette Expander Button ("调色盘" rainbow pill right beside presets!)
        var toggleBtn = new Button
        {
            Height = 26,
            Margin = new Thickness(4, 2, 0, 2),
            Padding = new Thickness(8, 0, 8, 0),
            Cursor = Cursors.Hand,
            ToolTip = "展开三级调色盘（自由取色 / HEX）",
            Style = (Style)Application.Current.FindResource("PillButtonStyle"),
            Background = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
            Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85))
        };
        var toggleContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rainbowDot = new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 0, 5, 0),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 15, 23, 42)),
            BorderThickness = new Thickness(0.8),
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromRgb(239, 68, 68), 0.0),
                    new(Color.FromRgb(250, 204, 21), 0.33),
                    new(Color.FromRgb(34, 197, 94), 0.66),
                    new(Color.FromRgb(37, 99, 235), 1.0)
                },
                new Point(0, 0),
                new Point(1, 1))
        };
        toggleContent.Children.Add(rainbowDot);
        toggleContent.Children.Add(new TextBlock
        {
            Text = "调色盘",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        toggleBtn.Content = toggleContent;
        toggleBtn.Click += (_, _) => ToggleCustomPalette();
        _paletteToggleBtn = toggleBtn;
        PresetPanel.Children.Add(toggleBtn);

        SetFromColor(currentColor, notify: false);
        HighlightPattern(currentPattern);
        UpdatePaletteToggleStyle();
    }

    private void ToggleCustomPalette()
    {
        bool open = CustomPaletteSection.Visibility != Visibility.Visible;
        CustomPaletteSection.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        UpdatePaletteToggleStyle();
        if (open)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, UpdatePaletteVisuals);
        }
    }

    private void CollapsePalette_Click(object sender, RoutedEventArgs e)
    {
        CustomPaletteSection.Visibility = Visibility.Collapsed;
        UpdatePaletteToggleStyle();
    }

    private void UpdatePaletteToggleStyle()
    {
        if (_paletteToggleBtn == null) return;
        bool open = CustomPaletteSection.Visibility == Visibility.Visible;
        _paletteToggleBtn.Background = open
            ? new SolidColorBrush(Color.FromRgb(235, 243, 255))
            : new SolidColorBrush(Color.FromRgb(241, 245, 249));
        _paletteToggleBtn.Foreground = open
            ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
            : new SolidColorBrush(Color.FromRgb(51, 65, 85));
    }

    private void SetFromColor(Color c, bool notify)
    {
        _currentColor = c;
        RgbToHsv(c, out double h, out double s, out double v);
        // Preserve current hue when picking pure white/black/gray so palette stays intuitive
        if (s > 0.001) _hue = h;
        _sat = s;
        _val = v;
        UpdatePaletteVisuals();
        ApplyCurrentColorToHeader(c);
        HighlightMatchingPreset(c);
        if (notify) ColorSelected?.Invoke(c);
    }

    private void ApplyHsvChange()
    {
        Color c = HsvToRgb(_hue, _sat, _val);
        _currentColor = c;
        UpdatePaletteVisuals();
        ApplyCurrentColorToHeader(c);
        HighlightMatchingPreset(c);
        ColorSelected?.Invoke(c);
    }

    private void HighlightMatchingPreset(Color c)
    {
        foreach (UIElement el in PresetPanel.Children)
        {
            if (el is Button b && b.Tag is Color pc)
            {
                bool match = pc.R == c.R && pc.G == c.G && pc.B == c.B;
                b.BorderBrush = match
                    ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
                    : new SolidColorBrush(Color.FromArgb(65, 15, 23, 42));
                b.BorderThickness = new Thickness(match ? 2.4 : 1.4);
            }
        }
    }

    private void ApplyCurrentColorToHeader(Color c)
    {
        string hex = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        HexBox.Text = hex;
        HexPreviewLabel.Text = hex;
        PreviewSwatch.Background = new SolidColorBrush(c);
    }

    private void UpdatePaletteVisuals()
    {
        if (CustomPaletteSection.Visibility != Visibility.Visible) return;
        Color pureHue = HsvToRgb(_hue, 1.0, 1.0);
        SvHueBase.Fill = new SolidColorBrush(pureHue);
        HueThumb.Background = new SolidColorBrush(pureHue);

        double svW = SvPalette.ActualWidth > 1 ? SvPalette.ActualWidth : 254;
        double svH = SvPalette.ActualHeight > 1 ? SvPalette.ActualHeight : 126;
        Canvas.SetLeft(SvThumb, Math.Clamp(_sat * svW, 0, svW) - SvThumb.Width * 0.5);
        Canvas.SetTop(SvThumb, Math.Clamp((1.0 - _val) * svH, 0, svH) - SvThumb.Height * 0.5);

        double hueW = HueBar.ActualWidth > 1 ? HueBar.ActualWidth : 254;
        double thumbX = Math.Clamp((_hue / 360.0) * (hueW - HueThumb.Width), 0, Math.Max(0, hueW - HueThumb.Width));
        Canvas.SetLeft(HueThumb, thumbX);
    }

    #region SV 2D Palette Input (Touch + Mouse)

    private void UpdateSvFromPoint(Point pt)
    {
        double w = Math.Max(1, SvPalette.ActualWidth);
        double h = Math.Max(1, SvPalette.ActualHeight);
        _sat = Math.Clamp(pt.X / w, 0.0, 1.0);
        _val = Math.Clamp(1.0 - pt.Y / h, 0.0, 1.0);
        ApplyHsvChange();
    }

    private void SvPalette_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _draggingSv = true;
        SvPalette.CaptureMouse();
        UpdateSvFromPoint(e.GetPosition(SvPalette));
        e.Handled = true;
    }

    private void SvPalette_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_draggingSv) return;
        UpdateSvFromPoint(e.GetPosition(SvPalette));
        e.Handled = true;
    }

    private void SvPalette_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _draggingSv = false;
        SvPalette.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void SvPalette_TouchDown(object sender, TouchEventArgs e)
    {
        _draggingSv = true;
        SvPalette.CaptureTouch(e.TouchDevice);
        UpdateSvFromPoint(e.GetTouchPoint(SvPalette).Position);
        e.Handled = true;
    }

    private void SvPalette_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_draggingSv) return;
        UpdateSvFromPoint(e.GetTouchPoint(SvPalette).Position);
        e.Handled = true;
    }

    private void SvPalette_TouchUp(object sender, TouchEventArgs e)
    {
        _draggingSv = false;
        SvPalette.ReleaseTouchCapture(e.TouchDevice);
        e.Handled = true;
    }

    #endregion

    #region Hue Rainbow Bar Input (Touch + Mouse)

    private void UpdateHueFromPoint(Point pt)
    {
        double w = Math.Max(1, HueBar.ActualWidth);
        _hue = Math.Clamp(pt.X / w, 0.0, 1.0) * 359.9;
        ApplyHsvChange();
    }

    private void HueBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _draggingHue = true;
        HueBar.CaptureMouse();
        UpdateHueFromPoint(e.GetPosition(HueBar));
        e.Handled = true;
    }

    private void HueBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_draggingHue) return;
        UpdateHueFromPoint(e.GetPosition(HueBar));
        e.Handled = true;
    }

    private void HueBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _draggingHue = false;
        HueBar.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void HueBar_TouchDown(object sender, TouchEventArgs e)
    {
        _draggingHue = true;
        HueBar.CaptureTouch(e.TouchDevice);
        UpdateHueFromPoint(e.GetTouchPoint(HueBar).Position);
        e.Handled = true;
    }

    private void HueBar_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_draggingHue) return;
        UpdateHueFromPoint(e.GetTouchPoint(HueBar).Position);
        e.Handled = true;
    }

    private void HueBar_TouchUp(object sender, TouchEventArgs e)
    {
        _draggingHue = false;
        HueBar.ReleaseTouchCapture(e.TouchDevice);
        e.Handled = true;
    }

    #endregion

    private void ApplyHex_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string s = HexBox.Text.Trim();
            if (!s.StartsWith('#')) s = "#" + s;
            Color c = (Color)ColorConverter.ConvertFromString(s);
            SetFromColor(c, notify: true);
        }
        catch
        {
        }
    }

    private void BuildPatternButtons()
    {
        var items = new (BackgroundPattern Pattern, string Label)[]
        {
            (BackgroundPattern.None, "无底纹"),
            (BackgroundPattern.Grid, "方格"),
            (BackgroundPattern.Dots, "点阵"),
            (BackgroundPattern.MiGrid, "米字格"),
            (BackgroundPattern.FourLine, "四线格"),
            (BackgroundPattern.Coordinate, "坐标系")
        };

        foreach (var (pat, label) in items)
        {
            var btn = new Button
            {
                Content = label,
                Tag = pat,
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                Height = 26,
                FontSize = 11,
                Margin = new Thickness(2)
            };
            btn.Click += (_, _) =>
            {
                HighlightPattern(pat);
                PatternSelected?.Invoke(pat);
            };
            PatternPanel.Children.Add(btn);
        }
    }

    private void HighlightPattern(BackgroundPattern current)
    {
        foreach (UIElement el in PatternPanel.Children)
        {
            if (el is Button b && b.Tag is BackgroundPattern p)
            {
                b.Background = p == current
                    ? new SolidColorBrush(Color.FromRgb(235, 243, 255))
                    : new SolidColorBrush(Color.FromRgb(248, 250, 252));
                b.Foreground = p == current
                    ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
                    : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            }
        }
    }

    private static void RgbToHsv(Color c, out double h, out double s, out double v)
    {
        double r = c.R / 255.0;
        double g = c.G / 255.0;
        double b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double delta = max - min;

        v = max;
        s = max <= 0.0001 ? 0.0 : delta / max;

        if (delta <= 0.0001)
        {
            h = 0.0;
        }
        else if (Math.Abs(max - r) < 0.0001)
        {
            h = 60.0 * (((g - b) / delta) % 6.0);
        }
        else if (Math.Abs(max - g) < 0.0001)
        {
            h = 60.0 * (((b - r) / delta) + 2.0);
        }
        else
        {
            h = 60.0 * (((r - g) / delta) + 4.0);
        }
        if (h < 0) h += 360.0;
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        double c = v * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = v - c;

        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }

        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b + m) * 255.0), 0, 255));
    }

    private static ControlTemplate CreateSwatchTemplate()
    {
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(13));
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        tpl.VisualTree = bd;
        return tpl;
    }
}
