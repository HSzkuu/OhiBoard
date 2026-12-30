using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public partial class OhibLibraryOverlay : UserControl
{
    private sealed class OhibEntryInfo
    {
        public string FilePath { get; init; } = "";
        public string FileName { get; init; } = "";
        public bool IsAutoSave { get; init; }
        public DateTime LastModified { get; init; }
        public long LastWriteUtcTicks { get; init; }
        public long SizeBytes { get; init; }
        public int PageCount { get; set; }
        public BitmapSource? CoverImage { get; set; }
    }

    private sealed class CachedOhibMeta
    {
        public long LastWriteUtcTicks;
        public long SizeBytes;
        public int PageCount;
        public BitmapSource? CoverImage;
        public long AccessSeq;
    }

    private const int MaxMetaCacheEntries = 48;
    private static readonly Dictionary<string, CachedOhibMeta> MetaLruCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object MetaCacheSync = new();
    private static long _metaAccessCounter;

    private AppSettings? _settings;
    private string _activeFilter = "all";
    private List<OhibEntryInfo> _entries = new();
    private CancellationTokenSource? _loadCts;
    private int _visibleCardLimit = 48;

    public event Action<string>? FileSelectedToOpen;
    public event Action? BrowseExternalRequested;
    public event Action? SaveDirectoryChanged;
    public event Action<string>? ToastMessage;

    public OhibLibraryOverlay()
    {
        InitializeComponent();
        UpdateFilterButtonStyles();
    }

    public void Open(AppSettings settings)
    {
        _settings = settings;
        _visibleCardLimit = 48;
        Visibility = Visibility.Visible;
        RefreshList();
    }

    /// <summary>
    /// Opens the REAL OhibLibraryOverlay UI on screen against a target folder and measures real
    /// Pass 1 UI first-paint ms + Pass 2 metadata/thumbnail hydration ms!
    /// </summary>
    public async Task<(double FirstPaintMs, double HydrateMs, int TotalFiles)> RunRealUiLibraryBenchmarkAsync(
        string testDir,
        int hydrateTarget,
        CancellationToken ct)
    {
        CancelPendingScan();
        _visibleCardLimit = 48;
        _activeFilter = "all";
        DirPathText.Text = testDir;
        AutoSaveStatusText.Text = "实机压测模式（500 份真实 .ohib）";
        CountBadgeText.Text = "加载中...";
        Visibility = Visibility.Visible;

        long t0 = Stopwatch.GetTimestamp();
        var headers = await Task.Run(() =>
        {
            var list = new List<OhibEntryInfo>(512);
            CollectFileHeaders(testDir, isAuto: false, list, ct);
            list.Sort((a, b) => b.LastModified.CompareTo(a.LastModified));
            return list;
        }, ct);
        ct.ThrowIfCancellationRequested();

        _entries = headers;
        RenderFilteredCards();
        // Wait for layout/render flush of first paint
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        double firstPaintMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

        long tHyd0 = Stopwatch.GetTimestamp();
        int toHydrate = Math.Min(hydrateTarget, headers.Count);
        await Task.Run(() =>
        {
            for (int i = 0; i < toHydrate; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = headers[i];
                var (thumb, pageCount) = ReadQuickMetadataCached(item.FilePath, item.LastWriteUtcTicks, item.SizeBytes);
                item.CoverImage = thumb;
                item.PageCount = pageCount;
            }
        }, ct);
        ct.ThrowIfCancellationRequested();

        RenderFilteredCards();
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        double hydrateMs = (Stopwatch.GetTimestamp() - tHyd0) * 1000.0 / Stopwatch.Frequency;

        // Let user see the real 500-file library populated live on screen briefly
        await Task.Delay(550, ct);
        Close();
        return (firstPaintMs, hydrateMs, headers.Count);
    }

    public void Close()
    {
        CancelPendingScan();
        Visibility = Visibility.Collapsed;
    }

    private void CancelPendingScan()
    {
        try
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
        }
        catch { }
        _loadCts = null;
    }

    public void RefreshList()
    {
        if (_settings == null) return;
        CancelPendingScan();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        string saveDir = _settings.ResolveSaveDirectory();
        string autoDir = _settings.ResolveAutoSaveDirectory();
        DirPathText.Text = saveDir;
        DirPathText.ToolTip = saveDir;

        AutoSaveStatusText.Text = _settings.AutoSaveEnabled
            ? $"自动保存：每 {_settings.AutoSaveIntervalMinutes} 分钟"
            : "自动保存：已关闭";
        AutoSaveStatusText.Foreground = _settings.AutoSaveEnabled
            ? new SolidColorBrush(Color.FromRgb(22, 163, 74))
            : new SolidColorBrush(Color.FromRgb(148, 163, 184));

        CountBadgeText.Text = "加载中...";

        _ = Task.Run(() =>
        {
            // Pass 1 (Instant, <5ms even for 500 .ohib files): enumerate file names, sizes & timestamps ONLY!
            var list = new List<OhibEntryInfo>();
            CollectFileHeaders(saveDir, isAuto: false, list, ct);
            if (!ct.IsCancellationRequested)
                CollectFileHeaders(autoDir, isAuto: true, list, ct);
            if (ct.IsCancellationRequested) return;

            var ordered = list.OrderByDescending(x => x.LastModified).ToList();

            // Pre-populate any already-cached LRU thumbnails before first paint
            foreach (var item in ordered)
            {
                if (TryGetCachedMetadata(item.FilePath, item.LastWriteUtcTicks, item.SizeBytes, out var cover, out int pc))
                {
                    item.CoverImage = cover;
                    item.PageCount = pc;
                }
            }

            // Show file list immediately so 500-file library opens instantaneously!
            Dispatcher.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested || Visibility != Visibility.Visible) return;
                _entries = ordered;
                RenderFilteredCards();
            });

            // Pass 2 (Progressive background hydration): load uncached meta.json + cover thumbnails in batches of 12 (up to first 48 visible)
            int hydrated = 0;
            bool dirtyBatch = false;
            foreach (var item in ordered.Take(48))
            {
                if (ct.IsCancellationRequested) return;
                if (item.CoverImage != null || item.PageCount > 0) continue;
                var (thumb, pageCount) = ReadQuickMetadataCached(item.FilePath, item.LastWriteUtcTicks, item.SizeBytes);
                item.CoverImage = thumb;
                item.PageCount = pageCount;
                hydrated++;
                dirtyBatch = true;
                if (hydrated % 12 == 0)
                {
                    dirtyBatch = false;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (ct.IsCancellationRequested || Visibility != Visibility.Visible) return;
                        RenderFilteredCards();
                    });
                }
            }
            if (dirtyBatch && !ct.IsCancellationRequested)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || Visibility != Visibility.Visible) return;
                    RenderFilteredCards();
                });
            }
        }, ct);
    }

    private static void CollectFileHeaders(string dir, bool isAuto, List<OhibEntryInfo> target, CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string path in Directory.GetFiles(dir, "*" + OhibDocumentService.FileExtension, SearchOption.TopDirectoryOnly))
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    var fi = new FileInfo(path);
                    target.Add(new OhibEntryInfo
                    {
                        FilePath = path,
                        FileName = Path.GetFileNameWithoutExtension(path),
                        IsAutoSave = isAuto,
                        LastModified = fi.LastWriteTime,
                        LastWriteUtcTicks = fi.LastWriteTimeUtc.Ticks,
                        SizeBytes = fi.Length
                    });
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("DOC", $"CollectFileHeaders failed dir={dir}", ex);
        }
    }

    private static bool TryGetCachedMetadata(string path, long lastWriteUtcTicks, long sizeBytes, out BitmapSource? cover, out int pageCount)
    {
        lock (MetaCacheSync)
        {
            if (MetaLruCache.TryGetValue(path, out var hit)
                && hit.LastWriteUtcTicks == lastWriteUtcTicks
                && hit.SizeBytes == sizeBytes)
            {
                hit.AccessSeq = ++_metaAccessCounter;
                cover = hit.CoverImage;
                pageCount = hit.PageCount;
                return true;
            }
        }
        cover = null;
        pageCount = 0;
        return false;
    }

    private static (BitmapSource? Cover, int PageCount) ReadQuickMetadataCached(string path, long lastWriteUtcTicks, long sizeBytes)
    {
        lock (MetaCacheSync)
        {
            if (MetaLruCache.TryGetValue(path, out var hit)
                && hit.LastWriteUtcTicks == lastWriteUtcTicks
                && hit.SizeBytes == sizeBytes)
            {
                hit.AccessSeq = ++_metaAccessCounter;
                return (hit.CoverImage, hit.PageCount);
            }
        }

        var (cover, pages) = ReadQuickMetadata(path);

        lock (MetaCacheSync)
        {
            if (MetaLruCache.Count >= MaxMetaCacheEntries && !MetaLruCache.ContainsKey(path))
            {
                string? oldestKey = null;
                long oldestSeq = long.MaxValue;
                foreach (var kv in MetaLruCache)
                {
                    if (kv.Value.AccessSeq < oldestSeq)
                    {
                        oldestSeq = kv.Value.AccessSeq;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey != null) MetaLruCache.Remove(oldestKey);
            }

            MetaLruCache[path] = new CachedOhibMeta
            {
                LastWriteUtcTicks = lastWriteUtcTicks,
                SizeBytes = sizeBytes,
                PageCount = pages,
                CoverImage = cover,
                AccessSeq = ++_metaAccessCounter
            };
        }

        return (cover, pages);
    }

    private static (BitmapSource? Cover, int PageCount) ReadQuickMetadata(string path)
    {
        BitmapSource? cover = null;
        int pages = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            var prev = zip.GetEntry("preview.png");
            if (prev != null)
            {
                using var ps = prev.Open();
                using var mem = new MemoryStream();
                ps.CopyTo(mem);
                mem.Position = 0;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 220;
                bmp.StreamSource = mem;
                bmp.EndInit();
                bmp.Freeze();
                cover = bmp;
            }

            // O(1) fast path: read tiny ~120B meta.json first (avoids parsing multi-MB manifest.json!)
            var metaEntry = zip.GetEntry("meta.json");
            if (metaEntry != null)
            {
                using var ms = metaEntry.Open();
                using var doc = JsonDocument.Parse(ms);
                if (doc.RootElement.TryGetProperty("pageCount", out var pc) && pc.TryGetInt32(out int n))
                {
                    pages = n;
                    return (cover, pages);
                }
            }

            // Backward-compatible fallback for older .ohib files without meta.json
            var manifest = zip.GetEntry("manifest.json");
            if (manifest != null)
            {
                using var ms = manifest.Open();
                using var doc = JsonDocument.Parse(ms);
                if (doc.RootElement.TryGetProperty("pages", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                {
                    pages = pArr.GetArrayLength();
                }
            }
        }
        catch { }
        return (cover, pages);
    }

    private int _cardRenderGeneration;

    private void RenderFilteredCards()
    {
        int renderGen = ++_cardRenderGeneration;
        FilesPanel.Children.Clear();
        IEnumerable<OhibEntryInfo> filtered = _activeFilter switch
        {
            "manual" => _entries.Where(x => !x.IsAutoSave),
            "auto" => _entries.Where(x => x.IsAutoSave),
            _ => _entries
        };
        var items = filtered.ToList();
        CountBadgeText.Text = $"共 {items.Count} 份";
        EmptyStatePanel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        int showCount = Math.Min(items.Count, _visibleCardLimit);
        // Batch first 12 visible cards immediately (<10ms UI), then stagger remaining cards 12/frame so opening 500-file library never drops frames!
        const int batchSize = 12;
        int firstBatch = Math.Min(showCount, batchSize);
        for (int i = 0; i < firstBatch; i++)
        {
            FilesPanel.Children.Add(BuildFileCard(items[i]));
        }

        void AppendMoreButtonIfNeeded()
        {
            if (items.Count <= showCount) return;
            var moreBtn = new Button
            {
                Content = $"加载更多（剩余 {items.Count - showCount} 份）",
                Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                FontWeight = FontWeights.SemiBold,
                Height = 36,
                Padding = new Thickness(18, 4, 18, 4),
                Margin = new Thickness(8, 12, 8, 12)
            };
            moreBtn.Click += (_, _) =>
            {
                _visibleCardLimit += 48;
                RenderFilteredCards();
            };
            FilesPanel.Children.Add(moreBtn);
        }

        if (firstBatch >= showCount)
        {
            AppendMoreButtonIfNeeded();
            return;
        }

        int nextIndex = firstBatch;
        void ScheduleNextBatch()
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
            {
                if (renderGen != _cardRenderGeneration || Visibility != Visibility.Visible) return;
                int end = Math.Min(showCount, nextIndex + batchSize);
                for (int i = nextIndex; i < end; i++)
                {
                    FilesPanel.Children.Add(BuildFileCard(items[i]));
                }
                nextIndex = end;
                if (nextIndex < showCount)
                {
                    ScheduleNextBatch();
                }
                else
                {
                    AppendMoreButtonIfNeeded();
                }
            });
        }
        ScheduleNextBatch();
    }

    private Border BuildFileCard(OhibEntryInfo info)
    {
        var card = new Border
        {
            Width = 226,
            Margin = new Thickness(6),
            CornerRadius = new CornerRadius(11),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1.2),
            ClipToBounds = true,
            Cursor = Cursors.Hand
        };

        card.MouseEnter += (_, _) => card.BorderBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        card.MouseLeave += (_, _) => card.BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240));

        var stack = new StackPanel();

        // 16:9 Cover Thumbnail
        var thumbBox = new Grid
        {
            Height = 118,
            Background = new SolidColorBrush(Color.FromRgb(27, 67, 50)),
            ClipToBounds = true
        };
        if (info.CoverImage != null)
        {
            var img = new Image { Source = info.CoverImage, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.Linear);
            thumbBox.Children.Add(img);
        }
        else
        {
            thumbBox.Children.Add(new TextBlock
            {
                Text = ".ohib 板书",
                Foreground = new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        // Top-Left Auto/Manual Badge
        var badge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(7, 7, 0, 0),
            Padding = new Thickness(6, 2, 6, 2),
            CornerRadius = new CornerRadius(5),
            Background = info.IsAutoSave
                ? new SolidColorBrush(Color.FromArgb(225, 217, 119, 6))
                : new SolidColorBrush(Color.FromArgb(225, 37, 99, 235)),
            Child = new TextBlock
            {
                Text = info.IsAutoSave ? "自动保存" : "手动保存",
                Foreground = Brushes.White,
                FontSize = 9.5,
                FontWeight = FontWeights.SemiBold
            }
        };
        thumbBox.Children.Add(badge);

        // Top-Right Page Count Badge
        if (info.PageCount > 0)
        {
            var pgBadge = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 7, 7, 0),
                Padding = new Thickness(6, 2, 6, 2),
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromArgb(185, 15, 23, 42)),
                Child = new TextBlock
                {
                    Text = $"{info.PageCount} 页",
                    Foreground = Brushes.White,
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold
                }
            };
            thumbBox.Children.Add(pgBadge);
        }
        stack.Children.Add(thumbBox);

        // Card Info Footer
        var footer = new Grid { Margin = new Thickness(9, 7, 7, 7) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        textCol.Children.Add(new TextBlock
        {
            Text = info.FileName,
            Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = info.FilePath
        });
        textCol.Children.Add(new TextBlock
        {
            Text = $"{info.LastModified:MM-dd HH:mm} · {FormatSize(info.SizeBytes)}",
            Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            FontSize = 10,
            Margin = new Thickness(0, 2, 0, 0)
        });
        Grid.SetColumn(textCol, 0);
        footer.Children.Add(textCol);

        var delBtn = new Button
        {
            Style = (Style)Application.Current.FindResource("DangerPillButtonStyle"),
            MinWidth = 26,
            Height = 26,
            Padding = new Thickness(4),
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = "删除此文件",
            Content = new LucideIcon { Kind = "Trash2", Width = 12, Height = 12 }
        };
        delBtn.Click += (_, ev) =>
        {
            ev.Handled = true;
            try
            {
                if (File.Exists(info.FilePath)) File.Delete(info.FilePath);
                RefreshList();
                ToastMessage?.Invoke($"已删除板书：{info.FileName}.ohib");
            }
            catch (Exception ex)
            {
                ToastMessage?.Invoke("删除失败: " + ex.Message);
            }
        };
        Grid.SetColumn(delBtn, 1);
        footer.Children.Add(delBtn);

        stack.Children.Add(footer);
        card.Child = stack;

        card.MouseLeftButtonUp += (_, _) =>
        {
            Close();
            FileSelectedToOpen?.Invoke(info.FilePath);
        };

        return card;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.##} MB";
    }

    private void UpdateFilterButtonStyles()
    {
        Button[] btns = [FilterAllBtn, FilterManualBtn, FilterAutoBtn];
        string[] tags = ["all", "manual", "auto"];
        for (int i = 0; i < btns.Length; i++)
        {
            bool active = tags[i] == _activeFilter;
            btns[i].Background = active ? new SolidColorBrush(Color.FromRgb(235, 243, 255)) : new SolidColorBrush(Color.FromRgb(248, 250, 252));
            btns[i].Foreground = active ? new SolidColorBrush(Color.FromRgb(37, 99, 235)) : new SolidColorBrush(Color.FromRgb(71, 85, 105));
            btns[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void Filter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
        {
            _activeFilter = tag;
            UpdateFilterButtonStyles();
            RenderFilteredCards();
        }
    }

    private void ChangeDir_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择默认板书保存与自动保存目录",
            InitialDirectory = _settings.ResolveSaveDirectory()
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.ExportDirectory = dlg.FolderName;
            _settings.Save();
            SaveDirectoryChanged?.Invoke();
            RefreshList();
            ToastMessage?.Invoke("已更新默认保存目录");
        }
    }

    private void OpenDir_Click(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        try
        {
            string dir = _settings.ResolveSaveDirectory();
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
        }
        catch { }
    }

    private void BrowseExternal_Click(object sender, RoutedEventArgs e)
    {
        Close();
        BrowseExternalRequested?.Invoke();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshList();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Backdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == Backdrop) Close();
    }
}
