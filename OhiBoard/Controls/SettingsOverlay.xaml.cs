using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Plugins;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public partial class SettingsOverlay : UserControl
{
    private AppSettings? _settings;
    private PluginManager? _pluginManager;
    private bool _suppress;

    private static readonly string[] StartupPenSwatches =
    [
        "#FFFFFF", "#EF4444", "#2563EB", "#FACC15",
        "#22C55E", "#111827", "#F97316", "#A855F7"
    ];

    private static readonly string[] StartupBgSwatches =
    [
        "#1B4332", "#14362B", "#14181F", "#16243E",
        "#FFFFFF", "#F8F6F0", "#ECEFF4", "#FEF9C3"
    ];

    public event Action? SettingsApplied;
    public event Action? ApplyStartupDefaultsNowRequested;
    public event Action? ApplyCameraDefaultsNowRequested;
    public event Action? ReconnectClassIslandRequested;
    public event Action? OpenOhibLibraryRequested;
    public event Action? ExportPerfReportRequested;
    public event Action? RunBenchmarkRequested;
    public event Action? CheckUpdatesRequested;
    public event Action<string>? ToastMessage;

    public SettingsOverlay()
    {
        _suppress = true;
        InitializeComponent();
        BuildStartupSwatchRows();
        SelectTab(0);
        _suppress = false;
    }

    public void Open(AppSettings settings, ClassIslandSnapshot latestCi, PluginManager? pluginManager = null)
    {
        _settings = settings;
        _pluginManager = pluginManager;
        LoadIntoUi(settings);
        UpdateClassIslandStatus(latestCi);
        RefreshPluginsUi();
        Visibility = Visibility.Visible;
    }

    public void Close()
    {
        Visibility = Visibility.Collapsed;
    }

    public void UpdateClassIslandStatus(ClassIslandSnapshot snap)
    {
        if (CiStatusLabel == null || CiStatusDot == null) return;
        string status = snap.ConnectionText;
        if (snap.IsConnected && Math.Abs(snap.TimeOffsetSeconds) >= 0.5)
        {
            string sign = snap.TimeOffsetSeconds > 0 ? "+" : "";
            status += $" · 时间偏移 {sign}{snap.TimeOffsetSeconds:0.#}秒";
        }
        CiStatusLabel.Text = status;
        CiStatusDot.Fill = snap.IsConnected
            ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
            : new SolidColorBrush(Color.FromRgb(148, 163, 184));
    }

    private void BuildStartupSwatchRows()
    {
        StartupPenSwatchPanel.Children.Clear();
        foreach (string hex in StartupPenSwatches)
        {
            Color c = ParseColor(hex, Colors.White);
            var btn = CreateCircleSwatch(c, hex);
            btn.Click += (_, _) =>
            {
                if (_settings == null) return;
                _settings.StartupPenColor = hex;
                UpdateStartupColorPreview();
                _settings.SaveDebounced();
            };
            StartupPenSwatchPanel.Children.Add(btn);
        }

        StartupBgSwatchPanel.Children.Clear();
        foreach (string hex in StartupBgSwatches)
        {
            Color c = ParseColor(hex, Color.FromRgb(27, 67, 50));
            var btn = CreateCircleSwatch(c, hex);
            btn.Click += (_, _) =>
            {
                if (_settings == null) return;
                _settings.DefaultBoardColor = hex;
                UpdateStartupColorPreview();
                _settings.SaveDebounced();
            };
            StartupBgSwatchPanel.Children.Add(btn);
        }
    }

    private static Button CreateCircleSwatch(Color c, string hex)
    {
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        bd.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding("BorderBrush") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        bd.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding("BorderThickness") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        tpl.VisualTree = bd;

        return new Button
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(0, 2, 6, 2),
            Background = new SolidColorBrush(c),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 15, 23, 42)),
            BorderThickness = new Thickness(1.4),
            Cursor = Cursors.Hand,
            Tag = hex,
            ToolTip = hex,
            Template = tpl
        };
    }

    private void UpdateStartupColorPreview()
    {
        if (_settings == null) return;
        Color penC = ParseColor(_settings.StartupPenColor, Colors.White);
        StartupPenHexText.Text = $"#{penC.R:X2}{penC.G:X2}{penC.B:X2}";
        StartupPenColorPreview.Background = new SolidColorBrush(penC);
        PrevStartupPenDot.Fill = new SolidColorBrush(penC);
        PrevStartupHiDot.Fill = new SolidColorBrush(Color.FromArgb(170, penC.R, penC.G, penC.B));

        foreach (UIElement el in StartupPenSwatchPanel.Children)
        {
            if (el is Button b && b.Tag is string hx)
            {
                bool active = hx.Equals(_settings.StartupPenColor, StringComparison.OrdinalIgnoreCase);
                b.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromArgb(65, 15, 23, 42));
                b.BorderThickness = new Thickness(active ? 2.4 : 1.4);
            }
        }

        Color bgC = ParseColor(_settings.DefaultBoardColor, Color.FromRgb(27, 67, 50));
        StartupBgColorPreview.Background = new SolidColorBrush(bgC);
        foreach (UIElement el in StartupBgSwatchPanel.Children)
        {
            if (el is Button b && b.Tag is string hx)
            {
                bool active = hx.Equals(_settings.DefaultBoardColor, StringComparison.OrdinalIgnoreCase);
                b.BorderBrush = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromArgb(65, 15, 23, 42));
                b.BorderThickness = new Thickness(active ? 2.4 : 1.4);
            }
        }
    }

    private void LoadIntoUi(AppSettings s)
    {
        _suppress = true;

        // Tab 0: Visual Toolbar Layout & Scaling
        SelectComboByTag(CmbMainDockPos, s.MainDockPosition, 0);
        SldMainDockScale.Value = Math.Clamp(s.MainDockScale, 0.75, 1.35);
        SelectComboByTag(CmbPageBarPos, s.PageBarPosition, 0);
        SldPageBarScale.Value = Math.Clamp(s.PageBarScale, 0.75, 1.35);
        SelectComboByTag(CmbUtilHudPos, s.UtilityHudPosition, 0);
        SldUtilHudScale.Value = Math.Clamp(s.UtilityHudScale, 0.75, 1.35);
        SelectComboByTag(CmbSwitchPos, s.SwitchBtnPosition, 0);
        SldSwitchScale.Value = Math.Clamp(s.SwitchBtnScale, 0.80, 1.35);
        SelectComboByTag(CmbTopHudPos, s.TopHudPosition, 0);
        SldTopHudScale.Value = Math.Clamp(s.TopHudScale, 0.75, 1.35);
        UpdateLayoutPreviewAndLabels();

        // Tab 1: Startup Defaults & Ink
        SelectComboByTag(CmbStartupBrush, s.StartupBrushStyle.ToString(), 0);
        SldStartupPenSize.Value = Math.Clamp(s.StartupPenThickness, 1, 28);
        SldStartupHiSize.Value = Math.Clamp(s.StartupHighlighterThickness, 10, 50);
        SldStartupEraserSize.Value = Math.Clamp(s.StartupEraserRadius, 10, 90);
        SelectComboByTag(CmbStartupPattern, s.DefaultPattern.ToString(), 0);
        SelectComboByTag(CmbStabilizer, Math.Clamp(s.MicroStabilizerLevel, 0, 3).ToString(), 2);
        ChkTwoFingerPan.IsChecked = s.EnableTwoFingerPanZoom;
        ChkPinchPanPriority.IsChecked = s.EnablePinchPanPriority;
        PalmThreshSlider.Value = Math.Clamp(s.PalmEraserThresholdPx, 18, 68);
        PalmThreshLabel.Text = $"手掌橡皮擦触发面积阈值: {PalmThreshSlider.Value:0} px";
        UpdateStartupColorPreview();
        UpdateStartupSizePreviews();

        // Tab 2: Camera Startup Params & Gestures
        SelectComboByTag(CmbCamRes, s.AutoSelectCameraResolution ? "auto" : $"{s.PreferredCameraWidth}x{s.PreferredCameraHeight}", 0);
        if (TxtHardwareCamProfile != null) TxtHardwareCamProfile.Text = SystemPerformanceProfiler.Current.SummaryText;
        SldCamStartupRot.Value = Math.Clamp(((s.DefaultCameraRotation % 360) + 360) % 360, 0, 360);
        TxtCamStartupRot.Text = $"{SldCamStartupRot.Value:0}°";
        ChkCamMirror.IsChecked = s.CameraMirrorH;
        ChkCamAutoExp.IsChecked = s.CameraStartupAutoExposure;
        ChkCamAutoFocus.IsChecked = s.CameraStartupAutoFocus;
        ChkAutoFitPaper.IsChecked = s.AutoFitPaperOnCameraOpen;
        ChkCamApplyTuning.IsChecked = s.CameraStartupApplyImageTuning;
        SldCamBright.Value = Math.Clamp(s.CameraStartupBrightness, 0, 100);
        TxtCamBright.Text = $"{SldCamBright.Value:0}%";
        SldCamContrast.Value = Math.Clamp(s.CameraStartupContrast, 0, 100);
        TxtCamContrast.Text = $"{SldCamContrast.Value:0}%";
        CamTuningSlidersPanel.IsEnabled = s.CameraStartupApplyImageTuning;
        CamTuningSlidersPanel.Opacity = s.CameraStartupApplyImageTuning ? 1.0 : 0.45;

        ChkEdgeRight.IsChecked = s.EnableEdgeSwipeRight;
        ChkEdgeBottom.IsChecked = s.EnableEdgeSwipeBottom;
        ChkHwArmLift.IsChecked = s.EnableHardwareArmLift;
        ChkHwCloseFold.IsChecked = s.CloseCameraOnFold;
        ChkCamWarm.IsChecked = s.KeepCameraWarm;
        ChkCamDocked.IsChecked = s.CameraDockedMode;

        // Tab 3: ClassIsland
        ChkCiSync.IsChecked = s.EnableClassIslandSync;
        CiPortBox.Text = s.ClassIslandBridgePort.ToString();
        ChkTopClock.IsChecked = s.ShowTopClock;
        ChkClockSec.IsChecked = s.ShowClockSeconds;
        ChkClockDate.IsChecked = s.ShowClockDate;
        ChkTopCourse.IsChecked = s.ShowTopCourse;
        ChkCourseCountdown.IsChecked = s.ShowCourseCountdown;
        ChkNextCourse.IsChecked = s.ShowNextCourse;
        ChkCourseTeacher.IsChecked = s.ShowCourseTeacher;
        HudOpacitySlider.Value = Math.Clamp(s.TopHudOpacity, 0.35, 1.0);
        HudOpacityLabel.Text = $"信息栏透明度: {HudOpacitySlider.Value * 100:0}%";

        // Tab 4: System, Hardware Performance Benchmark & Granular Controls
        if (TxtHardwareDetail != null) TxtHardwareDetail.Text = SystemPerformanceProfiler.Current.DetailedSummaryText;
        UpdateBenchmarkSummaryLabel(s);
        SelectComboByTag(CmbPerformanceMode, s.PerformanceMode, 0);
        if (CmbInkBackend != null) SelectComboByTag(CmbInkBackend, s.InkRenderBackend, 0);
        if (ChkEnableInkGpuCache != null) ChkEnableInkGpuCache.IsChecked = s.EnableInkGpuCache;
        if (ChkLowLatencyInk != null) ChkLowLatencyInk.IsChecked = s.EnableLowLatencySyncInk;
        if (CmbInkCacheTexDim != null) SelectComboByTag(CmbInkCacheTexDim, s.InkCacheMaxTextureDim.ToString(), 2);
        if (CmbInkCacheMinStrokes != null) SelectComboByTag(CmbInkCacheMinStrokes, s.InkCacheMinStrokes.ToString(), 1);
        if (CmbInkSpacing != null) SelectComboByTag(CmbInkSpacing, s.InkSampleSpacingMode, 1);
        if (ChkCamPowerSave != null) ChkCamPowerSave.IsChecked = s.EnableCameraStationaryPowerSave;
        if (CmbCamPowerSaveAgg != null) SelectComboByTag(CmbCamPowerSaveAgg, s.CameraPowerSaveAggression, 1);
        if (CmbCamScaling != null) SelectComboByTag(CmbCamScaling, s.CameraScalingQuality, 0);
        if (ChkCamHwMft != null) ChkCamHwMft.IsChecked = s.EnableCameraHardwareMft;
        if (ChkSlideAnim != null) ChkSlideAnim.IsChecked = s.EnableTransitionAnimations;
        if (CmbPaperPrecision != null) SelectComboByTag(CmbPaperPrecision, s.PaperDetectorPrecision, 1);
        if (ChkDebugLog != null) ChkDebugLog.IsChecked = s.EnableDebugLogging;
        if (ChkDebugLogInk != null) ChkDebugLogInk.IsChecked = s.DebugLogInkEvents;
        if (ChkDebugLogCam != null) ChkDebugLogCam.IsChecked = s.DebugLogCameraEvents;
        if (ChkDebugPerfHud != null) ChkDebugPerfHud.IsChecked = s.DebugShowPerfHud;
        if (SldDebugPerfHudScale != null)
        {
            SldDebugPerfHudScale.Value = Math.Clamp(s.DebugPerfHudScale, 0.70, 1.60);
            if (TxtDebugPerfHudScale != null) TxtDebugPerfHudScale.Text = $"{SldDebugPerfHudScale.Value * 100:0}%";
        }
        if (TxtDataRootPath != null) TxtDataRootPath.Text = $"数据目录：{AppSettings.UserDataRoot}";
        if (TxtCurrentVersionEdition != null)
            TxtCurrentVersionEdition.Text = $"v{UpdateService.CurrentVersionString} · {UpdateService.GetEditionDisplayName(UpdateService.DetectCurrentEdition())}";
        if (ChkAutoCheckUpdates != null) ChkAutoCheckUpdates.IsChecked = s.AutoCheckUpdates;
        if (CmbUpdateMirror != null) SelectComboByTag(CmbUpdateMirror, s.UpdateMirrorId, 0);
        if (TxtCustomMirror != null) TxtCustomMirror.Text = s.CustomUpdateMirrorUrl ?? "";
        ChkStartFs.IsChecked = s.StartInFullscreen;
        ChkAntiHijack.IsChecked = s.AutoReassertFullscreen;
        ExportDirBox.Text = s.ResolveSaveDirectory();
        if (PhotoDirBox != null) PhotoDirBox.Text = s.ResolvePhotoDirectory();
        ChkAutoSave.IsChecked = s.AutoSaveEnabled;
        SelectComboByTag(CmbAutoSaveInterval, s.AutoSaveIntervalMinutes.ToString(), 1);

        _suppress = false;
    }

    private void UpdateLayoutPreviewAndLabels()
    {
        if (TxtMainDockScale == null || PrevMainDock == null) return;

        double mainS = SldMainDockScale.Value;
        double pageS = SldPageBarScale.Value;
        double utilS = SldUtilHudScale.Value;
        double swS = SldSwitchScale.Value;
        double hudS = SldTopHudScale.Value;

        TxtMainDockScale.Text = $"{mainS * 100:0}%";
        TxtPageBarScale.Text = $"{pageS * 100:0}%";
        TxtUtilHudScale.Text = $"{utilS * 100:0}%";
        TxtSwitchScale.Text = $"{swS * 100:0}%";
        TxtTopHudScale.Text = $"{hudS * 100:0}%";

        PrevMainScale.ScaleX = PrevMainScale.ScaleY = mainS;
        PrevPageScale.ScaleX = PrevPageScale.ScaleY = pageS;
        PrevUtilScale.ScaleX = PrevUtilScale.ScaleY = utilS;
        PrevSwitchScale.ScaleX = PrevSwitchScale.ScaleY = swS;
        PrevClockScale.ScaleX = PrevClockScale.ScaleY = hudS;
        PrevCourseScale.ScaleX = PrevCourseScale.ScaleY = hudS;

        string mainPos = GetSelectedTag(CmbMainDockPos, "BottomCenter");
        switch (mainPos)
        {
            case "TopCenter": PrevMainDock.HorizontalAlignment = HorizontalAlignment.Center; PrevMainDock.VerticalAlignment = VerticalAlignment.Top; break;
            case "BottomLeft": PrevMainDock.HorizontalAlignment = HorizontalAlignment.Left; PrevMainDock.VerticalAlignment = VerticalAlignment.Bottom; break;
            case "BottomRight": PrevMainDock.HorizontalAlignment = HorizontalAlignment.Right; PrevMainDock.VerticalAlignment = VerticalAlignment.Bottom; break;
            default: PrevMainDock.HorizontalAlignment = HorizontalAlignment.Center; PrevMainDock.VerticalAlignment = VerticalAlignment.Bottom; break;
        }

        ApplyPreviewCorner(PrevPageBar, GetSelectedTag(CmbPageBarPos, "BottomLeft"));
        ApplyPreviewCorner(PrevUtilHud, GetSelectedTag(CmbUtilHudPos, "BottomRight"));

        string swPos = GetSelectedTag(CmbSwitchPos, "RightCenter");
        PrevSwitchBtn.Visibility = ChkEdgeRight?.IsChecked == false ? Visibility.Collapsed : Visibility.Visible;
        switch (swPos)
        {
            case "LeftCenter": PrevSwitchBtn.HorizontalAlignment = HorizontalAlignment.Left; PrevSwitchBtn.VerticalAlignment = VerticalAlignment.Center; PrevSwitchBtn.Margin = new Thickness(0); break;
            case "RightTop": PrevSwitchBtn.HorizontalAlignment = HorizontalAlignment.Right; PrevSwitchBtn.VerticalAlignment = VerticalAlignment.Top; PrevSwitchBtn.Margin = new Thickness(0, 26, 0, 0); break;
            case "RightBottom": PrevSwitchBtn.HorizontalAlignment = HorizontalAlignment.Right; PrevSwitchBtn.VerticalAlignment = VerticalAlignment.Bottom; PrevSwitchBtn.Margin = new Thickness(0, 0, 0, 26); break;
            default: PrevSwitchBtn.HorizontalAlignment = HorizontalAlignment.Right; PrevSwitchBtn.VerticalAlignment = VerticalAlignment.Center; PrevSwitchBtn.Margin = new Thickness(0); break;
        }

        string hudPos = GetSelectedTag(CmbTopHudPos, "TopStandard");
        switch (hudPos)
        {
            case "TopSwapped":
                ApplyPreviewCorner(PrevClockHud, "TopRight");
                ApplyPreviewCorner(PrevCourseHud, "TopLeft");
                PrevClockHud.Margin = new Thickness(0);
                PrevCourseHud.Margin = new Thickness(0);
                break;
            case "BottomCorners":
                ApplyPreviewCorner(PrevClockHud, "BottomLeft");
                ApplyPreviewCorner(PrevCourseHud, "BottomRight");
                PrevClockHud.Margin = new Thickness(0, 0, 0, 24);
                PrevCourseHud.Margin = new Thickness(0, 0, 0, 24);
                break;
            default:
                ApplyPreviewCorner(PrevClockHud, "TopLeft");
                ApplyPreviewCorner(PrevCourseHud, "TopRight");
                PrevClockHud.Margin = new Thickness(0);
                PrevCourseHud.Margin = new Thickness(0);
                break;
        }
    }

    private static void ApplyPreviewCorner(FrameworkElement el, string pos)
    {
        switch (pos)
        {
            case "TopLeft": el.HorizontalAlignment = HorizontalAlignment.Left; el.VerticalAlignment = VerticalAlignment.Top; break;
            case "TopRight": el.HorizontalAlignment = HorizontalAlignment.Right; el.VerticalAlignment = VerticalAlignment.Top; break;
            case "BottomRight": el.HorizontalAlignment = HorizontalAlignment.Right; el.VerticalAlignment = VerticalAlignment.Bottom; break;
            default: el.HorizontalAlignment = HorizontalAlignment.Left; el.VerticalAlignment = VerticalAlignment.Bottom; break;
        }
    }

    private void UpdateStartupSizePreviews()
    {
        if (TxtStartupPenSize == null || PrevStartupPenDot == null) return;
        double pen = SldStartupPenSize.Value;
        double hi = SldStartupHiSize.Value;
        double er = SldStartupEraserSize.Value;

        TxtStartupPenSize.Text = $"{pen:0} px";
        TxtStartupHiSize.Text = $"{hi:0} px";
        TxtStartupEraserSize.Text = $"{er:0} px";

        double penD = Math.Clamp(3.0 + (pen - 1.0) / 27.0 * 20.0, 3, 23);
        PrevStartupPenDot.Width = PrevStartupPenDot.Height = penD;

        double hiD = Math.Clamp(6.0 + (hi - 10.0) / 40.0 * 17.0, 6, 23);
        PrevStartupHiDot.Width = PrevStartupHiDot.Height = hiD;

        double erD = Math.Clamp(6.0 + (er - 10.0) / 80.0 * 18.0, 6, 24);
        PrevStartupEraserDot.Width = PrevStartupEraserDot.Height = erD;
    }

    private void WriteBackAndNotify()
    {
        if (_suppress || _settings == null) return;

        // Tab 0: Toolbar Layout & Scale
        _settings.MainDockPosition = GetSelectedTag(CmbMainDockPos, "BottomCenter");
        _settings.MainDockScale = SldMainDockScale.Value;
        _settings.PageBarPosition = GetSelectedTag(CmbPageBarPos, "BottomLeft");
        _settings.PageBarScale = SldPageBarScale.Value;
        _settings.UtilityHudPosition = GetSelectedTag(CmbUtilHudPos, "BottomRight");
        _settings.UtilityHudScale = SldUtilHudScale.Value;
        _settings.SwitchBtnPosition = GetSelectedTag(CmbSwitchPos, "RightCenter");
        _settings.SwitchBtnScale = SldSwitchScale.Value;
        _settings.TopHudPosition = GetSelectedTag(CmbTopHudPos, "TopStandard");
        _settings.TopHudScale = SldTopHudScale.Value;

        // Tab 1: Startup Defaults & Touch
        if (Enum.TryParse<BrushStyle>(GetSelectedTag(CmbStartupBrush, "Monoline"), out var bs))
            _settings.StartupBrushStyle = bs;
        _settings.StartupPenThickness = SldStartupPenSize.Value;
        _settings.StartupHighlighterThickness = SldStartupHiSize.Value;
        _settings.StartupEraserRadius = SldStartupEraserSize.Value;
        if (Enum.TryParse<BackgroundPattern>(GetSelectedTag(CmbStartupPattern, "None"), out var pat))
            _settings.DefaultPattern = pat;
        if (int.TryParse(GetSelectedTag(CmbStabilizer, "2"), out int stab))
            _settings.MicroStabilizerLevel = Math.Clamp(stab, 0, 3);
        _settings.EnableTwoFingerPanZoom = ChkTwoFingerPan.IsChecked == true;
        _settings.EnablePinchPanPriority = ChkPinchPanPriority.IsChecked == true;
        _settings.PalmEraserThresholdPx = PalmThreshSlider.Value;

        // Tab 2: Camera Startup Params & Gestures
        string resTag = GetSelectedTag(CmbCamRes, "auto");
        if (resTag == "auto")
        {
            _settings.AutoSelectCameraResolution = true;
            _settings.PreferredCameraWidth = SystemPerformanceProfiler.Current.RecommendedWidth;
            _settings.PreferredCameraHeight = SystemPerformanceProfiler.Current.RecommendedHeight;
        }
        else
        {
            _settings.AutoSelectCameraResolution = false;
            string[] resParts = resTag.Split('x');
            if (resParts.Length == 2 && int.TryParse(resParts[0], out int cw) && int.TryParse(resParts[1], out int ch))
            {
                _settings.PreferredCameraWidth = cw;
                _settings.PreferredCameraHeight = ch;
            }
        }
        _settings.DefaultCameraRotation = SldCamStartupRot.Value;
        _settings.CameraMirrorH = ChkCamMirror.IsChecked == true;
        _settings.CameraStartupAutoExposure = ChkCamAutoExp.IsChecked == true;
        _settings.CameraStartupAutoFocus = ChkCamAutoFocus.IsChecked == true;
        _settings.AutoFitPaperOnCameraOpen = ChkAutoFitPaper.IsChecked == true;
        _settings.CameraStartupApplyImageTuning = ChkCamApplyTuning.IsChecked == true;
        _settings.CameraStartupBrightness = (int)Math.Round(SldCamBright.Value);
        _settings.CameraStartupContrast = (int)Math.Round(SldCamContrast.Value);
        CamTuningSlidersPanel.IsEnabled = _settings.CameraStartupApplyImageTuning;
        CamTuningSlidersPanel.Opacity = _settings.CameraStartupApplyImageTuning ? 1.0 : 0.45;

        _settings.EnableEdgeSwipeRight = ChkEdgeRight.IsChecked == true;
        _settings.EnableEdgeSwipeBottom = ChkEdgeBottom.IsChecked == true;
        _settings.EnableHardwareArmLift = ChkHwArmLift.IsChecked == true;
        _settings.CloseCameraOnFold = ChkHwCloseFold.IsChecked == true;
        _settings.KeepCameraWarm = ChkCamWarm.IsChecked == true;
        _settings.CameraDockedMode = ChkCamDocked.IsChecked == true;

        // Tab 3: ClassIsland
        _settings.EnableClassIslandSync = ChkCiSync.IsChecked == true;
        _settings.ShowTopClock = ChkTopClock.IsChecked == true;
        _settings.ShowClockSeconds = ChkClockSec.IsChecked == true;
        _settings.ShowClockDate = ChkClockDate.IsChecked == true;
        _settings.ShowTopCourse = ChkTopCourse.IsChecked == true;
        _settings.ShowCourseCountdown = ChkCourseCountdown.IsChecked == true;
        _settings.ShowNextCourse = ChkNextCourse.IsChecked == true;
        _settings.ShowCourseTeacher = ChkCourseTeacher.IsChecked == true;
        _settings.TopHudOpacity = HudOpacitySlider.Value;

        // Tab 4: System, Hardware Performance & Auto-Save
        _settings.PerformanceMode = GetSelectedTag(CmbPerformanceMode, "Auto");
        if (CmbInkBackend != null) _settings.InkRenderBackend = GetSelectedTag(CmbInkBackend, "Auto");
        if (ChkEnableInkGpuCache != null) _settings.EnableInkGpuCache = ChkEnableInkGpuCache.IsChecked == true;
        if (ChkLowLatencyInk != null) _settings.EnableLowLatencySyncInk = ChkLowLatencyInk.IsChecked == true;
        if (CmbInkCacheTexDim != null && int.TryParse(GetSelectedTag(CmbInkCacheTexDim, "3072"), out int texDim))
            _settings.InkCacheMaxTextureDim = texDim;
        if (CmbInkCacheMinStrokes != null && int.TryParse(GetSelectedTag(CmbInkCacheMinStrokes, "8"), out int minStr))
            _settings.InkCacheMinStrokes = minStr;
        if (CmbInkSpacing != null) _settings.InkSampleSpacingMode = GetSelectedTag(CmbInkSpacing, "Standard");
        if (ChkCamPowerSave != null) _settings.EnableCameraStationaryPowerSave = ChkCamPowerSave.IsChecked == true;
        if (CmbCamPowerSaveAgg != null) _settings.CameraPowerSaveAggression = GetSelectedTag(CmbCamPowerSaveAgg, "Standard");
        if (CmbCamScaling != null) _settings.CameraScalingQuality = GetSelectedTag(CmbCamScaling, "Auto");
        if (ChkCamHwMft != null) _settings.EnableCameraHardwareMft = ChkCamHwMft.IsChecked == true;
        if (ChkSlideAnim != null) _settings.EnableTransitionAnimations = ChkSlideAnim.IsChecked == true;
        if (CmbPaperPrecision != null) _settings.PaperDetectorPrecision = GetSelectedTag(CmbPaperPrecision, "Standard");
        if (ChkDebugLog != null) _settings.EnableDebugLogging = ChkDebugLog.IsChecked == true;
        if (ChkDebugLogInk != null) _settings.DebugLogInkEvents = ChkDebugLogInk.IsChecked == true;
        if (ChkDebugLogCam != null) _settings.DebugLogCameraEvents = ChkDebugLogCam.IsChecked == true;
        if (ChkDebugPerfHud != null) _settings.DebugShowPerfHud = ChkDebugPerfHud.IsChecked == true;
        if (SldDebugPerfHudScale != null) _settings.DebugPerfHudScale = Math.Clamp(SldDebugPerfHudScale.Value, 0.70, 1.60);
        if (ChkAutoCheckUpdates != null) _settings.AutoCheckUpdates = ChkAutoCheckUpdates.IsChecked == true;
        if (CmbUpdateMirror != null) _settings.UpdateMirrorId = GetSelectedTag(CmbUpdateMirror, "Auto");
        if (TxtCustomMirror != null) _settings.CustomUpdateMirrorUrl = TxtCustomMirror.Text.Trim();

        if (_settings.AutoSelectCameraResolution)
        {
            var plan = SystemPerformanceProfiler.ResolveTuningPlan(_settings);
            _settings.PreferredCameraWidth = plan.RecommendedCamWidth;
            _settings.PreferredCameraHeight = plan.RecommendedCamHeight;
        }
        _settings.StartInFullscreen = ChkStartFs.IsChecked == true;
        _settings.AutoReassertFullscreen = ChkAntiHijack.IsChecked == true;
        _settings.AutoSaveEnabled = ChkAutoSave.IsChecked == true;
        if (int.TryParse(GetSelectedTag(CmbAutoSaveInterval, "2"), out int mins))
            _settings.AutoSaveIntervalMinutes = Math.Clamp(mins, 1, 60);

        UpdateLayoutPreviewAndLabels();
        _settings.SaveDebounced();
        SettingsApplied?.Invoke();
    }

    private void SettingChanged(object sender, RoutedEventArgs e) => WriteBackAndNotify();
    private void LayoutSettingChanged(object sender, SelectionChangedEventArgs e) => WriteBackAndNotify();
    private void StartupComboChanged(object sender, SelectionChangedEventArgs e) => WriteBackAndNotify();
    private void CamStartupComboChanged(object sender, SelectionChangedEventArgs e) => WriteBackAndNotify();
    private void AutoSaveComboChanged(object sender, SelectionChangedEventArgs e) => WriteBackAndNotify();
    private void UpdateMirrorComboChanged(object sender, SelectionChangedEventArgs e) => WriteBackAndNotify();

    private void SaveCustomMirror_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        string url = TxtCustomMirror?.Text.Trim() ?? "";
        _settings.CustomUpdateMirrorUrl = url;
        if (!string.IsNullOrEmpty(url) && CmbUpdateMirror != null)
        {
            _suppress = true;
            SelectComboByTag(CmbUpdateMirror, "custom", 0);
            _settings.UpdateMirrorId = "custom";
            _suppress = false;
        }
        _settings.Save();
        SettingsApplied?.Invoke();
        ToastMessage?.Invoke(string.IsNullOrEmpty(url) ? "已清空自定义镜像地址" : "已保存自定义镜像源");
    }

    private void CheckUpdatesNow_Click(object sender, RoutedEventArgs e)
    {
        WriteBackAndNotify();
        if (TxtUpdateMirrorStatus != null)
            TxtUpdateMirrorStatus.Text = "正在通过国内加速镜像检查最新版本...";
        CheckUpdatesRequested?.Invoke();
    }

    public void SetUpdateStatusText(string text)
    {
        if (TxtUpdateMirrorStatus != null)
            TxtUpdateMirrorStatus.Text = text;
    }

    private async void ProbeMirrors_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null || BtnProbeMirrors == null || TxtUpdateMirrorStatus == null) return;
        WriteBackAndNotify();
        BtnProbeMirrors.IsEnabled = false;
        BtnProbeMirrors.Content = "测速中...";
        TxtUpdateMirrorStatus.Text = "正在并发探测各国内镜像站与 GitHub 直连延迟（最多 3 秒）...";
        try
        {
            var results = await UpdateService.ProbeMirrorsAsync(_settings);
            var lines = results.Select(r => r.Reachable
                ? $"✓ {r.DisplayName}: {r.LatencyMs}ms"
                : $"✕ {r.DisplayName}: {r.StatusText}");
            var fastest = results.FirstOrDefault(r => r.Reachable);
            string head = fastest != null
                ? $"测速完成！当前最快节点：{fastest.DisplayName} ({fastest.LatencyMs}ms)\n"
                : "测速完成：所有节点均超时，请检查联网或配置校园内网镜像。\n";
            TxtUpdateMirrorStatus.Text = head + string.Join("  |  ", lines);
        }
        catch (Exception ex)
        {
            TxtUpdateMirrorStatus.Text = "镜像测速异常：" + ex.Message;
        }
        finally
        {
            BtnProbeMirrors.IsEnabled = true;
            BtnProbeMirrors.Content = "镜像测速";
        }
    }

    private void UpdateBenchmarkSummaryLabel(AppSettings s)
    {
        if (TxtBenchmarkSummary == null) return;
        var b = s.LastBenchmarkResult;
        if (b == null || b.TotalScore <= 0)
        {
            TxtBenchmarkSummary.Text = "尚未检测，点击右上角「性能检测」自动评估设备";
            return;
        }
        TxtBenchmarkSummary.Text =
            $"上次检测：{b.TotalScore} 分（{b.RecommendedTierLabel} · {b.TestedAt:MM-dd HH:mm}）\n" +
            $"书写 {b.LiveInkScore} · 矢量 {b.VectorEngineScore} · GPU {b.GpuRenderScore} · 展台 {b.VideoPipelineScore} · 识纸 {b.PaperVisionScore} · 多核 {b.CpuComputeScore}";
    }

    private void RunBenchmark_Click(object sender, RoutedEventArgs e) => RunBenchmarkRequested?.Invoke();

    private void PerformancePresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || _settings == null) return;
        string mode = GetSelectedTag(CmbPerformanceMode, "Auto");
        if (mode != "Custom")
        {
            // Apply preset defaults into the granular controls cleanly so user sees exact values and can fine-tune!
            var presetPlan = SystemPerformanceProfiler.ResolveTuningPlan(mode);
            _suppress = true;
            _settings.PerformanceMode = mode;
            _settings.EnableInkGpuCache = presetPlan.EnableInkGpuCache;
            _settings.InkCacheMaxTextureDim = (int)presetPlan.CommittedCacheMaxDimPx;
            _settings.InkCacheMinStrokes = presetPlan.CommittedCacheMinStrokes;
            _settings.EnableLowLatencySyncInk = presetPlan.EnableLowLatencySyncInk;
            _settings.InkSampleSpacingMode = presetPlan.MinPointSpacingPx <= 0.66 ? "Fine" : (presetPlan.MinPointSpacingPx >= 0.95 ? "PowerSave" : "Standard");
            _settings.EnableCameraStationaryPowerSave = presetPlan.EnableCameraStationaryPowerSave;
            _settings.CameraPowerSaveAggression = presetPlan.CameraPowerSaveDeepSec <= 1.6 ? "Aggressive" : (presetPlan.CameraPowerSaveDeepSec >= 3.5 ? "Gentle" : "Standard");
            _settings.CameraScalingQuality = presetPlan.UseHighQualityVideoScaling ? "Fant" : (presetPlan.UseLowQualityVideoScaling ? "LowQuality" : "Linear");
            _settings.EnableCameraHardwareMft = presetPlan.EnableCameraHardwareMft;
            _settings.EnableTransitionAnimations = presetPlan.EnableSlideAnimations;
            _settings.PaperDetectorPrecision = presetPlan.PaperDetectorGridWidth <= 190 ? "Fast" : (presetPlan.PaperDetectorGridWidth >= 250 ? "High" : "Standard");
            LoadIntoUi(_settings);
            _suppress = false;
        }
        WriteBackAndNotify();
    }

    private void GranularPerfChanged(object sender, RoutedEventArgs e)
    {
        if (_suppress || _settings == null) return;
        _suppress = true;
        SelectComboByTag(CmbPerformanceMode, "Custom", 5);
        _suppress = false;
        WriteBackAndNotify();
    }

    private void GranularPerfComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress || _settings == null) return;
        _suppress = true;
        SelectComboByTag(CmbPerformanceMode, "Custom", 5);
        _suppress = false;
        WriteBackAndNotify();
    }

    private void OpenOhibLibrary_Click(object sender, RoutedEventArgs e) => OpenOhibLibraryRequested?.Invoke();

    private void LayoutSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress) return;
        UpdateLayoutPreviewAndLabels();
        WriteBackAndNotify();
    }

    private void StartupSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress) return;
        UpdateStartupSizePreviews();
        WriteBackAndNotify();
    }

    private void CamStartupSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress) return;
        if (TxtCamStartupRot != null && SldCamStartupRot != null)
            TxtCamStartupRot.Text = $"{SldCamStartupRot.Value:0}°";
        if (TxtCamBright != null && SldCamBright != null)
            TxtCamBright.Text = $"{SldCamBright.Value:0}%";
        if (TxtCamContrast != null && SldCamContrast != null)
            TxtCamContrast.Text = $"{SldCamContrast.Value:0}%";
        WriteBackAndNotify();
    }

    private void CamRotPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && double.TryParse(b.Tag?.ToString(), out double deg))
        {
            SldCamStartupRot.Value = deg;
        }
    }

    private void SliderSettingChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress) return;
        if (HudOpacityLabel != null && HudOpacitySlider != null)
            HudOpacityLabel.Text = $"信息栏透明度: {HudOpacitySlider.Value * 100:0}%";
        if (PalmThreshLabel != null && PalmThreshSlider != null)
            PalmThreshLabel.Text = $"手掌橡皮擦阈值: {PalmThreshSlider.Value:0} px";
        if (TxtDebugPerfHudScale != null && SldDebugPerfHudScale != null)
            TxtDebugPerfHudScale.Text = $"{SldDebugPerfHudScale.Value * 100:0}%";
        WriteBackAndNotify();
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        var def = new AppSettings();
        _settings.MainDockPosition = def.MainDockPosition;
        _settings.MainDockScale = def.MainDockScale;
        _settings.PageBarPosition = def.PageBarPosition;
        _settings.PageBarScale = def.PageBarScale;
        _settings.UtilityHudPosition = def.UtilityHudPosition;
        _settings.UtilityHudScale = def.UtilityHudScale;
        _settings.SwitchBtnPosition = def.SwitchBtnPosition;
        _settings.SwitchBtnScale = def.SwitchBtnScale;
        _settings.TopHudPosition = def.TopHudPosition;
        _settings.TopHudScale = def.TopHudScale;
        LoadIntoUi(_settings);
        _settings.Save();
        SettingsApplied?.Invoke();
        ToastMessage?.Invoke("已恢复默认工具栏布局与大小");
    }

    private void ApplyStartupNow_Click(object sender, RoutedEventArgs e)
    {
        WriteBackAndNotify();
        _settings?.Save();
        ApplyStartupDefaultsNowRequested?.Invoke();
    }

    private void ApplyCamNow_Click(object sender, RoutedEventArgs e)
    {
        WriteBackAndNotify();
        _settings?.Save();
        ApplyCameraDefaultsNowRequested?.Invoke();
    }

    private void ApplyCiPort_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        if (int.TryParse(CiPortBox.Text.Trim(), out int port) && port >= 1024 && port <= 65535)
        {
            _settings.ClassIslandBridgePort = port;
            _settings.Save();
            SettingsApplied?.Invoke();
            ReconnectClassIslandRequested?.Invoke();
            ToastMessage?.Invoke($"已切换 ClassIsland 桥接端口为 {port} 并尝试重连");
        }
        else
        {
            ToastMessage?.Invoke("请输入有效端口号 (1024 - 65535)");
        }
    }

    private readonly List<Button> _pluginNavButtons = new();

    private void SelectTab(int index)
    {
        PageLayout.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageStartup.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageCam.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageCi.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        PageSys.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        PagePlugins.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        if (PagePluginCustom != null) PagePluginCustom.Visibility = Visibility.Collapsed;

        Button[] btns = [NavLayoutBtn, NavStartupBtn, NavCamBtn, NavCiBtn, NavSysBtn, NavPluginsBtn];
        for (int i = 0; i < btns.Length; i++)
        {
            bool active = i == index;
            btns[i].Background = active ? new SolidColorBrush(Color.FromRgb(235, 243, 255)) : Brushes.Transparent;
            btns[i].Foreground = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            btns[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        foreach (var pb in _pluginNavButtons)
        {
            pb.Background = Brushes.Transparent;
            pb.Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            pb.FontWeight = FontWeights.Normal;
        }
        if (index == 5) RefreshPluginsUi();
    }

    private void OpenPluginCustomSettingsPage(LoadedPluginDescriptor plugin, PluginSettingsPageRegistration page, Button? navBtn)
    {
        SelectTab(-1);
        if (navBtn != null)
        {
            navBtn.Background = new SolidColorBrush(Color.FromRgb(235, 243, 255));
            navBtn.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            navBtn.FontWeight = FontWeights.SemiBold;
        }
        PluginCustomPageTitle.Text = page.Title;
        PluginCustomPageSub.Text = string.IsNullOrWhiteSpace(page.Description)
            ? $"来自插件：{plugin.Name} v{plugin.Version}"
            : $"{page.Description}（{plugin.Name} v{plugin.Version}）";
        try
        {
            PluginCustomPageHost.Content = page.CreatePage();
        }
        catch (Exception ex)
        {
            PluginCustomPageHost.Content = new TextBlock
            {
                Text = "渲染插件设置页失败: " + ex.Message,
                Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38)),
                TextWrapping = TextWrapping.Wrap
            };
        }
        PagePluginCustom.Visibility = Visibility.Visible;
    }

    private void RebuildPluginSettingsNav()
    {
        if (PluginSettingsNavPanel == null || PluginSettingsNavSection == null) return;
        PluginSettingsNavPanel.Children.Clear();
        _pluginNavButtons.Clear();

        if (_pluginManager == null)
        {
            PluginSettingsNavSection.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var (plugin, page) in _pluginManager.GetAllActiveSettingsPages())
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new LucideIcon
            {
                Kind = string.IsNullOrWhiteSpace(page.IconKind) ? "Puzzle" : page.IconKind,
                Width = 14,
                Height = 14,
                Margin = new Thickness(0, 0, 8, 0)
            });
            sp.Children.Add(new TextBlock
            {
                Text = page.Title,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var btn = new Button
            {
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Height = 34,
                Margin = new Thickness(0, 1.5, 0, 1.5),
                Padding = new Thickness(10, 0, 8, 0),
                Content = sp,
                ToolTip = $"{plugin.Name}: {page.Title}"
            };
            var pCapture = plugin;
            var pgCapture = page;
            btn.Click += (_, _) => OpenPluginCustomSettingsPage(pCapture, pgCapture, btn);
            _pluginNavButtons.Add(btn);
            PluginSettingsNavPanel.Children.Add(btn);
        }

        PluginSettingsNavSection.Visibility = _pluginNavButtons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPluginsUi()
    {
        RebuildPluginSettingsNav();
        if (PluginsListPanel == null || PluginsEmptyState == null) return;
        PluginsListPanel.Children.Clear();

        var list = _pluginManager?.Plugins;
        if (list == null || list.Count == 0)
        {
            PluginsEmptyState.Visibility = Visibility.Visible;
            return;
        }
        PluginsEmptyState.Visibility = Visibility.Collapsed;

        foreach (var p in list)
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel();
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock
            {
                Text = p.Name,
                Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            titleRow.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(7, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = $"v{p.Version}",
                    Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold
                }
            });
            if (!string.IsNullOrWhiteSpace(p.Author))
            {
                titleRow.Children.Add(new TextBlock
                {
                    Text = $"by {p.Author}",
                    Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                    FontSize = 10.5,
                    Margin = new Thickness(7, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            left.Children.Add(titleRow);

            if (!string.IsNullOrWhiteSpace(p.Description))
            {
                left.Children.Add(new TextBlock
                {
                    Text = p.Description,
                    Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 12, 0)
                });
            }

            if (!string.IsNullOrWhiteSpace(p.ErrorMessage))
            {
                left.Children.Add(new TextBlock
                {
                    Text = "异常: " + p.ErrorMessage,
                    Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38)),
                    FontSize = 10.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 12, 0)
                });
            }
            else
            {
                left.Children.Add(new TextBlock
                {
                    Text = $"ID: {p.Id} · 状态: {(p.IsLoaded ? "运行中" : "已停用")}",
                    Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                    FontSize = 10,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }

            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (p.IsLoaded && p.HasSettingsPages)
            {
                var pCapture = p;
                var firstPage = p.RegisteredSettingsPages[0];
                var cfgBtn = new Button
                {
                    Content = "设置",
                    Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                    Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                    Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                    Height = 26,
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                cfgBtn.Click += (_, _) => OpenPluginCustomSettingsPage(pCapture, firstPage, null);
                rightActions.Children.Add(cfgBtn);
            }

            var toggle = new CheckBox
            {
                IsChecked = p.IsEnabled,
                VerticalAlignment = VerticalAlignment.Center,
                Content = p.IsEnabled ? "已启用" : "已停用",
                FontSize = 11
            };
            string pid = p.Id;
            toggle.Checked += (_, _) => { _pluginManager?.SetPluginEnabled(pid, true); RefreshPluginsUi(); };
            toggle.Unchecked += (_, _) => { _pluginManager?.SetPluginEnabled(pid, false); RefreshPluginsUi(); };
            rightActions.Children.Add(toggle);

            Grid.SetColumn(rightActions, 1);
            grid.Children.Add(rightActions);

            card.Child = grid;
            PluginsListPanel.Children.Add(card);
        }
    }

    private void InstallPluginPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_pluginManager == null) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 OhiBoard 插件包 (.ohip / .zip / .dll)",
            Filter = "OhiBoard 插件包 (*.ohip;*.zip;*.dll)|*.ohip;*.zip;*.dll|所有文件|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            var (_, msg) = _pluginManager.InstallPluginPackage(dlg.FileName);
            RefreshPluginsUi();
            ToastMessage?.Invoke(msg);
        }
    }

    private void ReloadPlugins_Click(object sender, RoutedEventArgs e)
    {
        _pluginManager?.ReloadAll();
        RefreshPluginsUi();
        int count = _pluginManager?.Plugins.Count ?? 0;
        ToastMessage?.Invoke($"已完成插件扫描（发现 {count} 个插件）");
    }

    private void OpenUserPluginsDir_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.UserPluginsDir);
    private void OpenBuiltinPluginsDir_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.BuiltinPluginsDir);

    private void NavTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int idx))
        {
            SelectTab(idx);
        }
    }

    private void ReconnectCi_Click(object sender, RoutedEventArgs e)
    {
        ReconnectClassIslandRequested?.Invoke();
        ToastMessage?.Invoke("正在尝试重新连接 ClassIsland...");
    }

    private void PickExportDir_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择默认导出目录",
            InitialDirectory = _settings.ResolveExportDirectory()
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.ExportDirectory = dlg.FolderName;
            ExportDirBox.Text = dlg.FolderName;
            _settings.Save();
            ToastMessage?.Invoke("已更新默认导出目录");
        }
    }

    private void OpenExportDir_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        OpenFolder(_settings.ResolveExportDirectory());
    }

    private void PickPhotoDir_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择展台拍照默认保存目录",
            InitialDirectory = _settings.ResolvePhotoDirectory()
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.PhotoSaveDirectory = dlg.FolderName;
            if (PhotoDirBox != null) PhotoDirBox.Text = dlg.FolderName;
            _settings.Save();
            ToastMessage?.Invoke("已更新展台拍照保存目录");
        }
    }

    private void OpenPhotoDir_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        OpenFolder(_settings.ResolvePhotoDirectory());
    }

    private void OpenConfigDir_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.ConfigDir);
    private void OpenLogsDir_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.LogsDir);
    private void OpenDataRoot_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.UserDataRoot);

    private void OpenTodayLog_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string logPath = OhiBoardDebugLogger.CurrentLogFilePath;
            if (!File.Exists(logPath))
            {
                File.WriteAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] [SYSTEM] Log file initialized. Enable Debug Logging in Settings to capture live ink/camera/system diagnostics.\r\n");
            }
            Process.Start(new ProcessStartInfo { FileName = logPath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("打开日志文件失败: " + ex.Message);
        }
    }

    private void ExportPerfReport_Click(object sender, RoutedEventArgs e)
    {
        ExportPerfReportRequested?.Invoke();
    }

    private void ClearLogs_Click(object sender, RoutedEventArgs e)
    {
        int n = OhiBoardDebugLogger.ClearAllLogs();
        ToastMessage?.Invoke(n > 0 ? $"已清理 {n} 个日志文件" : "日志目录当前已为空");
    }

    private void EditRoster_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string roster = Path.Combine(AppSettings.ConfigDir, "roster.txt");
            if (!File.Exists(roster))
            {
                File.WriteAllText(roster, "# 每行填写一个学生姓名，保存后随机点名自动生效\r\n");
            }
            Process.Start(new ProcessStartInfo { FileName = "notepad.exe", Arguments = $"\"{roster}\"", UseShellExecute = true });
        }
        catch { }
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        var def = new AppSettings();
        _settings.DefaultBoardColor = def.DefaultBoardColor;
        _settings.DefaultPattern = def.DefaultPattern;
        _settings.DefaultPenColor = def.DefaultPenColor;
        _settings.DefaultHighlighterColor = def.DefaultHighlighterColor;
        _settings.DefaultBrushStyle = def.DefaultBrushStyle;
        _settings.DefaultPenThickness = def.DefaultPenThickness;
        _settings.DefaultHighlighterThickness = def.DefaultHighlighterThickness;
        _settings.DefaultEraserRadius = def.DefaultEraserRadius;
        _settings.RecentPenColors = new List<string>(def.RecentPenColors);

        _settings.StartupPenColor = def.StartupPenColor;
        _settings.StartupHighlighterColor = def.StartupHighlighterColor;
        _settings.StartupBrushStyle = def.StartupBrushStyle;
        _settings.StartupPenThickness = def.StartupPenThickness;
        _settings.StartupHighlighterThickness = def.StartupHighlighterThickness;
        _settings.StartupEraserRadius = def.StartupEraserRadius;
        _settings.StartupRecentColors = new List<string>(def.StartupRecentColors);

        _settings.PalmEraserThresholdPx = def.PalmEraserThresholdPx;
        _settings.EnableTwoFingerPanZoom = def.EnableTwoFingerPanZoom;
        _settings.EnablePinchPanPriority = def.EnablePinchPanPriority;
        _settings.MicroStabilizerLevel = def.MicroStabilizerLevel;

        _settings.AutoSelectCameraResolution = def.AutoSelectCameraResolution;
        _settings.PreferredCameraWidth = def.PreferredCameraWidth;
        _settings.PreferredCameraHeight = def.PreferredCameraHeight;
        _settings.AutoFitPaperOnCameraOpen = def.AutoFitPaperOnCameraOpen;
        _settings.DefaultCameraRotation = def.DefaultCameraRotation;
        _settings.CameraMirrorH = def.CameraMirrorH;
        _settings.CameraStartupAutoExposure = def.CameraStartupAutoExposure;
        _settings.CameraStartupAutoFocus = def.CameraStartupAutoFocus;
        _settings.CameraStartupApplyImageTuning = def.CameraStartupApplyImageTuning;
        _settings.CameraStartupBrightness = def.CameraStartupBrightness;
        _settings.CameraStartupContrast = def.CameraStartupContrast;
        _settings.EnableEdgeSwipeRight = def.EnableEdgeSwipeRight;
        _settings.EnableEdgeSwipeBottom = def.EnableEdgeSwipeBottom;
        _settings.EnableHardwareArmLift = def.EnableHardwareArmLift;
        _settings.CloseCameraOnFold = def.CloseCameraOnFold;
        _settings.KeepCameraWarm = def.KeepCameraWarm;
        _settings.CameraDockedMode = def.CameraDockedMode;

        _settings.MainDockPosition = def.MainDockPosition;
        _settings.MainDockScale = def.MainDockScale;
        _settings.PageBarPosition = def.PageBarPosition;
        _settings.PageBarScale = def.PageBarScale;
        _settings.UtilityHudPosition = def.UtilityHudPosition;
        _settings.UtilityHudScale = def.UtilityHudScale;
        _settings.SwitchBtnPosition = def.SwitchBtnPosition;
        _settings.SwitchBtnScale = def.SwitchBtnScale;
        _settings.TopHudPosition = def.TopHudPosition;
        _settings.TopHudScale = def.TopHudScale;

        _settings.EnableClassIslandSync = def.EnableClassIslandSync;
        _settings.ClassIslandBridgePort = def.ClassIslandBridgePort;
        _settings.ShowTopClock = def.ShowTopClock;
        _settings.ShowClockSeconds = def.ShowClockSeconds;
        _settings.ShowClockDate = def.ShowClockDate;
        _settings.ShowTopCourse = def.ShowTopCourse;
        _settings.ShowCourseCountdown = def.ShowCourseCountdown;
        _settings.ShowNextCourse = def.ShowNextCourse;
        _settings.ShowCourseTeacher = def.ShowCourseTeacher;
        _settings.TopHudOpacity = def.TopHudOpacity;

        _settings.PerformanceMode = def.PerformanceMode;
        _settings.EnableInkGpuCache = def.EnableInkGpuCache;
        _settings.InkCacheMaxTextureDim = def.InkCacheMaxTextureDim;
        _settings.InkCacheMinStrokes = def.InkCacheMinStrokes;
        _settings.EnableLowLatencySyncInk = def.EnableLowLatencySyncInk;
        _settings.InkSampleSpacingMode = def.InkSampleSpacingMode;
        _settings.EnableCameraStationaryPowerSave = def.EnableCameraStationaryPowerSave;
        _settings.CameraPowerSaveAggression = def.CameraPowerSaveAggression;
        _settings.CameraScalingQuality = def.CameraScalingQuality;
        _settings.EnableCameraHardwareMft = def.EnableCameraHardwareMft;
        _settings.EnableTransitionAnimations = def.EnableTransitionAnimations;
        _settings.PaperDetectorPrecision = def.PaperDetectorPrecision;
        _settings.EnableDebugLogging = def.EnableDebugLogging;
        _settings.DebugLogInkEvents = def.DebugLogInkEvents;
        _settings.DebugLogCameraEvents = def.DebugLogCameraEvents;
        _settings.DebugShowPerfHud = def.DebugShowPerfHud;
        _settings.DebugPerfHudScale = def.DebugPerfHudScale;
        _settings.AutoCheckUpdates = def.AutoCheckUpdates;
        _settings.UpdateMirrorId = def.UpdateMirrorId;
        _settings.CustomUpdateMirrorUrl = def.CustomUpdateMirrorUrl;
        _settings.SkippedUpdateVersion = "";
        _settings.StartInFullscreen = def.StartInFullscreen;
        _settings.AutoReassertFullscreen = def.AutoReassertFullscreen;
        _settings.ExportDirectory = "";
        _settings.PhotoSaveDirectory = "";
        _settings.AutoSaveEnabled = def.AutoSaveEnabled;
        _settings.AutoSaveIntervalMinutes = def.AutoSaveIntervalMinutes;

        LoadIntoUi(_settings);
        _settings.Save();
        SettingsApplied?.Invoke();
        ToastMessage?.Invoke("已恢复全部默认设置");
    }

    private static void SelectComboByTag(ComboBox cb, string? tag, int fallbackIndex)
    {
        for (int i = 0; i < cb.Items.Count; i++)
        {
            if (cb.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedIndex = i;
                return;
            }
        }
        if (cb.Items.Count > 0)
            cb.SelectedIndex = Math.Clamp(fallbackIndex, 0, cb.Items.Count - 1);
    }

    private static string GetSelectedTag(ComboBox? cb, string fallback)
    {
        if (cb?.SelectedItem is ComboBoxItem item && item.Tag is string s && !string.IsNullOrWhiteSpace(s))
            return s;
        return fallback;
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{path}\"", UseShellExecute = true });
        }
        catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Backdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == Backdrop) Close();
    }
}
