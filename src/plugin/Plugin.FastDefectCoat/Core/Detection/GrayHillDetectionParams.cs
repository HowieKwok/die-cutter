using Plugin.FastDefectCoat.Core.Visualization;
using System;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 三维山丘检测参数归一化工具，检测器与三维显示控制器共用，保证两处参数口径一致。
    /// </summary>
    public static class GrayHillDetectionParams
    {
        public static int NormalizeGridSize(int value)
        {
            if (value < 2) return GraySurfaceNormalizer.DefaultMaxGridSize;
            if (value > 512) return 512;
            return value;
        }

        public static GrayHillDefectOptions BuildOptions(double standardThreshold, double minThreshold,
            int intervalPx, long minAreaPx2)
        {
            double tstd = NormalizeThreshold(standardThreshold, 0.5);
            double tmin = NormalizeThreshold(minThreshold, 0.25);
            if (tmin > tstd) tmin = tstd;
            int rPx = intervalPx;
            if (rPx < 0) rPx = 0;
            if (rPx > GrayHillDefectAnalyzer.MaxIntervalPx) rPx = GrayHillDefectAnalyzer.MaxIntervalPx;
            long minArea = minAreaPx2 < 0 ? 0 : minAreaPx2;
            return new GrayHillDefectOptions
            {
                StandardThreshold = tstd,
                MinThreshold = tmin,
                IntervalPx = rPx,
                MinAreaPx2 = minArea
            };
        }

        public static double NormalizeThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < 0) return 0;
            if (value > 1) return 1;
            return value;
        }
    }
}
