using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public partial class SettingsOverlay : UserControl
{
    private AppSettings? _settings;
    private bool _suppress;

    public event Action? SettingsApplied;
    public event Action? ReconnectClassIslandRequested;
    public event Action<string>? ToastMessage;

    public SettingsOverlay()
    {
        InitializeComponent();
        SelectTab(0);
    }

    public void Open(AppSettings settings, ClassIslandSnapshot latestCi)
    {
        _settings = settings;
        LoadIntoUi(settings);
        UpdateClassIslandStatus(latestCi);
        Visibility = Visibility.Visible;
    }

    public void Close()
    {
        Visibility = Visibility.Collapsed;
    }

    public void UpdateClassIslandStatus(ClassIslandSnapshot snap)
    {
        if (CiStatusLabel == null || CiStatusDot == null) return;
        CiStatusLabel.Text = snap.ConnectionText;
        CiStatusDot.Fill = snap.IsConnected
            ? new SolidColorBrush(Color.FromRgb(34, 197, 94))
            : new SolidColorBrush(Color.FromRgb(148, 163, 184));
    }

    private void LoadIntoUi(AppSettings s)
    {
        _suppress = true;
        ChkCiSync.IsChecked = s.EnableClassIslandSync;
        ChkTopClock.IsChecked = s.ShowTopClock;
        ChkClockSec.IsChecked = s.ShowClockSeconds;
        ChkClockDate.IsChecked = s.ShowClockDate;
        ChkTopCourse.IsChecked = s.ShowTopCourse;
        ChkCourseCountdown.IsChecked = s.ShowCourseCountdown;
        ChkNextCourse.IsChecked = s.ShowNextCourse;
        ChkCourseTeacher.IsChecked = s.ShowCourseTeacher;
        HudOpacitySlider.Value = Math.Clamp(s.TopHudOpacity, 0.35, 1.0);
        HudOpacityLabel.Text = $"顶栏透明度: {HudOpacitySlider.Value * 100:0}%";

        ChkTwoFingerPan.IsChecked = s.EnableTwoFingerPanZoom;
        PalmThreshSlider.Value = Math.Clamp(s.PalmEraserThresholdPx, 18, 68);
        PalmThreshLabel.Text = $"手掌橡皮擦触发面积阈值: {PalmThreshSlider.Value:0} px";
        ExportDirBox.Text = s.ResolveExportDirectory();

        ChkEdgeRight.IsChecked = s.EnableEdgeSwipeRight;
        ChkEdgeBottom.IsChecked = s.EnableEdgeSwipeBottom;
        ChkHwArmLift.IsChecked = s.EnableHardwareArmLift;
        ChkHwCloseFold.IsChecked = s.CloseCameraOnFold;
        ChkCamWarm.IsChecked = s.KeepCameraWarm;
        ChkCamDocked.IsChecked = s.CameraDockedMode;

        ChkStartFs.IsChecked = s.StartInFullscreen;
        ChkAntiHijack.IsChecked = s.AutoReassertFullscreen;
        _suppress = false;
    }

    private void WriteBackAndNotify()
    {
        if (_suppress || _settings == null) return;

        _settings.EnableClassIslandSync = ChkCiSync.IsChecked == true;
        _settings.ShowTopClock = ChkTopClock.IsChecked == true;
        _settings.ShowClockSeconds = ChkClockSec.IsChecked == true;
        _settings.ShowClockDate = ChkClockDate.IsChecked == true;
        _settings.ShowTopCourse = ChkTopCourse.IsChecked == true;
        _settings.ShowCourseCountdown = ChkCourseCountdown.IsChecked == true;
        _settings.ShowNextCourse = ChkNextCourse.IsChecked == true;
        _settings.ShowCourseTeacher = ChkCourseTeacher.IsChecked == true;
        _settings.TopHudOpacity = HudOpacitySlider.Value;

        _settings.EnableTwoFingerPanZoom = ChkTwoFingerPan.IsChecked == true;
        _settings.PalmEraserThresholdPx = PalmThreshSlider.Value;

        _settings.EnableEdgeSwipeRight = ChkEdgeRight.IsChecked == true;
        _settings.EnableEdgeSwipeBottom = ChkEdgeBottom.IsChecked == true;
        _settings.EnableHardwareArmLift = ChkHwArmLift.IsChecked == true;
        _settings.CloseCameraOnFold = ChkHwCloseFold.IsChecked == true;
        _settings.KeepCameraWarm = ChkCamWarm.IsChecked == true;
        _settings.CameraDockedMode = ChkCamDocked.IsChecked == true;

        _settings.StartInFullscreen = ChkStartFs.IsChecked == true;
        _settings.AutoReassertFullscreen = ChkAntiHijack.IsChecked == true;

        _settings.Save();
        SettingsApplied?.Invoke();
    }

    private void SettingChanged(object sender, RoutedEventArgs e) => WriteBackAndNotify();

    private void SliderSettingChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HudOpacityLabel != null && HudOpacitySlider != null)
            HudOpacityLabel.Text = $"顶栏透明度: {HudOpacitySlider.Value * 100:0}%";
        if (PalmThreshLabel != null && PalmThreshSlider != null)
            PalmThreshLabel.Text = $"手掌橡皮擦触发面积阈值: {PalmThreshSlider.Value:0} px";
        WriteBackAndNotify();
    }

    private void SelectTab(int index)
    {
        PageCi.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageBoard.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageCam.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageSys.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;

        Button[] btns = [NavCiBtn, NavBoardBtn, NavCamBtn, NavSysBtn];
        for (int i = 0; i < btns.Length; i++)
        {
            bool active = i == index;
            btns[i].Background = active ? new SolidColorBrush(Color.FromRgb(235, 243, 255)) : Brushes.Transparent;
            btns[i].Foreground = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            btns[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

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
        ToastMessage?.Invoke("正在尝试重新连接 ClassIsland IPC...");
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

    private void OpenConfigDir_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.ConfigDir);
    private void OpenLogsDir_Click(object sender, RoutedEventArgs e) => OpenFolder(AppSettings.LogsDir);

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
        _settings.DefaultPenColor = def.DefaultPenColor;
        _settings.DefaultBrushStyle = def.DefaultBrushStyle;
        _settings.DefaultPenThickness = def.DefaultPenThickness;
        _settings.DefaultHighlighterThickness = def.DefaultHighlighterThickness;
        _settings.DefaultEraserRadius = def.DefaultEraserRadius;
        _settings.RecentPenColors = new List<string>(def.RecentPenColors);
        _settings.EnableClassIslandSync = def.EnableClassIslandSync;
        _settings.ShowTopClock = def.ShowTopClock;
        _settings.ShowClockSeconds = def.ShowClockSeconds;
        _settings.ShowClockDate = def.ShowClockDate;
        _settings.ShowTopCourse = def.ShowTopCourse;
        _settings.ShowCourseCountdown = def.ShowCourseCountdown;
        _settings.ShowNextCourse = def.ShowNextCourse;
        _settings.ShowCourseTeacher = def.ShowCourseTeacher;
        _settings.TopHudOpacity = def.TopHudOpacity;
        _settings.EnableTwoFingerPanZoom = def.EnableTwoFingerPanZoom;
        _settings.PalmEraserThresholdPx = def.PalmEraserThresholdPx;
        _settings.EnableEdgeSwipeRight = def.EnableEdgeSwipeRight;
        _settings.EnableEdgeSwipeBottom = def.EnableEdgeSwipeBottom;
        _settings.EnableHardwareArmLift = def.EnableHardwareArmLift;
        _settings.CloseCameraOnFold = def.CloseCameraOnFold;
        _settings.KeepCameraWarm = def.KeepCameraWarm;
        _settings.CameraDockedMode = def.CameraDockedMode;
        _settings.StartInFullscreen = def.StartInFullscreen;
        _settings.AutoReassertFullscreen = def.AutoReassertFullscreen;
        _settings.ExportDirectory = "";
        LoadIntoUi(_settings);
        _settings.Save();
        SettingsApplied?.Invoke();
        ToastMessage?.Invoke("已恢复全部默认设置");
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
