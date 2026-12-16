using System;
using System.Collections.Generic;

namespace Plugin.BatchDefectCoat.Core.Visualization
{
    /// <summary>
    /// 三维灰度曲面数据快照：高度网格、屏蔽标记、特征/超阈统计与用于 tooltip 的源灰度缓冲。
    /// 原图模式高度为局部信噪比软饱和高度 [-1,1]，检测模式为相对阈值的超阈偏差归一化高度。
    /// 生成后不再修改，界面层只读使用。
    /// </summary>
    public sealed class GraySurfaceData
    {
        /// <summary>显示网格宽度（列方向）。</summary>
        public int GridWidth { get; set; }
        /// <summary>显示网格高度（行方向）。</summary>
        public int GridHeight { get; set; }

        /// <summary>ROI 在整图中的起始行。</summary>
        public int SourceRow0 { get; set; }
        /// <summary>ROI 在整图中的起始列。</summary>
        public int SourceCol0 { get; set; }
        /// <summary>ROI 像素宽度。</summary>
        public int SourceWidth { get; set; }
        /// <summary>ROI 像素高度。</summary>
        public int SourceHeight { get; set; }

        /// <summary>曲面高度网格，范围 [-1,1]：正=亮缺陷向上、负=暗缺陷向下；未超阈/屏蔽为 0。</summary>
        public float[,] Heights { get; set; }
        /// <summary>网格屏蔽标记，块内含屏蔽/无效像素时为 true。</summary>
        public bool[,] Masked { get; set; }

        /// <summary>ROI 内每个像素的原始实际灰度（行优先，float 缓冲，非 8 位图使用）。</summary>
        public float[] SourceGray { get; set; }
        /// <summary>ROI 内每个像素的原始实际灰度（行优先，byte 缓冲，8 位图快速路径）。</summary>
        public byte[] SourceGrayBytes { get; set; }
        /// <summary>局部背景残差缓冲（ROI 行优先），仅检测模式开启局部背景残差时由提取器生成。</summary>
        public float[] SourceResidual { get; set; }
        /// <summary>原图模式带符号原始特征响应缓冲（工作分辨率行优先），由 GrayFeatureEnhancer 生成。</summary>
        public float[] SourceFeature { get; set; }
        /// <summary>原图模式工作分辨率局部软饱和高度（[-1,1]，行优先）。</summary>
        public float[] SourceFeatureHeight { get; set; }
        /// <summary>原图模式工作分辨率有效掩膜（false=屏蔽或无效像素块）。</summary>
        public bool[] FeatureValid { get; set; }
        /// <summary>原图模式局部统计参数场。</summary>
        public GrayLocalField FeatureLocalField { get; set; }
        /// <summary>特征图工作宽度（可能小于 ROI 原始宽度）。</summary>
        public int FeatureWidth { get; set; }
        /// <summary>特征图工作高度（可能小于 ROI 原始高度）。</summary>
        public int FeatureHeight { get; set; }
        /// <summary>原图模式 CLAHE 增强灰度底图（工作分辨率行优先），用于山丘贴图。</summary>
        public byte[] SourceEnhancedGray { get; set; }
        /// <summary>增强底图宽度（与特征图工作分辨率一致）。</summary>
        public int EnhancedWidth { get; set; }
        /// <summary>增强底图高度（与特征图工作分辨率一致）。</summary>
        public int EnhancedHeight { get; set; }
        /// <summary>原图模式局部死区中位值（暗侧，正值；摘要显示，不是全局阈值）。</summary>
        public double FeatureDeadbandLow { get; set; }
        /// <summary>原图模式局部死区暗侧最小值。</summary>
        public double FeatureDeadbandLowMin { get; set; }
        /// <summary>原图模式局部死区暗侧最大值。</summary>
        public double FeatureDeadbandLowMax { get; set; }
        /// <summary>原图模式局部死区中位值（亮侧，正值；摘要显示，不是全局阈值）。</summary>
        public double FeatureDeadbandHigh { get; set; }
        /// <summary>原图模式局部死区亮侧最小值。</summary>
        public double FeatureDeadbandHighMin { get; set; }
        /// <summary>原图模式局部死区亮侧最大值。</summary>
        public double FeatureDeadbandHighMax { get; set; }
        /// <summary>原图模式局部边缘门限中位值。</summary>
        public double FeatureEdgeGate { get; set; }
        /// <summary>原图模式局部边缘门限最小值。</summary>
        public double FeatureEdgeGateMin { get; set; }
        /// <summary>原图模式局部边缘门限最大值。</summary>
        public double FeatureEdgeGateMax { get; set; }
        /// <summary>原图模式局部噪声标准差中位值。</summary>
        public double FeatureNoiseSigma { get; set; }
        /// <summary>裁剪到 ROI 范围内的屏蔽矩形（整图像素坐标），用于精确绘制灰色置平层与屏蔽判断。</summary>
        public RoiRect[] MaskRects { get; set; } = new RoiRect[0];

