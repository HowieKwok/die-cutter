using DefectRuleClassifier.Core.Classifiers;
using Plugin.FastDefectCoat.Core.Visualization;
using DefectRuleClassifier.Core.Features;
using DefectRuleClassifier.Core.Models;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Models;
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
        /// <summary>特征值规则分类器，按 FeatureRuleConfig.NgTypes 顺序对候选缺陷做分类。</summary>
        private readonly IDefectClassifier featureRuleClassifier;
        /// <summary>特征提取器实例。规则分类只按规则需要提取特征，避免检测阶段一次性计算全部特征。</summary>
        private readonly DefectFeatureExtractor featureExtractor = new DefectFeatureExtractor();

        public DefectDetectPipeline(IDefectDetector detector, IDefectClassifier featureRuleClassifier)
        {
            this.detector = detector;
            this.featureRuleClassifier = featureRuleClassifier;
        }

        /// <summary>
        /// 将主参数转换为检测请求。检测执行与三维显示控制器共用，保证 ROI/参数口径一致。
        /// </summary>
        public static DefectDetectRequest CreateDetectRequest(ParamsFastDefectCoat parameters,
            FeatureRuleClassifierConfig featureConfig)
        {
            parameters = parameters ?? new ParamsFastDefectCoat();
            featureConfig = featureConfig ?? new FeatureRuleClassifierConfig();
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
                HillGridSize = parameters.HillGridSize,
                HillStandardThreshold = parameters.HillStandardThreshold,
                HillMinThreshold = parameters.HillMinThreshold,
                HillIntervalPx = parameters.HillIntervalPx,
                RoiBrightnessGray = GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(parameters.RoiBrightnessGray),
                EnableCandidateCountLimit = parameters.EnableFeatureRuleClassify && featureConfig.EnableCandidateCountLimit,
                MaxCandidateCount = featureConfig.MaxCandidateCount,
                OverflowClassName = featureConfig.GetOverflowClassName()
            };
        }

        /// <summary>
        /// 执行完整检测流程。返回对象拥有本次检测和分类输出的释放责任。
        /// </summary>
        public DefectDetectRunResult Run(ParamsFastDefectCoat parameters, FeatureRuleClassifierConfig featureConfig)
        {
            featureConfig = featureConfig ?? new FeatureRuleClassifierConfig();
            DefectDetectRequest detectRequest = CreateDetectRequest(parameters, featureConfig);

            DefectDetectResult detectResult = null;
            DefectDetectRunResult output = null;
            try
            {
                detectResult = detector.Detect(detectRequest);
                output = new DefectDetectRunResult
                {
                    DetectResult = detectResult,
                    Results = new List<NgDefectResult>()
                };
                if (!detectResult.Success) return output;

                // 候选总数硬上限已经在检测阶段处理：直接输出合并结果并结束流程。
                if (detectResult.IsCandidateCountOverflow)
                {
                    NgTypeRule overflowRule = featureConfig.CreateOverflowRuleForRuntime(detectResult.OverflowClassName);
                    output.Results.Add(BuildUnionOverflowResult(
                        parameters.ho_Image,
                        detectResult,
                        overflowRule,
                        "检测候选数量超限",
                        detectResult.OverflowCandidateCount,
                        detectResult.OverflowCandidateLimit));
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
            FeatureRuleClassifierConfig featureConfig = null,
            HObject featureImage = null)
        {
            featureConfig = featureConfig ?? new FeatureRuleClassifierConfig();
            List<NgDefectResult> output = new List<NgDefectResult>();
            List<DefectCandidate> unresolved = (detectResult.Candidates ?? new List<DefectCandidate>()).ToList();
            if (unresolved.Count == 0)
            {
                if (detectResult.IsCandidateCountOverflow)
                {
                    NgTypeRule overflowRule = featureConfig.CreateOverflowRuleForRuntime(detectResult.OverflowClassName);
                    output.Add(BuildUnionOverflowResult(
                        parameters == null ? null : parameters.ho_Image,
                        detectResult,
                        overflowRule,
                        "检测候选数量超限",
                        detectResult.OverflowCandidateCount,
                        detectResult.OverflowCandidateLimit));
                }
                return output;
            }

            if (parameters.EnableFeatureRuleClassify)
                unresolved = RunFeatureRuleClassify(parameters, featureConfig, unresolved, output, featureImage);

            foreach (DefectCandidate candidate in unresolved)
            {
                output.Add(BuildResult(
                    candidate,
                    "未分类",
                    "未分类",
                    "未命中任何特征值分类规则。"));
            }

            return output.OrderBy(item => item.Index).ToList();
        }

        /// <summary>调用特征值规则分类器判断单个候选。</summary>
        private DefectClassifyDecision ClassifyByFeatureRule(FeatureRuleClassifierConfig featureConfig, DefectCandidate candidate, HObject featureImage)
        {
            return featureRuleClassifier.Classify(new DefectClassifyContext
            {
                Candidate = candidate,
                NgTypes = featureConfig.NgTypes,
                ClassifierEnabled = true,
                FeatureExtractor = featureExtractor,
                FeatureContext = BuildFeatureContext(candidate, featureImage)
            });
        }

        /// <summary>
        /// 执行特征值分类，并返回没有命中任何类别的候选缺陷。
        /// </summary>
        private List<DefectCandidate> RunFeatureRuleClassify(
            ParamsFastDefectCoat parameters,
            FeatureRuleClassifierConfig featureConfig,
            List<DefectCandidate> candidatesToClassify,
            List<NgDefectResult> output,
            HObject featureImage)
        {
            // 第一步：进入分类数量限制。候选总数硬上限已经在检测阶段处理。
            SplitByAreaLimit(
                candidatesToClassify,
                featureConfig.EnableMaxEnterClassifyLimit,
                featureConfig.MaxEnterClassifyCount,
                out List<DefectCandidate> enterFeatureClassify,
                out List<DefectCandidate> skipFeatureClassify);

            NgTypeRule enterLimitRule = featureConfig.CreateOverflowRuleForRuntime();
            foreach (DefectCandidate candidate in skipFeatureClassify)
            {
                output.Add(BuildOverflowCandidateResult(
                    candidate,
                    enterLimitRule,
                    "特征值分类进入数量限制",
                    candidatesToClassify.Count,
                    featureConfig.MaxEnterClassifyCount));
            }

            // 第二步：逐个候选按规则优先级匹配。并行只负责算分类结果，单线程按原顺序回收。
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
                    decisions[i] = ClassifyByFeatureRule(featureConfig, candidate, featureImage);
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
        private static NgDefectResult BuildOverflowCandidateResult(DefectCandidate candidate, NgTypeRule rule, string source, int count, int limit)
        {
            string judgeMessage = "判定条件未启用";
            if (rule.EnableJudgeCondition && !SpecRuleClassifier.MatchJudgeConditionForExternal(rule, candidate, out judgeMessage))
            {
                return BuildResult(
                    candidate,
                    rule.Name,
                    "未达到设定要求",
                    string.Format("{0}：候选数量 {1}，限制 {2}；输出 {3}，但尺寸判定未通过：{4}", source, count, limit, rule.Name, judgeMessage));
            }

            return BuildResult(
                candidate,
                rule.Name,
                source,
                string.Format("{0}：候选数量 {1}，限制 {2}；未进入当前分类对象，直接按 {3} 输出。{4}", source, count, limit, rule.Name, judgeMessage));
        }

        /// <summary>候选总数硬上限触发时构造合并区域结果。</summary>
        private static NgDefectResult BuildUnionOverflowResult(HObject sourceImage, DefectDetectResult detectResult, NgTypeRule rule, string source, int count, int limit)
        {
            HObject unionRegion = CopyHObject(detectResult == null ? null : detectResult.OverflowRegion)
                ?? CopyHObject(detectResult == null ? null : detectResult.ResultRegion);
            if (unionRegion == null)
                HOperatorSet.GenEmptyRegion(out unionRegion);

            try
            {
                NgDefectResult result = BuildAggregateResult(sourceImage, detectResult, unionRegion);
                unionRegion = null;
                string judgeMessage = "判定条件未启用";
                if (rule.EnableJudgeCondition && !MatchJudgeCondition(rule, result, out judgeMessage))
                {
                    result.ClassName = rule.Name;
                    result.Source = "未达到设定要求";
                    result.HitRule = string.Format("{0}：候选数量 {1} > 限制 {2}，合并输出 {3}，但尺寸判定未通过：{4}", source, count, limit, rule.Name, judgeMessage);
                    return result;
                }

                result.ClassName = rule.Name;
                result.Source = source;
                result.HitRule = string.Format("{0}：候选数量 {1} > 限制 {2}，直接使用检测阶段合并区域并按 {3} 输出。{4}", source, count, limit, rule.Name, judgeMessage);
                return result;
            }
            finally
            {
                unionRegion?.Dispose();
            }
        }

        /// <summary>用合并结果临时包装成 DefectCandidate，复用规则分类器的长宽面积判定逻辑。</summary>
        private static bool MatchJudgeCondition(NgTypeRule rule, NgDefectResult result, out string message)
        {
            DefectCandidate candidate = new DefectCandidate
            {
                Features = result.Features
            };
            return SpecRuleClassifier.MatchJudgeConditionForExternal(rule, candidate, out message);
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

        /// <summary>为特征提取器构造上下文。所有 HObject 都是只读引用。</summary>
        private static DefectFeatureContext BuildFeatureContext(DefectCandidate candidate, HObject featureImage)
        {
            return new DefectFeatureContext
            {
                Image = featureImage,
                DefectRegion = candidate.Region,
                DarkRegion = candidate.DarkRegion,
                LightRegion = candidate.LightRegion,
                InvalidRegion = candidate.InvalidRegion,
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
