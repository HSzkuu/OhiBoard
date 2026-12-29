using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using OhiDesktop.Controls;
using OhiDesktop.Models;
using OhiDesktop.Services;

namespace OhiDesktop;

public partial class SettingsWindow : Window
{
    private readonly DesktopSettings _settings;
    private bool _suppress;

    public event Action? SettingsChanged;
    public event Action? ExitRequested;

    public SettingsWindow(DesktopSettings settings, int initialTab = 0)
    {
        _settings = settings;
        _suppress = true;
        InitializeComponent();
        LoadUi();
        SelectTab(initialTab);
        _suppress = false;
    }

    private void LoadUi()
    {
        UpdateLayoutModeButtons();
        SelectComboByTag(CmbPosition, _settings.DockPosition, 0);
        SldScale.Value = Math.Clamp(_settings.DockScale, 0.80, 1.30);
        TxtScale.Text = $"{SldScale.Value * 100:0}%";
        ChkLockPos.IsChecked = _settings.LockPosition;
        ChkDarkTheme.IsChecked = _settings.DarkTheme;
        ChkTopmost.IsChecked = _settings.Topmost;
        ChkShowLabels.IsChecked = _settings.ShowAppLabels;
        ChkShowClock.IsChecked = _settings.ShowClock;
        ChkAutoUsbPopup.IsChecked = _settings.AutoPopupOnUsbInsert;
        ChkAutoStart.IsChecked = _settings.AutoStartWithWindows;
        OhiBoardPathBox.Text = OhiBoardController.ResolveOhiBoardPath(_settings.OhiBoardPath) ?? "未检测到，请点击浏览指定 OhiBoard.exe";
        RebuildPinnedList();
    }

