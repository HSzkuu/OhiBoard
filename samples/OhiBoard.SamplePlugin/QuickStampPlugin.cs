using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Plugins;

namespace OhiBoard.SamplePlugin;

public sealed class QuickStampConfig
{
    public string StampText { get; set; } = "重点必考 ★";
    public bool ShowTopBadge { get; set; } = true;
}

/// <summary>
/// Official OhiBoard Plugin SDK v2.0 sample (ClassIsland-style open architecture).
/// Demonstrates:
/// - [OhiBoardPlugin] metadata attribute + OhiBoardPluginBase
/// - Toolbox tile (Ui.RegisterToolTile) + Bottom Dock shortcut (Ui.RegisterDockButton)
/// - Top HUD live widget (Ui.RegisterHudWidget) + Dedicated Settings page (Ui.RegisterSettingsPage)
/// - Isolated JSON config persistence (Storage.LoadConfig / SaveConfig)
/// - Keyboard shortcut (Ctrl+F8) + Inter-plugin Command Bus (Ui.RegisterCommand)
/// </summary>
[OhiBoardPlugin(
    id: "com.ohiboard.sample.quick-stamp",
    name: "课堂重点印章示例 (SDK v2.0)",
    version: "2.0.0",
    author: "OhiBoard Team",
    description: "演示 OhiBoard 插件 SDK v2.0：百宝箱工具、底栏按钮、顶栏 HUD、独立设置页、快捷键与配置持久化。")]
public sealed class QuickStampPlugin : OhiBoardPluginBase
{
    private QuickStampConfig _cfg = new();
    private TextBlock? _hudText;
    private int _stampCount;

    public override void OnLoad(IOhiBoardPluginContext context)
    {
        _cfg = context.Storage.LoadConfig<QuickStampConfig>();

        // 1. Register Toolbox ("更多") tile
        context.Ui.RegisterToolTile(new PluginToolRegistration
        {
            Id = "quick-stamp.insert",
            Title = "重点印章",
            Description = "在当前白板中央贴入自定义重点批注印章 (Ctrl+F8)",
            IconKind = "Sparkles",
            AccentHex = "#D97706",
            BadgeBackgroundHex = "#FFFBEB",
            OnClick = InsertStamp
        });

        // 2. Register Bottom Main Dock quick button
        context.Ui.RegisterDockButton(new PluginDockButtonRegistration
        {
            Id = "quick-stamp.dock",
            Label = "印章",
            ToolTip = "一键贴入课堂重点印章 (Ctrl+F8)",
            IconKind = "Sparkles",
            AccentHex = "#D97706",
            OnClick = InsertStamp
        });

        // 3. Register Top HUD Badge (ClassIsland-style top component)
        if (_cfg.ShowTopBadge)
        {
            context.Ui.RegisterHudWidget(new PluginHudRegistration
            {
                Id = "quick-stamp.hud",
                Title = "重点印章计数",
                IsInteractive = false,
                Order = 10,
                CreateView = () =>
                {
                    _hudText = new TextBlock
                    {
                        Text = $"★ {_cfg.StampText} ({_stampCount})",
                        Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)),
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    return _hudText;
                }
            });
        }

        // 4. Register Dedicated Settings Page in OhiBoard Settings sidebar
        context.Ui.RegisterSettingsPage(new PluginSettingsPageRegistration
        {
            Id = "quick-stamp.settings",
            Title = "重点印章设置",
            Description = "自定义印章文案与顶栏 HUD 组件显示",
            IconKind = "Sparkles",
            CreatePage = BuildSettingsView
        });

        // 5. Register Global Shortcut & Command Bus entry
        context.Ui.RegisterShortcut(Key.F8, ModifierKeys.Control, InsertStamp);
        context.Ui.RegisterCommand("quick-stamp.insert", _ => InsertStamp());
    }

    private void InsertStamp()
    {
        BitmapSource bmp = RenderStampBitmap(_cfg.StampText);
        Context.Board.PasteImage(bmp);
        _stampCount++;
        if (_hudText != null) _hudText.Text = $"★ {_cfg.StampText} ({_stampCount})";
        Context.Ui.ShowToast($"已贴入「{_cfg.StampText}」印章（第 {Context.Board.CurrentPageIndex + 1} 页）");
    }

    private UIElement BuildSettingsView()
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = "印章显示文案",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        });

        var box = new TextBox
        {
            Text = _cfg.StampText,
            Height = 30,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 0, 10)
        };
        panel.Children.Add(box);

        var chk = new CheckBox
        {
            Content = "在顶部信息栏显示印章 HUD 组件（重载插件后生效）",
            IsChecked = _cfg.ShowTopBadge,
            Margin = new Thickness(0, 0, 0, 12)
        };
        panel.Children.Add(chk);

        var saveBtn = new Button
        {
            Content = "保存插件配置",
            Height = 30,
            Padding = new Thickness(14, 4, 14, 4),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        saveBtn.Click += (_, _) =>
        {
            _cfg.StampText = string.IsNullOrWhiteSpace(box.Text) ? "重点必考 ★" : box.Text.Trim();
            _cfg.ShowTopBadge = chk.IsChecked == true;
            Context.Storage.SaveConfig(_cfg);
            if (_hudText != null) _hudText.Text = $"★ {_cfg.StampText} ({_stampCount})";
            Context.Ui.ShowToast("已保存重点印章插件配置");
        };
        panel.Children.Add(saveBtn);
        return panel;
    }

    private static BitmapSource RenderStampBitmap(string text)
    {
        const int w = 360;
        const int h = 112;
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            var bg = new SolidColorBrush(Color.FromArgb(235, 254, 243, 199));
            var border = new Pen(new SolidColorBrush(Color.FromRgb(217, 119, 6)), 4.5);
            dc.DrawRoundedRectangle(bg, border, new Rect(6, 6, w - 12, h - 12), 18, 18);

            var ft = new FormattedText(
                text,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                36,
                new SolidColorBrush(Color.FromRgb(180, 83, 9)),
                1.0);
            dc.DrawText(ft, new Point((w - ft.Width) * 0.5, (h - ft.Height) * 0.5));
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }
}
