using System;
using System.Collections.Generic;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 方向无关结构层自检：多角度亮/暗弱线、弱斑、整行偏移抑制、极性隔离、剖面所有权与双后端一致性。
    /// 所有合成输入均通过插件源码链路（Normalizer + Analyzer + Refiner）验证。
    /// </summary>
    internal static partial class Program
    {
        private static int RunStructureOrientationSelfCheck()
        {
            int failures = 0;
            CheckAdaptiveCase("structure-orientation-sweep", () =>
            {
                for (int deg = 0; deg < 180; deg += 15)
                {
                    foreach (int sign in new[] { 1, -1 })
                    {
                        byte[] img = MakeSyntheticCanvas(640, 480, 3);
                        DrawLine(img, 640, 480, 320, 240, deg, 180, 2.5, sign * 18.0);
                        List<GrayRefinedDefectRegion> regions = RefineSynthetic(img, 640, 480, true);
                        bool found = false;
                        foreach (GrayRefinedDefectRegion r in regions)
                        {
                            if (r == null) continue;
                            if (r.IsLight != (sign > 0)) continue;
                            if (Math.Abs(r.SignedPeak) < 0.5) continue;
                            found = true;
                            break;
                        }
                        if (!found) return false;
                    }
                }
                return true;
            }, ref failures);

            CheckAdaptiveCase("structure-weak-spot-both-polarity", () =>
            {
                foreach (int sign in new[] { 1, -1 })
                {
                    byte[] img = MakeSyntheticCanvas(640, 480, 4);
                    DrawDisc(img, 640, 480, 320, 240, 8.0, sign * 20.0);
                    List<GrayRefinedDefectRegion> regions = RefineSynthetic(img, 640, 480, true);
                    bool found = false;
                    foreach (GrayRefinedDefectRegion r in regions)
                    {
                        if (r == null) continue;
                        if (r.IsLight != (sign > 0)) continue;
                        if (Math.Abs(r.SignedPeak) < 0.5) continue;
                        found = true;
                        break;
                    }
                    if (!found) return false;
                }
                return true;
            }, ref failures);

            CheckAdaptiveCase("structure-global-row-band-rejected", () =>
            {
                byte[] img = MakeSyntheticCanvas(640, 480, 5);
                AddRowBand(img, 640, 480, 190, 240, 1.0);
                List<GrayRefinedDefectRegion> regions = RefineSynthetic(img, 640, 480, true);
                return regions.Count == 0;
            }, ref failures);

            CheckAdaptiveCase("structure-weak-row-band-not-annexed", () =>
            {
                byte[] img = MakeSyntheticCanvas(640, 480, 6);
                AddRowBand(img, 640, 480, 280, 300, 1.2);
                DrawLine(img, 640, 480, 500, 240, 90, 160, 3.0, 24.0);
                List<GrayRefinedDefectRegion> regions = RefineSynthetic(img, 640, 480, true);
                bool hasVertical = false;
                foreach (GrayRefinedDefectRegion r in regions)
                {
                    if (r == null) continue;
                    int width = r.Col2 - r.Col1 + 1;
                    if (width > 180) return false;
                    if (r.IsLight && r.Col1 <= 520 && r.Col2 >= 480) hasVertical = true;
                }
                return hasVertical;
            }, ref failures);

            CheckAdaptiveCase("structure-polarity-isolation", () =>
            {
                byte[] img = MakeSyntheticCanvas(640, 480, 7);
                DrawLine(img, 640, 480, 300, 240, 90, 280, 2.5, 26.0);
                DrawLine(img, 640, 480, 330, 240, 90, 280, 2.5, -26.0);
                List<GrayRefinedDefectRegion> regions = RefineSynthetic(img, 640, 480, true);
                bool bright = false, dark = false;
                foreach (GrayRefinedDefectRegion r in regions)
                {
                    if (r == null) continue;
                    if (r.IsLight) bright = true; else dark = true;
                }
                return bright && dark;
            }, ref failures);

            CheckAdaptiveCase("structure-profile-ownership", () =>
            {
                // 整高竖条：归剖面通道 source=2，二维层让位，不重复
                byte[] img = MakeSyntheticCanvas(640, 400, 8);
                DrawRectDelta(img, 640, 400, 634, 0, 639, 399, -45.0);
                List<GrayRefinedDefectRegion> regions = RefineSynthetic(img, 640, 400, true);
                int profileCount = 0;
                bool duplicateHill = false;
                foreach (GrayRefinedDefectRegion r in regions)
                {
                    if (r == null) continue;
                    if (r.Source == GrayRefinedRegionSource.VerticalSliver
                        || r.Source == GrayRefinedRegionSource.EdgeDarkBand)
                    {
                        if (r.Col2 >= 610) profileCount++;
                    }
                    else if (r.Col2 >= 610)
                    {
                        duplicateHill = true;
                    }
                }
                if (profileCount < 1 || duplicateHill) return false;

                // 有限长度竖线：不归剖面，二维结构层保留
                byte[] img2 = MakeSyntheticCanvas(640, 400, 9);
                DrawLine(img2, 640, 400, 320, 200, 90, 90, 2.5, -28.0);
                List<GrayRefinedDefectRegion> regions2 = RefineSynthetic(img2, 640, 400, true);
                bool shortLineHill = false;
                foreach (GrayRefinedDefectRegion r in regions2)
                {
                    if (r == null) continue;
                    if (r.Source == GrayRefinedRegionSource.VerticalSliver) return false;
                    if (r.Source == GrayRefinedRegionSource.Hill && !r.IsLight) shortLineHill = true;
                }
                return shortLineHill;
            }, ref failures);

            CheckAdaptiveCase("structure-backend-parity", () =>
            {
                byte[] img = MakeSyntheticCanvas(320, 240, 10);
                DrawLine(img, 320, 240, 160, 120, 35, 110, 2.0, 22.0);
                GrayRoiSource source = new GrayRoiSource
                {
                    Row0 = 0, Col0 = 0, Width = 320, Height = 240, GrayBytes = img
                };
                bool oldForce = GrayAnomalyEnhancer.ForceManagedForTests;
                try
                {
                    GrayAnomalyEnhancer.ForceManagedForTests = false;
                    GraySurfaceData nativeData = GraySurfaceNormalizer.Build(source, null, 128,
                        CancellationToken.None, GrayFeatureEnhancer.DefaultContrast,
                        GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
                    GrayAnomalyEnhancer.ForceManagedForTests = true;
                    GraySurfaceData managedData = GraySurfaceNormalizer.Build(source, null, 128,
                        CancellationToken.None, GrayFeatureEnhancer.DefaultContrast,
                        GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
                    if (nativeData == null || managedData == null) return false;
                    if (nativeData.SourceFeature == null || managedData.SourceFeature == null) return false;
                    if (nativeData.SourceFeature.Length != managedData.SourceFeature.Length) return false;
                    double maxDiff = 0;
                    for (int i = 0; i < nativeData.SourceFeature.Length; i++)
                    {
                        double nh = nativeData.SourceFeatureHeight[i];
                        double mh = managedData.SourceFeatureHeight[i];
                        double d = Math.Abs(nh - mh);
                        if (d > maxDiff) maxDiff = d;
                    }
                    return maxDiff <= 0.02;
                }
                finally
                {
                    GrayAnomalyEnhancer.ForceManagedForTests = oldForce;
                }
            }, ref failures);

            return failures == 0 ? 0 : 1;
        }

        private static List<GrayRefinedDefectRegion> RefineSynthetic(byte[] gray, int w, int h, bool disableWeak)
        {
            GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = gray };
            GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128,
                CancellationToken.None, GrayFeatureEnhancer.DefaultContrast,
                GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
            GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(data,
                new GrayHillDefectOptions { StandardThreshold = 0.5, MinAreaPx2 = 0 }, CancellationToken.None);
            GrayDefectRefineOptions opt = new GrayDefectRefineOptions
            {
                WeakSpotPeakThreshold = disableWeak ? 1.0 : GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
                RoiBrightnessGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray
            };
            return GrayDefectRefiner.Refine(data, hill, source, opt);
        }

        private static byte[] MakeSyntheticCanvas(int w, int h, int seed)
        {
            byte[] img = new byte[w * h];
            Random rnd = new Random(4321 + seed);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    double baseVal = 120.0 + (x - w * 0.5) * 0.012 + (y - h * 0.5) * 0.008
                        + (rnd.NextDouble() - 0.5) * 1.4;
                    img[y * w + x] = ToByte(baseVal);
                }
            }
            return img;
        }

        private static void AddRowBand(byte[] img, int w, int h, int row1, int row2, double delta)
        {
            if (row1 < 0) row1 = 0;
            if (row2 >= h) row2 = h - 1;
            for (int y = row1; y <= row2; y++)
                for (int x = 0; x < w; x++)
                    img[y * w + x] = ToByte(img[y * w + x] + delta);
        }

        private static void DrawRectDelta(byte[] img, int w, int h, int c1, int r1, int c2, int r2, double delta)
        {
            if (c1 < 0) c1 = 0;
            if (r1 < 0) r1 = 0;
            if (c2 >= w) c2 = w - 1;
            if (r2 >= h) r2 = h - 1;
            for (int y = r1; y <= r2; y++)
                for (int x = c1; x <= c2; x++)
                    img[y * w + x] = ToByte(img[y * w + x] + delta);
        }

        private static void DrawLine(byte[] img, int w, int h, double cx, double cy, double angleDeg,
            double length, double halfWidth, double delta)
        {
            double rad = angleDeg * Math.PI / 180.0;
            double dx = Math.Cos(rad), dy = Math.Sin(rad);
            double halfLen = length * 0.5;
            int r = (int)Math.Ceiling(halfLen + halfWidth + 2.0);
            int x0 = Math.Max(0, (int)Math.Floor(cx - r));
            int x1 = Math.Min(w - 1, (int)Math.Ceiling(cx + r));
            int y0 = Math.Max(0, (int)Math.Floor(cy - r));
            int y1 = Math.Min(h - 1, (int)Math.Ceiling(cy + r));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    double px = x - cx, py = y - cy;
                    double along = px * dx + py * dy;
                    if (Math.Abs(along) > halfLen) continue;
                    double normal = Math.Abs(-px * dy + py * dx);
                    if (normal > halfWidth) continue;
                    img[y * w + x] = ToByte(img[y * w + x] + delta);
                }
            }
        }

        private static void DrawDisc(byte[] img, int w, int h, double cx, double cy, double radius, double delta)
        {
            int x0 = Math.Max(0, (int)Math.Floor(cx - radius));
            int x1 = Math.Min(w - 1, (int)Math.Ceiling(cx + radius));
            int y0 = Math.Max(0, (int)Math.Floor(cy - radius));
            int y1 = Math.Min(h - 1, (int)Math.Ceiling(cy + radius));
            double r2 = radius * radius;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    double dx = x - cx, dy = y - cy;
                    if (dx * dx + dy * dy <= r2)
                        img[y * w + x] = ToByte(img[y * w + x] + delta);
                }
        }

        private static byte ToByte(double v)
        {
            int iv = (int)Math.Round(v);
            if (iv < 0) iv = 0;
            if (iv > 255) iv = 255;
            return (byte)iv;
        }
    }
}
