using HalconDotNet;
using Plugin.EdgeDamage.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Plugin.EdgeDamage.Core
{
    public interface IEdgeDamageEngine
    {
        EdgeDamageResult Run(HObject image, EdgeDamageParams parameters);
        EdgeDamageResult Run(HObject image, EdgeDamageParams parameters, bool renderResultImage);
    }

    /// <summary>
    /// 边缘破损检测引擎：
    /// 1. 每个启用的旋转矩形 ROI 沿长轴布置一维剖面，在灰度缓冲上直接投影采样、高斯求导和阈值抓边；
    /// 2. 按采样间隔抽稀后迭代拟合基准直线（剔除超过 FitMaxDistance 的离群点）；
    /// 3. 边缘点到基准直线的垂距不在 [MinPointDistance, MaxPointDistance] 内的判为破损点；
    /// 4. 输出结果图（可选）、拟合线、边缘点与破损点 XLD。
    /// 角度约定：ROI 的 AngleDeg 与 ViewROI 的 ROIRectangle2 一致，传给 HALCON 时取反。
    /// </summary>
    public sealed class EdgeDamageEngine : IEdgeDamageEngine
    {
        private const double RadToDeg = 180.0 / Math.PI;

        // 灰度像素受托管缓冲，跨帧复用避免每帧分配 MB 级数组触发 LOH GC
        private byte[] pixelBuffer;

        public EdgeDamageResult Run(HObject image, EdgeDamageParams parameters)
        {
            return Run(image, parameters, true);
        }

        public EdgeDamageResult Run(HObject image, EdgeDamageParams parameters, bool renderResultImage)
        {
            EdgeDamageResult result = new EdgeDamageResult();
            Stopwatch watch = Stopwatch.StartNew();
            HObject gray = null;
            bool ownGray = false;
            HObject roiContours = null;
            HObject fitLines = null;
            HObject edgeCross = null;
            HObject brokenCross = null;

            try
            {
                if (image == null || !image.IsInitialized())
                {
                    result.Success = false;
                    result.Message = "输入图像为空";
                    return result;
                }

                parameters = parameters ?? new EdgeDamageParams();
                Normalize(parameters);

                int enabledCount = 0;
                foreach (EdgeDamageRoi roi in parameters.Rois)
                {
                    if (roi != null && roi.Enabled) enabledCount++;
                }
                if (enabledCount == 0) throw new InvalidOperationException("未配置启用的检测 ROI");

                // 单通道 byte 输入直接借用原图，避免整图 CopyObj
                HObject sourceImage = image;
                HOperatorSet.CountChannels(image, out HTuple channels);
                if (channels.I > 1)
                {
                    HOperatorSet.Rgb1ToGray(image, out gray);
                    ownGray = true;
                    sourceImage = gray;
                }

                if (!TryGetBytePointer(sourceImage, out IntPtr pointer, out int pixelWidth, out int pixelHeight))
                {
                    HOperatorSet.ConvertImageType(sourceImage, out HObject converted, "byte");
                    if (ownGray) gray.Dispose();
                    gray = converted;
                    ownGray = true;
                    sourceImage = gray;
                    TryGetBytePointer(sourceImage, out pointer, out pixelWidth, out pixelHeight);
                }

                // 灰度像素拷贝一次到可复用托管缓冲，后续所有 ROI 剖面抓边直接读内存，不再逐剖面调 HALCON
                byte[] pixels = CopyGrayPixels(pointer, pixelWidth, pixelHeight);

                EdgeDamageFollowTransformer transformer = new EdgeDamageFollowTransformer(parameters);
                List<double> allEdgeRows = new List<double>();
                List<double> allEdgeCols = new List<double>();
                List<double> brokenRows = new List<double>();
                List<double> brokenCols = new List<double>();

                foreach (EdgeDamageRoi roi in parameters.Rois)
                {
                    if (roi == null || !roi.Enabled) continue;
                    EdgeDamageRoi actual = transformer.TransformRoi(roi);
                    bool fastSampling = CheckRoiInsideImage(actual, pixelWidth, pixelHeight, roi.Index);

                    double halconPhi = -actual.AngleDeg / RadToDeg;
                    List<Point2D> points = ExtractEdgePoints(pixels, pixelWidth, pixelHeight, actual, parameters, fastSampling);
                    if (points.Count < 3) throw new InvalidOperationException("ROI-" + roi.Index + " 有效边缘点不足，无法拟合基准直线");

                    LineFit fit;
                    List<Point2D> kept = FitBaseLine(points, parameters.FitMaxDistance, out fit);
                    if (kept.Count < 3) throw new InvalidOperationException("ROI-" + roi.Index + " 剔除离群点后剩余边缘点不足");
                    double startRow, startCol, endRow, endCol;
                    GetLineExtent(kept, fit, out startRow, out startCol, out endRow, out endCol);

                    EdgeDamageRoiResult roiResult = new EdgeDamageRoiResult
                    {
                        RoiIndex = roi.Index,
                        EdgePointCount = points.Count,
                        LineStartRow = startRow,
                        LineStartCol = startCol,
                        LineEndRow = endRow,
                        LineEndCol = endCol
                    };

                    foreach (Point2D point in points)
                    {
                        double distance = DistanceToLine(point, fit);
                        allEdgeRows.Add(point.Row);
                        allEdgeCols.Add(point.Col);
                        if (distance < parameters.MinPointDistance || distance > parameters.MaxPointDistance)
                        {
                            result.BrokenPoints.Add(new EdgeDamageBrokenPoint
                            {
                                RoiIndex = roi.Index,
                                Row = point.Row,
                                Col = point.Col,
                                Distance = distance
                            });
                            brokenRows.Add(point.Row);
                            brokenCols.Add(point.Col);
                            roiResult.BrokenCount++;
                        }
                    }
                    result.RoiResults.Add(roiResult);
                    result.EdgePointCount += points.Count;

                    HObject contour;
                    HOperatorSet.GenRectangle2ContourXld(out contour, actual.CenterRow, actual.CenterCol, halconPhi, actual.Length1, actual.Length2);
                    AppendXld(ref roiContours, contour);
                    contour.Dispose();

                    HObject lineXld;
                    HOperatorSet.GenContourPolygonXld(out lineXld, new HTuple(startRow, endRow), new HTuple(startCol, endCol));
                    AppendXld(ref fitLines, lineXld);
                    lineXld.Dispose();
                }

                if (allEdgeRows.Count > 0)
                {
                    HOperatorSet.GenCrossContourXld(out edgeCross, new HTuple(allEdgeRows.ToArray()), new HTuple(allEdgeCols.ToArray()), 2.0, 0.7853981634);
                }
                if (brokenRows.Count > 0)
                {
                    HOperatorSet.GenCrossContourXld(out brokenCross, new HTuple(brokenRows.ToArray()), new HTuple(brokenCols.ToArray()), 8.0, 0.7853981634);
                }

                // 整图三通道合成与绘制耗时随图像尺寸增长，ExecuteObj 关键路径可传 false 跳过，按需由显示侧生成
                if (renderResultImage)
                {
                    result.ResultImage = RenderResultImage(sourceImage, roiContours, fitLines, edgeCross, brokenCross);
                }

                result.RoiContours = roiContours;
                roiContours = null;
                result.FitLines = fitLines;
                fitLines = null;
                result.EdgePointsXld = edgeCross;
                edgeCross = null;
                result.BrokenPointsXld = brokenCross;
                brokenCross = null;

                result.Success = true;
                result.IsOK = result.BrokenPoints.Count == 0;
                result.Message = result.IsOK ? "OK" : "发现 " + result.BrokenPoints.Count + " 个破损点";
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.IsOK = false;
                result.Message = ex.Message;
                result.ResultImage?.Dispose();
                result.ResultImage = null;
                return result;
            }
            finally
            {
                watch.Stop();
                result.ElapsedMs = watch.ElapsedMilliseconds;
                if (ownGray) gray?.Dispose();
                roiContours?.Dispose();
                fitLines?.Dispose();
                edgeCross?.Dispose();
                brokenCross?.Dispose();
            }
        }

        /// <summary>把原图与各 XLD 叠加合成三通道结果图；调用方负责释放返回值。非关键路径使用。</summary>
        public static HObject RenderResultImage(HObject image, HObject roiContours, HObject fitLines, HObject edgeCross, HObject brokenCross)
        {
            if (image == null || !image.IsInitialized()) return null;
            HObject gray = null;
            HObject composed = null;
            HObject painted = null;
            try
            {
                HOperatorSet.CountChannels(image, out HTuple channels);
                if (channels.I > 1) HOperatorSet.Rgb1ToGray(image, out gray);
                else gray = image.CopyObj(1, -1);
                HOperatorSet.Compose3(gray, gray, gray, out composed);
                painted = composed;
                composed = null;
                painted = PaintXld(painted, roiContours, new double[] { 0, 255, 255 });
                painted = PaintXld(painted, fitLines, new double[] { 0, 255, 0 });
                painted = PaintXld(painted, edgeCross, new double[] { 0, 255, 0 });
                painted = PaintXld(painted, brokenCross, new double[] { 255, 0, 0 });
                HObject output = painted;
                painted = null;
                return output;
            }
            finally
            {
                gray?.Dispose();
                composed?.Dispose();
                painted?.Dispose();
            }
        }

        private static void Normalize(EdgeDamageParams p)
        {
            if (p.MeasureSigma < 0.4) p.MeasureSigma = 0.4;
            if (p.MeasureThreshold < 1) p.MeasureThreshold = 1;
            if (p.PointInterval < 1) p.PointInterval = 1;
            if (p.FitMaxDistance <= 0) p.FitMaxDistance = 0.1;
            if (p.MinPointDistance > p.MaxPointDistance)
            {
                double t = p.MinPointDistance;
                p.MinPointDistance = p.MaxPointDistance;
                p.MaxPointDistance = t;
            }
        }

        /// <summary>取 byte 图像数据指针；图像类型不是 byte 时返回 false。</summary>
        private static bool TryGetBytePointer(HObject source, out IntPtr pointer, out int width, out int height)
        {
            HOperatorSet.GetImagePointer1(source, out HTuple ptr, out HTuple type, out HTuple pointerWidth, out HTuple pointerHeight);
            width = pointerWidth[0].I;
            height = pointerHeight[0].I;
            pointer = ptr[0].IP;
            return type.S == "byte";
        }

        /// <summary>把单通道 byte 图像素拷入可复用托管缓冲（HALCON 图像行连续，宽度即步长）。</summary>
        private byte[] CopyGrayPixels(IntPtr source, int width, int height)
        {
            int length = width * height;
            if (pixelBuffer == null || pixelBuffer.Length < length) pixelBuffer = new byte[length];
            Marshal.Copy(source, pixelBuffer, 0, length);
            return pixelBuffer;
        }

        /// <summary>
        /// 校验旋转矩形 ROI 与图像有交集，并返回是否与图像边界保留整数像素余量（可走无边界检查的快速采样）。
        /// 自实现剖面采样对越界坐标做边界钳制，不再要求 ROI 完整位于图像内：贴边或覆盖到图像边界的 ROI 仍可检测。
        /// </summary>
        private static bool CheckRoiInsideImage(EdgeDamageRoi roi, double width, double height, int index)
        {
            if (roi.Length1 <= 0 || roi.Length2 <= 0) throw new ArgumentException("ROI-" + index + " 半长/半宽必须大于 0");
            if (!Finite(roi.CenterRow) || !Finite(roi.CenterCol) || !Finite(roi.AngleDeg)) throw new ArgumentException("ROI-" + index + " 坐标或角度无效");
            double phi = roi.AngleDeg / RadToDeg;
            double sin = Math.Sin(phi);
            double cos = Math.Cos(phi);
            double[] a = { roi.Length1, roi.Length1, -roi.Length1, -roi.Length1 };
            double[] b = { roi.Length2, -roi.Length2, -roi.Length2, roi.Length2 };
            double minRow = double.PositiveInfinity, maxRow = double.NegativeInfinity;
            double minCol = double.PositiveInfinity, maxCol = double.NegativeInfinity;
            bool fastSampling = true;
            for (int i = 0; i < 4; i++)
            {
                double row = roi.CenterRow + a[i] * sin + b[i] * cos;
                double col = roi.CenterCol + a[i] * cos - b[i] * sin;
                if (row < minRow) minRow = row;
                if (row > maxRow) maxRow = row;
                if (col < minCol) minCol = col;
                if (col > maxCol) maxCol = col;
                // 双线性采样会读取 +1 邻域像素，贴边/越界时退回带边界钳制的采样
                if (row < 0 || col < 0 || row > height - 2 || col > width - 2) fastSampling = false;
            }
            if (maxRow < 0 || minRow > height - 1 || maxCol < 0 || minCol > width - 1)
                throw new ArgumentException("ROI-" + index + " 超出图像范围");
            return fastSampling;
        }

        private static bool Finite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>
        /// 沿 ROI 长轴按采样间隔布置一维剖面：剖面沿 ROI 法向（测量矩形长轴）双线性投影采样并在沿边方向平均，
        /// 再用一阶高斯导数找峰，按极性/阈值/首尾规则取边缘点，最后抛物线拟合亚像素位置。
        /// 语义对齐 HALCON measure_pos（bilinear、positive/negative/all、first/last），避免逐剖面调用 HALCON。
        /// </summary>
        private static List<Point2D> ExtractEdgePoints(byte[] pixels, int imgWidth, int imgHeight, EdgeDamageRoi roi, EdgeDamageParams p, bool fastSampling)
        {
            List<Point2D> points = new List<Point2D>();
            double viewPhi = roi.AngleDeg / RadToDeg;
            double measurePhi = -viewPhi - Math.PI / 2.0;
            double dirRow = Math.Sin(viewPhi);
            double dirCol = Math.Cos(viewPhi);

            // 测量矩形角度约定与 gen_measure_rectangle2 一致：长轴沿 ROI 法向，短轴（剖面宽度方向）沿 ROI 长轴
            double axisRow = -Math.Sin(measurePhi);
            double axisCol = Math.Cos(measurePhi);
            double acrossRow = dirRow;
            double acrossCol = dirCol;

            double interval = Math.Max(1.0, p.PointInterval);
            int sampleCount = (int)Math.Floor(2.0 * roi.Length1 / interval);
            double halfWidth;
            if (sampleCount < 1)
            {
                sampleCount = 1;
                halfWidth = Math.Min(interval / 2.0, roi.Length1);
            }
            else
            {
                halfWidth = interval / 2.0;
            }

            double sigma = Math.Max(0.4, p.MeasureSigma);
            int kernelRadius = Math.Max(1, (int)Math.Ceiling(3.0 * sigma));
            double[] kernel = BuildDerivativeKernel(sigma, kernelRadius);

            double threshold = Math.Max(1.0, p.MeasureThreshold);
            EdgePolarity polarity = p.Polarity;
            bool selectLast = p.Select == EdgeSelect.Last;

            int profileLength = Math.Max(3, (int)Math.Floor(2.0 * roi.Length2) + 1);
            // 沿边方向最多取 3 列平均（-halfWidth、0、+halfWidth），在保留投影降噪的同时控制采样成本
            int acrossCount = Math.Min(3, Math.Max(1, (int)Math.Floor(2.0 * halfWidth) + 1));
            double acrossStep = acrossCount > 1 ? 2.0 * halfWidth / (acrossCount - 1) : 0.0;

            // 0/90/180/270 度（axis 与坐标轴对齐）时双线性权重沿剖面与宽度方向恒定，可用整数索引快速采样
            bool rowAligned = fastSampling && Math.Abs(Math.Abs(axisRow) - 1.0) < 1e-9;
            bool colAligned = fastSampling && Math.Abs(Math.Abs(axisCol) - 1.0) < 1e-9;
            int axisStep = rowAligned ? (axisRow > 0 ? 1 : -1) : (axisCol > 0 ? 1 : -1);

            double[] profile = new double[profileLength];
            double[] derivative = new double[profileLength];
            double acrossInv = 1.0 / acrossCount;

            for (int i = 0; i < sampleCount; i++)
            {
                double t = -roi.Length1 + halfWidth + i * interval;
                if (sampleCount == 1 && 2.0 * roi.Length1 < interval) t = 0;
                double centerRow = roi.CenterRow + t * dirRow;
                double centerCol = roi.CenterCol + t * dirCol;

                Array.Clear(profile, 0, profileLength);
                for (int a = 0; a < acrossCount; a++)
                {
                    double v = acrossCount > 1 ? -halfWidth + a * acrossStep : 0.0;
                    double row = centerRow + v * acrossRow - roi.Length2 * axisRow;
                    double col = centerCol + v * acrossCol - roi.Length2 * axisCol;
                    if (rowAligned || colAligned)
                    {
                        int r0 = (int)row;
                        int c0 = (int)col;
                        double fr = row - r0;
                        double fc = col - c0;
                        double w00 = (1.0 - fr) * (1.0 - fc), w01 = (1.0 - fr) * fc;
                        double w10 = fr * (1.0 - fc), w11 = fr * fc;
                        int idx = r0 * imgWidth + c0;
                        int stepIndex = rowAligned ? axisStep * imgWidth : axisStep;
                        for (int k = 0; k < profileLength; k++)
                        {
                            profile[k] += w00 * pixels[idx] + w01 * pixels[idx + 1] + w10 * pixels[idx + imgWidth] + w11 * pixels[idx + imgWidth + 1];
                            idx += stepIndex;
                        }
                    }
                    else if (fastSampling)
                    {
                        for (int k = 0; k < profileLength; k++)
                        {
                            profile[k] += SampleBilinearFast(pixels, imgWidth, row, col);
                            row += axisRow;
                            col += axisCol;
                        }
                    }
                    else
                    {
                        for (int k = 0; k < profileLength; k++)
                        {
                            profile[k] += SampleBilinear(pixels, imgWidth, imgHeight, row, col);
                            row += axisRow;
                            col += axisCol;
                        }
                    }
                }
                if (acrossCount > 1)
                {
                    for (int k = 0; k < profileLength; k++) profile[k] *= acrossInv;
                }

                // 一阶高斯导数卷积；边界钳制到端点，等效忽略剖面两端少量采样
                for (int k = 0; k < profileLength; k++)
                {
                    double sum = 0.0;
                    for (int j = -kernelRadius; j <= kernelRadius; j++)
                    {
                        int idx = k - j;
                        if (idx < 0) idx = 0;
                        else if (idx >= profileLength) idx = profileLength - 1;
                        sum += profile[idx] * kernel[kernelRadius + j];
                    }
                    derivative[k] = sum;
                }

                int chosen = -1;
                double chosenDelta = 0.0;
                for (int k = 1; k < profileLength - 1; k++)
                {
                    double prev = derivative[k - 1];
                    double cur = derivative[k];
                    double next = derivative[k + 1];
                    bool isPeak;
                    if (cur > 0) isPeak = cur >= prev && cur > next;
                    else if (cur < 0) isPeak = cur <= prev && cur < next;
                    else continue;
                    if (!isPeak || Math.Abs(cur) < threshold) continue;
                    bool allowed = polarity == EdgePolarity.All
                        || (polarity == EdgePolarity.Positive && cur > 0)
                        || (polarity == EdgePolarity.Negative && cur < 0);
                    if (!allowed) continue;

                    // 抛物线拟合峰值位置（prev/cur/next 为导数响应）
                    double denom = prev - 2.0 * cur + next;
                    double delta = Math.Abs(denom) > 1e-12 ? 0.5 * (prev - next) / denom : 0.0;
                    if (delta > 1.0) delta = 1.0;
                    else if (delta < -1.0) delta = -1.0;

                    chosen = k;
                    chosenDelta = delta;
                    if (!selectLast) break;
                }
                if (chosen < 0) continue;

                double u = -roi.Length2 + chosen + chosenDelta;
                points.Add(new Point2D
                {
                    Row = centerRow + u * axisRow,
                    Col = centerCol + u * axisCol
                });
            }
            return points;
        }

        /// <summary>归一化高斯一阶导数核 g'(j)，步长 1px；卷积时 profile 递增方向为正向。</summary>
        private static double[] BuildDerivativeKernel(double sigma, int radius)
        {
            double[] kernel = new double[2 * radius + 1];
            double invSigma2 = 1.0 / (sigma * sigma);
            double norm = 1.0 / (Math.Sqrt(2.0 * Math.PI) * sigma);
            for (int j = -radius; j <= radius; j++)
            {
                double g = Math.Exp(-0.5 * j * j * invSigma2) * norm;
                kernel[radius + j] = -(j * invSigma2) * g;
            }
            return kernel;
        }

        /// <summary>快速双线性采样：调用方已保证采样点及 +1 邻域在图像内。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static double SampleBilinearFast(byte[] pixels, int width, double row, double col)
        {
            int r0 = (int)row;
            int c0 = (int)col;
            double fr = row - r0;
            double fc = col - c0;
            int row0 = r0 * width + c0;
            int row1 = row0 + width;
            double top = pixels[row0] + (pixels[row0 + 1] - pixels[row0]) * fc;
            double bottom = pixels[row1] + (pixels[row1 + 1] - pixels[row1]) * fc;
            return top + (bottom - top) * fr;
        }

        private static double SampleBilinear(byte[] pixels, int width, int height, double row, double col)
        {
            if (row < 0.0) row = 0.0;
            else if (row > height - 1) row = height - 1;
            if (col < 0.0) col = 0.0;
            else if (col > width - 1) col = width - 1;
            int r0 = (int)row;
            int c0 = (int)col;
            int r1 = r0 + 1 < height ? r0 + 1 : r0;
            int c1 = c0 + 1 < width ? c0 + 1 : c0;
            double fr = row - r0;
            double fc = col - c0;
            int row0 = r0 * width;
            int row1 = r1 * width;
            double top = pixels[row0 + c0] + (pixels[row0 + c1] - pixels[row0 + c0]) * fc;
            double bottom = pixels[row1 + c0] + (pixels[row1 + c1] - pixels[row1 + c0]) * fc;
            return top + (bottom - top) * fr;
        }

        /// <summary>
        /// 迭代拟合基准直线：先用 RANSAC 得到稳健初始线（避免大段破损把最小二乘整体拉偏），
        /// 再剔除距离超过 maxDistance 的离群点并重新拟合，直到点集稳定。
        /// </summary>
        private static List<Point2D> FitBaseLine(List<Point2D> points, double maxDistance, out LineFit fit)
        {
            fit = FitRobustLine(points, maxDistance);
            if (fit == null) throw new InvalidOperationException("边缘点重合，无法拟合基准直线");
            List<Point2D> active = new List<Point2D>(points);
            for (int iteration = 0; iteration < 100; iteration++)
            {
                List<Point2D> kept = new List<Point2D>(active.Count);
                foreach (Point2D point in active)
                {
                    if (DistanceToLine(point, fit) <= maxDistance) kept.Add(point);
                }
                if (kept.Count == active.Count) return kept;
                if (kept.Count < 3) return kept;
                active = kept;
                fit = FitLeastSquares(active);
                if (fit == null) return active;
            }
            fit = FitLeastSquares(active);
            return active;
        }

        /// <summary>
        /// RANSAC 求稳健初始线：随机取两点定线，选内点（距离 <= delta）最多的直线，
        /// 再用内点集做最小二乘。避免局部大段破损把基准线拉偏。
        /// </summary>
        private static LineFit FitRobustLine(List<Point2D> points, double delta)
        {
            int n = points.Count;
            if (n < 3) return null;
            double threshold = Math.Max(0.1, delta);
            if (n == 3) return FitLeastSquares(points);

            Random rng = new Random(20261228);
            LineFit best = null;
            int bestCount = -1;
            // 点列沿边缘顺序分布、内点率通常很高，300 次采样足够覆盖全内点样本，避免大 n 时 O(n^2) 拖慢
            int attempts = Math.Min(300, Math.Max(64, n / 2 + 32));
            for (int a = 0; a < attempts; a++)
            {
                int i = rng.Next(n);
                int j = rng.Next(n);
                if (i == j) continue;
                Point2D p1 = points[i], p2 = points[j];
                double dr = p2.Row - p1.Row;
                double dc = p2.Col - p1.Col;
                double len = Math.Sqrt(dr * dr + dc * dc);
                if (len < 1e-6) continue;
                double dirRow = dr / len;
                double dirCol = dc / len;
                int count = 0;
                for (int k = 0; k < n; k++)
                {
                    double dist = Math.Abs((points[k].Row - p1.Row) * dirCol - (points[k].Col - p1.Col) * dirRow);
                    if (dist <= threshold) count++;
                }
                if (count > bestCount)
                {
                    bestCount = count;
                    best = new LineFit
                    {
                        MeanRow = p1.Row,
                        MeanCol = p1.Col,
                        DirRow = dirRow,
                        DirCol = dirCol
                    };
                    if (count * 10 >= n * 9) break;
                }
            }
            if (best == null) return FitLeastSquares(points);

            List<Point2D> inliers = new List<Point2D>(bestCount);
            foreach (Point2D point in points)
            {
                if (DistanceToLine(point, best) <= threshold) inliers.Add(point);
            }
            LineFit refined = FitLeastSquares(inliers);
            return refined ?? best;
        }

        /// <summary>总体最小二乘（PCA）拟合直线，返回质心与单位方向向量。</summary>
        private static LineFit FitLeastSquares(List<Point2D> points)
        {
            int count = points.Count;
            if (count == 0) return null;
            double meanRow = 0, meanCol = 0;
            for (int i = 0; i < count; i++)
            {
                meanRow += points[i].Row;
                meanCol += points[i].Col;
            }
            meanRow /= count;
            meanCol /= count;

            double srr = 0, scc = 0, src = 0;
            for (int i = 0; i < count; i++)
            {
                double dr = points[i].Row - meanRow;
                double dc = points[i].Col - meanCol;
                srr += dr * dr;
                scc += dc * dc;
                src += dr * dc;
            }
            if (srr + scc <= 1e-12) return null;

            double theta = 0.5 * Math.Atan2(2 * src, srr - scc);
            return new LineFit
            {
                MeanRow = meanRow,
                MeanCol = meanCol,
                DirRow = Math.Cos(theta),
                DirCol = Math.Sin(theta)
            };
        }

        private static double DistanceToLine(Point2D point, LineFit line)
        {
            // 点到直线的垂距：方向向量 (DirRow, DirCol)，法向 (DirCol, -DirRow)
            return Math.Abs((point.Row - line.MeanRow) * line.DirCol - (point.Col - line.MeanCol) * line.DirRow);
        }

        private static void GetLineExtent(List<Point2D> keptPoints, LineFit line, out double startRow, out double startCol, out double endRow, out double endCol)
        {
            double min = double.PositiveInfinity, max = double.NegativeInfinity;
            foreach (Point2D point in keptPoints)
            {
                double t = (point.Row - line.MeanRow) * line.DirRow + (point.Col - line.MeanCol) * line.DirCol;
                if (t < min) min = t;
                if (t > max) max = t;
            }
            startRow = line.MeanRow + min * line.DirRow;
            startCol = line.MeanCol + min * line.DirCol;
            endRow = line.MeanRow + max * line.DirRow;
            endCol = line.MeanCol + max * line.DirCol;
        }

        private static void AppendXld(ref HObject accum, HObject item)
        {
            if (item == null || !item.IsInitialized()) return;
            if (accum == null) { accum = item.CopyObj(1, -1); return; }
            HObject concat = null;
            HOperatorSet.ConcatObj(accum, item, out concat);
            accum.Dispose();
            accum = concat;
        }

        private static HObject PaintXld(HObject image, HObject xld, double[] rgb)
        {
            if (xld == null || !xld.IsInitialized()) return image;
            // paint_xld 的 Grayval 对 3 通道图要求 3 个数值（R,G,B），不接受颜色名字符串
            HOperatorSet.PaintXld(xld, image, out HObject painted, new HTuple(rgb));
            image.Dispose();
            return painted;
        }

        private struct Point2D
        {
            public double Row;
            public double Col;
        }

        private sealed class LineFit
        {
            public double MeanRow;
            public double MeanCol;
            public double DirRow;
            public double DirCol;
        }
    }
}
