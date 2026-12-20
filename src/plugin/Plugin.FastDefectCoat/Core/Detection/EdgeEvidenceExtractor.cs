using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Visualization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>边缘证据提取结果：细竖向条带与贴边宽暗带（边缘暗带）两类提案。</summary>
    internal sealed class EdgeEvidenceResult
    {
        public readonly List<DefectProposal> Slivers = new List<DefectProposal>();
        public readonly List<DefectProposal> DarkBands = new List<DefectProposal>();
    }

    /// <summary>
    /// ROI 边缘证据提取器：统一生成竖向条带与边缘暗带两类边缘缺陷提案。
    /// 两者共享列剖面/主体亮度统计，作为真实边缘缺陷证据进入统一实例合并器。
    /// </summary>
    internal static class EdgeEvidenceExtractor
    {
        private const double EdgeSliverDevThreshold = 15.0;

        public static EdgeEvidenceResult Collect(float[] work, bool[] workValid, int workW, int workH,
            float[] colProfile, int srcW, int srcH, int originRow, int originCol, double b,
            GrayDefectRefineOptions options, bool roiUsable, float referenceP75)
        {
            EdgeEvidenceResult result = new EdgeEvidenceResult();
            if (work == null || colProfile == null || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0)
                return result;
            CollectVerticalSlivers(result.Slivers, work, workW, workH, colProfile, srcW, srcH,
                originRow, originCol, b);
            if (roiUsable && workValid != null && options != null && options.EdgeDarkBandMinRatio > 0)
            {
                CollectDarkBands(result.DarkBands, work, workValid, workW, workH, srcW, srcH,
                    originRow, originCol, referenceP75, options);
            }
            return result;
        }

        private static void CollectVerticalSlivers(List<DefectProposal> proposals, float[] work,
            int workW, int workH, float[] colProfile, int srcW, int srcH, int originRow, int originCol, double b)
        {
            double[] dev = new double[workW];
            double[] zVert = new double[workW];
            float[] window = new float[21];
            for (int x = 0; x < workW; x++)
            {
                for (int k = -10; k <= 10; k++) window[k + 10] = colProfile[ReflectIndex(x + k, workW)];
                Array.Sort(window);
                double trend = window[10];
                double d = colProfile[x] - trend;
                dev[x] = d;
                double ad = Math.Abs(d);
                bool boundaryCol = x < 3 || x >= workW - 5;
                double dead = (boundaryCol ? 10.0 : 2.5) * b;
                double scale = (boundaryCol ? 1.0 : 0.25) * b;
                if (ad > dead)
                {
                    double z = (ad - dead) / scale;
                    zVert[x] = d >= 0 ? z : -z;
                }
            }
            double devThresh = EdgeSliverDevThreshold * b;
            int xCur = 0;
            while (xCur < workW)
            {
                if (Math.Abs(dev[xCur]) < devThresh) { xCur++; continue; }
                int start = xCur;
                int end = xCur;
                int gap = 0;
                int probe = xCur + 1;
                while (probe < workW)
                {
                    if (Math.Abs(dev[probe]) >= devThresh)
                    {
                        end = probe;
                        gap = 0;
                    }
                    else
                    {
                        gap++;
                        if (gap > 2) break;
                    }
                    probe++;
                }
                int localC1 = (int)((long)start * srcW / workW);
                int localC2 = (int)((long)(end + 1) * srcW / workW) - 1;
                if (localC2 < localC1) localC2 = localC1;
                if (localC2 >= srcW) localC2 = srcW - 1;
                int col1 = originCol + localC1;
                int col2 = originCol + localC2;

                int bestX = start;
                double bestAbs = 0;
                double maxAbsDev = 0;
                for (int x = start; x <= end; x++)
                {
                    double a = Math.Abs(zVert[x]);
                    if (a > bestAbs) { bestAbs = a; bestX = x; }
                    double ad = Math.Abs(dev[x]);
                    if (ad > maxAbsDev) maxAbsDev = ad;
                }
                double sliverRatio = devThresh > 1e-6 ? maxAbsDev / devThresh : 1.0;
                double sliverScore = GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(sliverRatio);
                if (bestAbs > 0)
                {
                    double peakH = Math.Min(1.0, bestAbs / GrayAnomalyEnhancer.ZRef);
                    double signed = zVert[bestX] >= 0 ? peakH : -peakH;
                    GrayRefinedDefectRegion nr = new GrayRefinedDefectRegion
                    {
                        HillLabel = 0,
                        Source = GrayRefinedRegionSource.VerticalSliver,
                        HillCells = Math.Max(1, end - start + 1),
                        Row1 = originRow,
                        Row2 = originRow + srcH - 1,
                        Col1 = col1,
                        Col2 = col2,
                        PeakRow = originRow + srcH / 2,
                        PeakCol = (col1 + col2) / 2,
                        PeakHeight = peakH,
                        SignedPeak = signed,
                        IsLight = signed >= 0,
                        Score = sliverScore
                    };
                    MaskRun[] runs = DefectInstanceConsolidator.BuildRectRuns(0, workH - 1, start, end);
                    proposals.Add(CreateProposal(nr, runs));
                }
                xCur = probe;
            }
        }

        private static void CollectDarkBands(List<DefectProposal> proposals, float[] work, bool[] workValid,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol,
            float referenceBrightness, GrayDefectRefineOptions options)
        {
            double ratio = options.EdgeDarkBandMinRatio;
            double drop = options.EdgeDarkBandGrayDrop;
            if (ratio <= 0 || work == null || workValid == null || workW <= 0 || workH <= 0) return;
            if (drop <= 0) drop = 30.0;
            double darkLimit = referenceBrightness - drop;
            if (darkLimit <= 0) return;
            int minCols = Math.Max(4, (int)Math.Ceiling(workW * ratio));
            int minRows = Math.Max(4, (int)Math.Ceiling(workH * ratio));

            int count = 0;
            while (count < workW && IsDarkWorkColumn(work, workValid, workW, workH, count, (float)darkLimit)) count++;
            if (count >= minCols)
                AddDarkBandProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    0, count - 1, 0, workH - 1, count, referenceBrightness, drop);
            count = 0;
            while (count < workW && IsDarkWorkColumn(work, workValid, workW, workH, workW - 1 - count, (float)darkLimit)) count++;
            if (count >= minCols)
                AddDarkBandProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    workW - count, workW - 1, 0, workH - 1, count, referenceBrightness, drop);
            count = 0;
            while (count < workH && IsDarkWorkRow(work, workValid, workW, workH, count, (float)darkLimit)) count++;
            if (count >= minRows)
                AddDarkBandProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    0, workW - 1, 0, count - 1, count, referenceBrightness, drop);
            count = 0;
            while (count < workH && IsDarkWorkRow(work, workValid, workW, workH, workH - 1 - count, (float)darkLimit)) count++;
            if (count >= minRows)
                AddDarkBandProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    0, workW - 1, workH - count, workH - 1, count, referenceBrightness, drop);
        }

        private static void AddDarkBandProposal(List<DefectProposal> proposals,
            float[] work, bool[] workValid, int workW, int workH,
            int srcW, int srcH, int originRow, int originCol, int wx0, int wx1, int wy0, int wy1, int cells,
            float referenceBrightness, double dropThreshold)
        {
            GrayRefinedDefectRegion nr = BuildDarkBandRegion(work, workValid, workW, workH,
                srcW, srcH, originRow, originCol, wx0, wx1, wy0, wy1, cells, referenceBrightness, dropThreshold);
            MaskRun[] runs = DefectInstanceConsolidator.BuildRectRuns(wy0, wy1, wx0, wx1);
            proposals.Add(CreateProposal(nr, runs));
        }

        private static GrayRefinedDefectRegion BuildDarkBandRegion(
            float[] work, bool[] workValid, int workW, int workH,
            int srcW, int srcH, int originRow, int originCol, int wx0, int wx1, int wy0, int wy1, int cells,
            float referenceBrightness, double dropThreshold)
        {
            double dropSum = 0;
            int darkCount = 0;
            double darkLimit = referenceBrightness - dropThreshold;
            if (work != null && workValid != null)
            {
                for (int y = wy0; y <= wy1; y++)
                {
                    int off = y * workW;
                    for (int x = wx0; x <= wx1; x++)
                    {
                        int idx = off + x;
                        if (!workValid[idx] || work[idx] >= darkLimit) continue;
                        dropSum += referenceBrightness - work[idx];
                        darkCount++;
                    }
                }
            }
            double dropRatio = dropThreshold > 1e-6 && darkCount > 0
                ? (dropSum / darkCount) / dropThreshold : 1.0;
            double overflowScore = GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(dropRatio);
            int localC1 = (int)((long)wx0 * srcW / workW);
            int localC2 = (int)((long)(wx1 + 1) * srcW / workW) - 1;
            if (localC2 < localC1) localC2 = localC1;
            if (localC2 >= srcW) localC2 = srcW - 1;
            int localR1 = (int)((long)wy0 * srcH / workH);
            int localR2 = (int)((long)(wy1 + 1) * srcH / workH) - 1;
            if (localR2 < localR1) localR2 = localR1;
            if (localR2 >= srcH) localR2 = srcH - 1;
            int col1 = originCol + localC1;
            int col2 = originCol + localC2;
            int row1 = originRow + localR1;
            int row2 = originRow + localR2;
            return new GrayRefinedDefectRegion
            {
                HillLabel = 0,
                Source = GrayRefinedRegionSource.EdgeDarkBand,
                HillCells = Math.Max(1, cells),
                Row1 = row1,
                Row2 = row2,
                Col1 = col1,
                Col2 = col2,
                PeakRow = row1 + (row2 - row1) / 2,
                PeakCol = col1 + (col2 - col1) / 2,
                PeakHeight = 1.0,
                SignedPeak = -1.0,
                IsLight = false,
                Score = overflowScore
            };
        }

        private static bool IsDarkWorkColumn(float[] work, bool[] workValid, int workW, int workH, int x, float darkLimit)
        {
            int dark = 0;
            int valid = 0;
            for (int y = 0; y < workH; y++)
            {
                int idx = y * workW + x;
                if (!workValid[idx]) continue;
                valid++;
                if (work[idx] < darkLimit) dark++;
            }
            return valid > 0 && dark * 2 >= valid;
        }

        private static bool IsDarkWorkRow(float[] work, bool[] workValid, int workW, int workH, int y, float darkLimit)
        {
            int dark = 0;
            int valid = 0;
            int offset = y * workW;
            for (int x = 0; x < workW; x++)
            {
                int idx = offset + x;
                if (!workValid[idx]) continue;
                valid++;
                if (work[idx] < darkLimit) dark++;
            }
            return valid > 0 && dark * 2 >= valid;
        }

        private static DefectProposal CreateProposal(GrayRefinedDefectRegion region, MaskRun[] runs)
        {
            DefectProposal proposal = new DefectProposal
            {
                Region = region,
                HillLabel = 0,
                Runs = runs ?? new MaskRun[0],
                Order = 0
            };
            proposal.FinalizeMask();
            return proposal;
        }

        private static int ReflectIndex(int i, int n)
        {
            if (n <= 1) return 0;
            while (i < 0 || i >= n)
            {
                if (i < 0) i = -i - 1;
                if (i >= n) i = 2 * n - i - 1;
            }
            return i;
        }
    }
}
