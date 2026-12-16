using System;
using System.Collections.Generic;
using System.Threading;

namespace Plugin.BatchDefectCoat.Core.Visualization
{
    /// <summary>
    /// 把 ROI 原始灰度转换为三维超阈偏差曲面：
    /// 按检测阈值计算亮/暗超阈量（亮缺陷向上、暗缺陷向下），未超阈区域高度为 0；
    /// 同时支持按分区阈值段、局部背景残差和块内最大偏差降采样，单趟流式遍历不生成全分辨率屏蔽数组。
    /// </summary>
    public static class GraySurfaceNormalizer
    {
        /// <summary>显示网格单边最大格数。</summary>
        public const int DefaultMaxGridSize = 128;
        /// <summary>特征模式：局部残差噪声死区（灰度级）。</summary>
        public const double FeatureResidualDeadband = 1.5;
        /// <summary>特征模式：Sobel 边缘强度噪声死区。</summary>
        public const double FeatureEdgeDeadband = 6.0;
        /// <summary>特征模式：边缘强度折算为等效灰度偏差的权重。</summary>
        public const double FeatureEdgeWeight = 0.25;

        private struct LocalMask
        {
            public int R1;
            public int R2;
            public int C1;
            public int C2;
        }

        private struct LocalSegment
        {
            public int R1;
            public int R2;
            public int C1;
            public int C2;
            public int ReferenceGray;
            public int UpGrayOffset;
            public int DownGrayOffset;
            public bool Enabled;
        }

        /// <summary>
        /// 按 Rectangle1 取整规则裁剪 ROI 到图像范围。
        /// 完全落在图像外返回 false；坐标顺序反转会自动归一化。
        /// </summary>
        public static bool TryClipRect(int imageWidth, int imageHeight, RoiRect roi,
            out int row0, out int col0, out int row2, out int col2)
        {
            row0 = 0;
            col0 = 0;
            row2 = 0;
            col2 = 0;
            if (imageWidth <= 0 || imageHeight <= 0) return false;
            if (!IsFinite(roi.Row1) || !IsFinite(roi.Col1) || !IsFinite(roi.Row2) || !IsFinite(roi.Col2)) return false;

            int r1 = RoundPixel(Math.Min(roi.Row1, roi.Row2));
            int r2 = RoundPixel(Math.Max(roi.Row1, roi.Row2));
            int c1 = RoundPixel(Math.Min(roi.Col1, roi.Col2));
            int c2 = RoundPixel(Math.Max(roi.Col1, roi.Col2));
            if (r2 < 0 || c2 < 0 || r1 > imageHeight - 1 || c1 > imageWidth - 1) return false;

            row0 = Math.Max(0, r1);
            row2 = Math.Min(imageHeight - 1, r2);
            col0 = Math.Max(0, c1);
            col2 = Math.Min(imageWidth - 1, c2);
            return row0 <= row2 && col0 <= col2;
        }

