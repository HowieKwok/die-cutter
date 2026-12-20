using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 迁移后回归入口：验证插件滞回弱斑、山丘紧挨暗亮合并与全量候选/GT 指标。
    /// </summary>
    internal static partial class Program
    {
        private static int RunWeakHysteresisCheck(EvalOptions opt)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            int failures = RunWeakHysteresisSelfCheck();
            if (failures > 0)
            {
                Console.WriteLine("weak-hysteresis self-check FAILED: " + failures);
                return 1;
            }
            string outDir = string.IsNullOrEmpty(opt.OutDir) ? AppDomain.CurrentDomain.BaseDirectory : opt.OutDir;
            Directory.CreateDirectory(outDir);
            bool exportImages = opt.WeakImages || !opt.WeakSweep;
            if (opt.WeakSweep)
            {
                double[] ratios = { 0.15, 0.25, 0.35, 0.5, 0.65 };
                foreach (double ratio in ratios)
                    RunWeakHysteresisDataset(opt, ratio, outDir, "r" + ratio.ToString("F2", CultureInfo.InvariantCulture), exportImages);
            }
            else
            {
                RunWeakHysteresisDataset(opt, opt.WeakLowRatio, outDir, "default", exportImages);
            }
            return 0;
        }

        private static int RunWeakHysteresisSelfCheck()
        {
            int failures = 0;
            CheckAdaptiveCase("weak-hyst-continuous-ridge-merge", () =>
            {
                int w = 64, h = 32;
                float[] resp = new float[w * h];
                sbyte[] sign = new sbyte[w * h];
                bool[] valid = new bool[w * h];
                for (int i = 0; i < valid.Length; i++) valid[i] = true;
                for (int x = 10; x <= 52; x++)
                {
                    int idx = 16 * w + x;
                    resp[idx] = 0.5f;
                    sign[idx] = 1;
                }
                resp[16 * w + 20] = 1.0f;
                resp[16 * w + 40] = 1.0f;
                HysteresisExtractResult res = HysteresisRegionExtractor.Extract(
                    resp, sign, valid, w, h, 0, w, 0, h, 0.8, 0.35, true);
                return res.Regions.Count == 1 && res.Regions[0].Area > 2;
            }, ref failures);

            CheckAdaptiveCase("weak-hyst-separated-spots-keep", () =>
            {
                int w = 64, h = 32;
                float[] resp = new float[w * h];
                sbyte[] sign = new sbyte[w * h];
                bool[] valid = new bool[w * h];
                for (int i = 0; i < valid.Length; i++) valid[i] = true;
                resp[16 * w + 20] = 1.0f;
                resp[16 * w + 40] = 1.0f;
                sign[16 * w + 20] = 1;
                sign[16 * w + 40] = 1;
                double low = HysteresisRegionExtractor.EstimateLowThreshold(resp, valid, w, h, 0, w, 0, h, 0.8, 0.5);
                HysteresisExtractResult res = HysteresisRegionExtractor.Extract(
                    resp, sign, valid, w, h, 0, w, 0, h, 0.8, low, true);
                return res.Regions.Count == 2;
            }, ref failures);

            CheckAdaptiveCase("weak-hyst-mask-break", () =>
            {
                int w = 64, h = 32;
                float[] resp = new float[w * h];
                sbyte[] sign = new sbyte[w * h];
                bool[] valid = new bool[w * h];
                for (int i = 0; i < valid.Length; i++) valid[i] = true;
                for (int x = 10; x <= 52; x++)
                {
                    int idx = 16 * w + x;
                    resp[idx] = 0.5f;
                    sign[idx] = 1;
                }
                resp[16 * w + 20] = 1.0f;
                resp[16 * w + 40] = 1.0f;
                valid[16 * w + 30] = false;
                HysteresisExtractResult res = HysteresisRegionExtractor.Extract(
                    resp, sign, valid, w, h, 0, w, 0, h, 0.8, 0.35, true);
                return res.Regions.Count == 2;
            }, ref failures);

            CheckAdaptiveCase("weak-hyst-adaptive-low-bounds", () =>
            {
                int w = 16, h = 16;
                float[] zeros = new float[w * h];
                bool[] valid = new bool[w * h];
                for (int i = 0; i < valid.Length; i++) valid[i] = true;
                double lowZero = HysteresisRegionExtractor.EstimateLowThreshold(
                    zeros, valid, w, h, 0, w, 0, h, 1.0, 0.5);
                float[] highBg = new float[w * h];
                for (int i = 0; i < highBg.Length; i++) highBg[i] = 0.9f;
                highBg[0] = 1.2f;
                double lowHigh = HysteresisRegionExtractor.EstimateLowThreshold(
                    highBg, valid, w, h, 0, w, 0, h, 1.0, 0.5);
                return Math.Abs(lowZero - 0.1) < 1e-9 && lowHigh <= 0.5 + 1e-9 && lowHigh >= 0.1 - 1e-9;
            }, ref failures);

            CheckAdaptiveCase("hill-opposite-adjacent-merge", () =>
            {
                int gw = 16, gh = 16;
                float[,] h = new float[gh, gw];
                h[8, 5] = 0.8f;
                h[8, 6] = 0.35f;
                h[8, 7] = -0.35f;
                h[8, 8] = -0.8f;
                GraySurfaceData data = MakeSyntheticData(gw, gh, h, null);
                GrayHillDefectResult res = GrayHillDefectAnalyzer.Detect(data,
                    new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 }, CancellationToken.None);
                return res.RegionCount == 1;
            }, ref failures);

            CheckAdaptiveCase("hill-opposite-gap-keep", () =>
            {
                int gw = 16, gh = 16;
                float[,] h = new float[gh, gw];
                h[8, 5] = 0.8f;
                h[8, 10] = -0.8f;
                GraySurfaceData data = MakeSyntheticData(gw, gh, h, null);
                GrayHillDefectResult res = GrayHillDefectAnalyzer.Detect(data,
                    new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 }, CancellationToken.None);
                return res.RegionCount == 2;
            }, ref failures);

            return failures;
        }

        private static void RunWeakHysteresisDataset(EvalOptions opt, double lowRatio, string outDir, string tag, bool exportImages)
        {
            List<CompareInput> inputs = CollectCompareInputs(opt);
            List<string> details = new List<string>();
            List<string> regionCsvRows = new List<string>();
            regionCsvRows.Add("group,file,variant,result,index,source,bright,row1,col1,row2,col2,peakRow,peakCol,peakHeight,signedPeak,score,hillCells");
            int images = 0, okImages = 0, defectImages = 0, okFp = 0, detected = 0;
            int gtTotal = 0, gtHit = 0;
            long totalCandidates = 0;
            int maxCandidates = 0;
            string maxFile = "";
            int[] sourceCounts = new int[4];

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
                GrayHillDefectOptions hillOpt = new GrayHillDefectOptions
                {
                    StandardThreshold = opt.TStd,
                    MinAreaPx2 = opt.MinAreaPx2
                };
                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data, hillOpt, CancellationToken.None);
                double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
                GrayDefectRefineOptions refineOptions = new GrayDefectRefineOptions
                {
                    WeakSpotPeakThreshold = weakPeak,
                    HillStandardThreshold = opt.TStd,
                    RoiBrightnessGray = opt.Brightness,
                    WeakHysteresisLowRatio = lowRatio
                };
                List<GrayRefinedDefectRegion> regions = GrayDefectRefiner.Refine(data, hill, source, refineOptions)
                    ?? new List<GrayRefinedDefectRegion>();
                int nGt = input.Boxes == null ? 0 : input.Boxes.Count;
                bool[] hit = new bool[nGt];
                int hitCount = 0;
                int[] counts = new int[4];
                foreach (GrayRefinedDefectRegion r in regions)
                {
                    if (r == null) continue;
                    counts[Math.Max(0, Math.Min(3, (int)r.Source))]++;
                    for (int g = 0; g < nGt; g++)
                    {
                        if (hit[g]) continue;
                        if (OverlapsRefinedRegion(r, input.Boxes[g])) { hit[g] = true; hitCount++; }
                    }
                }
                string resultText = input.Actual == "OK"
                    ? (regions.Count > 0 ? "待检" : "OK")
                    : (regions.Count > 0 ? "NG" : "OK");
                if (exportImages)
                {
                    string imagesRoot = Path.Combine(outDir, "images");
                    if (tag != "default") imagesRoot = Path.Combine(imagesRoot, tag);
                    string safeGroup = input.Group;
                    foreach (char ch in Path.GetInvalidFileNameChars()) safeGroup = safeGroup.Replace(ch, '_');
                    string outImg = Path.Combine(imagesRoot, resultText, safeGroup, name);
                    SaveWeakAnnotated(input.File, outImg, opt.PreviewWidth, w, h, roiX0, roiX1, regions);
                }
                AppendWeakRegionCsvRows(regionCsvRows, input.Group, name, tag, resultText, regions);
                images++;
                if (input.Actual == "OK")
                {
                    okImages++;
                    if (regions.Count > 0) okFp++;
                }
                else
                {
                    defectImages++;
                    if (regions.Count > 0) detected++;
                }
                gtTotal += nGt;
                gtHit += hitCount;
                totalCandidates += regions.Count;
                for (int i = 0; i < 4; i++) sourceCounts[i] += counts[i];
                if (regions.Count > maxCandidates)
                {
                    maxCandidates = regions.Count;
                    maxFile = input.Group + "/" + name;
                }
                details.Add(string.Format(CultureInfo.InvariantCulture,
                    "[{0}] {1}/{2} refined={3} H/W/S/O={4}/{5}/{6}/{7} gt={8}/{9}",
                    input.Actual, input.Group, name, regions.Count,
                    counts[0], counts[1], counts[2], counts[3], hitCount, nGt));
            }
            string summary = string.Format(CultureInfo.InvariantCulture,
                "weak-hysteresis[{0}] lowRatio={1:F2} images={2} OK={3} defect={4} okFP={5}/{3} defectHit={6}/{4} " +
                "gtHit={7}/{8} candidates={9} avg={10:F2} max={11} ({12}) srcHill={13} srcWeak={14} srcSliver={15} srcOverflow={16}",
                tag, lowRatio, images, okImages, defectImages, okFp, detected, gtHit, gtTotal,
                totalCandidates, images > 0 ? (double)totalCandidates / images : 0.0,
                maxCandidates, maxFile, sourceCounts[0], sourceCounts[1], sourceCounts[2], sourceCounts[3]);
            Console.WriteLine(summary);
            File.WriteAllLines(Path.Combine(outDir, "weak_hysteresis_details_" + tag + ".txt"), details, new UTF8Encoding(false));
            File.WriteAllLines(Path.Combine(outDir, "weak_hysteresis_regions_" + tag + ".csv"), regionCsvRows, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "weak_hysteresis_summary_" + tag + ".txt"), summary + Environment.NewLine, new UTF8Encoding(false));
        }

        private static string WeakSourceTag(GrayRefinedRegionSource source)
        {
            switch (source)
            {
                case GrayRefinedRegionSource.Hill: return "H";
                case GrayRefinedRegionSource.WeakBlob: return "W";
                case GrayRefinedRegionSource.VerticalSliver: return "S";
                case GrayRefinedRegionSource.EdgeDarkBand: return "O";
                default: return "?";
            }
        }

        private static void AppendWeakRegionCsvRows(List<string> rows, string group, string file,
            string variant, string result, List<GrayRefinedDefectRegion> regions)
        {
            if (regions == null) return;
            int index = 0;
            foreach (GrayRefinedDefectRegion r in regions)
            {
                if (r == null) continue;
                index++;
                rows.Add(string.Join(",", new string[]
                {
                    Csv(group), Csv(file), variant, result,
                    index.ToString(CultureInfo.InvariantCulture), WeakSourceTag(r.Source),
                    r.IsLight ? "1" : "0",
                    r.Row1.ToString(CultureInfo.InvariantCulture), r.Col1.ToString(CultureInfo.InvariantCulture),
                    r.Row2.ToString(CultureInfo.InvariantCulture), r.Col2.ToString(CultureInfo.InvariantCulture),
                    r.PeakRow.ToString(CultureInfo.InvariantCulture), r.PeakCol.ToString(CultureInfo.InvariantCulture),
                    r.PeakHeight.ToString("F4", CultureInfo.InvariantCulture),
                    r.SignedPeak.ToString("F4", CultureInfo.InvariantCulture),
                    r.Score.ToString("F4", CultureInfo.InvariantCulture),
                    r.HillCells.ToString(CultureInfo.InvariantCulture)
                }));
            }
        }

        /// <summary>保存迁移后候选标注图，标签包含候选序号、来源、极性和分数。</summary>
        private static void SaveWeakAnnotated(string originalPath, string outPath, int previewWidth,
            int origW, int origH, int roiX0, int roiX1, List<GrayRefinedDefectRegion> regions)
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
                            if (regions != null)
                            {
                                int index = 0;
                                foreach (GrayRefinedDefectRegion region in regions)
                                {
                                    if (region == null) continue;
                                    index++;
                                    Color color = region.IsLight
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
                                    string label = "#" + index.ToString(CultureInfo.InvariantCulture)
                                        + " " + WeakSourceTag(region.Source)
                                        + " " + (region.IsLight ? "亮" : "暗")
                                        + " " + region.Score.ToString("0.00", CultureInfo.InvariantCulture);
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
                    }
                    SaveJpeg(dst, outPath, 88L);
                }
            }
        }
    }
}
