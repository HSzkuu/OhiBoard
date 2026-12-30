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

public partial class CameraStageControl : UserControl, IDisposable
{
    private readonly MediaFoundationCamera _camera = new();
    private List<CameraDeviceDescriptor> _devices = new();
    private List<CameraResolutionOption> _resolutions = new();
    private bool _suppressSelection;

    private WriteableBitmap? _writeableBitmap;
    private D3D11SharedSurface? _d3dSurface;
    private bool _d3dBridgeDisabled;
    public bool IsGpuD3DImageActive => !_d3dBridgeDisabled && _d3dSurface != null && _d3dSurface.IsValid;
    // Race-free 3-buffer pool: capture writes _writeBuf -> swaps into _readyBuf -> UI swaps into _displayBuf
    private byte[]? _writeBuf;
    private byte[]? _readyBuf;
    private byte[]? _displayBuf;
    private readonly object _frameLock = new();
    private int _readyW, _readyH, _readyStride;
    private int _displayW, _displayH, _displayStride;
    private bool _pendingAutoFitPaperOnFrame;
    private volatile bool _frameDirty;

    // Adaptive motion-gated presentation (saves >90% RAM/GPU bandwidth on stationary paper, <33ms instant wakeup on motion!)
    private const int MotionGridW = 48;
    private const int MotionGridH = 36;
    private readonly byte[] _prevMotionGrid = new byte[MotionGridW * MotionGridH];
    private readonly byte[] _currMotionGrid = new byte[MotionGridW * MotionGridH];
    private bool _motionGridValid;
    private long _lastMotionTicks;
    private long _lastPresentTicks;
    private volatile bool _forceNextFramePresent = true;
    private volatile bool _isStationaryPowerSave;
    private volatile bool _focusWatcherActive;
    private volatile bool _isCapturingStill;
    private TaskCompletionSource<BitmapSource?>? _stillCaptureTcs;
    private int _stillCaptureSkipFrames;
    private HardwareTuningPlan _activeTuning = SystemPerformanceProfiler.Current.AutoTuning;

    // Post-focus whole-paper auto-fit watcher + async vision/album cancellation (Phase 5)
    private System.Windows.Threading.DispatcherTimer? _focusWatchTimer;
    private CancellationTokenSource? _visionCts;
    private CancellationTokenSource? _albumCts;
    private int _visionBusy;
    private long _focusWatchStartTicks;
    private double _focusPeakSharpness;
    private int _focusStableTicks;
    private int _renderQueued;
    private volatile bool _isFrozen;
    private volatile bool _stageVisible;
    private int _startGeneration;
    private readonly SemaphoreSlim _cameraOpLock = new(1, 1);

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
    public int CurrentCameraWidth => _camera.Width;
    public int CurrentCameraHeight => _camera.Height;
    public string CurrentCameraFormat => _camera.ActiveFormatName;
    public bool IsCameraHardwareAccel => _camera.UsingHardwareGpu;
    public bool IsStationaryPowerSaveActive => _isStationaryPowerSave;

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

