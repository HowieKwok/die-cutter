using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
#if DEFECTCOAT
using Plugin.DefectCoat.Core.Visualization;
#elif FASTDEFECTCOAT
using Plugin.FastDefectCoat.Core.Visualization;
#else
using Plugin.BatchDefectCoat.Core.Visualization;
#endif

namespace GraySurfaceHarness
{
    /// <summary>
    /// 三维灰度统计图原图模式局部统计验收 harness：
    /// 验证大小缺陷同框/大ROI降采样/均匀背景/屏蔽无效/浮点单位缩放等数值不变量。
    /// </summary>
    internal static class Program
    {
        private static int failures;

        private static int Main()
        {
            RunCase("mixed-defect-independence", TestMixedDefectIndependence);
            RunCase("large-roi-downsample-preservation", TestLargeRoiDownsamplePreservation);
            RunCase("uniform-and-mask-boundaries", TestUniformAndMaskBoundaries);
            RunCase("float-unit-scale", TestFloatUnitScale);
            RunCase("polarity-symmetry", TestPolaritySymmetry);
            RunCase("illumination-gradient-quiet", TestIlluminationGradientQuiet);
            RunCase("all-masked-empty", TestAllMaskedEmpty);
            RunCase("local-invalid-mask-halo", TestLocalInvalidAndMaskHalo);
            RunCase("heavy-mask-small-valid", TestHeavyMaskSmallValid);
            RunCase("float-masked-extreme-unit", TestFloatMaskedExtremeUnitScale);
            RunCase("mask-boundary-alignment", TestMaskBoundaryAlignment);
            RunCase("small-roi-noisy-defect", TestSmallRoiNoisyDefect);
            RunCase("masked-nan-overlap-count", TestMaskedNanOverlapCount);
            RunCase("thin-valid-strip", TestThinValidStrip);
            RunCase("partial-nan-block-invalid", TestPartialNanBlockInvalid);
            RunCase("tiny-magnitude-float", TestTinyMagnitudeFloat);
            RunCase("hill-defect-contrast", TestHillDefectContrast);
#if FASTDEFECTCOAT
            RunCase("hill-defect-adaptive", TestHillDefectAdaptive);
#else
            RunCase("hill-defect-basic-rules", TestHillDefectBasicRules);
            RunCase("hill-defect-boundary-mask", TestHillDefectBoundaryAndMask);
            RunCase("hill-defect-empty-determinism", TestHillDefectEmptyAndDeterminism);
            RunCase("hill-defect-performance", TestHillDefectPerformance);
            RunCase("hill-defect-polarity-image", TestHillDefectPolarityImage);
            RunCase("hill-defect-min-area", TestHillDefectMinArea);
            RunCase("hill-defect-no-spot-matched", TestHillDefectNoSpotMatched);
#endif
            RunPerformanceProbe();

            Console.WriteLine(failures == 0 ? "ALL PASS" : "FAILURES: " + failures);
            return failures == 0 ? 0 : 1;
        }

        private static void RunCase(string name, Func<bool> test)
        {
            try
            {
                bool ok = test();
                Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
                if (!ok) failures++;
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL " + name + " exception: " + ex.GetType().Name + ": " + ex.Message);
                Console.WriteLine(ex.StackTrace);
            }
        }

        private static void Check(string label, bool condition, string metrics)
        {
            Console.WriteLine("  " + (condition ? "ok   " : "BAD  ") + label + " | " + metrics);
            if (!condition) throw new InvalidOperationException(label + " failed: " + metrics);
        }

        // A1：同一小缺陷放在紧密 ROI 与同时包含大缺陷的混合 ROI，小缺陷高度不得被大缺陷压平。
        private static bool TestMixedDefectIndependence()
        {
            int tightW = 220, tightH = 220;
            byte[] tight = MakeBackground(tightW, tightH, 180, 1.4, 11);
            DrawRect(tight, tightW, 104, 104, 116, 116, 12, 1.4, 11);
            GraySurfaceData tightData = BuildFeature(tight, tightW, tightH, null);
            double tightPeak = PeakHeightInSourceRect(tightData, 96, 96, 124, 124);
            double tightRaw = PeakRawInSourceRect(tightData, 96, 96, 124, 124);

            int mixW = 1200, mixH = 420;
            byte[] mixed = MakeBackground(mixW, mixH, 180, 1.4, 21);
            // 大缺陷 +80，100x100
            DrawRect(mixed, mixW, 250, 760, 350, 860, 80, 1.4, 21);
            // 小缺陷 +12，12x12，远离大缺陷
            DrawRect(mixed, mixW, 205, 150, 217, 162, 12, 1.4, 21);
            GraySurfaceData mixedData = BuildFeature(mixed, mixW, mixH, null);
            double mixedPeak = PeakHeightInSourceRect(mixedData, 197, 142, 225, 170);
            double mixedRaw = PeakRawInSourceRect(mixedData, 197, 142, 225, 170);
            double bigPeak = PeakHeightInSourceRect(mixedData, 240, 750, 360, 870);

            Console.WriteLine("  metrics: tightPeak=" + tightPeak.ToString("F3") + " mixedPeak=" + mixedPeak.ToString("F3")
                + " ratio=" + (tightPeak > 1e-9 ? (mixedPeak / tightPeak).ToString("F3") : "nan")
                + " tightRaw=" + tightRaw.ToString("F3") + " mixedRaw=" + mixedRaw.ToString("F3")
                + " bigPeak=" + bigPeak.ToString("F3"));
            Check("small defect peak preserved in mixed ROI",
                mixedPeak >= 0.45 && tightPeak > 1e-9 && mixedPeak >= 0.60 * tightPeak,
                "mixedPeak=" + mixedPeak.ToString("F3") + " tightPeak=" + tightPeak.ToString("F3"));
            Check("small defect raw feature preserved in mixed ROI",
                tightRaw > 1e-9 && mixedRaw >= 0.60 * tightRaw,
                "mixedRaw=" + mixedRaw.ToString("F3") + " tightRaw=" + tightRaw.ToString("F3"));
            Check("big defect saturates near 1", bigPeak >= 0.85, "bigPeak=" + bigPeak.ToString("F3"));
            return true;
        }

        // A2：大 ROI 面积平均会吞掉小缺陷，要求极值通道保留原始特征与高度。
        private static bool TestLargeRoiDownsamplePreservation()
        {
            int tightW = 140, tightH = 140;
            byte[] tight = MakeBackground(tightW, tightH, 180, 1.2, 31);
            DrawRect(tight, tightW, 68, 68, 72, 72, 15, 1.2, 31); // 4x4 小缺陷
            GraySurfaceData tightData = BuildFeature(tight, tightW, tightH, null);
            double tightRaw = PeakRawInSourceRect(tightData, 60, 60, 80, 80);
            double tightPeak = PeakHeightInSourceRect(tightData, 60, 60, 80, 80);

            int largeW = 2400, largeH = 1800;
            byte[] large = MakeBackground(largeW, largeH, 180, 1.2, 41);
            DrawRect(large, largeW, 1198, 898, 1202, 902, 15, 1.2, 41);
            Stopwatch sw = Stopwatch.StartNew();
            GraySurfaceData largeData = BuildFeature(large, largeW, largeH, null);
            sw.Stop();
            double largeRaw = PeakRawInSourceRect(largeData, 1170, 870, 1230, 930);
            double largePeak = PeakHeightInSourceRect(largeData, 1170, 870, 1230, 930);
            Console.WriteLine("  metrics: tightRaw=" + tightRaw.ToString("F3") + " largeRaw=" + largeRaw.ToString("F3")
                + " rawRatio=" + (tightRaw > 1e-9 ? (largeRaw / tightRaw).ToString("F3") : "nan")
                + " tightPeak=" + tightPeak.ToString("F3") + " largePeak=" + largePeak.ToString("F3")
                + " buildMs=" + sw.ElapsedMilliseconds);
            Check("large ROI keeps small defect raw feature",
                largeRaw >= 0.60 * tightRaw && largeRaw >= 3.0,
                "largeRaw=" + largeRaw.ToString("F3") + " tightRaw=" + tightRaw.ToString("F3"));
            Check("large ROI keeps small defect height", largePeak >= 0.45, "largePeak=" + largePeak.ToString("F3"));
            return true;
        }

