using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClassIsland.Shared.Enums;
using OhiBoard.Controls;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Plugins;
using OhiBoard.Services;

namespace OhiBoard;

public partial class MainWindow
{
    #region Whiteboard Tools & Popovers

    private void ApplyPenColor(Color c, bool recordRecent)
    {
        BoardCanvas.PenColor = c;
        PenColorDot.Fill = new SolidColorBrush(c);
        _settings.DefaultPenColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        if (recordRecent)
        {
            // Zero-duplicate rule: if the chosen color already exists in the 3 quick slots,
            // switch directly to that existing slot without duplicating it!
            int existingIdx = _recentPenColors.FindIndex(x => x.R == c.R && x.G == c.G && x.B == c.B);
            if (existingIdx >= 0)
            {
                if (_editingQuickSlotIndex >= 0)
                {
                    _editingQuickSlotIndex = existingIdx;
                }
            }
            else if (_editingQuickSlotIndex >= 0 && _editingQuickSlotIndex < _recentPenColors.Count)
            {
                _recentPenColors[_editingQuickSlotIndex] = c;
            }
            else
            {
                _recentPenColors.Insert(0, c);
                while (_recentPenColors.Count > 3) _recentPenColors.RemoveAt(_recentPenColors.Count - 1);
            }
            _settings.RecentPenColors = _recentPenColors.Select(x => $"#{x.R:X2}{x.G:X2}{x.B:X2}").ToList();
        }
        _settings.SaveDebounced();
        RebuildQuickColorBar();
        CameraStage.SyncInkFromSettings();
    }

    private void ApplyHighlighterColor(Color c)
    {
        BoardCanvas.HighlighterColor = c;
        if (HighlightColorDot != null) HighlightColorDot.Fill = new SolidColorBrush(c);
        _settings.DefaultHighlighterColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        _settings.SaveDebounced();
        CameraStage.SyncInkFromSettings();
    }

    private void SyncInkFromSettings()
    {
        if (BoardCanvas == null || _settings == null) return;
        _suppressInkSync = true;
        try
        {
            BoardCanvas.PenBrush = _settings.DefaultBrushStyle;
            BoardCanvas.PenColor = ParseColor(_settings.DefaultPenColor, Colors.White);
            BoardCanvas.HighlighterColor = ParseColor(_settings.DefaultHighlighterColor, Color.FromRgb(250, 204, 21));
            BoardCanvas.PenThickness = Math.Clamp(_settings.DefaultPenThickness, 1.0, 28.0);
            BoardCanvas.HighlighterThickness = Math.Clamp(_settings.DefaultHighlighterThickness, 10.0, 50.0);
            BoardCanvas.EraserRadius = Math.Clamp(_settings.DefaultEraserRadius, 10.0, 90.0);

            if (_settings.RecentPenColors is { Count: > 0 })
            {
                _recentPenColors.Clear();
                foreach (string hex in _settings.RecentPenColors.Take(3))
                {
                    _recentPenColors.Add(ParseColor(hex, Colors.White));
                }
                while (_recentPenColors.Count < 3) _recentPenColors.Add(Colors.White);
            }

            PenColorDot.Fill = new SolidColorBrush(BoardCanvas.PenColor);
            if (HighlightColorDot != null) HighlightColorDot.Fill = new SolidColorBrush(BoardCanvas.HighlighterColor);
            UpdatePenThicknessVisuals();
            RebuildQuickColorBar();
        }
        finally
        {
            _suppressInkSync = false;
        }
    }

