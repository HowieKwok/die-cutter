using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;
using Plugin.FastDefectCoat.Services;

namespace DefectCoatEval
{
    /// <summary>
    /// 三维统计图特征算法离线评测：
    /// 自动识别每张图灰色 ROI 带 → 调用复制的核心算法 → 解析人为标注红色矩形作 GT →
    /// 按 OK / NG / 待检 输出标注结果图与统计数据。
    /// 分类口径：OK 图检出缺陷 → 待检；缺陷图检出缺陷 → NG；无检出 → OK（缺陷图为漏判）。
    /// 良率 = OK / (OK + NG)，待检不纳入统计。
    /// </summary>
    internal static partial class Program
    {
        private const int MatchTolerancePx = 8;
        private const int DefaultGridSize = 128;
        private static bool compareWarmedUp;

        private sealed class EvalOptions
        {
            public string Root = @"D:\Code\项目代码\模切\极片缺陷图片\测试";
            public string OutDir = "";
            public double TStd = 0.5;
            public long MinAreaPx2 = 0;
            public int MaxGrid = DefaultGridSize;
            public double Gain = 1.0;
            public double Offset = 0.0;
            public double Brightness = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            /// <summary>离线对比候选：按 ROI 噪声 σ（Immerkaer 3×3 拉普拉斯采样估计）缩放阈值。</summary>
            public bool UseNoiseBrightness = false;
            /// <summary>噪声基准 σ_ref：scale=σ/σ_ref；0.26 为标定测试集 OK 图噪声σ中位数（离线默认值）。</summary>
            public double NoiseRef = 0.26;
            /// <summary>噪声缩放相对 1.0 的标定回差半宽；|scale-1|不超过该值时保持 73。</summary>
            public double NoiseBand = 0.10;
            public double WeakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
            public int PreviewWidth = 2048;
            public bool DumpHeight = false;
            public bool EdgeCheck = false;
            public bool Phase0Probe = false;
            public bool Phase0EdgeStats = false;
            public bool Phase1BoundaryProbe = false;
            public bool ScoreCheck = false;
            public bool ScoreCalibrate = false;
            /// <summary>Phase 0 统一算法层原型（离线评测）。</summary>
            public string CalibSortDir = "";
            public bool AreaCheck = false;
            public bool Compare = false;
            public bool CompareImages = false;
            public bool AdaptiveCheck = false;
            public bool WeakSpotSweep = false;
            public bool UnifySweep = false;
            public bool UnifiedSweep = false;
            public bool ScoreSweep = false;
            public bool HillRawSweep = false;
            public bool SortingCheck = false;
            public bool MergeCheck = false;
            public bool WeakHysteresisCheck = false;
            public double WeakLowRatio = 0.5;
            public bool WeakSweep = false;
            public bool WeakImages = false;
            public bool HillScoreCheck = false;
            public bool StructureCheck = false;
            public bool OverlapCheck = false;
            public bool WeakExtremumCheck = false;
            public bool WeakExtremumEnabled = true;
            public string WeakExtremumDiag = null;
            public string Diag = null;
            public string Only = null;
            public string RoiOverride = null;
            public int MaxImages = 0;
            public int Bench = 0;
            public string BenchFile = null;
            /// <summary>离线桥接原型：同极性桥接允许的最大网格距离；-1 沿用插件无限连通分量桥接。</summary>
            public int BridgeRadius = -1;
            /// <summary>离线异极性配对约束：最大/最小 bbox 面积比上限（&lt;=0 不约束）。</summary>
            public double OppositeRatio = 0.0;
            /// <summary>离线异极性配对约束：bbox 交集/较大框面积下限（&lt;=0 不约束）。</summary>
            public double OppositeRecip = 0.0;
            /// <summary>离线抑制正光晕：正极性块自身掩码平均残差下限（&lt;=0 不约束）。</summary>
            public double LightMinMeanResidual = 0.0;
            /// <summary>离线抑制正光晕：正极性块自身掩码最大残差下限（&lt;=0 不约束）。</summary>
            public double LightMinPeakResidual = 0.0;
            /// <summary>离线抑制正光晕：仅抑制邻域含暗块的弱正块（网格半径，&lt;=0 不要求）。</summary>
            public int LightNearDarkRadius = 0;
            /// <summary>离线鞍部显著性约束：同极性合并允许的最大 prominence（高度单位，&lt;=0 不约束）。</summary>
            public double SaddleProminence = 0.0;
            /// <summary>离线 h-maxima 语义：低鞍部显著性块强制合并。</summary>
            public bool SaddleForce = false;
            /// <summary>离线连通属性滤波：弱正块所在正连通分量至少邻接的暗块数。</summary>
            public int LightHaloDarkNeighbors = 0;
            /// <summary>离线原型：弱正块延迟到合并后删除，保留桥接连通性。</summary>
            public bool DeferLightDrop = false;
            /// <summary>离线原型：同极性桥接最小各向异性（0=不约束）。</summary>
            public double BridgeAnisotropy = 0.0;
            /// <summary>判定分数切点（模拟生产 DetectionScore）；NaN=不过滤。</summary>
            public double ScoreThreshold = double.NaN;
            /// <summary>高级检测参数覆盖（名称=值，多个以逗号/分号分隔）。</summary>
            public string AdvOverrides = null;
            /// <summary>参数扫描时跳过结果图写出以加速。</summary>
            public bool NoImages = false;
            /// <summary>候选特征探针诊断模式。</summary>
            public bool ProbeCandidates = false;
            /// <summary>综合明显度评分离线原型开关与参数（对比度主导 + 有界尺寸因子）。</summary>
            public bool ScoreComposite = false;
            public bool CompositeCheck = false;
            public bool SizeStabilityCheck = false;
            public double SizeMinFactor = 0.75;
            public double SizeMaxFactor = 1.35;
            public double SizeHalfArea = 2000.0;
            public double ScoreVSat = 10.0;
            public string SizeMode = "source-mass";
            public double SizeLocalFraction = 0.35;
            public int SizeLocalRadius = 48;
            public double SizeNoiseMultiple = 1.5;
            /// <summary>统一方向无关长线证据层离线原型开关与参数。</summary>
            public bool LinePrototype = false;
            public bool LineSelfCheck = false;
            public double LineZLow = 2.8;
            public double LineZGate = 8.55;
            public double LineMaxWidthWork = 2.2;
            public int LineMinLenWork = 16;
            public double LineMinCoherence = 0.35;
            public int LineGapMaxWork = 0;
            public double LineMinCoverage = 0.0;
            public double LineNfaEpsilon = 0.0;
            public double LineMinPeakNoiseRatio = 2.3;
            public double LineMinPeakGray = 2.0;
            /// <summary>层 A 全局/大尺度上下文校验开关与阈值。</summary>
            public bool ContextFilter = false;
            public double ContextScoreMax = 1.0;
            public int ContextRingWork = 18;
            public double ContextMinRingRatio = 0.0;
            public double ContextMinAbsPeak = 0.0;
            public double ContextMaxNfa = 0.0;
        }

        private sealed class GtBox
        {
            public int Col1;
            public int Row1;
            public int Col2;
            public int Row2;
        }

        private sealed class RegionInfo
        {
            public int Id;
            public int Row1;
            public int Col1;
            public int Row2;
            public int Col2;
            public int PeakRow;
            public int PeakCol;
            public double PeakHeight;
            public double SignedPeak;
            public bool Bright;
            public long AreaPx2;
            public int HillCells;
            public int BridgeCells;
            public bool MatchedGt;
            public double Score;
            public string Source = "";
            public double BaseScore;
            public double ContrastV;
            public double EffectiveV;
            public double EffectiveAreaPx2;
            public double SupportMaskAreaPx2;
            public double LocalStableAreaPx2;
            public double SizeFactor = 1.0;
            public double StructFactor = 1.0;
            public double PriorFactor = 1.0;
            /// <summary>源图核心几何（与插件主图绘制口径一致）：圆心与 HALCON 口径旋转矩形。</summary>
            public bool HasGeometry;
            public double CenterRow;
            public double CenterCol;
            public double RectRow;
            public double RectCol;
            public double RectPhi;
            public double RectLength1;
            public double RectLength2;
        }

        private sealed class EvalRecord
        {
            public string Group;
            public string File;
            public string Actual;
            public string Result;
            public int RoiCol0;
            public int RoiCol1;
            public int Width;
            public int Height;
            public int RegionCount;
            public int GtBoxCount;
            public int GtHitBoxes;
            public bool GtHitAny;
            public bool GtHitAll;
            public double MaxAbsHeight;
            public long AlgoMs;
            public double ClipRate;
            public string Note;
            public List<RegionInfo> Regions = new List<RegionInfo>();
        }

        /// <summary>离线原型对比的逐图逐算法记录。</summary>
        private sealed class CompareRecord
        {
            public string Group;
            public string File;
            public string Actual;
            public string Algo;
            public string Result;
            public int RegionCount;
            public int GtBoxCount;
            public int GtHitBoxes;
            public bool GtHitAny;
            public bool GtHitAll;
            public double MaxAbsHeight;
            public long TotalAreaPx2;
            public int TotalHillCells;
            public double MaskIoU;
            public double AutoLowOrTmin;
            public double MergeTauOrR;
            public int DefectPeaks;
            public int SurvivingGroups;
            public double DetectMs;
            public double ClipRate;
            public string Note;
            public List<RegionInfo> Regions = new List<RegionInfo>();
        }

        private sealed class CompareInput
        {
            public string Group;
            public string Actual;
            public string File;
            public List<GtBox> Boxes = new List<GtBox>();
        }

        private sealed class CountDiffLine
        {
            public int AbsDiff;
            public string Line;
        }

        private static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            EvalOptions opt;
            try
            {
                opt = ParseArgs(args);
            }
            catch (Exception ex)
            {
                Console.WriteLine("参数错误：" + ex.Message);
                return 1;
            }
            if (string.IsNullOrEmpty(opt.OutDir))
                opt.OutDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output");
            Directory.CreateDirectory(opt.OutDir);
            Directory.CreateDirectory(Path.Combine(opt.OutDir, "OK"));
            Directory.CreateDirectory(Path.Combine(opt.OutDir, "NG"));
            Directory.CreateDirectory(Path.Combine(opt.OutDir, "待检"));

            if (opt.CompositeCheck)
            {
                return RunCompositeScoreSelfCheck(opt);
            }
            if (opt.SizeStabilityCheck)
            {
                return RunSizeStabilityCheck(opt);
            }
            if (opt.LineSelfCheck)
            {
                return RunOrientedLineSelfCheck(opt);
            }
            if (opt.LinePrototype)
            {
                return RunOrientedLinePrototype(opt);
            }
            if (opt.ProbeCandidates)
            {
                return RunCandidateProbe(opt);
            }
            if (opt.HillRawSweep)
            {
                return RunHillRawSweep(opt);
            }
            if (opt.ScoreSweep)
            {
                return RunScoreSweep(opt);
            }
            if (opt.UnifiedSweep)
            {
                return RunUnifiedSweep(opt);
            }
            if (opt.UnifySweep)
            {
                return RunUnifySweep(opt);
            }
            if (opt.WeakSpotSweep)
            {
                return RunWeakSpotSweep(opt);
            }
            if (opt.Bench > 0)
            {
                RunBench(opt);
                return 0;
            }
            if (opt.Compare)
            {
                RunCompare(opt);
                return 0;
            }
            if (opt.ScoreCheck)
            {
                return RunScoreCheck(opt);
            }
            if (opt.ScoreCalibrate)
            {
                return RunScoreCalibration(opt);
            }
            if (opt.AreaCheck)
            {
                return RunAreaCheck(opt);
            }
            if (opt.StructureCheck)
            {
                return RunStructureOrientationSelfCheck();
            }
            if (opt.AdaptiveCheck)
            {
                int adaptiveFailures = RunAdaptiveSelfCheck();
                int mergeFailures = RunMergeIsolationCheck();
                int weakSpotFailures = RunWeakSpotThresholdCheck();
                int hillScoreFailures = RunHillScoreSelfCheck();
                int consolidationFailures = RunDefectConsolidationSelfCheck();
                int weakExtremumFailures = RunWeakExtremumSelfCheck();
                int autoBrightnessFailures = RunAutoBrightnessSelfCheck();
                int roiPrecheckFailures = RoiPrecheckCheck.Run();
                return (adaptiveFailures | mergeFailures | weakSpotFailures | hillScoreFailures | consolidationFailures | weakExtremumFailures | autoBrightnessFailures | roiPrecheckFailures) == 0 ? 0 : 1;
            }
            if (opt.WeakExtremumCheck)
            {
                return RunWeakExtremumSelfCheck();
            }
            if (opt.SortingCheck)
            {
                return RunSortingSelfCheck();
            }
            if (opt.EdgeCheck)
            {
                return RunEdgeSelfCheck();
            }
            if (opt.Phase0Probe)
            {
                return RunPhase0Probe(opt);
            }
            if (opt.Phase0EdgeStats)
            {
                return RunPhase0EdgeStats(opt);
            }
            if (opt.Phase1BoundaryProbe)
            {
                return RunPhase1BoundaryProbe(opt);
            }
            if (opt.MergeCheck)
            {
                return RunMergeOptimizeCheck(opt);
            }
            if (opt.WeakHysteresisCheck)
            {
                return RunWeakHysteresisCheck(opt);
            }
            if (opt.HillScoreCheck)
            {
                return RunHillScoreCheck(opt);
            }
            if (opt.OverlapCheck)
            {
                return RunOverlapCheck(opt);
            }
            Console.WriteLine("测试根目录: " + opt.Root);
            Console.WriteLine("输出目录: " + opt.OutDir);
            Console.WriteLine("参数: Tstd=" + opt.TStd.ToString("F3", CultureInfo.InvariantCulture)
                + " MinArea=" + opt.MinAreaPx2
                + " MaxGrid=" + opt.MaxGrid + " 预览宽=" + opt.PreviewWidth
                + " 高度图=" + opt.DumpHeight
                + " Gain=" + opt.Gain.ToString("F3", CultureInfo.InvariantCulture)
                + " Offset=" + opt.Offset.ToString("F1", CultureInfo.InvariantCulture)
                + " 灰度均值=" + FormatBrightnessOption(opt)
                + " 弱斑峰值阈值=" + opt.WeakSpotPeakThreshold.ToString("F2", CultureInfo.InvariantCulture));

            Stopwatch total = Stopwatch.StartNew();
            List<EvalRecord> records = new List<EvalRecord>();
            StreamWriter diagWriter = null;
            if (!string.IsNullOrEmpty(opt.WeakExtremumDiag))
            {
                diagWriter = new StreamWriter(opt.WeakExtremumDiag, false, new UTF8Encoding(false));
                diagWriter.AutoFlush = true;
                WeakExtremumValidator.DiagnosticWriter = diagWriter;
            }
            try
            {
                RunDataset(opt, records);
            }
            finally
            {
                if (diagWriter != null)
                {
                    WeakExtremumValidator.DiagnosticWriter = null;
                    WeakExtremumValidator.DiagnosticContext = null;
                    diagWriter.Dispose();
                }
            }
            double seconds = total.Elapsed.TotalSeconds;

            WriteResultsCsv(Path.Combine(opt.OutDir, "results.csv"), records);
            WriteRegionsCsv(Path.Combine(opt.OutDir, "regions.csv"), records);
            string summary = BuildSummary(opt, records, seconds);
            File.WriteAllText(Path.Combine(opt.OutDir, "summary.md"), summary, new UTF8Encoding(false));
            Console.WriteLine(summary);
            return 0;
        }

        private static int RunEdgeSelfCheck()
        {
            const int W = 640, H = 400;
            GrayHillDefectOptions hillOpt = new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 };
            int failures = 0;
            // 1) 均匀纹理+平滑照明渐变、无缺陷：四边均不应出现山丘
            byte[] clean = MakeCheckBackground(W, H, 0);
            int cleanRegions = RunCheckDetect(clean, W, H, hillOpt, 0, 0, 0, 0);
            bool ok = cleanRegions == 0;
            Console.WriteLine((ok ? "PASS " : "FAIL ") + "edge-clean-flat regions=" + cleanRegions);
            if (!ok) failures++;

