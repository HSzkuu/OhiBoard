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
using OhiBoard.Services;

namespace OhiBoard;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly List<BoardPage> _pages = new();
    private int _currentPageIndex = 0;

    private readonly SunplusUvcMonitor _uvcMonitor = new();
    private readonly ClassIslandBridge _ciBridge = new();
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private bool _cameraVisible = false;
    private bool _cameraDocked = false;
    private bool _lastCameraFromRight = true;
    private bool _isFullscreen = true;
    private bool _suppressInkSync;
    private int _editingQuickSlotIndex = -1;
    private string? _currentDocumentPath;

    // Bottom edge-swipe gesture tracking (right edge is now a click-only button!)
    private Point? _bottomEdgeStart;

    private static readonly string[] BoardBgPresets =
    [
        "#1B4332", "#14362B", "#14181F", "#16243E",
        "#FFFFFF", "#F8F6F0", "#ECEFF4", "#FEF9C3"
    ];

    private static readonly string[] PenColorPresets =
    [
        "#FFFFFF", "#EF4444", "#2563EB", "#FACC15",
        "#22C55E", "#111827", "#F97316", "#A855F7"
    ];

    // 3 quick / recent colors shown to the left of the Pen button (seeded with White, Red, Blue)
    private readonly List<Color> _recentPenColors =
    [
        (Color)ColorConverter.ConvertFromString("#FFFFFF"),
        (Color)ColorConverter.ConvertFromString("#EF4444"),
        (Color)ColorConverter.ConvertFromString("#2563EB")
    ];

    public MainWindow()
    {
        _settings = AppSettings.Load();
        // Default configuration takes precedence on fresh startup:
        // White pen (#FFFFFF), thickness 6, Monoline brush, 16px eraser, White/Red/Blue quick colors!
        // (Loading a .ohib document restores the document's saved configuration.)
        ApplyFreshStartupInkDefaults(_settings);

        _suppressInkSync = true;
        InitializeComponent();
        _suppressInkSync = false;

        _cameraDocked = _settings.CameraDockedMode;
        CameraStage.ApplySettings(_settings);

        // Restore persisted recent 3 whiteboard quick colors
        if (_settings.RecentPenColors is { Count: > 0 })
        {
            _recentPenColors.Clear();
            foreach (string hex in _settings.RecentPenColors.Take(3))
            {
                _recentPenColors.Add(ParseColor(hex, Colors.White));
            }
            while (_recentPenColors.Count < 3) _recentPenColors.Add(Colors.White);
        }

        // Initialize first whiteboard page from saved settings
        var firstPage = new BoardPage
        {
            BackgroundColor = ParseColor(_settings.DefaultBoardColor, Color.FromRgb(27, 67, 50)),
            Pattern = _settings.DefaultPattern
        };
        _pages.Add(firstPage);
        BoardCanvas.Page = firstPage;
        BoardCanvas.PenBrush = _settings.DefaultBrushStyle;
        BoardCanvas.PenColor = ParseColor(_settings.DefaultPenColor, Colors.White);
        BoardCanvas.PenThickness = _settings.DefaultPenThickness;
        BoardCanvas.HighlighterThickness = _settings.DefaultHighlighterThickness;
        BoardCanvas.EraserRadius = _settings.DefaultEraserRadius;
        BoardCanvas.PalmEraserThresholdPx = _settings.PalmEraserThresholdPx;
        BoardCanvas.EnableTwoFingerPanZoom = _settings.EnableTwoFingerPanZoom;
        _isFullscreen = _settings.StartInFullscreen;

        PenColorDot.Fill = new SolidColorBrush(BoardCanvas.PenColor);
        RebuildQuickColorBar();
        ThicknessSlider.Value = BoardCanvas.PenThickness;
        ThicknessLabel.Text = $"笔触粗细: {BoardCanvas.PenThickness:0}";
        HwArmLiftCheck.IsChecked = _settings.EnableHardwareArmLift;
        HwCloseOnFoldCheck.IsChecked = _settings.CloseCameraOnFold;

        // Wire canvas events
        BoardCanvas.ViewportChanged += () =>
        {
            ZoomText.Text = $"{BoardCanvas.Page.Zoom * 100:0}%";
        };
        // Auto-dismiss any open popover when touching/writing/erasing on canvas WITHOUT swallowing the stroke!
        BoardCanvas.PreviewMouseDown += (_, _) => { if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers(); };
        BoardCanvas.PreviewTouchDown += (_, _) => { if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers(); };
        BoardCanvas.PreviewStylusDown += (_, _) => { if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers(); };

        // Wire color pickers & Procreate brush picker (with automatic debounced persistence!)
        PenColorPicker.ColorSelected += c =>
        {
            ApplyPenColor(c, recordRecent: true);
            PenBrushPicker.Configure(BoardCanvas.PenBrush, c);
        };
        PenBrushPicker.BrushSelected += style =>
        {
            BoardCanvas.PenBrush = style;
            _settings.DefaultBrushStyle = style;
            _settings.SaveDebounced();
            CameraStage.SyncInkFromSettings();
        };
        BgColorPicker.ColorSelected += c =>
        {
            BoardCanvas.SetBackgroundColor(c);
            _settings.DefaultBoardColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            _settings.SaveDebounced();
        };
        BgColorPicker.PatternSelected += pat =>
        {
            BoardCanvas.SetBackgroundPattern(pat);
            _settings.DefaultPattern = pat;
            _settings.SaveDebounced();
        };
        BoardEraserPopover.RadiusChanged += r =>
        {
            BoardCanvas.EraserRadius = r;
            _settings.DefaultEraserRadius = r;
            _settings.SaveDebounced();
            CameraStage.SyncInkFromSettings();
        };
        BoardEraserPopover.SlideClearConfirmed += () =>
        {
            BoardCanvas.ClearPage();
            ClosePopovers();
            ShowToast("已清空当前白板页（可点撤销恢复）");
        };

        // Wire camera events
        CameraStage.PasteToBoardRequested += bmp =>
        {
            BoardCanvas.PasteImageInCenter(bmp);
            if (!_cameraDocked)
            {
                HideCameraStage();
            }
            SelectTool(BoardTool.PanSelect);
            ShowToast("已将展台画面贴入无限白板（可自由拖动缩放，切回画笔即可批改）");
        };
        CameraStage.ToggleDockModeRequested += ToggleCameraDockMode;
        CameraStage.OpenCompareRequested += () => OpenCompareView();
        CameraStage.ToastMessage += ShowToast;
        CameraStage.InkPreferencesChanged += SyncInkFromSettings;
        ClassroomWidgets.ToastMessage += ShowToast;
        SettingsModal.ToastMessage += ShowToast;
        SettingsModal.SettingsApplied += ApplyAllSettingsLive;
        SettingsModal.ReconnectClassIslandRequested += () => _ciBridge.ForceReconnect();

        // Start ClassIsland real-time IPC bridge + Top-Left live clock
        _ciBridge.Enabled = _settings.EnableClassIslandSync;
        _ciBridge.SnapshotUpdated += snap => Dispatcher.BeginInvoke(() => UpdateClassIslandHud(snap));
        _ciBridge.Start();

        _clockTimer.Tick += (_, _) => UpdateClockHud();
        _clockTimer.Start();
        UpdateClockHud();
        ApplyAllSettingsLive();
        CameraStage.StreamingStateChanged += (streaming, transitioning) =>
        {
            _uvcMonitor.IsCameraStreaming = streaming;
            _uvcMonitor.IsPausedForTransition = transitioning;
        };

        // Wire built-in Sunplus UVC hardware monitor (arm lift / fold / body buttons)
        _uvcMonitor.Enabled = _settings.EnableHardwareArmLift;
        _uvcMonitor.StatusChanged += status => Dispatcher.BeginInvoke(() =>
        {
            HwStatusText.Text = status;
            HwDot.Fill = status.Contains("已联动")
                ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
                : new SolidColorBrush(Color.FromRgb(100, 116, 139));
        });
        _uvcMonitor.ArmLifted += () => Dispatcher.BeginInvoke(() =>
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Maximized;
                if (_isFullscreen) ApplyTrueFullscreenBounds();
            }
            Activate();
            if (!_cameraVisible)
            {
                ShowCameraStage(fromRight: true);
                ShowToast("检测到展台抬臂，已自动唤出展台");
            }
        });
        _uvcMonitor.ArmFolded += () => Dispatcher.BeginInvoke(() =>
        {
            if (_cameraVisible && _settings.CloseCameraOnFold)
            {
                HideCameraStage();
                ShowToast("检测到展台合臂，已返回白板");
            }
        });
        _uvcMonitor.ToggleRequested += () => Dispatcher.BeginInvoke(() =>
        {
            if (_cameraVisible) HideCameraStage();
            else ShowCameraStage(fromRight: true);
        });
        _uvcMonitor.BodyButtonPressed += key => Dispatcher.BeginInvoke(() =>
        {
            if (!_cameraVisible) return;
            if (key == 2) CameraStage.TriggerRotate90();
            else if (key == 4) CameraStage.TriggerZoomIn();
            else if (key == 8) CameraStage.TriggerZoomOut();
        });
        _uvcMonitor.Start();

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBanner.Visibility = Visibility.Collapsed;
        };

        UpdatePageIndicator();
        Deactivated += (_, _) => BoardCanvas.ResetActiveInput();
        Activated += (_, _) =>
        {
            if (_isFullscreen && _settings.AutoReassertFullscreen)
            {
                Dispatcher.BeginInvoke(ApplyTrueFullscreenBounds);
            }
        };
        PreviewMouseDown += (_, _) => ReassertForegroundIfStolen();
        PreviewTouchDown += (_, _) => ReassertForegroundIfStolen();
        Loaded += (_, _) =>
        {
            if (_isFullscreen)
            {
                ApplyTrueFullscreenBounds();
            }
            else
            {
                ExitTrueFullscreen();
            }

            // If launched by the arm-lift auto-start service (--camera), jump straight into the document camera!
            var cmdArgs = Environment.GetCommandLineArgs();
            bool startInCamera = cmdArgs.Any(a =>
                a.Equals("--camera", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("-camera", StringComparison.OrdinalIgnoreCase) ||
                a.Equals("/camera", StringComparison.OrdinalIgnoreCase));
            if (startInCamera && !_cameraVisible)
            {
                ShowCameraStage(fromRight: true);
            }

            // If launched by double-clicking a .ohib board file, open it immediately!
            string? ohibArg = cmdArgs.Skip(1).FirstOrDefault(a =>
                !string.IsNullOrWhiteSpace(a) &&
                a.EndsWith(OhibDocumentService.FileExtension, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(a));
            if (!string.IsNullOrEmpty(ohibArg))
            {
                LoadOhibFile(ohibArg);
            }
        };
    }

    #region True Borderless Fullscreen (Covers Taskbar & Triggers ClassIsland Auto-Hide)

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
        if (_isFullscreen)
        {
            ApplyTrueFullscreenBounds();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        const int WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC;

        // Disable Windows Ink press-and-hold, tap-slop, flicks & smooth-scroll deadzone so small-area pen/touch writing has ZERO lag or dropped strokes!
        if (msg == WM_TABLET_QUERYSYSTEMGESTURESTATUS)
        {
            handled = true;
            // TABLET_DISABLE_PRESSANDHOLD(0x1) | PENTAPFEEDBACK(0x8) | PENBARRELFEEDBACK(0x10) |
            // TOUCHUIFORCEON(0x100) | TOUCHSWITCH(0x8000) | FLICKS(0x10000) |
            // SMOOTHSCROLLING(0x80000) | SMOOTHZOOMING(0x100000)
            return new IntPtr(0x00198119);
        }

        if (msg == WM_GETMINMAXINFO && _isFullscreen)
        {
            IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMonitor != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMonitor, ref mi))
                {
                    var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                    // Cover the ENTIRE monitor (rcMonitor, including taskbar) so Windows Shell & ClassIsland detect true fullscreen
                    mmi.ptMaxPosition.X = 0;
                    mmi.ptMaxPosition.Y = 0;
                    mmi.ptMaxSize.X = mi.rcMonitor.Right - mi.rcMonitor.Left;
                    mmi.ptMaxSize.Y = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                    mmi.ptMaxTrackSize = mmi.ptMaxSize;
                    Marshal.StructureToPtr(mmi, lParam, true);
                    handled = true;
                }
            }
        }
        return IntPtr.Zero;
    }

    private void EnterTrueFullscreen()
    {
        _isFullscreen = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
        ApplyTrueFullscreenBounds();
    }

    private void ExitTrueFullscreen()
    {
        _isFullscreen = false;
        WindowState = WindowState.Normal;
        ResizeMode = ResizeMode.CanResize;
        WindowStyle = WindowStyle.SingleBorderWindow;
        Width = 1280;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    private void ApplyTrueFullscreenBounds()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        // Strip WS_CAPTION and WS_THICKFRAME so Windows Shell / ClassIsland recognize a pure borderless fullscreen window
        int style = GetWindowLong(hwnd, GWL_STYLE);
        int cleanStyle = style & ~(WS_CAPTION | WS_THICKFRAME);
        if (cleanStyle != style)
        {
            SetWindowLong(hwnd, GWL_STYLE, cleanStyle);
        }

        // Ensure WS_EX_APPWINDOW and NO WS_EX_TOOLWINDOW so ClassIsland never treats OhiBoard as a floating overlay
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        int cleanEx = (exStyle | WS_EX_APPWINDOW) & ~WS_EX_TOOLWINDOW;
        if (cleanEx != exStyle)
        {
            SetWindowLong(hwnd, GWL_EXSTYLE, cleanEx);
        }

        IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMonitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMonitor, ref mi))
            {
                int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                SetWindowPos(
                    hwnd,
                    IntPtr.Zero, // HWND_TOP
                    mi.rcMonitor.Left,
                    mi.rcMonitor.Top,
                    w,
                    h,
                    SWP_FRAMECHANGED | SWP_SHOWWINDOW);
            }
        }
    }

    private void ReassertForegroundIfStolen()
    {
        if (!_isFullscreen || !_settings.AutoReassertFullscreen) return;
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (GetForegroundWindow() != hwnd)
        {
            SetForegroundWindow(hwnd);
            ApplyTrueFullscreenBounds();
        }
    }

    private void SchedulePostCameraFullscreenReassert()
    {
        if (!_isFullscreen || !_settings.AutoReassertFullscreen) return;
        // If Huorong Security or Windows briefly popped a camera-access toast, re-assert fullscreen after it clears so ClassIsland auto-hides!
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isFullscreen && IsActive && WindowState != WindowState.Minimized)
                    ApplyTrueFullscreenBounds();
            });
            await Task.Delay(1600);
            await Dispatcher.InvokeAsync(() =>
            {
                if (_isFullscreen && IsActive && WindowState != WindowState.Minimized)
                    ApplyTrueFullscreenBounds();
            });
        });
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (_isFullscreen && WindowState != WindowState.Minimized)
        {
            Dispatcher.BeginInvoke(ApplyTrueFullscreenBounds);
        }
    }

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    #endregion

    #region Symmetric Edge-Swipe Gesture (Same Gesture Opens & Closes Document Camera)

    private void ToggleCameraByEdgeGesture(bool fromRight)
    {
        if (_cameraVisible)
        {
            HideCameraStage(toRight: fromRight);
        }
        else
        {
            ShowCameraStage(fromRight);
        }
    }

    private void RightEdgeSwitch_Click(object sender, RoutedEventArgs e)
    {
        ToggleCameraByEdgeGesture(fromRight: true);
    }

    private void BottomEdge_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null || !_settings.EnableEdgeSwipeBottom) return;
        _bottomEdgeStart = e.GetPosition(RootGrid);
        BottomEdgeZone.CaptureMouse();
    }

    private void BottomEdge_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_bottomEdgeStart.HasValue) return;
        Point cur = e.GetPosition(RootGrid);
        if (_bottomEdgeStart.Value.Y - cur.Y >= 55)
        {
            _bottomEdgeStart = null;
            BottomEdgeZone.ReleaseMouseCapture();
            ToggleCameraByEdgeGesture(fromRight: false);
        }
    }

    private void BottomEdge_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _bottomEdgeStart = null;
        BottomEdgeZone.ReleaseMouseCapture();
    }

    private void BottomEdge_TouchDown(object sender, TouchEventArgs e)
    {
        if (!_settings.EnableEdgeSwipeBottom) return;
        _bottomEdgeStart = e.GetTouchPoint(RootGrid).Position;
        BottomEdgeZone.CaptureTouch(e.TouchDevice);
        e.Handled = true;
    }

    private void BottomEdge_TouchMove(object sender, TouchEventArgs e)
    {
        if (!_bottomEdgeStart.HasValue) return;
        Point cur = e.GetTouchPoint(RootGrid).Position;
        if (_bottomEdgeStart.Value.Y - cur.Y >= 50)
        {
            _bottomEdgeStart = null;
            BottomEdgeZone.ReleaseTouchCapture(e.TouchDevice);
            ToggleCameraByEdgeGesture(fromRight: false);
        }
        e.Handled = true;
    }

    private void BottomEdge_TouchUp(object sender, TouchEventArgs e)
    {
        _bottomEdgeStart = null;
        BottomEdgeZone.ReleaseTouchCapture(e.TouchDevice);
        e.Handled = true;
    }

    #endregion

    #region Camera Show / Hide / Dock Switching

    private void ShowCameraStage(bool fromRight)
    {
        ClosePopovers();
        _cameraVisible = true;
        _lastCameraFromRight = fromRight;
        CameraStage.UpdateDockModeLabel(_cameraDocked);
        RightEdgeArrow.Kind = "ChevronRight";
        if (RightEdgeText != null) RightEdgeText.Text = "白\n板";

        // Always clear any held animation clocks before starting a new transition
        CameraSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CameraSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        CameraFullscreenHost.BeginAnimation(OpacityProperty, null);
        CameraSlideTransform.X = 0;
        CameraSlideTransform.Y = 0;
        CameraFullscreenHost.Opacity = 1;

        if (_cameraDocked)
        {
            AttachCameraToDockedHost();
            DockedCamCol.Width = new GridLength(1, GridUnitType.Star);
            DockedCameraBorder.Visibility = Visibility.Visible;
            CameraFullscreenHost.Visibility = Visibility.Collapsed;
            SetWhiteboardChromeVisible(true);
        }
        else
        {
            AttachCameraToFullscreenHost();
            DockedCamCol.Width = new GridLength(0);
            DockedCameraBorder.Visibility = Visibility.Collapsed;
            SetWhiteboardChromeVisible(false);
            CameraFullscreenHost.Visibility = Visibility.Visible;

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            if (fromRight)
            {
                double startX = Math.Max(420, ActualWidth * 0.42);
                var anim = new DoubleAnimation(startX, 0, TimeSpan.FromMilliseconds(240))
                {
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.Stop
                };
                anim.Completed += (_, _) => { CameraSlideTransform.X = 0; };
                CameraSlideTransform.BeginAnimation(TranslateTransform.XProperty, anim);
            }
            else
            {
                double startY = Math.Max(320, ActualHeight * 0.42);
                var anim = new DoubleAnimation(startY, 0, TimeSpan.FromMilliseconds(240))
                {
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.Stop
                };
                anim.Completed += (_, _) => { CameraSlideTransform.Y = 0; };
                CameraSlideTransform.BeginAnimation(TranslateTransform.YProperty, anim);
            }

            var fadeIn = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(200)) { FillBehavior = FillBehavior.Stop };
            fadeIn.Completed += (_, _) => { CameraFullscreenHost.Opacity = 1.0; };
            CameraFullscreenHost.BeginAnimation(OpacityProperty, fadeIn);
        }

        CameraStage.ActivateCamera();
        SchedulePostCameraFullscreenReassert();
    }

    private void HideCameraStage() => HideCameraStage(_lastCameraFromRight);

    private void HideCameraStage(bool toRight)
    {
        if (!_cameraVisible) return;
        _cameraVisible = false;
        RightEdgeArrow.Kind = "Camera";
        if (RightEdgeText != null) RightEdgeText.Text = "展\n台";

        if (_cameraDocked || CameraFullscreenHost.Visibility != Visibility.Visible)
        {
            DockedCameraBorder.Visibility = Visibility.Collapsed;
            DockedCamCol.Width = new GridLength(0);
            CameraFullscreenHost.Visibility = Visibility.Collapsed;
            SetWhiteboardChromeVisible(true);
            CameraStage.DeactivateCamera(_settings.KeepCameraWarm);
            return;
        }

        // Smooth slide-out animation back to whiteboard!
        SetWhiteboardChromeVisible(true);
        CameraSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CameraSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        CameraFullscreenHost.BeginAnimation(OpacityProperty, null);

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        DoubleAnimation slideOut;
        DependencyProperty prop;
        if (toRight)
        {
            prop = TranslateTransform.XProperty;
            slideOut = new DoubleAnimation(0, Math.Max(420, ActualWidth * 0.42), TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = ease,
                FillBehavior = FillBehavior.Stop
            };
        }
        else
        {
            // Match upward swipe direction: glide upward (0 -> -Y) with the same smooth EaseOut curve!
            prop = TranslateTransform.YProperty;
            slideOut = new DoubleAnimation(0, -Math.Max(320, ActualHeight * 0.42), TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
        }

        slideOut.Completed += (_, _) =>
        {
            if (!_cameraVisible)
            {
                CameraFullscreenHost.Visibility = Visibility.Collapsed;
                CameraSlideTransform.X = 0;
                CameraSlideTransform.Y = 0;
                CameraFullscreenHost.Opacity = 1.0;
                CameraStage.DeactivateCamera(_settings.KeepCameraWarm);
            }
        };

        var fadeOut = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop };
        CameraSlideTransform.BeginAnimation(prop, slideOut);
        CameraFullscreenHost.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void SetWhiteboardChromeVisible(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        PageBar.Visibility = vis;
        MainDock.Visibility = vis;
        // Keep BottomRightHud visible on both Whiteboard and Camera so Minimize & Exit are ALWAYS accessible!
        ZoomResetBtn.Visibility = vis;
        ZoomDivider.Visibility = vis;
    }

    private void ToggleCameraDockMode()
    {
        _cameraDocked = !_cameraDocked;
        _settings.CameraDockedMode = _cameraDocked;
        _settings.SaveDebounced();
        ShowCameraStage(fromRight: true);
    }

    private void AttachCameraToFullscreenHost()
    {
        if (DockedCameraBorder.Child == CameraStage)
            DockedCameraBorder.Child = null;
        if (!CameraFullscreenHost.Children.Contains(CameraStage))
            CameraFullscreenHost.Children.Add(CameraStage);
    }

    private void AttachCameraToDockedHost()
    {
        if (CameraFullscreenHost.Children.Contains(CameraStage))
            CameraFullscreenHost.Children.Remove(CameraStage);
        DockedCameraBorder.Child = CameraStage;
    }

    #endregion

    #region Whiteboard Tools & Popovers

    private void ApplyPenColor(Color c, bool recordRecent)
    {
        BoardCanvas.PenColor = c;
        PenColorDot.Fill = new SolidColorBrush(c);
        _settings.DefaultPenColor = $"#{c.R:X2}{c.G:X2}{c.B:X2}";

        if (recordRecent)
        {
            if (_editingQuickSlotIndex >= 0 && _editingQuickSlotIndex < _recentPenColors.Count)
            {
                _recentPenColors[_editingQuickSlotIndex] = c;
            }
            else
            {
                bool exists = _recentPenColors.Any(x => x.R == c.R && x.G == c.G && x.B == c.B);
                if (!exists)
                {
                    _recentPenColors.Insert(0, c);
                    while (_recentPenColors.Count > 3) _recentPenColors.RemoveAt(_recentPenColors.Count - 1);
                }
            }
            _settings.RecentPenColors = _recentPenColors.Select(x => $"#{x.R:X2}{x.G:X2}{x.B:X2}").ToList();
        }
        _settings.SaveDebounced();
        RebuildQuickColorBar();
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
            if (ThicknessSlider != null && ThicknessLabel != null)
            {
                if (BoardCanvas.CurrentTool == BoardTool.Highlighter)
                {
                    ThicknessSlider.Value = BoardCanvas.HighlighterThickness;
                    ThicknessLabel.Text = $"荧光笔宽度: {BoardCanvas.HighlighterThickness:0}";
                }
                else
                {
                    ThicknessSlider.Value = BoardCanvas.PenThickness;
                    ThicknessLabel.Text = $"画笔粗细: {BoardCanvas.PenThickness:0}";
                }
            }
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
            bool isSelected = BoardCanvas.CurrentTool is BoardTool.Pen or BoardTool.Highlighter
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
                        bool isHi = BoardCanvas.CurrentTool == BoardTool.Highlighter;
                        PenColorPicker.Configure($"自定义快捷颜色 #{slotIdx + 1}", col, PenColorPresets, showPatterns: false);
                        PenBrushPicker.Visibility = isHi ? Visibility.Collapsed : Visibility.Visible;
                        if (!isHi) PenBrushPicker.Configure(BoardCanvas.PenBrush, col);
                        ThicknessSlider.Minimum = isHi ? 10 : 1;
                        ThicknessSlider.Maximum = isHi ? 50 : 28;
                        ThicknessSlider.Value = isHi ? BoardCanvas.HighlighterThickness : BoardCanvas.PenThickness;
                        ThicknessLabel.Text = isHi ? $"荧光笔宽度: {BoardCanvas.HighlighterThickness:0}" : $"画笔粗细: {BoardCanvas.PenThickness:0}";
                        OpenPopover(PenPopover, outer);
                        _editingQuickSlotIndex = slotIdx;
                    }
                    return;
                }

                if (BoardCanvas.CurrentTool != BoardTool.Pen && BoardCanvas.CurrentTool != BoardTool.Highlighter)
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
        BoardCanvas.CurrentTool = tool;
        ToolPenBtn.IsChecked = tool == BoardTool.Pen;
        ToolHighlightBtn.IsChecked = tool == BoardTool.Highlighter;
        ToolEraserBtn.IsChecked = tool == BoardTool.Eraser;
        ToolPanBtn.IsChecked = tool == BoardTool.PanSelect;
        ToolShapeBtn.IsChecked = tool is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse;
        RebuildQuickColorBar();
    }

    private void ToolPen_Click(object sender, RoutedEventArgs e)
    {
        bool alreadyActive = BoardCanvas.CurrentTool == BoardTool.Pen;
        SelectTool(BoardTool.Pen);
        if (alreadyActive && PenPopover.Visibility != Visibility.Visible)
        {
            PenColorPicker.Configure("画笔颜色（常用：白 / 红 / 蓝）", BoardCanvas.PenColor, PenColorPresets, showPatterns: false);
            PenBrushPicker.Visibility = Visibility.Visible;
            PenBrushPicker.Configure(BoardCanvas.PenBrush, BoardCanvas.PenColor);
            ThicknessSlider.Minimum = 1;
            ThicknessSlider.Maximum = 28;
            ThicknessSlider.Value = BoardCanvas.PenThickness;
            ThicknessLabel.Text = $"画笔粗细: {BoardCanvas.PenThickness:0}";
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
            PenColorPicker.Configure("荧光笔颜色", BoardCanvas.PenColor, PenColorPresets, showPatterns: false);
            PenBrushPicker.Visibility = Visibility.Collapsed;
            ThicknessSlider.Minimum = 10;
            ThicknessSlider.Maximum = 50;
            ThicknessSlider.Value = BoardCanvas.HighlighterThickness;
            ThicknessLabel.Text = $"荧光笔宽度: {BoardCanvas.HighlighterThickness:0}";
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
            if (ThicknessLabel != null) ThicknessLabel.Text = $"荧光笔宽度: {e.NewValue:0}";
        }
        else
        {
            BoardCanvas.PenThickness = e.NewValue;
            _settings.DefaultPenThickness = e.NewValue;
            if (ThicknessLabel != null) ThicknessLabel.Text = $"画笔粗细: {e.NewValue:0}";
        }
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

        // Measure target width and anchor directly above the clicked button
        double popupW = target.Width > 0 ? target.Width : 280;
        Point anchorTopCenter = anchor.TranslatePoint(new Point(anchor.ActualWidth * 0.5, 0), RootGrid);
        double maxLeft = Math.Max(16, RootGrid.ActualWidth - popupW - 16);
        double left = Math.Clamp(anchorTopCenter.X - popupW * 0.5, 16, maxLeft);
        double bottom = Math.Max(60, RootGrid.ActualHeight - anchorTopCenter.Y + 10);

        Canvas.SetLeft(target, left);
        Canvas.SetBottom(target, bottom);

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
        UpdatePageIndicator();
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
            copy.Images.Add(new BoardImageItem(img.Image, img.X, img.Y, img.Width, img.Height) { RotationDegrees = img.RotationDegrees });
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
        SwitchToPage(index + 1);
        ShowToast($"已复制为第 {index + 2} 页");
    }

    #endregion

    #region Teaching Tools, Export & Window Lifecycle

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        SettingsModal.Open(_settings, _ciBridge.Latest);
    }

    private void ApplyAllSettingsLive()
    {
        BoardCanvas.PalmEraserThresholdPx = _settings.PalmEraserThresholdPx;
        BoardCanvas.EnableTwoFingerPanZoom = _settings.EnableTwoFingerPanZoom;
        SyncInkFromSettings();
        CameraStage.SyncInkFromSettings();
        _uvcMonitor.Enabled = _settings.EnableHardwareArmLift;
        _ciBridge.Enabled = _settings.EnableClassIslandSync;
        _cameraDocked = _settings.CameraDockedMode;

        if (HwArmLiftCheck != null) HwArmLiftCheck.IsChecked = _settings.EnableHardwareArmLift;
        if (HwCloseOnFoldCheck != null) HwCloseOnFoldCheck.IsChecked = _settings.CloseCameraOnFold;

        TopClockHud.Opacity = Math.Clamp(_settings.TopHudOpacity, 0.35, 1.0);
        TopCourseHud.Opacity = Math.Clamp(_settings.TopHudOpacity, 0.35, 1.0);
        TopClockHud.Visibility = _settings.ShowTopClock ? Visibility.Visible : Visibility.Collapsed;
        if (RightEdgeSwitchBtn != null)
            RightEdgeSwitchBtn.Visibility = _settings.EnableEdgeSwipeRight ? Visibility.Visible : Visibility.Collapsed;
        UpdateClockHud();
        UpdateClassIslandHud(_ciBridge.Latest);
    }

    private void UpdateClockHud()
    {
        if (!_settings.ShowTopClock)
        {
            TopClockHud.Visibility = Visibility.Collapsed;
            return;
        }
        TopClockHud.Visibility = Visibility.Visible;
        DateTime now = DateTime.Now;
        ClockTimeText.Text = _settings.ShowClockSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
        if (_settings.ShowClockDate)
        {
            string[] wk = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
            ClockDateText.Text = $"{now:M月d日} {wk[(int)now.DayOfWeek]}";
            ClockDateText.Visibility = Visibility.Visible;
        }
        else
        {
            ClockDateText.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateClassIslandHud(ClassIslandSnapshot snap)
    {
        SettingsModal.UpdateClassIslandStatus(snap);

        if (!_settings.EnableClassIslandSync || !_settings.ShowTopCourse || !snap.IsConnected)
        {
            TopCourseHud.Visibility = Visibility.Collapsed;
            return;
        }

        string mainText;
        string subText = "";
        Color dotColor;

        string FormatLeft(TimeSpan ts)
        {
            if (ts.TotalSeconds <= 0) return "";
            if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}时{ts.Minutes:00}分";
            return $"{ts.Minutes}分{ts.Seconds:00}秒";
        }

        switch (snap.State)
        {
            case TimeState.OnClass:
                dotColor = Color.FromRgb(34, 197, 94);
                string teacher = (_settings.ShowCourseTeacher && !string.IsNullOrWhiteSpace(snap.CurrentTeacherName))
                    ? $" ({snap.CurrentTeacherName})" : "";
                mainText = string.IsNullOrWhiteSpace(snap.CurrentSubjectName)
                    ? "上课中"
                    : $"当前：{snap.CurrentSubjectName}{teacher}";
                var parts = new List<string>();
                if (_settings.ShowCourseCountdown)
                {
                    string leftStr = FormatLeft(snap.LeftTime);
                    if (!string.IsNullOrEmpty(leftStr)) parts.Add($"距下课 {leftStr}");
                }
                if (_settings.ShowNextCourse && !string.IsNullOrWhiteSpace(snap.NextSubjectName))
                    parts.Add($"下节 {snap.NextSubjectName}");
                subText = string.Join(" · ", parts);
                break;

            case TimeState.Breaking:
            case TimeState.PrepareOnClass:
                dotColor = Color.FromRgb(245, 158, 11);
                mainText = string.IsNullOrWhiteSpace(snap.CurrentSubjectName) ? "课间休息" : snap.CurrentSubjectName;
                var bParts = new List<string>();
                if (_settings.ShowNextCourse && !string.IsNullOrWhiteSpace(snap.NextSubjectName))
                    bParts.Add($"下节：{snap.NextSubjectName}");
                if (_settings.ShowCourseCountdown)
                {
                    string bLeft = FormatLeft(snap.LeftTime);
                    if (!string.IsNullOrEmpty(bLeft)) bParts.Add($"距上课 {bLeft}");
                }
                subText = string.Join(" · ", bParts);
                break;

            case TimeState.AfterSchool:
                dotColor = Color.FromRgb(148, 163, 184);
                mainText = "已放学";
                subText = "今日课程已结束";
                break;

            default:
                TopCourseHud.Visibility = Visibility.Collapsed;
                return;
        }

        CourseStateDot.Fill = new SolidColorBrush(dotColor);
        CourseMainText.Text = mainText;
        CourseSubText.Text = subText;
        CourseSubText.Visibility = string.IsNullOrEmpty(subText) ? Visibility.Collapsed : Visibility.Visible;
        TopCourseHud.Visibility = Visibility.Visible;
    }

    private void ToggleTimer_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        ClassroomWidgets.ToggleTimer();
    }

    private void TogglePicker_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        ClassroomWidgets.TogglePicker();
    }

    private void ToggleRuler_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        ClassroomWidgets.ToggleRuler();
    }

    private void ToolLaser_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        SelectTool(BoardTool.Laser);
        ShowToast("已切换激光笔（划动指示，轨迹自动消散；点画笔恢复书写）");
    }

    private void InsertImage_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "插入图片到无限白板",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.webp|所有文件|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(dlg.FileName);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                BoardCanvas.PasteImageInCenter(bmp);
                SelectTool(BoardTool.PanSelect);
                ShowToast("已插入图片（可自由缩放、旋转或在上方批注）");
            }
            catch (Exception ex)
            {
                ShowToast("插入图片失败: " + ex.Message);
            }
        }
    }

    private void ExportAllPagesPng_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        try
        {
            string baseDir = _settings.ResolveExportDirectory();
            string batchDir = Path.Combine(baseDir, $"BoardAll_{DateTime.Now:yyyyMMdd_HHmmss}");
            Directory.CreateDirectory(batchDir);

            int origIdx = _currentPageIndex;
            for (int i = 0; i < _pages.Count; i++)
            {
                BoardCanvas.Page = _pages[i];
                var rtb = BoardCanvas.RenderToBitmap(exportAllContent: true);
                string file = Path.Combine(batchDir, $"Page_{i + 1:00}.png");
                CameraStageControl.SavePng(rtb, file);
            }
            BoardCanvas.Page = _pages[origIdx];
            ShowToast($"已导出全部 {_pages.Count} 页板书至: {batchDir}");
        }
        catch (Exception ex)
        {
            ShowToast("批量导出失败: " + ex.Message);
        }
    }

    private void OpenCompare_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        OpenCompareView();
    }

    private void OpenCompareView()
    {
        var live = CameraStage.GetCurrentDisplayBitmap();
        TeachingTools.OpenCompare(CameraStage.Snapshots, live);
    }

    private void OpenSpotlight_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        TeachingTools.OpenSpotlight();
    }

    private void OpenCurtain_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        TeachingTools.OpenCurtain();
    }

    private void OpenOhib_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        OpenOhibDialog();
    }

    private void SaveOhib_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        SaveOhibDocument(forceSaveAs: false);
    }

    private void SaveAsOhib_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        SaveOhibDocument(forceSaveAs: true);
    }

    private void OpenOhibDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "打开 OhiBoard 板书文件",
            Filter = "OhiBoard 板书文件 (*.ohib)|*.ohib|所有文件|*.*",
            InitialDirectory = _settings.ResolveExportDirectory()
        };
        if (dlg.ShowDialog() == true)
        {
            LoadOhibFile(dlg.FileName);
        }
    }

    private static void ApplyFreshStartupInkDefaults(AppSettings s)
    {
        s.DefaultPenColor = "#FFFFFF";
        s.DefaultPenThickness = 6.0;
        s.DefaultBrushStyle = BrushStyle.Monoline;
        s.DefaultHighlighterThickness = 24.0;
        s.DefaultEraserRadius = 16.0;
        s.RecentPenColors = ["#FFFFFF", "#EF4444", "#2563EB"];
    }

    private void LoadOhibFile(string filePath)
    {
        try
        {
            var (loadedPages, pageIdx, workspace) = OhibDocumentService.Load(filePath);
            _pages.Clear();
            _pages.AddRange(loadedPages);
            _currentDocumentPath = filePath;

            // Restore workspace ink configuration stored inside .ohib (or fallback to saved settings.json config)
            if (workspace != null)
            {
                _settings.DefaultPenColor = string.IsNullOrWhiteSpace(workspace.PenColor) ? "#FFFFFF" : workspace.PenColor;
                _settings.DefaultBrushStyle = Enum.IsDefined(typeof(BrushStyle), workspace.BrushStyle)
                    ? (BrushStyle)workspace.BrushStyle
                    : BrushStyle.Monoline;
                _settings.DefaultPenThickness = Math.Clamp(workspace.PenThickness, 1.0, 28.0);
                _settings.DefaultHighlighterThickness = Math.Clamp(workspace.HighlighterThickness, 10.0, 50.0);
                _settings.DefaultEraserRadius = Math.Clamp(workspace.EraserRadius, 10.0, 90.0);
                if (workspace.RecentPenColors is { Count: > 0 })
                {
                    _settings.RecentPenColors = workspace.RecentPenColors.Take(3).ToList();
                }
            }
            else
            {
                var saved = AppSettings.Load();
                _settings.DefaultPenColor = saved.DefaultPenColor;
                _settings.DefaultBrushStyle = saved.DefaultBrushStyle;
                _settings.DefaultPenThickness = saved.DefaultPenThickness;
                _settings.DefaultHighlighterThickness = saved.DefaultHighlighterThickness;
                _settings.DefaultEraserRadius = saved.DefaultEraserRadius;
                _settings.RecentPenColors = saved.RecentPenColors;
            }
            SyncInkFromSettings();
            CameraStage.SyncInkFromSettings();

            SwitchToPage(pageIdx);
            ShowToast($"已打开板书：{Path.GetFileName(filePath)}（共 {_pages.Count} 页，已还原画笔配置）");
        }
        catch (Exception ex)
        {
            ShowToast("打开 .ohib 失败: " + ex.Message);
        }
    }

    private void SaveOhibDocument(bool forceSaveAs)
    {
        try
        {
            string? targetPath = forceSaveAs ? null : _currentDocumentPath;
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "保存 OhiBoard 板书文件",
                    Filter = "OhiBoard 板书文件 (*.ohib)|*.ohib",
                    DefaultExt = ".ohib",
                    AddExtension = true,
                    InitialDirectory = _settings.ResolveExportDirectory(),
                    FileName = $"OhiBoard_{DateTime.Now:yyyyMMdd_HHmm}.ohib"
                };
                if (dlg.ShowDialog() != true) return;
                targetPath = dlg.FileName;
            }

            BitmapSource? cover = _pages.Count > 0 ? BoardCanvas.RenderPageThumbnail(_pages[0], 320, 180) : null;
            var wsConfig = new OhibDocumentService.OhibWorkspaceConfig
            {
                PenColor = _settings.DefaultPenColor,
                BrushStyle = (int)_settings.DefaultBrushStyle,
                PenThickness = _settings.DefaultPenThickness,
                HighlighterThickness = _settings.DefaultHighlighterThickness,
                EraserRadius = _settings.DefaultEraserRadius,
                RecentPenColors = _recentPenColors.Select(c => $"#{c.R:X2}{c.G:X2}{c.B:X2}").ToList()
            };
            OhibDocumentService.Save(targetPath, _pages, _currentPageIndex, cover, wsConfig);
            _currentDocumentPath = targetPath;
            ShowToast($"已保存板书：{Path.GetFileName(targetPath)}（共 {_pages.Count} 页）");
        }
        catch (Exception ex)
        {
            ShowToast("保存 .ohib 失败: " + ex.Message);
        }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        string first = files[0];
        if (first.EndsWith(OhibDocumentService.FileExtension, StringComparison.OrdinalIgnoreCase))
        {
            LoadOhibFile(first);
            return;
        }

        string ext = Path.GetExtension(first).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp")
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(first);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                BoardCanvas.PasteImageInCenter(bmp);
                SelectTool(BoardTool.PanSelect);
                ShowToast($"已拖入图片：{Path.GetFileName(first)}");
            }
            catch (Exception ex)
            {
                ShowToast("拖入图片失败: " + ex.Message);
            }
        }
    }

    private void ExportViewportPng_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        ExportBoard(exportAll: false);
    }

    private void ExportAllContentPng_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        ExportBoard(exportAll: true);
    }

    private void ExportBoard(bool exportAll)
    {
        try
        {
            var rtb = BoardCanvas.RenderToBitmap(exportAll);
            string dir = _settings.ResolveExportDirectory();
            string tag = exportAll ? "Full" : "View";
            string path = Path.Combine(dir, $"Board_P{_currentPageIndex + 1}_{tag}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            CameraStageControl.SavePng(rtb, path);
            ShowToast($"已导出高清图片: {path}");
        }
        catch (Exception ex)
        {
            ShowToast("导出失败: " + ex.Message);
        }
    }

    private void HwOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null || HwArmLiftCheck == null || HwCloseOnFoldCheck == null) return;
        _settings.EnableHardwareArmLift = HwArmLiftCheck.IsChecked == true;
        _settings.CloseCameraOnFold = HwCloseOnFoldCheck.IsChecked == true;
        _uvcMonitor.Enabled = _settings.EnableHardwareArmLift;
        _settings.SaveDebounced();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (SettingsModal.Visibility == Visibility.Visible) SettingsModal.Close();
            else if (TeachingTools.IsAnyToolOpen) TeachingTools.CloseAll();
            else if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers();
            else if (_cameraVisible) HideCameraStage();
        }
        else if (e.Key == Key.OemComma && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            ClosePopovers();
            SettingsModal.Open(_settings, _ciBridge.Latest);
        }
        else if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            SaveOhibDocument(forceSaveAs: shift);
            e.Handled = true;
        }
        else if (e.Key == Key.O && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            OpenOhibDialog();
            e.Handled = true;
        }
        else if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            BoardCanvas.Undo();
        }
        else if (e.Key == Key.Y && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            BoardCanvas.Redo();
        }
        else if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) != 0 && !_cameraVisible)
        {
            try
            {
                if (Clipboard.ContainsImage())
                {
                    var bmp = Clipboard.GetImage();
                    if (bmp != null)
                    {
                        BoardCanvas.PasteImageInCenter(bmp);
                        SelectTool(BoardTool.PanSelect);
                        ShowToast("已粘贴剪贴板图片到无限白板");
                    }
                }
            }
            catch { }
        }
        else if (e.Key == Key.F11)
        {
            if (_isFullscreen)
            {
                ExitTrueFullscreen();
            }
            else
            {
                EnterTrueFullscreen();
            }
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _clockTimer.Stop();
        _settings.Save();
        _ciBridge.Dispose();
        _uvcMonitor.Dispose();
        CameraStage.Dispose();
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBanner.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return fallback;
        }
    }

    #endregion
}
