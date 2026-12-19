using DefectRuleClassifier.Core.Models;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Visualization;
using System;

namespace Plugin.FastDefectCoat.Core.Rules
{
    /// <summary>
    /// FastDefectCoat 特征计算上下文。
    /// 规则分类路径（DefectCandidate）和界面/批量导出路径（NgDefectResult）都构造同一结构。
    /// 19 项特征不依赖亮/暗子区域，只需要缺陷 Region、原图、像素单量和候选特征袋。
    /// </summary>
    public sealed class FastFeatureContext
    {
        public HObject Image { get; set; }
        public HObject DefectRegion { get; set; }
        public double WidthPx { get; set; }
        public double HeightPx { get; set; }
        public double PixelToMmH { get; set; } = 1;
        public double PixelToMmV { get; set; } = 1;
        public double RoiBrightnessGray { get; set; } = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
        public DefectFeatureBag FeatureBag { get; set; }
    }

    /// <summary>
    /// FastDefectCoat 专属特征提取器。
    /// 区域为空、图像无效或无法计算时统一返回 double.NaN，规则匹配将 NaN 视为不命中。
    /// </summary>
    public sealed class FastFeatureExtractor
    {
        public void ExtractAll(FastFeatureContext context, DefectFeatureBag bag)
        {
            if (context == null || bag == null) return;
            context.FeatureBag = bag;
            foreach (FastFeatureOption option in FastFeatureCatalog.All)
                bag.Set(option.Key, GetValue(option.Key, context));
        }

        public double GetValue(string key, FastFeatureContext c)
        {
            if (c == null || string.IsNullOrWhiteSpace(key)) return double.NaN;
            switch (key)
            {
                case FastFeatureCatalog.Length:
                case FastFeatureCatalog.Width:
                case FastFeatureCatalog.WidthHeightRate:
                case FastFeatureCatalog.HorVerRate:
                    return GeometryValue(key, c);
                case FastFeatureCatalog.Lengthness:
                    return Lengthness(c.DefectRegion);
                case FastFeatureCatalog.Convexity:
                    return RegionFeature(c.DefectRegion, "convexity");
                case FastFeatureCatalog.Rect2Len1:
                    return RegionFeature(c.DefectRegion, "rect2_len1");
                case FastFeatureCatalog.Rect2Len2:
                    return RegionFeature(c.DefectRegion, "rect2_len2");
                case FastFeatureCatalog.PeakHeight:
                    return BagValue(c.FeatureBag, FastFeatureCatalog.PeakHeight);
                case FastFeatureCatalog.SignedPeak:
                    return BagValue(c.FeatureBag, FastFeatureCatalog.SignedPeak);
                case FastFeatureCatalog.HillCells:
                    return BagValue(c.FeatureBag, FastFeatureCatalog.HillCells);
                case FastFeatureCatalog.WeakSpot:
                    return BagValue(c.FeatureBag, FastFeatureCatalog.WeakSpot);
                case FastFeatureCatalog.RegionSource:
                    return BagValue(c.FeatureBag, FastFeatureCatalog.RegionSource);
                case FastFeatureCatalog.Score:
                    return BagValue(c.FeatureBag, FastFeatureCatalog.Score);
                case FastFeatureCatalog.PolarityId:
                    return BagValue(c.FeatureBag, FastFeatureCatalog.PolarityId);
                case FastFeatureCatalog.MeanGray:
                    return GrayMean(c);
                case FastFeatureCatalog.GrayMin:
                case FastFeatureCatalog.GrayMax:
                    return GrayMinMax(c, key == FastFeatureCatalog.GrayMax);
                case FastFeatureCatalog.GrayContrast:
                    return GrayContrast(c);
                default:
                    return double.NaN;
            }
        }

