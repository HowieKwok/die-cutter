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

        public const double DefaultWeakSpotPeakThreshold = 0.75;
        public const double MinWeakSpotPeakThreshold = 0.05;
        public const double MaxWeakSpotPeakThreshold = 5.0;

        /// <summary>弱斑匹配滤波峰值响应阈值归一化：非法值回退，范围 0.05~5.0（灰度级）。</summary>
        public static double NormalizeWeakSpotPeakThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < MinWeakSpotPeakThreshold) return MinWeakSpotPeakThreshold;
            if (value > MaxWeakSpotPeakThreshold) return MaxWeakSpotPeakThreshold;
            return value;
        }

        public static GrayHillDefectOptions BuildOptions(double standardThreshold)
        {
            double tstd = NormalizeThreshold(standardThreshold, 0.5);
            return new GrayHillDefectOptions
            {
                StandardThreshold = tstd,
                MinAreaPx2 = 0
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
