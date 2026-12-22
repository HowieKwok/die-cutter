using System;
using System.Collections.Generic;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 评分层自检（--score-check）：
    /// 显著性曲线 score=V³/(V³+2³) 性质（零起点/单调/无平台/上限，V=1≈0.111、V=2=0.5）、阈值解耦与旧 XML 迁移常量、
    /// S 仅切分不改变内部候选与分数、合成注入（不同对比/极性/弱斑）下分数单调且弱斑低于 0.5。
    /// </summary>
    internal static partial class Program
    {
        private static int RunScoreCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            int failures = 0;

            CheckAdaptiveCase("score-curve-zero-start-monotonic-cap", () =>
            {
                if (Math.Abs(GrayConspicuityScorer.MapVToScore(0.0)) > 1e-12) return false;
                if (Math.Abs(GrayConspicuityScorer.MapVToScore(double.NaN)) > 1e-12) return false;
                if (Math.Abs(GrayConspicuityScorer.MapVToScore(double.PositiveInfinity) - GrayHillDetectionParams.MaxCandidateScore) > 1e-12)
                    return false;
                if (Math.Abs(GrayConspicuityScorer.MapVToScore(1.0) - 1.0 / 9.0) > 1e-12) return false;
                if (Math.Abs(GrayConspicuityScorer.MapVToScore(2.0) - 0.5) > 1e-12) return false;
                double prev = -1;
                for (int i = 0; i <= 200; i++)
                {
                    double v = i * 0.1;
                    double s = GrayConspicuityScorer.MapVToScore(v);
                    if (s < prev - 1e-12 || s > GrayHillDetectionParams.MaxCandidateScore + 1e-12) return false;
                    if (v > 0 && s <= prev) return false;
                    prev = s;
                }
                return GrayConspicuityScorer.MapVToScore(1e9) <= GrayHillDetectionParams.MaxCandidateScore + 1e-12
                    && GrayConspicuityScorer.MapVToScore(1e9) < 1.0;
            }, ref failures);

            CheckAdaptiveCase("score-hill-no-050-plateau", () =>
            {
                double atThreshold = GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(GrayAnomalyEnhancer.ZRef * 0.5);
                if (Math.Abs(atThreshold - 1.0 / 9.0) > 1e-9) return false;
                if (Math.Abs(GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(GrayAnomalyEnhancer.ZRef) - 0.5) > 1e-9)
                    return false;
                double prev = atThreshold;
                foreach (double raw in new[] { 8.576, 8.9, 9.45, 12.0, 17.1, 20.4, 26.8, 54.3 })
                {
                    double s = GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(raw);
                    if (s <= prev) return false;
                    prev = s;
                }
                string f8576 = GrayHillDetectionParams.FormatCandidateScore(
                    GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(8.576));
                string f945 = GrayHillDetectionParams.FormatCandidateScore(
                    GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(9.45));
                return f8576 != "0.500" && f945 != "0.500" && f8576 != f945;
            }, ref failures);

            CheckAdaptiveCase("score-weak-no-05-clamp", () =>
            {
                double atThreshold = GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(0.75, 1.0);
                double strong = GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(5.0, 1.0);
                double stronger = GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(15.0, 1.0);
                return Math.Abs(atThreshold - 1.0 / 9.0) < 1e-9
                    && atThreshold < 0.2
                    && strong > 0.9 && stronger > strong
                    && stronger <= GrayHillDetectionParams.MaxCandidateScore + 1e-12
                    && GrayHillDetectionParams.FormatCandidateScore(strong) != "0.500";
            }, ref failures);

            CheckAdaptiveCase("score-constants-decoupled", () =>
                Math.Abs(GrayHillDetectionParams.DefaultObviousnessThreshold - 0.10) < 1e-9
                && GrayHillDetectionParams.DefaultObviousnessThreshold
                    < GrayConspicuityScorer.MapVToScore(1.0) - 1e-6
                && Math.Abs(GrayHillDetectionParams.ObviousnessReferenceThreshold - 0.5) < 1e-9
                && Math.Abs(GrayHillDetectionParams.DefaultWeakSpotPeakThreshold - 0.15) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(1.0) - 0.99) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(0.10) - 0.10) < 1e-9,
                ref failures);

            CheckAdaptiveCase("score-legacy-xml-migration", () =>
                GrayHillDetectionParams.CurrentScoreCurveVersion == 2
                && Math.Abs(GrayHillDetectionParams.MigrateLegacyObviousnessThreshold(0.50, 0) - 0.10) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MigrateLegacyObviousnessThreshold(0.15, 0) - 0.10) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MigrateLegacyObviousnessThreshold(0.30, 0) - 0.30) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MigrateLegacyObviousnessThreshold(0.50, 2) - 0.50) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MigrateLegacyObviousnessThreshold(0.15, 2) - 0.15) < 1e-9
                && Math.Abs(GrayHillDetectionParams.MigrateLegacyObviousnessThreshold(double.NaN, 0) - 0.10) < 1e-9,
                ref failures);

            CheckAdaptiveCase("score-s-cut-monotonic-fixed-internals", () =>
            {
                const int w = 640, h = 400;
                byte[] img = MakeCheckBackground(w, h, 7);
                DrawCheckDefect(img, w, 296, 328, 176, 208, -12);
                DrawCheckDefect(img, w, 460, 492, 250, 282, 18);
                List<GrayRefinedDefectRegion> regions = RunScoreSyntheticDetect(img, w, h);
                if (regions.Count == 0) return false;
                // 内部阈值固定：所有生成候选显著性≥1、分数≥门限处分数（默认 S=0.10 全保留）
                double minScore = GrayConspicuityScorer.MapVToScore(1.0);
                foreach (GrayRefinedDefectRegion r in regions)
                    if (r == null || r.Score + 1e-9 < minScore || r.Significance + 1e-9 < 1.0) return false;
                int defaultRetained = 0;
                double defaultCut = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(
                    GrayHillDetectionParams.DefaultObviousnessThreshold);
                foreach (GrayRefinedDefectRegion r in regions)
                    if (r != null && r.Score + 1e-9 >= defaultCut) defaultRetained++;
                if (defaultRetained != regions.Count) return false;
                double[] sList = { 0.10, 0.20, 0.40, 0.50, 0.75, 0.90, 0.99, 1.0 };
                int prevRetained = int.MaxValue;
                foreach (double s in sList)
                {
                    double cutoff = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(s);
                    int retained = 0;
                    foreach (GrayRefinedDefectRegion r in regions)
                        if (r != null && r.Score + 1e-9 >= cutoff) retained++;
                    if (retained > prevRetained) return false;
                    prevRetained = retained;
                }
                return prevRetained < regions.Count;
            }, ref failures);

            CheckAdaptiveCase("score-injection-contrast-monotonic", () =>
            {
                const int w = 640, h = 400;
                int[] deltas = { 8, 12, 18, 26, 36 };
                double prev = -1;
                foreach (int delta in deltas)
                {
                    byte[] img = MakeCheckBackground(w, h, 11);
                    DrawCheckDefect(img, w, 296, 328, 176, 208, delta);
                    GrayRefinedDefectRegion hit = FindScoreRegionNear(RunScoreSyntheticDetect(img, w, h), 312, 192, 40);
                    if (hit == null) return false;
                    if (hit.Score <= prev) return false;
                    if (hit.Significance < 1.0) return false;
                    if (hit.Score > GrayHillDetectionParams.MaxCandidateScore + 1e-12) return false;
                    prev = hit.Score;
                }
                return true;
            }, ref failures);

            CheckAdaptiveCase("score-hill-independent-of-advanced-threshold", () =>
            {
                const int w = 640, h = 400;
                byte[] img = MakeCheckBackground(w, h, 17);
                DrawCheckDefect(img, w, 296, 328, 176, 208, 26);
                double[] thresholds = { 0.30, 0.50, 0.70 };
                double baseScore = -1;
                foreach (double t in thresholds)
                {
                    GrayRefinedDefectRegion hit = FindScoreRegionNear(
                        RunScoreSyntheticDetect(img, w, h, true, t), 312, 192, 40);
                    if (hit == null || hit.Source != GrayRefinedRegionSource.Hill) return false;
                    if (baseScore < 0) baseScore = hit.Score;
                    else if (Math.Abs(hit.Score - baseScore) > 1e-12) return false;
                }
                return baseScore >= 0;
            }, ref failures);

            CheckAdaptiveCase("score-injection-polarity-symmetric", () =>
            {
                const int w = 640, h = 400;
                byte[] bright = MakeCheckBackground(w, h, 13);
                DrawCheckDefect(bright, w, 296, 328, 176, 208, 24);
                byte[] dark = MakeCheckBackground(w, h, 13);
                DrawCheckDefect(dark, w, 296, 328, 176, 208, -24);
                GrayRefinedDefectRegion rb = FindScoreRegionNear(RunScoreSyntheticDetect(bright, w, h), 312, 192, 40);
                GrayRefinedDefectRegion rd = FindScoreRegionNear(RunScoreSyntheticDetect(dark, w, h), 312, 192, 40);
                return rb != null && rd != null && rb.IsLight && !rd.IsLight
                    && rb.Significance >= 1.0 && rd.Significance >= 1.0
                    && Math.Abs(rb.Score - rd.Score) < 0.08;
            }, ref failures);

            CheckAdaptiveCase("score-injection-weak-spot-monotonic", () =>
            {
                const int w = 320, h = 240;
                // 关闭山丘通道，单独验证弱斑来源：门限处≈0.111、幅度增大分数严格递增且弱斑低于 0.5
                double[] amps = { -12, -14, -16, -20, -24 };
                double prev = -1;
                double firstScore = -1;
                int hits = 0;
                foreach (double amp in amps)
                {
                    byte[] img = MakeCheckBackground(w, h, 21);
                    DrawGaussianBlob(img, w, h, 160, 120, 3.0, amp);
                    List<GrayRefinedDefectRegion> regions = RunScoreSyntheticDetect(img, w, h, false);
                    GrayRefinedDefectRegion hit = FindScoreRegionNear(regions, 160, 120, 30);
                    if (hit == null) continue;
                    if (hit.Source != GrayRefinedRegionSource.WeakBlob) return false;
                    if (hit.Score <= prev || hit.Significance + 1e-9 < 1.0) return false;
                    if (hit.Score > GrayHillDetectionParams.MaxCandidateScore + 1e-12) return false;
                    if (hits == 0) firstScore = hit.Score;
                    prev = hit.Score;
                    hits++;
                }
                return hits >= 3 && firstScore < 0.5 && prev > firstScore;
            }, ref failures);

            Console.WriteLine("score-check 完成：failures=" + failures);
            return failures == 0 ? 0 : 1;
        }

        private static List<GrayRefinedDefectRegion> RunScoreSyntheticDetect(byte[] img, int w, int h, bool includeHill = true,
            double hillThreshold = GrayHillDetectionParams.ObviousnessReferenceThreshold)
        {
            GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128, CancellationToken.None,
                GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.AutoRoiBrightnessGray, true, false, true);
            GrayHillDefectOptions hillOptions = GrayHillDetectionParams.BuildOptions(hillThreshold);
            GrayHillDefectResult hill = includeHill ? GrayHillDefectAnalyzer.Detect(data, hillOptions, CancellationToken.None) : null;
            GrayDefectRefineOptions refineOptions = new GrayDefectRefineOptions
            {
                WeakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
                RoiBrightnessGray = data.RoiBrightnessGray > 0 ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                ThresholdScale = data.ThresholdScale > 0 ? data.ThresholdScale : 1.0,
                EnableWeakExtremumValidation = true
            };
            return GrayDefectRefiner.Refine(data, hill, source, refineOptions) ?? new List<GrayRefinedDefectRegion>();
        }

        private static GrayRefinedDefectRegion FindScoreRegionNear(List<GrayRefinedDefectRegion> regions,
            int centerCol, int centerRow, double maxDistPx)
        {
            GrayRefinedDefectRegion best = null;
            double bestDist = maxDistPx;
            foreach (GrayRefinedDefectRegion r in regions)
            {
                if (r == null) continue;
                double col = (r.Col1 + r.Col2) * 0.5;
                double row = (r.Row1 + r.Row2) * 0.5;
                double dx = col - centerCol;
                double dy = row - centerRow;
                double dist = Math.Sqrt(dx * dx + dy * dy);
                if (dist <= bestDist)
                {
                    bestDist = dist;
                    best = r;
                }
            }
            return best;
        }

        /// <summary>在工作图上叠加高斯亮/暗软斑，用于弱斑注入单调性检查。</summary>
        private static void DrawGaussianBlob(byte[] img, int w, int h, double cx, double cy, double sigma, double amplitude)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    double dx = x - cx;
                    double dy = y - cy;
                    double add = amplitude * Math.Exp(-(dx * dx + dy * dy) / (2.0 * sigma * sigma));
                    int v = (int)Math.Round(img[y * w + x] + add);
                    if (v < 0) v = 0;
                    else if (v > 255) v = 255;
                    img[y * w + x] = (byte)v;
                }
            }
        }
    }
}
