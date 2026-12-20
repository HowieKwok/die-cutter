using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Globalization;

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

        /// <summary>弱斑峰值阈值（归一化刻度 0.01~1）：1 等价旧刻度 5.0，即关闭弱斑匹配滤波。</summary>
        public const double DefaultWeakSpotPeakThreshold = 0.15;
        public const double MinWeakSpotPeakThreshold = 0.01;
        public const double MaxWeakSpotPeakThreshold = 1.0;

        /// <summary>归一化刻度与旧刻度（0.05~5.0）的换算倍数，最大值 1 对应旧刻度 5。</summary>
        public const double WeakSpotLegacyScale = 5.0;

        /// <summary>检测分数：默认 0.15 等价原默认基线（山丘 0.50 + 弱斑 0.15）。</summary>
        public const double DefaultObviousnessThreshold = 0.15;
        public const double MinObviousnessThreshold = 0.01;
        public const double MaxObviousnessThreshold = 1.0;

        /// <summary>统一参数参考点：0.5 对应原山丘标准阈值 0.50，并关闭弱斑补充。</summary>
        public const double ObviousnessReferenceThreshold = 0.50;

        /// <summary>统一参数上限 1 对应的山丘上调阈值（由全测试集 GT 峰值分布标定）。</summary>
        public const double ObviousnessHighHillThreshold = 0.90;

        /// <summary>候选分数上限：分数单调趋近但永不等于 1。</summary>
        public const double MaxCandidateScore = 0.999;

        /// <summary>候选分数统一显示格式（三位小数，避免 0.999 四舍五入显示为 1.00）。</summary>
        public const string CandidateScoreFormat = "F3";

        /// <summary>按统一精度格式化候选分数；非有限值显示“-”。</summary>
        public static string FormatCandidateScore(double score)
        {
            if (double.IsNaN(score) || double.IsInfinity(score)) return "-";
            return score.ToString(CandidateScoreFormat, CultureInfo.InvariantCulture);
        }

        /// <summary>山丘原始 r 曲线尺度（平方指数曲线离线标定：raw 26.84→0.655，R95≈54.3，R99≈68.7）。</summary>
        public const double HillScoreAsymptoticScale = 30.0;

        /// <summary>山丘原始 r 曲线形状指数（2=平方指数，压低中段、突出极高档）。</summary>
        public const double HillScoreCurvePower = 2.0;

        /// <summary>检测分数设为 1 时使用的极高分截止值（1=只保留分数>=0.99 的极明显缺陷）。</summary>
        public const double TopTierScoreCutoff = 0.99;

        /// <summary>检测分数归一化：非法值回退，范围 0.01~1.0。</summary>
        public static double NormalizeObviousnessThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < MinObviousnessThreshold) return MinObviousnessThreshold;
            if (value > MaxObviousnessThreshold) return MaxObviousnessThreshold;
            return value;
        }

        /// <summary>检测分数映射为山丘标准阈值：≤0.5 固定 0.5；0.5~1 线性上调到 0.90。</summary>
        public static double MapObviousnessToHillThreshold(double normalizedThreshold)
        {
            double s = NormalizeObviousnessThreshold(normalizedThreshold, DefaultObviousnessThreshold);
            if (s <= ObviousnessReferenceThreshold) return ObviousnessReferenceThreshold;
            double ratio = (s - ObviousnessReferenceThreshold) / (MaxObviousnessThreshold - ObviousnessReferenceThreshold);
            return ObviousnessReferenceThreshold + ratio * (ObviousnessHighHillThreshold - ObviousnessReferenceThreshold);
        }

        /// <summary>
        /// 检测分数映射为内部弱斑阈值（归一化 0.01~1，1=关闭）：
        /// ≤0.15 与原弱斑线性映射一致；0.15~0.5 线性升到关闭；≥0.5 关闭弱斑。
        /// </summary>
        public static double MapObviousnessToWeakThreshold(double normalizedThreshold)
        {
            double s = NormalizeObviousnessThreshold(normalizedThreshold, DefaultObviousnessThreshold);
            if (s >= ObviousnessReferenceThreshold) return MaxWeakSpotPeakThreshold;
            if (s <= DefaultWeakSpotPeakThreshold) return s;
            double ratio = (s - DefaultWeakSpotPeakThreshold) / (ObviousnessReferenceThreshold - DefaultWeakSpotPeakThreshold);
            return DefaultWeakSpotPeakThreshold + ratio * (MaxWeakSpotPeakThreshold - DefaultWeakSpotPeakThreshold);
        }

        /// <summary>
        /// 山丘主丘原始响应 r（未截断 z）映射为候选分数：
        /// r0=ZRef*0.5 对应 h=0.5；平方指数曲线 q=0.5+0.499*(1-exp(-((r-r0)/scale)^power))，渐近趋近 0.999，永不等于 1。
        /// </summary>
        public static double MapHillRawResponseToObviousnessScore(double rawResponse)
        {
            double r0 = GrayAnomalyEnhancer.ZRef * ObviousnessReferenceThreshold;
            double r = double.IsNaN(rawResponse) || double.IsInfinity(rawResponse) ? 0 : Math.Abs(rawResponse);
            if (r <= r0) return ObviousnessReferenceThreshold;
            double u = (r - r0) / HillScoreAsymptoticScale;
            double shaped = Math.Pow(u, HillScoreCurvePower);
            double q = ObviousnessReferenceThreshold
                + (MaxCandidateScore - ObviousnessReferenceThreshold)
                * (1.0 - Math.Exp(-shaped));
            return q > MaxCandidateScore ? MaxCandidateScore : q;
        }

        /// <summary>检测分数归一化值映射为候选分数过滤下限：≥0.99 统一按极高分截止值 0.99 处理（保持单调不回落）。</summary>
        public static double MapObviousnessToDetectionScoreThreshold(double normalizedThreshold)
        {
            double s = NormalizeObviousnessThreshold(normalizedThreshold, DefaultObviousnessThreshold);
            if (s >= TopTierScoreCutoff) return TopTierScoreCutoff;
            return s;
        }

        /// <summary>
        /// 弱斑未截断 DoG 峰值响应（工作灰度级，含 ROI 亮度缩放 b）映射为候选分数：
        /// 与弱斑阈值曲线互逆，分数始终小于 0.5。
        /// </summary>
        public static double MapWeakPeakResponseToObviousnessScore(double rawPeakResponse, double brightnessScale)
        {
            if (double.IsNaN(rawPeakResponse) || double.IsInfinity(rawPeakResponse) || rawPeakResponse <= 0) return 0;
            double b = brightnessScale > 0 && !double.IsNaN(brightnessScale) && !double.IsInfinity(brightnessScale)
                ? brightnessScale : 1.0;
            double t = rawPeakResponse / (WeakSpotLegacyScale * b);
            if (t <= DefaultWeakSpotPeakThreshold) return Math.Min(t, MaxObviousnessThreshold);
            if (t >= MaxWeakSpotPeakThreshold) return ObviousnessReferenceThreshold;
            double ratio = (t - DefaultWeakSpotPeakThreshold)
                / (MaxWeakSpotPeakThreshold - DefaultWeakSpotPeakThreshold);
            return DefaultObviousnessThreshold + ratio * (ObviousnessReferenceThreshold - DefaultObviousnessThreshold);
        }

        /// <summary>补充类候选按相对阈值的强度倍数映射分数：倍数 1→0.15，越大越接近 1。</summary>
        public static double MapSupplementStrengthToObviousnessScore(double strengthRatio)
        {
            if (double.IsNaN(strengthRatio) || double.IsInfinity(strengthRatio) || strengthRatio <= 1.0)
                return DefaultObviousnessThreshold;
            double score = DefaultObviousnessThreshold
                + (MaxCandidateScore - DefaultObviousnessThreshold) * (1.0 - 1.0 / strengthRatio);
            return Math.Min(MaxCandidateScore, score);
        }

        /// <summary>弱斑峰值阈值归一化：非法值回退，范围 0.01~1.0（1=关闭弱斑）。</summary>
        public static double NormalizeWeakSpotPeakThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < MinWeakSpotPeakThreshold) return MinWeakSpotPeakThreshold;
            if (value > MaxWeakSpotPeakThreshold) return MaxWeakSpotPeakThreshold;
            return value;
        }

        /// <summary>阈值达到上限 1 时关闭弱斑匹配滤波。</summary>
        public static bool IsWeakSpotDisabled(double normalizedThreshold)
        {
            return normalizedThreshold >= MaxWeakSpotPeakThreshold;
        }

        /// <summary>
        /// 归一化阈值映射为 DOG 响应峰值阈值（工作尺度灰度级，含 ROI 亮度缩放）：
        /// 0.01~1 线性映射到旧刻度 0.05~5（默认 0.15 等价旧 0.75），1 由调用方直接关闭。
        /// </summary>
        public static double MapWeakSpotResponseThreshold(double normalizedThreshold, double brightnessScale)
        {
            double t = NormalizeWeakSpotPeakThreshold(normalizedThreshold, DefaultWeakSpotPeakThreshold);
            return t * WeakSpotLegacyScale * brightnessScale;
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