    private void RebuildQuickColorBar()
    {
        if (QuickColorBar == null) return;
        QuickColorBar.Children.Clear();
        Color active = BoardCanvas.PenColor;

        for (int i = 0; i < _recentPenColors.Count; i++)
        {
            int slotIdx = i;
            Color col = _recentPenColors[i];
            bool isSelected = BoardCanvas.CurrentTool == BoardTool.Pen
                              && active.R == col.R && active.G == col.G && active.B == col.B;

            var outer = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Margin = new Thickness(2, 0, 2, 0),
                Padding = new Thickness(2),
                Background = isSelected ? new SolidColorBrush(Color.FromRgb(235, 243, 255)) : Brushes.Transparent,
                BorderBrush = isSelected ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : Brushes.Transparent,
                BorderThickness = new Thickness(1.6),
                Cursor = Cursors.Hand,
                ToolTip = isSelected ? "再次点击可自定义该快捷颜色" : $"快捷颜色 #{col.R:X2}{col.G:X2}{col.B:X2}"
            };

            var dot = new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(col),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 15, 23, 42)),
                BorderThickness = new Thickness(1)
            };

            outer.Child = dot;
            outer.MouseLeftButtonUp += (_, _) =>
            {
                if (isSelected)
                {
                    if (PenPopover.Visibility == Visibility.Visible && _editingQuickSlotIndex == slotIdx)
                    {
                        ClosePopovers();
                    }
                    else
                    {
                        // Color-only popover when tapping an already-selected quick color dot!
                        PenColorPicker.Configure($"切换快捷颜色 #{slotIdx + 1}", col, PenColorPresets, showPatterns: false);
                        PenBrushPicker.Visibility = Visibility.Collapsed;
                        PenThicknessCard.Visibility = Visibility.Collapsed;
                        OpenPopover(PenPopover, outer);
                        _editingQuickSlotIndex = slotIdx;
                    }
                    return;
                }

                if (BoardCanvas.CurrentTool != BoardTool.Pen)
                {
                    SelectTool(BoardTool.Pen);
                }
                ApplyPenColor(col, recordRecent: false);
                ClosePopovers();
            };
            QuickColorBar.Children.Add(outer);
        }
    }

    private void SelectTool(BoardTool tool)
    {
        OhiBoardDebugLogger.Log("UI", $"SelectTool tool={tool} penColor={BoardCanvas.PenColor} brush={BoardCanvas.PenBrush} penWidth={BoardCanvas.PenThickness:F1}");
        BoardCanvas.CurrentTool = tool;
        ToolPenBtn.IsChecked = tool == BoardTool.Pen;
        ToolHighlightBtn.IsChecked = tool == BoardTool.Highlighter;
        ToolEraserBtn.IsChecked = tool == BoardTool.Eraser;
        ToolPanBtn.IsChecked = tool == BoardTool.PanSelect;
        ToolShapeBtn.IsChecked = tool is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse;
        PenColorDot.Fill = new SolidColorBrush(BoardCanvas.PenColor);
        if (HighlightColorDot != null) HighlightColorDot.Fill = new SolidColorBrush(BoardCanvas.HighlighterColor);
        RebuildQuickColorBar();
        _pluginManager?.NotifyToolChanged(tool);
    }

    private static readonly double[] PenSizePresets = [3, 6, 11, 18];
    private static readonly double[] HiSizePresets = [14, 24, 36, 48];

    private void UpdatePenThicknessVisuals()
    {
        if (ThicknessSlider == null || ThicknessLabel == null || PenThicknessPreviewDot == null) return;
        bool isHi = BoardCanvas.CurrentTool == BoardTool.Highlighter;
        double val = isHi ? BoardCanvas.HighlighterThickness : BoardCanvas.PenThickness;
        double[] presets = isHi ? HiSizePresets : PenSizePresets;

        _suppressInkSync = true;
        ThicknessSlider.Minimum = isHi ? 10 : 1;
        ThicknessSlider.Maximum = isHi ? 50 : 28;
        ThicknessSlider.Value = Math.Clamp(val, ThicknessSlider.Minimum, ThicknessSlider.Maximum);
        _suppressInkSync = false;

        if (PenThicknessTitle != null) PenThicknessTitle.Text = isHi ? "荧光笔宽度" : "画笔粗细";
        ThicknessLabel.Text = $"{val:0} px";

        double previewD = isHi
            ? Math.Clamp(8.0 + (val - 10.0) / 40.0 * 22.0, 8, 30)
            : Math.Clamp(3.0 + (val - 1.0) / 27.0 * 25.0, 3, 28);
        PenThicknessPreviewDot.Width = previewD;
        PenThicknessPreviewDot.Height = previewD;
        Color c = isHi ? BoardCanvas.HighlighterColor : BoardCanvas.PenColor;
        PenThicknessPreviewDot.Fill = new SolidColorBrush(isHi ? Color.FromArgb(170, c.R, c.G, c.B) : c);
        bool isDark = (c.R * 0.299 + c.G * 0.587 + c.B * 0.114) < 80;
        if (PenThicknessPreviewWell != null)
            PenThicknessPreviewWell.Background = new SolidColorBrush(isDark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(30, 41, 59));

        Button[] btns = [PenSizeBtn0, PenSizeBtn1, PenSizeBtn2, PenSizeBtn3];
        TextBlock[] txts = [PenSizeTxt0, PenSizeTxt1, PenSizeTxt2, PenSizeTxt3];
        for (int i = 0; i < 4; i++)
        {
            if (txts[i] != null) txts[i].Text = $"{presets[i]:0}";
            if (btns[i] != null)
            {
                bool active = Math.Abs(val - presets[i]) < (isHi ? 3.5 : 1.5);
                btns[i].Background = active ? new SolidColorBrush(Color.FromRgb(235, 243, 255)) : new SolidColorBrush(Color.FromRgb(248, 250, 252));
                btns[i].Foreground = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            }
        }
    }

    private void PenSizePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int idx) && idx >= 0 && idx < 4)
        {
            double[] presets = BoardCanvas.CurrentTool == BoardTool.Highlighter ? HiSizePresets : PenSizePresets;
            ThicknessSlider.Value = presets[idx];
        }
    }

    private void ToolPen_Click(object sender, RoutedEventArgs e)
    {
        bool alreadyActive = BoardCanvas.CurrentTool == BoardTool.Pen;
        SelectTool(BoardTool.Pen);
        if (alreadyActive && PenPopover.Visibility != Visibility.Visible)
        {
            PenColorPicker.Configure("画笔颜色", BoardCanvas.PenColor, PenColorPresets, showPatterns: false);
            PenBrushPicker.Visibility = Visibility.Visible;
            PenBrushPicker.Configure(BoardCanvas.PenBrush, BoardCanvas.PenColor);
            PenThicknessCard.Visibility = Visibility.Visible;
            UpdatePenThicknessVisuals();
            OpenPopover(PenPopover, ToolPenBtn);
        }
        else
        {
            ClosePopovers();
        }
    }

    private void ToolHighlight_Click(object sender, RoutedEventArgs e)
    {
        bool alreadyActive = BoardCanvas.CurrentTool == BoardTool.Highlighter;
        SelectTool(BoardTool.Highlighter);
        if (alreadyActive && PenPopover.Visibility != Visibility.Visible)
        {
            PenColorPicker.Configure("荧光笔颜色", BoardCanvas.HighlighterColor, PenColorPresets, showPatterns: false);
            PenBrushPicker.Visibility = Visibility.Collapsed;
            PenThicknessCard.Visibility = Visibility.Visible;
            UpdatePenThicknessVisuals();
            OpenPopover(PenPopover, ToolHighlightBtn);
        }
        else
        {
            ClosePopovers();
        }
    }

    private void ToolEraser_Click(object sender, RoutedEventArgs e)
    {
        bool alreadyActive = BoardCanvas.CurrentTool == BoardTool.Eraser;
        SelectTool(BoardTool.Eraser);
        if (alreadyActive && BoardEraserPopover.Visibility != Visibility.Visible)
        {
            BoardEraserPopover.Configure(BoardCanvas.EraserRadius, "向右滑动清空本页  ››");
            OpenPopover(BoardEraserPopover, ToolEraserBtn);
        }
        else
        {
            ClosePopovers();
        }
    }

    private void ToolPan_Click(object sender, RoutedEventArgs e)
    {
        SelectTool(BoardTool.PanSelect);
        ClosePopovers();
    }

    private void ToolShape_Click(object sender, RoutedEventArgs e)
    {
        OpenPopover(ShapePopover, ToolShapeBtn);
    }

    private void ShapeLine_Click(object sender, RoutedEventArgs e) { SelectTool(BoardTool.Line); ClosePopovers(); }
    private void ShapeArrow_Click(object sender, RoutedEventArgs e) { SelectTool(BoardTool.Arrow); ClosePopovers(); }
    private void ShapeRect_Click(object sender, RoutedEventArgs e) { SelectTool(BoardTool.Rectangle); ClosePopovers(); }
    private void ShapeEllipse_Click(object sender, RoutedEventArgs e) { SelectTool(BoardTool.Ellipse); ClosePopovers(); }

    private void BoardBgBtn_Click(object sender, RoutedEventArgs e)
    {
        BgColorPicker.Configure("自定义白板背景色与底纹", BoardCanvas.Page.BackgroundColor, BoardBgPresets, showPatterns: true, BoardCanvas.Page.Pattern);
        OpenPopover(BgColorPicker, BoardBgBtn);
    }

    private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressInkSync || !IsInitialized || BoardCanvas == null || _settings == null) return;
        if (BoardCanvas.CurrentTool == BoardTool.Highlighter)
        {
            BoardCanvas.HighlighterThickness = e.NewValue;
            _settings.DefaultHighlighterThickness = e.NewValue;
        }
        else
        {
            BoardCanvas.PenThickness = e.NewValue;
            _settings.DefaultPenThickness = e.NewValue;
        }
        UpdatePenThicknessVisuals();
        _settings.SaveDebounced();
        CameraStage?.SyncInkFromSettings();
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => BoardCanvas.Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => BoardCanvas.Redo();
    private void ResetView_Click(object sender, RoutedEventArgs e) => BoardCanvas.ResetView();
    private void ToggleToolsMenu_Click(object sender, RoutedEventArgs e) => OpenPopover(ToolsPopover, ToolsMenuBtn);

    private void OpenPopover(FrameworkElement target, FrameworkElement anchor)
    {
        bool wasOpen = target.Visibility == Visibility.Visible;
        ClosePopovers();
        if (wasOpen) return;

        PopoverBackdrop.Visibility = Visibility.Visible;
        target.Visibility = Visibility.Visible;

        // Smart anchor: open above when toolbar is in bottom half, below when toolbar is placed at top!
        double popupW = target.Width > 0 ? target.Width : 280;
        Point anchorTopCenter = anchor.TranslatePoint(new Point(anchor.ActualWidth * 0.5, 0), RootGrid);
        Point anchorBotCenter = anchor.TranslatePoint(new Point(anchor.ActualWidth * 0.5, anchor.ActualHeight), RootGrid);
        double maxLeft = Math.Max(16, RootGrid.ActualWidth - popupW - 16);
        double left = Math.Clamp(anchorTopCenter.X - popupW * 0.5, 16, maxLeft);

        Canvas.SetLeft(target, left);
        if (anchorTopCenter.Y < RootGrid.ActualHeight * 0.45)
        {
            Canvas.SetBottom(target, double.NaN);
            Canvas.SetTop(target, Math.Max(56, anchorBotCenter.Y + 10));
        }
        else
        {
            Canvas.SetTop(target, double.NaN);
            Canvas.SetBottom(target, Math.Max(60, RootGrid.ActualHeight - anchorTopCenter.Y + 10));
        }

        target.Opacity = 0;
        target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)));
    }

    private void ClosePopovers()
    {
        _editingQuickSlotIndex = -1;
        PopoverBackdrop.Visibility = Visibility.Collapsed;
        PenPopover.Visibility = Visibility.Collapsed;
        BgColorPicker.Visibility = Visibility.Collapsed;
        BoardEraserPopover.Visibility = Visibility.Collapsed;
        ShapePopover.Visibility = Visibility.Collapsed;
        ToolsPopover.Visibility = Visibility.Collapsed;
        PageDrawer.Visibility = Visibility.Collapsed;
    }

    private void PopoverBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == PopoverBackdrop)
        {
            ClosePopovers();
        }
    }

    #endregion

    #region Multi-Page Whiteboard Management

    private void UpdatePageIndicator()
    {
        PageIndicatorBtn.Content = $"{_currentPageIndex + 1} / {_pages.Count}";
    }

    private void SwitchToPage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        _currentPageIndex = index;
        BoardCanvas.Page = _pages[index];
        OhiBoardDebugLogger.Log("BOARD", $"SwitchToPage index={index + 1}/{_pages.Count} strokes={_pages[index].Strokes.Count} images={_pages[index].Images.Count}");
        UpdatePageIndicator();
        _pluginManager?.NotifyPageChanged(index);
    }

    private void PrevPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex > 0) SwitchToPage(_currentPageIndex - 1);
    }

    private void NextPage_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex < _pages.Count - 1) SwitchToPage(_currentPageIndex + 1);
    }

    private void AddPage_Click(object sender, RoutedEventArgs e)
    {
        var cur = _pages[_currentPageIndex];
        var next = new BoardPage
        {
            BackgroundColor = cur.BackgroundColor,
            Pattern = cur.Pattern
        };
        _pages.Add(next);
        BumpDocumentRevision();
        SwitchToPage(_pages.Count - 1);
        ShowToast($"已新建第 {_pages.Count} 页白板");
    }

    private void TogglePageDrawer_Click(object sender, RoutedEventArgs e)
    {
        RebuildPageDrawer();
        OpenPopover(PageDrawer, PageIndicatorBtn);
    }

    private void AddPageFromDrawer_Click(object sender, RoutedEventArgs e)
    {
        AddPage_Click(sender, e);
        RebuildPageDrawer();
    }

    private void RebuildPageDrawer()
    {
        PageListPanel.Children.Clear();
        if (PageCountBadge != null) PageCountBadge.Text = $"共 {_pages.Count} 页";

        for (int i = 0; i < _pages.Count; i++)
        {
            int idx = i;
            var pg = _pages[i];
            bool isCurrent = i == _currentPageIndex;

            // Render crisp 16:9 live thumbnail of this page (background + pattern + pasted images + ink strokes!)
            BitmapSource thumbBmp = BoardCanvas.RenderPageThumbnail(pg, 192, 108);

            var card = new Border
            {
                Width = 166,
                Margin = new Thickness(4),
                CornerRadius = new CornerRadius(10),
                Background = isCurrent ? new SolidColorBrush(Color.FromRgb(239, 246, 255)) : new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = isCurrent ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(isCurrent ? 2 : 1),
                ClipToBounds = true,
                Cursor = Cursors.Hand
            };

            var stack = new StackPanel();

            // 16:9 Thumbnail Viewport
            var thumbHost = new Grid { Height = 92, ClipToBounds = true };
            var img = new Image
            {
                Source = thumbBmp,
                Stretch = Stretch.UniformToFill
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);
            thumbHost.Children.Add(img);

            // Top-left page number pill on thumbnail
            var numPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6, 6, 0, 0),
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(5),
                Background = isCurrent
                    ? new SolidColorBrush(Color.FromArgb(230, 37, 99, 235))
                    : new SolidColorBrush(Color.FromArgb(180, 15, 23, 42)),
                Child = new TextBlock
                {
                    Text = $"P{i + 1}",
                    Foreground = Brushes.White,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold
                }
            };
            thumbHost.Children.Add(numPill);
            stack.Children.Add(thumbHost);

            // Card Footer: Label + Duplicate & Delete mini actions
            var footer = new Grid { Margin = new Thickness(7, 4, 5, 4) };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var meta = new TextBlock
            {
                Text = $"第 {i + 1} 页 · {pg.Strokes.Count}笔",
                Foreground = isCurrent ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                FontSize = 10.5,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(meta, 0);
            footer.Children.Add(meta);

            var actionPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var dupBtn = new Button
            {
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                MinWidth = 22,
                Height = 22,
                Padding = new Thickness(3),
                ToolTip = "复制此页",
                Content = new LucideIcon { Kind = "Copy", Width = 12, Height = 12 }
            };
            dupBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                DuplicatePage(idx);
                RebuildPageDrawer();
            };
            actionPanel.Children.Add(dupBtn);

            if (_pages.Count > 1)
            {
                var delBtn = new Button
                {
                    Style = (Style)Application.Current.FindResource("DangerPillButtonStyle"),
                    MinWidth = 22,
                    Height = 22,
                    Padding = new Thickness(3),
                    Margin = new Thickness(2, 0, 0, 0),
                    ToolTip = "删除此页",
                    Content = new LucideIcon { Kind = "Trash2", Width = 12, Height = 12 }
                };
                delBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    _pages.RemoveAt(idx);
                    BumpDocumentRevision();
                    if (_currentPageIndex >= _pages.Count) _currentPageIndex = _pages.Count - 1;
                    SwitchToPage(_currentPageIndex);
                    RebuildPageDrawer();
                };
                actionPanel.Children.Add(delBtn);
            }

            Grid.SetColumn(actionPanel, 1);
            footer.Children.Add(actionPanel);
            stack.Children.Add(footer);

            card.Child = stack;
            card.MouseLeftButtonUp += (_, _) =>
            {
                SwitchToPage(idx);
                ClosePopovers();
            };

            PageListPanel.Children.Add(card);
        }
    }

    private void DuplicatePage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        var src = _pages[index];
        var copy = new BoardPage
        {
            BackgroundColor = src.BackgroundColor,
            Pattern = src.Pattern,
            OffsetX = src.OffsetX,
            OffsetY = src.OffsetY,
            Zoom = src.Zoom
        };
        foreach (var img in src.Images)
        {
            copy.Images.Add(new BoardImageItem(img.Image, img.X, img.Y, img.Width, img.Height)
            {
                RotationDegrees = img.RotationDegrees,
                IsAboveStrokes = img.IsAboveStrokes
            });
        }
        foreach (var s in src.Strokes)
        {
            var ns = new StrokeItem
            {
                Color = s.Color,
                BaseThickness = s.BaseThickness,
                IsHighlighter = s.IsHighlighter,
                ShapeKind = s.ShapeKind,
                Brush = s.Brush,
                TextureSeed = s.TextureSeed
            };
            ns.Points.AddRange(s.Points);
            ns.RecomputeBounds();
            copy.Strokes.Add(ns);
        }
        _pages.Insert(index + 1, copy);
        BumpDocumentRevision();
        SwitchToPage(index + 1);
        ShowToast($"已复制为第 {index + 2} 页");
    }

    #endregion

}
