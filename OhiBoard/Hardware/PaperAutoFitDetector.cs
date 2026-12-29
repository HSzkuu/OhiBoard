namespace OhiBoard.Hardware;

public sealed record PaperAutoFitResult(
    bool Success,
    double RotationDeg,
    double Zoom,
    double PanX,
    double PanY,
    double PaperAreaRatio,
    string Message,
    bool IsWholePaper = false);

/// <summary>
/// Fast, zero-dependency computer-vision paper detector for document cameras (&lt;12ms on CPU).
/// Detects bright paper against the desk surface using Otsu adaptive thresholding, 3x3 morphological cleanup,
/// largest connected-component segmentation, PCA principal-axis orientation, and 1%-99% trimmed oriented bounding box,
/// then computes exact WPF Scale -&gt; Rotate -&gt; Translate parameters so the paper fills the viewport cleanly.
/// </summary>
public static class PaperAutoFitDetector
{
    /// <summary>
    /// Fast focus-sharpness metric (&lt;0.4ms): mean squared gradient energy on a centered 120x90 grid.
    /// Peaks sharply when the document camera autofocus motor finishes locking crisp text!
    /// </summary>
    public static double ComputeFocusSharpness(byte[] bgra, int frameW, int frameH, int stride)
    {
        if (bgra == null || frameW < 160 || frameH < 120 || stride < frameW * 4) return 0;

        const int gw = 120;
        const int gh = 90;
        int x0 = frameW / 6;
        int y0 = frameH / 6;
        int roiW = frameW - x0 * 2;
        int roiH = frameH - y0 * 2;

        byte[] lum = new byte[gw * gh];
        unsafe
        {
            fixed (byte* src = bgra)
            {
                for (int y = 0; y < gh; y++)
                {
                    int sy = y0 + (int)((long)y * roiH / gh);
                    byte* row = src + sy * stride;
                    int dst = y * gw;
                    for (int x = 0; x < gw; x++)
                    {
                        int sx = x0 + (int)((long)x * roiW / gw);
                        byte* p = row + sx * 4;
                        lum[dst + x] = (byte)((p[2] + (p[1] << 1) + p[0]) >> 2);
                    }
                }
            }
        }

        double energy = 0;
        int count = 0;
        for (int y = 1; y < gh - 1; y++)
        {
            int row = y * gw;
            for (int x = 1; x < gw - 1; x++)
            {
                int idx = row + x;
                int dx = lum[idx + 1] - lum[idx - 1];
                int dy = lum[idx + gw] - lum[idx - gw];
                energy += dx * dx + dy * dy;
                count++;
            }
        }
        return count > 0 ? energy / count : 0;
    }

