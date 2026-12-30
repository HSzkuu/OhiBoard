using System.Buffers;
using System.IO;
using System.Reflection;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Hardware;

/// <summary>
/// Offline Apache 2.0 ONNX AI Document Vision Engine powered by Microsoft.ML.OnnxRuntime (CPU, zero OpenCV bloat):
/// 1. DocsaidLab/DocAligner (lcnet050_p_multi_decoder_l3_d64_256_fp32.onnx, 4.7 MB):
///    Detects exact arbitrary-angle 4 document corners (TL, TR, BR, BL) on cluttered classroom desks,
///    wood podiums, uneven LED lighting, and hands/pens touching edges.
/// 2. PaddleOCR PP-LCNet_x1_0_doc_ori (doc_ori_pplcnet.onnx, 6.5 MB):
///    Classifies the deskewed paper patch into 0° / 90° / 180° / 270° so even upside-down or sideways
///    Chinese/English exam papers rotate to exact upright reading orientation + exact continuous tilt alignment!
/// Loaded lazily on background thread (0ms startup impact; 0MB RAM when camera isn't used).
/// </summary>
public static class OnnxDocumentVisionEngine
{
    public readonly record struct AiQuadDetection(
        bool HasDocument,
        float Confidence,
        double X0, double Y0,
        double X1, double Y1,
        double X2, double Y2,
        double X3, double Y3);

    public readonly record struct AiOrientationResult(
        bool HasResult,
        int DetectedAngleDeg, // 0, 90, 180, 270 (clockwise rotation of text relative to upright)
        float Confidence);

    private static readonly object InitSync = new();
    private static InferenceSession? _alignerSession;
    private static InferenceSession? _oriSession;
    private static string _alignerInputName = "img";
    private static string _oriInputName = "x";
    private static bool _alignerLoadAttempted;
    private static bool _oriLoadAttempted;

    public static bool IsAlignerAvailable => EnsureAlignerSession() != null;
    public static bool IsOrientationAvailable => EnsureOrientationSession() != null;

    /// <summary>
    /// Diagnostic helper returning loaded ONNX input/output metadata for verification tests.
    /// </summary>
    public static string GetModelMetadataSummary()
    {
        var a = EnsureAlignerSession();
        var o = EnsureOrientationSession();
        string aInfo = a == null
            ? "Aligner=N/A"
            : $"Aligner In=[{string.Join(",", a.InputMetadata.Select(kv => $"{kv.Key}:{string.Join("x", kv.Value.Dimensions)}"))}] Out=[{string.Join(",", a.OutputMetadata.Select(kv => $"{kv.Key}:{string.Join("x", kv.Value.Dimensions)}"))}]";
        string oInfo = o == null
            ? "Ori=N/A"
            : $"Ori In=[{string.Join(",", o.InputMetadata.Select(kv => $"{kv.Key}:{string.Join("x", kv.Value.Dimensions)}"))}] Out=[{string.Join(",", o.OutputMetadata.Select(kv => $"{kv.Key}:{string.Join("x", kv.Value.Dimensions)}"))}]";
        return $"{aInfo} | {oInfo}";
    }

