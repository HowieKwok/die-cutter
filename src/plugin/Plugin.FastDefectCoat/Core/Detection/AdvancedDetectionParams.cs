using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 高级检测参数（开发调试）：保留 19 项托管层可调阈值/比例，默认值即生产标定口径。
    /// 随插件主参数 XML（ParamsFastDefectCoat）一并持久化；属性变化时通过 Changed 通知界面实时应用。
    /// </summary>
    [Serializable]
    public sealed class AdvancedDetectionParams
    {
        #region 字段

        private double noiseReferenceSigma = GrayAnomalyEnhancer.DefaultRoiNoiseSigma;
        private double hillStandardThreshold = GrayHillDetectionParams.ObviousnessReferenceThreshold;
        private double weakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
        private double absoluteAmplitudeThreshold = 4.0;
        private double verticalSliverDeviationThreshold = GrayProfileChannelAnalyzer.VerticalSliverDeviationThreshold;
        private double backgroundBandGrayDrop = GrayProfileChannelAnalyzer.BackgroundBandGrayDrop;
        private double boundaryBackgroundMarginWork = 20.0;
        private double consolidationMaskCoverageMin = 0.30;
        private double grayMergeMaxDiff = 8.0;
        private double minLineSeedContrastGray = 2.0;
        private double minBlobSeedContrastGray = 2.5;
        private double backgroundSigmaMultiplier = 3.0;
        private double coarseBlobScale = 1.0;
        private double coarseBlobOverwriteRatio = 0.9;
        private double coarseBlobMinProminence = 0.8;
        private double coarseBlobNoiseSigmaMultiple = 1.5;
        private double roiReferenceGray = GrayHillDetectionParams.DefaultRoiReferenceGray;
        private double roiDarkDeviation = GrayHillDetectionParams.DefaultRoiDarkDeviation;
        private double roiBrightDeviation = GrayHillDetectionParams.DefaultRoiBrightDeviation;
        private bool suppressChanged;

        #endregion

        #region 属性

        /// <summary>参数值发生变化时触发，用于实时应用与未保存状态跟踪。</summary>
        public event EventHandler Changed;

        /// <summary>噪声σ参考基准（离线标定的 OK 图噪声σ中位数）。</summary>
        public double NoiseReferenceSigma { get => noiseReferenceSigma; set => SetValue(ref noiseReferenceSigma, value); }
        /// <summary>山丘标准阈值 [0,1]：|h| 严格大于该值的峰才可能成为缺陷种子；只影响候选集合，不改变分数（评分基准固定 0.50）。</summary>
        public double HillStandardThreshold { get => hillStandardThreshold; set => SetValue(ref hillStandardThreshold, value); }
        /// <summary>粗尺度匹配滤波（原弱斑 DoG）峰值阈值（0.01~1，默认 0.15，1=关闭粗尺度补充）。</summary>
        public double WeakSpotPeakThreshold { get => weakSpotPeakThreshold; set => SetValue(ref weakSpotPeakThreshold, value); }
        /// <summary>绝对幅值保护：候选相对 ROI 主体亮度（P75）的最小绝对灰度差；0=关闭。</summary>
        public double AbsoluteAmplitudeThreshold { get => absoluteAmplitudeThreshold; set => SetValue(ref absoluteAmplitudeThreshold, value); }
        /// <summary>竖向条带：列剖面局部趋势偏差门限（灰度级）。</summary>
        public double VerticalSliverDeviationThreshold { get => verticalSliverDeviationThreshold; set => SetValue(ref verticalSliverDeviationThreshold, value); }
        /// <summary>贴边背景暗带：相对 ROI 主体亮度（P75）的平均暗降门限（灰度级）。</summary>
        public double BackgroundBandGrayDrop { get => backgroundBandGrayDrop; set => SetValue(ref backgroundBandGrayDrop, value); }
        /// <summary>边界强结构保护带宽度（工作像素）。</summary>
        public double BoundaryBackgroundMarginWork { get => boundaryBackgroundMarginWork; set => SetValue(ref boundaryBackgroundMarginWork, value); }
        /// <summary>统一合并：同极性/跨路径掩码较小面积覆盖率阈值。</summary>
        public double ConsolidationMaskCoverageMin { get => consolidationMaskCoverageMin; set => SetValue(ref consolidationMaskCoverageMin, value); }
        /// <summary>合并灰度相似差：同极性/相邻分块列背景残差均值差门限（工作灰度级）。</summary>
        public double GrayMergeMaxDiff { get => grayMergeMaxDiff; set => SetValue(ref grayMergeMaxDiff, value); }
        /// <summary>线状种子最小跨截面真实灰度落差（工作灰度级）。</summary>
        public double MinLineSeedContrastGray { get => minLineSeedContrastGray; set => SetValue(ref minLineSeedContrastGray, value); }
        /// <summary>斑种子最小真实灰度落差（工作灰度级）。</summary>
        public double MinBlobSeedContrastGray { get => minBlobSeedContrastGray; set => SetValue(ref minBlobSeedContrastGray, value); }
        /// <summary>山丘自适应低阈值背景σ倍数（低阈值=中值+倍数×1.4826×MAD）。</summary>
        public double BackgroundSigmaMultiplier { get => backgroundSigmaMultiplier; set => SetValue(ref backgroundSigmaMultiplier, value); }
        /// <summary>统一粗尺度斑响应相对门限的 z 缩放系数（默认 1.0）。</summary>
        public double CoarseBlobScale { get => coarseBlobScale; set => SetValue(ref coarseBlobScale, value); }
        /// <summary>粗尺度斑覆盖细结构格判定比例（默认 0.9）。</summary>
        public double CoarseBlobOverwriteRatio { get => coarseBlobOverwriteRatio; set => SetValue(ref coarseBlobOverwriteRatio, value); }
        /// <summary>粗尺度斑统一极值校验最小 prominence（灰度级，默认 0.8）。</summary>
        public double CoarseBlobMinProminence { get => coarseBlobMinProminence; set => SetValue(ref coarseBlobMinProminence, value); }
        /// <summary>粗尺度斑统一极值校验噪声σ倍数（默认 1.5）。</summary>
        public double CoarseBlobNoiseSigmaMultiple { get => coarseBlobNoiseSigmaMultiple; set => SetValue(ref coarseBlobNoiseSigmaMultiple, value); }
        /// <summary>ROI 前置通道灰度参考值（默认 73，仅 ROI 均值明显偏离时启用，不参与常规自适应阈值）。</summary>
        public double RoiReferenceGray { get => roiReferenceGray; set => SetValue(ref roiReferenceGray, value); }
        /// <summary>ROI 前置通道暗偏差（默认 36.5）：ROI 均值 ≤ 参考值-暗偏差 时进入暗区通道。</summary>
        public double RoiDarkDeviation { get => roiDarkDeviation; set => SetValue(ref roiDarkDeviation, value); }
        /// <summary>ROI 前置通道亮偏差（默认 91）：ROI 均值 ≥ 参考值+亮偏差 时进入亮区通道。</summary>
        public double RoiBrightDeviation { get => roiBrightDeviation; set => SetValue(ref roiBrightDeviation, value); }

        #endregion

        /// <summary>创建默认高级参数（与现有生产常量完全一致）。</summary>
        public static AdvancedDetectionParams CreateDefault()
        {
            return new AdvancedDetectionParams();
        }

        /// <summary>从来源克隆并归一化；来源为空时返回默认值。</summary>
        public static AdvancedDetectionParams From(AdvancedDetectionParams source)
        {
            return source == null ? new AdvancedDetectionParams() : source.CloneNormalized();
        }

        /// <summary>拷贝（不复制事件订阅）。</summary>
        public AdvancedDetectionParams Clone()
        {
            AdvancedDetectionParams copy = new AdvancedDetectionParams();
            copy.CopyFieldsFrom(this);
            return copy;
        }

        /// <summary>克隆并做范围归一化。</summary>
        public AdvancedDetectionParams CloneNormalized()
        {
            AdvancedDetectionParams copy = Clone();
            copy.Normalize();
            return copy;
        }

        /// <summary>把来源字段复制到当前对象，变化后触发一次 Changed。</summary>
        public void CopyFrom(AdvancedDetectionParams source)
        {
            if (source == null) return;
            bool oldSuppress = suppressChanged;
            suppressChanged = true;
            CopyFieldsFrom(source);
            suppressChanged = oldSuppress;
            if (!oldSuppress) Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>恢复默认值。</summary>
        public void ResetToDefaults()
        {
            CopyFrom(CreateDefault());
        }

        /// <summary>判断与另一份参数是否逐项相等（用于未保存状态判断）。</summary>
        public bool ValueEquals(AdvancedDetectionParams other)
        {
            if (other == null) return false;
            return noiseReferenceSigma == other.noiseReferenceSigma
                && hillStandardThreshold == other.hillStandardThreshold
                && weakSpotPeakThreshold == other.weakSpotPeakThreshold
                && absoluteAmplitudeThreshold == other.absoluteAmplitudeThreshold
                && verticalSliverDeviationThreshold == other.verticalSliverDeviationThreshold
                && backgroundBandGrayDrop == other.backgroundBandGrayDrop
                && boundaryBackgroundMarginWork == other.boundaryBackgroundMarginWork
                && consolidationMaskCoverageMin == other.consolidationMaskCoverageMin
                && grayMergeMaxDiff == other.grayMergeMaxDiff
                && minLineSeedContrastGray == other.minLineSeedContrastGray
                && minBlobSeedContrastGray == other.minBlobSeedContrastGray
                && backgroundSigmaMultiplier == other.backgroundSigmaMultiplier
                && coarseBlobScale == other.coarseBlobScale
                && coarseBlobOverwriteRatio == other.coarseBlobOverwriteRatio
                && coarseBlobMinProminence == other.coarseBlobMinProminence
                && coarseBlobNoiseSigmaMultiple == other.coarseBlobNoiseSigmaMultiple
                && roiReferenceGray == other.roiReferenceGray
                && roiDarkDeviation == other.roiDarkDeviation
                && roiBrightDeviation == other.roiBrightDeviation;
        }

        /// <summary>按约定范围归一化所有字段，非法值回退默认值；有变化时触发一次 Changed。</summary>
        public void Normalize()
        {
            bool oldSuppress = suppressChanged;
            suppressChanged = true;
            bool changed = false;
            changed |= SetValue(ref noiseReferenceSigma, ClampFinite(noiseReferenceSigma, GrayAnomalyEnhancer.DefaultRoiNoiseSigma, 0.01, 5.0));
            changed |= SetValue(ref hillStandardThreshold, GrayHillDetectionParams.NormalizeThreshold(hillStandardThreshold,
                GrayHillDetectionParams.ObviousnessReferenceThreshold));
            changed |= SetValue(ref weakSpotPeakThreshold, GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(weakSpotPeakThreshold,
                GrayHillDetectionParams.DefaultWeakSpotPeakThreshold));
            changed |= SetValue(ref absoluteAmplitudeThreshold, ClampFinite(absoluteAmplitudeThreshold, 4.0, 0.0, 255.0));
            changed |= SetValue(ref verticalSliverDeviationThreshold, ClampFinite(verticalSliverDeviationThreshold,
                GrayProfileChannelAnalyzer.VerticalSliverDeviationThreshold, 0.1, 255.0));
            changed |= SetValue(ref backgroundBandGrayDrop, ClampFinite(backgroundBandGrayDrop,
                GrayProfileChannelAnalyzer.BackgroundBandGrayDrop, 0.1, 255.0));
            changed |= SetValue(ref boundaryBackgroundMarginWork, ClampFinite(boundaryBackgroundMarginWork, 20.0, 0.0, 200.0));
            changed |= SetValue(ref consolidationMaskCoverageMin, ClampFinite(consolidationMaskCoverageMin, 0.30, 0.0, 1.0));
            changed |= SetValue(ref grayMergeMaxDiff, ClampFinite(grayMergeMaxDiff, 8.0, 0.0, 255.0));
            changed |= SetValue(ref minLineSeedContrastGray, ClampFinite(minLineSeedContrastGray, 2.0, 0.0, 255.0));
            changed |= SetValue(ref minBlobSeedContrastGray, ClampFinite(minBlobSeedContrastGray, 2.5, 0.0, 255.0));
            changed |= SetValue(ref backgroundSigmaMultiplier, ClampFinite(backgroundSigmaMultiplier, 3.0, 0.0, 10.0));
            changed |= SetValue(ref coarseBlobScale, ClampFinite(coarseBlobScale, 1.0, 0.1, 5.0));
            changed |= SetValue(ref coarseBlobOverwriteRatio, ClampFinite(coarseBlobOverwriteRatio, 0.9, 0.1, 3.0));
            changed |= SetValue(ref coarseBlobMinProminence, ClampFinite(coarseBlobMinProminence, 0.8, 0.0, 20.0));
            changed |= SetValue(ref coarseBlobNoiseSigmaMultiple, ClampFinite(coarseBlobNoiseSigmaMultiple, 1.5, 0.0, 10.0));
            changed |= SetValue(ref roiReferenceGray, ClampFinite(roiReferenceGray, GrayHillDetectionParams.DefaultRoiReferenceGray, 0.0, 255.0));
            changed |= SetValue(ref roiDarkDeviation, ClampFinite(roiDarkDeviation, GrayHillDetectionParams.DefaultRoiDarkDeviation, 1.0, 255.0));
            changed |= SetValue(ref roiBrightDeviation, ClampFinite(roiBrightDeviation, GrayHillDetectionParams.DefaultRoiBrightDeviation, 1.0, 255.0));
            suppressChanged = oldSuppress;
            if (changed && !oldSuppress) Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>转换为剖面通道参数。</summary>
        public GrayProfileChannelOptions CreateProfileChannelOptions()
        {
            AdvancedDetectionParams p = CloneNormalized();
            return new GrayProfileChannelOptions
            {
                VerticalSliverDeviationThreshold = p.VerticalSliverDeviationThreshold,
                BackgroundBandGrayDrop = p.BackgroundBandGrayDrop
            };
        }

        /// <summary>转换为统一尺度空间标定参数。</summary>
        public UnifiedScaleSpaceOptions CreateUnifiedScaleSpaceOptions()
        {
            AdvancedDetectionParams p = CloneNormalized();
            return new UnifiedScaleSpaceOptions
            {
                CoarseScale = p.CoarseBlobScale,
                CoarseOverwriteRatio = p.CoarseBlobOverwriteRatio,
                ValidationMinProminence = p.CoarseBlobMinProminence,
                ValidationNoiseSigmaMultiple = p.CoarseBlobNoiseSigmaMultiple
            };
        }

        /// <summary>转换为精修参数（亮度基准与阈值缩放由调用方按当前帧回填，其余使用生产默认值）。</summary>
        public GrayDefectRefineOptions CreateRefineOptions()
        {
            AdvancedDetectionParams p = CloneNormalized();
            return new GrayDefectRefineOptions
            {
                WeakSpotPeakThreshold = p.WeakSpotPeakThreshold,
                AbsoluteAmplitudeThreshold = p.AbsoluteAmplitudeThreshold,
                ConsolidationMaskCoverageMin = p.ConsolidationMaskCoverageMin,
                GrayMergeMaxDiff = p.GrayMergeMaxDiff,
                BoundaryBackgroundMarginWork = p.BoundaryBackgroundMarginWork,
                UnifiedScaleSpace = p.CreateUnifiedScaleSpaceOptions()
            };
        }

        private bool SetValue<T>(ref T field, T value)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            if (!suppressChanged) Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }

        private void CopyFieldsFrom(AdvancedDetectionParams source)
        {
            noiseReferenceSigma = source.noiseReferenceSigma;
            hillStandardThreshold = source.hillStandardThreshold;
            weakSpotPeakThreshold = source.weakSpotPeakThreshold;
            absoluteAmplitudeThreshold = source.absoluteAmplitudeThreshold;
            verticalSliverDeviationThreshold = source.verticalSliverDeviationThreshold;
            backgroundBandGrayDrop = source.backgroundBandGrayDrop;
            boundaryBackgroundMarginWork = source.boundaryBackgroundMarginWork;
            consolidationMaskCoverageMin = source.consolidationMaskCoverageMin;
            grayMergeMaxDiff = source.grayMergeMaxDiff;
            minLineSeedContrastGray = source.minLineSeedContrastGray;
            minBlobSeedContrastGray = source.minBlobSeedContrastGray;
            backgroundSigmaMultiplier = source.backgroundSigmaMultiplier;
            coarseBlobScale = source.coarseBlobScale;
            coarseBlobOverwriteRatio = source.coarseBlobOverwriteRatio;
            coarseBlobMinProminence = source.coarseBlobMinProminence;
            coarseBlobNoiseSigmaMultiple = source.coarseBlobNoiseSigmaMultiple;
            roiReferenceGray = source.roiReferenceGray;
            roiDarkDeviation = source.roiDarkDeviation;
            roiBrightDeviation = source.roiBrightDeviation;
        }

        private static double ClampFinite(double value, double fallback, double min, double max)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
