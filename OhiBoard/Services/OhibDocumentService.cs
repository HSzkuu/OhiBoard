using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Models;

namespace OhiBoard.Services;

/// <summary>
/// Native OhiBoard board document format (.ohib).
/// Standard ZIP container holding:
///   - manifest.json        : Versioned UTF-8 JSON with all pages, backgrounds, patterns, viewports, and vector strokes (including all 6 Procreate brushes &amp; pressure points)
///   - assets/img_XXXX.png  : Lossless binary PNGs for pasted camera snapshots &amp; inserted images
///   - preview.png          : Optional 320x180 cover thumbnail of page 1
/// </summary>
public static class OhibDocumentService
{
    public const string FileExtension = ".ohib";
    public const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public sealed class OhibWorkspaceConfig
    {
        public string PenColor { get; set; } = "#FFFFFF";
        public string HighlighterColor { get; set; } = "#FACC15";
        public int BrushStyle { get; set; } = (int)Models.BrushStyle.Monoline;
        public double PenThickness { get; set; } = 6.0;
        public double HighlighterThickness { get; set; } = 24.0;
        public double EraserRadius { get; set; } = 16.0;
        public List<string> RecentPenColors { get; set; } = ["#FFFFFF", "#EF4444", "#2563EB"];
    }

    private sealed class OhibManifest
    {
        public string Format { get; set; } = "ohiboard";
        public int FormatVersion { get; set; } = CurrentFormatVersion;
        public string AppVersion { get; set; } = UpdateService.CurrentVersionString;
        public DateTime SavedAt { get; set; } = DateTime.Now;
        public int CurrentPageIndex { get; set; }
        public OhibWorkspaceConfig? Workspace { get; set; }
        public List<OhibPageDto> Pages { get; set; } = new();
    }

    private sealed class OhibPageDto
    {
        public string BackgroundColor { get; set; } = "#FF1B4332";
        public int Pattern { get; set; }
        public double OffsetX { get; set; }
        public double OffsetY { get; set; }
        public double Zoom { get; set; } = 1.0;
        public List<OhibStrokeDto> Strokes { get; set; } = new();
        public List<OhibImageDto> Images { get; set; } = new();
    }

    private sealed class OhibStrokeDto
    {
        public string Color { get; set; } = "#FFFFFFFF";
        public double BaseThickness { get; set; } = 4.5;
        public bool IsHighlighter { get; set; }
        public int ShapeKind { get; set; }
        public int Brush { get; set; } = (int)BrushStyle.Monoline;
        public int TextureSeed { get; set; }
        // Packed flat array [x0, y0, p0, x1, y1, p1, ...] for compact size & fast parsing
        public double[] Points { get; set; } = [];
    }

    private sealed class OhibImageDto
    {
        public string AssetPath { get; set; } = "";
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double RotationDegrees { get; set; }
        public bool IsAboveStrokes { get; set; }
    }

