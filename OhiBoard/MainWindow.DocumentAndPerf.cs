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

public partial class MainWindow
{
    #region Teaching Tools, Export & Window Lifecycle

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        ClosePopovers();
        SettingsModal.Open(_settings, _ciBridge.Latest, _pluginManager);
    }

    private void ApplyAllSettingsLive()
    {
        OhiBoardDebugLogger.Configure(_settings);
        OhiBoardPerfMonitor.LightweightSamplingEnabled = true;
        OhiBoardPerfMonitor.SetEnabled(_settings.DebugShowPerfHud || _settings.EnableDebugLogging);
        var tuning = _perfScheduler.ApplyDegradation(SystemPerformanceProfiler.ResolveTuningPlan(_settings));
        BoardCanvas.SetInkRenderBackend(_settings.InkRenderBackend);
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
            AttachFrameSamplerHook();
            RefreshPerfHudText();
        }
        else if (!enabled && _fpsHookAttached && _hudShowingIdle)
        {
            DetachFrameSamplerHook();
        }
    }

    private void AttachFrameSamplerHook()
    {
        if (_fpsHookAttached) return;
        _fpsRenderFrames = 0;
        _fpsWindowStartTicks = Stopwatch.GetTimestamp();
        _fpsLastFrameTicks = _fpsWindowStartTicks;
        _lastHudRenderingTime = TimeSpan.MinValue;
        _measuredRenderFps = 0;
        _measuredFrameMs = 0;
        _hudShowingIdle = !_settings.DebugShowPerfHud ? false : true;
        CompositionTarget.Rendering += OnPerfHudCompositionRendering;
        _fpsHookAttached = true;
    }

    private void DetachFrameSamplerHook()
    {
        if (!_fpsHookAttached) return;
        CompositionTarget.Rendering -= OnPerfHudCompositionRendering;
        _fpsHookAttached = false;
    }

    /// <summary>
    /// On-demand active frame sampling: attaches CompositionTarget.Rendering ONLY during active writing,
    /// panning, camera streaming, or transitions so RuntimePerformanceScheduler works by default even with
    /// Debug HUD OFF, then automatically detaches after 1.2s of inactivity for 0% idle CPU overhead!
    /// </summary>
    private void EnsureLightweightFrameSamplerAttached()
    {
        if (_fpsHookAttached || _realStressRunning || _isExitFlushInProgress || _isExitFlushComplete) return;
        if (!OhiBoardPerfMonitor.LightweightSamplingEnabled && !_settings.DebugShowPerfHud) return;
        AttachFrameSamplerHook();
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
        // Deduplicate multiple WPF CompositionTarget.Rendering callbacks within the same rendering tick
        if (e is RenderingEventArgs rea)
        {
            if (rea.RenderingTime == _lastHudRenderingTime) return;
            _lastHudRenderingTime = rea.RenderingTime;
        }

        long now = Stopwatch.GetTimestamp();
        var activeCanvas = _cameraVisible ? CameraStage.CamInkCanvas : BoardCanvas;
        bool isActivelyRendering = _cameraVisible
            || now < _transitionActiveUntilTicks
            || activeCanvas.IsActivelyWriting
            || (now - activeCanvas.LastActivityTicks) * 1000.0 / Stopwatch.Frequency < 1000.0;

        if (isActivelyRendering)
        {
            if (_hudShowingIdle)
            {
                _hudShowingIdle = false;
                _fpsRenderFrames = 0;
                _fpsWindowStartTicks = now;
                _fpsLastFrameTicks = now;
            }
            else
            {
                _fpsRenderFrames++;
                if (_fpsLastFrameTicks > 0)
                {
                    double frameMs = (now - _fpsLastFrameTicks) * 1000.0 / Stopwatch.Frequency;
                    if (frameMs > 0.1 && frameMs < 10000.0)
                    {
                        OhiBoardPerfMonitor.RecordFrameTime(frameMs, SystemPerformanceProfiler.ActiveDisplay.FrameBudgetMs);
                    }
                }
                _fpsLastFrameTicks = now;
            }
        }
        else
        {
            // When Debug HUD is OFF, detach immediately on idle so idle whiteboard CPU stays < 1% (0 VSync wakeups)!
            if (!_settings.DebugShowPerfHud)
            {
                _hudShowingIdle = true;
                DetachFrameSamplerHook();
                return;
            }
            if (!_hudShowingIdle)
            {
                _hudShowingIdle = true;
                _fpsRenderFrames = 0;
                _measuredRenderFps = 0;
                _measuredFrameMs = 0;
                _fpsWindowStartTicks = now;
                RefreshPerfHudText();
                return;
            }
            // Refresh idle HUD memory/GC slowly once per 1.5s without recording fake 60Hz wobble frames
            double idleSec = (now - _fpsWindowStartTicks) / (double)Stopwatch.Frequency;
            if (idleSec >= 1.5)
            {
                _fpsWindowStartTicks = now;
                RefreshPerfHudText();
            }
            return;
        }

        if (!_settings.DebugShowPerfHud) return;

        // Short 200ms active sampling window so 220ms 144Hz transitions & 150ms smooth zooms report true native FPS!
        double sec = (now - _fpsWindowStartTicks) / (double)Stopwatch.Frequency;
        if (sec >= 0.20)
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
        var disp = SystemPerformanceProfiler.ActiveDisplay;
        string hzLabel = disp.RefreshRateLabel;
        double memMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
        string fpsPart;
        if (_hudShowingIdle && !_cameraVisible)
        {
            fpsPart = $"静止省电 · {hzLabel} VSync 就绪";
        }
        else if (_measuredRenderFps > 0.5)
        {
            fpsPart = $"{_measuredRenderFps:0} FPS/{hzLabel} VSync ({_measuredFrameMs:0.0}ms)";
        }
        else
        {
            fpsPart = $"-- FPS/{hzLabel} VSync";
        }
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
            HighResFramePacer.UpdateDisplayRefreshRate(disp.ExactHz);
            var tuning = _perfScheduler.ApplyDegradation(SystemPerformanceProfiler.ResolveTuningPlan(_settings));
            BoardCanvas.ApplyHardwareTuning(tuning);
            CameraStage.ApplyHardwareTuning(tuning);
            OhiBoardDebugLogger.Log("DISPLAY", $"ActiveMonitor updated: {disp.ShortLabel} | liveFlush={tuning.LiveInkFlushIntervalMs:0.##}ms");
            RefreshPerfHudText();
        }
    }

    private void EvaluateRuntimePerformanceScheduler()
    {
        if (!OhiBoardPerfMonitor.LightweightSamplingEnabled || _realStressRunning) return;
        var win = OhiBoardPerfMonitor.ConsumeSchedulerWindow();
        if (win.FrameCount < 8 && win.LiveFlushCount < 5) return;

        double exactHz = SystemPerformanceProfiler.ActiveDisplay.ExactHz;
        if (_perfScheduler.EvaluateWindow(win.FrameP95Ms, win.LiveFlushP95Ms, exactHz, win.DroppedFrameRatio, win.FrameCount))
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
        if (_stressIsolatingAutoSave) return;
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
        if (_stressIsolatingAutoSave || _isExitFlushInProgress || _isExitFlushComplete) return;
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

    private async Task CompleteExitSaveAndCloseAsync()
    {
        bool acquired = false;
        try
        {
            // Non-blocking async wait on UI thread -> any in-flight TriggerAutoSaveAsync continuation completes
            // immediately with ZERO WPF SynchronizationContext deadlock!
            acquired = await _saveGate.WaitAsync(TimeSpan.FromSeconds(6));
            if (acquired && _settings.AutoSaveEnabled && _pages.Count > 0 &&
                _documentRevision != _lastAutoSavedRevision && HasAnyDocumentContent())
            {
                string autoDir = _settings.ResolveAutoSaveDirectory();
                string target = Path.Combine(autoDir, _sessionAutoSaveFileName);
                int maxKeep = Math.Clamp(_settings.AutoSaveMaxKeep, 5, 200);
                long rev = _documentRevision;
                var snapshot = OhibDocumentService.CaptureSnapshot(
                    _pages,
                    _currentPageIndex,
                    explicitPreviewThumbnail: null,
                    workspaceConfig: BuildCurrentWorkspaceConfig(),
                    documentRevision: rev);
                await OhibDocumentService.SaveSnapshotAsync(target, snapshot);
                await Task.Run(() => PruneOldAutoSaves(autoDir, maxKeep));
                _lastAutoSavedRevision = Math.Max(_lastAutoSavedRevision, rev);
                OhiBoardDebugLogger.Log("AUTOSAVE", $"Exit async flush OK rev={rev} strokes={snapshot.TotalStrokes}");
            }
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("AUTOSAVE", "CompleteExitSaveAndCloseAsync failed", ex);
        }
        finally
        {
            if (acquired) _saveGate.Release();
            _isExitFlushComplete = true;
            _isExitFlushInProgress = false;
            try { Close(); } catch { }
        }
    }

    private void RestoreRealWorkspaceFromStressBackupIfNeeded()
    {
        if (!_stressIsolatingAutoSave && _stressSavedPagesBackup == null) return;
        try { _realStressCts?.Cancel(); } catch { }
        if (_stressSavedPagesBackup != null)
        {
            _pages.Clear();
            _pages.AddRange(_stressSavedPagesBackup);
            if (_pages.Count == 0) _pages.Add(new BoardPage());
            _currentPageIndex = Math.Clamp(_stressSavedPageIndexBackup, 0, _pages.Count - 1);
            _documentRevision = _stressSavedDocRevBackup;
            _lastAutoSavedRevision = _stressSavedAutoRevBackup;
            _currentDocumentPath = _stressSavedDocPathBackup;
            _stressSavedPagesBackup = null;
        }
        _stressIsolatingAutoSave = false;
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
        // If closing mid-stress-test, cancel & restore teacher's real workspace BEFORE any exit auto-save!
        if (_realStressRunning || _stressIsolatingAutoSave)
        {
            RestoreRealWorkspaceFromStressBackupIfNeeded();
        }

        if (!_isExitFlushComplete)
        {
            bool hasInFlightSave = _saveGate.CurrentCount == 0;
            bool hasUnsavedEdits = _settings.AutoSaveEnabled
                && _pages.Count > 0
                && _documentRevision != _lastAutoSavedRevision
                && HasAnyDocumentContent();

            if (hasInFlightSave || hasUnsavedEdits)
            {
                e.Cancel = true;
                if (_isExitFlushInProgress) return;
                _isExitFlushInProgress = true;
                _autoSaveTimer.Stop();
                _autoSaveRetryTimer.Stop();
                _clockTimer.Stop();
                DetachFrameSamplerHook();
                // Hide window immediately so closing feels instant while async flush finishes cleanly
                try { Visibility = Visibility.Hidden; } catch { }
                _ = CompleteExitSaveAndCloseAsync();
                return;
            }
            _isExitFlushComplete = true;
        }

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnSystemDisplaySettingsChanged;
        _autoSaveTimer.Stop();
        _autoSaveRetryTimer.Stop();
        _clockTimer.Stop();
        _pluginManager.Dispose();
        _settings.Save();
        OhiBoardDebugLogger.Log("SHUTDOWN", "OhiBoard closing cleanly.");
        DetachFrameSamplerHook();
        try { _fullscreenReassertCts?.Cancel(); _fullscreenReassertCts?.Dispose(); } catch { }
        HighResFramePacer.Shutdown();
        OhiBoardDebugLogger.FlushAndStop();
        if (!_silentUpdateLaunched && !string.IsNullOrEmpty(_pendingSilentUpdatePath))
        {
            UpdateService.LaunchSilentUpdateHandoff(_pendingSilentUpdatePath, _pendingSilentUpdateEdition, relaunchAfter: false, out _);
            _silentUpdateLaunched = true;
        }
        _ciBridge.Dispose();
        _uvcMonitor.Dispose();
        BoardCanvas.DisposeGpuResources();
        CameraStage.Dispose();
        OnnxDocumentVisionEngine.Dispose();
        NativeGpuContext.Instance.Dispose();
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