    private void RebuildPinnedList()
    {
        PinnedAppsList.Children.Clear();
        for (int i = 0; i < _settings.Apps.Count; i++)
        {
            int idx = i;
            var app = _settings.Apps[i];
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 7)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconSrc = ShellIconHelper.ExtractIcon(app.TargetPath);
            UIElement icon = iconSrc != null
                ? new Image { Source = iconSrc, Width = 26, Height = 26, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center }
                : new LucideIcon { Kind = "AppWindow", Width = 20, Height = 20, Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)), Margin = new Thickness(3, 0, 10, 0) };
            Grid.SetColumn(icon, 0);
            grid.Children.Add(icon);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var nameBox = new TextBox
            {
                Text = app.Name,
                Height = 25,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(6, 1, 6, 1)
            };
            nameBox.LostFocus += (_, _) =>
            {
                string trimmed = nameBox.Text.Trim();
                if (!string.IsNullOrEmpty(trimmed) && trimmed != app.Name)
                {
                    app.Name = trimmed;
                    SaveAndNotify();
                }
            };
            info.Children.Add(nameBox);
            info.Children.Add(new TextBlock
            {
                Text = app.TargetPath,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 9.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(2, 3, 0, 0)
            });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var upBtn = new Button
            {
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                MinWidth = 26,
                Height = 26,
                Padding = new Thickness(4),
                IsEnabled = idx > 0,
                ToolTip = "前移",
                Content = new LucideIcon { Kind = "ArrowUp", Width = 12, Height = 12 }
            };
            upBtn.Click += (_, _) =>
            {
                (_settings.Apps[idx - 1], _settings.Apps[idx]) = (_settings.Apps[idx], _settings.Apps[idx - 1]);
                SaveAndNotify();
                RebuildPinnedList();
            };

            var downBtn = new Button
            {
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                MinWidth = 26,
                Height = 26,
                Padding = new Thickness(4),
                IsEnabled = idx < _settings.Apps.Count - 1,
                ToolTip = "后移",
                Content = new LucideIcon { Kind = "ArrowDown", Width = 12, Height = 12 }
            };
            downBtn.Click += (_, _) =>
            {
                (_settings.Apps[idx + 1], _settings.Apps[idx]) = (_settings.Apps[idx], _settings.Apps[idx + 1]);
                SaveAndNotify();
                RebuildPinnedList();
            };

            var delBtn = new Button
            {
                Style = (Style)Application.Current.FindResource("DangerPillButtonStyle"),
                MinWidth = 26,
                Height = 26,
                Padding = new Thickness(4),
                Margin = new Thickness(2, 0, 0, 0),
                ToolTip = "移除",
                Content = new LucideIcon { Kind = "Trash2", Width = 12, Height = 12 }
            };
            delBtn.Click += (_, _) =>
            {
                _settings.Apps.RemoveAt(idx);
                SaveAndNotify();
                RebuildPinnedList();
            };

            btns.Children.Add(upBtn);
            btns.Children.Add(downBtn);
            btns.Children.Add(delBtn);
            Grid.SetColumn(btns, 2);
            grid.Children.Add(btns);

            card.Child = grid;
            PinnedAppsList.Children.Add(card);
        }
    }

    private void AddExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择要添加到桌面栏的程序或快捷方式",
            Filter = "应用程序与快捷方式|*.exe;*.lnk;*.bat;*.cmd;*.url|所有文件|*.*",
            DereferenceLinks = false
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            string name = Path.GetFileNameWithoutExtension(dlg.FileName);
            _settings.Apps.Add(new PinnedAppItem { Name = name, TargetPath = dlg.FileName });
            SaveAndNotify();
            RebuildPinnedList();
        }
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择要快捷打开的常用文件夹（如课件目录）" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            string name = new DirectoryInfo(dlg.FolderName).Name;
            _settings.Apps.Add(new PinnedAppItem { Name = name, TargetPath = dlg.FolderName });
            SaveAndNotify();
            RebuildPinnedList();
        }
    }

    private void ScanInstalled_Click(object sender, RoutedEventArgs e)
    {
        ScanChipsPanel.Children.Clear();
        var discovered = ShellIconHelper.DiscoverInstalledApps();
        foreach (var item in discovered)
        {
            bool exists = _settings.Apps.Any(a => a.TargetPath.Equals(item.TargetPath, StringComparison.OrdinalIgnoreCase));
            var chip = new Button
            {
                Content = exists ? $"✓ {item.Name}" : $"+ {item.Name}",
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                Background = exists ? new SolidColorBrush(Color.FromRgb(236, 253, 245)) : Brushes.White,
                Foreground = exists ? new SolidColorBrush(Color.FromRgb(5, 150, 105)) : new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                Height = 27,
                FontSize = 11,
                Margin = new Thickness(0, 2, 5, 3),
                IsEnabled = !exists
            };
            chip.Click += (_, _) =>
            {
                _settings.Apps.Add(new PinnedAppItem { Name = item.Name, TargetPath = item.TargetPath });
                SaveAndNotify();
                RebuildPinnedList();
                chip.Content = $"✓ {item.Name}";
                chip.IsEnabled = false;
            };
            ScanChipsPanel.Children.Add(chip);
        }
        ScanResultsCard.Visibility = Visibility.Visible;
    }

    private void HideScan_Click(object sender, RoutedEventArgs e) => ScanResultsCard.Visibility = Visibility.Collapsed;

    private void PickOhiBoard_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择 OhiBoard.exe 主程序",
            Filter = "OhiBoard 主程序|OhiBoard.exe|可执行文件|*.exe"
        };
        if (dlg.ShowDialog() == true && File.Exists(dlg.FileName))
        {
            _settings.OhiBoardPath = dlg.FileName;
            OhiBoardPathBox.Text = dlg.FileName;
            SaveAndNotify();
        }
    }

    private void AutoDetectOhiBoard_Click(object sender, RoutedEventArgs e)
    {
        _settings.OhiBoardPath = "";
        string? found = OhiBoardController.ResolveOhiBoardPath(null);
        OhiBoardPathBox.Text = found ?? "未自动找到，请手动浏览选择";
        SaveAndNotify();
    }

    private void SaveAndNotify()
    {
        if (_suppress) return;
        if (CmbPosition.SelectedItem is ComboBoxItem ci && ci.Tag is string pos)
            _settings.DockPosition = pos;
        _settings.LockPosition = ChkLockPos.IsChecked == true;
        _settings.DockScale = SldScale.Value;
        _settings.DarkTheme = ChkDarkTheme.IsChecked == true;
        _settings.Topmost = ChkTopmost.IsChecked == true;
        _settings.ShowAppLabels = ChkShowLabels.IsChecked == true;
        _settings.ShowClock = ChkShowClock.IsChecked == true;
        _settings.AutoPopupOnUsbInsert = ChkAutoUsbPopup.IsChecked == true;
        bool wantAutoStart = ChkAutoStart.IsChecked == true;
        if (wantAutoStart != _settings.AutoStartWithWindows)
        {
            _settings.AutoStartWithWindows = wantAutoStart;
            ShellIconHelper.SetAutoStart(wantAutoStart);
        }
        _settings.Save();
        SettingsChanged?.Invoke();
    }

    private void UpdateLayoutModeButtons()
    {
        Button[] btns = [BtnModeHoriz, BtnModeVert, BtnModeSquare];
        string[] modes = ["Horizontal", "Vertical", "SquareCard"];
        for (int i = 0; i < btns.Length; i++)
        {
            bool active = string.Equals(_settings.LayoutMode, modes[i], StringComparison.OrdinalIgnoreCase);
            btns[i].Background = active ? new SolidColorBrush(Color.FromRgb(235, 243, 255)) : Brushes.White;
            btns[i].Foreground = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            btns[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void LayoutMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string mode) return;
        _settings.LayoutMode = mode;
        // Automatically suggest the most natural anchor when switching widget shape
        _suppress = true;
        if (mode == "Vertical" && _settings.DockPosition is not ("LeftCenter" or "RightCenter" or "FreeDrag"))
        {
            _settings.DockPosition = "RightCenter";
            SelectComboByTag(CmbPosition, "RightCenter", 3);
        }
        else if (mode == "SquareCard" && _settings.DockPosition is not ("BottomRight" or "BottomLeft" or "TopRight" or "TopLeft" or "FreeDrag"))
        {
            _settings.DockPosition = "BottomRight";
            SelectComboByTag(CmbPosition, "BottomRight", 4);
        }
        else if (mode == "Horizontal" && _settings.DockPosition is not ("BottomCenter" or "TopCenter" or "FreeDrag"))
        {
            _settings.DockPosition = "BottomCenter";
            SelectComboByTag(CmbPosition, "BottomCenter", 0);
        }
        UpdateLayoutModeButtons();
        _suppress = false;
        SaveAndNotify();
    }

    private void ControlChanged(object sender, SelectionChangedEventArgs e) => SaveAndNotify();
    private void CheckChanged(object sender, RoutedEventArgs e) => SaveAndNotify();

    private void ScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress) return;
        TxtScale.Text = $"{SldScale.Value * 100:0}%";
        SaveAndNotify();
    }

    private void SelectTab(int idx)
    {
        PageApps.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageGeneral.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
        Button[] btns = [NavAppsBtn, NavGeneralBtn];
        for (int i = 0; i < btns.Length; i++)
        {
            bool active = i == idx;
            btns[i].Background = active ? new SolidColorBrush(Color.FromRgb(235, 243, 255)) : Brushes.Transparent;
            btns[i].Foreground = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(51, 65, 85));
            btns[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void NavTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && int.TryParse(b.Tag?.ToString(), out int idx)) SelectTab(idx);
    }

    private void ExitApp_Click(object sender, RoutedEventArgs e)
    {
        Close();
        ExitRequested?.Invoke();
    }

    private static void SelectComboByTag(ComboBox cb, string? tag, int fallback)
    {
        for (int i = 0; i < cb.Items.Count; i++)
        {
            if (cb.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedIndex = i;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = Math.Clamp(fallback, 0, cb.Items.Count - 1);
    }
}
