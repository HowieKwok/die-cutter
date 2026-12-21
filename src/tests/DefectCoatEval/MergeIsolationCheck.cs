using System;
using System.Collections.Generic;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 山丘判定分块隔离自检：同走向分块合并、横竖交叉分离、大块内部小缺陷不被吞并、亮暗相邻不合并。
    /// </summary>
    internal static partial class Program
    {
        private static GrayHillDefectResult DetectMergeCheck(float[,] h, int gw, int gh)
        {
            GraySurfaceData data = MakeSyntheticData(gw, gh, h, null);
            return GrayHillDefectAnalyzer.Detect(data,
                new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 },
                CancellationToken.None);
        }

        private static int RunMergeIsolationCheck()
        {
            int failures = 0;

            CheckAdaptiveCase("merge-same-direction-two-peaks", () =>
            {
                // 同一水平脊线上的双峰：走向一致、灰度不可用 -> 应合并为 1 个区域
                int gw = 32, gh = 32;
                float[,] h = new float[gh, gw];
                for (int r = 15; r <= 17; r++)
                    for (int c = 3; c <= 29; c++) h[r, c] = 0.25f;
                AddGaussian(h, gh, gw, 16, 8, 0.85, 1.5);
                AddGaussian(h, gh, gw, 16, 24, 0.85, 1.5);
                GrayHillDefectResult res = DetectMergeCheck(h, gw, gh);
                return res.RegionCount == 1;
            }, ref failures);

            CheckAdaptiveCase("merge-cross-orientation-split", () =>
            {
                // 横向椭圆缺陷与纵向椭圆缺陷相交：走向冲突 -> 应保持 2 个区域
                int gw = 32, gh = 32;
                float[,] h = new float[gh, gw];
                for (int r = 0; r < gh; r++)
                    for (int c = 0; c < gw; c++)
                    {
                        double drh = r - 16, dch = c - 10;
                        double drv = r - 8, dcv = c - 16;
                        double vh = 0.85 * Math.Exp(-(drh * drh / (2 * 1.5 * 1.5) + dch * dch / (2 * 7.0 * 7.0)));
                        double vv = 0.8 * Math.Exp(-(drv * drv / (2 * 7.0 * 7.0) + dcv * dcv / (2 * 1.5 * 1.5)));
                        double v = Math.Max(vh, vv);
                        h[r, c] = v < 0.1 ? 0f : (float)v;
                    }
                GrayHillDefectResult res = DetectMergeCheck(h, gw, gh);
                return res.RegionCount == 2;
            }, ref failures);

            CheckAdaptiveCase("merge-nested-small-not-swallowed", () =>
            {
                // 大亮带内部叠加小亮斑：内部小分块不得被大分块吞并
                int gw = 32, gh = 32;
                float[,] h = new float[gh, gw];
                for (int r = 0; r < gh; r++)
                    for (int c = 0; c < gw; c++)
                    {
                        double dr = r - 16, dc = c - 10;
                        double vb = 0.70 * Math.Exp(-(dr * dr / (2 * 2.5 * 2.5) + dc * dc / (2 * 8.0 * 8.0)));
                        double drs = r - 15, dcs = c - 22;
                        double vs = 0.90 * Math.Exp(-(drs * drs + dcs * dcs) / (2 * 1.0 * 1.0));
                        double v = Math.Max(vb, vs);
                        h[r, c] = v < 0.1 ? 0f : (float)v;
                    }
                GrayHillDefectResult res = DetectMergeCheck(h, gw, gh);
                if (res.RegionCount != 2) return false;
                double maxPeak = 0, secondPeak = 0;
                for (int i = 0; i < res.Regions.Count; i++)
                {
                    double p = res.Regions[i].PeakHeight;
                    if (p > maxPeak) { secondPeak = maxPeak; maxPeak = p; }
                    else if (p > secondPeak) secondPeak = p;
                }
                return Math.Abs(maxPeak - 0.9) < 0.03 && Math.Abs(secondPeak - 0.7) < 0.03;
            }, ref failures);

            CheckAdaptiveCase("merge-opposite-polarity-adjacent", () =>
            {
                // 新策略：紧挨的亮/暗缺陷允许合并
                int gw = 16, gh = 16;
                float[,] h = new float[gh, gw];
                h[8, 5] = 0.8f;
                h[8, 6] = 0.35f;
                h[8, 7] = -0.35f;
                h[8, 8] = -0.8f;
                GrayHillDefectResult res = DetectMergeCheck(h, gw, gh);
                return res.RegionCount == 1;
            }, ref failures);

            CheckAdaptiveCase("merge-opposite-polarity-gap-keep", () =>
            {
                // 异极性但中间有背景空档：不得合并
                int gw = 16, gh = 16;
                float[,] h = new float[gh, gw];
                h[8, 5] = 0.8f;
                h[8, 10] = -0.8f;
                GrayHillDefectResult res = DetectMergeCheck(h, gw, gh);
                return res.RegionCount == 2;
            }, ref failures);

            return failures == 0 ? 0 : 1;
        }

        /// <summary>弱斑峰值阈值归一化、映射单调性、1=关闭与 Refine 行为自检。</summary>
        private static int RunWeakSpotThresholdCheck()
        {
            int failures = 0;

            CheckAdaptiveCase("weak-spot-default-keeps-legacy-0.75", () =>
                Math.Abs(GrayHillDetectionParams.MapWeakSpotResponseThreshold(0.15, 1.0) - 0.75) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapWeakSpotResponseThreshold(0.01, 1.0) - 0.05) < 1e-9,
                ref failures);

            CheckAdaptiveCase("weak-spot-upper-range-monotonic", () =>
            {
                double prev = GrayHillDetectionParams.MapWeakSpotResponseThreshold(0.15, 1.0);
                for (int i = 1; i <= 40; i++)
                {
                    double t = 0.15 + i * 0.02;
                    double v = GrayHillDetectionParams.MapWeakSpotResponseThreshold(t, 1.0);
                    if (v <= prev) return false;
                    prev = v;
                }
                return Math.Abs(prev - 4.75) < 1e-6;
            }, ref failures);

            CheckAdaptiveCase("weak-spot-disabled-only-at-1", () =>
                !GrayHillDetectionParams.IsWeakSpotDisabled(0.99)
                && GrayHillDetectionParams.IsWeakSpotDisabled(1.0)
                && Math.Abs(GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(9, 0.15) - 1.0) < 1e-9
                && Math.Abs(GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(-1, 0.15) - 0.01) < 1e-9,
                ref failures);

            CheckAdaptiveCase("obviousness-threshold-decoupled", () =>
                Math.Abs(GrayHillDetectionParams.DefaultObviousnessThreshold - 0.10) < 1e-9
                && Math.Abs(GrayHillDetectionParams.ObviousnessReferenceThreshold - 0.50) < 1e-9
                && Math.Abs(GrayHillDetectionParams.DefaultWeakSpotPeakThreshold - 0.15) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(0.50) - 0.50) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(0.01) - 0.01) < 1e-9,
                ref failures);

            CheckAdaptiveCase("obviousness-detection-threshold-monotonic", () =>
            {
                double prev = -1;
                foreach (double s in new[] { 0.50, 0.90, 0.98, 0.990, 0.995, 0.999, 1.0 })
                {
                    double v = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(s);
                    if (v + 1e-12 < prev) return false;
                    if (s >= 0.99 - 1e-12 && Math.Abs(v - GrayHillDetectionParams.TopTierScoreCutoff) > 1e-9) return false;
                    prev = v;
                }
                return true;
            }, ref failures);

            CheckAdaptiveCase("candidate-score-mapping", () =>
                Math.Abs(GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(GrayAnomalyEnhancer.ZRef * 0.5) - 1.0 / 9.0) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(GrayAnomalyEnhancer.ZRef) - 0.5) < 1e-9
                && GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(GrayAnomalyEnhancer.ZRef * 0.7) > 1.0 / 9.0
                && GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(GrayAnomalyEnhancer.ZRef * 0.7) < 0.90
                && GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(1e9) <= GrayHillDetectionParams.MaxCandidateScore + 1e-12
                && GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(1e9) < 1.0
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(1.0) - 0.99) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(0.5) - 0.50) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(0.75, 1.0) - 1.0 / 9.0) < 1e-9
                && GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(5.0, 1.0) > 0.90
                && GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(5.0, 1.0) < 0.999
                && GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(2.5, 1.0) > 0.50
                && GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(2.5, 1.0)
                    < GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(5.0, 1.0)
                && Math.Abs(GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(1.0) - 1.0 / 9.0) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(2.0) - 0.50) < 1e-9
                && GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(4.0) > 0.70
                && GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(4.0) < 1.0,
                ref failures);

            CheckAdaptiveCase("weak-spot-refine-disable-and-shrink", () =>
            {
                const int w = 64, h = 64;
                byte[] gray = new byte[w * h];
                for (int i = 0; i < gray.Length; i++) gray[i] = 180;
                // 12 灰度对比度：线性映射下响应峰值落在 0.75~5 区间内，可观察到面积随阈值收缩
                for (int r = 20; r < 44; r++)
                    for (int c = 20; c < 44; c++) gray[r * w + c] = 168;
                GrayRoiSource src = new GrayRoiSource { Width = w, Height = h, GrayBytes = gray };
                GraySurfaceData data = new GraySurfaceData
                {
                    SourceWidth = w,
                    SourceHeight = h,
                    SourceRow0 = 0,
                    SourceCol0 = 0,
                    GridWidth = 1,
                    GridHeight = 1,
                    Heights = new float[1, 1],
                    DetectHeights = new float[1, 1],
                    Masked = new bool[1, 1]
                };
                long areaDefault = WeakBlobArea(data, src, 0.15);
                long areaPrev = areaDefault;
                bool shrunk = false;
                foreach (double t in new[] { 0.25, 0.40, 0.60, 0.80, 0.95 })
                {
                    long area = WeakBlobArea(data, src, t);
                    if (area > areaPrev) return false;
                    if (area < areaPrev) shrunk = true;
                    areaPrev = area;
                }
                long areaMax = WeakBlobArea(data, src, 1.0);
                return areaDefault > 0 && shrunk && areaMax == 0;
            }, ref failures);

            return failures == 0 ? 0 : 1;
        }

        private static long WeakBlobArea(GraySurfaceData data, GrayRoiSource src, double threshold)
        {
            List<GrayRefinedDefectRegion> regions = GrayDefectRefiner.Refine(data, null, src,
                new GrayDefectRefineOptions { WeakSpotPeakThreshold = threshold });
            long area = 0;
            foreach (GrayRefinedDefectRegion r in regions)
                if (r != null && r.Source == GrayRefinedRegionSource.WeakBlob)
                    area += (long)(r.Col2 - r.Col1 + 1) * (r.Row2 - r.Row1 + 1);
            return area;
        }

        private static void AddGaussian(float[,] h, int gh, int gw, double cr, double cc, double amp, double sigma)
        {
            for (int r = 0; r < gh; r++)
                for (int c = 0; c < gw; c++)
                {
                    double dr = r - cr;
                    double dc = c - cc;
                    double v = amp * Math.Exp(-(dr * dr + dc * dc) / (2.0 * sigma * sigma));
                    if (v > h[r, c]) h[r, c] = (float)v;
                }
        }
    }
}
