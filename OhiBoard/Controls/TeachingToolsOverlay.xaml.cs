using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using OhiBoard.Models;

namespace OhiBoard.Controls;

public partial class TeachingToolsOverlay : UserControl
{
    // Spotlight state
    private Point _spotCenter = new(640, 360);
    private double _spotRadius = 170;
    private bool _spotIsRect = false;
    private bool _spotDragging = false;
    private Point _spotDragOffset;

    // Curtain state
    private bool _curtainDragging = false;
    private double _curtainStartY;
    private double _curtainOrigH;

    // Split compare state
    private int _compareCount = 2;
    private int _activePaneIndex = 0;
    private readonly List<InfiniteBoardCanvas> _compareCanvases = new();
    private readonly List<Border> _compareFrames = new();
    private List<CapturedSnapshot> _snapshots = new();

    public TeachingToolsOverlay()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            if (SpotlightLayer.Visibility == Visibility.Visible) UpdateSpotlightGeometry();
        };
    }

    public bool IsAnyToolOpen => Visibility == Visibility.Visible;

    public void OpenSpotlight()
    {
        HideAllLayers();
        Visibility = Visibility.Visible;
        SpotlightLayer.Visibility = Visibility.Visible;
        _spotCenter = new Point(Math.Max(300, ActualWidth * 0.5), Math.Max(200, ActualHeight * 0.5));
        UpdateSpotlightGeometry();
    }

    public void OpenCurtain()
    {
        HideAllLayers();
        Visibility = Visibility.Visible;
        CurtainLayer.Visibility = Visibility.Visible;
        CurtainShade.Height = Math.Max(260, ActualHeight * 0.55);
    }

    public void OpenCompare(List<CapturedSnapshot> snapshots, BitmapSource? liveFrame)
    {
        HideAllLayers();
        Visibility = Visibility.Visible;
        CompareLayer.Visibility = Visibility.Visible;

        _snapshots = new List<CapturedSnapshot>(snapshots);
        if (liveFrame != null)
        {
            double scale = 110.0 / Math.Max(1, liveFrame.PixelWidth);
            var thumb = new TransformedBitmap(liveFrame, new ScaleTransform(scale, scale));
            thumb.Freeze();
            _snapshots.Insert(0, new CapturedSnapshot(liveFrame, thumb, "当前展台画面"));
        }

        RebuildComparePanes(_compareCount);
        RebuildCompareThumbStrip();

        // Auto-populate panes with available snapshots
        for (int i = 0; i < Math.Min(_compareCanvases.Count, _snapshots.Count); i++)
        {
            LoadBitmapIntoPane(i, _snapshots[i].FullImage);
        }
    }

    public void CloseAll()
    {
        HideAllLayers();
        Visibility = Visibility.Collapsed;
    }

    private void HideAllLayers()
    {
        SpotlightLayer.Visibility = Visibility.Collapsed;
        CurtainLayer.Visibility = Visibility.Collapsed;
        CompareLayer.Visibility = Visibility.Collapsed;
    }

    #region Spotlight Logic

    private void UpdateSpotlightGeometry()
    {
        double w = Math.Max(1920, ActualWidth);
        double h = Math.Max(1080, ActualHeight);
        Geometry outer = new RectangleGeometry(new Rect(0, 0, w, h));
        Geometry hole = _spotIsRect
            ? new RectangleGeometry(new Rect(_spotCenter.X - _spotRadius * 1.25, _spotCenter.Y - _spotRadius * 0.8, _spotRadius * 2.5, _spotRadius * 1.6), 14, 14)
            : new EllipseGeometry(_spotCenter, _spotRadius, _spotRadius);
        SpotlightMask.Data = new CombinedGeometry(GeometryCombineMode.Exclude, outer, hole);
    }

    private void Spotlight_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _spotDragging = true;
        Point p = e.GetPosition(SpotlightLayer);
        _spotDragOffset = new Point(p.X - _spotCenter.X, p.Y - _spotCenter.Y);
        SpotlightLayer.CaptureMouse();
    }

    private void Spotlight_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_spotDragging) return;
        Point p = e.GetPosition(SpotlightLayer);
        _spotCenter = new Point(p.X - _spotDragOffset.X, p.Y - _spotDragOffset.Y);
        UpdateSpotlightGeometry();
    }

    private void Spotlight_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _spotDragging = false;
        SpotlightLayer.ReleaseMouseCapture();
    }

    private void Spotlight_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        _spotRadius = Math.Clamp(_spotRadius + (e.Delta > 0 ? 22 : -22), 60, 520);
        UpdateSpotlightGeometry();
    }

    private void Spotlight_TouchDown(object sender, TouchEventArgs e)
    {
        Point p = e.GetTouchPoint(SpotlightLayer).Position;
        _spotCenter = p;
        UpdateSpotlightGeometry();
    }

    private void Spotlight_TouchMove(object sender, TouchEventArgs e)
    {
        _spotCenter = e.GetTouchPoint(SpotlightLayer).Position;
        UpdateSpotlightGeometry();
    }

    private void Spotlight_TouchUp(object sender, TouchEventArgs e) { }

    private void ToggleSpotShape_Click(object sender, RoutedEventArgs e)
    {
        _spotIsRect = !_spotIsRect;
        UpdateSpotlightGeometry();
    }

    private void SpotGrow_Click(object sender, RoutedEventArgs e)
    {
        _spotRadius = Math.Clamp(_spotRadius + 30, 60, 520);
        UpdateSpotlightGeometry();
    }

    private void SpotShrink_Click(object sender, RoutedEventArgs e)
    {
        _spotRadius = Math.Clamp(_spotRadius - 30, 60, 520);
        UpdateSpotlightGeometry();
    }

    #endregion

    #region Curtain Logic

    private void Curtain_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _curtainDragging = true;
        _curtainStartY = e.GetPosition(CurtainLayer).Y;
        _curtainOrigH = CurtainShade.Height;
        CurtainShade.CaptureMouse();
    }

    private void Curtain_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_curtainDragging) return;
        double dy = e.GetPosition(CurtainLayer).Y - _curtainStartY;
        CurtainShade.Height = Math.Clamp(_curtainOrigH + dy, 60, Math.Max(400, ActualHeight));
    }

    private void Curtain_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _curtainDragging = false;
        CurtainShade.ReleaseMouseCapture();
    }

    private void Curtain_TouchDown(object sender, TouchEventArgs e)
    {
        _curtainDragging = true;
        _curtainStartY = e.GetTouchPoint(CurtainLayer).Position.Y;
        _curtainOrigH = CurtainShade.Height;
    }

    private void Curtain_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_curtainDragging) return;
        double dy = e.GetTouchPoint(CurtainLayer).Position.Y - _curtainStartY;
        CurtainShade.Height = Math.Clamp(_curtainOrigH + dy, 60, Math.Max(400, ActualHeight));
    }

    private void Curtain_TouchUp(object sender, TouchEventArgs e) => _curtainDragging = false;

    private void CurtainFull_Click(object sender, RoutedEventArgs e) => CurtainShade.Height = Math.Max(500, ActualHeight);
    private void CurtainHalf_Click(object sender, RoutedEventArgs e) => CurtainShade.Height = Math.Max(250, ActualHeight * 0.5);

    #endregion

    #region Split-Screen Compare Logic

    private void RebuildComparePanes(int count)
    {
        _compareCount = count;
        CompareGrid.Columns = 2;
        CompareGrid.Rows = count == 4 ? 2 : 1;
        CompareGrid.Children.Clear();
        _compareCanvases.Clear();
        _compareFrames.Clear();

        bool inkOn = CompareInkBtn.IsChecked == true;

        for (int i = 0; i < count; i++)
        {
            int idx = i;
            var canvas = new InfiniteBoardCanvas
            {
                CurrentTool = inkOn ? BoardTool.Pen : BoardTool.PanSelect,
                PenColor = Color.FromRgb(239, 68, 68),
                PenThickness = 4.0
            };
            canvas.Page.BackgroundColor = Color.FromRgb(17, 24, 39);
            canvas.RedrawAll();

            var paneGrid = new Grid();
            paneGrid.Children.Add(canvas);

            var badge = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(180, 15, 23, 42)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(10)
            };
            badge.Child = new TextBlock { Text = $"对比区 {i + 1}", Foreground = Brushes.White, FontSize = 13 };
            paneGrid.Children.Add(badge);

            var frame = new Border
            {
                Margin = new Thickness(5),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(2.5),
                BorderBrush = i == _activePaneIndex ? new SolidColorBrush(Color.FromRgb(59, 130, 246)) : new SolidColorBrush(Color.FromArgb(60, 255, 255, 255)),
                ClipToBounds = true,
                Child = paneGrid
            };
            frame.PreviewMouseDown += (_, _) => SelectComparePane(idx);
            frame.PreviewTouchDown += (_, _) => SelectComparePane(idx);

            _compareCanvases.Add(canvas);
            _compareFrames.Add(frame);
            CompareGrid.Children.Add(frame);
        }

        if (_activePaneIndex >= count) _activePaneIndex = 0;
        SelectComparePane(_activePaneIndex);
    }

    private void SelectComparePane(int idx)
    {
        _activePaneIndex = idx;
        for (int i = 0; i < _compareFrames.Count; i++)
        {
            _compareFrames[i].BorderBrush = i == idx
                ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
                : new SolidColorBrush(Color.FromArgb(60, 255, 255, 255));
        }
    }

    private void LoadBitmapIntoPane(int paneIdx, BitmapSource bmp)
    {
        if (paneIdx < 0 || paneIdx >= _compareCanvases.Count) return;
        var canvas = _compareCanvases[paneIdx];
        canvas.ClearPage();
        canvas.Dispatcher.BeginInvoke(() =>
        {
            canvas.PasteImageInCenter(bmp);
            canvas.ResetView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void RebuildCompareThumbStrip()
    {
        CompareThumbStrip.Children.Clear();
        if (_snapshots.Count == 0)
        {
            CompareThumbStrip.Children.Add(new TextBlock
            {
                Text = "暂无展台拍照，可点上方“导入本地图片”或先在展台拍照",
                Foreground = Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }

        foreach (var snap in _snapshots)
        {
            var btn = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(4),
                Margin = new Thickness(0, 0, 8, 0),
                Cursor = Cursors.Hand
            };
            var sp = new StackPanel();
            sp.Children.Add(new Image { Source = snap.Thumbnail, Height = 46, Stretch = Stretch.Uniform });
            sp.Children.Add(new TextBlock { Text = snap.Label, Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85)), FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center });
            btn.Child = sp;
            btn.MouseLeftButtonUp += (_, _) => LoadBitmapIntoPane(_activePaneIndex, snap.FullImage);
            CompareThumbStrip.Children.Add(btn);
        }
    }

    private void SetSplit2_Click(object sender, RoutedEventArgs e)
    {
        RebuildComparePanes(2);
        for (int i = 0; i < Math.Min(2, _snapshots.Count); i++) LoadBitmapIntoPane(i, _snapshots[i].FullImage);
    }

    private void SetSplit4_Click(object sender, RoutedEventArgs e)
    {
        RebuildComparePanes(4);
        for (int i = 0; i < Math.Min(4, _snapshots.Count); i++) LoadBitmapIntoPane(i, _snapshots[i].FullImage);
    }

    private void CompareInkToggle_Click(object sender, RoutedEventArgs e)
    {
        bool ink = CompareInkBtn.IsChecked == true;
        foreach (var c in _compareCanvases)
        {
            c.CurrentTool = ink ? BoardTool.Pen : BoardTool.PanSelect;
        }
    }

    private void ClearCompareInk_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in _compareCanvases)
        {
            c.Page.Strokes.Clear();
            c.RedrawAll();
        }
    }

    private void ImportCompareImage_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要对比的图片",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.webp"
        };
        if (dlg.ShowDialog() == true)
        {
            var bmp = new BitmapImage(new Uri(dlg.FileName));
            bmp.Freeze();
            double scale = 110.0 / Math.Max(1, bmp.PixelWidth);
            var thumb = new TransformedBitmap(bmp, new ScaleTransform(scale, scale));
            thumb.Freeze();
            _snapshots.Insert(0, new CapturedSnapshot(bmp, thumb, System.IO.Path.GetFileNameWithoutExtension(dlg.FileName)));
            RebuildCompareThumbStrip();
            LoadBitmapIntoPane(_activePaneIndex, bmp);
        }
    }

    #endregion

    private void CloseAllTools_Click(object sender, RoutedEventArgs e) => CloseAll();
}