        // A3：均匀/屏蔽/无效/小图/极端长宽比边界。
        private static bool TestUniformAndMaskBoundaries()
        {
            // 常数均匀图高度严格为 0
            byte[] constant = new byte[160 * 120];
            for (int i = 0; i < constant.Length; i++) constant[i] = 180;
            GraySurfaceData constData = BuildFeature(constant, 160, 120, null);
            double constMax = MaxAbsHeight(constData);
            Check("constant image flat", constMax <= 1e-6, "maxAbs=" + constMax.ToString("E3"));

            // 带噪均匀图不得形成明显连通假峰
            byte[] noisy = MakeBackground(200, 200, 180, 1.2, 51);
            GraySurfaceData noisyData = BuildFeature(noisy, 200, 200, null);
            double noisyMax = MaxAbsHeight(noisyData);
            if (noisyMax > 0.45) PrintPeakDiagnostics("noisy", noisyData);
            Check("noisy uniform no prominent peak", noisyMax <= 0.45, "maxAbs=" + noisyMax.ToString("F3"));

            // 屏蔽区域内缺陷应置平；屏蔽矩形外仍可出峰
            byte[] maskedImage = MakeBackground(220, 160, 180, 1.4, 61);
            DrawRect(maskedImage, 220, 40, 50, 100, 110, 30, 1.4, 61);
            DrawRect(maskedImage, 220, 50, 150, 70, 170, 16, 1.4, 61);
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(30, 30, 120, 120) };
            GraySurfaceData maskedData = BuildFeature(maskedImage, 220, 160, masks);
            double insideMask = PeakHeightInSourceRect(maskedData, 45, 55, 95, 105);
            double outsideMask = PeakHeightInSourceRect(maskedData, 45, 145, 75, 175);
            Check("masked defect flattened", insideMask <= 1e-6, "insideMask=" + insideMask.ToString("F3"));
            Check("unmasked defect still visible", outsideMask >= 0.45, "outsideMask=" + outsideMask.ToString("F3"));

            // 全 NaN 浮点源不崩溃
            int nanN = 64 * 48;
            float[] nans = new float[nanN];
            for (int i = 0; i < nanN; i++) nans[i] = float.NaN;
            GrayRoiSource nanSource = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = 64, Height = 48, Gray = nans };
            GraySurfaceData nanData = GraySurfaceNormalizer.Build(nanSource, null, 128);
            Check("all-NaN source handled", nanData.IsEmpty || nanData.IsFlat, "IsEmpty=" + nanData.IsEmpty + " IsFlat=" + nanData.IsFlat);