    public static PaperAutoFitResult DetectAndComputeTransform(
        byte[] bgra,
        int frameW,
        int frameH,
        int stride,
        double viewportW,
        double viewportH,
        double currentRotationDeg,
        bool mirrorH,
        int maxGridWidth = 240)
    {
        if (bgra == null || frameW < 160 || frameH < 120 || stride < frameW * 4 || viewportW < 100 || viewportH < 100)
        {
            return new PaperAutoFitResult(false, currentRotationDeg, 1.0, 0, 0, 0, "当前暂无可识别的展台画面");
        }

        // 1. Downsample frame to hardware-adaptive working grid (180..240px wide)
        int dw = Math.Min(Math.Clamp(maxGridWidth, 140, 280), frameW);
        int dh = Math.Max(60, (int)Math.Round(dw * (double)frameH / frameW));
        int totalPx = dw * dh;
        byte[] score = new byte[totalPx];
        int[] hist = new int[256];

        unsafe
        {
            fixed (byte* src = bgra)
            {
                for (int y = 0; y < dh; y++)
                {
                    int sy = (int)((long)y * frameH / dh);
                    byte* row = src + sy * stride;
                    int dstRow = y * dw;
                    for (int x = 0; x < dw; x++)
                    {
                        int sx = (int)((long)x * frameW / dw);
                        byte* p = row + sx * 4;
                        int b = p[0];
                        int g = p[1];
                        int r = p[2];

                        // Whiteness score: high luminance + low color saturation favors white/cream paper over colored desks
                        int luma = (77 * r + 150 * g + 29 * b) >> 8;
                        int maxC = Math.Max(r, Math.Max(g, b));
                        int minC = Math.Min(r, Math.Min(g, b));
                        int sat = maxC - minC;
                        int v = luma - ((sat * 11) >> 4);
                        if (v < 0) v = 0;
                        else if (v > 255) v = 255;

                        byte vb = (byte)v;
                        score[dstRow + x] = vb;
                        hist[vb]++;
                    }
                }
            }
        }

        // 2. Otsu optimal threshold
        double sumAll = 0;
        for (int i = 0; i < 256; i++) sumAll += (double)i * hist[i];

        double sumB = 0;
        int wB = 0;
        double maxVar = -1.0;
        int bestT = 128;
        double bestMeanFg = 0, bestMeanBg = 0;

        for (int t = 0; t < 255; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;
            int wF = totalPx - wB;
            if (wF == 0) break;

            sumB += (double)t * hist[t];
            double mB = sumB / wB;
            double mF = (sumAll - sumB) / wF;
            double diff = mB - mF;
            double varBetween = (double)wB * wF * diff * diff;
            if (varBetween > maxVar)
            {
                maxVar = varBetween;
                bestT = t;
                bestMeanBg = mB;
                bestMeanFg = mF;
            }
        }

        double contrast = bestMeanFg - bestMeanBg;
        if (contrast < 18.0 || bestMeanFg < 90.0)
        {
            return new PaperAutoFitResult(false, currentRotationDeg, 1.0, 0, 0, 0,
                "未检测到明显纸张对比（画面过暗或背景与纸张颜色过近）");
        }

        // Slightly relax threshold downward by 10% of contrast to include faint text/lines on paper
        int thresh = Math.Clamp(bestT - (int)Math.Round(contrast * 0.10), 40, 235);
        byte[] mask = new byte[totalPx];
        for (int i = 0; i < totalPx; i++)
        {
            mask[i] = score[i] >= thresh ? (byte)1 : (byte)0;
        }

        // 3. One-pass 3x3 morphological majority filter (fills printed text gaps & removes specular dots)
        byte[] clean = new byte[totalPx];
        for (int y = 1; y < dh - 1; y++)
        {
            int row = y * dw;
            for (int x = 1; x < dw - 1; x++)
            {
                int idx = row + x;
                int sum =
                    mask[idx - dw - 1] + mask[idx - dw] + mask[idx - dw + 1] +
                    mask[idx - 1]      + mask[idx]      + mask[idx + 1] +
                    mask[idx + dw - 1] + mask[idx + dw] + mask[idx + dw + 1];
                clean[idx] = sum >= 5 ? (byte)1 : (byte)0;
            }
        }

        // 4. 4-connected BFS to extract the largest paper component
        int[] labels = new int[totalPx];
        int[] queue = new int[totalPx];
        int curLabel = 0;
        int bestLabel = 0;
        int bestCount = 0;

        for (int i = 0; i < totalPx; i++)
        {
            if (clean[i] == 0 || labels[i] != 0) continue;
            curLabel++;
            int head = 0, tail = 0;
            queue[tail++] = i;
            labels[i] = curLabel;

            while (head < tail)
            {
                int p = queue[head++];
                int px = p % dw;
                int py = p / dw;

                if (px > 0 && clean[p - 1] != 0 && labels[p - 1] == 0) { labels[p - 1] = curLabel; queue[tail++] = p - 1; }
                if (px + 1 < dw && clean[p + 1] != 0 && labels[p + 1] == 0) { labels[p + 1] = curLabel; queue[tail++] = p + 1; }
                if (py > 0 && clean[p - dw] != 0 && labels[p - dw] == 0) { labels[p - dw] = curLabel; queue[tail++] = p - dw; }
                if (py + 1 < dh && clean[p + dw] != 0 && labels[p + dw] == 0) { labels[p + dw] = curLabel; queue[tail++] = p + dw; }
            }

            if (tail > bestCount)
            {
                bestCount = tail;
                bestLabel = curLabel;
            }
        }

        double areaRatio = (double)bestCount / totalPx;
        if (bestLabel == 0 || areaRatio < 0.035)
        {
            return new PaperAutoFitResult(false, currentRotationDeg, 1.0, 0, 0, areaRatio,
                "未检测到足够大的纸张区域，请将纸张平放于镜头下方");
        }

        if (areaRatio > 0.92)
        {
            double snapped = SnapNearest90(currentRotationDeg);
            return new PaperAutoFitResult(true, snapped, 1.0, 0, 0, areaRatio,
                $"纸张已充满画面（占比 {areaRatio * 100:0}%），已自动居中复原",
                IsWholePaper: true);
        }

        // 5. Compute centroid & 2nd-order central moments (PCA principal axis) in original frame pixel coords
        double scaleX = (double)frameW / dw;
        double scaleY = (double)frameH / dh;
        double sumX = 0, sumY = 0;

        for (int i = 0; i < totalPx; i++)
        {
            if (labels[i] != bestLabel) continue;
            sumX += (i % dw + 0.5) * scaleX;
            sumY += (i / dw + 0.5) * scaleY;
        }
        double cx = sumX / bestCount;
        double cy = sumY / bestCount;

        double mu20 = 0, mu02 = 0, mu11 = 0;
        for (int i = 0; i < totalPx; i++)
        {
            if (labels[i] != bestLabel) continue;
            double dx = (i % dw + 0.5) * scaleX - cx;
            double dy = (i / dw + 0.5) * scaleY - cy;
            mu20 += dx * dx;
            mu02 += dy * dy;
            mu11 += dx * dy;
        }

        double thetaRad = 0.5 * Math.Atan2(2.0 * mu11, mu20 - mu02);
        double cosT = Math.Cos(thetaRad);
        double sinT = Math.Sin(thetaRad);

        // 6. Project component pixels onto principal axes with 1% outlier trim (robust against fingers/pens on edges!)
        double[] uVals = new double[bestCount];
        double[] vVals = new double[bestCount];
        int k = 0;
        for (int i = 0; i < totalPx; i++)
        {
            if (labels[i] != bestLabel) continue;
            double x = (i % dw + 0.5) * scaleX;
            double y = (i / dw + 0.5) * scaleY;
            uVals[k] = x * cosT + y * sinT;
            vVals[k] = -x * sinT + y * cosT;
            k++;
        }

        Array.Sort(uVals);
        Array.Sort(vVals);
        int lo = Math.Clamp((int)(bestCount * 0.01), 0, bestCount - 1);
        int hi = Math.Clamp((int)(bestCount * 0.99), lo, bestCount - 1);

        double uMin = uVals[lo], uMax = uVals[hi];
        double vMin = vVals[lo], vMax = vVals[hi];
        double obbW = Math.Max(20.0, uMax - uMin);
        double obbH = Math.Max(20.0, vMax - vMin);

        double uMid = (uMin + uMax) * 0.5;
        double vMid = (vMin + vMax) * 0.5;
        double boxCx = uMid * cosT - vMid * sinT;
        double boxCy = uMid * sinT + vMid * cosT;

        // Ensure obbW is the longer paper edge and thetaDeg is its angle in frame space
        double longAxisDeg = thetaRad * 180.0 / Math.PI;
        if (obbH > obbW)
        {
            (obbW, obbH) = (obbH, obbW);
            longAxisDeg += 90.0;
        }

        // Account for horizontal mirror (ScaleX = -zoom runs BEFORE RotateTransform)
        double effectiveAxisDeg = mirrorH ? -longAxisDeg : longAxisDeg;

        // 7. Align paper's longer edge with screen's longer edge (landscape viewport -> horizontal 0°/180°)
        bool viewportIsLandscape = viewportW >= viewportH;
        double targetAxisDeg = viewportIsLandscape ? 0.0 : 90.0;
        double rotCandA = NormalizeAngle(targetAxisDeg - effectiveAxisDeg);
        double rotCandB = NormalizeAngle(rotCandA + 180.0);

        // Pick whichever 180°-equivalent orientation is closer to current rotation (avoids unexpected upside-down flips!)
        double targetRot = Math.Abs(ShortestAngleDelta(currentRotationDeg, rotCandA)) <= Math.Abs(ShortestAngleDelta(currentRotationDeg, rotCandB))
            ? rotCandA
            : rotCandB;

        // Snap within ±2.8° of cardinal right angles so straight papers stay crisp & orthogonal
        double snappedCard = SnapNearest90(targetRot);
        if (Math.Abs(ShortestAngleDelta(targetRot, snappedCard)) <= 2.8)
        {
            targetRot = snappedCard;
        }
        targetRot = Math.Round(targetRot, 1);

        // 8. Compute exact WPF Zoom + Pan for VideoImage (Stretch=Uniform) inside CameraTransformLayer (Scale -> Rotate -> Translate)
        double baseScale = Math.Min(viewportW / frameW, viewportH / frameH);
        double dispLong = obbW * baseScale;
        double dispShort = obbH * baseScale;

        double targetW = viewportIsLandscape ? dispLong : dispShort;
        double targetH = viewportIsLandscape ? dispShort : dispLong;

        const double fillMargin = 0.94; // Leave clean 3% breathing margin around paper edges
        double zoom = Math.Min((viewportW * fillMargin) / Math.Max(1.0, targetW),
                               (viewportH * fillMargin) / Math.Max(1.0, targetH));
        zoom = Math.Clamp(zoom, 1.0, 5.5);

        // Center paper OBB in viewport: Scale(±zoom, zoom) -> Rotate(targetRot) -> Translate(panX, panY)
        double localDx = (boxCx - frameW * 0.5) * baseScale;
        double localDy = (boxCy - frameH * 0.5) * baseScale;
        double scaledDx = (mirrorH ? -zoom : zoom) * localDx;
        double scaledDy = zoom * localDy;

        double rotRad = targetRot * Math.PI / 180.0;
        double cosR = Math.Cos(rotRad);
        double sinR = Math.Sin(rotRad);
        double rx = scaledDx * cosR - scaledDy * sinR;
        double ry = scaledDx * sinR + scaledDy * cosR;

        double panX = -rx;
        double panY = -ry;

        // Verify whole-paper rectangularity so partial hands/glare aren't mistaken for a full sheet during auto-fit
        double actualAreaPx = bestCount * scaleX * scaleY;
        double obbAreaPx = Math.Max(1.0, obbW * obbH);
        double rectangularity = actualAreaPx / obbAreaPx;
        bool isWholePaper = areaRatio >= 0.06 && rectangularity >= 0.60;

        return new PaperAutoFitResult(
            true,
            targetRot,
            zoom,
            panX,
            panY,
            areaRatio,
            $"已识别纸张并满屏适配：旋转 {targetRot:0.#}° · 缩放 {zoom * 100:0}%",
            IsWholePaper: isWholePaper);
    }

    private static double NormalizeAngle(double deg)
    {
        double a = deg % 360.0;
        return a < 0 ? a + 360.0 : a;
    }

    private static double ShortestAngleDelta(double fromDeg, double toDeg)
    {
        double d = (toDeg - fromDeg) % 360.0;
        if (d > 180.0) d -= 360.0;
        if (d < -180.0) d += 360.0;
        return d;
    }

    private static double SnapNearest90(double deg)
    {
        double snapped = Math.Round(NormalizeAngle(deg) / 90.0) * 90.0;
        return NormalizeAngle(snapped);
    }
}