        /// <summary>本次统计使用的阈值/分区/残差选项快照。</summary>
        public GraySurfaceOptions Options { get; set; }

        /// <summary>亮缺陷最大超阈灰度差（亮阈值以上超出量）。</summary>
        public double MaxPositiveExcess { get; set; }
        /// <summary>暗缺陷最大超阈灰度差（暗阈值以下超出量，存正值）。</summary>
        public double MaxNegativeExcess { get; set; }
        /// <summary>正/负超阈幅度最大值（原始灰度当量摘要）。</summary>
        public double MaxExcess { get; set; }

        public int ReferenceGray { get; set; }
        public int UpGrayOffset { get; set; }
        public int DownGrayOffset { get; set; }
        public bool UseLocalBackgroundResidual { get; set; }
        public bool PartitionMode { get; set; }
        public int PartitionCount { get; set; }

        public int ValidPixelCount { get; set; }
        public int MaskedPixelCount { get; set; }
        /// <summary>ROI 无效或全部被屏蔽时为 true。</summary>
        public bool IsEmpty { get; set; }
        /// <summary>没有任何像素超过阈值（无山丘）时为 true。</summary>
        public bool IsFlat { get; set; }

        /// <summary>判断像素是否位于屏蔽矩形内（MaskRects 存储的是已取整的整图像素坐标）。</summary>
        public bool IsSourcePixelMasked(int row, int col)
        {
            RoiRect[] rects = MaskRects;
            if (rects == null || rects.Length == 0) return false;
            for (int i = 0; i < rects.Length; i++)
            {
                RoiRect rect = rects[i];
                if (row >= rect.Row1 && row <= rect.Row2 && col >= rect.Col1 && col <= rect.Col2)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 计算指定像素的带符号超阈偏差：正=亮缺陷超阈量，负=暗缺陷超阈量，0=未超阈或所属分区未启用。
        /// 供 tooltip 显示使用，阈值分段与局部背景残差都与曲面高度计算保持一致。
        /// </summary>
        public double ComputePixelExcess(int row, int col, double gray)
        {
            if (IsEmpty) return 0;
            GraySurfaceOptions options = Options;
            int referenceGray = options != null ? options.ReferenceGray : ReferenceGray;
            int upOffset = options != null ? options.UpGrayOffset : UpGrayOffset;
            int downOffset = options != null ? options.DownGrayOffset : DownGrayOffset;
            bool active = true;
            if (options != null && options.Segments != null && options.Segments.Count > 0)
            {
                active = false;
                List<GrayThresholdSegment> segments = options.Segments;
                for (int i = 0; i < segments.Count; i++)
                {
                    GrayThresholdSegment segment = segments[i];
                    if (row >= segment.Row1 && row <= segment.Row2 && col >= segment.Col1 && col <= segment.Col2)
                    {
                        active = segment.Enabled;
                        if (active)
                        {
                            referenceGray = segment.ReferenceGray;
                            upOffset = segment.UpGrayOffset;
                            downOffset = segment.DownGrayOffset;
                        }
                        break;
                    }
                }
            }
            if (options != null && options.Algorithm == GraySurfaceAlgorithm.FeatureMap)
                return ComputeFeatureScoreAt(row, col);
            if (!active) return 0;

            bool useResidual = options != null && options.UseLocalBackgroundResidual && SourceResidual != null;
            if (useResidual)
            {
                int localRow = row - SourceRow0;
                int localCol = col - SourceCol0;
                if (localRow < 0 || localRow >= SourceHeight || localCol < 0 || localCol >= SourceWidth)
                    return 0;
                int index = localRow * SourceWidth + localCol;
                if (index < 0 || index >= SourceResidual.Length) return 0;
                double residual = SourceResidual[index];
                if (double.IsNaN(residual) || double.IsInfinity(residual)) return 0;
                double bright = residual - upOffset;
                if (bright > 0) return bright;
                double dark = (-residual) - downOffset;
                if (dark > 0) return -dark;
                return 0;
            }

            double brightExcess = gray - (referenceGray + upOffset);
            if (brightExcess > 0) return brightExcess;
            double darkExcess = (referenceGray - downOffset) - gray;
            if (darkExcess > 0) return -darkExcess;
            return 0;
        }

        /// <summary>
        /// 特征模式原始像素得分：按 ROI 原像素坐标映射到工作分辨率特征图。
        /// </summary>
        public double ComputeFeatureScoreAt(int row, int col)
        {
            if (!TryMapFeatureCoords(row, col, out int index, out double _, out double _)) return 0;
            if (SourceFeature == null || index < 0 || index >= SourceFeature.Length) return 0;
            double value = SourceFeature[index];
            return double.IsNaN(value) || double.IsInfinity(value) ? 0 : value;
        }

        /// <summary>特征模式局部软饱和高度 z（工作分辨率最近邻取值）。</summary>
        public double ComputeFeatureHeightAt(int row, int col)
        {
            if (!TryMapFeatureCoords(row, col, out int index, out double _, out double _)) return 0;
            if (SourceFeatureHeight == null || index < 0 || index >= SourceFeatureHeight.Length) return 0;
            double value = SourceFeatureHeight[index];
            return double.IsNaN(value) || double.IsInfinity(value) ? 0 : value;
        }

        /// <summary>
        /// 读取特征模式像素的原始特征、局部高度与双线性插值局部参数；屏蔽或无效返回 false。
        /// </summary>
        public bool TryGetFeatureInfoAt(int row, int col, out double rawFeature, out double height,
            out GrayLocalParams local)
        {
            rawFeature = 0;
            height = 0;
            local = new GrayLocalParams();
            if (IsEmpty || IsSourcePixelMasked(row, col)) return false;
            int localRow = row - SourceRow0;
            int localCol = col - SourceCol0;
            if (localRow < 0 || localRow >= SourceHeight || localCol < 0 || localCol >= SourceWidth)
                return false;
            if (SourceGray != null)
            {
                int sourceIndex = localRow * SourceWidth + localCol;
                if (sourceIndex >= 0 && sourceIndex < SourceGray.Length)
                {
                    double sourceValue = SourceGray[sourceIndex];
                    if (double.IsNaN(sourceValue) || double.IsInfinity(sourceValue)) return false;
                }
            }
            if (!TryMapFeatureCoords(row, col, out int index, out double workCol, out double workRow))
                return false;
            if (FeatureValid != null && index >= 0 && index < FeatureValid.Length && !FeatureValid[index])
                return false;
            if (Masked != null && GridWidth > 0 && GridHeight > 0)
            {
                // 与 Normalizer 网格块 [gy*H/G,(gy+1)*H/G) 完全一致的反查
                int gridRow = (int)(((long)localRow + 1) * GridHeight - 1) / SourceHeight;
                int gridCol = (int)(((long)localCol + 1) * GridWidth - 1) / SourceWidth;
                if (gridRow < 0) gridRow = 0;
                else if (gridRow >= GridHeight) gridRow = GridHeight - 1;
                if (gridCol < 0) gridCol = 0;
                else if (gridCol >= GridWidth) gridCol = GridWidth - 1;
                if (gridRow < Masked.GetLength(0) && gridCol < Masked.GetLength(1) && Masked[gridRow, gridCol])
                    return false;
            }
            if (SourceFeature != null && index >= 0 && index < SourceFeature.Length)
            {
                double v = SourceFeature[index];
                if (!double.IsNaN(v) && !double.IsInfinity(v)) rawFeature = v;
            }
            if (SourceFeatureHeight != null && index >= 0 && index < SourceFeatureHeight.Length)
            {
                double z = SourceFeatureHeight[index];
                if (!double.IsNaN(z) && !double.IsInfinity(z)) height = z;
            }
            if (FeatureLocalField != null)
                FeatureLocalField.Sample(workCol, workRow, out local);
            return true;
        }

        private bool TryMapFeatureCoords(int row, int col, out int index, out double workCol, out double workRow)
        {
            index = -1;
            workCol = 0;
            workRow = 0;
            if (FeatureWidth <= 0 || FeatureHeight <= 0
                || (SourceFeature == null && SourceFeatureHeight == null))
                return false;
            int localRow = row - SourceRow0;
            int localCol = col - SourceCol0;
            if (localRow < 0 || localRow >= SourceHeight || localCol < 0 || localCol >= SourceWidth)
                return false;
            workCol = (localCol + 0.5) * FeatureWidth / (double)SourceWidth - 0.5;
            workRow = (localRow + 0.5) * FeatureHeight / (double)SourceHeight - 0.5;
            // 与 DownsampleExtrema 工作块 [wy*H/WH,(wy+1)*H/WH) 一致的反查
            int featureRow = (int)(((long)localRow + 1) * FeatureHeight - 1) / SourceHeight;
            int featureCol = (int)(((long)localCol + 1) * FeatureWidth - 1) / SourceWidth;
            if (featureRow < 0) featureRow = 0;
            else if (featureRow >= FeatureHeight) featureRow = FeatureHeight - 1;
            if (featureCol < 0) featureCol = 0;
            else if (featureCol >= FeatureWidth) featureCol = FeatureWidth - 1;
            index = featureRow * FeatureWidth + featureCol;
            return true;
        }

        /// <summary>当前数据是否使用原图特征增强算法。</summary>
        public bool IsFeatureMap
        {
            get { return Options != null && Options.Algorithm == GraySurfaceAlgorithm.FeatureMap; }
        }

        /// <summary>按整图行列读取 ROI 源灰度；非有限值按无效处理返回 0。</summary>
        public bool TryGetSourceGray(int row, int col, out double gray, out bool masked)
        {
            gray = 0;
            masked = false;
            int localRow = row - SourceRow0;
            int localCol = col - SourceCol0;
            if (localRow < 0 || localRow >= SourceHeight || localCol < 0 || localCol >= SourceWidth)
                return false;
            int index = localRow * SourceWidth + localCol;
            if (SourceGrayBytes != null && index < SourceGrayBytes.Length)
            {
                gray = SourceGrayBytes[index];
            }
            else if (SourceGray != null && index < SourceGray.Length)
            {
                double value = SourceGray[index];
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    masked = true;
                    return true;
                }
                gray = value;
            }
            else
            {
                return false;
            }
            if (IsSourcePixelMasked(row, col))
                masked = true;
            return true;
        }

        /// <summary>
        /// 把网格小数坐标（0..GridWidth-1 / 0..GridHeight-1）映射回整图像素，读取原始实际灰度。
        /// 网格顶点代表每个块的像素中心，因此按格心公式反算源像素坐标。
        /// </summary>
        public bool TryGetPixelAtGridFraction(double gridCol, double gridRow, out int row, out int col,
            out double gray, out bool masked, out double z)
        {
            row = 0;
            col = 0;
            gray = 0;
            masked = false;
            z = 0;
            bool hasBytes = SourceGrayBytes != null && SourceGrayBytes.Length >= SourceWidth * SourceHeight;
            bool hasFloats = SourceGray != null && SourceGray.Length >= SourceWidth * SourceHeight;
            if (IsEmpty || GridWidth <= 0 || GridHeight <= 0
                || SourceWidth <= 0 || SourceHeight <= 0 || (!hasBytes && !hasFloats))
                return false;
            if (double.IsNaN(gridCol) || double.IsNaN(gridRow)
                || double.IsInfinity(gridCol) || double.IsInfinity(gridRow))
                return false;

            double gx = Clamp(gridCol, 0, GridWidth - 1);
            double gy = Clamp(gridRow, 0, GridHeight - 1);
            int cellCol = Clamp((int)Math.Round(gx, MidpointRounding.AwayFromZero), 0, GridWidth - 1);
            int cellRow = Clamp((int)Math.Round(gy, MidpointRounding.AwayFromZero), 0, GridHeight - 1);

            double sourceCol = (gx + 0.5) * SourceWidth / GridWidth - 0.5;
            double sourceRow = (gy + 0.5) * SourceHeight / GridHeight - 0.5;
            int localCol = Clamp((int)Math.Round(sourceCol, MidpointRounding.AwayFromZero), 0, SourceWidth - 1);
            int localRow = Clamp((int)Math.Round(sourceRow, MidpointRounding.AwayFromZero), 0, SourceHeight - 1);
            int index = localRow * SourceWidth + localCol;

            row = SourceRow0 + localRow;
            col = SourceCol0 + localCol;
            if (hasBytes)
            {
                gray = SourceGrayBytes[index];
            }
            else
            {
                double value = SourceGray[index];
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    gray = 0;
                    masked = true;
                }
                else
                {
                    gray = value;
                }
            }
            if (IsSourcePixelMasked(row, col))
                masked = true;
            z = Heights != null && cellRow < Heights.GetLength(0) && cellCol < Heights.GetLength(1)
                ? Heights[cellRow, cellCol]
                : 0;
            return true;
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }

