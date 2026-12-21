using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 面积工具离线评估（--area-check，只读统计不改生产输出）：
    /// 1) 合成已知形状：合并后工作尺度掩码映射源像素面积 vs 真实面积，对比旧 bbox 面积误差；
    /// 2) 测试集：真实掩码面积与 bbox 面积一致性；
    /// 3) 稳定性：ROI 平移 4px、亮度增益/偏移变化下同一候选的掩码面积相对变化。
    /// 面积暂不入分，本模式用于面积可靠性门禁（无系统偏差、P90≤10%、P95≤20%）的离线评估。
    /// </summary>
    internal static partial class Program
    {
        private sealed class AreaRunOutput
        {
            public List<GrayRefinedDefectRegion> Regions = new List<GrayRefinedDefectRegion>();
            public GraySurfaceData Data;
            public AreaBackground Background;
            public int WorkW;
            public int WorkH;
            public int SrcW;
            public int SrcH;
        }

        private sealed class AreaSyntheticCase
        {
            public string Name;
            public int W, H;
            public int RoiC0, RoiC1;
            public long TrueArea;
            public byte[] Image;
            public int CenterCol, CenterRow;
            public bool IsLight;
        }

        private sealed class AreaMetricRow
        {
            public string Name;
            public long TrueArea;
            public long MaskArea;
            public long RefinedArea;
            public long BboxArea;
            public string Source;
            public bool Found;
        }

        private sealed class AreaCandidate
        {
            public GrayRefinedDefectRegion Region;
            public long MaskArea;
            public long RefinedArea;
            public long BboxArea;
            public int MaskWorkCells;
            public bool IsLight;
            public bool Reliable;
            public double Snr;
            public double PeakResidual;
            public string UnreliableReason = "";
            public int RefinedRow1, RefinedCol1, RefinedRow2, RefinedCol2;
        }

        private static int RunAreaCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            string outDir = string.IsNullOrEmpty(opt.OutDir)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output") : opt.OutDir;
            Directory.CreateDirectory(outDir);
            StringBuilder report = new StringBuilder();
            report.AppendLine("# 面积工具离线评估报告");
            report.AppendLine();
            report.AppendLine("- 时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            report.AppendLine("- 说明: 工作尺度合并掩码映射回源像素统计面积；生产链路（自动灰度 + 噪声σ缩放）；面积暂不计入分数。");
            report.AppendLine();

            // 1) 合成形状评估
            List<AreaSyntheticCase> cases = BuildAreaSyntheticCases();
            List<AreaMetricRow> rows = new List<AreaMetricRow>();
            report.AppendLine("## 1. 合成已知形状面积误差");
            report.AppendLine();
            report.AppendLine("| 用例 | 真实面积(px²) | 工作掩码面积 | 掩码误差 | 源精修面积 | 精修误差 | bbox误差 | 来源 | 检出 |");
            report.AppendLine("|---|---:|---:|---:|---:|---:|---:|---|---|");
            foreach (AreaSyntheticCase c in cases)
            {
                AreaRunOutput run = RunAreaPipeline(c.Image, c.W, c.H, c.RoiC0, 0, c.RoiC1 - c.RoiC0 + 1, c.H, c.RoiC0, 0);
                GrayRefinedDefectRegion hit = FindAreaRegionNear(run.Regions, c.CenterCol, c.CenterRow, 60);
                AreaMetricRow row = new AreaMetricRow { Name = c.Name, TrueArea = c.TrueArea };
                if (hit == null)
                {
                    row.Found = false;
                    report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "| {0} | {1} | - | - | - | - | - | - | 否 |", c.Name, c.TrueArea));
                }
                else
                {
                    row.Found = true;
                    row.MaskArea = AreaMaskSourcePixels(hit.WorkMaskRuns, run.WorkW, run.WorkH, run.SrcW, run.SrcH);
                    AreaRefiner.Result ra = AreaRefiner.Measure(c.Image, c.W, c.H, c.RoiC0, 0, hit, run.Data, run.Background);
                    row.RefinedArea = ra.Found ? ra.AreaPx2 : 0;
                    row.BboxArea = (long)Math.Max(0, hit.Col2 - hit.Col1 + 1) * Math.Max(0, hit.Row2 - hit.Row1 + 1);
                    row.Source = hit.Source.ToString();
                    double mErr = c.TrueArea > 0 ? (double)(row.MaskArea - c.TrueArea) / c.TrueArea : 0;
                    double rErr = c.TrueArea > 0 ? (double)(row.RefinedArea - c.TrueArea) / c.TrueArea : 0;
                    double bErr = c.TrueArea > 0 ? (double)(row.BboxArea - c.TrueArea) / c.TrueArea : 0;
                    report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2} | {3:+0.0%;-0.0%} | {4} | {5:+0.0%;-0.0%} | {6:+0.0%;-0.0%} | {7} | 是{8} |",
                        c.Name, c.TrueArea, row.MaskArea, mErr, row.RefinedArea, rErr, bErr, row.Source,
                        ra.Found && ra.Reliable ? "" : "（不可靠）"));
                }
                rows.Add(row);
            }
            report.AppendLine();
            List<AreaMetricRow> foundRows = rows.Where(r => r.Found).ToList();
            if (foundRows.Count > 0)
            {
                AppendAreaGate(report, "工作尺度掩码", foundRows.Count, rows.Count,
                    foundRows.Select(r => (r.MaskArea - (double)r.TrueArea) / Math.Max(1, r.TrueArea)).ToList());
                AppendAreaGate(report, "源分辨率精修", foundRows.Count, rows.Count,
                    foundRows.Select(r => (r.RefinedArea - (double)r.TrueArea) / Math.Max(1, r.TrueArea)).ToList());
            }
            report.AppendLine();

            // 2) 测试集面积一致性与稳定性
            report.AppendLine("## 2. 测试集面积一致性与稳定性");
            report.AppendLine();
            List<CompareInput> inputs = CollectCompareInputs(opt);
            int images = 0, candidates = 0, maskCandidates = 0;
            List<double> maskToBbox = new List<double>();
            List<double> shiftRelDiff = new List<double>();
            List<double> brightRelDiff = new List<double>();
            int shiftBase = 0, brightBase = 0;
            List<double> refinedToBbox = new List<double>();
            List<double> shiftRefinedDiff = new List<double>();
            List<double> brightRefinedDiff = new List<double>();
            List<double> shiftReliableDiff = new List<double>();
            List<double> brightReliableDiff = new List<double>();
            int reliableCount = 0;
            List<double> gtRatios = new List<double>();
            int gtCandidateCount = 0;
            List<string> stabRows = new List<string>();
            StringBuilder csv = new StringBuilder();
            csv.AppendLine("group,file,roiCol0,roiCol1,source,is_light,bbox_area_px2,mask_area_px2,refined_area_px2,reliable,snr,peak_residual,mask_work_cells,mask_to_bbox,refined_to_bbox");
            foreach (CompareInput input in inputs)
            {
                string name = Path.GetFileName(input.File);
                if (!string.IsNullOrEmpty(opt.Only)
                    && input.Group.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0
                    && name.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (opt.MaxImages > 0 && images >= opt.MaxImages) break;
                images++;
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
                TryApplyRoiOverride(opt, w, h, ref roiX0, ref roiX1);
                int roiW = roiX1 - roiX0 + 1;
                byte[] crop = new byte[roiW * h];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                AreaRunOutput baseRun = RunAreaPipeline(gray, w, h, roiX0, 0, roiW, h, roiX0, 0);
                List<AreaCandidate> baseCands = BuildAreaCandidates(baseRun);
                candidates += baseCands.Count;
                foreach (AreaCandidate c in baseCands)
                {
                    AreaRefiner.Result ra = AreaRefiner.Measure(crop, roiW, h, roiX0, 0, c.Region, baseRun.Data, baseRun.Background);
                    c.RefinedArea = ra.Found ? ra.AreaPx2 : 0;
                    c.Reliable = ra.Found && ra.Reliable;
                    c.Snr = ra.Snr;
                    c.PeakResidual = ra.PeakResidual;
                    c.UnreliableReason = ra.UnreliableReason ?? "";
                    c.RefinedRow1 = ra.Row1; c.RefinedCol1 = ra.Col1;
                    c.RefinedRow2 = ra.Row2; c.RefinedCol2 = ra.Col2;
                    if (c.Reliable) reliableCount++;
                    if (c.MaskArea > 0) maskCandidates++;
                    double ratio = c.BboxArea > 0 ? c.MaskArea / (double)c.BboxArea : 0;
                    double rRatio = c.BboxArea > 0 ? c.RefinedArea / (double)c.BboxArea : 0;
                    if (c.MaskArea > 0 && c.BboxArea > 0) maskToBbox.Add(ratio);
                    if (c.RefinedArea > 0 && c.BboxArea > 0 && c.Reliable) refinedToBbox.Add(rRatio);
                    if (c.Reliable && input.Boxes != null && input.Boxes.Count > 0)
                    {
                        foreach (GtBox gt in input.Boxes)
                        {
                            if (!AreaOverlaps(c.Region, gt)) continue;
                            double gtArea = (double)Math.Max(1, gt.Col2 - gt.Col1 + 1)
                                * Math.Max(1, gt.Row2 - gt.Row1 + 1);
                            gtRatios.Add(c.RefinedArea / gtArea);
                            gtCandidateCount++;
                            break;
                        }
                    }
                    csv.AppendLine(string.Join(",", new[]
                    {
                        Csv(input.Group), Csv(name), roiX0.ToString(CultureInfo.InvariantCulture),
                        roiX1.ToString(CultureInfo.InvariantCulture), Csv(c.Region.Source.ToString()),
                        c.IsLight ? "1" : "0",
                        c.BboxArea.ToString(CultureInfo.InvariantCulture),
                        c.MaskArea.ToString(CultureInfo.InvariantCulture),
                        c.RefinedArea.ToString(CultureInfo.InvariantCulture),
                        c.Reliable ? "1" : "0",
                        c.Snr.ToString("F2", CultureInfo.InvariantCulture),
                        c.PeakResidual.ToString("F2", CultureInfo.InvariantCulture),
                        c.MaskWorkCells.ToString(CultureInfo.InvariantCulture),
                        ratio.ToString("F4", CultureInfo.InvariantCulture),
                        rRatio.ToString("F4", CultureInfo.InvariantCulture)
                    }));
                }

                // ROI 右移 4 像素
                int s0 = Math.Min(w - 1, roiX0 + 4);
                int s1 = Math.Min(w - 1, roiX1 + 4);
                if (s1 > s0 + 10)
                {
                    byte[] shiftedCrop = new byte[(s1 - s0 + 1) * h];
                    for (int y = 0; y < h; y++)
                        Buffer.BlockCopy(gray, y * w + s0, shiftedCrop, y * (s1 - s0 + 1), s1 - s0 + 1);
                    AreaRunOutput variant = RunAreaPipeline(gray, w, h, s0, 0, s1 - s0 + 1, h, s0, 0);
                    List<AreaCandidate> variantCands = BuildAreaCandidates(variant);
                    foreach (AreaCandidate c in variantCands)
                    {
                        AreaRefiner.Result ra = AreaRefiner.Measure(shiftedCrop, s1 - s0 + 1, h, s0, 0, c.Region, variant.Data, variant.Background);
                        c.RefinedArea = ra.Found ? ra.AreaPx2 : 0;
                        c.Reliable = ra.Found && ra.Reliable;
                        c.Snr = ra.Snr;
                        c.PeakResidual = ra.PeakResidual;
                        c.RefinedRow1 = ra.Row1; c.RefinedCol1 = ra.Col1;
                        c.RefinedRow2 = ra.Row2; c.RefinedCol2 = ra.Col2;
                    }
                    CollectAreaStability(baseCands, variantCands, shiftRelDiff, shiftRefinedDiff, shiftReliableDiff,
                        ref shiftBase, "roi_shift4", name, stabRows);
                }

                // 亮度增益 1.05 + 偏移 2
                byte[] brightCrop = (byte[])crop.Clone();
                ApplyBrightnessVariant(brightCrop, 1.05, 2.0);
                AreaRunOutput brightRun = RunAreaPipeline(brightCrop, roiW, h, 0, 0, roiW, h, roiX0, 0);
                List<AreaCandidate> brightCands = BuildAreaCandidates(brightRun);
                foreach (AreaCandidate c in brightCands)
                {
                    AreaRefiner.Result ra = AreaRefiner.Measure(brightCrop, roiW, h, roiX0, 0, c.Region, brightRun.Data, brightRun.Background);
                    c.RefinedArea = ra.Found ? ra.AreaPx2 : 0;
                    c.Reliable = ra.Found && ra.Reliable;
                    c.Snr = ra.Snr;
                    c.PeakResidual = ra.PeakResidual;
                    c.RefinedRow1 = ra.Row1; c.RefinedCol1 = ra.Col1;
                    c.RefinedRow2 = ra.Row2; c.RefinedCol2 = ra.Col2;
                }
                CollectAreaStability(baseCands, brightCands, brightRelDiff, brightRefinedDiff, brightReliableDiff,
                    ref brightBase, "gain1.05_offset2", name, stabRows);
            }
            File.WriteAllText(Path.Combine(outDir, "area_candidates.csv"), csv.ToString(), new UTF8Encoding(false));
            StringBuilder stabCsv = new StringBuilder();
            stabCsv.AppendLine("variant,file,source,is_light,base_refined,var_refined,rel_diff,base_reliable,var_reliable,base_snr,var_snr,base_peak_res,var_peak_res,base_peak_col,base_peak_row,var_peak_col,var_peak_row");
            for (int i = 0; i < stabRows.Count; i++) stabCsv.AppendLine(stabRows[i]);
            File.WriteAllText(Path.Combine(outDir, "area_stability.csv"), stabCsv.ToString(), new UTF8Encoding(false));

            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 测试集图像 {0} 张，候选 {1} 个，其中掩码非空 {2} 个、面积可靠 {3} 个；掩码源面积/bbox面积比 P10={4:F2}、P50={5:F2}、P90={6:F2}；可靠精修面积/bbox面积比 P10={7:F2}、P50={8:F2}、P90={9:F2}。",
                images, candidates, maskCandidates, reliableCount,
                AreaQuantile(maskToBbox, 0.10), AreaQuantile(maskToBbox, 0.50), AreaQuantile(maskToBbox, 0.90),
                AreaQuantile(refinedToBbox, 0.10), AreaQuantile(refinedToBbox, 0.50), AreaQuantile(refinedToBbox, 0.90)));
            report.AppendLine();
            report.AppendLine("### 稳定性（同候选匹配，bbox IoU≥0.3 且同极性）");
            report.AppendLine();
            report.AppendLine("| 变化 | 口径 | 基候选 | 匹配数 | 相对变化 P50 | P90 | P95 |");
            report.AppendLine("|---|---|---:|---:|---:|---:|---:|");
            AppendStabilityRow(report, "ROI 右移4px", "工作掩码", shiftBase, shiftRelDiff);
            AppendStabilityRow(report, "ROI 右移4px", "源精修全部", shiftBase, shiftRefinedDiff);
            AppendStabilityRow(report, "ROI 右移4px", "源精修仅可靠", shiftBase, shiftReliableDiff);
            AppendStabilityRow(report, "增益×1.05偏移+2", "工作掩码", brightBase, brightRelDiff);
            AppendStabilityRow(report, "增益×1.05偏移+2", "源精修全部", brightBase, brightRefinedDiff);
            AppendStabilityRow(report, "增益×1.05偏移+2", "源精修仅可靠", brightBase, brightReliableDiff);
            report.AppendLine();
            report.AppendLine("### GT 标注框参考（人工标注为 bbox，非像素级掩膜真值）");
            report.AppendLine();
            if (gtCandidateCount > 0)
            {
                List<double> sortedGt = new List<double>(gtRatios);
                sortedGt.Sort();
                int leOne = 0;
                for (int i = 0; i < sortedGt.Count; i++) if (sortedGt[i] <= 1.0 + 1e-9) leOne++;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "- 与 GT 框重叠的可靠候选 {0} 个；精修面积/GT框面积比 P10={1:F2}、P50={2:F2}、P90={3:F2}；≤1 占比 {4:F1}%。",
                    gtCandidateCount, AreaQuantile(sortedGt, 0.10), AreaQuantile(sortedGt, 0.50),
                    AreaQuantile(sortedGt, 0.90), 100.0 * leOne / Math.Max(1, gtCandidateCount)));
            }
            else
            {
                report.AppendLine("- 无与 GT 框重叠的可靠候选。");
            }
            report.AppendLine();
            report.AppendLine("- 明细见 area_candidates.csv / area_stability.csv；合成用例为锐利矩形/椭圆/条带，真实图像无像素级标注真值，稳定性仅衡量扰动下面积是否漂移。");

            string reportPath = Path.Combine(outDir, "area_report.md");
            File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
            Console.WriteLine("area-check 完成: 报告=" + reportPath);
            Console.WriteLine("候选CSV=" + Path.Combine(outDir, "area_candidates.csv"));
            return 0;
        }

        private static List<AreaSyntheticCase> BuildAreaSyntheticCases()
        {
            const int W = 2048, H = 1088;
            byte[] baseImg = MakeCheckBackground(W, H, 31);
            List<AreaSyntheticCase> cases = new List<AreaSyntheticCase>();
            AddAreaRectCase(cases, baseImg, W, H, "rect16x16_bright", 1016, 536, 16, 16, 30);
            AddAreaRectCase(cases, baseImg, W, H, "rect24x24_dark", 1016, 536, 24, 24, -30);
            AddAreaRectCase(cases, baseImg, W, H, "rect40x30_bright", 1016, 536, 40, 30, 22);
            AddAreaRectCase(cases, baseImg, W, H, "rect80x48_dark", 1016, 536, 80, 48, -22);
            AddAreaRectCase(cases, baseImg, W, H, "line8x120_dark", 1020, 540, 8, 120, -25);
            AddAreaRectCase(cases, baseImg, W, H, "line120x8_bright", 962, 542, 120, 8, 25);
            AddAreaEllipseCase(cases, baseImg, W, H, "ellipse40x30_bright", 1024, 544, 20, 15, 24);
            AddAreaEllipseCase(cases, baseImg, W, H, "ellipse64x44_dark", 1024, 544, 32, 22, -24);
            AddAreaRectCase(cases, baseImg, W, H, "edge_strip_right_dark", W - 10, 350, 10, 200, -25);
            return cases;
        }

        private static void AddAreaRectCase(List<AreaSyntheticCase> cases, byte[] baseImg, int W, int H,
            string name, int x0, int y0, int rw, int rh, int delta)
        {
            byte[] img = (byte[])baseImg.Clone();
            long trueArea = 0;
            for (int y = Math.Max(0, y0); y < Math.Min(H, y0 + rh); y++)
            {
                for (int x = Math.Max(0, x0); x < Math.Min(W, x0 + rw); x++)
                {
                    int v = img[y * W + x] + delta;
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    img[y * W + x] = (byte)v;
                    trueArea++;
                }
            }
            cases.Add(new AreaSyntheticCase
            {
                Name = name,
                W = W,
                H = H,
                RoiC0 = 0,
                RoiC1 = W - 1,
                TrueArea = trueArea,
                Image = img,
                CenterCol = x0 + rw / 2,
                CenterRow = y0 + rh / 2,
                IsLight = delta > 0
            });
        }

        private static void AddAreaEllipseCase(List<AreaSyntheticCase> cases, byte[] baseImg, int W, int H,
            string name, int cx, int cy, int rx, int ry, int delta)
        {
            byte[] img = (byte[])baseImg.Clone();
            long trueArea = 0;
            for (int y = Math.Max(0, cy - ry - 1); y <= Math.Min(H - 1, cy + ry + 1); y++)
            {
                for (int x = Math.Max(0, cx - rx - 1); x <= Math.Min(W - 1, cx + rx + 1); x++)
                {
                    double dx = (x - cx) / (double)rx;
                    double dy = (y - cy) / (double)ry;
                    if (dx * dx + dy * dy > 1.0) continue;
                    int v = img[y * W + x] + delta;
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    img[y * W + x] = (byte)v;
                    trueArea++;
                }
            }
            cases.Add(new AreaSyntheticCase
            {
                Name = name,
                W = W,
                H = H,
                RoiC0 = 0,
                RoiC1 = W - 1,
                TrueArea = trueArea,
                Image = img,
                CenterCol = cx,
                CenterRow = cy,
                IsLight = delta > 0
            });
        }

        private static AreaRunOutput RunAreaPipeline(byte[] img, int w, int h,
            int roiX0, int roiY0, int rw, int rh, int originCol, int originRow)
        {
            byte[] crop = new byte[rw * rh];
            for (int y = 0; y < rh; y++)
                Buffer.BlockCopy(img, (roiY0 + y) * w + roiX0, crop, y * rw, rw);
            GrayRoiSource source = new GrayRoiSource
            {
                Row0 = originRow,
                Col0 = originCol,
                Width = rw,
                Height = rh,
                GrayBytes = crop
            };
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128, CancellationToken.None,
                GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.AutoRoiBrightnessGray,
                false, false, true, GrayAnomalyEnhancer.DefaultRoiNoiseSigma,
                GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio);
            GrayHillDefectOptions hillOpt = GrayHillDetectionParams.BuildOptions(
                GrayHillDetectionParams.ObviousnessReferenceThreshold);
            GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
            double resolvedBrightness = data != null && data.RoiBrightnessGray > 0
                ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            double thresholdScale = data != null && data.ThresholdScale > 0
                ? data.ThresholdScale : resolvedBrightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            GrayDefectRefineOptions refineOpt = new GrayDefectRefineOptions
            {
                WeakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
                HillStandardThreshold = GrayHillDetectionParams.ObviousnessReferenceThreshold,
                RoiBrightnessGray = resolvedBrightness,
                ThresholdScale = thresholdScale,
                EnableWeakExtremumValidation = true
            };
            List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, refineOpt)
                ?? new List<GrayRefinedDefectRegion>();
            AreaRunOutput output = new AreaRunOutput
            {
                Data = data,
                Background = AreaBackground.Build(crop, rw, rh),
                SrcW = rw,
                SrcH = rh,
                WorkW = data != null && data.FeatureWidth > 0 ? data.FeatureWidth : rw,
                WorkH = data != null && data.FeatureHeight > 0 ? data.FeatureHeight : rh
            };
            for (int i = 0; i < refined.Count; i++)
            {
                GrayRefinedDefectRegion r = refined[i];
                if (r == null) continue;
                // 坐标还原到整图（ROI 平移匹配需要）
                r.Row1 += originRow; r.Row2 += originRow;
                r.Col1 += originCol; r.Col2 += originCol;
                r.PeakRow += originRow; r.PeakCol += originCol;
                output.Regions.Add(r);
            }
            return output;
        }

        private static GrayRefinedDefectRegion FindAreaRegionNear(List<GrayRefinedDefectRegion> regions,
            int centerCol, int centerRow, double maxDistPx)
        {
            GrayRefinedDefectRegion best = null;
            double bestDist = maxDistPx;
            foreach (GrayRefinedDefectRegion r in regions)
            {
                if (r == null) continue;
                double dc = centerCol < r.Col1 ? r.Col1 - centerCol : (centerCol > r.Col2 ? centerCol - r.Col2 : 0);
                double dr = centerRow < r.Row1 ? r.Row1 - centerRow : (centerRow > r.Row2 ? centerRow - r.Row2 : 0);
                double dist = Math.Sqrt(dc * dc + dr * dr);
                if (dist <= bestDist)
                {
                    bestDist = dist;
                    best = r;
                }
            }
            return best;
        }

        private static List<AreaCandidate> BuildAreaCandidates(AreaRunOutput run)
        {
            List<AreaCandidate> list = new List<AreaCandidate>();
            if (run == null) return list;
            foreach (GrayRefinedDefectRegion r in run.Regions)
            {
                if (r == null) continue;
                long maskArea = AreaMaskSourcePixels(r.WorkMaskRuns, run.WorkW, run.WorkH, run.SrcW, run.SrcH);
                int cells = 0;
                if (r.WorkMaskRuns != null)
                    for (int i = 0; i < r.WorkMaskRuns.Length; i++)
                        if (r.WorkMaskRuns[i].Col2 >= r.WorkMaskRuns[i].Col1)
                            cells += r.WorkMaskRuns[i].Col2 - r.WorkMaskRuns[i].Col1 + 1;
                list.Add(new AreaCandidate
                {
                    Region = r,
                    MaskArea = maskArea,
                    BboxArea = (long)Math.Max(0, r.Col2 - r.Col1 + 1) * Math.Max(0, r.Row2 - r.Row1 + 1),
                    MaskWorkCells = cells,
                    IsLight = r.IsLight
                });
            }
            return list;
        }

        private static void AppendAreaGate(StringBuilder report, string name, int found, int total, List<double> signedErrs)
        {
            List<double> absErrs = signedErrs.Select(Math.Abs).OrderBy(x => x).ToList();
            double medSigned = AreaQuantile(signedErrs, 0.5);
            double p90 = AreaQuantile(absErrs, 0.90);
            double p95 = AreaQuantile(absErrs, 0.95);
            bool gate = Math.Abs(medSigned) <= 0.05 && p90 <= 0.10 && p95 <= 0.20;
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- {0}汇总（检出 {1}/{2}）：中位带符号误差={3:+0.0%;-0.0%}（门禁 ≤±5%），P90绝对误差={4:F1}%（门禁 ≤10%），P95绝对误差={5:F1}%（门禁 ≤20%）→ {6}。",
                name, found, total, medSigned, p90 * 100, p95 * 100, gate ? "达标" : "未达标"));
        }

        private static void AppendStabilityRow(StringBuilder report, string variation, string metric,
            int baseCount, List<double> relDiffs)
        {
            List<double> abs = relDiffs.Select(Math.Abs).OrderBy(x => x).ToList();
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2} | {3} | {4:F1}% | {5:F1}% | {6:F1}% |",
                variation, metric, baseCount, relDiffs.Count,
                AreaQuantile(abs, 0.5) * 100, AreaQuantile(abs, 0.9) * 100, AreaQuantile(abs, 0.95) * 100));
        }

        private static void CollectAreaStability(List<AreaCandidate> baseCands, List<AreaCandidate> variantCands,
            List<double> maskDiffs, List<double> refinedDiffs, List<double> reliableDiffs, ref int baseCount,
            string variantTag, string file, List<string> stabRows)
        {
            if (baseCands == null || variantCands == null) return;
            baseCount += baseCands.Count;
            bool[] used = new bool[variantCands.Count];
            foreach (AreaCandidate b in baseCands)
            {
                if (b.MaskArea <= 0) continue;
                int best = -1;
                double bestIou = 0.3;
                for (int j = 0; j < variantCands.Count; j++)
                {
                    if (used[j]) continue;
                    AreaCandidate v = variantCands[j];
                    if (v.MaskArea <= 0 || v.IsLight != b.IsLight) continue;
                    double iou = AreaBboxIou(b.Region, v.Region);
                    if (b.RefinedArea > 0 && v.RefinedArea > 0)
                    {
                        double riou = AreaBoxIou(b.RefinedRow1, b.RefinedCol1, b.RefinedRow2, b.RefinedCol2,
                            v.RefinedRow1, v.RefinedCol1, v.RefinedRow2, v.RefinedCol2);
                        if (riou > iou) iou = riou;
                    }
                    if (iou > bestIou)
                    {
                        bestIou = iou;
                        best = j;
                    }
                }
                if (best < 0) continue;
                used[best] = true;
                AreaCandidate m = variantCands[best];
                maskDiffs.Add((m.MaskArea - b.MaskArea) / (double)b.MaskArea);
                if (b.RefinedArea > 0 && m.RefinedArea > 0)
                {
                    double diff = (m.RefinedArea - b.RefinedArea) / (double)b.RefinedArea;
                    refinedDiffs.Add(diff);
                    if (b.Reliable && m.Reliable) reliableDiffs.Add(diff);
                    if (stabRows != null)
                        stabRows.Add(string.Join(",", new[]
                        {
                            variantTag, Csv(file), Csv(b.Region.Source.ToString()), b.IsLight ? "1" : "0",
                            b.RefinedArea.ToString(CultureInfo.InvariantCulture),
                            m.RefinedArea.ToString(CultureInfo.InvariantCulture),
                            diff.ToString("F4", CultureInfo.InvariantCulture),
                            b.Reliable ? "1" : "0", m.Reliable ? "1" : "0",
                            b.Snr.ToString("F2", CultureInfo.InvariantCulture),
                            m.Snr.ToString("F2", CultureInfo.InvariantCulture),
                            b.PeakResidual.ToString("F2", CultureInfo.InvariantCulture),
                            m.PeakResidual.ToString("F2", CultureInfo.InvariantCulture),
                            b.Region.PeakCol.ToString(CultureInfo.InvariantCulture),
                            b.Region.PeakRow.ToString(CultureInfo.InvariantCulture),
                            m.Region.PeakCol.ToString(CultureInfo.InvariantCulture),
                            m.Region.PeakRow.ToString(CultureInfo.InvariantCulture)
                        }));
                }
            }
        }

        private static bool AreaOverlaps(GrayRefinedDefectRegion region, GtBox gt)
        {
            return !(region.Col2 < gt.Col1 - MatchTolerancePx
                || region.Col1 > gt.Col2 + MatchTolerancePx
                || region.Row2 < gt.Row1 - MatchTolerancePx
                || region.Row1 > gt.Row2 + MatchTolerancePx);
        }

        private static double AreaBoxIou(int ar1, int ac1, int ar2, int ac2, int br1, int bc1, int br2, int bc2)
        {
            int c1 = Math.Max(ac1, bc1);
            int c2 = Math.Min(ac2, bc2);
            int r1 = Math.Max(ar1, br1);
            int r2 = Math.Min(ar2, br2);
            if (c2 < c1 || r2 < r1) return 0;
            double inter = (double)(c2 - c1 + 1) * (r2 - r1 + 1);
            double aa = (double)Math.Max(0, ac2 - ac1 + 1) * Math.Max(0, ar2 - ar1 + 1);
            double bb = (double)Math.Max(0, bc2 - bc1 + 1) * Math.Max(0, br2 - br1 + 1);
            double union = aa + bb - inter;
            return union > 0 ? inter / union : 0;
        }

        private static double AreaBboxIou(GrayRefinedDefectRegion a, GrayRefinedDefectRegion b)
        {
            int c1 = Math.Max(a.Col1, b.Col1);
            int c2 = Math.Min(a.Col2, b.Col2);
            int r1 = Math.Max(a.Row1, b.Row1);
            int r2 = Math.Min(a.Row2, b.Row2);
            if (c2 < c1 || r2 < r1) return 0;
            double inter = (double)(c2 - c1 + 1) * (r2 - r1 + 1);
            double aa = (double)(a.Col2 - a.Col1 + 1) * (a.Row2 - a.Row1 + 1);
            double bb = (double)(b.Col2 - b.Col1 + 1) * (b.Row2 - b.Row1 + 1);
            double union = aa + bb - inter;
            return union > 0 ? inter / union : 0;
        }

        private static long AreaMaskSourcePixels(MaskRun[] runs, int workW, int workH, int srcW, int srcH)
        {
            if (runs == null || runs.Length == 0 || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0) return 0;
            long area = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun r = runs[i];
                if (r.Row < 0 || r.Row >= workH || r.Col2 < r.Col1) continue;
                int rr0 = (int)((long)r.Row * srcH / workH);
                int rr1 = (int)((long)(r.Row + 1) * srcH / workH);
                if (rr1 <= rr0) rr1 = rr0 + 1;
                int rowH = rr1 - rr0;
                int c1 = Math.Max(0, r.Col1);
                int c2 = Math.Min(workW - 1, r.Col2);
                for (int c = c1; c <= c2; c++)
                {
                    int cc0 = (int)((long)c * srcW / workW);
                    int cc1 = (int)((long)(c + 1) * srcW / workW);
                    if (cc1 <= cc0) cc1 = cc0 + 1;
                    area += (long)rowH * (cc1 - cc0);
                }
            }
            return area;
        }

        private static double AreaQuantile(List<double> values, double q)
        {
            if (values == null || values.Count == 0) return 0;
            List<double> sorted = new List<double>(values);
            sorted.Sort();
            double pos = (sorted.Count - 1) * q;
            int lo = (int)Math.Floor(pos);
            int hi = (int)Math.Ceiling(pos);
            if (lo < 0) lo = 0;
            if (hi >= sorted.Count) hi = sorted.Count - 1;
            double frac = pos - lo;
            return sorted[lo] * (1 - frac) + sorted[hi] * frac;
        }
    }
}
