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

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly List<BoardPage> _pages = new();
    private int _currentPageIndex = 0;

    private readonly SunplusUvcMonitor _uvcMonitor = new();
    private readonly ClassIslandBridge _ciBridge = new();
    private double _ciTimeOffsetSeconds;
    private readonly PluginManager _pluginManager;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.6) };
    private readonly DispatcherTimer _updateNoticeTimer = new() { Interval = TimeSpan.FromSeconds(5.0) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _autoSaveTimer = new() { Interval = TimeSpan.FromMinutes(2) };
    private readonly DispatcherTimer _autoSaveRetryTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly SemaphoreSlim _saveGate = new(1, 1);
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
    private string? _currentDocumentPath;
    private readonly string _sessionAutoSaveFileName = $"AutoSave_{DateTime.Now:yyyyMMdd_HHmmss}.ohib";
    private long _documentRevision;
    private long _lastAutoSavedRevision;
    private bool _autoSaveCoalescePending;
    private DateTime _autoSaveDeferredSinceUtc = DateTime.MinValue;
    private IntPtr _lastMonitorHandle;

    // Live rendered FPS counter (ONLY subscribed to CompositionTarget.Rendering when status HUD is ON -> 0ns cost when OFF!)
    private bool _fpsHookAttached;
    private int _fpsRenderFrames;
    private long _fpsWindowStartTicks;
    private long _fpsLastFrameTicks;
    private double _measuredRenderFps;
    private double _measuredFrameMs;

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
        };
        BoardCanvas.DocumentChanged += () =>
        {
            BumpDocumentRevision();
            _pluginManager?.NotifyBoardContentChanged();
        };
        // Auto-dismiss any open popover when touching/writing/erasing on canvas WITHOUT swallowing the stroke!
        BoardCanvas.PreviewMouseDown += (_, _) => { if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers(); };
        BoardCanvas.PreviewTouchDown += (_, _) => { if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers(); };
        BoardCanvas.PreviewStylusDown += (_, _) => { if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers(); };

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
            GetCurrentPageIndex = () => _currentPageIndex,
            GetPageCount = () => _pages.Count,
            GetCurrentPage = () => _pages.Count > 0 ? _pages[_currentPageIndex] : BoardCanvas.Page,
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
            AddPage = () => Dispatcher.Invoke(() => AddPage_Click(this, new RoutedEventArgs())),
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
            SaveCurrentBoard = () => Dispatcher.Invoke(() => SaveOhibDocument(forceSaveAs: false)),
            GetBoardInfo = () => new PluginBoardInfo
            {
                CurrentPageIndex = _currentPageIndex,
                PageCount = _pages.Count,
                CurrentPageStrokeCount = _pages.Count > 0 ? _pages[_currentPageIndex].Strokes.Count : 0,
                CurrentPageImageCount = _pages.Count > 0 ? _pages[_currentPageIndex].Images.Count : 0,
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
        LocationChanged += (_, _) => CheckWindowMonitorChanged();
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
                int nativeHz = Math.Clamp(SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz, 24, 360);
                Timeline.SetDesiredFrameRate(slideIn, nativeHz);
                Timeline.SetDesiredFrameRate(fadeIn, nativeHz);

                slideIn.Completed += (_, _) =>
                {
                    if (gen != _cameraAnimGen || !_cameraVisible) return;
                    // Now camera completely covers the screen -> hide whiteboard chrome & release clocks seamlessly
                    SetWhiteboardChromeVisible(false);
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

        var hideTuning = SystemPerformanceProfiler.ResolveTuningPlan(_settings);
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
        int hideNativeHz = Math.Clamp(SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz, 24, 360);
        Timeline.SetDesiredFrameRate(slideOut, hideNativeHz);
        Timeline.SetDesiredFrameRate(fadeOut, hideNativeHz);

        slideOut.Completed += (_, _) =>
        {
            if (gen != _cameraAnimGen || _cameraVisible) return;
            // Collapse FIRST while Opacity is still held at 0.0 by HoldEnd -> 0% chance of flash!
            CameraFullscreenHost.Visibility = Visibility.Collapsed;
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

    #region Teaching Tools, Export & Window Lifecycle

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        SettingsModal.Open(_settings, _ciBridge.Latest, _pluginManager);
    }

    private void ApplyAllSettingsLive()
    {
        OhiBoardDebugLogger.Configure(_settings);
        OhiBoardPerfMonitor.SetEnabled(_settings.DebugShowPerfHud || _settings.EnableDebugLogging);
        var tuning = _perfScheduler.ApplyDegradation(SystemPerformanceProfiler.ResolveTuningPlan(_settings));
        BoardCanvas.ApplyHardwareTuning(tuning);
        CameraStage.ApplyHardwareTuning(tuning);
        ConfigurePerfStatusHud(_settings.DebugShowPerfHud);

        BoardCanvas.PalmEraserThresholdPx = _settings.PalmEraserThresholdPx;
        BoardCanvas.EnableTwoFingerPanZoom = _settings.EnableTwoFingerPanZoom;
        BoardCanvas.EnablePinchPanPriority = _settings.EnablePinchPanPriority;
        BoardCanvas.MicroStabilizerLevel = Math.Clamp(_settings.MicroStabilizerLevel, 0, 3);
        SyncInkFromSettings();
        CameraStage.SyncInkFromSettings();
        _uvcMonitor.Enabled = _settings.EnableHardwareArmLift;
        _ciBridge.PreferredPort = _settings.ClassIslandBridgePort;
        _ciBridge.Enabled = _settings.EnableClassIslandSync;
        _cameraDocked = _settings.CameraDockedMode;

        if (HwArmLiftCheck != null) HwArmLiftCheck.IsChecked = _settings.EnableHardwareArmLift;
        if (HwCloseOnFoldCheck != null) HwCloseOnFoldCheck.IsChecked = _settings.CloseCameraOnFold;

        TopClockHud.Opacity = Math.Clamp(_settings.TopHudOpacity, 0.35, 1.0);
        TopCourseHud.Opacity = Math.Clamp(_settings.TopHudOpacity, 0.35, 1.0);
        TopClockHud.Visibility = _settings.ShowTopClock ? Visibility.Visible : Visibility.Collapsed;
        if (RightEdgeSwitchBtn != null)
            RightEdgeSwitchBtn.Visibility = _settings.EnableEdgeSwipeRight ? Visibility.Visible : Visibility.Collapsed;
        ApplyToolbarLayouts();
        ConfigureAutoSaveTimer();
        UpdatePerfHudLayout();
        UpdateClockHud();
        UpdateClassIslandHud(_ciBridge.Latest);
    }

    private void ConfigurePerfStatusHud(bool enabled)
    {
        if (DebugPerfHud != null)
        {
            DebugPerfHud.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            double s = Math.Clamp(_settings.DebugPerfHudScale, 0.70, 1.60);
            if (DebugPerfHudScale != null)
            {
                DebugPerfHudScale.ScaleX = s;
                DebugPerfHudScale.ScaleY = s;
            }
        }

        if (enabled && !_fpsHookAttached)
        {
            _fpsRenderFrames = 0;
            _fpsWindowStartTicks = Stopwatch.GetTimestamp();
            _fpsLastFrameTicks = _fpsWindowStartTicks;
            _measuredRenderFps = 0;
            _measuredFrameMs = 0;
            CompositionTarget.Rendering += OnPerfHudCompositionRendering;
            _fpsHookAttached = true;
            RefreshPerfHudText();
        }
        else if (!enabled && _fpsHookAttached)
        {
            CompositionTarget.Rendering -= OnPerfHudCompositionRendering;
            _fpsHookAttached = false;
        }
    }

    private void UpdatePerfHudLayout()
    {
        if (DebugPerfHud == null) return;
        double s = Math.Clamp(_settings.DebugPerfHudScale, 0.70, 1.60);
        if (DebugPerfHudScale != null)
        {
            DebugPerfHudScale.ScaleX = s;
            DebugPerfHudScale.ScaleY = s;
        }
        // Sit snugly in bottom-left; lift cleanly above PageBar / BottomLeft dock in whiteboard mode so nothing overlaps!
        bool bottomLeftOccupied = !_cameraVisible &&
            (string.Equals(_settings.PageBarPosition, "BottomLeft", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(_settings.MainDockPosition, "BottomLeft", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(_settings.UtilityHudPosition, "BottomLeft", StringComparison.OrdinalIgnoreCase));
        double bottomMargin = bottomLeftOccupied ? Math.Round(66 * Math.Clamp(_settings.PageBarScale, 0.75, 1.35)) + 8 : 16;
        DebugPerfHud.HorizontalAlignment = HorizontalAlignment.Left;
        DebugPerfHud.VerticalAlignment = VerticalAlignment.Bottom;
        DebugPerfHud.Margin = new Thickness(16, 0, 0, bottomMargin);
    }

    private void OnPerfHudCompositionRendering(object? sender, EventArgs e)
    {
        _fpsRenderFrames++;
        long now = Stopwatch.GetTimestamp();
        if (_fpsLastFrameTicks > 0)
        {
            double frameMs = (now - _fpsLastFrameTicks) * 1000.0 / Stopwatch.Frequency;
            if (frameMs > 0.1 && frameMs < 2000.0)
            {
                OhiBoardPerfMonitor.RecordFrameTime(frameMs);
            }
        }
        _fpsLastFrameTicks = now;

        double sec = (now - _fpsWindowStartTicks) / (double)Stopwatch.Frequency;
        if (sec >= 0.5)
        {
            _measuredRenderFps = _fpsRenderFrames / sec;
            _measuredFrameMs = _measuredRenderFps > 0.1 ? 1000.0 / _measuredRenderFps : 0;
            _fpsRenderFrames = 0;
            _fpsWindowStartTicks = now;
            RefreshPerfHudText();
        }
    }

    private void RefreshPerfHudText()
    {
        if (!_settings.DebugShowPerfHud || DebugPerfHud == null || DebugPerfText == null) return;
        DebugPerfHud.Visibility = Visibility.Visible;
        var activeCanvas = _cameraVisible ? CameraStage.CamInkCanvas : BoardCanvas;
        int strokes = activeCanvas.Page.Strokes.Count;
        int nativeHz = SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz;
        double memMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
        string fpsPart = _measuredRenderFps > 0.5
            ? $"{_measuredRenderFps:0} FPS/{nativeHz}Hz ({_measuredFrameMs:0.0}ms)"
            : $"-- FPS/{nativeHz}Hz";
        string cacheTag = activeCanvas.IsCommittedGpuCacheActive
            ? $"GPU分桶 {activeCanvas.ActiveGpuBucketCount}×({activeCanvas.CommittedCacheScale:0.0}x)"
            : "直绘";
        string logTag = OhiBoardDebugLogger.Enabled ? " | LOG:ON" : "";
        var ft = OhiBoardPerfMonitor.GetFrameTimeStats();
        var memGc = OhiBoardPerfMonitor.GetMemoryAndGcSnapshot();
        string p99Tag = ft.Count >= 10
            ? $" · P99 {ft.P99Ms:0.0}ms · Max {OhiBoardPerfMonitor.GetMaxUiStallMs():0.0}ms"
            : "";
        string gcTag = $" · GC {memGc.Gen0}/{memGc.Gen1}/{memGc.Gen2}";

        if (_cameraVisible)
        {
            string camState = CameraStage.IsStationaryPowerSaveActive ? "静止节能" : "实时";
            string hwTag = CameraStage.IsGpuD3DImageActive
                ? "D3D11直通"
                : (CameraStage.IsCameraHardwareAccel ? "硬解" : "软解");
            string camPart = CameraStage.CurrentCameraWidth > 0
                ? $"展台 {CameraStage.CurrentCameraWidth}×{CameraStage.CurrentCameraHeight} {CameraStage.CurrentCameraFps:0.0}fps({hwTag}·{camState})"
                : "展台等待";
            DebugPerfText.Text = $"{fpsPart}{p99Tag} | {camPart} | 活笔 {activeCanvas.LastLiveFlushMs:0.0}ms | {strokes}笔 | {memMb:0}MB{gcTag}{logTag}";
        }
        else
        {
            DebugPerfText.Text = $"{fpsPart}{p99Tag} | 活笔 {activeCanvas.LastLiveFlushMs:0.0}ms · 擦 {activeCanvas.LastEraserMs:0.0}ms | {cacheTag} | {strokes}笔 | {memMb:0}MB{gcTag}{logTag}";
        }
    }

    private void OnSystemDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() => RefreshWindowDisplayEnvironment(forceApply: true));
    }

    private void CheckWindowMonitorChanged()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        IntPtr hMon = SystemPerformanceProfiler.GetMonitorHandleForWindow(hwnd);
        if (hMon != IntPtr.Zero && hMon != _lastMonitorHandle)
        {
            _lastMonitorHandle = hMon;
            RefreshWindowDisplayEnvironment(forceApply: false);
        }
    }

    private void RefreshWindowDisplayEnvironment(bool forceApply)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _lastMonitorHandle = SystemPerformanceProfiler.GetMonitorHandleForWindow(hwnd);
        }
        bool changed = SystemPerformanceProfiler.RefreshActiveDisplay(hwnd);
        if (changed || forceApply)
        {
            var disp = SystemPerformanceProfiler.ActiveDisplay;
            var tuning = _perfScheduler.ApplyDegradation(SystemPerformanceProfiler.ResolveTuningPlan(_settings));
            BoardCanvas.ApplyHardwareTuning(tuning);
            CameraStage.ApplyHardwareTuning(tuning);
            OhiBoardDebugLogger.Log("DISPLAY", $"ActiveMonitor updated: {disp.ShortLabel} | liveFlush={tuning.LiveInkFlushIntervalMs:0.##}ms");
            RefreshPerfHudText();
        }
    }

    private void EvaluateRuntimePerformanceScheduler()
    {
        if (!OhiBoardPerfMonitor.Enabled) return;
        var frameStats = OhiBoardPerfMonitor.GetFrameTimeStats();
        var liveStats = OhiBoardPerfMonitor.GetLiveFlushStats();
        if (frameStats.Count < 10 && liveStats.Count < 5) return;

        int hz = SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz;
        if (_perfScheduler.EvaluateWindow(frameStats.P95Ms, liveStats.P95Ms, hz))
        {
            var tuning = _perfScheduler.ApplyDegradation(SystemPerformanceProfiler.ResolveTuningPlan(_settings));
            BoardCanvas.ApplyHardwareTuning(tuning);
            CameraStage.ApplyHardwareTuning(tuning);
            RefreshPerfHudText();
        }
    }

    private void ExportPerformanceReport()
    {
        try
        {
            int totalStrokes = 0;
            foreach (var p in _pages) totalStrokes += p.Strokes.Count;
            double estVramMb = BoardCanvas.EstimateGpuCacheMemoryMb();
            string path = OhiBoardPerfMonitor.ExportReportToLogs(
                pageCount: _pages.Count,
                totalStrokes: totalStrokes,
                activeGpuBuckets: BoardCanvas.ActiveGpuBucketCount,
                gpuCacheScale: BoardCanvas.CommittedCacheScale,
                estimatedGpuCacheMb: estVramMb,
                activeDisplay: SystemPerformanceProfiler.ActiveDisplay);
            ShowToast($"已导出性能报告：{Path.GetFileName(path)}");
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast("导出性能报告失败: " + ex.Message);
        }
    }

    private void BumpDocumentRevision()
    {
        _documentRevision++;
        if (_currentPageIndex >= 0 && _currentPageIndex < _pages.Count)
        {
            _pages[_currentPageIndex].Touch();
        }
    }

    private bool HasAnyDocumentContent()
    {
        for (int i = 0; i < _pages.Count; i++)
        {
            if (_pages[i].Strokes.Count > 0 || _pages[i].Images.Count > 0) return true;
        }
        return false;
    }

    private void ConfigureAutoSaveTimer()
    {
        if (_settings == null) return;
        int mins = Math.Clamp(_settings.AutoSaveIntervalMinutes, 1, 60);
        _autoSaveTimer.Interval = TimeSpan.FromMinutes(mins);
        if (_settings.AutoSaveEnabled)
        {
            if (!_autoSaveTimer.IsEnabled) _autoSaveTimer.Start();
        }
        else
        {
            _autoSaveTimer.Stop();
            _autoSaveRetryTimer.Stop();
        }
    }

    private OhibDocumentService.OhibWorkspaceConfig BuildCurrentWorkspaceConfig() => new()
    {
        PenColor = _settings.DefaultPenColor,
        HighlighterColor = _settings.DefaultHighlighterColor,
        BrushStyle = (int)_settings.DefaultBrushStyle,
        PenThickness = _settings.DefaultPenThickness,
        HighlighterThickness = _settings.DefaultHighlighterThickness,
        EraserRadius = _settings.DefaultEraserRadius,
        RecentPenColors = _recentPenColors.Select(c => $"#{c.R:X2}{c.G:X2}{c.B:X2}").ToList()
    };

    /// <summary>
    /// Phase 1 Async Auto-Save:
    /// - Skips immediately when DocumentRevision is unchanged (O(1), 0 allocations).
    /// - P4 writing-aware deferral: defers 2s while teacher is actively writing (max 30s deadline so it never starves).
    /// - Captures lightweight immutable snapshot on UI thread (<= 1-2ms, ZERO PNG encoding / JSON / ZIP / disk IO!).
    /// - Single-flight background save with request coalescing and atomic .tmp replacement.
    /// </summary>
    private async Task TriggerAutoSaveAsync()
    {
        if (!_settings.AutoSaveEnabled || _pages.Count == 0) return;
        if (_documentRevision == _lastAutoSavedRevision || !HasAnyDocumentContent()) return;

        // P4 Writing Priority: defer auto-save while teacher is actively drawing, with a 30s max starvation deadline
        bool activelyWriting = BoardCanvas.IsActivelyWriting || CameraStage.CamInkCanvas.IsActivelyWriting;
        if (activelyWriting)
        {
            if (_autoSaveDeferredSinceUtc == DateTime.MinValue) _autoSaveDeferredSinceUtc = DateTime.UtcNow;
            if ((DateTime.UtcNow - _autoSaveDeferredSinceUtc).TotalSeconds < 30.0)
            {
                _autoSaveRetryTimer.Stop();
                _autoSaveRetryTimer.Start();
                return;
            }
        }
        _autoSaveDeferredSinceUtc = DateTime.MinValue;

        if (!_saveGate.Wait(0))
        {
            _autoSaveCoalescePending = true;
            return;
        }

        try
        {
            long revToSave = _documentRevision;
            string autoDir = _settings.ResolveAutoSaveDirectory();
            string target = Path.Combine(autoDir, _sessionAutoSaveFileName);
            int maxKeep = Math.Clamp(_settings.AutoSaveMaxKeep, 5, 200);

            long uiT0 = Stopwatch.GetTimestamp();
            var snapshot = OhibDocumentService.CaptureSnapshot(
                _pages,
                _currentPageIndex,
                explicitPreviewThumbnail: null, // Background software cover -> 0ms RenderTargetBitmap cost on UI!
                workspaceConfig: BuildCurrentWorkspaceConfig(),
                documentRevision: revToSave);
            double uiBlockMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;
            OhiBoardPerfMonitor.RecordAutoSaveUiBlock(uiBlockMs);

            long bgT0 = Stopwatch.GetTimestamp();
            await OhibDocumentService.SaveSnapshotAsync(target, snapshot);
            await Task.Run(() => PruneOldAutoSaves(autoDir, maxKeep));
            double bgMs = (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;
            OhiBoardPerfMonitor.RecordAutoSaveBackground(bgMs);

            _lastAutoSavedRevision = Math.Max(_lastAutoSavedRevision, revToSave);
            OhiBoardDebugLogger.Log("AUTOSAVE", $"AsyncAutoSave OK rev={revToSave} strokes={snapshot.TotalStrokes} uiBlock={uiBlockMs:0.00}ms bg={bgMs:0.0}ms");
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("AUTOSAVE", "AsyncAutoSave failed", ex);
        }
        finally
        {
            _saveGate.Release();
            if (_autoSaveCoalescePending)
            {
                _autoSaveCoalescePending = false;
                if (_documentRevision != _lastAutoSavedRevision)
                {
                    _ = Dispatcher.BeginInvoke(() => _ = TriggerAutoSaveAsync());
                }
            }
        }
    }

    private void FlushFinalAutoSaveOnExit()
    {
        if (!_settings.AutoSaveEnabled || _pages.Count == 0) return;
        try
        {
            // Wait up to 4 seconds for any in-flight background save to finish cleanly before exit flush
            if (!_saveGate.Wait(TimeSpan.FromSeconds(4))) return;
            try
            {
                if (_documentRevision == _lastAutoSavedRevision || !HasAnyDocumentContent()) return;
                string autoDir = _settings.ResolveAutoSaveDirectory();
                string target = Path.Combine(autoDir, _sessionAutoSaveFileName);
                int maxKeep = Math.Clamp(_settings.AutoSaveMaxKeep, 5, 200);
                var snapshot = OhibDocumentService.CaptureSnapshot(
                    _pages,
                    _currentPageIndex,
                    explicitPreviewThumbnail: null,
                    workspaceConfig: BuildCurrentWorkspaceConfig(),
                    documentRevision: _documentRevision);
                OhibDocumentService.WriteSnapshot(target, snapshot);
                PruneOldAutoSaves(autoDir, maxKeep);
                _lastAutoSavedRevision = _documentRevision;
            }
            finally
            {
                _saveGate.Release();
            }
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("AUTOSAVE", "FlushFinalAutoSaveOnExit failed", ex);
        }
    }

    private static void PruneOldAutoSaves(string autoDir, int maxKeep)
    {
        try
        {
            if (!Directory.Exists(autoDir)) return;
            var existing = Directory.GetFiles(autoDir, "*" + OhibDocumentService.FileExtension)
                .Select(f => new FileInfo(f))
                .OrderByDescending(fi => fi.LastWriteTimeUtc)
                .Skip(maxKeep);
            foreach (var old in existing)
            {
                try { old.Delete(); } catch { }
            }
        }
        catch { }
    }

    private void ApplyToolbarLayouts()
    {
        // 1. MainDock (+ synced Camera bottom dock)
        double mainS = Math.Clamp(_settings.MainDockScale, 0.75, 1.35);
        MainDockScale.ScaleX = mainS;
        MainDockScale.ScaleY = mainS;
        switch (_settings.MainDockPosition)
        {
            case "TopCenter":
                MainDock.HorizontalAlignment = HorizontalAlignment.Center;
                MainDock.VerticalAlignment = VerticalAlignment.Top;
                MainDock.Margin = new Thickness(0, 12, 0, 0);
                break;
            case "BottomLeft":
                MainDock.HorizontalAlignment = HorizontalAlignment.Left;
                MainDock.VerticalAlignment = VerticalAlignment.Bottom;
                MainDock.Margin = new Thickness(14, 0, 0, 12);
                break;
            case "BottomRight":
                MainDock.HorizontalAlignment = HorizontalAlignment.Right;
                MainDock.VerticalAlignment = VerticalAlignment.Bottom;
                MainDock.Margin = new Thickness(0, 0, 14, 12);
                break;
            default:
                MainDock.HorizontalAlignment = HorizontalAlignment.Center;
                MainDock.VerticalAlignment = VerticalAlignment.Bottom;
                MainDock.Margin = new Thickness(0, 0, 0, 12);
                break;
        }
        CameraStage.ApplyToolbarLayout(_settings.MainDockPosition, mainS);

        // 2. PageBar
        double pageS = Math.Clamp(_settings.PageBarScale, 0.75, 1.35);
        PageBarScale.ScaleX = pageS;
        PageBarScale.ScaleY = pageS;
        ApplyCornerPosition(PageBar, _settings.PageBarPosition, "BottomLeft");

        // 3. UtilityHud (Zoom / Minimize / Exit)
        double utilS = Math.Clamp(_settings.UtilityHudScale, 0.75, 1.35);
        BottomRightHudScale.ScaleX = utilS;
        BottomRightHudScale.ScaleY = utilS;
        ApplyCornerPosition(BottomRightHud, _settings.UtilityHudPosition, "BottomRight");

        // 4. Right/Left Edge Camera Switch Button
        double swS = Math.Clamp(_settings.SwitchBtnScale, 0.80, 1.35);
        RightEdgeSwitchScale.ScaleX = swS;
        RightEdgeSwitchScale.ScaleY = swS;
        switch (_settings.SwitchBtnPosition)
        {
            case "LeftCenter":
                RightEdgeSwitchBtn.HorizontalAlignment = HorizontalAlignment.Left;
                RightEdgeSwitchBtn.VerticalAlignment = VerticalAlignment.Center;
                RightEdgeSwitchBtn.Margin = new Thickness(4, 0, 0, 0);
                RightEdgeSwitchBtn.BorderThickness = new Thickness(0, 1.2, 1.2, 1.2);
                break;
            case "RightTop":
                RightEdgeSwitchBtn.HorizontalAlignment = HorizontalAlignment.Right;
                RightEdgeSwitchBtn.VerticalAlignment = VerticalAlignment.Top;
                RightEdgeSwitchBtn.Margin = new Thickness(0, 86, 4, 0);
                RightEdgeSwitchBtn.BorderThickness = new Thickness(1.2, 1.2, 0, 1.2);
                break;
            case "RightBottom":
                RightEdgeSwitchBtn.HorizontalAlignment = HorizontalAlignment.Right;
                RightEdgeSwitchBtn.VerticalAlignment = VerticalAlignment.Bottom;
                RightEdgeSwitchBtn.Margin = new Thickness(0, 0, 4, 86);
                RightEdgeSwitchBtn.BorderThickness = new Thickness(1.2, 1.2, 0, 1.2);
                break;
            default: // RightCenter
                RightEdgeSwitchBtn.HorizontalAlignment = HorizontalAlignment.Right;
                RightEdgeSwitchBtn.VerticalAlignment = VerticalAlignment.Center;
                RightEdgeSwitchBtn.Margin = new Thickness(0, 0, 4, 0);
                RightEdgeSwitchBtn.BorderThickness = new Thickness(1.2, 1.2, 0, 1.2);
                break;
        }

        // 5. Top Clock & ClassIsland Course HUDs
        double hudS = Math.Clamp(_settings.TopHudScale, 0.75, 1.35);
        TopClockScale.ScaleX = hudS;
        TopClockScale.ScaleY = hudS;
        TopCourseScale.ScaleX = hudS;
        TopCourseScale.ScaleY = hudS;
        switch (_settings.TopHudPosition)
        {
            case "TopSwapped":
                ApplyCornerPosition(TopClockHud, "TopRight", "TopRight");
                ApplyCornerPosition(TopCourseHud, "TopLeft", "TopLeft");
                break;
            case "BottomCorners":
                TopClockHud.HorizontalAlignment = HorizontalAlignment.Left;
                TopClockHud.VerticalAlignment = VerticalAlignment.Bottom;
                TopClockHud.Margin = new Thickness(14, 0, 0, 62);
                TopCourseHud.HorizontalAlignment = HorizontalAlignment.Right;
                TopCourseHud.VerticalAlignment = VerticalAlignment.Bottom;
                TopCourseHud.Margin = new Thickness(0, 0, 14, 62);
                break;
            default: // TopStandard
                ApplyCornerPosition(TopClockHud, "TopLeft", "TopLeft");
                ApplyCornerPosition(TopCourseHud, "TopRight", "TopRight");
                break;
        }
    }

    private static void ApplyCornerPosition(FrameworkElement el, string? pos, string fallback)
    {
        string p = string.IsNullOrWhiteSpace(pos) ? fallback : pos;
        switch (p)
        {
            case "TopLeft":
                el.HorizontalAlignment = HorizontalAlignment.Left;
                el.VerticalAlignment = VerticalAlignment.Top;
                el.Margin = new Thickness(14, 12, 0, 0);
                break;
            case "TopRight":
                el.HorizontalAlignment = HorizontalAlignment.Right;
                el.VerticalAlignment = VerticalAlignment.Top;
                el.Margin = new Thickness(0, 12, 14, 0);
                break;
            case "BottomRight":
                el.HorizontalAlignment = HorizontalAlignment.Right;
                el.VerticalAlignment = VerticalAlignment.Bottom;
                el.Margin = new Thickness(0, 0, 14, 12);
                break;
            default: // BottomLeft
                el.HorizontalAlignment = HorizontalAlignment.Left;
                el.VerticalAlignment = VerticalAlignment.Bottom;
                el.Margin = new Thickness(14, 0, 0, 12);
                break;
        }
    }

    private void UpdateClockHud()
    {
        if (!_settings.ShowTopClock)
        {
            TopClockHud.Visibility = Visibility.Collapsed;
            return;
        }
        TopClockHud.Visibility = Visibility.Visible;
        DateTime now = _settings.EnableClassIslandSync
            ? DateTime.Now.AddSeconds(_ciTimeOffsetSeconds)
            : DateTime.Now;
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

        if (_settings.DebugShowPerfHud)
        {
            RefreshPerfHudText();
        }
    }

    private void UpdateClassIslandHud(ClassIslandSnapshot snap)
    {
        SettingsModal.UpdateClassIslandStatus(snap);
        _pluginManager?.NotifyClassIslandSnapshotChanged(snap);

        if (!_settings.EnableClassIslandSync)
        {
            if (Math.Abs(_ciTimeOffsetSeconds) > 0.001)
            {
                _ciTimeOffsetSeconds = 0.0;
                UpdateClockHud();
            }
            TopCourseHud.Visibility = Visibility.Collapsed;
            return;
        }

        if (snap.IsConnected && Math.Abs(snap.TimeOffsetSeconds - _ciTimeOffsetSeconds) >= 0.05)
        {
            _ciTimeOffsetSeconds = snap.TimeOffsetSeconds;
            UpdateClockHud();
        }

        if (!_settings.ShowTopCourse || !snap.IsConnected)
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

    private void OpenOhibLibrary_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        OhibLibraryModal.Open(_settings);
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
        s.DefaultPenColor = string.IsNullOrWhiteSpace(s.StartupPenColor) ? "#FFFFFF" : s.StartupPenColor;
        s.DefaultHighlighterColor = string.IsNullOrWhiteSpace(s.StartupHighlighterColor) ? "#FACC15" : s.StartupHighlighterColor;
        s.DefaultPenThickness = Math.Clamp(s.StartupPenThickness, 1.0, 28.0);
        s.DefaultBrushStyle = Enum.IsDefined(typeof(BrushStyle), s.StartupBrushStyle) ? s.StartupBrushStyle : BrushStyle.Monoline;
        s.DefaultHighlighterThickness = Math.Clamp(s.StartupHighlighterThickness, 10.0, 50.0);
        s.DefaultEraserRadius = Math.Clamp(s.StartupEraserRadius, 10.0, 90.0);
        s.RecentPenColors = (s.StartupRecentColors is { Count: > 0 })
            ? s.StartupRecentColors.Take(3).ToList()
            : ["#FFFFFF", "#EF4444", "#2563EB"];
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
                _settings.DefaultHighlighterColor = string.IsNullOrWhiteSpace(workspace.HighlighterColor) ? "#FACC15" : workspace.HighlighterColor;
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
            _lastAutoSavedRevision = _documentRevision;
            OhiBoardDebugLogger.Log("DOC", $"LoadOhib OK file={filePath} pages={_pages.Count} activePage={pageIdx + 1}");
            ShowToast($"已打开板书：{Path.GetFileName(filePath)}（共 {_pages.Count} 页，已还原画笔配置）");
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("DOC", $"LoadOhib failed file={filePath}", ex);
            ShowToast("打开 .ohib 失败: " + ex.Message);
        }
    }

    private async void SaveOhibDocument(bool forceSaveAs)
    {
        try
        {
            string? targetPath = forceSaveAs ? null : _currentDocumentPath;
            if (forceSaveAs)
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "另存为 OhiBoard 板书文件",
                    Filter = "OhiBoard 板书文件 (*.ohib)|*.ohib",
                    DefaultExt = ".ohib",
                    AddExtension = true,
                    InitialDirectory = _settings.ResolveSaveDirectory(),
                    FileName = $"OhiBoard_{DateTime.Now:yyyyMMdd_HHmmss}.ohib"
                };
                if (dlg.ShowDialog() != true) return;
                targetPath = dlg.FileName;
            }
            else if (string.IsNullOrWhiteSpace(targetPath))
            {
                // Direct silent save to default save directory (Documents\OhiBoard or configured folder) — no dialog!
                targetPath = Path.Combine(_settings.ResolveSaveDirectory(), $"OhiBoard_{DateTime.Now:yyyyMMdd_HHmmss}.ohib");
            }

            long revToSave = _documentRevision;
            long uiT0 = Stopwatch.GetTimestamp();
            var snapshot = OhibDocumentService.CaptureSnapshot(
                _pages,
                _currentPageIndex,
                explicitPreviewThumbnail: null,
                workspaceConfig: BuildCurrentWorkspaceConfig(),
                documentRevision: revToSave);
            double uiBlockMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;
            OhiBoardPerfMonitor.RecordAutoSaveUiBlock(uiBlockMs);

            await _saveGate.WaitAsync();
            try
            {
                await OhibDocumentService.SaveSnapshotAsync(targetPath, snapshot);
            }
            finally
            {
                _saveGate.Release();
            }

            _currentDocumentPath = targetPath;
            _lastAutoSavedRevision = Math.Max(_lastAutoSavedRevision, revToSave);
            OhiBoardDebugLogger.Log("DOC", $"SaveOhib OK file={targetPath} pages={snapshot.Pages.Count} uiBlock={uiBlockMs:0.00}ms forceSaveAs={forceSaveAs}");
            ShowToast($"已保存板书：{Path.GetFileName(targetPath)}（共 {snapshot.Pages.Count} 页）");
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("DOC", $"SaveOhib failed forceSaveAs={forceSaveAs}", ex);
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
        if (_pluginManager != null && _pluginManager.TryHandleShortcut(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (OhibLibraryModal.Visibility == Visibility.Visible) OhibLibraryModal.Close();
            else if (SettingsModal.Visibility == Visibility.Visible) SettingsModal.Close();
            else if (TeachingTools.IsAnyToolOpen) TeachingTools.CloseAll();
            else if (PopoverBackdrop.Visibility == Visibility.Visible) ClosePopovers();
            else if (_cameraVisible) HideCameraStage();
        }
        else if (e.Key == Key.L && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            ClosePopovers();
            OhibLibraryModal.Open(_settings);
            e.Handled = true;
        }
        else if (e.Key == Key.OemComma && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            ClosePopovers();
            SettingsModal.Open(_settings, _ciBridge.Latest, _pluginManager);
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
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        _autoSaveTimer.Stop();
        _autoSaveRetryTimer.Stop();
        FlushFinalAutoSaveOnExit();
        _clockTimer.Stop();
        _pluginManager.Dispose();
        _settings.Save();
        OhiBoardDebugLogger.Log("SHUTDOWN", "OhiBoard closing cleanly.");
        ConfigurePerfStatusHud(false);
        OhiBoardDebugLogger.FlushAndStop();
        NativeGpuContext.Instance.Dispose();
        if (!_silentUpdateLaunched && !string.IsNullOrEmpty(_pendingSilentUpdatePath))
        {
            UpdateService.LaunchSilentUpdateHandoff(_pendingSilentUpdatePath, _pendingSilentUpdateEdition, relaunchAfter: false, out _);
            _silentUpdateLaunched = true;
        }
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