            // 小 ROI 与极端长宽比
            byte[] tiny = MakeBackground(4, 4, 180, 1.0, 71);
            GraySurfaceData tinyData = BuildFeature(tiny, 4, 4, null);
            Check("tiny ROI finite", AllFinite(tinyData.Heights) && !tinyData.IsEmpty, "grid=" + tinyData.GridWidth + "x" + tinyData.GridHeight);
            byte[] strip = MakeBackground(300, 4, 180, 1.0, 72);
            GraySurfaceData stripData = BuildFeature(strip, 300, 4, null);
            Check("extreme aspect finite", AllFinite(stripData.Heights), "grid=" + stripData.GridWidth + "x" + stripData.GridHeight);
            return true;
        }

        // A4：非 byte 浮点输入按单位缩放，不应被固定最小死区压平。
        private static bool TestFloatUnitScale()
        {
            int w = 180, h = 150;
            float[] img = new float[w * h];
            Random rnd = new Random(81);
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    double noise = (rnd.NextDouble() * 2.0 - 1.0) * 0.003;
                    double v = 0.5 + noise;
                    if (r >= 70 && r < 82 && c >= 80 && c < 92) v += 0.03;
                    img[r * w + c] = (float)v;
                }
            }
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, Gray = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128);
            double peak = PeakHeightInSourceRect(data, 72, 62, 90, 90);
            double raw = PeakRawInSourceRect(data, 72, 62, 90, 90);
            Console.WriteLine("  metrics: floatPeak=" + peak.ToString("F3") + " floatRaw=" + raw.ToString("E3"));
            Check("float 0..1 defect visible", peak >= 0.45 && raw >= 0.01, "peak=" + peak.ToString("F3") + " raw=" + raw.ToString("E3"));
            return true;
        }

        // A1 补充：亮暗极性对称，背景基本保持平滑。
        private static bool TestPolaritySymmetry()
        {
            int w = 260, h = 180;
            byte[] img = MakeBackground(w, h, 180, 1.3, 91);
            DrawRect(img, w, 40, 70, 56, 86, 14, 1.3, 91);
            DrawRect(img, w, 70, 180, 86, 196, -14, 1.3, 91);
            GraySurfaceData data = BuildFeature(img, w, h, null);
            double pos = PeakHeightInSourceRect(data, 34, 64, 62, 92);
            double neg = -MinHeightInSourceRect(data, 64, 174, 92, 202);
            double bg = MaxAbsHeightInSourceRect(data, 20, 90, 60, 150);
            Console.WriteLine("  metrics: pos=" + pos.ToString("F3") + " neg=" + neg.ToString("F3") + " bg=" + bg.ToString("F3"));
            if (bg > 0.10) PrintPeakDiagnostics("polarity-bg", data);
            Check("bright/dark polarity symmetric", pos >= 0.45 && neg >= 0.45 && Math.Abs(pos - neg) <= 0.35 * Math.Max(pos, neg),
                "pos=" + pos.ToString("F3") + " neg=" + neg.ToString("F3"));
            Check("background quiet", bg <= 0.10, "bg=" + bg.ToString("F3"));
            return true;
        }

        // A3：缓慢照明梯度不应形成假峰/局部参数不应出现块状跳变。
        private static bool TestIlluminationGradientQuiet()
        {
            int w = 300, h = 200;
            byte[] img = new byte[w * h];
            Random rnd = new Random(111);
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    double baseV = 120.0 + 80.0 * c / (w - 1);
                    double n = (rnd.NextDouble() * 2 - 1) * 1.0;
                    byte v = (byte)Math.Max(0, Math.Min(255, Math.Round(baseV + n)));
                    img[r * w + c] = v;
                }
            }
            GraySurfaceData data = BuildFeature(img, w, h, null);
            double maxH = MaxAbsHeight(data);
            double maxParamJump = 0;
            if (data.FeatureLocalField != null && data.FeatureWidth > 0)
            {
                for (int r = 0; r < data.FeatureHeight; r++)
                {
                    for (int c = 0; c + 1 < data.FeatureWidth; c++)
                    {
                        data.FeatureLocalField.Sample(c, r, out GrayLocalParams a);
                        data.FeatureLocalField.Sample(c + 1, r, out GrayLocalParams b);
                        double jump = Math.Abs(a.Sigma - b.Sigma) + Math.Abs(a.DeadbandHigh - b.DeadbandHigh);
                        if (jump > maxParamJump) maxParamJump = jump;
                    }
                }
            }
            Console.WriteLine("  metrics: gradientMaxH=" + maxH.ToString("F3") + " maxParamJump=" + maxParamJump.ToString("F3"));
            if (maxH > 0.10) PrintPeakDiagnostics("gradient", data);
            Check("illumination gradient quiet", maxH <= 0.10, "maxH=" + maxH.ToString("F3"));
            Check("local parameter field continuous", maxParamJump <= 1.0, "maxParamJump=" + maxParamJump.ToString("F3"));
            return true;
        }

        private static bool TestAllMaskedEmpty()
        {
            int w = 60, h = 40;
            byte[] img = MakeBackground(w, h, 180, 1.0, 121);
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 0, h - 1, w - 1) };
            GraySurfaceData data = BuildFeature(img, w, h, masks);
            Check("all masked empty", data.IsEmpty, "IsEmpty=" + data.IsEmpty);
            return true;
        }

        // A3：局部 NaN 空洞与缺陷贴屏蔽边界不产生光晕；TryGetFeatureInfoAt 对无效像素返回 false。
        private static bool TestLocalInvalidAndMaskHalo()
        {
            int w = 120, h = 120;
            float[] img = new float[w * h];
            Random rnd = new Random(131);
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                    img[r * w + c] = (float)(0.5 + (rnd.NextDouble() * 2 - 1) * 0.002);
            }
            for (int r = 50; r < 56; r++)
                for (int c = 50; c < 56; c++) img[r * w + c] = float.NaN;
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, Gray = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128);
            double holeHalo = MaxAbsHeightInSourceRect(data, 35, 35, 75, 75);
            // 空洞网格本身应置平/屏蔽；周围环带不应出现饱和光晕
            double ringHalo = Math.Max(
                MaxAbsHeightInSourceRect(data, 35, 35, 45, 75),
                MaxAbsHeightInSourceRect(data, 62, 35, 75, 75));
            bool infoInvalid = data.TryGetFeatureInfoAt(53, 53, out double _, out double _, out GrayLocalParams _);
            Check("NaN hole not reported as valid feature", !infoInvalid, "TryGetFeatureInfoAt=" + infoInvalid);
            Check("NaN hole no saturation halo", holeHalo <= 0.35 && ringHalo <= 0.20,
                "holeHalo=" + holeHalo.ToString("F3") + " ringHalo=" + ringHalo.ToString("F3"));

            int bw = 160, bh = 140;
            byte[] bimg = MakeBackground(bw, bh, 180, 1.5, 132);
            DrawRect(bimg, bw, 75, 60, 85, 70, 40, 1.5, 132);
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(50, 50, 80, 80) };
            GraySurfaceData bdata = BuildFeature(bimg, bw, bh, masks);
            double inside = PeakHeightInSourceRect(bdata, 60, 60, 75, 75);
            double outsideHalo = MaxAbsHeightInSourceRect(bdata, 44, 55, 48, 75);
            Check("masked defect flattened", inside <= 1e-6, "inside=" + inside.ToString("F3"));
            Check("mask boundary no halo", outsideHalo <= 0.20, "outsideHalo=" + outsideHalo.ToString("F3"));
            return true;
        }

        // A3/A5：大面积屏蔽只剩小有效区时仍能识别缺陷，且计数不重复。
        private static bool TestHeavyMaskSmallValid()
        {
            int w = 160, h = 120;
            byte[] img = MakeBackground(w, h, 180, 1.2, 141);
            DrawRect(img, w, 50, 130, 70, 146, 20, 1.2, 141);
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 0, h - 1, 129) };
            GraySurfaceData data = BuildFeature(img, w, h, masks);
            double peak = PeakHeightInSourceRect(data, 52, 132, 68, 148);
            Check("heavy mask valid region not empty", !data.IsEmpty && data.ValidPixelCount > 3000,
                "valid=" + data.ValidPixelCount + " masked=" + data.MaskedPixelCount);
            Check("defect visible in small unmasked strip", peak >= 0.45, "peak=" + peak.ToString("F3"));
            return true;
        }

        // A3：浮点图中屏蔽区极端值不应影响单位尺度与缺陷可见性。
        private static bool TestFloatMaskedExtremeUnitScale()
        {
            int w = 120, h = 120;
            float[] img = new float[w * h];
            Random rnd = new Random(151);
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    double v = 0.5 + (rnd.NextDouble() * 2 - 1) * 0.002;
                    if (r >= 50 && r < 62 && c >= 50 && c < 62) v += 0.03;
                    if (r >= 10 && r < 30 && c >= 10 && c < 30) v = 100.0;
                    img[r * w + c] = (float)v;
                }
            }
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, Gray = img };
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 0, h - 1, 40) };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, masks, 128);
            double peak = PeakHeightInSourceRect(data, 52, 52, 60, 60);
            Check("masked extreme does not destroy float unit scale", peak >= 0.45, "peak=" + peak.ToString("F3"));
            return true;
        }

        // A3：降采样屏蔽映射与块边界一致，屏蔽列不误伤相邻块的缺陷。
        private static bool TestMaskBoundaryAlignment()
        {
            int w = 3000, h = 120;
            byte[] img = MakeBackground(w, h, 180, 1.2, 161);
            DrawRect(img, w, 50, 110, 70, 114, 25, 1.2, 161);
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 117, h - 1, 117) };
            GraySurfaceData data = BuildFeature(img, w, h, masks);
            double peak = PeakHeightInSourceRect(data, 50, 108, 70, 116);
            bool maskedInfo = data.TryGetFeatureInfoAt(60, 117, out double _, out double _, out GrayLocalParams _);
            Check("mask boundary mapping keeps adjacent block defect", peak >= 0.45, "peak=" + peak.ToString("F3"));
            Check("single-column mask preserved", !maskedInfo && data.MaskedPixelCount == h,
                "maskedInfo=" + maskedInfo + " maskedPx=" + data.MaskedPixelCount);
            return true;
        }

        // A3：大面积屏蔽只剩极窄有效带时，锚点/单位尺度采样仍覆盖有效像素且缺陷可见。
        private static bool TestThinValidStrip()
        {
            int w = 160, h = 120;
            byte[] img = MakeBackground(w, h, 180, 1.0, 191);
            DrawRect(img, w, 40, 158, 70, 160, 20, 1.0, 191);
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 0, h - 1, 157) };
            GraySurfaceData data = BuildFeature(img, w, h, masks);
            double peak = PeakHeightInSourceRect(data, 42, 158, 68, 159);
            Console.WriteLine("  metrics: thinStripValid=" + data.ValidPixelCount + " peak=" + peak.ToString("F3"));
            Check("thin valid strip defect visible", !data.IsEmpty && peak >= 0.35, "peak=" + peak.ToString("F3"));
            return true;
        }

        // A3/A4：降采样块含局部 NaN 时该块无效并标记屏蔽网格，远处有效缺陷仍可见。
        private static bool TestPartialNanBlockInvalid()
        {
            int w = 1200, h = 300;
            float[] img = new float[w * h];
            Random rnd = new Random(201);
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    double v = 0.5 + (rnd.NextDouble() * 2 - 1) * 0.002;
                    if (r >= 150 && r < 170 && c >= 600 && c < 620) v += 0.03;
                    img[r * w + c] = (float)v;
                }
            }
            img[100 * w + 100] = float.NaN;
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, Gray = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128);
            bool sameBlockValid = data.TryGetFeatureInfoAt(100, 101, out double _, out double _, out GrayLocalParams _);
            double peak = PeakHeightInSourceRect(data, 152, 602, 168, 618);
            Check("partial NaN block marked invalid", !sameBlockValid && data.Masked[10, 10],
                "infoValid=" + sameBlockValid + " maskedCell=" + data.Masked[10, 10]);
            Check("remote defect visible with partial NaN", peak >= 0.45, "peak=" + peak.ToString("F3"));
            return true;
        }

        // A3：极小量级浮点输入不被绝对 1e-6 单位下限压平。
        private static bool TestTinyMagnitudeFloat()
        {
            int w = 160, h = 120;
            float[] img = new float[w * h];
            Random rnd = new Random(211);
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    double v = 1e-5 + (rnd.NextDouble() * 2 - 1) * 2e-8;
                    if (r >= 50 && r < 65 && c >= 70 && c < 85) v += 3e-7;
                    img[r * w + c] = (float)v;
                }
            }
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, Gray = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128);
            double peak = PeakHeightInSourceRect(data, 52, 72, 63, 83);
            Console.WriteLine("  metrics: tinyMagnitudePeak=" + peak.ToString("F3"));
            Check("tiny magnitude float defect visible", peak >= 0.45, "peak=" + peak.ToString("F3"));
            return true;
        }

        // A3：小 ROI 带噪带缺陷不能用固定下限放大噪声或吞掉缺陷。
        private static bool TestSmallRoiNoisyDefect()
        {
            int w = 8, h = 8;
            byte[] img = MakeBackground(w, h, 180, 1.0, 171);
            DrawRect(img, w, 3, 3, 5, 5, 12, 1.0, 171);
            GraySurfaceData data = BuildFeature(img, w, h, null);
            double peak = PeakHeightInSourceRect(data, 3, 3, 4, 4);
            double bg = MaxAbsHeightInSourceRect(data, 0, 0, 1, 1);
            Console.WriteLine("  metrics: smallPeak=" + peak.ToString("F3") + " smallBg=" + bg.ToString("F3"));
            if (bg > 0.20 && data.SourceFeatureHeight != null)
            {
                for (int r = 0; r < 3; r++)
                {
                    for (int c = 0; c < 3; c++)
                    {
                        double z = data.SourceFeatureHeight[r * data.FeatureWidth + c];
                        if (Math.Abs(z) > 0.20)
                        {
                            data.FeatureLocalField.Sample(c, r, out GrayLocalParams p);
                            double raw = data.SourceFeature[r * data.FeatureWidth + c];
                            Console.WriteLine("  smallBgCell r=" + r + " c=" + c + " z=" + z.ToString("F3")
                                + " raw=" + raw.ToString("F3") + " db=-" + p.DeadbandLow.ToString("F3") + "/+"
                                + p.DeadbandHigh.ToString("F3") + " sigma=" + p.Sigma.ToString("F3")
                                + " gate=" + p.EdgeGate.ToString("F3"));
                        }
                    }
                }
            }
            Check("small noisy ROI defect visible", peak >= 0.30 && peak <= 1.0, "peak=" + peak.ToString("F3"));
            Check("small noisy ROI background quiet", bg <= 0.20, "bg=" + bg.ToString("F3"));
            return true;
        }

        // A3：屏蔽区内的 NaN 与屏蔽计数不重复，区外有效区域不被判空。
        private static bool TestMaskedNanOverlapCount()
        {
            int w = 100, h = 80;
            float[] img = new float[w * h];
            Random rnd = new Random(181);
            for (int r = 0; r < h; r++)
            {
                for (int c = 0; c < w; c++)
                {
                    double v = 0.5 + (rnd.NextDouble() * 2 - 1) * 0.002;
                    if (r >= 40 && r < 52 && c >= 68 && c < 82) v += 0.03;
                    img[r * w + c] = (float)v;
                }
            }
            for (int r = 10; r < 25; r++)
                for (int c = 5; c < 30; c++) img[r * w + c] = float.NaN;
            List<RoiRect> masks = new List<RoiRect> { new RoiRect(0, 0, h - 1, 59) };
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, Gray = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, masks, 128);
            double peak = PeakHeightInSourceRect(data, 42, 70, 50, 80);
            Console.WriteLine("  metrics: maskedNanValid=" + data.ValidPixelCount + " masked=" + data.MaskedPixelCount
                + " peak=" + peak.ToString("F3"));
            Check("masked NaN does not empty valid region", !data.IsEmpty && data.ValidPixelCount > 3000,
                "valid=" + data.ValidPixelCount);
            Check("masked NaN region defect visible", peak >= 0.45, "peak=" + peak.ToString("F3"));
            return true;
        }

        // 对比度开放：1.0 与旧默认 6.0 等价，越大山丘越高，均匀图仍为平地。
        private static bool TestHillDefectContrast()
        {
            int w = 160, h = 160;
            byte[] img = MakeBackground(w, h, 180, 1.4, 701);
            DrawRect(img, w, 64, 64, 96, 96, 18, 1.4, 701);
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img };
            GraySurfaceData baseline = GraySurfaceNormalizer.Build(src, null, 128);
            GraySurfaceData same = GraySurfaceNormalizer.Build(src, null, 128, default(System.Threading.CancellationToken), 1.0);
            GraySurfaceData higher = GraySurfaceNormalizer.Build(src, null, 128, default(System.Threading.CancellationToken), 2.0);
            GraySurfaceData lower = GraySurfaceNormalizer.Build(src, null, 128, default(System.Threading.CancellationToken), 0.5);
            double basePeak = PeakHeightInSourceRect(baseline, 60, 60, 100, 100);
            double samePeak = PeakHeightInSourceRect(same, 60, 60, 100, 100);
            double higherPeak = PeakHeightInSourceRect(higher, 60, 60, 100, 100);
            double lowerPeak = PeakHeightInSourceRect(lower, 60, 60, 100, 100);
            Console.WriteLine("  metrics: basePeak=" + basePeak.ToString("F3") + " samePeak=" + samePeak.ToString("F3")
                + " higherPeak=" + higherPeak.ToString("F3") + " lowerPeak=" + lowerPeak.ToString("F3"));
            Check("contrast default equals baseline", basePeak > 0.1 && Math.Abs(basePeak - samePeak) < 1e-6,
                "base=" + basePeak.ToString("F4") + " same=" + samePeak.ToString("F4"));
            Check("higher contrast raises hill", higherPeak > basePeak,
                "higher=" + higherPeak.ToString("F3") + " base=" + basePeak.ToString("F3"));
            Check("lower contrast lowers hill", lowerPeak < basePeak,
                "lower=" + lowerPeak.ToString("F3") + " base=" + basePeak.ToString("F3"));

            byte[] flat = new byte[64 * 64];
            for (int i = 0; i < flat.Length; i++) flat[i] = 128;
            GrayRoiSource flatSrc = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = 64, Height = 64, GrayBytes = flat };
            GraySurfaceData flatHigh = GraySurfaceNormalizer.Build(flatSrc, null, 128, default(System.Threading.CancellationToken), 4.0);
            double flatMax = MaxAbsHeight(flatHigh);
            Check("flat stays flat under high contrast", flatMax <= 1e-6, "flatMax=" + flatMax.ToString("E3"));

            double baseDetect = MaxAbsDetectHeightInSourceRect(baseline, 60, 60, 100, 100);
            double highDetect = MaxAbsDetectHeightInSourceRect(higher, 60, 60, 100, 100);
            double lowDetect = MaxAbsDetectHeightInSourceRect(lower, 60, 60, 100, 100);
            Check("detect height invariant to contrast",
                baseDetect > 0.1 && Math.Abs(baseDetect - highDetect) < 1e-6 && Math.Abs(baseDetect - lowDetect) < 1e-6,
                "baseDetect=" + baseDetect.ToString("F4") + " highDetect=" + highDetect.ToString("F4")
                + " lowDetect=" + lowDetect.ToString("F4"));

            GrayHillDefectOptions hillOptions = Options(0.5, 0.25, 10, 0);
            GrayHillDefectResult baseRes = GrayHillDefectAnalyzer.Detect(baseline, hillOptions);
            GrayHillDefectResult highRes = GrayHillDefectAnalyzer.Detect(higher, hillOptions);
            GrayHillDefectResult lowRes = GrayHillDefectAnalyzer.Detect(lower, hillOptions);
            bool sameLabels = baseRes.RegionCount > 0
                && baseRes.RegionCount == highRes.RegionCount && baseRes.RegionCount == lowRes.RegionCount
                && SameLabels(baseRes.Labels, highRes.Labels) && SameLabels(baseRes.Labels, lowRes.Labels);
            Check("hill detection invariant to contrast", sameLabels,
                "regions=" + baseRes.RegionCount + "/" + highRes.RegionCount + "/" + lowRes.RegionCount);
            return true;
        }

        private static bool SameLabels(int[,] a, int[,] b)
        {
            if (a == null || b == null || a.GetLength(0) != b.GetLength(0) || a.GetLength(1) != b.GetLength(1))
                return false;
            for (int r = 0; r < a.GetLength(0); r++)
                for (int c = 0; c < a.GetLength(1); c++)
                    if (a[r, c] != b[r, c]) return false;
            return true;
        }

        private static GraySurfaceData SyntheticSurface(int gw, int gh, int srcW, int srcH, float[,] heights, bool[,] masked = null)
        {
            return new GraySurfaceData
            {
                GridWidth = gw,
                GridHeight = gh,
                SourceRow0 = 0,
                SourceCol0 = 0,
                SourceWidth = srcW,
                SourceHeight = srcH,
                Heights = heights,
                Masked = masked ?? new bool[gh, gw],
                IsEmpty = false,
                IsFlat = false
            };
        }

        private static GrayHillDefectOptions Options(double tstd, double tmin, int r, long minAreaPx2 = 0)
        {
#if FASTDEFECTCOAT
            // FastDefectCoat 已改为自适应低阈值，tmin/r 参数仅保留以兼容旧用例签名
            return new GrayHillDefectOptions
            {
                StandardThreshold = tstd,
                MinAreaPx2 = minAreaPx2
            };
#else
            return new GrayHillDefectOptions
            {
                StandardThreshold = tstd,
                MinThreshold = tmin,
                IntervalPx = r,
                MinAreaPx2 = minAreaPx2
            };
#endif
        }

