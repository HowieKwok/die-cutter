using System;
using System.Collections.Generic;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 把 ROI 原始灰度转换为三维局部特征增强曲面：
    /// 调用 GrayAnomalyEnhancer 生成局部异常特征与高度，再按网格块聚合为 [-1,1] 高度。
    /// </summary>
    public static class GraySurfaceNormalizer
    {
        /// <summary>显示网格单边最大格数。</summary>
        public const int DefaultMaxGridSize = 128;

        [ThreadStatic]
        private static float[] tlsCellMagBuffer;
        [ThreadStatic]
        private static float[] tlsCellRawMagBuffer;
        [ThreadStatic]
        private static float[] tlsCellLineMagBuffer;
        [ThreadStatic]
        private static float[] tlsCellBlobMagBuffer;
        [ThreadStatic]
        private static GridBufferSet tlsGridBuffers;

        /// <summary>网格聚合缓冲集合：仅在 reuseBuffers=true 时按线程复用，语义与既有工作缓冲复用一致。</summary>
        private sealed class GridBufferSet
        {
            public int Rows;
            public int Cols;
            public double[] CellValues;
            public float[,] RawSnrGrid;
            public bool[,] MaskedGrid;
            public float[,] Heights;
            public float[,] LineHeightGrid;
            public float[,] BlobHeightGrid;
            public float[,] LineContrastGrid;
            public float[,] BlobContrastGrid;
            public float[,] Cos2Grid;
            public float[,] Sin2Grid;
            public float[,] CoherenceGrid;
            public float[,] SupportLengthGrid;
            public float[,] SupportRatioGrid;
            public float[,] LineScaleGrid;
            public float[,] BlobScaleGrid;
            public byte[,] DominantTypeGrid;
            public sbyte[,] PolarityGrid;
            public bool[,] HasStructureGrid;
            public float[,] CoarseBlobHeightGrid;
            public float[,] CoarseBlobContrastGrid;
            public float[,] CoarseBlobScaleGrid;
            public bool[,] HasCoarseBlobGrid;
        }

        private static GridBufferSet AcquireGridBuffers(int rows, int cols, bool hasStructure)
        {
            GridBufferSet b = tlsGridBuffers;
            if (b == null || b.Rows != rows || b.Cols != cols)
            {
                b = new GridBufferSet
                {
                    Rows = rows,
                    Cols = cols,
                    CellValues = new double[rows * cols],
                    RawSnrGrid = new float[rows, cols],
                    MaskedGrid = new bool[rows, cols],
                    Heights = new float[rows, cols]
                };
                tlsGridBuffers = b;
            }
            if (hasStructure && b.LineHeightGrid == null)
            {
                b.LineHeightGrid = new float[rows, cols];
                b.BlobHeightGrid = new float[rows, cols];
                b.LineContrastGrid = new float[rows, cols];
                b.BlobContrastGrid = new float[rows, cols];
                b.Cos2Grid = new float[rows, cols];
                b.Sin2Grid = new float[rows, cols];
                b.CoherenceGrid = new float[rows, cols];
                b.SupportLengthGrid = new float[rows, cols];
                b.SupportRatioGrid = new float[rows, cols];
                b.LineScaleGrid = new float[rows, cols];
                b.BlobScaleGrid = new float[rows, cols];
                b.DominantTypeGrid = new byte[rows, cols];
                b.PolarityGrid = new sbyte[rows, cols];
                b.HasStructureGrid = new bool[rows, cols];
                b.CoarseBlobHeightGrid = new float[rows, cols];
                b.CoarseBlobContrastGrid = new float[rows, cols];
                b.CoarseBlobScaleGrid = new float[rows, cols];
                b.HasCoarseBlobGrid = new bool[rows, cols];
            }
            return b;
        }

        private static void ClearGridBuffers(GridBufferSet b, bool hasStructure)
        {
            Array.Clear(b.RawSnrGrid, 0, b.RawSnrGrid.Length);
            Array.Clear(b.MaskedGrid, 0, b.MaskedGrid.Length);
            if (!hasStructure) return;
            Array.Clear(b.LineHeightGrid, 0, b.LineHeightGrid.Length);
            Array.Clear(b.BlobHeightGrid, 0, b.BlobHeightGrid.Length);
            Array.Clear(b.LineContrastGrid, 0, b.LineContrastGrid.Length);
            Array.Clear(b.BlobContrastGrid, 0, b.BlobContrastGrid.Length);
            Array.Clear(b.Cos2Grid, 0, b.Cos2Grid.Length);
            Array.Clear(b.Sin2Grid, 0, b.Sin2Grid.Length);
            Array.Clear(b.CoherenceGrid, 0, b.CoherenceGrid.Length);
            Array.Clear(b.SupportLengthGrid, 0, b.SupportLengthGrid.Length);
            Array.Clear(b.SupportRatioGrid, 0, b.SupportRatioGrid.Length);
            Array.Clear(b.LineScaleGrid, 0, b.LineScaleGrid.Length);
            Array.Clear(b.BlobScaleGrid, 0, b.BlobScaleGrid.Length);
            Array.Clear(b.DominantTypeGrid, 0, b.DominantTypeGrid.Length);
            Array.Clear(b.PolarityGrid, 0, b.PolarityGrid.Length);
            Array.Clear(b.HasStructureGrid, 0, b.HasStructureGrid.Length);
            Array.Clear(b.CoarseBlobHeightGrid, 0, b.CoarseBlobHeightGrid.Length);
            Array.Clear(b.CoarseBlobContrastGrid, 0, b.CoarseBlobContrastGrid.Length);
            Array.Clear(b.CoarseBlobScaleGrid, 0, b.CoarseBlobScaleGrid.Length);
            Array.Clear(b.HasCoarseBlobGrid, 0, b.HasCoarseBlobGrid.Length);
        }

        [ThreadStatic] private static double[] tlsCoarsePosMags;
        [ThreadStatic] private static double[] tlsCoarseNegMags;
        [ThreadStatic] private static double[] tlsCoarsePosHeights;
        [ThreadStatic] private static double[] tlsCoarseNegHeights;

        private static IntPtr PinRead(Array array, List<System.Runtime.InteropServices.GCHandle> pins)
        {
            if (array == null) return IntPtr.Zero;
            System.Runtime.InteropServices.GCHandle handle =
                System.Runtime.InteropServices.GCHandle.Alloc(array, System.Runtime.InteropServices.GCHandleType.Pinned);
            pins.Add(handle);
            return handle.AddrOfPinnedObject();
        }

        private static double[] RentCoarseDouble(ref double[] slot, int count)
        {
            double[] buf = slot;
            if (buf == null || buf.Length < count)
            {
                buf = new double[Math.Max(1, count)];
                slot = buf;
            }
            return buf;
        }

        private static float[] RentCellBuffer(float[] current, int length)
        {
            if (current == null || current.Length < length) return new float[length];
            return current;
        }

        private struct LocalMask
        {
            public int R1;
            public int R2;
            public int C1;
            public int C2;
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
        /// 生成局部特征增强曲面数据。source 必须是已裁剪的 ROI 灰度缓冲（byte 或 float）；
        /// maskRects 使用整图像素坐标。
        /// </summary>
        public static GraySurfaceData Build(GrayRoiSource source, IList<RoiRect> maskRects,
            int maxGrid = DefaultMaxGridSize,
            CancellationToken cancellationToken = default(CancellationToken),
            double contrast = GrayFeatureEnhancer.DefaultContrast,
            double roiBrightnessGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
            bool reuseBuffers = false, bool computeEnhanced = true,
            bool useNoiseThresholdScale = false,
            double noiseReferenceSigma = GrayAnomalyEnhancer.DefaultRoiNoiseSigma,
            double noiseCalibrationBandRatio = GrayAnomalyEnhancer.RoiNoiseCalibrationBandRatio,
            GrayProfileChannelOptions profileOptions = null,
            double weakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
            UnifiedScaleSpaceOptions unifiedScaleSpaceOptions = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (maxGrid < 1) maxGrid = DefaultMaxGridSize;
            if (source == null || source.Width <= 0 || source.Height <= 0)
                return CreateEmpty(null, null, 0, 0, 0, 0, 0, null);

            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            bool hasPointer = source.HasNativePointer && !source.PixelIsFloat;
            if (!hasBytes && !hasFloats && !hasPointer)
                return CreateEmpty(null, null, 0, 0, 0, 0, 0, null);
            byte[] byteGray = hasBytes ? source.GrayBytes : null;
            float[] floatGray = hasBytes ? null : source.Gray;

            List<RoiRect> clippedMasks = new List<RoiRect>();
            List<LocalMask> localMasks = new List<LocalMask>();
            List<RoiRect> localMaskRects = new List<RoiRect>();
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
                    localMaskRects.Add(new RoiRect(localR1, localC1, localR2, localC2));
                    clippedMasks.Add(new RoiRect(
                        source.Row0 + localR1, source.Col0 + localC1,
                        source.Row0 + localR2, source.Col0 + localC2));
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

            return BuildFeatureSurface(source, byteGray, floatGray, localMasks, localMaskRects,
                clippedMasks, gridWidth, gridHeight, contrast, roiBrightnessGray, cancellationToken,
                reuseBuffers, computeEnhanced, useNoiseThresholdScale, noiseReferenceSigma, noiseCalibrationBandRatio,
                profileOptions, weakSpotPeakThreshold, unifiedScaleSpaceOptions);
        }

        /// <summary>
        /// 调用 GrayAnomalyEnhancer 在低分辨率工作图上生成多通道异常特征与高度，
        /// 再按网格块聚合局部高度（块内取幅值前 10% 均值，符号取块内最大幅值像素），直接输出 [-1,1] 高度。
        /// </summary>
        private static GraySurfaceData BuildFeatureSurface(GrayRoiSource source, byte[] byteGray, float[] floatGray,
            List<LocalMask> localMasks, List<RoiRect> localMaskRects, List<RoiRect> clippedMasks,
            int gridWidth, int gridHeight, double contrast, double roiBrightnessGray, CancellationToken cancellationToken,
            bool reuseBuffers, bool computeEnhanced,
            bool useNoiseThresholdScale, double noiseReferenceSigma, double noiseCalibrationBandRatio,
            GrayProfileChannelOptions profileOptions = null,
            double weakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
            UnifiedScaleSpaceOptions unifiedScaleSpaceOptions = null)
        {
            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            GrayFeatureResult feature = GrayAnomalyEnhancer.Analyze(source, localMaskRects, cancellationToken, contrast,
                roiBrightnessGray, reuseBuffers, computeEnhanced, useNoiseThresholdScale,
                noiseReferenceSigma, noiseCalibrationBandRatio, profileOptions,
                weakSpotPeakThreshold, unifiedScaleSpaceOptions);
            if (feature == null || feature.Feature == null || feature.HeightMap == null
                || feature.Width <= 0 || feature.Height <= 0
                || feature.Feature.Length < feature.Width * feature.Height
                || feature.HeightMap.Length < feature.Width * feature.Height)
                return CreateEmpty(floatGray, byteGray, source.Row0, source.Col0, width, height, 0,
                    clippedMasks.ToArray());
            int featureWidth = feature.Width;
            int featureHeight = feature.Height;
            int gridCount = gridWidth * gridHeight;
            GrayStructureFrame structureFrame = feature.Signals == null ? null : feature.Signals.Structure;
            bool hasStructure = structureFrame != null
                && structureFrame.Width == featureWidth && structureFrame.Height == featureHeight;
            GridBufferSet gridBuf = reuseBuffers ? AcquireGridBuffers(gridHeight, gridWidth, hasStructure) : null;
            if (gridBuf != null) ClearGridBuffers(gridBuf, hasStructure);
            double[] cellValues = gridBuf != null ? gridBuf.CellValues : new double[gridCount];
            float[,] rawSnrGrid = gridBuf != null ? gridBuf.RawSnrGrid : new float[gridHeight, gridWidth];
            bool[,] maskedGrid = gridBuf != null ? gridBuf.MaskedGrid : new bool[gridHeight, gridWidth];
            double maxPositive = 0;
            double maxNegative = 0;
            int maskedPixelCount = CountMaskedPixels(localMasks);
            int invalidPixelCount = feature.InvalidPixelCount;
            int maxCellWidth = (featureWidth + gridWidth - 1) / gridWidth + 1;
            int maxCellHeight = (featureHeight + gridHeight - 1) / gridHeight + 1;
            int cellBufferLength = Math.Max(1, maxCellWidth * maxCellHeight);
            float[] featureMap = feature.Feature;
            float[] heightMap = feature.HeightMap;
            bool[] outputValidMap = feature.OutputValid;
            bool allValidFeature = feature.AllValid && outputValidMap != null;
            float[,] lineHeightGrid = hasStructure ? (gridBuf != null ? gridBuf.LineHeightGrid : new float[gridHeight, gridWidth]) : null;
            float[,] blobHeightGrid = hasStructure ? (gridBuf != null ? gridBuf.BlobHeightGrid : new float[gridHeight, gridWidth]) : null;
            float[,] lineContrastGrid = hasStructure ? (gridBuf != null ? gridBuf.LineContrastGrid : new float[gridHeight, gridWidth]) : null;
            float[,] blobContrastGrid = hasStructure ? (gridBuf != null ? gridBuf.BlobContrastGrid : new float[gridHeight, gridWidth]) : null;
            float[,] cos2Grid = hasStructure ? (gridBuf != null ? gridBuf.Cos2Grid : new float[gridHeight, gridWidth]) : null;
            float[,] sin2Grid = hasStructure ? (gridBuf != null ? gridBuf.Sin2Grid : new float[gridHeight, gridWidth]) : null;
            float[,] coherenceGrid = hasStructure ? (gridBuf != null ? gridBuf.CoherenceGrid : new float[gridHeight, gridWidth]) : null;
            float[,] supportLengthGrid = hasStructure ? (gridBuf != null ? gridBuf.SupportLengthGrid : new float[gridHeight, gridWidth]) : null;
            float[,] supportRatioGrid = hasStructure ? (gridBuf != null ? gridBuf.SupportRatioGrid : new float[gridHeight, gridWidth]) : null;
            float[,] lineScaleGrid = hasStructure ? (gridBuf != null ? gridBuf.LineScaleGrid : new float[gridHeight, gridWidth]) : null;
            float[,] blobScaleGrid = hasStructure ? (gridBuf != null ? gridBuf.BlobScaleGrid : new float[gridHeight, gridWidth]) : null;
            byte[,] dominantTypeGrid = hasStructure ? (gridBuf != null ? gridBuf.DominantTypeGrid : new byte[gridHeight, gridWidth]) : null;
            sbyte[,] polarityGrid = hasStructure ? (gridBuf != null ? gridBuf.PolarityGrid : new sbyte[gridHeight, gridWidth]) : null;
            bool[,] hasStructureGrid = hasStructure ? (gridBuf != null ? gridBuf.HasStructureGrid : new bool[gridHeight, gridWidth]) : null;
            float[,] coarseBlobHeightGrid = hasStructure ? (gridBuf != null ? gridBuf.CoarseBlobHeightGrid : new float[gridHeight, gridWidth]) : null;
            float[,] coarseBlobContrastGrid = hasStructure ? (gridBuf != null ? gridBuf.CoarseBlobContrastGrid : new float[gridHeight, gridWidth]) : null;
            float[,] coarseBlobScaleGrid = hasStructure ? (gridBuf != null ? gridBuf.CoarseBlobScaleGrid : new float[gridHeight, gridWidth]) : null;
            bool[,] hasCoarseBlobGrid = hasStructure ? (gridBuf != null ? gridBuf.HasCoarseBlobGrid : new bool[gridHeight, gridWidth]) : null;
            double[] rowMaxPositive = new double[gridHeight];
            double[] rowMaxNegative = new double[gridHeight];
            int[] rowMaskedCells = new int[gridHeight];

            float[] sLineHeight = hasStructure ? structureFrame.LineHeight : null;
            float[] sBlobHeight = hasStructure ? structureFrame.BlobHeight : null;
            float[] sLineContrastGray = hasStructure ? structureFrame.LineContrastGray : null;
            float[] sBlobContrastGray = hasStructure ? structureFrame.BlobContrastGray : null;
            float[] sOrientationCos2 = hasStructure ? structureFrame.OrientationCos2 : null;
            float[] sOrientationSin2 = hasStructure ? structureFrame.OrientationSin2 : null;
            float[] sCoherence = hasStructure ? structureFrame.Coherence : null;
            float[] sSupportLength = hasStructure ? structureFrame.SupportLength : null;
            float[] sSupportRatio = hasStructure ? structureFrame.SupportRatio : null;
            float[] sLineZ = hasStructure ? structureFrame.LineZ : null;
            byte[] sLineScale = hasStructure ? structureFrame.LineScale : null;
            float[] sBlobZ = hasStructure ? structureFrame.BlobZ : null;
            byte[] sBlobScale = hasStructure ? structureFrame.BlobScale : null;
            float[] sCombinedZ = hasStructure ? structureFrame.CombinedZ : null;
            byte[] sDominantType = hasStructure ? structureFrame.DominantType : null;
            sbyte[] sPolarity = hasStructure ? structureFrame.Polarity : null;
            float[,] heights = gridBuf != null ? gridBuf.Heights : new float[gridHeight, gridWidth];
            // 原生 v3 统一尺度空间数组可用且弱斑未关闭时，在同一网格遍历内完成粗尺度证据聚合与覆写，
            // 跳过 UnifiedScaleSpaceEvidence.Apply 的第二次整网格像素遍历
            double earlyWeakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                weakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            bool fusedUnified = hasStructure && !GrayHillDetectionParams.IsWeakSpotDisabled(earlyWeakPeak)
                && structureFrame.HasNativeUnified
                && structureFrame.UnifiedCoarseZ != null && structureFrame.UnifiedZ != null
                && structureFrame.UnifiedHeight != null && structureFrame.UnifiedDogScale != null
                && structureFrame.UnifiedCoarseZ.Length >= featureWidth * featureHeight
                && structureFrame.UnifiedZ.Length >= featureWidth * featureHeight
                && structureFrame.UnifiedHeight.Length >= featureWidth * featureHeight
                && structureFrame.UnifiedDogScale.Length >= featureWidth * featureHeight;
            float[] coarseZArr = fusedUnified ? structureFrame.UnifiedCoarseZ : null;
            byte[] dogScaleArr = fusedUnified ? structureFrame.UnifiedDogScale : null;
            float[] unifiedZArr = fusedUnified ? structureFrame.UnifiedZ : null;
            float[] unifiedHeightArr = fusedUnified ? structureFrame.UnifiedHeight : null;
            float[] workGrayArr = feature.WorkGray;
            float[] colProfileArr = feature.ColumnProfile;
            double coarseOverwriteRatio = unifiedScaleSpaceOptions != null
                && unifiedScaleSpaceOptions.CoarseOverwriteRatio > 0
                && !double.IsNaN(unifiedScaleSpaceOptions.CoarseOverwriteRatio)
                ? unifiedScaleSpaceOptions.CoarseOverwriteRatio
                : UnifiedScaleSpaceEvidence.CoarseOverwriteRatio;
            // 钉住只读特征数组，像素聚合循环走指针读取，避免逐像素数组边界检查
            List<System.Runtime.InteropServices.GCHandle> gridReadPins = new List<System.Runtime.InteropServices.GCHandle>(24);
            IntPtr pFeatureI = PinRead(featureMap, gridReadPins);
            IntPtr pHeightI = PinRead(heightMap, gridReadPins);
            IntPtr pLineHI = PinRead(sLineHeight, gridReadPins);
            IntPtr pBlobHI = PinRead(sBlobHeight, gridReadPins);
            IntPtr pLineCGI = PinRead(sLineContrastGray, gridReadPins);
            IntPtr pBlobCGI = PinRead(sBlobContrastGray, gridReadPins);
            IntPtr pCos2I = PinRead(sOrientationCos2, gridReadPins);
            IntPtr pSin2I = PinRead(sOrientationSin2, gridReadPins);
            IntPtr pCohI = PinRead(sCoherence, gridReadPins);
            IntPtr pSuppLenI = PinRead(sSupportLength, gridReadPins);
            IntPtr pSuppRatioI = PinRead(sSupportRatio, gridReadPins);
            IntPtr pLineZI = PinRead(sLineZ, gridReadPins);
            IntPtr pLineScaleI = PinRead(sLineScale, gridReadPins);
            IntPtr pBlobZI = PinRead(sBlobZ, gridReadPins);
            IntPtr pBlobScaleI = PinRead(sBlobScale, gridReadPins);
            IntPtr pCombinedZI = PinRead(sCombinedZ, gridReadPins);
            IntPtr pDomTypeI = PinRead(sDominantType, gridReadPins);
            IntPtr pPolarityI = PinRead(sPolarity, gridReadPins);
            IntPtr pCoarseZI = PinRead(coarseZArr, gridReadPins);
            IntPtr pDogScaleI = PinRead(dogScaleArr, gridReadPins);
            IntPtr pWorkGrayI = PinRead(workGrayArr, gridReadPins);
            IntPtr pColProfileI = PinRead(colProfileArr, gridReadPins);
            try
            {
            // 网格聚合按行并行：并行度按网格总格数动态缩放，小网格自动退回串行
            ParallelWork.RunByWork(gridHeight, gridCount, 1024, cancellationToken, gy =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                tlsCellMagBuffer = RentCellBuffer(tlsCellMagBuffer, cellBufferLength);
                tlsCellRawMagBuffer = RentCellBuffer(tlsCellRawMagBuffer, cellBufferLength);
                float[] cellMagBuffer = tlsCellMagBuffer;
                float[] cellRawMagBuffer = tlsCellRawMagBuffer;
                tlsCellLineMagBuffer = RentCellBuffer(tlsCellLineMagBuffer, cellBufferLength);
                tlsCellBlobMagBuffer = RentCellBuffer(tlsCellBlobMagBuffer, cellBufferLength);
                float[] cellLineMagBuffer = tlsCellLineMagBuffer;
                float[] cellBlobMagBuffer = tlsCellBlobMagBuffer;
                double[] coarsePosMags = null, coarseNegMags = null, coarsePosHeights = null, coarseNegHeights = null;
                if (fusedUnified)
                {
                    coarsePosMags = RentCoarseDouble(ref tlsCoarsePosMags, cellBufferLength);
                    coarseNegMags = RentCoarseDouble(ref tlsCoarseNegMags, cellBufferLength);
                    coarsePosHeights = RentCoarseDouble(ref tlsCoarsePosHeights, cellBufferLength);
                    coarseNegHeights = RentCoarseDouble(ref tlsCoarseNegHeights, cellBufferLength);
                }
                double localMaxPositive = 0;
                double localMaxNegative = 0;
                int localMaskedCells = 0;
                int rStart = gy * height / gridHeight;
                int rEnd = (gy + 1) * height / gridHeight;
                if (rEnd <= rStart) rEnd = Math.Min(height, rStart + 1);
                int frStart = gy * featureHeight / gridHeight;
                int frEnd = (gy + 1) * featureHeight / gridHeight;
                if (frEnd <= frStart) frEnd = Math.Min(featureHeight, frStart + 1);
                if (frStart >= featureHeight) frStart = featureHeight - 1;
                if (frEnd > featureHeight) frEnd = featureHeight;
                for (int gx = 0; gx < gridWidth; gx++)
                {
                    int cStart = gx * width / gridWidth;
                    int cEnd = (gx + 1) * width / gridWidth;
                    if (cEnd <= cStart) cEnd = Math.Min(width, cStart + 1);
                    int fcStart = gx * featureWidth / gridWidth;
                    int fcEnd = (gx + 1) * featureWidth / gridWidth;
                    if (fcEnd <= fcStart) fcEnd = Math.Min(featureWidth, fcStart + 1);
                    if (fcStart >= featureWidth) fcStart = featureWidth - 1;
                    if (fcEnd > featureWidth) fcEnd = featureWidth;

                    bool cellMasked = false;
                    if (localMasks.Count > 0)
                    {
                        for (int m = 0; m < localMasks.Count; m++)
                        {
                            LocalMask mask = localMasks[m];
                            if (mask.R1 < rEnd && mask.R2 >= rStart && mask.C1 < cEnd && mask.C2 >= cStart)
                            {
                                cellMasked = true;
                                break;
                            }
                        }
                    }

                    int cellIndex = gy * gridWidth + gx;
                    if (fusedUnified)
                    {
                        coarseBlobHeightGrid[gy, gx] = 0f;
                        coarseBlobContrastGrid[gy, gx] = 0f;
                        coarseBlobScaleGrid[gy, gx] = 0f;
                        hasCoarseBlobGrid[gy, gx] = false;
                    }
                    if (cellMasked)
                    {
                        maskedGrid[gy, gx] = true;
                        localMaskedCells++;
                        cellValues[cellIndex] = 0;
                        if (fusedUnified) rawSnrGrid[gy, gx] = 0f;
                        continue;
                    }

                    int cellPixelCapacity = (frEnd - frStart) * (fcEnd - fcStart);
                    bool useCellBuffers = cellPixelCapacity > 10;
                    int nz = 0;
                    int rawNz = 0;
                    double maxAbs = 0;
                    double maxSigned = 0;
                    double rawMaxAbs = 0;
                    double rawMaxSigned = 0;
                    double cellRawPos = 0;
                    double cellRawNeg = 0;
                    bool cellHasInvalid = false;
                    int cellBufferLimit = cellMagBuffer.Length;
                    int lineNz = 0;
                    int blobNz = 0;
                    double lineMaxAbs = 0, lineMaxSigned = 0, blobMaxAbs = 0, blobMaxSigned = 0;
                    double lineContrastAbs = 0, lineContrastSigned = 0, blobContrastAbs = 0, blobContrastSigned = 0;
                    double sumCos2 = 0, sumSin2 = 0, sumCoh = 0, sumSuppLen = 0, sumSuppRatio = 0;
                    double sumLineW = 0, sumLineScale = 0, sumBlobW = 0, sumBlobScale = 0;
                    double structMaxAbs = 0;
                    byte cellDomType = 0;
                    sbyte cellPolarity = 0;
                    int coarsePosCount = 0, coarseNegCount = 0;
                    double coarsePosMaxAbs = 0, coarseNegMaxAbs = 0;
                    double coarsePosContrast = 0, coarseNegContrast = 0;
                    double coarsePosScale = 0, coarseNegScale = 0;
                    unsafe
                    {
                    float* pFeature = (float*)pFeatureI;
                    float* pHeight = (float*)pHeightI;
                    float* pLineH = (float*)pLineHI;
                    float* pBlobH = (float*)pBlobHI;
                    float* pLineCG = (float*)pLineCGI;
                    float* pBlobCG = (float*)pBlobCGI;
                    float* pCos2 = (float*)pCos2I;
                    float* pSin2 = (float*)pSin2I;
                    float* pCoh = (float*)pCohI;
                    float* pSuppLen = (float*)pSuppLenI;
                    float* pSuppRatio = (float*)pSuppRatioI;
                    float* pLineZ = (float*)pLineZI;
                    byte* pLineScale = (byte*)pLineScaleI;
                    float* pBlobZ = (float*)pBlobZI;
                    byte* pBlobScale = (byte*)pBlobScaleI;
                    float* pCombinedZ = (float*)pCombinedZI;
                    byte* pDomType = (byte*)pDomTypeI;
                    sbyte* pPolarity = (sbyte*)pPolarityI;
                    float* pCoarseZ = (float*)pCoarseZI;
                    byte* pDogScale = (byte*)pDogScaleI;
                    float* pWorkGray = (float*)pWorkGrayI;
                    float* pColProfile = (float*)pColProfileI;
                    for (int r = frStart; r < frEnd && !cellHasInvalid; r++)
                    {
                        int rowOffset = r * featureWidth;
                        for (int c = fcStart; c < fcEnd; c++)
                        {
                            int featureIndex = rowOffset + c;
                            if (!allValidFeature && outputValidMap != null && featureIndex < outputValidMap.Length
                                && !outputValidMap[featureIndex])
                            {
                                cellHasInvalid = true;
                                break;
                            }
                            if (fusedUnified)
                            {
                                double cz = pCoarseZ[featureIndex];
                                if (cz > 0)
                                {
                                    coarsePosMags[coarsePosCount] = cz;
                                    coarsePosHeights[coarsePosCount] = Math.Abs(GrayStructureScoreAdapter.ZToHeight(cz));
                                    if (cz > coarsePosMaxAbs)
                                    {
                                        coarsePosMaxAbs = cz;
                                        coarsePosScale = pDogScale[featureIndex];
                                        coarsePosContrast = pWorkGray[featureIndex] - pColProfile[c];
                                    }
                                    coarsePosCount++;
                                }
                                else if (cz < 0)
                                {
                                    double mag = -cz;
                                    coarseNegMags[coarseNegCount] = mag;
                                    coarseNegHeights[coarseNegCount] = Math.Abs(GrayStructureScoreAdapter.ZToHeight(cz));
                                    if (mag > coarseNegMaxAbs)
                                    {
                                        coarseNegMaxAbs = mag;
                                        coarseNegScale = pDogScale[featureIndex];
                                        coarseNegContrast = pWorkGray[featureIndex] - pColProfile[c];
                                    }
                                    coarseNegCount++;
                                }
                            }
                            double rawValue = pFeature[featureIndex];
                            if (allValidFeature || (!double.IsNaN(rawValue) && !double.IsInfinity(rawValue)))
                            {
                                if (rawValue > cellRawPos) cellRawPos = rawValue;
                                else if (rawValue < 0 && -rawValue > cellRawNeg) cellRawNeg = -rawValue;
                                double rawAbs = Math.Abs(rawValue);
                                if (rawAbs > 0 && rawNz < cellBufferLimit)
                                {
                                    if (useCellBuffers) cellRawMagBuffer[rawNz] = (float)rawAbs;
                                    rawNz++;
                                    if (rawAbs > rawMaxAbs)
                                    {
                                        rawMaxAbs = rawAbs;
                                        rawMaxSigned = rawValue;
                                    }
                                }
                            }
                            double value = pHeight[featureIndex];
                            if (!allValidFeature && (double.IsNaN(value) || double.IsInfinity(value))) continue;
                            double abs = Math.Abs(value);
                            if (abs > 0 && nz < cellBufferLimit)
                            {
                                if (useCellBuffers) cellMagBuffer[nz] = (float)abs;
                                nz++;
                                if (abs > maxAbs)
                                {
                                    maxAbs = abs;
                                    maxSigned = value;
                                }
                            }
                            if (hasStructure)
                            {
                                float lh = pLineH[featureIndex];
                                double lah = Math.Abs(lh);
                                if (lah > 0 && lineNz < cellBufferLimit)
                                {
                                    if (useCellBuffers) cellLineMagBuffer[lineNz] = (float)lah;
                                    lineNz++;
                                    if (lah > lineMaxAbs) { lineMaxAbs = lah; lineMaxSigned = lh; }
                                }
                                float bh = pBlobH[featureIndex];
                                double bah = Math.Abs(bh);
                                if (bah > 0 && blobNz < cellBufferLimit)
                                {
                                    if (useCellBuffers) cellBlobMagBuffer[blobNz] = (float)bah;
                                    blobNz++;
                                    if (bah > blobMaxAbs) { blobMaxAbs = bah; blobMaxSigned = bh; }
                                }
                                float lc = pLineCG[featureIndex];
                                double lca = Math.Abs(lc);
                                if (lca > lineContrastAbs) { lineContrastAbs = lca; lineContrastSigned = lc; }
                                float bc = pBlobCG[featureIndex];
                                double bca = Math.Abs(bc);
                                if (bca > blobContrastAbs) { blobContrastAbs = bca; blobContrastSigned = bc; }
                                double lw = Math.Abs(pLineZ[featureIndex]);
                                if (lw > 0)
                                {
                                    double c2 = pCos2[featureIndex];
                                    double s2 = pSin2[featureIndex];
                                    sumCos2 += c2 * lw;
                                    sumSin2 += s2 * lw;
                                    sumCoh += pCoh[featureIndex] * lw;
                                    sumSuppLen += pSuppLen[featureIndex] * lw;
                                    sumSuppRatio += pSuppRatio[featureIndex] * lw;
                                    sumLineScale += pLineScale[featureIndex] * lw;
                                    sumLineW += lw;
                                }
                                double bw = Math.Abs(pBlobZ[featureIndex]);
                                if (bw > 0)
                                {
                                    sumBlobScale += pBlobScale[featureIndex] * bw;
                                    sumBlobW += bw;
                                }
                                double cw = Math.Abs(pCombinedZ[featureIndex]);
                                if (cw > structMaxAbs)
                                {
                                    structMaxAbs = cw;
                                    cellDomType = pDomType[featureIndex];
                                    cellPolarity = pPolarity[featureIndex];
                                }
                            }
                        }
                    }
                    }
                    if (cellHasInvalid)
                    {
                        maskedGrid[gy, gx] = true;
                        localMaskedCells++;
                        cellValues[cellIndex] = 0;
                        if (fusedUnified) rawSnrGrid[gy, gx] = 0f;
                        continue;
                    }
                    // 原始响应网格与高度网格在同一次格子遍历中完成聚合
                    if (rawNz > 0)
                    {
                        int rawTopCount = Math.Max(1, (rawNz + 9) / 10);
                        double rawMagnitude;
                        if (rawTopCount == 1)
                        {
                            rawMagnitude = rawMaxAbs;
                        }
                        else
                        {
                            SmallSortAscending(cellRawMagBuffer, rawNz);
                            double rawSum = 0;
                            for (int i = rawNz - rawTopCount; i < rawNz; i++) rawSum += cellRawMagBuffer[i];
                            rawMagnitude = rawSum / rawTopCount;
                        }
                        rawSnrGrid[gy, gx] = (float)(rawMaxSigned >= 0 ? rawMagnitude : -rawMagnitude);
                    }
                    if (nz == 0)
                    {
                        cellValues[cellIndex] = 0;
                    }
                    else
                    {
                        if (cellRawPos > localMaxPositive) localMaxPositive = cellRawPos;
                        if (cellRawNeg > localMaxNegative) localMaxNegative = cellRawNeg;
                        int topCount = Math.Max(1, (nz + 9) / 10);
                        double magnitude;
                        if (topCount == 1)
                        {
                            // 取绝对值最大一个，与排序后取最后一个元素完全等价
                            magnitude = maxAbs;
                        }
                        else
                        {
                            SmallSortAscending(cellMagBuffer, nz);
                            double sum = 0;
                            for (int i = nz - topCount; i < nz; i++) sum += cellMagBuffer[i];
                            magnitude = sum / topCount;
                        }
                        double signedValue = maxSigned >= 0 ? magnitude : -magnitude;
                        cellValues[cellIndex] = signedValue;
                        if (hasStructure)
                        {
                            lineHeightGrid[gy, gx] = AggregateTopMagnitude(cellLineMagBuffer, lineNz, lineMaxSigned, lineMaxAbs);
                            blobHeightGrid[gy, gx] = AggregateTopMagnitude(cellBlobMagBuffer, blobNz, blobMaxSigned, blobMaxAbs);
                            lineContrastGrid[gy, gx] = (float)lineContrastSigned;
                            blobContrastGrid[gy, gx] = (float)blobContrastSigned;
                            if (sumLineW > 1e-9)
                            {
                                double c2 = sumCos2 / sumLineW;
                                double s2 = sumSin2 / sumLineW;
                                double len = Math.Sqrt(c2 * c2 + s2 * s2);
                                if (len > 1e-9) { c2 /= len; s2 /= len; }
                                cos2Grid[gy, gx] = (float)c2;
                                sin2Grid[gy, gx] = (float)s2;
                                coherenceGrid[gy, gx] = (float)(sumCoh / sumLineW);
                                supportLengthGrid[gy, gx] = (float)(sumSuppLen / sumLineW);
                                supportRatioGrid[gy, gx] = (float)(sumSuppRatio / sumLineW);
                                lineScaleGrid[gy, gx] = (float)(sumLineScale / sumLineW);
                            }
                            if (sumBlobW > 1e-9)
                                blobScaleGrid[gy, gx] = (float)(sumBlobScale / sumBlobW);
                            dominantTypeGrid[gy, gx] = cellDomType;
                            polarityGrid[gy, gx] = cellPolarity;
                            hasStructureGrid[gy, gx] = structMaxAbs > 1e-9;
                        }
                    }
                    if (fusedUnified)
                    {
                        double posTop = UnifiedScaleSpaceEvidence.TopTenMean(coarsePosMags, coarsePosCount);
                        double negTop = UnifiedScaleSpaceEvidence.TopTenMean(coarseNegMags, coarseNegCount);
                        bool light = posTop >= negTop;
                        double coarseRawTop = light ? posTop : negTop;
                        double coarseHeightTop = UnifiedScaleSpaceEvidence.TopTenMean(
                            light ? coarsePosHeights : coarseNegHeights, light ? coarsePosCount : coarseNegCount);
                        double coarseContrastAtMax = light ? coarsePosContrast : coarseNegContrast;
                        double coarseScaleAtMax = light ? coarsePosScale : coarseNegScale;
                        double fineRawMag = Math.Abs((double)rawSnrGrid[gy, gx]);
                        bool coarseDominates = coarseRawTop > fineRawMag * coarseOverwriteRatio && coarseRawTop > 0.1;
                        double fineZ = cellValues[cellIndex];
                        if (fineZ > 1) fineZ = 1;
                        if (fineZ < -1) fineZ = -1;
                        float fineHeightValue = (float)fineZ;
                        if (coarseDominates)
                        {
                            double coarseSign = light ? 1.0 : -1.0;
                            if (Math.Abs((double)fineHeightValue) >= GrayHillDetectionParams.ObviousnessReferenceThreshold
                                && (double)fineHeightValue * coarseSign < 0)
                                coarseDominates = false;
                        }
                        if (coarseRawTop > 0.1 && coarseHeightTop > 1e-6)
                        {
                            hasCoarseBlobGrid[gy, gx] = true;
                            coarseBlobHeightGrid[gy, gx] = (float)(light ? coarseHeightTop : -coarseHeightTop);
                            coarseBlobContrastGrid[gy, gx] = (float)(light ? Math.Abs(coarseContrastAtMax) : -Math.Abs(coarseContrastAtMax));
                            coarseBlobScaleGrid[gy, gx] = 4f + (float)coarseScaleAtMax;
                        }
                        if (coarseDominates)
                        {
                            rawSnrGrid[gy, gx] = (float)(light ? coarseRawTop : -coarseRawTop);
                            cellValues[cellIndex] = light ? coarseHeightTop : -coarseHeightTop;
                        }
                    }
                }
                rowMaxPositive[gy] = localMaxPositive;
                rowMaxNegative[gy] = localMaxNegative;
                rowMaskedCells[gy] = localMaskedCells;
            });
            }
            finally
            {
                for (int i = 0; i < gridReadPins.Count; i++)
                    if (gridReadPins[i].IsAllocated) gridReadPins[i].Free();
            }
            int maskedCellCount = 0;
            for (int gy = 0; gy < gridHeight; gy++)
            {
                if (rowMaxPositive[gy] > maxPositive) maxPositive = rowMaxPositive[gy];
                if (rowMaxNegative[gy] > maxNegative) maxNegative = rowMaxNegative[gy];
                maskedCellCount += rowMaskedCells[gy];
            }

            int ignoredCount = Math.Min(pixelCount, maskedPixelCount + invalidPixelCount);
            int validCount = pixelCount - ignoredCount;
            int unmaskedCellCount = gridCount - maskedCellCount;
            if (unmaskedCellCount <= 0 || validCount <= 0)
                return CreateEmpty(floatGray, byteGray, source.Row0, source.Col0, width, height,
                    ignoredCount, clippedMasks.ToArray());

            bool anyNonZero = false;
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
                    double z = cellValues[gy * gridWidth + gx];
                    if (z > 1) z = 1;
                    if (z < -1) z = -1;
                    heights[gy, gx] = (float)z;
                    if (Math.Abs(z) > 1e-9) anyNonZero = true;
                }
            }

            bool sameContrast = Math.Abs(contrast - GrayFeatureEnhancer.DefaultContrast) < 1e-12;
            float[,] detectHeights = sameContrast ? heights : AggregateHeightGrid(
                feature.DetectHeightMap ?? feature.HeightMap, outputValidMap, featureWidth, featureHeight,
                gridWidth, gridHeight, maskedGrid, cancellationToken);
            GrayLocalField localField = feature.LocalField;
            GrayStructureGrid structureGrid = null;
            if (hasStructure)
            {
                structureGrid = new GrayStructureGrid
                {
                    Width = gridWidth,
                    Height = gridHeight,
                    LineHeight = lineHeightGrid,
                    BlobHeight = blobHeightGrid,
                    LineContrast = lineContrastGrid,
                    BlobContrast = blobContrastGrid,
                    OrientationCos2 = cos2Grid,
                    OrientationSin2 = sin2Grid,
                    Coherence = coherenceGrid,
                    SupportLength = supportLengthGrid,
                    SupportRatio = supportRatioGrid,
                    LineScale = lineScaleGrid,
                    BlobScale = blobScaleGrid,
                    DominantType = dominantTypeGrid,
                    Polarity = polarityGrid,
                    HasStructure = hasStructureGrid,
                    CoarseBlobHeight = coarseBlobHeightGrid,
                    CoarseBlobContrast = coarseBlobContrastGrid,
                    CoarseBlobScale = coarseBlobScaleGrid,
                    HasCoarseBlob = hasCoarseBlobGrid
                };
            }
            GraySurfaceData result = new GraySurfaceData
            {
                GridWidth = gridWidth,
                GridHeight = gridHeight,
                SourceRow0 = source.Row0,
                SourceCol0 = source.Col0,
                SourceWidth = width,
                SourceHeight = height,
                Heights = heights,
                DetectHeights = detectHeights,
                DetectRawSnr = rawSnrGrid,
                Masked = maskedGrid,
                SourceGray = floatGray,
                SourceGrayBytes = byteGray,
                SourceFeature = featureMap,
                SourceFeatureHeight = heightMap,
                FeatureValid = feature.OutputValid,
                SourceWorkGray = feature.WorkGray,
                SourceColumnProfile = feature.ColumnProfile,
                RoiBrightnessGray = feature.RoiBrightnessGray > 0
                    ? feature.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray,
                RoiBrightnessGrayReason = feature.RoiBrightnessGrayReason ?? "",
                ThresholdScale = feature.ThresholdScale > 0 ? feature.ThresholdScale : 1.0,
                RoiNoiseSigma = feature.RoiNoiseSigma,
                ThresholdScaleReason = feature.ThresholdScaleReason ?? "",
                ProfileEvidence = feature.Signals == null ? null : feature.Signals.Profile,
                StructureGrid = structureGrid,
                FeatureLocalField = localField,
                FeatureWidth = featureWidth,
                FeatureHeight = featureHeight,
                SourceEnhancedGray = feature.EnhancedGray,
                EnhancedWidth = featureWidth,
                EnhancedHeight = featureHeight,
                MaskRects = clippedMasks.ToArray(),
                MaxPositiveExcess = maxPositive,
                MaxNegativeExcess = maxNegative,
                ValidPixelCount = validCount,
                MaskedPixelCount = ignoredCount,
                IsEmpty = false,
                IsFlat = !anyNonZero,
                FeatureDeadbandLow = localField != null ? localField.DeadbandLowMedian : feature.DeadbandLow,
                FeatureDeadbandLowMin = localField != null ? localField.DeadbandLowMin : feature.DeadbandLow,
                FeatureDeadbandLowMax = localField != null ? localField.DeadbandLowMax : feature.DeadbandLow,
                FeatureDeadbandHigh = localField != null ? localField.DeadbandHighMedian : feature.DeadbandHigh,
                FeatureDeadbandHighMin = localField != null ? localField.DeadbandHighMin : feature.DeadbandHigh,
                FeatureDeadbandHighMax = localField != null ? localField.DeadbandHighMax : feature.DeadbandHigh,
                FeatureEdgeGate = localField != null ? localField.EdgeGateMedian : feature.EdgeGate,
                FeatureEdgeGateMin = localField != null ? localField.EdgeGateMin : feature.EdgeGate,
                FeatureEdgeGateMax = localField != null ? localField.EdgeGateMax : feature.EdgeGate,
                FeatureNoiseSigma = localField != null ? localField.SigmaMedian : feature.NoiseSigma
            };
            if (hasStructure && structureFrame.HasNativeUnified
                && structureFrame.UnifiedCoarseZ != null && structureFrame.UnifiedZ != null
                && structureFrame.UnifiedHeight != null && structureFrame.UnifiedDogScale != null
                && structureFrame.UnifiedCoarseZ.Length >= featureWidth * featureHeight
                && structureFrame.UnifiedZ.Length >= featureWidth * featureHeight
                && structureFrame.UnifiedHeight.Length >= featureWidth * featureHeight
                && structureFrame.UnifiedDogScale.Length >= featureWidth * featureHeight)
            {
                result.NativeUnifiedCoarseZ = structureFrame.UnifiedCoarseZ;
                result.NativeUnifiedZ = structureFrame.UnifiedZ;
                result.NativeUnifiedHeight = structureFrame.UnifiedHeight;
                result.NativeUnifiedDogScale = structureFrame.UnifiedDogScale;
            }
            if (fusedUnified)
            {
                result.SourceFeature = unifiedZArr;
                result.SourceFeatureHeight = unifiedHeightArr;
                result.UnifiedEvidenceApplied = true;
            }
            UnifiedScaleSpaceEvidence.Apply(result, weakSpotPeakThreshold, unifiedScaleSpaceOptions);
            return result;
        }

        /// <summary>用坐标压缩法计算 ROI 局部屏蔽矩形并集覆盖的像素数。</summary>
        private static int CountMaskedPixels(List<LocalMask> masks)
        {
            if (masks == null || masks.Count == 0) return 0;
            List<int> rowEdges = new List<int>();
            List<int> colEdges = new List<int>();
            for (int i = 0; i < masks.Count; i++)
            {
                LocalMask mask = masks[i];
                rowEdges.Add(mask.R1);
                rowEdges.Add(mask.R2 + 1);
                colEdges.Add(mask.C1);
                colEdges.Add(mask.C2 + 1);
            }
            rowEdges.Sort();
            colEdges.Sort();
            long total = 0;
            for (int r = 0; r < rowEdges.Count - 1; r++)
            {
                int r0 = rowEdges[r];
                int r1 = rowEdges[r + 1];
                if (r1 <= r0) continue;
                for (int c = 0; c < colEdges.Count - 1; c++)
                {
                    int c0 = colEdges[c];
                    int c1 = colEdges[c + 1];
                    if (c1 <= c0) continue;
                    bool covered = false;
                    for (int m = 0; m < masks.Count; m++)
                    {
                        LocalMask mask = masks[m];
                        if (mask.R1 <= r0 && mask.R2 >= r1 - 1 && mask.C1 <= c0 && mask.C2 >= c1 - 1)
                        {
                            covered = true;
                            break;
                        }
                    }
                    if (covered) total += (long)(r1 - r0) * (c1 - c0);
                }
            }
            return total > int.MaxValue ? int.MaxValue : (int)total;
        }

        /// <summary>按与显示网格相同的块聚合规则生成判定高度网格（对比度无关基线高度）。</summary>
        private static float AggregateTopMagnitude(float[] magBuffer, int count, double maxSigned, double maxAbs)
        {
            if (count <= 0) return 0f;
            int topCount = Math.Max(1, (count + 9) / 10);
            double magnitude;
            if (topCount == 1)
            {
                // 与排序后取最大值完全等价，省去每格排序
                magnitude = (float)maxAbs;
            }
            else
            {
                SmallSortAscending(magBuffer, count);
                double sum = 0;
                for (int i = count - topCount; i < count; i++) sum += magBuffer[i];
                magnitude = sum / topCount;
            }
            return (float)(maxSigned >= 0 ? magnitude : -magnitude);
        }

        /// <summary>小数组升序插入排序：与 Array.Sort 产生相同升序结果，避免每格排序调用开销。</summary>
        private static void SmallSortAscending(float[] data, int count)
        {
            for (int i = 1; i < count; i++)
            {
                float v = data[i];
                int j = i - 1;
                while (j >= 0 && data[j] > v)
                {
                    data[j + 1] = data[j];
                    j--;
                }
                data[j + 1] = v;
            }
        }

        private static float[,] AggregateHeightGrid(float[] heightMap, bool[] outputValidMap,
            int featureWidth, int featureHeight, int gridWidth, int gridHeight, bool[,] maskedGrid,
            CancellationToken cancellationToken)
        {
            float[,] result = new float[gridHeight, gridWidth];
            if (heightMap == null || featureWidth <= 0 || featureHeight <= 0 || gridWidth <= 0 || gridHeight <= 0)
                return result;
            int maxCellWidth = (featureWidth + gridWidth - 1) / gridWidth + 1;
            int maxCellHeight = (featureHeight + gridHeight - 1) / gridHeight + 1;
            int cellBufferLength = Math.Max(1, maxCellWidth * maxCellHeight);
            ParallelWork.RunByWork(gridHeight, gridWidth * gridHeight, 1024, cancellationToken, gy =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                float[] cellMagBuffer = new float[cellBufferLength];
                int frStart = gy * featureHeight / gridHeight;
                int frEnd = (gy + 1) * featureHeight / gridHeight;
                if (frEnd <= frStart) frEnd = Math.Min(featureHeight, frStart + 1);
                if (frStart >= featureHeight) frStart = featureHeight - 1;
                if (frEnd > featureHeight) frEnd = featureHeight;
                for (int gx = 0; gx < gridWidth; gx++)
                {
                    if (maskedGrid != null && maskedGrid[gy, gx]) continue;
                    int fcStart = gx * featureWidth / gridWidth;
                    int fcEnd = (gx + 1) * featureWidth / gridWidth;
                    if (fcEnd <= fcStart) fcEnd = Math.Min(featureWidth, fcStart + 1);
                    if (fcStart >= featureWidth) fcStart = featureWidth - 1;
                    if (fcEnd > featureWidth) fcEnd = featureWidth;
                    int nz = 0;
                    double maxAbs = 0;
                    double maxSigned = 0;
                    bool cellHasInvalid = false;
                    for (int r = frStart; r < frEnd; r++)
                    {
                        int rowOffset = r * featureWidth;
                        for (int c = fcStart; c < fcEnd; c++)
                        {
                            int featureIndex = rowOffset + c;
                            if (outputValidMap != null && featureIndex < outputValidMap.Length
                                && !outputValidMap[featureIndex])
                            {
                                cellHasInvalid = true;
                                break;
                            }
                            double value = heightMap[featureIndex];
                            if (double.IsNaN(value) || double.IsInfinity(value)) continue;
                            double abs = Math.Abs(value);
                            if (abs > 0 && nz < cellBufferLength)
                            {
                                cellMagBuffer[nz++] = (float)abs;
                                if (abs > maxAbs)
                                {
                                    maxAbs = abs;
                                    maxSigned = value;
                                }
                            }
                        }
                        if (cellHasInvalid) break;
                    }
                    if (cellHasInvalid || nz == 0)
                    {
                        result[gy, gx] = 0;
                        continue;
                    }
                    int topCount = Math.Max(1, (nz + 9) / 10);
                    double magnitude;
                    if (topCount == 1)
                    {
                        magnitude = maxAbs;
                    }
                    else
                    {
                        Array.Sort(cellMagBuffer, 0, nz);
                        double sum = 0;
                        for (int i = nz - topCount; i < nz; i++) sum += cellMagBuffer[i];
                        magnitude = sum / topCount;
                    }
                    double signedValue = maxSigned >= 0 ? magnitude : -magnitude;
                    if (signedValue > 1) signedValue = 1;
                    if (signedValue < -1) signedValue = -1;
                    result[gy, gx] = (float)signedValue;
                }
            });
            return result;
        }

        private static GraySurfaceData CreateEmpty(float[] sourceGray, byte[] sourceGrayBytes,
            int row0, int col0, int width, int height, int maskedCount, RoiRect[] maskRects)
        {
            return new GraySurfaceData
            {
                GridWidth = 0,
                GridHeight = 0,
                SourceRow0 = row0,
                SourceCol0 = col0,
                SourceWidth = width,
                SourceHeight = height,
                Heights = new float[0, 0],
                DetectHeights = new float[0, 0],
                DetectRawSnr = new float[0, 0],
                Masked = new bool[0, 0],
                SourceGray = sourceGray,
                SourceGrayBytes = sourceGrayBytes,
                MaskRects = maskRects ?? new RoiRect[0],
                MaxPositiveExcess = 0,
                MaxNegativeExcess = 0,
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
