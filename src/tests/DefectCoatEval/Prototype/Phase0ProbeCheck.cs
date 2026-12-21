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
    /// 阶段0离线探针与测试集边缘 GT 统计：只读取/打印/输出报告，不改变任何生产算法参数。
    /// 用于冻结当前基线、验证边界/旁瓣/台地/评分/阈值耦合机理，并为后续边界通道标定提供分布。
    /// </summary>
    internal static partial class Program
    {
        private static int RunPhase0Probe(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Directory.CreateDirectory(opt.OutDir);
            StringBuilder report = new StringBuilder();
            report.AppendLine("# Phase 0 离线探针报告");
            report.AppendLine();
            report.AppendLine("- 时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            report.AppendLine("- 说明: 仅诊断与合成探针，不改生产算法；以下数值为当前实现口径。");
            report.AppendLine();

            int failures = 0;

            // 1) 统一显著性评分曲线探针（当前口径 V50=2.0、n=3：V=0→0，V=1≈0.111，V=2=0.5，渐近 0.999）
            report.AppendLine("## 1. 统一显著性评分曲线探针（当前口径 V50=2.0、n=3）");
            report.AppendLine();
            report.AppendLine("| raw z | 统一分数 (F6) | F3 显示 | 备注 |");
            report.AppendLine("|---|---|---|---|");
            double[] rawSamples = { 8.55, 8.576, 8.599, 8.914, 9.245, 9.45, 9.495, 15.131, 20.415, 21.338, 26.84, 40.0, 54.3, 68.7 };
            bool noPlateau = true;
            double prevRawScore = 0;
            foreach (double raw in rawSamples)
            {
                double q = GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(raw);
                string f3 = GrayHillDetectionParams.FormatCandidateScore(q);
                string note = "";
                if (raw > 8.55 && (q <= 1.0 / 9.0 + 1e-9 || f3 == "0.500")) noPlateau = false;
                if (raw <= 8.55) note = "检测门限 V=1 score≈0.111";
                if (q + 1e-12 < prevRawScore) noPlateau = false;
                prevRawScore = q;
                report.AppendLine(string.Format(CultureInfo.InvariantCulture, "| {0:F3} | {1:F6} | {2} | {3} |", raw, q, f3, note));
            }
            double weakExact = GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(5.0, 1.0);
            double weakSmall = GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(0.75, 1.0);
            report.AppendLine();
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 弱斑: peak=5.0,b=1 -> Score={0:F6}（t>=1 不再钳位）；peak=0.75,b=1 -> Score={1:F6}（门限 V=1≈0.111）",
                weakExact, weakSmall));
            CheckAdaptiveCase("phase0-score-no-050-plateau", () => noPlateau, ref failures);
            CheckAdaptiveCase("phase0-score-weak-threshold-anchor-low",
                () => Math.Abs(weakSmall - 1.0 / 9.0) < 1e-9 && weakSmall < 0.2, ref failures);
            CheckAdaptiveCase("phase0-score-weak-not-clamped",
                () => weakExact > 0.9 && weakExact <= GrayHillDetectionParams.MaxCandidateScore + 1e-12,
                ref failures);

            // 2) 1D 边界延拓探针：镜像在斜坡边界制造 V 形二阶导尖峰
            report.AppendLine();
            report.AppendLine("## 2. 边界延拓探针（1D 线性斜坡，σ=4.2 工作像素）");
            report.AppendLine();
            double sigma = 4.2;
            int radius;
            double[] d2 = BuildScaleNormalizedGaussianD2(sigma, out radius);
            const int probeN = 160;
            const double slope = 0.5; // 灰度/像素
            double[] ramp = new double[probeN];
            for (int i = 0; i < probeN; i++) ramp[i] = 80.0 + slope * i;
            double mirrorEdge = BoundaryResponseMaxAbs(ramp, d2, radius, "mirror");
            double replicateEdge = BoundaryResponseMaxAbs(ramp, d2, radius, "replicate");
            double linearEdge = BoundaryResponseMaxAbs(ramp, d2, radius, "linear");
            double mirrorInterior = InteriorResponseMaxAbs(ramp, d2, radius);
            report.AppendLine("| 边界模式 | 边界最大 |σ²D2| 响应 | 内部最大 |响应| | 说明 |");
            report.AppendLine("|---|---:|---:|---|");
            report.AppendLine(string.Format(CultureInfo.InvariantCulture, "| mirror(现有) | {0:F6} | {1:F6} | 斜率在接缝翻转，V 形伪极值 |", mirrorEdge, mirrorInterior));
            report.AppendLine(string.Format(CultureInfo.InvariantCulture, "| replicate | {0:F6} | {1:F6} | 斜率跳回 0，仍有一阶跳变 |", replicateEdge, mirrorInterior));
            report.AppendLine(string.Format(CultureInfo.InvariantCulture, "| linear(归一化/线性延拓) | {0:F6} | {1:F6} | 线性斜坡零响应 |", linearEdge, mirrorInterior));
            CheckAdaptiveCase("phase0-mirror-slope-pseudo-ridge",
                () => mirrorEdge > replicateEdge * 1.5 && replicateEdge > linearEdge * 10 && linearEdge < 1e-6,
                ref failures);

            // 3) 1D 阶跃旁瓣探针：σ²D2 与 DoG 在强阶跃两侧产生交替旁瓣
            report.AppendLine();
            report.AppendLine("## 3. 强阶跃旁瓣探针（1D 阶跃 A=70 灰度，σ=4.2；工作→源图 ≈10.67×）");
            report.AppendLine();
            double[] step = new double[probeN];
            double amp = 70.0;
            for (int i = 0; i < probeN; i++) step[i] = i < probeN / 2 ? 80.0 : 80.0 + amp;
            double[] d2Resp = Convolve1D(step, d2, radius, "linear");
            double maxPos = 0, maxNeg = 0;
            int maxPosIdx = 0, maxNegIdx = 0;
            for (int i = 0; i < probeN; i++)
            {
                if (d2Resp[i] > maxPos) { maxPos = d2Resp[i]; maxPosIdx = i; }
                if (d2Resp[i] < maxNeg) { maxNeg = d2Resp[i]; maxNegIdx = i; }
            }
            int edgeIdx = probeN / 2;
            int sigDist = Math.Max(1, (int)Math.Round(sigma));
            double at1Sigma = Math.Abs(d2Resp[edgeIdx + (d2Resp[maxPosIdx] > 0 ? sigDist : -sigDist)]);
            double peakAbs = Math.Max(Math.Abs(maxPos), Math.Abs(maxNeg));
            double ratioAt133 = 0;
            int d133 = Math.Max(1, (int)Math.Round(1.33 * sigma));
            if (d2Resp[maxPosIdx] > 0)
            {
                double v = Math.Abs(d2Resp[Math.Min(probeN - 1, edgeIdx + d133)]);
                ratioAt133 = peakAbs > 0 ? v / peakAbs : 0;
            }
            else
            {
                double v = Math.Abs(d2Resp[Math.Max(0, edgeIdx - d133)]);
                ratioAt133 = peakAbs > 0 ? v / peakAbs : 0;
            }
            double peakOffsetSigma = Math.Abs((Math.Abs(maxPos) > Math.Abs(maxNeg) ? maxPosIdx : maxNegIdx) - edgeIdx) / sigma;
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- σ²D2 峰值: +{0:F3} @ {1:F2}px({2:F2}σ), {3:F3} @ {4:F2}px({5:F2}σ)；边缘峰值 σ²D2={6:F3}",
                maxPos, maxPosIdx - edgeIdx, (maxPosIdx - edgeIdx) / sigma,
                maxNeg, maxNegIdx - edgeIdx, (maxNegIdx - edgeIdx) / sigma, peakAbs));
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 峰值位置≈±σ；距阶跃 1σ 响应/峰值={0:F3}；1.33σ(≈60 源像素) 响应/峰值={1:F3}",
                peakAbs > 0 ? Math.Abs(at1Sigma) / peakAbs : 0, ratioAt133));
            // DoG（σ=6.5 与 1.6σ）负旁瓣位置与幅值
            int r1, r2;
            double[] g1 = BuildGaussian(6.5, out r1);
            double[] g2 = BuildGaussian(6.5 * 1.6, out r2);
            double[] dog = new double[probeN];
            double[] b1 = Convolve1D(step, g1, r1, "linear");
            double[] b2 = Convolve1D(step, g2, r2, "linear");
            double dogMin = 0; int dogMinIdx = 0; double dogMax = 0; int dogMaxIdx = 0;
            for (int i = 0; i < probeN; i++)
            {
                dog[i] = b1[i] - b2[i];
                if (dog[i] < dogMin) { dogMin = dog[i]; dogMinIdx = i; }
                if (dog[i] > dogMax) { dogMax = dog[i]; dogMaxIdx = i; }
            }
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- DoG(σ=6.5, 1.6σ) 阶跃响应: 正峰 {0:F3} @ 阶跃 {1:+0.0;-0.0}px，负谷 {2:F3} @ {3:+0.0;-0.0}px（向材料内扩散的暗旁瓣）",
                dogMax, dogMaxIdx - edgeIdx, dogMin, dogMinIdx - edgeIdx));
            CheckAdaptiveCase("phase0-step-sidelobe-133sigma",
                () => ratioAt133 > 0.70 && ratioAt133 < 0.98 && peakAbs > 1e-6 && dogMin < -1e-6,
                ref failures);

            // 4) 台地代表格探针：饱和高度并列时取行主序首格，首格反差低导致整块种子被拒
            report.AppendLine();
            report.AppendLine("## 4. 台地代表格选择探针（合成 24×10 网格，3 格等饱和高度 1.0）");
            report.AppendLine();
            BuildPlateauProbe(out int labeledA, false);
            BuildPlateauProbe(out int labeledB, true);
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 首格 LineContrast=1.0（低反差），另两格=25.0（高反差）: 种子/标签格数={0}", labeledA));
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 首格 LineContrast=25.0（高反差），另两格=1.0: 种子/标签格数={0}", labeledB));
            report.AppendLine("- 说明: 阶段4起台地代表格按未饱和 |z|/结构质量（此处无 raw 网格时按灰度落差）选取，不再取行序首格；两种排列均应选中高反差格。");
            CheckAdaptiveCase("phase0-plateau-representative-by-quality", () => labeledA > 0 && labeledB > 0, ref failures);

            // 5) 阈值解耦探针：S 只做最终 score 切点，内部阈值与候选集合固定
            report.AppendLine();
            report.AppendLine("## 5. 判定分数 S 与检测器内部阈值解耦探针");
            report.AppendLine();
            double[] sList = { 0.15, 0.30, 0.50, 0.60, 0.80, 1.00 };
            report.AppendLine("| S | 内部山丘标准（固定） | 内部弱斑阈值（固定） | DetectionScoreCutoff |");
            report.AppendLine("|---|---:|---:|---:|");
            bool mapOk = true;
            foreach (double s in sList)
            {
                double ht = GrayHillDetectionParams.ObviousnessReferenceThreshold;
                double wt = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
                double ct = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(s);
                report.AppendLine(string.Format(CultureInfo.InvariantCulture, "| {0:F2} | {1:F4} | {2:F4} | {3:F4} |", s, ht, wt, ct));
                if (Math.Abs(ht - 0.5) > 1e-9 || Math.Abs(wt - 0.15) > 1e-9) mapOk = false;
            }
            CheckAdaptiveCase("phase0-threshold-decoupled-table", () => mapOk, ref failures);
            int testW = 640, testH = 400;
            byte[] probImg = MakeCheckBackground(testW, testH, 7);
            DrawCheckDefect(probImg, testW, 296, 328, 176, 208, -12);
            GrayRoiSource probSrc = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = testW, Height = testH, GrayBytes = probImg };
            GraySurfaceData probData = GraySurfaceNormalizer.Build(probSrc, null, 128, CancellationToken.None,
                GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.AutoRoiBrightnessGray);
            double probHillThreshold = GrayHillDetectionParams.ObviousnessReferenceThreshold;
            double probWeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
            GrayHillDefectResult probHill = GrayHillDefectAnalyzer.Detect(probData,
                GrayHillDetectionParams.BuildOptions(probHillThreshold), CancellationToken.None);
            GrayDefectRefineOptions probRefine = new GrayDefectRefineOptions
            {
                WeakSpotPeakThreshold = probWeakThreshold,
                HillStandardThreshold = probHillThreshold,
                RoiBrightnessGray = probData.RoiBrightnessGray,
                ThresholdScale = probData.ThresholdScale,
                EnableWeakExtremumValidation = true
            };
            List<GrayRefinedDefectRegion> probRegions = GrayDefectRefiner.Refine(probData, probHill, probSrc, probRefine)
                ?? new List<GrayRefinedDefectRegion>();
            bool cutMonotonic = true;
            int prevRetained = int.MaxValue;
            foreach (double s in sList)
            {
                double cutoff = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(s);
                int retained = 0;
                foreach (GrayRefinedDefectRegion r in probRegions)
                    if (r != null && r.Score + 1e-9 >= cutoff) retained++;
                if (retained > prevRetained) cutMonotonic = false;
                prevRetained = retained;
            }
            report.AppendLine();
            report.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 同一合成图（640×400，33×33 暗缺陷 delta=-12）固定内部阈值下候选数={0}；S 仅做 score 切点，保留数随 S 单调不增: {1}",
                probRegions.Count, cutMonotonic ? "是" : "否"));
            report.AppendLine("- 说明: 内部阈值固定后，同一图在不同 S 下内部候选与分数完全一致，仅最终 score 切点收缩。");
            CheckAdaptiveCase("phase0-s-threshold-cut-monotonic", () => cutMonotonic && probRegions.Count > 0, ref failures);

            File.WriteAllText(Path.Combine(opt.OutDir, "phase0_probe_report.md"), report.ToString(), new UTF8Encoding(false));
            Console.WriteLine("Phase0 probe 完成: failures=" + failures + " 报告=" + Path.Combine(opt.OutDir, "phase0_probe_report.md"));
            Console.WriteLine(report.ToString());
            return failures == 0 ? 0 : 1;
        }

        private static int[,] BuildPlateauProbe(out int labeledCount, bool highContrastOnFirstCell)
        {
            const int gw = 24, gh = 10;
            int n = gw * gh;
            float[] signedH = new float[n];
            bool[] blocked = new bool[n];
            // 台地 3 格等高 1.0；其余格 0.1（低于自适应低阈值 0.25，不形成其他种子）
            for (int i = 0; i < n; i++) signedH[i] = 0.1f;
            int[] plateauCols = { 10, 11, 12 };
            int plateauRow = 4;
            foreach (int c in plateauCols) signedH[plateauRow * gw + c] = 1.0f;

            GrayStructureGrid grid = new GrayStructureGrid
            {
                Width = gw,
                Height = gh,
                LineHeight = new float[gh, gw],
                BlobHeight = new float[gh, gw],
                LineContrast = new float[gh, gw],
                BlobContrast = new float[gh, gw],
                OrientationCos2 = new float[gh, gw],
                OrientationSin2 = new float[gh, gw],
                Coherence = new float[gh, gw],
                SupportLength = new float[gh, gw],
                SupportRatio = new float[gh, gw],
                LineScale = new float[gh, gw],
                BlobScale = new float[gh, gw],
                DominantType = new byte[gh, gw],
                Polarity = new sbyte[gh, gw],
                HasStructure = new bool[gh, gw]
            };
            for (int r = 0; r < gh; r++)
            {
                for (int c = 0; c < gw; c++)
                {
                    grid.LineHeight[r, c] = 0.1f;
                    grid.LineContrast[r, c] = 1.0f;
                    grid.Coherence[r, c] = 0.8f;
                    grid.OrientationCos2[r, c] = 1f;
                    grid.SupportLength[r, c] = 20f;
                    grid.SupportRatio[r, c] = 0.8f;
                    grid.LineScale[r, c] = 2f;
                    grid.DominantType[r, c] = 1;
                    grid.Polarity[r, c] = 1;
                    grid.HasStructure[r, c] = true;
                }
            }
            for (int i = 0; i < plateauCols.Length; i++)
            {
                int c = plateauCols[i];
                grid.LineHeight[plateauRow, c] = 1.0f;
                grid.LineContrast[plateauRow, c] = (i == 0) == highContrastOnFirstCell ? 25f : 1.0f;
            }
            GraySurfaceData data = new GraySurfaceData
            {
                GridWidth = gw,
                GridHeight = gh,
                SourceWidth = gw,
                SourceHeight = gh,
                StructureGrid = grid
            };
            int[] labels = GrayStructureRegionAnalyzer.Detect(data, signedH, blocked, gw, gh, 0.25, 0.5,
                CancellationToken.None, null);
            labeledCount = 0;
            for (int i = 0; i < labels.Length; i++) if (labels[i] > 0) labeledCount++;
            int[,] map = new int[gh, gw];
            for (int r = 0; r < gh; r++)
                for (int c = 0; c < gw; c++) map[r, c] = labels[r * gw + c];
            return map;
        }

        private static double[] BuildGaussian(double sigma, out int radius)
        {
            radius = Math.Max(1, (int)(4.0 * sigma + 0.5));
            int len = radius * 2 + 1;
            double[] k = new double[len];
            double sum = 0;
            for (int i = -radius; i <= radius; i++)
            {
                double v = Math.Exp(-0.5 * i * i / (sigma * sigma));
                k[i + radius] = v;
                sum += v;
            }
            for (int i = 0; i < len; i++) k[i] /= sum;
            return k;
        }

        private static double[] BuildScaleNormalizedGaussianD2(double sigma, out int radius)
        {
            int r;
            double[] k = BuildGaussian(sigma, out r);
            radius = r;
            double[] d2 = new double[k.Length];
            for (int i = 0; i < k.Length; i++)
            {
                double x = i - radius;
                d2[i] = sigma * sigma * (x * x - sigma * sigma) / (sigma * sigma * sigma * sigma) * k[i];
            }
            // 数值去均值，保证常数/线性图响应为零
            double mean = d2.Average();
            for (int i = 0; i < d2.Length; i++) d2[i] -= mean;
            return d2;
        }

        private static double BoundaryResponseMaxAbs(double[] signal, double[] kernel, int radius, string mode)
        {
            double[] resp = Convolve1D(signal, kernel, radius, mode);
            double max = 0;
            int n = signal.Length;
            for (int i = 0; i < Math.Min(n, radius + 2); i++) if (Math.Abs(resp[i]) > max) max = Math.Abs(resp[i]);
            for (int i = Math.Max(0, n - radius - 2); i < n; i++) if (Math.Abs(resp[i]) > max) max = Math.Abs(resp[i]);
            return max;
        }

        private static double InteriorResponseMaxAbs(double[] signal, double[] kernel, int radius)
        {
            double[] resp = Convolve1D(signal, kernel, radius, "linear");
            double max = 0;
            for (int i = radius + 3; i < signal.Length - radius - 3; i++)
                if (Math.Abs(resp[i]) > max) max = Math.Abs(resp[i]);
            return max;
        }

        private static double[] Convolve1D(double[] signal, double[] kernel, int radius, string mode)
        {
            int n = signal.Length;
            int len = radius * 2 + 1;
            double[] resp = new double[n];
            for (int i = 0; i < n; i++)
            {
                double sum = 0;
                for (int k = -radius; k <= radius; k++)
                {
                    int idx = i + k;
                    double val;
                    if (idx >= 0 && idx < n) val = signal[idx];
                    else if (mode == "mirror")
                    {
                        int j = idx;
                        while (j < 0 || j >= n) { if (j < 0) j = -j; if (j >= n) j = 2 * n - 2 - j; }
                        val = signal[j];
                    }
                    else if (mode == "replicate") val = signal[idx < 0 ? 0 : n - 1];
                    else // linear extrapolation
                    {
                        if (idx < 0) val = 2.0 * signal[0] - signal[Math.Min(n - 1, -idx)];
                        else val = 2.0 * signal[n - 1] - signal[Math.Max(0, 2 * (n - 1) - idx)];
                    }
                    sum += kernel[k + radius] * val;
                }
                resp[i] = sum;
            }
            return resp;
        }

        // ---------------- 测试集边缘 GT 分布统计 ----------------

        private sealed class EdgeGtRow
        {
            public string File;
            public int GtIndex;
            public int Row1, Col1, Row2, Col2;
            public int WidthPx, HeightPx, MinSidePx;
            public long AreaPx;
            public int RoiCol0, RoiCol1;
            public int DistLeft, DistRight, DistTop, DistBottom, DistToRoiEdge;
            public bool TouchesRoiEdge;
            public double InsideMean, InsideMedian, InsideP05, InsideP95, RingMedian;
            public double ContrastMedianSigned, ContrastPeakSigned, ContrastPeak, RingMadSigma, CnrPeak;
            public bool Bright;
        }

        private static int RunPhase0EdgeStats(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            string defectDir = Path.Combine(opt.Root, "边缘缺陷");
            if (!Directory.Exists(defectDir))
            {
                Console.WriteLine("找不到边缘缺陷目录: " + defectDir);
                return 1;
            }
            string origDir = null, annDir = null;
            foreach (string sub in Directory.GetDirectories(defectDir))
            {
                string sn = Path.GetFileName(sub);
                if (sn.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                else if (sn.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
            }
            if (origDir == null) origDir = defectDir;
            Directory.CreateDirectory(opt.OutDir);
            List<EdgeGtRow> rows = new List<EdgeGtRow>();
            List<string> missingAnn = new List<string>();
            int images = 0;
            foreach (string file in SortedFiles(origDir))
            {
                if (!IsImageFile(file)) continue;
                string name = Path.GetFileName(file);
                images++;
                List<GtBox> boxes = new List<GtBox>();
                if (annDir != null)
                {
                    string annPath = Path.Combine(annDir, name);
                    if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                    else missingAnn.Add(name);
                }
                int w, h;
                byte[] gray;
                try { gray = LoadGray(file, out w, out h); }
                catch (Exception ex)
                {
                    Console.WriteLine("警告: 读取失败 " + name + ": " + ex.Message);
                    continue;
                }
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
                int idx = 0;
                foreach (GtBox box in boxes)
                {
                    idx++;
                    int r1 = Math.Max(0, Math.Min(h - 1, box.Row1));
                    int r2 = Math.Max(0, Math.Min(h - 1, box.Row2));
                    int c1 = Math.Max(0, Math.Min(w - 1, box.Col1));
                    int c2 = Math.Max(0, Math.Min(w - 1, box.Col2));
                    if (r2 < r1) { int t = r1; r1 = r2; r2 = t; }
                    if (c2 < c1) { int t = c1; c1 = c2; c2 = t; }
                    EdgeGtRow row = ComputeEdgeGtRow(gray, w, h, name, idx, r1, c1, r2, c2, roiX0, roiX1);
                    rows.Add(row);
                }
            }

            string csvPath = Path.Combine(opt.OutDir, "phase0_edge_gt_stats.csv");
            using (StreamWriter sw = new StreamWriter(csvPath, false, new UTF8Encoding(false)))
            {
                sw.WriteLine("file,gtIndex,row1,col1,row2,col2,widthPx,heightPx,minSidePx,areaPx,roiCol0,roiCol1,distLeft,distRight,distTop,distBottom,distToRoiEdge,touchesRoiEdge,polarity,insideMean,insideMedian,insideP05,insideP95,ringMedian,contrastMedianSigned,contrastPeakSigned,contrastPeak,ringMadSigma,cnrPeak");
                foreach (EdgeGtRow r in rows)
                {
                    sw.WriteLine(string.Join(",", new string[]
                    {
                        Csv(r.File), r.GtIndex.ToString(CultureInfo.InvariantCulture),
                        r.Row1.ToString(CultureInfo.InvariantCulture), r.Col1.ToString(CultureInfo.InvariantCulture),
                        r.Row2.ToString(CultureInfo.InvariantCulture), r.Col2.ToString(CultureInfo.InvariantCulture),
                        r.WidthPx.ToString(CultureInfo.InvariantCulture), r.HeightPx.ToString(CultureInfo.InvariantCulture),
                        r.MinSidePx.ToString(CultureInfo.InvariantCulture), r.AreaPx.ToString(CultureInfo.InvariantCulture),
                        r.RoiCol0.ToString(CultureInfo.InvariantCulture), r.RoiCol1.ToString(CultureInfo.InvariantCulture),
                        r.DistLeft.ToString(CultureInfo.InvariantCulture), r.DistRight.ToString(CultureInfo.InvariantCulture),
                        r.DistTop.ToString(CultureInfo.InvariantCulture), r.DistBottom.ToString(CultureInfo.InvariantCulture),
                        r.DistToRoiEdge.ToString(CultureInfo.InvariantCulture), r.TouchesRoiEdge ? "1" : "0",
                        r.Bright ? "亮" : "暗",
                        r.InsideMean.ToString("F2", CultureInfo.InvariantCulture),
                        r.InsideMedian.ToString("F2", CultureInfo.InvariantCulture),
                        r.InsideP05.ToString("F2", CultureInfo.InvariantCulture),
                        r.InsideP95.ToString("F2", CultureInfo.InvariantCulture),
                        r.RingMedian.ToString("F2", CultureInfo.InvariantCulture),
                        r.ContrastMedianSigned.ToString("F2", CultureInfo.InvariantCulture),
                        r.ContrastPeakSigned.ToString("F2", CultureInfo.InvariantCulture),
                        r.ContrastPeak.ToString("F2", CultureInfo.InvariantCulture),
                        r.RingMadSigma.ToString("F2", CultureInfo.InvariantCulture),
                        r.CnrPeak.ToString("F2", CultureInfo.InvariantCulture)
                    }));
                }
            }
            StringBuilder md = new StringBuilder();
            md.AppendLine("# Phase 0 边缘缺陷测试集 GT 分布统计");
            md.AppendLine();
            md.AppendLine("- 目录: " + defectDir);
            md.AppendLine("- 图像数: " + images + "，GT 框数: " + rows.Count + "，缺标注图: " + missingAnn.Count);
            md.AppendLine("- 面积/距离单位为源图像素；ring 背景为 GT 框外扩 30px（跳过框外扩 4px）且限制在图像/ROI 内的环带；局部噪声用环带 MAD×1.4826（下限 0.1）。");
            md.AppendLine("- 峰对比度 = max(框内 P95 − ring中值, ring中值 − 框内 P05)；中值对比度 = 框内中值 − ring中值。");
            if (missingAnn.Count > 0) md.AppendLine("- 缺标注: " + string.Join(", ", missingAnn));
            md.AppendLine();
            md.AppendLine("## 全局分布（峰对比度）");
            md.AppendLine();
            md.AppendLine("| 指标 | min | P25 | P50 | P75 | P90 | max |");
            md.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            AppendPercentileRow(md, "峰对比度 |Δpeak|(灰度)", rows.Select(r => r.ContrastPeak).ToList());
            AppendPercentileRow(md, "峰 CNR |Δpeak|/σ", rows.Select(r => r.CnrPeak).ToList());
            AppendPercentileRow(md, "中值 |Δmed|(灰度)", rows.Select(r => Math.Abs(r.ContrastMedianSigned)).ToList());
            AppendPercentileRow(md, "最小边(px)", rows.Select(r => (double)r.MinSidePx).ToList());
            AppendPercentileRow(md, "最大边(px)", rows.Select(r => (double)Math.Max(r.WidthPx, r.HeightPx)).ToList());
            AppendPercentileRow(md, "框面积(px²)", rows.Select(r => (double)r.AreaPx).ToList());
            AppendPercentileRow(md, "到 ROI 边距离(px)", rows.Select(r => (double)r.DistToRoiEdge).ToList());
            md.AppendLine();
            md.AppendLine("## 按极性统计");
            md.AppendLine();
            md.AppendLine("| 极性 | 框数 | 接触 ROI 边(≤8px) | 峰对比度 P50 | 峰对比度 P10 | 最小边 P50 | 最小边 P90 | 到 ROI 边距离 P50 |");
            md.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
            foreach (bool bright in new[] { true, false })
            {
                List<EdgeGtRow> sub = rows.Where(r => r.Bright == bright).ToList();
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3:F2} | {4:F2} | {5:F1} | {6:F1} | {7:F1} |",
                    bright ? "亮" : "暗", sub.Count, sub.Count(r => r.TouchesRoiEdge),
                    Percentile(sub.Select(r => r.ContrastPeak).ToList(), 0.50),
                    Percentile(sub.Select(r => r.ContrastPeak).ToList(), 0.10),
                    Percentile(sub.Select(r => (double)r.MinSidePx).ToList(), 0.50),
                    Percentile(sub.Select(r => (double)r.MinSidePx).ToList(), 0.90),
                    Percentile(sub.Select(r => (double)r.DistToRoiEdge).ToList(), 0.50)));
            }
            md.AppendLine();
            md.AppendLine("## 最弱峰对比度 GT（按 |Δpeak| 排序前 15）");
            md.AppendLine();
            md.AppendLine("| 文件 | GT# | 位置(row1,col1)-(row2,col2) | 极性 | |Δpeak| 灰度 | CNRpeak | 最小边 | 到 ROI 边距离 |");
            md.AppendLine("|---|---:|---|---|---:|---:|---:|---:|");
            foreach (EdgeGtRow r in rows.OrderBy(x => x.ContrastPeak).Take(15))
            {
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | ({2},{3})-({4},{5}) | {6} | {7:F2} | {8:F2} | {9} | {10} |",
                    r.File, r.GtIndex, r.Row1, r.Col1, r.Row2, r.Col2, r.Bright ? "亮" : "暗",
                    r.ContrastPeak, r.CnrPeak, r.MinSidePx, r.DistToRoiEdge));
            }
            md.AppendLine();
            md.AppendLine("## 接触 ROI 边的 GT（边缘通道召回优先样本）");
            md.AppendLine();
            List<EdgeGtRow> touch = rows.Where(r => r.TouchesRoiEdge).OrderBy(r => r.ContrastPeak).ToList();
            md.AppendLine("- 数量: " + touch.Count + " / " + rows.Count);
            if (touch.Count > 0)
            {
                md.AppendLine();
                md.AppendLine("| 文件 | GT# | 极性 | |Δpeak| 灰度 | CNRpeak | 最小边 | 到 ROI 边距离 |");
                md.AppendLine("|---|---:|---|---:|---:|---:|---:|");
                foreach (EdgeGtRow r in touch.Take(30))
                {
                    md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2} | {3:F2} | {4:F2} | {5} | {6} |",
                        r.File, r.GtIndex, r.Bright ? "亮" : "暗", r.ContrastPeak, r.CnrPeak, r.MinSidePx, r.DistToRoiEdge));
                }
            }
            string mdPath = Path.Combine(opt.OutDir, "phase0_edge_gt_stats.md");
            File.WriteAllText(mdPath, md.ToString(), new UTF8Encoding(false));
            Console.WriteLine("Phase0 edge GT stats 完成: images=" + images + " boxes=" + rows.Count + " csv=" + csvPath + " md=" + mdPath);
            return 0;
        }

        private static EdgeGtRow ComputeEdgeGtRow(byte[] gray, int w, int h, string name, int gtIndex,
            int r1, int c1, int r2, int c2, int roiX0, int roiX1)
        {
            EdgeGtRow row = new EdgeGtRow
            {
                File = name, GtIndex = gtIndex, Row1 = r1, Col1 = c1, Row2 = r2, Col2 = c2,
                WidthPx = c2 - c1 + 1, HeightPx = r2 - r1 + 1,
                MinSidePx = Math.Min(c2 - c1 + 1, r2 - r1 + 1),
                AreaPx = (long)(c2 - c1 + 1) * (r2 - r1 + 1),
                RoiCol0 = roiX0, RoiCol1 = roiX1,
                DistLeft = c1 - roiX0, DistRight = roiX1 - c2,
                DistTop = r1, DistBottom = h - 1 - r2
            };
            row.DistToRoiEdge = Math.Min(Math.Min(row.DistLeft, row.DistRight), Math.Min(row.DistTop, row.DistBottom));
            row.TouchesRoiEdge = row.DistToRoiEdge <= 8;

            int stepY = Math.Max(1, (row.HeightPx * row.WidthPx) / 40000);
            int[] insideHist = new int[256];
            long insideSum = 0; int insideCount = 0;
            for (int y = r1; y <= r2; y += stepY)
            {
                int off = y * w;
                for (int x = c1; x <= c2; x += stepY)
                {
                    int v = gray[off + x];
                    insideHist[v]++; insideSum += v; insideCount++;
                }
            }
            row.InsideMean = insideCount > 0 ? (double)insideSum / insideCount : 0;
            row.InsideMedian = HistMedian(insideHist);
            row.InsideP05 = HistPercentile(insideHist, 0.05);
            row.InsideP95 = HistPercentile(insideHist, 0.95);

            const int ring = 30;
            const int ringSkip = 4;
            int er1 = Math.Max(0, r1 - ring), er2 = Math.Min(h - 1, r2 + ring);
            int ec1 = Math.Max(0, c1 - ring), ec2 = Math.Min(w - 1, c2 + ring);
            int[] ringHist = new int[256];
            int ringCount = 0;
            int ringStepY = Math.Max(1, ((er2 - er1 + 1) * (ec2 - ec1 + 1)) / 60000);
            for (int y = er1; y <= er2; y += ringStepY)
            {
                int off = y * w;
                for (int x = ec1; x <= ec2; x += ringStepY)
                {
                    if (y >= r1 - ringSkip && y <= r2 + ringSkip && x >= c1 - ringSkip && x <= c2 + ringSkip) continue;
                    if (x < roiX0 || x > roiX1) continue;
                    ringHist[gray[off + x]]++; ringCount++;
                }
            }
            if (ringCount < 16)
            {
                Array.Clear(ringHist, 0, 256);
                ringCount = 0;
                int roiStep = Math.Max(1, Math.Max(1, (h * (roiX1 - roiX0 + 1)) / 50000));
                for (int y = 0; y < h; y += roiStep)
                {
                    int off = y * w;
                    for (int x = roiX0; x <= roiX1; x += roiStep)
                    {
                        ringHist[gray[off + x]]++; ringCount++;
                    }
                }
            }
            row.RingMedian = HistMedian(ringHist);
            double absDevSum = 0; long devCount = 0;
            for (int v = 0; v < 256; v++)
            {
                if (ringHist[v] == 0) continue;
                absDevSum += ringHist[v] * Math.Abs(v - row.RingMedian);
                devCount += ringHist[v];
            }
            double mad = devCount > 0 ? absDevSum / devCount : 0;
            row.RingMadSigma = Math.Max(0.1, 1.4826 * mad);
            row.ContrastMedianSigned = row.InsideMedian - row.RingMedian;
            double brightPeak = Math.Max(0, row.InsideP95 - row.RingMedian);
            double darkPeak = Math.Max(0, row.RingMedian - row.InsideP05);
            row.Bright = brightPeak >= darkPeak;
            row.ContrastPeak = Math.Max(brightPeak, darkPeak);
            row.ContrastPeakSigned = row.Bright ? brightPeak : -darkPeak;
            row.CnrPeak = row.ContrastPeak / row.RingMadSigma;
            return row;
        }

        private static double HistPercentile(int[] hist, double q)
        {
            long total = 0;
            for (int i = 0; i < hist.Length; i++) total += hist[i];
            if (total <= 0) return 0;
            double target = q * (total - 1);
            long acc = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                long next = acc + hist[i];
                if (next > target) return i;
                acc = next;
            }
            return 255;
        }

        private static double HistMedian(int[] hist)
        {
            long total = 0;
            for (int i = 0; i < hist.Length; i++) total += hist[i];
            if (total <= 0) return 0;
            long target = (total + 1) / 2;
            long acc = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                acc += hist[i];
                if (acc >= target) return i;
            }
            return 255;
        }

        private static double Percentile(List<double> values, double q)
        {
            if (values == null || values.Count == 0) return double.NaN;
            List<double> s = values.OrderBy(v => v).ToList();
            double pos = q * (s.Count - 1);
            int lo = (int)Math.Floor(pos);
            int hi = (int)Math.Ceiling(pos);
            if (lo == hi) return s[lo];
            double t = pos - lo;
            return s[lo] * (1 - t) + s[hi] * t;
        }

        private static void AppendPercentileRow(StringBuilder md, string label, List<double> values)
        {
            md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "| {0} | {1:F2} | {2:F2} | {3:F2} | {4:F2} | {5:F2} | {6:F2} |",
                label,
                Percentile(values, 0.0), Percentile(values, 0.25), Percentile(values, 0.50),
                Percentile(values, 0.75), Percentile(values, 0.90), Percentile(values, 1.0)));
        }

        private sealed class BoundaryProbeRow
        {
            public string Group;
            public string File;
            public int RegionId;
            public bool IsLight;
            public int Row1, Col1, Row2, Col2;
            public int PeakRow, PeakCol;
            public int AreaWork;
            public double PeakContrast;
            public double MeanContrast;
            public double PeakSigned;
            public double Background;
            public bool FullHeight, FullWidth;
            public double Aspect;
            public bool MatchedGt;
        }

        private static int RunPhase1BoundaryProbe(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            Directory.CreateDirectory(opt.OutDir);
            List<BoundaryProbeRow> rows = new List<BoundaryProbeRow>();
            List<string> groupOrder = new List<string>();
            List<Tuple<string, string, List<GtBox>>> items = new List<Tuple<string, string, List<GtBox>>>();
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            if (Directory.Exists(okDir))
            {
                groupOrder.Add("OK");
                foreach (string file in SortedFiles(okDir))
                    if (IsImageFile(file)) items.Add(Tuple.Create("OK", file, new List<GtBox>()));
            }
            string[] groups = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            foreach (string group in groups)
            {
                string dir = Path.Combine(opt.Root, group);
                if (!Directory.Exists(dir)) continue;
                string origDir = null, annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string sn = Path.GetFileName(sub);
                    if (sn.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (sn.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                if (origDir == null) origDir = dir;
                groupOrder.Add(group);
                foreach (string file in SortedFiles(origDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    List<GtBox> boxes = new List<GtBox>();
                    if (annDir != null)
                    {
                        string annPath = Path.Combine(annDir, name);
                        if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                    }
                    items.Add(Tuple.Create(group, file, boxes));
                }
            }
            Dictionary<string, int> imagesByGroup = new Dictionary<string, int>();
            Dictionary<string, long> maskPixelsByGroup = new Dictionary<string, long>();
            int processed = 0;
            foreach (Tuple<string, string, List<GtBox>> item in items)
            {
                string group = item.Item1;
                string file = item.Item2;
                string name = Path.GetFileName(file);
                if (!string.IsNullOrEmpty(opt.Only)
                    && group.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0
                    && name.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (opt.MaxImages > 0 && processed >= opt.MaxImages) break;
                int w, h;
                byte[] gray;
                try { gray = LoadGray(file, out w, out h); } catch { continue; }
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
                for (int y = 0; y < h; y++) Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
                GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = roiX0, Width = roiW, Height = h, GrayBytes = crop };
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                    CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                    false, false);
                if (data == null || data.SourceWorkGray == null || data.FeatureValid == null) continue;
                int workW = data.FeatureWidth, workH = data.FeatureHeight;
                double scale = (data.RoiBrightnessGray > 0 ? data.RoiBrightnessGray : 73.0) / 73.0;
                byte[] mask;
                bool[] face;
                GrayBoundaryEvidence evidence = GrayBoundaryDomainAnalyzer.Analyze(
                    data.SourceWorkGray, data.FeatureValid, workW, workH, scale, out mask, out face);
                imagesByGroup.TryGetValue(group, out int imgCount);
                imagesByGroup[group] = imgCount + 1;
                long mp = 0;
                if (mask != null) for (int i = 0; i < mask.Length; i++) if (mask[i] != 0) mp++;
                maskPixelsByGroup.TryGetValue(group, out long mpSum);
                maskPixelsByGroup[group] = mpSum + mp;
                processed++;
                for (int i = 0; i < evidence.Regions.Count; i++)
                {
                    GrayBoundaryRegion br = evidence.Regions[i];
                    int lr1, lr2, lc1, lc2;
                    MapWorkRange(br.MinRow, br.MaxRow, workH, h, out lr1, out lr2);
                    MapWorkRange(br.MinCol, br.MaxCol, workW, roiW, out lc1, out lc2);
                    int row1 = lr1, row2 = lr2, col1 = roiX0 + lc1, col2 = roiX0 + lc2;
                    int bwv = Math.Max(1, br.MaxCol - br.MinCol + 1);
                    int bhv = Math.Max(1, br.MaxRow - br.MinRow + 1);
                    BoundaryProbeRow row = new BoundaryProbeRow
                    {
                        Group = group, File = name, RegionId = i + 1, IsLight = br.IsLight,
                        Row1 = row1, Col1 = col1, Row2 = row2, Col2 = col2,
                        PeakRow = br.PeakRow, PeakCol = br.PeakCol, AreaWork = br.Area,
                        PeakContrast = br.PeakContrastGray, MeanContrast = br.MeanContrastGray,
                        PeakSigned = br.PeakSignedContrast, Background = br.BackgroundGray,
                        FullHeight = br.IsFullHeight, FullWidth = br.IsFullWidth,
                        Aspect = (double)Math.Max(bwv, bhv) / Math.Min(bwv, bhv)
                    };
                    foreach (GtBox gt in item.Item3)
                    {
                        if (!(row.Col2 < gt.Col1 - 8 || row.Col1 > gt.Col2 + 8
                            || row.Row2 < gt.Row1 - 8 || row.Row1 > gt.Row2 + 8))
                        {
                            row.MatchedGt = true;
                            break;
                        }
                    }
                    rows.Add(row);
                }
            }
            string csvPath = Path.Combine(opt.OutDir, "phase1_boundary_regions.csv");
            using (StreamWriter sw = new StreamWriter(csvPath, false, new UTF8Encoding(false)))
            {
                sw.WriteLine("group,file,regionId,polarity,row1,col1,row2,col2,peakRow,peakCol,areaWork,peakContrast,meanContrast,peakSigned,background,fullHeight,fullWidth,aspect,matchedGt");
                foreach (BoundaryProbeRow r in rows)
                {
                    sw.WriteLine(string.Join(",", new string[]
                    {
                        Csv(r.Group), Csv(r.File), r.RegionId.ToString(CultureInfo.InvariantCulture),
                        r.IsLight ? "亮" : "暗",
                        r.Row1.ToString(CultureInfo.InvariantCulture), r.Col1.ToString(CultureInfo.InvariantCulture),
                        r.Row2.ToString(CultureInfo.InvariantCulture), r.Col2.ToString(CultureInfo.InvariantCulture),
                        r.PeakRow.ToString(CultureInfo.InvariantCulture), r.PeakCol.ToString(CultureInfo.InvariantCulture),
                        r.AreaWork.ToString(CultureInfo.InvariantCulture),
                        r.PeakContrast.ToString("F2", CultureInfo.InvariantCulture),
                        r.MeanContrast.ToString("F2", CultureInfo.InvariantCulture),
                        r.PeakSigned.ToString("F2", CultureInfo.InvariantCulture),
                        r.Background.ToString("F2", CultureInfo.InvariantCulture),
                        r.FullHeight ? "1" : "0", r.FullWidth ? "1" : "0",
                        r.Aspect.ToString("F2", CultureInfo.InvariantCulture),
                        r.MatchedGt ? "1" : "0"
                    }));
                }
            }
            StringBuilder md = new StringBuilder();
            md.AppendLine("# Phase 1 边界通道离线探针（不改生产流程）");
            md.AppendLine();
            md.AppendLine("- 方式：旧生产特征构建工作图后，单独调用 GrayBoundaryDomainAnalyzer.Analyze 统计边界证据；不写入检测结果。");
            md.AppendLine();
            md.AppendLine("| 分组 | 图数 | 边界区域数 | 含区域图数 | 边界掩膜像素均值 |");
            md.AppendLine("|---|---:|---:|---:|---:|");
            foreach (string group in groupOrder)
            {
                imagesByGroup.TryGetValue(group, out int n);
                List<BoundaryProbeRow> sub = rows.Where(r => r.Group == group).ToList();
                int imgWith = sub.Select(r => r.File).Distinct().Count();
                maskPixelsByGroup.TryGetValue(group, out long mp);
                md.AppendLine(string.Format(CultureInfo.InvariantCulture, "| {0} | {1} | {2} | {3} | {4:F1} |",
                    group, n, sub.Count, imgWith, n > 0 ? (double)mp / n : 0));
            }
            md.AppendLine();
            md.AppendLine("## 边界区域属性分布");
            md.AppendLine();
            md.AppendLine("| 分组 | 匹配GT标记 | 数 | 峰对比度 P50/P90 | 均值对比度 P50/P90 | 面积work P50 | 长宽比 P50/P90 |");
            md.AppendLine("|---|---|---:|---|---|---:|---|");
            foreach (string group in groupOrder)
            {
                foreach (bool matched in new[] { true, false })
                {
                    List<BoundaryProbeRow> sub = rows.Where(r => r.Group == group && r.MatchedGt == matched).ToList();
                    if (sub.Count == 0) continue;
                    md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "| {0} | {1} | {2} | {3:F1}/{4:F1} | {5:F1}/{6:F1} | {7:F0} | {8:F1}/{9:F1} |",
                        group, matched ? "命中GT" : "未命中GT", sub.Count,
                        Percentile(sub.Select(r => r.PeakContrast).ToList(), 0.5),
                        Percentile(sub.Select(r => r.PeakContrast).ToList(), 0.9),
                        Percentile(sub.Select(r => r.MeanContrast).ToList(), 0.5),
                        Percentile(sub.Select(r => r.MeanContrast).ToList(), 0.9),
                        Percentile(sub.Select(r => (double)r.AreaWork).ToList(), 0.5),
                        Percentile(sub.Select(r => r.Aspect).ToList(), 0.5),
                        Percentile(sub.Select(r => r.Aspect).ToList(), 0.9)));
                }
            }
            string mdPath = Path.Combine(opt.OutDir, "phase1_boundary_probe.md");
            File.WriteAllText(mdPath, md.ToString(), new UTF8Encoding(false));
            Console.WriteLine("Phase1 boundary probe 完成: images=" + processed + " regions=" + rows.Count + " csv=" + csvPath + " md=" + mdPath);
            Console.WriteLine(md.ToString());
            return 0;
        }

        private static void MapWorkRange(int w0, int w1, int workLen, int srcLen, out int s0, out int s1)
        {
            s0 = (int)((long)w0 * srcLen / workLen);
            s1 = (int)((long)(w1 + 1) * srcLen / workLen) - 1;
            if (s1 < s0) s1 = s0;
            if (s1 >= srcLen) s1 = srcLen - 1;
        }
    }
}
