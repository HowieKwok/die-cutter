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
    /// 候选缺陷保留 HALCON Region/小图/基础特征，后续仍交给 DefectFeatureExtractor 与特征值规则分类。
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

                if (!HalconRoiGrayExtractor.TryExtract(gray, plan.CropRoi, out GrayRoiSource source, out string extractError))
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
                    request.RoiBrightnessGray);
                if (data == null || data.IsEmpty)
                {
                    result.Success = true;
                    result.Message = "未检测到缺陷";
                    result.DebugLogs.Add("三维检测：ROI 无有效像素或全部被屏蔽。");
                    return result;
                }

                GrayHillDefectResult hill = GrayHillDefectAnalyzer.Detect(
                    data, hillOptions, System.Threading.CancellationToken.None);
                double autoLow = hill == null ? 0 : hill.AdaptiveLowThreshold;
                result.PreprocessInfo = string.Format(
                    "三维检测：网格={0}，标准阈值={1:F3}，自适应低阈值={2:F3}",
                    gridSize, hillOptions.StandardThreshold, autoLow);
                int regionCount = hill == null || hill.Regions == null ? 0 : hill.Regions.Count;
                result.CandidateCount = regionCount;
                result.DebugLogs.Add(string.Format(
                    "三维检测：ROI=({0},{1})-({2},{3})，网格={4}x{5}，候选区域={6}",
                    data.SourceRow0, data.SourceCol0,
                    data.SourceRow0 + data.SourceHeight - 1,
                    data.SourceCol0 + data.SourceWidth - 1,
                    data.GridWidth, data.GridHeight, regionCount));

                if (request.EnableCandidateCountLimit && request.MaxCandidateCount > 0 && regionCount > request.MaxCandidateCount)
                {
                    result.IsCandidateCountOverflow = true;
                    result.OverflowClassName = request.OverflowClassName;
                    result.OverflowCandidateCount = regionCount;
                    result.OverflowCandidateLimit = request.MaxCandidateCount;
                    bool[] regionIsLight = ComputeRegionIsLight(data, hill);
                    HObject overflow = BuildPolarityUnion(data, hill, plan, regionIsLight, 0);
                    if (overflow == null)
                    {
                        result.Success = false;
                        result.Message = "候选数量超限，合并区域生成失败";
                        result.DebugLogs.Add(result.Message);
                        return result;
                    }
                    result.OverflowRegion = overflow;
                    result.ResultRegion = overflow.CopyObj(1, -1);
                    result.DarkRegion = BuildPolarityUnion(data, hill, plan, regionIsLight, -1);
                    result.LightRegion = BuildPolarityUnion(data, hill, plan, regionIsLight, 1);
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

                AppendCandidates(result, data, hill, gray, plan, pixelToMmH, pixelToMmV);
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

            int regionCount = hill.Regions.Count;
            float[,] heights = data.DetectHeights ?? data.Heights;
            bool[] regionIsLight = ComputeRegionIsLight(data, hill);
            Dictionary<int, List<CellRun>> regionRuns = new Dictionary<int, List<CellRun>>();
            Dictionary<int, List<CellRun>> darkRuns = new Dictionary<int, List<CellRun>>();
            Dictionary<int, List<CellRun>> lightRuns = new Dictionary<int, List<CellRun>>();
            for (int gy = 0; gy < gridHeight; gy++)
            {
                int gx = 0;
                while (gx < gridWidth)
                {
                    if (hill.Labels == null || hill.Labels.GetLength(0) <= gy || hill.Labels.GetLength(1) <= gx)
                    {
                        gx++;
                        continue;
                    }
                    int label = hill.Labels[gy, gx];
                    if (label <= 0 || label > regionCount || (data.Masked != null && data.Masked[gy, gx]))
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
                    AddRun(regionRuns, label, new CellRun
                    {
                        Row1 = data.SourceRow0 + rowStart[gy],
                        Col1 = data.SourceCol0 + colStart[startGx],
                        Row2 = data.SourceRow0 + rowEnd[gy],
                        Col2 = data.SourceCol0 + colEnd[gx - 1]
                    });

                    // 暗/亮区域按候选网格单元的带符号高度拆分，供分类特征计算使用。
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

            for (int id = 1; id <= regionCount; id++)
            {
                GrayHillDefectRegion regionMeta = hill.Regions[id - 1];
                if (regionMeta == null) continue;
                HObject region = BuildRegion(regionRuns, id);
                HObject darkRegion = BuildRegion(darkRuns, id);
                HObject lightRegion = BuildRegion(lightRuns, id);
                HObject clippedReverse = null;
                HObject crop = null;
                try
                {
                    if (plan.HasRotatedRoi && plan.RoiRegion != null && GrayHillInputPlanner.HasRegion(region))
                    {
                        HOperatorSet.Intersection(region, plan.RoiRegion, out clippedReverse);
                        region.Dispose();
                        region = clippedReverse;
                        clippedReverse = null;
                    }
                    if (!GrayHillInputPlanner.HasRegion(region)) continue;

                    if (plan.RoiRegion != null && plan.HasRotatedRoi)
                    {
                        ClipRegionInPlace(ref darkRegion, region);
                        ClipRegionInPlace(ref lightRegion, region);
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
                    HOperatorSet.Intensity(region, gray, out HTuple meanTuple, out HTuple _);
                    double meanGray = meanTuple.TupleLength() == 0 ? 0 : meanTuple.D;

                    double signedPeak = 0;
                    if (heights != null && regionMeta.PeakRow >= 0 && regionMeta.PeakRow < gridHeight
                        && regionMeta.PeakCol >= 0 && regionMeta.PeakCol < gridWidth)
                        signedPeak = heights[regionMeta.PeakRow, regionMeta.PeakCol];
                    if (Math.Abs(signedPeak) < 1e-9)
                        signedPeak = regionIsLight[id] ? 1 : -1;
                    bool isBright = signedPeak >= 0;
                    string polarity = isBright ? "亮缺陷" : "暗缺陷";

                    double width = widthPx * pixelToMmH;
                    double height = heightPx * pixelToMmV;
                    double areaMm = areaPx * pixelToMmH * pixelToMmV;
                    double length = Math.Max(width, height);
                    double shortSide = Math.Min(width, height);

                    HOperatorSet.CropRectangle2(gray, out crop, row, col, 0,
                        (widthPx + 20) / 2, (heightPx + 20) / 2, "true", "constant");

                    DefectCandidate candidate = new DefectCandidate
                    {
                        Index = result.Candidates.Count + 1,
                        Polarity = polarity,
                        Region = region.CopyObj(1, -1),
                        CropImage = crop.CopyObj(1, -1),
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
                        heightPx, widthPx, meanGray, row, col, polarity);
                    result.Candidates.Add(candidate);
                    result.ResultRegion = AppendOutputRegion(result.ResultRegion, candidate.Region);
                    result.DarkRegion = AppendOutputRegion(result.DarkRegion, candidate.DarkRegion);
                    result.LightRegion = AppendOutputRegion(result.LightRegion, candidate.LightRegion);
                    result.DebugLogs.Add(string.Format(
                        "候选#{0}：{1} Area={2:F2}px² L={3:F2} W={4:F2} PeakH={5:F3} Row={6:F2} Col={7:F2}",
                        candidate.Index, polarity, areaPx, length, shortSide, regionMeta.PeakHeight, row, col));
                }
                finally
                {
                    region?.Dispose();
                    darkRegion?.Dispose();
                    lightRegion?.Dispose();
                    clippedReverse?.Dispose();
                    crop?.Dispose();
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
            HOperatorSet.GenEmptyObj(out region);
            foreach (CellRun run in list)
            {
                HObject piece = null;
                HObject merged = null;
                try
                {
                    HOperatorSet.GenRectangle1(out piece, run.Row1, run.Col1, run.Row2, run.Col2);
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
            GrayHillInputPlan plan, bool[] regionIsLight, int polarity)
        {
            if (data == null || hill == null || hill.Labels == null) return null;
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
                for (int gy = 0; gy < gridHeight; gy++)
                {
                    if (hill.Labels.GetLength(0) <= gy) break;
                    int gx = 0;
                    while (gx < gridWidth)
                    {
                        if (!IncludeCell(hill, data, heights, regionIsLight, gy, gx, polarity))
                        {
                            gx++;
                            continue;
                        }
                        int startGx = gx;
                        while (gx < gridWidth && IncludeCell(hill, data, heights, regionIsLight, gy, gx, polarity))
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
            bool[] regionIsLight, int gy, int gx, int polarity)
        {
            if (hill.Labels.GetLength(1) <= gx) return false;
            int label = hill.Labels[gy, gx];
            if (label <= 0 || (data.Masked != null && data.Masked[gy, gx])) return false;
            if (polarity == 0) return true;
            float signedHeight = heights == null ? 0 : heights[gy, gx];
            bool isLight = regionIsLight != null && label < regionIsLight.Length
                ? GetCellIsLight(signedHeight, regionIsLight[label])
                : signedHeight >= 0;
            return polarity > 0 ? isLight : !isLight;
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
            double meanGray,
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
            candidate.Features.Set("mean_gray", meanGray);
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