        private static double GeometryValue(string key, FastFeatureContext c)
        {
            double pixelH = c.PixelToMmH <= 0 ? 1 : c.PixelToMmH;
            double pixelV = c.PixelToMmV <= 0 ? 1 : c.PixelToMmV;
            double horizontal = c.WidthPx * pixelH;
            double vertical = c.HeightPx * pixelV;
            if (horizontal <= 0 || vertical <= 0) return double.NaN;
            double length = Math.Max(horizontal, vertical);
            double width = Math.Min(horizontal, vertical);
            switch (key)
            {
                case FastFeatureCatalog.Length: return length;
                case FastFeatureCatalog.Width: return width;
                case FastFeatureCatalog.WidthHeightRate: return length > 0 ? width / length : double.NaN;
                case FastFeatureCatalog.HorVerRate: return vertical > 0 ? horizontal / vertical : double.NaN;
                default: return double.NaN;
            }
        }

        private static double Lengthness(HObject region)
        {
            double len1 = RegionFeature(region, "rect2_len1");
            double len2 = RegionFeature(region, "rect2_len2");
            if (double.IsNaN(len1) || double.IsNaN(len2) || len1 <= 0 || len2 < 0) return double.NaN;
            return len2 / len1;
        }

        private static double RegionFeature(HObject region, string featureName)
        {
            if (!HasRegionArea(region)) return double.NaN;
            try
            {
                HOperatorSet.RegionFeatures(region, featureName, out HTuple value);
                if (value == null || value.TupleLength() == 0) return double.NaN;
                return value.D;
            }
            catch
            {
                return double.NaN;
            }
        }

        private static double BagValue(DefectFeatureBag bag, string key)
        {
            if (bag == null) return double.NaN;
            return bag.TryGet(key, out double value) ? value : double.NaN;
        }

        /// <summary>
        /// 用 HALCON intensity 计算区域平均灰度（与原 AppendCandidates 的 mean_gray 口径完全一致）。
        /// 供规则分类延迟补算 mean_gray 与结果详情按需补算复用；无效区域返回 NaN。
        /// </summary>
        public static double IntensityMean(HObject region, HObject image)
        {
            if (!HasImage(image) || !HasRegionArea(region)) return double.NaN;
            try
            {
                HOperatorSet.Intensity(region, image, out HTuple meanTuple, out HTuple _);
                if (meanTuple == null || meanTuple.TupleLength() == 0) return double.NaN;
                return meanTuple.D;
            }
            catch
            {
                return double.NaN;
            }
        }

        private static double GrayMean(FastFeatureContext c)
        {
            if (!HasImage(c.Image) || !HasRegionArea(c.DefectRegion)) return double.NaN;
            try
            {
                HOperatorSet.GrayFeatures(c.DefectRegion, c.Image, "mean", out HTuple value);
                if (value == null || value.TupleLength() == 0) return double.NaN;
                return value.D;
            }
            catch
            {
                return double.NaN;
            }
        }

        private static double GrayMinMax(FastFeatureContext c, bool max)
        {
            if (!HasImage(c.Image) || !HasRegionArea(c.DefectRegion)) return double.NaN;
            try
            {
                HOperatorSet.MinMaxGray(c.DefectRegion, c.Image, 1, out HTuple min, out HTuple maxValue, out HTuple _);
                HTuple target = max ? maxValue : min;
                if (target == null || target.TupleLength() == 0) return double.NaN;
                return target.D;
            }
            catch
            {
                return double.NaN;
            }
        }

        private static double GrayContrast(FastFeatureContext c)
        {
            double mean = GrayMean(c);
            if (double.IsNaN(mean)) return double.NaN;
            return mean - c.RoiBrightnessGray;
        }

        private static bool HasRegionArea(HObject region)
        {
            if (region == null || !region.IsInitialized()) return false;
            try
            {
                HOperatorSet.AreaCenter(region, out HTuple area, out HTuple _, out HTuple __);
                if (area == null || area.TupleLength() == 0) return false;
                return area.TupleSum().D > 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasImage(HObject image)
        {
            if (image == null || !image.IsInitialized()) return false;
            try
            {
                HOperatorSet.GetImageSize(image, out HTuple width, out HTuple height);
                return width.TupleLength() > 0 && height.TupleLength() > 0 && width.D > 0 && height.D > 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