    public static void Save(string filePath, IReadOnlyList<BoardPage> pages, int currentPageIndex, BitmapSource? previewThumbnail = null, OhibWorkspaceConfig? workspaceConfig = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("文件路径不能为空", nameof(filePath));
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmpPath = filePath + ".tmp";
        if (File.Exists(tmpPath)) File.Delete(tmpPath);

        try
        {
            var manifest = new OhibManifest
            {
                CurrentPageIndex = Math.Clamp(currentPageIndex, 0, Math.Max(0, pages.Count - 1)),
                SavedAt = DateTime.Now,
                Workspace = workspaceConfig
            };

            int imgCounter = 0;

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                // Optional cover preview thumbnail (encode via seekable MemoryStream!)
                if (previewThumbnail != null)
                {
                    var prevEntry = zip.CreateEntry("preview.png", CompressionLevel.NoCompression);
                    using var ps = prevEntry.Open();
                    EncodePng(previewThumbnail, ps);
                }

                foreach (var page in pages)
                {
                    var pDto = new OhibPageDto
                    {
                        BackgroundColor = FormatColor(page.BackgroundColor),
                        Pattern = (int)page.Pattern,
                        OffsetX = SafeRound(page.OffsetX, 2),
                        OffsetY = SafeRound(page.OffsetY, 2),
                        Zoom = SafeRound(page.Zoom, 4, fallback: 1.0)
                    };

                    foreach (var img in page.Images)
                    {
                        imgCounter++;
                        string assetName = $"assets/img_{imgCounter:D4}.png";
                        var entry = zip.CreateEntry(assetName, CompressionLevel.NoCompression); // PNG is already compressed!
                        using (var es = entry.Open())
                        {
                            EncodePng(img.Image, es);
                        }

                        pDto.Images.Add(new OhibImageDto
                        {
                            AssetPath = assetName,
                            X = SafeRound(img.X, 2),
                            Y = SafeRound(img.Y, 2),
                            Width = SafeRound(img.Width, 2, fallback: 100),
                            Height = SafeRound(img.Height, 2, fallback: 100),
                            RotationDegrees = SafeRound(img.RotationDegrees, 2),
                            IsAboveStrokes = img.IsAboveStrokes
                        });
                    }

                    foreach (var s in page.Strokes)
                    {
                        if (s.Points.Count == 0) continue;
                        double[] packed = new double[s.Points.Count * 3];
                        for (int i = 0; i < s.Points.Count; i++)
                        {
                            var pt = s.Points[i];
                            packed[i * 3] = SafeRound(pt.X, 2);
                            packed[i * 3 + 1] = SafeRound(pt.Y, 2);
                            packed[i * 3 + 2] = SafeRound(pt.Pressure, 3, fallback: 1.0);
                        }

                        pDto.Strokes.Add(new OhibStrokeDto
                        {
                            Color = FormatColor(s.Color),
                            BaseThickness = SafeRound(s.BaseThickness, 2, fallback: 6.0),
                            IsHighlighter = s.IsHighlighter,
                            ShapeKind = (int)s.ShapeKind,
                            Brush = (int)s.Brush,
                            TextureSeed = s.TextureSeed,
                            Points = packed
                        });
                    }

                    manifest.Pages.Add(pDto);
                }

                var manifestEntry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using (var ms = manifestEntry.Open())
                {
                    JsonSerializer.Serialize(ms, manifest, JsonOpts);
                }
            }

            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    public static (List<BoardPage> Pages, int CurrentPageIndex, OhibWorkspaceConfig? Workspace) Load(string filePath)
    {
        if (!File.Exists(filePath)) throw new FileNotFoundException("找不到指定的 .ohib 白板文件", filePath);

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var manifestEntry = zip.GetEntry("manifest.json")
            ?? throw new InvalidDataException("无效的 .ohib 文件（缺少 manifest.json）");

        OhibManifest manifest;
        using (var ms = manifestEntry.Open())
        {
            manifest = JsonSerializer.Deserialize<OhibManifest>(ms, JsonOpts)
                ?? throw new InvalidDataException("无法解析 .ohib 文件元数据");
        }

        if (!string.Equals(manifest.Format, "ohiboard", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("不是受支持的 OhiBoard 文档格式");
        }

        var pages = new List<BoardPage>();
        foreach (var pDto in manifest.Pages)
        {
            var page = new BoardPage
            {
                BackgroundColor = ParseColor(pDto.BackgroundColor, Color.FromRgb(27, 67, 50)),
                Pattern = Enum.IsDefined(typeof(BackgroundPattern), pDto.Pattern) ? (BackgroundPattern)pDto.Pattern : BackgroundPattern.None,
                OffsetX = pDto.OffsetX,
                OffsetY = pDto.OffsetY,
                Zoom = Math.Clamp(pDto.Zoom <= 0 ? 1.0 : pDto.Zoom, 0.15, 10.0)
            };

            foreach (var imgDto in pDto.Images)
            {
                if (string.IsNullOrWhiteSpace(imgDto.AssetPath)) continue;
                var assetEntry = zip.GetEntry(imgDto.AssetPath);
                if (assetEntry == null) continue;

                using var aes = assetEntry.Open();
                using var mem = new MemoryStream();
                aes.CopyTo(mem);
                mem.Position = 0;

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = mem;
                bmp.EndInit();
                bmp.Freeze();

                page.Images.Add(new BoardImageItem(bmp, imgDto.X, imgDto.Y, imgDto.Width, imgDto.Height)
                {
                    RotationDegrees = imgDto.RotationDegrees,
                    IsAboveStrokes = imgDto.IsAboveStrokes
                });
            }

            foreach (var sDto in pDto.Strokes)
            {
                if (sDto.Points == null || sDto.Points.Length < 3) continue;
                var stroke = new StrokeItem
                {
                    Color = ParseColor(sDto.Color, Colors.White),
                    BaseThickness = Math.Clamp(sDto.BaseThickness, 0.5, 150.0),
                    IsHighlighter = sDto.IsHighlighter,
                    ShapeKind = Enum.IsDefined(typeof(BoardTool), sDto.ShapeKind) ? (BoardTool)sDto.ShapeKind : BoardTool.Pen,
                    Brush = Enum.IsDefined(typeof(BrushStyle), sDto.Brush) ? (BrushStyle)sDto.Brush : BrushStyle.Monoline,
                    TextureSeed = sDto.TextureSeed > 0 ? sDto.TextureSeed : Random.Shared.Next(1, 100000)
                };

                int ptCount = sDto.Points.Length / 3;
                stroke.Points.Capacity = ptCount;
                for (int i = 0; i < ptCount; i++)
                {
                    stroke.Points.Add(new StrokePoint(
                        sDto.Points[i * 3],
                        sDto.Points[i * 3 + 1],
                        (float)sDto.Points[i * 3 + 2]));
                }
                stroke.RecomputeBounds();
                page.Strokes.Add(stroke);
            }

            pages.Add(page);
        }

        if (pages.Count == 0)
        {
            pages.Add(new BoardPage());
        }

        int idx = Math.Clamp(manifest.CurrentPageIndex, 0, pages.Count - 1);
        return (pages, idx, manifest.Workspace);
    }

    private static double SafeRound(double v, int digits, double fallback = 0.0)
        => double.IsFinite(v) ? Math.Round(v, digits) : fallback;

    private static void EncodePng(BitmapSource bmp, Stream dest)
    {
        // WPF's WIC PngBitmapEncoder requires a seekable stream; ZipArchiveEntry streams in
        // ZipArchiveMode.Create are non-seekable and throw NotSupportedException if passed directly!
        using var mem = new MemoryStream();
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        enc.Save(mem);
        dest.Write(mem.GetBuffer(), 0, (int)mem.Length);
    }

    private static string FormatColor(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";

    private static Color ParseColor(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
                return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch { }
        return fallback;
    }
}