        /// <summary>
        /// 生成超阈偏差曲面数据。source 必须是已裁剪的 ROI 灰度缓冲（byte 或 float）；
        /// maskRects 使用整图像素坐标；options 提供阈值/分区/局部背景残差开关。
        /// </summary>
        public static GraySurfaceData Build(GrayRoiSource source, IList<RoiRect> maskRects,
            int maxGrid = DefaultMaxGridSize, GraySurfaceOptions options = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (maxGrid < 1) maxGrid = DefaultMaxGridSize;
            if (source == null || source.Width <= 0 || source.Height <= 0)
                return CreateEmpty(null, null, null, 0, 0, 0, 0, 0, null, options);

            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            if (!hasBytes && !hasFloats)
                return CreateEmpty(null, null, null, 0, 0, 0, 0, 0, null, options);
            byte[] byteGray = hasBytes ? source.GrayBytes : null;
            float[] floatGray = hasBytes ? null : source.Gray;

            GraySurfaceOptions effectiveOptions = options ?? new GraySurfaceOptions();
            bool featureMode = effectiveOptions.Algorithm == GraySurfaceAlgorithm.FeatureMap;
            bool useResidual = effectiveOptions.UseLocalBackgroundResidual
                && source.Residual != null && source.Residual.Length >= pixelCount;
            float[] residualBuffer = source.Residual != null && source.Residual.Length >= pixelCount ? source.Residual : null;
            float[] edgeBuffer = source.Edge != null && source.Edge.Length >= pixelCount ? source.Edge : null;
            if (!featureMode && !useResidual) residualBuffer = null;
            int globalRef = effectiveOptions.ReferenceGray;
            int globalUp = effectiveOptions.UpGrayOffset;
            int globalDown = effectiveOptions.DownGrayOffset;

            List<RoiRect> clippedMasks = new List<RoiRect>();
            List<LocalMask> localMasks = new List<LocalMask>();
            if (maskRects != null)
            {
                foreach (RoiRect rect in maskRects)
                {
                    if (!IsFinite(rect.Row1) || !IsFinite(rect.Col1) || !IsFinite(rect.Row2) || !IsFinite(rect.Col2))
                        continue;
                    int r1 = RoundPixel(Math.Min(rect.Row1, rect.Row2));
                    int r2 = RoundPixel(Math.Max(rect.Row1, rect.Row2));
                    int c1 = RoundPixel(Math.Min(rect.Col1, rect.Col2));
                    int c2 = RoundPixel(Math.Max(rect.Col1, rect.Col2));
                    int localR1 = Math.Max(0, r1 - source.Row0);
                    int localR2 = Math.Min(height - 1, r2 - source.Row0);
                    int localC1 = Math.Max(0, c1 - source.Col0);
                    int localC2 = Math.Min(width - 1, c2 - source.Col0);
                    if (localR1 > localR2 || localC1 > localC2) continue;
                    localMasks.Add(new LocalMask { R1 = localR1, R2 = localR2, C1 = localC1, C2 = localC2 });
                    clippedMasks.Add(new RoiRect(
                        source.Row0 + localR1, source.Col0 + localC1,
                        source.Row0 + localR2, source.Col0 + localC2));
                }
            }

            bool partitionMode = effectiveOptions.Segments != null && effectiveOptions.Segments.Count > 0;
            List<LocalSegment> localSegments = new List<LocalSegment>();
            if (partitionMode)
            {
                foreach (GrayThresholdSegment segment in effectiveOptions.Segments)
                {
                    if (segment == null) continue;
                    int localR1 = Math.Max(0, Math.Min(segment.Row1, segment.Row2) - source.Row0);
                    int localR2 = Math.Min(height - 1, Math.Max(segment.Row1, segment.Row2) - source.Row0);
                    int localC1 = Math.Max(0, Math.Min(segment.Col1, segment.Col2) - source.Col0);
                    int localC2 = Math.Min(width - 1, Math.Max(segment.Col1, segment.Col2) - source.Col0);
                    if (localR1 > localR2 || localC1 > localC2) continue;
                    localSegments.Add(new LocalSegment
                    {
                        R1 = localR1,
                        R2 = localR2,
                        C1 = localC1,
                        C2 = localC2,
                        ReferenceGray = segment.ReferenceGray,
                        UpGrayOffset = segment.UpGrayOffset,
                        DownGrayOffset = segment.DownGrayOffset,
                        Enabled = segment.Enabled
                    });
                }
            }

            int gridWidth;
            int gridHeight;
            if (width <= maxGrid && height <= maxGrid)
            {
                gridWidth = width;
                gridHeight = height;
            }
            else
            {
                double factor = maxGrid / (double)Math.Max(width, height);
                // 源边 >=2 时降采样后也至少保留 2 格，避免极端长宽比 ROI 退化成 1 行/列无法建面
                gridWidth = Math.Max(Math.Min(2, width), RoundPixel(width * factor));
                gridHeight = Math.Max(Math.Min(2, height), RoundPixel(height * factor));
                if (gridWidth > width) gridWidth = width;
                if (gridHeight > height) gridHeight = height;
            }

            int gridCount = gridWidth * gridHeight;
            double[] cellValues = new double[gridCount];
            bool[,] maskedGrid = new bool[gridHeight, gridWidth];
            double maxPositiveExcess = 0;
            double maxNegativeExcess = 0;
            int unmaskedCellCount = 0;
            int maskedPixelCount = 0;
            int invalidPixelCount = 0;

            for (int gy = 0; gy < gridHeight; gy++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int rStart = gy * height / gridHeight;
                int rEnd = (gy + 1) * height / gridHeight;
                if (rEnd <= rStart) rEnd = Math.Min(height, rStart + 1);
                for (int gx = 0; gx < gridWidth; gx++)
                {
                    int cStart = gx * width / gridWidth;
                    int cEnd = (gx + 1) * width / gridWidth;
                    if (cEnd <= cStart) cEnd = Math.Min(width, cStart + 1);

                    bool blockMayMask = false;
                    if (localMasks.Count > 0)
                    {
                        for (int m = 0; m < localMasks.Count; m++)
                        {
                            LocalMask mask = localMasks[m];
                            if (mask.R1 < rEnd && mask.R2 >= rStart && mask.C1 < cEnd && mask.C2 >= cStart)
                            {
                                blockMayMask = true;
                                break;
                            }
                        }
                    }

                    bool blockUniformThreshold = !partitionMode;
                    bool uniformActive = true;
                    int uniformRef = globalRef;
                    int uniformUp = globalUp;
                    int uniformDown = globalDown;
                    if (partitionMode)
                    {
                        blockUniformThreshold = false;
                        for (int s = 0; s < localSegments.Count; s++)
                        {
                            LocalSegment seg = localSegments[s];
                            if (seg.R1 <= rStart && rEnd - 1 <= seg.R2 && seg.C1 <= cStart && cEnd - 1 <= seg.C2)
                            {
                                blockUniformThreshold = true;
                                uniformActive = seg.Enabled;
                                uniformRef = seg.ReferenceGray;
                                uniformUp = seg.UpGrayOffset;
                                uniformDown = seg.DownGrayOffset;
                                break;
                            }
                        }
                    }

                    double cellPeakExcess = 0;
                    bool cellHasExcess = false;
                    bool cellHasMasked = false;
                    for (int r = rStart; r < rEnd; r++)
                    {
                        int rowOffset = r * width;
                        for (int c = cStart; c < cEnd; c++)
                        {
                            int index = rowOffset + c;
                            if (blockMayMask && IsMasked(localMasks, r, c))
                            {
                                maskedPixelCount++;
                                cellHasMasked = true;
                                continue;
                            }

                            double gray;
                            if (byteGray != null)
                            {
                                gray = byteGray[index];
                            }
                            else
                            {
                                gray = floatGray[index];
                                if (!IsFinite(gray))
                                {
                                    invalidPixelCount++;
                                    cellHasMasked = true;
                                    continue;
                                }
                            }

                            double residual = 0;
                            if (residualBuffer != null)
                            {
                                residual = residualBuffer[index];
                                if (!IsFinite(residual))
                                {
                                    invalidPixelCount++;
                                    cellHasMasked = true;
                                    continue;
                                }
                            }

                            if (featureMode)
                            {
                                double edge = edgeBuffer != null ? edgeBuffer[index] : 0;
                                if (!IsFinite(edge))
                                {
                                    invalidPixelCount++;
                                    cellHasMasked = true;
                                    continue;
                                }
                                double score = CombineFeatureScore(residual, edge);
                                if (score != 0 && (!cellHasExcess || Math.Abs(score) > Math.Abs(cellPeakExcess)))
                                {
                                    cellPeakExcess = score;
                                    cellHasExcess = true;
                                }
                                continue;
                            }

                            bool active;
                            int refGray;
                            int upOffset;
                            int downOffset;
                            if (blockUniformThreshold)
                            {
                                active = uniformActive;
                                refGray = uniformRef;
                                upOffset = uniformUp;
                                downOffset = uniformDown;
                            }
                            else
                            {
                                int segmentIndex = FindLocalSegment(localSegments, r, c);
                                if (segmentIndex < 0)
                                {
                                    active = false;
                                    refGray = globalRef;
                                    upOffset = globalUp;
                                    downOffset = globalDown;
                                }
                                else
                                {
                                    LocalSegment seg = localSegments[segmentIndex];
                                    active = seg.Enabled;
                                    refGray = seg.ReferenceGray;
                                    upOffset = seg.UpGrayOffset;
                                    downOffset = seg.DownGrayOffset;
                                }
                            }

                            if (!active) continue;
                            double excess;
                            if (useResidual)
                            {
                                double bright = residual - upOffset;
                                if (bright > 0)
                                {
                                    excess = bright;
                                }
                                else
                                {
                                    double dark = (-residual) - downOffset;
                                    excess = dark > 0 ? -dark : 0;
                                }
                            }
                            else
                            {
                                double bright = gray - (refGray + upOffset);
                                if (bright > 0)
                                {
                                    excess = bright;
                                }
                                else
                                {
                                    double dark = (refGray - downOffset) - gray;
                                    excess = dark > 0 ? -dark : 0;
                                }
                            }

                            if (excess != 0 && (!cellHasExcess || Math.Abs(excess) > Math.Abs(cellPeakExcess)))
                            {
                                cellPeakExcess = excess;
                                cellHasExcess = true;
                            }
                        }
                    }

                    int cellIndex = gy * gridWidth + gx;
                    if (cellHasMasked)
                    {
                        maskedGrid[gy, gx] = true;
                        cellValues[cellIndex] = 0;
                        continue;
                    }
                    unmaskedCellCount++;
                    cellValues[cellIndex] = cellPeakExcess;
                    if (cellPeakExcess > maxPositiveExcess) maxPositiveExcess = cellPeakExcess;
                    if (cellPeakExcess < 0 && -cellPeakExcess > maxNegativeExcess) maxNegativeExcess = -cellPeakExcess;
                }
            }

            int ignoredCount = maskedPixelCount + invalidPixelCount;
            int validCount = pixelCount - ignoredCount;
            GrayThresholdSegment[] storedSegments = effectiveOptions.Segments != null
                ? effectiveOptions.Segments.ToArray()
                : new GrayThresholdSegment[0];
            GraySurfaceOptions storedOptions = new GraySurfaceOptions
            {
                Algorithm = effectiveOptions.Algorithm,
                ReferenceGray = globalRef,
                UpGrayOffset = globalUp,
                DownGrayOffset = globalDown,
                UseLocalBackgroundResidual = useResidual,
                PartitionMode = partitionMode,
                PartitionCount = partitionMode
                    ? (effectiveOptions.PartitionCount > 0 ? effectiveOptions.PartitionCount : localSegments.Count)
                    : 0,
                Segments = new List<GrayThresholdSegment>(storedSegments)
            };
            if (unmaskedCellCount <= 0 || validCount <= 0)
                return CreateEmpty(floatGray, byteGray, residualBuffer, source.Row0, source.Col0, width, height, ignoredCount, clippedMasks.ToArray(), storedOptions);

            double maxExcess = Math.Max(maxPositiveExcess, maxNegativeExcess);
            float[,] heights = new float[gridHeight, gridWidth];
            bool anyNonZero = false;
            if (maxExcess > 1e-9)
            {
                for (int gy = 0; gy < gridHeight; gy++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int gx = 0; gx < gridWidth; gx++)
                    {
                        if (maskedGrid[gy, gx])
                        {
                            heights[gy, gx] = 0;
                            continue;
                        }
                        double z = cellValues[gy * gridWidth + gx] / maxExcess;
                        if (z > 1) z = 1;
                        if (z < -1) z = -1;
                        heights[gy, gx] = (float)z;
                        if (Math.Abs(z) > 1e-9) anyNonZero = true;
                    }
                }
            }

