using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 三维统计图特征算法离线评测：
    /// 自动识别每张图灰色 ROI 带 → 调用复制的核心算法 → 解析人为标注红色矩形作 GT →
    /// 按 OK / NG / 待检 输出标注结果图与统计数据。
    /// 分类口径：OK 图检出缺陷 → 待检；缺陷图检出缺陷 → NG；无检出 → OK（缺陷图为漏判）。
    /// 良率 = OK / (OK + NG)，待检不纳入统计。
    /// </summary>
    internal static class Program
    {
        private const int MatchTolerancePx = 8;
        private const int DefaultGridSize = 128;

        private sealed class EvalOptions
        {
            public string Root = @"D:\Code\项目代码\模切\极片缺陷图片\测试";
            public string OutDir = "";
            public double TStd = 0.5;
            public double TMin = 0.25;
            public int IntervalPx = 10;
            public long MinAreaPx2 = 0;
            public int MaxGrid = DefaultGridSize;
            public double Gain = 1.0;
            public double Offset = 0.0;
            public double Brightness = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            public int PreviewWidth = 2048;
            public bool DumpHeight = false;
            public bool EdgeCheck = false;
            public string Diag = null;
            public string Only = null;
            public int MaxImages = 0;
            public int Bench = 0;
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
            public string Note;
            public List<RegionInfo> Regions = new List<RegionInfo>();
        }

        private static int Main(string[] args)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            EvalOptions opt = ParseArgs(args);
            if (string.IsNullOrEmpty(opt.OutDir))
                opt.OutDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "output");
            Directory.CreateDirectory(opt.OutDir);
            Directory.CreateDirectory(Path.Combine(opt.OutDir, "OK"));
            Directory.CreateDirectory(Path.Combine(opt.OutDir, "NG"));
            Directory.CreateDirectory(Path.Combine(opt.OutDir, "待检"));

            if (opt.Bench > 0)
            {
                RunBench(opt);
                return 0;
            }
            if (opt.EdgeCheck)
            {
                return RunEdgeSelfCheck();
            }
            Console.WriteLine("测试根目录: " + opt.Root);
            Console.WriteLine("输出目录: " + opt.OutDir);
            Console.WriteLine("参数: Tstd=" + opt.TStd.ToString("F3", CultureInfo.InvariantCulture)
                + " Tmin=" + opt.TMin.ToString("F3", CultureInfo.InvariantCulture)
                + " R=" + opt.IntervalPx + " MinArea=" + opt.MinAreaPx2
                + " MaxGrid=" + opt.MaxGrid + " 预览宽=" + opt.PreviewWidth
                + " 高度图=" + opt.DumpHeight
                + " Gain=" + opt.Gain.ToString("F3", CultureInfo.InvariantCulture)
                + " Offset=" + opt.Offset.ToString("F1", CultureInfo.InvariantCulture)
                + " 灰度均值=" + opt.Brightness.ToString("F1", CultureInfo.InvariantCulture));

            Stopwatch total = Stopwatch.StartNew();
            List<EvalRecord> records = new List<EvalRecord>();
            RunDataset(opt, records);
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
            GrayHillDefectOptions hillOpt = new GrayHillDefectOptions { StandardThreshold = 0.5, MinThreshold = 0.25, IntervalPx = 10, MinAreaPx2 = 0 };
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
            string file = SortedFiles(okDir)[0];
            int w, h;
            byte[] gray = LoadGray(file, out w, out h);
            int roiX0, roiX1;
            if (!DetectGrayStrip(gray, w, h, out roiX0, out roiX1)) { roiX0 = 728; roiX1 = 2815; }
            int roiW = roiX1 - roiX0 + 1;
            byte[] crop = new byte[roiW * h];
            for (int y = 0; y < h; y++) Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);
            GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = roiX0, Width = roiW, Height = h, GrayBytes = crop };
            GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
            {
                StandardThreshold = opt.TStd, MinThreshold = opt.TMin,
                IntervalPx = opt.IntervalPx, MinAreaPx2 = opt.MinAreaPx2
            };
            for (int i = 0; i < 3; i++)
            {
                GrayFeatureResult fr0 = GrayAnomalyEnhancer.Analyze(source, null, CancellationToken.None, GrayFeatureEnhancer.DefaultContrast);
                GraySurfaceData d0 = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid, CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness);
                GrayHillDefectResult h0 = GrayHillDefectAnalyzer.Detect(d0, hillOpt, CancellationToken.None);
                GC.KeepAlive(fr0); GC.KeepAlive(d0); GC.KeepAlive(h0);
            }
            int count = Math.Max(1, opt.Bench);
            double buildSum = 0, detectSum = 0, analyzeSum = 0, totalSum = 0, totalMin = double.MaxValue;
            for (int i = 0; i < count; i++)
            {
                Stopwatch total = Stopwatch.StartNew();
                Stopwatch sw = Stopwatch.StartNew();
                GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid, CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness);
                sw.Stop(); double bMs = sw.Elapsed.TotalMilliseconds;
                sw.Restart();
                GrayHillDefectResult res = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                sw.Stop(); double dMs = sw.Elapsed.TotalMilliseconds;
                total.Stop();
                buildSum += bMs; detectSum += dMs;
                totalSum += total.Elapsed.TotalMilliseconds;
                if (total.Elapsed.TotalMilliseconds < totalMin) totalMin = total.Elapsed.TotalMilliseconds;
                GC.KeepAlive(data); GC.KeepAlive(res);
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "BENCH {0}: n={1} buildAvg={2:F2}ms detectAvg={3:F2}ms totalAvg={4:F2}ms totalMin={5:F2}ms",
                Path.GetFileName(file), count, buildSum / count, detectSum / count,
                totalSum / count, totalMin));
            // 另测纯 Build（其中 Analyze 被调用两次：一次直接、一次在 Build 内，仅供参考）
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
                    case "--tmin":
                        if (i + 1 < args.Length) opt.TMin = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--r":
                        if (i + 1 < args.Length) opt.IntervalPx = int.Parse(args[++i], CultureInfo.InvariantCulture);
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
                        if (i + 1 < args.Length) opt.Brightness = double.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--preview-width":
                        if (i + 1 < args.Length) opt.PreviewWidth = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--only":
                        if (i + 1 < args.Length) opt.Only = args[++i];
                        break;
                    case "--max-images":
                        if (i + 1 < args.Length) opt.MaxImages = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--bench":
                        if (i + 1 < args.Length) opt.Bench = int.Parse(args[++i], CultureInfo.InvariantCulture);
                        break;
                    case "--dump-height":
                        opt.DumpHeight = true;
                        break;
                    case "--edge-check":
                        opt.EdgeCheck = true;
                        break;
                    case "--diag":
                        if (i + 1 < args.Length) opt.Diag = args[++i];
                        break;
                }
            }
            return opt;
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
                bool hasAnnotation = origDir != null && annDir != null;
                if (!hasAnnotation) origDir = dir;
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
            int roiW = roiX1 - roiX0 + 1;
            byte[] crop = new byte[roiW * h];
            for (int y = 0; y < h; y++)
                Buffer.BlockCopy(gray, y * w + roiX0, crop, y * roiW, roiW);

            // 亮度变体：ROI 按原图确定后在 ROI 灰度上做仿射变换，保证 ROI 与标注坐标系完全对齐
            double clipRate = 0;
            if (Math.Abs(opt.Gain - 1.0) > 1e-9 || Math.Abs(opt.Offset) > 1e-9)
                clipRate = ApplyBrightnessVariant(crop, opt.Gain, opt.Offset);

            int origW = w, origH = h;
            Stopwatch sw = Stopwatch.StartNew();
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
                MinThreshold = opt.TMin,
                IntervalPx = opt.IntervalPx,
                MinAreaPx2 = opt.MinAreaPx2
            };
            GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
            List<RegionInfo> regions = BuildRegions(data, hill);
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
                else if (!gtHitAny) note = "检出但未命中GT";
                else if (!gtHitAll) note = "部分GT未命中";
                if (!autoOk) note = AppendNote(note, "ROI回退固定值");
            }

            string outImg = Path.Combine(opt.OutDir, result, name);
            SaveAnnotated(file, outImg, opt.PreviewWidth, origW, origH, roiX0, roiX1, regions);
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
                Note = note,
                Regions = regions
            };
            records.Add(rec);
            Console.WriteLine("[" + result + "] " + group + " / " + name
                + " roi=" + roiX0 + ".." + roiX1
                + " regions=" + regions.Count + " gt=" + gtHitCount + "/" + gtTotal
                + " maxH=" + maxAbs.ToString("F3", CultureInfo.InvariantCulture) + " " + sw.ElapsedMilliseconds + "ms"
                + (clipRate > 0 ? " clip=" + (clipRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%" : "")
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
                                using (Pen pen = new Pen(color, 2.5f))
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
                                string label = (region.Bright ? "亮" : "暗") + " "
                                    + region.SignedPeak.ToString("+0.00;-0.00", CultureInfo.InvariantCulture);
                                SizeF size = g.MeasureString(label, font);
                                float lx = region.Col1 * sx;
                                float ly = region.Row1 * sy - size.Height - 1f;
                                if (ly < 0f) ly = region.Row1 * sy + 1f;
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
                sw.WriteLine("group,file,result,regionId,minCol,maxCol,minRow,maxRow,peakCol,peakRow,peakHeight,signedPeak,bright,areaPx2,hillCells,bridgeCells,matchedGt");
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
                            r.MatchedGt ? "1" : "0"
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
            long algoMsSum = 0;
            foreach (EvalRecord r in records)
            {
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
                + "，Tmin=" + opt.TMin.ToString("F3", CultureInfo.InvariantCulture)
                + "，R=" + opt.IntervalPx + "，MinArea=" + opt.MinAreaPx2
                + "，MaxGrid=" + opt.MaxGrid);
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
            sb.AppendLine("| 标注框命中（缺陷级） | " + gtHits + " / " + gtBoxes + "（" + (gtBoxRate * 100).ToString("F2", CultureInfo.InvariantCulture) + "%） |");
            sb.AppendLine("| 缺陷图命中全部标注 / 至少一个 | " + defectHitAll + " / " + defectHitAny + " |");
            sb.AppendLine("| 缺陷图检出但未命中任何标注 | " + defectDetectedNotGt + " |");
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