    /// <summary>三维灰度统计图显示模式。</summary>
    public enum GraySurfaceViewMode
    {
        /// <summary>原图模式：用原始输入图统计和显示（默认）。</summary>
        OriginalImage = 0,
        /// <summary>检测模式：用检测预处理后的图统计，并标注缺陷位置。</summary>
        Detection = 1
    }

    /// <summary>检测模式下需要标注的缺陷位置信息（原图像素坐标）。</summary>
    public sealed class GraySurfaceDefect
    {
        public int Index { get; set; }
        public string ClassName { get; set; }
        public string Polarity { get; set; }
        public double Row { get; set; }
        public double Column { get; set; }
        public double WidthPx { get; set; }
        public double HeightPx { get; set; }
    }

    /// <summary>分区阈值段：整图像素坐标闭区间，以及该分区的参考灰度与亮暗偏移。</summary>
    public sealed class GrayThresholdSegment
    {
        public int Row1 { get; set; }
        public int Col1 { get; set; }
        public int Row2 { get; set; }
        public int Col2 { get; set; }
        public int ReferenceGray { get; set; }
        public int UpGrayOffset { get; set; }
        public int DownGrayOffset { get; set; }
        public bool Enabled { get; set; }
    }

    /// <summary>曲面高度算法：阈值超阈偏差或原图局部特征增强。</summary>
    public enum GraySurfaceAlgorithm
    {
        /// <summary>按检测阈值计算亮/暗超阈偏差（检测模式）。</summary>
        ThresholdExcess = 0,
        /// <summary>背景平台化 + CLAHE 局部增强 + 边缘融合的特征山丘（原图模式）。</summary>
        FeatureMap = 1
    }

