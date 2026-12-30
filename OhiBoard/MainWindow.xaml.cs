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
using OhiBoard.Documents;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Plugins;
using OhiBoard.Rendering;
using OhiBoard.Services;

namespace OhiBoard;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private BoardSession _session;

    private readonly SunplusUvcMonitor _uvcMonitor = new();
    private readonly ClassIslandBridge _ciBridge = new();
    private double _ciTimeOffsetSeconds;
    private readonly PluginManager _pluginManager;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private readonly DispatcherTimer _updateNoticeTimer = new() { Interval = TimeSpan.FromSeconds(5.0) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _autoSaveTimer = new() { Interval = TimeSpan.FromMinutes(2) };
    private readonly DispatcherTimer _autoSaveRetryTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DocumentSaveCoordinator _saveCoordinator;
    private readonly RuntimePerformanceScheduler _perfScheduler = new();
    private int _clockSchedulerTickCounter;
    private UpdateCheckResult? _latestUpdateCheckResult;
    private string? _pendingSilentUpdatePath;
    private OhiBoardEdition _pendingSilentUpdateEdition;
    private bool _silentUpdateLaunched;

    private bool _cameraVisible = false;
    private bool _cameraDocked = false;
    private bool _lastCameraFromRight = true;
    private bool _isFullscreen = true;
    private bool _suppressInkSync;
    private int _cameraAnimGen = 0;
    private int _editingQuickSlotIndex = -1;
    private readonly string _sessionAutoSaveFileName = $"AutoSave_{DateTime.Now:yyyyMMdd_HHmmss}.ohib";
    private StressRunSession? _activeStressRun;
    private bool _isExitFlushComplete;
    private bool _isExitFlushInProgress;
    private IntPtr _lastMonitorHandle;
    private D3D11SwapChainBoardBackend? _activeD3D11Backend;
    private bool _mainWindowChromaKeyApplied;
    private int _lastNativeX = int.MinValue;
    private int _lastNativeY;
    private int _lastNativeW;
    private int _lastNativeH;
    private bool _lastNativeVisible;

    // R7 Isolated two-tier CompositionTarget.Rendering sampler (HUD ON vs active-only lightweight sampling -> 0 idle spin!)
    private readonly FrameHudSampler _frameHudSampler;
    private long _transitionActiveUntilTicks;
    private CancellationTokenSource? _fullscreenReassertCts;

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
        OhiBoardDebugLogger.Configure(_settings);
        OhiBoardDebugLogger.Log("STARTUP", $"OhiBoard v{UpdateService.CurrentVersionString} starting | DataRoot={AppSettings.UserDataRoot} | {SystemPerformanceProfiler.Current.SummaryText}");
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

        // Initialize first whiteboard session (single source of truth for pages, selection, revision & doc path)
        _session = BoardSession.CreateInitial(
            ParseColor(_settings.DefaultBoardColor, Color.FromRgb(27, 67, 50)),
            _settings.DefaultPattern);
        _saveCoordinator = new DocumentSaveCoordinator(() => _session);
        _frameHudSampler = new FrameHudSampler(
            isActivelyRendering: () =>
            {
                long now = Stopwatch.GetTimestamp();
                var activeCanvas = _cameraVisible ? CameraStage.CamInkCanvas : BoardCanvas;
                return _cameraVisible
                    || now < _transitionActiveUntilTicks
                    || activeCanvas.IsActivelyWriting
                    || (now - activeCanvas.LastActivityTicks) * 1000.0 / Stopwatch.Frequency < 1000.0;
            },
            isSamplingBlocked: () => _activeStressRun != null || _isExitFlushInProgress || _isExitFlushComplete,
            onHudRefreshRequested: RefreshPerfHudText);
        AttachSessionEvents(_session);
        BoardCanvas.Page = _session.CurrentPage;
        BoardCanvas.PenBrush = _settings.DefaultBrushStyle;
        BoardCanvas.PenColor = ParseColor(_settings.DefaultPenColor, Colors.White);
        BoardCanvas.HighlighterColor = ParseColor(_settings.DefaultHighlighterColor, Color.FromRgb(250, 204, 21));
        BoardCanvas.PenThickness = _settings.DefaultPenThickness;
        BoardCanvas.HighlighterThickness = _settings.DefaultHighlighterThickness;
        BoardCanvas.EraserRadius = _settings.DefaultEraserRadius;
        BoardCanvas.PalmEraserThresholdPx = _settings.PalmEraserThresholdPx;
        BoardCanvas.EnableTwoFingerPanZoom = _settings.EnableTwoFingerPanZoom;
        BoardCanvas.EnablePinchPanPriority = _settings.EnablePinchPanPriority;
        BoardCanvas.MicroStabilizerLevel = Math.Clamp(_settings.MicroStabilizerLevel, 0, 3);
        _isFullscreen = _settings.StartInFullscreen;

        PenColorDot.Fill = new SolidColorBrush(BoardCanvas.PenColor);
        HighlightColorDot.Fill = new SolidColorBrush(BoardCanvas.HighlighterColor);
        RebuildQuickColorBar();
        UpdatePenThicknessVisuals();
        HwArmLiftCheck.IsChecked = _settings.EnableHardwareArmLift;
        HwCloseOnFoldCheck.IsChecked = _settings.CloseCameraOnFold;

        // Wire canvas events
        BoardCanvas.ViewportChanged += () =>
        {
            ZoomText.Text = $"{BoardCanvas.Page.Zoom * 100:0}%";
            EnsureLightweightFrameSamplerAttached();
        };
        BoardCanvas.DocumentChanged += () =>
        {
            BumpDocumentRevision();
            EnsureLightweightFrameSamplerAttached();
            _pluginManager?.NotifyBoardContentChanged();
        };
        BoardCanvas.AllowNativeSwapChainHost = true;
        BoardCanvas.NativeSwapChainBackendChanged += OnNativeSwapChainBackendChanged;
        BoardCanvas.NativeCanvasPointerDown += () =>
        {
            if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers();
            EnsureLightweightFrameSamplerAttached();
            ReassertForegroundIfStolen();
        };
        BoardCanvas.SizeChanged += (_, _) => SyncNativeSwapChainHostBounds();
        BoardCanvas.LayoutUpdated += (_, _) => { if (_activeD3D11Backend != null) SyncNativeSwapChainHostBounds(); };

        // Auto-dismiss any open popover when touching/writing/erasing on canvas WITHOUT swallowing the stroke!
        BoardCanvas.PreviewMouseDown += (_, _) =>
        {
            if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers();
            EnsureLightweightFrameSamplerAttached();
        };
        BoardCanvas.PreviewTouchDown += (_, _) =>
        {
            if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers();
            EnsureLightweightFrameSamplerAttached();
        };
        BoardCanvas.PreviewStylusDown += (_, _) =>
        {
            if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers();
            EnsureLightweightFrameSamplerAttached();
        };

        // Wire color pickers & Procreate brush picker (with automatic debounced persistence!)
        PenColorPicker.ColorSelected += c =>
        {
            if (_editingQuickSlotIndex < 0 && BoardCanvas.CurrentTool == BoardTool.Highlighter)
            {
                ApplyHighlighterColor(c);
            }
            else
            {
                ApplyPenColor(c, recordRecent: true);
                PenBrushPicker.Configure(BoardCanvas.PenBrush, c);
            }
            UpdatePenThicknessVisuals();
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
        CameraStage.OpenSettingsRequested += () =>
        {
            CameraStage.ClosePopoversPublic();
            SettingsModal.Open(_settings, _ciBridge.Latest, _pluginManager);
        };
        CameraStage.ToastMessage += ShowToast;
        CameraStage.InkPreferencesChanged += SyncInkFromSettings;
        ClassroomWidgets.ToastMessage += ShowToast;
        SettingsModal.ToastMessage += ShowToast;
        SettingsModal.SettingsApplied += ApplyAllSettingsLive;
        SettingsModal.ApplyStartupDefaultsNowRequested += () =>
        {
            ApplyFreshStartupInkDefaults(_settings);
            SyncInkFromSettings();
            CameraStage.SyncInkFromSettings();
            BoardCanvas.SetBackgroundColor(ParseColor(_settings.DefaultBoardColor, Color.FromRgb(27, 67, 50)));
            BoardCanvas.SetBackgroundPattern(_settings.DefaultPattern);
            ShowToast("已将启动默认画笔与白板配置立即应用到当前画板");
        };
        SettingsModal.ApplyCameraDefaultsNowRequested += () =>
        {
            CameraStage.ApplyStartupCameraSettingsNow();
            ShowToast("已将展台启动参数立即应用");
        };
        SettingsModal.ReconnectClassIslandRequested += () => _ciBridge.ForceReconnect();
        SettingsModal.RunBenchmarkRequested += () =>
        {
            SettingsModal.Close();
            BenchmarkModal.OpenAndRunImmediately(_settings);
        };
        BenchmarkModal.BenchmarkApplied += ApplyAllSettingsLive;
        BenchmarkModal.ToastMessage += ShowToast;
        BenchmarkModal.RunRealForegroundStressRequested += mode => _ = RunRealForegroundStressTestAsync(mode);
        _updateNoticeTimer.Tick += (_, _) =>
        {
            _updateNoticeTimer.Stop();
            if (UpdateCornerToast != null) UpdateCornerToast.Visibility = Visibility.Collapsed;
        };

        SettingsModal.CheckUpdatesRequested += () => _ = CheckForUpdatesFlowAsync(userInitiated: true);
        UpdateModal.ToastMessage += ShowToast;
        UpdateModal.MirrorSettingChanged += ApplyAllSettingsLive;
        UpdateModal.UpdateReadyForExitApply += (stagedPath, edition) =>
        {
            _pendingSilentUpdatePath = stagedPath;
            _pendingSilentUpdateEdition = edition;
        };
        UpdateModal.RestartNowForUpdateRequested += (stagedPath, edition) =>
        {
            _pendingSilentUpdatePath = null;
            if (UpdateService.LaunchSilentUpdateHandoff(stagedPath, edition, relaunchAfter: true, out string? err))
            {
                _silentUpdateLaunched = true;
                ShowToast("正在静默更新并重启...");
                Close();
                Application.Current?.Shutdown();
            }
            else
            {
                ShowToast("启动静默更新失败: " + err);
            }
        };
        SettingsModal.OpenOhibLibraryRequested += () =>
        {
            SettingsModal.Close();
            OhibLibraryModal.Open(_settings);
        };
        SettingsModal.ExportPerfReportRequested += ExportPerformanceReport;
        OhibLibraryModal.FileSelectedToOpen += path => LoadOhibFile(path);
        OhibLibraryModal.BrowseExternalRequested += OpenOhibDialog;
        OhibLibraryModal.ToastMessage += ShowToast;
        OhibLibraryModal.SaveDirectoryChanged += ApplyAllSettingsLive;

        // Initialize ClassIsland-inspired open OhiBoard Plugin System (loads from %LOCALAPPDATA%\OhiBoard\plugins\ and <InstallDir>\plugins\)
        _pluginManager = new PluginManager(_settings, new PluginHostCallbacks
        {
            // Board control
            GetCurrentPageIndex = () => _session.CurrentPageIndex,
            GetPageCount = () => _session.PageCount,
            GetCurrentPage = () => _session.CurrentPage,
            GetCurrentTool = () => BoardCanvas.CurrentTool,
            SetCurrentTool = tool => Dispatcher.Invoke(() => SelectTool(tool)),
            GetPenColor = () => BoardCanvas.PenColor,
            SetPenColor = c => Dispatcher.Invoke(() => ApplyPenColor(c, recordRecent: false)),
            GetHighlighterColor = () => BoardCanvas.HighlighterColor,
            SetHighlighterColor = c => Dispatcher.Invoke(() => ApplyHighlighterColor(c)),
            GetPenBrush = () => BoardCanvas.PenBrush,
            SetPenBrush = style => Dispatcher.Invoke(() =>
            {
                BoardCanvas.PenBrush = style;
                _settings.DefaultBrushStyle = style;
                _settings.SaveDebounced();
                CameraStage.SyncInkFromSettings();
            }),
            GetPenThickness = () => BoardCanvas.PenThickness,
            SetPenThickness = w => Dispatcher.Invoke(() =>
            {
                BoardCanvas.PenThickness = Math.Clamp(w, 1.0, 28.0);
                _settings.DefaultPenThickness = BoardCanvas.PenThickness;
                UpdatePenThicknessVisuals();
                CameraStage.SyncInkFromSettings();
            }),
            GetHighlighterThickness = () => BoardCanvas.HighlighterThickness,
            SetHighlighterThickness = w => Dispatcher.Invoke(() =>
            {
                BoardCanvas.HighlighterThickness = Math.Clamp(w, 10.0, 50.0);
                _settings.DefaultHighlighterThickness = BoardCanvas.HighlighterThickness;
                UpdatePenThicknessVisuals();
                CameraStage.SyncInkFromSettings();
            }),
            GetEraserRadius = () => BoardCanvas.EraserRadius,
            SetEraserRadius = r => Dispatcher.Invoke(() =>
            {
                BoardCanvas.EraserRadius = Math.Clamp(r, 10.0, 90.0);
                _settings.DefaultEraserRadius = BoardCanvas.EraserRadius;
                CameraStage.SyncInkFromSettings();
            }),
            SwitchToPage = idx => Dispatcher.Invoke(() => SwitchToPage(idx)),
            AddPage = () => Dispatcher.Invoke(() => CreateNewPage(showToast: true)),
            ClearCurrentPage = () => Dispatcher.Invoke(() => BoardCanvas.ClearPage()),
            Undo = () => Dispatcher.Invoke(() => BoardCanvas.Undo()),
            Redo = () => Dispatcher.Invoke(() => BoardCanvas.Redo()),
            ResetView = () => Dispatcher.Invoke(() => BoardCanvas.ResetView()),
            SetBackground = (color, pat) => Dispatcher.Invoke(() =>
            {
                BoardCanvas.SetBackgroundColor(color);
                if (pat.HasValue) BoardCanvas.SetBackgroundPattern(pat.Value);
            }),
            AddStroke = stroke => Dispatcher.Invoke(() => BoardCanvas.AddStrokeProgrammatically(stroke)),
            PasteImageToBoard = bmp => Dispatcher.Invoke(() =>
            {
                BoardCanvas.PasteImageInCenter(bmp);
                SelectTool(BoardTool.PanSelect);
            }),
            RenderCurrentPage = exportAll => Dispatcher.Invoke(() => BoardCanvas.RenderToBitmap(exportAll)),
            SaveCurrentBoard = () => Dispatcher.Invoke(() => _ = SaveOhibDocumentAsync(forceSaveAs: false)),
            GetBoardInfo = () => new PluginBoardInfo
            {
                CurrentPageIndex = _session.CurrentPageIndex,
                PageCount = _session.PageCount,
                CurrentPageStrokeCount = _session.CurrentPage.Strokes.Count,
                CurrentPageImageCount = _session.CurrentPage.Images.Count,
                IsCameraVisible = _cameraVisible,
                CurrentTool = BoardCanvas.CurrentTool
            },

            // Camera control
            IsCameraVisible = () => _cameraVisible,
            IsCameraDocked = () => _cameraDocked,
            SetCameraVisible = vis => Dispatcher.Invoke(() =>
            {
                if (vis) ShowCameraStage(fromRight: true);
                else HideCameraStage();
            }),
            ToggleCameraDockMode = () => Dispatcher.Invoke(ToggleCameraDockMode),
            GetCameraFrame = () => Dispatcher.Invoke(() => CameraStage.GetCurrentDisplayBitmap()),
            TriggerCameraAutoFitPaper = () => Dispatcher.Invoke(() => CameraStage.RunAutoFitPaper(silentOnFail: false)),
            TriggerCameraRotate90 = () => Dispatcher.Invoke(() => CameraStage.TriggerRotate90()),
            TriggerCameraSnapshot = () => Dispatcher.Invoke(() => CameraStage.TriggerSnapshot()),

            // UI & Overlay
            ShowToast = msg => Dispatcher.BeginInvoke(() => ShowToast(msg)),
            AddOverlayWidget = el => Dispatcher.Invoke(() =>
            {
                if (!PluginWidgetsHost.Children.Contains(el)) PluginWidgetsHost.Children.Add(el);
            }),
            RemoveOverlayWidget = el => Dispatcher.Invoke(() => PluginWidgetsHost.Children.Remove(el)),

            // ClassIsland & Hardware
            GetLatestClassIslandSnapshot = () => _ciBridge.Latest,
            GetExactLocalTime = () => _settings.EnableClassIslandSync ? DateTime.Now.AddSeconds(_ciTimeOffsetSeconds) : DateTime.Now,
            GetActiveHardwareTuning = () => SystemPerformanceProfiler.ResolveTuningPlan(_settings)
        });
        _pluginManager.PluginsChanged += () => Dispatcher.BeginInvoke(RebuildPluginExtensionsUi);

        // Periodic async auto-save timer (saves to Documents\OhiBoard\AutoSave or user-configured directory)
        _autoSaveTimer.Tick += (_, _) => _ = TriggerAutoSaveAsync();
        _autoSaveRetryTimer.Tick += (_, _) =>
        {
            _autoSaveRetryTimer.Stop();
            _ = TriggerAutoSaveAsync();
        };
        ConfigureAutoSaveTimer();

        // Multi-monitor & projector hot-plug refresh rate tracking (30Hz–240Hz+ continuous adaptation)
        SourceInitialized += (_, _) => RefreshWindowDisplayEnvironment(forceApply: true);
        LocationChanged += (_, _) => { CheckWindowMonitorChanged(); SyncNativeSwapChainHostBounds(); };
        SizeChanged += (_, _) => SyncNativeSwapChainHostBounds();
        StateChanged += (_, _) => SyncNativeSwapChainHostBounds(forceZOrder: true);
        IsVisibleChanged += (_, _) => SyncNativeSwapChainHostBounds(forceZOrder: true);
        Activated += (_, _) => SyncNativeSwapChainHostBounds(forceZOrder: true);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnSystemDisplaySettingsChanged;

        // Start ClassIsland real-time IPC bridge + Top-Left live clock
        _ciBridge.PreferredPort = _settings.ClassIslandBridgePort;
        _ciBridge.Enabled = _settings.EnableClassIslandSync;
        _ciBridge.SnapshotUpdated += snap => Dispatcher.BeginInvoke(() => UpdateClassIslandHud(snap));
        _ciBridge.Start();

        _clockTimer.Tick += (_, _) =>
        {
            UpdateClockHud();
            if (++_clockSchedulerTickCounter >= 3)
            {
                _clockSchedulerTickCounter = 0;
                EvaluateRuntimePerformanceScheduler();
            }
        };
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

            // Load installed third-party plugins cleanly after UI initialization
            _pluginManager.ReloadAll();

            // Detect new device / hardware upgrade and offer real OhiBoard algorithm benchmark!
            if (!startInCamera &&
                !_settings.SuppressNewDeviceBenchmarkPrompt &&
                !string.Equals(_settings.LastBenchmarkedHardwareId, OhiBoardBenchmarkEngine.ComputeHardwareId(), StringComparison.OrdinalIgnoreCase))
            {
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    await Task.Delay(800);
                    if (IsLoaded && !_cameraVisible && SettingsModal.Visibility != Visibility.Visible)
                    {
                        BenchmarkModal.OpenNewDevicePrompt(_settings);
                    }
                });
            }

            // Delayed silent background update check via China CDN mirrors (8s after startup -> 0ms impact on launch/writing!)
            if (_settings.AutoCheckUpdates)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(8000);
                    await CheckForUpdatesFlowAsync(userInitiated: false);
                });
            }
        };
    }

    private async Task CheckForUpdatesFlowAsync(bool userInitiated)
    {
        try
        {
            var result = await UpdateService.CheckForUpdatesAsync(_settings);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!IsLoaded) return;
                if (!result.Success)
                {
                    SettingsModal.SetUpdateStatusText(result.ErrorMessage ?? "检查更新失败");
                    if (userInitiated)
                        ShowToast(result.ErrorMessage ?? "检查更新失败，请检查网络或切换国内镜像");
                    return;
                }

                if (result.HasUpdate && result.Manifest != null)
                {
                    _latestUpdateCheckResult = result;
                    SettingsModal.SetUpdateStatusText($"发现新版本 v{result.LatestVersion}");
                    if (!userInitiated)
                    {
                        if (string.Equals(_settings.SkippedUpdateVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
                            return;
                        // Startup check NEVER auto-updates and NEVER pops a center modal: show 5s top-right corner reminder only!
                        ShowUpdateCornerReminder(result);
                        return;
                    }
                    SettingsModal.Close();
                    UpdateModal.ShowUpdate(_settings, result);
                }
                else
                {
                    string okMsg = $"已是最新版本 v{result.CurrentVersion}（{result.SourceMirrorName}）";
                    SettingsModal.SetUpdateStatusText(okMsg);
                    if (userInitiated)
                        ShowToast(okMsg);
                }
            });
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("UPDATE", "CheckForUpdatesFlowAsync exception", ex);
        }
    }

    private void ShowUpdateCornerReminder(UpdateCheckResult result)
    {
        if (UpdateCornerToast == null || UpdateCornerText == null) return;
        UpdateCornerText.Text = $"发现新版本 v{result.LatestVersion}";
        UpdateCornerToast.Visibility = Visibility.Visible;
        _updateNoticeTimer.Stop();
        _updateNoticeTimer.Start();
    }

    private void UpdateCornerOpen_Click(object sender, RoutedEventArgs e)
    {
        _updateNoticeTimer.Stop();
        if (UpdateCornerToast != null) UpdateCornerToast.Visibility = Visibility.Collapsed;
        if (_latestUpdateCheckResult != null)
        {
            SettingsModal.Close();
            UpdateModal.ShowUpdate(_settings, _latestUpdateCheckResult);
        }
    }

    private void UpdateCornerDismiss_Click(object sender, RoutedEventArgs e)
    {
        _updateNoticeTimer.Stop();
        if (UpdateCornerToast != null) UpdateCornerToast.Visibility = Visibility.Collapsed;
    }

    private void RebuildPluginExtensionsUi()
    {
        // 1. Toolbox ("更多") plugin tiles
        if (PluginToolsGrid != null && PluginToolsSection != null)
        {
            PluginToolsGrid.Children.Clear();
            int count = 0;
            foreach (var (_, tool) in _pluginManager.GetAllActiveTools())
            {
                count++;
                Color accent = ParseColor(tool.AccentHex, Color.FromRgb(37, 99, 235));
                Color badgeBg = ParseColor(tool.BadgeBackgroundHex, Color.FromRgb(239, 246, 255));

                var iconBadge = new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(9),
                    Background = new SolidColorBrush(badgeBg),
                    Child = new LucideIcon
                    {
                        Kind = string.IsNullOrWhiteSpace(tool.IconKind) ? "Sparkles" : tool.IconKind,
                        Width = 16,
                        Height = 16,
                        Foreground = new SolidColorBrush(accent)
                    }
                };

                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(iconBadge);
                stack.Children.Add(new TextBlock
                {
                    Text = tool.Title,
                    FontSize = 10.5,
                    Margin = new Thickness(0, 5, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var btn = new Button
                {
                    Style = (Style)Application.Current.FindResource("ToolTileButtonStyle"),
                    Content = stack,
                    ToolTip = string.IsNullOrWhiteSpace(tool.Description) ? tool.Title : tool.Description
                };
                var action = tool.OnClick;
                btn.Click += (_, _) =>
                {
                    ClosePopovers();
                    try { action(); }
                    catch (Exception ex) { ShowToast("插件执行失败: " + ex.Message); }
                };
                PluginToolsGrid.Children.Add(btn);
            }

            PluginToolsSection.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // 2. Main Bottom Dock plugin quick-access buttons
        if (PluginDockHost != null)
        {
            PluginDockHost.Children.Clear();
            int dockCount = 0;
            foreach (var (_, dockBtn) in _pluginManager.GetAllActiveDockButtons())
            {
                dockCount++;
                Color accent = ParseColor(dockBtn.AccentHex, Color.FromRgb(37, 99, 235));
                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(new LucideIcon
                {
                    Kind = string.IsNullOrWhiteSpace(dockBtn.IconKind) ? "Sparkles" : dockBtn.IconKind,
                    Foreground = new SolidColorBrush(accent)
                });
                stack.Children.Add(new TextBlock
                {
                    Text = dockBtn.Label,
                    Margin = new Thickness(0, 2, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center
                });

                var btn = new Button
                {
                    Style = (Style)Application.Current.FindResource("DockButtonStyle"),
                    Content = stack,
                    ToolTip = string.IsNullOrWhiteSpace(dockBtn.ToolTip) ? dockBtn.Label : dockBtn.ToolTip
                };
                var act = dockBtn.OnClick;
                btn.Click += (_, _) =>
                {
                    ClosePopovers();
                    try { act(); }
                    catch (Exception ex) { ShowToast("插件按钮执行失败: " + ex.Message); }
                };
                PluginDockHost.Children.Add(btn);
            }
            PluginDockHost.Visibility = dockCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // 3. Top-Center Plugin HUD Components (ClassIsland-style HUD badges)
        if (PluginTopHudHost != null)
        {
            PluginTopHudHost.Children.Clear();
            int hudCount = 0;
            foreach (var (plugin, hud) in _pluginManager.GetAllActiveHudWidgets())
            {
                try
                {
                    var view = hud.CreateView();
                    if (view == null) continue;
                    var shell = new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(204, 15, 23, 42)),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(10, 5, 10, 5),
                        Margin = new Thickness(4, 0, 4, 0),
                        IsHitTestVisible = hud.IsInteractive,
                        Opacity = Math.Clamp(_settings.TopHudOpacity, 0.35, 1.0),
                        Child = view
                    };
                    PluginTopHudHost.Children.Add(shell);
                    hudCount++;
                }
                catch (Exception ex)
                {
                    PluginManager.LogPluginError(plugin.Id, "Failed to create HUD widget " + hud.Id, ex);
                }
            }
            PluginTopHudHost.Visibility = hudCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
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
        ApplyMainWindowChromaKey(_activeD3D11Backend != null);
        SyncNativeSwapChainHostBounds(forceZOrder: true);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        const int WM_WINDOWPOSCHANGED = 0x0047;
        const int WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC;

        if (msg == WM_WINDOWPOSCHANGED && _activeD3D11Backend != null)
        {
            SyncNativeSwapChainHostBounds(forceZOrder: true);
        }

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
        SyncNativeSwapChainHostBounds(forceZOrder: true);
    }

    private void OnNativeSwapChainBackendChanged(D3D11SwapChainBoardBackend? backend)
    {
        _activeD3D11Backend = backend;
        _lastNativeX = int.MinValue;
        ApplyMainWindowChromaKey(backend != null);
        if (backend != null)
        {
            SyncNativeSwapChainHostBounds(forceZOrder: true);
        }
    }

    private void ApplyMainWindowChromaKey(bool enable)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (enable == _mainWindowChromaKeyApplied) return;

        const int WS_EX_LAYERED = 0x00080000;
        const uint LWA_COLORKEY = 0x00000001;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        if (enable)
        {
            if ((exStyle & WS_EX_LAYERED) == 0)
            {
                SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_LAYERED);
            }
            SetLayeredWindowAttributes(hwnd, D3D11SwapChainBoardBackend.ChromaKeyColorRef, 0, LWA_COLORKEY);
        }
        else
        {
            if ((exStyle & WS_EX_LAYERED) != 0)
            {
                SetWindowLong(hwnd, GWL_EXSTYLE, exStyle & ~WS_EX_LAYERED);
            }
        }
        _mainWindowChromaKeyApplied = enable;
    }

    private void SyncNativeSwapChainHostBounds(bool forceZOrder = false)
    {
        var backend = _activeD3D11Backend;
        if (backend == null) return;

        IntPtr mainHwnd = new WindowInteropHelper(this).Handle;
        if (mainHwnd == IntPtr.Zero) return;

        bool cameraFullyCovering = _cameraVisible && !_cameraDocked && PageBar.Visibility != Visibility.Visible;
        bool visible = IsVisible
            && WindowState != WindowState.Minimized
            && !cameraFullyCovering
            && BoardCanvas.ActualWidth >= 16
            && BoardCanvas.ActualHeight >= 16;

        int x = 0, y = 0, w = 1, h = 1;
        double dpi = 1.0;
        if (visible)
        {
            try
            {
                dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                Point tl = BoardCanvas.PointToScreen(new Point(0, 0));
                Point br = BoardCanvas.PointToScreen(new Point(BoardCanvas.ActualWidth, BoardCanvas.ActualHeight));
                x = (int)Math.Round(tl.X);
                y = (int)Math.Round(tl.Y);
                w = Math.Max(1, (int)Math.Round(br.X - tl.X));
                h = Math.Max(1, (int)Math.Round(br.Y - tl.Y));
            }
            catch
            {
                visible = false;
            }
        }

        if (!forceZOrder
            && visible == _lastNativeVisible
            && x == _lastNativeX && y == _lastNativeY
            && w == _lastNativeW && h == _lastNativeH)
        {
            return;
        }

        _lastNativeVisible = visible;
        _lastNativeX = x;
        _lastNativeY = y;
        _lastNativeW = w;
        _lastNativeH = h;
        backend.SyncNativeBoundsBehind(mainHwnd, x, y, w, h, dpi, visible);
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
        // Cancel any previous pending reassert task so rapid camera switches never pile up timers/handles!
        try { _fullscreenReassertCts?.Cancel(); _fullscreenReassertCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _fullscreenReassertCts = cts;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1200, ct);
                if (ct.IsCancellationRequested) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && _isFullscreen && IsActive && WindowState != WindowState.Minimized)
                        ApplyTrueFullscreenBounds();
                });
                await Task.Delay(1600, ct);
                if (ct.IsCancellationRequested) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested && _isFullscreen && IsActive && WindowState != WindowState.Minimized)
                        ApplyTrueFullscreenBounds();
                });
            }
            catch (OperationCanceledException) { }
        }, ct);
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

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
        OhiBoardDebugLogger.Log("CAMERA", $"ShowCameraStage fromRight={fromRight} docked={_cameraDocked}");
        ClosePopovers();
        int gen = ++_cameraAnimGen;
        _cameraVisible = true;
        _lastCameraFromRight = fromRight;
        CameraStage.UpdateDockModeLabel(_cameraDocked);
        RightEdgeArrow.Kind = "ChevronRight";
        if (RightEdgeText != null) RightEdgeText.Text = "白\n板";

        // Clear any prior held animation clocks before starting a new transition
        CameraSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CameraSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        CameraFullscreenHost.BeginAnimation(OpacityProperty, null);

        if (_cameraDocked)
        {
            CameraSlideTransform.X = 0;
            CameraSlideTransform.Y = 0;
            CameraFullscreenHost.Opacity = 1;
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

            var tuning = SystemPerformanceProfiler.ResolveTuningPlan(_settings);
            if (!tuning.EnableSlideAnimations)
            {
                // Instant zero-stutter switch on software / ultra-low-power graphics adapters
                CameraSlideTransform.X = 0;
                CameraSlideTransform.Y = 0;
                CameraFullscreenHost.Opacity = 1.0;
                CameraFullscreenHost.Visibility = Visibility.Visible;
                SetWhiteboardChromeVisible(false);
            }
            else
            {
                // Set initial off-screen & transparent values BEFORE making visible (zero flash!)
                // Keep whiteboard chrome visible underneath until CameraFullscreenHost finishes covering it!
                double startX = fromRight ? Math.Max(420, ActualWidth * 0.44) : 0;
                double startY = fromRight ? 0 : Math.Max(320, ActualHeight * 0.44);
                CameraSlideTransform.X = startX;
                CameraSlideTransform.Y = startY;
                CameraFullscreenHost.Opacity = 0.0;
                CameraFullscreenHost.Visibility = Visibility.Visible;

                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var duration = TimeSpan.FromMilliseconds(220);
                DependencyProperty prop = fromRight ? TranslateTransform.XProperty : TranslateTransform.YProperty;
                var slideIn = new DoubleAnimation(fromRight ? startX : startY, 0, duration)
                {
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.HoldEnd
                };
                var fadeIn = new DoubleAnimation(0.0, 1.0, duration)
                {
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.HoldEnd
                };
                // Run at active monitor's native refresh rate (30Hz–240Hz+ continuous, time-driven — never locked to 60!)
                // Temporarily GPU-cache the 4K CameraFullscreenHost so slide+fade blends ONE VRAM texture at 144Hz+!
                HighResFramePacer.PulseActivityBoost(600);
                _transitionActiveUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.35);
                EnsureLightweightFrameSamplerAttached();
                CameraFullscreenHost.CacheMode = new BitmapCache { RenderAtScale = 1.0, EnableClearType = false };
                int nativeHz = Math.Clamp(SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz, 24, 360);
                Timeline.SetDesiredFrameRate(slideIn, nativeHz);
                Timeline.SetDesiredFrameRate(fadeIn, nativeHz);

                slideIn.Completed += (_, _) =>
                {
                    if (gen != _cameraAnimGen || !_cameraVisible) return;
                    // Now camera completely covers the screen -> hide whiteboard chrome & release clocks seamlessly
                    SetWhiteboardChromeVisible(false);
                    CameraFullscreenHost.CacheMode = null;
                    CameraSlideTransform.X = 0;
                    CameraSlideTransform.Y = 0;
                    CameraFullscreenHost.Opacity = 1.0;
                    CameraSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
                    CameraSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                    CameraFullscreenHost.BeginAnimation(OpacityProperty, null);
                };

                CameraSlideTransform.BeginAnimation(prop, slideIn);
                CameraFullscreenHost.BeginAnimation(OpacityProperty, fadeIn);
            }
        }

        CameraStage.ActivateCamera();
        UpdatePerfHudLayout();
        _pluginManager?.NotifyCameraVisibilityChanged(true);
        SchedulePostCameraFullscreenReassert();
    }

    private void HideCameraStage() => HideCameraStage(_lastCameraFromRight);

    private void HideCameraStage(bool toRight)
    {
        if (!_cameraVisible) return;
        OhiBoardDebugLogger.Log("CAMERA", $"HideCameraStage toRight={toRight} docked={_cameraDocked}");
        int gen = ++_cameraAnimGen;
        _cameraVisible = false;
        RightEdgeArrow.Kind = "Camera";
        if (RightEdgeText != null) RightEdgeText.Text = "展\n台";

        // Immediately stop UI-thread WriteableBitmap frame uploads BEFORE animating so
        // 1080p/4K camera frame copies NEVER cause a mid-animation hitch!
        CameraStage.PausePresentationForTransition();
        _pluginManager?.NotifyCameraVisibilityChanged(false);

        var hideTuning = _perfScheduler.ApplyDegradation(SystemPerformanceProfiler.ResolveTuningPlan(_settings));
        if (_cameraDocked || CameraFullscreenHost.Visibility != Visibility.Visible || !hideTuning.EnableSlideAnimations)
        {
            DockedCameraBorder.Visibility = Visibility.Collapsed;
            DockedCamCol.Width = new GridLength(0);
            CameraFullscreenHost.Visibility = Visibility.Collapsed;
            SetWhiteboardChromeVisible(true);
            CameraStage.DeactivateCamera(_settings.KeepCameraWarm);
            UpdatePerfHudLayout();
            return;
        }

        // Reveal whiteboard chrome underneath while CameraFullscreenHost is still opaque at 1.0,
        // then glide out with matching 220ms HoldEnd slide + fade so it NEVER reverts/flashes at the end!
        SetWhiteboardChromeVisible(true);
        CameraSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        CameraSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        CameraFullscreenHost.BeginAnimation(OpacityProperty, null);
        CameraSlideTransform.X = 0;
        CameraSlideTransform.Y = 0;
        CameraFullscreenHost.Opacity = 1.0;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(220);
        DependencyProperty prop = toRight ? TranslateTransform.XProperty : TranslateTransform.YProperty;
        double endOffset = toRight ? Math.Max(460, ActualWidth * 0.52) : -Math.Max(360, ActualHeight * 0.52);

        var slideOut = new DoubleAnimation(0, endOffset, duration)
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        };
        var fadeOut = new DoubleAnimation(1.0, 0.0, duration)
        {
            EasingFunction = easeOut,
            FillBehavior = FillBehavior.HoldEnd
        };
        HighResFramePacer.PulseActivityBoost(600);
        _transitionActiveUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.35);
        CameraFullscreenHost.CacheMode = new BitmapCache { RenderAtScale = 1.0, EnableClearType = false };
        int hideNativeHz = Math.Clamp(SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz, 24, 360);
        Timeline.SetDesiredFrameRate(slideOut, hideNativeHz);
        Timeline.SetDesiredFrameRate(fadeOut, hideNativeHz);

        slideOut.Completed += (_, _) =>
        {
            if (gen != _cameraAnimGen || _cameraVisible) return;
            // Collapse FIRST while Opacity is still held at 0.0 by HoldEnd -> 0% chance of flash!
            CameraFullscreenHost.Visibility = Visibility.Collapsed;
            CameraFullscreenHost.CacheMode = null;
            CameraSlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            CameraSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            CameraFullscreenHost.BeginAnimation(OpacityProperty, null);
            CameraSlideTransform.X = 0;
            CameraSlideTransform.Y = 0;
            CameraFullscreenHost.Opacity = 1.0;
            CameraStage.DeactivateCamera(_settings.KeepCameraWarm);
            UpdatePerfHudLayout();
        };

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
        SyncNativeSwapChainHostBounds(forceZOrder: visible);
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

}