#if FASTDEFECTCOAT
        // 自适应滞回判定验收：种子门限、背景自动低阈值、连通/屏蔽阻断、空图与极小阈值边界。
        private static bool TestHillDefectAdaptive()
        {
            float[,] h = new float[9, 9];
            h[4, 4] = 0.9f;
            h[3, 3] = 0.4f;
            h[2, 2] = -0.4f;
            h[8, 0] = 0.4f;
            GrayHillDefectResult result = GrayHillDefectAnalyzer.Detect(SyntheticSurface(9, 9, 90, 90, h), Options(0.6, 0.2, 2));
            int seed = result.Labels[4, 4];
            Check("adaptive seed labeled and low in range",
                seed > 0 && result.AdaptiveLowThreshold > 0 && result.AdaptiveLowThreshold < 0.6,
                "seedLabel=" + seed + " low=" + result.AdaptiveLowThreshold.ToString("F4"));
            Check("adaptive weak diagonal chain merged",
                result.Labels[3, 3] == seed && result.Labels[2, 2] == seed,
                "l3,3=" + result.Labels[3, 3] + " l2,2=" + result.Labels[2, 2]);
            Check("adaptive seedless weak hill excluded", result.Labels[8, 0] == 0,
                "label=" + result.Labels[8, 0]);

            float[,] hm = new float[5, 7];
            hm[2, 2] = 0.9f;
            hm[2, 3] = 0.4f;
            hm[2, 4] = 0.9f;
            bool[,] mask = new bool[5, 7];
            mask[2, 3] = true;
            GrayHillDefectResult maskedRes = GrayHillDefectAnalyzer.Detect(
                SyntheticSurface(7, 5, 70, 50, hm, mask), Options(0.6, 0.2, 2));
            Check("adaptive mask blocks bridge",
                maskedRes.Regions.Count == 2 && maskedRes.Labels[2, 3] == 0,
                "regions=" + maskedRes.Regions.Count + " mid=" + maskedRes.Labels[2, 3]);

            float[,] exact = new float[5, 5];
            exact[2, 2] = 0.5f;
            GrayHillDefectResult exactRes = GrayHillDefectAnalyzer.Detect(SyntheticSurface(5, 5, 50, 50, exact), Options(0.5, 0.25, 2));
            Check("adaptive strict greater seed boundary",
                exactRes.Regions.Count == 0 && exactRes.AdaptiveLowThreshold > 0 && exactRes.AdaptiveLowThreshold < 0.5,
                "regions=" + exactRes.Regions.Count + " low=" + exactRes.AdaptiveLowThreshold.ToString("F4"));

            float[,] zero = new float[4, 4];
            GrayHillDefectResult flatRes = GrayHillDefectAnalyzer.Detect(SyntheticSurface(4, 4, 40, 40, zero), Options(0.5, 0.25, 2));
            Check("adaptive flat returns empty", flatRes.Regions.Count == 0, "regions=" + flatRes.Regions.Count);
            GrayHillDefectResult nullRes = GrayHillDefectAnalyzer.Detect(null, Options(0.5, 0.25, 2));
            Check("adaptive null returns empty with low",
                nullRes.Regions.Count == 0 && nullRes.AdaptiveLowThreshold > 0 && nullRes.AdaptiveLowThreshold < 0.5,
                "low=" + nullRes.AdaptiveLowThreshold.ToString("F4"));

            float[,] area = new float[5, 5];
            area[2, 2] = 0.9f;
            GraySurfaceData areaData = SyntheticSurface(5, 5, 50, 50, area);
            GrayHillDefectResult keepRes = GrayHillDefectAnalyzer.Detect(areaData, Options(0.6, 0.2, 2, 99));
            GrayHillDefectResult dropRes = GrayHillDefectAnalyzer.Detect(areaData, Options(0.6, 0.2, 2, 100));
            Check("adaptive minArea strict boundary",
                keepRes.Regions.Count == 1 && dropRes.Regions.Count == 0,
                "keep=" + keepRes.Regions.Count + " drop=" + dropRes.Regions.Count);

            float[,] tiny = new float[16, 16];
            tiny[8, 8] = 0.9f;
            GraySurfaceData tinyData = SyntheticSurface(16, 16, 160, 160, tiny);
            GrayHillDefectResult p1 = GrayHillDefectAnalyzer.Detect(tinyData, Options(1e-4, 0, 0));
            GrayHillDefectResult p2 = GrayHillDefectAnalyzer.Detect(tinyData, Options(1e-6, 0, 0));
            GrayHillDefectResult p0 = GrayHillDefectAnalyzer.Detect(tinyData, Options(0, 0, 0));
            Check("adaptive tiny/zero threshold low range",
                p1.AdaptiveLowThreshold > 0 && p1.AdaptiveLowThreshold < 1e-4
                && p2.AdaptiveLowThreshold > 0 && p2.AdaptiveLowThreshold < 1e-6
                && Math.Abs(p0.AdaptiveLowThreshold) <= 1e-12
                && p1.Regions.Count == 1 && p2.Regions.Count == 1 && p0.Regions.Count == 1,
                "low=" + p1.AdaptiveLowThreshold.ToString("E3") + "/" + p2.AdaptiveLowThreshold.ToString("E3")
                + "/" + p0.AdaptiveLowThreshold.ToString("E3"));
            return true;
        }
