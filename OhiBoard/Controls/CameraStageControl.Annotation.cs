using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public partial class CameraStageControl
{
    #region Camera Whiteboard Annotation Tools & Anchored Popovers

    private void SelectCamTool(BoardTool tool, bool annotate)
    {
        ResetTouchGestureState();
        _isAnnotating = annotate;
        CamInkCanvas.IsHitTestVisible = annotate;
        if (annotate)
        {
            CamInkCanvas.CurrentTool = tool;
        }
        CamPenBtn.IsChecked = annotate && tool == BoardTool.Pen;
        CamHighlightBtn.IsChecked = annotate && tool == BoardTool.Highlighter;
        CamEraserBtn.IsChecked = annotate && tool == BoardTool.Eraser;
        CamPanBtn.IsChecked = !annotate;
        CamPenColorDot.Fill = new SolidColorBrush(CamInkCanvas.PenColor);
        if (CamHighlightColorDot != null) CamHighlightColorDot.Fill = new SolidColorBrush(CamInkCanvas.HighlighterColor);
        RebuildCamQuickColors();
    }

    private void ApplyCamHighlighterColor(Color c)
    {
        CamInkCanvas.HighlighterColor = c;
        if (CamHighlightColorDot != null) CamHighlightColorDot.Fill = new SolidColorBrush(c);
        Settings.DefaultHighlighterColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        Settings.SaveDebounced();
        InkPreferencesChanged?.Invoke();
    }

    private void ApplyCamPenColor(Color c, bool recordRecent)
    {
        CamInkCanvas.PenColor = c;
        CamPenColorDot.Fill = new SolidColorBrush(c);
        Settings.DefaultPenColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        if (recordRecent)
        {
            // Zero-duplicate rule: if the chosen color already exists in the 3 quick slots,
            // switch directly to that existing slot without creating a duplicate!
            int existingIdx = _recentCamColors.FindIndex(x => x.R == c.R && x.G == c.G && x.B == c.B);
            if (existingIdx >= 0)
            {
                if (_editingCamQuickSlotIndex >= 0)
                {
                    _editingCamQuickSlotIndex = existingIdx;
                }
            }
            else if (_editingCamQuickSlotIndex >= 0 && _editingCamQuickSlotIndex < _recentCamColors.Count)
            {
                _recentCamColors[_editingCamQuickSlotIndex] = c;
            }
            else
            {
                _recentCamColors.Insert(0, c);
                while (_recentCamColors.Count > 3) _recentCamColors.RemoveAt(_recentCamColors.Count - 1);
            }
            Settings.RecentPenColors = _recentCamColors.Select(x => $"#{x.R:X2}{x.G:X2}{x.B:X2}").ToList();
        }
        Settings.SaveDebounced();
        RebuildCamQuickColors();
        InkPreferencesChanged?.Invoke();
    }

    private void RebuildCamQuickColors()
    {
        if (CamQuickColorBar == null) return;
        CamQuickColorBar.Children.Clear();
        Color active = CamInkCanvas.PenColor;

        for (int i = 0; i < _recentCamColors.Count; i++)
        {
            int slotIdx = i;
            Color col = _recentCamColors[i];
            bool isSelected = _isAnnotating && CamInkCanvas.CurrentTool == BoardTool.Pen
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
                    if (CamPenPopover.Visibility == Visibility.Visible && _editingCamQuickSlotIndex == slotIdx)
                    {
                        CloseCamPopovers();
                    }
                    else
                    {
                        // Color-only popover when tapping an already-selected quick color dot!
                        CamPenColorPicker.Configure($"切换快捷颜色 #{slotIdx + 1}", col, CamColorPresets, showPatterns: false);
                        CamBrushPicker.Visibility = Visibility.Collapsed;
                        CamThicknessCard.Visibility = Visibility.Collapsed;
                        OpenCamPopover(CamPenPopover, outer);
                        _editingCamQuickSlotIndex = slotIdx;
                    }
                    return;
                }

                if (!_isAnnotating || CamInkCanvas.CurrentTool != BoardTool.Pen)
                {
                    SelectCamTool(BoardTool.Pen, annotate: true);
                }
                ApplyCamPenColor(col, recordRecent: false);
                CloseCamPopovers();
            };
            CamQuickColorBar.Children.Add(outer);
        }
    }

    private static readonly double[] CamPenSizePresets = [3, 6, 11, 18];
    private static readonly double[] CamHiSizePresets = [14, 24, 36, 48];

    private void UpdateCamThicknessVisuals()
    {
        if (CamThicknessSlider == null || CamThicknessLabel == null || CamThicknessPreviewDot == null) return;
        bool isHi = CamInkCanvas.CurrentTool == BoardTool.Highlighter;
        double val = isHi ? CamInkCanvas.HighlighterThickness : CamInkCanvas.PenThickness;
        double[] presets = isHi ? CamHiSizePresets : CamPenSizePresets;

        _suppressInkSync = true;
        CamThicknessSlider.Minimum = isHi ? 10 : 1;
        CamThicknessSlider.Maximum = isHi ? 50 : 28;
        CamThicknessSlider.Value = Math.Clamp(val, CamThicknessSlider.Minimum, CamThicknessSlider.Maximum);
        _suppressInkSync = false;

        if (CamThicknessTitle != null) CamThicknessTitle.Text = isHi ? "荧光笔宽度" : "画笔粗细";
        CamThicknessLabel.Text = $"{val:0} px";

        double previewD = isHi
            ? Math.Clamp(8.0 + (val - 10.0) / 40.0 * 22.0, 8, 30)
            : Math.Clamp(3.0 + (val - 1.0) / 27.0 * 25.0, 3, 28);
        CamThicknessPreviewDot.Width = previewD;
        CamThicknessPreviewDot.Height = previewD;
        Color c = isHi ? CamInkCanvas.HighlighterColor : CamInkCanvas.PenColor;
        CamThicknessPreviewDot.Fill = new SolidColorBrush(isHi ? Color.FromArgb(170, c.R, c.G, c.B) : c);
        bool isDark = (c.R * 0.299 + c.G * 0.587 + c.B * 0.114) < 80;
        if (CamThicknessPreviewWell != null)
            CamThicknessPreviewWell.Background = new SolidColorBrush(isDark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(30, 41, 59));

        Button[] btns = [CamSizeBtn0, CamSizeBtn1, CamSizeBtn2, CamSizeBtn3];
        TextBlock[] txts = [CamSizeTxt0, CamSizeTxt1, CamSizeTxt2, CamSizeTxt3];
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

    private void CamSizePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int idx) && idx >= 0 && idx < 4)
        {
            double[] presets = CamInkCanvas.CurrentTool == BoardTool.Highlighter ? CamHiSizePresets : CamPenSizePresets;
            CamThicknessSlider.Value = presets[idx];
        }
    }

    private void CamPen_Click(object sender, RoutedEventArgs e)
    {
        bool already = _isAnnotating && CamInkCanvas.CurrentTool == BoardTool.Pen;
        SelectCamTool(BoardTool.Pen, annotate: true);
        if (already && CamPenPopover.Visibility != Visibility.Visible)
        {
            CamPenColorPicker.Configure("画笔颜色", CamInkCanvas.PenColor, CamColorPresets, showPatterns: false);
            CamBrushPicker.Visibility = Visibility.Visible;
            CamBrushPicker.Configure(CamInkCanvas.PenBrush, CamInkCanvas.PenColor);
            CamThicknessCard.Visibility = Visibility.Visible;
            UpdateCamThicknessVisuals();
            OpenCamPopover(CamPenPopover, CamPenBtn);
        }
        else
        {
            CloseCamPopovers();
        }
    }

    private void CamHighlight_Click(object sender, RoutedEventArgs e)
    {
        bool already = _isAnnotating && CamInkCanvas.CurrentTool == BoardTool.Highlighter;
        SelectCamTool(BoardTool.Highlighter, annotate: true);
        if (already && CamPenPopover.Visibility != Visibility.Visible)
        {
            CamPenColorPicker.Configure("荧光笔颜色", CamInkCanvas.HighlighterColor, CamColorPresets, showPatterns: false);
            CamBrushPicker.Visibility = Visibility.Collapsed;
            CamThicknessCard.Visibility = Visibility.Visible;
            UpdateCamThicknessVisuals();
            OpenCamPopover(CamPenPopover, CamHighlightBtn);
        }
        else
        {
            CloseCamPopovers();
        }
    }

    private void CamEraser_Click(object sender, RoutedEventArgs e)
    {
        bool already = _isAnnotating && CamInkCanvas.CurrentTool == BoardTool.Eraser;
        SelectCamTool(BoardTool.Eraser, annotate: true);
        if (already && CamEraserPopover.Visibility != Visibility.Visible)
        {
            CamEraserPopover.Configure(CamInkCanvas.EraserRadius, "向右滑动清空批注  ››");
            OpenCamPopover(CamEraserPopover, CamEraserBtn);
        }
        else
        {
            CloseCamPopovers();
        }
    }

    private void CamPan_Click(object sender, RoutedEventArgs e)
    {
        SelectCamTool(BoardTool.PanSelect, annotate: false);
        CloseCamPopovers();
    }

    private void CamUndo_Click(object sender, RoutedEventArgs e) => CamInkCanvas.Undo();
    private void CamRedo_Click(object sender, RoutedEventArgs e) => CamInkCanvas.Redo();

    private void CamThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressInkSync || !IsInitialized || CamInkCanvas == null || CamThicknessLabel == null) return;
        if (CamInkCanvas.CurrentTool == BoardTool.Highlighter)
        {
            CamInkCanvas.HighlighterThickness = e.NewValue;
            Settings.DefaultHighlighterThickness = e.NewValue;
        }
        else
        {
            CamInkCanvas.PenThickness = e.NewValue;
            Settings.DefaultPenThickness = e.NewValue;
        }
        UpdateCamThicknessVisuals();
        Settings.SaveDebounced();
        InkPreferencesChanged?.Invoke();
    }

    private void OpenCamPopover(FrameworkElement target, FrameworkElement anchor)
    {
        bool wasOpen = target.Visibility == Visibility.Visible && CamPopoverBackdrop.Visibility == Visibility.Visible;
        CloseCamPopovers();
        if (wasOpen) return;

        CamPopoverBackdrop.Visibility = Visibility.Visible;
        target.Visibility = Visibility.Visible;

        double popupW = target.Width > 0 ? target.Width : 280;
        Point anchorTopCenter = anchor.TranslatePoint(new Point(anchor.ActualWidth * 0.5, 0), CamRootGrid);
        Point anchorBotCenter = anchor.TranslatePoint(new Point(anchor.ActualWidth * 0.5, anchor.ActualHeight), CamRootGrid);
        double maxLeft = Math.Max(16, CamRootGrid.ActualWidth - popupW - 16);
        double left = Math.Clamp(anchorTopCenter.X - popupW * 0.5, 16, maxLeft);

        Canvas.SetLeft(target, left);
        if (anchorTopCenter.Y < CamRootGrid.ActualHeight * 0.45)
        {
            Canvas.SetBottom(target, double.NaN);
            Canvas.SetTop(target, Math.Max(56, anchorBotCenter.Y + 10));
        }
        else
        {
            Canvas.SetTop(target, double.NaN);
            Canvas.SetBottom(target, Math.Max(60, CamRootGrid.ActualHeight - anchorTopCenter.Y + 10));
        }
        target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(130)));
    }

    private void CloseCamPopovers()
    {
        _editingCamQuickSlotIndex = -1;
        CamPopoverBackdrop.Visibility = Visibility.Collapsed;
        CamPenPopover.Visibility = Visibility.Collapsed;
        CamEraserPopover.Visibility = Visibility.Collapsed;
        CamRotatePopover.Visibility = Visibility.Collapsed;
        CamAlbumPopup.Visibility = Visibility.Collapsed;
        CameraAdjustPopup.Visibility = Visibility.Collapsed;
    }

    private void CamPopoverBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == CamPopoverBackdrop)
        {
            CloseCamPopovers();
        }
    }

    #endregion
}
