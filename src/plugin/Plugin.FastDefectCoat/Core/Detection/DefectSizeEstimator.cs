using System;
using Plugin.FastDefectCoat.Core.Visualization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 候选有效尺寸与尺寸因子估算：
    /// 以检测阶段输出的候选支撑掩码（WorkMaskRuns 有效工作像素换算源像素²）为尺寸主来源；
    /// 仅当支撑掩码面积明显小于源像素局部窗口等效面积（掩码跨 ROI 平移/量化分裂导致塌缩）时，
    /// 用局部窗口+长度补偿的等效面积做稳定性兜底（不改变正常大长条区域的面积语义）。
    /// 尺寸因子为有界单调软因子：minF+(maxF-minF)*A/(A+HalfArea)。
    /// </summary>
    internal static class DefectSizeEstimator
    {
        private const int WindowRadiusSourcePx = 48;
        private const double NoiseSigmaMultiple = 1.5;
        private const double MinThresholdGray = 1.0;
        private const double SpanCompensationRatio = 1.25;
        private const double SpanCompensationMax = 32.0;
        private const double StabilizeMaskLocalRatio = 0.5;

        // 线程本地窗口/环带缓冲：多候选并行评分时各线程复用，避免逐候选分配与全排序
        [ThreadStatic] private static float[] tlsWindow;
        [ThreadStatic] private static double[] tlsRing;
        [ThreadStatic] private static double[] tlsDev;
        [ThreadStatic] private static int[] tlsHist;

        public static double ComputeSizeFactor(double areaPx2)
        {
            double half = GrayHillDetectionParams.DefaultSizeHalfAreaPx2;
            double minF = GrayHillDetectionParams.DefaultSizeMinFactor;
            double maxF = GrayHillDetectionParams.DefaultSizeMaxFactor;
            double a = areaPx2 > 0 && !double.IsNaN(areaPx2) && !double.IsInfinity(areaPx2) ? areaPx2 : 0;
            double u = a / (a + half);
            return minF + (maxF - minF) * u;
        }

        /// <summary>候选有效面积（源像素²）：支撑掩码面积为主，局部窗口+长度补偿仅做塌缩兜底。</summary>
        public static double ComputeEffectiveAreaPx2(GraySurfaceData data, GrayRoiSource source, GrayRefinedDefectRegion region,
            out double maskArea, out double localArea)
        {
            maskArea = 0;
            localArea = 0;
            if (region == null || data == null) return 0;
            maskArea = ComputeSupportMaskArea(data, region);
            localArea = ComputeLocalStableArea(data, source, region);
            double area;
            if (maskArea > 0 && !double.IsNaN(maskArea) && !double.IsInfinity(maskArea))
            {
                if (localArea > 0 && maskArea < localArea * StabilizeMaskLocalRatio)
                    area = localArea;
                else
                    area = maskArea;
            }
            else if (localArea > 0)
            {
                area = localArea;
            }
            else
            {
                double rows = Math.Max(0, region.Row2 - region.Row1 + 1);
                double cols = Math.Max(0, region.Col2 - region.Col1 + 1);
                area = rows * cols;
            }
            if (area <= 0 || double.IsNaN(area) || double.IsInfinity(area)) return 0;
            return area;
        }

        private static double ComputeSupportMaskArea(GraySurfaceData data, GrayRefinedDefectRegion region)
        {
            if (region.WorkMaskRuns == null || region.WorkMaskRuns.Length == 0) return 0;
            int w = data.FeatureWidth;
            int h = data.FeatureHeight;
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            if (w <= 0 || h <= 0 || srcW <= 0 || srcH <= 0) return 0;
            bool[] valid = data.FeatureValid;
            long cells = 0;
            for (int i = 0; i < region.WorkMaskRuns.Length; i++)
            {
                MaskRun run = region.WorkMaskRuns[i];
                if (run.Row < 0 || run.Row >= h) continue;
                int c1 = Math.Max(0, run.Col1);
                int c2 = Math.Min(w - 1, run.Col2);
                if (c2 < c1) continue;
                int off = run.Row * w;
                for (int x = c1; x <= c2; x++)
                {
                    if (valid == null || (off + x < valid.Length && valid[off + x])) cells++;
                }
            }
            if (cells <= 0) return 0;
            double sx = (double)srcW / w;
            double sy = (double)srcH / h;
            return cells * sx * sy;
        }

        /// <summary>源像素局部窗口质量等效面积（峰中心固定窗口 + 环带背景 + 长度补偿），仅用于掩码塌缩兜底/稳定性校正。</summary>
        private static double ComputeLocalStableArea(GraySurfaceData data, GrayRoiSource source, GrayRefinedDefectRegion region)
        {
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            if (srcW <= 0 || srcH <= 0) return 0;
            int cx = region.PeakCol - data.SourceCol0;
            int cy = region.PeakRow - data.SourceRow0;
            if (cx < 0 || cx >= srcW || cy < 0 || cy >= srcH) return 0;
            int radius = WindowRadiusSourcePx;
            int ringR = Math.Min(Math.Max(radius + 8, (int)Math.Round(radius * 1.5)), Math.Max(srcW, srcH));
            int x0 = Math.Max(0, cx - ringR);
            int x1 = Math.Min(srcW - 1, cx + ringR);
            int y0 = Math.Max(0, cy - ringR);
            int y1 = Math.Min(srcH - 1, cy + ringR);
            int ww = x1 - x0 + 1;
            int wh = y1 - y0 + 1;
            if (ww <= 0 || wh <= 0) return 0;
            float[] win = RentWindow(ww * wh);
            if (!FillWindow(data, source, x0, y0, ww, wh, win)) return 0;
            byte[] srcBytes = source != null ? source.GrayBytes : null;
            if (srcBytes == null) srcBytes = data.SourceGrayBytes;
            int srcPixelCount = srcW * srcH;
            bool managedBytes = srcBytes != null && srcBytes.Length >= srcPixelCount;
            float[] srcFloats = source != null ? source.Gray : null;
            if (srcFloats == null) srcFloats = data.SourceGray;
            bool managedFloats = !managedBytes && srcFloats != null && srcFloats.Length >= srcPixelCount;
            bool pointerMode = !managedBytes && !managedFloats && source != null && source.HasNativePointer;
            bool byteMode = managedBytes || (pointerMode && !source.PixelIsFloat);
            int lcx = cx - x0;
            int lcy = cy - y0;
            int ringR2 = ringR * ringR;
            int radius2 = radius * radius;
            double[] ring = RentBuffer(ref tlsRing, ww * wh);
            int ringCount = 0;
            // 只遍历外接圆覆盖的行/列区间，环带像素顺序与原整窗扫描一致（逐行、列升序）
            int ringY0 = Math.Max(0, lcy - ringR);
            int ringY1 = Math.Min(wh - 1, lcy + ringR);
            for (int y = ringY0; y <= ringY1; y++)
            {
                int dy = y - lcy;
                int dy2 = dy * dy;
                int outer2 = ringR2 - dy2;
                if (outer2 < 0) continue;
                int outerDx = SqrtFloor(outer2);
                int xL = Math.Max(0, lcx - outerDx);
                int xR = Math.Min(ww - 1, lcx + outerDx);
                if (xL > xR) continue;
                int off = y * ww;
                if (dy2 >= radius2)
                {
                    for (int x = xL; x <= xR; x++)
                    {
                        double g = win[off + x];
                        if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                        ring[ringCount++] = g;
                    }
                }
                else
                {
                    int innerDx = SqrtCeil(radius2 - dy2);
                    int leftR = Math.Min(xR, lcx - innerDx);
                    for (int x = xL; x <= leftR; x++)
                    {
                        double g = win[off + x];
                        if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                        ring[ringCount++] = g;
                    }
                    int rightL = Math.Max(xL, lcx + innerDx);
                    for (int x = rightL; x <= xR; x++)
                    {
                        double g = win[off + x];
                        if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                        ring[ringCount++] = g;
                    }
                }
            }
            if (ringCount < 16) return 0;
            double bg;
            double noise;
            if (byteMode)
            {
                // 字节源灰度 0~255 整数值：用 256 桶直方图取中位数，与排序取中位结果完全等价
                int[] hist = RentHist();
                for (int i = 0; i < ringCount; i++)
                {
                    int v = (int)ring[i];
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    hist[v]++;
                }
                int bgInt = HistMedian(hist, ringCount);
                bg = bgInt;
                Array.Clear(hist, 0, 256);
                for (int i = 0; i < ringCount; i++)
                {
                    int v = (int)ring[i] - bgInt;
                    if (v < 0) v = -v;
                    if (v > 255) v = 255;
                    hist[v]++;
                }
                noise = HistMedian(hist, ringCount) * 1.4826;
                Array.Clear(hist, 0, 256);
            }
            else
            {
                bg = SelectKth(ring, ringCount, ringCount / 2);
                double[] dev = RentBuffer(ref tlsDev, ringCount);
                for (int i = 0; i < ringCount; i++) dev[i] = Math.Abs(ring[i] - bg);
                noise = SelectKth(dev, ringCount, ringCount / 2) * 1.4826;
            }
            if (double.IsNaN(noise) || noise < 0) noise = 0;
            double threshold = Math.Max(MinThresholdGray, NoiseSigmaMultiple * noise);
            double sign = region.IsLight ? 1.0 : -1.0;
            double peak = 0;
            double mass = 0;
            int diskY0 = Math.Max(0, lcy - radius);
            int diskY1 = Math.Min(wh - 1, lcy + radius);
            for (int y = diskY0; y <= diskY1; y++)
            {
                int dy = y - lcy;
                int dy2 = dy * dy;
                int inside2 = radius2 - dy2;
                if (inside2 < 0) continue;
                int dxLimit = SqrtFloor(inside2);
                int xL = Math.Max(0, lcx - dxLimit);
                int xR = Math.Min(ww - 1, lcx + dxLimit);
                int off = y * ww;
                for (int x = xL; x <= xR; x++)
                {
                    double g = win[off + x];
                    if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                    double con = sign * (g - bg);
                    if (con > peak) peak = con;
                    if (con > threshold) mass += con - threshold;
                }
            }
            if (peak <= threshold) return 0;
            double equivArea = mass / Math.Max(peak - threshold, 1e-6);
            double span = Math.Max((double)(region.Col2 - region.Col1 + 1), (double)(region.Row2 - region.Row1 + 1));
            double windowExtent = 2.0 * radius;
            if (equivArea > 0 && span > windowExtent * SpanCompensationRatio)
                equivArea *= Math.Min(span / windowExtent, SpanCompensationMax);
            return equivArea > 0 ? equivArea : 0;
        }

        private static int SqrtFloor(int v)
        {
            if (v <= 0) return 0;
            int r = (int)Math.Sqrt(v);
            while ((long)(r + 1) * (r + 1) <= v) r++;
            while ((long)r * r > v) r--;
            return r;
        }

        private static int SqrtCeil(int v)
        {
            if (v <= 0) return 0;
            int f = SqrtFloor(v);
            return (long)f * f == v ? f : f + 1;
        }

        private static int[] RentHist()
        {
            int[] hist = tlsHist;
            if (hist == null)
            {
                hist = new int[256];
                tlsHist = hist;
            }
            return hist;
        }

        private static int HistMedian(int[] hist, int count)
        {
            int mid = count / 2;
            int acc = 0;
            for (int v = 0; v < 256; v++)
            {
                acc += hist[v];
                if (acc > mid) return v;
            }
            return 255;
        }

        private static float[] RentWindow(int count)
        {
            float[] buf = tlsWindow;
            if (buf == null || buf.Length < count)
            {
                buf = new float[count];
                tlsWindow = buf;
            }
            return buf;
        }

        private static double[] RentBuffer(ref double[] slot, int count)
        {
            double[] buf = slot;
            if (buf == null || buf.Length < count)
            {
                buf = new double[count];
                slot = buf;
            }
            return buf;
        }

        /// <summary>返回有序序列第 k 小的值（与完整排序后取 [k] 完全等价），三路快排选择处理重复值。</summary>
        private static double SelectKth(double[] a, int count, int k)
        {
            int lo = 0;
            int hi = count - 1;
            while (lo < hi)
            {
                if (hi - lo <= 16)
                {
                    InsertionSort(a, lo, hi);
                    return a[k];
                }
                double pivot = MedianOfThree(a[lo], a[(lo + hi) >> 1], a[hi]);
                int lt = lo;
                int i = lo;
                int gt = hi;
                while (i <= gt)
                {
                    double v = a[i];
                    if (v < pivot)
                    {
                        a[i] = a[lt];
                        a[lt] = v;
                        lt++;
                        i++;
                    }
                    else if (v > pivot)
                    {
                        a[i] = a[gt];
                        a[gt] = v;
                        gt--;
                    }
                    else
                    {
                        i++;
                    }
                }
                if (k < lt) hi = lt - 1;
                else if (k > gt) lo = gt + 1;
                else return pivot;
            }
            return a[k];
        }

        private static void InsertionSort(double[] a, int lo, int hi)
        {
            for (int i = lo + 1; i <= hi; i++)
            {
                double v = a[i];
                int j = i - 1;
                while (j >= lo && a[j] > v)
                {
                    a[j + 1] = a[j];
                    j--;
                }
                a[j + 1] = v;
            }
        }

        private static double MedianOfThree(double a, double b, double c)
        {
            if (a < b)
            {
                if (b < c) return b;
                return a < c ? c : a;
            }
            if (a < c) return a;
            return b < c ? c : b;
        }

        private static bool FillWindow(GraySurfaceData data, GrayRoiSource source, int x0, int y0, int ww, int wh, float[] win)
        {
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            byte[] bytes = source != null ? source.GrayBytes : null;
            if (bytes == null) bytes = data.SourceGrayBytes;
            float[] floats = source != null ? source.Gray : null;
            if (floats == null) floats = data.SourceGray;
            if (bytes != null && bytes.Length >= srcW * srcH)
            {
                for (int y = 0; y < wh; y++)
                {
                    int srcOff = (y0 + y) * srcW + x0;
                    int dstOff = y * ww;
                    for (int x = 0; x < ww; x++) win[dstOff + x] = bytes[srcOff + x];
                }
                return true;
            }
            if (floats != null && floats.Length >= srcW * srcH)
            {
                for (int y = 0; y < wh; y++)
                {
                    int srcOff = (y0 + y) * srcW + x0;
                    int dstOff = y * ww;
                    for (int x = 0; x < ww; x++) win[dstOff + x] = floats[srcOff + x];
                }
                return true;
            }
            if (source != null && source.HasNativePointer)
            {
                int stride = source.Stride;
                if (!source.PixelIsFloat)
                {
                    unsafe
                    {
                        byte* basePtr = (byte*)source.PixelPointer.ToPointer();
                        for (int y = 0; y < wh; y++)
                        {
                            byte* rowPtr = basePtr + (long)(y0 + y) * stride + x0;
                            int dstOff = y * ww;
                            for (int x = 0; x < ww; x++) win[dstOff + x] = rowPtr[x];
                        }
                    }
                    return true;
                }
                unsafe
                {
                    float* basePtr = (float*)source.PixelPointer.ToPointer();
                    long rowStride = stride;
                    for (int y = 0; y < wh; y++)
                    {
                        float* rowPtr = basePtr + (long)(y0 + y) * rowStride + x0;
                        int dstOff = y * ww;
                        for (int x = 0; x < ww; x++) win[dstOff + x] = rowPtr[x];
                    }
                }
                return true;
            }
            return false;
        }
    }
}
