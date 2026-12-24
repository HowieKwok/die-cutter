using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 综合明显度评分离线原型：
    /// V_eff = V_base(原始z/8.55 或剖面强度比) × SizeFactor × StructFactor × PriorFactor；
    /// score 采用近比例映射：V_eff/Vsat≤0.9 线性，顶部 0.9~0.999 连续软饱和（无中段陡跳）。
    /// 灰度对比度项保持完整动态范围主导；尺寸用有界单调因子；结构/先验因子保留低权重接口。
    /// 有效尺寸支持 workmask(默认) 与 source(源分辨率局部连通域) 两种原型模式。
    /// </summary>
    internal static partial class Program
    {
        private static double ScoreToContrastV(double score)
        {
            if (double.IsNaN(score) || score <= 0) return 0;
            if (score >= GrayHillDetectionParams.MaxCandidateScore) score = GrayHillDetectionParams.MaxCandidateScore;
            double p = 8.0 * score / Math.Max(1e-9, 1.0 - score);
            return Math.Pow(p, 1.0 / 3.0);
        }

        /// <summary>原始对比度观测量：2D 直接用统一 z/8.55，剖面来源用强度比；仅在缺失时回退旧分反推。</summary>
        private static double ExtractContrastV(GrayRefinedDefectRegion rr)
        {
            if (rr == null) return 0;
            bool is2d = rr.Source == GrayRefinedRegionSource.Hill || rr.Source == GrayRefinedRegionSource.WeakBlob;
            if (is2d)
            {
                double z = Math.Abs(rr.UnifiedZ);
                if (z > 0)
                    return z / (GrayAnomalyEnhancer.ZRef * GrayHillDetectionParams.ObviousnessReferenceThreshold);
            }
            if (rr.Significance > 0)
                return Math.Abs(rr.Significance);
            return ScoreToContrastV(rr.Score);
        }

        /// <summary>近比例单调映射：x=V_eff/Vsat，x≤0.9 时 score=x；x&gt;0.9 时 C1 连续软饱和至 0.999，无中段陡跳。</summary>
        private static double MapProportionalScore(double v, double vsat)
        {
            if (double.IsNaN(v) || v <= 0) return 0;
            if (double.IsNaN(vsat) || vsat <= 1e-6) vsat = 10.0;
            double x = v / vsat;
            if (x <= 0.9) return x >= GrayHillDetectionParams.MaxCandidateScore ? GrayHillDetectionParams.MaxCandidateScore : x;
            double k = 1.0 / (GrayHillDetectionParams.MaxCandidateScore - 0.9);
            double s = 0.9 + (GrayHillDetectionParams.MaxCandidateScore - 0.9) * (1.0 - Math.Exp(-k * (x - 0.9)));
            if (double.IsNaN(s) || s >= GrayHillDetectionParams.MaxCandidateScore) return GrayHillDetectionParams.MaxCandidateScore;
            return s;
        }

        private static double CompositeSizeFactor(double areaPx2, EvalOptions opt)
        {
            double minF = opt.SizeMinFactor;
            double maxF = opt.SizeMaxFactor;
            if (double.IsNaN(minF) || minF < 0.05) minF = 0.75;
            if (double.IsNaN(maxF) || maxF < minF) maxF = Math.Max(minF, 1.35);
            double half = opt.SizeHalfArea;
            if (double.IsNaN(half) || half <= 1e-6) half = 2000.0;
            double a = areaPx2 > 0 ? areaPx2 : 0;
            double u = a / (a + half);
            return minF + (maxF - minF) * u;
        }

        private static void ApplyCompositeScore(List<RegionInfo> regions, EvalOptions opt)
        {
            if (regions == null) return;
            for (int i = 0; i < regions.Count; i++)
            {
                RegionInfo r = regions[i];
                if (r == null) continue;
                double baseScore = r.Score;
                r.BaseScore = baseScore;
                double baseV = r.ContrastV > 0 ? r.ContrastV : ScoreToContrastV(baseScore);
                double sizeF = CompositeSizeFactor(r.EffectiveAreaPx2, opt);
                double structF = r.StructFactor > 0 ? r.StructFactor : 1.0;
                double priorF = r.PriorFactor > 0 ? r.PriorFactor : 1.0;
                double v = baseV * sizeF * structF * priorF;
                r.ContrastV = baseV;
                r.SizeFactor = sizeF;
                r.StructFactor = structF;
                r.PriorFactor = priorF;
                r.EffectiveV = v;
                r.Score = MapProportionalScore(v, opt.ScoreVSat);
            }
        }

        /// <summary>有效支撑面积（源像素²）：由精修区域工作掩码游程计数换算，避免使用 bbox 面积。</summary>
        private static double ComputeRegionEffectiveAreaPx2WorkMask(GrayRefinedDefectRegion rr, GraySurfaceData data)
        {
            if (rr == null) return 0;
            if (data != null && rr.WorkMaskRuns != null
                && data.FeatureWidth > 0 && data.FeatureHeight > 0
                && data.SourceWidth > 0 && data.SourceHeight > 0)
            {
                bool[] valid = data.FeatureValid;
                int w = data.FeatureWidth;
                int h = data.FeatureHeight;
                long cells = 0;
                for (int i = 0; i < rr.WorkMaskRuns.Length; i++)
                {
                    MaskRun run = rr.WorkMaskRuns[i];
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
                if (cells > 0)
                {
                    double sx = (double)data.SourceWidth / w;
                    double sy = (double)data.SourceHeight / h;
                    return cells * sx * sy;
                }
            }
            double rows = Math.Max(0, rr.Row2 - rr.Row1 + 1);
            double cols = Math.Max(0, rr.Col2 - rr.Col1 + 1);
            return rows * cols;
        }

        /// <summary>源分辨率峰值局部支撑面积：以候选峰为中心固定半径窗口，环带中值作局部背景，
        /// 按峰值对比度分数阈值取包含峰值的连通域。不依赖候选合并 bbox 与工作网格，避免 ROI 平移引起面积跳变。</summary>
        private static double ComputeSourceLocalEffectiveAreaPx2(GrayRefinedDefectRegion rr, GraySurfaceData data,
            GrayRoiSource source, EvalOptions opt)
        {
            if (rr == null || data == null) return 0;
            byte[] bytes = source != null ? source.GrayBytes : null;
            if (bytes == null) bytes = data.SourceGrayBytes;
            float[] floats = source != null ? source.Gray : null;
            if (floats == null) floats = data.SourceGray;
            bool hasPix = bytes != null && bytes.Length > 0;
            if (!hasPix && (floats == null || floats.Length == 0)) return 0;
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            if (srcW <= 0 || srcH <= 0) return 0;
            int stride = source != null && source.Stride > 0 ? source.Stride : srcW;
            int centerX = rr.PeakCol - data.SourceCol0;
            int centerY = rr.PeakRow - data.SourceRow0;
            if (centerX < 0 || centerX >= srcW || centerY < 0 || centerY >= srcH) return 0;
            int radius = opt.SizeLocalRadius;
            if (radius < 8) radius = 8;
            if (radius > 160) radius = 160;
            int windowR = radius;
            int ringR = Math.Min(Math.Max(radius + 8, (int)Math.Round(radius * 1.5)), Math.Max(srcW, srcH));
            int x0 = Math.Max(0, centerX - ringR), x1 = Math.Min(srcW - 1, centerX + ringR);
            int y0 = Math.Max(0, centerY - ringR), y1 = Math.Min(srcH - 1, centerY + ringR);
            List<double> ring = new List<double>();
            for (int y = y0; y <= y1; y++)
            {
                int rowOff = y * stride;
                int dy = y - centerY;
                for (int x = x0; x <= x1; x++)
                {
                    int dx = x - centerX;
                    int d2 = dx * dx + dy * dy;
                    if (d2 > ringR * ringR || d2 < windowR * windowR) continue;
                    int idx = rowOff + x;
                    double g;
                    if (hasPix)
                    {
                        if (idx < 0 || idx >= bytes.Length) continue;
                        g = bytes[idx];
                    }
                    else
                    {
                        if (idx < 0 || idx >= floats.Length) continue;
                        g = floats[idx];
                    }
                    if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                    ring.Add(g);
                }
            }
            if (ring.Count < 16) return 0;
            ring.Sort();
            double bg = ring[ring.Count / 2];
            double sign = rr.IsLight ? 1.0 : -1.0;
            int wx0 = Math.Max(0, centerX - 4), wx1 = Math.Min(srcW - 1, centerX + 4);
            int wy0 = Math.Max(0, centerY - 4), wy1 = Math.Min(srcH - 1, centerY + 4);
            double peakContrast = 0;
            int peakX = -1, peakY = -1;
            for (int y = wy0; y <= wy1; y++)
            {
                int rowOff = y * stride;
                for (int x = wx0; x <= wx1; x++)
                {
                    int idx = rowOff + x;
                    double g = hasPix ? bytes[idx] : floats[idx];
                    if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                    double con = sign * (g - bg);
                    if (con > peakContrast) { peakContrast = con; peakX = x; peakY = y; }
                }
            }
            if (peakContrast <= 0 || peakX < 0) return 0;
            double fraction = opt.SizeLocalFraction;
            if (double.IsNaN(fraction) || fraction <= 0.05 || fraction >= 0.95) fraction = 0.35;
            double thr = peakContrast * fraction;
            if (thr < 1.0) thr = 1.0;
            int bx0 = Math.Max(0, peakX - windowR), bx1 = Math.Min(srcW - 1, peakX + windowR);
            int by0 = Math.Max(0, peakY - windowR), by1 = Math.Min(srcH - 1, peakY + windowR);
            int bw = bx1 - bx0 + 1, bh = by1 - by0 + 1;
            bool[] inside = new bool[bw * bh];
            for (int y = by0; y <= by1; y++)
            {
                int rowOff = y * stride;
                int bOff = (y - by0) * bw;
                int dy = y - peakY;
                for (int x = bx0; x <= bx1; x++)
                {
                    int dx = x - peakX;
                    if (dx * dx + dy * dy > windowR * windowR) continue;
                    int idx = rowOff + x;
                    double g = hasPix ? bytes[idx] : floats[idx];
                    if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                    if (sign * (g - bg) >= thr) inside[bOff + (x - bx0)] = true;
                }
            }
            int psx = peakX - bx0, psy = peakY - by0;
            if (psx < 0 || psy < 0 || psx >= bw || psy >= bh || !inside[psy * bw + psx]) return 0;
            bool[] seen = new bool[bw * bh];
            int[] q = new int[bw * bh];
            int head = 0, tail = 0;
            int startIdx = psy * bw + psx;
            q[tail++] = startIdx;
            seen[startIdx] = true;
            int count = 0;
            while (head < tail)
            {
                int cur = q[head++];
                count++;
                int cy = cur / bw;
                int cx = cur - cy * bw;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = cy + dy;
                    if (ny < 0 || ny >= bh) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        int nx = cx + dx;
                        if (nx < 0 || nx >= bw) continue;
                        int ni = ny * bw + nx;
                        if (!inside[ni] || seen[ni]) continue;
                        seen[ni] = true;
                        q[tail++] = ni;
                    }
                }
            }
            return count > 0 ? count : 0;
        }

        /// <summary>源分辨率连续质量等效面积：固定峰窗口内同极性对比度超过噪声阈值部分的积分除以（峰-阈值），
        /// 避免硬阈值连通域在 ROI 平移/邻近缺陷下跳变；单位源像素²。</summary>
        private static double ComputeSourceMassEffectiveAreaPx2(GrayRefinedDefectRegion rr, GraySurfaceData data,
            GrayRoiSource source, EvalOptions opt)
        {
            if (rr == null || data == null) return 0;
            byte[] bytes = source != null ? source.GrayBytes : null;
            if (bytes == null) bytes = data.SourceGrayBytes;
            float[] floats = source != null ? source.Gray : null;
            if (floats == null) floats = data.SourceGray;
            bool hasPix = bytes != null && bytes.Length > 0;
            if (!hasPix && (floats == null || floats.Length == 0)) return 0;
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            if (srcW <= 0 || srcH <= 0) return 0;
            int stride = source != null && source.Stride > 0 ? source.Stride : srcW;
            int centerX = rr.PeakCol - data.SourceCol0;
            int centerY = rr.PeakRow - data.SourceRow0;
            if (centerX < 0 || centerX >= srcW || centerY < 0 || centerY >= srcH) return 0;
            int radius = opt.SizeLocalRadius;
            if (radius < 8) radius = 8;
            if (radius > 160) radius = 160;
            int ringR = Math.Min(Math.Max(radius + 8, (int)Math.Round(radius * 1.5)), Math.Max(srcW, srcH));
            int x0 = Math.Max(0, centerX - ringR), x1 = Math.Min(srcW - 1, centerX + ringR);
            int y0 = Math.Max(0, centerY - ringR), y1 = Math.Min(srcH - 1, centerY + ringR);
            List<double> ring = new List<double>();
            for (int y = y0; y <= y1; y++)
            {
                int rowOff = y * stride;
                int dy = y - centerY;
                for (int x = x0; x <= x1; x++)
                {
                    int dx = x - centerX;
                    int d2 = dx * dx + dy * dy;
                    if (d2 > ringR * ringR || d2 < radius * radius) continue;
                    int idx = rowOff + x;
                    double g;
                    if (hasPix) { if (idx < 0 || idx >= bytes.Length) continue; g = bytes[idx]; }
                    else { if (idx < 0 || idx >= floats.Length) continue; g = floats[idx]; }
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
            double sign = rr.IsLight ? 1.0 : -1.0;
            int wx0 = Math.Max(0, centerX - radius), wx1 = Math.Min(srcW - 1, centerX + radius);
            int wy0 = Math.Max(0, centerY - radius), wy1 = Math.Min(srcH - 1, centerY + radius);
            double peak = 0;
            double thresholdBase = opt.SizeNoiseMultiple > 0 ? opt.SizeNoiseMultiple * noise : 1.5 * noise;
            double threshold = Math.Max(1.0, thresholdBase);
            double mass = 0;
            for (int y = wy0; y <= wy1; y++)
            {
                int rowOff = y * stride;
                int dy = y - centerY;
                for (int x = wx0; x <= wx1; x++)
                {
                    int dx = x - centerX;
                    if (dx * dx + dy * dy > radius * radius) continue;
                    int idx = rowOff + x;
                    double g;
                    if (hasPix) { if (idx < 0 || idx >= bytes.Length) continue; g = bytes[idx]; }
                    else { if (idx < 0 || idx >= floats.Length) continue; g = floats[idx]; }
                    if (double.IsNaN(g) || double.IsInfinity(g)) continue;
                    double con = sign * (g - bg);
                    if (con > peak) peak = con;
                    if (con > threshold) mass += con - threshold;
                }
            }
            if (peak <= threshold) return 0;
            double equivArea = mass / Math.Max(peak - threshold, 1e-6);
            // 长条/整高条带补偿：固定峰窗口只覆盖约 2R 长度；若候选主轴跨度超出窗口，则按长度比例换算总等效面积
            double span = Math.Max((double)(rr.Col2 - rr.Col1 + 1), (double)(rr.Row2 - rr.Row1 + 1));
            double windowExtent = 2.0 * radius;
            if (equivArea > 0 && span > windowExtent * 1.25)
                equivArea *= Math.Min(span / windowExtent, 32.0);
            return equivArea > 0 ? equivArea : 0;
        }

        private static double ComputeRegionEffectiveAreaPx2(GrayRefinedDefectRegion rr, GraySurfaceData data)
        {
            return ComputeRegionEffectiveAreaPx2(rr, data, null, null);
        }

        private static double ComputeRegionEffectiveAreaPx2(GrayRefinedDefectRegion rr, GraySurfaceData data,
            GrayRoiSource source, EvalOptions opt)
        {
            if (opt != null && string.Equals(opt.SizeMode, "source-mass", StringComparison.OrdinalIgnoreCase))
            {
                double massArea = ComputeSourceMassEffectiveAreaPx2(rr, data, source, opt);
                if (massArea > 0) return massArea;
            }
            if (opt != null && string.Equals(opt.SizeMode, "source", StringComparison.OrdinalIgnoreCase))
            {
                double srcArea = ComputeSourceLocalEffectiveAreaPx2(rr, data, source, opt);
                if (srcArea > 0) return srcArea;
            }
            return ComputeRegionEffectiveAreaPx2WorkMask(rr, data);
        }

        private static int RunCompositeScoreSelfCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            int failures = 0;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "COMPOSITE-CHECK 参数: minFactor={0:F2} maxFactor={1:F2} halfArea={2:F0} vsat={3:F2}",
                opt.SizeMinFactor, opt.SizeMaxFactor, opt.SizeHalfArea, opt.ScoreVSat));
            double vsat = opt.ScoreVSat > 1e-6 ? opt.ScoreVSat : 10.0;
            // 1) 同尺寸、对比度单调递增
            double prev = -1;
            bool monoContrast = true;
            foreach (double v in new[] { 0.5, 1.0, 2.0, 4.0, 8.0, 12.0 })
            {
                double s = CompositeEvaluateFromV(v, 1000.0, opt);
                if (s <= prev + 1e-12) monoContrast = false;
                prev = s;
            }
            CheckComposite("same-size-contrast-monotonic", monoContrast, ref failures);
            // 2) 同对比度、尺寸单调递增且尺寸因子有界
            prev = -1;
            bool monoSize = true, bounded = true;
            foreach (double area in new[] { 50.0, 200.0, 800.0, 3200.0, 12800.0, 51200.0 })
            {
                double s = CompositeEvaluateFromV(2.0, area, opt);
                if (s <= prev + 1e-12) monoSize = false;
                prev = s;
                double sf = CompositeSizeFactor(area, opt);
                if (sf < opt.SizeMinFactor - 1e-9 || sf > opt.SizeMaxFactor + 1e-9) bounded = false;
            }
            CheckComposite("same-contrast-size-monotonic", monoSize, ref failures);
            CheckComposite("size-factor-bounded", bounded, ref failures);
            // 3) 线性区严格比例（无中段跳跃）：V=0.5/1/2/4/8 与 V/vsat 一致，等增量分数增量相等
            bool linearProportional = true;
            foreach (double v in new[] { 0.5, 1.0, 2.0, 4.0, 8.0, 9.0 })
            {
                double s = MapProportionalScore(v, vsat);
                if (Math.Abs(s - v / vsat) > 1e-12) linearProportional = false;
            }
            CheckComposite("linear-region-proportional", linearProportional, ref failures);
            bool equalSteps = true;
            double s1 = MapProportionalScore(2.0, vsat), s2 = MapProportionalScore(3.0, vsat), s3 = MapProportionalScore(4.0, vsat);
            if (Math.Abs((s2 - s1) - (s3 - s2)) > 1e-12) equalSteps = false;
            CheckComposite("no-mid-jump-equal-steps", equalSteps, ref failures);
            // 4) 顶部软饱和连续、单调、有界
            bool topSmooth = true;
            double last = -1;
            foreach (double v in new[] { 8.0, 9.0, 9.5, 10.0, 12.0, 20.0, 100.0 })
            {
                double s = MapProportionalScore(v, vsat);
                if (double.IsNaN(s) || s < 0 || s > GrayHillDetectionParams.MaxCandidateScore + 1e-9 || s <= last + 1e-12) topSmooth = false;
                last = s;
            }
            double nose = MapProportionalScore(0.0, vsat);
            if (nose != 0) topSmooth = false;
            CheckComposite("top-saturation-smooth-monotonic", topSmooth, ref failures);
            // 5) 对比度主导：小尺寸高对比度(V=4×0.75) > 大尺寸低对比度(V=2×1.35) 的前提成立（本参数组）
            double smallHighContrast = CompositeEvaluateFromV(4.0, 50.0, opt);
            double largeLowContrast = CompositeEvaluateFromV(2.0, 51200.0, opt);
            CheckComposite("contrast-dominant-over-size", smallHighContrast > largeLowContrast, ref failures);
            // 6) 分数范围
            bool rangeOk = true;
            foreach (double v in new[] { 0.0, 0.01, 1.0, 2.0, 5.0, 9.0, 10.0, 50.0, 1e6 })
            {
                double sc = MapProportionalScore(v, vsat);
                if (double.IsNaN(sc) || sc < 0 || sc > GrayHillDetectionParams.MaxCandidateScore + 1e-9) rangeOk = false;
            }
            CheckComposite("score-range", rangeOk, ref failures);
            // 7) 旧分反推 V 仅作缺失兜底，保持往返一致
            bool roundTrip = true;
            foreach (double s0 in new[] { 0.01, 0.111, 0.2, 0.5, 0.7, 0.9 })
            {
                double v0 = ScoreToContrastV(s0);
                double sOld = GrayConspicuityScorer.MapLegacyVToScore(v0);
                if (Math.Abs(sOld - s0) > 1e-6) roundTrip = false;
            }
            CheckComposite("old-score-fallback-round-trip", roundTrip, ref failures);
            Console.WriteLine("COMPOSITE-CHECK failures=" + failures);
            return failures == 0 ? 0 : 1;
        }

        private static double CompositeEvaluateFromV(double baseV, double areaPx2, EvalOptions opt)
        {
            double sizeF = CompositeSizeFactor(areaPx2, opt);
            double v = baseV * sizeF;
            return v > 0 ? MapProportionalScore(v, opt.ScoreVSat) : 0.0;
        }

        private static void CheckComposite(string name, bool ok, ref int failures)
        {
            Console.WriteLine((ok ? "PASS " : "FAIL ") + "composite-" + name);
            if (!ok) failures++;
        }

        private sealed class ShapeEvalResult
        {
            public bool Found;
            public double AreaPx2;
            public double Score;
            public string Source = "";
            public int PeakCol;
            public int PeakRow;
        }

        private static byte[] MakeSizeCanvas(int w, int h, int seed)
        {
            byte[] img = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    long hsh = (long)((x + seed * 17) * 73856093) ^ (long)((y + seed * 31) * 19349663);
                    hsh = (hsh * 6364136223846793005L + 1442695040888963407L) >> 33;
                    double noise = ((hsh & 1023) / 1023.0 - 0.5) * 10.0;
                    int v = (int)Math.Round(73.0 + noise);
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    img[y * w + x] = (byte)v;
                }
            }
            return img;
        }

        private static void DrawSizeDisc(byte[] img, int w, int h, double cx, double cy, double radius, double delta)
        {
            int x0 = Math.Max(0, (int)Math.Floor(cx - radius - 1));
            int x1 = Math.Min(w - 1, (int)Math.Ceiling(cx + radius + 1));
            int y0 = Math.Max(0, (int)Math.Floor(cy - radius - 1));
            int y1 = Math.Min(h - 1, (int)Math.Ceiling(cy + radius + 1));
            double r2 = radius * radius;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    double dx = x - cx, dy = y - cy;
                    if (dx * dx + dy * dy <= r2)
                    {
                        int v = (int)Math.Round(img[y * w + x] + delta);
                        if (v < 0) v = 0; else if (v > 255) v = 255;
                        img[y * w + x] = (byte)v;
                    }
                }
        }

        private static void DrawSizeRect(byte[] img, int w, int h, int c1, int r1, int c2, int r2, double delta)
        {
            c1 = Math.Max(0, c1); r1 = Math.Max(0, r1); c2 = Math.Min(w - 1, c2); r2 = Math.Min(h - 1, r2);
            for (int y = r1; y <= r2; y++)
                for (int x = c1; x <= c2; x++)
                {
                    int v = (int)Math.Round(img[y * w + x] + delta);
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    img[y * w + x] = (byte)v;
                }
        }

        private static ShapeEvalResult EvaluateShapeRegion(byte[] fullImg, int fullW, int fullH, int roiC0, int roiW,
            int localShapeCol, int localShapeRow, EvalOptions opt)
        {
            ShapeEvalResult outRes = new ShapeEvalResult();
            byte[] crop = new byte[roiW * fullH];
            for (int y = 0; y < fullH; y++)
                Buffer.BlockCopy(fullImg, y * fullW + roiC0, crop, y * roiW, roiW);
            GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = roiW, Height = fullH, GrayBytes = crop };
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128,
                CancellationToken.None, GrayFeatureEnhancer.DefaultContrast,
                GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
            if (data == null || data.IsEmpty) return outRes;
            GrayHillDefectOptions hillOpt = GrayHillDetectionParams.BuildOptions(AdvancedDetectionParams.CreateDefault());
            GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
            GrayDefectRefineOptions refineOpt = new GrayDefectRefineOptions
            {
                RoiBrightnessGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                ThresholdScale = 1.0
            };
            List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, refineOpt);
            if (refined == null) return outRes;
            GrayRefinedDefectRegion best = null;
            double bestDist = double.MaxValue;
            foreach (GrayRefinedDefectRegion rr in refined)
            {
                if (rr == null) continue;
                bool contains = localShapeCol >= rr.Col1 - 8 && localShapeCol <= rr.Col2 + 8
                    && localShapeRow >= rr.Row1 - 8 && localShapeRow <= rr.Row2 + 8;
                double d = Math.Abs(rr.PeakCol - localShapeCol) + Math.Abs(rr.PeakRow - localShapeRow);
                if (contains && d < bestDist) { bestDist = d; best = rr; }
            }
            if (best == null) return outRes;
            double area = ComputeRegionEffectiveAreaPx2(best, data, source, opt);
            double v = ExtractContrastV(best) * CompositeSizeFactor(area, opt);
            outRes.Found = true;
            outRes.AreaPx2 = area;
            outRes.Score = v > 0 ? MapProportionalScore(v, opt.ScoreVSat) : 0;
            outRes.Source = best.Source.ToString();
            outRes.PeakCol = best.PeakCol;
            outRes.PeakRow = best.PeakRow;
            return outRes;
        }

        private static int RunSizeStabilityCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            int failures = 0;
            int w = 800, h = 480;
            byte[] diskImg = MakeSizeCanvas(w, h, 1);
            double r = 12.0;
            DrawSizeDisc(diskImg, w, h, 400, 240, r, -30.0);
            double trueDiskArea = Math.PI * r * r;
            ShapeEvalResult da = EvaluateShapeRegion(diskImg, w, h, 0, 640, 400, 240, opt);
            ShapeEvalResult db = EvaluateShapeRegion(diskImg, w, h, 120, 640, 400 - 120, 240, opt);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "SIZE-STAB disk trueArea={0:F0} roiA found={1} area={2:F0} score={3:F3} src={4} | roiB found={5} area={6:F0} score={7:F3} src={8}",
                trueDiskArea, da.Found, da.AreaPx2, da.Score, da.Source, db.Found, db.AreaPx2, db.Score, db.Source));
            CheckComposite("synthetic-disk-found", da.Found && db.Found, ref failures);
            if (da.Found && db.Found)
            {
                double relArea = Math.Abs(db.AreaPx2 - da.AreaPx2) / Math.Max(1.0, Math.Min(da.AreaPx2, db.AreaPx2));
                double relScore = Math.Abs(db.Score - da.Score) / Math.Max(0.01, Math.Max(da.Score, db.Score));
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "SIZE-STAB disk shift: dArea={0:F1}% dScore={1:F1}%", relArea * 100.0, relScore * 100.0));
                CheckComposite("synthetic-disk-roi-shift-stable", relArea <= 0.5 && relScore <= 0.3, ref failures);
                double ratio = da.AreaPx2 / trueDiskArea;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "SIZE-STAB disk area/true={0:F2}", ratio));
                CheckComposite("synthetic-disk-area-scale", ratio >= 0.4 && ratio <= 3.0, ref failures);
            }
            byte[] stripImg = MakeSizeCanvas(w, h, 2);
            DrawSizeRect(stripImg, w, h, 397, 20, 402, 459, -16.0);
            ShapeEvalResult sa = EvaluateShapeRegion(stripImg, w, h, 0, 640, 400, 240, opt);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "SIZE-STAB strip found={0} area={1:F0} score={2:F3} src={3}",
                sa.Found, sa.AreaPx2, sa.Score, sa.Source));
            CheckComposite("synthetic-strip-found", sa.Found, ref failures);
            if (sa.Found)
            {
                double sf = CompositeSizeFactor(sa.AreaPx2, opt);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "SIZE-STAB strip sizeFactor={0:F3} (max={1:F2})", sf, opt.SizeMaxFactor));
                CheckComposite("strip-size-factor-bounded", sf <= opt.SizeMaxFactor + 1e-6 && sf >= opt.SizeMinFactor - 1e-6, ref failures);
            }
            double bigF = CompositeSizeFactor(1000000.0, opt);
            CheckComposite("large-area-saturates", bigF <= opt.SizeMaxFactor + 1e-6 && bigF >= opt.SizeMaxFactor - 0.01, ref failures);
            Console.WriteLine("SIZE-STAB failures=" + failures);
            return failures == 0 ? 0 : 1;
        }

    }
}
