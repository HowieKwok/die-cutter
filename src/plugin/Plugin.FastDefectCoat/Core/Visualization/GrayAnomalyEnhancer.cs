using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Plugin.FastDefectCoat.Core.Detection;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 三维统计图特征计算入口（快速缺陷检测插件接入版）：
    /// 工作尺度降采样 + 列中值剖面后，交由方向无关的多尺度 Hessian 结构分析（脊线/斑分开、
    /// 显式亮暗极性、局部噪声归一与沿线支持）生成判定高度与结构证据；
    /// 核心剖面通道（ROI 分位、竖向条带、贴边背景溢出暗带）独立输出一维证据，不注入二维高度场。
    /// 原生路径优先调用版本化入口 fd_gray_analyze_v2（ABI 版本校验），缺失时回退同契约托管实现。
    /// 所有通道只依赖 ROI 原始灰度与屏蔽矩形，与显示开关无关。
    /// </summary>
    public static class GrayAnomalyEnhancer
    {
        /// <summary>工作图最长边（与原实现一致，384）。</summary>
        public const int WorkMaxSide = 384;
        /// <summary>判定高度映射满幅 z 值。</summary>
        public const double ZRef = 17.1;
        /// <summary>离线自检用：强制走托管实现以校验原生/托管数值一致性。</summary>
        internal static bool ForceManagedForTests;
        /// <summary>灰度均值默认值（当前测试集 ROI 灰度中位数，等价原系数 1.0）。</summary>
        public const double DefaultRoiBrightnessGray = 73.0;
        /// <summary>灰度均值下限（73*0.25≈18.25，取 19 保证系数不低于原下限）。</summary>
        public const double MinRoiBrightnessGray = 19.0;
        /// <summary>灰度均值上限。</summary>
        public const double MaxRoiBrightnessGray = 255.0;
        /// <summary>自动灰度均值哨兵值：请求值恰好等于 0 时按 ROI 有效像素稳健中位数自动估计。</summary>
        public const double AutoRoiBrightnessGray = 0.0;
        /// <summary>自动估计暗区门限：ROI 原始像素采样 P75 低于该值回退默认基准（与精修暗区保护共用同一常量）。</summary>
        public const double AutoBrightnessDarkRoiP75Min = 15.0;
        /// <summary>自动估计平坦门限：ROI 原始像素采样 P95-P5 低于该值回退默认基准（与精修平坦保护共用同一常量）。</summary>
        public const double AutoBrightnessFlatRangeMin = 6.0;
        /// <summary>自动估计每轴最大采样点数，控制检测热路径开销。</summary>
        private const int AutoBrightnessSamplesPerAxis = 64;
        /// <summary>大 ROI 自动估计最少有效采样点数，不足回退默认基准。</summary>
        private const int AutoBrightnessMinSamples = 64;
        /// <summary>小 ROI/重度屏蔽场景的最低有效采样点数下限。</summary>
        private const int AutoBrightnessSmallRoiMinSamples = 16;
        /// <summary>噪声σ参考基准（测试集 OK 图 Immerkaer 3×3 拉普拉斯采样噪声σ中位数，离线标定）。</summary>
        public const double DefaultRoiNoiseSigma = 0.26;
        /// <summary>噪声缩放相对 1.0 的标定回差半宽；|σ/σ_ref-1|不超过该值时保持 73。</summary>
        public const double RoiNoiseCalibrationBandRatio = 0.10;
        /// <summary>噪声估计每轴最大采样点数。</summary>
        private const int RoiNoiseSamplesPerAxis = 96;
        /// <summary>噪声估计最少有效采样点数。</summary>
        private const int RoiNoiseMinSamples = 64;
        /// <summary>线程本地 256 桶直方图，避免每帧分配。</summary>
        [ThreadStatic]
        private static int[] tlsAutoBrightnessHist;
        /// <summary>线程本地屏蔽矩形坐标缓冲（按 r1,c1,r2,c2 排列），避免每帧分配。</summary>
        [ThreadStatic]
        private static int[] tlsAutoBrightnessMaskCoords;
        /// <summary>边界列剖面死区与缩放（灰度级），核心剖面通道分析器共用。</summary>
        internal const double VBoundDead = 10.0;
        internal const double VBoundScale = 1.0;
        /// <summary>内部列剖面死区与缩放（仅保留明显竖向缺陷，避免自然照明曲率产生整列弱响应）。</summary>
        internal const double VIntDead = 2.5;
        internal const double VIntScale = 0.25;


        /// <summary>
        /// 将手动灰度均值归一化到 19~255，非法值回退默认 73。
        /// 注意：自动哨兵 0 需先经 ResolveRoiBrightnessGray 解析，不能先调用本方法，否则会被钳制为 19。
        /// </summary>
        public static double NormalizeRoiBrightnessGray(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return DefaultRoiBrightnessGray;
            if (value < MinRoiBrightnessGray) return MinRoiBrightnessGray;
            if (value > MaxRoiBrightnessGray) return MaxRoiBrightnessGray;
            return value;
        }

        /// <summary>是否为自动灰度均值请求（请求值恰好等于哨兵 0；负值/NaN/±Inf 按非法手动值处理）。</summary>
        public static bool IsAutoRoiBrightnessGray(double value)
        {
            return value == AutoRoiBrightnessGray;
        }

        /// <summary>
        /// 解析本次分析实际采用的 ROI 灰度基准：
        /// 手动正数沿用原归一化（19~255，非法值回退 73）；自动哨兵按 ROI 有效像素中位数估计（19~255 钳制），
        /// ROI 过暗（P75&lt;15）、过平（P95-P5&lt;6）或有效样本不足时回退默认 73。
        /// 该基准用于 gray_contrast 特征与暗区/平坦保护；阈值缩放由噪声σ基准控制。
        /// </summary>
        public static double ResolveRoiBrightnessGray(GrayRoiSource source, IList<RoiRect> localMasks,
            double requested)
        {
            string reason;
            return ResolveRoiBrightnessGray(source, localMasks, requested, out reason);
        }

        /// <summary>解析实际灰度基准并输出口径说明（手动/ROI中位数/暗区/平坦/样本不足回退73）。</summary>
        public static double ResolveRoiBrightnessGray(GrayRoiSource source, IList<RoiRect> localMasks,
            double requested, out string reason)
        {
            if (!IsAutoRoiBrightnessGray(requested))
            {
                reason = "手动";
                return NormalizeRoiBrightnessGray(requested);
            }
            double estimated;
            string estimateReason;
            if (TryEstimateRoiMedianGray(source, localMasks, out estimated, out estimateReason))
            {
                reason = estimateReason;
                return NormalizeRoiBrightnessGray(estimated);
            }
            reason = estimateReason;
            return DefaultRoiBrightnessGray;
        }

        /// <summary>
        /// 噪声σ阈值缩放基准：按 ROI 3×3 拉普拉斯采样（Immerkaer 1996）估计噪声 σ，
        /// 用同一采样网格的 P5/P75/P95 做暗区/平坦门控，scale = σ/σ_ref，
        /// |scale-1|≤回差半宽时保持 73，否则等价灰度基准 = clamp(73×scale, 19, 255)。
        /// 返回等价阈值灰度基准，并输出原始 σ、实际阈值缩放系数（等价灰度/73）与口径说明。
        /// </summary>
        public static double ResolveNoiseThresholdBrightness(GrayRoiSource source, IList<RoiRect> localMasks,
            double noiseReferenceSigma, double calibrationBandRatio,
            out double noiseSigma, out double thresholdScale, out string reason)
        {
            noiseSigma = 0;
            thresholdScale = 1.0;
            reason = "ROI无效回退73";
            if (double.IsNaN(noiseReferenceSigma) || double.IsInfinity(noiseReferenceSigma) || noiseReferenceSigma <= 0)
                noiseReferenceSigma = DefaultRoiNoiseSigma;
            if (double.IsNaN(calibrationBandRatio) || double.IsInfinity(calibrationBandRatio)
                || calibrationBandRatio < 0 || calibrationBandRatio > 1)
                calibrationBandRatio = RoiNoiseCalibrationBandRatio;
            if (source == null || source.Width <= 2 || source.Height <= 2) return DefaultRoiBrightnessGray;
            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            bool hasPointer = !hasBytes && !hasFloats && source.HasNativePointer && !source.PixelIsFloat;
            if (!hasBytes && !hasFloats && !hasPointer)
            {
                reason = "ROI无像素数据回退73";
                return DefaultRoiBrightnessGray;
            }
            int innerW = width - 2;
            int innerH = height - 2;
            int sampleCols = Math.Min(innerW, RoiNoiseSamplesPerAxis);
            int sampleRows = Math.Min(innerH, RoiNoiseSamplesPerAxis);
            int maskCount = PrepareMaskCoords(localMasks, width, height);
            int[] hist = tlsAutoBrightnessHist;
            if (hist == null)
            {
                hist = new int[256];
                tlsAutoBrightnessHist = hist;
            }
            else
            {
                Array.Clear(hist, 0, 256);
            }
            byte[] bytes = hasBytes ? source.GrayBytes : null;
            float[] floats = hasFloats ? source.Gray : null;
            int count = 0;
            double sumAbsLap = 0;
            for (int iy = 0; iy < sampleRows; iy++)
            {
                int y = 1 + (int)(((long)(2 * iy + 1) * innerH) / (2L * sampleRows));
                if (y < 1) y = 1; else if (y >= height - 1) y = height - 2;
                int row = y * width;
                int rowUp = row - width;
                int rowDown = row + width;
                IntPtr rowPtr = IntPtr.Zero, upPtr = IntPtr.Zero, downPtr = IntPtr.Zero;
                if (hasPointer)
                {
                    long baseAddr = source.PixelPointer.ToInt64();
                    rowPtr = new IntPtr(baseAddr + (long)y * source.Stride);
                    upPtr = new IntPtr(baseAddr + (long)(y - 1) * source.Stride);
                    downPtr = new IntPtr(baseAddr + (long)(y + 1) * source.Stride);
                }
                for (int ix = 0; ix < sampleCols; ix++)
                {
                    int x = 1 + (int)(((long)(2 * ix + 1) * innerW) / (2L * sampleCols));
                    if (x < 1) x = 1; else if (x >= width - 1) x = width - 2;
                    if (maskCount > 0 && IsSampleMasked(maskCount, y, x)) continue;
                    int c, l, r, u, d, tl, tr, bl, br;
                    if (hasBytes)
                    {
                        c = bytes[row + x];
                        l = bytes[row + x - 1];
                        r = bytes[row + x + 1];
                        u = bytes[rowUp + x];
                        d = bytes[rowDown + x];
                        tl = bytes[rowUp + x - 1];
                        tr = bytes[rowUp + x + 1];
                        bl = bytes[rowDown + x - 1];
                        br = bytes[rowDown + x + 1];
                    }
                    else if (hasFloats)
                    {
                        if (!TryReadFloatGray(floats, row + x, out c)
                            || !TryReadFloatGray(floats, row + x - 1, out l)
                            || !TryReadFloatGray(floats, row + x + 1, out r)
                            || !TryReadFloatGray(floats, rowUp + x, out u)
                            || !TryReadFloatGray(floats, rowDown + x, out d)
                            || !TryReadFloatGray(floats, rowUp + x - 1, out tl)
                            || !TryReadFloatGray(floats, rowUp + x + 1, out tr)
                            || !TryReadFloatGray(floats, rowDown + x - 1, out bl)
                            || !TryReadFloatGray(floats, rowDown + x + 1, out br))
                            continue;
                    }
                    else
                    {
                        c = Marshal.ReadByte(rowPtr, x);
                        l = Marshal.ReadByte(rowPtr, x - 1);
                        r = Marshal.ReadByte(rowPtr, x + 1);
                        u = Marshal.ReadByte(upPtr, x);
                        d = Marshal.ReadByte(downPtr, x);
                        tl = Marshal.ReadByte(upPtr, x - 1);
                        tr = Marshal.ReadByte(upPtr, x + 1);
                        bl = Marshal.ReadByte(downPtr, x - 1);
                        br = Marshal.ReadByte(downPtr, x + 1);
                    }
                    hist[c]++;
                    count++;
                    int lap = tl - 2 * u + tr - 2 * l + 4 * c - 2 * r + bl - 2 * d + br;
                    sumAbsLap += Math.Abs(lap);
                }
            }
            if (count < RoiNoiseMinSamples)
            {
                reason = "有效样本不足回退73";
                return DefaultRoiBrightnessGray;
            }
            int p5 = HistogramPercentile(hist, count, 0.05);
            int p75 = HistogramPercentile(hist, count, 0.75);
            int p95 = HistogramPercentile(hist, count, 0.95);
            if (p75 < AutoBrightnessDarkRoiP75Min || p95 - p5 < AutoBrightnessFlatRangeMin)
            {
                reason = "暗区/平坦回退73";
                return DefaultRoiBrightnessGray;
            }
            noiseSigma = (sumAbsLap / count) * Math.Sqrt(Math.PI / 2.0) / 6.0;
            if (double.IsNaN(noiseSigma) || double.IsInfinity(noiseSigma) || noiseSigma <= 0)
            {
                noiseSigma = 0;
                reason = "噪声无效回退73";
                return DefaultRoiBrightnessGray;
            }
            double scale = noiseSigma / noiseReferenceSigma;
            if (Math.Abs(scale - 1.0) <= calibrationBandRatio)
            {
                thresholdScale = 1.0;
                reason = "噪声标定回差保持73";
                return DefaultRoiBrightnessGray;
            }
            double brightness = NormalizeRoiBrightnessGray(DefaultRoiBrightnessGray * scale);
            thresholdScale = brightness / DefaultRoiBrightnessGray;
            reason = "噪声σ缩放";
            return brightness;
        }

        private static bool TryReadFloatGray(float[] floats, int index, out int value)
        {
            float f = floats[index];
            if (float.IsNaN(f) || float.IsInfinity(f))
            {
                value = 0;
                return false;
            }
            double rounded = Math.Round((double)f);
            if (rounded <= 0) value = 0;
            else if (rounded >= 255) value = 255;
            else value = (int)rounded;
            return true;
        }

        /// <summary>
        /// 均匀网格采样 ROI 有效像素（跳过取整后的屏蔽矩形与 NaN/Inf），用 256 桶直方图求 P5/P50/P75/P95；
        /// 通过暗区/平坦门控后返回中位数（偶数样本取中间两值平均），否则返回 false 并给出原因。
        /// </summary>
        private static bool TryEstimateRoiMedianGray(GrayRoiSource source, IList<RoiRect> localMasks,
            out double median, out string reason)
        {
            median = DefaultRoiBrightnessGray;
            reason = "ROI无效回退73";
            if (source == null || source.Width <= 0 || source.Height <= 0) return false;
            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            bool hasPointer = !hasBytes && !hasFloats && source.HasNativePointer && !source.PixelIsFloat;
            if (!hasBytes && !hasFloats && !hasPointer)
            {
                reason = "ROI无像素数据回退73";
                return false;
            }
            int sampleRows = Math.Min(height, AutoBrightnessSamplesPerAxis);
            int sampleCols = Math.Min(width, AutoBrightnessSamplesPerAxis);
            int maskCount = PrepareMaskCoords(localMasks, width, height);
            int[] hist = tlsAutoBrightnessHist;
            if (hist == null)
            {
                hist = new int[256];
                tlsAutoBrightnessHist = hist;
            }
            else
            {
                Array.Clear(hist, 0, 256);
            }
            int count = 0;
            for (int iy = 0; iy < sampleRows; iy++)
            {
                int r = (int)(((long)(2 * iy + 1) * height) / (2L * sampleRows));
                if (r < 0) r = 0; else if (r >= height) r = height - 1;
                int rowOffset = r * width;
                IntPtr rowPtr = hasPointer
                    ? new IntPtr(source.PixelPointer.ToInt64() + (long)r * source.Stride)
                    : IntPtr.Zero;
                for (int ix = 0; ix < sampleCols; ix++)
                {
                    int c = (int)(((long)(2 * ix + 1) * width) / (2L * sampleCols));
                    if (c < 0) c = 0; else if (c >= width) c = width - 1;
                    if (maskCount > 0 && IsSampleMasked(maskCount, r, c)) continue;
                    int value;
                    if (hasBytes)
                    {
                        value = source.GrayBytes[rowOffset + c];
                    }
                    else if (hasFloats)
                    {
                        float f = source.Gray[rowOffset + c];
                        if (float.IsNaN(f) || float.IsInfinity(f)) continue;
                        double rounded = Math.Round((double)f);
                        if (rounded <= 0) value = 0;
                        else if (rounded >= 255) value = 255;
                        else value = (int)rounded;
                    }
                    else
                    {
                        value = Marshal.ReadByte(rowPtr, c);
                    }
                    if (value < 0) value = 0; else if (value > 255) value = 255;
                    hist[value]++;
                    count++;
                }
            }
            int requiredSamples = Math.Min(AutoBrightnessMinSamples,
                Math.Max(AutoBrightnessSmallRoiMinSamples, (sampleRows * sampleCols) / 8));
            if (count < requiredSamples)
            {
                reason = "有效样本不足回退73";
                return false;
            }
            int p5 = HistogramPercentile(hist, count, 0.05);
            int p75 = HistogramPercentile(hist, count, 0.75);
            int p95 = HistogramPercentile(hist, count, 0.95);
            double p50 = HistogramMedian(hist, count);
            if (p75 < AutoBrightnessDarkRoiP75Min)
            {
                reason = "暗区回退73";
                return false;
            }
            if (p95 - p5 < AutoBrightnessFlatRangeMin)
            {
                reason = "平坦回退73";
                return false;
            }
            median = p50;
            reason = "ROI中位数";
            return true;
        }

        /// <summary>按与曲面分析一致的取整/裁剪口径预处理屏蔽矩形，返回有效矩形数量。</summary>
        private static int PrepareMaskCoords(IList<RoiRect> masks, int width, int height)
        {
            if (masks == null || masks.Count == 0) return 0;
            int capacity = masks.Count * 4;
            int[] coords = tlsAutoBrightnessMaskCoords;
            if (coords == null || coords.Length < capacity)
            {
                coords = new int[capacity];
                tlsAutoBrightnessMaskCoords = coords;
            }
            int count = 0;
            for (int i = 0; i < masks.Count; i++)
            {
                RoiRect rect = masks[i];
                if (double.IsNaN(rect.Row1) || double.IsInfinity(rect.Row1)
                    || double.IsNaN(rect.Row2) || double.IsInfinity(rect.Row2)
                    || double.IsNaN(rect.Col1) || double.IsInfinity(rect.Col1)
                    || double.IsNaN(rect.Col2) || double.IsInfinity(rect.Col2))
                    continue;
                int r1 = RoundMaskCoord(Math.Min(rect.Row1, rect.Row2));
                int r2 = RoundMaskCoord(Math.Max(rect.Row1, rect.Row2));
                int c1 = RoundMaskCoord(Math.Min(rect.Col1, rect.Col2));
                int c2 = RoundMaskCoord(Math.Max(rect.Col1, rect.Col2));
                if (r1 < 0) r1 = 0;
                if (c1 < 0) c1 = 0;
                if (r2 >= height) r2 = height - 1;
                if (c2 >= width) c2 = width - 1;
                if (r1 > r2 || c1 > c2) continue;
                int off = count * 4;
                coords[off] = r1;
                coords[off + 1] = c1;
                coords[off + 2] = r2;
                coords[off + 3] = c2;
                count++;
            }
            return count;
        }

        private static int RoundMaskCoord(double value)
        {
            if (value <= int.MinValue) return int.MinValue + 1;
            if (value >= int.MaxValue) return int.MaxValue;
            return (int)Math.Round(value, MidpointRounding.AwayFromZero);
        }

        private static bool IsSampleMasked(int maskCount, int row, int col)
        {
            int[] coords = tlsAutoBrightnessMaskCoords;
            for (int i = 0; i < maskCount; i++)
            {
                int off = i * 4;
                if (row >= coords[off] && col >= coords[off + 1]
                    && row <= coords[off + 2] && col <= coords[off + 3]) return true;
            }
            return false;
        }

        private static int HistogramPercentile(int[] hist, int count, double q)
        {
            int target = (int)Math.Round((count - 1) * q);
            if (target < 0) target = 0; else if (target >= count) target = count - 1;
            return HistogramValueAtRank(hist, target);
        }

        private static double HistogramMedian(int[] hist, int count)
        {
            if (count <= 0) return DefaultRoiBrightnessGray;
            if ((count & 1) == 1) return HistogramValueAtRank(hist, count / 2);
            int low = HistogramValueAtRank(hist, count / 2 - 1);
            int high = HistogramValueAtRank(hist, count / 2);
            return (low + high) * 0.5;
        }

        private static int HistogramValueAtRank(int[] hist, int rank)
        {
            if (rank < 0) rank = 0;
            int acc = 0;
            for (int v = 0; v < 256; v++)
            {
                acc += hist[v];
                if (acc > rank) return v;
            }
            return 255;
        }

        private sealed class WorkBufferSet
        {
            public int Capacity;
            public float[] Feature;
            public float[] Heights;
            public bool[] OutputValid;
            public byte[] Enhanced;
            public float[] WorkGray;
            public float[] ColProfile;
        }

        [ThreadStatic]
        private static WorkBufferSet tlsWorkBuffers;

        /// <summary>检测热路径租用线程本地工作缓冲，避免每帧分配多个 LOH 大数组；同线程串行调用时复用。</summary>
        private static void RentWorkBuffers(int count, int workW, bool needEnhanced,
            out float[] feature, out float[] heights, out bool[] valid, out byte[] enhanced,
            out float[] workGray, out float[] colProfile)
        {
            WorkBufferSet b = tlsWorkBuffers;
            if (b == null)
            {
                b = new WorkBufferSet();
                tlsWorkBuffers = b;
            }
            if (b.Capacity < count)
            {
                b.Capacity = count;
                b.Feature = new float[count];
                b.Heights = new float[count];
                b.OutputValid = new bool[count];
                b.WorkGray = new float[count];
            }
            if (needEnhanced && (b.Enhanced == null || b.Enhanced.Length < count))
                b.Enhanced = new byte[count];
            if (b.ColProfile == null || b.ColProfile.Length < workW)
                b.ColProfile = new float[workW];
            feature = b.Feature;
            heights = b.Heights;
            valid = b.OutputValid;
            enhanced = needEnhanced ? b.Enhanced : null;
            workGray = b.WorkGray;
            colProfile = b.ColProfile;
        }

        public static GrayFeatureResult Analyze(GrayRoiSource source, IList<RoiRect> localMasks,
            CancellationToken cancellationToken = default(CancellationToken), double contrast = GrayFeatureEnhancer.DefaultContrast,
            double roiBrightnessGray = DefaultRoiBrightnessGray, bool reuseBuffers = false, bool computeEnhanced = true,
            bool useNoiseThresholdScale = false, double noiseReferenceSigma = DefaultRoiNoiseSigma,
            double noiseCalibrationBandRatio = RoiNoiseCalibrationBandRatio,
            GrayProfileChannelOptions profileOptions = null,
            double weakSpotPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
            UnifiedScaleSpaceOptions unifiedScaleSpaceOptions = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source == null || source.Width <= 0 || source.Height <= 0) return null;
            string brightnessReason;
            double brightnessGray = ResolveRoiBrightnessGray(source, localMasks, roiBrightnessGray, out brightnessReason);
            double thresholdBrightnessGray = brightnessGray;
            double roiNoiseSigma = 0;
            double thresholdScale = brightnessGray / DefaultRoiBrightnessGray;
            string thresholdScaleReason = brightnessReason;
            if (useNoiseThresholdScale)
            {
                thresholdBrightnessGray = ResolveNoiseThresholdBrightness(source, localMasks,
                    noiseReferenceSigma, noiseCalibrationBandRatio,
                    out roiNoiseSigma, out thresholdScale, out thresholdScaleReason);
            }
            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            bool pointerMode = IsPointerOnly(source, pixelCount);
            if (!hasBytes && !hasFloats && !pointerMode) return null;
            if (!ForceManagedForTests && EnsureNative())
            {
                try
                {
                    // v3 原生路径：同一帧内完成细尺度 Hessian、粗尺度 DoG 与统一响应场
                    bool useNativeUnified = false;
                    double unifiedDetectGain = 0;
                    double unifiedScoreGain = 0;
                    if (nativeUnifiedAvailable)
                    {
                        double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                            weakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
                        if (!GrayHillDetectionParams.IsWeakSpotDisabled(weakPeak))
                        {
                            double b = thresholdScale > 0 && !double.IsNaN(thresholdScale) && !double.IsInfinity(thresholdScale)
                                ? thresholdScale
                                : NormalizeRoiBrightnessGray(brightnessGray) / DefaultRoiBrightnessGray;
                            double weakScale = Math.Max(b, GrayHillDetectionParams.MinWeakSpotThresholdScale);
                            double weakThreshold = GrayHillDetectionParams.MapWeakSpotResponseThreshold(weakPeak, weakScale);
                            double weakReference = GrayHillDetectionParams.MapWeakSpotResponseThreshold(
                                GrayHillDetectionParams.DefaultWeakSpotPeakThreshold, weakScale);
                            double zGate = GrayHillDetectionParams.ObviousnessReferenceThreshold * ZRef;
                            double coarseScale = unifiedScaleSpaceOptions != null
                                && unifiedScaleSpaceOptions.CoarseScale > 0
                                && !double.IsNaN(unifiedScaleSpaceOptions.CoarseScale)
                                ? unifiedScaleSpaceOptions.CoarseScale
                                : UnifiedScaleSpaceEvidence.CoarseScale;
                            unifiedDetectGain = zGate / Math.Max(1e-6, weakThreshold) * coarseScale;
                            unifiedScoreGain = zGate / Math.Max(1e-6, weakReference) * coarseScale;
                            useNativeUnified = true;
                        }
                    }
                    GrayFeatureResult nativeResult = nativeStructureAvailable
                        ? AnalyzeNativeStructure(source, localMasks, width, height, hasBytes, thresholdBrightnessGray,
                            reuseBuffers, computeEnhanced, useNativeUnified, unifiedDetectGain, unifiedScoreGain)
                        : AnalyzeNative(source, localMasks, width, height, hasBytes, thresholdBrightnessGray,
                            reuseBuffers, computeEnhanced);
                    if (nativeResult != null)
                    {
                        GrayProfileChannelAnalyzer.Apply(nativeResult, thresholdBrightnessGray, profileOptions);
                        nativeResult.RoiBrightnessGray = brightnessGray;
                        nativeResult.RoiBrightnessGrayReason = brightnessReason;
                        nativeResult.ThresholdScale = thresholdScale;
                        nativeResult.RoiNoiseSigma = roiNoiseSigma;
                        nativeResult.ThresholdScaleReason = thresholdScaleReason;
                        cancellationToken.ThrowIfCancellationRequested();
                        return nativeResult;
                    }
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
                catch (BadImageFormatException) { }
            }
            // 原生不可用或入口缺失时，指针模式先落托管缓冲再走旧实现
            GrayRoiSource managedSource = pointerMode ? source.MaterializeCopy() : source;
            GrayFeatureResult managedResult = AnalyzeManaged(managedSource, localMasks, cancellationToken, contrast, thresholdBrightnessGray);
            GrayProfileChannelAnalyzer.Apply(managedResult, thresholdBrightnessGray, profileOptions);
            managedResult.RoiBrightnessGray = brightnessGray;
            managedResult.RoiBrightnessGrayReason = brightnessReason;
            managedResult.ThresholdScale = thresholdScale;
            managedResult.RoiNoiseSigma = roiNoiseSigma;
            managedResult.ThresholdScaleReason = thresholdScaleReason;
            return managedResult;
        }

        /// <summary>是否为仅有原生指针、无托管像素数组的 ROI 视图。</summary>
        private static bool IsPointerOnly(GrayRoiSource source, int pixelCount)
        {
            if (source == null || !source.HasNativePointer || source.PixelIsFloat) return false;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            return !hasBytes && !hasFloats;
        }

        private static GrayFeatureResult AnalyzeManaged(GrayRoiSource source, IList<RoiRect> localMasks,
            CancellationToken cancellationToken = default(CancellationToken), double contrast = GrayFeatureEnhancer.DefaultContrast,
            double roiBrightnessGray = DefaultRoiBrightnessGray)
        {
            roiBrightnessGray = NormalizeRoiBrightnessGray(roiBrightnessGray);
            cancellationToken.ThrowIfCancellationRequested();
            if (source == null || source.Width <= 0 || source.Height <= 0) return null;
            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            if (!hasBytes && !hasFloats) return null;
            byte[] srcBytes = hasBytes ? source.GrayBytes : null;
            float[] srcFloats = hasBytes ? null : source.Gray;

            int workW = width;
            int workH = height;
            int maxSide = Math.Max(width, height);
            if (maxSide > WorkMaxSide)
            {
                double factor = WorkMaxSide / (double)maxSide;
                workW = Math.Max(2, (int)Math.Round(width * factor, MidpointRounding.AwayFromZero));
                workH = Math.Max(2, (int)Math.Round(height * factor, MidpointRounding.AwayFromZero));
                if (workW > width) workW = width;
                if (workH > height) workH = height;
            }

            // 工作尺度块均值图（与旧分析器一致的整数块边界）；屏蔽块标记无效
            int count = workW * workH;
            float[] work = new float[count];
            bool[] workValid = new bool[count];
            int invalidFloatCount = DownsampleMean(srcBytes, srcFloats, width, height, workW, workH,
                localMasks, work, workValid, cancellationToken);

            // 列中值剖面（供剖面通道使用；二维结构分析内部再做照明基线建模）
            float[] colProfile = new float[workW];
            float[] colBuf = new float[workH];
            for (int x = 0; x < workW; x++)
            {
                int m = 0;
                for (int y = 0; y < workH; y++)
                {
                    int idx = y * workW + x;
                    if (workValid[idx]) colBuf[m++] = work[idx];
                }
                colProfile[x] = m > 0 ? Median(colBuf, m) : 0f;
            }
            float[] heights = new float[count];
            float[] feature = new float[count];

            // 显示底图：有效块 2%~98% 稳健拉伸到 0~255，保持与原显示底图接近的亮度范围
            byte[] enhanced = BuildEnhancedGray(work, workValid, colProfile, workW, workH);

            GrayLocalField field = new GrayLocalField
            {
                Width = workW,
                Height = workH,
                NodesX = 1,
                NodesY = 1,
                Sigma = new double[] { 1.0 },
                DeadbandLow = new double[] { 0.0 },
                DeadbandHigh = new double[] { 0.0 },
                EdgeGate = new double[] { 0.0 },
                EnvelopePos = new double[] { 0.0 },
                EnvelopeNeg = new double[] { 0.0 },
                SigmaMedian = 1.0, SigmaMin = 1.0, SigmaMax = 1.0,
                DeadbandLowMedian = 0, DeadbandLowMin = 0, DeadbandLowMax = 0,
                DeadbandHighMedian = 0, DeadbandHighMin = 0, DeadbandHighMax = 0,
                EdgeGateMedian = 0, EdgeGateMin = 0, EdgeGateMax = 0
            };

            bool[] outputValid = workValid;
            GrayFeatureResult result = new GrayFeatureResult
            {
                Feature = feature,
                HeightMap = heights,
                DetectHeightMap = heights,
                EnhancedGray = enhanced,
                OutputValid = outputValid,
                WorkGray = work,
                ColumnProfile = colProfile,
                LocalField = field,
                Width = workW,
                Height = workH,
                DeadbandLow = 0,
                DeadbandHigh = 0,
                EdgeGate = 0,
                NoiseSigma = 1.0,
                InvalidPixelCount = invalidFloatCount
            };
            ApplyStructureAnalysis(work, outputValid, workW, workH, roiBrightnessGray, false,
                feature, heights, result, cancellationToken);
            return result;
        }

        /// <summary>
        /// 方向无关二维结构分析：在完成下采样/列剖面后覆盖旧方向通道高度与原始响应，
        /// 并把工作信号帧、结构帧挂到统一 SignalResult 上；保留原有 WorkGray/ColumnProfile/Enhanced 输出。
        /// </summary>
        private static void ApplyStructureAnalysis(float[] work, bool[] valid, int workW, int workH,
            double roiBrightnessGray, bool reuseBuffers, float[] featureOut, float[] heightOut,
            GrayFeatureResult result, CancellationToken cancellationToken)
        {
            if (work == null || valid == null || featureOut == null || heightOut == null || result == null) return;
            double brightnessScale = NormalizeRoiBrightnessGray(roiBrightnessGray) / DefaultRoiBrightnessGray;
            GrayStructureWorkspace workspace = GrayStructureWorkspace.Acquire(reuseBuffers, workW * workH, workW, workH);
            GrayStructureFrame frame = HessianStructureAnalyzer.Analyze(work, result.ColumnProfile, valid, workW, workH,
                brightnessScale, workspace, cancellationToken);
            int count = workW * workH;
            Array.Copy(frame.CombinedZ, featureOut, count);
            Array.Copy(frame.CombinedHeight, heightOut, count);
            result.Feature = featureOut;
            result.HeightMap = heightOut;
            result.DetectHeightMap = heightOut;
            result.OutputValid = valid;
            result.WorkGray = work;
            GraySignalResult signals = result.Signals;
            if (signals == null)
            {
                signals = new GraySignalResult();
                result.Signals = signals;
            }
            signals.Signal = new GraySignalFrame
            {
                Width = workW,
                Height = workH,
                Valid = valid,
                WorkGray = work,
                LocalNoise = frame.LocalNoise,
                ColumnProfile = result.ColumnProfile
            };
            signals.Structure = frame;
        }

        private static bool nativeLoadAttempted;
        private static bool nativeAvailable;
        private static bool nativeStructureAvailable;
        private static bool nativeUnifiedAvailable;
        private static bool nativeExactBlurAvailable;
        private static bool nativeMeanAvailable;
        private static readonly object NativeLoadLock = new object();

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_gray_analyze(IntPtr gray, int isFloat, int srcW, int srcH,
            IntPtr masks, int maskCount, int workW, int workH,
            IntPtr outFeature, IntPtr outHeight, IntPtr outValid, IntPtr outEnhanced, double roiBrightnessGray,
            IntPtr outWork, IntPtr outColProfile);

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_gray_analyze_strided(IntPtr gray, int isFloat, int srcW, int srcH, int srcStride,
            IntPtr masks, int maskCount, int workW, int workH,
            IntPtr outFeature, IntPtr outHeight, IntPtr outValid, IntPtr outEnhanced, double roiBrightnessGray,
            IntPtr outWork, IntPtr outColProfile);

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_algo_abi_version();

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern double fd_roi_mean_byte(IntPtr gray, int width, int height, int stride);

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_box_blur3_exact_batch(IntPtr src, int taskCount, int w, int h,
            IntPtr[] dsts, IntPtr[] bufAs, IntPtr[] bufBs, int[] sizes);

        /// <summary>批量精确盒式模糊：多尺度任务按行/列统一并行，单任务结果与 TryBoxBlur3Exact 逐位一致。</summary>
        public static bool TryBoxBlur3ExactBatch(float[] src, int w, int h,
            float[][] dsts, float[][] bufAs, float[][] bufBs, int[] sizes, int taskCount)
        {
            if (!EnsureNative() || !nativeExactBlurAvailable) return false;
            if (src == null || dsts == null || bufAs == null || bufBs == null || sizes == null
                || taskCount <= 0 || taskCount > dsts.Length || taskCount > bufAs.Length
                || taskCount > bufBs.Length || taskCount > sizes.Length) return false;
            List<GCHandle> handles = new List<GCHandle>(taskCount * 3 + 1);
            IntPtr[] dstPtrs = new IntPtr[taskCount];
            IntPtr[] bufAPtrs = new IntPtr[taskCount];
            IntPtr[] bufBPtrs = new IntPtr[taskCount];
            try
            {
                for (int t = 0; t < taskCount; t++)
                {
                    if (dsts[t] == null || bufAs[t] == null || bufBs[t] == null) return false;
                    GCHandle hd = GCHandle.Alloc(dsts[t], GCHandleType.Pinned);
                    handles.Add(hd);
                    dstPtrs[t] = hd.AddrOfPinnedObject();
                    GCHandle ha = GCHandle.Alloc(bufAs[t], GCHandleType.Pinned);
                    handles.Add(ha);
                    bufAPtrs[t] = ha.AddrOfPinnedObject();
                    GCHandle hb = GCHandle.Alloc(bufBs[t], GCHandleType.Pinned);
                    handles.Add(hb);
                    bufBPtrs[t] = hb.AddrOfPinnedObject();
                }
                GCHandle hs = GCHandle.Alloc(src, GCHandleType.Pinned);
                handles.Add(hs);
                int rc = fd_box_blur3_exact_batch(hs.AddrOfPinnedObject(), taskCount, w, h,
                    dstPtrs, bufAPtrs, bufBPtrs, sizes);
                return rc == 0;
            }
            catch (EntryPointNotFoundException) { nativeExactBlurAvailable = false; return false; }
            catch (DllNotFoundException) { return false; }
            finally
            {
                for (int i = 0; i < handles.Count; i++)
                    if (handles[i].IsAllocated) handles[i].Free();
            }
        }

        /// <summary>原生 AVX2 快速计算 ROI 字节灰度均值；仅支持零拷贝 byte 指针视图，失败返回 false 由调用方回退 HALCON。</summary>
        public static bool TryComputeRoiByteMean(GrayRoiSource source, out double mean)
        {
            mean = 0;
            if (source == null || !source.HasNativePointer || source.PixelIsFloat) return false;
            if (!EnsureNative() || !nativeMeanAvailable) return false;
            try
            {
                double value = fd_roi_mean_byte(source.PixelPointer, source.Width, source.Height, source.Stride);
                if (double.IsNaN(value) || double.IsInfinity(value) || value < 0) return false;
                mean = value;
                return true;
            }
            catch (EntryPointNotFoundException) { nativeMeanAvailable = false; return false; }
            catch (DllNotFoundException) { return false; }
        }

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_gray_analyze_v2(IntPtr gray, int isFloat, int srcW, int srcH, int srcStride,
            IntPtr masks, int maskCount, int workW, int workH,
            IntPtr outValid, IntPtr outEnhanced, double roiBrightnessGray,
            IntPtr outWork, IntPtr outColProfile,
            IntPtr outLineZ, IntPtr outBlobZ, IntPtr outCombinedZ,
            IntPtr outLineHeight, IntPtr outBlobHeight, IntPtr outCombinedHeight,
            IntPtr outLineContrast, IntPtr outBlobContrast,
            IntPtr outCos2, IntPtr outSin2, IntPtr outCoherence, IntPtr outSupportLength, IntPtr outSupportRatio,
            IntPtr outLineScale, IntPtr outBlobScale, IntPtr outDominantType,
            IntPtr outPolarity, IntPtr outLocalNoise);

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_gray_analyze_v3(IntPtr gray, int isFloat, int srcW, int srcH, int srcStride,
            IntPtr masks, int maskCount, int workW, int workH,
            IntPtr outValid, IntPtr outEnhanced, double roiBrightnessGray,
            IntPtr outWork, IntPtr outColProfile,
            IntPtr outLineZ, IntPtr outBlobZ, IntPtr outCombinedZ,
            IntPtr outLineHeight, IntPtr outBlobHeight, IntPtr outCombinedHeight,
            IntPtr outLineContrast, IntPtr outBlobContrast,
            IntPtr outCos2, IntPtr outSin2, IntPtr outCoherence, IntPtr outSupportLength, IntPtr outSupportRatio,
            IntPtr outLineScale, IntPtr outBlobScale, IntPtr outDominantType,
            IntPtr outPolarity, IntPtr outLocalNoise,
            IntPtr outCoarseZ, IntPtr outUnifiedZ, IntPtr outUnifiedHeight, IntPtr outDogScale,
            double detectGain, double scoreGain,
            int marginLeft, int marginRight, int marginTop, int marginBottom);

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_box_blur3_exact(IntPtr src, IntPtr dst, IntPtr bufA, IntPtr bufB,
            int w, int h, int size);

        /// <summary>原生精确盒式模糊是否可用（可并发调用，无全局锁）。</summary>
        internal static bool NativeExactBlurAvailable
        {
            get { return !ForceManagedForTests && EnsureNative() && nativeExactBlurAvailable; }
        }

        /// <summary>原生精确盒式模糊：结果与托管 GrayDefectRefiner.BoxBlur3 一致；原生不可用时返回 false。</summary>
        internal static bool TryBoxBlur3Exact(float[] src, float[] dst, float[] bufA, float[] bufB,
            int w, int h, int size)
        {
            if (ForceManagedForTests || !EnsureNative() || !nativeExactBlurAvailable) return false;
            int count = w * h;
            if (src == null || dst == null || bufA == null || bufB == null
                || src.Length < count || dst.Length < count || bufA.Length < count || bufB.Length < count)
                return false;
            List<GCHandle> handles = new List<GCHandle>(4);
            try
            {
                IntPtr pSrc, pDst, pA, pB;
                PinArray(src, handles, out pSrc);
                PinArray(dst, handles, out pDst);
                PinArray(bufA, handles, out pA);
                PinArray(bufB, handles, out pB);
                return fd_box_blur3_exact(pSrc, pDst, pA, pB, w, h, size) == 0;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            catch (BadImageFormatException) { return false; }
            finally
            {
                for (int i = 0; i < handles.Count; i++)
                    if (handles[i].IsAllocated) handles[i].Free();
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibrary(string path);

        private static bool EnsureNative()
        {
            if (nativeLoadAttempted) return nativeAvailable;
            lock (NativeLoadLock)
            {
                if (nativeLoadAttempted) return nativeAvailable;
                nativeLoadAttempted = true;
                try
                {
                    string dir = Path.GetDirectoryName(typeof(GrayAnomalyEnhancer).Assembly.Location);
                    string path = Path.Combine(string.IsNullOrEmpty(dir) ? "." : dir, "FastDefectCoatAlgo.dll");
                    nativeAvailable = File.Exists(path) && LoadLibrary(path) != IntPtr.Zero;
                    nativeStructureAvailable = false;
                    nativeUnifiedAvailable = false;
                    nativeExactBlurAvailable = false;
                    nativeMeanAvailable = false;
                    if (nativeAvailable)
                    {
                        try
                        {
                            int abiVersion = fd_algo_abi_version();
                            nativeStructureAvailable = abiVersion >= 2;
                            nativeUnifiedAvailable = abiVersion >= 3;
                            nativeExactBlurAvailable = abiVersion >= 3;
                            nativeMeanAvailable = abiVersion >= 3;
                                }
                        catch (EntryPointNotFoundException)
                        {
                            nativeStructureAvailable = false;
                            nativeUnifiedAvailable = false;
                            nativeExactBlurAvailable = false;
                                }
                    }
                }
                catch
                {
                    nativeAvailable = false;
                }
                return nativeAvailable;
            }
        }

        private static bool HasByteInput(GrayRoiSource source, bool hasBytes, int pixelCount)
        {
            if (hasBytes) return true;
            if (source == null || source.PixelIsFloat) return false;
            return source.HasNativePointer;
        }

        private static void PinArray(Array arr, List<GCHandle> handles, out IntPtr ptr)
        {
            if (arr == null) { ptr = IntPtr.Zero; return; }
            GCHandle h = GCHandle.Alloc(arr, GCHandleType.Pinned);
            handles.Add(h);
            ptr = h.AddrOfPinnedObject();
        }

        private static GrayFeatureResult AnalyzeNativeStructure(GrayRoiSource source, IList<RoiRect> localMasks,
            int width, int height, bool hasBytes, double roiBrightnessGray, bool reuseBuffers, bool computeEnhanced,
            bool useNativeUnified = false, double unifiedDetectGain = 0, double unifiedScoreGain = 0)
        {
            roiBrightnessGray = NormalizeRoiBrightnessGray(roiBrightnessGray);
            int workW = width;
            int workH = height;
            int maxSide = Math.Max(width, height);
            if (maxSide > WorkMaxSide)
            {
                double factor = WorkMaxSide / (double)maxSide;
                workW = Math.Max(2, (int)Math.Round(width * factor, MidpointRounding.AwayFromZero));
                workH = Math.Max(2, (int)Math.Round(height * factor, MidpointRounding.AwayFromZero));
                if (workW > width) workW = width;
                if (workH > height) workH = height;
            }
            int count = workW * workH;
            GrayStructureWorkspace workspace = GrayStructureWorkspace.Acquire(reuseBuffers, count, workW, workH);
            GrayStructureFrame frame = workspace.Frame;
            frame.HasNativeUnified = false;
            bool canUnified = useNativeUnified
                && frame.UnifiedCoarseZ != null && frame.UnifiedZ != null
                && frame.UnifiedHeight != null && frame.UnifiedDogScale != null
                && frame.UnifiedCoarseZ.Length >= count && frame.UnifiedZ.Length >= count
                && frame.UnifiedHeight.Length >= count && frame.UnifiedDogScale.Length >= count;
            float[] unusedFeature;
            float[] unusedHeight;
            bool[] outputValid;
            byte[] enhanced;
            float[] workGray;
            float[] colProfile;
            if (reuseBuffers)
            {
                RentWorkBuffers(count, workW, computeEnhanced,
                    out unusedFeature, out unusedHeight, out outputValid, out enhanced, out workGray, out colProfile);
            }
            else
            {
                unusedFeature = null;
                unusedHeight = null;
                outputValid = new bool[count];
                enhanced = computeEnhanced ? new byte[count] : null;
                workGray = new float[count];
                colProfile = new float[workW];
            }
            int maskCount = localMasks == null ? 0 : localMasks.Count;
            bool allValidPixels = maskCount == 0 && HasByteInput(source, hasBytes, width * height);
            int[] maskArr = null;
            if (maskCount > 0)
            {
                maskArr = new int[maskCount * 4];
                for (int i = 0; i < maskCount; i++)
                {
                    RoiRect r = localMasks[i];
                    maskArr[i * 4] = RoundMaskCoord(r.Col1);
                    maskArr[i * 4 + 1] = RoundMaskCoord(r.Row1);
                    maskArr[i * 4 + 2] = RoundMaskCoord(r.Col2);
                    maskArr[i * 4 + 3] = RoundMaskCoord(r.Row2);
                }
            }
            List<GCHandle> handles = new List<GCHandle>(32);
            int invalid = 0;
            try
            {
                bool pointerMode = IsPointerOnly(source, width * height);
                IntPtr grayPointer;
                int isFloatFlag;
                if (pointerMode)
                {
                    grayPointer = source.PixelPointer;
                    isFloatFlag = 0;
                }
                else
                {
                    GCHandle hGray = GCHandle.Alloc(hasBytes ? (object)source.GrayBytes : source.Gray, GCHandleType.Pinned);
                    handles.Add(hGray);
                    grayPointer = hGray.AddrOfPinnedObject();
                    isFloatFlag = hasBytes ? 0 : 1;
                }
                IntPtr masksPtr = IntPtr.Zero;
                if (maskArr != null) PinArray(maskArr, handles, out masksPtr);
                IntPtr validPtr, enhancedPtr, workPtr, colPtr;
                PinArray(outputValid, handles, out validPtr);
                PinArray(enhanced, handles, out enhancedPtr);
                PinArray(workGray, handles, out workPtr);
                PinArray(colProfile, handles, out colPtr);
                IntPtr lineZPtr, blobZPtr, combinedZPtr, lineHPtr, blobHPtr, combinedHPtr, lineCPtr, blobCPtr;
                PinArray(frame.LineZ, handles, out lineZPtr);
                PinArray(frame.BlobZ, handles, out blobZPtr);
                PinArray(frame.CombinedZ, handles, out combinedZPtr);
                PinArray(frame.LineHeight, handles, out lineHPtr);
                PinArray(frame.BlobHeight, handles, out blobHPtr);
                PinArray(frame.CombinedHeight, handles, out combinedHPtr);
                PinArray(frame.LineContrastGray, handles, out lineCPtr);
                PinArray(frame.BlobContrastGray, handles, out blobCPtr);
                IntPtr cos2Ptr, sin2Ptr, cohPtr, supLenPtr, supRatioPtr, lineScalePtr, blobScalePtr;
                IntPtr domPtr, polPtr, noisePtr;
                PinArray(frame.OrientationCos2, handles, out cos2Ptr);
                PinArray(frame.OrientationSin2, handles, out sin2Ptr);
                PinArray(frame.Coherence, handles, out cohPtr);
                PinArray(frame.SupportLength, handles, out supLenPtr);
                PinArray(frame.SupportRatio, handles, out supRatioPtr);
                PinArray(frame.LineScale, handles, out lineScalePtr);
                PinArray(frame.BlobScale, handles, out blobScalePtr);
                PinArray(frame.DominantType, handles, out domPtr);
                PinArray(frame.Polarity, handles, out polPtr);
                PinArray(frame.LocalNoise, handles, out noisePtr);
                int stride = pointerMode ? source.Stride : width;
                if (canUnified)
                {
                    IntPtr coarseZPtr, unifiedZPtr, unifiedHeightPtr, dogScalePtr;
                    PinArray(frame.UnifiedCoarseZ, handles, out coarseZPtr);
                    PinArray(frame.UnifiedZ, handles, out unifiedZPtr);
                    PinArray(frame.UnifiedHeight, handles, out unifiedHeightPtr);
                    PinArray(frame.UnifiedDogScale, handles, out dogScalePtr);
                    invalid = fd_gray_analyze_v3(grayPointer, isFloatFlag, width, height, stride,
                        masksPtr, maskCount, workW, workH, validPtr, enhancedPtr, roiBrightnessGray,
                        workPtr, colPtr, lineZPtr, blobZPtr, combinedZPtr,
                        lineHPtr, blobHPtr, combinedHPtr, lineCPtr, blobCPtr,
                        cos2Ptr, sin2Ptr, cohPtr, supLenPtr, supRatioPtr,
                        lineScalePtr, blobScalePtr, domPtr, polPtr, noisePtr,
                        coarseZPtr, unifiedZPtr, unifiedHeightPtr, dogScalePtr,
                        unifiedDetectGain, unifiedScoreGain,
                        UnifiedScaleSpaceEvidence.MarginLeft, UnifiedScaleSpaceEvidence.MarginRight,
                        UnifiedScaleSpaceEvidence.MarginTop, UnifiedScaleSpaceEvidence.MarginBottom);
                    frame.HasNativeUnified = true;
                }
                else
                {
                    invalid = fd_gray_analyze_v2(grayPointer, isFloatFlag, width, height, stride,
                        masksPtr, maskCount, workW, workH, validPtr, enhancedPtr, roiBrightnessGray,
                        workPtr, colPtr, lineZPtr, blobZPtr, combinedZPtr,
                        lineHPtr, blobHPtr, combinedHPtr, lineCPtr, blobCPtr,
                        cos2Ptr, sin2Ptr, cohPtr, supLenPtr, supRatioPtr,
                        lineScalePtr, blobScalePtr, domPtr, polPtr, noisePtr);
                }
            }
            finally
            {
                for (int i = 0; i < handles.Count; i++)
                    if (handles[i].IsAllocated) handles[i].Free();
            }
            frame.Width = workW;
            frame.Height = workH;
            return new GrayFeatureResult
            {
                AllValid = allValidPixels,
                Feature = frame.CombinedZ,
                HeightMap = frame.CombinedHeight,
                DetectHeightMap = frame.CombinedHeight,
                EnhancedGray = enhanced,
                OutputValid = outputValid,
                WorkGray = workGray,
                ColumnProfile = colProfile,
                LocalField = BuildPlaceholderField(workW, workH),
                Width = workW,
                Height = workH,
                DeadbandLow = 0,
                DeadbandHigh = 0,
                EdgeGate = 0,
                NoiseSigma = 1.0,
                InvalidPixelCount = invalid,
                Signals = new GraySignalResult
                {
                    Signal = new GraySignalFrame
                    {
                        Width = workW,
                        Height = workH,
                        Valid = outputValid,
                        WorkGray = workGray,
                        LocalNoise = frame.LocalNoise,
                        ColumnProfile = colProfile
                    },
                    Structure = frame
                }
            };
        }

        private static GrayFeatureResult AnalyzeNative(GrayRoiSource source, IList<RoiRect> localMasks,
            int width, int height, bool hasBytes, double roiBrightnessGray, bool reuseBuffers, bool computeEnhanced)
        {
            roiBrightnessGray = NormalizeRoiBrightnessGray(roiBrightnessGray);
            int workW = width;
            int workH = height;
            int maxSide = Math.Max(width, height);
            if (maxSide > WorkMaxSide)
            {
                double factor = WorkMaxSide / (double)maxSide;
                workW = Math.Max(2, (int)Math.Round(width * factor, MidpointRounding.AwayFromZero));
                workH = Math.Max(2, (int)Math.Round(height * factor, MidpointRounding.AwayFromZero));
                if (workW > width) workW = width;
                if (workH > height) workH = height;
            }
            int count = workW * workH;
            float[] feature;
            float[] heights;
            bool[] outputValid;
            byte[] enhanced;
            float[] workGray;
            float[] colProfile;
            if (reuseBuffers)
            {
                RentWorkBuffers(count, workW, computeEnhanced,
                    out feature, out heights, out outputValid, out enhanced, out workGray, out colProfile);
            }
            else
            {
                feature = new float[count];
                heights = new float[count];
                outputValid = new bool[count];
                enhanced = computeEnhanced ? new byte[count] : null;
                workGray = new float[count];
                colProfile = new float[workW];
            }
            int maskCount = localMasks == null ? 0 : localMasks.Count;
            int[] maskArr = null;
            if (maskCount > 0)
            {
                maskArr = new int[maskCount * 4];
                for (int i = 0; i < maskCount; i++)
                {
                    RoiRect r = localMasks[i];
                    maskArr[i * 4] = RoundMaskCoord(r.Col1);
                    maskArr[i * 4 + 1] = RoundMaskCoord(r.Row1);
                    maskArr[i * 4 + 2] = RoundMaskCoord(r.Col2);
                    maskArr[i * 4 + 3] = RoundMaskCoord(r.Row2);
                }
            }
            GCHandle hGray = default(GCHandle);
            GCHandle hMasks = default(GCHandle);
            GCHandle hFeature = default(GCHandle);
            GCHandle hHeight = default(GCHandle);
            GCHandle hValid = default(GCHandle);
            GCHandle hEnhanced = default(GCHandle);
            GCHandle hWork = default(GCHandle);
            GCHandle hCol = default(GCHandle);
            int invalid = 0;
            try
            {
                bool pointerMode = IsPointerOnly(source, width * height);
                IntPtr grayPointer;
                int isFloatFlag;
                if (pointerMode)
                {
                    // 零拷贝：直接传 HALCON 图像内存指针与整图行步长，不分配/拷贝托管像素数组
                    grayPointer = source.PixelPointer;
                    isFloatFlag = 0;
                }
                else
                {
                    hGray = GCHandle.Alloc(hasBytes ? (object)source.GrayBytes : source.Gray, GCHandleType.Pinned);
                    grayPointer = hGray.AddrOfPinnedObject();
                    isFloatFlag = hasBytes ? 0 : 1;
                }
                if (maskArr != null) hMasks = GCHandle.Alloc(maskArr, GCHandleType.Pinned);
                hFeature = GCHandle.Alloc(feature, GCHandleType.Pinned);
                hHeight = GCHandle.Alloc(heights, GCHandleType.Pinned);
                hValid = GCHandle.Alloc(outputValid, GCHandleType.Pinned);
                hWork = GCHandle.Alloc(workGray, GCHandleType.Pinned);
                hCol = GCHandle.Alloc(colProfile, GCHandleType.Pinned);
                if (enhanced != null) hEnhanced = GCHandle.Alloc(enhanced, GCHandleType.Pinned);
                IntPtr masksPointer = maskArr != null ? hMasks.AddrOfPinnedObject() : IntPtr.Zero;
                IntPtr enhancedPointer = enhanced != null ? hEnhanced.AddrOfPinnedObject() : IntPtr.Zero;
                if (pointerMode)
                {
                    invalid = fd_gray_analyze_strided(grayPointer, 0, width, height, source.Stride,
                        masksPointer, maskCount, workW, workH,
                        hFeature.AddrOfPinnedObject(), hHeight.AddrOfPinnedObject(),
                        hValid.AddrOfPinnedObject(), enhancedPointer, roiBrightnessGray,
                        hWork.AddrOfPinnedObject(), hCol.AddrOfPinnedObject());
                }
                else
                {
                    invalid = fd_gray_analyze(grayPointer, isFloatFlag, width, height,
                        masksPointer, maskCount, workW, workH,
                        hFeature.AddrOfPinnedObject(), hHeight.AddrOfPinnedObject(),
                        hValid.AddrOfPinnedObject(), enhancedPointer, roiBrightnessGray,
                        hWork.AddrOfPinnedObject(), hCol.AddrOfPinnedObject());
                }
            }
            finally
            {
                if (hGray.IsAllocated) hGray.Free();
                if (hMasks.IsAllocated) hMasks.Free();
                if (hFeature.IsAllocated) hFeature.Free();
                if (hHeight.IsAllocated) hHeight.Free();
                if (hValid.IsAllocated) hValid.Free();
                if (hEnhanced.IsAllocated) hEnhanced.Free();
                if (hWork.IsAllocated) hWork.Free();
                if (hCol.IsAllocated) hCol.Free();
            }
            GrayFeatureResult result = new GrayFeatureResult
            {
                Feature = feature,
                HeightMap = heights,
                DetectHeightMap = heights,
                EnhancedGray = enhanced,
                OutputValid = outputValid,
                WorkGray = workGray,
                ColumnProfile = colProfile,
                LocalField = BuildPlaceholderField(workW, workH),
                Width = workW,
                Height = workH,
                DeadbandLow = 0,
                DeadbandHigh = 0,
                EdgeGate = 0,
                NoiseSigma = 1.0,
                InvalidPixelCount = invalid
            };
            ApplyStructureAnalysis(workGray, outputValid, workW, workH, roiBrightnessGray, reuseBuffers,
                feature, heights, result, System.Threading.CancellationToken.None);
            return result;
        }

        private static GrayLocalField BuildPlaceholderField(int workW, int workH)
        {
            return new GrayLocalField
            {
                Width = workW,
                Height = workH,
                NodesX = 1,
                NodesY = 1,
                Sigma = new double[] { 1.0 },
                DeadbandLow = new double[] { 0.0 },
                DeadbandHigh = new double[] { 0.0 },
                EdgeGate = new double[] { 0.0 },
                EnvelopePos = new double[] { 0.0 },
                EnvelopeNeg = new double[] { 0.0 },
                SigmaMedian = 1.0, SigmaMin = 1.0, SigmaMax = 1.0,
                DeadbandLowMedian = 0, DeadbandLowMin = 0, DeadbandLowMax = 0,
                DeadbandHighMedian = 0, DeadbandHighMin = 0, DeadbandHighMax = 0,
                EdgeGateMedian = 0, EdgeGateMin = 0, EdgeGateMax = 0
            };
        }

        /// <summary>
        /// 工作尺度块均值（整数块边界，字节与浮点输入通用）。
        /// 与屏蔽矩形相交的块标记为无效（均值仍按块内未屏蔽像素计算，供背景参考）；
        /// 浮点输入中的 NaN/Inf 像素同样使所在块无效。返回非屏蔽无效像素计数。
        /// </summary>
        private static int DownsampleMean(byte[] srcBytes, float[] srcFloats,
            int srcW, int srcH, int workW, int workH, IList<RoiRect> localMasks,
            float[] output, bool[] outputValid, CancellationToken token)
        {
            bool hasMasks = localMasks != null && localMasks.Count > 0;
            int invalidPixels = 0;
            object sync = new object();
            Parallel.For(0, workH, wy =>
            {
                if ((wy & 15) == 0) token.ThrowIfCancellationRequested();
                int r0 = (int)((long)wy * srcH / workH);
                int r1 = (int)((long)(wy + 1) * srcH / workH);
                if (r1 <= r0) r1 = Math.Min(srcH, r0 + 1);
                int localInvalid = 0;
                for (int wx = 0; wx < workW; wx++)
                {
                    int c0 = (int)((long)wx * srcW / workW);
                    int c1 = (int)((long)(wx + 1) * srcW / workW);
                    if (c1 <= c0) c1 = Math.Min(srcW, c0 + 1);
                    bool masked = false;
                    if (hasMasks)
                    {
                        int rEnd = r1 - 1;
                        int cEnd = c1 - 1;
                        for (int m = 0; m < localMasks.Count; m++)
                        {
                            RoiRect rect = localMasks[m];
                            if (rect.Row1 <= rEnd && rect.Row2 >= r0 && rect.Col1 <= cEnd && rect.Col2 >= c0)
                            {
                                masked = true;
                                break;
                            }
                        }
                    }
                    double sum = 0;
                    int n = 0;
                    bool badFloat = false;
                    for (int r = r0; r < r1; r++)
                    {
                        int rowOff = r * srcW;
                        if (srcBytes != null)
                        {
                            for (int c = c0; c < c1; c++) { sum += srcBytes[rowOff + c]; n++; }
                        }
                        else
                        {
                            for (int c = c0; c < c1; c++)
                            {
                                double v = srcFloats[rowOff + c];
                                if (double.IsNaN(v) || double.IsInfinity(v))
                                {
                                    if (!masked) localInvalid++;
                                    badFloat = true;
                                    continue;
                                }
                                sum += v;
                                n++;
                            }
                        }
                    }
                    int outIdx = wy * workW + wx;
                    output[outIdx] = n > 0 ? (float)(sum / n) : 0f;
                    outputValid[outIdx] = !masked && !badFloat;
                }
                if (localInvalid > 0)
                {
                    lock (sync) invalidPixels += localInvalid;
                }
            });
            return invalidPixels;
        }

        /// <summary>显示底图：有效块 2%~98% 分位稳健拉伸到 0~255；无效块用列剖面灰度填充。</summary>
        private static byte[] BuildEnhancedGray(float[] work, bool[] workValid, float[] colProfile,
            int w, int h)
        {
            int count = w * h;
            int[] hist = new int[256];
            int validCount = 0;
            for (int i = 0; i < count; i++)
            {
                if (!workValid[i]) continue;
                int v = (int)Math.Round(work[i]);
                if (v < 0) v = 0; else if (v > 255) v = 255;
                hist[v]++;
                validCount++;
            }
            int lo = 0, hi = 255;
            if (validCount > 0)
            {
                int loTarget = Math.Max(0, (int)(validCount * 0.02));
                int hiTarget = Math.Min(validCount - 1, (int)(validCount * 0.98));
                int acc = 0;
                bool loFound = false;
                for (int v = 0; v < 256; v++)
                {
                    acc += hist[v];
                    if (!loFound && acc > loTarget) { lo = v; loFound = true; }
                    if (acc > hiTarget) { hi = v; break; }
                }
                if (hi <= lo) hi = Math.Min(255, lo + 1);
            }
            byte[] enhanced = new byte[count];
            double span = Math.Max(1, hi - lo);
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = off + x;
                    double v = workValid[idx] ? work[idx] : colProfile[x];
                    if (v < 0) v = 0;
                    if (v > 255) v = 255;
                    double t = (v - lo) / span * 255.0;
                    if (t < 0) t = 0; else if (t > 255) t = 255;
                    enhanced[idx] = (byte)Math.Round(t);
                }
            }
            return enhanced;
        }

        private static float Median(float[] values, int n)
        {
            if (n <= 0) return 0f;
            float[] copy = new float[n];
            Array.Copy(values, copy, n);
            Array.Sort(copy);
            if ((n & 1) == 1) return copy[n / 2];
            return (float)(((double)copy[n / 2 - 1] + copy[n / 2]) * 0.5);
        }

        private static double MedianCopy(float[] values, int n)
        {
            return Median(values, n);
        }
    }
}
