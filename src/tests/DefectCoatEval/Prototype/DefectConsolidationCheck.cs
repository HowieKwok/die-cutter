using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Detection;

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
                return result.Count == 1 && Math.Abs(result[0].Score - 0.65) < 1e-12;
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

            CheckAdaptiveCase("edge-dark-band-proposal-score", () =>
            {
                int w = 40, h = 20;
                float[] work = MakeUniformWork(w, h, 100f);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < 5; x++) work[y * w + x] = 10f;
                bool[] valid = MakeAllValid(w * h);
                float[] col = new float[w];
                for (int i = 0; i < w; i++) col[i] = 100f;
                EdgeEvidenceResult edge = EdgeEvidenceExtractor.Collect(work, valid, w, h, col, w, h,
                    0, 0, 1.0, new GrayDefectRefineOptions(), true, 100f);
                if (edge.DarkBands.Count == 0) return false;
                for (int i = 0; i < edge.DarkBands.Count; i++)
                {
                    GrayRefinedDefectRegion region = edge.DarkBands[i].Region;
                    if (region == null || region.Source != GrayRefinedRegionSource.EdgeDarkBand) return false;
                    if (region.Score > GrayHillDetectionParams.MaxCandidateScore + 1e-12) return false;
                    if (GrayHillDetectionParams.FormatCandidateScore(region.Score) == "1.000") return false;
                }
                return true;
            }, ref failures);

            return failures;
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
