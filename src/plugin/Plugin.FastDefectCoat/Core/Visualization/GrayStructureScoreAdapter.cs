using System;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 结构响应到旧高度/评分尺度的集中标定：
    /// 归一化 Hessian 响应（局部噪声单位）乘以固定结构增益得到 z，
    /// 再按旧 ZRef 软饱和映射到 [-1,1] 高度；灰度落差估算用于种子绝对门限与诊断。
    /// 标定使用固定物理尺度，不依赖单幅图像内容重新归一化。
    /// </summary>
    internal static class GrayStructureScoreAdapter
    {
        /// <summary>归一化结构响应到旧 z 尺度的固定增益（与 0.5 种子门限/旧评分曲线配套标定）。</summary>
        public const double StructureGain = 0.67;
        /// <summary>匹配宽度高斯线峰值二阶导数因子（用于归一化响应估算真实灰度落差）。</summary>
        public const double LinePeakResponseFactor = 0.354;
        /// <summary>各向同性斑峰值响应因子。</summary>
        public const double BlobPeakResponseFactor = 0.5;

        public static double NormalizedToZ(double normalizedResponse)
        {
            return normalizedResponse * StructureGain;
        }

        public static double ZToHeight(double z)
        {
            if (double.IsNaN(z) || double.IsInfinity(z)) return 0;
            double abs = Math.Abs(z);
            double h = abs > 0 ? Math.Min(1.0, abs / GrayAnomalyEnhancer.ZRef) : 0.0;
            return z < 0 ? -h : h;
        }

        public static double EstimateContrastGray(double normalizedMagnitude, double localNoise,
            double scaleNoiseGain, bool line)
        {
            double factor = line ? LinePeakResponseFactor : BlobPeakResponseFactor;
            if (factor <= 1e-9) return 0;
            double gray = normalizedMagnitude * localNoise * scaleNoiseGain / factor;
            return gray > 0 ? gray : 0;
        }
    }
}
