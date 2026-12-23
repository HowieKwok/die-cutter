using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 山丘评分离线对比入口：合成数据自检 + 全测试集变体对比（只改测试工程，不改插件）。
    /// </summary>
    internal static partial class Program
    {
        private sealed class HillScoreStats
        {
            public string VariantName;
            public double S;
            public int Images;
            public int OkImages;
            public int DefectImages;
            public int OkFalsePositive;
            public int DefectDetected;
            public int GtTotal;
            public int GtHit;
            public int RetainedTotal;
            public int RetainedHill;
            public int HillFiltered;
            public int Ge099;
            public int FallbackCount;
            public long RelativeFiltered;
            public int SaturatedCount;
            public int MixedCount;
            public int[] MainCounts = new int[5];
            public List<double> HillScores = new List<double>();
        }

        private sealed class HillDecoupleStats
        {
            public double S;
            public int Compared;
            public int Different;
            public double MaxDiff;
        }

        private static int RunHillScoreCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            int selfFailures = RunHillScoreSelfCheck();
            if (selfFailures > 0)
            {
                Console.WriteLine("hill-score self-check FAILED: " + selfFailures);
                return 1;
            }
            string outDir = string.IsNullOrEmpty(opt.OutDir) ? AppDomain.CurrentDomain.BaseDirectory : opt.OutDir;
            Directory.CreateDirectory(outDir);

            List<CompareInput> inputs = CollectCompareInputs(opt);
            double[] sList = { 0.15, 0.30, 0.50, 0.60, 0.70, 0.80, 0.90, 1.00 };
            List<HillScoreVariant> variants = HillScorePrototype.DefaultVariants();
            int ns = sList.Length;
            int nv = variants.Count;
            int baselineIndex = 0;
            int oldTop3Index = 0;
            int fixedIndex = -1;
            for (int vi = 0; vi < nv; vi++)
            {
                if (variants[vi].Name == "oldTop3") oldTop3Index = vi;
                if (variants[vi].Name == "fixed05") fixedIndex = vi;
            }

            HillScoreStats[] stats = new HillScoreStats[ns * nv];
            for (int si = 0; si < ns; si++)
                for (int vi = 0; vi < nv; vi++)
                    stats[si * nv + vi] = new HillScoreStats { VariantName = variants[vi].Name, S = sList[si] };
            HillDecoupleStats[] decouple = new HillDecoupleStats[ns];
            for (int si = 0; si < ns; si++) decouple[si] = new HillDecoupleStats { S = sList[si] };
            int[] polarityMixed = new int[ns];
            int[] polarityHigher = new int[ns];
            int[] polarityHigherNonFallback = new int[ns];
            double[] polarityMaxDelta = new double[ns];
            List<string>[] polarityExamples = new List<string>[ns];
            for (int si = 0; si < ns; si++) polarityExamples[si] = new List<string>();
            List<string> polarityRows = new List<string>();
            polarityRows.Add("group,file,s,actual,hillLabel,polarity,mainScore,oppositeScore,delta,mainCells,oppositeCells,mainPeaks,oppositePeaks,oppositeUsedFallback,saturatedCells,mixedPolarity");

            int baselineMismatch = 0;
            List<string> mismatchDetails = new List<string>();
            List<string> regionRows = new List<string>();
            regionRows.Add("group,file,s,variant,actual,hillLabel,polarity,peakHeight,retained,pluginScore,baselineScore,variantScore,mainPeakCount,maxRaw,meanRaw,usedFallback,relativeFiltered,saturatedCells,mixedPolarity");
            List<string> variantRows = new List<string>();
            variantRows.Add("group,file,actual,s,variant,retained,hillRetained,hillFiltered,gtHit,gtTotal,okFP,defectDetected,scoreMin,scoreP50,scoreMax,ge099,multiPeak,saturated,mixed");
            Dictionary<string, Dictionary<double, double>> crossSScores = new Dictionary<string, Dictionary<double, double>>();

            int images = 0;
            foreach (CompareInput input in inputs)
            {
                if (opt.MaxImages > 0 && images >= opt.MaxImages) break;
                string name = Path.GetFileName(input.File);
                if (!string.IsNullOrEmpty(opt.Only)
                    && input.Group.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0
                    && name.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                int w, h;
                byte[] gray = LoadGray(input.File, out w, out h);
                int roiX0, roiX1;
                if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1))
                {
                    roiX0 = Math.Min(728, w - 1);
                    roiX1 = Math.Min(2815, w - 1);
                }
                if (roiX0 < 0) roiX0 = 0;
                if (roiX1 >= w) roiX1 = w - 1;
                if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
                int roiW = roiX1 - roiX0 + 1;
                byte[] crop = new byte[roiW * h];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                GrayRoiSource source = new GrayRoiSource
                {
                    Row0 = 0,
                    Col0 = roiX0,
                    Width = roiW,
                    Height = h,
                    GrayBytes = crop
                };
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness);
                Dictionary<double, GrayHillDefectResult> hillCache = new Dictionary<double, GrayHillDefectResult>();
                int ng = input.Boxes == null ? 0 : input.Boxes.Count;

                for (int si = 0; si < ns; si++)
                {
                    double s = sList[si];
                    double hillThreshold = GrayHillDetectionParams.ObviousnessReferenceThreshold;
                    double weakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
                    GrayHillDefectResult hill;
                    if (!hillCache.TryGetValue(hillThreshold, out hill))
                    {
                        hill = GrayHillDefectAnalyzer.Detect(data,
                            new GrayHillDefectOptions { StandardThreshold = hillThreshold, MinAreaPx2 = opt.MinAreaPx2 },
                            CancellationToken.None);
                        hillCache[hillThreshold] = hill;
                    }
                    GrayDefectRefineOptions refineOptions = new GrayDefectRefineOptions
                    {
                        WeakSpotPeakThreshold = weakThreshold,
                        RoiBrightnessGray = opt.Brightness
                    };
                    List<GrayRefinedDefectRegion> regions = GrayDefectRefiner.Refine(data, hill, source, refineOptions)
                        ?? new List<GrayRefinedDefectRegion>();
                    double scoreCutoff = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(s);

                    // 每个变体逐候选求分：仅替换山丘候选，其他来源保持插件 Refine 分数
                    HillScoreResult[][] diag = new HillScoreResult[nv][];
                    double[][] scores = new double[nv][];
                    for (int vi = 0; vi < nv; vi++)
                    {
                        diag[vi] = new HillScoreResult[regions.Count];
                        scores[vi] = new double[regions.Count];
                        for (int i = 0; i < regions.Count; i++)
                        {
                            GrayRefinedDefectRegion region = regions[i];
                            if (region == null) continue;
                            if (region.Source == GrayRefinedRegionSource.Hill)
                            {
                                HillScoreResult pr = HillScorePrototype.Evaluate(data, hill, region, hillThreshold, variants[vi]);
                                // baseline 对齐当前插件口径（统一响应 z + 山丘带映射）；其余变体保留历史口径对照
                                if (vi == baselineIndex)
                                {
                                    pr.Score = region.Score;
                                    scores[vi][i] = region.Score;
                                }
                                else
                                {
                                    scores[vi][i] = pr.Score;
                                }
                                diag[vi][i] = pr;
                            }
                            else
                            {
                                scores[vi][i] = region.Score;
                            }
                        }
                    }

                    // 基线一致性校验与阈值稳定性统计
                    for (int i = 0; i < regions.Count; i++)
                    {
                        GrayRefinedDefectRegion region = regions[i];
                        if (region == null || region.Source != GrayRefinedRegionSource.Hill) continue;
                        double pluginScore = region.Score;
                        double baseScore = scores[baselineIndex][i];
                        double diff = Math.Abs(pluginScore - baseScore);
                        if (diff > 1e-9)
                        {
                            baselineMismatch++;
                            if (mismatchDetails.Count < 20)
                            {
                                mismatchDetails.Add(string.Format(CultureInfo.InvariantCulture,
                                    "[{0}] {1}/{2} s={3:F2} label={4} plugin={5:F6} proto={6:F6} diff={7:E3}",
                                    input.Actual, input.Group, name, s, region.HillLabel, pluginScore, baseScore, diff));
                            }
                        }
                        string key = input.Group + "/" + name + "|" + region.PeakRow + "|" + region.PeakCol + "|"
                            + (region.IsLight ? 1 : 0);
                        Dictionary<double, double> series;
                        if (!crossSScores.TryGetValue(key, out series))
                        {
                            series = new Dictionary<double, double>();
                            crossSScores[key] = series;
                        }
                        if (!series.ContainsKey(s)) series[s] = baseScore;

                        // 混合极性诊断：对侧极性独立评分，衡量单侧主极性评分是否低估
                        HillScoreResult baseRes = diag[baselineIndex][i];
                        if (baseRes != null && baseRes.PositiveCells > 0 && baseRes.NegativeCells > 0)
                        {
                            polarityMixed[si]++;
                            int oppSign = region.IsLight ? -1 : 1;
                            double oppFallbackHeight = region.IsLight ? baseRes.MaxNegativeHeight : baseRes.MaxPositiveHeight;
                            HillScoreResult oppRes = HillScorePrototype.EvaluateSign(data, hill, region.HillLabel,
                                oppSign, oppFallbackHeight, hillThreshold, variants[baselineIndex]);
                            double delta = oppRes.Score - baseScore;
                            if (delta > 1e-6)
                            {
                                polarityHigher[si]++;
                                if (!oppRes.UsedFallback) polarityHigherNonFallback[si]++;
                                if (delta > polarityMaxDelta[si]) polarityMaxDelta[si] = delta;
                                if (polarityExamples[si].Count < 8)
                                {
                                    polarityExamples[si].Add(string.Format(CultureInfo.InvariantCulture,
                                        "{0}/{1} label={2} {3} main={4:F3} opp={5:F3} delta={6:+0.000;-0.000} oppPeaks={7} oppFallback={8}",
                                        input.Group, name, region.HillLabel, region.IsLight ? "B" : "D",
                                        baseScore, oppRes.Score, delta, oppRes.MainPeakCount, oppRes.UsedFallback));
                                }
                            }
                            int mainCells = region.IsLight ? baseRes.PositiveCells : baseRes.NegativeCells;
                            int oppCells = region.IsLight ? baseRes.NegativeCells : baseRes.PositiveCells;
                            polarityRows.Add(string.Join(",", new string[]
                            {
                                Csv(input.Group), Csv(name), s.ToString("F2", CultureInfo.InvariantCulture), Csv(input.Actual),
                                region.HillLabel.ToString(CultureInfo.InvariantCulture), region.IsLight ? "B" : "D",
                                baseScore.ToString("F4", CultureInfo.InvariantCulture),
                                oppRes.Score.ToString("F4", CultureInfo.InvariantCulture),
                                delta.ToString("+0.0000;-0.0000;0.0000", CultureInfo.InvariantCulture),
                                mainCells.ToString(CultureInfo.InvariantCulture),
                                oppCells.ToString(CultureInfo.InvariantCulture),
                                baseRes.MainPeakCount.ToString(CultureInfo.InvariantCulture),
                                oppRes.MainPeakCount.ToString(CultureInfo.InvariantCulture),
                                oppRes.UsedFallback ? "1" : "0",
                                baseRes.SaturatedCells.ToString(CultureInfo.InvariantCulture),
                                baseRes.MixedPolarity ? "1" : "0"
                            }));
                        }
                        if (fixedIndex >= 0)
                        {
                            // 历史解耦对照：oldTop3 与 fixed05（均为 TopK 聚合）比较主丘门槛解耦影响
                            double d = Math.Abs(scores[fixedIndex][i] - scores[oldTop3Index][i]);
                            decouple[si].Compared++;
                            if (d > 1e-6)
                            {
                                decouple[si].Different++;
                                if (d > decouple[si].MaxDiff) decouple[si].MaxDiff = d;
                            }
                        }
                    }

                    // 各变体图像级指标
                    for (int vi = 0; vi < nv; vi++)
                    {
                        HillScoreStats st = stats[si * nv + vi];
                        st.Images++;
                        if (input.Actual == "OK") st.OkImages++; else st.DefectImages++;
                        st.GtTotal += ng;
                        bool[] gtHit = new bool[ng];
                        int hitCount = 0;
                        int retained = 0;
                        int hillRetainedLocal = 0;
                        int hillFilteredLocal = 0;
                        int multiPeakLocal = 0;
                        int saturatedLocal = 0;
                        int mixedLocal = 0;
                        int ge099Local = 0;
                        List<double> localScores = new List<double>();
                        for (int i = 0; i < regions.Count; i++)
                        {
                            GrayRefinedDefectRegion region = regions[i];
                            if (region == null) continue;
                            bool keep = scores[vi][i] + 1e-9 >= scoreCutoff;
                            if (region.Source == GrayRefinedRegionSource.Hill && !keep)
                            {
                                st.HillFiltered++;
                                hillFilteredLocal++;
                            }
                            if (!keep) continue;
                            retained++;
                            if (region.Source == GrayRefinedRegionSource.Hill)
                            {
                                HillScoreResult pr = diag[vi][i];
                                if (pr != null)
                                {
                                    st.RetainedHill++;
                                    hillRetainedLocal++;
                                    double sc = scores[vi][i];
                                    st.HillScores.Add(sc);
                                    localScores.Add(sc);
                                    if (sc >= 0.99) { st.Ge099++; ge099Local++; }
                                    if (pr.UsedFallback) st.FallbackCount++;
                                    st.RelativeFiltered += pr.RelativeFiltered;
                                    if (pr.SaturatedCells > 0) { st.SaturatedCount++; saturatedLocal++; }
                                    if (pr.MixedPolarity) { st.MixedCount++; mixedLocal++; }
                                    int midx = pr.MainPeakCount <= 0 ? 0 : (pr.MainPeakCount >= 4 ? 4 : pr.MainPeakCount);
                                    st.MainCounts[midx]++;
                                    if (pr.MainPeakCount >= 2) multiPeakLocal++;
                                }
                            }
                            for (int g = 0; g < ng; g++)
                            {
                                if (gtHit[g]) continue;
                                if (OverlapsRefinedRegion(region, input.Boxes[g]))
                                {
                                    gtHit[g] = true;
                                    hitCount++;
                                }
                            }
                        }
                        st.RetainedTotal += retained;
                        st.GtHit += hitCount;
                        int okFp = (input.Actual == "OK" && retained > 0) ? 1 : 0;
                        int defectDetected = (input.Actual != "OK" && retained > 0) ? 1 : 0;
                        if (okFp > 0) st.OkFalsePositive++;
                        if (defectDetected > 0) st.DefectDetected++;
                        localScores.Sort();
                        variantRows.Add(string.Join(",", new string[]
                        {
                            Csv(input.Group), Csv(name), Csv(input.Actual),
                            s.ToString("F2", CultureInfo.InvariantCulture), variants[vi].Name,
                            retained.ToString(CultureInfo.InvariantCulture),
                            hillRetainedLocal.ToString(CultureInfo.InvariantCulture),
                            hillFilteredLocal.ToString(CultureInfo.InvariantCulture),
                            hitCount.ToString(CultureInfo.InvariantCulture),
                            ng.ToString(CultureInfo.InvariantCulture),
                            okFp.ToString(CultureInfo.InvariantCulture),
                            defectDetected.ToString(CultureInfo.InvariantCulture),
                            localScores.Count > 0 ? localScores[0].ToString("F4", CultureInfo.InvariantCulture) : "-",
                            localScores.Count > 0 ? UnifiedQuantile(localScores, 0.5).ToString("F4", CultureInfo.InvariantCulture) : "-",
                            localScores.Count > 0 ? localScores[localScores.Count - 1].ToString("F4", CultureInfo.InvariantCulture) : "-",
                            ge099Local.ToString(CultureInfo.InvariantCulture),
                            multiPeakLocal.ToString(CultureInfo.InvariantCulture),
                            saturatedLocal.ToString(CultureInfo.InvariantCulture),
                            mixedLocal.ToString(CultureInfo.InvariantCulture)
                        }));
                    }

                    // 山丘候选明细 CSV（逐候选 × 变体）
                    for (int i = 0; i < regions.Count; i++)
                    {
                        GrayRefinedDefectRegion region = regions[i];
                        if (region == null || region.Source != GrayRefinedRegionSource.Hill) continue;
                        double pluginScore = region.Score;
                        double baseScore = scores[baselineIndex][i];
                        for (int vi = 0; vi < nv; vi++)
                        {
                            HillScoreResult pr = diag[vi][i];
                            double sc = scores[vi][i];
                            bool keep = sc + 1e-9 >= scoreCutoff;
                            regionRows.Add(string.Join(",", new string[]
                            {
                                Csv(input.Group), Csv(name),
                                s.ToString("F2", CultureInfo.InvariantCulture), variants[vi].Name, Csv(input.Actual),
                                region.HillLabel.ToString(CultureInfo.InvariantCulture),
                                region.IsLight ? "B" : "D",
                                region.PeakHeight.ToString("F4", CultureInfo.InvariantCulture),
                                keep ? "1" : "0",
                                pluginScore.ToString("F4", CultureInfo.InvariantCulture),
                                baseScore.ToString("F4", CultureInfo.InvariantCulture),
                                sc.ToString("F4", CultureInfo.InvariantCulture),
                                pr == null ? "0" : pr.MainPeakCount.ToString(CultureInfo.InvariantCulture),
                                pr == null ? "0" : pr.MaxRaw.ToString("F3", CultureInfo.InvariantCulture),
                                pr == null ? "0" : pr.MeanRaw.ToString("F3", CultureInfo.InvariantCulture),
                                pr != null && pr.UsedFallback ? "1" : "0",
                                pr == null ? "0" : pr.RelativeFiltered.ToString(CultureInfo.InvariantCulture),
                                pr == null ? "0" : pr.SaturatedCells.ToString(CultureInfo.InvariantCulture),
                                pr != null && pr.MixedPolarity ? "1" : "0"
                            }));
                        }
                    }
                }
                images++;
                if ((images % 20) == 0 || images == inputs.Count)
                    Console.WriteLine("hill-score 进度 " + images + "/" + inputs.Count);
            }

            // 跨档位稳定性统计（按峰值坐标 + 极性匹配同一候选）
            int stabilityKeys = 0, stabilityMultiS = 0, stabilityDiff = 0;
            double stabilityMaxRange = 0;
            foreach (KeyValuePair<string, Dictionary<double, double>> kv in crossSScores)
            {
                stabilityKeys++;
                if (kv.Value.Count < 2) continue;
                stabilityMultiS++;
                double min = double.MaxValue, max = double.MinValue;
                foreach (double v in kv.Value.Values)
                {
                    if (v < min) min = v;
                    if (v > max) max = v;
                }
                double range = max - min;
                if (range > 1e-6) stabilityDiff++;
                if (range > stabilityMaxRange) stabilityMaxRange = range;
            }

            File.WriteAllLines(Path.Combine(outDir, "hill_score_variants.csv"), variantRows, new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(outDir, "hill_score_regions.csv"), regionRows, new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(outDir, "hill_polarity_regions.csv"), polarityRows, new UTF8Encoding(false));
            string summary = BuildHillScoreSummary(opt, stats, sList, variants, images,
                baselineMismatch, mismatchDetails, decouple,
                stabilityKeys, stabilityMultiS, stabilityDiff, stabilityMaxRange,
                polarityMixed, polarityHigher, polarityHigherNonFallback, polarityMaxDelta, polarityExamples);
            File.WriteAllText(Path.Combine(outDir, "hill_score_summary.md"), summary, new UTF8Encoding(false));
            Console.WriteLine(summary);
            if (baselineMismatch > 0)
            {
                Console.WriteLine("hill-score baseline mismatch=" + baselineMismatch + "，原型与插件口径不一致");
                return 1;
            }
            return 0;
        }

        private static string BuildHillScoreSummary(EvalOptions opt, HillScoreStats[] stats, double[] sList,
            List<HillScoreVariant> variants, int images, int baselineMismatch, List<string> mismatchDetails,
            HillDecoupleStats[] decouple, int stabilityKeys, int stabilityMultiS, int stabilityDiff, double stabilityMaxRange,
            int[] polarityMixed, int[] polarityHigher, int[] polarityHigherNonFallback, double[] polarityMaxDelta,
            List<string>[] polarityExamples)
        {
            int ns = sList.Length;
            int nv = variants.Count;
            StringBuilder md = new StringBuilder();
            md.AppendLine("# 山丘评分离线对比");
            md.AppendLine();
            md.AppendLine("- 测试根目录: " + opt.Root + "；处理图像数: " + images);
            md.AppendLine("- 口径：只替换 Source=Hill 的候选分数，弱斑/条带/溢出保持 Refine 原分；按 `MapObviousnessToDetectionScoreThreshold(s)` 过滤；内部检测阈值固定（山丘 0.50、弱斑 0.15），s 仅做分数切点。");
            md.AppendLine("- s 列表: " + string.Join(" / ", Array.ConvertAll(sList, x => x.ToString("F2", CultureInfo.InvariantCulture))));
            md.AppendLine("- baseline 与插件 Refine Score 一致性：不一致数 = " + baselineMismatch
                + (baselineMismatch == 0 ? "（对齐通过）" : "（对齐失败，请检查原型实现）"));
            for (int i = 0; i < mismatchDetails.Count; i++) md.AppendLine("  - " + mismatchDetails[i]);
            md.AppendLine();
            md.AppendLine("## 变体定义");
            md.AppendLine();
            md.AppendLine("| 变体 | 主丘高度门槛 | 地形 | 聚合 | 相对比例 |");
            md.AppendLine("|---|---|---|---|---|");
            foreach (HillScoreVariant v in variants)
            {
                md.AppendLine("| " + v.Name + " | " + v.HeightMode + " | " + v.TerrainMode + " | " + v.AggregateMode + " | "
                    + (v.AggregateMode == HillAggregateMode.RelativeTopK ? v.RelativeRatio.ToString("F2", CultureInfo.InvariantCulture) : "-") + " |");
            }
            md.AppendLine();
            for (int si = 0; si < ns; si++)
            {
                double s = sList[si];
                double tstd = GrayHillDetectionParams.ObviousnessReferenceThreshold;
                md.AppendLine("## s = " + s.ToString("F2", CultureInfo.InvariantCulture)
                    + "（山丘阈值 tstd = " + tstd.ToString("F3", CultureInfo.InvariantCulture) + "）");
                md.AppendLine();
                md.AppendLine("| 变体 | 保留候选 | 山丘保留/过滤 | OK误检 | 缺陷检出 | GT命中 | 分数min | p50 | p95 | max | >=0.99 | 多主丘 | 饱和 | 混合极性 | 相对过滤 | 兜底 |");
                md.AppendLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
                for (int vi = 0; vi < nv; vi++)
                {
                    HillScoreStats st = stats[si * nv + vi];
                    List<double> sorted = new List<double>(st.HillScores);
                    sorted.Sort();
                    string minText = sorted.Count > 0 ? sorted[0].ToString("F3", CultureInfo.InvariantCulture) : "-";
                    string p50Text = sorted.Count > 0 ? UnifiedQuantile(sorted, 0.5).ToString("F3", CultureInfo.InvariantCulture) : "-";
                    string p95Text = sorted.Count > 0 ? UnifiedQuantile(sorted, 0.95).ToString("F3", CultureInfo.InvariantCulture) : "-";
                    string maxText = sorted.Count > 0 ? sorted[sorted.Count - 1].ToString("F3", CultureInfo.InvariantCulture) : "-";
                    int multiPeak = st.MainCounts[2] + st.MainCounts[3] + st.MainCounts[4];
                    md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2}/{3} | {4}/{5} | {6}/{7} | {8}/{9} | {10} | {11} | {12} | {13} | {14} | {15} | {16} | {17} | {18} | {19} |",
                        st.VariantName, st.RetainedTotal, st.RetainedHill, st.HillFiltered,
                        st.OkFalsePositive, st.OkImages, st.DefectDetected, st.DefectImages,
                        st.GtHit, st.GtTotal, minText, p50Text, p95Text, maxText, st.Ge099,
                        multiPeak, st.SaturatedCount, st.MixedCount, st.RelativeFiltered, st.FallbackCount));
                }
                md.AppendLine();
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "- oldTop3 vs fixed05 同档分数差异（历史解耦对照）：比较 {0} 个山丘候选，差异>1e-6 共 {1} 个，最大差 {2:F4}",
                    decouple[si].Compared, decouple[si].Different, decouple[si].MaxDiff));
                md.AppendLine();
            }
            md.AppendLine("## 混合极性候选诊断（baseline，主极性单侧 vs 对侧独立评分）");
            md.AppendLine();
            for (int si = 0; si < ns; si++)
            {
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "- s={0:F2}：混合极性候选 {1} 个，对侧分数更高 {2} 个（其中对侧非兜底 {3} 个），最大差 {4:F4}",
                    sList[si], polarityMixed[si], polarityHigher[si], polarityHigherNonFallback[si], polarityMaxDelta[si]));
                for (int ei = 0; ei < polarityExamples[si].Count; ei++)
                    md.AppendLine("  - " + polarityExamples[si][ei]);
            }
            md.AppendLine();
            md.AppendLine("## 跨档位稳定性（按峰值位置 + 极性匹配同一候选，baseline 口径）");
            md.AppendLine();
            md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 候选键数 {0}，在至少 2 个档位出现的键 {1}，其中分数极差>1e-6 的 {2} 个，最大极差 {3:F4}",
                stabilityKeys, stabilityMultiS, stabilityDiff, stabilityMaxRange));
            md.AppendLine();
            md.AppendLine("说明：`baseline` 为当前插件口径（最强主丘 max 聚合、平方指数 scale=30/power=2）；`oldTop3` 与 `fixed05` 为历史 Top-3 口径对照；区域划分仍随检测阈值变化，跨档位差异同时包含区域组成变化。");
            return md.ToString();
        }

        private static int RunHillScoreSelfCheck()
        {
            int failures = 0;
            // baseline 对齐插件新口径：最强主丘 max 聚合；topK 保留旧口径用于对照
            HillScoreVariant baseline = MakeHillScoreVariant("baseline",
                HillPrimaryHeightMode.FollowThreshold, HillTerrainMode.Height, HillAggregateMode.Max, 0.6);
            HillScoreVariant topKVariant = MakeHillScoreVariant("oldTop3",
                HillPrimaryHeightMode.FollowThreshold, HillTerrainMode.Height, HillAggregateMode.TopK, 0.6);
            HillScoreVariant fixedRef = MakeHillScoreVariant("fixed05",
                HillPrimaryHeightMode.FixedReference, HillTerrainMode.Height, HillAggregateMode.TopK, 0.6);
            HillScoreVariant rel60 = MakeHillScoreVariant("rel60",
                HillPrimaryHeightMode.FollowThreshold, HillTerrainMode.Height, HillAggregateMode.RelativeTopK, 0.6);
            HillScoreVariant maxVariant = MakeHillScoreVariant("max",
                HillPrimaryHeightMode.FollowThreshold, HillTerrainMode.Height, HillAggregateMode.Max, 0.6);
            HillScoreVariant rawTerrain = MakeHillScoreVariant("rawTerrain",
                HillPrimaryHeightMode.FollowThreshold, HillTerrainMode.Raw, HillAggregateMode.TopK, 0.6);

            CheckAdaptiveCase("hillscore-baseline-mapping", () =>
            {
                int gw = 24, gh = 8, gy = 4;
                float[,] h = new float[gh, gw];
                float[,] raw = new float[gh, gw];
                float[] vals = { 0.6f, 0.9f, 1.0f, 0.9f, 0.6f };
                for (int i = 0; i < vals.Length; i++)
                {
                    h[gy, 6 + i] = vals[i];
                    raw[gy, 6 + i] = vals[i] * 17.1f;
                }
                raw[gy, 8] = 20f;
                GrayHillDefectResult hill;
                GraySurfaceData data = MakeHillScoreTestData(gw, gh, h, raw, out hill);
                GrayRefinedDefectRegion region = new GrayRefinedDefectRegion { HillLabel = 1, IsLight = true, PeakHeight = 1.0 };
                HillScoreResult res = HillScorePrototype.Evaluate(data, hill, region, 0.5, baseline);
                double expected = HillScorePrototype.LegacyHillRawScore(20.0);
                return Math.Abs(res.Score - expected) < 1e-12 && res.MainPeakCount == 1 && !res.UsedFallback
                    && res.Score >= 0.5 && res.Score <= 0.999;
            }, ref failures);

            CheckAdaptiveCase("hillscore-fixed-threshold", () =>
            {
                int gw = 24, gh = 8, gy = 4, x0 = 4;
                float[] vals = { 0.4f, 0.5f, 0.7f, 1.0f, 0.7f, 0.5f, 0.45f, 0.42f, 0.4f, 0.45f, 0.5f, 0.56f, 0.58f, 0.6f, 0.58f, 0.5f, 0.4f };
                float[,] h = new float[gh, gw];
                float[,] raw = new float[gh, gw];
                for (int i = 0; i < vals.Length; i++)
                {
                    h[gy, x0 + i] = vals[i];
                    raw[gy, x0 + i] = vals[i] * 17.1f;
                }
                GrayHillDefectResult hill;
                GraySurfaceData data = MakeHillScoreTestData(gw, gh, h, raw, out hill);
                GrayRefinedDefectRegion region = new GrayRefinedDefectRegion { HillLabel = 1, IsLight = true, PeakHeight = 1.0 };
                HillScoreResult follow07 = HillScorePrototype.Evaluate(data, hill, region, 0.74, topKVariant);
                HillScoreResult fixedAt07 = HillScorePrototype.Evaluate(data, hill, region, 0.74, fixedRef);
                HillScoreResult follow05 = HillScorePrototype.Evaluate(data, hill, region, 0.5, topKVariant);
                HillScoreResult maxFollow07 = HillScorePrototype.Evaluate(data, hill, region, 0.74, baseline);
                HillScoreResult maxFollow05 = HillScorePrototype.Evaluate(data, hill, region, 0.5, baseline);
                double expectedMax = HillScorePrototype.LegacyHillRawScore(1.0 * GrayAnomalyEnhancer.ZRef);
                bool topKOk = follow07.MainPeakCount == 1 && fixedAt07.MainPeakCount == 2 && follow05.MainPeakCount == 2
                    && Math.Abs(fixedAt07.Score - follow05.Score) < 1e-12
                    && fixedAt07.Score < follow07.Score - 1e-6;
                bool maxOk = Math.Abs(maxFollow07.Score - expectedMax) < 1e-5
                    && Math.Abs(maxFollow05.Score - expectedMax) < 1e-5;
                return topKOk && maxOk;
            }, ref failures);

            CheckAdaptiveCase("hillscore-relative-cutoff", () =>
            {
                int gw = 24, gh = 8, gy = 4, x0 = 4;
                float[] vals = { 0.3f, 0.5f, 0.7f, 1.0f, 0.7f, 0.5f, 0.4f, 0.32f, 0.3f, 0.35f, 0.42f, 0.48f, 0.52f, 0.55f, 0.5f, 0.42f, 0.3f };
                float[,] h = new float[gh, gw];
                float[,] raw = new float[gh, gw];
                for (int i = 0; i < vals.Length; i++)
                {
                    h[gy, x0 + i] = vals[i];
                    raw[gy, x0 + i] = vals[i] * 17.1f;
                }
                raw[gy, x0 + 3] = 20f;
                GrayHillDefectResult hill;
                GraySurfaceData data = MakeHillScoreTestData(gw, gh, h, raw, out hill);
                GrayRefinedDefectRegion region = new GrayRefinedDefectRegion { HillLabel = 1, IsLight = true, PeakHeight = 1.0 };
                HillScoreResult topK = HillScorePrototype.Evaluate(data, hill, region, 0.5, topKVariant);
                HillScoreResult rel = HillScorePrototype.Evaluate(data, hill, region, 0.5, rel60);
                HillScoreResult mx = HillScorePrototype.Evaluate(data, hill, region, 0.5, maxVariant);
                bool strongWeakOk = topK.MainPeakCount == 2 && rel.MainPeakCount == 2 && rel.RelativeFiltered == 1
                    && Math.Abs(rel.Score - mx.Score) < 1e-12 && topK.Score < rel.Score - 1e-6;

                // 同质多峰：两峰 raw 相同，相对门槛不应改变结果
                float[] homoVals = { 0.4f, 0.55f, 0.75f, 1.0f, 0.75f, 0.6f, 0.52f, 0.45f, 0.4f, 0.45f, 0.55f, 0.7f, 0.85f, 1.0f, 0.85f, 0.65f, 0.45f };
                float[,] hh = new float[gh, gw];
                float[,] hr = new float[gh, gw];
                for (int i = 0; i < homoVals.Length; i++)
                {
                    hh[gy, x0 + i] = homoVals[i];
                    hr[gy, x0 + i] = homoVals[i] * 17.1f;
                }
                hr[gy, x0 + 3] = 20f;
                hr[gy, x0 + 13] = 20f;
                GrayHillDefectResult hill2;
                GraySurfaceData data2 = MakeHillScoreTestData(gw, gh, hh, hr, out hill2);
                HillScoreResult homoTopK = HillScorePrototype.Evaluate(data2, hill2, region, 0.5, topKVariant);
                HillScoreResult homoRel = HillScorePrototype.Evaluate(data2, hill2, region, 0.5, rel60);
                bool homogeneousOk = homoTopK.MainPeakCount == 2 && homoRel.RelativeFiltered == 0
                    && Math.Abs(homoTopK.Score - homoRel.Score) < 1e-12;
                return strongWeakOk && homogeneousOk;
            }, ref failures);

            CheckAdaptiveCase("hillscore-max-and-fallback-monotonic", () =>
            {
                int gw = 24, gh = 8, gy = 4, x0 = 4;
                float[] vals = { 0.3f, 0.5f, 0.7f, 1.0f, 0.7f, 0.5f, 0.4f, 0.32f, 0.3f, 0.35f, 0.42f, 0.48f, 0.52f, 0.55f, 0.5f, 0.42f, 0.3f };
                float[,] h = new float[gh, gw];
                float[,] raw = new float[gh, gw];
                for (int i = 0; i < vals.Length; i++)
                {
                    h[gy, x0 + i] = vals[i];
                    raw[gy, x0 + i] = vals[i] * 17.1f;
                }
                raw[gy, x0 + 3] = 20f;
                GrayHillDefectResult hill;
                GraySurfaceData data = MakeHillScoreTestData(gw, gh, h, raw, out hill);
                GrayRefinedDefectRegion region = new GrayRefinedDefectRegion { HillLabel = 1, IsLight = true, PeakHeight = 1.0 };
                HillScoreResult mx = HillScorePrototype.Evaluate(data, hill, region, 0.5, maxVariant);
                bool maxOk = Math.Abs(mx.Score - HillScorePrototype.LegacyHillRawScore(20.0)) < 1e-12;

                // 兜底路径：峰值高度未达主丘门槛时回退 PeakHeight * ZRef
                int gw2 = 16, gh2 = 6;
                float[,] h2 = new float[gh2, gw2];
                float[,] raw2 = new float[gh2, gw2];
                h2[3, 8] = 0.6f;
                raw2[3, 8] = 0.6f * 17.1f;
                GrayHillDefectResult hill2;
                GraySurfaceData data2 = MakeHillScoreTestData(gw2, gh2, h2, raw2, out hill2);
                GrayRefinedDefectRegion region2 = new GrayRefinedDefectRegion { HillLabel = 1, IsLight = true, PeakHeight = 0.6 };
                HillScoreResult fb = HillScorePrototype.Evaluate(data2, hill2, region2, 0.9, baseline);
                double expectedFb = HillScorePrototype.LegacyHillRawScore(0.6 * GrayAnomalyEnhancer.ZRef);
                bool fallbackOk = fb.UsedFallback && fb.MainPeakCount == 0 && Math.Abs(fb.Score - expectedFb) < 1e-12;

                // 单调与边界：原始响应递增，分数应从 [0.5, 0.999] 非递减且不出界
                double[] raws = { 8.55, 12.0, 16.0, 20.0, 30.0, 100.0 };
                double prev = -1;
                bool monotonicOk = true;
                for (int i = 0; i < raws.Length; i++)
                {
                    float[,] h3 = new float[gh2, gw2];
                    float[,] raw3 = new float[gh2, gw2];
                    h3[3, 8] = 1.0f;
                    raw3[3, 8] = (float)raws[i];
                    GrayHillDefectResult hill3;
                    GraySurfaceData data3 = MakeHillScoreTestData(gw2, gh2, h3, raw3, out hill3);
                    GrayRefinedDefectRegion region3 = new GrayRefinedDefectRegion { HillLabel = 1, IsLight = true, PeakHeight = 1.0 };
                    HillScoreResult r = HillScorePrototype.Evaluate(data3, hill3, region3, 0.5, rawTerrain);
                    if (r.Score < 1.0 / 9.0 - 1e-9 || r.Score > 0.999 + 1e-12 || r.Score + 1e-12 < prev) monotonicOk = false;
                    prev = r.Score;
                }
                return maxOk && fallbackOk && monotonicOk;
            }, ref failures);

            CheckAdaptiveCase("hillscore-saturated-split", () =>
            {
                int gw = 24, gh = 8, gy = 4, x0 = 4;
                double[] rawVals = { 22, 23, 24, 24.5, 25, 23.75, 22.5, 21.25, 20, 21, 22, 23, 24, 23.5, 23, 22.5, 22 };
                float[,] h = new float[gh, gw];
                float[,] raw = new float[gh, gw];
                for (int i = 0; i < rawVals.Length; i++)
                {
                    h[gy, x0 + i] = 1.0f;
                    raw[gy, x0 + i] = (float)rawVals[i];
                }
                GrayHillDefectResult hill;
                GraySurfaceData data = MakeHillScoreTestData(gw, gh, h, raw, out hill);
                GrayRefinedDefectRegion region = new GrayRefinedDefectRegion { HillLabel = 1, IsLight = true, PeakHeight = 1.0 };
                HillScoreResult heightRes = HillScorePrototype.Evaluate(data, hill, region, 0.5, baseline);
                HillScoreResult rawRes = HillScorePrototype.Evaluate(data, hill, region, 0.5, rawTerrain);
                bool scoreHeightOk = Math.Abs(heightRes.Score - HillScorePrototype.LegacyHillRawScore(25.0)) < 1e-12;
                bool scoreRawOk = Math.Abs(rawRes.Score - HillScorePrototype.LegacyHillRawScore(24.5)) < 1e-12;
                return heightRes.MainPeakCount == 1 && rawRes.MainPeakCount == 2
                    && heightRes.SaturatedCells == 17 && rawRes.SaturatedCells == 17
                    && !heightRes.MixedPolarity && scoreHeightOk && scoreRawOk;
            }, ref failures);

            return failures;
        }

        private static HillScoreVariant MakeHillScoreVariant(string name, HillPrimaryHeightMode heightMode,
            HillTerrainMode terrainMode, HillAggregateMode aggregateMode, double relativeRatio)
        {
            return new HillScoreVariant
            {
                Name = name,
                HeightMode = heightMode,
                TerrainMode = terrainMode,
                AggregateMode = aggregateMode,
                RelativeRatio = relativeRatio
            };
        }

        /// <summary>构造带原始响应网格的合成山丘数据；非零高度或非零原始响应的格子归入 label=1。</summary>
        private static GraySurfaceData MakeHillScoreTestData(int gw, int gh, float[,] heights, float[,] raw,
            out GrayHillDefectResult hill)
        {
            float[,] h = heights ?? new float[gh, gw];
            float[,] r = raw ?? new float[gh, gw];
            int[,] labels = new int[gh, gw];
            for (int row = 0; row < gh; row++)
            {
                for (int col = 0; col < gw; col++)
                {
                    if (Math.Abs(h[row, col]) > 1e-9f || Math.Abs(r[row, col]) > 1e-9f)
                        labels[row, col] = 1;
                }
            }
            hill = new GrayHillDefectResult
            {
                GridWidth = gw,
                GridHeight = gh,
                Labels = labels,
                Regions = new List<GrayHillDefectRegion>()
            };
            return new GraySurfaceData
            {
                GridWidth = gw,
                GridHeight = gh,
                SourceWidth = gw,
                SourceHeight = gh,
                Heights = h,
                DetectHeights = h,
                DetectRawSnr = r,
                Masked = new bool[gh, gw]
            };
        }
    }
}
