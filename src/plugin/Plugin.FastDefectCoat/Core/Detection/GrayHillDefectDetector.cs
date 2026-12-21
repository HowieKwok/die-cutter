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
                result.PreprocessImage = gray.CopyObj(1, -1);
                result.RoiRegion = CopyHObject(plan.RoiRegion);
                result.MaskRoiRegion = CopyHObject(plan.MaskRegion);

                int gridSize = GrayHillDetectionParams.NormalizeGridSize(request.HillGridSize);
                GrayHillDefectOptions hillOptions = GrayHillDetectionParams.BuildOptions(
                    request.HillStandardThreshold);
                result.PreprocessInfo = string.Format(
                    "三维检测：网格={0}，标准阈值={1:F3}",
                    gridSize, hillOptions.StandardThreshold);

                // 热路径优先零拷贝读取 HALCON 原图 ROI 指针；非 byte/非单通道等再回退裁剪拷贝
                if (!HalconRoiGrayExtractor.TryExtractView(gray, plan.CropRoi, out GrayRoiSource source, out string extractError)
                    && !HalconRoiGrayExtractor.TryExtract(gray, plan.CropRoi, out source, out extractError))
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
                    request.UseNoiseThresholdScale);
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
                    GrayAnomalyEnhancer.DefaultRoiNoiseSigma));

                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(
                    data, hillOptions, System.Threading.CancellationToken.None);
                GrayDefectRefineOptions refineOptions = new GrayDefectRefineOptions
                {
                    WeakSpotPeakThreshold = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                        request.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold),
                    HillStandardThreshold = hillOptions.StandardThreshold,
                    RoiBrightnessGray = effectiveBrightness,
                    ThresholdScale = thresholdScale,
                    EnableWeakExtremumValidation = true
                };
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
                    ? string.Format("{0:F2}（关闭弱斑）", refineOptions.WeakSpotPeakThreshold)
                    : string.Format("{0:F2}", refineOptions.WeakSpotPeakThreshold);
                result.PreprocessInfo = string.Format(
                    "三维检测：网格={0}，标准阈值={1:F3}，自适应低阈值={2:F3}，弱斑峰值阈值={3}",
                    gridSize, hillOptions.StandardThreshold, autoLow, weakSpotText);
                result.CandidateCount = regionCount;
                result.DebugLogs.Add(string.Format(
                    "三维检测：ROI=({0},{1})-({2},{3})，网格={4}x{5}，候选区域={6}（山丘保留{7}+优化补充{8}）",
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
                gray?.Dispose();
                plan?.Dispose();
            }
        }

        /// <summary>
        /// 将山丘缺陷网格区域转换为候选缺陷。坐标映射与网格边界映射保持一致。
        /// </summary>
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
            int gridWidth = data.GridWidth;
            int gridHeight = data.GridHeight;
            int sourceWidth = data.SourceWidth;
            int sourceHeight = data.SourceHeight;
            if (gridWidth <= 0 || gridHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0) return;
            if (refinedRegions == null || refinedRegions.Count == 0) return;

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

            int hillRegionCount = hill == null || hill.Regions == null ? 0 : hill.Regions.Count;
            float[,] heights = data.DetectHeights ?? data.Heights;
            bool[] regionIsLight = ComputeRegionIsLight(data, hill);
            Dictionary<int, List<CellRun>> darkRuns = new Dictionary<int, List<CellRun>>();
            Dictionary<int, List<CellRun>> lightRuns = new Dictionary<int, List<CellRun>>();
            if (hill != null && hill.Labels != null)
            {
                for (int gy = 0; gy < gridHeight; gy++)
                {
                    int gx = 0;
                    while (gx < gridWidth)
                    {
                        if (hill.Labels.GetLength(0) <= gy || hill.Labels.GetLength(1) <= gx)
                        {
                            gx++;
                            continue;
                        }
                        int label = hill.Labels[gy, gx];
                        if (label <= 0 || label > hillRegionCount || (data.Masked != null && data.Masked[gy, gx]))
                        {
                            gx++;
                            continue;
                        }
                        int startGx = gx;
                        while (gx < gridWidth && hill.Labels[gy, gx] == label
                            && !(data.Masked != null && data.Masked[gy, gx]))
                        {
                            gx++;
                        }
                        int gx2 = startGx;
                        while (gx2 < gx)
                        {
                            float signedHeight = heights == null ? 0 : heights[gy, gx2];
                            bool isLight = GetCellIsLight(signedHeight, regionIsLight[label]);
                            int signStart = gx2;
                            while (gx2 < gx && GetCellIsLight(heights == null ? 0 : heights[gy, gx2], regionIsLight[label]) == isLight)
                                gx2++;
                            CellRun run = new CellRun
                            {
                                Row1 = data.SourceRow0 + rowStart[gy],
                                Col1 = data.SourceCol0 + colStart[signStart],
                                Row2 = data.SourceRow0 + rowEnd[gy],
                                Col2 = data.SourceCol0 + colEnd[gx2 - 1]
                            };
                            AddRun(isLight ? lightRuns : darkRuns, label, run);
                        }
                    }
                }
            }

            foreach (GrayRefinedDefectRegion rr in refinedRegions)
            {
                if (rr == null) continue;
                HObject region = null;
                HObject darkRegion = null;
                HObject lightRegion = null;
                try
                {
                    int hillLabel = rr.HillLabel;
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
                    if (!GrayHillInputPlanner.HasRegion(region)) continue;
                    if (hillLabel > 0)
                    {
                        // 山丘极性拆分仍沿用网格单元极性（亮/暗子区域与真实轮廓求交对齐）
                        darkRegion = BuildRegion(darkRuns, hillLabel);
                        lightRegion = BuildRegion(lightRuns, hillLabel);
                        ClipRegionInPlace(ref darkRegion, region);
                        ClipRegionInPlace(ref lightRegion, region);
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
                    HOperatorSet.SmallestRectangle1(region, out HTuple row1, out HTuple col1, out HTuple row2, out HTuple col2);
                    if (row1.TupleLength() == 0 || col1.TupleLength() == 0
                        || row2.TupleLength() == 0 || col2.TupleLength() == 0)
                        continue;
                    double widthPx = Math.Max(0, col2.D - col1.D + 1);
                    double heightPx = Math.Max(0, row2.D - row1.D + 1);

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
                    DefectCandidate candidate = new DefectCandidate
                    {
                        Index = result.Candidates.Count + 1,
                        Polarity = polarity,
                        Region = region.CopyObj(1, -1),
                        CropImage = null,
                        DarkRegion = darkRegion == null ? null : darkRegion.CopyObj(1, -1),
                        LightRegion = lightRegion == null ? null : lightRegion.CopyObj(1, -1),
                        InvalidRegion = plan.MaskRegion == null ? null : plan.MaskRegion.CopyObj(1, -1),
                        WidthPx = widthPx,
                        HeightPx = heightPx,
                        PixelToMmH = pixelToMmH,
                        PixelToMmV = pixelToMmV,
                        ReferenceGray = DefaultReferenceGray
                    };
                    WriteBaseFeatures(candidate, areaMm, areaPx, length, shortSide, height, width,
                        heightPx, widthPx, row, col, polarity);
                    // 三维统计与候选来源写入候选特征袋，供 Fast 规则特征提取
                    candidate.Features.Set("peak_height", rr.PeakHeight);
                    candidate.Features.Set("signed_peak", rr.SignedPeak);
                    candidate.Features.Set("hill_cells", rr.HillCells);
                    candidate.Features.Set("weak_spot", rr.Source == GrayRefinedRegionSource.WeakBlob ? 1 : 0);
                    candidate.Features.Set("region_source", (double)(int)rr.Source);
                    candidate.Features.Set("score", rr.Score);
                    result.Candidates.Add(candidate);
                    result.ResultRegion = AppendOutputRegion(result.ResultRegion, candidate.Region);
                    result.DarkRegion = AppendOutputRegion(result.DarkRegion, candidate.DarkRegion);
                    result.LightRegion = AppendOutputRegion(result.LightRegion, candidate.LightRegion);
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

        private static bool GetCellIsLight(float signedHeight, bool regionIsLight)
        {
            if (signedHeight > 1e-9f) return true;
            if (signedHeight < -1e-9f) return false;
            return regionIsLight;
        }

        private static void AddRun(Dictionary<int, List<CellRun>> map, int id, CellRun run)
        {
            if (!map.TryGetValue(id, out List<CellRun> list))
            {
                list = new List<CellRun>();
                map[id] = list;
            }
            list.Add(run);
        }

        private static HObject BuildRegion(Dictionary<int, List<CellRun>> runs, int id)
        {
            HObject region = null;
            if (!runs.TryGetValue(id, out List<CellRun> list) || list.Count == 0)
            {
                HOperatorSet.GenEmptyRegion(out region);
                return region;
            }
            // 同一网格行块的列区间合并后按行展开成游程，一次 gen_region_runs 构造整个区域
            SortedDictionary<int, List<int[]>> rowGroups = new SortedDictionary<int, List<int[]>>();
            foreach (CellRun run in list)
            {
                int r1 = (int)Math.Round(run.Row1);
                int r2 = (int)Math.Round(run.Row2);
                int c1 = (int)Math.Round(run.Col1);
                int c2 = (int)Math.Round(run.Col2);
                if (r2 < r1 || c2 < c1) continue;
                if (!rowGroups.TryGetValue(r1, out List<int[]> segs))
                {
                    segs = new List<int[]>();
                    rowGroups[r1] = segs;
                }
                segs.Add(new[] { r2, c1, c2 });
            }
            int totalRows = 0;
            foreach (KeyValuePair<int, List<int[]>> kv in rowGroups)
            {
                List<int[]> segs = kv.Value;
                segs.Sort((a, b) => a[1].CompareTo(b[1]));
                int m = 0;
                for (int i = 0; i < segs.Count; i++)
                {
                    if (m > 0 && segs[i][1] <= segs[m - 1][2] + 1)
                    {
                        if (segs[i][2] > segs[m - 1][2]) segs[m - 1][2] = segs[i][2];
                        if (segs[i][0] > segs[m - 1][0]) segs[m - 1][0] = segs[i][0];
                    }
                    else
                    {
                        segs[m++] = segs[i];
                    }
                }
                for (int i = 0; i < m; i++)
                    totalRows += segs[i][0] - kv.Key + 1;
            }
            if (totalRows <= 0)
            {
                HOperatorSet.GenEmptyRegion(out region);
                return region;
            }
            int[] rows = new int[totalRows];
            int[] colBegins = new int[totalRows];
            int[] colEnds = new int[totalRows];
            int k = 0;
            foreach (KeyValuePair<int, List<int[]>> kv in rowGroups)
            {
                int r1 = kv.Key;
                foreach (int[] seg in kv.Value)
                {
                    if (seg[1] < 0) continue;
                    for (int r = r1; r <= seg[0]; r++)
                    {
                        rows[k] = r;
                        colBegins[k] = seg[1];
                        colEnds[k] = seg[2];
                        k++;
                    }
                }
            }
            if (k == 0)
            {
                HOperatorSet.GenEmptyRegion(out region);
                return region;
            }
            if (k < totalRows)
            {
                Array.Resize(ref rows, k);
                Array.Resize(ref colBegins, k);
                Array.Resize(ref colEnds, k);
            }
            HOperatorSet.GenRegionRuns(out region, new HTuple(rows), new HTuple(colBegins), new HTuple(colEnds));
            return region;
        }

        /// <summary>
        /// 将合并后的工作尺度候选掩码（WorkMaskRuns）映射为源图坐标 HALCON Region（真实缺陷轮廓，非外接框）。
        /// 工作→源坐标映射与精修阶段一致：s0=w*src/work、s1=(w+1)*src/work-1，并加 ROI 原点。
        /// </summary>
        private static HObject BuildRefinedMaskRegion(GraySurfaceData data, GrayRefinedDefectRegion rr)
        {
            HObject region;
            int workW = data == null ? 0 : data.FeatureWidth;
            int workH = data == null ? 0 : data.FeatureHeight;
            int srcW = data == null ? 0 : data.SourceWidth;
            int srcH = data == null ? 0 : data.SourceHeight;
            MaskRun[] runs = rr == null ? null : rr.WorkMaskRuns;
            if (rr == null)
            {
                HOperatorSet.GenEmptyRegion(out region);
                return region;
            }
            if (runs == null || runs.Length == 0 || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0)
            {
                // 兜底：理论上合并阶段已为每个候选生成并集掩码；无掩码时退回 bbox，避免空候选
                HOperatorSet.GenRectangle1(out region, rr.Row1, rr.Col1, rr.Row2, rr.Col2);
                return region;
            }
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
            while (idx < sorted.Count)
            {
                int wy = sorted[idx].Row;
                int sr0 = originRow + (int)((long)wy * srcH / workH);
                int sr1 = originRow + (int)((long)(wy + 1) * srcH / workH) - 1;
                if (sr0 < originRow) sr0 = originRow;
                if (sr1 > maxRow) sr1 = maxRow;
                if (sr1 < sr0) sr1 = sr0;
                workSegs.Clear();
                while (idx < sorted.Count && sorted[idx].Row == wy)
                {
                    int c1 = sorted[idx].Col1;
                    int c2 = sorted[idx].Col2;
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
        /// 将满足条件的山丘缺陷单元合并为一个输出区域。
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
        /// 山丘区域按网格 cell 像素面积求和（跳过屏蔽 cell，旋转 ROI 按未裁剪近似）；
        /// 弱斑补充区域按外接矩形面积近似（忽略 mask/ROI 裁剪）。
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

        private struct CellRun
        {
            public double Row1;
            public double Col1;
            public double Row2;
            public double Col2;
        }
    }
}