#endif

        // 规则：斜向断续链、X 型分支、亮暗绝对值合并、递归传播、阈值相等与严格大于。
        private static bool TestHillDefectBasicRules()
        {
            float[,] h = new float[9, 9];
            h[4, 4] = 0.9f;      // 种子
            h[3, 3] = 0.4f;      // 斜向弱山丘
            h[2, 2] = -0.4f;     // 暗向按绝对值参与
            h[3, 5] = 0.4f;      // X 型四臂
            h[5, 3] = 0.4f;
            h[5, 5] = 0.4f;
            h[2, 6] = 0.4f;      // 斜向延伸
            h[8, 0] = 0.4f;      // 无种子的独立弱山丘
            GraySurfaceData data = SyntheticSurface(9, 9, 90, 90, h);
            GrayHillDefectResult result = GrayHillDefectAnalyzer.Detect(data, Options(0.6, 0.2, 2));
            int seedLabel = result.Labels[4, 4];
            Check("seed labeled", seedLabel > 0, "label=" + seedLabel);
            Check("slanted chain merged", result.Labels[3, 3] == seedLabel && result.Labels[2, 2] == seedLabel,
                "l3,3=" + result.Labels[3, 3] + " l2,2=" + result.Labels[2, 2]);
            Check("X shape branches merged", result.Labels[3, 5] == seedLabel && result.Labels[5, 3] == seedLabel
                && result.Labels[5, 5] == seedLabel && result.Labels[2, 6] == seedLabel,
                "labels=" + result.Labels[3, 5] + "," + result.Labels[5, 3] + "," + result.Labels[5, 5] + "," + result.Labels[2, 6]);
            Check("seedless weak hill not defect", result.Labels[8, 0] == 0, "label=" + result.Labels[8, 0]);

            float[,] t = new float[5, 5];
            t[2, 2] = 0.5f;
            GraySurfaceData exact = SyntheticSurface(5, 5, 50, 50, t);
            GrayHillDefectResult exactResult = GrayHillDefectAnalyzer.Detect(exact, Options(0.5, 0.25, 2));
            Check("strict greater seed boundary", exactResult.Labels[2, 2] == 0, "label=" + exactResult.Labels[2, 2]);

            float[,] eq = new float[5, 7];
            eq[2, 1] = 0.9f;
            eq[2, 2] = 0.4f;
            GrayHillDefectResult eqResult = GrayHillDefectAnalyzer.Detect(SyntheticSurface(7, 5, 70, 50, eq), Options(0.5, 0.5, 2));
            Check("Tmin==Tstd excludes lower hill", eqResult.Labels[2, 1] > 0 && eqResult.Labels[2, 2] == 0,
                "seed=" + eqResult.Labels[2, 1] + " weak=" + eqResult.Labels[2, 2]);
            return true;
        }

        // 边界与屏蔽：R=0/1/2 距离语义、屏蔽屏障、谷底桥接、三段递归合并。
        private static bool TestHillDefectBoundaryAndMask()
        {
            float[,] h0 = new float[5, 5];
            h0[2, 2] = 0.9f;
            h0[2, 3] = 0.4f;
            GrayHillDefectResult r0 = GrayHillDefectAnalyzer.Detect(SyntheticSurface(5, 5, 50, 50, h0), Options(0.6, 0.2, 0));
            Check("R=0 only seed", r0.Labels[2, 2] > 0 && r0.Labels[2, 3] == 0,
                "seed=" + r0.Labels[2, 2] + " weak=" + r0.Labels[2, 3]);

            float[,] h1 = new float[5, 7];
            h1[2, 2] = 0.9f;
            h1[2, 3] = 0.4f;
            GrayHillDefectResult r1 = GrayHillDefectAnalyzer.Detect(SyntheticSurface(7, 5, 70, 50, h1), Options(0.6, 0.2, 1));
            Check("R=1 cardinal connects", r1.Labels[2, 2] > 0 && r1.Labels[2, 3] == r1.Labels[2, 2],
                "seed=" + r1.Labels[2, 2] + " cardinal=" + r1.Labels[2, 3]);

            float[,] hDiag = new float[5, 5];
            hDiag[2, 2] = 0.9f;
            hDiag[3, 3] = 0.4f;
            GrayHillDefectResult r1Diag = GrayHillDefectAnalyzer.Detect(SyntheticSurface(5, 5, 50, 50, hDiag), Options(0.6, 0.2, 1));
            Check("R=1 diagonal blocked", r1Diag.Labels[2, 2] > 0 && r1Diag.Labels[3, 3] == 0,
                "seed=" + r1Diag.Labels[2, 2] + " diag=" + r1Diag.Labels[3, 3]);

            GrayHillDefectResult r2 = GrayHillDefectAnalyzer.Detect(SyntheticSurface(5, 5, 50, 50, hDiag), Options(0.6, 0.2, 2));
            Check("R=2 diagonal connects", r2.Labels[3, 3] == r2.Labels[2, 2] && r2.Labels[3, 3] > 0,
                "seed=" + r2.Labels[2, 2] + " diag=" + r2.Labels[3, 3]);

            float[,] hm = new float[3, 5];
            hm[1, 1] = 0.9f;
            hm[1, 3] = 0.4f;
            hm[1, 2] = 0.9f; // 即使屏蔽格高度很高也不能被判定
            bool[,] masked = new bool[3, 5];
            masked[1, 2] = true;
            GrayHillDefectResult rm = GrayHillDefectAnalyzer.Detect(SyntheticSurface(5, 3, 50, 30, hm, masked), Options(0.6, 0.2, 12));
            Check("mask barrier rejects crossing", rm.Labels[1, 1] > 0 && rm.Labels[1, 3] == 0,
                "seed=" + rm.Labels[1, 1] + " across=" + rm.Labels[1, 3]);
            Check("masked cell never labeled", rm.Labels[1, 2] == 0, "masked=" + rm.Labels[1, 2]);

            float[,] hv = new float[3, 5];
            hv[1, 1] = 0.9f;
            hv[1, 3] = 0.4f;
            GrayHillDefectResult rv = GrayHillDefectAnalyzer.Detect(SyntheticSurface(5, 3, 50, 30, hv), Options(0.6, 0.2, 12));
            Check("valley bridge filled", rv.Labels[1, 1] > 0 && rv.Labels[1, 1] == rv.Labels[1, 2]
                && rv.Labels[1, 1] == rv.Labels[1, 3],
                "labels=" + rv.Labels[1, 1] + "," + rv.Labels[1, 2] + "," + rv.Labels[1, 3]);

            float[,] hc = new float[3, 9];
            hc[1, 1] = 0.9f;
            hc[1, 3] = 0.4f;
            hc[1, 6] = 0.4f;
            GrayHillDefectResult rc12 = GrayHillDefectAnalyzer.Detect(SyntheticSurface(9, 3, 90, 30, hc), Options(0.6, 0.2, 12));
            Check("chain stops beyond R", rc12.Labels[1, 1] > 0 && rc12.Labels[1, 3] == rc12.Labels[1, 1]
                && rc12.Labels[1, 6] == 0,
                "a=" + rc12.Labels[1, 1] + " b=" + rc12.Labels[1, 3] + " c=" + rc12.Labels[1, 6]);
            GrayHillDefectResult rc25 = GrayHillDefectAnalyzer.Detect(SyntheticSurface(9, 3, 90, 30, hc), Options(0.6, 0.2, 25));
            Check("recursive chain fully merged", rc25.Labels[1, 1] > 0 && rc25.Labels[1, 3] == rc25.Labels[1, 1]
                && rc25.Labels[1, 4] == rc25.Labels[1, 1] && rc25.Labels[1, 5] == rc25.Labels[1, 1]
                && rc25.Labels[1, 6] == rc25.Labels[1, 1],
                "labels=" + rc25.Labels[1, 1] + "," + rc25.Labels[1, 3] + "," + rc25.Labels[1, 4] + "," + rc25.Labels[1, 5] + "," + rc25.Labels[1, 6]);

            GrayHillDefectResult rInvalid = GrayHillDefectAnalyzer.Detect(SyntheticSurface(5, 3, 50, 30, hv), Options(0.6, 0.9, 12));
            Check("invalid threshold clamped safely", rInvalid.Labels[1, 1] > 0 && rInvalid.Labels[1, 3] == 0,
                "seed=" + rInvalid.Labels[1, 1] + " weak=" + rInvalid.Labels[1, 3]);

            // 对角相接的屏蔽墙不能被斜向连通或桥线角点穿过
            float[,] hdiagm = new float[3, 3];
            hdiagm[1, 1] = 0.9f;
            hdiagm[2, 2] = 0.4f;
            bool[,] mdiag = new bool[3, 3];
            mdiag[1, 2] = true;
            mdiag[2, 1] = true;
            GrayHillDefectResult rDiagMask = GrayHillDefectAnalyzer.Detect(
                SyntheticSurface(3, 3, 30, 30, hdiagm, mdiag), Options(0.6, 0.2, 2));
            Check("diagonal mask wall blocks connection",
                rDiagMask.Labels[1, 1] > 0 && rDiagMask.Labels[2, 2] == 0,
                "seed=" + rDiagMask.Labels[1, 1] + " diag=" + rDiagMask.Labels[2, 2]);
            // 非有限高度格按屏障处理，不参与判定也不被桥线穿越
            float[,] hnan = new float[3, 5];
            hnan[1, 1] = 0.9f;
            hnan[1, 2] = float.NaN;
            hnan[1, 3] = 0.4f;
            GrayHillDefectResult rNan = GrayHillDefectAnalyzer.Detect(
                SyntheticSurface(5, 3, 50, 30, hnan), Options(0.6, 0.2, 12));
            Check("NaN cell acts as barrier",
                rNan.Labels[1, 1] > 0 && rNan.Labels[1, 2] == 0 && rNan.Labels[1, 3] == 0,
                "seed=" + rNan.Labels[1, 1] + " nan=" + rNan.Labels[1, 2] + " across=" + rNan.Labels[1, 3]);

            // 极端大 R 需被钳制，不发生溢出且正常连通
            GrayHillDefectResult rHuge = GrayHillDefectAnalyzer.Detect(
                SyntheticSurface(5, 3, 50, 30, hv), Options(0.6, 0.2, int.MaxValue));
            Check("huge R clamped safely",
                rHuge.Labels[1, 1] > 0 && rHuge.Labels[1, 3] == rHuge.Labels[1, 1],
                "seed=" + rHuge.Labels[1, 1] + " weak=" + rHuge.Labels[1, 3]);
            return true;
        }

        private static bool TestHillDefectEmptyAndDeterminism()
        {
            float[,] empty = new float[4, 4];
            GrayHillDefectResult rEmpty = GrayHillDefectAnalyzer.Detect(SyntheticSurface(4, 4, 40, 40, empty), Options(0.5, 0.25, 5));
            Check("empty grid returns empty labels", rEmpty.Regions.Count == 0 && rEmpty.Labels.GetLength(0) == 4 && rEmpty.Labels.GetLength(1) == 4,
                "regions=" + rEmpty.Regions.Count);

            bool[,] allMasked = new bool[4, 4];
            for (int r = 0; r < 4; r++) for (int c = 0; c < 4; c++) allMasked[r, c] = true;
            GraySurfaceData maskedData = SyntheticSurface(4, 4, 40, 40, empty, allMasked);
            GrayHillDefectResult rMasked = GrayHillDefectAnalyzer.Detect(maskedData, Options(0.5, 0.25, 5));
            Check("all masked returns empty", rMasked.Regions.Count == 0, "regions=" + rMasked.Regions.Count);
            GrayHillDefectResult rNull = GrayHillDefectAnalyzer.Detect(null, Options(0.5, 0.25, 5));
            Check("null data returns empty", rNull != null && rNull.Regions.Count == 0, "regions=" + (rNull == null ? -1 : rNull.Regions.Count));

            float[,] chain = new float[5, 9];
            chain[2, 1] = 0.9f;
            chain[2, 3] = 0.4f;
            chain[2, 6] = 0.4f;
            GraySurfaceData d = SyntheticSurface(9, 5, 90, 50, chain);
            GrayHillDefectResult d1 = GrayHillDefectAnalyzer.Detect(d, Options(0.6, 0.2, 25));
            GrayHillDefectResult d2 = GrayHillDefectAnalyzer.Detect(d, Options(0.6, 0.2, 25));
            bool same = d1.Labels.GetLength(0) == d2.Labels.GetLength(0) && d1.Labels.GetLength(1) == d2.Labels.GetLength(1)
                && d1.Regions.Count == d2.Regions.Count;
            for (int r = 0; r < 5 && same; r++)
                for (int c = 0; c < 9 && same; c++)
                    if (d1.Labels[r, c] != d2.Labels[r, c]) same = false;
            Check("deterministic result", same, "regions=" + d1.Regions.Count);
            Check("region metadata peaks", d1.Regions.Count == 1 && d1.Regions[0].PeakHeight >= 0.89
                && d1.Regions[0].TotalCells >= 5,
                "count=" + (d1.Regions.Count > 0 ? d1.Regions[0].TotalCells : -1)
                + " peak=" + (d1.Regions.Count > 0 ? d1.Regions[0].PeakHeight : 0).ToString("F3"));
            return true;
        }

        private static bool TestHillDefectPerformance()
        {
            int gw = 256, gh = 256;
            float[,] h = new float[gh, gw];
            for (int r = 0; r < gh; r++)
                for (int c = 0; c < gw; c++)
                {
                    if ((r % 32 == 0) && (c % 8 < 5)) h[r, c] = (c % 16 == 0) ? 0.9f : 0.35f;
                    else if ((r % 32 == 4) && (c % 8 == 2)) h[r, c] = 0.3f;
                }
            GraySurfaceData data = SyntheticSurface(gw, gh, gw * 8, gh * 8, h);
            long maxMs = 0;
            GrayHillDefectResult last = null;
            for (int i = 0; i < 3; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                last = GrayHillDefectAnalyzer.Detect(data, Options(0.6, 0.2, 20));
                sw.Stop();
                if (sw.ElapsedMilliseconds > maxMs) maxMs = sw.ElapsedMilliseconds;
            }
            Console.WriteLine("PERF hill-defect 256x256 maxMs=" + maxMs + " regions=" + (last == null ? 0 : last.Regions.Count));
            bool ok = last != null && last.Regions.Count > 0 && maxMs <= 100;
            Check("hill detect performance budget", ok, "maxMs=" + maxMs + " regions=" + (last == null ? 0 : last.Regions.Count));

            long maxLargeMs = 0;
            GrayHillDefectResult lastLarge = null;
            for (int i = 0; i < 3; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                lastLarge = GrayHillDefectAnalyzer.Detect(data, Options(0.6, 0.2, 2000));
                sw.Stop();
                if (sw.ElapsedMilliseconds > maxLargeMs) maxLargeMs = sw.ElapsedMilliseconds;
            }
            Console.WriteLine("PERF hill-defect 256x256 R=2000 maxMs=" + maxLargeMs
                + " regions=" + (lastLarge == null ? 0 : lastLarge.Regions.Count));
            bool largeOk = lastLarge != null && lastLarge.Regions.Count > 0 && maxLargeMs <= 100;
            Check("hill detect large R performance budget", largeOk,
                "maxMs=" + maxLargeMs + " regions=" + (lastLarge == null ? 0 : lastLarge.Regions.Count));
            return true;
        }

