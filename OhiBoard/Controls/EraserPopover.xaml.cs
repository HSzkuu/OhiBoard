using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace OhiBoard.Controls;

public partial class EraserPopover : UserControl
{
    private bool _suppress;
    private bool _dragging;
    private double _dragStartX;
    private double _thumbStartX;

    public event Action<double>? RadiusChanged;
    public event Action? SlideClearConfirmed;

    public EraserPopover()
    {
        InitializeComponent();
    }

    public void Configure(double currentRadius, string clearHint = "向右滑动清屏  ››")
    {
        _suppress = true;
        SizeSlider.Value = Math.Clamp(currentRadius, SizeSlider.Minimum, SizeSlider.Maximum);
        UpdateSizePreview(SizeSlider.Value);
        SlideHintText.Text = clearHint;
        ResetSliderVisual(animate: false);
        _suppress = false;
    }

    private void UpdateSizePreview(double radius)
    {
        if (SizeValText == null || SizePreviewDot == null) return;
        SizeValText.Text = $"{radius:0} px";
        double previewD = Math.Clamp(6.0 + (radius - 10.0) / 80.0 * 36.0, 8, 42);
        SizePreviewDot.Width = previewD;
        SizePreviewDot.Height = previewD;

        HighlightPreset(PresetSmallBtn, Math.Abs(radius - 16) < 4);
        HighlightPreset(PresetMedBtn, Math.Abs(radius - 28) < 6);
        HighlightPreset(PresetLargeBtn, Math.Abs(radius - 48) < 8);
        HighlightPreset(PresetXlBtn, Math.Abs(radius - 72) < 12);
    }

    private static void HighlightPreset(Button? btn, bool active)
    {
        if (btn == null) return;
        btn.Background = active
            ? new SolidColorBrush(Color.FromRgb(235, 243, 255))
            : new SolidColorBrush(Color.FromRgb(248, 250, 252));
        btn.Foreground = active
            ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
            : new SolidColorBrush(Color.FromRgb(51, 65, 85));
    }

    private void SizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SizeValText == null) return;
        UpdateSizePreview(e.NewValue);
        if (!_suppress) RadiusChanged?.Invoke(e.NewValue);
    }

    private void PresetSmall_Click(object sender, RoutedEventArgs e) => SizeSlider.Value = 16;
    private void PresetMed_Click(object sender, RoutedEventArgs e) => SizeSlider.Value = 28;
    private void PresetLarge_Click(object sender, RoutedEventArgs e) => SizeSlider.Value = 48;
    private void PresetXl_Click(object sender, RoutedEventArgs e) => SizeSlider.Value = 72;

    #region Slide-to-Clear Gesture (Touch + Mouse)

    private double MaxThumbTravel => Math.Max(40, SlideTrack.ActualWidth - SlideThumb.Width - 8);

    private void BeginSlide(double x)
    {
        ThumbTransform.BeginAnimation(TranslateTransform.XProperty, null);
        _dragging = true;
        _dragStartX = x;
        _thumbStartX = ThumbTransform.X;
    }

    private void UpdateSlide(double x)
    {
        if (!_dragging) return;
        double maxTravel = MaxThumbTravel;
        double nx = Math.Clamp(_thumbStartX + (x - _dragStartX), 0, maxTravel);
        ThumbTransform.X = nx;
        SlideFill.Width = nx + SlideThumb.Width + 6;

        double ratio = nx / maxTravel;
        SlideHintText.Text = ratio >= 0.82 ? "松手立即清屏" : "向右滑动清屏  ››";
        SlideHintText.Foreground = ratio >= 0.82
            ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
            : new SolidColorBrush(Color.FromRgb(100, 116, 139));
    }

    private void EndSlide()
    {
        if (!_dragging) return;
        _dragging = false;
        double ratio = ThumbTransform.X / MaxThumbTravel;
        if (ratio >= 0.82)
        {
            ResetSliderVisual(animate: false);
            SlideClearConfirmed?.Invoke();
        }
        else
        {
            ResetSliderVisual(animate: true);
        }
    }

    private void ResetSliderVisual(bool animate)
    {
        SlideHintText.Text = "向右滑动清屏  ››";
        SlideHintText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        if (animate && ThumbTransform.X > 1)
        {
            double from = ThumbTransform.X;
            var anim = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            anim.Completed += (_, _) =>
            {
                ThumbTransform.X = 0;
                SlideFill.Width = 36;
            };
            ThumbTransform.BeginAnimation(TranslateTransform.XProperty, anim);
            SlideFill.Width = 36;
        }
        else
        {
            ThumbTransform.BeginAnimation(TranslateTransform.XProperty, null);
            ThumbTransform.X = 0;
            SlideFill.Width = 36;
        }
    }

    private void SlideTrack_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        BeginSlide(e.GetPosition(SlideTrack).X);
        SlideTrack.CaptureMouse();
        e.Handled = true;
    }

    private void SlideTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_dragging) return;
        UpdateSlide(e.GetPosition(SlideTrack).X);
        e.Handled = true;
    }

    private void SlideTrack_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        SlideTrack.ReleaseMouseCapture();
        EndSlide();
        e.Handled = true;
    }

    private void SlideTrack_TouchDown(object sender, TouchEventArgs e)
    {
        BeginSlide(e.GetTouchPoint(SlideTrack).Position.X);
        SlideTrack.CaptureTouch(e.TouchDevice);
        e.Handled = true;
    }

    private void SlideTrack_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_dragging) return;
        UpdateSlide(e.GetTouchPoint(SlideTrack).Position.X);
        e.Handled = true;
    }

    private void SlideTrack_TouchUp(object sender, TouchEventArgs e)
    {
        SlideTrack.ReleaseTouchCapture(e.TouchDevice);
        EndSlide();
        e.Handled = true;
    }

    #endregion
}
