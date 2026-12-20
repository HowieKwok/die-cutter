using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 弱斑独立极性极值校验自检：旁瓣拒绝、相邻独立亮暗弱斑保留、长条带/边界截断与合并器保护。
    /// </summary>
    internal static partial class Program
    {
        private static int RunWeakExtremumSelfCheck()
        {
            int failures = 0;

            CheckAdaptiveCase("weak-extremum-side-lobe-suppressed", () =>
            {
                int w = 80, h = 48;
                float[] residual = new float[w * h];
                // 轻微亮肩部（单调台阶旁瓣候选，仅 +1.2 灰度）
                for (int y = 16; y <= 21; y++)
                    for (int x = 8; x <= 70; x++) residual[y * w + x] = 1.2f;
                // 宽暗带（-4 灰度）
                for (int y = 24; y <= 31; y++)
                    for (int x = 8; x <= 70; x++) residual[y * w + x] = -4f;
                int[] labels = new int[w * h];
                for (int i = 0; i < labels.Length; i++) labels[i] = -1;
                for (int y = 16; y <= 21; y++)
                    for (int x = 8; x <= 70; x++) labels[y * w + x] = 0;
                for (int y = 24; y <= 31; y++)
                    for (int x = 8; x <= 70; x++) labels[y * w + x] = 1;
                List<HysteresisRegion> raws = new List<HysteresisRegion>
                {
                    MakeExtremumRaw(0, 8, 70, 16, 21, 24, 40, 1, 1.0f),
                    MakeExtremumRaw(1, 8, 70, 24, 31, 24, 40, -1, 1.0f)
                };
                bool[] accepted = { true, true };
                WeakExtremumEvidence?[] ev = new WeakExtremumEvidence?[2];
                bool[] valid = AllTrue(w * h);
                sbyte[] peakSign = new sbyte[w * h];
                byte[] peakScale = new byte[w * h];
                WeakExtremumValidator.Filter(raws, accepted, labels, residual, valid, w, h,
                    peakSign, peakScale, 1.0, 2.0, 3.0, ev);
                return !accepted[0] && accepted[1] && !ev[0].HasValue && ev[1].HasValue
                    && ev[1].Value.Sign == -1 && ev[1].Value.Prominence >= 2f;
            }, ref failures);

            CheckAdaptiveCase("weak-extremum-adjacent-bipolar-keep", () =>
            {
                int w = 80, h = 48;
                float[] residual = new float[w * h];
                AddGaussianResidual(residual, w, h, 24, 30, 4.0, 3.0);
                AddGaussianResidual(residual, w, h, 24, 40, -4.0, 3.0);
                int[] labels = new int[w * h];
                for (int i = 0; i < labels.Length; i++) labels[i] = -1;
                for (int y = 21; y <= 27; y++)
                    for (int x = 27; x <= 33; x++) labels[y * w + x] = 0;
                for (int y = 21; y <= 27; y++)
                    for (int x = 37; x <= 43; x++) labels[y * w + x] = 1;
                List<HysteresisRegion> raws = new List<HysteresisRegion>
                {
                    MakeExtremumRaw(0, 27, 33, 21, 27, 30, 24, 1, 1.0f),
                    MakeExtremumRaw(1, 37, 43, 21, 27, 40, 24, -1, 1.0f)
                };
                bool[] accepted = { true, true };
                WeakExtremumEvidence?[] ev = new WeakExtremumEvidence?[2];
                bool[] valid = AllTrue(w * h);
                WeakExtremumValidator.Filter(raws, accepted, labels, residual, valid, w, h,
                    new sbyte[w * h], new byte[w * h], 1.0, 2.0, 3.0, ev);
                if (!accepted[0] || !accepted[1] || !ev[0].HasValue || !ev[1].HasValue) return false;
                if (ev[0].Value.Sign != 1 || ev[1].Value.Sign != -1) return false;
                if (ev[0].Value.PeakCol == ev[1].Value.PeakCol && ev[0].Value.PeakRow == ev[1].Value.PeakRow) return false;

                // 两个带独立证据的 WeakBlob 即使 bbox 重叠也不得被合并
                int ww = 80, wh = 48;
                float[] work = MakeUniformWork(ww, wh, 100f);
                bool[] wvalid = MakeAllValid(ww * wh);
                float[] col = new float[ww];
                for (int i = 0; i < ww; i++) col[i] = 100f;
                GrayRefinedDefectRegion r0 = MakeRegion(GrayRefinedRegionSource.WeakBlob, 18, 24, 30, 36, true, 0.30, 0);
                GrayRefinedDefectRegion r1 = MakeRegion(GrayRefinedRegionSource.WeakBlob, 18, 34, 30, 46, false, 0.32, 0);
                DefectProposal p0 = MakeProposal(r0, 0, DefectInstanceConsolidator.BuildRectRuns(18, 30, 24, 36), 0);
                DefectProposal p1 = MakeProposal(r1, 0, DefectInstanceConsolidator.BuildRectRuns(18, 30, 34, 46), 1);
                p0.ExtremumEvidence = ev[0];
                p1.ExtremumEvidence = ev[1];
                List<GrayRefinedDefectRegion> kept = DefectInstanceConsolidator.Consolidate(
                    new List<DefectProposal> { p0, p1 }, new GrayDefectRefineOptions(),
                    work, wvalid, ww, wh, col, ww, wh, 0, 0);
                return kept.Count == 2;
            }, ref failures);

            CheckAdaptiveCase("weak-extremum-duplicate-extremum-merge", () =>
            {
                int w = 40, h = 30;
                float[] work = MakeUniformWork(w, h, 100f);
                bool[] valid = MakeAllValid(w * h);
                float[] col = new float[w];
                for (int i = 0; i < w; i++) col[i] = 100f;
                GrayRefinedDefectRegion r0 = MakeRegion(GrayRefinedRegionSource.WeakBlob, 10, 10, 18, 24, true, 0.30, 0);
                GrayRefinedDefectRegion r1 = MakeRegion(GrayRefinedRegionSource.WeakBlob, 10, 12, 18, 22, true, 0.25, 0);
                DefectProposal p0 = MakeProposal(r0, 0, DefectInstanceConsolidator.BuildRectRuns(10, 18, 10, 24), 0);
                DefectProposal p1 = MakeProposal(r1, 0, DefectInstanceConsolidator.BuildRectRuns(10, 18, 12, 22), 1);
                WeakExtremumEvidence same = new WeakExtremumEvidence
                {
                    PeakRow = 14, PeakCol = 17, Sign = 1, ScaleIndex = 1,
                    Prominence = 4.0f, NoiseSigma = 0.3f
                };
                p0.ExtremumEvidence = same;
                p1.ExtremumEvidence = same;
                List<GrayRefinedDefectRegion> kept = DefectInstanceConsolidator.Consolidate(
                    new List<DefectProposal> { p0, p1 }, new GrayDefectRefineOptions(),
                    work, valid, w, h, col, w, h, 0, 0);
                return kept.Count == 1;
            }, ref failures);

            CheckAdaptiveCase("weak-extremum-elongated-diagonal-band", () =>
            {
                int w = 96, h = 96;
                float[] residual = new float[w * h];
                int[] labels = new int[w * h];
                for (int i = 0; i < labels.Length; i++) labels[i] = -1;
                for (int y = 12; y <= 84; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (Math.Abs(y - x) <= 4)
                        {
                            residual[y * w + x] = -4f;
                            labels[y * w + x] = 0;
                        }
                    }
                }
                List<HysteresisRegion> raws = new List<HysteresisRegion>
                {
                    MakeExtremumRaw(0, 8, 88, 8, 88, 48, 48, -1, 1.0f)
                };
                bool[] accepted = { true };
                WeakExtremumEvidence?[] ev = new WeakExtremumEvidence?[1];
                WeakExtremumValidator.Filter(raws, accepted, labels, residual, AllTrue(w * h), w, h,
                    new sbyte[w * h], new byte[w * h], 1.0, 2.0, 3.0, ev);
                return accepted[0] && ev[0].HasValue && ev[0].Value.Sign == -1;
            }, ref failures);

            CheckAdaptiveCase("weak-extremum-edge-clipped-spot", () =>
            {
                int w = 40, h = 40;
                float[] residual = new float[w * h];
                AddGaussianResidual(residual, w, h, 20, 0, 4.0, 3.0);
                int[] labels = new int[w * h];
                for (int i = 0; i < labels.Length; i++) labels[i] = -1;
                for (int y = 17; y <= 23; y++)
                    for (int x = 0; x <= 4; x++) labels[y * w + x] = 0;
                List<HysteresisRegion> raws = new List<HysteresisRegion>
                {
                    MakeExtremumRaw(0, 0, 4, 17, 23, 0, 20, 1, 1.0f)
                };
                bool[] accepted = { true };
                WeakExtremumEvidence?[] ev = new WeakExtremumEvidence?[1];
                WeakExtremumValidator.Filter(raws, accepted, labels, residual, AllTrue(w * h), w, h,
                    new sbyte[w * h], new byte[w * h], 1.0, 2.0, 3.0, ev);
                return accepted[0] && ev[0].HasValue && ev[0].Value.Prominence >= 2f;
            }, ref failures);

            CheckAdaptiveCase("weak-extremum-noise-only-reject", () =>
            {
                int w = 64, h = 48;
                float[] residual = new float[w * h];
                Random rnd = new Random(961);
                for (int i = 0; i < residual.Length; i++)
                    residual[i] = (float)((rnd.NextDouble() - 0.5) * 2.0);
                int[] labels = new int[w * h];
                for (int i = 0; i < labels.Length; i++) labels[i] = -1;
                for (int y = 18; y <= 30; y++)
                    for (int x = 16; x <= 48; x++) labels[y * w + x] = 0;
                List<HysteresisRegion> raws = new List<HysteresisRegion>
                {
                    MakeExtremumRaw(0, 16, 48, 18, 30, 32, 24, 1, 1.0f)
                };
                bool[] accepted = { true };
                WeakExtremumEvidence?[] ev = new WeakExtremumEvidence?[1];
                WeakExtremumValidator.Filter(raws, accepted, labels, residual, AllTrue(w * h), w, h,
                    new sbyte[w * h], new byte[w * h], 1.0, 2.0, 3.0, ev);
                return !accepted[0];
            }, ref failures);

            CheckAdaptiveCase("weak-extremum-refine-adjacent-bipolar-keep", () =>
            {
                int w = 160, h = 100;
                float[] residual = new float[w * h];
                AddGaussianResidual(residual, w, h, 50, 58, 8.0, 4.0);
                AddGaussianResidual(residual, w, h, 50, 82, -8.0, 4.0);
                float[] work = new float[w * h];
                float[] col = new float[w];
                for (int x = 0; x < w; x++) col[x] = 100f;
                for (int i = 0; i < work.Length; i++) work[i] = 100f + residual[i];
                List<GrayRefinedDefectRegion> refined = RefineSyntheticWeak(work, AllTrue(w * h), col, w, h, true);
                if (refined == null || refined.Count != 2) return false;
                bool hasLight = false, hasDark = false;
                foreach (GrayRefinedDefectRegion r in refined)
                {
                    if (r.Source != GrayRefinedRegionSource.WeakBlob) continue;
                    if (r.IsLight) hasLight = true; else hasDark = true;
                }
                return hasLight && hasDark;
            }, ref failures);

            CheckAdaptiveCase("weak-extremum-refine-side-lobe-suppressed", () =>
            {
                int w = 200, h = 120;
                float[] residual = new float[w * h];
                for (int y = 25; y <= 48; y++)
                    for (int x = 10; x <= 189; x++) residual[y * w + x] = 1.5f;
                for (int y = 50; y <= 79; y++)
                    for (int x = 10; x <= 189; x++) residual[y * w + x] = -6f;
                float[] work = new float[w * h];
                float[] col = new float[w];
                for (int x = 0; x < w; x++) col[x] = 100f;
                for (int i = 0; i < work.Length; i++) work[i] = 100f + residual[i];
                List<GrayRefinedDefectRegion> refined = RefineSyntheticWeak(work, AllTrue(w * h), col, w, h, true);
                if (refined == null || refined.Count != 1) return false;
                return refined[0].Source == GrayRefinedRegionSource.WeakBlob && !refined[0].IsLight;
            }, ref failures);

            return failures;
        }

        private static List<GrayRefinedDefectRegion> RefineSyntheticWeak(float[] work, bool[] valid,
            float[] col, int w, int h, bool enableValidation)
        {
            GraySurfaceData data = new GraySurfaceData
            {
                GridWidth = 1,
                GridHeight = 1,
                SourceWidth = w,
                SourceHeight = h,
                Heights = new float[1, 1],
                DetectHeights = new float[1, 1],
                DetectRawSnr = new float[1, 1],
                Masked = new bool[1, 1],
                FeatureWidth = w,
                FeatureHeight = h,
                SourceWorkGray = work,
                FeatureValid = valid,
                SourceColumnProfile = col
            };
            GrayRoiSource source = new GrayRoiSource
            {
                Row0 = 0,
                Col0 = 0,
                Width = w,
                Height = h,
                GrayBytes = new byte[w * h]
            };
            GrayHillDefectResult hill = new GrayHillDefectResult
            {
                GridWidth = 1,
                GridHeight = 1,
                Labels = new int[1, 1],
                Regions = new List<GrayHillDefectRegion>()
            };
            GrayDefectRefineOptions options = new GrayDefectRefineOptions
            {
                EnableWeakExtremumValidation = enableValidation,
                WeakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
                HillStandardThreshold = 0.5,
                RoiBrightnessGray = 73.0,
                AbsoluteAmplitudeThreshold = 0,
                FlatRoiDynamicRangeThreshold = 0,
                DarkRoiBrightnessThreshold = 0,
                EdgeDarkBandMinRatio = 0
            };
            return GrayDefectRefiner.Refine(data, hill, source, options);
        }

        private static bool[] AllTrue(int n)
        {
            bool[] valid = new bool[n];
            for (int i = 0; i < n; i++) valid[i] = true;
            return valid;
        }

        private static void AddGaussianResidual(float[] residual, int w, int h,
            int centerRow, int centerCol, double amplitude, double sigma)
        {
            double inv = 1.0 / (2.0 * sigma * sigma);
            int radius = (int)Math.Ceiling(3.0 * sigma);
            for (int y = Math.Max(0, centerRow - radius); y <= Math.Min(h - 1, centerRow + radius); y++)
            {
                for (int x = Math.Max(0, centerCol - radius); x <= Math.Min(w - 1, centerCol + radius); x++)
                {
                    double dy = y - centerRow;
                    double dx = x - centerCol;
                    residual[y * w + x] += (float)(amplitude * Math.Exp(-(dx * dx + dy * dy) * inv));
                }
            }
        }

        private static HysteresisRegion MakeExtremumRaw(int id, int minX, int maxX, int minY, int maxY,
            int peakX, int peakY, sbyte sign, float peak)
        {
            return new HysteresisRegion
            {
                Id = id,
                Area = (maxX - minX + 1) * (maxY - minY + 1),
                MinX = minX,
                MaxX = maxX,
                MinY = minY,
                MaxY = maxY,
                PeakX = peakX,
                PeakY = peakY,
                Peak = peak,
                PeakSign = sign,
                SumResponse = peak * (maxX - minX + 1) * (maxY - minY + 1)
            };
        }
    }
}
