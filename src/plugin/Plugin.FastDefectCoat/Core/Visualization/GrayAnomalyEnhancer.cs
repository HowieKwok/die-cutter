using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 三维统计图特征计算（快速缺陷检测插件接入版）：
    /// 1) 工作尺度均值图 + 列中值背景去除（消除照明梯度与左右条带边缘自然滚降）；
    /// 2) 水平暗/亮带匹配通道（大水平尺度各向异性 DoG），覆盖弱暗痕；
    /// 3) 多尺度通用 DoG 通道 + 局部裁剪 MAD 归一化，覆盖斑点/条痕/漏箔等；
    /// 4) 列剖面垂直异常通道，覆盖贴左右边缘的竖向缺陷；
    /// 三通道取最大 |z|，线性映射到 [-1,1] 判定高度（zRef=17.1 时 0.5 种子门限约对应 z=8.55）。
    /// 灰度均值按与标定灰度 73 的比值缩放垂直通道固定灰度死区/斜率，暗图调小、亮图调大。
    /// 所有通道只依赖 ROI 原始灰度与屏蔽矩形，与显示开关无关。
    /// </summary>
    public static class GrayAnomalyEnhancer
    {
        /// <summary>工作图最长边（与原实现一致，384）。</summary>
        public const int WorkMaxSide = 384;
        /// <summary>判定高度映射满幅 z 值。</summary>
        public const double ZRef = 17.1;
        /// <summary>灰度均值默认值（当前测试集 ROI 灰度中位数，等价原系数 1.0）。</summary>
        public const double DefaultRoiBrightnessGray = 73.0;
        /// <summary>灰度均值下限（73*0.25≈18.25，取 19 保证系数不低于原下限）。</summary>
        public const double MinRoiBrightnessGray = 19.0;
        /// <summary>灰度均值上限。</summary>
        public const double MaxRoiBrightnessGray = 255.0;
        /// <summary>边界列剖面死区与缩放（灰度级）。</summary>
        private const double VBoundDead = 10.0;
        private const double VBoundScale = 1.0;
        /// <summary>内部列剖面死区与缩放（仅保留明显竖向缺陷，避免自然照明曲率产生整列弱响应）。</summary>
        private const double VIntDead = 2.5;
        private const double VIntScale = 0.25;

        private static readonly double SqrtPiOver2 = Math.Sqrt(Math.PI / 2.0);

        // 通用 DoG 尺度（工作像素，基于 384 工作宽标定）
        private static readonly double[] IsoScales = { 1.2, 1.8, 2.8, 4.2, 6.5, 10.0 };
        private static readonly double[] AnisoSx = { 8.0, 8.0, 16.0, 16.0, 32.0, 32.0 };
        private static readonly double[] AnisoSy = { 1.5, 3.0, 2.5, 5.0, 3.0, 6.0 };
        private const double AnisoRatio = 2.2;

        /// <summary>将灰度均值归一化到 19~255，非法值回退默认 73。</summary>
        public static double NormalizeRoiBrightnessGray(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return DefaultRoiBrightnessGray;
            if (value < MinRoiBrightnessGray) return MinRoiBrightnessGray;
            if (value > MaxRoiBrightnessGray) return MaxRoiBrightnessGray;
            return value;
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
            double roiBrightnessGray = DefaultRoiBrightnessGray, bool reuseBuffers = false, bool computeEnhanced = true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source == null || source.Width <= 0 || source.Height <= 0) return null;
            int width = source.Width;
            int height = source.Height;
            int pixelCount = width * height;
            bool hasBytes = source.GrayBytes != null && source.GrayBytes.Length >= pixelCount;
            bool hasFloats = source.Gray != null && source.Gray.Length >= pixelCount;
            bool pointerMode = IsPointerOnly(source, pixelCount);
            if (!hasBytes && !hasFloats && !pointerMode) return null;
            if (EnsureNative())
            {
                try
                {
                    GrayFeatureResult nativeResult = AnalyzeNative(source, localMasks, width, height, hasBytes, roiBrightnessGray,
                        reuseBuffers, computeEnhanced);
                    if (nativeResult != null)
                    {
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
            return AnalyzeManaged(managedSource, localMasks, cancellationToken, contrast, roiBrightnessGray);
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

            // 列中值剖面与去背景残差（仅用有效块估计列剖面；无效块残差置 0 避免滤波边界假响应）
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
            float[] residual = new float[count];
            for (int y = 0; y < workH; y++)
            {
                int off = y * workW;
                for (int x = 0; x < workW; x++)
                {
                    int idx = off + x;
                    residual[idx] = workValid[idx] ? work[idx] - colProfile[x] : 0f;
                }
            }

            float[] zBand = ComputeBandChannel(residual, workW, workH, cancellationToken);
            float[] zGen = ComputeGenericChannel(work, workValid, colProfile, workW, workH, cancellationToken);
            float[] zVert = ComputeVerticalChannel(colProfile, workW, roiBrightnessGray);

            // 三通道取最大 |z|，按 ZRef 线性映射到 [-1,1]；屏蔽/无效块置 0 并标记无效
            float[] heights = new float[count];
            float[] feature = new float[count];
            float[] zMap = new float[count];
            for (int y = 0; y < workH; y++)
            {
                int off = y * workW;
                for (int x = 0; x < workW; x++)
                {
                    int idx = off + x;
                    if (!workValid[idx]) continue;
                    double zb = zBand[idx];
                    double zg = zGen[idx];
                    double zv = zVert[x];
                    double z = zb;
                    if (Math.Abs(zg) > Math.Abs(z)) z = zg;
                    if (Math.Abs(zv) > Math.Abs(z)) z = zv;
                    zMap[idx] = (float)z;
                    double abs = Math.Abs(z);
                    double h = abs > 0 ? Math.Min(1.0, abs / ZRef) : 0.0;
                    if (z < 0) h = -h;
                    heights[idx] = (float)h;
                    feature[idx] = (float)z;
                }
            }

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

            return new GrayFeatureResult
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
        }

        private static bool nativeLoadAttempted;
        private static bool nativeAvailable;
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
                }
                catch
                {
                    nativeAvailable = false;
                }
                return nativeAvailable;
            }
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
                    maskArr[i * 4] = (int)Math.Round(r.Col1);
                    maskArr[i * 4 + 1] = (int)Math.Round(r.Row1);
                    maskArr[i * 4 + 2] = (int)Math.Round(r.Col2);
                    maskArr[i * 4 + 3] = (int)Math.Round(r.Row2);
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
            return new GrayFeatureResult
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

        // ---------------- 水平带通道 ----------------
        private static float[] ComputeBandChannel(float[] residual, int w, int h, CancellationToken token)
        {
            float[] hx = new float[w * h];
            BlurX(residual, hx, w, h, 96.0, true, 0f, token);
            float[] v1 = new float[w * h];
            float[] v2 = new float[w * h];
            BlurY(hx, v1, w, h, 3.5, true, 0f, token);
            BlurY(hx, v2, w, h, 8.75, true, 0f, token);
            float[] resp = new float[w * h];
            for (int i = 0; i < resp.Length; i++) resp[i] = v1[i] - v2[i];
            double med = MedianCopy(resp, resp.Length);
            float[] absDev = new float[resp.Length];
            for (int i = 0; i < absDev.Length; i++) absDev[i] = (float)Math.Abs(resp[i] - med);
            double mad = MedianCopy(absDev, absDev.Length);
            double scale = Math.Max(1.4826 * mad, 1e-3);
            float[] z = new float[w * h];
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                    z[off + x] = (float)((resp[off + x] - med) / scale);
            }
            return z;
        }

        // ---------------- 通用多尺度通道 ----------------
        private static float[] ComputeGenericChannel(float[] work, bool[] workValid, float[] colProfile,
            int w, int h, CancellationToken token)
        {
            float[] zFull = new float[w * h];
            int iw = w;
            if (iw <= 20) return zFull;
            int ih = h;
            float[] wint = new float[iw * ih];
            for (int y = 0; y < ih; y++)
            {
                int so = y * w;
                int doff = y * iw;
                for (int x = 0; x < iw; x++)
                {
                    int srcIdx = so + x;
                    // 屏蔽/无效像素用列剖面灰度填充，避免掩膜边界制造假边缘
                    wint[doff + x] = workValid[srcIdx] ? work[srcIdx] : colProfile[x];
                }
            }
            float[] colP = new float[iw];
            float[] colBuf = new float[ih];
            for (int x = 0; x < iw; x++)
            {
                for (int y = 0; y < ih; y++) colBuf[y] = wint[y * iw + x];
                colP[x] = Median(colBuf, ih);
            }
            float[] r = new float[iw * ih];
            for (int y = 0; y < ih; y++)
            {
                int off = y * iw;
                for (int x = 0; x < iw; x++) r[off + x] = wint[off + x] - colP[x];
            }
            float[] best = new float[iw * ih];
            float[] g1 = new float[iw * ih];
            float[] g2 = new float[iw * ih];
            float[] tmp = new float[iw * ih];

            // 各向同性 DoG
            for (int si = 0; si < IsoScales.Length; si++)
            {
                double s = IsoScales[si];
                GaussianBlur(r, g1, iw, ih, s, s, token);
                GaussianBlur(r, g2, iw, ih, s * 1.6, s * 1.6, token);
                CombineDog(best, g1, g2, tmp, iw, ih, 31, 31);
            }
            // 各向异性 DoG（水平条纹/斑点链）
            for (int si = 0; si < AnisoSx.Length; si++)
            {
                double sx = AnisoSx[si];
                double sy = AnisoSy[si];
                GaussianBlur(r, g1, iw, ih, sy, sx, token);
                GaussianBlur(r, g2, iw, ih, sy * AnisoRatio, sx, token);
                CombineDog(best, g1, g2, tmp, iw, ih, 31, 61);
            }
            Buffer.BlockCopy(best, 0, zFull, 0, best.Length * sizeof(float));
            return zFull;
        }

        private static void CombineDog(float[] best, float[] g1, float[] g2, float[] tmp,
            int w, int h, int winY, int winX)
        {
            for (int i = 0; i < tmp.Length; i++) tmp[i] = g1[i] - g2[i];
            CenterLocalNormalize(tmp, w, h, winY, winX);
            for (int i = 0; i < best.Length; i++)
            {
                if (Math.Abs(tmp[i]) > Math.Abs(best[i])) best[i] = tmp[i];
            }
        }

        /// <summary>(map - 中值) / max(sqrt(pi/2)*均值(clip(|map-中值|, cap*MAD)), 0.35*MAD)，原地写回。</summary>
        private static void CenterLocalNormalize(float[] map, int w, int h, int winY, int winX)
        {
            int n = map.Length;
            double med = MedianCopy(map, n);
            float[] absDev = new float[n];
            for (int i = 0; i < n; i++) absDev[i] = (float)Math.Abs(map[i] - med);
            double g = Math.Max(1e-3, 1.4826 * MedianCopy(absDev, n));
            double cap = 1.5 * g;
            float[] clipped = new float[n];
            for (int i = 0; i < n; i++)
            {
                double a = Math.Abs(map[i] - med);
                clipped[i] = (float)Math.Min(a, cap);
            }
            BoxMean(clipped, winY, winX, w, h);
            double floor = 0.35 * g;
            for (int i = 0; i < n; i++)
            {
                double scale = SqrtPiOver2 * clipped[i];
                if (scale < floor) scale = floor;
                map[i] = (float)((map[i] - med) / scale);
            }
        }

        // ---------------- 垂直列剖面通道 ----------------
        private static float[] ComputeVerticalChannel(float[] colProfile, int w, double roiBrightnessGray)
        {
            double b = NormalizeRoiBrightnessGray(roiBrightnessGray) / DefaultRoiBrightnessGray;
            double boundDead = VBoundDead * b;
            double boundScale = VBoundScale * b;
            double intDead = VIntDead * b;
            double intScale = VIntScale * b;
            float[] dev = new float[w];
            float[] window = new float[21];
            for (int x = 0; x < w; x++)
            {
                for (int k = -10; k <= 10; k++)
                {
                    int idx = ReflectIndex(x + k, w);
                    window[k + 10] = colProfile[idx];
                }
                float trend = Median(window, window.Length);
                dev[x] = colProfile[x] - trend;
            }
            float[] z = new float[w];
            for (int x = 0; x < w; x++)
            {
                double d = dev[x];
                double abs = Math.Abs(d);
                double val = 0;
                if (x < 3 || x >= w - 5)
                {
                    // 左右边缘列：自然滚降偏差约 ≤10 灰度基准，去掉死区后按 1 灰度/z 基准放大
                    if (abs > boundDead) val = Math.Sign(d) * (abs - boundDead) / boundScale;
                }
                else
                {
                    // 内部列：仅显著竖向缺陷（如全高亮线）超过死区，按 0.25 灰度/z 基准映射
                    if (abs > intDead) val = Math.Sign(d) * (abs - intDead) / intScale;
                }
                z[x] = (float)val;
            }
            return z;
        }

        // ---------------- 滤波与基础数值工具 ----------------
        private static void GaussianBlur(float[] src, float[] dst, int w, int h, double sigmaY, double sigmaX,
            CancellationToken token)
        {
            float[] tmp = new float[w * h];
            BlurX(src, tmp, w, h, sigmaX, true, 0f, token);
            BlurY(tmp, dst, w, h, sigmaY, true, 0f, token);
        }

        private static void BlurX(float[] src, float[] dst, int w, int h, double sigma, bool constantZero,
            float cval, CancellationToken token)
        {
            int radius = (int)(4.0 * sigma + 0.5);
            if (radius < 0) radius = 0;
            float[] kernel = GaussianKernel(sigma, radius);
            Parallel.For(0, h, y =>
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    double sum = 0;
                    int k0 = Math.Max(-radius, -x);
                    int k1 = Math.Min(radius, w - 1 - x);
                    for (int k = k0; k <= k1; k++) sum += kernel[k + radius] * src[off + x + k];
                    dst[off + x] = (float)sum;
                }
            });
        }

        private static void BlurY(float[] src, float[] dst, int w, int h, double sigma, bool constantZero,
            float cval, CancellationToken token)
        {
            int radius = (int)(4.0 * sigma + 0.5);
            if (radius < 0) radius = 0;
            float[] kernel = GaussianKernel(sigma, radius);
            Parallel.For(0, h, y =>
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                int off = y * w;
                int k0 = Math.Max(-radius, -y);
                int k1 = Math.Min(radius, h - 1 - y);
                for (int x = 0; x < w; x++)
                {
                    double sum = 0;
                    for (int k = k0; k <= k1; k++) sum += kernel[k + radius] * src[(y + k) * w + x];
                    dst[off + x] = (float)sum;
                }
            });
        }

        private static float[] GaussianKernel(double sigma, int radius)
        {
            int len = 2 * radius + 1;
            float[] kernel = new float[len];
            double inv = 1.0 / (2.0 * sigma * sigma);
            double sum = 0;
            for (int i = -radius; i <= radius; i++)
            {
                double v = Math.Exp(-(i * i) * inv);
                kernel[i + radius] = (float)v;
                sum += v;
            }
            float invSum = (float)(1.0 / sum);
            for (int i = 0; i < len; i++) kernel[i] *= invSum;
            return kernel;
        }

        /// <summary>二维均值盒滤波（scipy mode='reflect' 对称边界），原地写回。</summary>
        private static void BoxMean(float[] map, int winY, int winX, int w, int h)
        {
            if (winX > 1) BoxMeanRows(map, winX, w, h);
            if (winY > 1) BoxMeanCols(map, winY, w, h);
        }

        private static void BoxMeanRows(float[] map, int win, int w, int h)
        {
            int half = win / 2;
            float[] row = new float[w];
            float[] outRow = new float[w];
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                Buffer.BlockCopy(map, off * sizeof(float), row, 0, w * sizeof(float));
                double run = 0;
                for (int x = 0; x < w; x++)
                {
                    int a = x - half;
                    int b = x + half;
                    double sum = 0;
                    if (a >= 0 && b < w)
                    {
                        if (x == half) { run = 0; for (int k = a; k <= b; k++) run += row[k]; }
                        else run += row[b] - row[a - 1];
                        sum = run;
                    }
                    else
                    {
                        for (int k = -half; k <= half; k++) sum += row[ReflectIndex(x + k, w)];
                    }
                    outRow[x] = (float)(sum / win);
                }
                Buffer.BlockCopy(outRow, 0, map, off * sizeof(float), w * sizeof(float));
            }
        }

        private static void BoxMeanCols(float[] map, int win, int w, int h)
        {
            int half = win / 2;
            float[] col = new float[h];
            float[] outCol = new float[h];
            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++) col[y] = map[y * w + x];
                double run = 0;
                for (int y = 0; y < h; y++)
                {
                    int a = y - half;
                    int b = y + half;
                    double sum = 0;
                    if (a >= 0 && b < h)
                    {
                        if (y == half) { run = 0; for (int k = a; k <= b; k++) run += col[k]; }
                        else run += col[b] - col[a - 1];
                        sum = run;
                    }
                    else
                    {
                        for (int k = -half; k <= half; k++) sum += col[ReflectIndex(y + k, h)];
                    }
                    outCol[y] = (float)(sum / win);
                }
                for (int y = 0; y < h; y++) map[y * w + x] = outCol[y];
            }
        }

        private static int ReflectIndex(int i, int n)
        {
            if (n <= 1) return 0;
            while (i < 0 || i >= n)
            {
                if (i < 0) i = -i - 1;
                if (i >= n) i = 2 * n - 1 - i;
            }
            return i;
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
