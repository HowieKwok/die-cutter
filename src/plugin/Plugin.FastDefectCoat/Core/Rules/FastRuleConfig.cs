using DefectRuleClassifier.Core.Serialization;
using Plugin.FastDefectCoat.ViewModels;
using System;
using System.Collections.ObjectModel;
using System.IO;

namespace Plugin.FastDefectCoat.Core.Rules
{
    /// <summary>
    /// FastDefectCoat 单条特征范围规则。特征按 FeatureKey 字符串引用 FastFeatureCatalog。
    /// </summary>
    [Serializable]
    public sealed class FastFeatureRule : BindableBase
    {
        private string featureKey = FastFeatureCatalog.Length;
        private double minValue;
        private double maxValue = 999999999;

        public string FeatureKey
        {
            get => featureKey;
            set
            {
                if (SetProperty(ref featureKey, value))
                {
                    OnPropertyChanged(nameof(FeatureName));
                    OnPropertyChanged(nameof(FeatureDescription));
                    OnPropertyChanged(nameof(FeatureRangeDescription));
                }
            }
        }

        public double MinValue { get => minValue; set => SetProperty(ref minValue, value); }
        public double MaxValue { get => maxValue; set => SetProperty(ref maxValue, value); }

        public string FeatureName => FastFeatureCatalog.Get(FeatureKey).DisplayName;
        public string FeatureDescription => FastFeatureCatalog.Get(FeatureKey).Description;
        public string FeatureRangeDescription => FastFeatureCatalog.Get(FeatureKey).RangeDescription;

        public FastFeatureRule Clone()
        {
            return new FastFeatureRule
            {
                FeatureKey = FeatureKey,
                MinValue = MinValue,
                MaxValue = MaxValue
            };
        }
    }

    /// <summary>
    /// FastDefectCoat 单个 NG 类别的分类规则。列表顺序即优先级，越靠前越先判断。
    /// 只做特征范围匹配，不带尺寸判定表达式。
    /// </summary>
    [Serializable]
    public sealed class FastNgTypeRule : BindableBase
    {
        private string name = "新类别";

        public string Name { get => name; set => SetProperty(ref name, value); }

        public ObservableCollection<FastFeatureRule> Features { get; set; } = new ObservableCollection<FastFeatureRule>();

        public FastNgTypeRule Clone()
        {
            FastNgTypeRule copy = new FastNgTypeRule { Name = Name };
            if (Features != null)
                foreach (FastFeatureRule item in Features)
                    if (item != null) copy.Features.Add(item.Clone());
            return copy;
        }
    }

    /// <summary>
    /// FastDefectCoat 独立分类规则配置。
    /// 与 DefectCoat 的 FeatureRuleClassifierConfig 完全分离，只保存新特征规则与数量限制。
    /// </summary>
    [Serializable]
    public sealed class FastRuleConfig : JsonSerializationOperation
    {
        /// <summary>规则文件路径。允许带 .json 的完整路径，也允许不带扩展名的 filePath。</summary>
        public string ConfigPath { get; set; }

        /// <summary>检测阶段最小候选面积(mm²)：按网格块/矩形面积近似筛选候选；0=不筛选。</summary>
        public double MinCandidateArea { get; set; }

        /// <summary>候选数量超过 MaxCandidateCount 时整批不进入特征分类。</summary>
        public bool EnableCandidateCountLimit { get; set; } = true;

        /// <summary>候选总数硬上限。</summary>
        public int MaxCandidateCount { get; set; } = 200;

        /// <summary>未超过硬上限时，是否只让面积最大的前 N 个进入特征分类。</summary>
        public bool EnableMaxEnterClassifyLimit { get; set; } = true;

        /// <summary>允许进入特征分类的最大数量。</summary>
        public int MaxEnterClassifyCount { get; set; } = 100;

        /// <summary>数量超限时输出的类别名称。</summary>
        public string OverflowClassName { get; set; } = "涂布不良";

        /// <summary>当前生效的 NG 类型规则列表。列表顺序就是优先级。</summary>
        public ObservableCollection<FastNgTypeRule> NgTypes { get; set; } = new ObservableCollection<FastNgTypeRule>();

        public static string NormalizeFrameworkJsonPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            return path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                ? path.Substring(0, path.Length - ".json".Length)
                : path;
        }

        public void SetConfigPath(string filePath)
        {
            ConfigPath = filePath;
            this.filePath = NormalizeFrameworkJsonPath(filePath);
            string directory = Path.GetDirectoryName(this.filePath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);
            fileFullPath = this.filePath + ".json";
        }

