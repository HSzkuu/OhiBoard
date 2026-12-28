using System.Diagnostics;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using OhiBoard.Models;

namespace OhiBoard.Controls;

public partial class ClassroomWidgetsOverlay : UserControl
{
    // Timer state
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _timerIsCountdown = true;
    private bool _timerRunning;
    private double _timerRemainingSec = 300;
    private double _timerPresetSec = 300;
    private DateTime _timerLastTickUtc;

    // Random Picker state
    private readonly DispatcherTimer _rollTimer = new() { Interval = TimeSpan.FromMilliseconds(55) };
    private readonly Random _rng = new();
    private List<string> _rosterNames = new();
    private readonly HashSet<string> _pickedHistory = new();
    private int _rollStepsLeft;

    // Generic widget dragging (touch + mouse)
    private FrameworkElement? _dragTarget;
    private Point _dragStartOnCanvas;
    private double _dragOrigLeft;
    private double _dragOrigTop;

    public event Action<string>? ToastMessage;

    public ClassroomWidgetsOverlay()
    {
        InitializeComponent();
        _timer.Tick += Timer_Tick;
        _rollTimer.Tick += RollTimer_Tick;
        Loaded += (_, _) => BuildRulerTicks();
        LoadRosterIfExists();
    }

    public void ToggleTimer()
    {
        if (TimerWidget.Visibility == Visibility.Visible)
        {
            CloseTimer();
        }
        else
        {
            TimerWidget.Visibility = Visibility.Visible;
            UpdateTimerDisplay();
        }
    }

    public void TogglePicker()
    {
        if (PickerWidget.Visibility == Visibility.Visible)
        {
            PickerWidget.Visibility = Visibility.Collapsed;
            _rollTimer.Stop();
        }
        else
        {
            LoadRosterIfExists();
            PickerWidget.Visibility = Visibility.Visible;
            UpdatePoolInfo();
        }
    }

    public void ToggleRuler()
    {
        if (RulerWidget.Visibility == Visibility.Visible)
        {
            RulerWidget.Visibility = Visibility.Collapsed;
        }
        else
        {
            RulerWidget.Visibility = Visibility.Visible;
            BuildRulerTicks();
        }
    }

    #region Timer Logic

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (!_timerRunning) return;
        DateTime now = DateTime.UtcNow;
        double dt = (now - _timerLastTickUtc).TotalSeconds;
        _timerLastTickUtc = now;