    /// <summary>曲面计算选项：算法、全局阈值、分区阈值段与局部背景残差开关。</summary>
    public sealed class GraySurfaceOptions
    {
        public GraySurfaceAlgorithm Algorithm { get; set; } = GraySurfaceAlgorithm.ThresholdExcess;
        public int ReferenceGray { get; set; } = 128;
        public int UpGrayOffset { get; set; } = 35;
        public int DownGrayOffset { get; set; } = 35;
        public bool UseLocalBackgroundResidual { get; set; }
        public bool PartitionMode { get; set; }
        public int PartitionCount { get; set; }
        public List<GrayThresholdSegment> Segments { get; set; } = new List<GrayThresholdSegment>();
    }

    /// <summary>三维曲面高度色带：暗超阈蓝→青，零高度中性灰，亮超阈黄→橙→红，均匀区不因零值被高亮。</summary>
    public static class GraySurfacePalette
    {
        private static readonly double[] Stops = { 0.0, 0.25, 0.5, 0.7, 0.85, 1.0 };
        private static readonly byte[][] Colors =
        {
            new byte[] { 40, 95, 235 },
            new byte[] { 0, 190, 230 },
            new byte[] { 150, 158, 168 },
            new byte[] { 255, 225, 60 },
            new byte[] { 255, 145, 35 },
            new byte[] { 240, 45, 40 }
        };

        /// <summary>按归一化值 t∈[0,1] 线性插值采样 RGB 颜色。</summary>
        public static void Sample(double t, out byte r, out byte g, out byte b)
        {
            if (double.IsNaN(t) || t < 0) t = 0;
            if (t > 1) t = 1;
            int segment = 0;
            while (segment < Stops.Length - 2 && t > Stops[segment + 1]) segment++;
            double span = Stops[segment + 1] - Stops[segment];
            double f = span <= 1e-9 ? 0 : (t - Stops[segment]) / span;
            byte[] a = Colors[segment];
            byte[] c = Colors[segment + 1];
            r = (byte)Math.Round(a[0] + (c[0] - a[0]) * f);
            g = (byte)Math.Round(a[1] + (c[1] - a[1]) * f);
            b = (byte)Math.Round(a[2] + (c[2] - a[2]) * f);
        }
    }
}
