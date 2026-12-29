using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Plugins;

namespace OhiBoard.SamplePlugin;

/// <summary>
/// Official minimal reference plugin demonstrating:
/// 1. Registering custom pastel icon tiles into OhiBoard's "课堂百宝箱 (更多)" popover
/// 2. Rendering and pasting high-DPI visuals directly onto the infinite whiteboard
/// 3. Mounting &amp; toggling a draggable WPF overlay widget above both Whiteboard and Camera
/// </summary>
public sealed class QuickStampPlugin : IOhiBoardPlugin
{
    private IOhiBoardPluginContext? _ctx;
    private Border? _stickyNote;

    public string Id => "com.ohiboard.sample.quickstamp";
    public string Name => "课堂板书助手 (示例插件)";
    public string Version => "1.0.0";
    public string Author => "OhiBoard Team";
    public string Description => "官方插件开发示例：一键插入「课堂日期标题卡」与可拖拽「悬浮便签」。";

    public void OnLoad(IOhiBoardPluginContext context)
    {
        _ctx = context;

        context.RegisterToolTile(new PluginToolRegistration
        {
            Id = "insert-date-header",
            Title = "日期标题卡",
            Description = "在当前白板中央插入一张高清今日日期与页码卡片",
            IconKind = "Sparkles",
            AccentHex = "#7C3AED",
            BadgeBackgroundHex = "#F5F3FF",
            OnClick = InsertDateHeaderCard
        });

        context.RegisterToolTile(new PluginToolRegistration
        {
            Id = "toggle-sticky-note",
            Title = "悬浮便签",
            Description = "在白板与展台上方显示 / 隐藏可拖拽课堂便签",
            IconKind = "Pencil",
            AccentHex = "#D97706",
            BadgeBackgroundHex = "#FFFBEB",
            OnClick = ToggleStickyNote
        });
    }

    public void OnUnload()
    {
        if (_stickyNote != null && _ctx != null)
        {
            _ctx.RemoveOverlayWidget(_stickyNote);
            _stickyNote = null;
        }
        _ctx = null;
    }

    private void InsertDateHeaderCard()
    {
        if (_ctx == null) return;
        var info = _ctx.GetBoardInfo();
        string[] weekdays = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];
        DateTime now = DateTime.Now;
        string title = $"{now:yyyy年M月d日}  {weekdays[(int)now.DayOfWeek]}";
        string sub = $"第 {info.CurrentPageIndex + 1} 页板书 · OhiBoard 课堂记录";

        var card = new Border
        {
            Width = 520,
            Height = 112,
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
            BorderThickness = new Thickness(2.5),
            Padding = new Thickness(24, 16, 24, 16)
        };
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42))
        });
        sp.Children.Add(new TextBlock
        {
            Text = sub,
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            Margin = new Thickness(0, 6, 0, 0)
        });
        card.Child = sp;

        card.Measure(new Size(520, 112));
        card.Arrange(new Rect(0, 0, 520, 112));
        card.UpdateLayout();

        var rtb = new RenderTargetBitmap(520, 112, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(card);
        rtb.Freeze();

        _ctx.PasteImageToBoard(rtb);
        _ctx.ShowToast("已通过示例插件插入今日日期标题卡");
    }

    private void ToggleStickyNote()
    {
        if (_ctx == null) return;
        if (_stickyNote != null)
        {
            _ctx.RemoveOverlayWidget(_stickyNote);
            _stickyNote = null;
            return;
        }

        var transform = new TranslateTransform(0, 0);
        Point dragStart = default;
        double startX = 0, startY = 0;
        bool dragging = false;

        var note = new Border
        {
            Width = 240,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 80, 48, 0),
            Background = new SolidColorBrush(Color.FromRgb(254, 249, 195)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(234, 179, 8)),
            BorderThickness = new Thickness(1.4),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(12, 10, 12, 12),
            RenderTransform = transform
        };

        var root = new StackPanel();
        var header = new Grid { Cursor = Cursors.SizeAll, Margin = new Thickness(0, 0, 0, 6) };
        header.Children.Add(new TextBlock
        {
            Text = "课堂便签（按住拖动）",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(133, 77, 14)),
            VerticalAlignment = VerticalAlignment.Center
        });

        var closeBtn = new Button
        {
            Content = "✕",
            Width = 22,
            Height = 22,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(161, 98, 7)),
            Cursor = Cursors.Hand
        };
        closeBtn.Click += (_, _) => ToggleStickyNote();
        header.Children.Add(closeBtn);

        header.MouseLeftButtonDown += (_, e) =>
        {
            dragging = true;
            dragStart = e.GetPosition(null);
            startX = transform.X;
            startY = transform.Y;
            header.CaptureMouse();
        };
        header.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            Point cur = e.GetPosition(null);
            transform.X = startX + (cur.X - dragStart.X);
            transform.Y = startY + (cur.Y - dragStart.Y);
        };
        header.MouseLeftButtonUp += (_, _) =>
        {
            dragging = false;
            header.ReleaseMouseCapture();
        };

        var editor = new TextBox
        {
            Text = "今日作业：\n1. 完成课后练习第 3 题\n2. 预习下一节",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 84,
            Background = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(250, 204, 21)),
            FontSize = 12
        };

        root.Children.Add(header);
        root.Children.Add(editor);
        note.Child = root;

        _stickyNote = note;
        _ctx.AddOverlayWidget(note);
    }
}
