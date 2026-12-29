using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OhiDesktop.Controls;
using OhiDesktop.Models;
using OhiDesktop.Services;

namespace OhiDesktop;

public partial class MainWindow : Window
{
    private readonly DesktopSettings _settings;
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(1.5) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(2.8) };

    private HashSet<string> _knownUsbRoots = new(StringComparer.OrdinalIgnoreCase);
    private List<UsbDriveInfoItem> _currentUsbDrives = new();
    private bool _isCollapsed;

    private const int WM_DEVICECHANGE = 0x0219;
    private const int DBT_DEVNODES_CHANGED = 0x0007;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_HWNDPARENT = -8;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_BOTTOM = new(1);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hwnd, int index, IntPtr newVal);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private int _usbPollTicks;

    public MainWindow()
    {
        InitializeComponent();
        _settings = DesktopSettings.Load();

        _clockTimer.Tick += (_, _) => UpdateClock();
        _clockTimer.Start();

        _statusTimer.Tick += (_, _) =>
        {
            UpdateWhiteboardStatus();
            // Lightweight USB fallback scan every 3s in case a fixed-bus USB SSD or Windows shell skips WM_DEVICECHANGE
            _usbPollTicks++;
            if (_usbPollTicks % 2 == 0)
            {
                RefreshUsbDrives(autoShowOnNew: true);
            }
        };
        _statusTimer.Start();

        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastPopup.IsOpen = false;
        };

        Loaded += (_, _) =>
        {
            ApplyAllSettings();
            RefreshUsbDrives(autoShowOnNew: false);
            UpdateClock();
            UpdateWhiteboardStatus();
        };

        SizeChanged += (_, _) => RepositionDock();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource src)
        {
            // Keep OhiDesktop out of Alt-Tab switcher as a clean desktop widget
            int ex = GetWindowLong(src.Handle, GWL_EXSTYLE);
            SetWindowLong(src.Handle, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
            src.AddHook(WndProc);
            ApplyDesktopWidgetLayer();
        }
    }

    /// <summary>
    /// Pins OhiDesktop strictly to the Windows Desktop layer (behind normal apps &amp; immune to Win+D Show Desktop!)
    /// unless the user explicitly enables Topmost floating mode in Settings.
    /// </summary>
    private void ApplyDesktopWidgetLayer()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (_settings.Topmost)
        {
            SetWindowLongPtr64(hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
            Topmost = true;
        }
        else
        {
            Topmost = false;
            IntPtr progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero)
            {
                SetWindowLongPtr64(hwnd, GWLP_HWNDPARENT, progman);
            }
            SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGING && !_settings.Topmost && lParam != IntPtr.Zero)
        {
            // Force desktop-widget Z-order to stay behind all normal application windows even when clicked!
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            wp.hwndInsertAfter = HWND_BOTTOM;
            Marshal.StructureToPtr(wp, lParam, true);
        }
        else if (msg == WM_DEVICECHANGE)
        {
            int evt = wParam.ToInt32();
            if (evt == DBT_DEVICEARRIVAL || evt == DBT_DEVICEREMOVECOMPLETE || evt == DBT_DEVNODES_CHANGED)
            {
                bool arrived = evt == DBT_DEVICEARRIVAL || evt == DBT_DEVNODES_CHANGED;
                _ = Task.Delay(arrived ? 450 : 250).ContinueWith(_ =>
                    Dispatcher.BeginInvoke(() => RefreshUsbDrives(autoShowOnNew: arrived)));
            }
        }
        return IntPtr.Zero;
    }

    public void ApplyAllSettings()
    {
        ApplyDesktopWidgetLayer();
        double s = Math.Clamp(_settings.DockScale, 0.80, 1.30);
        DockScaleTransform.ScaleX = DockScaleTransform.ScaleY = s;
        CardScaleTransform.ScaleX = CardScaleTransform.ScaleY = s;

        bool isSquare = string.Equals(_settings.LayoutMode, "SquareCard", StringComparison.OrdinalIgnoreCase);
        bool isVert = string.Equals(_settings.LayoutMode, "Vertical", StringComparison.OrdinalIgnoreCase);

        if (!_isCollapsed)
        {
            DockBar.Visibility = isSquare ? Visibility.Collapsed : Visibility.Visible;
            SquareCardBar.Visibility = isSquare ? Visibility.Visible : Visibility.Collapsed;
        }

        // Lock position: hide drag handle when locked so classroom touches never accidentally drag the widget!
        DragHandle.Visibility = _settings.LockPosition ? Visibility.Collapsed : Visibility.Visible;
        CardDragHeader.Cursor = _settings.LockPosition ? Cursors.Arrow : Cursors.SizeAll;
        CardLockGlyph.Kind = _settings.LockPosition ? "Lock" : "Unlock";
        CardLockGlyph.Foreground = _settings.LockPosition
            ? new SolidColorBrush(Color.FromRgb(37, 99, 235))
            : new SolidColorBrush(Color.FromRgb(100, 116, 139));

        // Switch DockBar between Horizontal and Vertical side-dock orientation
        Orientation orient = isVert ? Orientation.Vertical : Orientation.Horizontal;
        DockContentStack.Orientation = orient;
        AppsPanel.Orientation = orient;
        CenterBoardStack.Orientation = orient;
        WbBtnInnerStack.Orientation = orient;

        if (isVert)
        {
            DockBar.Padding = new Thickness(6, 8, 6, 8);
            DragHandle.Width = 36; DragHandle.Height = 16;
            WhiteboardToggleBtn.Height = double.NaN;
            WhiteboardToggleBtn.MinWidth = 48;
            WhiteboardToggleBtn.Padding = new Thickness(5, 7, 5, 7);
            CameraLaunchBtn.Margin = new Thickness(0, 4, 0, 0);
            CameraLaunchBtn.Height = 42;
            SetDividerHorizontal(ClockDivider, true);
            SetDividerHorizontal(CenterLeftDivider, true);
            SetDividerHorizontal(CenterRightDivider, true);
            SetDividerHorizontal(RightUtilDivider, true);
        }
        else
        {
            DockBar.Padding = new Thickness(8, 6, 8, 6);
            DragHandle.Width = 16; DragHandle.Height = 36;
            WhiteboardToggleBtn.Height = 44;
            WhiteboardToggleBtn.MinWidth = 0;
            WhiteboardToggleBtn.Padding = new Thickness(10, 4, 10, 4);
            CameraLaunchBtn.Margin = new Thickness(4, 0, 0, 0);
            CameraLaunchBtn.Height = 44;
            SetDividerHorizontal(ClockDivider, false);
            SetDividerHorizontal(CenterLeftDivider, false);
            SetDividerHorizontal(CenterRightDivider, false);
            SetDividerHorizontal(RightUtilDivider, false);
        }

        ClockPanel.Visibility = _settings.ShowClock ? Visibility.Visible : Visibility.Collapsed;
        ClockDivider.Visibility = _settings.ShowClock ? Visibility.Visible : Visibility.Collapsed;
        CardClockTimeTxt.Visibility = _settings.ShowClock ? Visibility.Visible : Visibility.Collapsed;
        CardClockDateTxt.Visibility = _settings.ShowClock ? Visibility.Visible : Visibility.Collapsed;

        bool dark = _settings.DarkTheme;
        var surfBg = new SolidColorBrush(dark ? Color.FromArgb(236, 15, 23, 42) : Color.FromArgb(247, 255, 255, 255));
        var surfBorder = new SolidColorBrush(dark ? Color.FromArgb(65, 255, 255, 255) : Color.FromArgb(46, 15, 23, 42));
        DockBar.Background = surfBg;
        DockBar.BorderBrush = surfBorder;
        SquareCardBar.Background = surfBg;
        SquareCardBar.BorderBrush = surfBorder;
        CollapsedPill.Background = surfBg;
        CollapsedPill.BorderBrush = surfBorder;

        var primaryFg = new SolidColorBrush(dark ? Colors.White : Color.FromRgb(15, 23, 42));
        var mutedFg = new SolidColorBrush(dark ? Color.FromRgb(203, 213, 225) : Color.FromRgb(71, 85, 105));
        var dividerBg = new SolidColorBrush(dark ? Color.FromArgb(45, 255, 255, 255) : Color.FromRgb(226, 232, 240));
        var tileBg = new SolidColorBrush(dark ? Color.FromArgb(42, 255, 255, 255) : Color.FromRgb(241, 245, 249));

        CollapsedTitleTxt.Foreground = primaryFg;
        ClockTimeTxt.Foreground = primaryFg;
        ClockDateTxt.Foreground = mutedFg;
        CardClockTimeTxt.Foreground = primaryFg;
        CardClockDateTxt.Foreground = mutedFg;
        ClockDivider.Fill = dividerBg;
        CenterLeftDivider.Fill = dividerBg;
        CenterRightDivider.Fill = dividerBg;
        RightUtilDivider.Fill = dividerBg;
        CardDivider.Fill = dividerBg;
        ThisPcLabel.Foreground = mutedFg;
        UsbLabel.Foreground = mutedFg;
        SettingsLabel.Foreground = mutedFg;
        SettingsGlyph.Foreground = mutedFg;
        AddAppLabel.Foreground = mutedFg;
        CollapseGlyph.Foreground = mutedFg;
        CardSettingsGlyph.Foreground = mutedFg;
        CardCollapseGlyph.Foreground = mutedFg;
        CardThisPcBtn.Background = tileBg;
        CardThisPcTxt.Foreground = primaryFg;
        if (_currentUsbDrives.Count == 0)
        {
            CardUsbBtn.Background = tileBg;
            CardUsbTxt.Foreground = mutedFg;
        }

        CenterBoardPill.Background = new SolidColorBrush(dark ? Color.FromArgb(70, 37, 99, 235) : Color.FromRgb(239, 246, 255));
        CenterBoardPill.BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(110, 96, 165, 250) : Color.FromRgb(191, 219, 254));

        Visibility lblVis = _settings.ShowAppLabels ? Visibility.Visible : Visibility.Collapsed;
        ThisPcLabel.Visibility = lblVis;
        UsbLabel.Visibility = lblVis;
        SettingsLabel.Visibility = lblVis;
        AddAppLabel.Visibility = lblVis;

        RebuildAppShortcuts();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RepositionDock);
    }

    private static void SetDividerHorizontal(System.Windows.Shapes.Rectangle r, bool horizontal)
    {
        if (horizontal)
        {
            r.Width = 34;
            r.Height = 1;
            r.Margin = new Thickness(0, 5, 0, 5);
        }
        else
        {
            r.Width = 1;
            r.Height = 28;
            r.Margin = new Thickness(4, 0, 4, 0);
        }
    }

    private void RebuildAppShortcuts()
    {
        AppsPanel.Children.Clear();
        CardAppsGrid.Children.Clear();
        var textBrush = new SolidColorBrush(_settings.DarkTheme ? Color.FromRgb(226, 232, 240) : Color.FromRgb(30, 41, 59));

        foreach (var app in _settings.Apps)
        {
            AppsPanel.Children.Add(CreateAppTileButton(app, textBrush, compactCard: false));
            CardAppsGrid.Children.Add(CreateAppTileButton(app, textBrush, compactCard: true));
        }

        // "+" customize tile inside Square Card grid
        var addStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        addStack.Children.Add(new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(7),
            Background = new SolidColorBrush(_settings.DarkTheme ? Color.FromArgb(40, 255, 255, 255) : Color.FromRgb(241, 245, 249)),
            Child = new LucideIcon { Kind = "Plus", Width = 14, Height = 14, Foreground = new SolidColorBrush(_settings.DarkTheme ? Colors.White : Color.FromRgb(71, 85, 105)) }
        });
        if (_settings.ShowAppLabels)
        {
            addStack.Children.Add(new TextBlock
            {
                Text = "定制",
                Foreground = textBrush,
                FontSize = 9.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }
        var addTile = new Button
        {
            Style = (Style)Application.Current.FindResource("DockItemBtnStyle"),
            Height = 52,
            Margin = new Thickness(2),
            Content = addStack,
            ToolTip = "添加或管理桌面应用（支持拖拽添加）"
        };
        addTile.Click += OpenAppSettings_Click;
        CardAppsGrid.Children.Add(addTile);
    }

    private Button CreateAppTileButton(PinnedAppItem app, Brush textBrush, bool compactCard)
    {
        var iconSrc = ShellIconHelper.ExtractIcon(app.TargetPath);
        UIElement iconVisual;
        if (iconSrc != null)
        {
            iconVisual = new Image
            {
                Source = iconSrc,
                Width = 26,
                Height = 26,
                Stretch = Stretch.Uniform
            };
            RenderOptions.SetBitmapScalingMode(iconVisual, BitmapScalingMode.HighQuality);
        }
        else
        {
            iconVisual = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(7),
                Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                Child = new LucideIcon { Kind = "AppWindow", Width = 15, Height = 15, Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)) }
            };
        }

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(iconVisual);
        if (_settings.ShowAppLabels)
        {
            stack.Children.Add(new TextBlock
            {
                Text = app.Name,
                Foreground = textBrush,
                FontSize = 9.5,
                MaxWidth = compactCard ? 54 : 56,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 3, 0, 0)
            });
        }

        var btn = new Button
        {
            Style = (Style)Application.Current.FindResource("DockItemBtnStyle"),
            Height = compactCard ? 52 : 52,
            Margin = compactCard ? new Thickness(2) : new Thickness(2, 1, 2, 1),
            Content = stack,
            ToolTip = $"{app.Name}\n{app.TargetPath}"
        };

        string path = app.TargetPath;
        string args = app.Arguments;
        string name = app.Name;
        btn.Click += (_, _) =>
        {
            try { ShellIconHelper.LaunchApp(path, args); }
            catch (Exception ex) { ShowToast($"无法打开 {name}: {ex.Message}"); }
        };
        return btn;
    }

    private void RepositionDock()
    {
        if (!IsLoaded) return;
        Rect work = SystemParameters.WorkArea;
        double w = ActualWidth;
        double h = ActualHeight;
        if (w <= 0 || h <= 0) return;

        const double pad = 10;
        switch (_settings.DockPosition)
        {
            case "FreeDrag" when !double.IsNaN(_settings.FreeLeft) && !double.IsNaN(_settings.FreeTop):
                Left = Math.Clamp(_settings.FreeLeft, work.Left, Math.Max(work.Left, work.Right - w));
                Top = Math.Clamp(_settings.FreeTop, work.Top, Math.Max(work.Top, work.Bottom - h));
                break;
            case "TopCenter":
                Left = work.Left + (work.Width - w) * 0.5;
                Top = work.Top + pad;
                break;
            case "LeftCenter":
                Left = work.Left + pad;
                Top = work.Top + (work.Height - h) * 0.5;
                break;
            case "RightCenter":
                Left = work.Right - w - pad;
                Top = work.Top + (work.Height - h) * 0.5;
                break;
            case "TopLeft":
                Left = work.Left + pad;
                Top = work.Top + pad;
                break;
            case "TopRight":
                Left = work.Right - w - pad;
                Top = work.Top + pad;
                break;
            case "BottomLeft":
                Left = work.Left + pad;
                Top = work.Bottom - h - pad;
                break;
            case "BottomRight":
                Left = work.Right - w - pad;
                Top = work.Bottom - h - pad;
                break;
            default: // BottomCenter
                Left = work.Left + (work.Width - w) * 0.5;
                Top = work.Bottom - h - pad;
                break;
        }
    }

    private void UpdateClock()
    {
        DateTime now = DateTime.Now;
        string t = now.ToString("HH:mm");
        string[] wk = ["日", "一", "二", "三", "四", "五", "六"];
        string d = $"{now:M/d} 周{wk[(int)now.DayOfWeek]}";
        ClockTimeTxt.Text = t;
        ClockDateTxt.Text = d;
        CardClockTimeTxt.Text = t;
        CardClockDateTxt.Text = d;
    }

    private void UpdateWhiteboardStatus()
    {
        bool running = OhiBoardController.IsOhiBoardRunning(out IntPtr hwnd);
        WbRunningDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CardWbDot.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        string sub = !running ? "点击开启" : (OhiBoardController.IsOhiBoardForeground(hwnd) ? "点此收起" : "切回白板");
        WbSubTxt.Text = sub;
        CardWbSubTxt.Text = sub;
    }

    #region Real-Time USB Drive Detection & Popover

    private void RefreshUsbDrives(bool autoShowOnNew)
    {
        var drives = UsbDriveService.GetRemovableDrives();
        var newRoots = drives.Select(d => d.RootPath).ToHashSet(StringComparer.OrdinalIgnoreCase);

        bool newlyInserted = drives.Any(d => !_knownUsbRoots.Contains(d.RootPath));
        bool removed = _knownUsbRoots.Any(r => !newRoots.Contains(r));

        _knownUsbRoots = newRoots;
        _currentUsbDrives = drives;

        int count = drives.Count;
        if (count > 0)
        {
            UsbIconBadge.Background = new SolidColorBrush(Color.FromRgb(236, 253, 245));
            UsbIconGlyph.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
            UsbCountPill.Visibility = Visibility.Visible;
            UsbCountTxt.Text = count.ToString();
            UsbLabel.Text = count == 1 ? drives[0].DriveLetter : $"{count}个U盘";
            CollapsedUsbDot.Visibility = Visibility.Visible;

            CardUsbBtn.Background = new SolidColorBrush(Color.FromRgb(236, 253, 245));
            CardUsbGlyph.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
            CardUsbTxt.Foreground = new SolidColorBrush(Color.FromRgb(5, 150, 105));
            CardUsbTxt.Text = count == 1 ? $"U盘 {drives[0].DriveLetter}" : $"{count} 个U盘";
        }
        else
        {
            UsbIconBadge.Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            UsbIconGlyph.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            UsbCountPill.Visibility = Visibility.Collapsed;
            UsbLabel.Text = "U盘";
            CollapsedUsbDot.Visibility = Visibility.Collapsed;

            CardUsbBtn.Background = new SolidColorBrush(_settings.DarkTheme ? Color.FromArgb(42, 255, 255, 255) : Color.FromRgb(241, 245, 249));
            CardUsbGlyph.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            CardUsbTxt.Foreground = new SolidColorBrush(_settings.DarkTheme ? Color.FromRgb(203, 213, 225) : Color.FromRgb(71, 85, 105));
            CardUsbTxt.Text = "未插U盘";
        }

        RebuildUsbPopupCards();

        if (autoShowOnNew && newlyInserted && count > 0)
        {
            var latest = drives[0];
            if (_settings.AutoPopupOnUsbInsert)
            {
                if (_isCollapsed) ExpandDock();
                UpdatePopupPlacement(UsbPopup);
                UsbPopup.IsOpen = true;
            }
            ShowToast($"已接入 U 盘：{latest.DisplayTitle}");
        }
        else if (removed && count == 0)
        {
            UsbPopup.IsOpen = false;
            ShowToast("U 盘已安全移除");
        }
    }

    private void RebuildUsbPopupCards()
    {
        UsbDrivesList.Children.Clear();
        UsbPopupTitle.Text = _currentUsbDrives.Count > 0
            ? $"已连接 {_currentUsbDrives.Count} 个移动 U 盘"
            : "U 盘管理与快速打开";
        UsbEmptyState.Visibility = _currentUsbDrives.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var d in _currentUsbDrives)
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var stack = new StackPanel();

            // Header row: Name + Open + Safe Eject
            var top = new Grid();
            var infoCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            infoCol.Children.Add(new TextBlock
            {
                Text = d.DisplayTitle,
                Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            });
            infoCol.Children.Add(new TextBlock
            {
                Text = d.SpaceSummary,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                FontSize = 10,
                Margin = new Thickness(0, 2, 0, 0)
            });
            top.Children.Add(infoCol);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            string root = d.RootPath;
            string letter = d.DriveLetter;

            var openBtn = new Button
            {
                Content = "打开",
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                FontWeight = FontWeights.SemiBold,
                Height = 26,
                FontSize = 11,
                Margin = new Thickness(0, 0, 5, 0)
            };
            openBtn.Click += (_, _) =>
            {
                UsbDriveService.OpenDrive(root);
                UsbPopup.IsOpen = false;
            };
            actions.Children.Add(openBtn);

            var ejectBtn = new Button
            {
                Content = "安全弹出",
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                Background = new SolidColorBrush(Color.FromRgb(254, 242, 242)),
                Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38)),
                Height = 26,
                FontSize = 11
            };
            ejectBtn.Click += async (_, _) =>
            {
                ejectBtn.IsEnabled = false;
                var (ok, msg) = await Task.Run(() => UsbDriveService.SafeEject(letter));
                ShowToast(msg);
                RefreshUsbDrives(autoShowOnNew: false);
                ejectBtn.IsEnabled = true;
            };
            actions.Children.Add(ejectBtn);

            top.Children.Add(actions);
            stack.Children.Add(top);

            // Flat capacity usage bar
            var barBg = new Border
            {
                Height = 5,
                CornerRadius = new CornerRadius(2.5),
                Background = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                Margin = new Thickness(0, 7, 0, 0),
                ClipToBounds = true
            };
            barBg.Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = Math.Max(6, 320 * d.UsedPercent / 100.0),
                CornerRadius = new CornerRadius(2.5),
                Background = d.UsedPercent > 85
                    ? new SolidColorBrush(Color.FromRgb(239, 68, 68))
                    : new SolidColorBrush(Color.FromRgb(16, 185, 129))
            };
            stack.Children.Add(barBg);

            // Quick classroom files in USB root (PPT/PDF/Word/.ohib)
            if (d.QuickFiles.Count > 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = "根目录课件快捷打开",
                    Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                    FontSize = 10,
                    Margin = new Thickness(0, 8, 0, 4)
                });
                var wrap = new WrapPanel();
                foreach (var qf in d.QuickFiles)
                {
                    string filePath = qf.FullPath;
                    var chip = new Button
                    {
                        Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                        Background = Brushes.White,
                        Height = 25,
                        Padding = new Thickness(7, 2, 7, 2),
                        Margin = new Thickness(0, 2, 5, 2),
                        ToolTip = filePath,
                        Content = new TextBlock
                        {
                            Text = $"[{qf.Extension}] {qf.Name}",
                            FontSize = 10,
                            MaxWidth = 148,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        }
                    };
                    chip.Click += (_, _) =>
                    {
                        try
                        {
                            ShellIconHelper.LaunchApp(filePath);
                            UsbPopup.IsOpen = false;
                        }
                        catch (Exception ex)
                        {
                            ShowToast("无法打开文件: " + ex.Message);
                        }
                    };
                    wrap.Children.Add(chip);
                }
                stack.Children.Add(wrap);
            }

            card.Child = stack;
            UsbDrivesList.Children.Add(card);
        }
    }

    #endregion

    #region Dock Actions & Dragging

    private void ToggleWhiteboard_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = OhiBoardController.ToggleWhiteboard(_settings.OhiBoardPath);
        ShowToast(msg);
        UpdateWhiteboardStatus();
    }

    private void OpenCamera_Click(object sender, RoutedEventArgs e)
    {
        var (_, msg) = OhiBoardController.OpenCameraMode(_settings.OhiBoardPath);
        ShowToast(msg);
    }

    private void OpenThisPc_Click(object sender, RoutedEventArgs e) => ShellIconHelper.OpenThisPc();

    private void UpdatePopupPlacement(System.Windows.Controls.Primitives.Popup popup)
    {
        switch (_settings.DockPosition)
        {
            case "TopCenter":
            case "TopLeft":
            case "TopRight":
                popup.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                popup.HorizontalOffset = 0;
                popup.VerticalOffset = 10;
                break;
            case "LeftCenter":
                popup.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
                popup.HorizontalOffset = 10;
                popup.VerticalOffset = 0;
                break;
            case "RightCenter":
                popup.Placement = System.Windows.Controls.Primitives.PlacementMode.Left;
                popup.HorizontalOffset = -10;
                popup.VerticalOffset = 0;
                break;
            default: // BottomCenter, BottomLeft, BottomRight, FreeDrag
                popup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
                popup.HorizontalOffset = 0;
                popup.VerticalOffset = -10;
                break;
        }
    }

    private void ToggleUsbPopup_Click(object sender, RoutedEventArgs e)
    {
        RefreshUsbDrives(autoShowOnNew: false);
        if (UsbPopup.IsOpen)
        {
            UsbPopup.IsOpen = false;
        }
        else
        {
            UpdatePopupPlacement(UsbPopup);
            UsbPopup.IsOpen = true;
        }
    }

    private void RefreshUsb_Click(object sender, RoutedEventArgs e) => RefreshUsbDrives(autoShowOnNew: false);
    private void CloseUsbPopup_Click(object sender, RoutedEventArgs e) => UsbPopup.IsOpen = false;

    private void OpenAppSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTab: 0);
    private void OpenGeneralSettings_Click(object sender, RoutedEventArgs e) => OpenSettingsDialog(initialTab: 1);

    private void OpenSettingsDialog(int initialTab)
    {
        UsbPopup.IsOpen = false;
        var dlg = new SettingsWindow(_settings, initialTab);
        dlg.SettingsChanged += ApplyAllSettings;
        dlg.ExitRequested += () => Close();
        dlg.ShowDialog();
        ApplyAllSettings();
    }

    private void ToggleLockQuick_Click(object sender, RoutedEventArgs e)
    {
        _settings.LockPosition = !_settings.LockPosition;
        _settings.Save();
        ApplyAllSettings();
        ShowToast(_settings.LockPosition ? "已固定小组件位置（防误拖）" : "已解锁位置，可拖动调整");
    }

    private void CollapseDock_Click(object sender, RoutedEventArgs e)
    {
        _isCollapsed = true;
        UsbPopup.IsOpen = false;
        DockBar.Visibility = Visibility.Collapsed;
        SquareCardBar.Visibility = Visibility.Collapsed;
        CollapsedPill.Visibility = Visibility.Visible;
        RepositionDock();
    }

    private void ExpandDock_Click(object sender, RoutedEventArgs e) => ExpandDock();

    private void ExpandDock()
    {
        _isCollapsed = false;
        CollapsedPill.Visibility = Visibility.Collapsed;
        bool isSquare = string.Equals(_settings.LayoutMode, "SquareCard", StringComparison.OrdinalIgnoreCase);
        DockBar.Visibility = isSquare ? Visibility.Collapsed : Visibility.Visible;
        SquareCardBar.Visibility = isSquare ? Visibility.Visible : Visibility.Collapsed;
        RepositionDock();
    }

    private void DragHandle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _settings.LockPosition) return;
        try
        {
            DragMove();
            _settings.DockPosition = "FreeDrag";
            _settings.FreeLeft = Left;
            _settings.FreeTop = Top;
            _settings.Save();
        }
        catch { }
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        int added = 0;
        foreach (string f in files)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            if (_settings.Apps.Any(a => a.TargetPath.Equals(f, StringComparison.OrdinalIgnoreCase))) continue;
            string name = Directory.Exists(f)
                ? new DirectoryInfo(f).Name
                : Path.GetFileNameWithoutExtension(f);
            _settings.Apps.Add(new PinnedAppItem { Name = name, TargetPath = f });
            added++;
        }

        if (added > 0)
        {
            _settings.Save();
            RebuildAppShortcuts();
            ShowToast($"已添加 {added} 个自定义快捷入口到桌面栏");
        }
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        UpdatePopupPlacement(ToastPopup);
        ToastPopup.IsOpen = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _clockTimer.Stop();
        _statusTimer.Stop();
        _settings.Save();
    }

    #endregion
}
