using Frame_Core.pluginParams;
using FrameCommunity.公共类;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 三维山丘检测的 ROI/屏蔽输入规划结果。
    /// CropRoi 为当前图像坐标系下的矩形检测范围；MaskRects 为传给算法的矩形屏蔽掩码；
    /// 存在旋转角时 UsePixelValidityMask=true，ROI/屏蔽边界通过逐像素无效值表达，
    /// 避免把旋转区域退化为外接矩形污染统计。
    /// </summary>
    public sealed class GrayHillInputPlan : IDisposable
    {
        public CoatRoiParam CropRoi { get; set; }
        public List<RoiRect> MaskRects { get; set; } = new List<RoiRect>();
        public HObject RoiRegion { get; set; }
        public HObject MaskRegion { get; set; }
        /// <summary>检测 ROI 是否存在旋转角度，用于候选区域按有效 ROI 再裁剪。</summary>
        public bool HasRotatedRoi { get; set; }
        /// <summary>是否使用逐像素有效性掩码处理旋转后的 ROI/屏蔽 ROI。</summary>
        public bool UsePixelValidityMask { get; set; }

        public void Dispose()
        {
            RoiRegion?.Dispose();
            RoiRegion = null;
            MaskRegion?.Dispose();
            MaskRegion = null;
        }
    }

    /// <summary>
    /// 统一生成检测与三维显示共用的有效 ROI/屏蔽输入。
    /// 位置跟随沿用 DefectRoiFollowTransformer 原实现：ROI 与屏蔽 ROI 变换到当前图坐标，
    /// 无旋转时直接使用矩形裁剪/矩形掩码；有旋转时以变换后的 ROI/屏蔽区域生成逐像素有效性掩码。
    /// </summary>
    public static class GrayHillInputPlanner
    {
        public static bool TryBuild(HObject image, DefectDetectRequest request,
            out GrayHillInputPlan plan, out string error)
        {
            plan = null;
            error = "";
            if (request == null)
            {
                error = "检测请求为空";
                return false;
            }
            if (!HasObject(image))
            {
                error = "当前无图像";
                return false;
            }
            HObject imageRegion = null;
            HObject maskUnion = null;
            GrayHillInputPlan result = null;
            try
            {
                HOperatorSet.GetImageSize(image, out HTuple widthTuple, out HTuple heightTuple);
                int imageWidth = widthTuple.I;
                int imageHeight = heightTuple.I;
                if (imageWidth <= 0 || imageHeight <= 0)
                {
                    error = "图像尺寸无效";
                    return false;
                }
                HOperatorSet.GenRectangle1(out imageRegion, 0, 0, imageHeight - 1, imageWidth - 1);

                result = new GrayHillInputPlan();
                DefectRoiFollowTransformer transformer = new DefectRoiFollowTransformer(request);
                bool useLocalRoi = request.DetectMode == DetectRangeMode.LocalRoi
                    && request.EnableLocalRoi && request.LocalRoi != null;
                bool hasRotation = request.EnablePositionFollow
                    && Math.Abs(request.CurrentAngle - request.BaseAngle) > 1e-9;
                result.UsePixelValidityMask = hasRotation;

                double cropRow1 = 0;
                double cropCol1 = 0;
                double cropRow2 = imageHeight - 1;
                double cropCol2 = imageWidth - 1;

                if (useLocalRoi)
                {
                    CoatRoiParam transformed = transformer.TransformRoi(request.LocalRoi);
                    HObject rawRoi = null;
                    HObject clippedRoi = null;
                    try
                    {
                        transformer.CreateRegion(transformed, out rawRoi);
                        HOperatorSet.Intersection(rawRoi, imageRegion, out clippedRoi);
                        if (!HasRegion(clippedRoi))
                        {
                            error = "检测ROI超出图像范围";
                            result.Dispose();
                            return false;
                        }
                        HOperatorSet.SmallestRectangle1(clippedRoi,
                            out HTuple row1, out HTuple col1, out HTuple row2, out HTuple col2);
                        if (row1.TupleLength() == 0 || col1.TupleLength() == 0
                            || row2.TupleLength() == 0 || col2.TupleLength() == 0)
                        {
                            error = "检测ROI超出图像范围";
                            result.Dispose();
                            return false;
                        }
                        cropRow1 = Math.Max(0, Math.Floor(row1.D));
                        cropCol1 = Math.Max(0, Math.Floor(col1.D));
                        cropRow2 = Math.Min(imageHeight - 1, Math.Ceiling(row2.D));
                        cropCol2 = Math.Min(imageWidth - 1, Math.Ceiling(col2.D));
                        if (cropRow2 < cropRow1 || cropCol2 < cropCol1)
                        {
                            error = "检测ROI超出图像范围";
                            result.Dispose();
                            return false;
                        }
                        result.RoiRegion = clippedRoi.CopyObj(1, -1);
                        clippedRoi = null;
                        result.HasRotatedRoi = hasRotation;
                    }
                    finally
                    {
                        rawRoi?.Dispose();
                        clippedRoi?.Dispose();
                    }
                }

                result.CropRoi = new CoatRoiParam
                {
                    Row1 = cropRow1,
                    Col1 = cropCol1,
                    Row2 = cropRow2,
                    Col2 = cropCol2,
                    Enabled = true
                };

                if (request.EnableMaskRoi && request.MaskRois != null)
                {
                    foreach (CoatRoiParam maskRoi in request.MaskRois)
                    {
                        if (maskRoi == null || !maskRoi.Enabled) continue;
                        HObject rawMask = null;
                        HObject clippedMask = null;
                        try
                        {
                            transformer.CreateRegion(maskRoi, out rawMask);
                            HOperatorSet.Intersection(rawMask, imageRegion, out clippedMask);
                            if (!HasRegion(clippedMask)) continue;
                            if (!result.UsePixelValidityMask)
                            {
                                HOperatorSet.SmallestRectangle1(clippedMask,
                                    out HTuple row1, out HTuple col1, out HTuple row2, out HTuple col2);
                                if (row1.TupleLength() > 0 && col1.TupleLength() > 0
                                    && row2.TupleLength() > 0 && col2.TupleLength() > 0)
                                {
                                    double r1 = Math.Max(0, Math.Floor(row1.D));
                                    double c1 = Math.Max(0, Math.Floor(col1.D));
                                    double r2 = Math.Min(imageHeight - 1, Math.Ceiling(row2.D));
                                    double c2 = Math.Min(imageWidth - 1, Math.Ceiling(col2.D));
                                    if (r2 >= r1 && c2 >= c1)
                                        result.MaskRects.Add(new RoiRect(r1, c1, r2, c2));
                                }
                            }

                            if (maskUnion == null)
                            {
                                maskUnion = clippedMask.CopyObj(1, -1);
                            }
                            else
                            {
                                HOperatorSet.Union2(maskUnion, clippedMask, out HObject merged);
                                maskUnion.Dispose();
                                maskUnion = merged;
                            }
                        }
                        finally
                        {
                            rawMask?.Dispose();
                            clippedMask?.Dispose();
                        }
                    }
                    if (maskUnion != null)
                    {
                        result.MaskRegion = maskUnion;
                        maskUnion = null;
                    }
                }

                plan = result;
                return true;
            }
            catch (Exception ex)
            {
                error = "生成检测区域失败：" + ex.Message;
                maskUnion?.Dispose();
                result?.Dispose();
                plan?.Dispose();
                plan = null;
                return false;
            }
            finally
            {
                imageRegion?.Dispose();
            }
        }

        /// <summary>
        /// 在存在旋转位置跟随时，把 ROI 外或屏蔽 ROI 内的像素写成 NaN，
        /// 让三维算法按工作块无效处理，从而保持旋转 ROI/屏蔽的真实边界语义。
        /// 无旋转或未启用像素掩码时原样返回 source。
        /// </summary>
        public static GrayRoiSource ApplyPixelValidityMask(GrayRoiSource source,
            DefectDetectRequest request, GrayHillInputPlan plan)
        {
            if (source == null || request == null || plan == null || !plan.UsePixelValidityMask)
                return source;
            int width = source.Width;
            int height = source.Height;
            if (width <= 0 || height <= 0) return source;
            // 零拷贝指针视图无法原地写 NaN，先拷成托管数组再走原掩码逻辑
            if (source.GrayBytes == null && source.Gray == null && source.HasNativePointer)
                source = source.MaterializeCopy();
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            if (!hasBytes && !hasFloats) return source;

            bool useLocalRoi = request.DetectMode == DetectRangeMode.LocalRoi
                && request.EnableLocalRoi && request.LocalRoi != null;
            double roiRow1 = 0, roiRow2 = 0, roiCol1 = 0, roiCol2 = 0;
            if (useLocalRoi)
            {
                roiRow1 = Math.Min(request.LocalRoi.Row1, request.LocalRoi.Row2);
                roiRow2 = Math.Max(request.LocalRoi.Row1, request.LocalRoi.Row2);
                roiCol1 = Math.Min(request.LocalRoi.Col1, request.LocalRoi.Col2);
                roiCol2 = Math.Max(request.LocalRoi.Col1, request.LocalRoi.Col2);
            }

            List<double[]> masks = new List<double[]>();
            if (request.EnableMaskRoi && request.MaskRois != null)
            {
                foreach (CoatRoiParam mask in request.MaskRois)
                {
                    if (mask == null || !mask.Enabled) continue;
                    masks.Add(new[]
                    {
                        Math.Min(mask.Row1, mask.Row2), Math.Min(mask.Col1, mask.Col2),
                        Math.Max(mask.Row1, mask.Row2), Math.Max(mask.Col1, mask.Col2)
                    });
                }
            }
            if (!useLocalRoi && masks.Count == 0) return source;

            float[] values = new float[pixelCount];
            for (int i = 0; i < pixelCount; i++)
                values[i] = hasBytes ? source.GrayBytes[i] : source.Gray[i];

            double angleRad = (request.CurrentAngle - request.BaseAngle) * Math.PI / 180.0;
            double cos = Math.Cos(angleRad);
            double sin = Math.Sin(angleRad);
            for (int y = 0; y < height; y++)
            {
                double row = source.Row0 + y;
                int rowOffset = y * width;
                for (int x = 0; x < width; x++)
                {
                    double col = source.Col0 + x;
                    double dRow = row - request.CurrentRow;
                    double dCol = col - request.CurrentCol;
                    double baseRowValue = request.BaseRow + dRow * cos + dCol * sin;
                    double baseColValue = request.BaseCol - dRow * sin + dCol * cos;
                    long baseRow = (long)Math.Round(baseRowValue, MidpointRounding.AwayFromZero);
                    long baseCol = (long)Math.Round(baseColValue, MidpointRounding.AwayFromZero);
                    bool invalid = false;
                    if (useLocalRoi)
                    {
                        if (baseRow < roiRow1 || baseRow > roiRow2 || baseCol < roiCol1 || baseCol > roiCol2)
                            invalid = true;
                    }
                    if (!invalid)
                    {
                        for (int m = 0; m < masks.Count; m++)
                        {
                            double[] rect = masks[m];
                            if (baseRow >= rect[0] && baseRow <= rect[2] && baseCol >= rect[1] && baseCol <= rect[3])
                            {
                                invalid = true;
                                break;
                            }
                        }
                    }
                    if (invalid)
                        values[rowOffset + x] = float.NaN;
                }
            }

            return new GrayRoiSource
            {
                Row0 = source.Row0,
                Col0 = source.Col0,
                Width = width,
                Height = height,
                Gray = values,
                GrayBytes = null
            };
        }

        public static bool HasObject(HObject obj)
        {
            if (obj == null || !obj.IsInitialized()) return false;
            try
            {
                HOperatorSet.CountObj(obj, out HTuple count);
                return count.I > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>判断 Region 是否真实非空；HALCON 空 Region 的 CountObj 仍为 1，必须按面积判断。</summary>
        public static bool HasRegion(HObject region)
        {
            if (!HasObject(region)) return false;
            try
            {
                HOperatorSet.AreaCenter(region, out HTuple area, out HTuple _, out HTuple __);
                if (area.TupleLength() == 0) return false;
                return area.TupleSum().D > 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
