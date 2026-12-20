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
    /// 候选重复/重叠离线诊断：按插件默认检测分数口径跑完整 Refine，统计来源分布、
    /// bbox 重叠对（H-W/H-H/W-W 等）、极性组合与默认验收指标，作为统一实例管线的回归基线。
    /// </summary>
    internal static partial class Program
    {
        private const double OverlapMinAreaRatio = 0.2;

        private sealed class OverlapCandidate
        {
            public GrayRefinedDefectRegion Region;
            public int Index;
            public string SourceTag;
            public int Row1;
            public int Col1;
            public int Row2;
            public int Col2;
            public double Score;
            public bool IsLight;
        }

        private sealed class OverlapGroupStats
        {
            public int Images;
            public int OkImages;
            public int DefectImages;
            public int OkFalsePositive;
            public int DefectDetected;
            public int GtTotal;
            public int GtHit;
            public int Retained;
            public long DroppedByScore;
            public int[] SourceCounts = new int[4];
            public int PairTotal;
            public int SamePolarityPairs;
            public int OppositePolarityPairs;
            public Dictionary<string, int> PairTypes = new Dictionary<string, int>();
        }

        private static int RunOverlapCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            string outDir = string.IsNullOrEmpty(opt.OutDir) ? AppDomain.CurrentDomain.BaseDirectory : opt.OutDir;
            Directory.CreateDirectory(outDir);
            List<CompareInput> inputs = CollectCompareInputs(opt);

            double s = GrayHillDetectionParams.DefaultObviousnessThreshold;
            double hillThreshold = GrayHillDetectionParams.MapObviousnessToHillThreshold(s);
            double weakThreshold = GrayHillDetectionParams.MapObviousnessToWeakThreshold(s);
            double scoreCutoff = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(s);

            OverlapGroupStats total = new OverlapGroupStats();
            Dictionary<string, OverlapGroupStats> groups = new Dictionary<string, OverlapGroupStats>();
            Dictionary<string, int> globalSamePol = new Dictionary<string, int>();
            Dictionary<string, int> globalOppPol = new Dictionary<string, int>();
            List<string> pairRows = new List<string>();
            pairRows.Add("group,file,actual,pairType,sourceA,sourceB,indexA,indexB,scoreA,scoreB,isLightA,isLightB,row1A,col1A,row2A,col2A,row1B,col1B,row2B,col2B,bboxInter,ratioOfSmaller,iou,overlapGeHalfWeak,samePolarity");
            List<string> regionRows = new List<string>();
            regionRows.Add("group,file,actual,index,source,isLight,row1,col1,row2,col2,peakRow,peakCol,peakHeight,signedPeak,score,hillCells");
            List<string> imageRows = new List<string>();
            imageRows.Add("group,file,actual,result,retained,droppedByScore,H,W,S,O,gtHit,gtTotal,overlapPairs,overlapHW,overlapHH,overlapWW");
            List<string> details = new List<string>();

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
                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data,
                    new GrayHillDefectOptions { StandardThreshold = hillThreshold, MinAreaPx2 = opt.MinAreaPx2 },
                    CancellationToken.None);
                GrayDefectRefineOptions refineOptions = new GrayDefectRefineOptions
                {
                    WeakSpotPeakThreshold = weakThreshold,
                    HillStandardThreshold = hillThreshold,
                    RoiBrightnessGray = opt.Brightness,
                    WeakHysteresisLowRatio = 0.5
                };
                List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, refineOptions)
                    ?? new List<GrayRefinedDefectRegion>();

                List<OverlapCandidate> candidates = new List<OverlapCandidate>();
                int dropped = 0;
                int index = 0;
                foreach (GrayRefinedDefectRegion r in refined)
                {
                    if (r == null) continue;
                    if (r.Score + 1e-9 < scoreCutoff)
                    {
                        dropped++;
                        continue;
                    }
                    index++;
                    OverlapCandidate c = new OverlapCandidate
                    {
                        Region = r,
                        Index = index,
                        SourceTag = WeakSourceTag(r.Source),
                        Row1 = r.Row1,
                        Col1 = r.Col1,
                        Row2 = r.Row2,
                        Col2 = r.Col2,
                        Score = r.Score,
                        IsLight = r.IsLight
                    };
                    candidates.Add(c);
                    regionRows.Add(string.Join(",", new string[]
                    {
                        Csv(input.Group), Csv(name), Csv(input.Actual),
                        c.Index.ToString(CultureInfo.InvariantCulture), c.SourceTag,
                        c.IsLight ? "1" : "0",
                        c.Row1.ToString(CultureInfo.InvariantCulture), c.Col1.ToString(CultureInfo.InvariantCulture),
                        c.Row2.ToString(CultureInfo.InvariantCulture), c.Col2.ToString(CultureInfo.InvariantCulture),
                        r.PeakRow.ToString(CultureInfo.InvariantCulture), r.PeakCol.ToString(CultureInfo.InvariantCulture),
                        r.PeakHeight.ToString("F4", CultureInfo.InvariantCulture),
                        r.SignedPeak.ToString("F4", CultureInfo.InvariantCulture),
                        c.Score.ToString("F4", CultureInfo.InvariantCulture),
                        r.HillCells.ToString(CultureInfo.InvariantCulture)
                    }));
                }

                int ng = input.Boxes == null ? 0 : input.Boxes.Count;
                bool[] gtHit = new bool[ng];
                int hitCount = 0;
                foreach (OverlapCandidate c in candidates)
                {
                    for (int g = 0; g < ng; g++)
                    {
                        if (gtHit[g]) continue;
                        if (OverlapsRefinedRegion(c.Region, input.Boxes[g]))
                        {
                            gtHit[g] = true;
                            hitCount++;
                        }
                    }
                }
                string resultText = input.Actual == "OK"
                    ? (candidates.Count > 0 ? "待检" : "OK")
                    : (candidates.Count > 0 ? "NG" : "OK");

                OverlapGroupStats gs;
                if (!groups.TryGetValue(input.Group, out gs))
                {
                    gs = new OverlapGroupStats();
                    groups[input.Group] = gs;
                }
                AccumulateImageStats(gs, input.Actual, candidates.Count, dropped, hitCount, ng, candidates);
                AccumulateImageStats(total, input.Actual, candidates.Count, dropped, hitCount, ng, candidates);

                int hwCount = 0, hhCount = 0, wwCount = 0, pairCount = 0;
                for (int i = 0; i < candidates.Count; i++)
                {
                    for (int j = i + 1; j < candidates.Count; j++)
                    {
                        OverlapCandidate a = candidates[i];
                        OverlapCandidate b = candidates[j];
                        int ix1 = Math.Max(a.Col1, b.Col1);
                        int ix2 = Math.Min(a.Col2, b.Col2);
                        int iy1 = Math.Max(a.Row1, b.Row1);
                        int iy2 = Math.Min(a.Row2, b.Row2);
                        if (ix2 < ix1 || iy2 < iy1) continue;
                        long inter = (long)(ix2 - ix1 + 1) * (iy2 - iy1 + 1);
                        long areaA = (long)(a.Col2 - a.Col1 + 1) * (a.Row2 - a.Row1 + 1);
                        long areaB = (long)(b.Col2 - b.Col1 + 1) * (b.Row2 - b.Row1 + 1);
                        long minArea = Math.Min(areaA, areaB);
                        double ratio = minArea > 0 ? (double)inter / minArea : 0;
                        if (ratio < OverlapMinAreaRatio) continue;
                        double iou = (double)inter / (areaA + areaB - inter);
                        string pairType = PairTypeKey(a.SourceTag, b.SourceTag);
                        bool samePol = a.IsLight == b.IsLight;
                        bool halfWeak = false;
                        if (pairType == "H-W")
                        {
                            OverlapCandidate wc = a.SourceTag == "W" ? a : b;
                            long wArea = (long)(wc.Col2 - wc.Col1 + 1) * (wc.Row2 - wc.Row1 + 1);
                            halfWeak = inter * 2 >= wArea;
                        }
                        pairCount++;
                        gs.PairTotal++;
                        total.PairTotal++;
                        if (samePol)
                        {
                            gs.SamePolarityPairs++;
                            total.SamePolarityPairs++;
                        }
                        else
                        {
                            gs.OppositePolarityPairs++;
                            total.OppositePolarityPairs++;
                        }
                        IncrementPairType(gs.PairTypes, pairType);
                        IncrementPairType(total.PairTypes, pairType);
                        IncrementPairType(globalSamePol, pairType, samePol ? 1 : 0);
                        IncrementPairType(globalOppPol, pairType, samePol ? 0 : 1);
                        if (pairType == "H-W") hwCount++;
                        else if (pairType == "H-H") hhCount++;
                        else if (pairType == "W-W") wwCount++;
                        pairRows.Add(string.Join(",", new string[]
                        {
                            Csv(input.Group), Csv(name), Csv(input.Actual), pairType,
                            a.SourceTag, b.SourceTag,
                            a.Index.ToString(CultureInfo.InvariantCulture), b.Index.ToString(CultureInfo.InvariantCulture),
                            a.Score.ToString("F4", CultureInfo.InvariantCulture), b.Score.ToString("F4", CultureInfo.InvariantCulture),
                            a.IsLight ? "1" : "0", b.IsLight ? "1" : "0",
                            a.Row1.ToString(CultureInfo.InvariantCulture), a.Col1.ToString(CultureInfo.InvariantCulture),
                            a.Row2.ToString(CultureInfo.InvariantCulture), a.Col2.ToString(CultureInfo.InvariantCulture),
                            b.Row1.ToString(CultureInfo.InvariantCulture), b.Col1.ToString(CultureInfo.InvariantCulture),
                            b.Row2.ToString(CultureInfo.InvariantCulture), b.Col2.ToString(CultureInfo.InvariantCulture),
                            inter.ToString(CultureInfo.InvariantCulture),
                            ratio.ToString("F3", CultureInfo.InvariantCulture),
                            iou.ToString("F3", CultureInfo.InvariantCulture),
                            halfWeak ? "1" : "0",
                            samePol ? "1" : "0"
                        }));
                    }
                }

                imageRows.Add(string.Join(",", new string[]
                {
                    Csv(input.Group), Csv(name), Csv(input.Actual), resultText,
                    candidates.Count.ToString(CultureInfo.InvariantCulture),
                    dropped.ToString(CultureInfo.InvariantCulture),
                    CountSource(candidates, "H").ToString(CultureInfo.InvariantCulture),
                    CountSource(candidates, "W").ToString(CultureInfo.InvariantCulture),
                    CountSource(candidates, "S").ToString(CultureInfo.InvariantCulture),
                    CountSource(candidates, "O").ToString(CultureInfo.InvariantCulture),
                    hitCount.ToString(CultureInfo.InvariantCulture),
                    ng.ToString(CultureInfo.InvariantCulture),
                    pairCount.ToString(CultureInfo.InvariantCulture),
                    hwCount.ToString(CultureInfo.InvariantCulture),
                    hhCount.ToString(CultureInfo.InvariantCulture),
                    wwCount.ToString(CultureInfo.InvariantCulture)
                }));
                details.Add(string.Format(CultureInfo.InvariantCulture,
                    "[{0}] {1}/{2} result={3} candidates={4} dropped={5} H/W/S/O={6}/{7}/{8}/{9} gt={10}/{11} overlapPairs={12} (HW={13} HH={14} WW={15})",
                    input.Actual, input.Group, name, resultText, candidates.Count, dropped,
                    CountSource(candidates, "H"), CountSource(candidates, "W"),
                    CountSource(candidates, "S"), CountSource(candidates, "O"),
                    hitCount, ng, pairCount, hwCount, hhCount, wwCount));
                images++;
                if ((images % 20) == 0 || images == inputs.Count)
                    Console.WriteLine("overlap-check 进度 " + images + "/" + inputs.Count);
            }

            File.WriteAllLines(Path.Combine(outDir, "overlap_pairs.csv"), pairRows, new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(outDir, "overlap_regions.csv"), regionRows, new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(outDir, "overlap_images.csv"), imageRows, new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(outDir, "overlap_details.txt"), details, new UTF8Encoding(false));
            string summary = BuildOverlapSummary(opt, images, s, hillThreshold, weakThreshold, scoreCutoff,
                total, groups, globalSamePol, globalOppPol);
            File.WriteAllText(Path.Combine(outDir, "overlap_summary.md"), summary, new UTF8Encoding(false));
            Console.WriteLine(summary);
            return 0;
        }

        private static void AccumulateImageStats(OverlapGroupStats st, string actual, int retained,
            int dropped, int gtHit, int gtTotal, List<OverlapCandidate> candidates)
        {
            st.Images++;
            if (actual == "OK") st.OkImages++; else st.DefectImages++;
            if (actual == "OK" && retained > 0) st.OkFalsePositive++;
            if (actual != "OK" && retained > 0) st.DefectDetected++;
            st.GtTotal += gtTotal;
            st.GtHit += gtHit;
            st.Retained += retained;
            st.DroppedByScore += dropped;
            foreach (OverlapCandidate c in candidates)
            {
                int id = (int)c.Region.Source;
                if (id >= 0 && id < st.SourceCounts.Length) st.SourceCounts[id]++;
            }
        }

        private static int CountSource(List<OverlapCandidate> candidates, string tag)
        {
            int count = 0;
            foreach (OverlapCandidate c in candidates)
                if (c.SourceTag == tag) count++;
            return count;
        }

        private static string PairTypeKey(string a, string b)
        {
            return string.CompareOrdinal(a, b) <= 0 ? a + "-" + b : b + "-" + a;
        }

        private static void IncrementPairType(Dictionary<string, int> map, string key, int delta = 1)
        {
            if (delta == 0) return;
            int current;
            map.TryGetValue(key, out current);
            map[key] = current + delta;
        }

        private static string BuildOverlapSummary(EvalOptions opt, int images, double s,
            double hillThreshold, double weakThreshold, double scoreCutoff,
            OverlapGroupStats total, Dictionary<string, OverlapGroupStats> groups,
            Dictionary<string, int> globalSamePol, Dictionary<string, int> globalOppPol)
        {
            StringBuilder md = new StringBuilder();
            md.AppendLine("# 候选重复/重叠离线诊断");
            md.AppendLine();
            md.AppendLine("- 测试根目录: " + opt.Root + "；处理图像数: " + images);
            md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 口径：检测分数 s={0:F2}；山丘阈值={1:F3}；弱斑阈值={2:F3}；保留分数下限={3:F3}",
                s, hillThreshold, weakThreshold, scoreCutoff));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 重叠判据：bbox 相交且 交集/较小框面积 >= {0:F2}", OverlapMinAreaRatio));
            md.AppendLine();
            md.AppendLine("## 默认验收指标");
            md.AppendLine();
            md.AppendLine("| 项目 | 结果 |");
            md.AppendLine("|---|---|");
            md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| 图像数（OK/缺陷） | {0}（{1}/{2}） |",
                total.Images, total.OkImages, total.DefectImages));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| OK 误检（待检） | {0}/{1} |",
                total.OkFalsePositive, total.OkImages));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| 缺陷检出 | {0}/{1} |",
                total.DefectDetected, total.DefectImages));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| GT 命中 | {0}/{1} |", total.GtHit, total.GtTotal));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| 保留候选 | {0}（分数过滤 {1}） |", total.Retained, total.DroppedByScore));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| 来源分布 H/W/S/O | {0}/{1}/{2}/{3} |",
                total.SourceCounts[0], total.SourceCounts[1], total.SourceCounts[2], total.SourceCounts[3]));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| 重叠对数（合计/同极性/异极性） | {0}/{1}/{2} |",
                total.PairTotal, total.SamePolarityPairs, total.OppositePolarityPairs));
            md.AppendLine();
            md.AppendLine("### 重叠对按来源拆分");
            md.AppendLine();
            md.AppendLine("| 类型 | 合计 | 同极性 | 异极性 |");
            md.AppendLine("|---|---:|---:|---:|");
            List<string> keys = new List<string>(total.PairTypes.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                int totalCount = total.PairTypes[key];
                int sameCount, oppCount;
                globalSamePol.TryGetValue(key, out sameCount);
                globalOppPol.TryGetValue(key, out oppCount);
                md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| {0} | {1} | {2} | {3} |",
                    key, totalCount, sameCount, oppCount));
            }
            md.AppendLine();
            md.AppendLine("## 按分组统计");
            md.AppendLine();
            md.AppendLine("| 分组 | 图像 | 候选 | H/W/S/O | OK误检 | 缺陷检出 | GT命中 | 重叠对 | H-W | H-H | W-W | 同/异极性 |");
            md.AppendLine("|---|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|---|");
            List<string> groupNames = new List<string>(groups.Keys);
            groupNames.Sort(StringComparer.Ordinal);
            foreach (string gname in groupNames)
            {
                OverlapGroupStats g = groups[gname];
                int hw, hh, ww;
                g.PairTypes.TryGetValue("H-W", out hw);
                g.PairTypes.TryGetValue("H-H", out hh);
                g.PairTypes.TryGetValue("W-W", out ww);
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3}/{4}/{5}/{6} | {7}/{8} | {9}/{10} | {11}/{12} | {13} | {14} | {15} | {16} | {17}/{18} |",
                    gname, g.Images, g.Retained,
                    g.SourceCounts[0], g.SourceCounts[1], g.SourceCounts[2], g.SourceCounts[3],
                    g.OkFalsePositive, g.OkImages, g.DefectDetected, g.DefectImages,
                    g.GtHit, g.GtTotal, g.PairTotal, hw, hh, ww,
                    g.SamePolarityPairs, g.OppositePolarityPairs));
            }
            md.AppendLine();
            md.AppendLine("产物：`overlap_pairs.csv`（逐重叠对，含 overlapGeHalfWeak 与 samePolarity）、`overlap_regions.csv`（逐候选）、`overlap_images.csv`（逐图汇总）、`overlap_details.txt`（逐图文本）。");
            return md.ToString();
        }
    }
}