        public static FastRuleConfig LoadOrDefault(string filePath)
        {
            filePath = PathPortability.Resolve(filePath);
            FastRuleConfig reader = new FastRuleConfig();
            if (string.IsNullOrWhiteSpace(filePath))
            {
                reader.ConfigPath = filePath;
                return reader;
            }

            reader.SetConfigPath(filePath);
            string fullPath = reader.fileFullPath;
            if (!File.Exists(fullPath))
                return new FastRuleConfig { ConfigPath = filePath, filePath = reader.filePath, fileFullPath = fullPath };

            FastRuleConfig config = reader.Read<FastRuleConfig>() ?? new FastRuleConfig();
            config.ConfigPath = filePath;
            config.filePath = reader.filePath;
            config.fileFullPath = fullPath;
            if (config.NgTypes == null) config.NgTypes = new ObservableCollection<FastNgTypeRule>();
            foreach (FastNgTypeRule rule in config.NgTypes)
                if (rule != null && rule.Features == null) rule.Features = new ObservableCollection<FastFeatureRule>();
            return config;
        }

        public bool Save(string filePath)
        {
            string originalPath = ConfigPath;
            try
            {
                SetConfigPath(filePath);
                ConfigPath = PathPortability.ToPortable(filePath);
                return Save();
            }
            catch
            {
                return false;
            }
            finally
            {
                ConfigPath = originalPath;
            }
        }

        /// <summary>规则中是否引用了 score 特征（评分口径变更后用于迁移提示）。</summary>
        /// <summary>规则是否引用了来源/弱斑诊断特征（语义已改为统一尺度空间主导证据诊断）。</summary>
        public bool UsesLegacySourceFeature()
        {
            foreach (FastNgTypeRule ng in NgTypes)
            {
                if (ng == null || ng.Features == null) continue;
                foreach (FastFeatureRule f in ng.Features)
                {
                    if (f == null) continue;
                    if (f.FeatureKey == FastFeatureCatalog.RegionSource || f.FeatureKey == FastFeatureCatalog.WeakSpot)
                        return true;
                }
            }
            return false;
        }

        public bool UsesScoreFeature()
        {
            if (NgTypes == null) return false;
            foreach (FastNgTypeRule rule in NgTypes)
            {
                if (rule == null || rule.Features == null) continue;
                foreach (FastFeatureRule feature in rule.Features)
                    if (feature != null && string.Equals(feature.FeatureKey, FastFeatureCatalog.Score, StringComparison.OrdinalIgnoreCase))
                        return true;
            }
            return false;
        }

        public string GetOverflowClassName(string className = null)
        {
            string name = string.IsNullOrWhiteSpace(className) ? OverflowClassName : className;
            if (string.IsNullOrWhiteSpace(name))
                name = "涂布不良";
            return name.Trim();
        }

        /// <summary>深拷贝一份规则配置，供规则窗口编辑使用，不影响运行中的配置。</summary>
        public static FastRuleConfig CreateCopy(FastRuleConfig source)
        {
            FastRuleConfig copy = new FastRuleConfig();
            CopyTo(source, copy);
            return copy;
        }

        /// <summary>把源配置完整复制到目标配置对象，保留目标引用不变。</summary>
        public static void CopyTo(FastRuleConfig source, FastRuleConfig target)
        {
            if (target == null) return;
            target.ConfigPath = source == null ? target.ConfigPath : source.ConfigPath;
            target.MinCandidateArea = source == null ? target.MinCandidateArea : source.MinCandidateArea;
            target.EnableCandidateCountLimit = source == null ? target.EnableCandidateCountLimit : source.EnableCandidateCountLimit;
            target.MaxCandidateCount = source == null ? target.MaxCandidateCount : source.MaxCandidateCount;
            target.EnableMaxEnterClassifyLimit = source == null ? target.EnableMaxEnterClassifyLimit : source.EnableMaxEnterClassifyLimit;
            target.MaxEnterClassifyCount = source == null ? target.MaxEnterClassifyCount : source.MaxEnterClassifyCount;
            target.OverflowClassName = source == null ? target.OverflowClassName : source.OverflowClassName;

            target.NgTypes.Clear();
            if (source == null || source.NgTypes == null) return;
            foreach (FastNgTypeRule rule in source.NgTypes)
                if (rule != null) target.NgTypes.Add(rule.Clone());
        }
    }
}