    private static string? ResolveModelPath(string fileName)
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "..", "models", fileName),
            Path.Combine(baseDir, "models", fileName),
            Path.Combine(AppSettings.UserDataRoot, "models", fileName),
            Path.Combine(baseDir, "..", "..", "..", "Assets", "Models", fileName)
        ];
        foreach (string c in candidates)
        {
            try
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full) && new FileInfo(full).Length > 100_000)
                    return full;
            }
            catch { }
        }

        // SingleFile edition support: extract embedded ONNX resource once into data\models\
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            string resName = $"OhiBoard.Models.{fileName}";
            using Stream? s = asm.GetManifestResourceStream(resName);
            if (s != null)
            {
                string dstDir = Path.Combine(AppSettings.UserDataRoot, "models");
                Directory.CreateDirectory(dstDir);
                string dstPath = Path.Combine(dstDir, fileName);
                string tmpPath = dstPath + ".tmp";
                using (var fs = File.Create(tmpPath)) s.CopyTo(fs);
                File.Move(tmpPath, dstPath, overwrite: true);
                return dstPath;
            }
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("AI-VISION", $"Extract embedded model {fileName} failed", ex);
        }

        return null;
    }

    private static SessionOptions CreateCpuSessionOptions()
    {
        var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
            EnableMemoryPattern = true,
            EnableCpuMemArena = true
        };
        return opts;
    }

    private static InferenceSession? EnsureAlignerSession()
    {
        if (_alignerSession != null) return _alignerSession;
        if (_alignerLoadAttempted) return null;
        lock (InitSync)
        {
            if (_alignerSession != null) return _alignerSession;
            if (_alignerLoadAttempted) return null;
            _alignerLoadAttempted = true;
            try
            {
                string? path = ResolveModelPath("docaligner_lcnet050.onnx");
                if (path == null) return null;
                using var opts = CreateCpuSessionOptions();
                _alignerSession = new InferenceSession(path, opts);
                _alignerInputName = _alignerSession.InputMetadata.Keys.First();
                OhiBoardDebugLogger.LogCamera($"AI DocAligner READY: {Path.GetFileName(path)} (input={_alignerInputName})");
            }
            catch (Exception ex)
            {
                OhiBoardDebugLogger.LogError("AI-VISION", "Failed to initialize DocAligner ONNX session", ex);
                _alignerSession = null;
            }
            return _alignerSession;
        }
    }

    private static InferenceSession? EnsureOrientationSession()
    {
        if (_oriSession != null) return _oriSession;
        if (_oriLoadAttempted) return null;
        lock (InitSync)
        {
            if (_oriSession != null) return _oriSession;
            if (_oriLoadAttempted) return null;
            _oriLoadAttempted = true;
            try
            {
                string? path = ResolveModelPath("doc_ori_pplcnet.onnx");
                if (path == null) return null;
                using var opts = CreateCpuSessionOptions();
                _oriSession = new InferenceSession(path, opts);
                _oriInputName = _oriSession.InputMetadata.Keys.First();
                OhiBoardDebugLogger.LogCamera($"AI DocOrientation READY: {Path.GetFileName(path)} (input={_oriInputName})");
            }
            catch (Exception ex)
            {
                OhiBoardDebugLogger.LogError("AI-VISION", "Failed to initialize PP-LCNet DocOrientation ONNX session", ex);
                _oriSession = null;
            }
            return _oriSession;
        }
    }

    /// <summary>
    /// Runs DocsaidLab/DocAligner (lcnet050 point regression) directly on raw BGRA frame.
    /// Exact upstream preprocessing: bilinear resize to 256x256, BGR NCHW float32 / 255.0.
    /// Returns exact 4 continuous document corner coordinates in original frame pixel space!
    /// </summary>
    public static AiQuadDetection DetectDocumentQuad(byte[] bgra, int frameW, int frameH, int stride)
    {
        var session = EnsureAlignerSession();
        if (session == null || bgra == null || frameW < 64 || frameH < 64 || stride < frameW * 4)
            return default;

        const int sz = 256;
        const int plane = sz * sz;
        float[] inputBuf = ArrayPool<float>.Shared.Rent(3 * plane);
        try
        {
            const float inv255 = 1f / 255f;
            unsafe
            {
                fixed (byte* src = bgra)
                fixed (float* dst = inputBuf)
                {
                    float* dstB = dst;
                    float* dstG = dst + plane;
                    float* dstR = dst + plane * 2;

                    for (int y = 0; y < sz; y++)
                    {
                        double fy = ((y + 0.5) * frameH / sz) - 0.5;
                        int y0 = Math.Clamp((int)Math.Floor(fy), 0, frameH - 1);
                        int y1 = Math.Min(y0 + 1, frameH - 1);
                        float wy = (float)Math.Clamp(fy - y0, 0.0, 1.0);
                        float wy0 = 1f - wy;

                        byte* row0 = src + y0 * stride;
                        byte* row1 = src + y1 * stride;
                        int dstRow = y * sz;

                        for (int x = 0; x < sz; x++)
                        {
                            double fx = ((x + 0.5) * frameW / sz) - 0.5;
                            int x0 = Math.Clamp((int)Math.Floor(fx), 0, frameW - 1);
                            int x1 = Math.Min(x0 + 1, frameW - 1);
                            float wx = (float)Math.Clamp(fx - x0, 0.0, 1.0);
                            float wx0 = 1f - wx;

                            float w00 = wy0 * wx0;
                            float w01 = wy0 * wx;
                            float w10 = wy * wx0;
                            float w11 = wy * wx;

                            byte* p00 = row0 + x0 * 4;
                            byte* p01 = row0 + x1 * 4;
                            byte* p10 = row1 + x0 * 4;
                            byte* p11 = row1 + x1 * 4;

                            int o = dstRow + x;
                            dstB[o] = (p00[0] * w00 + p01[0] * w01 + p10[0] * w10 + p11[0] * w11) * inv255;
                            dstG[o] = (p00[1] * w00 + p01[1] * w01 + p10[1] * w10 + p11[1] * w11) * inv255;
                            dstR[o] = (p00[2] * w00 + p01[2] * w01 + p10[2] * w10 + p11[2] * w11) * inv255;
                        }
                    }
                }
            }

            var tensor = new DenseTensor<float>(inputBuf.AsMemory(0, 3 * plane), new[] { 1, 3, sz, sz });
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(_alignerInputName, tensor) };
            using var results = session.Run(inputs);

            float hasObj = 1.0f;
            float[]? pts = null;
            foreach (var r in results)
            {
                var span = r.AsTensor<float>();
                if (string.Equals(r.Name, "has_obj", StringComparison.OrdinalIgnoreCase) || span.Length == 1)
                {
                    hasObj = span.GetValue(0);
                }
                else if (string.Equals(r.Name, "points", StringComparison.OrdinalIgnoreCase) || span.Length == 8)
                {
                    pts = new float[8];
                    for (int i = 0; i < 8; i++) pts[i] = span.GetValue(i);
                }
            }

            if (pts == null || hasObj <= 0.50f)
                return new AiQuadDetection(false, hasObj, 0, 0, 0, 0, 0, 0, 0, 0);

            return new AiQuadDetection(
                true,
                hasObj,
                pts[0] * frameW, pts[1] * frameH,
                pts[2] * frameW, pts[3] * frameH,
                pts[4] * frameW, pts[5] * frameH,
                pts[6] * frameW, pts[7] * frameH);
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("AI-VISION", "DocAligner inference failed", ex);
            return default;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(inputBuf);
        }
    }

    /// <summary>
    /// Runs PaddleOCR PP-LCNet_x1_0_doc_ori on a straightened 224x224 patch sampled directly from the
    /// full-resolution camera frame along the paper's detected continuous angle (edgeAngleRad).
    /// Classifies whether the straightened paper needs 0°, 90°, 180°, or 270° rotation to make text upright!
    /// </summary>
    public static AiOrientationResult ClassifyDeskewedOrientation(
        byte[] bgra, int frameW, int frameH, int stride,
        double boxCx, double boxCy, double rectW, double rectH, double edgeAngleRad)
    {
        var session = EnsureOrientationSession();
        if (session == null || bgra == null || frameW < 64 || frameH < 64 || stride < frameW * 4)
            return default;

        const int sz = 224;
        const int plane = sz * sz;
        float[] inputBuf = ArrayPool<float>.Shared.Rent(3 * plane);
        try
        {
            // Keep aspect ratio via uniform center-crop inside the straightened paper (matches PaddleOCR Resize256 -> CenterCrop224!)
            double side = Math.Max(32.0, Math.Min(rectW, rectH) * 0.90);
            double halfSide = side * 0.5;
            double cosT = Math.Cos(edgeAngleRad);
            double sinT = Math.Sin(edgeAngleRad);

            // PaddleOCR PP-LCNet_x1_0_doc_ori uses BGR order with ImageNet mean/std [0.485, 0.456, 0.406] / [0.229, 0.224, 0.225]
            const float mean0 = 0.485f, mean1 = 0.456f, mean2 = 0.406f;
            const float invStd0 = 1f / 0.229f, invStd1 = 1f / 0.224f, invStd2 = 1f / 0.225f;
            const float inv255 = 1f / 255f;

            int darkCount = 0;
            double sumY = 0;
            unsafe
            {
                fixed (byte* src = bgra)
                fixed (float* dst = inputBuf)
                {
                    float* dst0 = dst;
                    float* dst1 = dst + plane;
                    float* dst2 = dst + plane * 2;

                    for (int gy = 0; gy < sz; gy++)
                    {
                        double v = ((gy + 0.5) / sz * 2.0 - 1.0) * halfSide;
                        int dstRow = gy * sz;
                        for (int gx = 0; gx < sz; gx++)
                        {
                            double u = ((gx + 0.5) / sz * 2.0 - 1.0) * halfSide;
                            double fx = boxCx + u * cosT - v * sinT;
                            double fy = boxCy + u * sinT + v * cosT;

                            int x0 = Math.Clamp((int)Math.Floor(fx), 0, frameW - 1);
                            int y0 = Math.Clamp((int)Math.Floor(fy), 0, frameH - 1);
                            int x1 = Math.Min(x0 + 1, frameW - 1);
                            int y1 = Math.Min(y0 + 1, frameH - 1);
                            float wx = (float)Math.Clamp(fx - x0, 0.0, 1.0);
                            float wy = (float)Math.Clamp(fy - y0, 0.0, 1.0);
                            float w00 = (1f - wy) * (1f - wx);
                            float w01 = (1f - wy) * wx;
                            float w10 = wy * (1f - wx);
                            float w11 = wy * wx;

                            byte* p00 = src + y0 * stride + x0 * 4;
                            byte* p01 = src + y0 * stride + x1 * 4;
                            byte* p10 = src + y1 * stride + x0 * 4;
                            byte* p11 = src + y1 * stride + x1 * 4;

                            float b = (p00[0] * w00 + p01[0] * w01 + p10[0] * w10 + p11[0] * w11) * inv255;
                            float g = (p00[1] * w00 + p01[1] * w01 + p10[1] * w10 + p11[1] * w11) * inv255;
                            float r = (p00[2] * w00 + p01[2] * w01 + p10[2] * w10 + p11[2] * w11) * inv255;
                            float yv = 0.299f * r + 0.587f * g + 0.114f * b;
                            sumY += yv;
                            if (yv < 0.65f) darkCount++;

                            int o = dstRow + gx;
                            dst0[o] = (b - mean0) * invStd0;
                            dst1[o] = (g - mean1) * invStd1;
                            dst2[o] = (r - mean2) * invStd2;
                        }
                    }
                }
            }

            // Skip orientation model on completely blank sheets (<0.6% ink) so blank paper never flips 180° randomly!
            double inkFrac = (double)darkCount / plane;
            if (inkFrac < 0.006 || sumY / plane < 0.25)
                return default;

            var tensor = new DenseTensor<float>(inputBuf.AsMemory(0, 3 * plane), new[] { 1, 3, sz, sz });
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(_oriInputName, tensor) };
            using var results = session.Run(inputs);
            var outTensor = results.First().AsTensor<float>();
            if (outTensor.Length < 4) return default;

            float[] vals = [outTensor.GetValue(0), outTensor.GetValue(1), outTensor.GetValue(2), outTensor.GetValue(3)];
            // Normalize via softmax only if raw logits (not already summing to ~1 in [0,1])
            float sum = vals[0] + vals[1] + vals[2] + vals[3];
            bool alreadyProb = vals[0] >= -0.01f && vals[1] >= -0.01f && vals[2] >= -0.01f && vals[3] >= -0.01f && Math.Abs(sum - 1.0f) < 0.05f;
            if (!alreadyProb)
            {
                float maxV = Math.Max(Math.Max(vals[0], vals[1]), Math.Max(vals[2], vals[3]));
                double s = 0;
                for (int i = 0; i < 4; i++) { vals[i] = MathF.Exp(vals[i] - maxV); s += vals[i]; }
                for (int i = 0; i < 4; i++) vals[i] = (float)(vals[i] / Math.Max(1e-9, s));
            }

            int bestIdx = 0;
            for (int i = 1; i < 4; i++)
            {
                if (vals[i] > vals[bestIdx]) bestIdx = i;
            }

            int[] classAngles = [0, 90, 180, 270];
            return new AiOrientationResult(true, classAngles[bestIdx], vals[bestIdx]);
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("AI-VISION", "DocOrientation inference failed", ex);
            return default;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(inputBuf);
        }
    }

    public static void Dispose()
    {
        lock (InitSync)
        {
            try { _alignerSession?.Dispose(); } catch { }
            try { _oriSession?.Dispose(); } catch { }
            _alignerSession = null;
            _oriSession = null;
            _alignerLoadAttempted = false;
            _oriLoadAttempted = false;
        }
    }
}