            return new GraySurfaceData
            {
                GridWidth = gridWidth,
                GridHeight = gridHeight,
                SourceRow0 = source.Row0,
                SourceCol0 = source.Col0,
                SourceWidth = width,
                SourceHeight = height,
                Heights = heights,
                Masked = maskedGrid,
                SourceGray = floatGray,
                SourceGrayBytes = byteGray,
                SourceResidual = residualBuffer,
                SourceEdge = featureMode ? edgeBuffer : null,
                MaskRects = clippedMasks.ToArray(),
                Options = storedOptions,
                MaxPositiveExcess = maxPositiveExcess,
                MaxNegativeExcess = maxNegativeExcess,
                MaxExcess = maxExcess,
                ReferenceGray = globalRef,
                UpGrayOffset = globalUp,
                DownGrayOffset = globalDown,
                UseLocalBackgroundResidual = useResidual,
                PartitionMode = partitionMode,
                PartitionCount = storedOptions.PartitionCount,
                ValidPixelCount = validCount,
                MaskedPixelCount = ignoredCount,
                IsEmpty = false,
                IsFlat = !anyNonZero
            };
        }

        /// <summary>融合局部残差与 Sobel 边缘强度：返回带符号特征得分（正=亮/边缘，负=暗）。</summary>
        public static double CombineFeatureScore(double residual, double edge)
        {
            double residualAbs = Math.Abs(residual) - FeatureResidualDeadband;
            if (residualAbs < 0) residualAbs = 0;
            double residualScore = residual >= 0 ? residualAbs : -residualAbs;
            double edgeAbs = edge - FeatureEdgeDeadband;
            if (edgeAbs < 0) edgeAbs = 0;
            double edgeScore = edgeAbs * FeatureEdgeWeight;
            if (edgeScore <= 0) return residualScore;
            double signedEdge = residual < 0 ? -edgeScore : edgeScore;
            return Math.Abs(signedEdge) > Math.Abs(residualScore) ? signedEdge : residualScore;
        }

