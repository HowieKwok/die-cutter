using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Globalization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 检测参数与评分常量归一化工具，检测器与界面共用。
    /// 内部检测阈值固定（山丘 0.50、弱斑 0.15），界面判定分数 S 只做综合明显度 score 切点，不改写内部阈值。
    /// 现行 score = 对比度 V × 尺寸软因子（0.75~1.35）经近比例软饱和映射（Vsat=10），V=1→0.10、V=2→0.20、V=5→0.50。
    /// </summary>
    public static class GrayHillDetectionParams
    {
        public static int NormalizeGridSize(int value)
        {
            if (value < 2) return GraySurfaceNormalizer.DefaultMaxGridSize;
            if (value > 512) return 512;
            return value;
        }

        /// <summary>粗尺度匹配滤波（原弱斑 DoG）峰值阈值（归一化刻度 0.01~1）：1 等价旧刻度 5.0，即关闭粗尺度补充。</summary>
        public const double DefaultWeakSpotPeakThreshold = 0.15;
        public const double MinWeakSpotPeakThreshold = 0.01;
        public const double MaxWeakSpotPeakThreshold = 1.0;

        /// <summary>归一化刻度与旧刻度（0.05~5.0）的换算倍数，最大值 1 对应旧刻度 5。</summary>
        public const double WeakSpotLegacyScale = 5.0;

        /// <summary>
        /// 弱斑响应阈值的噪声缩放下限（=标定回差下沿 1-0.10=0.9）：
        /// 噪声低于标定回差下沿后不再继续降低响应阈值，避免低噪声下的材质纹理/量化起伏被放大成门限附近弱斑。
        /// </summary>
        public const double MinWeakSpotThresholdScale = 0.9;

        /// <summary>
        /// 判定分数默认值 0.075：最小尺寸因子 0.75 下内部检测门限 V=1 对应 score=0.75/10=0.075，
        /// S≤0.075 保留全部通过内部阈值的候选；旧曲线 XML 默认值加载时迁移为新默认。
        /// </summary>
        public const double DefaultObviousnessThreshold = 0.075;
        public const double MinObviousnessThreshold = 0.01;
        public const double MaxObviousnessThreshold = 1.0;

        /// <summary>当前评分映射版本；旧 XML 缺省 0，保存时写入当前版本，用于检测分数旧默认值迁移。</summary>
        public const int CurrentScoreCurveVersion = 5;
        /// <summary>旧曲线检测分数默认值：阶段3/5 为 0.50，更早为 0.15，阶段10 为 0.10。</summary>
        private const double LegacyDefaultObviousnessThresholdV1 = 0.50;
        private const double LegacyDefaultObviousnessThresholdV0 = 0.15;
        private const double LegacyDefaultObviousnessThresholdV2 = 0.10;

        /// <summary>综合明显度尺寸软因子默认参数：SizeFactor=minF+(maxF-minF)*A/(A+HalfArea)。</summary>
        public const double DefaultSizeMinFactor = 0.75;
        public const double DefaultSizeMaxFactor = 1.35;
        public const double DefaultSizeHalfAreaPx2 = 2000.0;
        /// <summary>ROI 前置通道默认参数：固定灰度参考值与亮/暗偏差，仅 ROI 均值明显偏离时启用。</summary>
        public const double DefaultRoiReferenceGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
        public const double DefaultRoiDarkDeviation = DefaultRoiReferenceGray * 0.5;
        public const double DefaultRoiBrightDeviation = (255.0 - DefaultRoiReferenceGray) * 0.5;

        /// <summary>
        /// 旧 XML 检测分数迁移（版本 &lt;5）：
        /// 历史默认 0.50/0.15/0.10 映射为新默认 0.075；显式旧阈值按旧曲线反推 V 后映射到现行近比例分数。
        /// </summary>
        public static double MigrateLegacyObviousnessThreshold(double value, int loadedVersion)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return DefaultObviousnessThreshold;
            double s = NormalizeObviousnessThreshold(value, DefaultObviousnessThreshold);
            if (loadedVersion >= CurrentScoreCurveVersion) return s;
            if (Math.Abs(s - DefaultObviousnessThreshold) <= 1e-9
                || Math.Abs(s - LegacyDefaultObviousnessThresholdV2) <= 1e-9)
                return DefaultObviousnessThreshold;
            if (loadedVersion < 2
                && (Math.Abs(s - LegacyDefaultObviousnessThresholdV1) <= 1e-9
                    || Math.Abs(s - LegacyDefaultObviousnessThresholdV0) <= 1e-9))
                return DefaultObviousnessThreshold;
            double legacyV = GrayConspicuityScorer.LegacyScoreToV(s);
            double mapped = GrayConspicuityScorer.MapVToScore(legacyV);
            return NormalizeObviousnessThreshold(mapped, DefaultObviousnessThreshold);
        }

        /// <summary>二维统一响应 z 的纯对比度分数（不含尺寸因子；z=ZRef×0.5≈8.55 对应 V=1→0.10）。</summary>
        public static double MapUnifiedZToScore(double z)
        {
            double a = double.IsNaN(z) || double.IsInfinity(z) ? 0 : Math.Abs(z);
            return GrayConspicuityScorer.ScoreFromAmplitude(a, GrayAnomalyEnhancer.ZRef * ObviousnessReferenceThreshold);
        }

        /// <summary>原始对比度观测量 V_base 映射到现行分数（不含尺寸因子）。</summary>
        public static double MapContrastVToScore(double rawContrastV)
        {
            return GrayConspicuityScorer.MapVToScore(rawContrastV);
        }

        /// <summary>综合明显度评分：V_eff=rawV×sizeFactor×structFactor×priorFactor，经近比例软饱和映射。</summary>
        public static double MapCompositeScore(double rawContrastV, double sizeFactor,
            double structFactor = 1.0, double priorFactor = 1.0)
        {
            double sf = double.IsNaN(sizeFactor) || sizeFactor <= 0 ? 1.0 : sizeFactor;
            double st = double.IsNaN(structFactor) || structFactor <= 0 ? 1.0 : structFactor;
            double pr = double.IsNaN(priorFactor) || priorFactor <= 0 ? 1.0 : priorFactor;
            double v = rawContrastV * sf * st * pr;
            return GrayConspicuityScorer.MapVToScore(v);
        }

        /// <summary>山丘评分固定参考基准（h=0.5，raw z=8.55）兼内部检测阈值：评分归一与主丘资格始终用它，不随界面 S 变化。</summary>
        public const double ObviousnessReferenceThreshold = 0.50;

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

        /// <summary>检测分数设为 1 时使用的极高分截止值（1=只保留分数≥0.99 的极明显缺陷）。</summary>
        public const double TopTierScoreCutoff = 0.99;

        /// <summary>检测分数归一化：非法值回退，范围 0.01~1.0。</summary>
        public static double NormalizeObviousnessThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < MinObviousnessThreshold) return MinObviousnessThreshold;
            if (value > MaxObviousnessThreshold) return MaxObviousnessThreshold;
            return value;
        }

        /// <summary>判定分数归一化值映射为候选明显度分数过滤下限：≥0.99 统一按极高分截止值 0.99 处理（保持单调不回落）。</summary>
        public static double MapObviousnessToDetectionScoreThreshold(double normalizedThreshold)
        {
            double s = NormalizeObviousnessThreshold(normalizedThreshold, DefaultObviousnessThreshold);
            if (s >= TopTierScoreCutoff) return TopTierScoreCutoff;
            return s;
        }

        /// <summary>剖面条带/背景暗带强度比（相对检测门限倍数）映射为现行综合前对比度分数：V=1→0.10、2→0.20、5→0.50。</summary>
        public static double MapSupplementStrengthToObviousnessScore(double strengthRatio)
        {
            return GrayConspicuityScorer.MapVToScore(strengthRatio);
        }

        /// <summary>粗尺度匹配滤波峰值阈值归一化：非法值回退，范围 0.01~1.0（1=关闭粗尺度补充）。</summary>
        public static double NormalizeWeakSpotPeakThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < MinWeakSpotPeakThreshold) return MinWeakSpotPeakThreshold;
            if (value > MaxWeakSpotPeakThreshold) return MaxWeakSpotPeakThreshold;
            return value;
        }

        /// <summary>阈值达到上限 1 时关闭粗尺度匹配滤波补充。</summary>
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

        /// <summary>按高级检测参数构建山丘判定选项（含结构区域生长与自适应低阈值参数）。</summary>
        public static GrayHillDefectOptions BuildOptions(AdvancedDetectionParams advanced)
        {
            AdvancedDetectionParams p = AdvancedDetectionParams.From(advanced);
            return new GrayHillDefectOptions
            {
                StandardThreshold = NormalizeThreshold(p.HillStandardThreshold, ObviousnessReferenceThreshold),
                MinAreaPx2 = 0,
                GrayMergeMaxDiff = p.GrayMergeMaxDiff,
                BackgroundSigmaMultiplier = p.BackgroundSigmaMultiplier,
                MinLineSeedContrastGray = p.MinLineSeedContrastGray,
                MinBlobSeedContrastGray = p.MinBlobSeedContrastGray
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
