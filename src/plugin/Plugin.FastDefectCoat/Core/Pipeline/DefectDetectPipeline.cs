using DefectRuleClassifier.Core.Classifiers;
using DefectRuleClassifier.Core.Models;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Rules;
using Plugin.FastDefectCoat.Core.Visualization;
using Plugin.FastDefectCoat.Models;
using Plugin.FastDefectCoat.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Plugin.FastDefectCoat.Core.Pipeline
{
    /// <summary>
    /// 缺陷检测主流程。
    /// 流程顺序固定为：三维山丘检测 -> 特征值规则分类（含尺寸判定与数量限制二次筛选） -> 输出最终结果。
    /// </summary>
    public sealed class DefectDetectPipeline
    {
        /// <summary>检测器接口实现，当前为 GrayHillDefectDetector。</summary>
        private readonly IDefectDetector detector;
        /// <summary>FastDefectCoat 规则分类器，按 FastRuleConfig.NgTypes 顺序对候选缺陷做分类。</summary>
        private readonly FastRuleClassifier featureRuleClassifier;
        /// <summary>Fast 特征提取器实例。规则分类只按规则需要提取特征。</summary>
        private readonly FastFeatureExtractor featureExtractor = new FastFeatureExtractor();

        public DefectDetectPipeline(IDefectDetector detector, FastRuleClassifier featureRuleClassifier)
        {
            this.detector = detector;
            this.featureRuleClassifier = featureRuleClassifier;
        }

        /// <summary>
        /// 将主参数转换为检测请求。检测执行与三维显示控制器共用，保证 ROI/参数口径一致。
        /// </summary>
        public static DefectDetectRequest CreateDetectRequest(ParamsFastDefectCoat parameters,
            FastRuleConfig featureConfig)
        {
            parameters = parameters ?? new ParamsFastDefectCoat();
            featureConfig = featureConfig ?? new FastRuleConfig();
            double obviousnessThreshold = GrayHillDetectionParams.NormalizeObviousnessThreshold(
                parameters.ObviousnessThreshold, GrayHillDetectionParams.DefaultObviousnessThreshold);
            AdvancedDetectionParams advanced = AdvancedDetectionParams.From(parameters.AdvancedDetection);
            return new DefectDetectRequest
            {
                Image = parameters.ho_Image,
                DetectMode = parameters.DetectMode,
                EnableLocalRoi = parameters.EnableLocalRoi,
                EnableMaskRoi = parameters.EnableMaskRoi,
                EnablePositionFollow = parameters.EnablePositionFollow,
                LocalRoi = parameters.LocalRoi,
                MaskRois = parameters.MaskRois == null ? new List<Frame_Core.pluginParams.CoatRoiParam>() : parameters.MaskRois.ToList(),
                BaseRow = parameters.BaseRow,
                BaseCol = parameters.BaseCol,
                BaseAngle = parameters.BaseAngle,
                CurrentRow = parameters.CurrentRow,
                CurrentCol = parameters.CurrentCol,
                CurrentAngle = parameters.CurrentAngle,
                PixelToMmH = parameters.PixelToMmH,
                PixelToMmV = parameters.PixelToMmV,
                MinCandidateArea = featureConfig.MinCandidateArea,
                HillGridSize = GraySurfaceNormalizer.DefaultMaxGridSize,
                DetectionScore = obviousnessThreshold,
                // 高级参数快照：默认值为内部召回基线，界面判定分数 S 仅用于最终 score 切点
                Advanced = advanced,
                // 生产检测默认按 ROI 自动估计灰度基准，阈值缩放固定启用噪声σ基准
                RoiBrightnessGray = GrayAnomalyEnhancer.AutoRoiBrightnessGray,
                UseNoiseThresholdScale = true,
                EnableCandidateCountLimit = featureConfig.EnableCandidateCountLimit,
                MaxCandidateCount = featureConfig.MaxCandidateCount,
                OverflowClassName = featureConfig.GetOverflowClassName()
            };
        }

        /// <summary>
        /// 执行完整检测流程。返回对象拥有本次检测和分类输出的释放责任。
        /// </summary>
        public DefectDetectRunResult Run(ParamsFastDefectCoat parameters, FastRuleConfig featureConfig)
        {
            featureConfig = featureConfig ?? new FastRuleConfig();
            DefectDetectRequest detectRequest = CreateDetectRequest(parameters, featureConfig);

            DefectDetectResult detectResult = null;
            DefectDetectRunResult output = null;
            try
            {
                detectResult = detector.Detect(detectRequest);
                if (detectResult != null && featureConfig.UsesScoreFeature())
                    detectResult.DebugLogs.Add("评分口径提示：分类规则引用了 score 特征；score 已改为尺寸相关综合明显度（对比度 V × 尺寸软因子 0.75~1.35，近比例软饱和映射 Vsat=10，V=1→0.10、V=2→0.20、V=5→0.50，默认判定0.075），旧 score 阈值请按新口径重标定。");
                output = new DefectDetectRunResult
                {
                    DetectResult = detectResult,
                    Results = new List<NgDefectResult>()
                };
                if (!detectResult.Success) return output;

                // 候选总数硬上限已经在检测阶段处理：直接输出合并结果并结束流程。
                if (detectResult.IsCandidateCountOverflow)
                {
                    NgDefectResult overflowResult = BuildUnionOverflowResult(
                        parameters.ho_Image,
                        detectResult,
                        featureConfig.GetOverflowClassName(detectResult.OverflowClassName),
                        "检测候选数量超限",
                        detectResult.OverflowCandidateCount,
                        detectResult.OverflowCandidateLimit);
                    ResultBrightnessContext.Set(overflowResult, detectResult.RoiBrightnessGray > 0
                        ? detectResult.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray);
                    output.Results.Add(overflowResult);
                    return output;
                }

                foreach (NgDefectResult result in Classify(parameters, detectResult, featureConfig, detectResult.PreprocessImage))
                    output.Results.Add(result);

                return output;
            }
            catch
            {
                if (output != null)
                    output.Dispose();
                else
                    detectResult?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 对检测候选执行特征值规则分类。
        /// 输入 detectResult 来自检测器，输出 NgDefectResult 会复制候选 Region/小图，调用方负责释放输出结果。
        /// </summary>
        public IList<NgDefectResult> Classify(
            ParamsFastDefectCoat parameters,
            DefectDetectResult detectResult,
            FastRuleConfig featureConfig = null,
            HObject featureImage = null)
        {
            featureConfig = featureConfig ?? new FastRuleConfig();
            double effectiveBrightness = detectResult != null && detectResult.RoiBrightnessGray > 0
                ? detectResult.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            List<NgDefectResult> output = new List<NgDefectResult>();
            List<DefectCandidate> unresolved = (detectResult.Candidates ?? new List<DefectCandidate>()).ToList();
            if (unresolved.Count == 0)
            {
                if (detectResult.IsCandidateCountOverflow)
                {
                    NgDefectResult overflowResult = BuildUnionOverflowResult(
                        parameters == null ? null : parameters.ho_Image,
                        detectResult,
                        featureConfig.GetOverflowClassName(detectResult.OverflowClassName),
                        "检测候选数量超限",
                        detectResult.OverflowCandidateCount,
                        detectResult.OverflowCandidateLimit);
                    ResultBrightnessContext.Set(overflowResult, effectiveBrightness);
                    output.Add(overflowResult);
                }
                return output;
            }

            if (parameters.EnableFeatureRuleClassify)
                unresolved = RunFeatureRuleClassify(parameters, featureConfig, unresolved, output, featureImage,
                    effectiveBrightness);

            foreach (DefectCandidate candidate in unresolved)
            {
                output.Add(BuildResult(
                    candidate,
                    "未分类",
                    "未分类",
                    "未命中任何特征值分类规则。"));
            }

            // 输出结果统一按明显度分数从高到低排列（同分保持原检测顺序），并按显示顺序连续重排序号，
            // 使界面输出结果页、分类结果窗口、批量记录与导出共享同一排序口径
            List<NgDefectResult> ordered = output
                .OrderByDescending(item => double.IsNaN(item.Score) || double.IsInfinity(item.Score) ? -1.0 : item.Score)
                .ThenBy(item => item.Index)
                .ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].Index = i + 1;
                ResultBrightnessContext.Set(ordered[i], effectiveBrightness);
            }
            return ordered;
        }

        /// <summary>调用 Fast 规则分类器判断单个候选。</summary>
        private DefectClassifyDecision ClassifyByFeatureRule(FastRuleConfig featureConfig, DefectCandidate candidate,
            HObject featureImage, double roiBrightnessGray)
        {
            return featureRuleClassifier.Classify(featureConfig, candidate, new FastFeatureContext
            {
                Image = featureImage,
                DefectRegion = candidate.Region,
                WidthPx = candidate.WidthPx,
                HeightPx = candidate.HeightPx,
                PixelToMmH = candidate.PixelToMmH,
                PixelToMmV = candidate.PixelToMmV,
                RoiBrightnessGray = roiBrightnessGray,
                FeatureBag = candidate.Features
            }, featureExtractor);
        }

        /// <summary>
        /// 执行特征值分类，并返回没有命中任何类别的候选缺陷。
        /// </summary>
        private List<DefectCandidate> RunFeatureRuleClassify(
            ParamsFastDefectCoat parameters,
            FastRuleConfig featureConfig,
            List<DefectCandidate> candidatesToClassify,
            List<NgDefectResult> output,
            HObject featureImage,
            double roiBrightnessGray)
        {
            // 第一步：进入分类数量限制。候选总数硬上限已经在检测阶段处理。
            SplitByAreaLimit(
                candidatesToClassify,
                featureConfig.EnableMaxEnterClassifyLimit,
                featureConfig.MaxEnterClassifyCount,
                out List<DefectCandidate> enterFeatureClassify,
                out List<DefectCandidate> skipFeatureClassify);

            string overflowClassName = featureConfig.GetOverflowClassName();
            foreach (DefectCandidate candidate in skipFeatureClassify)
            {
                output.Add(BuildOverflowCandidateResult(
                    candidate,
                    overflowClassName,
                    "特征值分类进入数量限制",
                    candidatesToClassify.Count,
                    featureConfig.MaxEnterClassifyCount));
            }

            // 未配置任何规则时结果恒为未分类，直接交给外层统一输出，省掉并行派发与分类器遍历
            if (featureConfig.NgTypes == null || featureConfig.NgTypes.Count == 0)
                return enterFeatureClassify;

            // 第二步：逐个候选按规则优先级匹配。并行只负责算分类结果，单线程按原顺序回收。
            double effectiveBrightness = GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(roiBrightnessGray);
            DefectClassifyDecision[] decisions = new DefectClassifyDecision[enterFeatureClassify.Count];
            Parallel.For(
                0,
                enterFeatureClassify.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1)
                },
                i =>
                {
                    DefectCandidate candidate = enterFeatureClassify[i];
                    decisions[i] = ClassifyByFeatureRule(featureConfig, candidate, featureImage, effectiveBrightness);
                });

            List<DefectCandidate> unresolved = new List<DefectCandidate>();
            for (int i = 0; i < enterFeatureClassify.Count; i++)
            {
                DefectCandidate candidate = enterFeatureClassify[i];
                DefectClassifyDecision decision = decisions[i];
                if (IsFinalClassified(decision))
                    output.Add(BuildResult(candidate, decision.ClassName, decision.Source, decision.HitRule));
                else
                    unresolved.Add(candidate);
            }
            return unresolved;
        }

        /// <summary>按面积从大到小选择允许进入当前分类层的候选。</summary>
        private static void SplitByAreaLimit(
            IList<DefectCandidate> source,
            bool enabled,
            int maxEnterCount,
            out List<DefectCandidate> enter,
            out List<DefectCandidate> skipped)
        {
            if (!enabled || maxEnterCount <= 0 || source.Count <= maxEnterCount)
            {
                enter = source.ToList();
                skipped = new List<DefectCandidate>();
                return;
            }

            HashSet<DefectCandidate> selected = new HashSet<DefectCandidate>(
                source.OrderByDescending(item => item.Features.Get("area")).Take(maxEnterCount));
            enter = source.Where(selected.Contains).ToList();
            skipped = source.Where(item => !selected.Contains(item)).ToList();
        }

        /// <summary>判断分类决策是否已经得到有效类别。</summary>
        private static bool IsFinalClassified(DefectClassifyDecision decision)
        {
            if (decision == null || decision.SkipClassifier)
                return false;
            return !string.Equals(decision.Source, "未分类", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(decision.ClassName, "未分类", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>为一个被分类进入数量限制跳过的候选构造输出结果。</summary>
        private static NgDefectResult BuildOverflowCandidateResult(DefectCandidate candidate, string className, string source, int count, int limit)
        {
            return BuildResult(
                candidate,
                className,
                source,
                string.Format("{0}：候选数量 {1}，限制 {2}；未进入当前分类对象，直接按 {3} 输出。", source, count, limit, className));
        }

        /// <summary>候选总数硬上限触发时构造合并区域结果。</summary>
        private static NgDefectResult BuildUnionOverflowResult(HObject sourceImage, DefectDetectResult detectResult, string className, string source, int count, int limit)
        {
            HObject unionRegion = CopyHObject(detectResult == null ? null : detectResult.OverflowRegion)
                ?? CopyHObject(detectResult == null ? null : detectResult.ResultRegion);
            if (unionRegion == null)
                HOperatorSet.GenEmptyRegion(out unionRegion);

            try
            {
                NgDefectResult result = BuildAggregateResult(sourceImage, detectResult, unionRegion);
                unionRegion = null;
                result.ClassName = className;
                result.Source = source;
                result.HitRule = string.Format("{0}：候选数量 {1} > 限制 {2}，直接使用检测阶段合并区域并按 {3} 输出。", source, count, limit, className);
                return result;
            }
            finally
            {
                unionRegion?.Dispose();
            }
        }

        /// <summary>从合并 Region 构造一个聚合缺陷结果。</summary>
        private static NgDefectResult BuildAggregateResult(HObject sourceImage, DefectDetectResult detectResult, HObject unionRegion)
        {
            double pixelToMmH = detectResult == null || detectResult.PixelToMmH <= 0 ? 1 : detectResult.PixelToMmH;
            double pixelToMmV = detectResult == null || detectResult.PixelToMmV <= 0 ? 1 : detectResult.PixelToMmV;

            double areaPx = 0;
            double row = 0;
            double col = 0;
            double widthPx = 0;
            double heightPx = 0;
            HObject crop = null;

            try
            {
                HOperatorSet.AreaCenter(unionRegion, out HTuple areaTuple, out HTuple rowTuple, out HTuple colTuple);
                areaPx = areaTuple.TupleLength() == 0 ? 0 : areaTuple.TupleSum().D;
                row = rowTuple.TupleLength() == 0 ? 0 : rowTuple.TupleMean().D;
                col = colTuple.TupleLength() == 0 ? 0 : colTuple.TupleMean().D;
                HOperatorSet.SmallestRectangle1(unionRegion, out HTuple row1, out HTuple col1, out HTuple row2, out HTuple col2);
                widthPx = Math.Max(0, col2.D - col1.D + 1);
                heightPx = Math.Max(0, row2.D - row1.D + 1);
                crop = CropImageSafe(sourceImage, row1.D, col1.D, row2.D, col2.D);
            }
            catch
            {
            }

            double area = areaPx * pixelToMmH * pixelToMmV;
            double width = widthPx * pixelToMmH;
            double height = heightPx * pixelToMmV;
            double length = Math.Max(width, height);
            double shortSide = Math.Min(width, height);
            double meanGray = 0;
            try
            {
                if (unionRegion != null && unionRegion.IsInitialized() && sourceImage != null && sourceImage.IsInitialized())
                {
                    HOperatorSet.Intensity(unionRegion, sourceImage, out HTuple meanTuple, out HTuple _);
                    if (meanTuple.TupleLength() > 0) meanGray = meanTuple.D;
                }
            }
            catch
            {
            }

            DefectFeatureBag features = new DefectFeatureBag();
            features.Set("area", area);
            features.Set("area_px", areaPx);
            features.Set("length", length);
            features.Set("width", shortSide);
            features.Set("height", height);
            features.Set("width_px", widthPx);
            features.Set("height_px", heightPx);
            features.Set("mean_gray", meanGray);
            features.Set("row", row);
            features.Set("column", col);
            features.Set("polarity_id", 0);
            features.Set("bbox_width", width);

            return new NgDefectResult
            {
                Index = 0,
                Area = area,
                Length = length,
                Width = shortSide,
                Height = height,
                MeanGray = meanGray,
                Row = row,
                Column = col,
                Polarity = "多区域合并",
                Features = features,
                Region = unionRegion,
                CropImage = crop,
                WidthPx = widthPx,
                HeightPx = heightPx,
                PixelToMmH = pixelToMmH,
                PixelToMmV = pixelToMmV,
                ReferenceGray = detectResult == null ? 0 : detectResult.ReferenceGray
            };
        }

        /// <summary>安全裁剪合并区域外接矩形。</summary>
        private static HObject CropImageSafe(HObject sourceImage, double row1, double col1, double row2, double col2)
        {
            if (sourceImage == null || !sourceImage.IsInitialized())
                return null;
            try
            {
                HOperatorSet.GetImageSize(sourceImage, out HTuple width, out HTuple height);
                double r1 = Math.Max(0, Math.Min(height.D - 1, Math.Floor(row1)));
                double c1 = Math.Max(0, Math.Min(width.D - 1, Math.Floor(col1)));
                double r2 = Math.Max(0, Math.Min(height.D - 1, Math.Ceiling(row2)));
                double c2 = Math.Max(0, Math.Min(width.D - 1, Math.Ceiling(col2)));
                if (r2 < r1 || c2 < c1) return null;
                HOperatorSet.CropRectangle1(sourceImage, out HObject crop, r1, c1, r2, c2);
                return crop;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把单个检测候选复制成最终 NG 结果。</summary>
        private static NgDefectResult BuildResult(DefectCandidate candidate, string className, string source, string hitRule, int classIndex = -1, double confidence = 0)
        {
            return new NgDefectResult
            {
                Index = candidate.Index,
                ClassName = className,
                Source = source,
                HitRule = hitRule,
                ClassIndex = classIndex,
                Confidence = confidence,
                Area = candidate.Features.Get("area"),
                Length = candidate.Features.Get("length"),
                Width = candidate.Features.Get("width"),
                Height = candidate.Features.Get("height"),
                Row = candidate.Features.Get("row"),
                Column = candidate.Features.Get("column"),
                MeanGray = candidate.Features.Get("mean_gray"),
                Score = candidate.Features.Get("score", double.NaN),
                Polarity = candidate.Polarity,
                Features = candidate.Features.Clone(),
                Region = CopyHObject(candidate.Region),
                CropImage = CopyHObject(candidate.CropImage),
                DarkRegion = CopyHObject(candidate.DarkRegion),
                LightRegion = CopyHObject(candidate.LightRegion),
                InvalidRegion = CopyHObject(candidate.InvalidRegion),
                WidthPx = candidate.WidthPx,
                HeightPx = candidate.HeightPx,
                PixelToMmH = candidate.PixelToMmH,
                PixelToMmV = candidate.PixelToMmV,
                ReferenceGray = candidate.ReferenceGray
            };
        }

        /// <summary>复制一个 HALCON 对象；空对象返回 null。</summary>
        private static HObject CopyHObject(HObject source)
        {
            if (source == null || !source.IsInitialized()) return null;
            return source.CopyObj(1, -1);
        }
    }

    /// <summary>一次完整检测运行的输出容器。</summary>
    public sealed class DefectDetectRunResult
    {
        public DefectDetectResult DetectResult { get; set; }
        public IList<NgDefectResult> Results { get; set; }

        public void Dispose()
        {
            DetectResult?.Dispose();
            DetectResult = null;
            if (Results != null)
            {
                foreach (NgDefectResult item in Results)
                    item?.Dispose();
                Results.Clear();
            }
        }
    }
}
