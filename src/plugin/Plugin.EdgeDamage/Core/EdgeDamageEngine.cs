using HalconDotNet;
using Plugin.EdgeDamage.Models;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Plugin.EdgeDamage.Core
{
    public interface IEdgeDamageEngine
    {
        EdgeDamageResult Run(HObject image, EdgeDamageParams parameters);
    }

    /// <summary>
    /// 边缘破损检测引擎：
    /// 1. 每个启用的旋转矩形 ROI 用 HALCON 一维测量（measure_pos）抓边缘点；
    /// 2. 按采样间隔抽稀后迭代拟合基准直线（剔除超过 FitMaxDistance 的离群点）；
    /// 3. 边缘点到基准直线的垂距不在 [MinPointDistance, MaxPointDistance] 内的判为破损点；
    /// 4. 输出结果图、拟合线、边缘点与破损点 XLD。
    /// 角度约定：ROI 的 AngleDeg 与 ViewROI 的 ROIRectangle2 一致，传给 HALCON 时取反。
    /// </summary>
    public sealed class EdgeDamageEngine : IEdgeDamageEngine
    {
        private const double RadToDeg = 180.0 / Math.PI;

        public EdgeDamageResult Run(HObject image, EdgeDamageParams parameters)
        {
            EdgeDamageResult result = new EdgeDamageResult();
            Stopwatch watch = Stopwatch.StartNew();
            HObject gray = null;
            HObject resultImage = null;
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

                HOperatorSet.CountChannels(image, out HTuple channels);
                if (channels.I > 1) HOperatorSet.Rgb1ToGray(image, out gray);
                else gray = image.CopyObj(1, -1);
                HOperatorSet.GetImageSize(gray, out HTuple width, out HTuple height);

                EdgeDamageFollowTransformer transformer = new EdgeDamageFollowTransformer(parameters);
                List<double> allEdgeRows = new List<double>();
                List<double> allEdgeCols = new List<double>();
                List<double> brokenRows = new List<double>();
                List<double> brokenCols = new List<double>();

                foreach (EdgeDamageRoi roi in parameters.Rois)
                {
                    if (roi == null || !roi.Enabled) continue;
                    EdgeDamageRoi actual = transformer.TransformRoi(roi);
                    CheckRoiInsideImage(actual, width.D, height.D, roi.Index);

                    double halconPhi = -actual.AngleDeg / RadToDeg;
                    List<Point2D> points = ExtractEdgePoints(gray, actual, width.D, height.D, parameters);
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

                HOperatorSet.Compose3(gray, gray, gray, out resultImage);
                HObject imageResult = resultImage;
                resultImage = null;
                try
                {
                    imageResult = PaintXld(imageResult, roiContours, new double[] { 0, 255, 255 });
                    imageResult = PaintXld(imageResult, fitLines, new double[] { 0, 255, 0 });
                    imageResult = PaintXld(imageResult, edgeCross, new double[] { 0, 255, 0 });
                    imageResult = PaintXld(imageResult, brokenCross, new double[] { 255, 0, 0 });
                    result.ResultImage = imageResult.CopyObj(1, -1);
                }
                finally
                {
                    imageResult.Dispose();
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
                return result;
            }
            finally
            {
                watch.Stop();
                result.ElapsedMs = watch.ElapsedMilliseconds;
                gray?.Dispose();
                resultImage?.Dispose();
                roiContours?.Dispose();
                fitLines?.Dispose();
                edgeCross?.Dispose();
                brokenCross?.Dispose();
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

        private static string PolarityText(EdgePolarity polarity)
        {
            switch (polarity)
            {
                case EdgePolarity.Positive: return "positive";
                case EdgePolarity.Negative: return "negative";
                default: return "all";
            }
        }

        private static string SelectText(EdgeSelect select)
        {
            return select == EdgeSelect.Last ? "last" : "first";
        }

        /// <summary>用旋转矩形 ROI 的角点检查是否完全位于图像内（measure_pos 要求测量矩形在图像内）。</summary>
        private static void CheckRoiInsideImage(EdgeDamageRoi roi, double width, double height, int index)
        {
            if (roi.Length1 <= 0 || roi.Length2 <= 0) throw new ArgumentException("ROI-" + index + " 半长/半宽必须大于 0");
            if (!Finite(roi.CenterRow) || !Finite(roi.CenterCol) || !Finite(roi.AngleDeg)) throw new ArgumentException("ROI-" + index + " 坐标或角度无效");
            double phi = roi.AngleDeg / RadToDeg;
            double sin = Math.Sin(phi);
            double cos = Math.Cos(phi);
            double[] a = { roi.Length1, roi.Length1, -roi.Length1, -roi.Length1 };
            double[] b = { roi.Length2, -roi.Length2, -roi.Length2, roi.Length2 };
            for (int i = 0; i < 4; i++)
            {
                double row = roi.CenterRow + a[i] * sin + b[i] * cos;
                double col = roi.CenterCol + a[i] * cos - b[i] * sin;
                if (row < 0 || col < 0 || row > height - 1 || col > width - 1)
                    throw new ArgumentException("ROI-" + index + " 超出图像范围");
            }
        }

        private static bool Finite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>
        /// 沿 ROI 长轴按采样间隔布置一维测量剖面，用 HALCON measure_pos 逐剖面抓边。
        /// 每个剖面在 ROI 中心线上取点，测量方向沿 ROI 法向（跨过边缘），剖面宽度取采样间隔。
        /// 角度约定：ROI 长轴方向为 (sin, cos)，测量矩形角度 = -roiAngle - pi/2。
        /// </summary>
        private static List<Point2D> ExtractEdgePoints(HObject gray, EdgeDamageRoi roi, double width, double height, EdgeDamageParams p)
        {
            List<Point2D> points = new List<Point2D>();
            double viewPhi = roi.AngleDeg / RadToDeg;
            double measurePhi = -viewPhi - Math.PI / 2.0;
            double dirRow = Math.Sin(viewPhi);
            double dirCol = Math.Cos(viewPhi);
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
            string transition = PolarityText(p.Polarity);
            string select = SelectText(p.Select);
            for (int i = 0; i < sampleCount; i++)
            {
                double t = -roi.Length1 + halfWidth + i * interval;
                if (sampleCount == 1 && 2.0 * roi.Length1 < interval) t = 0;
                double centerRow = roi.CenterRow + t * dirRow;
                double centerCol = roi.CenterCol + t * dirCol;
                HTuple measureHandle;
                HOperatorSet.GenMeasureRectangle2(centerRow, centerCol, measurePhi, roi.Length2, halfWidth, width, height, "bilinear", out measureHandle);
                HTuple rowEdge = null;
                HTuple colEdge = null;
                try
                {
                    HOperatorSet.MeasurePos(gray, measureHandle, p.MeasureSigma, p.MeasureThreshold,
                        transition, select, out rowEdge, out colEdge, out _, out _);
                }
                finally
                {
                    HOperatorSet.CloseMeasure(measureHandle);
                }
                if (rowEdge == null || rowEdge.Length == 0) continue;
                points.Add(new Point2D { Row = rowEdge[0].D, Col = colEdge[0].D });
            }
            return points;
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
            int attempts = Math.Min(2000, Math.Max(300, n * 4));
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
                LineFit candidate = new LineFit
                {
                    MeanRow = p1.Row,
                    MeanCol = p1.Col,
                    DirRow = dr / len,
                    DirCol = dc / len
                };
                int count = 0;
                for (int k = 0; k < n; k++)
                {
                    if (DistanceToLine(points[k], candidate) <= threshold) count++;
                }
                if (count > bestCount)
                {
                    bestCount = count;
                    best = candidate;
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
            List<double> weights = new List<double>(points.Count);
            foreach (Point2D point in points) weights.Add(1.0);
            return FitLeastSquaresWeighted(points, weights);
        }

        private static LineFit FitLeastSquaresWeighted(List<Point2D> points, List<double> weights)
        {
            double sw = 0, meanRow = 0, meanCol = 0;
            for (int i = 0; i < points.Count; i++)
            {
                double w = weights[i];
                sw += w;
                meanRow += w * points[i].Row;
                meanCol += w * points[i].Col;
            }
            if (sw <= 1e-12) return null;
            meanRow /= sw;
            meanCol /= sw;

            double srr = 0, scc = 0, src = 0;
            for (int i = 0; i < points.Count; i++)
            {
                double w = weights[i];
                double dr = points[i].Row - meanRow;
                double dc = points[i].Col - meanCol;
                srr += w * dr * dr;
                scc += w * dc * dc;
                src += w * dr * dc;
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
