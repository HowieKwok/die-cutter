using System.Collections.Generic;
using System.Linq;

namespace Plugin.FastDefectCoat.Core.Rules
{
    /// <summary>
    /// 快速缺陷检测专属特征项。
    /// FeatureKey 直接按字符串落盘，避免与共享 DefectRuleClassifier 的 PicFeatureType 枚举混用。
    /// </summary>
    public sealed class FastFeatureOption
    {
        public FastFeatureOption(string key, string displayName, string description, string rangeDescription)
        {
            Key = key;
            DisplayName = displayName;
            Description = description;
            RangeDescription = rangeDescription;
        }

        public string Key { get; }
        public string DisplayName { get; }
        public string Description { get; }
        public string RangeDescription { get; }

        public override string ToString()
        {
            return DisplayName;
        }
    }

    /// <summary>
    /// FastDefectCoat 特征目录（19 项）。
    /// 只收录在三维山丘/弱斑检测结果上语义明确的特征：面积、位置、亮暗面积类特征不进入规则特征。
    /// </summary>
    public static class FastFeatureCatalog
    {
        public const string Length = "length";
        public const string Width = "width";
        public const string WidthHeightRate = "width_height_rate";
        public const string HorVerRate = "hor_ver_rate";
        public const string Lengthness = "lengthness";
        public const string Convexity = "convexity";
        public const string Rect2Len1 = "rect2_len1";
        public const string Rect2Len2 = "rect2_len2";
        public const string PeakHeight = "peak_height";
        public const string SignedPeak = "signed_peak";
        public const string HillCells = "hill_cells";
        public const string WeakSpot = "weak_spot";
        public const string RegionSource = "region_source";
        public const string Score = "score";
        public const string PolarityId = "polarity_id";
        public const string MeanGray = "mean_gray";
        public const string GrayMin = "gray_min";
        public const string GrayMax = "gray_max";
        public const string GrayContrast = "gray_contrast";

        private static readonly FastFeatureOption[] Options =
        {
            Create(Length, "长度(mm)", "缺陷外接矩形长边（网格区域精度）", "建议范围：>=0，单位：mm"),
            Create(Width, "宽度(mm)", "缺陷外接矩形短边（网格区域精度）", "建议范围：>=0，单位：mm"),
            Create(WidthHeightRate, "宽高比", "短边 / 长边", "建议范围：0~1"),
            Create(HorVerRate, "横纵比", "横向尺寸(mm) / 纵向尺寸(mm)", "建议范围：>0，常用 0~1，部分可大于 1"),
            Create(Lengthness, "细长度", "rect2_len2 / rect2_len1", "建议范围：0~1"),
            Create(Convexity, "紧实度", "RegionFeatures(convexity)", "建议范围：0~1，越接近 1 越紧实"),
            Create(Rect2Len1, "外接矩形长边(px)", "RegionFeatures(rect2_len1)", "建议范围：>=0，单位：px"),
            Create(Rect2Len2, "外接矩形短边(px)", "RegionFeatures(rect2_len2)", "建议范围：>=0，单位：px"),
            Create(PeakHeight, "峰值高度", "三维检测峰值高度", "建议范围：0~1"),
            Create(SignedPeak, "带符号峰值", "亮正 / 暗负的带符号峰值高度", "建议范围：-1~1"),
            Create(HillCells, "网格/响应块数", "统一二维候选的工作尺度响应块/掩码计数；剖面通道为列/行数", "建议范围：>=0"),
            Create(WeakSpot, "是否粗尺度匹配滤波主导", "粗尺度匹配滤波（原弱斑 DoG）主导的二维候选=1，结构主导二维/竖向条带/边缘暗带=0（诊断字段，不影响分数）", "建议范围：0 或 1"),
            Create(RegionSource, "候选来源", "0=二维结构主导（脊线/斑/统一响应），1=粗尺度匹配滤波主导（原弱斑），2=竖向条带（核心列剖面通道），3=边缘暗带（核心背景剖面通道）；仅作诊断来源，不参与评分", "建议范围：0、1、2、3"),
            Create(Score, "分数", "候选缺陷综合明显度分数（0~1，灰度对比度 V × 有界尺寸软因子0.75~1.35，近比例软饱和映射：V=1→0.10、V=2→0.20、V=5→0.50，上限0.999，默认判定0.075；旧 score 规则阈值需按新口径重标定）", "建议范围：0~1"),
            Create(PolarityId, "极性", "1=亮缺陷，-1=暗缺陷", "建议范围：1 或 -1"),
            Create(MeanGray, "灰度均值", "缺陷区域在原始灰度图上的平均灰度", "建议范围：0~255，单位：灰度"),
            Create(GrayMin, "灰度最小值", "缺陷区域灰度最小值（1% 分位）", "建议范围：0~255，单位：灰度"),
            Create(GrayMax, "灰度最大值", "缺陷区域灰度最大值（1% 分位）", "建议范围：0~255，单位：灰度"),
            Create(GrayContrast, "灰度对比度", "缺陷区域灰度均值 - ROI 灰度基准（生产按 ROI 自动估计，调试可手动指定），亮正暗负", "建议范围：-255~255，单位：灰度")
        };

        public static IReadOnlyList<FastFeatureOption> All => Options;

        public static FastFeatureOption Get(string key)
        {
            return Options.FirstOrDefault(item => string.Equals(item.Key, key, System.StringComparison.OrdinalIgnoreCase))
                   ?? new FastFeatureOption(key ?? string.Empty, key ?? string.Empty, "未配置说明", "建议范围：按实际调试特征值填写");
        }

        public static string GetDisplayNameByKey(string key)
        {
            return Get(key).DisplayName;
        }

        private static FastFeatureOption Create(string key, string displayName, string description, string rangeDescription)
        {
            return new FastFeatureOption(key, displayName, description, rangeDescription);
        }
    }
}
