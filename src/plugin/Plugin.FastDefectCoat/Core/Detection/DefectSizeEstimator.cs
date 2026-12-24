using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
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
            float[] win = CopyWindow(data, source, x0, y0, ww, wh);
            if (win == null) return 0;
            int lcx = cx - x0;
            int lcy = cy - y0;
            List<double> ring = new List<double>();
            for (int y = 0; y < wh; y++)
            {
                int dy = y - lcy;
                int off = y * ww;
                for (int x = 0; x < ww; x++)
                {
                    int dx = x - lcx;
                    int d2 = dx * dx + dy * dy;
                    if (d2 > ringR * ringR || d2 < radius * radius) continue;
                    double g = win[off + x];
                    if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                    ring.Add(g);
                }
            }
            if (ring.Count < 16) return 0;
            ring.Sort();
            double bg = ring[ring.Count / 2];
            List<double> dev = new List<double>(ring.Count);
            for (int i = 0; i < ring.Count; i++) dev.Add(Math.Abs(ring[i] - bg));
            dev.Sort();
            double noise = dev[dev.Count / 2] * 1.4826;
            if (double.IsNaN(noise) || noise < 0) noise = 0;
            double threshold = Math.Max(MinThresholdGray, NoiseSigmaMultiple * noise);
            double sign = region.IsLight ? 1.0 : -1.0;
            double peak = 0;
            double mass = 0;
            for (int y = 0; y < wh; y++)
            {
                int dy = y - lcy;
                int off = y * ww;
                for (int x = 0; x < ww; x++)
                {
                    int dx = x - lcx;
                    if (dx * dx + dy * dy > radius * radius) continue;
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

        private static float[] CopyWindow(GraySurfaceData data, GrayRoiSource source, int x0, int y0, int ww, int wh)
        {
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            float[] win = new float[ww * wh];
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
                return win;
            }
            if (floats != null && floats.Length >= srcW * srcH)
            {
                for (int y = 0; y < wh; y++)
                {
                    int srcOff = (y0 + y) * srcW + x0;
                    int dstOff = y * ww;
                    for (int x = 0; x < ww; x++) win[dstOff + x] = floats[srcOff + x];
                }
                return win;
            }
            if (source != null && source.HasNativePointer)
            {
                int stride = source.Stride;
                if (!source.PixelIsFloat)
                {
                    byte[] row = new byte[ww];
                    for (int y = 0; y < wh; y++)
                    {
                        IntPtr rowPtr = IntPtr.Add(source.PixelPointer, (y0 + y) * stride + x0);
                        Marshal.Copy(rowPtr, row, 0, ww);
                        int dstOff = y * ww;
                        for (int x = 0; x < ww; x++) win[dstOff + x] = row[x];
                    }
                    return win;
                }
                float[] rowF = new float[ww];
                for (int y = 0; y < wh; y++)
                {
                    IntPtr rowPtr = IntPtr.Add(source.PixelPointer, ((y0 + y) * stride + x0) * 4);
                    Marshal.Copy(rowPtr, rowF, 0, ww);
                    Array.Copy(rowF, 0, win, y * ww, ww);
                }
                return win;
            }
            return null;
        }
    }
}
