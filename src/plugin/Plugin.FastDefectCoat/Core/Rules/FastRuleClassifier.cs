using DefectRuleClassifier.Core.Classifiers;
using DefectRuleClassifier.Core.Models;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Plugin.FastDefectCoat.Core.Rules
{
    /// <summary>
    /// FastDefectCoat 规则分类器。
    /// 按 NgTypes 顺序逐个类别匹配特征范围，全部命中后的首个类别即为结果；不做尺寸判定表达式。
    /// </summary>
    public sealed class FastRuleClassifier
    {
        public DefectClassifyDecision Classify(FastRuleConfig config, DefectCandidate candidate,
            FastFeatureContext context, FastFeatureExtractor extractor)
        {
            if (config == null || candidate == null)
                return Build("未分类", 999, "未分类", "无候选缺陷");

            int priority = 0;
            IEnumerable<FastNgTypeRule> rules = config.NgTypes ?? Enumerable.Empty<FastNgTypeRule>();
            foreach (FastNgTypeRule rule in rules)
            {
                priority++;
                if (rule == null) continue;
                if (!MatchFeatures(rule, candidate, context, extractor, out string detail))
                    continue;
                return Build(rule.Name, priority, "已分类",
                    string.Format("命中NG={0}；{1}", rule.Name,
                        string.IsNullOrWhiteSpace(detail) ? "无附加特征条件" : detail));
            }

            return Build("未分类", 999, "未分类", "未命中任何 NG 规则");
        }

        private static bool MatchFeatures(FastNgTypeRule rule, DefectCandidate candidate,
            FastFeatureContext context, FastFeatureExtractor extractor, out string detail)
        {
            detail = string.Empty;
            if (rule.Features == null || rule.Features.Count == 0) return true;

            List<string> details = new List<string>();
            foreach (FastFeatureRule feature in rule.Features)
            {
                if (feature == null) return false;
                double value = GetFeatureValue(feature.FeatureKey, candidate, context, extractor);
                if (double.IsNaN(value) || value < feature.MinValue || value > feature.MaxValue)
                    return false;
                FastFeatureOption option = FastFeatureCatalog.Get(feature.FeatureKey);
                details.Add(string.Format("{0}={1:F3}，范围[{2},{3}]",
                    option.DisplayName, value, feature.MinValue, feature.MaxValue));
            }
            detail = string.Join("; ", details);
            return true;
        }

        private static double GetFeatureValue(string featureKey, DefectCandidate candidate,
            FastFeatureContext context, FastFeatureExtractor extractor)
        {
            if (string.IsNullOrWhiteSpace(featureKey)) return double.NaN;
            DefectFeatureBag bag = candidate.Features ?? (candidate.Features = new DefectFeatureBag());
            if (bag.TryGet(featureKey, out double cached)) return cached;
            // 检测热路径不再预填 mean_gray：规则需要时按旧版同一 Intensity 口径补算，保证数值一致
            if (string.Equals(featureKey, FastFeatureCatalog.MeanGray, StringComparison.OrdinalIgnoreCase))
            {
                double lazyMean = context == null ? double.NaN
                    : FastFeatureExtractor.IntensityMean(context.DefectRegion, context.Image);
                bag.Set(featureKey, lazyMean);
                return lazyMean;
            }
            if (extractor == null) return double.NaN;
            if (context != null) context.FeatureBag = bag;
            double value = extractor.GetValue(featureKey, context);
            bag.Set(featureKey, value);
            return value;
        }

        private static DefectClassifyDecision Build(string className, int priority, string source, string hitRule)
        {
            return new DefectClassifyDecision
            {
                ClassName = className,
                Priority = priority,
                Source = source,
                HitRule = hitRule
            };
        }
    }
}
