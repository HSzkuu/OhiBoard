using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public partial class CameraStageControl
{
    private async void RefreshDevices(bool autoStart)
    {
        (bool isLatest, List<CameraDeviceDescriptor> scanned) res;
        try
        {
            res = await _cameraSession.EnumerateDevicesAsync();
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("CAMERA", "Async EnumerateDevices failed", ex);
            return;
        }
        if (!res.isLatest) return;

        _suppressSelection = true;
        _devices = res.scanned;
        CameraCombo.ItemsSource = _devices;

        if (_devices.Count == 0)
        {
            // Keep synthetic test preview visible if active during benchmark
            if (VideoImage?.Source == null)
            {
                StatusOverlay.Visibility = Visibility.Visible;
                StatusText.Text = "未检测到可用摄像头/展台，请检查 USB 连接";
            }
            _suppressSelection = false;
            return;
        }

        int idx = 0;
        if (!string.IsNullOrWhiteSpace(Settings.PreferredCameraName))
        {
            int savedIdx = _devices.FindIndex(d => d.FriendlyName.Equals(Settings.PreferredCameraName, StringComparison.OrdinalIgnoreCase));
            if (savedIdx >= 0) idx = savedIdx;
        }
        else
        {
            int realIdx = _devices.FindIndex(d => !d.FriendlyName.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                                                  !d.FriendlyName.Contains("OBS", StringComparison.OrdinalIgnoreCase));
            if (realIdx >= 0) idx = realIdx;
        }

        CameraCombo.SelectedIndex = idx;
        _suppressSelection = false;

        if (autoStart && _cameraSession.StageVisible)
        {
            StartSelectedCamera(_devices[idx]);
        }
    }

    private async void StartSelectedCamera(CameraDeviceDescriptor dev, int? reqW = null, int? reqH = null, bool allowAutoRefine = true)
    {
        StatusOverlay.Visibility = Visibility.Visible;
        StatusText.Text = $"正在切换 {dev.FriendlyName} ...";
        _cameraSession.IsFrozen = false;
        FreezeBtn.IsChecked = false;
        FreezeBadge.Visibility = Visibility.Collapsed;

        bool usingAutoRes = !reqW.HasValue && !reqH.HasValue && Settings.AutoSelectCameraResolution;
        var hwProfile = SystemPerformanceProfiler.Current;
        var tuningPlan = SystemPerformanceProfiler.ResolveTuningPlan(Settings);
        _activeTuning = tuningPlan;
        _cameraSession.SetTuning(tuningPlan);
        int w = reqW ?? (usingAutoRes ? tuningPlan.RecommendedCamWidth : Settings.PreferredCameraWidth);
        int h = reqH ?? (usingAutoRes ? tuningPlan.RecommendedCamHeight : Settings.PreferredCameraHeight);

        var startRes = await _cameraSession.StartAsync(dev, w, h, tuningPlan.EnableCameraHardwareMft);
        if (startRes.SupersededOrCancelled) return;

        if (!startRes.Succeeded)
        {
            StatusOverlay.Visibility = Visibility.Visible;
            return;
        }

        _resolutions = startRes.Resolutions;

        // Hardware-adaptive resolution refinement: if the negotiated mode is suboptimal for this PC's tier,
        // automatically switch once to the best smooth 4:3 mode within the machine's performance budget!
        if (usingAutoRes && allowAutoRefine && _resolutions.Count > 1)
        {
            var optimal = SystemPerformanceProfiler.PickBestResolution(_resolutions, Settings.PerformanceMode);
            if (optimal != null && (optimal.Width != startRes.Width || optimal.Height != startRes.Height))
            {
                StartSelectedCamera(dev, optimal.Width, optimal.Height, allowAutoRefine: false);
                return;
            }
        }

        Settings.PreferredCameraName = dev.FriendlyName;
        if (!Settings.AutoSelectCameraResolution)
        {
            Settings.PreferredCameraWidth = startRes.Width;
            Settings.PreferredCameraHeight = startRes.Height;
        }
        Settings.SaveDebounced();
        OhiBoardDebugLogger.LogCamera($"CameraStarted dev='{dev.FriendlyName}' req={w}x{h} actual={startRes.Width}x{startRes.Height} fmt={startRes.FormatName} hwMft={startRes.UsingHardwareGpu} autoRes={Settings.AutoSelectCameraResolution}");
        StatusOverlay.Visibility = Visibility.Visible;
        string modeHint = Settings.AutoSelectCameraResolution ? $" · {hwProfile.TierLabel}" : "";
        StatusText.Text = $"已连接 {dev.FriendlyName} ({startRes.Width}×{startRes.Height} {startRes.FormatName}{modeHint})，等待视频画面...";
        FpsLabel.Text = $"{startRes.Width}×{startRes.Height}{modeHint}";

        _suppressSelection = true;
        ResCombo.ItemsSource = _resolutions;
        int resIdx = _resolutions.FindIndex(r => r.Width == startRes.Width && r.Height == startRes.Height);
        if (resIdx >= 0) ResCombo.SelectedIndex = resIdx;
        _suppressSelection = false;

        LoadHardwareProps(applyStartupDefaults: true);
    }

    private void OnSessionLatestFrameAvailable()
    {
        // Event-driven UI present (zero idle CompositionTarget.Rendering spin!)
        if (Interlocked.CompareExchange(ref _renderQueued, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, PresentLatestFrame);
        }
    }

    private void StartPostFocusAutoFitWatcher()
    {
        StopPostFocusWatcher();
        _focusWatchStartTicks = Stopwatch.GetTimestamp();
        _focusPeakSharpness = 0;
        _focusStableTicks = 0;
        _cameraSession.FocusWatcherActive = true;
        long capturedDevGen = _cameraSession.CurrentGeneration;

        _focusWatchTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _focusWatchTimer.Tick += (_, _) =>
        {
            if (!_cameraSession.StageVisible || _cameraSession.IsFrozen || capturedDevGen != _cameraSession.CurrentGeneration)
            {
                StopPostFocusWatcher();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (now - _focusWatchStartTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec > 10.0)
            {
                StopPostFocusWatcher();
                return;
            }

            // Wait for initial camera AE/AF warm-up AND scene stability (no hand moving paper)
            double stillSec = (now - _cameraSession.LastMotionTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec < 0.7 || stillSec < 0.35) return;

            // Phase 5.3: Defer paper-vision while teacher is actively writing; avoid overlapping jobs
            if (CamInkCanvas.IsActivelyWriting) return;
            if (Interlocked.CompareExchange(ref _visionBusy, 1, 0) != 0) return;

            if (!_cameraSession.TryRentReadOnlyFrameCopy(out var copy) || copy == null)
            {
                Interlocked.Exchange(ref _visionBusy, 0);
                return;
            }

            double vw = Math.Max(320, VideoStageHost.ActualWidth);
            double vh = Math.Max(240, VideoStageHost.ActualHeight);
            double curRot = _rotation;
            bool curMirror = _mirrorH;
            int gridW = _activeTuning.PaperDetectorGridWidth;
            var cts = _visionCts;
            var ct = cts?.Token ?? CancellationToken.None;

            _ = Task.Run(() =>
            {
                try
                {
                    using (copy)
                    {
                        if (ct.IsCancellationRequested || capturedDevGen != _cameraSession.CurrentGeneration) return;
                        double sharpness = PaperAutoFitDetector.ComputeFocusSharpness(copy.Buffer, copy.Width, copy.Height, copy.Stride);
                        if (ct.IsCancellationRequested) return;

                        if (sharpness > _focusPeakSharpness * 1.05)
                        {
                            _focusPeakSharpness = sharpness;
                            _focusStableTicks = 0;
                            return;
                        }

                        if (sharpness >= _focusPeakSharpness * 0.88 && sharpness > 10.0)
                        {
                            _focusStableTicks++;
                        }
                        else
                        {
                            _focusStableTicks = 0;
                            _focusPeakSharpness = sharpness;
                            return;
                        }

                        if (_focusStableTicks < 3 || ct.IsCancellationRequested) return;

                        var res = PaperAutoFitDetector.DetectAndComputeTransform(
                            copy.Buffer, copy.Width, copy.Height, copy.Stride, vw, vh, curRot, curMirror, gridW);

                        if (!ct.IsCancellationRequested && capturedDevGen == _cameraSession.CurrentGeneration && res.Success && res.IsWholePaper)
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (!_cameraSession.FocusWatcherActive || !_cameraSession.StageVisible || _cameraSession.IsFrozen || capturedDevGen != _cameraSession.CurrentGeneration) return;
                                StopPostFocusWatcher();
                                ResetTouchGestureState();
                                _rotation = NormalizeAngle(res.RotationDeg);
                                _zoom = res.Zoom;
                                _panX = res.PanX;
                                _panY = res.PanY;
                                ApplyTransform();
                                ToastMessage?.Invoke($"对焦完成，已识别纸张并满屏适配：旋转 {_rotation:0.#}° · 缩放 {_zoom * 100:0}%");
                            });
                        }
                    }
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _visionBusy, 0);
                }
            }, ct);
        };
        _visionCts?.Cancel();
        _visionCts?.Dispose();
        _visionCts = new CancellationTokenSource();
        _focusWatchTimer.Start();
    }

    private void StopPostFocusWatcher()
    {
        _cameraSession.FocusWatcherActive = false;
        try { _visionCts?.Cancel(); _visionCts?.Dispose(); } catch { }
        _visionCts = null;
        if (_focusWatchTimer != null)
        {
            _focusWatchTimer.Stop();
            _focusWatchTimer = null;
        }
    }

    private void PresentLatestFrame()
    {
        Interlocked.Exchange(ref _renderQueued, 0);
        if (!_cameraSession.TryAcquireDisplayFrame(out byte[]? displayBuf, out int w, out int h, out int stride) || displayBuf == null)
            return;

        long presentT0 = OhiBoardPerfMonitor.Enabled ? Stopwatch.GetTimestamp() : 0;
        bool presentedViaD3D11 = false;
        if (!_d3dBridgeDisabled && NativeGpuContext.Instance.HasD3DImageBridge)
        {
            if (_d3dSurface == null || _d3dSurface.Width != w || _d3dSurface.Height != h)
            {
                _d3dSurface?.Dispose();
                _d3dSurface = NativeGpuContext.Instance.CreateSharedSurface(w, h);
                if (_d3dSurface != null)
                {
                    _d3dSurface.ImageSource.IsFrontBufferAvailableChanged += (_, _) =>
                    {
                        if (_d3dSurface != null && _d3dSurface.ImageSource.IsFrontBufferAvailable)
                            _d3dSurface.BindBackBuffer();
                    };
                    VideoImage.Source = _d3dSurface.ImageSource;
                    OhiBoardDebugLogger.LogCamera($"D3D11ZeroCopyPresenter ACTIVE {w}x{h}");
                }
                else
                {
                    _d3dBridgeDisabled = true;
                }
            }

            if (_d3dSurface != null)
            {
                if (VideoImage.Source != _d3dSurface.ImageSource)
                    VideoImage.Source = _d3dSurface.ImageSource;
                presentedViaD3D11 = _d3dSurface.UploadBgraFrameAndPresent(displayBuf, stride);
            }
        }

        if (!presentedViaD3D11)
        {
            if (_writeableBitmap == null || _writeableBitmap.PixelWidth != w || _writeableBitmap.PixelHeight != h)
            {
                _writeableBitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                VideoImage.Source = _writeableBitmap;
            }
            else if (VideoImage.Source != _writeableBitmap)
            {
                VideoImage.Source = _writeableBitmap;
            }

            _writeableBitmap.Lock();
            try
            {
                unsafe
                {
                    fixed (byte* src = displayBuf)
                    {
                        long byteCount = (long)stride * h;
                        Buffer.MemoryCopy(src, _writeableBitmap.BackBuffer.ToPointer(), byteCount, byteCount);
                    }
                }
                _writeableBitmap.AddDirtyRect(new Int32Rect(0, 0, w, h));
            }
            finally
            {
                _writeableBitmap.Unlock();
            }
        }

        if (presentT0 > 0)
        {
            OhiBoardPerfMonitor.RecordCameraPresent((Stopwatch.GetTimestamp() - presentT0) * 1000.0 / Stopwatch.Frequency);
        }

        if (StatusOverlay.Visibility == Visibility.Visible)
        {
            StatusOverlay.Visibility = Visibility.Collapsed;
        }

        if (_pendingAutoFitPaperOnFrame)
        {
            _pendingAutoFitPaperOnFrame = false;
            StartPostFocusAutoFitWatcher();
        }

        _frameCount++;
        double elapsed = (DateTime.UtcNow - _fpsTime).TotalSeconds;
        if (elapsed >= 1.0)
        {
            double fps = _frameCount / elapsed;
            CurrentCameraFps = fps;
            string accel = _cameraSession.UsingHardwareGpu ? "·硬件加速" : "";
            string stateTag = _cameraSession.IsStationaryPowerSaveActive ? " · 静止节能(移动瞬时唤醒)" : "";
            FpsLabel.Text = $"{w}×{h}  {fps:0.0} FPS ({_cameraSession.ActiveFormatName}{accel}{stateTag})";
            _frameCount = 0;
            _fpsTime = DateTime.UtcNow;
        }
    }

    private static double NormalizeAngle(double deg)
    {
        double a = deg % 360.0;
        if (a < 0) a += 360.0;
        return a;
    }

    private static double ShortestAngleDelta(double fromDeg, double toDeg)
    {
        double d = (toDeg - fromDeg) % 360.0;
        if (d > 180.0) d -= 360.0;
        if (d < -180.0) d += 360.0;
        return d;
    }

    private void ApplyTransform()
    {
        CamScale.ScaleX = _mirrorH ? -_zoom : _zoom;
        CamScale.ScaleY = _zoom;
        CamRotate.Angle = _rotation;
        CamTranslate.X = _panX;
        CamTranslate.Y = _panY;

        if (CamAngleSlider != null && CamAngleLabel != null)
        {
            _suppressAngleSlider = true;
            CamAngleSlider.Value = NormalizeAngle(_rotation);
            CamAngleLabel.Text = $"{NormalizeAngle(_rotation):0.#}°";
            _suppressAngleSlider = false;
        }
    }

    private BitmapSource ApplyCurrentTransformToBitmap(BitmapSource src)
    {
        if (Math.Abs(_rotation % 360) < 0.1 && !_mirrorH) return src;
        var tg = new TransformGroup();
        if (_mirrorH) tg.Children.Add(new ScaleTransform(-1, 1));
        if (Math.Abs(_rotation % 360) > 0.1) tg.Children.Add(new RotateTransform(_rotation));
        var tb = new TransformedBitmap(src, tg);
        tb.Freeze();
        return tb;
    }

    private BitmapSource? RenderCompositeFrame()
    {
        int w = Math.Max(640, (int)VideoStageHost.ActualWidth);
        int h = Math.Max(480, (int)VideoStageHost.ActualHeight);

        if (CamInkCanvas.Page.Strokes.Count == 0 && Math.Abs(_zoom - 1.0) < 0.02 && Math.Abs(_panX) < 2 && Math.Abs(_panY) < 2 && Math.Abs(_rotation % 90) < 0.1)
        {
            var native = GetCurrentDisplayBitmap();
            if (native != null) return native;
        }

        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(VideoStageHost);
        rtb.Freeze();
        return rtb;
    }

    private void AddToGallery(BitmapSource fullBmp, string filePath = "")
    {
        double scale = 180.0 / Math.Max(1, fullBmp.PixelWidth);
        var thumb = new TransformedBitmap(fullBmp, new ScaleTransform(scale, scale));
        thumb.Freeze();

        var snap = new CapturedSnapshot(fullBmp, thumb, $"照片 {Snapshots.Count + 1}", filePath);
        Snapshots.Insert(0, snap);
        if (Snapshots.Count > 36) Snapshots.RemoveAt(Snapshots.Count - 1);

        UpdateAlbumBadge();
        if (CamAlbumPopup.Visibility == Visibility.Visible)
        {
            RebuildAlbumUI();
        }
    }

    private void UpdateAlbumBadge()
    {
        if (CamAlbumDot == null || CamAlbumDotText == null) return;
        int count = Snapshots.Count;
        try
        {
            string dir = Settings.ResolvePhotoDirectory();
            if (Directory.Exists(dir))
            {
                int diskCount = Directory.EnumerateFiles(dir, "*.*")
                    .Count(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase));
                count = Math.Max(count, diskCount);
            }
        }
        catch { }

        if (count > 0)
        {
            CamAlbumDot.Visibility = Visibility.Visible;
            CamAlbumDotText.Text = count > 99 ? "99+" : count.ToString();
        }
        else
        {
            CamAlbumDot.Visibility = Visibility.Collapsed;
        }
    }

    private void RebuildAlbumUI()
    {
        if (AlbumGridPanel == null || AlbumEmptyState == null) return;
        try { _albumCts?.Cancel(); _albumCts?.Dispose(); } catch { }
        var cts = new CancellationTokenSource();
        _albumCts = cts;
        var ct = cts.Token;

        string photoDir = Settings.ResolvePhotoDirectory();
        if (AlbumDirLabel != null) AlbumDirLabel.Text = photoDir;
        if (AlbumCountBadge != null) AlbumCountBadge.Text = "加载中...";

        // Phase 5/6: Scan photo directory & decode thumbnails off UI thread with cancellation!
        _ = Task.Run(() =>
        {
            var loaded = new List<(string FullPath, string Name, DateTime LastWrite, BitmapImage? Thumb)>();
            try
            {
                if (Directory.Exists(photoDir))
                {
                    var files = new DirectoryInfo(photoDir)
                        .EnumerateFiles()
                        .Where(f => f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                                    f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                    f.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(f => f.LastWriteTime)
                        .Take(48)
                        .ToList();
                    foreach (var fi in files)
                    {
                        if (ct.IsCancellationRequested) return;
                        BitmapImage? thumb = LoadFastPhotoThumbnail(fi.FullName, 220);
                        loaded.Add((fi.FullName, fi.Name, fi.LastWriteTime, thumb));
                    }
                }
            }
            catch { }

            if (ct.IsCancellationRequested) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested || AlbumGridPanel == null || AlbumEmptyState == null) return;
                AlbumGridPanel.Children.Clear();
                if (AlbumCountBadge != null) AlbumCountBadge.Text = $"{loaded.Count} 张";
                AlbumEmptyState.Visibility = loaded.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                UpdateAlbumBadge();

                foreach (var item in loaded)
                {
                    string filePath = item.FullPath;
                    BitmapImage? thumb = item.Thumb;

                    var card = new Border
                    {
                        Width = 136,
                        Margin = new Thickness(4),
                        CornerRadius = new CornerRadius(10),
                        Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                        BorderThickness = new Thickness(1),
                        ClipToBounds = true
                    };

                    var stack = new StackPanel();
                    var imgHost = new Grid { Height = 86, Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)), ClipToBounds = true };
                    if (thumb != null)
                    {
                        var imgEl = new Image { Source = thumb, Stretch = Stretch.UniformToFill };
                        RenderOptions.SetBitmapScalingMode(imgEl, BitmapScalingMode.Linear);
                        imgHost.Children.Add(imgEl);
                    }
                    imgHost.Cursor = Cursors.Hand;
                    imgHost.ToolTip = $"{item.Name}\n点击直接贴入白板";
                    imgHost.MouseLeftButtonUp += (_, _) => PastePhotoFileToBoard(filePath);
                    stack.Children.Add(imgHost);

                    var meta = new StackPanel { Margin = new Thickness(7, 5, 7, 6) };
                    meta.Children.Add(new TextBlock
                    {
                        Text = item.LastWrite.ToString("MM-dd HH:mm:ss"),
                        Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });

                    var actions = new Grid { Margin = new Thickness(0, 5, 0, 0) };
                    actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var pasteBtn = new Button
                    {
                        Content = "贴白板",
                        Style = (Style)Application.Current.FindResource("PillButtonStyle"),
                        Background = new SolidColorBrush(Color.FromRgb(239, 246, 255)),
                        Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                        Height = 23,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Padding = new Thickness(6, 1, 6, 1),
                        Margin = new Thickness(0, 0, 4, 0)
                    };
                    pasteBtn.Click += (_, _) => PastePhotoFileToBoard(filePath);
                    Grid.SetColumn(pasteBtn, 0);
                    actions.Children.Add(pasteBtn);

                    var delBtn = new Button
                    {
                        Style = (Style)Application.Current.FindResource("DangerPillButtonStyle"),
                        Height = 23,
                        MinWidth = 24,
                        Padding = new Thickness(4, 1, 4, 1),
                        ToolTip = "删除该照片",
                        Content = new LucideIcon { Kind = "Trash2", Width = 11, Height = 11 }
                    };
                    delBtn.Click += (_, _) =>
                    {
                        try
                        {
                            if (File.Exists(filePath)) File.Delete(filePath);
                            Snapshots.RemoveAll(s => s.FilePath.Equals(filePath, StringComparison.OrdinalIgnoreCase));
                            RebuildAlbumUI();
                        }
                        catch (Exception ex)
                        {
                            ToastMessage?.Invoke("删除失败: " + ex.Message);
                        }
                    };
                    Grid.SetColumn(delBtn, 1);
                    actions.Children.Add(delBtn);

                    meta.Children.Add(actions);
                    stack.Children.Add(meta);
                    card.Child = stack;
                    AlbumGridPanel.Children.Add(card);
                }
            });
        }, ct);
    }

    private void PastePhotoFileToBoard(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(filePath);
            bmp.EndInit();
            bmp.Freeze();
            CloseCamPopovers();
            PasteToBoardRequested?.Invoke(bmp);
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("加载照片失败: " + ex.Message);
        }
    }

    private static BitmapImage? LoadFastPhotoThumbnail(string filePath, int decodeWidth)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(filePath);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private void PlayShutterFlash()
    {
        if (ShutterFlashOverlay == null) return;
        var anim = new DoubleAnimation(0.65, 0.0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        ShutterFlashOverlay.BeginAnimation(OpacityProperty, anim);
    }

    private void ToggleAlbumPopup_Click(object sender, RoutedEventArgs e)
    {
        RebuildAlbumUI();
        OpenCamPopover(CamAlbumPopup, CamAlbumBtn);
    }

    private void RefreshAlbum_Click(object sender, RoutedEventArgs e) => RebuildAlbumUI();

    private void PickPhotoFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择展台照片保存目录",
            InitialDirectory = Settings.ResolvePhotoDirectory()
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            Settings.PhotoSaveDirectory = dlg.FolderName;
            Settings.Save();
            RebuildAlbumUI();
            ToastMessage?.Invoke($"已将展台照片保存目录更改为：{dlg.FolderName}");
        }
    }

    private void OpenPhotoFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = Settings.ResolvePhotoDirectory();
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch { }
    }

}