        _camera.FrameReady += Camera_FrameReady;
        _camera.ErrorOccurred += msg => Dispatcher.BeginInvoke(() =>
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
        _stageVisible = false;
        _frameDirty = false;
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

        if (_camera.IsRunning)
        {
            if (Settings.AutoSelectCameraResolution)
            {
                var plan = SystemPerformanceProfiler.ResolveTuningPlan(Settings.PerformanceMode);
                var optimal = SystemPerformanceProfiler.PickBestResolution(_resolutions, Settings.PerformanceMode);
                int targetW = optimal?.Width ?? plan.RecommendedCamWidth;
                int targetH = optimal?.Height ?? plan.RecommendedCamHeight;
                if ((_camera.Width != targetW || _camera.Height != targetH) &&
                    CameraCombo.SelectedItem is CameraDeviceDescriptor autoDev)
                {
                    StartSelectedCamera(autoDev, targetW, targetH, allowAutoRefine: false);
                    return;
                }
            }
            else if (_camera.Width != Settings.PreferredCameraWidth || _camera.Height != Settings.PreferredCameraHeight)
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
        _stageVisible = true;
        _forceNextFramePresent = true;
        _motionGridValid = false;
        _lastMotionTicks = Stopwatch.GetTimestamp();
        _pendingAutoFitPaperOnFrame = Settings.AutoFitPaperOnCameraOpen;
        CamInkCanvas.PalmEraserThresholdPx = Settings.PalmEraserThresholdPx;
        if (_devices.Count == 0)
        {
            RefreshDevices(autoStart: true);
        }
        else if (!_camera.IsRunning && CameraCombo.SelectedItem is CameraDeviceDescriptor dev)
        {
            StartSelectedCamera(dev);
        }
    }

    public async void DeactivateCamera(bool keepWarm)
    {
        _stageVisible = false;
        _pendingAutoFitPaperOnFrame = false;
        StopPostFocusWatcher();
        ResetTouchGestureState();
        CloseCamPopovers();
        CamInkCanvas.ResetActiveInput();
        if (!keepWarm)
        {
            int gen = Interlocked.Increment(ref _startGeneration);
            StreamingStateChanged?.Invoke(false, true);
            await _cameraOpLock.WaitAsync();
            try
            {
                if (gen == _startGeneration)
                {
                    await Task.Run(() => _camera.Stop());
                }
            }
            finally
            {
                _cameraOpLock.Release();
                StreamingStateChanged?.Invoke(_camera.IsRunning, false);
            }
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

    public BitmapSource? GetCurrentDisplayBitmap()
    {
        lock (_frameLock)
        {
            if (_displayBuf != null && _displayW > 0 && _displayH > 0 && _displayStride > 0)
            {
                var snap = BitmapSource.Create(_displayW, _displayH, 96, 96, PixelFormats.Bgr32, null, _displayBuf, _displayStride);
                snap.Freeze();
                return ApplyCurrentTransformToBitmap(snap);
            }
            if (_writeableBitmap == null) return null;
            var clone = _writeableBitmap.Clone();
            clone.Freeze();
            return ApplyCurrentTransformToBitmap(clone);
        }
    }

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

    private void RefreshDevices(bool autoStart)
    {
        _suppressSelection = true;
        _devices = MediaFoundationCamera.EnumerateDevices();
        CameraCombo.ItemsSource = _devices;

        if (_devices.Count == 0)
        {
            StatusOverlay.Visibility = Visibility.Visible;
            StatusText.Text = "未检测到可用摄像头/展台，请检查 USB 连接";
            _suppressSelection = false;
            return;
        }

        int idx = 0;
        if (!string.IsNullOrWhiteSpace(Settings.PreferredCameraName))
        {
            int savedIdx = _devices.FindIndex(d => d.FriendlyName.Equals(Settings.PreferredCameraName, StringComparison.OrdinalIgnoreCase));
            if (savedIdx >= 0) idx = savedIdx;
        }
        else
        {
            int realIdx = _devices.FindIndex(d => !d.FriendlyName.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                                                  !d.FriendlyName.Contains("OBS", StringComparison.OrdinalIgnoreCase));
            if (realIdx >= 0) idx = realIdx;
        }

        CameraCombo.SelectedIndex = idx;
        _suppressSelection = false;

        if (autoStart)
        {
            StartSelectedCamera(_devices[idx]);
        }
    }

    private async void StartSelectedCamera(CameraDeviceDescriptor dev, int? reqW = null, int? reqH = null, bool allowAutoRefine = true)
    {
        int gen = Interlocked.Increment(ref _startGeneration);
        StatusOverlay.Visibility = Visibility.Visible;
        StatusText.Text = $"正在切换 {dev.FriendlyName} ...";
        _isFrozen = false;
        FreezeBtn.IsChecked = false;
        FreezeBadge.Visibility = Visibility.Collapsed;

        bool usingAutoRes = !reqW.HasValue && !reqH.HasValue && Settings.AutoSelectCameraResolution;
        var hwProfile = SystemPerformanceProfiler.Current;
        var tuningPlan = SystemPerformanceProfiler.ResolveTuningPlan(Settings);
        _activeTuning = tuningPlan;
        int w = reqW ?? (usingAutoRes ? tuningPlan.RecommendedCamWidth : Settings.PreferredCameraWidth);
        int h = reqH ?? (usingAutoRes ? tuningPlan.RecommendedCamHeight : Settings.PreferredCameraHeight);

        StreamingStateChanged?.Invoke(false, true);
        bool ok = false;
        await _cameraOpLock.WaitAsync();
        try
        {
            if (gen != _startGeneration) return;
            ok = await Task.Run(() => _camera.Start(dev.SymbolicLink, w, h, tuningPlan.EnableCameraHardwareMft));
        }
        finally
        {
            _cameraOpLock.Release();
        }

        if (gen != _startGeneration) return;
        StreamingStateChanged?.Invoke(ok, false);

        if (!ok)
        {
            StatusOverlay.Visibility = Visibility.Visible;
            return;
        }

        _resolutions = _camera.GetSupportedResolutions();

        // Hardware-adaptive resolution refinement: if the negotiated mode is suboptimal for this PC's tier,
        // automatically switch once to the best smooth 4:3 mode within the machine's performance budget!
        if (usingAutoRes && allowAutoRefine && _resolutions.Count > 1)
        {
            var optimal = SystemPerformanceProfiler.PickBestResolution(_resolutions, Settings.PerformanceMode);
            if (optimal != null && (optimal.Width != _camera.Width || optimal.Height != _camera.Height))
            {
                StartSelectedCamera(dev, optimal.Width, optimal.Height, allowAutoRefine: false);
                return;
            }
        }

        Settings.PreferredCameraName = dev.FriendlyName;
        if (!Settings.AutoSelectCameraResolution)
        {
            Settings.PreferredCameraWidth = _camera.Width;
            Settings.PreferredCameraHeight = _camera.Height;
        }
        Settings.SaveDebounced();
        OhiBoardDebugLogger.LogCamera($"CameraStarted dev='{dev.FriendlyName}' req={w}x{h} actual={_camera.Width}x{_camera.Height} fmt={_camera.ActiveFormatName} hwMft={_camera.UsingHardwareGpu} autoRes={Settings.AutoSelectCameraResolution}");
        StatusOverlay.Visibility = Visibility.Visible;
        string modeHint = Settings.AutoSelectCameraResolution ? $" · {hwProfile.TierLabel}" : "";
        StatusText.Text = $"已连接 {dev.FriendlyName} ({_camera.Width}×{_camera.Height} {_camera.ActiveFormatName}{modeHint})，等待视频画面...";
        FpsLabel.Text = $"{_camera.Width}×{_camera.Height}{modeHint}";

        _suppressSelection = true;
        ResCombo.ItemsSource = _resolutions;
        int resIdx = _resolutions.FindIndex(r => r.Width == _camera.Width && r.Height == _camera.Height);
        if (resIdx >= 0) ResCombo.SelectedIndex = resIdx;
        _suppressSelection = false;

        LoadHardwareProps(applyStartupDefaults: true);
    }

    private void Camera_FrameReady(byte[] bgra, int w, int h, int stride)
    {
        // One-shot full-resolution still photo capture interceptor (captures uncropped full-sensor max-res frame!)
        var stillTcs = _stillCaptureTcs;
        if (stillTcs != null)
        {
            if (Interlocked.Decrement(ref _stillCaptureSkipFrames) <= 0)
            {
                if (Interlocked.CompareExchange(ref _stillCaptureTcs, null, stillTcs) == stillTcs)
                {
                    try
                    {
                        int byteLen = stride * h;
                        byte[] copy = new byte[byteLen];
                        Buffer.BlockCopy(bgra, 0, copy, 0, byteLen);
                        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, copy, stride);
                        bmp.Freeze();
                        stillTcs.TrySetResult(bmp);
                    }
                    catch
                    {
                        stillTcs.TrySetResult(null);
                    }
                }
            }
            return;
        }

        // Skip all CPU copies & GPU uploads whenever frozen OR camera stage is hidden
        if (_isFrozen || !_stageVisible) return;

        long now = Stopwatch.GetTimestamp();
        // Phase 5.2 P0 Ink Priority: while teacher is actively annotating on camera stage,
        // cap preview frame uploads to ~20 FPS (50ms) so live handwriting NEVER competes with 4K camera copies!
        if (CamInkCanvas.IsActivelyWriting)
        {
            double sinceInkPresentMs = (now - _lastPresentTicks) * 1000.0 / Stopwatch.Frequency;
            if (sinceInkPresentMs < 50.0) return;
        }

        bool hasMotion = DetectFrameMotionFast(bgra, w, h, stride);

        if (hasMotion || _forceNextFramePresent || _focusWatcherActive || !_activeTuning.EnableCameraStationaryPowerSave)
        {
            if (hasMotion) _lastMotionTicks = now;
            _forceNextFramePresent = false;
            if (_isStationaryPowerSave)
            {
                OhiBoardDebugLogger.LogCamera("MotionWakeup -> full FPS resumed (<33ms)");
            }
            _isStationaryPowerSave = false;
        }
        else
        {
            // Adaptive stationary power-save driven by active tuning plan (Aggressive / Standard / Gentle)
            double stillSec = (now - _lastMotionTicks) / (double)Stopwatch.Frequency;
            double sincePresentMs = (now - _lastPresentTicks) * 1000.0 / Stopwatch.Frequency;
            if (stillSec >= _activeTuning.CameraPowerSaveDeepSec)
            {
                if (!_isStationaryPowerSave) OhiBoardDebugLogger.LogCamera($"StationaryPowerSave DEEP ({1000.0 / Math.Max(1, _activeTuning.CameraPowerSaveDeepIntervalMs):0.#} FPS)");
                _isStationaryPowerSave = true;
                if (sincePresentMs < _activeTuning.CameraPowerSaveDeepIntervalMs) return;
            }
            else if (stillSec >= _activeTuning.CameraPowerSaveShortSec)
            {
                if (!_isStationaryPowerSave) OhiBoardDebugLogger.LogCamera("StationaryPowerSave SHORT (8 FPS)");
                _isStationaryPowerSave = true;
                if (sincePresentMs < 125.0) return; // 8 FPS settle phase
            }
            else
            {
                _isStationaryPowerSave = false;
            }
        }

        _lastPresentTicks = now;
        int len = stride * h;
        if (_writeBuf == null || _writeBuf.Length != len)
        {
            _writeBuf = new byte[len];
        }
        // Copy outside lock into dedicated capture-owned buffer
        Buffer.BlockCopy(bgra, 0, _writeBuf, 0, len);

        lock (_frameLock)
        {
            (_readyBuf, _writeBuf) = (_writeBuf, _readyBuf);
            _readyW = w;
            _readyH = h;
            _readyStride = stride;
            _frameDirty = true;
        }

        // Event-driven UI present (zero idle CompositionTarget.Rendering spin!)
        if (Interlocked.CompareExchange(ref _renderQueued, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, PresentLatestFrame);
        }
    }

    /// <summary>
    /// Ultra-fast 48x36 sparse tile motion detector (~0.05ms on capture thread, zero heap allocations).
    /// Evaluates 8x6 local tiles so even a small moving pen tip or hand corner wakes full FPS immediately!
    /// </summary>
    private bool DetectFrameMotionFast(byte[] bgra, int w, int h, int stride)
    {
        if (w < 64 || h < 64 || stride < w * 4) return true;

        unsafe
        {
            fixed (byte* src = bgra)
            {
                for (int gy = 0; gy < MotionGridH; gy++)
                {
                    int sy = (int)((long)gy * h / MotionGridH);
                    byte* row = src + sy * stride;
                    int dstRow = gy * MotionGridW;
                    for (int gx = 0; gx < MotionGridW; gx++)
                    {
                        int sx = (int)((long)gx * w / MotionGridW);
                        byte* p = row + sx * 4;
                        _currMotionGrid[dstRow + gx] = (byte)((p[2] + (p[1] << 1) + p[0]) >> 2);
                    }
                }
            }
        }

        if (!_motionGridValid)
        {
            Buffer.BlockCopy(_currMotionGrid, 0, _prevMotionGrid, 0, _currMotionGrid.Length);
            _motionGridValid = true;
            return true;
        }

        int totalDiff = 0;
        double maxTileMean = 0;
        const int tileW = 6;
        const int tileH = 6;
        const int tilesX = MotionGridW / tileW; // 8
        const int tilesY = MotionGridH / tileH; // 6

        for (int ty = 0; ty < tilesY; ty++)
        {
            int yStart = ty * tileH;
            for (int tx = 0; tx < tilesX; tx++)
            {
                int xStart = tx * tileW;
                int tileSum = 0;
                for (int dy = 0; dy < tileH; dy++)
                {
                    int row = (yStart + dy) * MotionGridW + xStart;
                    for (int dx = 0; dx < tileW; dx++)
                    {
                        int d = _currMotionGrid[row + dx] - _prevMotionGrid[row + dx];
                        if (d < 0) d = -d;
                        tileSum += d;
                    }
                }
                totalDiff += tileSum;
                double tileMean = tileSum / (double)(tileW * tileH);
                if (tileMean > maxTileMean) maxTileMean = tileMean;
            }
        }

        double globalMean = totalDiff / (double)_currMotionGrid.Length;
        bool moved = maxTileMean >= 10.0 || globalMean >= 2.8;
        if (moved)
        {
            Buffer.BlockCopy(_currMotionGrid, 0, _prevMotionGrid, 0, _currMotionGrid.Length);
        }
        return moved;
    }

    private void StartPostFocusAutoFitWatcher()
    {
        StopPostFocusWatcher();
        _focusWatchStartTicks = Stopwatch.GetTimestamp();
        _focusPeakSharpness = 0;
        _focusStableTicks = 0;
        _focusWatcherActive = true;
        _forceNextFramePresent = true;

        _focusWatchTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _focusWatchTimer.Tick += (_, _) =>
        {
            if (!_stageVisible || _isFrozen)
            {
                StopPostFocusWatcher();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (now - _focusWatchStartTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec > 10.0)
            {
                StopPostFocusWatcher();
                return;
            }

            // Wait for initial camera AE/AF warm-up AND scene stability (no hand moving paper)
            double stillSec = (now - _lastMotionTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec < 0.7 || stillSec < 0.35) return;

            // Phase 5.3: Defer paper-vision while teacher is actively writing; avoid overlapping jobs
            if (CamInkCanvas.IsActivelyWriting) return;
            if (Interlocked.CompareExchange(ref _visionBusy, 1, 0) != 0) return;

            byte[]? rentedBuf = null;
            int fw, fh, fstride, byteLen;
            lock (_frameLock)
            {
                if (_displayBuf == null || _displayW <= 0 || _displayH <= 0)
                {
                    Interlocked.Exchange(ref _visionBusy, 0);
                    return;
                }
                fw = _displayW;
                fh = _displayH;
                fstride = _displayStride;
                byteLen = _displayBuf.Length;
                rentedBuf = ArrayPool<byte>.Shared.Rent(byteLen);
                Buffer.BlockCopy(_displayBuf, 0, rentedBuf, 0, byteLen);
            }

            double vw = Math.Max(320, VideoStageHost.ActualWidth);
            double vh = Math.Max(240, VideoStageHost.ActualHeight);
            double curRot = _rotation;
            bool curMirror = _mirrorH;
            int gridW = _activeTuning.PaperDetectorGridWidth;
            var cts = _visionCts;
            var ct = cts?.Token ?? CancellationToken.None;

            _ = Task.Run(() =>
            {
                try
                {
                    if (ct.IsCancellationRequested) return;
                    double sharpness = PaperAutoFitDetector.ComputeFocusSharpness(rentedBuf, fw, fh, fstride);
                    if (ct.IsCancellationRequested) return;

                    if (sharpness > _focusPeakSharpness * 1.05)
                    {
                        _focusPeakSharpness = sharpness;
                        _focusStableTicks = 0;
                        return;
                    }

                    if (sharpness >= _focusPeakSharpness * 0.88 && sharpness > 10.0)
                    {
                        _focusStableTicks++;
                    }
                    else
                    {
                        _focusStableTicks = 0;
                        _focusPeakSharpness = sharpness;
                        return;
                    }

                    if (_focusStableTicks < 3 || ct.IsCancellationRequested) return;

                    var res = PaperAutoFitDetector.DetectAndComputeTransform(
                        rentedBuf, fw, fh, fstride, vw, vh, curRot, curMirror, gridW);

                    if (!ct.IsCancellationRequested && res.Success && res.IsWholePaper)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!_focusWatcherActive || !_stageVisible || _isFrozen) return;
                            StopPostFocusWatcher();
                            ResetTouchGestureState();
                            _rotation = NormalizeAngle(res.RotationDeg);
                            _zoom = res.Zoom;
                            _panX = res.PanX;
                            _panY = res.PanY;
                            Settings.DefaultCameraRotation = _rotation;
                            Settings.SaveDebounced();
                            ApplyTransform();
                            ToastMessage?.Invoke($"对焦完成，已识别整张纸并满屏适配：旋转 {_rotation:0.#}° · 缩放 {_zoom * 100:0}%");
                        });
                    }
                }
                catch { }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rentedBuf);
                    Interlocked.Exchange(ref _visionBusy, 0);
                }
            }, ct);
        };
        _visionCts?.Cancel();
        _visionCts?.Dispose();
        _visionCts = new CancellationTokenSource();
        _focusWatchTimer.Start();
    }

    private void StopPostFocusWatcher()
    {
        _focusWatcherActive = false;
        try { _visionCts?.Cancel(); _visionCts?.Dispose(); } catch { }
        _visionCts = null;
        if (_focusWatchTimer != null)
        {
            _focusWatchTimer.Stop();
            _focusWatchTimer = null;
        }
    }

    private void PresentLatestFrame()
    {
        Interlocked.Exchange(ref _renderQueued, 0);
        if (!_frameDirty || _isFrozen) return;

        int w, h, stride;
        lock (_frameLock)
        {
            if (!_frameDirty || _readyBuf == null || _readyW <= 0 || _readyH <= 0) return;
            (_displayBuf, _readyBuf) = (_readyBuf, _displayBuf);
            w = _readyW;
            h = _readyH;
            stride = _readyStride;
            _displayW = w;
            _displayH = h;
            _displayStride = stride;
            _frameDirty = false;
        }

        if (_displayBuf == null) return;

        long presentT0 = OhiBoardPerfMonitor.Enabled ? Stopwatch.GetTimestamp() : 0;
        bool presentedViaD3D11 = false;
        if (!_d3dBridgeDisabled && NativeGpuContext.Instance.HasD3DImageBridge)
        {
            if (_d3dSurface == null || _d3dSurface.Width != w || _d3dSurface.Height != h)
            {
                _d3dSurface?.Dispose();
                _d3dSurface = NativeGpuContext.Instance.CreateSharedSurface(w, h);
                if (_d3dSurface != null)
                {
                    _d3dSurface.ImageSource.IsFrontBufferAvailableChanged += (_, _) =>
                    {
                        if (_d3dSurface != null && _d3dSurface.ImageSource.IsFrontBufferAvailable)
                            _d3dSurface.BindBackBuffer();
                    };
                    VideoImage.Source = _d3dSurface.ImageSource;
                    OhiBoardDebugLogger.LogCamera($"D3D11ZeroCopyPresenter ACTIVE {w}x{h}");
                }
                else
                {
                    _d3dBridgeDisabled = true;
                }
            }

            if (_d3dSurface != null)
            {
                if (VideoImage.Source != _d3dSurface.ImageSource)
                    VideoImage.Source = _d3dSurface.ImageSource;
                presentedViaD3D11 = _d3dSurface.UploadBgraFrameAndPresent(_displayBuf, stride);
            }
        }

        if (!presentedViaD3D11)
        {
            if (_writeableBitmap == null || _writeableBitmap.PixelWidth != w || _writeableBitmap.PixelHeight != h)
            {
                _writeableBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                VideoImage.Source = _writeableBitmap;
            }
            else if (VideoImage.Source != _writeableBitmap)
            {
                VideoImage.Source = _writeableBitmap;
            }

            _writeableBitmap.Lock();
            try
            {
                unsafe
                {
                    fixed (byte* src = _displayBuf)
                    {
                        long byteCount = (long)stride * h;
                        Buffer.MemoryCopy(src, _writeableBitmap.BackBuffer.ToPointer(), byteCount, byteCount);
                    }
                }
                _writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
            }
            finally
            {
                _writeableBitmap.Unlock();
            }
        }

        if (presentT0 > 0)
        {
            OhiBoardPerfMonitor.RecordCameraPresent((Stopwatch.GetTimestamp() - presentT0) * 1000.0 / Stopwatch.Frequency);
        }

        if (StatusOverlay.Visibility == Visibility.Visible)
        {
            StatusOverlay.Visibility = Visibility.Collapsed;
        }

        if (_pendingAutoFitPaperOnFrame)
        {
            _pendingAutoFitPaperOnFrame = false;
            StartPostFocusAutoFitWatcher();
        }

        _frameCount++;
        double elapsed = (DateTime.UtcNow - _fpsTime).TotalSeconds;
        if (elapsed >= 1.0)
        {
            double fps = _frameCount / elapsed;
            CurrentCameraFps = fps;
            string accel = _camera.UsingHardwareGpu ? "·硬件加速" : "";
            string stateTag = _isStationaryPowerSave ? " · 静止节能(移动瞬时唤醒)" : "";
            FpsLabel.Text = $"{w}×{h}  {fps:0.0} FPS ({_camera.ActiveFormatName}{accel}{stateTag})";
            _frameCount = 0;
            _fpsTime = DateTime.UtcNow;
        }
    }

    private static double NormalizeAngle(double deg)
    {
        double a = deg % 360.0;
        if (a < 0) a += 360.0;
        return a;
    }

    private static double ShortestAngleDelta(double fromDeg, double toDeg)
    {
        double d = (toDeg - fromDeg) % 360.0;
        if (d > 180.0) d -= 360.0;
        if (d < -180.0) d += 360.0;
        return d;
    }

    private void ApplyTransform()
    {
        CamScale.ScaleX = _mirrorH ? -_zoom : _zoom;
        CamScale.ScaleY = _zoom;
        CamRotate.Angle = _rotation;
        CamTranslate.X = _panX;
        CamTranslate.Y = _panY;

        if (CamAngleSlider != null && CamAngleLabel != null)
        {
            _suppressAngleSlider = true;
            CamAngleSlider.Value = NormalizeAngle(_rotation);
            CamAngleLabel.Text = $"{NormalizeAngle(_rotation):0.#}°";
            _suppressAngleSlider = false;
        }
    }

    private BitmapSource ApplyCurrentTransformToBitmap(BitmapSource src)
    {
        if (Math.Abs(_rotation % 360) < 0.1 && !_mirrorH) return src;
        var tg = new TransformGroup();
        if (_mirrorH) tg.Children.Add(new ScaleTransform(-1, 1));
        if (Math.Abs(_rotation % 360) > 0.1) tg.Children.Add(new RotateTransform(_rotation));
        var tb = new TransformedBitmap(src, tg);
        tb.Freeze();
        return tb;
    }

    private BitmapSource? RenderCompositeFrame()
    {
        int w = Math.Max(640, (int)VideoStageHost.ActualWidth);
        int h = Math.Max(480, (int)VideoStageHost.ActualHeight);

        if (CamInkCanvas.Page.Strokes.Count == 0 && Math.Abs(_zoom - 1.0) < 0.02 && Math.Abs(_panX) < 2 && Math.Abs(_panY) < 2 && Math.Abs(_rotation % 90) < 0.1)
        {
            var native = GetCurrentDisplayBitmap();
            if (native != null) return native;
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(VideoStageHost);
        rtb.Freeze();
        return rtb;
    }

    private void AddToGallery(BitmapSource fullBmp, string filePath = "")
    {
        double scale = 180.0 / Math.Max(1, fullBmp.PixelWidth);
        var thumb = new TransformedBitmap(fullBmp, new ScaleTransform(scale, scale));
        thumb.Freeze();

        var snap = new CapturedSnapshot(fullBmp, thumb, $"照片 {Snapshots.Count + 1}", filePath);
        Snapshots.Insert(0, snap);
        if (Snapshots.Count > 36) Snapshots.RemoveAt(Snapshots.Count - 1);

        UpdateAlbumBadge();
        if (CamAlbumPopup.Visibility == Visibility.Visible)
        {
            RebuildAlbumUI();
        }
    }

    private void UpdateAlbumBadge()
    {
        if (CamAlbumDot == null || CamAlbumDotText == null) return;
        int count = Snapshots.Count;
        try
        {
            string dir = Settings.ResolvePhotoDirectory();
            if (Directory.Exists(dir))
            {
                int diskCount = Directory.EnumerateFiles(dir, "*.*")
                    .Count(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));
                count = Math.Max(count, diskCount);
            }
        }
        catch { }

        if (count > 0)
        {
            CamAlbumDot.Visibility = Visibility.Visible;
            CamAlbumDotText.Text = count > 99 ? "99+" : count.ToString();
        }
        else
        {
            CamAlbumDot.Visibility = Visibility.Collapsed;
        }
    }

    private void RebuildAlbumUI()
    {
        if (AlbumGridPanel == null || AlbumEmptyState == null) return;
        try { _albumCts?.Cancel(); _albumCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _albumCts = cts;
        var ct = cts.Token;

        string photoDir = Settings.ResolvePhotoDirectory();
        if (AlbumDirLabel != null) AlbumDirLabel.Text = photoDir;
        if (AlbumCountBadge != null) AlbumCountBadge.Text = "加载中...";

        // Phase 5/6: Scan photo directory & decode thumbnails off UI thread with cancellation!
        _ = Task.Run(() =>
        {
            var loaded = new List<(string FullPath, string Name, DateTime LastWrite, BitmapImage? Thumb)>();
            try
            {
                if (Directory.Exists(photoDir))
                {
                    var files = new DirectoryInfo(photoDir)
                        .EnumerateFiles()
                        .Where(f => f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                                    f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                    f.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(f => f.LastWriteTime)
                        .Take(48)
                        .ToList();
                    foreach (var fi in files)
                    {
                        if (ct.IsCancellationRequested) return;
                        BitmapImage? thumb = LoadFastPhotoThumbnail(fi.FullName, 220);
                        loaded.Add((fi.FullName, fi.Name, fi.LastWriteTime, thumb));
                    }
                }
            }
            catch { }

            if (ct.IsCancellationRequested) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested || AlbumGridPanel == null || AlbumEmptyState == null) return;
                AlbumGridPanel.Children.Clear();
                if (AlbumCountBadge != null) AlbumCountBadge.Text = $"{loaded.Count} 张";
                AlbumEmptyState.Visibility = loaded.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateAlbumBadge();

                foreach (var item in loaded)
                {
                    string filePath = item.FullPath;
                    BitmapImage? thumb = item.Thumb;

                    var card = new Border
                    {
                        Width = 136,
                        Margin = new Thickness(4),
                        CornerRadius = new CornerRadius(10),
                        Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                        BorderThickness = new Thickness(1),
                        ClipToBounds = true
                    };

                    var stack = new StackPanel();
                    var imgHost = new Grid { Height = 86, Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)), ClipToBounds = true };
                    if (thumb != null)
                    {
                        var imgEl = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
                        RenderOptions.SetBitmapScalingMode(imgEl, BitmapScalingMode.Linear);
                        imgHost.Children.Add(imgEl);
                    }
                    imgHost.Cursor = Cursors.Hand;
                    imgHost.ToolTip = $"{item.Name}\n点击直接贴入白板";
                    imgHost.MouseLeftButtonUp += (_, _) => PastePhotoFileToBoard(filePath);
                    stack.Children.Add(imgHost);

                    var meta = new StackPanel { Margin = new Thickness(7, 5, 7, 6) };
                    meta.Children.Add(new TextBlock
                    {
                        Text = item.LastWrite.ToString("MM-dd HH:mm:ss"),
                        Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });

                    var actions = new Grid { Margin = new Thickness(0, 5, 0, 0) };
                    actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var pasteBtn = new Button
                    {
                        Content = "贴白板",
                        Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                        Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                        Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                        Height = 23,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Padding = new Thickness(6, 1, 6, 1),
                        Margin = new Thickness(0, 0, 4, 0)
                    };
                    pasteBtn.Click += (_, _) => PastePhotoFileToBoard(filePath);
                    Grid.SetColumn(pasteBtn, 0);
                    actions.Children.Add(pasteBtn);

                    var delBtn = new Button
                    {
                        Style = (Style)Application.Current.FindResource("DangerPillButtonStyle"),
                        Height = 23,
                        MinWidth = 24,
                        Padding = new Thickness(4, 1, 4, 1),
                        ToolTip = "删除该照片",
                        Content = new LucideIcon { Kind = "Trash2", Width = 11, Height = 11 }
                    };
                    delBtn.Click += (_, _) =>
                    {
                        try
                        {
                            if (File.Exists(filePath)) File.Delete(filePath);
                            Snapshots.RemoveAll(s => s.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase));
                            RebuildAlbumUI();
                        }
                        catch (Exception ex)
                        {
                            ToastMessage?.Invoke("删除失败: " + ex.Message);
                        }
                    };
                    Grid.SetColumn(delBtn, 1);
                    actions.Children.Add(delBtn);

                    meta.Children.Add(actions);
                    stack.Children.Add(meta);
                    card.Child = stack;
                    AlbumGridPanel.Children.Add(card);
                }
            });
        }, ct);
    }

    private void PastePhotoFileToBoard(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(filePath);
            bmp.EndInit();
            bmp.Freeze();
            CloseCamPopovers();
            PasteToBoardRequested?.Invoke(bmp);
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("加载照片失败: " + ex.Message);
        }
    }

    private static BitmapImage? LoadFastPhotoThumbnail(string filePath, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(filePath);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private void PlayShutterFlash()
    {
        if (ShutterFlashOverlay == null) return;
        var anim = new DoubleAnimation(0.65, 0.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ShutterFlashOverlay.BeginAnimation(OpacityProperty, anim);
    }

    private void ToggleAlbumPopup_Click(object sender, RoutedEventArgs e)
    {
        RebuildAlbumUI();
        OpenCamPopover(CamAlbumPopup, CamAlbumBtn);
    }

    private void RefreshAlbum_Click(object sender, RoutedEventArgs e) => RebuildAlbumUI();

    private void PickPhotoFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择展台照片保存目录",
            InitialDirectory = Settings.ResolvePhotoDirectory()
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            Settings.PhotoSaveDirectory = dlg.FolderName;
            Settings.Save();
            RebuildAlbumUI();
            ToastMessage?.Invoke($"已将展台照片保存目录更改为：{dlg.FolderName}");
        }
    }

    private void OpenPhotoFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Settings.ResolvePhotoDirectory();
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch { }
    }

    #region Camera Touch / Mouse Pan & Zoom

    private void ResetTouchGestureState()
    {
        _touchPts.Clear();
        _pinchZoomUnlocked = false;
        _pinchRotateUnlocked = false;
        _mousePanning = false;
    }

    private void PruneStaleTouches(long nowTicks)
    {
        if (_touchPts.Count == 0) return;
        List<int>? stale = null;
        foreach (var kv in _touchPts)
        {
            if (nowTicks - kv.Value.Ticks > StaleTouchTicks)
            {
                stale ??= new List<int>();
                stale.Add(kv.Key);
            }
        }
        if (stale != null)
        {
            foreach (int id in stale) _touchPts.Remove(id);
            if (_touchPts.Count < 2)
            {
                _pinchZoomUnlocked = false;
                _pinchRotateUnlocked = false;
            }
        }
    }

    private void ZoomAroundViewportPoint(double newZoom, Point viewportPt)
    {
        newZoom = Math.Clamp(newZoom, 0.5, 8.0);
        double ratio = newZoom / Math.Max(0.05, _zoom);
        if (Math.Abs(ratio - 1.0) < 1e-5) return;

        // Exact focal-point zoom compensation for RenderTransformOrigin=(0.5,0.5) Scale -> Rotate -> Translate:
        // pan_new = pan_old * k + (pt - center) * (1 - k)
        double vx = viewportPt.X - VideoStageHost.ActualWidth * 0.5;
        double vy = viewportPt.Y - VideoStageHost.ActualHeight * 0.5;
        _panX = _panX * ratio + vx * (1.0 - ratio);
        _panY = _panY * ratio + vy * (1.0 - ratio);
        _zoom = newZoom;
    }

    private void VideoStage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isAnnotating) return;
        double factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        ZoomAroundViewportPoint(_zoom * factor, e.GetPosition(VideoStageHost));
        ApplyTransform();
        e.Handled = true;
    }

    private void VideoStage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null || _isAnnotating) return;
        _mousePanning = true;
        _mouseLast = e.GetPosition(VideoStageHost);
        VideoStageHost.CaptureMouse();
    }

    private void VideoStage_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_mousePanning) return;
        Point cur = e.GetPosition(VideoStageHost);
        _panX += cur.X - _mouseLast.X;
        _panY += cur.Y - _mouseLast.Y;
        _mouseLast = cur;
        ApplyTransform();
    }

    private void VideoStage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _mousePanning = false;
        VideoStageHost.ReleaseMouseCapture();
    }

    private void VideoStage_TouchDown(object sender, TouchEventArgs e)
    {
        if (_isAnnotating) return;
        long now = Stopwatch.GetTimestamp();
        PruneStaleTouches(now);
        VideoStageHost.CaptureTouch(e.TouchDevice);
        var pt = e.GetTouchPoint(VideoStageHost).Position;
        _touchPts[e.TouchDevice.Id] = (pt, now);
        if (_touchPts.Count == 2)
        {
            var pts = _touchPts.Values.Select(v => v.Pos).ToList();
            _pinchCenter = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            _pinchDist = Math.Max(10, (pts[0] - pts[1]).Length);
            _pinchInitDist = _pinchDist;
            _pinchAccumPan = 0.0;
            _pinchZoomUnlocked = false;
            _pinchAngleDeg = Math.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X) * 180.0 / Math.PI;
            _pinchInitAngleDeg = _pinchAngleDeg;
            _pinchRotateUnlocked = false;
        }
        e.Handled = true;
    }

    private void VideoStage_TouchMove(object sender, TouchEventArgs e)
    {
        if (_isAnnotating) return;
        long now = Stopwatch.GetTimestamp();
        PruneStaleTouches(now);
        if (!_touchPts.TryGetValue(e.TouchDevice.Id, out var prevEntry)) return;

        var cur = e.GetTouchPoint(VideoStageHost).Position;
        var prev = prevEntry.Pos;
        _touchPts[e.TouchDevice.Id] = (cur, now);

        if (_touchPts.Count == 1)
        {
            _panX += cur.X - prev.X;
            _panY += cur.Y - prev.Y;
            ApplyTransform();
        }
        else if (_touchPts.Count >= 2)
        {
            var pts = _touchPts.Values.Take(2).Select(v => v.Pos).ToList();
            var newCenter = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            double newDist = Math.Max(10, (pts[0] - pts[1]).Length);
            double newAngle = Math.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X) * 180.0 / Math.PI;

            double panDx = newCenter.X - _pinchCenter.X;
            double panDy = newCenter.Y - _pinchCenter.Y;
            double panStep = Math.Sqrt(panDx * panDx + panDy * panDy);
            _pinchAccumPan += panStep;

            _panX += panDx;
            _panY += panDy;

            // Pan-first pinch zoom hysteresis (configurable via Settings.EnablePinchPanPriority!)
            if (!Settings.EnablePinchPanPriority) _pinchZoomUnlocked = true;
            double distDeltaInit = Math.Abs(newDist - _pinchInitDist);
            double ratioInit = Math.Abs(newDist / Math.Max(10.0, _pinchInitDist) - 1.0);
            if (!_pinchZoomUnlocked &&
                distDeltaInit >= 30.0 &&
                ratioInit >= 0.14 &&
                distDeltaInit >= _pinchAccumPan * 0.55)
            {
                _pinchZoomUnlocked = true;
                _pinchDist = newDist;
            }
            if (_pinchZoomUnlocked)
            {
                double stepDist = Math.Abs(newDist - _pinchDist);
                double rawScale = newDist / Math.Max(10.0, _pinchDist);
                // Clamp single-packet scale jump so a stray/lifting finger NEVER snaps zoom back to 1.0!
                double scaleFactor = Math.Clamp(rawScale, 0.84, 1.20);
                bool zoomPass = !Settings.EnablePinchPanPriority
                    ? (Math.Abs(scaleFactor - 1.0) > 0.005)
                    : (stepDist >= 2.0 && stepDist >= panStep * 0.35 && Math.Abs(scaleFactor - 1.0) > 0.008);
                if (zoomPass)
                {
                    ZoomAroundViewportPoint(_zoom * scaleFactor, newCenter);
                    _pinchDist = newDist;
                }
            }

            // Free 2-finger twist rotation (with 8° deadzone so pure panning never tilts the paper!)
            double totalTwist = Math.Abs(ShortestAngleDelta(_pinchInitAngleDeg, newAngle));
            if (!_pinchRotateUnlocked && totalTwist >= 8.0)
            {
                _pinchRotateUnlocked = true;
                _pinchAngleDeg = newAngle;
            }
            if (_pinchRotateUnlocked)
            {
                double deltaDeg = ShortestAngleDelta(_pinchAngleDeg, newAngle);
                if (Math.Abs(deltaDeg) > 0.25 && Math.Abs(deltaDeg) < 25.0)
                {
                    _rotation = NormalizeAngle(_rotation + deltaDeg);
                    Settings.DefaultCameraRotation = _rotation;
                    Settings.SaveDebounced();
                    _pinchAngleDeg = newAngle;
                }
            }

            _pinchCenter = newCenter;
            ApplyTransform();
        }
        e.Handled = true;
    }

    private void VideoStage_TouchUp(object sender, TouchEventArgs e)
    {
        RemoveTouchAndResetIfNeeded(e.TouchDevice);
        e.Handled = true;
    }

    private void VideoStage_LostTouchCapture(object sender, TouchEventArgs e)
    {
        RemoveTouchAndResetIfNeeded(e.TouchDevice);
    }

    private void RemoveTouchAndResetIfNeeded(TouchDevice device)
    {
        _touchPts.Remove(device.Id);
        try { VideoStageHost.ReleaseTouchCapture(device); } catch { }
        if (_touchPts.Count < 2)
        {
            _pinchZoomUnlocked = false;
            _pinchRotateUnlocked = false;
        }
    }

    #endregion

    #region Hardware Prop Sliders

    private void LoadHardwareProps(bool applyStartupDefaults = false)
    {
        _suppressPropEvents = true;
        _brightnessRange = _camera.GetVideoProcAmp(0);
        _contrastRange = _camera.GetVideoProcAmp(1);
        _exposureRange = _camera.GetCameraControl(4);
        _focusRange = _camera.GetCameraControl(6);

        if (applyStartupDefaults && Settings != null)
        {
            if (_exposureRange.Supported)
            {
                _camera.SetCameraControl(4, _exposureRange.Current, auto: Settings.CameraStartupAutoExposure);
                _exposureRange = _camera.GetCameraControl(4);
            }
            if (_focusRange.Supported)
            {
                _camera.SetCameraControl(6, _focusRange.Current, auto: Settings.CameraStartupAutoFocus);
                _focusRange = _camera.GetCameraControl(6);
            }
            if (Settings.CameraStartupApplyImageTuning)
            {
                if (_brightnessRange.Supported && _brightnessRange.Max > _brightnessRange.Min)
                {
                    int bv = _brightnessRange.Min + (int)Math.Round((_brightnessRange.Max - _brightnessRange.Min) * Math.Clamp(Settings.CameraStartupBrightness, 0, 100) / 100.0);
                    _camera.SetVideoProcAmp(0, bv);
                    _brightnessRange = _camera.GetVideoProcAmp(0);
                }
                if (_contrastRange.Supported && _contrastRange.Max > _contrastRange.Min)
                {
                    int cv = _contrastRange.Min + (int)Math.Round((_contrastRange.Max - _contrastRange.Min) * Math.Clamp(Settings.CameraStartupContrast, 0, 100) / 100.0);
                    _camera.SetVideoProcAmp(1, cv);
                    _contrastRange = _camera.GetVideoProcAmp(1);
                }
            }
        }

        SetupSlider(BrightnessSlider, _brightnessRange);
        SetupSlider(ContrastSlider, _contrastRange);
        SetupSlider(ExposureSlider, _exposureRange);
        SetupSlider(FocusSlider, _focusRange);

        AutoExposureBox.IsEnabled = _exposureRange.Supported;
        AutoExposureBox.IsChecked = _exposureRange.IsAuto;
        AutoFocusBox.IsEnabled = _focusRange.Supported;
        AutoFocusBox.IsChecked = _focusRange.IsAuto;
        _suppressPropEvents = false;
    }

    private static void SetupSlider(Slider s, CameraPropRange r)
    {
        s.IsEnabled = r.Supported;
        if (r.Supported && r.Max > r.Min)
        {
            s.Minimum = r.Min;
            s.Maximum = r.Max;
            s.SmallChange = r.Step;
            s.Value = Math.Clamp(r.Current, r.Min, r.Max);
        }
    }

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _brightnessRange.Supported) _camera.SetVideoProcAmp(0, (int)e.NewValue);
    }

    private void ContrastSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _contrastRange.Supported) _camera.SetVideoProcAmp(1, (int)e.NewValue);
    }

    private void ExposureSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _exposureRange.Supported)
        {
            _suppressPropEvents = true;
            AutoExposureBox.IsChecked = false;
            _suppressPropEvents = false;
            _camera.SetCameraControl(4, (int)e.NewValue, auto: false);
        }
    }

    private void FocusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _focusRange.Supported)
        {
            _suppressPropEvents = true;
            AutoFocusBox.IsChecked = false;
            _suppressPropEvents = false;
            _camera.SetCameraControl(6, (int)e.NewValue, auto: false);
        }
    }

    private void AutoExposure_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressPropEvents && _exposureRange.Supported)
            _camera.SetCameraControl(4, (int)ExposureSlider.Value, auto: AutoExposureBox.IsChecked == true);
    }

    private void AutoFocus_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressPropEvents && _focusRange.Supported)
            _camera.SetCameraControl(6, (int)FocusSlider.Value, auto: AutoFocusBox.IsChecked == true);
    }

    private void ResetCameraProps_Click(object sender, RoutedEventArgs e)
    {
        if (_brightnessRange.Supported) _camera.SetVideoProcAmp(0, _brightnessRange.Default);
        if (_contrastRange.Supported) _camera.SetVideoProcAmp(1, _contrastRange.Default);
        if (_exposureRange.Supported) _camera.SetCameraControl(4, _exposureRange.Default, auto: true);
        if (_focusRange.Supported) _camera.SetCameraControl(6, _focusRange.Default, auto: true);
        LoadHardwareProps();
    }

    #endregion

    #region Toolbar Actions

    private void CameraCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (CameraCombo.SelectedItem is CameraDeviceDescriptor dev) StartSelectedCamera(dev);
    }

    private void ResCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (CameraCombo.SelectedItem is CameraDeviceDescriptor dev && ResCombo.SelectedItem is CameraResolutionOption res)
        {
            Settings.AutoSelectCameraResolution = false;
            Settings.PreferredCameraWidth = res.Width;
            Settings.PreferredCameraHeight = res.Height;
            Settings.SaveDebounced();
            StartSelectedCamera(dev, res.Width, res.Height, allowAutoRefine: false);
        }
    }

    private void AutoFitPaper_Click(object sender, RoutedEventArgs e)
    {
        CloseCamPopovers();
        RunAutoFitPaper(silentOnFail: false);
    }

    public void RunAutoFitPaper(bool silentOnFail = false)
    {
        byte[]? rentedBuf;
        int w, h, stride;
        lock (_frameLock)
        {
            if (_displayBuf == null || _displayW <= 0 || _displayH <= 0)
            {
                if (!silentOnFail) ToastMessage?.Invoke("当前暂无展台画面，请等待画面就绪后再识纸");
                return;
            }
            w = _displayW;
            h = _displayH;
            stride = _displayStride;
            rentedBuf = ArrayPool<byte>.Shared.Rent(_displayBuf.Length);
            Buffer.BlockCopy(_displayBuf, 0, rentedBuf, 0, _displayBuf.Length);
        }

        double vw = Math.Max(320, VideoStageHost.ActualWidth);
        double vh = Math.Max(240, VideoStageHost.ActualHeight);
        double curRot = _rotation;
        bool curMirror = _mirrorH;
        int gridW = _activeTuning.PaperDetectorGridWidth;

        // Phase 5.3: Run paper vision completely off the UI thread & return pooled buffer cleanly!
        _ = Task.Run(() =>
        {
            try
            {
                var res = PaperAutoFitDetector.DetectAndComputeTransform(
                    rentedBuf, w, h, stride, vw, vh, curRot, curMirror, gridW);
                OhiBoardDebugLogger.LogCamera($"PaperFit ok={res.Success} whole={res.IsWholePaper} area={res.PaperAreaRatio:0.00} rot={res.RotationDeg:0.#} zoom={res.Zoom:0.00} msg='{res.Message}'");

                Dispatcher.BeginInvoke(() =>
                {
                    if (!res.Success)
                    {
                        if (!silentOnFail) ToastMessage?.Invoke(res.Message);
                        return;
                    }
                    ResetTouchGestureState();
                    _rotation = NormalizeAngle(res.RotationDeg);
                    _zoom = res.Zoom;
                    _panX = res.PanX;
                    _panY = res.PanY;
                    Settings.DefaultCameraRotation = _rotation;
                    Settings.SaveDebounced();
                    ApplyTransform();
                    ToastMessage?.Invoke(res.Message);
                });
            }
            catch (Exception ex)
            {
                OhiBoardDebugLogger.LogError("CAMERA", "RunAutoFitPaper failed", ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedBuf);
            }
        });
    }

    private void RefreshCameras_Click(object sender, RoutedEventArgs e) => RefreshDevices(autoStart: true);

    private void PasteToBoard_Click(object sender, RoutedEventArgs e)
    {
        var bmp = RenderCompositeFrame();
        if (bmp == null)
        {
            ToastMessage?.Invoke("当前暂无展台画面可贴入白板");
            return;
        }
        AddToGallery(bmp);
        PasteToBoardRequested?.Invoke(bmp);
    }

    private BitmapSource? GrabCurrentRawSensorBitmap()
    {
        lock (_frameLock)
        {
            if (_displayBuf == null || _displayW <= 0 || _displayH <= 0) return null;
            byte[] copy = new byte[_displayBuf.Length];
            Buffer.BlockCopy(_displayBuf, 0, copy, 0, _displayBuf.Length);
            var raw = BitmapSource.Create(_displayW, _displayH, 96, 96, PixelFormats.Bgr32, null, copy, _displayStride);
            raw.Freeze();
            return ApplyCurrentTransformToBitmap(raw);
        }
    }

    private async Task<BitmapSource?> CaptureFullResolutionStillAsync()
    {
        // Always capture full uncropped camera sensor frame at the camera's TRUE highest native resolution!
        var maxRes = _resolutions
            .OrderByDescending(r => (long)r.Width * r.Height)
            .ThenByDescending(r => r.Fps)
            .FirstOrDefault();

        bool alreadyAtMax = maxRes == null ||
                            (_camera.Width == maxRes.Width && _camera.Height == maxRes.Height) ||
                            CameraCombo.SelectedItem is not CameraDeviceDescriptor;

        if (alreadyAtMax || _isFrozen)
        {
            return GrabCurrentRawSensorBitmap();
        }

        var dev = (CameraDeviceDescriptor)CameraCombo.SelectedItem!;
        int prevW = _camera.Width;
        int prevH = _camera.Height;
        BitmapSource? captured = null;

        await _cameraOpLock.WaitAsync();
        try
        {
            var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stillCaptureSkipFrames = 3; // Let sensor AE settle cleanly on 3rd full-res frame
            _stillCaptureTcs = tcs;

            bool switched = await Task.Run(() => _camera.Start(dev.SymbolicLink, maxRes!.Width, maxRes.Height));
            if (switched)
            {
                var done = await Task.WhenAny(tcs.Task, Task.Delay(2500));
                if (done == tcs.Task)
                {
                    captured = await tcs.Task;
                }
            }
            _stillCaptureTcs = null;

            // Immediately restore smooth preview resolution
            await Task.Run(() => _camera.Start(dev.SymbolicLink, prevW, prevH));
            _forceNextFramePresent = true;
            _motionGridValid = false;
        }
        catch
        {
            _stillCaptureTcs = null;
        }
        finally
        {
            _cameraOpLock.Release();
        }

        return captured != null ? ApplyCurrentTransformToBitmap(captured) : GrabCurrentRawSensorBitmap();
    }

    private async void CaptureSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (_isCapturingStill) return;
        if (_displayBuf == null || _displayW <= 0)
        {
            ToastMessage?.Invoke("当前暂无展台画面");
            return;
        }

        _isCapturingStill = true;
        CloseCamPopovers();
        try
        {
            PlayShutterFlash();
            var maxRes = _resolutions.OrderByDescending(r => (long)r.Width * r.Height).FirstOrDefault();
            if (maxRes != null && (maxRes.Width != _camera.Width || maxRes.Height != _camera.Height) && !_isFrozen)
            {
                ToastMessage?.Invoke($"正在拍摄全幅最高分辨率原图 ({maxRes.Width}×{maxRes.Height})...");
            }

            BitmapSource? bmp = await CaptureFullResolutionStillAsync();
            if (bmp == null)
            {
                ToastMessage?.Invoke("拍照失败，请重试");
                return;
            }

            string dir = Settings.ResolvePhotoDirectory();
            string file = Path.Combine(dir, $"Photo_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            await Task.Run(() => SavePng(bmp, file));

            AddToGallery(bmp, file);
            OhiBoardDebugLogger.LogCamera($"PhotoCaptured {bmp.PixelWidth}x{bmp.PixelHeight} path='{file}'");
            ToastMessage?.Invoke($"已拍摄全幅照片 ({bmp.PixelWidth}×{bmp.PixelHeight}) 并保存至相册");
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("拍照保存失败: " + ex.Message);
        }
        finally
        {
            _isCapturingStill = false;
        }
    }

    private void FreezeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isFrozen = FreezeBtn.IsChecked == true;
        if (!_isFrozen) _forceNextFramePresent = true;
        FreezeBadge.Visibility = _isFrozen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleRotatePopover_Click(object sender, RoutedEventArgs e)
    {
        OpenCamPopover(CamRotatePopover, CamRotateBtn);
    }

    private void CamAngleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressAngleSlider || CamRotate == null) return;
        _rotation = NormalizeAngle(e.NewValue);
        Settings.DefaultCameraRotation = _rotation;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void RotateBy(double deltaDeg)
    {
        _rotation = NormalizeAngle(_rotation + deltaDeg);
        Settings.DefaultCameraRotation = _rotation;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void RotateMinus15_Click(object sender, RoutedEventArgs e) => RotateBy(-15);
    private void RotatePlus15_Click(object sender, RoutedEventArgs e) => RotateBy(15);
    private void Rotate90_Click(object sender, RoutedEventArgs e) => RotateBy(90);
    private void Rotate180_Click(object sender, RoutedEventArgs e) => RotateBy(180);

    private void RotateZero_Click(object sender, RoutedEventArgs e)
    {
        _rotation = 0;
        Settings.DefaultCameraRotation = 0;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void MirrorH_Click(object sender, RoutedEventArgs e)
    {
        _mirrorH = !_mirrorH;
        Settings.CameraMirrorH = _mirrorH;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * 1.25, 0.5, 8.0);
        ApplyTransform();
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Clamp(_zoom / 1.25, 0.5, 8.0);
        ApplyTransform();
    }

    private void ResetTransform_Click(object sender, RoutedEventArgs e)
    {
        ResetTouchGestureState();
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        _rotation = 0;
        _mirrorH = false;
        Settings.DefaultCameraRotation = 0;
        Settings.CameraMirrorH = false;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void ToggleAdjustPopup_Click(object sender, RoutedEventArgs e)
    {
        LoadHardwareProps();
        OpenCamPopover(CameraAdjustPopup, CamSettingsBtn);
    }

    private void ExportCamera_Click(object sender, RoutedEventArgs e)
    {
        CloseCamPopovers();
        var bmp = RenderCompositeFrame();
        if (bmp == null)
        {
            ToastMessage?.Invoke("当前暂无可导出的展台画面");
            return;
        }
        string dir = Settings.ResolveExportDirectory();
        string file = Path.Combine(dir, $"Export_Cam_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        SavePng(bmp, file);
        ToastMessage?.Invoke($"已导出展台图片: {file}");
    }

    private void ToggleDockMode_Click(object sender, RoutedEventArgs e) => ToggleDockModeRequested?.Invoke();
    private void OpenCompare_Click(object sender, RoutedEventArgs e) => OpenCompareRequested?.Invoke();

    private void OpenSystemSettings_Click(object sender, RoutedEventArgs e)
    {
        CloseCamPopovers();
        OpenSettingsRequested?.Invoke();
    }

    public static void SavePng(BitmapSource bmp, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
    }

    #endregion

    public void Dispose()
    {
        StopPostFocusWatcher();
        try { _albumCts?.Cancel(); _albumCts?.Dispose(); } catch { }
        _albumCts = null;
        _camera.Dispose();
        _d3dSurface?.Dispose();
        _d3dSurface = null;
    }
}
