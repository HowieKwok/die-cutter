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
                Math.Abs(GrayHillDetectionParams.DefaultObviousnessThreshold - 0.075) < 1e-9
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
                Math.Abs(GrayHillDetectionParams.MapUnifiedZToScore(
                    GrayAnomalyEnhancer.ZRef * GrayHillDetectionParams.ObviousnessReferenceThreshold) - 0.10) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapUnifiedZToScore(GrayAnomalyEnhancer.ZRef) - 0.20) < 1e-9
                && GrayHillDetectionParams.MapUnifiedZToScore(GrayAnomalyEnhancer.ZRef * 2.0)
                    > GrayHillDetectionParams.MapUnifiedZToScore(GrayAnomalyEnhancer.ZRef)
                && GrayHillDetectionParams.MapUnifiedZToScore(1e9) <= GrayHillDetectionParams.MaxCandidateScore + 1e-12
                && GrayHillDetectionParams.MapUnifiedZToScore(1e9) > 0.99
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(1.0) - 0.99) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(0.5) - 0.50) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(1.0) - 0.10) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(2.0) - 0.20) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(4.0) - 0.40) < 1e-9
                && GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(10.0) > 0.90
                && GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(10.0) < 1.0,
                ref failures);

            CheckAdaptiveCase("unified-detector-synthetic-blob", () =>
            {
                // Phase 1：弱斑独立路线已合并，统一尺度空间证据应由 Normalizer 构建并检出合成斑块
                const int w = 120, h = 120;
                byte[] gray = new byte[w * h];
                for (int i = 0; i < gray.Length; i++) gray[i] = 180;
                for (int r = 38; r < 82; r++)
                    for (int c = 38; c < 82; c++) gray[r * w + c] = 158;
                GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = gray };
                GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 64, CancellationToken.None,
                    GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
                if (data == null || data.StructureGrid == null || data.StructureGrid.HasCoarseBlob == null)
                    return false;
                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data,
                    new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 }, CancellationToken.None);
                List<GrayRefinedDefectRegion> regions = GrayDefectRefiner.Refine(data, hill, src,
                    new GrayDefectRefineOptions());
                if (regions == null || regions.Count == 0) return false;
                foreach (GrayRefinedDefectRegion r in regions)
                    if (r != null && r.Score > 0 && r.Score <= GrayHillDetectionParams.MaxCandidateScore + 1e-12)
                        return true;
                return false;
            }, ref failures);

            CheckAdaptiveCase("unified-coarse-polarity-ignores-fine-dominance", () =>
            {
                // 粗尺度暗响应弱于细尺度时，旧实现因 maxCoarseSigned=0 误把粗尺度高度记成正极性
                const int w = 64, h = 64;
                float[] work = new float[w * h];
                for (int i = 0; i < work.Length; i++) work[i] = 180f;
                for (int r = 29; r <= 34; r++)
                    for (int c = 29; c <= 34; c++) work[r * w + c] = 160f;
                float[] fine = new float[w * h];
                for (int i = 0; i < fine.Length; i++) fine[i] = -1000f;
                float[] col = new float[w];
                for (int c = 0; c < w; c++) col[c] = 180f;
                bool[] valid = new bool[w * h];
                for (int i = 0; i < valid.Length; i++) valid[i] = true;
                float[,] heights = new float[h, w];
                float[,] raw = new float[h, w];
                for (int r = 0; r < h; r++)
                    for (int c = 0; c < w; c++) { heights[r, c] = -1f; raw[r, c] = -1000f; }
                GraySurfaceData data = new GraySurfaceData
                {
                    GridWidth = w, GridHeight = h, SourceRow0 = 0, SourceCol0 = 0,
                    SourceWidth = w, SourceHeight = h, FeatureWidth = w, FeatureHeight = h,
                    SourceFeature = fine, FeatureValid = valid,
                    SourceWorkGray = work, SourceColumnProfile = col,
                    Heights = heights, DetectHeights = heights, DetectRawSnr = raw,
                    RoiBrightnessGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                    ThresholdScale = 1.0
                };
                if (!UnifiedScaleSpaceEvidence.Apply(data, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold, null))
                    return false;
                GrayStructureGrid grid = data.StructureGrid;
                if (grid == null || grid.HasCoarseBlob == null || grid.CoarseBlobHeight == null) return false;
                double maxAbs = 0;
                float atMax = 0f;
                bool anyNegative = false;
                for (int r = 0; r < h; r++)
                {
                    for (int c = 0; c < w; c++)
                    {
                        if (!grid.HasCoarseBlob[r, c]) continue;
                        float v = grid.CoarseBlobHeight[r, c];
                        if (v < 0) anyNegative = true;
                        double abs = Math.Abs(v);
                        if (abs > maxAbs) { maxAbs = abs; atMax = v; }
                    }
                }
                return anyNegative && maxAbs > 1e-3 && atMax < 0f;
            }, ref failures);

            CheckAdaptiveCase("unified-coarse-threshold-score-stable", () =>
            {
                const int w = 160, h = 160;
                byte[] gray = new byte[w * h];
                for (int i = 0; i < gray.Length; i++) gray[i] = 180;
                for (int r = 72; r < 88; r++)
                    for (int c = 72; c < 88; c++) gray[r * w + c] = 176;
                GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = gray };
                GraySurfaceData d1 = GraySurfaceNormalizer.Build(src, null, 128, CancellationToken.None,
                    GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false,
                    weakSpotPeakThreshold: 0.15);
                GraySurfaceData d2 = GraySurfaceNormalizer.Build(src, null, 128, CancellationToken.None,
                    GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false,
                    weakSpotPeakThreshold: 0.30);
                if (d1 == null || d2 == null || d1.SourceFeature == null || d2.SourceFeature == null
                    || d1.SourceFeature.Length != d2.SourceFeature.Length) return false;
                for (int i = 0; i < d1.SourceFeature.Length; i++)
                    if (Math.Abs(d1.SourceFeature[i] - d2.SourceFeature[i]) > 1e-5) return false;
                GrayStructureGrid g1 = d1.StructureGrid, g2 = d2.StructureGrid;
                if (g1 == null || g2 == null || g1.CoarseBlobHeight == null || g2.CoarseBlobHeight == null)
                    return false;
                double maxDiff = 0;
                for (int r = 0; r < g1.Height; r++)
                    for (int c = 0; c < g1.Width; c++)
                        maxDiff = Math.Max(maxDiff, Math.Abs(g1.CoarseBlobHeight[r, c] - g2.CoarseBlobHeight[r, c]));
                return maxDiff > 1e-4;
            }, ref failures);

            CheckAdaptiveCase("unified-coarse-masked-uniform-zero-response", () =>
            {
                // 有效区域残差恒为 10、中心 8×8 无效：归一化卷积不应让无效区按 0 参与模糊而造出粗尺度边界响应
                const int w = 64, h = 64;
                float[] work = new float[w * h];
                for (int i = 0; i < work.Length; i++) work[i] = 190f;
                float[] col = new float[w];
                for (int c = 0; c < w; c++) col[c] = 180f;
                bool[] valid = new bool[w * h];
                for (int i = 0; i < valid.Length; i++) valid[i] = true;
                for (int r = 28; r <= 35; r++)
                    for (int c = 28; c <= 35; c++) valid[r * w + c] = false;
                float[] fine = new float[w * h];
                float[,] heights = new float[h, w];
                float[,] raw = new float[h, w];
                GraySurfaceData data = new GraySurfaceData
                {
                    GridWidth = w, GridHeight = h, SourceRow0 = 0, SourceCol0 = 0,
                    SourceWidth = w, SourceHeight = h, FeatureWidth = w, FeatureHeight = h,
                    SourceFeature = fine, FeatureValid = valid,
                    SourceWorkGray = work, SourceColumnProfile = col,
                    Heights = heights, DetectHeights = heights, DetectRawSnr = raw,
                    RoiBrightnessGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                    ThresholdScale = 1.0
                };
                if (!UnifiedScaleSpaceEvidence.Apply(data, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold, null))
                    return false;
                GrayStructureGrid grid = data.StructureGrid;
                if (grid == null || grid.HasCoarseBlob == null || grid.CoarseBlobHeight == null) return false;
                for (int r = 0; r < h; r++)
                    for (int c = 0; c < w; c++)
                        if (grid.HasCoarseBlob[r, c] && Math.Abs(grid.CoarseBlobHeight[r, c]) > 1e-3f)
                            return false;
                return true;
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
