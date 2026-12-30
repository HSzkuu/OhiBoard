using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using OhiBoard.Camera;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public partial class CameraStageControl : UserControl, IDisposable
{
    // R6 Single lifecycle & frame-buffer owner for document camera pipeline
    private readonly CameraSession _cameraSession;
    private List<CameraDeviceDescriptor> _devices = new();
    private List<CameraResolutionOption> _resolutions = new();
    private bool _suppressSelection;

    private WriteableBitmap? _writeableBitmap;
    private D3D11SharedSurface? _d3dSurface;
    private bool _d3dBridgeDisabled;
    public bool IsGpuD3DImageActive => !_d3dBridgeDisabled && _d3dSurface != null && _d3dSurface.IsValid;
    private bool _pendingAutoFitPaperOnFrame;
    private volatile bool _isCapturingStill;
    private HardwareTuningPlan _activeTuning = SystemPerformanceProfiler.Current.AutoTuning;

    // Post-focus whole-paper auto-fit watcher + async album cancellation
    private System.Windows.Threading.DispatcherTimer? _focusWatchTimer;
    private CancellationTokenSource? _visionCts;
    private CancellationTokenSource? _albumCts;
    private int _visionBusy;
    private long _focusWatchStartTicks;
    private double _focusPeakSharpness;
    private int _focusStableTicks;
    private int _renderQueued;
    private long _lastEmptyEnumTicks;

    private double _zoom = 1.0;
    private double _rotation = 0.0;
    private bool _mirrorH = false;
    private double _panX = 0.0;
    private double _panY = 0.0;

    // Touch / Mouse pan, pan-first pinch zoom & free 2-finger twist rotation for live camera (ink follows!)
    private bool _mousePanning;
    private Point _mouseLast;
    private readonly Dictionary<int, (Point Pos, long Ticks)> _touchPts = new();
    private static readonly long StaleTouchTicks = (long)(Stopwatch.Frequency * 2.5);
    private Point _pinchCenter;
    private double _pinchDist;
    private double _pinchInitDist;
    private double _pinchAccumPan;
    private bool _pinchZoomUnlocked;
    private double _pinchAngleDeg;
    private double _pinchInitAngleDeg;
    private bool _pinchRotateUnlocked;
    private bool _suppressAngleSlider;
    private bool _suppressInkSync;
    private int _editingCamQuickSlotIndex = -1;

    // Camera annotation mode & quick pen colors
    private bool _isAnnotating = false;
    private static readonly string[] CamColorPresets =
    [
        "#EF4444", "#2563EB", "#FFFFFF", "#111827",
        "#22C55E", "#F59E0B", "#FACC15", "#A855F7"
    ];
    private readonly List<Color> _recentCamColors =
    [
        (Color)ColorConverter.ConvertFromString("#FFFFFF"),
        (Color)ColorConverter.ConvertFromString("#EF4444"),
        (Color)ColorConverter.ConvertFromString("#2563EB")
    ];

    // FPS counter
    private int _frameCount;
    private DateTime _fpsTime = DateTime.UtcNow;
    public double CurrentCameraFps { get; private set; }
    public int CurrentCameraWidth => _cameraSession.Width;
    public int CurrentCameraHeight => _cameraSession.Height;
    public string CurrentCameraFormat => _cameraSession.ActiveFormatName;
    public bool IsCameraHardwareAccel => _cameraSession.UsingHardwareGpu;
    public bool IsStationaryPowerSaveActive => _cameraSession.IsStationaryPowerSaveActive;

    // Hardware slider suppression
    private bool _suppressPropEvents;
    private CameraPropRange _brightnessRange = new();
    private CameraPropRange _contrastRange = new();
    private CameraPropRange _exposureRange = new();
    private CameraPropRange _focusRange = new();

    public List<CapturedSnapshot> Snapshots { get; } = new();
    public AppSettings Settings { get; set; } = new();

    public event Action<BitmapSource>? PasteToBoardRequested;
    public event Action? ToggleDockModeRequested;
    public event Action? OpenCompareRequested;
    public event Action? OpenSettingsRequested;
    public event Action<string>? ToastMessage;
    public event Action<bool, bool>? StreamingStateChanged; // (isStreaming, isTransitioning)
    public event Action? InkPreferencesChanged;

    public CameraStageControl()
    {
        _suppressInkSync = true;
        InitializeComponent();
        _suppressInkSync = false;

        // Configure transparent whiteboard-grade ink canvas locked to CameraTransformLayer
        CamInkCanvas.Page.BackgroundColor = Colors.Transparent;
        CamInkCanvas.EnableTwoFingerPanZoom = false; // CameraTransformLayer handles unified 2-finger pan/zoom/rotate so ink always stays locked to video!
        CamInkCanvas.ClipToBounds = false;
        CamInkCanvas.PenBrush = BrushStyle.Monoline;
        CamInkCanvas.PenColor = Colors.White;
        CamInkCanvas.HighlighterColor = Color.FromRgb(250, 204, 21);
        CamInkCanvas.PenThickness = 6.0;
        CamInkCanvas.HighlighterThickness = 24.0;
        CamInkCanvas.EraserRadius = 16.0;
        CamInkCanvas.PalmEraserThresholdPx = 32.0;
        CamInkCanvas.RedrawAll();

        CamPenColorDot.Fill = new SolidColorBrush(CamInkCanvas.PenColor);
        CamHighlightColorDot.Fill = new SolidColorBrush(CamInkCanvas.HighlighterColor);
        RebuildCamQuickColors();

        // Auto-dismiss any open camera popover when touching/writing/erasing on stage WITHOUT swallowing the stroke!
        VideoStageHost.PreviewMouseDown += (_, _) => { if (CamPopoverBackdrop.Visibility == Visibility.Visible) CloseCamPopovers(); };
        VideoStageHost.PreviewTouchDown += (_, _) => { if (CamPopoverBackdrop.Visibility == Visibility.Visible) CloseCamPopovers(); };
        VideoStageHost.PreviewStylusDown += (_, _) => { if (CamPopoverBackdrop.Visibility == Visibility.Visible) CloseCamPopovers(); };

        CamPenColorPicker.ColorSelected += c =>
        {
            if (_editingCamQuickSlotIndex < 0 && CamInkCanvas.CurrentTool == BoardTool.Highlighter)
            {
                ApplyCamHighlighterColor(c);
            }
            else
            {
                ApplyCamPenColor(c, recordRecent: true);
                CamBrushPicker.Configure(CamInkCanvas.PenBrush, c);
            }
            UpdateCamThicknessVisuals();
        };
        CamBrushPicker.BrushSelected += style =>
        {
            CamInkCanvas.PenBrush = style;
            Settings.DefaultBrushStyle = style;
            Settings.SaveDebounced();
            InkPreferencesChanged?.Invoke();
        };
        CamEraserPopover.RadiusChanged += r =>
        {
            CamInkCanvas.EraserRadius = r;
            Settings.DefaultEraserRadius = r;
            Settings.SaveDebounced();
            InkPreferencesChanged?.Invoke();
        };
        CamEraserPopover.SlideClearConfirmed += () =>
        {
            CamInkCanvas.ClearPage();
            CloseCamPopovers();
            ToastMessage?.Invoke("已清空展台批注（可点撤销恢复）");
        };

        _cameraSession = new CameraSession(isActivelyAnnotating: () => CamInkCanvas?.IsActivelyWriting == true);
        _cameraSession.LatestFrameAvailable += OnSessionLatestFrameAvailable;
        _cameraSession.StreamingStateChanged += (streaming, transitioning) => StreamingStateChanged?.Invoke(streaming, transitioning);
        _cameraSession.ErrorOccurred += msg => Dispatcher.BeginInvoke(() =>
        {
            StatusOverlay.Visibility = Visibility.Visible;
            StatusText.Text = msg;
        });
    }

    public void ApplySettings(AppSettings settings)
    {
        Settings = settings ?? new AppSettings();
        SyncInkFromSettings();
        ApplyHardwareTuning(SystemPerformanceProfiler.ResolveTuningPlan(Settings));

        _rotation = NormalizeAngle(Settings.DefaultCameraRotation);
        _mirrorH = Settings.CameraMirrorH;
        ApplyTransform();
        UpdateAlbumBadge();
    }

    public void ApplyHardwareTuning(HardwareTuningPlan plan)
    {
        if (plan == null) return;
        _activeTuning = plan;
        _cameraSession.SetTuning(plan);
        CamInkCanvas?.ApplyHardwareTuning(plan);
        if (VideoImage != null)
        {
            RenderOptions.SetBitmapScalingMode(VideoImage, plan.UseLowQualityVideoScaling
                ? BitmapScalingMode.LowQuality
                : (plan.UseHighQualityVideoScaling ? BitmapScalingMode.Fant : BitmapScalingMode.Linear));
        }
    }

    /// <summary>
    /// Pulls shared ink settings (color, brush, thickness, highlighter, eraser, recent 3 colors)
    /// from AppSettings so Camera and Whiteboard always stay 100% in sync!
    /// </summary>
    public void SyncInkFromSettings()
    {
        if (Settings == null || CamInkCanvas == null) return;
        _suppressInkSync = true;
        try
        {
            CamInkCanvas.PenBrush = Settings.DefaultBrushStyle;
            CamInkCanvas.PenColor = ParseCamColor(Settings.DefaultPenColor, Colors.White);
            CamInkCanvas.HighlighterColor = ParseCamColor(Settings.DefaultHighlighterColor, Color.FromRgb(250, 204, 21));
            CamInkCanvas.PenThickness = Math.Clamp(Settings.DefaultPenThickness, 1.0, 28.0);
            CamInkCanvas.HighlighterThickness = Math.Clamp(Settings.DefaultHighlighterThickness, 10.0, 50.0);
            CamInkCanvas.EraserRadius = Math.Clamp(Settings.DefaultEraserRadius, 10.0, 90.0);
            CamInkCanvas.PalmEraserThresholdPx = Settings.PalmEraserThresholdPx;
            CamInkCanvas.MicroStabilizerLevel = Math.Clamp(Settings.MicroStabilizerLevel, 0, 3);

            if (Settings.RecentPenColors is { Count: > 0 })
            {
                _recentCamColors.Clear();
                foreach (string hex in Settings.RecentPenColors.Take(3))
                {
                    _recentCamColors.Add(ParseCamColor(hex, Colors.White));
                }
                while (_recentCamColors.Count < 3) _recentCamColors.Add(Colors.White);
            }

            CamPenColorDot.Fill = new SolidColorBrush(CamInkCanvas.PenColor);
            if (CamHighlightColorDot != null) CamHighlightColorDot.Fill = new SolidColorBrush(CamInkCanvas.HighlighterColor);
            UpdateCamThicknessVisuals();
            RebuildCamQuickColors();
        }
        finally
        {
            _suppressInkSync = false;
        }
    }

    private static Color ParseCamColor(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    /// <summary>
    /// Immediately halts UI-thread WriteableBitmap uploads BEFORE the slide-out animation begins,
    /// ensuring silky 60fps transitions with zero mid-animation frame-copy stalls!
    /// </summary>
    public void PausePresentationForTransition()
    {
        _cameraSession.StageVisible = false;
        StopPostFocusWatcher();
        ResetTouchGestureState();
        CloseCamPopovers();
    }

    public void ClosePopoversPublic() => CloseCamPopovers();

    public void ApplyToolbarLayout(string position, double scale)
    {
        if (CamBottomDock == null || CamDockScale == null) return;
        double s = Math.Clamp(scale, 0.75, 1.35);
        CamDockScale.ScaleX = s;
        CamDockScale.ScaleY = s;

        switch (position)
        {
            case "TopCenter":
                CamBottomDock.HorizontalAlignment = HorizontalAlignment.Center;
                CamBottomDock.VerticalAlignment = VerticalAlignment.Top;
                CamBottomDock.Margin = new Thickness(10, 12, 10, 0);
                break;
            case "BottomLeft":
                CamBottomDock.HorizontalAlignment = HorizontalAlignment.Left;
                CamBottomDock.VerticalAlignment = VerticalAlignment.Bottom;
                CamBottomDock.Margin = new Thickness(14, 0, 10, 12);
                break;
            case "BottomRight":
                CamBottomDock.HorizontalAlignment = HorizontalAlignment.Right;
                CamBottomDock.VerticalAlignment = VerticalAlignment.Bottom;
                CamBottomDock.Margin = new Thickness(10, 0, 14, 12);
                break;
            default: // BottomCenter
                CamBottomDock.HorizontalAlignment = HorizontalAlignment.Center;
                CamBottomDock.VerticalAlignment = VerticalAlignment.Bottom;
                CamBottomDock.Margin = new Thickness(10, 0, 10, 12);
                break;
        }
    }

    public void ApplyStartupCameraSettingsNow()
    {
        _rotation = NormalizeAngle(Settings.DefaultCameraRotation);
        _mirrorH = Settings.CameraMirrorH;
        ApplyTransform();

        if (_cameraSession.IsRunning)
        {
            if (Settings.AutoSelectCameraResolution)
            {
                var plan = SystemPerformanceProfiler.ResolveTuningPlan(Settings.PerformanceMode);
                var optimal = SystemPerformanceProfiler.PickBestResolution(_resolutions, Settings.PerformanceMode);
                int targetW = optimal?.Width ?? plan.RecommendedCamWidth;
                int targetH = optimal?.Height ?? plan.RecommendedCamHeight;
                if ((_cameraSession.Width != targetW || _cameraSession.Height != targetH) &&
                    CameraCombo.SelectedItem is CameraDeviceDescriptor autoDev)
                {
                    StartSelectedCamera(autoDev, targetW, targetH, allowAutoRefine: false);
                    return;
                }
            }
            else if (_cameraSession.Width != Settings.PreferredCameraWidth || _cameraSession.Height != Settings.PreferredCameraHeight)
            {
                if (CameraCombo.SelectedItem is CameraDeviceDescriptor dev)
                {
                    StartSelectedCamera(dev, Settings.PreferredCameraWidth, Settings.PreferredCameraHeight, allowAutoRefine: false);
                    return;
                }
            }
            LoadHardwareProps(applyStartupDefaults: true);
        }
    }

    public void ActivateCamera()
    {
        _cameraSession.StageVisible = true;
        _pendingAutoFitPaperOnFrame = Settings.AutoFitPaperOnCameraOpen;
        CamInkCanvas.PalmEraserThresholdPx = Settings.PalmEraserThresholdPx;
        if (_devices.Count == 0)
        {
            // Throttle repeated empty-device MediaFoundation enumerations during rapid stage toggles (re-scan at most once per 3s unless manual)
            long now = Stopwatch.GetTimestamp();
            if (_lastEmptyEnumTicks == 0 || (now - _lastEmptyEnumTicks) / (double)Stopwatch.Frequency >= 3.0)
            {
                _lastEmptyEnumTicks = now;
                RefreshDevices(autoStart: true);
            }
        }
        else if (!_cameraSession.IsRunning && CameraCombo.SelectedItem is CameraDeviceDescriptor dev)
        {
            StartSelectedCamera(dev);
        }
    }

    public Task WaitForCameraIdleAsync() => _cameraSession.WaitForIdleAsync();

    public async void DeactivateCamera(bool keepWarm)
    {
        _cameraSession.StageVisible = false;
        _pendingAutoFitPaperOnFrame = false;
        StopPostFocusWatcher();
        ResetTouchGestureState();
        CloseCamPopovers();
        CamInkCanvas.ResetActiveInput();
        if (!keepWarm)
        {
            await _cameraSession.StopAsync();
        }
    }

    public void UpdateDockModeLabel(bool isDocked)
    {
        DockModeText.Text = isDocked ? "全屏" : "分屏";
    }

    public void TriggerRotate90() => Rotate90_Click(this, new RoutedEventArgs());
    public void TriggerZoomIn() => ZoomIn_Click(this, new RoutedEventArgs());
    public void TriggerZoomOut() => ZoomOut_Click(this, new RoutedEventArgs());
    public void TriggerSnapshot() => CaptureSnapshot_Click(this, new RoutedEventArgs());

    /// <summary>
    /// Real foreground benchmark hooks for CameraStage: exercise the exact CameraTransformLayer
    /// (zoom, pan, 360° rotation, mirror) and toolbar mode switching without mutating user settings.
    /// </summary>
    public void TestSetTransform(double zoom, double panX, double panY, double rotationDeg, bool mirrorH = false)
    {
        _zoom = Math.Clamp(zoom, 0.5, 8.0);
        _panX = panX;
        _panY = panY;
        _rotation = NormalizeAngle(rotationDeg);
        _mirrorH = mirrorH;
        HighResFramePacer.PulseActivityBoost();
        ApplyTransform();
    }

    public void TestResetTransform()
    {
        ResetTouchGestureState();
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        _rotation = NormalizeAngle(Settings?.DefaultCameraRotation ?? 0);
        _mirrorH = Settings?.CameraMirrorH ?? false;
        ApplyTransform();
    }

    public void TestSelectCamTool(BoardTool tool, bool annotate)
    {
        SelectCamTool(tool, annotate);
    }

    public void TestSetSyntheticVideoFrame(BitmapSource? frame)
    {
        if (VideoImage == null) return;
        if (frame != null)
        {
            VideoImage.Source = frame;
            if (StatusOverlay != null) StatusOverlay.Visibility = Visibility.Collapsed;
        }
        else if (!_cameraSession.IsRunning)
        {
            VideoImage.Source = null;
            if (StatusOverlay != null) StatusOverlay.Visibility = Visibility.Visible;
        }
    }

    public (double Zoom, double PanX, double PanY, double RotationDeg, bool MirrorH, bool IsAnnotating) TestGetTransformState()
        => (_zoom, _panX, _panY, _rotation, _mirrorH, _isAnnotating);

    public BitmapSource? GetCurrentDisplayBitmap()
    {
        var snap = _cameraSession.GrabCurrentDisplayBitmapFrozen();
        if (snap != null) return ApplyCurrentTransformToBitmap(snap);
        if (_writeableBitmap == null) return null;
        var clone = _writeableBitmap.Clone();
        clone.Freeze();
        return ApplyCurrentTransformToBitmap(clone);
    }

    public void Dispose()
    {
        StopPostFocusWatcher();
        try { _albumCts?.Cancel(); _albumCts?.Dispose(); } catch { }
        _albumCts = null;
        _cameraSession.LatestFrameAvailable -= OnSessionLatestFrameAvailable;
        _cameraSession.Dispose();
        _d3dSurface?.Dispose();
        _d3dSurface = null;
    }
}
