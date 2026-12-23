using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>主丘高度门槛口径：跟随当前检测阈值，或固定使用统一参考阈值 0.5。</summary>
    internal enum HillPrimaryHeightMode
    {
        FollowThreshold = 0,
        FixedReference = 1
    }

    /// <summary>分峰地形口径：当前饱和高度，或未饱和原始响应 z。</summary>
    internal enum HillTerrainMode
    {
        Height = 0,
        Raw = 1
    }

    /// <summary>主丘强度聚合口径：TopK 均值、相对强度门槛后 TopK、最强单峰。</summary>
    internal enum HillAggregateMode
    {
        TopK = 0,
        RelativeTopK = 1,
        Max = 2
    }

    /// <summary>山丘评分变体配置（离线原型使用，不改插件）。</summary>
    internal sealed class HillScoreVariant
    {
        public string Name;
        public HillPrimaryHeightMode HeightMode;
        public HillTerrainMode TerrainMode;
        public HillAggregateMode AggregateMode;
        public double RelativeRatio = 0.6;
        public int TopK = HillScorePrototype.DefaultTopK;
        public double MinProminence = HillScorePrototype.DefaultMinProminence;
    }

    /// <summary>山丘评分原型结果，含分数与诊断信息。</summary>
    internal sealed class HillScoreResult
    {
        public double Score;
        public int MainPeakCount;
        public double MaxRaw;
        public double MeanRaw;
        public bool UsedFallback;
        public int RelativeFiltered;
        public int SaturatedCells;
        public bool MixedPolarity;
        public int PositiveCells;
        public int NegativeCells;
        public double MaxPositiveHeight;
        public double MaxNegativeHeight;
        public double[] MainRaws = new double[0];
    }

    /// <summary>
    /// 山丘评分离线原型：复刻插件 GrayDefectRefiner.ComputeHillScore 口径，
    /// 通过变体开关对比主丘门槛、地形与聚合方式的差异；本轮仅测试工程使用，不修改插件。
    /// </summary>
    internal static class HillScorePrototype
    {
        /// <summary>历史山丘评分口径（仅供旧版评分离线对比原型使用）。</summary>
        public static double LegacyHillRawScore(double rawResponse)
        {
            double raw = double.IsNaN(rawResponse) || double.IsInfinity(rawResponse) ? 0 : Math.Abs(rawResponse);
            return GrayConspicuityScorer.ScoreFromAmplitude(raw, GrayAnomalyEnhancer.ZRef * GrayHillDetectionParams.ObviousnessReferenceThreshold);
        }

        // 与插件 GrayDefectRefiner.HillScoreMinProminence 保持一致（插件侧为 private，无法直接引用）
        public const int DefaultTopK = 3;
        public const double DefaultMinProminence = 0.05;
        private const double SaturationHeight = 1.0 - 1e-6;

        private static readonly int[] Dr = { -1, -1, -1, 0, 0, 1, 1, 1 };
        private static readonly int[] Dc = { -1, 0, 1, -1, 1, -1, 0, 1 };

        /// <summary>默认对照变体集合：baseline 对齐当前插件（max 聚合），oldTop3/fixed05 保留历史口径对照。</summary>
        public static List<HillScoreVariant> DefaultVariants()
        {
            return new List<HillScoreVariant>
            {
                new HillScoreVariant
                {
                    Name = "baseline",
                    HeightMode = HillPrimaryHeightMode.FollowThreshold,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.Max
                },
                new HillScoreVariant
                {
                    Name = "oldTop3",
                    HeightMode = HillPrimaryHeightMode.FollowThreshold,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.TopK
                },
                new HillScoreVariant
                {
                    Name = "fixed05",
                    HeightMode = HillPrimaryHeightMode.FixedReference,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.TopK
                },
                new HillScoreVariant
                {
                    Name = "fixed05_max",
                    HeightMode = HillPrimaryHeightMode.FixedReference,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.Max
                },
                new HillScoreVariant
                {
                    Name = "rel50",
                    HeightMode = HillPrimaryHeightMode.FollowThreshold,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.RelativeTopK,
                    RelativeRatio = 0.50
                },
                new HillScoreVariant
                {
                    Name = "rel60",
                    HeightMode = HillPrimaryHeightMode.FollowThreshold,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.RelativeTopK,
                    RelativeRatio = 0.60
                },
                new HillScoreVariant
                {
                    Name = "rel70",
                    HeightMode = HillPrimaryHeightMode.FollowThreshold,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.RelativeTopK,
                    RelativeRatio = 0.70
                },
                new HillScoreVariant
                {
                    Name = "rawTerrain",
                    HeightMode = HillPrimaryHeightMode.FollowThreshold,
                    TerrainMode = HillTerrainMode.Raw,
                    AggregateMode = HillAggregateMode.TopK
                }
            };
        }

        /// <summary>
        /// 按变体计算单个山丘候选的分数。baseline 变体与插件当前 ComputeHillScore 逐位一致。
        /// </summary>
        public static HillScoreResult Evaluate(GraySurfaceData data, GrayHillDefectResult hill,
            GrayRefinedDefectRegion region, double hillThreshold, HillScoreVariant variant)
        {
            if (region == null)
                return EvaluateSign(data, hill, 0, 1, 0.0, hillThreshold, variant);
            return EvaluateSign(data, hill, region.HillLabel, region.IsLight ? 1 : -1,
                region.PeakHeight, hillThreshold, variant);
        }

        /// <summary>
        /// 指定极性与标签的评分核心；用于混合极性诊断时分别评估两侧极性。
        /// </summary>
        public static HillScoreResult EvaluateSign(GraySurfaceData data, GrayHillDefectResult hill,
            int label, int sign, double fallbackPeakHeight, double hillThreshold, HillScoreVariant variant)
        {
            if (variant == null)
            {
                variant = new HillScoreVariant
                {
                    Name = "baseline",
                    HeightMode = HillPrimaryHeightMode.FollowThreshold,
                    TerrainMode = HillTerrainMode.Height,
                    AggregateMode = HillAggregateMode.Max
                };
            }
            double fallbackRaw = HeightToRawResponse(fallbackPeakHeight);
            HillScoreResult result = new HillScoreResult
            {
                Score = LegacyHillRawScore(fallbackRaw),
                MainPeakCount = 0,
                MaxRaw = fallbackRaw,
                MeanRaw = fallbackRaw,
                UsedFallback = true,
                MainRaws = new double[] { fallbackRaw }
            };
            if (data == null || hill == null || hill.Labels == null || label <= 0)
                return result;
            float[,] heights = data.DetectHeights ?? data.Heights;
            if (heights == null)
                return result;
            float[,] rawSnr = data.DetectRawSnr;
            int gw = Math.Min(data.GridWidth, hill.Labels.GetLength(1));
            int gh = Math.Min(data.GridHeight, hill.Labels.GetLength(0));
            if (gw <= 0 || gh <= 0 || heights.GetLength(0) < gh || heights.GetLength(1) < gw)
                return result;

            bool rawTerrain = variant.TerrainMode == HillTerrainMode.Raw;
            double effectiveThreshold = variant.HeightMode == HillPrimaryHeightMode.FixedReference
                ? GrayHillDetectionParams.ObviousnessReferenceThreshold
                : hillThreshold;
            double primaryThreshold = Math.Max(0.0, effectiveThreshold) * (rawTerrain ? GrayAnomalyEnhancer.ZRef : 1.0);
            double minProminence = variant.MinProminence * (rawTerrain ? GrayAnomalyEnhancer.ZRef : 1.0);

            int gridCount = gw * gh;
            int[] localOf = new int[gridCount];
            for (int i = 0; i < gridCount; i++) localOf[i] = -1;
            List<int> flatCells = new List<int>(64);
            List<double> cellVals = new List<double>(64);
            List<double> cellRaws = new List<double>(64);
            int saturatedCells = 0;
            int positiveCells = 0;
            int negativeCells = 0;
            double maxPositiveHeight = 0;
            double maxNegativeHeight = 0;
            for (int gr = 0; gr < gh; gr++)
            {
                int row = gr * gw;
                for (int gc = 0; gc < gw; gc++)
                {
                    if (hill.Labels[gr, gc] != label) continue;
                    float hv = heights[gr, gc];
                    if (float.IsNaN(hv) || float.IsInfinity(hv)) continue;
                    double absH = Math.Abs((double)hv);
                    if (absH >= SaturationHeight) saturatedCells++;
                    if (hv > 1e-9f)
                    {
                        positiveCells++;
                        if (hv > maxPositiveHeight) maxPositiveHeight = hv;
                    }
                    else if (hv < -1e-9f)
                    {
                        negativeCells++;
                        if (-hv > maxNegativeHeight) maxNegativeHeight = -hv;
                    }
                    double v = sign * (double)hv;
                    if (v <= 0) continue;
                    double raw = 0;
                    if (rawSnr != null && gr < rawSnr.GetLength(0) && gc < rawSnr.GetLength(1))
                        raw = Math.Abs((double)rawSnr[gr, gc]);
                    if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 0)
                        raw = HeightToRawResponse(v);
                    double elevation = rawTerrain ? raw : v;
                    if (elevation <= 0 || double.IsNaN(elevation) || double.IsInfinity(elevation)) continue;
                    int flat = row + gc;
                    localOf[flat] = flatCells.Count;
                    flatCells.Add(flat);
                    cellVals.Add(elevation);
                    cellRaws.Add(raw);
                }
            }
            result.SaturatedCells = saturatedCells;
            result.PositiveCells = positiveCells;
            result.NegativeCells = negativeCells;
            result.MaxPositiveHeight = maxPositiveHeight;
            result.MaxNegativeHeight = maxNegativeHeight;
            result.MixedPolarity = positiveCells > 0 && negativeCells > 0;
            int m = flatCells.Count;
            if (m <= 0) return result;

            double[] val = cellVals.ToArray();
            double[] rawVal = cellRaws.ToArray();
            int[] order = new int[m];
            for (int i = 0; i < m; i++) order[i] = i;
            Array.Sort(order, (a, b) => val[b].CompareTo(val[a]));
            int[] parent = new int[m];
            double[] compPeak = new double[m];
            double[] compRaw = new double[m];
            for (int i = 0; i < m; i++) parent[i] = -1;
            List<double> peakHeights = new List<double>();
            List<double> peakProminences = new List<double>();
            List<double> peakRaws = new List<double>();
            for (int oi = 0; oi < m; oi++)
            {
                int idx = order[oi];
                parent[idx] = idx;
                compPeak[idx] = val[idx];
                compRaw[idx] = rawVal[idx];
                int flat = flatCells[idx];
                int gr = flat / gw;
                int gc = flat - gr * gw;
                double level = val[idx];
                for (int k = 0; k < 8; k++)
                {
                    int nr = gr + Dr[k], nc = gc + Dc[k];
                    if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                    int nlocal = localOf[nr * gw + nc];
                    if (nlocal < 0 || parent[nlocal] < 0) continue;
                    int ra = FindRoot(parent, idx);
                    int rb = FindRoot(parent, nlocal);
                    if (ra == rb) continue;
                    bool swap = compPeak[rb] > compPeak[ra]
                        || (Math.Abs(compPeak[rb] - compPeak[ra]) <= 1e-12 && compRaw[rb] > compRaw[ra]);
                    if (swap)
                    {
                        int t = ra;
                        ra = rb;
                        rb = t;
                    }
                    peakHeights.Add(compPeak[rb]);
                    peakProminences.Add(Math.Max(0.0, compPeak[rb] - level));
                    peakRaws.Add(compRaw[rb]);
                    parent[rb] = ra;
                }
            }
            for (int i = 0; i < m; i++)
            {
                if (parent[i] != i) continue;
                peakHeights.Add(compPeak[i]);
                peakProminences.Add(compPeak[i]);
                peakRaws.Add(compRaw[i]);
            }

            List<double> mainRaws = new List<double>();
            for (int i = 0; i < peakHeights.Count; i++)
            {
                if (peakHeights[i] >= primaryThreshold - 1e-9 && peakProminences[i] >= minProminence)
                    mainRaws.Add(peakRaws[i]);
            }
            int mainPeakCount = mainRaws.Count;
            bool usedFallback = false;
            if (mainRaws.Count == 0)
            {
                mainRaws.Add(fallbackRaw);
                usedFallback = true;
            }
            mainRaws.Sort((a, b) => b.CompareTo(a));
            result.MainPeakCount = mainPeakCount;
            result.UsedFallback = usedFallback;
            result.MaxRaw = mainRaws[0];
            result.MainRaws = mainRaws.ToArray();

            List<double> selected = mainRaws;
            if (!usedFallback && variant.AggregateMode == HillAggregateMode.RelativeTopK && mainRaws.Count > 0)
            {
                double maxRaw = mainRaws[0];
                double ratio = variant.RelativeRatio;
                if (ratio < 0) ratio = 0;
                if (ratio > 1) ratio = 1;
                double cutoff = maxRaw * ratio;
                List<double> kept = new List<double>(mainRaws.Count);
                int filtered = 0;
                for (int i = 0; i < mainRaws.Count; i++)
                {
                    if (mainRaws[i] >= cutoff - 1e-12) kept.Add(mainRaws[i]);
                    else filtered++;
                }
                result.RelativeFiltered = filtered;
                if (kept.Count > 0) selected = kept;
            }

            int take;
            if (variant.AggregateMode == HillAggregateMode.Max)
                take = 1;
            else
                take = Math.Min(Math.Max(1, variant.TopK), selected.Count);
            if (take <= 0) take = 1;
            double sum = 0;
            for (int i = 0; i < take; i++) sum += selected[i];
            result.MeanRaw = sum / take;
            result.Score = LegacyHillRawScore(result.MeanRaw);
            return result;
        }

        /// <summary>高度换算为同口径原始响应（未饱和 z），与插件 HeightToRawResponse 一致。</summary>
        public static double HeightToRawResponse(double height)
        {
            double h = Math.Abs(height);
            if (double.IsNaN(h) || double.IsInfinity(h) || h <= 0) return 0;
            return h * GrayAnomalyEnhancer.ZRef;
        }

        private static int FindRoot(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }
    }
}
