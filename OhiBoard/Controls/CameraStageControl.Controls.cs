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
    #region Camera Touch / Mouse Pan & Zoom

    private void ResetTouchGestureState()
    {
        _touchPts.Clear();
        _pinchZoomUnlocked = false;
        _pinchRotateUnlocked = false;
        _mousePanning = false;
    }

    private void PruneStaleTouches(long nowTicks)
    {
        if (_touchPts.Count == 0) return;
        List<int>? stale = null;
        foreach (var kv in _touchPts)
        {
            if (nowTicks - kv.Value.Ticks > StaleTouchTicks)
            {
                stale ??= new List<int>();
                stale.Add(kv.Key);
            }
        }
        if (stale != null)
        {
            foreach (int id in stale) _touchPts.Remove(id);
            if (_touchPts.Count < 2)
            {
                _pinchZoomUnlocked = false;
                _pinchRotateUnlocked = false;
            }
        }
    }

    private void ZoomAroundViewportPoint(double newZoom, Point viewportPt)
    {
        newZoom = Math.Clamp(newZoom, 0.5, 8.0);
        double ratio = newZoom / Math.Max(0.05, _zoom);
        if (Math.Abs(ratio - 1.0) < 1e-5) return;

        // Exact focal-point zoom compensation for RenderTransformOrigin=(0.5,0.5) Scale -> Rotate -> Translate:
        // pan_new = pan_old * k + (pt - center) * (1 - k)
        double vx = viewportPt.X - VideoStageHost.ActualWidth * 0.5;
        double vy = viewportPt.Y - VideoStageHost.ActualHeight * 0.5;
        _panX = _panX * ratio + vx * (1.0 - ratio);
        _panY = _panY * ratio + vy * (1.0 - ratio);
        _zoom = newZoom;
    }

    private void VideoStage_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isAnnotating) return;
        double factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;
        ZoomAroundViewportPoint(_zoom * factor, e.GetPosition(VideoStageHost));
        ApplyTransform();
        e.Handled = true;
    }

    private void VideoStage_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null || _isAnnotating) return;
        _mousePanning = true;
        _mouseLast = e.GetPosition(VideoStageHost);
        VideoStageHost.CaptureMouse();
    }

    private void VideoStage_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.StylusDevice != null || !_mousePanning) return;
        Point cur = e.GetPosition(VideoStageHost);
        _panX += cur.X - _mouseLast.X;
        _panY += cur.Y - _mouseLast.Y;
        _mouseLast = cur;
        ApplyTransform();
    }

    private void VideoStage_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        _mousePanning = false;
        VideoStageHost.ReleaseMouseCapture();
    }

    private void VideoStage_TouchDown(object sender, TouchEventArgs e)
    {
        if (_isAnnotating) return;
        long now = Stopwatch.GetTimestamp();
        PruneStaleTouches(now);
        VideoStageHost.CaptureTouch(e.TouchDevice);
        var pt = e.GetTouchPoint(VideoStageHost).Position;
        _touchPts[e.TouchDevice.Id] = (pt, now);
        if (_touchPts.Count == 2)
        {
            var pts = _touchPts.Values.Select(v => v.Pos).ToList();
            _pinchCenter = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            _pinchDist = Math.Max(10, (pts[0] - pts[1]).Length);
            _pinchInitDist = _pinchDist;
            _pinchAccumPan = 0.0;
            _pinchZoomUnlocked = false;
            _pinchAngleDeg = Math.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X) * 180.0 / Math.PI;
            _pinchInitAngleDeg = _pinchAngleDeg;
            _pinchRotateUnlocked = false;
        }
        e.Handled = true;
    }

    private void VideoStage_TouchMove(object sender, TouchEventArgs e)
    {
        if (_isAnnotating) return;
        long now = Stopwatch.GetTimestamp();
        PruneStaleTouches(now);
        if (!_touchPts.TryGetValue(e.TouchDevice.Id, out var prevEntry)) return;

        var cur = e.GetTouchPoint(VideoStageHost).Position;
        var prev = prevEntry.Pos;
        _touchPts[e.TouchDevice.Id] = (cur, now);

        if (_touchPts.Count == 1)
        {
            _panX += cur.X - prev.X;
            _panY += cur.Y - prev.Y;
            ApplyTransform();
        }
        else if (_touchPts.Count >= 2)
        {
            var pts = _touchPts.Values.Take(2).Select(v => v.Pos).ToList();
            var newCenter = new Point((pts[0].X + pts[1].X) * 0.5, (pts[0].Y + pts[1].Y) * 0.5);
            double newDist = Math.Max(10, (pts[0] - pts[1]).Length);
            double newAngle = Math.Atan2(pts[1].Y - pts[0].Y, pts[1].X - pts[0].X) * 180.0 / Math.PI;

            double panDx = newCenter.X - _pinchCenter.X;
            double panDy = newCenter.Y - _pinchCenter.Y;
            double panStep = Math.Sqrt(panDx * panDx + panDy * panDy);
            _pinchAccumPan += panStep;

            _panX += panDx;
            _panY += panDy;

            // Pan-first pinch zoom hysteresis (configurable via Settings.EnablePinchPanPriority!)
            if (!Settings.EnablePinchPanPriority) _pinchZoomUnlocked = true;
            double distDeltaInit = Math.Abs(newDist - _pinchInitDist);
            double ratioInit = Math.Abs(newDist / Math.Max(10.0, _pinchInitDist) - 1.0);
            if (!_pinchZoomUnlocked &&
                distDeltaInit >= 30.0 &&
                ratioInit >= 0.14 &&
                distDeltaInit >= _pinchAccumPan * 0.55)
            {
                _pinchZoomUnlocked = true;
                _pinchDist = newDist;
            }
            if (_pinchZoomUnlocked)
            {
                double stepDist = Math.Abs(newDist - _pinchDist);
                double rawScale = newDist / Math.Max(10.0, _pinchDist);
                // Clamp single-packet scale jump so a stray/lifting finger NEVER snaps zoom back to 1.0!
                double scaleFactor = Math.Clamp(rawScale, 0.84, 1.20);
                bool zoomPass = !Settings.EnablePinchPanPriority
                    ? (Math.Abs(scaleFactor - 1.0) > 0.005)
                    : (stepDist >= 2.0 && stepDist >= panStep * 0.35 && Math.Abs(scaleFactor - 1.0) > 0.008);
                if (zoomPass)
                {
                    ZoomAroundViewportPoint(_zoom * scaleFactor, newCenter);
                    _pinchDist = newDist;
                }
            }

            // Free 2-finger twist rotation (with 8° deadzone so pure panning never tilts the paper!)
            double totalTwist = Math.Abs(ShortestAngleDelta(_pinchInitAngleDeg, newAngle));
            if (!_pinchRotateUnlocked && totalTwist >= 8.0)
            {
                _pinchRotateUnlocked = true;
                _pinchAngleDeg = newAngle;
            }
            if (_pinchRotateUnlocked)
            {
                double deltaDeg = ShortestAngleDelta(_pinchAngleDeg, newAngle);
                if (Math.Abs(deltaDeg) > 0.25 && Math.Abs(deltaDeg) < 25.0)
                {
                    _rotation = NormalizeAngle(_rotation + deltaDeg);
                    Settings.DefaultCameraRotation = _rotation;
                    Settings.SaveDebounced();
                    _pinchAngleDeg = newAngle;
                }
            }

            _pinchCenter = newCenter;
            ApplyTransform();
        }
        e.Handled = true;
    }

    private void VideoStage_TouchUp(object sender, TouchEventArgs e)
    {
        RemoveTouchAndResetIfNeeded(e.TouchDevice);
        e.Handled = true;
    }

    private void VideoStage_LostTouchCapture(object sender, TouchEventArgs e)
    {
        RemoveTouchAndResetIfNeeded(e.TouchDevice);
    }

    private void RemoveTouchAndResetIfNeeded(TouchDevice device)
    {
        _touchPts.Remove(device.Id);
        try { VideoStageHost.ReleaseTouchCapture(device); } catch { }
        if (_touchPts.Count < 2)
        {
            _pinchZoomUnlocked = false;
            _pinchRotateUnlocked = false;
        }
    }

    #endregion

    #region Hardware Prop Sliders

    private void LoadHardwareProps(bool applyStartupDefaults = false)
    {
        _suppressPropEvents = true;
        _brightnessRange = _camera.GetVideoProcAmp(0);
        _contrastRange = _camera.GetVideoProcAmp(1);
        _exposureRange = _camera.GetCameraControl(4);
        _focusRange = _camera.GetCameraControl(6);

        if (applyStartupDefaults && Settings != null)
        {
            if (_exposureRange.Supported)
            {
                _camera.SetCameraControl(4, _exposureRange.Current, auto: Settings.CameraStartupAutoExposure);
                _exposureRange = _camera.GetCameraControl(4);
            }
            if (_focusRange.Supported)
            {
                _camera.SetCameraControl(6, _focusRange.Current, auto: Settings.CameraStartupAutoFocus);
                _focusRange = _camera.GetCameraControl(6);
            }
            if (Settings.CameraStartupApplyImageTuning)
            {
                if (_brightnessRange.Supported && _brightnessRange.Max > _brightnessRange.Min)
                {
                    int bv = _brightnessRange.Min + (int)Math.Round((_brightnessRange.Max - _brightnessRange.Min) * Math.Clamp(Settings.CameraStartupBrightness, 0, 100) / 100.0);
                    _camera.SetVideoProcAmp(0, bv);
                    _brightnessRange = _camera.GetVideoProcAmp(0);
                }
                if (_contrastRange.Supported && _contrastRange.Max > _contrastRange.Min)
                {
                    int cv = _contrastRange.Min + (int)Math.Round((_contrastRange.Max - _contrastRange.Min) * Math.Clamp(Settings.CameraStartupContrast, 0, 100) / 100.0);
                    _camera.SetVideoProcAmp(1, cv);
                    _contrastRange = _camera.GetVideoProcAmp(1);
                }
            }
        }

        SetupSlider(BrightnessSlider, _brightnessRange);
        SetupSlider(ContrastSlider, _contrastRange);
        SetupSlider(ExposureSlider, _exposureRange);
        SetupSlider(FocusSlider, _focusRange);

        AutoExposureBox.IsEnabled = _exposureRange.Supported;
        AutoExposureBox.IsChecked = _exposureRange.IsAuto;
        AutoFocusBox.IsEnabled = _focusRange.Supported;
        AutoFocusBox.IsChecked = _focusRange.IsAuto;
        _suppressPropEvents = false;
    }

    private static void SetupSlider(Slider s, CameraPropRange r)
    {
        s.IsEnabled = r.Supported;
        if (r.Supported && r.Max > r.Min)
        {
            s.Minimum = r.Min;
            s.Maximum = r.Max;
            s.SmallChange = r.Step;
            s.Value = Math.Clamp(r.Current, r.Min, r.Max);
        }
    }

    private void BrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _brightnessRange.Supported) _camera.SetVideoProcAmp(0, (int)e.NewValue);
    }

    private void ContrastSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _contrastRange.Supported) _camera.SetVideoProcAmp(1, (int)e.NewValue);
    }

    private void ExposureSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _exposureRange.Supported)
        {
            _suppressPropEvents = true;
            AutoExposureBox.IsChecked = false;
            _suppressPropEvents = false;
            _camera.SetCameraControl(4, (int)e.NewValue, auto: false);
        }
    }

    private void FocusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_suppressPropEvents && _focusRange.Supported)
        {
            _suppressPropEvents = true;
            AutoFocusBox.IsChecked = false;
            _suppressPropEvents = false;
            _camera.SetCameraControl(6, (int)e.NewValue, auto: false);
        }
    }

    private void AutoExposure_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressPropEvents && _exposureRange.Supported)
            _camera.SetCameraControl(4, (int)ExposureSlider.Value, auto: AutoExposureBox.IsChecked == true);
    }

    private void AutoFocus_Changed(object sender, RoutedEventArgs e)
    {
        if (!_suppressPropEvents && _focusRange.Supported)
            _camera.SetCameraControl(6, (int)FocusSlider.Value, auto: AutoFocusBox.IsChecked == true);
    }

    private void ResetCameraProps_Click(object sender, RoutedEventArgs e)
    {
        if (_brightnessRange.Supported) _camera.SetVideoProcAmp(0, _brightnessRange.Default);
        if (_contrastRange.Supported) _camera.SetVideoProcAmp(1, _contrastRange.Default);
        if (_exposureRange.Supported) _camera.SetCameraControl(4, _exposureRange.Default, auto: true);
        if (_focusRange.Supported) _camera.SetCameraControl(6, _focusRange.Default, auto: true);
        LoadHardwareProps();
    }

    #endregion

    #region Toolbar Actions

    private void CameraCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (CameraCombo.SelectedItem is CameraDeviceDescriptor dev) StartSelectedCamera(dev);
    }

    private void ResCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (CameraCombo.SelectedItem is CameraDeviceDescriptor dev && ResCombo.SelectedItem is CameraResolutionOption res)
        {
            Settings.AutoSelectCameraResolution = false;
            Settings.PreferredCameraWidth = res.Width;
            Settings.PreferredCameraHeight = res.Height;
            Settings.SaveDebounced();
            StartSelectedCamera(dev, res.Width, res.Height, allowAutoRefine: false);
        }
    }

    private void AutoFitPaper_Click(object sender, RoutedEventArgs e)
    {
        CloseCamPopovers();
        RunAutoFitPaper(silentOnFail: false);
    }

    public void RunAutoFitPaper(bool silentOnFail = false)
    {
        byte[]? rentedBuf;
        int w, h, stride;
        lock (_frameLock)
        {
            if (_displayBuf == null || _displayW <= 0 || _displayH <= 0)
            {
                if (!silentOnFail) ToastMessage?.Invoke("当前暂无展台画面，请等待画面就绪后再识纸");
                return;
            }
            w = _displayW;
            h = _displayH;
            stride = _displayStride;
            rentedBuf = ArrayPool<byte>.Shared.Rent(_displayBuf.Length);
            Buffer.BlockCopy(_displayBuf, 0, rentedBuf, 0, _displayBuf.Length);
        }

        double vw = Math.Max(320, VideoStageHost.ActualWidth);
        double vh = Math.Max(240, VideoStageHost.ActualHeight);
        double curRot = _rotation;
        bool curMirror = _mirrorH;
        int gridW = _activeTuning.PaperDetectorGridWidth;

        // Phase 5.3: Run paper vision completely off the UI thread & return pooled buffer cleanly!
        _ = Task.Run(() =>
        {
            try
            {
                var res = PaperAutoFitDetector.DetectAndComputeTransform(
                    rentedBuf, w, h, stride, vw, vh, curRot, curMirror, gridW);
                OhiBoardDebugLogger.LogCamera($"PaperFit ok={res.Success} whole={res.IsWholePaper} area={res.PaperAreaRatio:0.00} rot={res.RotationDeg:0.#} zoom={res.Zoom:0.00} msg='{res.Message}'");

                Dispatcher.BeginInvoke(() =>
                {
                    if (!res.Success)
                    {
                        if (!silentOnFail) ToastMessage?.Invoke(res.Message);
                        return;
                    }
                    ResetTouchGestureState();
                    _rotation = NormalizeAngle(res.RotationDeg);
                    _zoom = res.Zoom;
                    _panX = res.PanX;
                    _panY = res.PanY;
                    Settings.DefaultCameraRotation = _rotation;
                    Settings.SaveDebounced();
                    ApplyTransform();
                    ToastMessage?.Invoke(res.Message);
                });
            }
            catch (Exception ex)
            {
                OhiBoardDebugLogger.LogError("CAMERA", "RunAutoFitPaper failed", ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rentedBuf);
            }
        });
    }

    private void RefreshCameras_Click(object sender, RoutedEventArgs e) => RefreshDevices(autoStart: true);

    private void PasteToBoard_Click(object sender, RoutedEventArgs e)
    {
        var bmp = RenderCompositeFrame();
        if (bmp == null)
        {
            ToastMessage?.Invoke("当前暂无展台画面可贴入白板");
            return;
        }
        AddToGallery(bmp);
        PasteToBoardRequested?.Invoke(bmp);
    }

    private BitmapSource? GrabCurrentRawSensorBitmap()
    {
        lock (_frameLock)
        {
            if (_displayBuf == null || _displayW <= 0 || _displayH <= 0) return null;
            byte[] copy = new byte[_displayBuf.Length];
            Buffer.BlockCopy(_displayBuf, 0, copy, 0, _displayBuf.Length);
            var raw = BitmapSource.Create(_displayW, _displayH, 96, 96, PixelFormats.Bgr32, null, copy, _displayStride);
            raw.Freeze();
            return ApplyCurrentTransformToBitmap(raw);
        }
    }

    private async Task<BitmapSource?> CaptureFullResolutionStillAsync()
    {
        // Always capture full uncropped camera sensor frame at the camera's TRUE highest native resolution!
        var maxRes = _resolutions
            .OrderByDescending(r => (long)r.Width * r.Height)
            .ThenByDescending(r => r.Fps)
            .FirstOrDefault();

        bool alreadyAtMax = maxRes == null ||
                            (_camera.Width == maxRes.Width && _camera.Height == maxRes.Height) ||
                            CameraCombo.SelectedItem is not CameraDeviceDescriptor;

        if (alreadyAtMax || _isFrozen)
        {
            return GrabCurrentRawSensorBitmap();
        }

        var dev = (CameraDeviceDescriptor)CameraCombo.SelectedItem!;
        int prevW = _camera.Width;
        int prevH = _camera.Height;
        BitmapSource? captured = null;

        await _cameraOpLock.WaitAsync();
        try
        {
            var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stillCaptureSkipFrames = 3; // Let sensor AE settle cleanly on 3rd full-res frame
            _stillCaptureTcs = tcs;

            bool switched = await Task.Run(() => _camera.Start(dev.SymbolicLink, maxRes!.Width, maxRes.Height));
            if (switched)
            {
                var done = await Task.WhenAny(tcs.Task, Task.Delay(2500));
                if (done == tcs.Task)
                {
                    captured = await tcs.Task;
                }
            }
            _stillCaptureTcs = null;

            // Immediately restore smooth preview resolution
            await Task.Run(() => _camera.Start(dev.SymbolicLink, prevW, prevH));
            _forceNextFramePresent = true;
            _motionGridValid = false;
        }
        catch
        {
            _stillCaptureTcs = null;
        }
        finally
        {
            _cameraOpLock.Release();
        }

        return captured != null ? ApplyCurrentTransformToBitmap(captured) : GrabCurrentRawSensorBitmap();
    }

    private async void CaptureSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (_isCapturingStill) return;
        if (_displayBuf == null || _displayW <= 0)
        {
            ToastMessage?.Invoke("当前暂无展台画面");
            return;
        }

        _isCapturingStill = true;
        CloseCamPopovers();
        try
        {
            PlayShutterFlash();
            var maxRes = _resolutions.OrderByDescending(r => (long)r.Width * r.Height).FirstOrDefault();
            if (maxRes != null && (maxRes.Width != _camera.Width || maxRes.Height != _camera.Height) && !_isFrozen)
            {
                ToastMessage?.Invoke($"正在拍摄全幅最高分辨率原图 ({maxRes.Width}×{maxRes.Height})...");
            }

            BitmapSource? bmp = await CaptureFullResolutionStillAsync();
            if (bmp == null)
            {
                ToastMessage?.Invoke("拍照失败，请重试");
                return;
            }

            string dir = Settings.ResolvePhotoDirectory();
            string file = Path.Combine(dir, $"Photo_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            await Task.Run(() => SavePng(bmp, file));

            AddToGallery(bmp, file);
            OhiBoardDebugLogger.LogCamera($"PhotoCaptured {bmp.PixelWidth}x{bmp.PixelHeight} path='{file}'");
            ToastMessage?.Invoke($"已拍摄全幅照片 ({bmp.PixelWidth}×{bmp.PixelHeight}) 并保存至相册");
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("拍照保存失败: " + ex.Message);
        }
        finally
        {
            _isCapturingStill = false;
        }
    }

    private void FreezeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isFrozen = FreezeBtn.IsChecked == true;
        if (!_isFrozen) _forceNextFramePresent = true;
        FreezeBadge.Visibility = _isFrozen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleRotatePopover_Click(object sender, RoutedEventArgs e)
    {
        OpenCamPopover(CamRotatePopover, CamRotateBtn);
    }

    private void CamAngleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressAngleSlider || CamRotate == null) return;
        _rotation = NormalizeAngle(e.NewValue);
        Settings.DefaultCameraRotation = _rotation;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void RotateBy(double deltaDeg)
    {
        _rotation = NormalizeAngle(_rotation + deltaDeg);
        Settings.DefaultCameraRotation = _rotation;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void RotateMinus15_Click(object sender, RoutedEventArgs e) => RotateBy(-15);
    private void RotatePlus15_Click(object sender, RoutedEventArgs e) => RotateBy(15);
    private void Rotate90_Click(object sender, RoutedEventArgs e) => RotateBy(90);
    private void Rotate180_Click(object sender, RoutedEventArgs e) => RotateBy(180);

    private void RotateZero_Click(object sender, RoutedEventArgs e)
    {
        _rotation = 0;
        Settings.DefaultCameraRotation = 0;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void MirrorH_Click(object sender, RoutedEventArgs e)
    {
        _mirrorH = !_mirrorH;
        Settings.CameraMirrorH = _mirrorH;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Clamp(_zoom * 1.25, 0.5, 8.0);
        ApplyTransform();
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Clamp(_zoom / 1.25, 0.5, 8.0);
        ApplyTransform();
    }

    private void ResetTransform_Click(object sender, RoutedEventArgs e)
    {
        ResetTouchGestureState();
        _zoom = 1.0;
        _panX = 0;
        _panY = 0;
        _rotation = 0;
        _mirrorH = false;
        Settings.DefaultCameraRotation = 0;
        Settings.CameraMirrorH = false;
        Settings.SaveDebounced();
        ApplyTransform();
    }

    private void ToggleAdjustPopup_Click(object sender, RoutedEventArgs e)
    {
        LoadHardwareProps();
        OpenCamPopover(CameraAdjustPopup, CamSettingsBtn);
    }

    private void ExportCamera_Click(object sender, RoutedEventArgs e)
    {
        CloseCamPopovers();
        var bmp = RenderCompositeFrame();
        if (bmp == null)
        {
            ToastMessage?.Invoke("当前暂无可导出的展台画面");
            return;
        }
        string dir = Settings.ResolveExportDirectory();
        string file = Path.Combine(dir, $"Export_Cam_{DateTime.Now:yyyyMMdd_HHmmss}.png");
        SavePng(bmp, file);
        ToastMessage?.Invoke($"已导出展台图片: {file}");
    }

    private void ToggleDockMode_Click(object sender, RoutedEventArgs e) => ToggleDockModeRequested?.Invoke();
    private void OpenCompare_Click(object sender, RoutedEventArgs e) => OpenCompareRequested?.Invoke();

    private void OpenSystemSettings_Click(object sender, RoutedEventArgs e)
    {
        CloseCamPopovers();
        OpenSettingsRequested?.Invoke();
    }

    public static void SavePng(BitmapSource bmp, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        encoder.Save(fs);
    }

    #endregion
}