#if !FASTDEFECTCOAT
        // 真实特征管线下亮/暗缺陷均应被山丘判定标记（|h| 绝对值）。
        private static bool TestHillDefectPolarityImage()
        {
            int w = 200, h = 120;
            byte[] img = MakeBackground(w, h, 180, 1.4, 811);
            DrawRect(img, w, 30, 30, 55, 55, 18, 1.4, 811);
            // 暗缺陷：与亮缺陷镜像位置，灰度减 18
            Random rnd = new Random(812);
            for (int r = 30; r < 55; r++)
                for (int c = 120; c < 145; c++)
                {
                    double noise = (rnd.NextDouble() * 2.0 - 1.0) * 1.4;
                    int v = (int)Math.Round(180 - 18 + noise);
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    img[r * w + c] = (byte)v;
                }
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128);
            double brightPeak = PeakHeightInSourceRect(data, 28, 28, 58, 58);
            double darkMin = MinHeightInSourceRect(data, 28, 118, 58, 148);
            GrayHillDefectResult res = GrayHillDefectAnalyzer.Detect(data, Options(0.5, 0.25, 10));
            bool brightLabeled = false, darkLabeled = false;
            ForGridRect(data, 30, 30, 55, 55, (gy, gx) => { if (res.Labels[gy, gx] > 0) brightLabeled = true; });
            ForGridRect(data, 30, 120, 55, 145, (gy, gx) => { if (res.Labels[gy, gx] > 0) darkLabeled = true; });
            Console.WriteLine("  metrics: brightPeak=" + brightPeak.ToString("F3") + " darkMin=" + darkMin.ToString("F3")
                + " brightLabeled=" + brightLabeled + " darkLabeled=" + darkLabeled
                + " regions=" + res.Regions.Count);
            Check("bright defect hill-labeled", brightLabeled, "brightLabeled=" + brightLabeled);
            Check("dark defect hill-labeled", darkLabeled, "darkLabeled=" + darkLabeled + " darkMin=" + darkMin.ToString("F3"));
            GrayHillDefectOverlay overlay = GrayHillDefectOverlay.Build(data, res);
            bool brightRect = false, darkRect = false;
            if (overlay != null && overlay.Rectangles != null)
            {
                foreach (RoiRect rect in overlay.Rectangles)
                {
                    if (rect.Row1 <= 55 && rect.Row2 >= 30 && rect.Col1 <= 55 && rect.Col2 >= 30) brightRect = true;
                    if (rect.Row1 <= 55 && rect.Row2 >= 30 && rect.Col1 <= 145 && rect.Col2 >= 120) darkRect = true;
                }
            }
            Check("main overlay covers bright and dark defects", brightRect && darkRect,
                "brightRect=" + brightRect + " darkRect=" + darkRect
                + " rects=" + (overlay == null || overlay.Rectangles == null ? 0 : overlay.Rectangles.Count));
            return true;
        }
