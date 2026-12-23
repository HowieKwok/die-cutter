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
    /// 候选拼接/合并验证：统计真实测试集上山丘分块与补充候选的来源、数量、GT 命中和合并否决计数，
    /// 支持 --only 与 --max-images，供合并条件优化前后对比。
    /// </summary>
    internal static partial class Program
    {
        private sealed class MergeCheckStats
        {
            public int Images;
            public int OkImages;
            public int DefectImages;
            public int OkFalsePositive;
            public int DefectDetected;
            public int GtTotal;
            public int GtHit;
            public long TotalCandidates;
            public int MaxCandidatesPerImage;
            public string MaxCandidatesFile;
            public int Over200;
            public int Over100;
            public int[] SourceCounts = new int[4];
            public int SeedBlocks;
            public int FinalBlocks;
            public int MergedPairs;
            public int EdgeVeto;
            public int NestedVeto;
            public int OrientationVeto;
            public int GrayVeto;
        }

        private static int RunMergeOptimizeCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            List<CompareInput> inputs = CollectCompareInputs(opt);
            MergeCheckStats stats = new MergeCheckStats();
            List<string> details = new List<string>();
            string outDir = string.IsNullOrEmpty(opt.OutDir) ? AppDomain.CurrentDomain.BaseDirectory : opt.OutDir;
            Directory.CreateDirectory(outDir);

            foreach (CompareInput input in inputs)
            {
                if (opt.MaxImages > 0 && stats.Images >= opt.MaxImages) break;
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
                GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
                {
                    StandardThreshold = opt.TStd,
                    MinAreaPx2 = opt.MinAreaPx2
                };
                GrayHillMergeDiagnostics mergeDiag;
                bool useOfflineHill = opt.BridgeRadius >= 0 || opt.LightMinMeanResidual > 0 || opt.LightMinPeakResidual > 0 || opt.SaddleProminence > 0;
                if (useOfflineHill)
                {
                    OfflineBridgeAnalyzer.LightMinMeanResidual = opt.LightMinMeanResidual > 0 ? opt.LightMinMeanResidual : 0;
                    OfflineBridgeAnalyzer.LightMinPeakResidual = opt.LightMinPeakResidual > 0 ? opt.LightMinPeakResidual : 0;
                    OfflineBridgeAnalyzer.LightSuppressNearDarkRadius = Math.Max(0, opt.LightNearDarkRadius);
                    OfflineBridgeAnalyzer.SaddleProminenceThreshold = opt.SaddleProminence > 0 ? opt.SaddleProminence : 0;
                    OfflineBridgeAnalyzer.SaddleForceMergeLow = opt.SaddleForce;
                    OfflineBridgeAnalyzer.LightHaloMinDarkNeighbors = Math.Max(0, opt.LightHaloDarkNeighbors);
                    OfflineBridgeAnalyzer.DeferLightSuppression = opt.DeferLightDrop;
                    OfflineBridgeAnalyzer.BridgeMinAnisotropy = opt.BridgeAnisotropy > 0 ? opt.BridgeAnisotropy : 0;
                }
                GrayHillDefectResult hill = useOfflineHill
                    ? OfflineBridgeAnalyzer.Detect(data, hillOpt, CancellationToken.None, opt.BridgeRadius, out mergeDiag)
                    : GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None, out mergeDiag);
                int hillBrightCount = 0, hillDarkCount = 0;
                if (hill != null && hill.Regions != null)
                {
                    float[,] hillHeights = data != null ? (data.DetectHeights ?? data.Heights) : null;
                    foreach (GrayHillDefectRegion hr in hill.Regions)
                    {
                        bool light = hillHeights != null && hr.PeakRow >= 0 && hr.PeakCol >= 0
                            && hr.PeakRow < hillHeights.GetLength(0) && hr.PeakCol < hillHeights.GetLength(1)
                            && hillHeights[hr.PeakRow, hr.PeakCol] >= 0;
                        if (light) hillBrightCount++; else hillDarkCount++;
                    }
                }
                stats.SeedBlocks += mergeDiag.SeedBlocks;
                stats.FinalBlocks += mergeDiag.FinalBlocks;
                stats.MergedPairs += mergeDiag.MergedPairs;
                stats.EdgeVeto += mergeDiag.EdgeVeto;
                stats.NestedVeto += mergeDiag.NestedVeto;
                stats.OrientationVeto += mergeDiag.OrientationVeto;
                stats.GrayVeto += mergeDiag.GrayVeto;

                double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
                GrayDefectRefineOptions refineOpt = new GrayDefectRefineOptions
                {
                    WeakSpotPeakThreshold = weakPeak,
                    RoiBrightnessGray = opt.Brightness
                };
                List<GrayRefinedDefectRegion> refined = RefineRegionsDispatch(opt, data, hill, source, refineOpt);
                if (refined == null) refined = new List<GrayRefinedDefectRegion>();

                int gtTotal = input.Boxes == null ? 0 : input.Boxes.Count;
                bool[] gtHit = new bool[gtTotal];
                int hitCount = 0;
                int[] sourceCounts = new int[4];
                for (int i = 0; i < refined.Count; i++)
                {
                    GrayRefinedDefectRegion region = refined[i];
                    if (region == null) continue;
                    int srcId = Math.Max(0, Math.Min(3, (int)region.Source));
                    sourceCounts[srcId]++;
                    stats.SourceCounts[srcId]++;
                    for (int g = 0; g < gtTotal; g++)
                    {
                        if (gtHit[g]) continue;
                        if (OverlapsRefinedRegion(region, input.Boxes[g]))
                        {
                            gtHit[g] = true;
                            hitCount++;
                        }
                    }
                }

                stats.Images++;
                if (input.Actual == "OK")
                {
                    stats.OkImages++;
                    if (refined.Count > 0) stats.OkFalsePositive++;
                }
                else
                {
                    stats.DefectImages++;
                    if (refined.Count > 0) stats.DefectDetected++;
                }
                stats.GtTotal += gtTotal;
                stats.GtHit += hitCount;
                stats.TotalCandidates += refined.Count;
                if (refined.Count > stats.MaxCandidatesPerImage)
                {
                    stats.MaxCandidatesPerImage = refined.Count;
                    stats.MaxCandidatesFile = input.Group + "/" + name;
                }
                if (refined.Count > 200) stats.Over200++;
                if (refined.Count > 100) stats.Over100++;

                string line = string.Format(CultureInfo.InvariantCulture,
                    "[{0}] {1}/{2} hill={3} refined={4} H/W/S/O={5}/{6}/{7}/{8} gt={9}/{10} " +
                    "blocks={11}>{12} merged={13} veto={14}/{15}/{16}/{17} hillB/HillD={18}/{19}",
                    input.Actual, input.Group, name, hill == null ? -1 : hill.RegionCount, refined.Count,
                    sourceCounts[0], sourceCounts[1], sourceCounts[2], sourceCounts[3], hitCount, gtTotal,
                    mergeDiag.SeedBlocks, mergeDiag.FinalBlocks, mergeDiag.MergedPairs,
                    mergeDiag.EdgeVeto, mergeDiag.NestedVeto, mergeDiag.OrientationVeto, mergeDiag.GrayVeto,
                    hillBrightCount, hillDarkCount);
                if (useOfflineHill)
                    line += " saddleVeto=" + OfflineBridgeAnalyzer.SaddleVetoCount + " saddleForce=" + OfflineBridgeAnalyzer.SaddleForceMergeCount;
                if (!string.IsNullOrEmpty(OfflineBridgeAnalyzer.LastLightDiag))
                    line += " lightBlocks=[" + OfflineBridgeAnalyzer.LastLightDiag + "]";
                details.Add(line);
                Console.WriteLine(line);
            }

            string summary = string.Format(CultureInfo.InvariantCulture,
                "merge-check: images={0} OK={1} defect={2} okFP={3}/{1} defectHit={4}/{2} gtHit={5}/{6} " +
                "candidates={7} avg={8:F2} max={9} ({10}) >200={11} >100={12} " +
                "srcHill={13} srcWeak={14} srcSliver={15} srcOverflow={16} " +
                "seedBlocks={17} finalBlocks={18} mergedPairs={19} vetoEdge={20} vetoNested={21} vetoOrient={22} vetoGray={23}",
                stats.Images, stats.OkImages, stats.DefectImages, stats.OkFalsePositive,
                stats.DefectDetected, stats.GtHit, stats.GtTotal, stats.TotalCandidates,
                stats.Images > 0 ? (double)stats.TotalCandidates / stats.Images : 0.0,
                stats.MaxCandidatesPerImage, stats.MaxCandidatesFile,
                stats.Over200, stats.Over100,
                stats.SourceCounts[0], stats.SourceCounts[1], stats.SourceCounts[2], stats.SourceCounts[3],
                stats.SeedBlocks, stats.FinalBlocks, stats.MergedPairs, stats.EdgeVeto, stats.NestedVeto,
                stats.OrientationVeto, stats.GrayVeto);
            Console.WriteLine(summary);
            File.WriteAllLines(Path.Combine(outDir, "merge_check_details.txt"), details, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "merge_check_summary.txt"), summary + Environment.NewLine, new UTF8Encoding(false));
            return 0;
        }

        private static bool OverlapsRefinedRegion(GrayRefinedDefectRegion r, GtBox gt)
        {
            return !(r.Col2 < gt.Col1 - MatchTolerancePx
                || r.Col1 > gt.Col2 + MatchTolerancePx
                || r.Row2 < gt.Row1 - MatchTolerancePx
                || r.Row1 > gt.Row2 + MatchTolerancePx);
        }
    }
}
