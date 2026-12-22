using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>统一实例合并器自检：覆盖跨路径掩码包含、异极性配对、走向否决与独立缺陷保留。</summary>
    internal static partial class Program
    {
        private static int RunDefectConsolidationSelfCheck()
        {
            int failures = 0;
            CheckAdaptiveCase("consolidation-hw-weak-superset", () =>
            {
                int w = 20, h = 20;
                float[] work = MakeUniformWork(w, h, 100f);
                bool[] valid = MakeAllValid(w * h);
                float[] col = new float[w];
                for (int i = 0; i < w; i++) col[i] = 100f;
                GrayRefinedDefectRegion hRegion = MakeRegion(GrayRefinedRegionSource.Hill, 4, 4, 6, 8, true, 0.60, 3);
                GrayRefinedDefectRegion wRegion = MakeRegion(GrayRefinedRegionSource.WeakBlob, 2, 2, 10, 10, true, 0.20, 5);
                List<DefectProposal> ps = new List<DefectProposal>
                {
                    MakeProposal(hRegion, 3, DefectInstanceConsolidator.BuildRectRuns(4, 6, 4, 8), 0),
                    MakeProposal(wRegion, 5, DefectInstanceConsolidator.BuildRectRuns(2, 10, 2, 10), 1)
                };
                List<GrayRefinedDefectRegion> result = DefectInstanceConsolidator.Consolidate(
                    ps, new GrayDefectRefineOptions(), work, valid, w, h, col, w, h, 0, 0);
                return result.Count == 1
                    && result[0].Source == GrayRefinedRegionSource.Hill
                    && Math.Abs(result[0].Score - 0.60) < 1e-12
                    && result[0].Row1 == 2 && result[0].Col1 == 2 && result[0].Row2 == 10 && result[0].Col2 == 10;
            }, ref failures);

            CheckAdaptiveCase("consolidation-hw-opposite-polarity", () =>
            {
                int w = 20, h = 20;
                float[] work = MakeUniformWork(w, h, 100f);
                bool[] valid = MakeAllValid(w * h);
                float[] col = new float[w];
                for (int i = 0; i < w; i++) col[i] = 100f;
                GrayRefinedDefectRegion hRegion = MakeRegion(GrayRefinedRegionSource.Hill, 4, 4, 6, 8, true, 0.60, 3);
                GrayRefinedDefectRegion wRegion = MakeRegion(GrayRefinedRegionSource.WeakBlob, 2, 2, 10, 10, false, 0.20, 5);
                List<DefectProposal> ps = new List<DefectProposal>
                {
                    MakeProposal(hRegion, 3, DefectInstanceConsolidator.BuildRectRuns(4, 6, 4, 8), 0),
                    MakeProposal(wRegion, 5, DefectInstanceConsolidator.BuildRectRuns(2, 10, 2, 10), 1)
                };
                List<GrayRefinedDefectRegion> result = DefectInstanceConsolidator.Consolidate(
                    ps, new GrayDefectRefineOptions(), work, valid, w, h, col, w, h, 0, 0);
                return result.Count == 1 && result[0].Source == GrayRefinedRegionSource.Hill;
            }, ref failures);

            CheckAdaptiveCase("consolidation-hh-opposite-adjacent", () =>
            {
                int w = 20, h = 20;
                float[] work = MakeUniformWork(w, h, 100f);
                bool[] valid = MakeAllValid(w * h);
                float[] col = new float[w];
                for (int i = 0; i < w; i++) col[i] = 100f;
                GrayRefinedDefectRegion a = MakeRegion(GrayRefinedRegionSource.Hill, 4, 4, 8, 12, true, 0.50, 1);
                GrayRefinedDefectRegion b = MakeRegion(GrayRefinedRegionSource.Hill, 4, 4, 8, 12, false, 0.65, 2);
                List<DefectProposal> ps = new List<DefectProposal>
                {
                    MakeProposal(a, 1, DefectInstanceConsolidator.BuildRectRuns(4, 8, 4, 8), 0),
                    MakeProposal(b, 2, DefectInstanceConsolidator.BuildRectRuns(4, 8, 9, 12), 1)
                };
                List<GrayRefinedDefectRegion> result = DefectInstanceConsolidator.Consolidate(
                    ps, new GrayDefectRefineOptions(), work, valid, w, h, col, w, h, 0, 0);
                return result.Count == 1 && Math.Abs(result[0].Score - 0.65) < 1e-12
                    && result[0].LightMaskRuns != null && result[0].DarkMaskRuns != null
                    && result[0].LightMaskRuns.Length == 5 && result[0].DarkMaskRuns.Length == 5
                    && result[0].LightMaskRuns[0].Col1 == 4 && result[0].LightMaskRuns[0].Col2 == 8
                    && result[0].DarkMaskRuns[0].Col1 == 9 && result[0].DarkMaskRuns[0].Col2 == 12;
            }, ref failures);

            CheckAdaptiveCase("consolidation-keep-separated", () =>
            {
                int w = 20, h = 20;
                float[] work = MakeUniformWork(w, h, 100f);
                bool[] valid = MakeAllValid(w * h);
                float[] col = new float[w];
                for (int i = 0; i < w; i++) col[i] = 100f;
                GrayRefinedDefectRegion a = MakeRegion(GrayRefinedRegionSource.Hill, 1, 1, 5, 5, true, 0.60, 1);
                GrayRefinedDefectRegion b = MakeRegion(GrayRefinedRegionSource.Hill, 10, 10, 15, 15, true, 0.55, 2);
                List<DefectProposal> ps = new List<DefectProposal>
                {
                    MakeProposal(a, 1, DefectInstanceConsolidator.BuildRectRuns(1, 5, 1, 5), 0),
                    MakeProposal(b, 2, DefectInstanceConsolidator.BuildRectRuns(10, 15, 10, 15), 1)
                };
                List<GrayRefinedDefectRegion> result = DefectInstanceConsolidator.Consolidate(
                    ps, new GrayDefectRefineOptions(), work, valid, w, h, col, w, h, 0, 0);
                return result.Count == 2;
            }, ref failures);

            CheckAdaptiveCase("consolidation-orientation-veto", () =>
            {
                int w = 20, h = 20;
                float[] work = MakeUniformWork(w, h, 100f);
                bool[] valid = MakeAllValid(w * h);
                float[] col = new float[w];
                for (int i = 0; i < w; i++) col[i] = 100f;
                GrayRefinedDefectRegion horizontal = MakeRegion(GrayRefinedRegionSource.Hill, 5, 1, 6, 18, true, 0.60, 1);
                GrayRefinedDefectRegion vertical = MakeRegion(GrayRefinedRegionSource.WeakBlob, 1, 5, 18, 6, false, 0.20, 0);
                List<DefectProposal> ps = new List<DefectProposal>
                {
                    MakeProposal(horizontal, 1, DefectInstanceConsolidator.BuildRectRuns(5, 6, 1, 18), 0),
                    MakeProposal(vertical, 0, DefectInstanceConsolidator.BuildRectRuns(1, 18, 5, 6), 1)
                };
                List<GrayRefinedDefectRegion> result = DefectInstanceConsolidator.Consolidate(
                    ps, new GrayDefectRefineOptions(), work, valid, w, h, col, w, h, 0, 0);
                return result.Count == 2;
            }, ref failures);

            CheckAdaptiveCase("score-display-format", () =>
            {
                double maxScore = GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(1e9);
                return maxScore <= GrayHillDetectionParams.MaxCandidateScore + 1e-12
                    && GrayHillDetectionParams.FormatCandidateScore(maxScore) == "0.999"
                    && GrayHillDetectionParams.FormatCandidateScore(GrayHillDetectionParams.MaxCandidateScore) == "0.999"
                    && GrayHillDetectionParams.FormatCandidateScore(double.NaN) == "-";
            }, ref failures);

            CheckAdaptiveCase("core-profile-dark-band-proposal-score", () =>
            {
                // 核心背景剖面通道：右侧贴边黑带（强暗降与中等暗降）均输出精确范围的边缘暗带暗缺陷
                int w = 400, h = 200;
                foreach (byte bandGray in new byte[] { 10, 65 })
                {
                    List<GrayRefinedDefectRegion> regions = RunCoreProfileSynthetic(w, h,
                        (x, y) => x >= w - 20 ? bandGray : (byte)(110 + x * 10 / w));
                    bool found = false;
                    foreach (GrayRefinedDefectRegion region in regions)
                    {
                        if (region == null || region.Source != GrayRefinedRegionSource.EdgeDarkBand) continue;
                        if (region.IsLight) return false;
                        if (region.Col1 != w - 20 || region.Col2 != w - 1 || region.Row1 != 0 || region.Row2 != h - 1)
                            return false;
                        if (region.Score > GrayHillDetectionParams.MaxCandidateScore + 1e-12) return false;
                        if (GrayHillDetectionParams.FormatCandidateScore(region.Score) == "1.000") return false;
                        found = true;
                    }
                    if (!found) return false;
                }
                return true;
            }, ref failures);

            CheckAdaptiveCase("core-profile-edge-sliver-proposal", () =>
            {
                // 核心列剖面局部趋势通道：左右贴边弱暗条带（暗降未达背景暗带门限）均输出竖向条带
                int w = 400, h = 200;
                List<GrayRefinedDefectRegion> left = RunCoreProfileSynthetic(w, h,
                    (x, y) => x < 3 ? (byte)90 : (byte)(110 + x * 10 / w));
                bool leftOk = false;
                foreach (GrayRefinedDefectRegion region in left)
                {
                    if (region == null || region.Source != GrayRefinedRegionSource.VerticalSliver) continue;
                    if (region.IsLight || region.Col1 > 2 || region.Row1 != 0 || region.Row2 != h - 1) continue;
                    if (region.Score <= GrayHillDetectionParams.MaxCandidateScore + 1e-12
                        && GrayHillDetectionParams.FormatCandidateScore(region.Score) != "1.000")
                        leftOk = true;
                }
                List<GrayRefinedDefectRegion> right = RunCoreProfileSynthetic(w, h,
                    (x, y) => x >= w - 3 ? (byte)90 : (byte)(110 + y * 10 / h));
                bool rightOk = false;
                foreach (GrayRefinedDefectRegion region in right)
                {
                    if (region == null || region.Source != GrayRefinedRegionSource.VerticalSliver) continue;
                    if (region.IsLight || region.Col2 < w - 4 || region.Row1 != 0 || region.Row2 != h - 1) continue;
                    if (region.Score <= GrayHillDetectionParams.MaxCandidateScore + 1e-12
                        && GrayHillDetectionParams.FormatCandidateScore(region.Score) != "1.000")
                        rightOk = true;
                }
                return leftOk && rightOk;
            }, ref failures);

            CheckAdaptiveCase("core-profile-adjacent-bands-separate", () =>
            {
                // 相邻边（右 + 下）同时存在暗带：应按边段分别输出暗带候选，不能合并成整 ROI 外接框
                int w = 400, h = 200;
                List<GrayRefinedDefectRegion> regions = RunCoreProfileSynthetic(w, h,
                    (x, y) => (x >= w - 20 || y >= h - 20) ? (byte)10 : (byte)(110 + x * 10 / w));
                int count = 0;
                foreach (GrayRefinedDefectRegion region in regions)
                {
                    if (region == null || region.Source != GrayRefinedRegionSource.EdgeDarkBand || region.IsLight) continue;
                    bool isWholeRoi = region.Col1 <= 0 && region.Col2 >= w - 1
                        && region.Row1 <= 0 && region.Row2 >= h - 1;
                    if (isWholeRoi) return false;
                    count++;
                }
                return count == 2;
            }, ref failures);

            CheckAdaptiveCase("core-profile-narrow-edge-not-dark-band", () =>
            {
                // 宽 ROI 上极窄纯黑暗边（ROI 边缘明显暗结构，如黑带仅露出数像素）：低于背景暗带最小宽度比例，按竖向条带通道输出
                int w = 800, h = 200;
                List<GrayRefinedDefectRegion> regions = RunCoreProfileSynthetic(w, h,
                    (x, y) => (x >= w - 4) ? (byte)10 : (byte)(110 + x * 10 / w));
                bool hasSliver = false;
                foreach (GrayRefinedDefectRegion region in regions)
                {
                    if (region == null) continue;
                    if (region.Source == GrayRefinedRegionSource.EdgeDarkBand) return false;
                    if (region.Source == GrayRefinedRegionSource.VerticalSliver && !region.IsLight) hasSliver = true;
                }
                return hasSliver;
            }, ref failures);

            CheckAdaptiveCase("core-profile-masked-band-excluded", () =>
            {
                // 贴边黑带被屏蔽 ROI 覆盖时不输出边缘暗带候选
                int w = 400, h = 200;
                byte[] gray = new byte[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        gray[y * w + x] = (byte)(x >= w - 40 ? 10 : 110 + y * 10 / h);
                GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = gray };
                List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, w - 40, h - 1, w - 1) };
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, masks, 128, System.Threading.CancellationToken.None,
                    GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data,
                    new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 }, System.Threading.CancellationToken.None);
                List<GrayRefinedDefectRegion> regions = GrayDefectRefiner.Refine(data, hill, source,
                    new GrayDefectRefineOptions { WeakSpotPeakThreshold = 1.0 });
                foreach (GrayRefinedDefectRegion region in regions)
                    if (region != null && region.Source == GrayRefinedRegionSource.EdgeDarkBand) return false;
                return true;
            }, ref failures);

            return failures;
        }

        private static List<GrayRefinedDefectRegion> RunCoreProfileSynthetic(int w, int h, Func<int, int, byte> pixel)
        {
            byte[] gray = new byte[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    gray[y * w + x] = pixel(x, y);
            GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = gray };
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128, System.Threading.CancellationToken.None,
                GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
            GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data,
                new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 }, System.Threading.CancellationToken.None);
            return GrayDefectRefiner.Refine(data, hill, source, new GrayDefectRefineOptions { WeakSpotPeakThreshold = 1.0 });
        }

        private static float[] MakeUniformWork(int w, int h, float value)
        {
            float[] work = new float[w * h];
            for (int i = 0; i < work.Length; i++) work[i] = value;
            return work;
        }

        private static bool[] MakeAllValid(int n)
        {
            bool[] valid = new bool[n];
            for (int i = 0; i < n; i++) valid[i] = true;
            return valid;
        }

        private static GrayRefinedDefectRegion MakeRegion(GrayRefinedRegionSource source,
            int row1, int col1, int row2, int col2, bool isLight, double score, int hillLabel)
        {
            return new GrayRefinedDefectRegion
            {
                HillLabel = source == GrayRefinedRegionSource.Hill ? hillLabel : 0,
                Source = source,
                HillCells = Math.Max(1, (row2 - row1 + 1) * (col2 - col1 + 1)),
                Row1 = row1,
                Col1 = col1,
                Row2 = row2,
                Col2 = col2,
                PeakRow = (row1 + row2) / 2,
                PeakCol = (col1 + col2) / 2,
                PeakHeight = isLight ? 0.8 : -0.8,
                SignedPeak = isLight ? 0.8 : -0.8,
                IsLight = isLight,
                Score = score
            };
        }

        private static DefectProposal MakeProposal(GrayRefinedDefectRegion region, int hillLabel,
            MaskRun[] runs, int order)
        {
            DefectProposal p = new DefectProposal
            {
                Region = region,
                HillLabel = hillLabel,
                Runs = runs,
                Order = order
            };
            p.FinalizeMask();
            return p;
        }
    }
}