#endif

        // 最小面积：区域总像素面积严格大于参数才判定为缺陷（含桥接格面积）。
        private static bool TestHillDefectMinArea()
        {
            float[,] h = new float[5, 5];
            h[1, 1] = 0.9f;
            h[3, 3] = 0.9f;
            h[3, 4] = 0.4f;
            GraySurfaceData data = SyntheticSurface(5, 5, 50, 50, h);
            GrayHillDefectResult all = GrayHillDefectAnalyzer.Detect(data, Options(0.6, 0.2, 2, 0));
            Check("min area 0 keeps all regions", all.Regions.Count == 2 && all.Labels[1, 1] > 0 && all.Labels[3, 3] > 0,
                "regions=" + all.Regions.Count + " a=" + all.Labels[1, 1] + " b=" + all.Labels[3, 3]);

            GrayHillDefectResult strict = GrayHillDefectAnalyzer.Detect(data, Options(0.6, 0.2, 2, 100));
            Check("min area strict greater filters small region",
                strict.Regions.Count == 1 && strict.Labels[1, 1] == 0 && strict.Labels[3, 3] > 0
                && strict.Labels[3, 4] == strict.Labels[3, 3] && strict.Regions[0].AreaPx2 == 200,
                "regions=" + strict.Regions.Count + " small=" + strict.Labels[1, 1]
                + " big=" + strict.Labels[3, 3] + " area=" + (strict.Regions.Count > 0 ? strict.Regions[0].AreaPx2 : -1));

            GrayHillDefectResult equal = GrayHillDefectAnalyzer.Detect(data, Options(0.6, 0.2, 2, 200));
            Check("min area equal boundary not kept", equal.Regions.Count == 0 && equal.Labels[3, 3] == 0,
                "regions=" + equal.Regions.Count + " big=" + equal.Labels[3, 3]);

            // 桥接低谷格计入区域面积：col1..col3 共三格，面积 300
            float[,] hv = new float[3, 5];
            hv[1, 1] = 0.9f;
            hv[1, 3] = 0.4f;
            GraySurfaceData bridgeData = SyntheticSurface(5, 3, 50, 30, hv);
            GrayHillDefectResult bridgeKept = GrayHillDefectAnalyzer.Detect(bridgeData, Options(0.6, 0.2, 12, 250));
            GrayHillDefectResult bridgeDrop = GrayHillDefectAnalyzer.Detect(bridgeData, Options(0.6, 0.2, 12, 300));
            Check("min area counts bridge cells",
                bridgeKept.Regions.Count == 1 && bridgeKept.Regions[0].AreaPx2 == 300 && bridgeDrop.Regions.Count == 0,
                "kept=" + bridgeKept.Regions.Count + " area=" + (bridgeKept.Regions.Count > 0 ? bridgeKept.Regions[0].AreaPx2 : -1)
                + " drop=" + bridgeDrop.Regions.Count);
            return true;
        }

        // 回归：小斑点匹配滤波已移除，“显示缺陷”不再改变基础曲面构建参数。
        private static bool TestHillDefectNoSpotMatched()
        {
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            int buildCount = 0;
            foreach (MethodInfo method in typeof(GraySurfaceNormalizer).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (method.Name != "Build") continue;
                buildCount++;
                ParameterInfo[] parameters = method.GetParameters();
                Check("Build has no spot matched switch", parameters.Length == 5,
                    "params=" + parameters.Length);
                foreach (ParameterInfo parameter in parameters)
                    Check("Build has no bool parameter", parameter.ParameterType != typeof(bool),
                        "param=" + parameter.Name + ":" + parameter.ParameterType.Name);
            }
            Check("Build overload present for validation", buildCount > 0, "count=" + buildCount);
            MethodInfo analyze = typeof(GrayFeatureEnhancer).GetMethod("Analyze", BindingFlags.Public | BindingFlags.Static);
            Check("Analyze has no spot matched switch",
                analyze != null && analyze.GetParameters().Length == 4,
                "params=" + (analyze == null ? -1 : analyze.GetParameters().Length));
            if (analyze != null)
            {
                foreach (ParameterInfo parameter in analyze.GetParameters())
                    Check("Analyze has no bool parameter", parameter.ParameterType != typeof(bool),
                        "param=" + parameter.Name + ":" + parameter.ParameterType.Name);
            }
            foreach (MethodInfo method in typeof(GrayFeatureEnhancer).GetMethods(flags))
                Check("no spot matched helper remains", method.Name.IndexOf("Spot", StringComparison.OrdinalIgnoreCase) < 0,
                    "method=" + method.Name);
            foreach (FieldInfo field in typeof(GrayFeatureEnhancer).GetFields(flags))
                Check("no spot matched field remains", field.Name.IndexOf("Spot", StringComparison.OrdinalIgnoreCase) < 0,
                    "field=" + field.Name);
            return true;
        }

        private static void RunPerformanceProbe()
        {
            int w = 3000, h = 2000;
            byte[] img = MakeBackground(w, h, 180, 1.4, 101);
            DrawRect(img, w, 600, 700, 720, 820, 40, 1.4, 101);
            DrawRect(img, w, 1800, 1300, 1840, 1340, 18, 1.4, 101);
            GraySurfaceData data = null;
            GrayRoiSource perfSource = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img };
            long maxBuildMs = 0;
            long maxManagedDeltaKB = 0;
            for (int i = 0; i < 3; i++)
            {
                long beforeMem = GC.GetTotalMemory(true);
                Stopwatch sw = Stopwatch.StartNew();
                GrayFeatureResult fr = GrayFeatureEnhancer.Analyze(perfSource, null);
                long analyzeMs = sw.ElapsedMilliseconds;
                long afterMem = GC.GetTotalMemory(false);
                GC.KeepAlive(fr);
                long deltaKB = (afterMem - beforeMem) / 1024;
                if (deltaKB < 0) deltaKB = 0;
                sw.Restart();
                data = BuildFeature(img, w, h, null);
                sw.Stop();
                if (sw.ElapsedMilliseconds > maxBuildMs) maxBuildMs = sw.ElapsedMilliseconds;
                if (deltaKB > maxManagedDeltaKB) maxManagedDeltaKB = deltaKB;
                Console.WriteLine("PERF 3000x2000 run" + i + " analyzeMs=" + analyzeMs + " buildMs=" + sw.ElapsedMilliseconds
                    + " managedDeltaKB=" + deltaKB + " grid=" + data.GridWidth + "x" + data.GridHeight);
            }
            // A6：新实现 <= 旧基线最大 24ms 的 2 倍（48ms），新增托管内存 <=20MB
            bool perfOk = maxBuildMs <= 48 && maxManagedDeltaKB <= 20480;
            Console.WriteLine((perfOk ? "PASS " : "FAIL ") + "performance-budget maxBuildMs=" + maxBuildMs
                + " maxManagedDeltaKB=" + maxManagedDeltaKB);
            if (!perfOk) failures++;
        }

        private static void PrintPeakDiagnostics(string tag, GraySurfaceData data)
        {
            if (data.SourceFeatureHeight == null) return;
            double max = 0;
            int mr = 0, mc = 0;
            for (int r = 0; r < data.FeatureHeight; r++)
                for (int c = 0; c < data.FeatureWidth; c++)
                {
                    double a = Math.Abs(data.SourceFeatureHeight[r * data.FeatureWidth + c]);
                    if (a > max) { max = a; mr = r; mc = c; }
                }
            GrayLocalParams p = new GrayLocalParams();
            if (data.FeatureLocalField != null) data.FeatureLocalField.Sample(mc, mr, out p);
            double raw = data.SourceFeature != null ? data.SourceFeature[mr * data.FeatureWidth + mc] : 0;
            double z = data.SourceFeatureHeight[mr * data.FeatureWidth + mc];
            int srcRow = (int)((mr + 0.5) * data.SourceHeight / data.FeatureHeight);
            int srcCol = (int)((mc + 0.5) * data.SourceWidth / data.FeatureWidth);
            Console.WriteLine("  diag " + tag + ": work=" + mr + "," + mc + " src=" + srcRow + "," + srcCol
                + " z=" + z.ToString("F3") + " raw=" + raw.ToString("F3")
                + " deadband=-" + p.DeadbandLow.ToString("F3") + "/+" + p.DeadbandHigh.ToString("F3")
                + " sigma=" + p.Sigma.ToString("F3") + " gate=" + p.EdgeGate.ToString("F3")
                + " env=" + p.EnvelopePos.ToString("F3") + "/" + p.EnvelopeNeg.ToString("F3"));
            if (data.FeatureLocalField != null)
            {
                var f = data.FeatureLocalField;
                Console.WriteLine("  diag " + tag + " field: sigma " + f.SigmaMin.ToString("F3") + "/"
                    + f.SigmaMedian.ToString("F3") + "/" + f.SigmaMax.ToString("F3")
                    + " dbH " + f.DeadbandHighMin.ToString("F3") + "/" + f.DeadbandHighMedian.ToString("F3")
                    + "/" + f.DeadbandHighMax.ToString("F3") + " gate " + f.EdgeGateMin.ToString("F3") + "/"
                    + f.EdgeGateMedian.ToString("F3") + "/" + f.EdgeGateMax.ToString("F3"));
            }
        }

        private static GraySurfaceData BuildFeature(byte[] gray, int w, int h, IList<RoiRect> masks)
        {
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = gray };
            return GraySurfaceNormalizer.Build(src, masks, GraySurfaceNormalizer.DefaultMaxGridSize);
        }

        private static byte[] MakeBackground(int w, int h, int bg, double noise, int seed)
        {
            byte[] img = new byte[w * h];
            Random rnd = new Random(seed);
            for (int i = 0; i < img.Length; i++)
            {
                double n = (rnd.NextDouble() * 2.0 - 1.0) * noise;
                int v = (int)Math.Round(bg + n);
                if (v < 0) v = 0; else if (v > 255) v = 255;
                img[i] = (byte)v;
            }
            return img;
        }

        private static void DrawRect(byte[] img, int w, int r1, int c1, int r2, int c2, int delta,
            double noise, int seed)
        {
            Random rnd = new Random(seed + r1 * 31 + c1 * 17 + delta);
            for (int r = r1; r < r2; r++)
            {
                for (int c = c1; c < c2; c++)
                {
                    double n = (rnd.NextDouble() * 2.0 - 1.0) * noise;
                    int v = (int)Math.Round(180 + delta + n);
                    if (v < 0) v = 0; else if (v > 255) v = 255;
                    img[r * w + c] = (byte)v;
                }
            }
        }

        private static int GridCoord(int sourceCoord, int sourceStart, int sourceSize, int gridSize)
        {
            double g = (sourceCoord - sourceStart + 0.5) * gridSize / (double)sourceSize - 0.5;
            int gi = (int)Math.Round(g, MidpointRounding.AwayFromZero);
            if (gi < 0) gi = 0; else if (gi >= gridSize) gi = gridSize - 1;
            return gi;
        }

        private static double PeakHeightInSourceRect(GraySurfaceData data, int r1, int c1, int r2, int c2)
        {
            double peak = 0;
            ForGridRect(data, r1, c1, r2, c2, (gy, gx) =>
            {
                double z = data.Heights[gy, gx];
                if (z > peak) peak = z;
            });
            return peak;
        }

        private static double MinHeightInSourceRect(GraySurfaceData data, int r1, int c1, int r2, int c2)
        {
            double min = 0;
            ForGridRect(data, r1, c1, r2, c2, (gy, gx) =>
            {
                double z = data.Heights[gy, gx];
                if (z < min) min = z;
            });
            return min;
        }

        private static double PeakRawInSourceRect(GraySurfaceData data, int r1, int c1, int r2, int c2)
        {
            double peak = 0;
            int step = Math.Max(1, Math.Min(r2 - r1, c2 - c1) / 12);
            for (int r = r1; r <= r2; r += step)
            {
                for (int c = c1; c <= c2; c += step)
                {
                    double v = data.ComputeFeatureScoreAt(r, c);
                    if (v > peak) peak = v;
                }
            }
            return peak;
        }

        private static double MaxAbsDetectHeightInSourceRect(GraySurfaceData data, int r1, int c1, int r2, int c2)
        {
            double max = 0;
            ForGridRect(data, r1, c1, r2, c2, (gy, gx) =>
            {
                double a = Math.Abs(data.DetectHeights == null ? 0 : data.DetectHeights[gy, gx]);
                if (a > max) max = a;
            });
            return max;
        }

        private static double MaxAbsHeightInSourceRect(GraySurfaceData data, int r1, int c1, int r2, int c2)
        {
            double max = 0;
            ForGridRect(data, r1, c1, r2, c2, (gy, gx) =>
            {
                double a = Math.Abs(data.Heights[gy, gx]);
                if (a > max) max = a;
            });
            return max;
        }

        private static void ForGridRect(GraySurfaceData data, int r1, int c1, int r2, int c2, Action<int, int> action)
        {
            int gr1 = GridCoord(r1, data.SourceRow0, data.SourceHeight, data.GridHeight);
            int gr2 = GridCoord(r2, data.SourceRow0, data.SourceHeight, data.GridHeight);
            int gc1 = GridCoord(c1, data.SourceCol0, data.SourceWidth, data.GridWidth);
            int gc2 = GridCoord(c2, data.SourceCol0, data.SourceWidth, data.GridWidth);
            for (int gy = gr1; gy <= gr2; gy++)
                for (int gx = gc1; gx <= gc2; gx++)
                    action(gy, gx);
        }

        private static double MaxAbsHeight(GraySurfaceData data)
        {
            double max = 0;
            for (int gy = 0; gy < data.GridHeight; gy++)
                for (int gx = 0; gx < data.GridWidth; gx++)
                {
                    double a = Math.Abs(data.Heights[gy, gx]);
                    if (a > max) max = a;
                }
            return max;
        }

        private static bool AllFinite(float[,] values)
        {
            for (int r = 0; r < values.GetLength(0); r++)
                for (int c = 0; c < values.GetLength(1); c++)
                {
                    float v = values[r, c];
                    if (float.IsNaN(v) || float.IsInfinity(v)) return false;
                }
            return true;
        }
    }
}
