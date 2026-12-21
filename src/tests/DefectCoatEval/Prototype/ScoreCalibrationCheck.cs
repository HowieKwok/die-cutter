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
    /// 阶段3 评分锚点离线标定（--score-calibrate，只做统计不改生产）：
    /// 固定内部检测阈值（山丘 0.5 / 弱斑 0.15）收集测试集与分拣问题图的候选 V（相对门限倍数），
    /// 离线扫描 V_cut / V50 / n / 默认 S，统计 OK 误报、缺陷检出、GT 命中（分组）及 4 张错判图与 597/838/522 的分数。
    /// 测试集沿用冻结基线链路（固定灰度基准、不启用噪声缩放）；分拣问题图沿用生产链路（自动灰度 + 噪声σ缩放）。
    /// </summary>
    internal static partial class Program
    {
        private sealed class CalibCandidate
        {
            public string Dataset;
            public string Group;
            public string File;
            public bool IsTestOk;
            public GrayRefinedRegionSource Source;
            public bool IsLight;
            public double V;
            public double ScoreV1N2;
            public int Row1, Col1, Row2, Col2;
            public long Area;
            public double PeakHeight;
            public int HillCells;
            public string MatchedGt = "";
        }

        private sealed class CalibImage
        {
            public string Dataset;
            public string Group;
            public string File;
            public string RoiNote = "";
            public bool IsTestOk;
            public bool IsTestDefect;
            public List<GtBox> Boxes = new List<GtBox>();
            public List<CalibCandidate> Candidates = new List<CalibCandidate>();
        }

        private sealed class CalibGtBox
        {
            public string Group;
            public string File;
            public int Index;
            public GtBox Box;
            public double MaxV = -1;
            public string BestSource = "";
            public bool BestLight;
        }

        private sealed class CalibMetrics
        {
            public int OkTotal, OkFlagged, DefTotal, DefDetected, GtTotal, GtHit;
            public Dictionary<string, int> GtTotalByGroup = new Dictionary<string, int>();
            public Dictionary<string, int> GtHitByGroup = new Dictionary<string, int>();
            public Dictionary<string, int> ExtRetained = new Dictionary<string, int>();
            public Dictionary<string, double> ExtMaxAll = new Dictionary<string, double>();
        }

        private static int RunScoreCalibration(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            string outDir = string.IsNullOrEmpty(opt.OutDir)
                ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output") : opt.OutDir;
            Directory.CreateDirectory(outDir);

            List<CalibImage> images = new List<CalibImage>();
            List<CalibGtBox> gtBoxes = new List<CalibGtBox>();
            Dictionary<string, string> sourceParams = new Dictionary<string, string>();

            // 1) 测试集：与冻结基线一致的评测链路（opt 默认 73 灰度、噪声缩放关闭）
            List<CompareInput> inputs = CollectCompareInputs(opt);
            foreach (CompareInput input in inputs)
            {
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
                TryApplyRoiOverride(opt, w, h, ref roiX0, ref roiX1);
                GrayRoiSource source = CropCalibRoi(gray, w, h, 0, roiX0, h - 1, roiX1);
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false,
                    opt.UseNoiseBrightness, opt.NoiseRef, opt.NoiseBand);
                GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
                {
                    StandardThreshold = opt.TStd,
                    MinAreaPx2 = opt.MinAreaPx2
                };
                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                double resolvedBrightness = data != null && data.RoiBrightnessGray > 0
                    ? data.RoiBrightnessGray
                    : (opt.Brightness > 0 ? GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(opt.Brightness)
                        : GrayAnomalyEnhancer.DefaultRoiBrightnessGray);
                double thresholdScale = data != null && data.ThresholdScale > 0
                    ? data.ThresholdScale
                    : resolvedBrightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
                GrayDefectRefineOptions refineOpt = new GrayDefectRefineOptions
                {
                    WeakSpotPeakThreshold = weakPeak,
                    HillStandardThreshold = opt.TStd,
                    RoiBrightnessGray = resolvedBrightness,
                    ThresholdScale = thresholdScale,
                    EnableWeakExtremumValidation = opt.WeakExtremumEnabled
                };
                List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, refineOpt)
                    ?? new List<GrayRefinedDefectRegion>();
                bool isOk = input.Actual == "OK";
                CalibImage img = new CalibImage
                {
                    Dataset = "测试集",
                    Group = input.Group,
                    File = name,
                    IsTestOk = isOk,
                    IsTestDefect = !isOk,
                    Boxes = input.Boxes ?? new List<GtBox>(),
                    RoiNote = string.Format(CultureInfo.InvariantCulture, "roiCol={0}..{1} b={2:F3}", roiX0, roiX1, thresholdScale)
                };
                foreach (GrayRefinedDefectRegion rr in refined)
                    if (rr != null) img.Candidates.Add(MakeCalibCandidate("测试集", input.Group, name, isOk, rr));
                BuildGtMatch(img, gtBoxes);
                images.Add(img);
            }

            // 2) 分拣问题图（错判/漏判/误判）：生产链路（自动 ROI 灰度 + 噪声σ缩放）
            string sortDir = opt.CalibSortDir;
            if (string.IsNullOrEmpty(sortDir))
            {
                string rootTrim = opt.Root.TrimEnd('/', '\\', Path.DirectorySeparatorChar);
                string parent = Path.GetDirectoryName(rootTrim);
                if (!string.IsNullOrEmpty(parent)) sortDir = Path.Combine(parent, "分拣");
            }
            if (!string.IsNullOrEmpty(sortDir) && Directory.Exists(sortDir))
            {
                foreach (string sub in new[] { "错判", "漏判", "误判" })
                {
                    string dir = Path.Combine(sortDir, sub);
                    if (!Directory.Exists(dir)) continue;
                    string paramsPath = Path.Combine(dir, "Plugin.FastDefectCoat.Params.xml");
                    bool hasParams = File.Exists(paramsPath);
                    double pxR1 = 0, pxC1 = 0, pxR2 = 0, pxC2 = 0, pxS = 0;
                    if (hasParams) TryReadCalibParams(paramsPath, out pxR1, out pxC1, out pxR2, out pxC2, out pxS);
                    foreach (string file in SortedFiles(dir))
                    {
                        if (!IsImageFile(file)) continue;
                        int w, h;
                        byte[] gray = LoadGray(file, out w, out h);
                        int r1, c1, r2, c2;
                        if (hasParams)
                        {
                            r1 = (int)Math.Ceiling(pxR1);
                            c1 = (int)Math.Ceiling(pxC1);
                            r2 = (int)Math.Floor(pxR2);
                            c2 = (int)Math.Floor(pxC2);
                        }
                        else
                        {
                            int rx0, rx1;
                            if (!DetectGrayStrip(gray, w, h, out rx0, out rx1))
                            {
                                rx0 = Math.Min(728, w - 1);
                                rx1 = Math.Min(2815, w - 1);
                            }
                            r1 = 0; c1 = rx0; r2 = h - 1; c2 = rx1;
                        }
                        if (r1 < 0) r1 = 0; if (c1 < 0) c1 = 0;
                        if (r2 >= h) r2 = h - 1; if (c2 >= w) c2 = w - 1;
                        if (r2 < r1 || c2 < c1) continue;
                        GrayRoiSource source = CropCalibRoi(gray, w, h, r1, c1, r2, c2);
                        GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128, CancellationToken.None,
                            GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.AutoRoiBrightnessGray,
                            true, false, true, GrayAnomalyEnhancer.DefaultRoiNoiseSigma,
                            GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio);
                        GrayHillDefectOptions hillOpt = GrayHillDetectionParams.BuildOptions(
                            GrayHillDetectionParams.ObviousnessReferenceThreshold);
                        GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                        double resolvedBrightness = data != null && data.RoiBrightnessGray > 0
                            ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                        double thresholdScale = data != null && data.ThresholdScale > 0
                            ? data.ThresholdScale
                            : resolvedBrightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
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
                        string name = Path.GetFileName(file);
                        CalibImage img = new CalibImage
                        {
                            Dataset = "分拣",
                            Group = sub,
                            File = name,
                            IsTestOk = false,
                            IsTestDefect = false,
                            RoiNote = string.Format(CultureInfo.InvariantCulture,
                                "roi=({0},{1})-({2},{3}) b={4:F3} noise={5:F3} 参数S={6:F2}",
                                r1, c1, r2, c2, thresholdScale,
                                data != null ? data.RoiNoiseSigma : 0, hasParams ? pxS : -1)
                        };
                        foreach (GrayRefinedDefectRegion rr in refined)
                            if (rr != null) img.Candidates.Add(MakeCalibCandidate("分拣", sub, name, false, rr));
                        images.Add(img);
                    }
                }
            }

            // 3) 写候选/GT明细 CSV
            WriteCalibCandidatesCsv(Path.Combine(outDir, "calibration_candidates.csv"), images);
            WriteCalibGtCsv(Path.Combine(outDir, "calibration_gt_boxes.csv"), gtBoxes);

            // 4) 生成标定报告
            string report = BuildScoreCalibrationReport(opt, images, gtBoxes);
            string reportPath = Path.Combine(outDir, "score_calibration_report.md");
            File.WriteAllText(reportPath, report, new UTF8Encoding(false));
            Console.WriteLine("score-calibrate 完成: 报告=" + reportPath);
            Console.WriteLine("候选CSV=" + Path.Combine(outDir, "calibration_candidates.csv"));
            Console.WriteLine("GT-CSV=" + Path.Combine(outDir, "calibration_gt_boxes.csv"));
            return 0;
        }

        private static GrayRoiSource CropCalibRoi(byte[] gray, int w, int h, int r1, int c1, int r2, int c2)
        {
            int rw = c2 - c1 + 1;
            int rh = r2 - r1 + 1;
            byte[] crop = new byte[rw * rh];
            for (int y = 0; y < rh; y++)
                Buffer.BlockCopy(gray, (r1 + y) * w + c1, crop, y * rw, rw);
            return new GrayRoiSource { Row0 = r1, Col0 = c1, Width = rw, Height = rh, GrayBytes = crop };
        }

        private static CalibCandidate MakeCalibCandidate(string dataset, string group, string file, bool isOk,
            GrayRefinedDefectRegion rr)
        {
            double v = rr.Significance;
            if (double.IsNaN(v) || double.IsInfinity(v) || v < 0) v = 0;
            long area = (long)Math.Max(0, rr.Col2 - rr.Col1 + 1) * Math.Max(0, rr.Row2 - rr.Row1 + 1);
            return new CalibCandidate
            {
                Dataset = dataset,
                Group = group,
                File = file,
                IsTestOk = isOk,
                Source = rr.Source,
                IsLight = rr.IsLight,
                V = v,
                ScoreV1N2 = rr.Score,
                Row1 = rr.Row1,
                Col1 = rr.Col1,
                Row2 = rr.Row2,
                Col2 = rr.Col2,
                Area = area,
                PeakHeight = rr.PeakHeight,
                HillCells = rr.HillCells
            };
        }

        private static bool CalibOverlaps(CalibCandidate c, GtBox gt)
        {
            return !(c.Col2 < gt.Col1 - MatchTolerancePx
                || c.Col1 > gt.Col2 + MatchTolerancePx
                || c.Row2 < gt.Row1 - MatchTolerancePx
                || c.Row1 > gt.Row2 + MatchTolerancePx);
        }

        private static void BuildGtMatch(CalibImage img, List<CalibGtBox> gtBoxes)
        {
            for (int gi = 0; gi < img.Boxes.Count; gi++)
            {
                GtBox gt = img.Boxes[gi];
                CalibGtBox box = new CalibGtBox
                {
                    Group = img.Group,
                    File = img.File,
                    Index = gi + 1,
                    Box = gt
                };
                for (int ci = 0; ci < img.Candidates.Count; ci++)
                {
                    CalibCandidate c = img.Candidates[ci];
                    if (!CalibOverlaps(c, gt)) continue;
                    c.MatchedGt = c.MatchedGt.Length == 0 ? (gi + 1).ToString(CultureInfo.InvariantCulture)
                        : c.MatchedGt + "|" + (gi + 1).ToString(CultureInfo.InvariantCulture);
                    if (c.V > box.MaxV)
                    {
                        box.MaxV = c.V;
                        box.BestSource = c.Source.ToString();
                        box.BestLight = c.IsLight;
                    }
                }
                gtBoxes.Add(box);
            }
        }

        private static bool TryReadCalibParams(string path, out double row1, out double col1,
            out double row2, out double col2, out double s)
        {
            row1 = col1 = row2 = col2 = s = 0;
            try
            {
                string text = File.ReadAllText(path, Encoding.UTF8);
                int localStart = text.IndexOf("<LocalRoi>", StringComparison.Ordinal);
                int localEnd = localStart >= 0 ? text.IndexOf("</LocalRoi>", localStart, StringComparison.Ordinal) : -1;
                string local = localStart >= 0 && localEnd > localStart
                    ? text.Substring(localStart, localEnd - localStart) : text;
                bool ok = TryReadXmlDouble(local, "Row1", out row1)
                    && TryReadXmlDouble(local, "Col1", out col1)
                    && TryReadXmlDouble(local, "Row2", out row2)
                    && TryReadXmlDouble(local, "Col2", out col2);
                TryReadXmlDouble(text, "ObviousnessThreshold", out s);
                return ok;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadXmlDouble(string text, string tag, out double value)
        {
            value = 0;
            string open = "<" + tag + ">";
            string close = "</" + tag + ">";
            int i = text.IndexOf(open, StringComparison.Ordinal);
            if (i < 0) return false;
            i += open.Length;
            int j = text.IndexOf(close, i, StringComparison.Ordinal);
            if (j < 0) return false;
            return double.TryParse(text.Substring(i, j - i).Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value);
        }

        private static double CalibScore(double v, double v50, double n)
        {
            if (double.IsNaN(v) || v <= 0) return 0;
            if (double.IsInfinity(v)) return GrayHillDetectionParams.MaxCandidateScore;
            double p = Math.Pow(v, n);
            if (double.IsNaN(p) || double.IsInfinity(p)) return GrayHillDetectionParams.MaxCandidateScore;
            double q = Math.Pow(v50, n);
            double s = p / (p + q);
            if (double.IsNaN(s)) return GrayHillDetectionParams.MaxCandidateScore;
            return s >= GrayHillDetectionParams.MaxCandidateScore ? GrayHillDetectionParams.MaxCandidateScore : s;
        }

        private static CalibMetrics EvalCalib(List<CalibImage> images, List<CalibGtBox> gtBoxes,
            double v50, double n, double sCut)
        {
            CalibMetrics m = new CalibMetrics();
            foreach (CalibImage img in images)
            {
                if (img.IsTestOk) m.OkTotal++;
                if (img.IsTestDefect) m.DefTotal++;
                bool anyRetained = false;
                foreach (CalibCandidate c in img.Candidates)
                {
                    double s = CalibScore(c.V, v50, n);
                    bool retained = s + 1e-9 >= sCut;
                    if (img.Dataset == "测试集")
                    {
                        if (retained) anyRetained = true;
                    }
                    else
                    {
                        string key = img.Group + "/" + img.File;
                        double prev;
                        if (!m.ExtMaxAll.TryGetValue(key, out prev) || s > prev) m.ExtMaxAll[key] = s;
                        if (retained)
                        {
                            int cnt;
                            m.ExtRetained.TryGetValue(key, out cnt);
                            m.ExtRetained[key] = cnt + 1;
                        }
                    }
                }
                if (img.Dataset == "测试集")
                {
                    if (img.IsTestOk && anyRetained) m.OkFlagged++;
                    if (img.IsTestDefect && anyRetained) m.DefDetected++;
                }
            }
            foreach (CalibGtBox g in gtBoxes)
            {
                m.GtTotal++;
                int t;
                m.GtTotalByGroup.TryGetValue(g.Group, out t);
                m.GtTotalByGroup[g.Group] = t + 1;
                double s = g.MaxV > 0 ? CalibScore(g.MaxV, v50, n) : 0;
                if (s + 1e-9 >= sCut)
                {
                    m.GtHit++;
                    m.GtHitByGroup.TryGetValue(g.Group, out t);
                    m.GtHitByGroup[g.Group] = t + 1;
                }
            }
            return m;
        }

        private static double CalibQuantile(List<double> values, double q)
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

        private static string FormatDistLine(string name, List<double> values)
        {
            if (values == null || values.Count == 0) return "| " + name + " | 0 | - | - | - | - | - | - | - | - |";
            return string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1} | {2:F3} | {3:F3} | {4:F3} | {5:F3} | {6:F3} | {7:F3} | {8:F3} |",
                name, values.Count,
                values.Min(), CalibQuantile(values, 0.05), CalibQuantile(values, 0.10),
                CalibQuantile(values, 0.25), CalibQuantile(values, 0.50),
                CalibQuantile(values, 0.75), values.Max());
        }

        private static string SourceLabel(GrayRefinedRegionSource source)
        {
            switch (source)
            {
                case GrayRefinedRegionSource.Hill: return "Hill";
                case GrayRefinedRegionSource.WeakBlob: return "WeakBlob";
                case GrayRefinedRegionSource.VerticalSliver: return "VerticalSliver";
                default: return "EdgeDarkBand";
            }
        }

        private static string BuildScoreCalibrationReport(EvalOptions opt, List<CalibImage> images,
            List<CalibGtBox> gtBoxes)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# 阶段3 评分锚点离线标定报告");
            sb.AppendLine();
            sb.AppendLine("- 时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.AppendLine("- 测试根目录: " + opt.Root);
            sb.AppendLine("- 说明: 只读统计，不改生产；测试集沿用冻结基线链路（固定73灰度/噪声缩放关闭），分拣问题图沿用生产链路（自动灰度+噪声σ缩放）。");
            sb.AppendLine("- 观测量 V = 候选幅值/噪声相对检测门限的倍数（当前生产 V50=2.0、n=3、默认 S=0.10 即 V≥1 全保留；曲线对比见第7节）。");
            sb.AppendLine();

            List<CalibImage> testImages = images.Where(i => i.Dataset == "测试集").ToList();
            List<CalibImage> sortImages = images.Where(i => i.Dataset == "分拣").ToList();
            List<CalibCandidate> testCands = testImages.SelectMany(i => i.Candidates).ToList();

            // 总览与基线校验
            CalibMetrics baseline = EvalCalib(images, gtBoxes, 1.0, 2.0, 0.5);
            sb.AppendLine("## 1. 总览与基线校验（V_cut=1.0 即当前生产）");
            sb.AppendLine();
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 测试集图像 {0}（OK {1}、缺陷 {2}），候选 {3} 个；分拣问题图 {4} 张，候选 {5} 个。",
                testImages.Count, baseline.OkTotal, baseline.DefTotal, testCands.Count,
                sortImages.Count, sortImages.Sum(i => i.Candidates.Count)));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- V≥1.0 重算：OK误报 {0}/{1}，缺陷检出 {2}/{3}，GT命中 {4}/{5}（其他 {6}/{7}、弱斑 {8}/{9}、边缘 {10}/{11}）。",
                baseline.OkFlagged, baseline.OkTotal, baseline.DefDetected, baseline.DefTotal,
                baseline.GtHit, baseline.GtTotal,
                GetGroupCount(baseline.GtHitByGroup, "其他缺陷"), GetGroupCount(baseline.GtTotalByGroup, "其他缺陷"),
                GetGroupCount(baseline.GtHitByGroup, "特征较难提取的弱暗斑或弱亮斑"), GetGroupCount(baseline.GtTotalByGroup, "特征较难提取的弱暗斑或弱亮斑"),
                GetGroupCount(baseline.GtHitByGroup, "边缘缺陷"), GetGroupCount(baseline.GtTotalByGroup, "边缘缺陷")));
            sb.AppendLine("- 期望基线：OK误报 0/48、缺陷检出 91/91、GT 222/235（其他 88/94、弱斑 89/90、边缘 45/51）。");
            sb.AppendLine();

            // 候选 V 分布
            sb.AppendLine("## 2. 候选 V 分布（测试集，全部候选）");
            sb.AppendLine();
            sb.AppendLine("| 分组 | 数量 | min | P5 | P10 | P25 | P50 | P75 | max |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (string g in new[] { "OK", "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "边缘缺陷" })
                sb.AppendLine(FormatDistLine(g, testCands.Where(c => c.Group == g).Select(c => c.V).ToList()));
            sb.AppendLine();
            sb.AppendLine("| 来源 | 数量 | min | P5 | P10 | P25 | P50 | P75 | max |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (GrayRefinedRegionSource src in new[] { GrayRefinedRegionSource.Hill, GrayRefinedRegionSource.WeakBlob, GrayRefinedRegionSource.VerticalSliver, GrayRefinedRegionSource.EdgeDarkBand })
                sb.AppendLine(FormatDistLine(SourceLabel(src), testCands.Where(c => c.Source == src).Select(c => c.V).ToList()));
            sb.AppendLine();

            // GT 覆盖
            sb.AppendLine("## 3. GT 标注框覆盖（每框取覆盖它的候选最大 V）");
            sb.AppendLine();
            sb.AppendLine("| 分组 | GT框 | 未命中(无候选覆盖) | 最小V | P5 | P10 | P25 | P50 |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
            foreach (string g in new[] { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "边缘缺陷" })
            {
                List<CalibGtBox> boxes = gtBoxes.Where(b => b.Group == g).ToList();
                List<double> hitVs = boxes.Where(b => b.MaxV > 0).Select(b => b.MaxV).ToList();
                int unhit = boxes.Count(b => b.MaxV <= 0);
                if (hitVs.Count == 0)
                {
                    sb.AppendLine("| " + g + " | " + boxes.Count + " | " + unhit + " | - | - | - | - | - |");
                    continue;
                }
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3:F3} | {4:F3} | {5:F3} | {6:F3} | {7:F3} |",
                    g, boxes.Count, unhit, hitVs.Min(), CalibQuantile(hitVs, 0.05), CalibQuantile(hitVs, 0.10),
                    CalibQuantile(hitVs, 0.25), CalibQuantile(hitVs, 0.50)));
            }
            sb.AppendLine();
            List<CalibGtBox> weakest = gtBoxes.Where(b => b.MaxV > 0).OrderBy(b => b.MaxV).Take(15).ToList();
            sb.AppendLine("### 最弱的 15 个已命中 GT 框（决定分数锚点上移的召回代价）");
            sb.AppendLine();
            sb.AppendLine("| 分组 | 文件 | 框# | bbox(row1,col1,row2,col2) | 最大V | 来源 | 极性 | 当前显著性分 |");
            sb.AppendLine("|---|---|---|---|---:|---|---|---:|");
            foreach (CalibGtBox b in weakest)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | ({3},{4})-({5},{6}) | {7:F3} | {8} | {9} | {10:F3} |",
                    b.Group, b.File, b.Index, b.Box.Row1, b.Box.Col1, b.Box.Row2, b.Box.Col2,
                    b.MaxV, b.BestSource, b.BestLight ? "亮" : "暗", CalibScore(b.MaxV, 1.0, 2.0)));
            }
            sb.AppendLine();

            // 分拣问题图明细
            sb.AppendLine("## 4. 分拣问题图候选明细（生产链路）");
            sb.AppendLine();
            foreach (CalibImage img in sortImages)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "### {0}/{1}（{2}，候选 {3} 个）", img.Group, img.File, img.RoiNote, img.Candidates.Count));
                sb.AppendLine();
                if (img.Candidates.Count == 0)
                {
                    sb.AppendLine("- 无候选");
                    sb.AppendLine();
                    continue;
                }
                List<CalibCandidate> ordered = img.Candidates.OrderByDescending(c => c.V).ToList();
                int show = Math.Min(12, ordered.Count);
                sb.AppendLine("| 来源 | 极性 | bbox(row1,col1,row2,col2) | V | 当前显著性分 | PeakH | HillCells |");
                sb.AppendLine("|---|---|---|---:|---:|---:|---:|");
                for (int i = 0; i < show; i++)
                {
                    CalibCandidate c = ordered[i];
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "| {0} | {1} | ({2},{3})-({4},{5}) | {6:F3} | {7:F3} | {8:F3} | {9} |",
                        SourceLabel(c.Source), c.IsLight ? "亮" : "暗", c.Row1, c.Col1, c.Row2, c.Col2,
                        c.V, c.ScoreV1N2, c.PeakHeight, c.HillCells));
                }
                if (show < ordered.Count) sb.AppendLine("- 其余 " + (ordered.Count - show) + " 个候选见 calibration_candidates.csv");
                sb.AppendLine();
            }

            // 4 张错判图与关键图最大 V
            string[] wrongKeys =
            {
                "错判/No Defect-01-41-55-373.jpg",
                "错判/No Defect-03-01-51-831.jpg",
                "错判/No Defect-03-15-47-876.jpg",
                "错判/No Defect-03-15-55-592.jpg"
            };
            sb.AppendLine("## 5. 关键时刻值");
            sb.AppendLine();
            sb.AppendLine("| 图像 | 候选数 | 最大V | 当前最大显著性分 |");
            sb.AppendLine("|---|---:|---:|---:|");
            double wrongMaxV = 0;
            foreach (string key in wrongKeys)
            {
                CalibImage img = sortImages.FirstOrDefault(i => (i.Group + "/" + i.File) == key);
                if (img == null || img.Candidates.Count == 0)
                {
                    sb.AppendLine("| " + key + " | 0 | - | - |");
                    continue;
                }
                double maxV = img.Candidates.Max(c => c.V);
                if (maxV > wrongMaxV) wrongMaxV = maxV;
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2:F3} | {3:F3} |", key, img.Candidates.Count, maxV, CalibScore(maxV, 1.0, 2.0)));
            }
            CalibGtBox weakestHit = gtBoxes.Where(b => b.MaxV > 0).OrderBy(b => b.MaxV).FirstOrDefault();
            double minGtV = weakestHit == null ? 0 : weakestHit.MaxV;
            sb.AppendLine();
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 4 张错判图全部候选中的最大 V = {0:F3}；已命中 GT 框中最弱覆盖 V = {1:F3}（{2} / {3} 框#{4}）。",
                wrongMaxV, minGtV,
                weakestHit == null ? "-" : weakestHit.Group,
                weakestHit == null ? "-" : weakestHit.File,
                weakestHit == null ? 0 : weakestHit.Index));
            if (wrongMaxV < minGtV)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "- 仅靠上移分数锚点可行：V50 取 ({0:F3}, {1:F3}] 区间内即可同时滤掉 4 张错判且不丢任何当前 GT 命中。", wrongMaxV, minGtV));
            else
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "- 仅靠上移分数锚点不可同时达成：4 张错判图最大 V={0:F3} ≥ 最弱 GT 覆盖 V={1:F3}，V50 上移越过错判时会损失 GT 命中，需结合生成侧修正。",
                    wrongMaxV, minGtV));
            sb.AppendLine();

            // V_cut 扫描
            sb.AppendLine("## 6. V_cut 扫描（默认 S=0.5，n=2 时 V≥V_cut 保留）");
            sb.AppendLine();
            sb.AppendLine("| V_cut | OK误报 | 缺陷检出 | GT命中 | 其他 | 弱斑 | 边缘 | 373保留 | 831保留 | 876保留 | 592保留 |");
            sb.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            double[] cuts = { 1.00, 1.05, 1.10, 1.15, 1.20, 1.25, 1.30, 1.40, 1.50, 1.75, 2.00 };
            foreach (double cut in cuts)
            {
                CalibMetrics m = EvalCalib(images, gtBoxes, cut, 2.0, 0.5);
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0:F2} | {1}/{2} | {3}/{4} | {5}/{6} | {7} | {8} | {9} | {10} | {11} | {12} | {13} |",
                    cut, m.OkFlagged, m.OkTotal, m.DefDetected, m.DefTotal, m.GtHit, m.GtTotal,
                    GetGroupHitText(m, "其他缺陷"), GetGroupHitText(m, "特征较难提取的弱暗斑或弱亮斑"),
                    GetGroupHitText(m, "边缘缺陷"),
                    GetExtRetainedCount(m, "错判/No Defect-01-41-55-373.jpg"),
                    GetExtRetainedCount(m, "错判/No Defect-03-01-51-831.jpg"),
                    GetExtRetainedCount(m, "错判/No Defect-03-15-47-876.jpg"),
                    GetExtRetainedCount(m, "错判/No Defect-03-15-55-592.jpg")));
            }
            sb.AppendLine();

            // 曲线候选网格
            sb.AppendLine("## 7. 曲线锚点候选表（默认 S=0.5）");
            sb.AppendLine();
            sb.AppendLine("| V50 | n | OK误报 | 检出 | GT命中(其他/弱斑/边缘) | 373最大分 | 831最大分 | 876最大分 | 592最大分 | 597两暗痕分 | 838最大分 |");
            sb.AppendLine("|---:|---:|---:|---:|---|---:|---:|---:|---:|---|---:|");
            double[,] combos = { { 1.00, 2 }, { 1.10, 2 }, { 1.15, 2 }, { 1.20, 2 }, { 1.25, 2 }, { 1.30, 2 }, { 1.50, 2 }, { 1.20, 1.5 }, { 1.20, 3 }, { 1.30, 3 }, { 2.00, 3 } };
            for (int ci = 0; ci < combos.GetLength(0); ci++)
            {
                double v50 = combos[ci, 0];
                double n = combos[ci, 1];
                CalibMetrics m = EvalCalib(images, gtBoxes, v50, n, 0.5);
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0:F2} | {1:F1} | {2}/{3} | {4}/{5} | {6}/{7}/{8} | {9} | {10} | {11} | {12} | {13} | {14} |",
                    v50, n, m.OkFlagged, m.OkTotal, m.DefDetected, m.DefTotal,
                    GetGroupHitText(m, "其他缺陷"), GetGroupHitText(m, "特征较难提取的弱暗斑或弱亮斑"),
                    GetGroupHitText(m, "边缘缺陷"),
                    GetExtMaxScoreText(m.ExtMaxAll, "错判/No Defect-01-41-55-373.jpg"),
                    GetExtMaxScoreText(m.ExtMaxAll, "错判/No Defect-03-01-51-831.jpg"),
                    GetExtMaxScoreText(m.ExtMaxAll, "错判/No Defect-03-15-47-876.jpg"),
                    GetExtMaxScoreText(m.ExtMaxAll, "错判/No Defect-03-15-55-592.jpg"),
                    Get597DarkScores(sortImages, v50, n),
                    GetExtMaxScoreText(m.ExtMaxAll, "漏判/No Defect-01-37-47-838.jpg")));
            }
            sb.AppendLine();

            // 自动求解：仅靠 V_cut 的可行区间
            sb.AppendLine("## 8. 分数锚点可行区间自动扫描（S=0.5，n=2，V50=V_cut）");
            sb.AppendLine();
            int baseGtHit = EvalCalib(images, gtBoxes, 1.0, 2.0, 0.5).GtHit;
            double bestFeasible = -1;
            double firstLossCut = -1;
            for (int step = 100; step <= 250; step++)
            {
                double cut = step / 100.0;
                CalibMetrics m = EvalCalib(images, gtBoxes, cut, 2.0, 0.5);
                bool wrongClear = GetExtRetainedCount(m, wrongKeys[0]) == 0
                    && GetExtRetainedCount(m, wrongKeys[1]) == 0
                    && GetExtRetainedCount(m, wrongKeys[2]) == 0
                    && GetExtRetainedCount(m, wrongKeys[3]) == 0;
                if (firstLossCut < 0 && m.GtHit < baseGtHit) firstLossCut = cut;
                if (m.OkFlagged == 0 && m.DefDetected == m.DefTotal && m.GtHit >= baseGtHit && wrongClear)
                {
                    if (bestFeasible < 0 || cut < bestFeasible) bestFeasible = cut;
                }
            }
            if (bestFeasible > 0)
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "- 满足“4 张错判全滤 + 测试集 OK误报0 + 检出全 + GT不丢”的最小 V50/默认 S = {0:F2}。", bestFeasible));
            else
                sb.AppendLine("- 在 V_cut∈[1.00,2.50] 内不存在“4 张错判全滤且 GT 不丢”的纯分数锚点。");
            sb.AppendLine(firstLossCut > 0
                ? string.Format(CultureInfo.InvariantCulture, "- 首次开始丢失 GT 命中的 V_cut = {0:F2}。", firstLossCut)
                : "- V_cut≤2.50 内未开始丢 GT 命中。");
            sb.AppendLine();

            return sb.ToString();
        }

        private static int GetGroupCount(Dictionary<string, int> map, string group)
        {
            int v;
            return map.TryGetValue(group, out v) ? v : 0;
        }

        private static string GetGroupHitText(CalibMetrics m, string group)
        {
            return GetGroupCount(m.GtHitByGroup, group) + "/" + GetGroupCount(m.GtTotalByGroup, group);
        }

        private static int GetExtRetainedCount(CalibMetrics m, string key)
        {
            int v;
            return m.ExtRetained.TryGetValue(key, out v) ? v : 0;
        }

        private static string GetExtMaxScoreText(Dictionary<string, double> map, string key)
        {
            double s;
            if (!map.TryGetValue(key, out s)) return "-";
            return s.ToString("F3", CultureInfo.InvariantCulture);
        }

        private static string Get597DarkScores(List<CalibImage> sortImages, double v50, double n)
        {
            CalibImage img = sortImages.FirstOrDefault(i => i.Group == "错判" && i.File.IndexOf("597", StringComparison.Ordinal) >= 0);
            if (img == null) return "-";
            List<CalibCandidate> darks = img.Candidates
                .Where(c => !c.IsLight && c.Source == GrayRefinedRegionSource.Hill)
                .OrderByDescending(c => c.V).Take(2).ToList();
            if (darks.Count == 0) return "-";
            return string.Join("/", darks.Select(c =>
                string.Format(CultureInfo.InvariantCulture, "V{0:F2}→{1:F3}", c.V, CalibScore(c.V, v50, n))));
        }

        private static void WriteCalibCandidatesCsv(string path, List<CalibImage> images)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("dataset,group,file,is_ok,source,is_light,V,current_score,row1,col1,row2,col2,bbox_area_px2,peak_height,hill_cells,matched_gt");
            foreach (CalibImage img in images)
            {
                foreach (CalibCandidate c in img.Candidates)
                {
                    sb.AppendLine(string.Join(",", new[]
                    {
                        Csv(c.Dataset), Csv(c.Group), Csv(c.File), c.IsTestOk ? "1" : "0",
                        Csv(SourceLabel(c.Source)), c.IsLight ? "1" : "0",
                        c.V.ToString("F4", CultureInfo.InvariantCulture),
                        c.ScoreV1N2.ToString("F4", CultureInfo.InvariantCulture),
                        c.Row1.ToString(CultureInfo.InvariantCulture), c.Col1.ToString(CultureInfo.InvariantCulture),
                        c.Row2.ToString(CultureInfo.InvariantCulture), c.Col2.ToString(CultureInfo.InvariantCulture),
                        c.Area.ToString(CultureInfo.InvariantCulture),
                        c.PeakHeight.ToString("F4", CultureInfo.InvariantCulture),
                        c.HillCells.ToString(CultureInfo.InvariantCulture),
                        Csv(c.MatchedGt)
                    }));
                }
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        private static void WriteCalibGtCsv(string path, List<CalibGtBox> gtBoxes)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("group,file,gt_index,row1,col1,row2,col2,max_v,best_source,best_light,current_score");
            foreach (CalibGtBox b in gtBoxes)
            {
                sb.AppendLine(string.Join(",", new[]
                {
                    Csv(b.Group), Csv(b.File), b.Index.ToString(CultureInfo.InvariantCulture),
                    b.Box.Row1.ToString(CultureInfo.InvariantCulture), b.Box.Col1.ToString(CultureInfo.InvariantCulture),
                    b.Box.Row2.ToString(CultureInfo.InvariantCulture), b.Box.Col2.ToString(CultureInfo.InvariantCulture),
                    b.MaxV.ToString("F4", CultureInfo.InvariantCulture),
                    Csv(b.BestSource), b.BestLight ? "1" : "0",
                    CalibScore(b.MaxV, 1.0, 2.0).ToString("F4", CultureInfo.InvariantCulture)
                }));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
    }
}
