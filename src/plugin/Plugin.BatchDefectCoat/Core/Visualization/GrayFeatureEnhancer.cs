using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Plugin.BatchDefectCoat.Core.Visualization
{
    /// <summary>
    /// 原图模式特征增强结果：ROI 分辨率的带符号特征响应、增强灰度底图和自适应阈值统计。
    /// 纯 C# 计算，不依赖 HALCON/WPF。
    /// </summary>
    public sealed class GrayFeatureResult
    {
        /// <summary>带符号特征响应（行优先）：正=亮缺陷/亮侧边缘，负=暗缺陷/暗侧边缘，均匀背景平台恒为 0。</summary>
        public float[] Feature { get; set; }
        /// <summary>CLAHE 增强并与平滑灰度融合后的显示底图（行优先 byte）。</summary>
        public byte[] EnhancedGray { get; set; }
        /// <summary>特征图与增强底图的工作宽度（可能小于 ROI 原始宽度）。</summary>
        public int Width { get; set; }
        /// <summary>特征图与增强底图的工作高度（可能小于 ROI 原始高度）。</summary>
        public int Height { get; set; }
        /// <summary>原始残差背景平台死区（暗侧，正值）。</summary>
        public double DeadbandLow { get; set; }
        /// <summary>原始残差背景平台死区（亮侧，正值）。</summary>
        public double DeadbandHigh { get; set; }
        /// <summary>Sobel 边缘门限（幅值单位）。</summary>
        public double EdgeGate { get; set; }
        /// <summary>残差稳健标准差估计。</summary>
        public double NoiseSigma { get; set; }
        /// <summary>无效非有限像素数量。</summary>
        public int InvalidPixelCount { get; set; }
    }

    /// <summary>
    /// 原图模式特征增强管线（参考 C++ 图像增强算法的直方图峰谷原理）：
    /// 1. 3×3 高斯平滑后用局部均值残差去除光照不均；
    /// 2. 对残差直方图做 3 点平滑，找 0 附近背景峰及两侧谷值形成自适应平台，平台内严格为 0、平台外保留连续超阈量；
    /// 3. Sobel 边缘强度按直方图谷值求门限，符号用平滑后局部明暗对比；
    /// 4. CLAHE 分块限幅 + 双线性插值增强局部对比度，其残差经自身平台归一后作为弱缺陷/弱边缘辅助通道；
    /// 5. 输出带符号特征图与增强灰度底图。
    /// </summary>
    public static class GrayFeatureEnhancer
    {
        /// <summary>边缘幅值折算为等效灰度偏差的比例（Sobel 阶跃响应为 4×阶跃）。</summary>
        public const double EdgeAmplitudeScale = 0.25;
        /// <summary>CLAHE 裁剪限幅倍数（相对分块均值）。</summary>
        public const double ClaheClipFactor = 3.0;
        /// <summary>最终显示灰度中 CLAHE 结果的融合比例。</summary>
        public const double ClaheBlend = 0.65;
        /// <summary>CLAHE 残差辅助通道权重。</summary>
        public const double ClaheChannelWeight = 0.5;
        /// <summary>无谷值时按稳健标准差的多少倍取死区。</summary>
        public const double NoiseDeadbandFactor = 3.0;
        /// <summary>最小背景死区（灰度级）。</summary>
        public const double MinDeadband = 1.0;
        /// <summary>最小边缘门限（幅值）。</summary>
        public const double MinEdgeGate = 1.0;
        /// <summary>工作图最大边长：曲面网格 128 的 3 倍，降采样后像素量缩小几十倍且保留网格级细节。</summary>
        public const int DefaultWorkingMaxSize = 384;

        private const int TileCount = 8;
        private const double HistogramStep = 0.25;
        /// <summary>残差直方图 0 值所在桶（范围约 [-256,256]）。</summary>
        private const int ResidualZeroBin = 1024;
        private const int ResidualBinCount = 2049;
        /// <summary>边缘直方图范围约 [0,1024)。</summary>
        private const int EdgeBinCount = 4097;

        private static readonly int[,] Gaussian3x3 =
        {
            { 1, 2, 1 },
            { 2, 4, 2 },
            { 1, 2, 1 }
        };

        /// <summary>
        /// 分析 ROI 原始灰度，生成带符号特征图与增强灰度底图。localMasks 为 ROI 局部坐标屏蔽矩形。
        /// 大 ROI 先按面积平均降采样到工作分辨率（最大边 DefaultWorkingMaxSize），再执行特征管线。
        /// </summary>
        public static GrayFeatureResult Analyze(GrayRoiSource source, IList<RoiRect> localMasks,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source == null || source.Width <= 0 || source.Height <= 0) return null;
            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            if (!hasBytes && !hasFloats) return null;
            byte[] sourceBytes = hasBytes ? source.GrayBytes : null;
            float[] sourceFloats = hasBytes ? null : source.Gray;

            int workWidth = width;
            int workHeight = height;
            int maxSide = Math.Max(width, height);
            if (maxSide > DefaultWorkingMaxSize)
            {
                double factor = DefaultWorkingMaxSize / (double)maxSide;
                workWidth = Math.Max(2, (int)Math.Round(width * factor, MidpointRounding.AwayFromZero));
                workHeight = Math.Max(2, (int)Math.Round(height * factor, MidpointRounding.AwayFromZero));
                if (workWidth > width) workWidth = width;
                if (workHeight > height) workHeight = height;
            }

            bool[] sourceInvalid = null;
            int invalidCount = 0;
            if (sourceFloats != null)
            {
                sourceInvalid = new bool[pixelCount];
                for (int i = 0; i < pixelCount; i++)
                {
                    double v = sourceFloats[i];
                    if (double.IsNaN(v) || double.IsInfinity(v))
                    {
                        sourceInvalid[i] = true;
                        invalidCount++;
                    }
                }
            }
            if (invalidCount >= pixelCount)
            {
                int emptyCount = workWidth * workHeight;
                return new GrayFeatureResult
                {
                    Feature = new float[emptyCount],
                    EnhancedGray = new byte[emptyCount],
                    Width = workWidth,
                    Height = workHeight,
                    DeadbandLow = MinDeadband,
                    DeadbandHigh = MinDeadband,
                    EdgeGate = MinEdgeGate,
                    NoiseSigma = 0,
                    InvalidPixelCount = invalidCount
                };
            }

            byte[] byteGray = sourceBytes;
            float[] floatGray = sourceFloats;
            bool[] invalid = sourceInvalid;
            IList<RoiRect> workMasks = localMasks;
            if (workWidth != width || workHeight != height)
            {
                Downsample(sourceBytes, sourceFloats, sourceInvalid, localMasks,
                    width, height, workWidth, workHeight,
                    out byteGray, out floatGray, out invalid, cancellationToken);
                workMasks = ScaleMasks(localMasks, width, height, workWidth, workHeight);
            }
            return AnalyzeCore(byteGray, floatGray, invalid, workMasks, workWidth, workHeight,
                invalidCount, cancellationToken);
        }

        /// <summary>
        /// 面积平均降采样到工作分辨率：每个工作像素取其对应源块的有效像素均值，
        /// 浮点无效像素与屏蔽像素跳过；按工作行并行，源图只读一遍。
        /// </summary>
        private static void Downsample(byte[] srcBytes, float[] srcFloats, bool[] srcInvalid,
            IList<RoiRect> localMasks, int srcWidth, int srcHeight, int workWidth, int workHeight,
            out byte[] workBytes, out float[] workFloats, out bool[] workInvalid,
            CancellationToken cancellationToken)
        {
            int workCount = workWidth * workHeight;
            byte[] outBytes = srcBytes != null ? new byte[workCount] : null;
            float[] outFloats = srcBytes == null ? new float[workCount] : null;
            bool[] outInvalid = srcFloats != null ? new bool[workCount] : null;
            bool hasMasks = localMasks != null && localMasks.Count > 0;
            ParallelOptions options = new ParallelOptions { CancellationToken = cancellationToken };
            Parallel.For(0, workHeight, options, wy =>
            {
                int rStart = wy * srcHeight / workHeight;
                int rEnd = (wy + 1) * srcHeight / workHeight;
                if (rEnd <= rStart) rEnd = Math.Min(srcHeight, rStart + 1);
                for (int wx = 0; wx < workWidth; wx++)
                {
                    int cStart = wx * srcWidth / workWidth;
                    int cEnd = (wx + 1) * srcWidth / workWidth;
                    if (cEnd <= cStart) cEnd = Math.Min(srcWidth, cStart + 1);
                    double sum = 0;
                    int count = 0;
                    for (int r = rStart; r < rEnd; r++)
                    {
                        int rowOffset = r * srcWidth;
                        for (int c = cStart; c < cEnd; c++)
                        {
                            if (hasMasks && IsMasked(localMasks, r, c)) continue;
                            int idx = rowOffset + c;
                            if (srcBytes != null)
                            {
                                sum += srcBytes[idx];
                                count++;
                            }
                            else
                            {
                                if (srcInvalid != null && srcInvalid[idx]) continue;
                                double value = srcFloats[idx];
                                if (double.IsNaN(value) || double.IsInfinity(value)) continue;
                                sum += value;
                                count++;
                            }
                        }
                    }
                    int outIdx = wy * workWidth + wx;
                    if (count <= 0)
                    {
                        if (outBytes != null) outBytes[outIdx] = 0;
                        if (outFloats != null) outFloats[outIdx] = 0f;
                        if (outInvalid != null) outInvalid[outIdx] = true;
                        continue;
                    }
                    double average = sum / count;
                    if (outBytes != null)
                    {
                        int rounded = (int)Math.Round(average);
                        if (rounded < 0) rounded = 0;
                        else if (rounded > 255) rounded = 255;
                        outBytes[outIdx] = (byte)rounded;
                    }
                    else if (outFloats != null)
                    {
                        outFloats[outIdx] = (float)average;
                    }
                }
            });
            workBytes = outBytes;
            workFloats = outFloats;
            workInvalid = outInvalid;
        }

        /// <summary>把 ROI 原分辨率的屏蔽矩形按比例映射到工作分辨率。</summary>
        private static IList<RoiRect> ScaleMasks(IList<RoiRect> masks, int srcWidth, int srcHeight,
            int workWidth, int workHeight)
        {
            List<RoiRect> scaled = new List<RoiRect>();
            if (masks == null || masks.Count == 0) return scaled;
            double sx = workWidth / (double)srcWidth;
            double sy = workHeight / (double)srcHeight;
            for (int i = 0; i < masks.Count; i++)
            {
                RoiRect rect = masks[i];
                int r1 = Clamp((int)Math.Floor(rect.Row1 * sy), 0, workHeight - 1);
                int r2 = Clamp((int)Math.Ceiling(rect.Row2 * sy) - 1, 0, workHeight - 1);
                int c1 = Clamp((int)Math.Floor(rect.Col1 * sx), 0, workWidth - 1);
                int c2 = Clamp((int)Math.Ceiling(rect.Col2 * sx) - 1, 0, workWidth - 1);
                if (r1 > r2 || c1 > c2) continue;
                scaled.Add(new RoiRect(r1, c1, r2, c2));
            }
            return scaled;
        }

        /// <summary>在工作分辨率缓冲上执行特征增强主流程。</summary>
        private static GrayFeatureResult AnalyzeCore(byte[] byteGray, float[] floatGray, bool[] invalid,
            IList<RoiRect> localMasks, int width, int height, int invalidCount,
            CancellationToken cancellationToken)
        {
            int pixelCount = width * height;
            // 1. 3×3 高斯平滑，抑制单像素噪声
            float[] smooth = new float[pixelCount];
            SmoothGaussian3x3(byteGray, floatGray, invalid, smooth, width, height, cancellationToken);

            // 2. 局部背景残差：平滑灰度 - 大核均值
            int backgroundKernel = MakeBackgroundKernel(width, height);
            float[] temp = new float[pixelCount];
            float[] residual = new float[pixelCount];
            BoxBlurHorizontal(smooth, temp, width, height, backgroundKernel, cancellationToken);
            BoxBlurVertical(temp, residual, width, height, backgroundKernel, cancellationToken);
            for (int i = 0; i < pixelCount; i++)
                residual[i] = smooth[i] - residual[i];

            // 3. 残差直方图峰谷求自适应死区
            AnalyzeResidualDeadband(residual, width, height, localMasks, invalid, cancellationToken,
                out double deadbandLow, out double deadbandHigh, out double noiseSigma);

            // 4. 边缘直方图峰谷求门限
            AnalyzeEdgeGate(smooth, width, height, localMasks, invalid, cancellationToken,
                out double edgeGate, out double _);

            // 5. 融合原始残差缺陷与边缘脊，写回 residual 缓冲作为特征图
            FuseDefectAndEdge(residual, smooth, width, height, localMasks, invalid,
                deadbandLow, deadbandHigh, edgeGate, cancellationToken);

            // 6. CLAHE 局部增强：输出外显增强底图与 CLAHE 原图，供弱特征通道计算
            byte[] claheMap = new byte[pixelCount];
            byte[] enhancedGray = new byte[pixelCount];
            BuildClahe(smooth, width, height, localMasks, invalid, claheMap, enhancedGray, cancellationToken);

            // 7. CLAHE 残差按自身平台求死区，作为弱缺陷/弱边缘辅助通道参与融合
            BoxBlurHorizontal(claheMap, temp, width, height, backgroundKernel, cancellationToken);
            BoxBlurVertical(temp, smooth, width, height, backgroundKernel, cancellationToken);
            for (int i = 0; i < pixelCount; i++)
                smooth[i] = claheMap[i] - smooth[i];
            // 对 CLAHE 残差再做 3×3 高斯平滑，抑制分块映射量化造成的孤立噪声点
            SmoothGaussian3x3(null, smooth, null, temp, width, height, cancellationToken);
            AnalyzeResidualDeadband(temp, width, height, localMasks, invalid, cancellationToken,
                out double claheLow, out double claheHigh, out double _);

            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * width;
                for (int c = 0; c < width; c++)
                {
                    int idx = rowOffset + c;
                    if ((invalid != null && invalid[idx]) || IsMasked(localMasks, r, c))
                    {
                        residual[idx] = 0f;
                        continue;
                    }
                    double claheExcess = Excess(temp[idx], claheLow, claheHigh) * ClaheChannelWeight;
                    double current = residual[idx];
                    if (Math.Abs(claheExcess) > Math.Abs(current))
                        residual[idx] = (float)claheExcess;
                }
            }

            return new GrayFeatureResult
            {
                Feature = residual,
                EnhancedGray = enhancedGray,
                Width = width,
                Height = height,
                DeadbandLow = deadbandLow,
                DeadbandHigh = deadbandHigh,
                EdgeGate = edgeGate,
                NoiseSigma = noiseSigma,
                InvalidPixelCount = invalidCount
            };
        }

        /// <summary>带符号超阈量：高于 high 为正，低于 -low 为负，平台内为 0。</summary>
        private static double Excess(double value, double low, double high)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            if (value > high) return value - high;
            if (value < -low) return -((-value) - low);
            return 0;
        }

        private static void SmoothGaussian3x3(byte[] byteGray, float[] floatGray, bool[] invalid,
            float[] dst, int width, int height, CancellationToken cancellationToken)
        {
            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * width;
                int r0 = r > 0 ? r - 1 : 0;
                int r2 = r < height - 1 ? r + 1 : height - 1;
                for (int c = 0; c < width; c++)
                {
                    int idx = rowOffset + c;
                    if (invalid != null && invalid[idx])
                    {
                        dst[idx] = 0f;
                        continue;
                    }
                    int c0 = c > 0 ? c - 1 : 0;
                    int c2 = c < width - 1 ? c + 1 : width - 1;
                    double sum = 0;
                    int weightSum = 0;
                    for (int dy = 0; dy < 3; dy++)
                    {
                        int rr = dy == 0 ? r0 : (dy == 1 ? r : r2);
                        int rrOffset = rr * width;
                        for (int dx = 0; dx < 3; dx++)
                        {
                            int cc = dx == 0 ? c0 : (dx == 1 ? c : c2);
                            int nIdx = rrOffset + cc;
                            if (invalid != null && invalid[nIdx]) continue;
                            int wt = Gaussian3x3[dy, dx];
                            double value = byteGray != null ? byteGray[nIdx] : floatGray[nIdx];
                            sum += value * wt;
                            weightSum += wt;
                        }
                    }
                    dst[idx] = weightSum > 0 ? (float)(sum / weightSum) : 0f;
                }
            }
        }

        private static int MakeBackgroundKernel(int width, int height)
        {
            int value = Math.Min(width, height) / 8;
            if (value < 15) value = 15;
            if (value > 61) value = 61;
            if ((value & 1) == 0) value++;
            if (value > 61) value = 61;
            return value;
        }

        private static void BoxBlurHorizontal(float[] src, float[] dst, int width, int height,
            int kernel, CancellationToken cancellationToken)
        {
            int radius = kernel / 2;
            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * width;
                double sum = 0;
                for (int i = -radius; i <= radius; i++)
                    sum += src[rowOffset + Clamp(i, 0, width - 1)];
                for (int c = 0; c < width; c++)
                {
                    dst[rowOffset + c] = (float)(sum / kernel);
                    int outCol = Clamp(c - radius, 0, width - 1);
                    int inCol = Clamp(c + radius + 1, 0, width - 1);
                    sum += src[rowOffset + inCol] - src[rowOffset + outCol];
                }
            }
        }

        private static void BoxBlurHorizontal(byte[] src, float[] dst, int width, int height,
            int kernel, CancellationToken cancellationToken)
        {
            int radius = kernel / 2;
            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * width;
                double sum = 0;
                for (int i = -radius; i <= radius; i++)
                    sum += src[rowOffset + Clamp(i, 0, width - 1)];
                for (int c = 0; c < width; c++)
                {
                    dst[rowOffset + c] = (float)(sum / kernel);
                    int outCol = Clamp(c - radius, 0, width - 1);
                    int inCol = Clamp(c + radius + 1, 0, width - 1);
                    sum += src[rowOffset + inCol] - src[rowOffset + outCol];
                }
            }
        }

        private static void BoxBlurVertical(float[] src, float[] dst, int width, int height,
            int kernel, CancellationToken cancellationToken)
        {
            int radius = kernel / 2;
            for (int c = 0; c < width; c++)
            {
                if ((c & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                double sum = 0;
                for (int i = -radius; i <= radius; i++)
                    sum += src[Clamp(i, 0, height - 1) * width + c];
                for (int r = 0; r < height; r++)
                {
                    dst[r * width + c] = (float)(sum / kernel);
                    int outRow = Clamp(r - radius, 0, height - 1);
                    int inRow = Clamp(r + radius + 1, 0, height - 1);
                    sum += src[inRow * width + c] - src[outRow * width + c];
                }
            }
        }

        /// <summary>
        /// 对残差直方图做 3 点平滑（不串改原直方图），在 0 附近找背景峰，
        /// 分别向暗/亮两侧找“谷值确认后再次上升”的谷作为平台边界；找不到时用 3×MAD 稳健标准差兜底。
        /// </summary>
        private static void AnalyzeResidualDeadband(float[] residual, int width, int height,
            IList<RoiRect> masks, bool[] invalid, CancellationToken cancellationToken,
            out double deadbandLow, out double deadbandHigh, out double sigma)
        {
            int[] hist = new int[ResidualBinCount];
            int validCount = 0;
            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * width;
                for (int c = 0; c < width; c++)
                {
                    int idx = rowOffset + c;
                    if ((invalid != null && invalid[idx]) || IsMasked(masks, r, c)) continue;
                    double v = residual[idx];
                    if (double.IsNaN(v) || double.IsInfinity(v)) continue;
                    int bin = (int)Math.Round(v / HistogramStep) + ResidualZeroBin;
                    if (bin < 0) bin = 0;
                    else if (bin >= ResidualBinCount) bin = ResidualBinCount - 1;
                    hist[bin]++;
                    validCount++;
                }
            }
            if (validCount <= 0)
            {
                deadbandLow = MinDeadband;
                deadbandHigh = MinDeadband;
                sigma = 0;
                return;
            }

            int[] smoothed = SmoothHistogram(hist);
            EstimateMedianAndMad(hist, validCount, out double _, out double madBins);
            double sigmaMad = 1.4826 * Math.Max(madBins, 0.5) * HistogramStep;
            double q1 = QuantileBin(hist, validCount, 0.25);
            double q3 = QuantileBin(hist, validCount, 0.75);
            double sigmaIqr = (q3 - q1) / 1.349 * HistogramStep;
            sigma = Math.Max(sigmaMad, sigmaIqr);
            double fallback = NoiseDeadbandFactor * sigma;

            int searchHalf = (int)(16.0 / HistogramStep);
            int start = Math.Max(0, ResidualZeroBin - searchHalf);
            int end = Math.Min(ResidualBinCount - 1, ResidualZeroBin + searchHalf);
            int centerBin = ResidualZeroBin;
            int best = -1;
            for (int i = start; i <= end; i++)
            {
                if (smoothed[i] > best)
                {
                    best = smoothed[i];
                    centerBin = i;
                }
            }

            double valleyLow = 0;
            double valleyHigh = 0;
            bool foundLow = best > 0 && TryFindResidualValley(smoothed, centerBin, -1, validCount, out valleyLow);
            bool foundHigh = best > 0 && TryFindResidualValley(smoothed, centerBin, 1, validCount, out valleyHigh);
            deadbandLow = Math.Max(Math.Max(foundLow ? valleyLow : 0, fallback), MinDeadband);
            deadbandHigh = Math.Max(Math.Max(foundHigh ? valleyHigh : 0, fallback), MinDeadband);
        }

        private static bool TryFindResidualValley(int[] smoothed, int peakBin, int direction, int validCount,
            out double boundary)
        {
            boundary = 0;
            long increaseFloor = Math.Max(12L, validCount / 5000L);
            int runMin = int.MaxValue;
            int minBin = peakBin;
            bool movedDown = false;
            for (int bin = peakBin + direction; bin >= 0 && bin < smoothed.Length; bin += direction)
            {
                int value = smoothed[bin];
                if (!movedDown || value < runMin)
                {
                    runMin = value;
                    minBin = bin;
                    movedDown = true;
                }
                else if (movedDown
                    && value - runMin >= increaseFloor
                    && value - runMin >= Math.Max(2, runMin / 2))
                {
                    double residual = Math.Abs(minBin - ResidualZeroBin) * HistogramStep;
                    if (residual <= 0) return false;
                    boundary = residual;
                    return true;
                }
            }
            return false;
        }

        /// <summary>边缘幅值直方图求门限：背景低幅值峰右侧找谷，无谷时用中位数+3×稳健标准差。</summary>
        private static void AnalyzeEdgeGate(float[] smooth, int width, int height,
            IList<RoiRect> masks, bool[] invalid, CancellationToken cancellationToken,
            out double gate, out double sigma)
        {
            int[] hist = new int[EdgeBinCount];
            int validCount = 0;
            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * width;
                int r0 = r > 0 ? r - 1 : 0;
                int r2 = r < height - 1 ? r + 1 : height - 1;
                for (int c = 0; c < width; c++)
                {
                    int idx = rowOffset + c;
                    if ((invalid != null && invalid[idx]) || IsMasked(masks, r, c)) continue;
                    int c0 = c > 0 ? c - 1 : 0;
                    int c2 = c < width - 1 ? c + 1 : width - 1;
                    double gx = (smooth[r0 * width + c2] + 2 * smooth[idx + (c2 - c)] + smooth[r2 * width + c2])
                        - (smooth[r0 * width + c0] + 2 * smooth[idx + (c0 - c)] + smooth[r2 * width + c0]);
                    double gy = (smooth[r2 * width + c0] + 2 * smooth[r2 * width + c] + smooth[r2 * width + c2])
                        - (smooth[r0 * width + c0] + 2 * smooth[r0 * width + c] + smooth[r0 * width + c2]);
                    double mag = Math.Sqrt(gx * gx + gy * gy);
                    int bin = (int)Math.Round(mag / HistogramStep);
                    if (bin < 0) bin = 0;
                    else if (bin >= EdgeBinCount) bin = EdgeBinCount - 1;
                    hist[bin]++;
                    validCount++;
                }
            }
            if (validCount <= 0)
            {
                gate = MinEdgeGate;
                sigma = 0;
                return;
            }

            int[] smoothed = SmoothHistogram(hist);
            EstimateMedianAndMad(hist, validCount, out double medianBin, out double madBins);
            double median = medianBin * HistogramStep;
            double sigmaMad = 1.4826 * Math.Max(madBins, 0.5) * HistogramStep;
            double q1 = QuantileBin(hist, validCount, 0.25);
            double q3 = QuantileBin(hist, validCount, 0.75);
            double sigmaIqr = (q3 - q1) / 1.349 * HistogramStep;
            sigma = Math.Max(sigmaMad, sigmaIqr);
            double fallback = median + NoiseDeadbandFactor * sigma;

            int peakBin = 0;
            int best = -1;
            for (int i = 0; i < smoothed.Length; i++)
            {
                if (smoothed[i] > best)
                {
                    best = smoothed[i];
                    peakBin = i;
                }
            }
            double valley = 0;
            bool found = best > 0 && TryFindEdgeValley(smoothed, peakBin, validCount, out valley);
            gate = found ? Math.Max(valley, median) : fallback;
            if (gate < MinEdgeGate) gate = MinEdgeGate;
        }

        private static bool TryFindEdgeValley(int[] smoothed, int peakBin, int validCount, out double boundary)
        {
            boundary = 0;
            long increaseFloor = Math.Max(12L, validCount / 5000L);
            int runMin = int.MaxValue;
            int minBin = peakBin;
            bool movedDown = false;
            for (int bin = peakBin + 1; bin < smoothed.Length; bin++)
            {
                int value = smoothed[bin];
                if (!movedDown || value < runMin)
                {
                    runMin = value;
                    minBin = bin;
                    movedDown = true;
                }
                else if (movedDown
                    && value - runMin >= increaseFloor
                    && value - runMin >= Math.Max(2, runMin / 2))
                {
                    if (minBin <= peakBin) return false;
                    double mag = minBin * HistogramStep;
                    if (mag <= 0) return false;
                    boundary = mag;
                    return true;
                }
            }
            return false;
        }

        private static int[] SmoothHistogram(int[] hist)
        {
            int length = hist.Length;
            int[] smoothed = new int[length];
            for (int i = 0; i < length; i++)
            {
                int a = hist[i > 0 ? i - 1 : 0];
                int b = hist[i];
                int c = hist[i < length - 1 ? i + 1 : length - 1];
                smoothed[i] = (a + b + c) / 3;
            }
            return smoothed;
        }

        private static void EstimateMedianAndMad(int[] hist, int total, out double medianBin, out double madBins)
        {
            long half = (total + 1L) / 2;
            long cumulative = 0;
            int medianIndex = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                cumulative += hist[i];
                if (cumulative >= half)
                {
                    medianIndex = i;
                    break;
                }
            }
            medianBin = medianIndex;
            long madCumulative = 0;
            int madDistance = 0;
            for (int d = 0; ; d++)
            {
                long count = 0;
                if (medianIndex - d >= 0) count += hist[medianIndex - d];
                if (d > 0 && medianIndex + d < hist.Length) count += hist[medianIndex + d];
                madCumulative += count;
                if (madCumulative >= half)
                {
                    madDistance = d;
                    break;
                }
            }
            madBins = madDistance;
        }

        /// <summary>按累计直方图取分位数所在桶序号。</summary>
        private static double QuantileBin(int[] hist, int total, double q)
        {
            long target = (long)Math.Ceiling(total * q);
            if (target < 1) target = 1;
            long cumulative = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                cumulative += hist[i];
                if (cumulative >= target) return i;
            }
            return hist.Length - 1;
        }

        /// <summary>把原始残差缺陷与 Sobel 边缘融合成带符号特征图，写回 residual 缓冲。</summary>
        private static void FuseDefectAndEdge(float[] residual, float[] smooth, int width, int height,
            IList<RoiRect> masks, bool[] invalid, double deadbandLow, double deadbandHigh,
            double edgeGate, CancellationToken cancellationToken)
        {
            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * width;
                int r0 = r > 0 ? r - 1 : 0;
                int r2 = r < height - 1 ? r + 1 : height - 1;
                for (int c = 0; c < width; c++)
                {
                    int idx = rowOffset + c;
                    if ((invalid != null && invalid[idx]) || IsMasked(masks, r, c))
                    {
                        residual[idx] = 0f;
                        continue;
                    }
                    double defect = Excess(residual[idx], deadbandLow, deadbandHigh);
                    int c0 = c > 0 ? c - 1 : 0;
                    int c2 = c < width - 1 ? c + 1 : width - 1;
                    double gx = (smooth[r0 * width + c2] + 2 * smooth[idx + (c2 - c)] + smooth[r2 * width + c2])
                        - (smooth[r0 * width + c0] + 2 * smooth[idx + (c0 - c)] + smooth[r2 * width + c0]);
                    double gy = (smooth[r2 * width + c0] + 2 * smooth[r2 * width + c] + smooth[r2 * width + c2])
                        - (smooth[r0 * width + c0] + 2 * smooth[r0 * width + c] + smooth[r0 * width + c2]);
                    double mag = Math.Sqrt(gx * gx + gy * gy);
                    double edgeScore = 0;
                    if (mag > edgeGate)
                    {
                        double edgeEquivalent = (mag - edgeGate) * EdgeAmplitudeScale;
                        // 符号取平滑后 3×3 局部明暗对比，避免单像素残差符号抖动
                        double localSum = smooth[r0 * width + c0] + smooth[r0 * width + c] + smooth[r0 * width + c2]
                            + smooth[r * width + c0] + smooth[idx] + smooth[r * width + c2]
                            + smooth[r2 * width + c0] + smooth[r2 * width + c] + smooth[r2 * width + c2];
                        double contrast = smooth[idx] - localSum / 9.0;
                        edgeScore = contrast >= 0 ? edgeEquivalent : -edgeEquivalent;
                    }
                    residual[idx] = (float)(Math.Abs(edgeScore) > Math.Abs(defect) ? edgeScore : defect);
                }
            }
        }

        /// <summary>
        /// 分块直方图 CLAHE：8×8 分块、裁剪限幅后均匀回填、累积分布映射、按分块中心双线性插值。
        /// 同时生成 CLAHE 原始映射（供残差弱特征通道）与融合平滑灰度后的显示底图。
        /// </summary>
        private static void BuildClahe(float[] smooth, int width, int height,
            IList<RoiRect> masks, bool[] invalid, byte[] claheMap, byte[] enhancedGray,
            CancellationToken cancellationToken)
        {
            int tilesX = Math.Min(TileCount, width);
            int tilesY = Math.Min(TileCount, height);
            int tileCount = tilesX * tilesY;
            int[][] hist = new int[tileCount][];
            int[] validCounts = new int[tileCount];
            for (int t = 0; t < tileCount; t++) hist[t] = new int[256];

            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                int ty = r * tilesY / height;
                int rowOffset = r * width;
                for (int c = 0; c < width; c++)
                {
                    int idx = rowOffset + c;
                    if ((invalid != null && invalid[idx]) || IsMasked(masks, r, c)) continue;
                    int bin = (int)Math.Round(smooth[idx]);
                    if (bin < 0) bin = 0;
                    else if (bin > 255) bin = 255;
                    int tx = c * tilesX / width;
                    int t = ty * tilesX + tx;
                    hist[t][bin]++;
                    validCounts[t]++;
                }
            }

            byte[] luts = new byte[tileCount * 256];
            for (int t = 0; t < tileCount; t++)
            {
                int[] h = hist[t];
                int valid = validCounts[t];
                int lutOffset = t * 256;
                if (valid <= 0)
                {
                    for (int b = 0; b < 256; b++) luts[lutOffset + b] = (byte)b;
                    continue;
                }
                int clip = Math.Max(1, (int)Math.Round(ClaheClipFactor * valid / 256.0));
                int excess = 0;
                for (int b = 0; b < 256; b++)
                {
                    if (h[b] > clip)
                    {
                        excess += h[b] - clip;
                        h[b] = clip;
                    }
                }
                int bonus = excess / 256;
                int remainder = excess - bonus * 256;
                long cumulative = 0;
                for (int b = 0; b < 256; b++)
                {
                    cumulative += h[b] + bonus + (b < remainder ? 1 : 0);
                    int mapped = (int)Math.Round(cumulative * 255.0 / valid);
                    if (mapped < 0) mapped = 0;
                    else if (mapped > 255) mapped = 255;
                    luts[lutOffset + b] = (byte)mapped;
                }
            }

            for (int r = 0; r < height; r++)
            {
                if ((r & 15) == 0) cancellationToken.ThrowIfCancellationRequested();
                double fy = (r + 0.5) * tilesY / height - 0.5;
                int ty0 = (int)Math.Floor(fy);
                double ay = fy - ty0;
                if (ty0 < 0)
                {
                    ty0 = 0;
                    ay = 0;
                }
                int ty1 = Math.Min(tilesY - 1, ty0 + 1);
                if (ty0 > tilesY - 1)
                {
                    ty0 = tilesY - 1;
                    ty1 = ty0;
                    ay = 0;
                }
                int rowOffset = r * width;
                for (int c = 0; c < width; c++)
                {
                    int idx = rowOffset + c;
                    double baseValue = smooth[idx];
                    if (baseValue < 0) baseValue = 0;
                    else if (baseValue > 255) baseValue = 255;
                    if (invalid != null && invalid[idx])
                    {
                        claheMap[idx] = (byte)Math.Round(baseValue);
                        enhancedGray[idx] = (byte)Math.Round(baseValue);
                        continue;
                    }
                    int bin = (int)Math.Round(baseValue);
                    double fx = (c + 0.5) * tilesX / width - 0.5;
                    int tx0 = (int)Math.Floor(fx);
                    double ax = fx - tx0;
                    if (tx0 < 0)
                    {
                        tx0 = 0;
                        ax = 0;
                    }
                    int tx1 = Math.Min(tilesX - 1, tx0 + 1);
                    if (tx0 > tilesX - 1)
                    {
                        tx0 = tilesX - 1;
                        tx1 = tx0;
                        ax = 0;
                    }
                    double v00 = luts[(ty0 * tilesX + tx0) * 256 + bin];
                    double v10 = luts[(ty0 * tilesX + tx1) * 256 + bin];
                    double v01 = luts[(ty1 * tilesX + tx0) * 256 + bin];
                    double v11 = luts[(ty1 * tilesX + tx1) * 256 + bin];
                    double val = (1 - ay) * ((1 - ax) * v00 + ax * v10)
                        + ay * ((1 - ax) * v01 + ax * v11);
                    int mapped = (int)Math.Round(val);
                    if (mapped < 0) mapped = 0;
                    else if (mapped > 255) mapped = 255;
                    claheMap[idx] = (byte)mapped;
                    double blended = baseValue + ClaheBlend * (mapped - baseValue);
                    int enhanced = (int)Math.Round(blended);
                    if (enhanced < 0) enhanced = 0;
                    else if (enhanced > 255) enhanced = 255;
                    enhancedGray[idx] = (byte)enhanced;
                }
            }
        }

        private static bool IsMasked(IList<RoiRect> masks, int row, int col)
        {
            if (masks == null || masks.Count == 0) return false;
            for (int i = 0; i < masks.Count; i++)
            {
                RoiRect rect = masks[i];
                if (row >= rect.Row1 && row <= rect.Row2 && col >= rect.Col1 && col <= rect.Col2)
                    return true;
            }
            return false;
        }

        private static int Clamp(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }
    }
}
