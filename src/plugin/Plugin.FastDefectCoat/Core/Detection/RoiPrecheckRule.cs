using System;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// ROI 前置通道判定规则（纯计算，不依赖 HALCON）：
    /// 当 ROI 灰度均值相对固定产品参考灰度出现足够大的暗/亮偏差时触发前置通道，
    /// 并给出 HALCON Threshold 使用的灰度上下界。
    /// </summary>
    public static class RoiPrecheckRule
    {
        public static bool TryDecide(double roiMean, double referenceGray, double darkDeviation,
            double brightDeviation, out bool isLight, out int thresholdMin, out int thresholdMax)
        {
            isLight = false;
            thresholdMin = 0;
            thresholdMax = 255;
            if (double.IsNaN(roiMean) || double.IsInfinity(roiMean)
                || double.IsNaN(referenceGray) || double.IsInfinity(referenceGray)
                || double.IsNaN(darkDeviation) || double.IsInfinity(darkDeviation)
                || double.IsNaN(brightDeviation) || double.IsInfinity(brightDeviation))
                return false;
            double darkLimit = referenceGray - darkDeviation;
            double brightLimit = referenceGray + brightDeviation;
            if (roiMean <= darkLimit)
            {
                isLight = false;
                thresholdMin = 0;
                thresholdMax = ClampByte((int)Math.Floor(darkLimit));
                return true;
            }
            if (roiMean >= brightLimit)
            {
                isLight = true;
                thresholdMin = ClampByte((int)Math.Ceiling(brightLimit));
                thresholdMax = 255;
                return true;
            }
            return false;
        }

        private static int ClampByte(int value)
        {
            if (value < 0) return 0;
            if (value > 255) return 255;
            return value;
        }
    }
}