        if (_timerIsCountdown)
        {
            _timerRemainingSec = Math.Max(0, _timerRemainingSec - dt);
            UpdateTimerDisplay();
            if (_timerRemainingSec <= 0.01)
            {
                _timerRunning = false;
                _timer.Stop();
                TimerStartBtn.Content = "开始";
                TimerDisplay.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                try { SystemSounds.Exclamation.Play(); } catch { }
                ToastMessage?.Invoke("倒计时结束！");
            }
        }
        else
        {
            _timerRemainingSec += dt;
            UpdateTimerDisplay();
        }
    }

    private void UpdateTimerDisplay()
    {
        int totalSec = (int)Math.Ceiling(_timerRemainingSec);
        if (!_timerIsCountdown) totalSec = (int)Math.Floor(_timerRemainingSec);
        int mins = totalSec / 60;
        int secs = totalSec % 60;
        TimerDisplay.Text = $"{mins:00}:{secs:00}";
        TimerDisplay.Foreground = (_timerIsCountdown && _timerRemainingSec <= 10 && _timerRemainingSec > 0)
            ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
            : new SolidColorBrush(Color.FromRgb(15, 23, 42));
    }

    private void ToggleTimerMode_Click(object sender, MouseButtonEventArgs e)
    {
        _timerRunning = false;
        _timer.Stop();
        TimerStartBtn.Content = "开始";
        _timerIsCountdown = !_timerIsCountdown;
        TimerModeText.Text = _timerIsCountdown ? "倒计时" : "正计时";
        _timerRemainingSec = _timerIsCountdown ? _timerPresetSec : 0;
        UpdateTimerDisplay();
    }

    private void TimerPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && double.TryParse(b.Tag?.ToString(), out double sec))
        {
            _timerIsCountdown = true;
            TimerModeText.Text = "倒计时";
            _timerPresetSec = sec;
            _timerRemainingSec = sec;
            UpdateTimerDisplay();
        }
    }

    private void TimerAdd30_Click(object sender, RoutedEventArgs e)
    {
        _timerRemainingSec += 30;
        if (_timerIsCountdown) _timerPresetSec = Math.Max(_timerPresetSec, _timerRemainingSec);
        UpdateTimerDisplay();
    }

    private void TimerStartPause_Click(object sender, RoutedEventArgs e)
    {
        if (_timerRunning)
        {
            _timerRunning = false;
            _timer.Stop();
            TimerStartBtn.Content = "继续";
        }
        else
        {
            if (_timerIsCountdown && _timerRemainingSec <= 0.1) _timerRemainingSec = _timerPresetSec;
            _timerLastTickUtc = DateTime.UtcNow;
            _timerRunning = true;
            _timer.Start();
            TimerStartBtn.Content = "暂停";
        }
    }

    private void TimerReset_Click(object sender, RoutedEventArgs e)
    {
        _timerRunning = false;
        _timer.Stop();
        TimerStartBtn.Content = "开始";
        _timerRemainingSec = _timerIsCountdown ? _timerPresetSec : 0;
        UpdateTimerDisplay();
    }

    private void CloseTimer_Click(object sender, RoutedEventArgs e) => CloseTimer();

    private void CloseTimer()
    {
        _timerRunning = false;
        _timer.Stop();
        TimerStartBtn.Content = "开始";
        TimerWidget.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Random Picker Logic

    private static string RosterPath => System.IO.Path.Combine(AppSettings.ConfigDir, "roster.txt");

    private void LoadRosterIfExists()
    {
        _rosterNames.Clear();
        try
        {
            if (File.Exists(RosterPath))
            {
                foreach (string line in File.ReadAllLines(RosterPath))
                {
                    string s = line.Trim();
                    if (!string.IsNullOrEmpty(s) && !s.StartsWith('#') && !s.StartsWith(';'))
                    {
                        _rosterNames.Add(s);
                    }
                }
            }
        }
        catch { }
    }

    private List<string> GetFullPool()
    {
        if (_rosterNames.Count > 0) return _rosterNames;
        int max = 50;
        if (int.TryParse(PickerMaxBox.Text.Trim(), out int parsed)) max = Math.Clamp(parsed, 1, 500);
        var list = new List<string>(max);
        for (int i = 1; i <= max; i++) list.Add($"{i} 号");
        return list;
    }

    private List<string> GetAvailableCandidates()
    {
        var all = GetFullPool();
        if (PickerNoRepeatCheck.IsChecked != true) return all;
        var avail = all.Where(x => !_pickedHistory.Contains(x)).ToList();
        if (avail.Count == 0)
        {
            _pickedHistory.Clear();
            return all;
        }
        return avail;
    }

    private void UpdatePoolInfo()
    {
        var all = GetFullPool();
        int left = PickerNoRepeatCheck.IsChecked == true ? all.Count(x => !_pickedHistory.Contains(x)) : all.Count;
        string mode = _rosterNames.Count > 0 ? "名单" : "学号";
        PickerPoolInfo.Text = $"({mode} 剩{left}/{all.Count})";
    }

    private void PickerRoll_Click(object sender, RoutedEventArgs e)
    {
        if (_rollTimer.IsEnabled) return;
        LoadRosterIfExists();
        var candidates = GetAvailableCandidates();
        if (candidates.Count == 0) return;

        _rollStepsLeft = 14;
        PickerRollBtn.IsEnabled = false;
        PickerResultText.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        _rollTimer.Start();
    }

    private void RollTimer_Tick(object? sender, EventArgs e)
    {
        var candidates = GetAvailableCandidates();
        if (candidates.Count == 0)
        {
            _rollTimer.Stop();
            PickerRollBtn.IsEnabled = true;
            return;
        }

        string pick = candidates[_rng.Next(candidates.Count)];
        PickerResultText.Text = pick;
        _rollStepsLeft--;

        if (_rollStepsLeft <= 0)
        {
            _rollTimer.Stop();
            PickerRollBtn.IsEnabled = true;
            PickerResultText.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            if (PickerNoRepeatCheck.IsChecked == true)
            {
                _pickedHistory.Add(pick);
            }
            UpdatePoolInfo();
            try { SystemSounds.Asterisk.Play(); } catch { }
        }
    }

    private void PickerResetPool_Click(object sender, RoutedEventArgs e)
    {
        _pickedHistory.Clear();
        PickerResultText.Text = "已重置";
        UpdatePoolInfo();
    }

    private void OpenRosterFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(RosterPath))
            {
                File.WriteAllText(RosterPath, "# 每行填写一个学生姓名，保存后自动生效（清空则恢复按学号抽取）\r\n");
            }
            Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = $"\"{RosterPath}\"", UseShellExecute = true });
            ToastMessage?.Invoke("已打开班级名单 roster.txt，填写保存后即可按姓名抽取");
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("打开名单失败: " + ex.Message);
        }
    }

    private void ClosePicker_Click(object sender, RoutedEventArgs e)
    {
        _rollTimer.Stop();
        PickerWidget.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Interactive Touch Ruler

    private void BuildRulerTicks()
    {
        if (RulerTicksCanvas == null) return;
        RulerTicksCanvas.Children.Clear();

        double startX = 18;
        double pxPerCm = 32.0; // 15 cm * 32px = 480px inside 520px ruler
        var majorBrush = new SolidColorBrush(Color.FromRgb(30, 41, 59));
        var minorBrush = new SolidColorBrush(Color.FromRgb(100, 116, 139));
        majorBrush.Freeze();
        minorBrush.Freeze();

        for (int mm = 0; mm <= 150; mm++)
        {
            double x = startX + mm * (pxPerCm / 10.0);
            bool isCm = mm % 10 == 0;
            bool isHalf = mm % 5 == 0 && !isCm;
            double h = isCm ? 20 : (isHalf ? 13 : 8);

            var tick = new Line
            {
                X1 = x, Y1 = 0, X2 = x, Y2 = h,
                Stroke = isCm ? majorBrush : minorBrush,
                StrokeThickness = isCm ? 1.4 : 0.9
            };
            RulerTicksCanvas.Children.Add(tick);

            if (isCm)
            {
                var lbl = new TextBlock
                {
                    Text = (mm / 10).ToString(),
                    Foreground = majorBrush,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold
                };
                Canvas.SetLeft(lbl, x - (mm >= 100 ? 6 : 3));
                Canvas.SetTop(lbl, 21);
                RulerTicksCanvas.Children.Add(lbl);
            }
        }
    }

    private void RulerRotateLeft_Click(object sender, RoutedEventArgs e)
    {
        RulerRotate.Angle = (RulerRotate.Angle - 15) % 360;
        RulerAngleBtn.Content = $"{RulerRotate.Angle:0}°";
    }

    private void RulerRotateRight_Click(object sender, RoutedEventArgs e)
    {
        RulerRotate.Angle = (RulerRotate.Angle + 15) % 360;
        RulerAngleBtn.Content = $"{RulerRotate.Angle:0}°";
    }

    private void RulerResetAngle_Click(object sender, RoutedEventArgs e)
    {
        RulerRotate.Angle = 0;
        RulerAngleBtn.Content = "0°";
    }

    private void CloseRuler_Click(object sender, RoutedEventArgs e) => RulerWidget.Visibility = Visibility.Collapsed;

    #endregion

    #region Shared Smooth Widget Dragging (Touch + Mouse)

    private FrameworkElement? ResolveWidgetRoot(object sender)
    {
        if (sender == TimerDragBar) return TimerWidget;
        if (sender == PickerDragBar) return PickerWidget;
        if (sender == RulerWidget) return RulerWidget;
        return null;
    }

    private void BeginDrag(FrameworkElement widget, Point ptOnCanvas)
    {
        _dragTarget = widget;
        _dragStartOnCanvas = ptOnCanvas;
        _dragOrigLeft = Canvas.GetLeft(widget);
        _dragOrigTop = Canvas.GetTop(widget);
        if (double.IsNaN(_dragOrigLeft)) _dragOrigLeft = 40;
        if (double.IsNaN(_dragOrigTop)) _dragOrigTop = 40;
    }

    private void MoveDrag(Point ptOnCanvas)
    {
        if (_dragTarget == null) return;
        double maxL = Math.Max(0, ActualWidth - _dragTarget.ActualWidth);
        double maxT = Math.Max(0, ActualHeight - _dragTarget.ActualHeight);
        Canvas.SetLeft(_dragTarget, Math.Clamp(_dragOrigLeft + (ptOnCanvas.X - _dragStartOnCanvas.X), 0, maxL));
        Canvas.SetTop(_dragTarget, Math.Clamp(_dragOrigTop + (ptOnCanvas.Y - _dragStartOnCanvas.Y), 0, maxT));
    }

    private void Drag_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null || e.OriginalSource is Button) return;
        var w = ResolveWidgetRoot(sender);
        if (w == null) return;
        BeginDrag(w, e.GetPosition(WidgetCanvas));
        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void Drag_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || _dragTarget == null) return;
        MoveDrag(e.GetPosition(WidgetCanvas));
        e.Handled = true;
    }

    private void Drag_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _dragTarget = null;
        ((UIElement)sender).ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Drag_TouchDown(object sender, TouchEventArgs e)
    {
        var w = ResolveWidgetRoot(sender);
        if (w == null) return;
        BeginDrag(w, e.GetTouchPoint(WidgetCanvas).Position);
        ((UIElement)sender).CaptureTouch(e.TouchDevice);
        e.Handled = true;
    }

    private void Drag_TouchMove(object sender, TouchEventArgs e)
    {
        if (_dragTarget == null) return;
        MoveDrag(e.GetTouchPoint(WidgetCanvas).Position);
        e.Handled = true;
    }

    private void Drag_TouchUp(object sender, TouchEventArgs e)
    {
        _dragTarget = null;
        ((UIElement)sender).ReleaseTouchCapture(e.TouchDevice);
        e.Handled = true;
    }

    #endregion
}
