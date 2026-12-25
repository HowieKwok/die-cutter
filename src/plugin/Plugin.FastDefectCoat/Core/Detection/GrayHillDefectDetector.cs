using DefectRuleClassifier.Core.Models;
using Frame_Core.pluginParams;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Visualization;
using Plugin.FastDefectCoat.Services;
using System;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 三维统计图山丘缺陷检测器。
    /// 流程：ROI/屏蔽跟随输入 -> ROI 灰度提取 -> 三维特征网格聚合 -> 山丘缺陷判定 -> 候选缺陷构造。
    /// 候选缺陷保留 HALCON Region/小图/基础特征与三维统计值，后续交给 FastFeatureExtractor 与 FastRuleClassifier 分类。
    /// </summary>
    public sealed class GrayHillDefectDetector : IDefectDetector
    {
        /// <summary>特征提取使用的固定参考灰度，与旧默认参考灰保持一致。</summary>
        private const int DefaultReferenceGray = 128;

        public DefectDetectResult Detect(DefectDetectRequest request)
        {
            DefectDetectResult result = new DefectDetectResult();
            HObject gray = null;
            bool grayTransferred = false;
            GrayHillInputPlan plan = null;
            try
            {
                if (request == null || !GrayHillInputPlanner.HasObject(request.Image))
                {
                    result.Message = "未加载图像";
                    result.DebugLogs.Add("检测终止：Image为空或未初始化。");
                    return result;
                }

                HOperatorSet.CountChannels(request.Image, out HTuple channels);
                if (channels.I > 1)
                {
                    HOperatorSet.Rgb1ToGray(request.Image, out gray);
                    result.DebugLogs.Add("预处理：RGB图像已转换为灰度图。");
                }
                else
                {
                    gray = request.Image.CopyObj(1, -1);
                    result.DebugLogs.Add("预处理：输入已是单通道灰度图。");
                }

                // 早返回（ROI/提取失败、ROI 为空）时也保留本次请求的实际基准记录
                result.RoiBrightnessGray = GrayAnomalyEnhancer.IsAutoRoiBrightnessGray(request.RoiBrightnessGray)
                    ? GrayAnomalyEnhancer.DefaultRoiBrightnessGray
                    : GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(request.RoiBrightnessGray);

                if (!GrayHillInputPlanner.TryBuild(gray, request, out plan, out string planError))
                {
                    result.Message = planError;
                    result.DebugLogs.Add("检测终止：" + planError);
                    return result;
                }

                double pixelToMmH = request.PixelToMmH <= 0 ? 1 : request.PixelToMmH;
                double pixelToMmV = request.PixelToMmV <= 0 ? 1 : request.PixelToMmV;
                result.PixelToMmH = pixelToMmH;
                result.PixelToMmV = pixelToMmV;
                result.ReferenceGray = DefaultReferenceGray;
                // 预处理图所有权直接移交结果对象，避免每帧再复制整幅图
                result.PreprocessImage = gray;
                grayTransferred = true;
                result.RoiRegion = CopyHObject(plan.RoiRegion);
                result.MaskRoiRegion = CopyHObject(plan.MaskRegion);

                int gridSize = GrayHillDetectionParams.NormalizeGridSize(request.HillGridSize);
                AdvancedDetectionParams advanced = request.Advanced ?? AdvancedDetectionParams.CreateDefault();
                GrayHillDefectOptions hillOptions = GrayHillDetectionParams.BuildOptions(advanced);
                result.PreprocessInfo = string.Format(
                    "三维检测：网格={0}，标准阈值={1:F3}",
                    gridSize, hillOptions.StandardThreshold);
                // 热路径优先零拷贝读取 HALCON 原图 ROI 指针；非 byte/非单通道等再回退裁剪拷贝
                bool viewExtracted = HalconRoiGrayExtractor.TryExtractView(gray, plan.CropRoi, out GrayRoiSource source, out string extractError);
                double fastRoiMean = 0;
                bool hasFastRoiMean = viewExtracted && IsRectangularRoi(request, plan)
                    && GrayAnomalyEnhancer.TryComputeRoiByteMean(source, out fastRoiMean);
                if (TryHandleRoiPrecheck(gray, plan, advanced, pixelToMmH, pixelToMmV, result, hasFastRoiMean, fastRoiMean))
                {
                    result.Success = true;
                    result.Message = "检测完成";
                    return result;
                }

                if (!viewExtracted && !HalconRoiGrayExtractor.TryExtract(gray, plan.CropRoi, out source, out extractError))
                {
                    result.Message = extractError;
                    result.DebugLogs.Add("检测终止：" + extractError);
                    return result;
                }
                source = GrayHillInputPlanner.ApplyPixelValidityMask(source, request, plan);

                GraySurfaceData data = GraySurfaceNormalizer.Build(
                    source,
                    plan.MaskRects,
                    gridSize,
                    System.Threading.CancellationToken.None,
                    GrayFeatureEnhancer.DefaultContrast,
                    request.RoiBrightnessGray,
                    true,   // 检测热路径复用线程本地工作缓冲
                    false,  // 检测阶段不需要显示底图
                    request.UseNoiseThresholdScale,
                    advanced.NoiseReferenceSigma,
                    GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio,
                    advanced.CreateProfileChannelOptions(),
                    advanced.WeakSpotPeakThreshold,
                    advanced.CreateUnifiedScaleSpaceOptions());
                if (data == null || data.IsEmpty)
                {
                    result.Success = true;
                    result.Message = "未检测到缺陷";
                    result.DebugLogs.Add("三维检测：ROI 无有效像素或全部被屏蔽。");
                    return result;
                }

                double effectiveBrightness = data.RoiBrightnessGray > 0
                    ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                result.RoiBrightnessGray = effectiveBrightness;
                string brightnessReason = string.IsNullOrEmpty(data.RoiBrightnessGrayReason)
                    ? (GrayAnomalyEnhancer.IsAutoRoiBrightnessGray(request.RoiBrightnessGray) ? "自动回退73" : "手动")
                    : data.RoiBrightnessGrayReason;
                double thresholdScale = data.ThresholdScale > 0
                    ? data.ThresholdScale : effectiveBrightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                string thresholdReason = string.IsNullOrEmpty(data.ThresholdScaleReason)
                    ? brightnessReason : data.ThresholdScaleReason;
                result.DebugLogs.Add(string.Format(
                    "三维检测：灰度均值={0:F1}（{1}，基准 {2:F1}）；阈值缩放={3:F3}（{4}，噪声σ={5:F3}，σ_ref={6:F2}）",
                    effectiveBrightness, brightnessReason,
                    GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                    thresholdScale, thresholdReason, data.RoiNoiseSigma,
                    advanced.NoiseReferenceSigma));

                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(
                    data, hillOptions, System.Threading.CancellationToken.None);
                GrayDefectRefineOptions refineOptions = advanced.CreateRefineOptions();
                refineOptions.RoiBrightnessGray = effectiveBrightness;
                refineOptions.ThresholdScale = thresholdScale;
                List<GrayRefinedDefectRegion> refinedRegions = GrayDefectRefiner.Refine(data, hill, source, refineOptions);
                double detectionScoreThreshold = GrayHillDetectionParams.MapObviousnessToDetectionScoreThreshold(
                    request.DetectionScore);
                if (refinedRegions != null && refinedRegions.Count > 0)
                {
                    int beforeScoreCount = refinedRegions.Count;
                    refinedRegions.RemoveAll(item => item == null || item.Score + 1e-9 < detectionScoreThreshold);
                    int removedScoreCount = beforeScoreCount - refinedRegions.Count;
                    if (removedScoreCount > 0)
                        result.DebugLogs.Add(string.Format("检测分数筛选：< {0:F3}，过滤 {1} 个候选", detectionScoreThreshold, removedScoreCount));
                }
                if (refinedRegions != null && request.MinCandidateArea > 0)
                {
                    double pixelArea = pixelToMmH * pixelToMmV;
                    double minAreaPx = request.MinCandidateArea / (pixelArea > 0 ? pixelArea : 1);
                    int beforeCount = refinedRegions.Count;
                    FilterRefinedRegionsByMinArea(data, hill, refinedRegions, minAreaPx);
                    int filteredCount = beforeCount - refinedRegions.Count;
                    if (filteredCount > 0)
                        result.DebugLogs.Add(string.Format("最小面积筛选：{0:F4} mm²，过滤 {1} 个候选", request.MinCandidateArea, filteredCount));
                }
                int hillRegionCount = hill == null || hill.Regions == null ? 0 : hill.Regions.Count;
                int addedRegionCount = 0;
                if (refinedRegions != null)
                {
                    foreach (GrayRefinedDefectRegion item in refinedRegions)
                        if (item != null && item.HillLabel == 0) addedRegionCount++;
                }
                int regionCount = refinedRegions == null ? 0 : refinedRegions.Count;
                double autoLow = hill == null ? 0 : hill.AdaptiveLowThreshold;
                string weakSpotText = GrayHillDetectionParams.IsWeakSpotDisabled(refineOptions.WeakSpotPeakThreshold)
                    ? string.Format("{0:F2}（关闭粗尺度补充）", refineOptions.WeakSpotPeakThreshold)
                    : string.Format("{0:F2}", refineOptions.WeakSpotPeakThreshold);
                result.PreprocessInfo = string.Format(
                    "三维检测：网格={0}，标准阈值={1:F3}，自适应低阈值={2:F3}，粗尺度阈值={3}",
                    gridSize, hillOptions.StandardThreshold, autoLow, weakSpotText);
                result.CandidateCount = regionCount;
                result.DebugLogs.Add(string.Format(
                    "三维检测：ROI=({0},{1})-({2},{3})，网格={4}x{5}，候选区域={6}（统一二维{7}+剖面{8}）",
                    data.SourceRow0, data.SourceCol0,
                    data.SourceRow0 + data.SourceHeight - 1,
                    data.SourceCol0 + data.SourceWidth - 1,
                    data.GridWidth, data.GridHeight, regionCount,
                    regionCount - addedRegionCount, addedRegionCount));

                if (request.EnableCandidateCountLimit && request.MaxCandidateCount > 0 && regionCount > request.MaxCandidateCount)
                {
                    result.IsCandidateCountOverflow = true;
                    result.OverflowClassName = request.OverflowClassName;
                    result.OverflowCandidateCount = regionCount;
                    result.OverflowCandidateLimit = request.MaxCandidateCount;
                    bool[] regionIsLight = ComputeRegionIsLight(data, hill);
                    HashSet<int> allowedLabels = new HashSet<int>();
                    if (refinedRegions != null)
                    {
                        foreach (GrayRefinedDefectRegion item in refinedRegions)
                            if (item != null && item.HillLabel > 0) allowedLabels.Add(item.HillLabel);
                    }
                    HObject overflow = BuildPolarityUnion(data, hill, plan, regionIsLight, 0, allowedLabels, refinedRegions);
                    if (overflow == null)
                    {
                        result.Success = false;
                        result.Message = "候选数量超限，合并区域生成失败";
                        result.DebugLogs.Add(result.Message);
                        return result;
                    }
                    result.OverflowRegion = overflow;
                    result.ResultRegion = overflow.CopyObj(1, -1);
                    result.DarkRegion = BuildPolarityUnion(data, hill, plan, regionIsLight, -1, allowedLabels, refinedRegions);
                    result.LightRegion = BuildPolarityUnion(data, hill, plan, regionIsLight, 1, allowedLabels, refinedRegions);
                    result.Success = true;
                    result.Message = "候选数量超限，已按合并区域输出";
                    return result;
                }

                if (regionCount == 0)
                {
                    result.Success = true;
                    result.Message = "未检测到缺陷";
                    return result;
                }

                AppendCandidates(result, data, hill, refinedRegions, gray, plan, pixelToMmH, pixelToMmV);
                result.Success = true;
                result.Message = result.Candidates.Count == 0 ? "未检测到缺陷" : "检测完成";
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = "检测异常：" + ex.Message;
                result.DebugLogs.Add(result.Message);
                return result;
            }
            finally
            {
                if (!grayTransferred) gray?.Dispose();
                plan?.Dispose();
            }
        }

        /// <summary>
        /// HALCON ROI 前置通道：ROI 灰度均值相对固定参考灰度偏离超过暗/亮偏差时（大片黑区/白区，可能无产品），
        /// 直接用 HALCON Intensity + ReduceDomain + Threshold + Connection + AreaCenter 提取候选 Region，
        /// 不进入三维统计检测算法；候选分数固定为 0.999。
        /// </summary>
        private static bool IsRectangularRoi(DefectDetectRequest request, GrayHillInputPlan plan)
        {
            if (plan == null || plan.UsePixelValidityMask || plan.HasRotatedRoi) return false;
            if (request == null) return true;
            bool useLocalRoi = request.DetectMode == FrameCommunity.公共类.DetectRangeMode.LocalRoi
                && request.EnableLocalRoi && request.LocalRoi != null;
            if (!useLocalRoi) return true;
            return request.LocalRoi.Shape == FrameCommunity.公共类.RoiShapeType.Rectangle1;
        }

        private static bool TryHandleRoiPrecheck(HObject gray, GrayHillInputPlan plan,
            AdvancedDetectionParams advanced, double pixelToMmH, double pixelToMmV, DefectDetectResult result,
            bool hasRoiMean = false, double roiMeanValue = 0)
        {
            HObject roiRegion = null;
            HObject reduced = null;
            HObject thresholdRegion = null;
            HObject maskDiff = null;
            HObject connected = null;
            HObject one = null;
            try
            {
                if (gray == null || !gray.IsInitialized() || plan == null) return false;
                double roiMean;
                if (hasRoiMean)
                {
                    roiMean = roiMeanValue;
                }
                else
                {
                    if (plan.RoiRegion != null && plan.RoiRegion.IsInitialized())
                        roiRegion = plan.RoiRegion.CopyObj(1, -1);
                    else
                        HOperatorSet.GenRectangle1(out roiRegion, plan.CropRoi.Row1, plan.CropRoi.Col1,
                            plan.CropRoi.Row2, plan.CropRoi.Col2);
                    if (!GrayHillInputPlanner.HasRegion(roiRegion)) return false;

                    HOperatorSet.Intensity(roiRegion, gray, out HTuple meanTuple, out HTuple _);
                    if (meanTuple.TupleLength() == 0) return false;
                    roiMean = meanTuple.D;
                }
                AdvancedDetectionParams precheckParams = AdvancedDetectionParams.From(advanced);
                bool isLight;
                int thresholdMin;
                int thresholdMax;
                if (!RoiPrecheckRule.TryDecide(roiMean,
                        precheckParams.RoiReferenceGray, precheckParams.RoiDarkDeviation, precheckParams.RoiBrightDeviation,
                        out isLight, out thresholdMin, out thresholdMax))
                    return false;

                if (roiRegion == null)
                {
                    if (plan.RoiRegion != null && plan.RoiRegion.IsInitialized())
                        roiRegion = plan.RoiRegion.CopyObj(1, -1);
                    else
                        HOperatorSet.GenRectangle1(out roiRegion, plan.CropRoi.Row1, plan.CropRoi.Col1,
                            plan.CropRoi.Row2, plan.CropRoi.Col2);
                    if (!GrayHillInputPlanner.HasRegion(roiRegion)) return false;
                }

                HOperatorSet.ReduceDomain(gray, roiRegion, out reduced);
                HOperatorSet.Threshold(reduced, out thresholdRegion, thresholdMin, thresholdMax);
                if (!GrayHillInputPlanner.HasRegion(thresholdRegion)) return false;
                if (plan.MaskRegion != null && plan.MaskRegion.IsInitialized()
                    && GrayHillInputPlanner.HasRegion(plan.MaskRegion))
                {
                    HOperatorSet.Difference(thresholdRegion, plan.MaskRegion, out maskDiff);
                    thresholdRegion.Dispose();
                    thresholdRegion = maskDiff;
                    maskDiff = null;
                }
                if (!GrayHillInputPlanner.HasRegion(thresholdRegion)) return false;
                HOperatorSet.Connection(thresholdRegion, out connected);
                HOperatorSet.CountObj(connected, out HTuple countTuple);
                int regionCount = countTuple.TupleLength() == 0 ? 0 : countTuple.I;
                if (regionCount <= 0) return false;

                List<HObject> resultParts = new List<HObject>();
                List<HObject> darkParts = new List<HObject>();
                List<HObject> lightParts = new List<HObject>();
                string polarity = isLight ? "亮缺陷" : "暗缺陷";
                for (int i = 1; i <= regionCount; i++)
                {
                    HOperatorSet.SelectObj(connected, out one, i);
                    try
                    {
                        if (!GrayHillInputPlanner.HasRegion(one)) continue;
                        HOperatorSet.AreaCenter(one, out HTuple areaTuple, out HTuple rowTuple, out HTuple colTuple);
                        if (areaTuple.TupleLength() == 0) continue;
                        HOperatorSet.SmallestRectangle1(one, out HTuple r1Tuple, out HTuple c1Tuple,
                            out HTuple r2Tuple, out HTuple c2Tuple);
                        if (r1Tuple.TupleLength() == 0) continue;
                        double areaPx = areaTuple.D;
                        double row = rowTuple.D;
                        double col = colTuple.D;
                        double widthPx = Math.Max(0, c2Tuple.D - c1Tuple.D + 1);
                        double heightPx = Math.Max(0, r2Tuple.D - r1Tuple.D + 1);
                        double width = widthPx * pixelToMmH;
                        double height = heightPx * pixelToMmV;
                        double areaMm = areaPx * pixelToMmH * pixelToMmV;
                        double length = Math.Max(width, height);
                        double shortSide = Math.Min(width, height);

                        HObject darkRegion;
                        HObject lightRegion;
                        if (isLight)
                        {
                            lightRegion = one.CopyObj(1, -1);
                            HOperatorSet.GenEmptyRegion(out darkRegion);
                        }
                        else
                        {
                            darkRegion = one.CopyObj(1, -1);
                            HOperatorSet.GenEmptyRegion(out lightRegion);
                        }
                        DefectCandidate candidate = new DefectCandidate
                        {
                            Index = result.Candidates.Count + 1,
                            Polarity = polarity,
                            Region = one.CopyObj(1, -1),
                            CropImage = null,
                            DarkRegion = darkRegion,
                            LightRegion = lightRegion,
                            InvalidRegion = plan.MaskRegion == null ? null : plan.MaskRegion.CopyObj(1, -1),
                            WidthPx = widthPx,
                            HeightPx = heightPx,
                            PixelToMmH = pixelToMmH,
                            PixelToMmV = pixelToMmV,
                            ReferenceGray = DefaultReferenceGray
                        };
                        WriteBaseFeatures(candidate, areaMm, areaPx, length, shortSide, height, width,
                            heightPx, widthPx, row, col, polarity);
                        candidate.Features.Set("peak_height", 1.0);
                        candidate.Features.Set("signed_peak", isLight ? 1.0 : -1.0);
                        candidate.Features.Set("hill_cells", 0.0);
                        candidate.Features.Set("weak_spot", 0.0);
                        candidate.Features.Set("region_source", (double)(int)GrayRefinedRegionSource.RoiAnomaly);
                        candidate.Features.Set("score", GrayHillDetectionParams.MaxCandidateScore);
                        result.Candidates.Add(candidate);
                        resultParts.Add(candidate.Region);
                        darkParts.Add(candidate.DarkRegion);
                        lightParts.Add(candidate.LightRegion);
                        result.DebugLogs.Add(string.Format(
                            "HALCON ROI 前置通道候选#{0}：{1} Area={2:F2}px² L={3:F2} W={4:F2} Row={5:F2} Col={6:F2} Score={7:F3}",
                            candidate.Index, polarity, areaPx, length, shortSide, row, col,
                            GrayHillDetectionParams.MaxCandidateScore));
                    }
                    finally
                    {
                        one?.Dispose();
                        one = null;
                    }
                }
                if (result.Candidates.Count == 0) return false;
                result.CandidateCount = result.Candidates.Count;
                result.ResultRegion = UnionRegionParts(resultParts);
                result.DarkRegion = UnionRegionParts(darkParts);
                result.LightRegion = UnionRegionParts(lightParts);
                result.DebugLogs.Add(string.Format(
                    "HALCON ROI 前置通道：ROI均值={0:F1}，参考灰度={1:F1}，暗偏差={2:F1}，亮偏差={3:F1}，方向={4}，Region数={5}，Score={6:F3}",
                    roiMean, precheckParams.RoiReferenceGray, precheckParams.RoiDarkDeviation,
                    precheckParams.RoiBrightDeviation, polarity, result.Candidates.Count,
                    GrayHillDetectionParams.MaxCandidateScore));
                return true;
            }
            catch (Exception ex)
            {
                result.DebugLogs.Add("HALCON ROI 前置通道异常：" + ex.Message);
                return false;
            }
            finally
            {
                thresholdRegion?.Dispose();
                reduced?.Dispose();
                roiRegion?.Dispose();
                maskDiff?.Dispose();
                connected?.Dispose();
                one?.Dispose();
            }
        }

        /// <summary>
        /// 将山丘缺陷网格区域转换为候选缺陷。坐标映射与网格边界映射保持一致。
        /// </summary>
        private sealed class PreparedCandidate
        {
            public HObject Region;
            public HObject DarkRegion;
            public HObject LightRegion;
            public double AreaPx;
            public double Row;
            public double Col;
            public double WidthPx;
            public double HeightPx;
        }

        /// <summary>单候选掩码 Region / 亮暗子区 / 几何量准备（互不依赖，多候选时可并行）。</summary>
        private static PreparedCandidate PrepareCandidate(GraySurfaceData data, GrayRefinedDefectRegion rr, GrayHillInputPlan plan)
        {
            if (rr == null) return null;
            HObject region = null;
            HObject darkRegion = null;
            HObject lightRegion = null;
            try
            {
                // 所有来源统一使用合并后的真实工作尺度掩码映射为源图 Region（真实轮廓，不再用 bbox 近似）
                region = BuildRefinedMaskRegion(data, rr);
                if (plan.HasRotatedRoi && plan.RoiRegion != null && GrayHillInputPlanner.HasRegion(region))
                {
                    HObject clipped = null;
                    HOperatorSet.Intersection(region, plan.RoiRegion, out clipped);
                    region.Dispose();
                    region = clipped;
                }
                if (plan.MaskRegion != null && GrayHillInputPlanner.HasRegion(plan.MaskRegion))
                {
                    HObject diff = null;
                    HOperatorSet.Difference(region, plan.MaskRegion, out diff);
                    region.Dispose();
                    region = diff;
                }
                if (!GrayHillInputPlanner.HasRegion(region)) return null;
                if (rr.LightMaskRuns != null || rr.DarkMaskRuns != null)
                {
                    // 复合候选按所有成员极性掩码拆分亮/暗子区，被吸收成员不再丢失极性归属
                    lightRegion = BuildMaskRegion(data, rr, rr.LightMaskRuns, false);
                    darkRegion = BuildMaskRegion(data, rr, rr.DarkMaskRuns, false);
                    ClipRegionInPlace(ref lightRegion, region);
                    ClipRegionInPlace(ref darkRegion, region);
                    // 成员掩码重叠像素归代表极性，保证亮/暗子区互斥且并集覆盖整个候选
                    if (rr.IsLight) ClipRegionDifferenceInPlace(ref darkRegion, lightRegion);
                    else ClipRegionDifferenceInPlace(ref lightRegion, darkRegion);
                }
                else if (rr.IsLight)
                {
                    lightRegion = region.CopyObj(1, -1);
                    HOperatorSet.GenEmptyRegion(out darkRegion);
                }
                else
                {
                    darkRegion = region.CopyObj(1, -1);
                    HOperatorSet.GenEmptyRegion(out lightRegion);
                }

                HOperatorSet.AreaCenter(region, out HTuple areaTuple, out HTuple rowTuple, out HTuple colTuple);
                double areaPx = areaTuple.TupleLength() == 0 ? 0 : areaTuple.D;
                double row = rowTuple.TupleLength() == 0 ? 0 : rowTuple.D;
                double col = colTuple.TupleLength() == 0 ? 0 : colTuple.D;
                // 显示/定位中心优先使用源图分辨率核心能量中心；面积中心仅作旧路径兜底
                if (rr.HasGeometry)
                {
                    row = rr.CenterRow;
                    col = rr.CenterCol;
                }
                HOperatorSet.SmallestRectangle1(region, out HTuple row1, out HTuple col1, out HTuple row2, out HTuple col2);
                if (row1.TupleLength() == 0 || col1.TupleLength() == 0
                    || row2.TupleLength() == 0 || col2.TupleLength() == 0)
                    return null;
                double widthPx = Math.Max(0, col2.D - col1.D + 1);
                double heightPx = Math.Max(0, row2.D - row1.D + 1);
                PreparedCandidate prepared = new PreparedCandidate
                {
                    Region = region,
                    DarkRegion = darkRegion,
                    LightRegion = lightRegion,
                    AreaPx = areaPx,
                    Row = row,
                    Col = col,
                    WidthPx = widthPx,
                    HeightPx = heightPx
                };
                region = null;
                darkRegion = null;
                lightRegion = null;
                return prepared;
            }
            finally
            {
                region?.Dispose();
                darkRegion?.Dispose();
                lightRegion?.Dispose();
            }
        }

        private static void AppendCandidates(
            DefectDetectResult result,
            GraySurfaceData data,
            GrayHillDefectResult hill,
            List<GrayRefinedDefectRegion> refinedRegions,
            HObject gray,
            GrayHillInputPlan plan,
            double pixelToMmH,
            double pixelToMmV)
        {
            if (data == null || data.GridWidth <= 0 || data.GridHeight <= 0
                || data.SourceWidth <= 0 || data.SourceHeight <= 0) return;
            if (refinedRegions == null || refinedRegions.Count == 0) return;

            int regionCount = refinedRegions.Count;
            PreparedCandidate[] prepared = new PreparedCandidate[regionCount];
            if (regionCount >= 4)
            {
                // 候选掩码/几何准备互相独立：并行构造后按原顺序回收，保证候选编号与日志顺序不变
                int degree = Math.Min(4, regionCount);
                System.Threading.Tasks.Parallel.For(0, regionCount,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = degree },
                    i => { prepared[i] = PrepareCandidate(data, refinedRegions[i], plan); });
            }
            else
            {
                for (int i = 0; i < regionCount; i++)
                    prepared[i] = PrepareCandidate(data, refinedRegions[i], plan);
            }

            List<HObject> resultParts = new List<HObject>(regionCount);
            List<HObject> darkParts = new List<HObject>(regionCount);
            List<HObject> lightParts = new List<HObject>(regionCount);
            try
            {
                for (int i = 0; i < regionCount; i++)
                {
                    GrayRefinedDefectRegion rr = refinedRegions[i];
                    PreparedCandidate pc = prepared[i];
                    if (rr == null || pc == null) continue;
                    prepared[i] = null;
                    HObject region = pc.Region;
                    HObject darkRegion = pc.DarkRegion;
                    HObject lightRegion = pc.LightRegion;
                    pc.Region = null;
                    pc.DarkRegion = null;
                    pc.LightRegion = null;
                    try
                    {
                        double areaPx = pc.AreaPx;
                        double row = pc.Row;
                        double col = pc.Col;
                        double widthPx = pc.WidthPx;
                        double heightPx = pc.HeightPx;

                        double signedPeak = rr.SignedPeak;
                        if (Math.Abs(signedPeak) < 1e-9)
                            signedPeak = rr.IsLight ? 1 : -1;
                        bool isBright = signedPeak >= 0;
                        string polarity = isBright ? "亮缺陷" : "暗缺陷";

                        double width = widthPx * pixelToMmH;
                        double height = heightPx * pixelToMmV;
                        double areaMm = areaPx * pixelToMmH * pixelToMmV;
                        double length = Math.Max(width, height);
                        double shortSide = Math.Min(width, height);

                        // 裁剪小图与灰度均值移出检测热路径，由 ResultDetailMaterializer 按需补算
                        // 掩码 Region 直接移交候选对象，避免逐个候选二次复制
                        DefectCandidate candidate = new DefectCandidate
                        {
                            Index = result.Candidates.Count + 1,
                            Polarity = polarity,
                            Region = region,
                            CropImage = null,
                            DarkRegion = darkRegion,
                            LightRegion = lightRegion,
                            InvalidRegion = plan.MaskRegion == null ? null : plan.MaskRegion.CopyObj(1, -1),
                            WidthPx = widthPx,
                            HeightPx = heightPx,
                            PixelToMmH = pixelToMmH,
                            PixelToMmV = pixelToMmV,
                            ReferenceGray = DefaultReferenceGray
                        };
                        region = null;
                        darkRegion = null;
                        lightRegion = null;
                        WriteBaseFeatures(candidate, areaMm, areaPx, length, shortSide, height, width,
                            heightPx, widthPx, row, col, polarity);
                        // 三维统计与候选来源写入候选特征袋，供 Fast 规则特征提取
                        candidate.Features.Set("peak_height", rr.PeakHeight);
                        candidate.Features.Set("signed_peak", rr.SignedPeak);
                        candidate.Features.Set("hill_cells", rr.HillCells);
                        candidate.Features.Set("weak_spot", rr.Source == GrayRefinedRegionSource.WeakBlob ? 1 : 0);
                        candidate.Features.Set("region_source", (double)(int)rr.Source);
                        candidate.Features.Set("score", rr.Score);
                        // 显示几何（旋转矩形 + 圆心）写入特征袋，供主图叠加与批量导出共用同一口径
                        if (rr.HasGeometry)
                        {
                            candidate.Features.Set(GrayDefectGeometryRefiner.ValidKey, 1);
                            candidate.Features.Set(GrayDefectGeometryRefiner.CenterRowKey, rr.CenterRow);
                            candidate.Features.Set(GrayDefectGeometryRefiner.CenterColKey, rr.CenterCol);
                            candidate.Features.Set(GrayDefectGeometryRefiner.RectRowKey, rr.RectRow);
                            candidate.Features.Set(GrayDefectGeometryRefiner.RectColKey, rr.RectCol);
                            candidate.Features.Set(GrayDefectGeometryRefiner.RectPhiKey, rr.RectPhi);
                            candidate.Features.Set(GrayDefectGeometryRefiner.RectLength1Key, rr.RectLength1);
                            candidate.Features.Set(GrayDefectGeometryRefiner.RectLength2Key, rr.RectLength2);
                        }
                        result.Candidates.Add(candidate);
                        if (GrayHillInputPlanner.HasRegion(candidate.Region)) resultParts.Add(candidate.Region);
                        if (GrayHillInputPlanner.HasRegion(candidate.DarkRegion)) darkParts.Add(candidate.DarkRegion);
                        if (GrayHillInputPlanner.HasRegion(candidate.LightRegion)) lightParts.Add(candidate.LightRegion);
                        result.DebugLogs.Add(string.Format(
                            "候选#{0}：{1} Area={2:F2}px² L={3:F2} W={4:F2} PeakH={5:F3} Row={6:F2} Col={7:F2} Score={8:F3}",
                            candidate.Index, polarity, areaPx, length, shortSide, rr.PeakHeight, row, col, rr.Score));
                    }
                    finally
                    {
                        region?.Dispose();
                        darkRegion?.Dispose();
                        lightRegion?.Dispose();
                    }
                }
            }
            finally
            {
                for (int i = 0; i < regionCount; i++)
                {
                    PreparedCandidate pc = prepared[i];
                    if (pc == null) continue;
                    pc.Region?.Dispose();
                    pc.DarkRegion?.Dispose();
                    pc.LightRegion?.Dispose();
                }
            }
            // 所有候选掩码收集后一次 union1 合并输出区域，替代逐候选多次 Union2 的累积拷贝
            result.ResultRegion = UnionRegionParts(resultParts);
            result.DarkRegion = UnionRegionParts(darkParts);
            result.LightRegion = UnionRegionParts(lightParts);
        }

        /// <summary>将多个候选 Region 拼成对象元组后一次 union1，空列表返回 null。</summary>
        private static HObject UnionRegionParts(List<HObject> parts)
        {
            if (parts == null || parts.Count == 0) return null;
            if (parts.Count == 1) return parts[0].CopyObj(1, -1);
            HObject tuple = null;
            HObject union = null;
            try
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    HObject part = parts[i];
                    if (!GrayHillInputPlanner.HasRegion(part)) continue;
                    if (tuple == null)
                    {
                        tuple = part.CopyObj(1, -1);
                    }
                    else
                    {
                        HObject merged;
                        HOperatorSet.ConcatObj(tuple, part, out merged);
                        tuple.Dispose();
                        tuple = merged;
                    }
                }
                if (tuple == null) return null;
                HOperatorSet.Union1(tuple, out union);
                return union;
            }
            finally
            {
                tuple?.Dispose();
            }
        }

        private static bool GetCellIsLight(float signedHeight, bool regionIsLight)
        {
            if (signedHeight > 1e-9f) return true;
            if (signedHeight < -1e-9f) return false;
            return regionIsLight;
        }

        /// <summary>
        /// 将合并后的工作尺度候选掩码（WorkMaskRuns）映射为源图坐标 HALCON Region（真实缺陷轮廓，非外接框）。
        /// 工作→源坐标映射与精修阶段一致：s0=w*src/work、s1=(w+1)*src/work-1，并加 ROI 原点。
        /// </summary>
        private static HObject BuildRefinedMaskRegion(GraySurfaceData data, GrayRefinedDefectRegion rr)
        {
            if (rr == null)
            {
                HObject empty;
                HOperatorSet.GenEmptyRegion(out empty);
                return empty;
            }
            return BuildMaskRegion(data, rr, rr.WorkMaskRuns, true);
        }

        /// <summary>
        /// 将工作尺度掩码行游程映射为源图坐标 HALCON Region；allowBoxFallback=true 时无掩码退回外接框。
        /// 工作→源坐标映射与精修阶段一致：s0=w*src/work、s1=(w+1)*src/work-1，并加 ROI 原点。
        /// </summary>
        private static HObject BuildMaskRegion(GraySurfaceData data, GrayRefinedDefectRegion rr,
            MaskRun[] runs, bool allowBoxFallback)
        {
            HObject region;
            int workW = data == null ? 0 : data.FeatureWidth;
            int workH = data == null ? 0 : data.FeatureHeight;
            int srcW = data == null ? 0 : data.SourceWidth;
            int srcH = data == null ? 0 : data.SourceHeight;
            if (runs == null || runs.Length == 0 || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0)
            {
                if (allowBoxFallback && rr != null)
                {
                    // 兜底：理论上合并阶段已为每个候选生成并集掩码；无掩码时退回 bbox，避免空候选
                    HOperatorSet.GenRectangle1(out region, rr.Row1, rr.Col1, rr.Row2, rr.Col2);
                    return region;
                }
                HOperatorSet.GenEmptyRegion(out region);
                return region;
            }
            // 常规候选掩码已按行/列有序：跳过 List 复制与排序；乱序或含非法段时回退排序
            bool ordered = true;
            int validRuns = 0;
            MaskRun prev = default(MaskRun);
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                if (run.Col2 < run.Col1 || run.Row < 0 || run.Row >= workH) { ordered = false; break; }
                if (validRuns > 0)
                {
                    if (run.Row < prev.Row
                        || (run.Row == prev.Row && (run.Col1 < prev.Col1
                            || (run.Col1 == prev.Col1 && run.Col2 < prev.Col2))))
                    {
                        ordered = false;
                        break;
                    }
                }
                prev = run;
                validRuns++;
            }
            MaskRun[] sortedArr;
            int sortedCount;
            if (ordered)
            {
                sortedArr = runs;
                sortedCount = runs.Length;
            }
            else
            {
                List<MaskRun> sorted = new List<MaskRun>(runs.Length);
                for (int i = 0; i < runs.Length; i++)
                {
                    MaskRun run = runs[i];
                    if (run.Col2 >= run.Col1 && run.Row >= 0 && run.Row < workH)
                        sorted.Add(run);
                }
                if (sorted.Count == 0)
                {
                    HOperatorSet.GenEmptyRegion(out region);
                    return region;
                }
                sorted.Sort((a, b) =>
                {
                    if (a.Row != b.Row) return a.Row.CompareTo(b.Row);
                    if (a.Col1 != b.Col1) return a.Col1.CompareTo(b.Col1);
                    return a.Col2.CompareTo(b.Col2);
                });
                sortedArr = sorted.ToArray();
                sortedCount = sortedArr.Length;
            }
            if (sortedCount == 0)
            {
                HOperatorSet.GenEmptyRegion(out region);
                return region;
            }
            List<int> rows = new List<int>();
            List<int> colBegins = new List<int>();
            List<int> colEnds = new List<int>();
            List<int> workSegs = new List<int>();
            List<int> mappedSegs = new List<int>();
            int originRow = data.SourceRow0;
            int originCol = data.SourceCol0;
            int maxRow = originRow + srcH - 1;
            int maxCol = originCol + srcW - 1;
            int idx = 0;
            while (idx < sortedCount)
            {
                int wy = sortedArr[idx].Row;
                int sr0 = originRow + (int)((long)wy * srcH / workH);
                int sr1 = originRow + (int)((long)(wy + 1) * srcH / workH) - 1;
                if (sr0 < originRow) sr0 = originRow;
                if (sr1 > maxRow) sr1 = maxRow;
                if (sr1 < sr0) sr1 = sr0;
                workSegs.Clear();
                while (idx < sortedCount && sortedArr[idx].Row == wy)
                {
                    int c1 = sortedArr[idx].Col1;
                    int c2 = sortedArr[idx].Col2;
                    if (c1 < 0) c1 = 0;
                    if (c2 >= workW) c2 = workW - 1;
                    if (c2 >= c1)
                    {
                        if (workSegs.Count >= 2 && c1 <= workSegs[workSegs.Count - 1] + 1)
                        {
                            if (c2 > workSegs[workSegs.Count - 1]) workSegs[workSegs.Count - 1] = c2;
                        }
                        else
                        {
                            workSegs.Add(c1);
                            workSegs.Add(c2);
                        }
                    }
                    idx++;
                }
                mappedSegs.Clear();
                for (int k = 0; k < workSegs.Count; k += 2)
                {
                    int sc0 = originCol + (int)((long)workSegs[k] * srcW / workW);
                    int sc1 = originCol + (int)((long)(workSegs[k + 1] + 1) * srcW / workW) - 1;
                    if (sc0 < originCol) sc0 = originCol;
                    if (sc1 > maxCol) sc1 = maxCol;
                    if (sc1 < sc0) sc1 = sc0;
                    if (mappedSegs.Count >= 2 && sc0 <= mappedSegs[mappedSegs.Count - 1] + 1)
                    {
                        if (sc1 > mappedSegs[mappedSegs.Count - 1]) mappedSegs[mappedSegs.Count - 1] = sc1;
                    }
                    else
                    {
                        mappedSegs.Add(sc0);
                        mappedSegs.Add(sc1);
                    }
                }
                for (int sr = sr0; sr <= sr1; sr++)
                {
                    for (int k = 0; k < mappedSegs.Count; k += 2)
                    {
                        rows.Add(sr);
                        colBegins.Add(mappedSegs[k]);
                        colEnds.Add(mappedSegs[k + 1]);
                    }
                }
            }
            if (rows.Count == 0)
            {
                HOperatorSet.GenEmptyRegion(out region);
                return region;
            }
            HOperatorSet.GenRegionRuns(out region, new HTuple(rows.ToArray()),
                new HTuple(colBegins.ToArray()), new HTuple(colEnds.ToArray()));
            return region;
        }

        private static void ClipRegionDifferenceInPlace(ref HObject region, HObject removeRegion)
        {
            if (region == null || removeRegion == null) return;
            HObject diff = null;
            try
            {
                HOperatorSet.Difference(region, removeRegion, out diff);
                region.Dispose();
                region = diff;
                diff = null;
            }
            finally
            {
                diff?.Dispose();
            }
        }

        private static void ClipRegionInPlace(ref HObject region, HObject clipRegion)
        {
            if (region == null || clipRegion == null) return;
            HObject clipped = null;
            try
            {
                HOperatorSet.Intersection(region, clipRegion, out clipped);
                region.Dispose();
                region = clipped;
                clipped = null;
            }
            finally
            {
                clipped?.Dispose();
            }
        }

        private static bool[] ComputeRegionIsLight(GraySurfaceData data, GrayHillDefectResult hill)
        {
            int regionCount = hill == null || hill.Regions == null ? 0 : hill.Regions.Count;
            bool[] regionIsLight = new bool[regionCount + 1];
            float[,] heights = data == null ? null : (data.DetectHeights ?? data.Heights);
            int gridWidth = data == null ? 0 : data.GridWidth;
            int gridHeight = data == null ? 0 : data.GridHeight;
            for (int id = 1; id <= regionCount; id++)
            {
                GrayHillDefectRegion regionMeta = hill.Regions[id - 1];
                float signedPeak = 0;
                if (heights != null && regionMeta != null
                    && regionMeta.PeakRow >= 0 && regionMeta.PeakRow < gridHeight
                    && regionMeta.PeakCol >= 0 && regionMeta.PeakCol < gridWidth)
                    signedPeak = heights[regionMeta.PeakRow, regionMeta.PeakCol];
                regionIsLight[id] = signedPeak >= 0;
            }
            return regionIsLight;
        }

        /// <summary>
        /// 将满足条件的候选缺陷单元合并为一个输出区域。
        /// polarity=0 表示全部单元；1 只取亮单元；-1 只取暗单元。
        /// </summary>
        private static HObject BuildPolarityUnion(GraySurfaceData data, GrayHillDefectResult hill,
            GrayHillInputPlan plan, bool[] regionIsLight, int polarity,
            HashSet<int> allowedLabels, List<GrayRefinedDefectRegion> refinedRegions)
        {
            if (data == null) return null;
            int gridWidth = data.GridWidth;
            int gridHeight = data.GridHeight;
            int sourceWidth = data.SourceWidth;
            int sourceHeight = data.SourceHeight;
            if (gridWidth <= 0 || gridHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0) return null;
            float[,] heights = data.DetectHeights ?? data.Heights;
            HObject region = null;
            try
            {
                HOperatorSet.GenEmptyObj(out region);
                if (hill != null && hill.Labels != null)
                {
                    for (int gy = 0; gy < gridHeight; gy++)
                    {
                        if (hill.Labels.GetLength(0) <= gy) break;
                        int gx = 0;
                        while (gx < gridWidth)
                        {
                            if (!IncludeCell(hill, data, heights, regionIsLight, gy, gx, polarity, allowedLabels))
                            {
                                gx++;
                                continue;
                            }
                            int startGx = gx;
                            while (gx < gridWidth && IncludeCell(hill, data, heights, regionIsLight, gy, gx, polarity, allowedLabels))
                                gx++;
                            int rowStart = (int)((long)gy * sourceHeight / gridHeight);
                            int rowEnd = (int)((long)(gy + 1) * sourceHeight / gridHeight) - 1;
                            if (rowEnd < rowStart) rowEnd = rowStart;
                            if (rowEnd >= sourceHeight) rowEnd = sourceHeight - 1;
                            int colStart = (int)((long)startGx * sourceWidth / gridWidth);
                            int colEnd = (int)((long)gx * sourceWidth / gridWidth) - 1;
                            if (colEnd < colStart) colEnd = colStart;
                            if (colEnd >= sourceWidth) colEnd = sourceWidth - 1;
                            HObject piece = null;
                            HObject merged = null;
                            try
                            {
                                HOperatorSet.GenRectangle1(out piece,
                                    data.SourceRow0 + rowStart, data.SourceCol0 + colStart,
                                    data.SourceRow0 + rowEnd, data.SourceCol0 + colEnd);
                                HOperatorSet.Union2(region, piece, out merged);
                                region.Dispose();
                                region = merged;
                                merged = null;
                            }
                            finally
                            {
                                piece?.Dispose();
                                merged?.Dispose();
                            }
                        }
                    }
                }
                if (refinedRegions != null)
                {
                    foreach (GrayRefinedDefectRegion rr in refinedRegions)
                    {
                        if (rr == null || rr.HillLabel > 0) continue;
                        if (polarity > 0 && !rr.IsLight) continue;
                        if (polarity < 0 && rr.IsLight) continue;
                        HObject piece = null;
                        HObject merged = null;
                        HObject clipped = null;
                        HObject diff = null;
                        try
                        {
                            piece = BuildRefinedMaskRegion(data, rr);
                            if (plan != null && plan.HasRotatedRoi && plan.RoiRegion != null && GrayHillInputPlanner.HasRegion(plan.RoiRegion))
                            {
                                HOperatorSet.Intersection(piece, plan.RoiRegion, out clipped);
                                piece.Dispose();
                                piece = clipped;
                                clipped = null;
                            }
                            if (plan != null && plan.MaskRegion != null && GrayHillInputPlanner.HasRegion(plan.MaskRegion))
                            {
                                HOperatorSet.Difference(piece, plan.MaskRegion, out diff);
                                piece.Dispose();
                                piece = diff;
                                diff = null;
                            }
                            if (!GrayHillInputPlanner.HasRegion(piece)) continue;
                            HOperatorSet.Union2(region, piece, out merged);
                            region.Dispose();
                            region = merged;
                            merged = null;
                        }
                        finally
                        {
                            piece?.Dispose();
                            merged?.Dispose();
                            clipped?.Dispose();
                            diff?.Dispose();
                        }
                    }
                }
                if (plan != null && plan.HasRotatedRoi && plan.RoiRegion != null)
                {
                    HObject clipped = null;
                    HOperatorSet.Intersection(region, plan.RoiRegion, out clipped);
                    region.Dispose();
                    region = clipped;
                }
                if (!GrayHillInputPlanner.HasRegion(region))
                {
                    region.Dispose();
                    return null;
                }
                return region;
            }
            catch
            {
                region?.Dispose();
                throw;
            }
        }

        private static bool IncludeCell(GrayHillDefectResult hill, GraySurfaceData data, float[,] heights,
            bool[] regionIsLight, int gy, int gx, int polarity, HashSet<int> allowedLabels)
        {
            if (hill.Labels.GetLength(1) <= gx) return false;
            int label = hill.Labels[gy, gx];
            if (label <= 0 || (data.Masked != null && data.Masked[gy, gx])) return false;
            if (allowedLabels != null && !allowedLabels.Contains(label)) return false;
            if (polarity == 0) return true;
            float signedHeight = heights == null ? 0 : heights[gy, gx];
            bool isLight = regionIsLight != null && label < regionIsLight.Length
                ? GetCellIsLight(signedHeight, regionIsLight[label])
                : signedHeight >= 0;
            return polarity > 0 ? isLight : !isLight;
        }

        /// <summary>
        /// 按最小面积筛选优化后的候选区域。
        /// 统一二维区域按网格 cell 像素面积求和（跳过屏蔽 cell，旋转 ROI 按未裁剪近似）；
        /// 剖面通道区域按外接矩形面积近似（忽略 mask/ROI 裁剪）。
        /// </summary>
        private static void FilterRefinedRegionsByMinArea(GraySurfaceData data, GrayHillDefectResult hill,
            List<GrayRefinedDefectRegion> refinedRegions, double minAreaPx)
        {
            if (refinedRegions == null || refinedRegions.Count == 0 || minAreaPx <= 0) return;
            Dictionary<int, double> labelAreaPx = ComputeHillLabelAreaPx(data, hill);
            refinedRegions.RemoveAll(rr =>
            {
                if (rr == null) return true;
                double areaPx;
                if (rr.HillLabel > 0)
                {
                    if (!labelAreaPx.TryGetValue(rr.HillLabel, out areaPx)) areaPx = 0;
                }
                else
                {
                    double rows = Math.Max(0, rr.Row2 - rr.Row1 + 1);
                    double cols = Math.Max(0, rr.Col2 - rr.Col1 + 1);
                    areaPx = rows * cols;
                }
                return areaPx < minAreaPx;
            });
        }

        /// <summary>按网格 cell 归属统计每个山丘 label 的像素面积，映射与 AppendCandidates 保持一致。</summary>
        private static Dictionary<int, double> ComputeHillLabelAreaPx(GraySurfaceData data, GrayHillDefectResult hill)
        {
            Dictionary<int, double> map = new Dictionary<int, double>();
            if (data == null || hill == null || hill.Labels == null) return map;
            int gridWidth = data.GridWidth;
            int gridHeight = data.GridHeight;
            int sourceWidth = data.SourceWidth;
            int sourceHeight = data.SourceHeight;
            if (gridWidth <= 0 || gridHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0) return map;

            int[] rowStart = new int[gridHeight];
            int[] rowEnd = new int[gridHeight];
            int[] colStart = new int[gridWidth];
            int[] colEnd = new int[gridWidth];
            for (int gy = 0; gy < gridHeight; gy++)
            {
                rowStart[gy] = (int)((long)gy * sourceHeight / gridHeight);
                int end = (int)((long)(gy + 1) * sourceHeight / gridHeight) - 1;
                if (end < rowStart[gy]) end = rowStart[gy];
                if (end >= sourceHeight) end = sourceHeight - 1;
                rowEnd[gy] = end;
            }
            for (int gx = 0; gx < gridWidth; gx++)
            {
                colStart[gx] = (int)((long)gx * sourceWidth / gridWidth);
                int end = (int)((long)(gx + 1) * sourceWidth / gridWidth) - 1;
                if (end < colStart[gx]) end = colStart[gx];
                if (end >= sourceWidth) end = sourceWidth - 1;
                colEnd[gx] = end;
            }

            int hillRegionCount = hill.Regions == null ? 0 : hill.Regions.Count;
            for (int gy = 0; gy < gridHeight; gy++)
            {
                if (hill.Labels.GetLength(0) <= gy) continue;
                int rowHeight = rowEnd[gy] - rowStart[gy] + 1;
                for (int gx = 0; gx < gridWidth; gx++)
                {
                    if (hill.Labels.GetLength(1) <= gx) continue;
                    int label = hill.Labels[gy, gx];
                    if (label <= 0 || label > hillRegionCount) continue;
                    if (data.Masked != null && data.Masked[gy, gx]) continue;
                    double cellArea = (double)rowHeight * (colEnd[gx] - colStart[gx] + 1);
                    map.TryGetValue(label, out double current);
                    map[label] = current + cellArea;
                }
            }
            return map;
        }

        private static void WriteBaseFeatures(
            DefectCandidate candidate,
            double areaMm,
            double areaPx,
            double length,
            double shortSide,
            double height,
            double width,
            double heightPx,
            double widthPx,
            double row,
            double col,
            string polarity)
        {
            candidate.Features.Set("area", areaMm);
            candidate.Features.Set("area_px", areaPx);
            candidate.Features.Set("length", length);
            candidate.Features.Set("width", shortSide);
            candidate.Features.Set("height", height);
            candidate.Features.Set("width_px", widthPx);
            candidate.Features.Set("height_px", heightPx);
            candidate.Features.Set("row", row);
            candidate.Features.Set("column", col);
            candidate.Features.Set("polarity_id", polarity == "亮缺陷" ? 1 : -1);
            candidate.Features.Set("bbox_width", width);
        }

        private static HObject AppendOutputRegion(HObject target, HObject source)
        {
            if (!GrayHillInputPlanner.HasRegion(source)) return target;
            if (target == null || !target.IsInitialized())
                return source.CopyObj(1, -1);
            HObject merged = null;
            try
            {
                HOperatorSet.Union2(target, source, out merged);
                target.Dispose();
                HObject result = merged;
                merged = null;
                return result;
            }
            finally
            {
                merged?.Dispose();
            }
        }

        private static HObject CopyHObject(HObject source)
        {
            if (source == null || !source.IsInitialized()) return null;
            return source.CopyObj(1, -1);
        }

    }
}
