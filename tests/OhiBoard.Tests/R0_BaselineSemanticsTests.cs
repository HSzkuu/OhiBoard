using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Controls;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Plugins;
using OhiBoard.Services;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R0_BaselineSemanticsTests
{
    [Fact]
    public async Task OhibMultiPageRoundTrip_PreservesGeometryPressureSeedsLayersViewportAndRenderOrder()
    {
        await Task.Run(() => StaRunner.Run(() =>
        {
            var pages = SyntheticFixtureFactory.CreateMultiPageSample();
            var cfg = SyntheticFixtureFactory.CreateSampleWorkspaceConfig();
            string tempDir = SyntheticFixtureFactory.CreateTempDirectory("ohib_rt");
            try
            {
                string filePath = Path.Combine(tempDir, "sample.ohib");
                var snap = OhibDocumentService.CaptureSnapshot(pages, currentPageIndex: 1, explicitPreviewThumbnail: null, cfg, documentRevision: 7);
                OhibDocumentService.SaveSnapshotAsync(filePath, snap).GetAwaiter().GetResult();

                // Also persist baseline fixture once into source tree Fixtures if absent (read-only regression fixture)
                string repoFixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Fixtures", "baseline_61dea89.ohib"));
                if (!File.Exists(repoFixture) && Directory.Exists(Path.GetDirectoryName(repoFixture)))
                {
                    File.Copy(filePath, repoFixture, overwrite: false);
                }

                var loaded = OhibDocumentService.Load(filePath);
                Assert.Equal(3, loaded.Pages.Count);
                Assert.Equal(1, loaded.CurrentPageIndex);
                Assert.NotNull(loaded.Workspace);
                Assert.Equal(cfg.PenColor, loaded.Workspace!.PenColor);
                Assert.Equal(cfg.BrushStyle, loaded.Workspace.BrushStyle);
                Assert.Equal(cfg.PenThickness, loaded.Workspace.PenThickness, precision: 2);

                // Page 1 assertions
                var lp1 = loaded.Pages[0];
                Assert.Equal(Color.FromRgb(27, 67, 50), lp1.BackgroundColor);
                Assert.Equal(BackgroundPattern.Grid, lp1.Pattern);
                Assert.Equal(1.35, lp1.Zoom, precision: 2);
                Assert.Equal(-142.5, lp1.OffsetX, precision: 1);
                Assert.Equal(88.25, lp1.OffsetY, precision: 1);

                // Strokes MUST be ordered by original RenderOrder: 5 (Chalk), 10 (BrushPen), 15 (Pencil), 20 (Highlighter)
                Assert.Equal(4, lp1.Strokes.Count);
                Assert.Equal(BrushStyle.Chalk, lp1.Strokes[0].Brush);
                Assert.Equal(77889, lp1.Strokes[0].TextureSeed);
                Assert.Equal(BrushStyle.BrushPen, lp1.Strokes[1].Brush);
                Assert.Equal(42421, lp1.Strokes[1].TextureSeed);
                Assert.Equal(20, lp1.Strokes[1].Points.Count);
                Assert.Equal(0.45f, lp1.Strokes[1].Points[0].Pressure, precision: 2);
                Assert.Equal(BrushStyle.Pencil, lp1.Strokes[2].Brush);
                Assert.True(lp1.Strokes[3].IsHighlighter);
                Assert.Equal(115, lp1.Strokes[3].Color.A);

                // Monotonic restored RenderOrder
                for (int i = 1; i < lp1.Strokes.Count; i++)
                    Assert.True(lp1.Strokes[i].RenderOrder > lp1.Strokes[i - 1].RenderOrder);

                // Rotated images & above/below ink layers
                Assert.Equal(2, lp1.Images.Count);
                Assert.False(lp1.Images[0].IsAboveStrokes);
                Assert.Equal(23.5, lp1.Images[0].RotationDegrees, precision: 2);
                Assert.True(lp1.Images[1].IsAboveStrokes);
                Assert.Equal(197.25, lp1.Images[1].RotationDegrees, precision: 2);

                // Page 2 & 3
                Assert.Equal(BackgroundPattern.FourLine, loaded.Pages[1].Pattern);
                Assert.Equal(BoardTool.Arrow, loaded.Pages[1].Strokes[0].ShapeKind);
                Assert.Equal(BrushStyle.Dashed, loaded.Pages[1].Strokes[1].Brush);
                Assert.Equal(BackgroundPattern.MiGrid, loaded.Pages[2].Pattern);
                Assert.Empty(loaded.Pages[2].Strokes);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }));
    }

    [Fact]
    public void Baseline61dea89_SamplePluginDll_BinaryCompatibilityLoadAndInvoke()
    {
        StaRunner.Run(() =>
        {
            string fixtureDll = Path.Combine(AppContext.BaseDirectory, "Fixtures", "BaselineSamplePlugin", "OhiBoard.SamplePlugin.dll");
            Assert.True(File.Exists(fixtureDll), $"Missing baseline plugin DLL at {fixtureDll}");

            // Load untouched 61dea89-compiled plugin DLL via isolated collectible ALC just like PluginManager does!
            var alc = new PluginLoadContext(fixtureDll);
            try
            {
                Assembly asm = alc.LoadFromAssemblyPath(fixtureDll);
                Type? pluginType = asm.GetTypes().FirstOrDefault(t => !t.IsAbstract && !t.IsInterface && typeof(IOhiBoardPlugin).IsAssignableFrom(t));
                Assert.NotNull(pluginType);

                var plugin = (IOhiBoardPlugin)Activator.CreateInstance(pluginType!)!;
                Assert.False(string.IsNullOrWhiteSpace(plugin.Id));
                Assert.False(string.IsNullOrWhiteSpace(plugin.Name));

                int addedPages = 0;
                int registeredTools = 0;
                int registeredDock = 0;
                int registeredHud = 0;
                int registeredSettings = 0;
                int registeredCmds = 0;

                string tempData = SyntheticFixtureFactory.CreateTempDirectory("plugin_abi");
                try
                {
                    var page = new BoardPage();
                    var ctx = new FakePluginContext(
                        pluginDir: Path.GetDirectoryName(fixtureDll)!,
                        configDir: tempData,
                        page: page,
                        onAddPage: () => addedPages++,
                        onTool: () => registeredTools++,
                        onDock: () => registeredDock++,
                        onHud: () => registeredHud++,
                        onSettings: () => registeredSettings++,
                        onCommand: () => registeredCmds++);

                    plugin.OnLoad(ctx);
                    Assert.True(registeredTools + registeredDock + registeredHud + registeredSettings + registeredCmds > 0,
                        "Baseline SamplePlugin should register at least one extension point on OnLoad");
                    plugin.OnUnload();
                }
                finally
                {
                    try { Directory.Delete(tempData, recursive: true); } catch { }
                }
            }
            finally
            {
                alc.Unload();
            }
        });
    }

    [Fact]
    public void RenderTelemetry_DisabledIsNoOp_EnabledRecordsAndExportsCsv()
    {
        RenderTelemetry.SetEnabled(false);
        RenderTelemetry.Reset();

        var ev = RenderTelemetryEvent.Create(RenderTelemetryKind.D2DPresent, inputId: 1, strokeId: 2, frameId: 3);
        ev.PresentMs = 1.25;
        RenderTelemetry.Record(in ev);
        Assert.Empty(RenderTelemetry.SnapshotEvents());

        RenderTelemetry.SetEnabled(true, resetOnEnable: true);
        RenderTelemetry.Record(in ev);
        RenderTelemetry.NotifyFullRebuild(drawnStrokes: 10, updatedPixels: 1000);
        var sum = RenderTelemetry.BuildSummary();
        Assert.Equal(2, sum.RecordedEvents);
        Assert.Equal(1, sum.FullRebuildCount);
        Assert.Equal(1.25, sum.PresentP50Ms, precision: 2);

        string tempDir = SyntheticFixtureFactory.CreateTempDirectory("telemetry_csv");
        try
        {
            string csv = Path.Combine(tempDir, "telemetry.csv");
            RenderTelemetry.ExportCsv(csv);
            string[] lines = File.ReadAllLines(csv);
            Assert.True(lines.Length >= 3);
            Assert.StartsWith("t_ms,kind,input_id", lines[0]);
        }
        finally
        {
            RenderTelemetry.SetEnabled(false);
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BoundaryPointCounts_24To512_NormalPenUpTriggersZeroFullRebuilds()
    {
        StaRunner.Run(() =>
        {
            var canvas = new InfiniteBoardCanvas { Width = 1280, Height = 720, MicroStabilizerLevel = 0 };
            canvas.Measure(new Size(1280, 720));
            canvas.Arrange(new Rect(0, 0, 1280, 720));
            canvas.SetInkRenderBackend("Wpf");
            canvas.TestFlushRenderNow();

            int[] counts = [24, 34, 44, 45, 64, 96, 128, 192, 256, 257, 512];
            RenderTelemetry.SetEnabled(true, resetOnEnable: true);
            try
            {
                foreach (int target in counts)
                {
                    int before = canvas.Page.Strokes.Count;
                    double x = 60, y = 80;
                    canvas.TestBeginToolStroke(BoardTool.Pen, new Point(x, y), Colors.White, BrushStyle.BrushPen, 6.0);
                    int guard = 0;
                    while (canvas.TestCurrentLivePointCount < target && guard++ < target * 4)
                    {
                        x += 4.5;
                        if (x > 1200) { x = 60; y += 20; }
                        canvas.TestMoveStroke(new Point(x, y));
                        if (canvas.TestCurrentLivePointCount % 45 == 0) canvas.TestForceLiveFlushNow();
                    }
                    canvas.TestForceLiveFlushNow();
                    Assert.Equal(target, canvas.TestCurrentLivePointCount);
                    canvas.TestEndStroke();
                    canvas.TestFlushRenderNow();
                    Assert.Equal(before + 1, canvas.Page.Strokes.Count);
                }
                Assert.Equal(0, RenderTelemetry.FullRebuildCount);
            }
            finally
            {
                RenderTelemetry.SetEnabled(false);
            }
        });
    }

    private sealed class FakePluginContext : IOhiBoardPluginContext, IBoardService, ICameraService, IUiExtensionService, IClassIslandInfoService, IHardwareProfileService, IPluginStorageService
    {
        private readonly BoardPage _page;
        private readonly Action _onAddPage, _onTool, _onDock, _onHud, _onSettings, _onCommand;

        public FakePluginContext(string pluginDir, string configDir, BoardPage page,
            Action onAddPage, Action onTool, Action onDock, Action onHud, Action onSettings, Action onCommand)
        {
            PluginDirectory = pluginDir;
            ConfigDirectory = configDir;
            DataDirectory = configDir;
            _page = page;
            _onAddPage = onAddPage; _onTool = onTool; _onDock = onDock;
            _onHud = onHud; _onSettings = onSettings; _onCommand = onCommand;
        }

        public string AppVersion => "1.14.00-20261230";
        public string ApiVersion => "2.0.0";
        public string PluginDirectory { get; }
        public string ConfigDirectory { get; }
        public string DataDirectory { get; }
        public IBoardService Board => this;
        public ICameraService Camera => this;
        public IUiExtensionService Ui => this;
        public IClassIslandInfoService ClassIsland => this;
        public IHardwareProfileService Hardware => this;
        public IPluginStorageService Storage => this;

        public int CurrentPageIndex => 0;
        public int PageCount => 1;
        public BoardPage CurrentPage => _page;
        public BoardTool CurrentTool { get; set; } = BoardTool.Pen;
        public Color PenColor { get; set; } = Colors.White;
        public Color HighlighterColor { get; set; } = Colors.Yellow;
        public BrushStyle PenBrush { get; set; } = BrushStyle.Monoline;
        public double PenThickness { get; set; } = 6;
        public double HighlighterThickness { get; set; } = 24;
        public double EraserRadius { get; set; } = 16;

        public bool IsVisible => false;
        public bool IsDocked => false;
        public ClassIslandSnapshot LatestSnapshot => new(false, "", global::ClassIsland.Shared.Enums.TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0);
        public SystemHardwareProfile Profile => SystemPerformanceProfiler.Current;
        public HardwareTuningPlan ActiveTuning => SystemPerformanceProfiler.Current.AutoTuning;

#pragma warning disable CS0067
        public event Action<int>? PageChanged;
        public event Action<bool>? CameraVisibilityChanged;
        public event Action<BoardTool>? ToolChanged;
        public event Action? BoardContentChanged;
        public event Action<ClassIslandSnapshot>? ClassIslandSnapshotChanged;
        public event Action<ClassIslandSnapshot>? SnapshotUpdated;
#pragma warning restore CS0067

        public void SwitchToPage(int index) => PageChanged?.Invoke(index);
        public void AddPage() => _onAddPage();
        public void ClearCurrentPage() => _page.Strokes.Clear();
        public void Undo() { }
        public void Redo() { }
        public void ResetView() { }
        public void SetBackground(Color color, BackgroundPattern? pattern = null) => _page.BackgroundColor = color;
        public void AddStroke(StrokeItem stroke) { _page.Strokes.Add(stroke); BoardContentChanged?.Invoke(); }
        public void PasteImage(BitmapSource image) { }
        public RenderTargetBitmap RenderCurrentPage(bool exportAllContent = false) => new(64, 64, 96, 96, PixelFormats.Pbgra32);
        public void SaveCurrentBoard() { }
        public void SetVisible(bool visible) => CameraVisibilityChanged?.Invoke(visible);
        public void ToggleDockMode() { }
        public BitmapSource? GetCurrentFrame() => null;
        public void TriggerAutoFitPaper() { }
        public void TriggerRotate90() { }
        public void TriggerSnapshot() { }
        public void RegisterToolTile(PluginToolRegistration tile) => _onTool();
        public void RegisterDockButton(PluginDockButtonRegistration button) => _onDock();
        public void RegisterHudWidget(PluginHudRegistration widget) => _onHud();
        public void RegisterSettingsPage(PluginSettingsPageRegistration page) => _onSettings();
        public void AddOverlayWidget(UIElement element) { }
        public void RemoveOverlayWidget(UIElement element) { }
        public void RegisterShortcut(System.Windows.Input.Key key, System.Windows.Input.ModifierKeys modifiers, Action handler) { }
        public void RegisterCommand(string commandId, Action<object?> handler) => _onCommand();
        public bool InvokeCommand(string commandId, object? parameter = null) => false;
        public void ShowToast(string message) { }
        public void PasteImageToBoard(BitmapSource image) { }
        public void SetCameraVisible(bool visible) => SetVisible(visible);
        public PluginBoardInfo GetBoardInfo() => new() { CurrentPageIndex = 0, PageCount = 1 };
        public DateTime GetExactLocalTime() => DateTime.Now;
        public T LoadConfig<T>(string fileName = "config.json") where T : new() => new();
        public void SaveConfig<T>(T data, string fileName = "config.json") { }
        public void LogInfo(string message) { }
        public void LogError(string message, Exception? ex = null) { }
    }
}