        private static bool IsMasked(List<LocalMask> masks, int row, int col)
        {
            for (int i = 0; i < masks.Count; i++)
            {
                LocalMask mask = masks[i];
                if (row >= mask.R1 && row <= mask.R2 && col >= mask.C1 && col <= mask.C2)
                    return true;
            }
            return false;
        }

        private static int FindLocalSegment(List<LocalSegment> segments, int row, int col)
        {
            for (int i = 0; i < segments.Count; i++)
            {
                LocalSegment segment = segments[i];
                if (row >= segment.R1 && row <= segment.R2 && col >= segment.C1 && col <= segment.C2)
                    return i;
            }
            return -1;
        }

        private static GraySurfaceData CreateEmpty(float[] sourceGray, byte[] sourceGrayBytes, float[] sourceResidual,
            int row0, int col0, int width, int height, int maskedCount, RoiRect[] maskRects, GraySurfaceOptions options)
        {
            GraySurfaceOptions storedOptions = options ?? new GraySurfaceOptions();
            return new GraySurfaceData
            {
                GridWidth = 0,
                GridHeight = 0,
                SourceRow0 = row0,
                SourceCol0 = col0,
                SourceWidth = width,
                SourceHeight = height,
                Heights = new float[0, 0],
                Masked = new bool[0, 0],
                SourceGray = sourceGray,
                SourceGrayBytes = sourceGrayBytes,
                SourceResidual = sourceResidual,
                MaskRects = maskRects ?? new RoiRect[0],
                Options = storedOptions,
                MaxPositiveExcess = 0,
                MaxNegativeExcess = 0,
                MaxExcess = 0,
                ReferenceGray = storedOptions.ReferenceGray,
                UpGrayOffset = storedOptions.UpGrayOffset,
                DownGrayOffset = storedOptions.DownGrayOffset,
                UseLocalBackgroundResidual = storedOptions.UseLocalBackgroundResidual && sourceResidual != null,
                PartitionMode = storedOptions.PartitionMode,
                PartitionCount = storedOptions.PartitionCount,
                ValidPixelCount = 0,
                MaskedPixelCount = maskedCount,
                IsEmpty = true,
                IsFlat = true
            };
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static int RoundPixel(double value)
        {
            // 极端坐标先限幅再取整，避免 double 转 int 溢出成未定义值
            if (value <= int.MinValue) return int.MinValue + 1;
            if (value >= int.MaxValue) return int.MaxValue;
            return (int)Math.Round(value, MidpointRounding.AwayFromZero);
        }
    }
}