            // 2) 缺陷贴 ROI 左/右/上/下边缘：均应检出山丘
            int[][] cases =
            {
                new[] { 0, 3, 160, 176 },        // 左边缘
                new[] { W - 4, W - 1, 160, 176 },// 右边缘
                new[] { 200, 216, 0, 3 },         // 上边缘
                new[] { 200, 216, H - 4, H - 1 }  // 下边缘
            };
            string[] names = { "left", "right", "top", "bottom" };
            for (int i = 0; i < cases.Length; i++)
            {
                byte[] img = MakeCheckBackground(W, H, i + 1);
                DrawCheckDefect(img, W, cases[i][0], cases[i][1], cases[i][2], cases[i][3], -28);
                int regions = RunCheckDetect(img, W, H, hillOpt, cases[i][0], cases[i][1], cases[i][2], cases[i][3]);
                bool hit = regions > 0;
                Console.WriteLine((hit ? "PASS " : "FAIL ") + "edge-defect-" + names[i] + " regions=" + regions);
                if (!hit) failures++;
            }
            // 3) 中心缺陷对照
            byte[] center = MakeCheckBackground(W, H, 9);
            DrawCheckDefect(center, W, 300, 316, 180, 196, -28);
            int centerRegions = RunCheckDetect(center, W, H, hillOpt, 300, 316, 180, 196);
            bool centerOk = centerRegions > 0;
            Console.WriteLine((centerOk ? "PASS " : "FAIL ") + "center-defect regions=" + centerRegions);
            if (!centerOk) failures++;
            return failures == 0 ? 0 : 1;
        }

        private static byte[] MakeCheckBackground(int w, int h, int seed)
        {
            byte[] img = new byte[w * h];
            Random rnd = new Random(1234 + seed);
            for (int y = 0; y < h; y++)
            {
                double rowBias = Math.Sin(y * 0.015) * 2.0;
                for (int x = 0; x < w; x++)
                {
                    double v = 150.0 + (x - w * 0.5) * 0.03 + rowBias + (rnd.NextDouble() - 0.5) * 3.0;
                    int iv = (int)Math.Round(v);
                    if (iv < 0) iv = 0; else if (iv > 255) iv = 255;
                    img[y * w + x] = (byte)iv;
                }
            }
            return img;
        }

        private static void DrawCheckDefect(byte[] img, int w, int x0, int x1, int y0, int y1, int delta)
        {
            int h = img.Length / w;
            if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0;
            if (x1 >= w) x1 = w - 1; if (y1 >= h) y1 = h - 1;
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    int v = img[y * w + x] + delta;
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    img[y * w + x] = (byte)v;
                }
            }
        }

        private static int RunCheckDetect(byte[] img, int w, int h, GrayHillDefectOptions hillOpt,
            int x0, int x1, int y0, int y1)
        {
            GrayRoiSource source = new GrayRoiSource
            {
                Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img
            };
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128, CancellationToken.None, GrayFeatureEnhancer.DefaultContrast);
            GrayHillDefectResult result = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
            return result == null ? 0 : result.RegionCount;
        }

        private static void RunBench(EvalOptions opt)
        {
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            string file = null;
            if (Directory.Exists(okDir))
            {
                foreach (string candidate in SortedFiles(okDir))
                {
                    if (IsImageFile(candidate)) { file = candidate; break; }
                }
            }
            if (file == null)
            {
                Console.WriteLine("BENCH 跳过：未找到正常图目录或图片: " + okDir);
                return;
            }
            if (!string.IsNullOrEmpty(opt.BenchFile))
            {
                if (File.Exists(opt.BenchFile)) file = opt.BenchFile;
                else
                {
                    Console.WriteLine("BENCH 跳过：指定文件不存在: " + opt.BenchFile);
                    return;
                }
            }
            int w, h;
            byte[] gray = LoadGray(file, out w, out h);
            int roiX0, roiX1;
            if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1)) { roiX0 = Math.Min(728, w - 1); roiX1 = Math.Min(2815, w - 1); }
            if (roiX0 < 0) roiX0 = 0;
            if (roiX1 >= w) roiX1 = w - 1;
            if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
            TryApplyRoiOverride(opt, w, h, ref roiX0, ref roiX1);
            int roiW = roiX1 - roiX0 + 1;
            byte[] crop = new byte[roiW * h];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
            if (Math.Abs(opt.Gain - 1.0) > 1e-9 || Math.Abs(opt.Offset) > 1e-9)
                ApplyBrightnessVariant(crop, opt.Gain, opt.Offset);
            GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = roiX0, Width = roiW, Height = h, GrayBytes = crop };
            double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
            {
                StandardThreshold = opt.TStd, MinAreaPx2 = opt.MinAreaPx2
            };
            // 分阶段计时使用生产默认高级参数（剖面通道 + 统一尺度空间标定值）
            AdvancedDetectionParams advanced = AdvancedDetectionParams.CreateDefault();
            GrayProfileChannelOptions profileOptions = advanced.CreateProfileChannelOptions();
            UnifiedScaleSpaceOptions unifiedOptions = advanced.CreateUnifiedScaleSpaceOptions();
            for (int i = 0; i < 3; i++)
            {
                GraySurfaceData d0 = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid, CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false,
                    opt.UseNoiseBrightness, opt.NoiseRef, opt.NoiseBand, profileOptions, weakPeak, unifiedOptions);
                GrayHillDefectResult h0 = GrayHillDefectAnalyzer.Detect(d0, hillOpt, CancellationToken.None);
                var ro0 = advanced.CreateRefineOptions();
                ro0.RoiBrightnessGray = d0.RoiBrightnessGray;
                ro0.ThresholdScale = d0.ThresholdScale;
                List<GrayRefinedDefectRegion> r0 = GrayDefectRefiner.Refine(d0, h0, source, ro0);
                GC.KeepAlive(d0); GC.KeepAlive(h0); GC.KeepAlive(r0);
            }
            int count = Math.Max(1, opt.Bench);
            double buildSum = 0, detectSum = 0, refineSum = 0;
            double totalSum = 0, totalMin = double.MaxValue;
            int candidates = 0;
            for (int i = 0; i < count; i++)
            {
                Stopwatch total = Stopwatch.StartNew();
                Stopwatch sw = Stopwatch.StartNew();
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid, CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false,
                    opt.UseNoiseBrightness, opt.NoiseRef, opt.NoiseBand, profileOptions, weakPeak, unifiedOptions);
                sw.Stop(); double bMs = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                GrayHillDefectResult res = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                sw.Stop(); double dMs = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                GrayDefectRefineOptions ro = advanced.CreateRefineOptions();
                ro.RoiBrightnessGray = data.RoiBrightnessGray;
                ro.ThresholdScale = data.ThresholdScale;
                List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, res, source, ro);
                sw.Stop(); double rMs = sw.Elapsed.TotalMilliseconds;
                total.Stop();
                buildSum += bMs; detectSum += dMs; refineSum += rMs;
                totalSum += total.Elapsed.TotalMilliseconds;
                candidates = refined == null ? 0 : refined.Count;
                if (total.Elapsed.TotalMilliseconds < totalMin) totalMin = total.Elapsed.TotalMilliseconds;
                GC.KeepAlive(data); GC.KeepAlive(res); GC.KeepAlive(refined);
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "BENCH {0}: n={1} buildAvg={2:F2}ms detectAvg={3:F2}ms refineAvg={4:F2}ms totalAvg={5:F2}ms totalMin={6:F2}ms candidates={7}",
                Path.GetFileName(file), count, buildSum / count, detectSum / count, refineSum / count,
                totalSum / count, totalMin, candidates));
        }

        private static string FormatBrightnessOption(EvalOptions opt)
        {
            if (opt.UseNoiseBrightness)
                return string.Format(CultureInfo.InvariantCulture, "噪声σ(ref={0:F3},band={1:F2})", opt.NoiseRef, opt.NoiseBand);
            return GrayAnomalyEnhancer.IsAutoRoiBrightnessGray(opt.Brightness)
                ? "自动" : opt.Brightness.ToString("F1", CultureInfo.InvariantCulture);
        }

        private static EvalOptions ParseArgs(string[] args)
        {
            EvalOptions opt = new EvalOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                switch (a)
                {
                    case "--root":
                        if (i + 1 < args.Length) opt.Root = args[++i];
                        break;
                    case "--out":
                        if (i + 1 < args.Length) opt.OutDir = args[++i];
                        break;
                    case "--tstd":
                        if (i + 1 < args.Length) opt.TStd = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--score":
                        if (i + 1 < args.Length) opt.ScoreThreshold = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--adv":
                        if (i + 1 < args.Length) opt.AdvOverrides = args[++i];
                        break;
                    case "--no-images":
                        opt.NoImages = true;
                        break;
                    case "--probe-candidates":
                        opt.ProbeCandidates = true;
                        break;
                    case "--score-composite":
                        opt.ScoreComposite = true;
                        break;
                    case "--composite-check":
                        opt.CompositeCheck = true;
                        break;
                    case "--size-stability-check":
                        opt.SizeStabilityCheck = true;
                        break;
                    case "--size-min-factor":
                        if (i + 1 < args.Length) opt.SizeMinFactor = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--size-max-factor":
                        if (i + 1 < args.Length) opt.SizeMaxFactor = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--size-half-area":
                        if (i + 1 < args.Length) opt.SizeHalfArea = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--score-vsat":
                        if (i + 1 < args.Length) opt.ScoreVSat = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--size-mode":
                        if (i + 1 < args.Length) opt.SizeMode = args[++i];
                        break;
                    case "--size-local-fraction":
                        if (i + 1 < args.Length) opt.SizeLocalFraction = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--size-local-radius":
                        if (i + 1 < args.Length) opt.SizeLocalRadius = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--size-noise-multiple":
                        if (i + 1 < args.Length) opt.SizeNoiseMultiple = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-prototype":
                        opt.LinePrototype = true;
                        break;
                    case "--line-self-check":
                        opt.LineSelfCheck = true;
                        break;
                    case "--line-zlow":
                        if (i + 1 < args.Length) opt.LineZLow = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-zgate":
                        if (i + 1 < args.Length) opt.LineZGate = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-maxwidth":
                        if (i + 1 < args.Length) opt.LineMaxWidthWork = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-minlen":
                        if (i + 1 < args.Length) opt.LineMinLenWork = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-mincoh":
                        if (i + 1 < args.Length) opt.LineMinCoherence = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-gap":
                        if (i + 1 < args.Length) opt.LineGapMaxWork = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-min-coverage":
                        if (i + 1 < args.Length) opt.LineMinCoverage = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-nfa":
                        if (i + 1 < args.Length) opt.LineNfaEpsilon = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-min-ratio":
                        if (i + 1 < args.Length) opt.LineMinPeakNoiseRatio = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--line-min-peak":
                        if (i + 1 < args.Length) opt.LineMinPeakGray = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--ctx-filter":
                        opt.ContextFilter = true;
                        break;
                    case "--ctx-score-max":
                        if (i + 1 < args.Length) opt.ContextScoreMax = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--ctx-ring-work":
                        if (i + 1 < args.Length) opt.ContextRingWork = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--ctx-min-ratio":
                        if (i + 1 < args.Length) opt.ContextMinRingRatio = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--ctx-min-peak":
                        if (i + 1 < args.Length) opt.ContextMinAbsPeak = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--ctx-max-nfa":
                        if (i + 1 < args.Length) opt.ContextMaxNfa = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--minarea":
                        if (i + 1 < args.Length) opt.MinAreaPx2 = long.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--maxgrid":
                        if (i + 1 < args.Length) opt.MaxGrid = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--gain":
                        if (i + 1 < args.Length) opt.Gain = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--offset":
                        if (i + 1 < args.Length) opt.Offset = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--brightness":
                        if (i + 1 >= args.Length)
                            throw new ArgumentException("--brightness 缺少参数值（19~255 或 auto）");
                        {
                            string bv = args[++i];
                            if (string.Equals(bv, "auto", StringComparison.OrdinalIgnoreCase))
                            {
                                opt.UseNoiseBrightness = false;
                                opt.Brightness = GrayAnomalyEnhancer.AutoRoiBrightnessGray;
                            }
                            else if (string.Equals(bv, "noise", StringComparison.OrdinalIgnoreCase))
                            {
                                opt.UseNoiseBrightness = true;
                                opt.Brightness = GrayAnomalyEnhancer.AutoRoiBrightnessGray;
                            }
                            else
                            {
                                opt.UseNoiseBrightness = false;
                                double parsedBrightness;
                                if (!double.TryParse(bv, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedBrightness)
                                    || double.IsNaN(parsedBrightness) || double.IsInfinity(parsedBrightness)
                                    || parsedBrightness < GrayAnomalyEnhancer.MinRoiBrightnessGray
                                    || parsedBrightness > GrayAnomalyEnhancer.MaxRoiBrightnessGray)
                                    throw new ArgumentException("--brightness 需为 19~255、auto 或 noise");
                                opt.Brightness = parsedBrightness;
                            }
                        }
                        break;
                    case "--noise-ref":
                        if (i + 1 >= args.Length)
                            throw new ArgumentException("--noise-ref 缺少参数值");
                        {
                            double parsedRef;
                            if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out parsedRef)
                                || double.IsNaN(parsedRef) || double.IsInfinity(parsedRef) || parsedRef <= 0)
                                throw new ArgumentException("--noise-ref 需为正有限数");
                            opt.NoiseRef = parsedRef;
                        }
                        break;
                    case "--noise-band":
                        if (i + 1 >= args.Length)
                            throw new ArgumentException("--noise-band 缺少参数值");
                        {
                            double parsedBand;
                            if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out parsedBand)
                                || double.IsNaN(parsedBand) || double.IsInfinity(parsedBand)
                                || parsedBand < 0 || parsedBand > 1)
                                throw new ArgumentException("--noise-band 需为 0~1");
                            opt.NoiseBand = parsedBand;
                        }
                        break;
                    case "--weakpeak":
                        if (i + 1 < args.Length) opt.WeakSpotPeakThreshold = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--preview-width":
                        if (i + 1 < args.Length) opt.PreviewWidth = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--only":
                        if (i + 1 < args.Length) opt.Only = args[++i];
                        break;
                    case "--roi":
                        if (i + 1 < args.Length) opt.RoiOverride = args[++i];
                        break;
                    case "--max-images":
                        if (i + 1 < args.Length) opt.MaxImages = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--bench":
                        if (i + 1 < args.Length) opt.Bench = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--bench-file":
                        if (i + 1 < args.Length) opt.BenchFile = args[++i];
                        break;
                    case "--bridge-radius":
                        if (i + 1 < args.Length) opt.BridgeRadius = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--opposite-ratio":
                        if (i + 1 < args.Length) opt.OppositeRatio = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--opposite-recip":
                        if (i + 1 < args.Length) opt.OppositeRecip = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--light-min-mean":
                        if (i + 1 < args.Length) opt.LightMinMeanResidual = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--light-min-peak":
                        if (i + 1 < args.Length) opt.LightMinPeakResidual = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--light-near-dark":
                        if (i + 1 < args.Length) opt.LightNearDarkRadius = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--saddle-prominence":
                        if (i + 1 < args.Length) opt.SaddleProminence = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--saddle-force":
                        opt.SaddleForce = true;
                        break;
                    case "--light-halo-dark":
                        if (i + 1 < args.Length) opt.LightHaloDarkNeighbors = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--defer-light-drop":
                        opt.DeferLightDrop = true;
                        break;
                    case "--bridge-aniso":
                        if (i + 1 < args.Length) opt.BridgeAnisotropy = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--dump-height":
                        opt.DumpHeight = true;
                        break;
                    case "--edge-check":
                        opt.EdgeCheck = true;
                        break;
                    case "--phase0-probe":
                        opt.Phase0Probe = true;
                        break;
                    case "--phase0-edge-stats":
                        opt.Phase0EdgeStats = true;
                        break;
                    case "--phase1-boundary-probe":
                        opt.Phase1BoundaryProbe = true;
                        break;
                    case "--compare":
                        opt.Compare = true;
                        break;
                    case "--compare-images":
                        opt.CompareImages = true;
                        break;
                    case "--adaptive-check":
                        opt.AdaptiveCheck = true;
                        break;
                    case "--weakspot-sweep":
                        opt.WeakSpotSweep = true;
                        break;
                    case "--unify-sweep":
                        opt.UnifySweep = true;
                        break;
                    case "--unified-sweep":
                        opt.UnifiedSweep = true;
                        break;
                    case "--score-sweep":
                        opt.ScoreSweep = true;
                        break;
                    case "--hill-raw-sweep":
                        opt.HillRawSweep = true;
                        break;
                    case "--merge-check":
                        opt.MergeCheck = true;
                        break;
                    case "--weak-hysteresis-check":
                        opt.WeakHysteresisCheck = true;
                        break;
                    case "--weak-low":
                        if (i + 1 < args.Length) opt.WeakLowRatio = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--weak-sweep":
                        opt.WeakSweep = true;
                        break;
                    case "--weak-images":
                        opt.WeakImages = true;
                        break;
                    case "--hill-score-check":
                        opt.HillScoreCheck = true;
                        break;
                    case "--score-check":
                        opt.ScoreCheck = true;
                        break;
                    case "--score-calibrate":
                        opt.ScoreCalibrate = true;
                        break;
                    case "--area-check":
                        opt.AreaCheck = true;
                        break;
                    case "--calib-sort-dir":
                        if (i + 1 < args.Length) opt.CalibSortDir = args[++i];
                        break;
                    case "--structure-check":
                        opt.StructureCheck = true;
                        break;
                    case "--overlap-check":
                        opt.OverlapCheck = true;
                        break;
                    case "--weak-extremum-check":
                        opt.WeakExtremumCheck = true;
                        break;
                    case "--weak-extremum":
                        if (i + 1 < args.Length)
                        {
                            string v = args[++i];
                            opt.WeakExtremumEnabled = !(v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
                        }
                        break;
                    case "--weak-extremum-diag":
                        if (i + 1 < args.Length) opt.WeakExtremumDiag = args[++i];
                        break;
                    case "--sorting-check":
                        opt.SortingCheck = true;
                        break;
                    case "--diag":
                        if (i + 1 < args.Length) opt.Diag = args[++i];
                        break;
                }
            }
            return opt;
        }

        /// <summary>按默认高级参数叠加命令行 --adv 覆盖（名称=值），用于参数敏感性评估。</summary>
        private static AdvancedDetectionParams BuildAdvancedParams(EvalOptions opt)
        {
            AdvancedDetectionParams advanced = AdvancedDetectionParams.CreateDefault();
            advanced.HillStandardThreshold = opt.TStd;
            advanced.NoiseReferenceSigma = opt.NoiseRef;
            advanced.WeakSpotPeakThreshold = opt.WeakSpotPeakThreshold;
            if (!string.IsNullOrWhiteSpace(opt.AdvOverrides))
            {
                foreach (string pair in opt.AdvOverrides.Split(new char[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0) throw new ArgumentException("--adv 项需为 名称=值: " + pair);
                    string name = pair.Substring(0, eq).Trim();
                    double value;
                    if (!double.TryParse(pair.Substring(eq + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                        throw new ArgumentException("--adv 数值无效: " + pair);
                    PropertyInfo prop = typeof(AdvancedDetectionParams).GetProperty(name,
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (prop == null || !prop.CanWrite || prop.PropertyType != typeof(double))
                        throw new ArgumentException("--adv 未知参数: " + name);
                    prop.SetValue(advanced, value, null);
                }
            }
            advanced.Normalize();
            return advanced;
        }

        /// <summary>四坐标 ROI 覆盖：格式 r0,c0,r1,c1（行/列闭区间）；两坐标格式沿用 c0,c1 全高兼容。</summary>
        private static bool TryApplyRoiRectOverride(EvalOptions opt, int width, int height,
            ref int roiX0, ref int roiX1, ref int roiY0, ref int roiY1)
        {
            if (opt == null || string.IsNullOrWhiteSpace(opt.RoiOverride)) return false;
            string[] parts = opt.RoiOverride.Split(',', ';', 'x');
            if (parts.Length < 4)
                return TryApplyRoiOverride(opt, width, height, ref roiX0, ref roiX1);
            int r0 = int.Parse(parts[0].Trim(), CultureInfo.InvariantCulture);
            int c0 = int.Parse(parts[1].Trim(), CultureInfo.InvariantCulture);
            int r1 = int.Parse(parts[2].Trim(), CultureInfo.InvariantCulture);
            int c1 = int.Parse(parts[3].Trim(), CultureInfo.InvariantCulture);
            if (r0 > r1) { int t = r0; r0 = r1; r1 = t; }
            if (c0 > c1) { int t = c0; c0 = c1; c1 = t; }
            if (r0 < 0) r0 = 0;
            if (c0 < 0) c0 = 0;
            if (r1 >= height) r1 = height - 1;
            if (c1 >= width) c1 = width - 1;
            if (r1 <= r0 || c1 <= c0) return false;
            roiY0 = r0; roiY1 = r1; roiX0 = c0; roiX1 = c1;
            return true;
        }

        private static bool TryApplyRoiOverride(EvalOptions opt, int width, int height, ref int roiX0, ref int roiX1)
        {
            if (opt == null || string.IsNullOrWhiteSpace(opt.RoiOverride)) return false;
            string[] parts = opt.RoiOverride.Split(',', ';', 'x');
            if (parts.Length < 2) return false;
            int c0 = int.Parse(parts[0].Trim(), CultureInfo.InvariantCulture);
            int r0 = parts.Length >= 4 ? int.Parse(parts[1].Trim(), CultureInfo.InvariantCulture) : 0;
            int c1 = parts.Length >= 4 ? int.Parse(parts[2].Trim(), CultureInfo.InvariantCulture) : int.Parse(parts[1].Trim(), CultureInfo.InvariantCulture);
            int r1 = parts.Length >= 4 ? int.Parse(parts[3].Trim(), CultureInfo.InvariantCulture) : height - 1;
            if (r0 != 0 || r1 != height - 1)
                Console.WriteLine("警告: --roi 行范围当前仅支持全高，已忽略行坐标 row0=" + r0 + " row1=" + r1);
            if (c0 < 0) c0 = 0;
            if (c1 >= width) c1 = width - 1;
            if (c1 <= c0) return false;
            roiX0 = c0;
            roiX1 = c1;
            return true;
        }

        private static string[] SortedFiles(string dir)
        {
            string[] files = Directory.GetFiles(dir);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            return files;
        }

        private static bool IsImageFile(string file)
        {
            string ext = Path.GetExtension(file);
            return string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".tif", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".tiff", StringComparison.OrdinalIgnoreCase);
        }

        private static void RunDataset(EvalOptions opt, List<EvalRecord> records)
        {
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            if (Directory.Exists(okDir))
            {
                foreach (string file in SortedFiles(okDir))
                {
                    if (!IsImageFile(file)) continue;
                    if (opt.MaxImages > 0 && records.Count >= opt.MaxImages) return;
                    ProcessImage(opt, "OK", "OK", file, new List<GtBox>(), records);
                }
            }
            string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            foreach (string folder in defectFolders)
            {
                string dir = Path.Combine(opt.Root, folder);
                if (!Directory.Exists(dir)) continue;
                string origDir = null;
                string annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (name.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (name.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                if (origDir == null && annDir != null)
                {
                    origDir = dir;
                    Console.WriteLine("警告: 仅发现人为标注目录，按目录根原图+人为标注处理: " + dir);
                }
                if (origDir == null) origDir = dir;
                else if (annDir == null && !string.Equals(origDir, dir, StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine("警告: 存在原图子目录但缺少人为标注目录: " + dir);
                bool hasAnnotation = annDir != null;
                foreach (string file in SortedFiles(origDir))
                {
                    if (!IsImageFile(file)) continue;
                    if (opt.MaxImages > 0 && records.Count >= opt.MaxImages) return;
                    string name = Path.GetFileName(file);
                    List<GtBox> boxes = new List<GtBox>();
                    if (hasAnnotation)
                    {
                        string annPath = Path.Combine(annDir, name);
                        if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                        else Console.WriteLine("警告: 缺少标注 " + annPath);
                    }
                    ProcessImage(opt, folder, "缺陷", file, boxes, records);
                }
            }
        }

        // ---------------- 判定参数自适应离线原型对比 ----------------

        private static void RunCompare(EvalOptions opt)
        {
            Console.WriteLine("对比模式测试根目录: " + opt.Root);
            Console.WriteLine("对比模式输出目录: " + opt.OutDir);
            Console.WriteLine("对比参数: Tstd=" + opt.TStd.ToString("F3", CultureInfo.InvariantCulture)
                + " MinArea=" + opt.MinAreaPx2
                + " MaxGrid=" + opt.MaxGrid
                + " 灰度均值=" + FormatBrightnessOption(opt));
            Stopwatch total = Stopwatch.StartNew();
            List<CompareRecord> records = new List<CompareRecord>();
            List<CompareInput> inputs = CollectCompareInputs(opt);
            int processedImages = 0;
            foreach (CompareInput input in inputs)
            {
                if (opt.MaxImages > 0 && processedImages >= opt.MaxImages) break;
                if (ProcessCompareImage(opt, input, records)) processedImages++;
            }
            double seconds = total.Elapsed.TotalSeconds;
            WriteCompareImagesCsv(Path.Combine(opt.OutDir, "compare_images.csv"), records);
            WriteCompareRegionsCsv(Path.Combine(opt.OutDir, "compare_regions.csv"), records);
            string summary = BuildCompareSummary(opt, records, seconds);
            File.WriteAllText(Path.Combine(opt.OutDir, "compare_summary.md"), summary, new UTF8Encoding(false));
            Console.WriteLine(summary);
        }

        private static List<CompareInput> CollectCompareInputs(EvalOptions opt)
        {
            List<CompareInput> list = new List<CompareInput>();
            string okDir = Path.Combine(opt.Root, "OK");
            if (!Directory.Exists(okDir)) okDir = Path.Combine(opt.Root, "正常图");
            if (Directory.Exists(okDir))
            {
                foreach (string file in SortedFiles(okDir))
                {
                    if (!IsImageFile(file)) continue;
                    list.Add(new CompareInput { Group = "OK", Actual = "OK", File = file });
                }
            }
            string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            foreach (string folder in defectFolders)
            {
                string dir = Path.Combine(opt.Root, folder);
                if (!Directory.Exists(dir)) continue;
                string origDir = null;
                string annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string name = Path.GetFileName(sub);
                    if (name.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (name.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                if (origDir == null && annDir != null)
                {
                    origDir = dir;
                    Console.WriteLine("警告: 仅发现人为标注目录，按目录根原图+人为标注处理: " + dir);
                }
                if (origDir == null) origDir = dir;
                else if (annDir == null && !string.Equals(origDir, dir, StringComparison.OrdinalIgnoreCase))
                    Console.WriteLine("警告: 存在原图子目录但缺少人为标注目录: " + dir);
                bool hasAnnotation = annDir != null;
                foreach (string file in SortedFiles(origDir))
                {
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    CompareInput input = new CompareInput { Group = folder, Actual = "缺陷", File = file };
                    if (hasAnnotation)
                    {
                        string annPath = Path.Combine(annDir, name);
                        if (File.Exists(annPath)) input.Boxes = ExtractRedBoxes(annPath);
                        else Console.WriteLine("警告: 缺少标注 " + annPath);
                    }
                    list.Add(input);
                }
            }
            return list;
        }

        private static bool ProcessCompareImage(EvalOptions opt, CompareInput input, List<CompareRecord> records)
        {
            string file = input.File;
            string name = Path.GetFileName(file);
            if (!string.IsNullOrEmpty(opt.Only)
                && input.Group.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0
                && name.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0)
                return false;

            int w, h;
            byte[] gray = LoadGray(file, out w, out h);
            int roiX0, roiX1;
            bool autoOk = DetectGrayStrip(gray, w, h, out roiX0, out roiX1);
            if (!autoOk)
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
            double clipRate = 0;
            if (Math.Abs(opt.Gain - 1.0) > 1e-9 || Math.Abs(opt.Offset) > 1e-9)
                clipRate = ApplyBrightnessVariant(crop, opt.Gain, opt.Offset);

            int origW = w, origH = h;
            GrayRoiSource source = new GrayRoiSource
            {
                Row0 = 0,
                Col0 = roiX0,
                Width = roiW,
                Height = h,
                GrayBytes = crop
            };
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness,
                weakSpotPeakThreshold: GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold));
            double maxAbs = MaxAbsDetectHeight(data);
            GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
            {
                StandardThreshold = opt.TStd,
                MinAreaPx2 = opt.MinAreaPx2
            };

            if (!compareWarmedUp)
            {
                // 首图预热三组算法，避免 JIT/首次分配污染计时对比
                GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                AdaptiveHillDiagnostics warmDiag;
                AdaptiveHillAnalyzer.DetectAutoHysteresis(data, opt.TStd, opt.MinAreaPx2, out warmDiag);
                AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, opt.TStd, opt.MinAreaPx2, out warmDiag);
                compareWarmedUp = true;
            }

            Stopwatch sw = Stopwatch.StartNew();
            GrayHillDefectResult baselineResult = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
            sw.Stop();
            double baselineMs = sw.Elapsed.TotalMilliseconds;

            Stopwatch adaptiveSw = Stopwatch.StartNew();
            AdaptiveHillDiagnostics autoDiag;
            GrayHillDefectResult autoResult = AdaptiveHillAnalyzer.DetectAutoHysteresis(
                data, opt.TStd, opt.MinAreaPx2, out autoDiag);
            adaptiveSw.Stop();
            double autoMs = adaptiveSw.Elapsed.TotalMilliseconds;

            adaptiveSw.Restart();
            AdaptiveHillDiagnostics maxTreeDiag;
            GrayHillDefectResult maxTreeResult = AdaptiveHillAnalyzer.DetectMaxTreePersistence(
                data, opt.TStd, opt.MinAreaPx2, out maxTreeDiag);
            adaptiveSw.Stop();
            double maxTreeMs = adaptiveSw.Elapsed.TotalMilliseconds;

            bool[] baselineMask;
            CompareRecord baseRec = EvaluateCompareResult(opt, data, input, "baseline", baselineResult,
                baselineResult.AdaptiveLowThreshold, 0, 0, 0, baselineMs, maxAbs, clipRate, null, origW, origH, roiX0, roiX1, autoOk,
                out baselineMask);
            records.Add(baseRec);

            bool[] tmpMask;
            CompareRecord autoRec = EvaluateCompareResult(opt, data, input, "auto_hyst", autoResult,
                autoDiag == null ? 0 : autoDiag.BackgroundLow, 0, 0, 0, autoMs, maxAbs, clipRate,
                baselineMask, origW, origH, roiX0, roiX1, autoOk, out tmpMask);
            records.Add(autoRec);

            CompareRecord maxTreeRec = EvaluateCompareResult(opt, data, input, "max_tree", maxTreeResult,
                maxTreeDiag == null ? 0 : maxTreeDiag.BackgroundLow,
                maxTreeDiag == null ? 0 : maxTreeDiag.MergeTau,
                maxTreeDiag == null ? 0 : maxTreeDiag.DefectPeakCount,
                maxTreeDiag == null ? 0 : maxTreeDiag.SurvivingGroupCount,
                maxTreeMs, maxAbs, clipRate, baselineMask, origW, origH, roiX0, roiX1, autoOk, out tmpMask);
            records.Add(maxTreeRec);

            Console.WriteLine("[" + baseRec.Result + "] " + input.Group + " / " + name
                + " regions base/auto/max=" + baseRec.RegionCount + "/" + autoRec.RegionCount + "/" + maxTreeRec.RegionCount
                + " maxH=" + maxAbs.ToString("F3", CultureInfo.InvariantCulture)
                + " low=" + (maxTreeDiag == null ? 0 : maxTreeDiag.BackgroundLow).ToString("F3", CultureInfo.InvariantCulture)
                + " tau=" + (maxTreeDiag == null ? 0 : maxTreeDiag.MergeTau).ToString("F3", CultureInfo.InvariantCulture)
                + " peaks=" + (maxTreeDiag == null ? 0 : maxTreeDiag.DefectPeakCount)
                + " groups=" + (maxTreeDiag == null ? 0 : maxTreeDiag.SurvivingGroupCount)
                + " ms=" + baselineMs.ToString("F2", CultureInfo.InvariantCulture)
                + "/" + autoMs.ToString("F2", CultureInfo.InvariantCulture)
                + "/" + maxTreeMs.ToString("F2", CultureInfo.InvariantCulture));
            return true;
        }

        private static CompareRecord EvaluateCompareResult(EvalOptions opt, GraySurfaceData data, CompareInput input,
            string algo, GrayHillDefectResult hill, double autoLowOrTmin, double mergeTauOrR,
            int defectPeaks, int survivingGroups, double detectMs, double maxAbs, double clipRate,
            bool[] baselineMask, int origW, int origH, int roiX0, int roiX1, bool autoOk,
            out bool[] mask)
        {
            List<RegionInfo> regions = BuildRegions(data, hill);
            int gtTotal = input.Boxes == null ? 0 : input.Boxes.Count;
            bool[] gtHit = new bool[gtTotal];
            int gtHitCount = 0;
            if (gtTotal > 0)
            {
                foreach (RegionInfo region in regions)
                {
                    for (int i = 0; i < gtTotal; i++)
                    {
                        if (gtHit[i]) continue;
                        if (Overlaps(region, input.Boxes[i]))
                        {
                            gtHit[i] = true;
                            region.MatchedGt = true;
                            gtHitCount++;
                        }
                    }
                }
            }
            bool gtHitAny = gtHitCount > 0;
            bool gtHitAll = gtTotal > 0 && gtHitCount == gtTotal;
            string result;
            string note = "";
            if (input.Actual == "OK")
            {
                result = regions.Count > 0 ? "待检" : "OK";
                if (regions.Count > 0) note = "OK图检出候选";
            }
            else
            {
                result = regions.Count > 0 ? "NG" : "OK";
                if (regions.Count == 0) note = "漏判";
                else if (gtTotal > 0 && !gtHitAny) note = "检出但未命中GT";
                else if (gtTotal > 0 && !gtHitAll) note = "部分GT未命中";
                else if (gtTotal == 0) note = "无标注矩形";
            }
            if (!autoOk) note = AppendNote(note, "ROI回退固定值");
            long totalArea = 0;
            int totalHill = 0;
            foreach (RegionInfo region in regions)
            {
                totalArea += region.AreaPx2;
                totalHill += region.HillCells;
            }
            mask = BuildMaskFromHill(hill, data);
            double iou = baselineMask == null ? 1.0 : ComputeMaskIoU(baselineMask, mask);
            CompareRecord rec = new CompareRecord
            {
                Group = input.Group,
                File = Path.GetFileName(input.File),
                Actual = input.Actual,
                Algo = algo,
                Result = result,
                RegionCount = regions.Count,
                GtBoxCount = gtTotal,
                GtHitBoxes = gtHitCount,
                GtHitAny = gtHitAny,
                GtHitAll = gtHitAll,
                MaxAbsHeight = maxAbs,
                TotalAreaPx2 = totalArea,
                TotalHillCells = totalHill,
                MaskIoU = iou,
                AutoLowOrTmin = autoLowOrTmin,
                MergeTauOrR = mergeTauOrR,
                DefectPeaks = defectPeaks,
                SurvivingGroups = survivingGroups,
                DetectMs = detectMs,
                ClipRate = clipRate,
                Note = note,
                Regions = regions
            };
            if (opt.CompareImages)
            {
                string safeGroup = input.Group;
                foreach (char ch in Path.GetInvalidFileNameChars()) safeGroup = safeGroup.Replace(ch, '_');
                string outImg = Path.Combine(opt.OutDir, "compare_images", algo, result, safeGroup, Path.GetFileName(input.File));
                SaveAnnotated(input.File, outImg, opt.PreviewWidth, origW, origH, roiX0, roiX1, regions);
            }
            return rec;
        }

        private static bool[] BuildMaskFromHill(GrayHillDefectResult hill, GraySurfaceData data)
        {
            int gw = data == null ? 0 : data.GridWidth;
            int gh = data == null ? 0 : data.GridHeight;
            bool[] mask = new bool[Math.Max(0, gw * gh)];
            if (hill == null || hill.Labels == null || gw <= 0 || gh <= 0) return mask;
            int rows = Math.Min(gh, hill.Labels.GetLength(0));
            int cols = Math.Min(gw, hill.Labels.GetLength(1));
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                    mask[r * gw + c] = hill.Labels[r, c] > 0;
            }
            return mask;
        }

        private static double ComputeMaskIoU(bool[] baseline, bool[] current)
        {
            if (baseline == null || current == null) return 0;
            int len = Math.Min(baseline.Length, current.Length);
            int inter = 0;
            int union = 0;
            for (int i = 0; i < len; i++)
            {
                if (baseline[i] || current[i]) union++;
                if (baseline[i] && current[i]) inter++;
            }
            if (union == 0) return 1.0;
            return (double)inter / union;
        }

        private static void WriteCompareImagesCsv(string path, List<CompareRecord> records)
        {
            using (StreamWriter sw = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                sw.WriteLine("group,file,actual,algo,result,regionCount,gtBoxCount,gtHitBoxes,gtHitAny,gtHitAll,maxAbsHeight,totalAreaPx2,totalHillCells,maskIoU,autoLowOrTmin,mergeTauOrR,defectPeaks,survivingGroups,detectMs,clipRate,note");
                foreach (CompareRecord r in records)
                {
                    sw.WriteLine(string.Join(",", new string[]
                    {
                        Csv(r.Group), Csv(r.File), r.Actual, r.Algo, r.Result,
                        r.RegionCount.ToString(CultureInfo.InvariantCulture),
                        r.GtBoxCount.ToString(CultureInfo.InvariantCulture),
                        r.GtHitBoxes.ToString(CultureInfo.InvariantCulture),
                        r.GtHitAny ? "1" : "0",
                        r.GtHitAll ? "1" : "0",
                        r.MaxAbsHeight.ToString("F4", CultureInfo.InvariantCulture),
                        r.TotalAreaPx2.ToString(CultureInfo.InvariantCulture),
                        r.TotalHillCells.ToString(CultureInfo.InvariantCulture),
                        r.MaskIoU.ToString("F4", CultureInfo.InvariantCulture),
                        r.AutoLowOrTmin.ToString("F4", CultureInfo.InvariantCulture),
                        r.MergeTauOrR.ToString("F4", CultureInfo.InvariantCulture),
                        r.DefectPeaks.ToString(CultureInfo.InvariantCulture),
                        r.SurvivingGroups.ToString(CultureInfo.InvariantCulture),
                        r.DetectMs.ToString("F3", CultureInfo.InvariantCulture),
                        r.ClipRate.ToString("F5", CultureInfo.InvariantCulture),
                        Csv(r.Note)
                    }));
                }
            }
        }

        private static void WriteCompareRegionsCsv(string path, List<CompareRecord> records)
        {
            using (StreamWriter sw = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                sw.WriteLine("group,file,algo,result,regionId,minCol,maxCol,minRow,maxRow,peakCol,peakRow,peakHeight,signedPeak,bright,areaPx2,hillCells,bridgeCells,matchedGt");
                foreach (CompareRecord rec in records)
                {
                    foreach (RegionInfo r in rec.Regions)
                    {
                        sw.WriteLine(string.Join(",", new string[]
                        {
                            Csv(rec.Group), Csv(rec.File), rec.Algo, rec.Result,
                            r.Id.ToString(CultureInfo.InvariantCulture),
                            r.Col1.ToString(CultureInfo.InvariantCulture),
                            r.Col2.ToString(CultureInfo.InvariantCulture),
                            r.Row1.ToString(CultureInfo.InvariantCulture),
                            r.Row2.ToString(CultureInfo.InvariantCulture),
                            r.PeakCol.ToString(CultureInfo.InvariantCulture),
                            r.PeakRow.ToString(CultureInfo.InvariantCulture),
                            r.PeakHeight.ToString("F4", CultureInfo.InvariantCulture),
                            r.SignedPeak.ToString("F4", CultureInfo.InvariantCulture),
                            r.Bright ? "1" : "0",
                            r.AreaPx2.ToString(CultureInfo.InvariantCulture),
                            r.HillCells.ToString(CultureInfo.InvariantCulture),
                            r.BridgeCells.ToString(CultureInfo.InvariantCulture),
                            r.MatchedGt ? "1" : "0"
                        }));
                    }
                }
            }
        }

        private static string BuildCompareSummary(EvalOptions opt, List<CompareRecord> records, double seconds)
        {
            string[] algos = { "baseline", "auto_hyst", "max_tree" };
            Dictionary<string, List<CompareRecord>> byAlgo = new Dictionary<string, List<CompareRecord>>();
            for (int i = 0; i < algos.Length; i++) byAlgo[algos[i]] = new List<CompareRecord>();
            foreach (CompareRecord r in records)
            {
                if (!byAlgo.ContainsKey(r.Algo)) byAlgo[r.Algo] = new List<CompareRecord>();
                byAlgo[r.Algo].Add(r);
            }
            int imageCount = 0;
            HashSet<string> fileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int gtBoxes = 0;
            double maxClipRate = 0;
            foreach (CompareRecord r in records)
            {
                fileSet.Add(r.Group + "/" + r.File);
                if (r.Algo == "baseline") gtBoxes += r.GtBoxCount;
                if (r.ClipRate > maxClipRate) maxClipRate = r.ClipRate;
            }
            imageCount = fileSet.Count;

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# 判定参数自适应离线原型对比");
            sb.AppendLine();
            sb.AppendLine("- 测试根目录: " + opt.Root);
            sb.AppendLine("- 图像总数: " + imageCount);
            sb.AppendLine("- 参数: Tstd=" + opt.TStd.ToString("F3", CultureInfo.InvariantCulture)
                + "，MaxGrid=" + opt.MaxGrid
                + "，MinArea=" + opt.MinAreaPx2);
            sb.AppendLine("- 亮度变体: Gain=" + opt.Gain.ToString("F3", CultureInfo.InvariantCulture)
                + "，Offset=" + opt.Offset.ToString("F1", CultureInfo.InvariantCulture)
                + "，灰度均值=" + FormatBrightnessOption(opt)
                + "，最大限幅占比=" + (maxClipRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%");
            sb.AppendLine("- 算法: `baseline`=插件当前自适应滞回实现（GrayHillDefectAnalyzer）；`auto_hyst`=离线原型自动背景噪声底滞回参考；`max_tree`=max-tree 0D 持续性（峰-鞍持续量自动归并 + 背景噪声底记号分水岭，无 Tmin/R）");
            sb.AppendLine("- 自动参数口径: 背景噪声底 = 有效非种子格 |h| 中值 + 3×1.4826×MAD（上限 0.85×Tstd）；max-tree 归并阈值 τ = 背景噪声底");
            sb.AppendLine("- 分类口径: OK 图有候选→待检；缺陷图有候选→NG；无候选→OK（缺陷图即漏判）");
            sb.AppendLine();
            sb.AppendLine("## 总览");
            sb.AppendLine();
            sb.AppendLine("| 算法 | OK 误检待检 | 缺陷检出 | 缺陷漏判 | 总候选数 | OK 候选数 | 缺陷候选数 | 平均候选/图 | 平均 mask IoU(对基线) | 平均检测耗时 ms |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|---|");
            foreach (string algo in algos)
            {
                List<CompareRecord> list = byAlgo[algo];
                int okActual = 0, okPending = 0, defectActual = 0, defectDetected = 0, defectMissed = 0;
                int totalRegions = 0, okRegions = 0, defectRegions = 0;
                double iouSum = 0, msSum = 0;
                foreach (CompareRecord r in list)
                {
                    totalRegions += r.RegionCount;
                    msSum += r.DetectMs;
                    iouSum += r.MaskIoU;
                    if (r.Actual == "OK")
                    {
                        okActual++;
                        okRegions += r.RegionCount;
                        if (r.Result == "待检") okPending++;
                    }
                    else
                    {
                        defectActual++;
                        defectRegions += r.RegionCount;
                        if (r.RegionCount > 0) defectDetected++;
                        else defectMissed++;
                    }
                }
                sb.AppendLine("| " + algo
                    + " | " + okPending + " / " + okActual
                    + " | " + defectDetected + " / " + defectActual
                    + " | " + defectMissed
                    + " | " + totalRegions
                    + " | " + okRegions
                    + " | " + defectRegions
                    + " | " + (list.Count > 0 ? ((double)totalRegions / list.Count).ToString("F2", CultureInfo.InvariantCulture) : "-")
                    + " | " + (list.Count > 0 ? (iouSum / list.Count).ToString("F3", CultureInfo.InvariantCulture) : "-")
                    + " | " + (list.Count > 0 ? (msSum / list.Count).ToString("F3", CultureInfo.InvariantCulture) : "-")
                    + " |");
            }
            sb.AppendLine();
            AppendHeightMarginSection(sb, byAlgo, algos);
            AppendGtSection(sb, byAlgo, algos, gtBoxes);
            sb.AppendLine("## 分组结果");
            sb.AppendLine();
            sb.AppendLine("| 算法 | 分组 | 总数 | OK | NG | 待检 |");
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (string algo in algos)
            {
                Dictionary<string, int[]> groupStats = new Dictionary<string, int[]>();
                foreach (CompareRecord r in byAlgo[algo])
                {
                    int[] s;
                    if (!groupStats.TryGetValue(r.Group, out s))
                    {
                        s = new int[4];
                        groupStats[r.Group] = s;
                    }
                    s[0]++;
                    if (r.Result == "OK") s[1]++;
                    else if (r.Result == "NG") s[2]++;
                    else s[3]++;
                }
                foreach (KeyValuePair<string, int[]> kv in groupStats)
                {
                    sb.AppendLine("| " + algo + " | " + kv.Key + " | " + kv.Value[0] + " | " + kv.Value[1]
                        + " | " + kv.Value[2] + " | " + kv.Value[3] + " |");
                }
            }
            sb.AppendLine();
            sb.AppendLine("## 漏判清单");
            sb.AppendLine();
            foreach (string algo in algos)
            {
                List<string> missed = new List<string>();
                foreach (CompareRecord r in byAlgo[algo])
                {
                    if (r.Actual != "OK" && r.RegionCount == 0) missed.Add(r.Group + "/" + r.File);
                }
                sb.AppendLine("- " + algo + ": " + (missed.Count == 0 ? "无" : string.Join("；", missed)));
            }
            sb.AppendLine();
            sb.AppendLine("## OK 图误检待检清单");
            sb.AppendLine();
            foreach (string algo in algos)
            {
                List<string> okPending = new List<string>();
                foreach (CompareRecord r in byAlgo[algo])
                {
                    if (r.Actual == "OK" && r.Result == "待检") okPending.Add(r.File);
                }
                sb.AppendLine("- " + algo + ": " + (okPending.Count == 0 ? "无" : string.Join("；", okPending)));
            }
            sb.AppendLine();

            // 与基线逐图结果/候选数差异
            Dictionary<string, CompareRecord> baseByKey = new Dictionary<string, CompareRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (CompareRecord r in byAlgo["baseline"])
                baseByKey[r.Group + "/" + r.File] = r;
            sb.AppendLine("## 与基线差异");
            sb.AppendLine();
            foreach (string algo in new string[] { "auto_hyst", "max_tree" })
            {
                List<string> resultDiffs = new List<string>();
                List<CountDiffLine> countDiffs = new List<CountDiffLine>();
                int countDiffImages = 0;
                long countAbsDiff = 0;
                foreach (CompareRecord r in byAlgo[algo])
                {
                    CompareRecord b;
                    if (!baseByKey.TryGetValue(r.Group + "/" + r.File, out b)) continue;
                    if (r.Result != b.Result) resultDiffs.Add(r.Group + "/" + r.File + ":" + b.Result + "->" + r.Result);
                    if (r.RegionCount != b.RegionCount)
                    {
                        int diff = Math.Abs(r.RegionCount - b.RegionCount);
                        countDiffImages++;
                        countAbsDiff += diff;
                        countDiffs.Add(new CountDiffLine
                        {
                            AbsDiff = diff,
                            Line = diff + "|" + r.Group + "/" + r.File
                                + "|基线=" + b.RegionCount + "|" + algo + "=" + r.RegionCount
                        });
                    }
                }
                sb.AppendLine("- " + algo + ": 逐图分类结果差异 " + resultDiffs.Count + " 张"
                    + (resultDiffs.Count > 0 ? "（" + string.Join("；", resultDiffs) + "）" : "")
                    + "；候选数不同 " + countDiffImages + " 张，绝对差合计 " + countAbsDiff);
                countDiffs.Sort((x, y) =>
                {
                    int cmp = y.AbsDiff.CompareTo(x.AbsDiff);
                    return cmp != 0 ? cmp : string.CompareOrdinal(x.Line, y.Line);
                });
                int shown = 0;
                foreach (CountDiffLine item in countDiffs)
                {
                    if (shown >= 8) break;
                    sb.AppendLine("  - " + item.Line);
                    shown++;
                }
                sb.AppendLine("  平均总候选面积(px²): 基线=" + AvgTotalArea(byAlgo["baseline"]).ToString("F1", CultureInfo.InvariantCulture)
                    + "，" + algo + "=" + AvgTotalArea(byAlgo[algo]).ToString("F1", CultureInfo.InvariantCulture)
                    + "；平均总候选格数: 基线=" + AvgTotalHill(byAlgo["baseline"]).ToString("F1", CultureInfo.InvariantCulture)
                    + "，" + algo + "=" + AvgTotalHill(byAlgo[algo]).ToString("F1", CultureInfo.InvariantCulture));
            }
            sb.AppendLine();
            sb.AppendLine("## 自动参数统计");
            sb.AppendLine();
            sb.AppendLine("| 指标 | 最小 | 中位 | 最大 |");
            sb.AppendLine("|---|---|---|---|");
            List<double> lowValues = new List<double>();
            foreach (CompareRecord r in byAlgo["auto_hyst"]) lowValues.Add(r.AutoLowOrTmin);
            AppendStatRow(sb, "背景噪声底 autoLow", lowValues);
            List<double> tauValues = new List<double>();
            foreach (CompareRecord r in byAlgo["max_tree"]) tauValues.Add(r.MergeTauOrR);
            AppendStatRow(sb, "max-tree 归并阈值 tau", tauValues);
            List<double> peakValues = new List<double>();
            List<double> groupValues = new List<double>();
            foreach (CompareRecord r in byAlgo["max_tree"])
            {
                peakValues.Add(r.DefectPeaks);
                groupValues.Add(r.SurvivingGroups);
            }
            AppendStatRow(sb, "max-tree 种子峰数/图", peakValues);
            AppendStatRow(sb, "max-tree 保留峰组数/图", groupValues);
            sb.AppendLine();
            if (gtBoxes == 0)
                sb.AppendLine("注: 当前测试集未提供标注矩形（gtBoxCount=0），GT 命中对比为 N/A（见“GT 命中对比”），对比以分组检出、候选几何与高度余量统计为准。");
            sb.AppendLine("- 评测总耗时: " + seconds.ToString("F1", CultureInfo.InvariantCulture) + " s");
            sb.AppendLine("- 明细见 compare_images.csv / compare_regions.csv。");
            return sb.ToString();
        }

        private static void AppendHeightMarginSection(StringBuilder sb,
            Dictionary<string, List<CompareRecord>> byAlgo, string[] algos)
        {
            sb.AppendLine("## 判定高度余量");
            sb.AppendLine();
            double okMax = -1;
            string okMaxFile = "-";
            double defMin = double.MaxValue;
            string defMinFile = "-";
            foreach (CompareRecord r in byAlgo["baseline"])
            {
                if (r.Actual == "OK")
                {
                    if (r.MaxAbsHeight > okMax) { okMax = r.MaxAbsHeight; okMaxFile = r.File; }
                }
                else
                {
                    if (r.MaxAbsHeight < defMin) { defMin = r.MaxAbsHeight; defMinFile = r.File; }
                }
            }
            if (okMax < 0) okMax = 0;
            if (defMin == double.MaxValue) defMin = 0;
            sb.AppendLine("- 高度场数据级（三算法共用，MaxAbsHeight=max|h|）: OK 图最高 " + HeightText(okMax)
                + "（" + okMaxFile + "）；缺陷图最低 " + HeightText(defMin)
                + "（" + defMinFile + "）；差值(缺陷最低-OK最高)=" + HeightText(defMin - okMax)
                + "。差值≤0 表示存在 OK 图峰值达到/超过标准阈值，单靠标准阈值无法消除全部误检源。");
            sb.AppendLine();
            sb.AppendLine("| 算法 | OK 未检出图最高 maxH | OK 检出图最高 maxH | 缺陷检出图最低 maxH | 缺陷漏判图最高 maxH |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (string algo in algos)
            {
                double? okClean = null;
                double? okDetected = null;
                double? defectDetected = null;
                double? defectMissed = null;
                foreach (CompareRecord r in byAlgo[algo])
                {
                    if (r.Actual == "OK")
                    {
                        if (r.Result == "OK")
                        {
                            if (!okClean.HasValue || r.MaxAbsHeight > okClean.Value) okClean = r.MaxAbsHeight;
                        }
                        else
                        {
                            if (!okDetected.HasValue || r.MaxAbsHeight > okDetected.Value) okDetected = r.MaxAbsHeight;
                        }
                    }
                    else
                    {
                        if (r.RegionCount > 0)
                        {
                            if (!defectDetected.HasValue || r.MaxAbsHeight < defectDetected.Value) defectDetected = r.MaxAbsHeight;
                        }
                        else
                        {
                            if (!defectMissed.HasValue || r.MaxAbsHeight > defectMissed.Value) defectMissed = r.MaxAbsHeight;
                        }
                    }
                }
                sb.AppendLine("| " + algo + " | " + HeightText(okClean) + " | " + HeightText(okDetected)
                    + " | " + HeightText(defectDetected) + " | " + HeightText(defectMissed) + " |");
            }
            sb.AppendLine();
        }

        private static void AppendGtSection(StringBuilder sb,
            Dictionary<string, List<CompareRecord>> byAlgo, string[] algos, int gtBoxes)
        {
            sb.AppendLine("## GT 命中对比");
            sb.AppendLine();
            if (gtBoxes == 0)
                sb.AppendLine("当前测试集未提供标注矩形（gtBoxCount=0），以下 GT 指标不适用（N/A）。");
            sb.AppendLine();
            sb.AppendLine("| 算法 | 标注框命中 | 命中率 | 缺陷图命中任一 | 缺陷图命中全部 | 检出但未命中GT |");
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (string algo in algos)
            {
                int boxTotal = 0;
                int boxHits = 0;
                int hitAny = 0;
                int hitAll = 0;
                int detectedNotGt = 0;
                foreach (CompareRecord r in byAlgo[algo])
                {
                    boxTotal += r.GtBoxCount;
                    boxHits += r.GtHitBoxes;
                    if (r.Actual != "OK" && r.RegionCount > 0)
                    {
                        if (r.GtHitAny) hitAny++;
                        if (r.GtHitAll) hitAll++;
                        if (r.GtBoxCount > 0 && !r.GtHitAny) detectedNotGt++;
                    }
                }
                string rate = boxTotal > 0
                    ? ((double)boxHits / boxTotal * 100).ToString("F2", CultureInfo.InvariantCulture) + "%"
                    : "N/A";
                sb.AppendLine("| " + algo + " | " + boxHits + " / " + boxTotal + " | " + rate
                    + " | " + (boxTotal > 0 ? hitAny.ToString(CultureInfo.InvariantCulture) : "N/A")
                    + " | " + (boxTotal > 0 ? hitAll.ToString(CultureInfo.InvariantCulture) : "N/A")
                    + " | " + (boxTotal > 0 ? detectedNotGt.ToString(CultureInfo.InvariantCulture) : "N/A") + " |");
            }
            sb.AppendLine();
        }

        private static string HeightText(double? value)
        {
            return value.HasValue ? value.Value.ToString("F4", CultureInfo.InvariantCulture) : "-";
        }

        private static double AvgTotalArea(List<CompareRecord> list)
        {
            if (list == null || list.Count == 0) return 0;
            double sum = 0;
            foreach (CompareRecord r in list) sum += r.TotalAreaPx2;
            return sum / list.Count;
        }

        private static double AvgTotalHill(List<CompareRecord> list)
        {
            if (list == null || list.Count == 0) return 0;
            double sum = 0;
            foreach (CompareRecord r in list) sum += r.TotalHillCells;
            return sum / list.Count;
        }

        private static void AppendStatRow(StringBuilder sb, string name, List<double> values)
        {
            if (values == null || values.Count == 0)
            {
                sb.AppendLine("| " + name + " | - | - | - |");
                return;
            }
            List<double> sorted = new List<double>(values);
            sorted.Sort();
            double median;
            int n = sorted.Count;
            if ((n & 1) == 1) median = sorted[n / 2];
            else median = (sorted[n / 2 - 1] + sorted[n / 2]) * 0.5;
            sb.AppendLine("| " + name
                + " | " + sorted[0].ToString("F4", CultureInfo.InvariantCulture)
                + " | " + median.ToString("F4", CultureInfo.InvariantCulture)
                + " | " + sorted[n - 1].ToString("F4", CultureInfo.InvariantCulture)
                + " |");
        }

        /// <summary>自适应原型与插件实现边界自检：空图、平场、单峰、屏蔽阻断、NaN、平顶、负极性、极小阈值。</summary>
        private static int RunAdaptiveSelfCheck()
        {
            int failures = 0;
            CheckAdaptiveCase("null-input", () =>
            {
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(null, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(null, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(null, 0.5);
                GrayHillDefectResult pZero = DetectPlugin(null, 0.0);
                return a.RegionCount == 0 && b.RegionCount == 0 && p.RegionCount == 0
                    && LowValid(p, 0.5) && LowValid(pZero, 0.0);
            }, ref failures);

            CheckAdaptiveCase("empty-grid", () =>
            {
                GraySurfaceData data = MakeSyntheticData(0, 0, null, null);
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 0 && b.RegionCount == 0 && p.RegionCount == 0 && LowValid(p, 0.5);
            }, ref failures);

            CheckAdaptiveCase("flat-zero", () =>
            {
                GraySurfaceData data = MakeSyntheticData(16, 16, null, null);
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 0 && b.RegionCount == 0 && p.RegionCount == 0 && LowValid(p, 0.5);
            }, ref failures);

            CheckAdaptiveCase("all-masked", () =>
            {
                bool[,] mask = new bool[4, 4];
                for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) mask[r, c] = true;
                GraySurfaceData data = MakeSyntheticData(4, 4, null, mask);
                AdaptiveHillDiagnostics d1;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 0 && p.RegionCount == 0 && LowValid(p, 0.5);
            }, ref failures);

            CheckAdaptiveCase("single-peak", () =>
            {
                float[,] h = new float[16, 16];
                h[8, 8] = 0.7f;
                GraySurfaceData data = MakeSyntheticData(16, 16, h, null);
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 1 && b.RegionCount == 1 && p.RegionCount == 1 && LowValid(p, 0.5)
                    && a.Regions[0].PeakRow == 8 && a.Regions[0].PeakCol == 8
                    && b.Regions[0].PeakRow == 8 && b.Regions[0].PeakCol == 8
                    && p.Regions[0].PeakRow == 8 && p.Regions[0].PeakCol == 8
                    && Math.Abs(a.Regions[0].PeakHeight - 0.7) < 1e-4
                    && Math.Abs(b.Regions[0].PeakHeight - 0.7) < 1e-4
                    && Math.Abs(p.Regions[0].PeakHeight - 0.7) < 1e-4;
            }, ref failures);

            CheckAdaptiveCase("masked-bridge", () =>
            {
                float[,] h = new float[9, 9];
                h[4, 1] = 0.7f;
                h[4, 2] = 0.35f;
                h[4, 3] = 0.6f;
                h[4, 4] = 0.35f;
                h[4, 5] = 0.7f;
                bool[,] mask = new bool[9, 9];
                mask[4, 3] = true;
                GraySurfaceData data = MakeSyntheticData(9, 9, h, mask);
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 2 && b.RegionCount == 2 && p.RegionCount == 2 && LowValid(p, 0.5)
                    && a.Labels[4, 3] == 0 && b.Labels[4, 3] == 0 && p.Labels[4, 3] == 0;
            }, ref failures);

            CheckAdaptiveCase("nan-block", () =>
            {
                float[,] h = new float[9, 9];
                h[4, 2] = 0.7f;
                h[4, 3] = 0.35f;
                h[4, 4] = float.NaN;
                h[4, 5] = 0.35f;
                h[4, 6] = 0.7f;
                GraySurfaceData data = MakeSyntheticData(9, 9, h, null);
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 2 && b.RegionCount == 2 && p.RegionCount == 2 && LowValid(p, 0.5)
                    && a.Labels[4, 4] == 0 && b.Labels[4, 4] == 0 && p.Labels[4, 4] == 0;
            }, ref failures);

            CheckAdaptiveCase("flat-top-plateau", () =>
            {
                float[,] h = new float[16, 16];
                h[8, 8] = 0.8f;
                h[8, 9] = 0.8f;
                GraySurfaceData data = MakeSyntheticData(16, 16, h, null);
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 1 && b.RegionCount == 1 && p.RegionCount == 1 && LowValid(p, 0.5)
                    && b.Regions[0].HillCells == 2 && p.Regions[0].HillCells == 2;
            }, ref failures);

            CheckAdaptiveCase("negative-polarity", () =>
            {
                float[,] h = new float[16, 16];
                h[8, 8] = -0.7f;
                GraySurfaceData data = MakeSyntheticData(16, 16, h, null);
                AdaptiveHillDiagnostics d1, d2;
                GrayHillDefectResult a = AdaptiveHillAnalyzer.DetectAutoHysteresis(data, 0.5, 0, out d1);
                GrayHillDefectResult b = AdaptiveHillAnalyzer.DetectMaxTreePersistence(data, 0.5, 0, out d2);
                GrayHillDefectResult p = DetectPlugin(data, 0.5);
                return a.RegionCount == 1 && b.RegionCount == 1 && p.RegionCount == 1 && LowValid(p, 0.5)
                    && Math.Abs(a.Regions[0].PeakHeight - 0.7) < 1e-4
                    && Math.Abs(b.Regions[0].PeakHeight - 0.7) < 1e-4
                    && Math.Abs(p.Regions[0].PeakHeight - 0.7) < 1e-4;
            }, ref failures);

            CheckAdaptiveCase("tiny-threshold", () =>
            {
                float[,] h = new float[16, 16];
                h[8, 8] = 0.9f;
                GraySurfaceData data = MakeSyntheticData(16, 16, h, null);
                GrayHillDefectResult p1 = DetectPlugin(data, 1e-4);
                GrayHillDefectResult p2 = DetectPlugin(data, 1e-6);
                GrayHillDefectResult p0 = DetectPlugin(data, 0.0);
                return LowValid(p1, 1e-4) && LowValid(p2, 1e-6) && LowValid(p0, 0.0)
                    && p1.RegionCount == 1 && p2.RegionCount == 1 && p0.RegionCount == 1;
            }, ref failures);

            return failures == 0 ? 0 : 1;
        }

        /// <summary>人工分拣归档自检：误判/漏判/错判目录、文件名保留、内容一致、覆盖、源文件保留、边界提示。</summary>
        private static int RunSortingSelfCheck()
        {
            string root = Path.Combine(Path.GetTempPath(), "FastDefectCoatSortingCheck_" + Guid.NewGuid().ToString("N"));
            int failures = 0;
            try
            {
                string sourceDir = Path.Combine(root, "source");
                Directory.CreateDirectory(sourceDir);
                string source = Path.Combine(sourceDir, "sample.jpg");
                byte[] payload = { 1, 2, 3, 4, 5, 6, 7, 8 };
                File.WriteAllBytes(source, payload);

                CheckSortingCase("misjudge-copy", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, root, SortingArchiveService.MisjudgeFolderName);
                    string expected = Path.GetFullPath(Path.Combine(root, "误判", "sample.jpg"));
                    return r.Success && File.Exists(expected)
                        && string.Equals(Path.GetFullPath(r.DestinationPath), expected, StringComparison.OrdinalIgnoreCase)
                        && BytesEqual(File.ReadAllBytes(expected), payload) && File.Exists(source);
                }, ref failures);

                CheckSortingCase("missed-copy", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, root, SortingArchiveService.MissedFolderName);
                    string expected = Path.GetFullPath(Path.Combine(root, "漏判", "sample.jpg"));
                    return r.Success && File.Exists(expected)
                        && BytesEqual(File.ReadAllBytes(expected), payload) && File.Exists(source);
                }, ref failures);

                CheckSortingCase("wrong-judge-copy", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, root, SortingArchiveService.WrongJudgeFolderName);
                    string expected = Path.GetFullPath(Path.Combine(root, "错判", "sample.jpg"));
                    return r.Success && File.Exists(expected)
                        && string.Equals(Path.GetFullPath(r.DestinationPath), expected, StringComparison.OrdinalIgnoreCase)
                        && BytesEqual(File.ReadAllBytes(expected), payload) && File.Exists(source);
                }, ref failures);

                CheckSortingCase("overwrite-existing", () =>
                {
                    string expected = Path.Combine(root, "误判", "sample.jpg");
                    File.WriteAllBytes(expected, new byte[] { 9, 9 });
                    SortingArchiveResult r = SortingArchiveService.Archive(source, root, SortingArchiveService.MisjudgeFolderName);
                    return r.Success && BytesEqual(File.ReadAllBytes(expected), payload);
                }, ref failures);

                CheckSortingCase("same-path-preserve", () =>
                {
                    string insideDir = Path.Combine(root, "误判");
                    Directory.CreateDirectory(insideDir);
                    string inside = Path.Combine(insideDir, "same.jpg");
                    File.WriteAllBytes(inside, payload);
                    SortingArchiveResult r = SortingArchiveService.Archive(inside, root, SortingArchiveService.MisjudgeFolderName);
                    return r.Success && File.Exists(inside) && BytesEqual(File.ReadAllBytes(inside), payload);
                }, ref failures);

                CheckSortingCase("missing-source", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(
                        Path.Combine(sourceDir, "not-exist.jpg"), root, SortingArchiveService.MisjudgeFolderName);
                    return !r.Success && !string.IsNullOrWhiteSpace(r.Message);
                }, ref failures);

                CheckSortingCase("empty-root", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, "", SortingArchiveService.MisjudgeFolderName);
                    return !r.Success && !string.IsNullOrWhiteSpace(r.Message);
                }, ref failures);

                CheckSortingCase("invalid-category", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, root, "其他");
                    return !r.Success && !string.IsNullOrWhiteSpace(r.Message);
                }, ref failures);

                CheckSortingCase("quoted-root-trim", () =>
                {
                    string quotedRoot = "\"" + root + "\"";
                    SortingArchiveResult r = SortingArchiveService.Archive(source, quotedRoot, SortingArchiveService.MissedFolderName);
                    return r.Success && File.Exists(Path.Combine(root, "漏判", "sample.jpg"));
                }, ref failures);

                CheckSortingCase("relative-root-rejected", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, "relative_root", SortingArchiveService.MisjudgeFolderName);
                    return !r.Success && !string.IsNullOrWhiteSpace(r.Message);
                }, ref failures);

                CheckSortingCase("invalid-char-root-rejected", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, root + "|bad", SortingArchiveService.MisjudgeFolderName);
                    return !r.Success && !string.IsNullOrWhiteSpace(r.Message);
                }, ref failures);

                CheckSortingCase("drive-relative-root-rejected", () =>
                {
                    SortingArchiveResult r = SortingArchiveService.Archive(source, "C:relative", SortingArchiveService.MissedFolderName);
                    return !r.Success && !string.IsNullOrWhiteSpace(r.Message);
                }, ref failures);

                CheckSortingCase("valid-root-multilevel-trailing-unc", () =>
                {
                    bool multiLevel = SortingArchiveService.IsValidRootPath(Path.Combine(root, "a", "b"));
                    bool trailing = SortingArchiveService.IsValidRootPath(root + Path.DirectorySeparatorChar);
                    bool unc = SortingArchiveService.IsValidRootPath(@"\\server\share\folder");
                    bool badUnc = SortingArchiveService.IsValidRootPath(@"\\server");
                    bool badName = SortingArchiveService.IsValidRootPath(root + Path.DirectorySeparatorChar + "bad|name");
                    return multiLevel && trailing && unc && !badUnc && !badName;
                }, ref failures);
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL sorting-exception exception=" + ex.Message);
                failures++;
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
            return failures == 0 ? 0 : 1;
        }

        private static void CheckSortingCase(string name, Func<bool> test, ref int failures)
        {
            bool ok;
            try
            {
                ok = test();
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL sorting-" + name + " exception=" + ex.Message);
                failures++;
                return;
            }
            Console.WriteLine((ok ? "PASS " : "FAIL ") + "sorting-" + name);
            if (!ok) failures++;
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        private static GrayHillDefectResult DetectPlugin(GraySurfaceData data, double standardThreshold)
        {
            return GrayHillDefectAnalyzer.Detect(data,
                new GrayHillDefectOptions { StandardThreshold = standardThreshold, MinAreaPx2 = 0 });
        }

        private static bool LowValid(GrayHillDefectResult result, double standardThreshold)
        {
            if (result == null) return false;
            double low = result.AdaptiveLowThreshold;
            if (standardThreshold > 0) return low > 0 && low < standardThreshold;
            return Math.Abs(low) <= 1e-12;
        }

        private static GrayRoiSource MakeAutoBrightnessSource(int w, int h, Func<int, int, byte> valueAt)
        {
            byte[] data = new byte[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    data[y * w + x] = valueAt(x, y);
            return new GrayRoiSource { Width = w, Height = h, GrayBytes = data };
        }

        /// <summary>自动灰度基准自检：回退门控、中位数取值、暗/亮自适应、屏蔽/NaN 跳过与指针模式。</summary>
        private static int RunAutoBrightnessSelfCheck()
        {
            double auto = GrayAnomalyEnhancer.AutoRoiBrightnessGray;
            int failures = 0;
            CheckAdaptiveCase("auto-brightness-uniform-black", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => 0), null, auto)
                    - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9, ref failures);
            CheckAdaptiveCase("auto-brightness-uniform-white", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => 255), null, auto)
                    - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9, ref failures);
            CheckAdaptiveCase("auto-brightness-dark-p75-fallback", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 5 : 10)), null, auto)
                    - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9, ref failures);
            CheckAdaptiveCase("auto-brightness-median-no-band", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 70 : 78)), null, auto)
                    - 74) < 1e-9, ref failures);
            CheckAdaptiveCase("auto-brightness-dark-adapts", () =>
            {
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(45 + (x % 10))), null, auto);
                return v >= 45 && v <= 55 && Math.Abs(v - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) > 1;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-bright-adapts", () =>
            {
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(180 + (x % 20))), null, auto);
                return v >= 180 && v <= 200;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-mask-excluded", () =>
            {
                List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 50, 99, 99) };
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 45 + (x % 20) : 180 + (x % 20))),
                    masks, auto);
                return v < 65;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-all-masked-fallback", () =>
            {
                List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 0, 99, 99) };
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x % 50)), masks, auto);
                return Math.Abs(v - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-float-nan-skipped", () =>
            {
                float[] data = new float[100 * 100];
                for (int y = 0; y < 100; y++)
                    for (int x = 0; x < 100; x++)
                        data[y * 100 + x] = x >= 50 ? float.NaN : (float)(45 + (x % 20));
                GrayRoiSource source = new GrayRoiSource { Width = 100, Height = 100, Gray = data };
                return GrayAnomalyEnhancer.ResolveRoiBrightnessGray(source, null, auto) < 65;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-pointer-mode", () =>
            {
                byte[] data = new byte[100 * 100];
                for (int y = 0; y < 100; y++)
                    for (int x = 0; x < 100; x++)
                        data[y * 100 + x] = (byte)(180 + (x % 20));
                GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
                try
                {
                    GrayRoiSource source = new GrayRoiSource
                    {
                        Width = 100, Height = 100, Stride = 100,
                        PixelPointer = handle.AddrOfPinnedObject(), PixelIsFloat = false
                    };
                    double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(source, null, auto);
                    return v >= 180 && v <= 200;
                }
                finally
                {
                    if (handle.IsAllocated) handle.Free();
                }
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-manual-preserved", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(180 + (x % 20))), null, 73) - 73) < 1e-9,
                ref failures);
            CheckAdaptiveCase("auto-brightness-median-65", () =>
            {
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 60 : 70)), null, auto);
                return Math.Abs(v - 65) < 1e-9;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-median-66", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 60 : 72)), null, auto)
                    - 66) < 1e-9, ref failures);
            CheckAdaptiveCase("auto-brightness-median-80", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 75 : 85)), null, auto)
                    - 80) < 1e-9, ref failures);
            CheckAdaptiveCase("auto-brightness-median-81", () =>
            {
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 76 : 86)), null, auto);
                return Math.Abs(v - 81) < 1e-9;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-p75-eq-15-passes", () =>
            {
                // p75==15 通过暗区门控，估计中位数 15 再被下限钳制到 19（不应回退 73）
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 25 ? 5 : 15)), null, auto);
                return Math.Abs(v - GrayAnomalyEnhancer.MinRoiBrightnessGray) < 1e-9;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-range-eq-6-passes", () =>
            {
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 62 : 68)), null, auto);
                return Math.Abs(v - 65) < 1e-9;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-range-lt-6-fallback", () =>
                Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 62 : 67)), null, auto)
                    - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9, ref failures);
            CheckAdaptiveCase("auto-brightness-tiny-roi", () =>
            {
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(4, 4, (x, y) => (byte)(45 + x * 5)), null, auto);
                return v >= 45 && v <= 60;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-pointer-stride", () =>
            {
                const int roiW = 60, roiH = 10, stride = 80;
                byte[] data = new byte[stride * roiH];
                for (int y = 0; y < roiH; y++)
                    for (int x = 0; x < roiW; x++)
                        data[y * stride + x] = (byte)(180 + (x % 20));
                GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
                try
                {
                    GrayRoiSource source = new GrayRoiSource
                    {
                        Width = roiW, Height = roiH, Stride = stride,
                        PixelPointer = handle.AddrOfPinnedObject(), PixelIsFloat = false
                    };
                    double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(source, null, auto);
                    return v >= 180 && v <= 200;
                }
                finally
                {
                    if (handle.IsAllocated) handle.Free();
                }
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-float-extreme-clamped", () =>
            {
                float[] data = new float[100 * 100];
                for (int y = 0; y < 100; y++)
                    for (int x = 0; x < 100; x++)
                        data[y * 100 + x] = x < 50 ? 190f : 1e30f;
                GrayRoiSource source = new GrayRoiSource { Width = 100, Height = 100, Gray = data };
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(source, null, auto);
                return v >= 190 && v <= 255;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-nonfinite-and-negative-manual", () =>
            {
                GrayRoiSource bright = MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(180 + (x % 20)));
                return Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(bright, null, -5)
                           - GrayAnomalyEnhancer.MinRoiBrightnessGray) < 1e-9
                    && Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(bright, null, double.NegativeInfinity)
                           - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9
                    && Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(bright, null, double.NaN)
                           - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9
                    && Math.Abs(GrayAnomalyEnhancer.ResolveRoiBrightnessGray(bright, null, double.PositiveInfinity)
                           - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9;
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-reason-and-surface-propagation", () =>
            {
                string reason;
                double v = GrayAnomalyEnhancer.ResolveRoiBrightnessGray(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(x < 50 ? 70 : 78)), null, auto, out reason);
                if (Math.Abs(v - 74) > 1e-9 || reason != "ROI中位数") return false;
                GraySurfaceData surface = GraySurfaceNormalizer.Build(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(180 + (x % 20))), null, 128,
                    default(System.Threading.CancellationToken), GrayFeatureEnhancer.DefaultContrast, auto, false, false);
                return surface != null && !surface.IsEmpty
                    && surface.RoiBrightnessGray >= 180 && surface.RoiBrightnessGray <= 200
                    && !string.IsNullOrEmpty(surface.RoiBrightnessGrayReason);
            }, ref failures);
            CheckAdaptiveCase("auto-brightness-refiner-thresholds-shared", () =>
            {
                GrayDefectRefineOptions options = new GrayDefectRefineOptions();
                return Math.Abs(options.DarkRoiBrightnessThreshold
                           - GrayAnomalyEnhancer.AutoBrightnessDarkRoiP75Min) < 1e-9
                    && Math.Abs(options.FlatRoiDynamicRangeThreshold
                           - GrayAnomalyEnhancer.AutoBrightnessFlatRangeMin) < 1e-9;
            }, ref failures);
            CheckAdaptiveCase("noise-brightness-uniform-black-fallback", () =>
            {
                double sigma, scale;
                string reason;
                double v = GrayAnomalyEnhancer.ResolveNoiseThresholdBrightness(
                    MakeAutoBrightnessSource(100, 100, (x, y) => 0), null,
                    GrayAnomalyEnhancer.DefaultRoiNoiseSigma, GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio,
                    out sigma, out scale, out reason);
                return Math.Abs(v - GrayAnomalyEnhancer.DefaultRoiBrightnessGray) < 1e-9
                    && Math.Abs(scale - 1.0) < 1e-9 && reason == "暗区/平坦回退73";
            }, ref failures);
            CheckAdaptiveCase("noise-brightness-pattern-adapts", () =>
            {
                double sigma, scale;
                string reason;
                double v = GrayAnomalyEnhancer.ResolveNoiseThresholdBrightness(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(((x + y) & 1) == 0 ? 180 : 190)), null,
                    GrayAnomalyEnhancer.DefaultRoiNoiseSigma, GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio,
                    out sigma, out scale, out reason);
                return v > 200 && sigma > 1 && scale > 3 && reason == "噪声σ缩放";
            }, ref failures);
            CheckAdaptiveCase("noise-brightness-pointer-parity", () =>
            {
                const int w = 100, h = 100, stride = 120;
                byte[] bytes = new byte[w * h];
                byte[] padded = new byte[stride * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        byte v = (byte)(((x + y) & 1) == 0 ? 180 : 190);
                        bytes[y * w + x] = v;
                        padded[y * stride + x] = v;
                    }
                GCHandle handle = GCHandle.Alloc(padded, GCHandleType.Pinned);
                try
                {
                    double sigmaBytes, scaleBytes, sigmaPtr, scalePtr;
                    string reasonBytes, reasonPtr;
                    GrayAnomalyEnhancer.ResolveNoiseThresholdBrightness(
                        new GrayRoiSource { Width = w, Height = h, GrayBytes = bytes }, null,
                        GrayAnomalyEnhancer.DefaultRoiNoiseSigma, GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio,
                        out sigmaBytes, out scaleBytes, out reasonBytes);
                    GrayAnomalyEnhancer.ResolveNoiseThresholdBrightness(
                        new GrayRoiSource
                        {
                            Width = w, Height = h, Stride = stride,
                            PixelPointer = handle.AddrOfPinnedObject(), PixelIsFloat = false
                        }, null,
                        GrayAnomalyEnhancer.DefaultRoiNoiseSigma, GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio,
                        out sigmaPtr, out scalePtr, out reasonPtr);
                    return Math.Abs(sigmaBytes - sigmaPtr) < 1e-9
                        && Math.Abs(scaleBytes - scalePtr) < 1e-9
                        && reasonBytes == reasonPtr && reasonBytes == "噪声σ缩放";
                }
                finally
                {
                    if (handle.IsAllocated) handle.Free();
                }
            }, ref failures);
            CheckAdaptiveCase("noise-brightness-build-propagation", () =>
            {
                GraySurfaceData surface = GraySurfaceNormalizer.Build(
                    MakeAutoBrightnessSource(100, 100, (x, y) => (byte)(((x + y) & 1) == 0 ? 180 : 190)),
                    null, 128, default(System.Threading.CancellationToken), GrayFeatureEnhancer.DefaultContrast,
                    GrayAnomalyEnhancer.AutoRoiBrightnessGray, false, false,
                    true, GrayAnomalyEnhancer.DefaultRoiNoiseSigma, GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio);
                return surface != null && !surface.IsEmpty
                    && surface.RoiBrightnessGray >= 180 && surface.RoiBrightnessGray <= 190
                    && surface.ThresholdScale > 3 && surface.RoiNoiseSigma > 1
                    && surface.ThresholdScaleReason == "噪声σ缩放";
            }, ref failures);
            return failures;
        }

        private static void CheckAdaptiveCase(string name, Func<bool> test, ref int failures)
        {
            bool ok;
            try
            {
                ok = test();
            }
            catch (Exception ex)
            {
                Console.WriteLine("FAIL adaptive-" + name + " exception=" + ex.Message);
                failures++;
                return;
            }
            Console.WriteLine((ok ? "PASS " : "FAIL ") + "adaptive-" + name);
            if (!ok) failures++;
        }

        private static GraySurfaceData MakeSyntheticData(int gw, int gh, float[,] heights, bool[,] masked)
        {
            float[,] h = heights ?? new float[gh, gw];
            return new GraySurfaceData
            {
                GridWidth = gw,
                GridHeight = gh,
                SourceWidth = gw,
                SourceHeight = gh,
                Heights = h,
                DetectHeights = h,
                Masked = masked ?? new bool[gh, gw]
            };
        }

        private static void ProcessImage(EvalOptions opt, string group, string actual, string file,
            List<GtBox> gtBoxes, List<EvalRecord> records)
        {
            string name = Path.GetFileName(file);
            if (!string.IsNullOrEmpty(opt.Only)
                && group.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0
                && name.IndexOf(opt.Only, StringComparison.OrdinalIgnoreCase) < 0)
                return;

            int w, h;
            byte[] gray = LoadGray(file, out w, out h);
            int roiX0, roiX1;
            bool autoOk = DetectGrayStrip(gray, w, h, out roiX0, out roiX1);
            if (!autoOk)
            {
                roiX0 = Math.Min(728, w - 1);
                roiX1 = Math.Min(2815, w - 1);
            }
            if (roiX0 < 0) roiX0 = 0;
            if (roiX1 >= w) roiX1 = w - 1;
            if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = w - 1; }
            int roiY0 = 0, roiY1 = h - 1;
            TryApplyRoiRectOverride(opt, w, h, ref roiX0, ref roiX1, ref roiY0, ref roiY1);
            int roiW = roiX1 - roiX0 + 1;
            int roiH = roiY1 - roiY0 + 1;
            byte[] crop = new byte[roiW * roiH];
            for (int y = 0; y < roiH; y++)
                Buffer.BlockCopy(gray, (roiY0 + y) * w + roiX0, crop, y * roiW, roiW);

            // 亮度变体：ROI 按原图确定后在 ROI 灰度上做仿射变换，保证 ROI 与标注坐标系完全对齐
            double clipRate = 0;
            if (Math.Abs(opt.Gain - 1.0) > 1e-9 || Math.Abs(opt.Offset) > 1e-9)
                clipRate = ApplyBrightnessVariant(crop, opt.Gain, opt.Offset);

            int origW = w, origH = h;
            Stopwatch sw = Stopwatch.StartNew();
            GrayRoiSource source = new GrayRoiSource
            {
                Row0 = roiY0,
                Col0 = roiX0,
                Width = roiW,
                Height = roiH,
                GrayBytes = crop
            };
            // noise 模式走生产插件的噪声σ阈值缩放路径（useNoiseThresholdScale=true）
            AdvancedDetectionParams advanced = BuildAdvancedParams(opt);
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false,
                opt.UseNoiseBrightness, advanced.NoiseReferenceSigma, opt.NoiseBand,
                advanced.CreateProfileChannelOptions(),
                GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    advanced.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold),
                advanced.CreateUnifiedScaleSpaceOptions());
            WeakExtremumValidator.DiagnosticContext = group + "/" + name;
            GrayHillDefectOptions hillOpt = GrayHillDetectionParams.BuildOptions(advanced);
            hillOpt.MinAreaPx2 = opt.MinAreaPx2;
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
                ? OfflineBridgeAnalyzer.Detect(data, hillOpt, CancellationToken.None, opt.BridgeRadius)
                : GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
            List<RegionInfo> regions = BuildRegions(data, hill);
            double resolvedBrightness = data != null && data.RoiBrightnessGray > 0
                ? data.RoiBrightnessGray
                : (opt.Brightness > 0
                    ? GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(opt.Brightness)
                    : GrayAnomalyEnhancer.DefaultRoiBrightnessGray);
            double thresholdScale = data != null && data.ThresholdScale > 0
                ? data.ThresholdScale
                : resolvedBrightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            regions = OfflineRefineRegions(data, hill, source, opt, resolvedBrightness, thresholdScale, advanced);
            if (opt.ScoreComposite)
                ApplyCompositeScore(regions, opt);
            if (!double.IsNaN(opt.ScoreThreshold))
            {
                double scoreCut = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(opt.ScoreThreshold);
                regions.RemoveAll(r => r == null || r.Score + 1e-9 < scoreCut);
            }
            if (opt.ContextFilter)
                ApplyGlobalContextFilter(data, regions, opt);
            double maxAbs = MaxAbsDetectHeight(data);
            sw.Stop();

            int gtTotal = gtBoxes == null ? 0 : gtBoxes.Count;
            bool[] gtHit = new bool[gtTotal];
            int gtHitCount = 0;
            if (gtTotal > 0)
            {
                foreach (RegionInfo region in regions)
                {
                    for (int i = 0; i < gtTotal; i++)
                    {
                        if (gtHit[i]) continue;
                        if (Overlaps(region, gtBoxes[i]))
                        {
                            gtHit[i] = true;
                            region.MatchedGt = true;
                            gtHitCount++;
                        }
                    }
                }
            }
            bool gtHitAny = gtHitCount > 0;
            bool gtHitAll = gtTotal > 0 && gtHitCount == gtTotal;

            string result;
            string note = "";
            if (actual == "OK")
            {
                result = regions.Count > 0 ? "待检" : "OK";
                if (regions.Count > 0) note = "OK图检出候选";
            }
            else
            {
                result = regions.Count > 0 ? "NG" : "OK";
                if (regions.Count == 0) note = "漏判";
                else if (gtTotal > 0 && !gtHitAny) note = "检出但未命中GT";
                else if (gtTotal > 0 && !gtHitAll) note = "部分GT未命中";
                else if (gtTotal == 0) note = "无标注矩形";
            }
            if (!autoOk) note = AppendNote(note, "ROI回退固定值");

            string outImg = Path.Combine(opt.OutDir, result, name);
            if (!opt.NoImages) SaveAnnotated(file, outImg, opt.PreviewWidth, origW, origH, roiX0, roiX1, regions);
            if (opt.DumpHeight && data != null) SaveHeightMap(opt, group, name, data);
            if (!string.IsNullOrEmpty(opt.Diag) && data != null
                && name.IndexOf(opt.Diag, StringComparison.OrdinalIgnoreCase) >= 0)
                DumpDiag(opt, group, name, data);

            EvalRecord rec = new EvalRecord
            {
                Group = group,
                File = name,
                Actual = actual,
                Result = result,
                RoiCol0 = roiX0,
                RoiCol1 = roiX1,
                Width = origW,
                Height = origH,
                RegionCount = regions.Count,
                GtBoxCount = gtTotal,
                GtHitBoxes = gtHitCount,
                GtHitAny = gtHitAny,
                GtHitAll = gtHitAll,
                MaxAbsHeight = maxAbs,
                AlgoMs = sw.ElapsedMilliseconds,
                ClipRate = clipRate,
                Note = note,
                Regions = regions
            };
            records.Add(rec);
            Console.WriteLine("[" + result + "] " + group + " / " + name
                + " roi=" + roiX0 + ".." + roiX1
                + " regions=" + regions.Count + " gt=" + gtHitCount + "/" + gtTotal
                + " maxH=" + maxAbs.ToString("F3", CultureInfo.InvariantCulture) + " " + sw.ElapsedMilliseconds + "ms"
                + (clipRate > 0 ? " clip=" + (clipRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%" : "")
                + (opt.UseNoiseBrightness
                    ? string.Format(CultureInfo.InvariantCulture,
                        " medianGray={0:F1} noise={1:F3} scale={2:F3} thresholdB={3:F1} ({4})",
                        resolvedBrightness,
                        data != null ? data.RoiNoiseSigma : 0,
                        thresholdScale,
                        thresholdScale * GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                        data != null ? data.ThresholdScaleReason ?? "" : "")
                    : "")
                + (note.Length > 0 ? " " + note : ""));
        }

        /// <summary>围绕 ROI 均值做增益缩放并叠加偏移，结果限幅到 0~255；返回被限幅像素占比。</summary>
        private static double ApplyBrightnessVariant(byte[] pixels, double gain, double offset)
        {
            if (pixels == null || pixels.Length == 0) return 0;
            double sum = 0;
            for (int i = 0; i < pixels.Length; i++) sum += pixels[i];
            double mean = sum / pixels.Length;
            int clipped = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                double v = (pixels[i] - mean) * gain + mean + offset;
                if (v < 0) { v = 0; clipped++; }
                else if (v > 255) { v = 255; clipped++; }
                pixels[i] = (byte)Math.Round(v, MidpointRounding.AwayFromZero);
            }
            return (double)clipped / pixels.Length;
        }

        private static string AppendNote(string note, string add)
        {
            return string.IsNullOrEmpty(note) ? add : note + "；" + add;
        }

        private static double MaxAbsDetectHeight(GraySurfaceData data)
        {
            if (data == null || data.DetectHeights == null) return 0;
            double max = 0;
            float[,] heights = data.DetectHeights;
            for (int r = 0; r < data.GridHeight; r++)
                for (int c = 0; c < data.GridWidth; c++)
                {
                    double a = Math.Abs((double)heights[r, c]);
                    if (a > max) max = a;
                }
            return max;
        }

        private static List<RegionInfo> BuildRegions(GraySurfaceData data, GrayHillDefectResult hill)
        {
            List<RegionInfo> list = new List<RegionInfo>();
            if (data == null || hill == null || hill.Regions == null) return list;
            float[,] heights = data.DetectHeights ?? data.Heights;
            int gw = data.GridWidth;
            int gh = data.GridHeight;
            foreach (GrayHillDefectRegion r in hill.Regions)
            {
                RegionInfo info = new RegionInfo();
                info.Id = r.Id;
                info.PeakHeight = r.PeakHeight;
                info.AreaPx2 = r.AreaPx2;
                info.HillCells = r.HillCells;
                info.BridgeCells = r.BridgeCells;
                float signed;
                if (heights != null && r.PeakRow >= 0 && r.PeakRow < gh && r.PeakCol >= 0 && r.PeakCol < gw)
                    signed = heights[r.PeakRow, r.PeakCol];
                else
                    signed = (float)r.PeakHeight;
                info.SignedPeak = signed;
                info.Bright = signed >= 0;
                int row1, col1, row2, col2;
                MapGridBox(data, r.MinRow, r.MinCol, r.MaxRow, r.MaxCol, out row1, out col1, out row2, out col2);
                info.Row1 = row1;
                info.Col1 = col1;
                info.Row2 = row2;
                info.Col2 = col2;
                int pr1, pc1, pr2, pc2;
                MapGridBox(data, r.PeakRow, r.PeakCol, r.PeakRow, r.PeakCol, out pr1, out pc1, out pr2, out pc2);
                info.PeakRow = (pr1 + pr2) / 2;
                info.PeakCol = (pc1 + pc2) / 2;
                list.Add(info);
            }
            return list;
        }

        private static void MapGridBox(GraySurfaceData data, int minRow, int minCol, int maxRow, int maxCol,
            out int row1, out int col1, out int row2, out int col2)
        {
            int gw = Math.Max(1, data.GridWidth);
            int gh = Math.Max(1, data.GridHeight);
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            if (minRow < 0) minRow = 0;
            if (minCol < 0) minCol = 0;
            if (maxRow >= gh) maxRow = gh - 1;
            if (maxCol >= gw) maxCol = gw - 1;
            if (maxRow < minRow) maxRow = minRow;
            if (maxCol < minCol) maxCol = minCol;
            int localR1 = (int)((long)minRow * srcH / gh);
            int localR2 = (int)((long)(maxRow + 1) * srcH / gh) - 1;
            if (localR2 < localR1) localR2 = localR1;
            int localC1 = (int)((long)minCol * srcW / gw);
            int localC2 = (int)((long)(maxCol + 1) * srcW / gw) - 1;
            if (localC2 < localC1) localC2 = localC1;
            if (localR2 >= srcH) localR2 = srcH - 1;
            if (localC2 >= srcW) localC2 = srcW - 1;
            row1 = data.SourceRow0 + localR1;
            row2 = data.SourceRow0 + localR2;
            col1 = data.SourceCol0 + localC1;
            col2 = data.SourceCol0 + localC2;
        }

        private static bool Overlaps(RegionInfo region, GtBox gt)
        {
            return !(region.Col2 < gt.Col1 - MatchTolerancePx
                || region.Col1 > gt.Col2 + MatchTolerancePx
                || region.Row2 < gt.Row1 - MatchTolerancePx
                || region.Row1 > gt.Row2 + MatchTolerancePx);
        }

        /// <summary>
        /// 自动识别灰色带 ROI 列范围（整高）：
        /// 右边界取按列灰度占比（[30,145] 行占比 ≥0.85）的最长连续段末端，避免把右侧背景亮块算入；
        /// 左边界取从左起列中位灰度首次达到材质亮度（≥35），确保贴左边缘的亮/暗缺陷条不被裁掉。
        /// </summary>
        private static bool DetectGrayStrip(byte[] gray, int width, int height, out int col0, out int col1)
        {
            col0 = 0;
            col1 = width - 1;
            const int sampleCount = 241;
            int n = Math.Min(sampleCount, height);
            if (n <= 0 || width <= 0) return false;
            int[] ys = new int[n];
            for (int i = 0; i < n; i++) ys[i] = (int)((i + 0.5) * height / n);
            double[] frac = new double[width];
            double[] med = new double[width];
            for (int x = 0; x < width; x++)
            {
                int count = 0;
                for (int k = 0; k < n; k++)
                {
                    byte v = gray[ys[k] * width + x];
                    if (v >= 30 && v <= 145) count++;
                }
                frac[x] = (double)count / n;
                int mid = n / 2;
                // 中位灰度用直方图更稳，这里行数有限，直接取 256 桶中值
                int[] hist = new int[256];
                for (int k = 0; k < n; k++) hist[gray[ys[k] * width + x]]++;
                int acc = 0;
                int m = 0;
                for (int v = 0; v < 256; v++)
                {
                    acc += hist[v];
                    if (acc > mid) { m = v; break; }
                }
                med[x] = m;
            }
            double[] smoothFrac = new double[width];
            double[] smoothMed = new double[width];
            for (int x = 0; x < width; x++)
            {
                int a = Math.Max(0, x - 2);
                int b = Math.Min(width, x + 3);
                double sf = 0, sm = 0;
                for (int i = a; i < b; i++) { sf += frac[i]; sm += med[i]; }
                smoothFrac[x] = sf / (b - a);
                smoothMed[x] = sm / (b - a);
            }
            int bestStart = 0;
            int bestEnd = -1;
            int curStart = -1;
            int bestLen = 0;
            for (int x = 0; x < width; x++)
            {
                if (smoothFrac[x] >= 0.85)
                {
                    if (curStart < 0) curStart = x;
                    int len = x - curStart + 1;
                    if (len > bestLen) { bestLen = len; bestStart = curStart; bestEnd = x; }
                }
                else curStart = -1;
            }
            if (bestLen < 500) return false;
            col1 = bestEnd;
            col0 = bestStart;
            int limit = Math.Min(width - 3, bestEnd);
            for (int x = 0; x <= limit; x++)
            {
                if (smoothMed[x] >= 35 && smoothMed[x + 1] >= 35 && smoothMed[x + 2] >= 35)
                {
                    col0 = x;
                    break;
                }
            }
            if (col0 > col1) col0 = bestStart;
            return true;
        }

        private static byte[] LoadGray(string path, out int width, out int height)
        {
            using (Bitmap src = new Bitmap(path))
            using (Bitmap bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.DrawImage(src, 0, 0, src.Width, src.Height);
                }
                width = bmp.Width;
                height = bmp.Height;
                byte[] gray = new byte[width * height];
                BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int stride = data.Stride;
                    byte[] row = new byte[stride];
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), row, 0, stride);
                        int offset = y * width;
                        for (int x = 0; x < width; x++)
                        {
                            int b = row[x * 3];
                            int g = row[x * 3 + 1];
                            int r = row[x * 3 + 2];
                            gray[offset + x] = (byte)((77 * r + 150 * g + 29 * b) >> 8);
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
                return gray;
            }
        }

        private static byte[] LoadRgb24(string path, out int width, out int height)
        {
            using (Bitmap src = new Bitmap(path))
            using (Bitmap bmp = new Bitmap(src.Width, src.Height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.DrawImage(src, 0, 0, src.Width, src.Height);
                }
                width = bmp.Width;
                height = bmp.Height;
                byte[] rgb = new byte[width * height * 3];
                BitmapData data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                try
                {
                    int stride = data.Stride;
                    for (int y = 0; y < height; y++)
                    {
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), rgb, y * width * 3, width * 3);
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
                return rgb;
            }
        }

        /// <summary>从人为标注图提取红色矩形：红色像素连通域 → 外接框 → 近邻合并。</summary>
        private static List<GtBox> ExtractRedBoxes(string path)
        {
            int w, h;
            byte[] rgb = LoadRgb24(path, out w, out h);
            byte[] mask = new byte[w * h];
            int redCount = 0;
            for (int i = 0, p = 0; i < mask.Length; i++, p += 3)
            {
                int b = rgb[p];
                int g = rgb[p + 1];
                int r = rgb[p + 2];
                if (r >= 130 && r - g >= 45 && r - b >= 45)
                {
                    mask[i] = 1;
                    redCount++;
                }
            }
            List<GtBox> boxes = new List<GtBox>();
            if (redCount > 0)
            {
                List<int> stack = new List<int>(4096);
                for (int y = 0; y < h; y++)
                {
                    int rowOffset = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int start = rowOffset + x;
                        if (mask[start] == 0) continue;
                        mask[start] = 0;
                        stack.Clear();
                        stack.Add(start);
                        int minX = x, maxX = x, minY = y, maxY = y, count = 0;
                        while (stack.Count > 0)
                        {
                            int idx = stack[stack.Count - 1];
                            stack.RemoveAt(stack.Count - 1);
                            int cy = idx / w;
                            int cx = idx - cy * w;
                            count++;
                            if (cx < minX) minX = cx;
                            if (cx > maxX) maxX = cx;
                            if (cy < minY) minY = cy;
                            if (cy > maxY) maxY = cy;
                            for (int dy = -1; dy <= 1; dy++)
                            {
                                int ny = cy + dy;
                                if (ny < 0 || ny >= h) continue;
                                int nRow = ny * w;
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    if (dx == 0 && dy == 0) continue;
                                    int nx = cx + dx;
                                    if (nx < 0 || nx >= w) continue;
                                    int nIdx = nRow + nx;
                                    if (mask[nIdx] != 0)
                                    {
                                        mask[nIdx] = 0;
                                        stack.Add(nIdx);
                                    }
                                }
                            }
                        }
                        if (count >= 30)
                        {
                            boxes.Add(new GtBox { Col1 = minX, Row1 = minY, Col2 = maxX, Row2 = maxY });
                        }
                    }
                }
            }
            // 合并同一标注矩形因 JPEG 断裂的连通域
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < boxes.Count && !merged; i++)
                {
                    for (int j = i + 1; j < boxes.Count; j++)
                    {
                        if (!BoxesNear(boxes[i], boxes[j], 6)) continue;
                        boxes[i] = new GtBox
                        {
                            Col1 = Math.Min(boxes[i].Col1, boxes[j].Col1),
                            Row1 = Math.Min(boxes[i].Row1, boxes[j].Row1),
                            Col2 = Math.Max(boxes[i].Col2, boxes[j].Col2),
                            Row2 = Math.Max(boxes[i].Row2, boxes[j].Row2)
                        };
                        boxes.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
            }
            return boxes;
        }

        private static bool BoxesNear(GtBox a, GtBox b, int gap)
        {
            return !(a.Col2 + gap < b.Col1 || b.Col2 + gap < a.Col1
                || a.Row2 + gap < b.Row1 || b.Row2 + gap < a.Row1);
        }

        private static void SaveAnnotated(string originalPath, string outPath, int previewWidth,
            int origW, int origH, int roiX0, int roiX1, List<RegionInfo> regions)
        {
            string dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (Bitmap src = new Bitmap(originalPath))
            {
                int outW = origW;
                if (previewWidth > 0 && outW > previewWidth) outW = previewWidth;
                int outH = (int)Math.Round((double)origH * outW / origW);
                if (outH < 1) outH = 1;
                using (Bitmap dst = new Bitmap(outW, outH, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(dst))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.DrawImage(src, 0, 0, outW, outH);
                        float sx = (float)outW / origW;
                        float sy = (float)outH / origH;
                        using (Pen roiPen = new Pen(Color.Lime, 3f))
                        {
                            float x0 = roiX0 * sx;
                            float x1 = roiX1 * sx;
                            g.DrawLine(roiPen, x0, 1.5f, x0, outH - 1.5f);
                            g.DrawLine(roiPen, x1, 1.5f, x1, outH - 1.5f);
                            g.DrawLine(roiPen, x0, 1.5f, x1, 1.5f);
                            g.DrawLine(roiPen, x0, outH - 1.5f, x1, outH - 1.5f);
                        }
                        using (Font font = new Font("Microsoft YaHei", 12f, FontStyle.Bold, GraphicsUnit.Pixel))
                        {
                            foreach (RegionInfo region in regions)
                            {
                                Color color = region.Bright
                                    ? Color.FromArgb(255, 72, 72)
                                    : Color.FromArgb(0, 220, 255);
                                float lx = region.Col1 * sx;
                                float ly = region.Row1 * sy;
                                using (Pen pen = new Pen(color, 2.5f))
                                {
                                    if (region.HasGeometry)
                                    {
                                        // 与插件主图一致：绘制主缺陷核心主轴旋转矩形 + 能量中心圆
                                        double cosPhi = Math.Cos(region.RectPhi);
                                        double sinPhi = Math.Sin(region.RectPhi);
                                        // HALCON gen_rectangle2 口径：主轴方向 (col=cosφ, row=-sinφ)，次轴 (col=sinφ, row=cosφ)
                                        double axX = cosPhi * region.RectLength1, axY = -sinPhi * region.RectLength1;
                                        double bxX = sinPhi * region.RectLength2, byY = cosPhi * region.RectLength2;
                                        double cx = region.RectCol, cy = region.RectRow;
                                        PointF[] pts = new PointF[4];
                                        pts[0] = new PointF((float)((cx + axX + bxX) * sx), (float)((cy + axY + byY) * sy));
                                        pts[1] = new PointF((float)((cx - axX + bxX) * sx), (float)((cy - axY + byY) * sy));
                                        pts[2] = new PointF((float)((cx - axX - bxX) * sx), (float)((cy - axY - byY) * sy));
                                        pts[3] = new PointF((float)((cx + axX - bxX) * sx), (float)((cy + axY - byY) * sy));
                                        g.DrawPolygon(pen, pts);
                                        float px = (float)(region.CenterCol * sx);
                                        float py = (float)(region.CenterRow * sy);
                                        float radius = Math.Max(2.5f, (float)(8.0 * sx));
                                        g.DrawEllipse(pen, px - radius, py - radius, radius * 2f, radius * 2f);
                                        float minX = Math.Min(Math.Min(pts[0].X, pts[1].X), Math.Min(pts[2].X, pts[3].X));
                                        float minY = Math.Min(Math.Min(pts[0].Y, pts[1].Y), Math.Min(pts[2].Y, pts[3].Y));
                                        lx = minX;
                                        ly = minY;
                                    }
                                    else
                                    {
                                        float x0 = region.Col1 * sx;
                                        float y0 = region.Row1 * sy;
                                        float x1 = region.Col2 * sx;
                                        float y1 = region.Row2 * sy;
                                        if (x1 - x0 < 4f) x1 = x0 + 4f;
                                        if (y1 - y0 < 4f) y1 = y0 + 4f;
                                        g.DrawRectangle(pen, x0, y0, x1 - x0, y1 - y0);
                                        float px = region.PeakCol * sx;
                                        float py = region.PeakRow * sy;
                                        g.DrawEllipse(pen, px - 4f, py - 4f, 8f, 8f);
                                    }
                                }
                                string label = (region.Bright ? "亮" : "暗") + " "
                                    + region.SignedPeak.ToString("+0.00;-0.00", CultureInfo.InvariantCulture);
                                SizeF size = g.MeasureString(label, font);
                                ly -= size.Height + 1f;
                                if (ly < 0f) ly += size.Height + 1f;
                                if (lx + size.Width > outW) lx = Math.Max(0f, outW - size.Width);
                                using (SolidBrush bg = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
                                using (SolidBrush fg = new SolidBrush(color))
                                {
                                    g.FillRectangle(bg, lx, ly, size.Width, size.Height);
                                    g.DrawString(label, font, fg, lx, ly);
                                }
                            }
                        }
                    }
                    SaveJpeg(dst, outPath, 88L);
                }
            }
        }

        private static void SaveHeightMap(EvalOptions opt, string group, string name, GraySurfaceData data)
        {
            string dir = Path.Combine(opt.OutDir, "height");
            Directory.CreateDirectory(dir);
            float[,] heights = data.DetectHeights ?? data.Heights;
            if (heights == null) return;
            int gw = data.GridWidth;
            int gh = data.GridHeight;
            int scale = 4;
            int imgW = Math.Max(1, gw * scale);
            int imgH = Math.Max(1, gh * scale);
            string safeGroup = group.Replace("特征较难提取的弱暗斑或弱亮斑", "弱斑").Replace("其他缺陷", "其他").Replace("边缘缺陷", "边缘");
            string file = Path.Combine(dir, safeGroup + "_" + Path.GetFileNameWithoutExtension(name) + ".png");
            using (Bitmap bmp = new Bitmap(imgW, imgH, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Black);
                    for (int r = 0; r < gh; r++)
                    {
                        for (int c = 0; c < gw; c++)
                        {
                            float v = heights[r, c];
                            if (float.IsNaN(v) || float.IsInfinity(v)) continue;
                            float a = Math.Min(1f, Math.Abs(v));
                            int gv = (int)(255 * a);
                            Color col = v >= 0 ? Color.FromArgb(gv, 48, 48) : Color.FromArgb(48, gv, gv);
                            using (SolidBrush b = new SolidBrush(col))
                            {
                                g.FillRectangle(b, c * scale, r * scale, scale, scale);
                            }
                        }
                    }
                }
                bmp.Save(file, ImageFormat.Png);
            }
        }

        private static void DumpDiag(EvalOptions opt, string group, string name, GraySurfaceData data)
        {
            string dir = Path.Combine(opt.OutDir, "diag");
            Directory.CreateDirectory(dir);
            string safe = (group + "_" + name).Replace("特征较难提取的弱暗斑或弱亮斑", "弱斑")
                .Replace("其他缺陷", "其他").Replace("边缘缺陷", "边缘");
            foreach (char ch in Path.GetInvalidFileNameChars()) safe = safe.Replace(ch, '_');
            string path = Path.Combine(dir, safe + ".txt");
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("file=" + name + " group=" + group + " roi=" + data.SourceCol0 + ".." + (data.SourceCol0 + data.SourceWidth - 1)
                + " source=" + data.SourceWidth + "x" + data.SourceHeight + " work=" + data.FeatureWidth + "x" + data.FeatureHeight
                + " grid=" + data.GridWidth + "x" + data.GridHeight);
            sb.AppendLine("field: sigma " + data.FeatureLocalField.SigmaMin.ToString("F3", CultureInfo.InvariantCulture)
                + "/" + data.FeatureLocalField.SigmaMedian.ToString("F3", CultureInfo.InvariantCulture) + "/" + data.FeatureLocalField.SigmaMax.ToString("F3", CultureInfo.InvariantCulture)
                + " dbL " + data.FeatureLocalField.DeadbandLowMin.ToString("F3", CultureInfo.InvariantCulture)
                + "/" + data.FeatureLocalField.DeadbandLowMedian.ToString("F3", CultureInfo.InvariantCulture)
                + "/" + data.FeatureLocalField.DeadbandLowMax.ToString("F3", CultureInfo.InvariantCulture)
                + " dbH " + data.FeatureLocalField.DeadbandHighMin.ToString("F3", CultureInfo.InvariantCulture)
                + "/" + data.FeatureLocalField.DeadbandHighMedian.ToString("F3", CultureInfo.InvariantCulture)
                + "/" + data.FeatureLocalField.DeadbandHighMax.ToString("F3", CultureInfo.InvariantCulture)
                + " gate " + data.FeatureLocalField.EdgeGateMin.ToString("F3", CultureInfo.InvariantCulture)
                + "/" + data.FeatureLocalField.EdgeGateMedian.ToString("F3", CultureInfo.InvariantCulture)
                + "/" + data.FeatureLocalField.EdgeGateMax.ToString("F3", CultureInfo.InvariantCulture));
            int fw = data.FeatureWidth;
            int fh = data.FeatureHeight;
            int[] cols = { 0, 1, 2, 3, 4, 6, 8, 12, 20, fw - 9, fw - 6, fw - 4, fw - 3, fw - 2, fw - 1 };
            int[] rows = { 0, fh / 8, fh / 2, fh * 7 / 8, fh - 1 };
            sb.AppendLine("workPixels: row col raw featureHeight sigma dbLow dbHigh gate envPos envNeg enhanced");
            foreach (int r in rows)
            {
                foreach (int c in cols)
                {
                    if (r < 0 || r >= fh || c < 0 || c >= fw) continue;
                    int idx = r * fw + c;
                    GrayLocalParams p = new GrayLocalParams();
                    if (data.FeatureLocalField != null) data.FeatureLocalField.Sample(c, r, out p);
                    sb.AppendLine(r + " " + c + " "
                        + data.SourceFeature[idx].ToString("F3", CultureInfo.InvariantCulture) + " "
                        + data.SourceFeatureHeight[idx].ToString("F4", CultureInfo.InvariantCulture) + " "
                        + p.Sigma.ToString("F3", CultureInfo.InvariantCulture) + " "
                        + p.DeadbandLow.ToString("F3", CultureInfo.InvariantCulture) + " "
                        + p.DeadbandHigh.ToString("F3", CultureInfo.InvariantCulture) + " "
                        + p.EdgeGate.ToString("F3", CultureInfo.InvariantCulture) + " "
                        + p.EnvelopePos.ToString("F3", CultureInfo.InvariantCulture) + " "
                        + p.EnvelopeNeg.ToString("F3", CultureInfo.InvariantCulture) + " "
                        + (data.SourceEnhancedGray != null ? data.SourceEnhancedGray[idx].ToString() : "-"));
                }
            }
            sb.AppendLine("detectHeights near edges (grid rows x cols):");
            int gh = data.GridHeight;
            int gw = data.GridWidth;
            int[] grows = { 0, 1, 2, gh / 2, gh - 3, gh - 2, gh - 1 };
            foreach (int r in grows)
            {
                if (r < 0 || r >= gh) continue;
                sb.Append("r" + r + ":");
                for (int c = 0; c < Math.Min(4, gw); c++) sb.Append(" " + data.DetectHeights[r, c].ToString("F2", CultureInfo.InvariantCulture));
                sb.Append(" ... ");
                for (int c = Math.Max(0, gw - 4); c < gw; c++) sb.Append(" " + data.DetectHeights[r, c].ToString("F2", CultureInfo.InvariantCulture));
                sb.AppendLine();
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        private static void SaveJpeg(Bitmap bmp, string path, long quality)
        {
            ImageCodecInfo codec = null;
            foreach (ImageCodecInfo info in ImageCodecInfo.GetImageEncoders())
            {
                if (info.MimeType == "image/jpeg") { codec = info; break; }
            }
            if (codec == null)
            {
                bmp.Save(path, ImageFormat.Jpeg);
                return;
            }
            using (EncoderParameters parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                bmp.Save(path, codec, parameters);
            }
        }

        private static string Csv(string value)
        {
            if (value == null) return "";
            if (value.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) < 0) return value;
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }

        private static void WriteResultsCsv(string path, List<EvalRecord> records)
        {
            using (StreamWriter sw = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                sw.WriteLine("group,file,actual,result,roiCol0,roiCol1,width,height,regionCount,gtBoxCount,gtHitBoxes,gtHitAny,gtHitAll,maxAbsHeight,algoMs,note");
                foreach (EvalRecord r in records)
                {
                    sw.WriteLine(string.Join(",", new string[]
                    {
                        Csv(r.Group), Csv(r.File), r.Actual, r.Result,
                        r.RoiCol0.ToString(CultureInfo.InvariantCulture),
                        r.RoiCol1.ToString(CultureInfo.InvariantCulture),
                        r.Width.ToString(CultureInfo.InvariantCulture),
                        r.Height.ToString(CultureInfo.InvariantCulture),
                        r.RegionCount.ToString(CultureInfo.InvariantCulture),
                        r.GtBoxCount.ToString(CultureInfo.InvariantCulture),
                        r.GtHitBoxes.ToString(CultureInfo.InvariantCulture),
                        r.GtHitAny ? "1" : "0",
                        r.GtHitAll ? "1" : "0",
                        r.MaxAbsHeight.ToString("F4", CultureInfo.InvariantCulture),
                        r.AlgoMs.ToString(CultureInfo.InvariantCulture),
                        Csv(r.Note)
                    }));
                }
            }
        }

        private static void WriteRegionsCsv(string path, List<EvalRecord> records)
        {
            using (StreamWriter sw = new StreamWriter(path, false, new UTF8Encoding(true)))
            {
                sw.WriteLine("group,file,result,regionId,minCol,maxCol,minRow,maxRow,peakCol,peakRow,peakHeight,signedPeak,bright,areaPx2,hillCells,bridgeCells,matchedGt,hasGeometry,centerCol,centerRow,rectCol,rectRow,rectPhi,rectLength1,rectLength2,score,source,baseScore,effAreaPx2,contrastV,sizeFactor,structFactor,priorFactor,effV,maskAreaPx2,localAreaPx2");
                foreach (EvalRecord rec in records)
                {
                    foreach (RegionInfo r in rec.Regions)
                    {
                        sw.WriteLine(string.Join(",", new string[]
                        {
                            Csv(rec.Group), Csv(rec.File), rec.Result,
                            r.Id.ToString(CultureInfo.InvariantCulture),
                            r.Col1.ToString(CultureInfo.InvariantCulture),
                            r.Col2.ToString(CultureInfo.InvariantCulture),
                            r.Row1.ToString(CultureInfo.InvariantCulture),
                            r.Row2.ToString(CultureInfo.InvariantCulture),
                            r.PeakCol.ToString(CultureInfo.InvariantCulture),
                            r.PeakRow.ToString(CultureInfo.InvariantCulture),
                            r.PeakHeight.ToString("F4", CultureInfo.InvariantCulture),
                            r.SignedPeak.ToString("F4", CultureInfo.InvariantCulture),
                            r.Bright ? "1" : "0",
                            r.AreaPx2.ToString(CultureInfo.InvariantCulture),
                            r.HillCells.ToString(CultureInfo.InvariantCulture),
                            r.BridgeCells.ToString(CultureInfo.InvariantCulture),
                            r.MatchedGt ? "1" : "0",
                            r.HasGeometry ? "1" : "0",
                            r.CenterCol.ToString("F2", CultureInfo.InvariantCulture),
                            r.CenterRow.ToString("F2", CultureInfo.InvariantCulture),
                            r.RectCol.ToString("F2", CultureInfo.InvariantCulture),
                            r.RectRow.ToString("F2", CultureInfo.InvariantCulture),
                            r.RectPhi.ToString("F4", CultureInfo.InvariantCulture),
                            r.RectLength1.ToString("F2", CultureInfo.InvariantCulture),
                            r.RectLength2.ToString("F2", CultureInfo.InvariantCulture),
                            r.Score.ToString("F4", CultureInfo.InvariantCulture),
                            Csv(r.Source),
                            r.BaseScore.ToString("F4", CultureInfo.InvariantCulture),
                            r.EffectiveAreaPx2.ToString("F1", CultureInfo.InvariantCulture),
                            r.ContrastV.ToString("F4", CultureInfo.InvariantCulture),
                            r.SizeFactor.ToString("F4", CultureInfo.InvariantCulture),
                            r.StructFactor.ToString("F4", CultureInfo.InvariantCulture),
                            r.PriorFactor.ToString("F4", CultureInfo.InvariantCulture),
                            r.EffectiveV.ToString("F4", CultureInfo.InvariantCulture),
                            r.SupportMaskAreaPx2.ToString("F1", CultureInfo.InvariantCulture),
                            r.LocalStableAreaPx2.ToString("F1", CultureInfo.InvariantCulture)
                        }));
                    }
                }
            }
        }

        private static string BuildSummary(EvalOptions opt, List<EvalRecord> records, double seconds)
        {
            int total = records.Count;
            int okCount = 0, ngCount = 0, pendingCount = 0;
            int okActual = 0, okToPending = 0, okToOk = 0;
            int defectActual = 0, defectDetected = 0, defectMissed = 0;
            int gtBoxes = 0, gtHits = 0;
            int defectHitAny = 0, defectHitAll = 0, defectDetectedNotGt = 0;
            Dictionary<string, int[]> groupStats = new Dictionary<string, int[]>();
            List<string> missed = new List<string>();
            List<string> okPending = new List<string>();
            int roiMin = int.MaxValue, roiMax = int.MinValue, roiEndMin = int.MaxValue, roiEndMax = int.MinValue, roiFallback = 0;
            double maxHSum = 0;
            double maxClipRate = 0;
            long algoMsSum = 0;
            foreach (EvalRecord r in records)
            {
                if (r.ClipRate > maxClipRate) maxClipRate = r.ClipRate;
                int[] stats;
                if (!groupStats.TryGetValue(r.Group, out stats))
                {
                    stats = new int[4]; // 总数, OK, NG, 待检
                    groupStats[r.Group] = stats;
                }
                stats[0]++;
                if (r.Result == "OK") { okCount++; stats[1]++; }
                else if (r.Result == "NG") { ngCount++; stats[2]++; }
                else { pendingCount++; stats[3]++; }
                if (r.RoiCol0 < roiMin) roiMin = r.RoiCol0;
                if (r.RoiCol0 > roiMax) roiMax = r.RoiCol0;
                if (r.RoiCol1 < roiEndMin) roiEndMin = r.RoiCol1;
                if (r.RoiCol1 > roiEndMax) roiEndMax = r.RoiCol1;
                if (r.Note != null && r.Note.IndexOf("ROI回退", StringComparison.Ordinal) >= 0) roiFallback++;
                maxHSum += r.MaxAbsHeight;
                algoMsSum += r.AlgoMs;
                if (r.Actual == "OK")
                {
                    okActual++;
                    if (r.Result == "待检") { okToPending++; okPending.Add(r.File); }
                    else okToOk++;
                }
                else
                {
                    defectActual++;
                    gtBoxes += r.GtBoxCount;
                    gtHits += r.GtHitBoxes;
                    if (r.RegionCount > 0)
                    {
                        defectDetected++;
                        if (r.GtHitAny) defectHitAny++;
                        if (r.GtHitAll) defectHitAll++;
                        if (r.GtBoxCount > 0 && !r.GtHitAny) defectDetectedNotGt++;
                    }
                    else
                    {
                        defectMissed++;
                        missed.Add(r.Group + "/" + r.File);
                    }
                }
            }
            double yield = (okCount + ngCount) > 0 ? (double)okCount / (okCount + ngCount) : 0;
            double okFalseRate = okActual > 0 ? (double)okToPending / okActual : 0;
            double detectRate = defectActual > 0 ? (double)defectDetected / defectActual : 0;
            double gtBoxRate = gtBoxes > 0 ? (double)gtHits / gtBoxes : 0;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# 三维统计图算法评测汇总");
            sb.AppendLine();
            sb.AppendLine("- 测试根目录: " + opt.Root);
            sb.AppendLine("- 图像总数: " + total + "（OK图 " + okActual + "，缺陷图 " + defectActual + "）");
            sb.AppendLine("- 参数: Tstd=" + opt.TStd.ToString("F3", CultureInfo.InvariantCulture)
                + "，MinArea=" + opt.MinAreaPx2
                + "，MaxGrid=" + opt.MaxGrid);
            sb.AppendLine("- 亮度变体: Gain=" + opt.Gain.ToString("F3", CultureInfo.InvariantCulture)
                + "，Offset=" + opt.Offset.ToString("F1", CultureInfo.InvariantCulture)
                + "，灰度均值=" + FormatBrightnessOption(opt)
                + "，最大限幅占比=" + (maxClipRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%");
            sb.AppendLine("- 分类口径: OK 图检出候选→待检；缺陷图检出→NG；无检出→OK；良率 = OK / (OK + NG)，待检不纳入");
            sb.AppendLine("- GT 命中容差: 预测区域框与标注框外扩 " + MatchTolerancePx + " 像素相交");
            sb.AppendLine();
            sb.AppendLine("## 总览");
            sb.AppendLine();
            sb.AppendLine("| 项目 | 数值 |");
            sb.AppendLine("|---|---|");
            sb.AppendLine("| 结果分类 OK / NG / 待检 | " + okCount + " / " + ngCount + " / " + pendingCount + " |");
            sb.AppendLine("| 良率 = OK / (OK + NG) | " + (yield * 100).ToString("F2", CultureInfo.InvariantCulture) + "% |");
            sb.AppendLine("| OK 图误检为待检（误判率） | " + okToPending + " / " + okActual + "（" + (okFalseRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%） |");
            sb.AppendLine("| 缺陷图检出数（正判） | " + defectDetected + " / " + defectActual + "（" + (detectRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%） |");
            sb.AppendLine("| 缺陷图漏判数 | " + defectMissed + " |");
            sb.AppendLine("| 标注框命中（缺陷级） | " + (gtBoxes > 0 ? gtHits + " / " + gtBoxes + "（" + (gtBoxRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%）" : "N/A（gtBoxCount=0）") + " |");
            sb.AppendLine("| 缺陷图命中全部标注 / 至少一个 | " + (gtBoxes > 0 ? defectHitAll + " / " + defectHitAny : "N/A") + " |");
            sb.AppendLine("| 缺陷图检出但未命中任何标注 | " + (gtBoxes > 0 ? defectDetectedNotGt.ToString(CultureInfo.InvariantCulture) : "N/A") + " |");
            sb.AppendLine("| ROI 自动检测范围 col0 min~max / col1 min~max | "
                + (total > 0 ? roiMin.ToString(CultureInfo.InvariantCulture) + "~" + roiMax.ToString(CultureInfo.InvariantCulture) : "-")
                + " / "
                + (total > 0 ? roiEndMin.ToString(CultureInfo.InvariantCulture) + "~" + roiEndMax.ToString(CultureInfo.InvariantCulture) : "-")
                + "，回退固定 ROI 数 " + roiFallback + " |");
            sb.AppendLine("| MaxAbsHeight 均值 | " + (total > 0 ? (maxHSum / total).ToString("F3", CultureInfo.InvariantCulture) : "-") + " |");
            sb.AppendLine("| 算法耗时均值 | " + (total > 0 ? ((double)algoMsSum / total).ToString("F1", CultureInfo.InvariantCulture) : "-") + " ms |");
            sb.AppendLine("| 评测总耗时 | " + seconds.ToString("F1", CultureInfo.InvariantCulture) + " s |");
            sb.AppendLine();
            sb.AppendLine("## 分组结果");
            sb.AppendLine();
            sb.AppendLine("| 分组 | 总数 | OK | NG | 待检 |");
            sb.AppendLine("|---|---|---|---|---|");
            foreach (KeyValuePair<string, int[]> kv in groupStats)
            {
                int[] s = kv.Value;
                sb.AppendLine("| " + kv.Key + " | " + s[0] + " | " + s[1] + " | " + s[2] + " | " + s[3] + " |");
            }
            HashSet<string> defectFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (EvalRecord r in records)
                if (r.Actual != "OK") defectFiles.Add(r.File);
            List<string> conflicts = new List<string>();
            int conflictOkPending = 0;
            foreach (EvalRecord r in records)
            {
                if (r.Actual != "OK" || !defectFiles.Contains(r.File)) continue;
                conflicts.Add(r.File);
                if (r.Result == "待检") conflictOkPending++;
            }
            if (conflicts.Count > 0)
            {
                int cleanTotal = okActual - conflicts.Count;
                int cleanPending = okToPending - conflictOkPending;
                double cleanRate = cleanTotal > 0 ? (double)cleanPending / cleanTotal : 0;
                sb.AppendLine();
                sb.AppendLine("## 标签冲突提示");
                sb.AppendLine();
                sb.AppendLine("OK 目录中存在与缺陷集同名的图片（请人工确认标签，建议从 OK 集剔除或移入缺陷集）：");
                foreach (string c in conflicts) sb.AppendLine("- " + c);
                sb.AppendLine();
                sb.AppendLine("剔除冲突图后 OK 图误检为待检: " + cleanPending + " / " + cleanTotal
                    + "（" + (cleanRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%）");
            }
            if (missed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## 漏判清单");
                sb.AppendLine();
                foreach (string m in missed) sb.AppendLine("- " + m);
            }
            if (okPending.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## OK 图误检为待检清单");
                sb.AppendLine();
                foreach (string m in okPending) sb.AppendLine("- " + m);
            }
            sb.AppendLine();
            sb.AppendLine("明细见 results.csv / regions.csv，结果图见 OK / NG / 待检 目录。");
            return sb.ToString();
        }
    }
}
