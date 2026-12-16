using System;
using System.Collections.Generic;
using System.Diagnostics;
#if DEFECTCOAT
using Plugin.DefectCoat.Core.Visualization;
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
            RunCase("detection-mode-unchanged", TestDetectionModeUnchanged);
            RunCase("detection-residual-and-partition", TestDetectionResidualAndPartition);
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
            GraySurfaceData nanData = GraySurfaceNormalizer.Build(nanSource, null, 128,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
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
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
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

        // A4：检测模式仍走 ThresholdExcess，不产生局部统计字段。
        private static bool TestDetectionModeUnchanged()
        {
            int w = 120, h = 100;
            byte[] img = new byte[w * h];
            for (int i = 0; i < img.Length; i++) img[i] = 100;
            for (int r = 40; r < 60; r++)
                for (int c = 50; c < 70; c++) img[r * w + c] = 200;
            GrayRoiSource src = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img };
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128, new GraySurfaceOptions
            {
                Algorithm = GraySurfaceAlgorithm.ThresholdExcess,
                ReferenceGray = 100,
                UpGrayOffset = 20,
                DownGrayOffset = 20
            });
            double peak = PeakHeightInSourceRect(data, 45, 55, 65, 65);
            double bg = MaxAbsHeightInSourceRect(data, 5, 5, 30, 30);
            Check("detection bright excess height", peak >= 0.99, "peak=" + peak.ToString("F3"));
            Check("detection background flat", bg <= 1e-6, "bg=" + bg.ToString("F3"));
            Check("detection has no local feature fields",
                !data.IsFeatureMap && data.FeatureLocalField == null && data.SourceFeatureHeight == null,
                "IsFeatureMap=" + data.IsFeatureMap);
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

        // A4：检测模式局部背景残差与分区阈值路径保持不变。
        private static bool TestDetectionResidualAndPartition()
        {
            int w = 80, h = 60;
            byte[] gray = new byte[w * h];
            for (int i = 0; i < gray.Length; i++) gray[i] = 100;
            float[] residual = new float[w * h];
            for (int r = 25; r < 35; r++)
                for (int c = 30; c < 40; c++) residual[r * w + c] = 40f;
            GrayRoiSource src = new GrayRoiSource
            {
                Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = gray, Residual = residual
            };
            GraySurfaceData resData = GraySurfaceNormalizer.Build(src, null, 128, new GraySurfaceOptions
            {
                Algorithm = GraySurfaceAlgorithm.ThresholdExcess,
                ReferenceGray = 128, UpGrayOffset = 10, DownGrayOffset = 10,
                UseLocalBackgroundResidual = true
            });
            double resPeak = PeakHeightInSourceRect(resData, 27, 32, 37, 42);
            Check("detection local residual bright patch", resPeak >= 0.99, "peak=" + resPeak.ToString("F3"));

            int pw = 100, ph = 80;
            byte[] pimg = new byte[pw * ph];
            for (int r = 0; r < ph; r++)
                for (int c = 0; c < pw; c++)
                    pimg[r * pw + c] = (byte)(r < 40 ? 100 : 200);
            for (int r = 10; r < 20; r++)
                for (int c = 40; c < 50; c++) pimg[r * pw + c] = 130;
            List<GrayThresholdSegment> segs = new List<GrayThresholdSegment>
            {
                new GrayThresholdSegment { Row1 = 0, Row2 = 39, Col1 = 0, Col2 = pw - 1,
                    ReferenceGray = 100, UpGrayOffset = 10, DownGrayOffset = 10, Enabled = true },
                new GrayThresholdSegment { Row1 = 40, Row2 = ph - 1, Col1 = 0, Col2 = pw - 1,
                    ReferenceGray = 200, UpGrayOffset = 10, DownGrayOffset = 10, Enabled = true }
            };
            GrayRoiSource psrc = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = pw, Height = ph, GrayBytes = pimg };
            GraySurfaceData pdata = GraySurfaceNormalizer.Build(psrc, null, 128, new GraySurfaceOptions
            {
                Algorithm = GraySurfaceAlgorithm.ThresholdExcess,
                ReferenceGray = 100, UpGrayOffset = 10, DownGrayOffset = 10,
                Segments = segs, PartitionMode = true, PartitionCount = 2
            });
            double pPeak = PeakHeightInSourceRect(pdata, 12, 42, 18, 48);
            double pBg = MaxAbsHeightInSourceRect(pdata, 55, 20, 70, 80);
            Check("detection partition segment1 bright patch", pPeak >= 0.99, "peak=" + pPeak.ToString("F3"));
            Check("detection partition segment2 background flat", pBg <= 1e-6, "bg=" + pBg.ToString("F3"));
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
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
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
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, masks, 128,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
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
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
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
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, null, 128,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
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
            GraySurfaceData data = GraySurfaceNormalizer.Build(src, masks, 128,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
            double peak = PeakHeightInSourceRect(data, 42, 70, 50, 80);
            Console.WriteLine("  metrics: maskedNanValid=" + data.ValidPixelCount + " masked=" + data.MaskedPixelCount
                + " peak=" + peak.ToString("F3"));
            Check("masked NaN does not empty valid region", !data.IsEmpty && data.ValidPixelCount > 3000,
                "valid=" + data.ValidPixelCount);
            Check("masked NaN region defect visible", peak >= 0.45, "peak=" + peak.ToString("F3"));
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
            return GraySurfaceNormalizer.Build(src, masks, GraySurfaceNormalizer.DefaultMaxGridSize,
                new GraySurfaceOptions { Algorithm = GraySurfaceAlgorithm.FeatureMap });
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
