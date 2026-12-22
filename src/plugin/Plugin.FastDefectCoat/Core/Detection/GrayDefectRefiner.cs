using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>三维山丘检测后的精修参数（统一绝对幅值/平坦保护、弱斑匹配滤波与统一实例合并；剖面异常由核心特征层剖面通道统一计算）。</summary>
    public sealed class GrayDefectRefineOptions
    {
        /// <summary>弱斑匹配滤波峰值阈值（归一化 0.01~1，默认 0.15，1=关闭；内部映射为工作尺度响应阈值并按阈值缩放系数缩放）。</summary>
        public double WeakSpotPeakThreshold { get; set; } = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
        /// <summary>ROI 典型灰度，用于缩放灰度阈值（未提供 ThresholdScale 时的回退口径）。</summary>
        public double RoiBrightnessGray { get; set; } = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
        /// <summary>阈值缩放系数（噪声σ/σ_ref 等价基准/73）；大于 0 时优先直接决定 b。</summary>
        public double ThresholdScale { get; set; }
        /// <summary>绝对幅值保护：候选相对 ROI 主体亮度（P75）的最小绝对灰度差（工作尺度灰度级），低于该值视为暗区噪声剔除；0 表示关闭。</summary>
        public double AbsoluteAmplitudeThreshold { get; set; } = 4.0;
        /// <summary>平坦 ROI 判定：ROI 工作灰度 P95-P5 低于该值视为没有有效灰度带（如纯黑 ROI），直接不输出候选；0 表示关闭。</summary>
        public double FlatRoiDynamicRangeThreshold { get; set; } = GrayAnomalyEnhancer.AutoBrightnessFlatRangeMin;
        /// <summary>暗区 ROI 判定：ROI 工作灰度主体亮度（P75）低于该值视为没有有效灰度带（如纯黑 ROI），不输出候选；0 表示关闭。</summary>
        public double DarkRoiBrightnessThreshold { get; set; } = GrayAnomalyEnhancer.AutoBrightnessDarkRoiP75Min;
        /// <summary>弱斑滞回低阈值相对峰值阈值上限（0.1~0.95，默认 0.5），用于弱斑响应场高阈值种子/低阈值生长。</summary>
        public double WeakHysteresisLowRatio { get; set; } = 0.5;
        /// <summary>统一合并：同极性/跨路径掩码较小面积覆盖率阈值。</summary>
        public double ConsolidationMaskCoverageMin { get; set; } = 0.30;
        /// <summary>统一合并：跨路径（含山丘）掩码占山丘面积覆盖率阈值。</summary>
        public double ConsolidationHillCoverageMin { get; set; } = 0.35;
        /// <summary>统一合并：异极性/同源邻近配对的最小 bbox 覆盖率（交集/较小框）。</summary>
        public double ConsolidationOppositeBoxCoverageMin { get; set; } = 0.50;
        /// <summary>统一合并：异极性配对允许的最大掩码间隙（工作像素）。</summary>
        public int ConsolidationMaskGapMax { get; set; } = 2;
        /// <summary>统一合并：大块内小缺陷峰值高于大块该倍数时保持独立（大吞小保护）。</summary>
        public double ConsolidationNestedPeakRatio { get; set; } = 1.05;
        /// <summary>统一合并/山丘合并：同极性候选灰度残差均值差上限（工作灰度级）。</summary>
        public double GrayMergeMaxDiff { get; set; } = 8.0;
        /// <summary>边界强结构保护带宽度（工作像素）。</summary>
        public double BoundaryBackgroundMarginWork { get; set; } = 20.0;
        /// <summary>弱斑独立极值校验：在原始残差上验证同极性独立极值，抑制卷积旁瓣并保留独立亮/暗弱斑。</summary>
        public bool EnableWeakExtremumValidation { get; set; } = true;
        /// <summary>弱斑独立极值校验：最小原始残差 prominence（灰度级）。</summary>
        public double WeakExtremumMinProminence { get; set; } = 1.0;
        /// <summary>弱斑独立极值校验：prominence 相对局部噪声 sigma 的最小倍数。</summary>
        public double WeakExtremumNoiseSigmaMultiple { get; set; } = 2.0;
    }

    /// <summary>优化后候选来源，用于区分山丘与各类补充候选。</summary>
    public enum GrayRefinedRegionSource
    {
        Hill = 0,
        WeakBlob = 1,
        VerticalSliver = 2,
        EdgeDarkBand = 3
    }

    /// <summary>山丘判定修正后的候选缺陷区域（源图坐标）。HillLabel&gt;0 来自原山丘区域，0 为优化器新增区域；Source 标识具体来源。</summary>
    public sealed class GrayRefinedDefectRegion
    {
        public int HillLabel { get; set; }
        public GrayRefinedRegionSource Source { get; set; }
        public int HillCells { get; set; }
        public int Row1 { get; set; }
        public int Col1 { get; set; }
        public int Row2 { get; set; }
        public int Col2 { get; set; }
        public int PeakRow { get; set; }
        public int PeakCol { get; set; }
        public double PeakHeight { get; set; }
        public double SignedPeak { get; set; }
        public bool IsLight { get; set; }
        /// <summary>候选缺陷明显度分数（0~1，越大越明显，与面积/长宽无关）。</summary>
        public double Score { get; set; }
        /// <summary>内部中间量：门限相对幅值倍数 V（V=1 为最小可报缺陷门限，与 Score 单调对应；仅离线标定/诊断使用，不对外输出）。</summary>
        public double Significance { get; set; }
        /// <summary>显示/定位用缺陷中心行坐标（源图像素坐标，主成员核心能量加权中心）。</summary>
        public double CenterRow { get; set; }
        /// <summary>显示/定位用缺陷中心列坐标（源图像素坐标）。</summary>
        public double CenterCol { get; set; }
        /// <summary>显示用旋转矩形中心行坐标（与 CenterRow 一致，源图像素坐标）。</summary>
        public double RectRow { get; set; }
        /// <summary>显示用旋转矩形中心列坐标（与 CenterCol 一致，源图像素坐标）。</summary>
        public double RectCol { get; set; }
        /// <summary>显示用旋转矩形角度（弧度，HALCON gen_rectangle2 口径：Length1 轴方向为 (col=cosφ, row=-sinφ)）。</summary>
        public double RectPhi { get; set; }
        /// <summary>显示用旋转矩形半长边（沿 Rectangle1 主轴，源图像素）。</summary>
        public double RectLength1 { get; set; }
        /// <summary>显示用旋转矩形半短边（垂直于主轴，源图像素）。</summary>
        public double RectLength2 { get; set; }
        /// <summary>是否已计算源图分辨率显示几何（旧路径或兜底失败时为 false）。</summary>
        public bool HasGeometry { get; set; }
        /// <summary>合并后候选的工作尺度并集掩码行游程（工作像素坐标，仅运行期使用；面积/轮廓离线评估与后续 UI 工具使用）。</summary>
        internal MaskRun[] WorkMaskRuns { get; set; }
        /// <summary>合并组内亮极性成员的工作尺度掩码行游程（仅运行期使用，供候选亮子区拆分）。</summary>
        internal MaskRun[] LightMaskRuns { get; set; }
        /// <summary>合并组内暗极性成员的工作尺度掩码行游程（仅运行期使用，供候选暗子区拆分）。</summary>
        internal MaskRun[] DarkMaskRuns { get; set; }
    }

    /// <summary>
    /// 山丘检测后处理（纯算法，不依赖 HALCON）：
    /// 1) 山丘边缘残差过滤与统一分数计算；
    /// 2) 核心剖面通道区段映射（竖向条带/边缘暗带由核心特征层计算，这里只映射来源、精确范围与分数）；
    /// 3) 箱式高斯差分匹配滤波补充面内低对比弱暗斑/弱亮斑，峰值阈值由 WeakSpotPeakThreshold 独立控制（归一化 1=关闭）；
    /// 4) 统一绝对幅值/平坦 ROI 保护后由 DefectInstanceConsolidator 合并输出。
    /// </summary>
    public static class GrayDefectRefiner
    {
        private const double EdgeOuterMinResidual = 19.5;
        private const double EdgeOuterMaxResidual = 30.0;
        private const double EdgeShadowMaxResidual = 22.0;
        // 重叠补充候选与已有区域灰度残差均值差默认阈值（工作尺度灰度级），可由 GrayDefectRefineOptions 覆盖
        internal const double GrayOverlapMaxDiff = 8.0;

        internal static readonly double[] BlobScales = { 3.0, 6.5, 9.0, 12.0 };
        private const double BlobComponentThreshold = 0.5;
        private const double BlobPeakThreshold = 0.75;
        private const int BlobInteriorLeft = 15;
        private const int BlobInteriorRight = 15;
        private const int BlobInteriorTop = 3;
        private const int BlobInteriorBottom = 8;
        private const double BlobMinAreaRatio = 0.6;
        private const double BlobMaxAspect = 2.5;
        private const int BlobMaxCompactDim = 80;
        private const int BlobMinWidth = 5;
        private const int BlobBandMinLong = 100;
        private const int BlobBandMinShort = 15;
        private const double BlobBandMaxAspect = 10.0;

        /// <summary>每线程复用工作缓冲，避免每次检测分配多份大数组触发 GC。</summary>
        private sealed class Scratch
        {
            public float[] Work;
            public bool[] WorkValid;
            public float[] ColumnSort;
            public float[] Residual;
            public float[] Resp;
            public sbyte[] PeakSign;
            public byte[] PeakScale;
            public float[] G1;
            public float[] G2;
            public float[] BufA;
            public float[] BufB;
            public float[] Samples;
            public int[] Queue;
            public int[] HysteresisLabels;
            public float[][] BlurOutput;
            public float[][] BlurBufA;
            public float[][] BlurBufB;
            public byte[] ValidBytes;
            // 山丘标签索引与评分复用缓冲
            public HillLabelIndex HillIndex;
            public int[] HillCellStamp;
            public int[] HillCellLocal;
            public int HillStampGeneration;
            public int[] HillLocalFlat;
            public double[] HillVal;
            public double[] HillRawVal;
            public int[] HillOrder;
            public int[] HillParent;
            public double[] HillCompPeak;
            public double[] HillCompRaw;
            public List<double> HillPeakHeights;
            public List<double> HillPeakProminences;
            public List<double> HillPeakRaws;
            // 网格到工作分辨率行/列范围映射
            public int[] HillRowFr0;
            public int[] HillRowFr1;
            public int[] HillColFc0;
            public int[] HillColFc1;
        }

        /// <summary>山丘网格标签在单行内的连续列区间（按行主序保存）。</summary>
        private struct HillGridRun
        {
            public int Row;
            public int Col1;
            public int Col2;
        }

        /// <summary>
        /// 山丘标签索引：一次扫描 hill.Labels 生成 label→row-major 格列表与行内连续区间，
        /// 供评分与掩码构建按标签直接遍历，避免每区域全网格扫描与分配。
        /// </summary>
        private sealed class HillLabelIndex
        {
            public int ScanWidth;
            public int ScanHeight;
            public int MaxLabel;
            public int[] CellStart = new int[0];
            public int[] CellFlat = new int[0];
            public int[] RunStart = new int[0];
            public HillGridRun[] Runs = new HillGridRun[0];
            private int[] cellCount = new int[0];
            private int[] runCount = new int[0];
            private int[] cellWrite = new int[0];
            private int[] runWrite = new int[0];

            public void Build(GrayHillDefectResult hill, int gridW, int gridH)
            {
                ScanWidth = 0;
                ScanHeight = 0;
                MaxLabel = 0;
                if (hill == null || hill.Labels == null || gridW <= 0 || gridH <= 0) return;
                int maxR = Math.Min(gridH, hill.Labels.GetLength(0));
                int maxC = Math.Min(gridW, hill.Labels.GetLength(1));
                if (maxR <= 0 || maxC <= 0) return;
                ScanWidth = maxC;
                ScanHeight = maxR;
                int maxLabel = 0;
                for (int r = 0; r < maxR; r++)
                {
                    for (int c = 0; c < maxC; c++)
                    {
                        int label = hill.Labels[r, c];
                        if (label > maxLabel) maxLabel = label;
                    }
                }
                MaxLabel = maxLabel;
                if (maxLabel <= 0) return;

                EnsureLength(ref cellCount, maxLabel + 1);
                EnsureLength(ref runCount, maxLabel + 1);
                Array.Clear(cellCount, 0, maxLabel + 1);
                Array.Clear(runCount, 0, maxLabel + 1);
                for (int r = 0; r < maxR; r++)
                {
                    int c = 0;
                    while (c < maxC)
                    {
                        int label = hill.Labels[r, c];
                        if (label <= 0) { c++; continue; }
                        int start = c;
                        while (c + 1 < maxC && hill.Labels[r, c + 1] == label) c++;
                        int len = c - start + 1;
                        cellCount[label] += len;
                        runCount[label]++;
                        c++;
                    }
                }

                EnsureLength(ref CellStart, maxLabel + 2);
                EnsureLength(ref RunStart, maxLabel + 2);
                CellStart[0] = 0;
                RunStart[0] = 0;
                int cellAcc = 0;
                int runAcc = 0;
                for (int label = 1; label <= maxLabel; label++)
                {
                    CellStart[label] = cellAcc;
                    cellAcc += cellCount[label];
                    RunStart[label] = runAcc;
                    runAcc += runCount[label];
                }
                CellStart[maxLabel + 1] = cellAcc;
                RunStart[maxLabel + 1] = runAcc;

                EnsureLength(ref CellFlat, cellAcc);
                EnsureLength(ref Runs, runAcc);
                EnsureLength(ref cellWrite, maxLabel + 1);
                EnsureLength(ref runWrite, maxLabel + 1);
                for (int label = 1; label <= maxLabel; label++)
                {
                    cellWrite[label] = CellStart[label];
                    runWrite[label] = RunStart[label];
                }
                for (int r = 0; r < maxR; r++)
                {
                    int c = 0;
                    while (c < maxC)
                    {
                        int label = hill.Labels[r, c];
                        if (label <= 0) { c++; continue; }
                        int start = c;
                        while (c + 1 < maxC && hill.Labels[r, c + 1] == label) c++;
                        int wc = cellWrite[label];
                        int rowBase = r * maxC;
                        for (int x = start; x <= c; x++) CellFlat[wc++] = rowBase + x;
                        cellWrite[label] = wc;
                        int wr = runWrite[label]++;
                        Runs[wr] = new HillGridRun { Row = r, Col1 = start, Col2 = c };
                        c++;
                    }
                }
            }
        }

        private static void EnsureLength<T>(ref T[] array, int length)
        {
            if (length < 0) length = 0;
            if (array == null || array.Length < length) array = new T[length];
        }

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_blob_response(IntPtr residual, IntPtr valid, int w, int h,
            IntPtr outResp, IntPtr outSign, IntPtr outScale);

        [ThreadStatic]
        private static Scratch tlsScratch;

        private static Scratch GetScratch(int n, int columnSortLength)
        {
            Scratch s = tlsScratch;
            if (s == null)
            {
                s = new Scratch();
                tlsScratch = s;
            }
            if (s.Work == null || s.Work.Length < n)
            {
                s.Work = new float[n];
                s.WorkValid = new bool[n];
                s.Residual = new float[n];
                s.Resp = new float[n];
                s.PeakSign = new sbyte[n];
                s.PeakScale = new byte[n];
                s.G1 = new float[n];
                s.G2 = new float[n];
                s.BufA = new float[n];
                s.BufB = new float[n];
                s.Queue = new int[n];
                s.HysteresisLabels = new int[n];
                s.Samples = new float[n];
            }
            if (s.ColumnSort == null || s.ColumnSort.Length < columnSortLength)
                s.ColumnSort = new float[columnSortLength];
            if (s.ValidBytes == null || s.ValidBytes.Length < n)
                s.ValidBytes = new byte[n];
            return s;
        }


        public static List<GrayRefinedDefectRegion> Refine(
            GraySurfaceData data,
            GrayHillDefectResult hill,
            GrayRoiSource source,
            GrayDefectRefineOptions options)
        {
            List<GrayRefinedDefectRegion> result = new List<GrayRefinedDefectRegion>();
            if (data == null || data.IsEmpty) return result;
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            if (srcW <= 0 || srcH <= 0) return result;
            GrayRoiSource pixelSource = source;
            if (pixelSource == null)
            {
                pixelSource = new GrayRoiSource
                {
                    Row0 = data.SourceRow0,
                    Col0 = data.SourceCol0,
                    Width = srcW,
                    Height = srcH,
                    Gray = data.SourceGray,
                    GrayBytes = data.SourceGrayBytes
                };
            }
            bool hasBytes = pixelSource.GrayBytes != null && pixelSource.GrayBytes.Length >= srcW * srcH;
            bool hasFloats = pixelSource.Gray != null && pixelSource.Gray.Length >= srcW * srcH;
            bool hasPointer = pixelSource.HasNativePointer && !pixelSource.PixelIsFloat;
            if (!hasBytes && !hasFloats && !hasPointer) return result;

            // 阈值缩放：优先使用显式 ThresholdScale（噪声σ基准），否则按灰度基准/73 回退
            double b;
            if (options != null && options.ThresholdScale > 0
                && !double.IsNaN(options.ThresholdScale) && !double.IsInfinity(options.ThresholdScale))
            {
                b = options.ThresholdScale;
            }
            else
            {
                // options 为空或为自动哨兵时优先复用曲面解析出的实际灰度基准，保证精修与曲面同口径
                double requestedBrightness = options == null
                    ? GrayAnomalyEnhancer.AutoRoiBrightnessGray : options.RoiBrightnessGray;
                if (GrayAnomalyEnhancer.IsAutoRoiBrightnessGray(requestedBrightness))
                    requestedBrightness = data.RoiBrightnessGray > 0
                        ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                double brightness = GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(requestedBrightness);
                b = brightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            }
            double weakPeakThreshold = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                options == null ? GrayHillDetectionParams.DefaultWeakSpotPeakThreshold : options.WeakSpotPeakThreshold,
                GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            double weakLowRatio = options == null ? 0.5 : options.WeakHysteresisLowRatio;

            int workW = srcW;
            int workH = srcH;
            int maxSide = Math.Max(srcW, srcH);
            if (maxSide > GrayAnomalyEnhancer.WorkMaxSide)
            {
                double factor = GrayAnomalyEnhancer.WorkMaxSide / (double)maxSide;
                workW = Math.Max(2, (int)Math.Round(srcW * factor, MidpointRounding.AwayFromZero));
                workH = Math.Max(2, (int)Math.Round(srcH * factor, MidpointRounding.AwayFromZero));
                if (workW > srcW) workW = srcW;
                if (workH > srcH) workH = srcH;
            }
            Scratch scratch = GetScratch(workW * workH, workW * workH);
            int workCount = workW * workH;
            float[] work;
            bool[] workValid;
            float[] colProfile;
            if (data.FeatureWidth == workW && data.FeatureHeight == workH
                && data.SourceWorkGray != null && data.SourceWorkGray.Length >= workCount
                && data.SourceColumnProfile != null && data.SourceColumnProfile.Length >= workW
                && data.FeatureValid != null && data.FeatureValid.Length >= workCount)
            {
                work = data.SourceWorkGray;
                workValid = data.FeatureValid;
                colProfile = data.SourceColumnProfile;
            }
            else
            {
                // 指针模式走到这里说明检测结果缺少工作图数据（异常兜底），先落托管缓冲
                GrayRoiSource workSource = pixelSource;
                if (!hasBytes && !hasFloats) workSource = pixelSource.MaterializeCopy();
                bool workHasBytes = workSource.GrayBytes != null && workSource.GrayBytes.Length >= srcW * srcH;
                work = scratch.Work;
                workValid = scratch.WorkValid;
                BuildWorkMean(workSource, workHasBytes, srcW, srcH, workW, workH, work, workValid);
                colProfile = BuildColumnMedian(work, workValid, workW, workH, scratch.ColumnSort);
            }

            int originRow = data.SourceRow0;
            int originCol = data.SourceCol0;
            int gridW = data.GridWidth;
            int gridH = data.GridHeight;
            float[,] heights = data.DetectHeights ?? data.Heights;

            return RefineUnified(data, hill, options ?? new GrayDefectRefineOptions(),
                work, workValid, colProfile, srcW, srcH, workW, workH,
                originRow, originCol, gridW, gridH, heights,
                b, weakPeakThreshold, weakLowRatio, scratch, pixelSource);
        }

        /// <summary>收集通过边缘/折边阴影过滤的山丘候选。</summary>
        private static void CollectHillRegions(GraySurfaceData data, GrayHillDefectResult hill, float[,] heights,
            int gridW, int gridH, int srcW, int srcH, int originRow, int originCol,
            float[] work, bool[] workValid, int workW, int workH, float[] colProfile, double b,
            List<GrayRefinedDefectRegion> result)
        {
            if (hill != null && hill.Regions != null && hill.Regions.Count > 0 && gridW > 0 && gridH > 0)
            {
                for (int id = 1; id <= hill.Regions.Count; id++)
                {
                    GrayHillDefectRegion meta = hill.Regions[id - 1];
                    if (meta == null) continue;
                    GrayRefinedDefectRegion region = MapHillRegion(data, heights, meta, id, originRow, originCol, srcW, srcH, gridW, gridH);
                    if (region == null) continue;

                    int gridCol = (int)((long)(region.PeakCol - originCol) * gridW / srcW);
                    if (gridCol < 0) gridCol = 0;
                    if (gridCol >= gridW) gridCol = gridW - 1;

                    if (gridCol == 0)
                    {
                        continue;
                    }

                    if (gridCol == gridW - 1)
                    {
                        float maxRes = MaxWorkResidual(region, work, workValid, workW, workH, colProfile,
                            srcW, srcH, originRow, originCol);
                        if (maxRes >= EdgeOuterMinResidual * b && maxRes <= EdgeOuterMaxResidual * b)
                            result.Add(region);
                        continue;
                    }

                    int localPeakCol = region.PeakCol - originCol;
                    int dL = localPeakCol;
                    int dR = srcW - 1 - localPeakCol;
                    int bw = region.Col2 - region.Col1 + 1;
                    int bh = region.Row2 - region.Row1 + 1;
                    if ((dL <= 80 || dR <= 80) && region.HillCells >= 150 && bw >= 300 && bh >= 150 && bw * 2 <= srcW)
                    {
                        float maxRes = MaxWorkResidual(region, work, workValid, workW, workH, colProfile,
                            srcW, srcH, originRow, originCol);
                        if (maxRes < EdgeShadowMaxResidual * b)
                            continue;
                    }
                    result.Add(region);
                }
            }
        }

        /// <summary>统一实例管线：山丘（含核心剖面通道来源映射）与弱斑提案统一绝对幅值过滤后进入单一合并/输出去重入口。</summary>
        private static List<GrayRefinedDefectRegion> RefineUnified(
            GraySurfaceData data, GrayHillDefectResult hill, GrayDefectRefineOptions options,
            float[] work, bool[] workValid, float[] colProfile, int srcW, int srcH, int workW, int workH,
            int originRow, int originCol, int gridW, int gridH, float[,] heights,
            double b, double weakPeakThreshold, double weakLowRatio, Scratch scratch, GrayRoiSource pixelSource)
        {
            List<DefectProposal> proposals = new List<DefectProposal>();
            List<GrayRefinedDefectRegion> hillRegions = new List<GrayRefinedDefectRegion>();
            CollectHillRegions(data, hill, heights, gridW, gridH, srcW, srcH, originRow, originCol,
                work, workValid, workW, workH, colProfile, b, hillRegions);
            double boundaryMarginWork = options == null ? 20.0 : options.BoundaryBackgroundMarginWork;
            GrayProfileOwnershipArbiter.SuppressOwnedByProfile(data, hillRegions,
                workW, workH, srcW, srcH, originRow, originCol, boundaryMarginWork);
            HillLabelIndex hillIndex = null;
            if (hill != null && hill.Labels != null && gridW > 0 && gridH > 0 && hillRegions.Count > 0)
            {
                if (scratch.HillIndex == null) scratch.HillIndex = new HillLabelIndex();
                hillIndex = scratch.HillIndex;
                hillIndex.Build(hill, gridW, gridH);
            }
            // 山丘候选评分：提取主丘（prominence 过滤）后取最强主丘原始响应映射为分数
            if (hillIndex != null)
            {
                EnsureHillAxisMaps(scratch, gridW, gridH, srcW, srcH, workW, workH);
                for (int i = 0; i < hillRegions.Count; i++)
                {
                    GrayRefinedDefectRegion hr = hillRegions[i];
                    if (hr != null && hr.Source == GrayRefinedRegionSource.Hill)
                    {
                        double raw = ComputeHillMaxRaw(data, hill, hillIndex, heights, hr, scratch);
                        ApplyHillScore(hr, raw);
                    }
                }
            }
            foreach (GrayRefinedDefectRegion hr in hillRegions)
            {
                if (hr == null) continue;
                MaskRun[] runs = BuildHillMaskRuns(hill, hillIndex, hr.HillLabel, gridW, gridH, workW, workH, srcW, srcH, scratch);
                proposals.Add(CreateProposal(hr, hr.HillLabel, runs, proposals.Count));
            }
            float p5 = 0f, p75 = 0f, p95 = 0f;
            bool hasStats;
            GrayProfileEvidence profile = data.ProfileEvidence;
            if (profile != null && profile.HasRoiGrayStats)
            {
                p5 = profile.RoiGrayP5;
                p75 = profile.RoiGrayP75;
                p95 = profile.RoiGrayP95;
                hasStats = true;
            }
            else
            {
                hasStats = TryComputeRoiGrayPercentiles(work, workValid, workW, workH, scratch, out p5, out p75, out p95);
            }
            bool roiUsable = hasStats && IsRoiGrayStatsUsable(p5, p75, p95, options);
            // 剖面通道区段与旧边缘证据一致，受 ROI 可用性保护；绝对幅值过滤交由统一过滤入口
            if (roiUsable)
                AddCoreProfileProposals(data, workW, workH, srcW, srcH, originRow, originCol, proposals);
            if (!GrayHillDetectionParams.IsWeakSpotDisabled(weakPeakThreshold))
            {
                // 弱斑响应阈值：噪声缩放不低于标定回差下沿（0.9），防止低噪声材质纹理越过门限形成噪声级弱斑
                double weakThresholdScale = b < GrayHillDetectionParams.MinWeakSpotThresholdScale
                    ? GrayHillDetectionParams.MinWeakSpotThresholdScale : b;
                double weakResponseThreshold = GrayHillDetectionParams.MapWeakSpotResponseThreshold(weakPeakThreshold, weakThresholdScale);
                AddBlobRegions(work, workValid, workW, workH, colProfile, srcW, srcH,
                    originRow, originCol, b, weakResponseThreshold, weakLowRatio, options, scratch, proposals);
            }
            FilterProposalsByAbsoluteAmplitude(proposals, work, workValid, workW, workH, srcW, srcH,
                originRow, originCol, options, hasStats, p5, p75, p95, roiUsable);
            // 边界强结构保护带内的二维结构提案（Hill/WeakBlob）在合并前剔除，避免与剖面边界候选（如黑带 EdgeDarkBand）合并后被判为伪响应
            for (int i = proposals.Count - 1; i >= 0; i--)
            {
                DefectProposal proposal = proposals[i];
                if (proposal == null || proposal.Region == null)
                {
                    proposals.RemoveAt(i);
                    continue;
                }
                if (GrayProfileOwnershipArbiter.IsInBoundaryBackgroundProtection(data, proposal.Region,
                        workW, workH, srcW, srcH, originRow, originCol, boundaryMarginWork))
                    proposals.RemoveAt(i);
            }
            List<GrayRefinedDefectRegion> consolidated = DefectInstanceConsolidator.Consolidate(proposals, options,
                work, workValid, workW, workH, colProfile, srcW, srcH, originRow, originCol);
            // ROI 切入暗背景时，污染侧保护带内的二维结构候选（Hill/WeakBlob）属边界过渡伪响应，统一在合并后剔除
            for (int i = consolidated.Count - 1; i >= 0; i--)
            {
                if (GrayProfileOwnershipArbiter.IsInBoundaryBackgroundProtection(data, consolidated[i],
                        workW, workH, srcW, srcH, originRow, originCol, boundaryMarginWork))
                    consolidated.RemoveAt(i);
            }
            // 源图分辨率显示几何精修：圆心/矩形中心取自主成员核心能量中心，矩形长轴贴合主缺陷中轴
            GrayDefectGeometryRefiner.Apply(data, pixelSource, consolidated,
                workW, workH, srcW, srcH, originRow, originCol, colProfile, work, workValid);
            return consolidated;
        }

        /// <summary>
        /// 将核心剖面通道输出的竖向条带与贴边背景溢出暗带区段映射为统一候选提案（工作尺度掩码、来源与补充强度分数）。
        /// 区段由核心特征层一次性计算，精修阶段不再重复阈值扫描。
        /// </summary>
        private static void AddCoreProfileProposals(GraySurfaceData data,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol, List<DefectProposal> proposals)
        {
            if (data == null || proposals == null) return;
            if (data != null)
            {
                GrayProfileEvidence evidence = data.ProfileEvidence;
                if (evidence != null && evidence.SliverRuns != null)
                {
                    for (int i = 0; i < evidence.SliverRuns.Count; i++)
                    {
                        GrayProfileSliverRun run = evidence.SliverRuns[i];
                    WorkRangeToSource(run.StartCol, run.EndCol, workW, srcW, out int lc1, out int lc2);
                    GrayRefinedDefectRegion region = new GrayRefinedDefectRegion
                    {
                        HillLabel = 0,
                        Source = GrayRefinedRegionSource.VerticalSliver,
                        HillCells = Math.Max(1, run.EndCol - run.StartCol + 1),
                        Row1 = originRow,
                        Row2 = originRow + srcH - 1,
                        Col1 = originCol + lc1,
                        Col2 = originCol + lc2,
                        PeakRow = originRow + srcH / 2,
                        PeakHeight = run.PeakHeight,
                        SignedPeak = run.SignedPeak,
                        IsLight = run.IsLight,
                        Score = GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(run.StrengthRatio),
                        Significance = GrayConspicuityScorer.ComputeV(run.StrengthRatio, 1.0)
                    };
                    region.PeakCol = region.Col1 + (region.Col2 - region.Col1) / 2;
                    MaskRun[] runs = DefectInstanceConsolidator.BuildRectRuns(0, workH - 1, run.StartCol, run.EndCol);
                    proposals.Add(CreateProposal(region, 0, runs, proposals.Count));
                    }
                }
            }
            if (data != null)
            {
                GrayProfileEvidence evidence = data.ProfileEvidence;
                if (evidence != null && evidence.BackgroundBandRuns != null)
                {
                    for (int i = 0; i < evidence.BackgroundBandRuns.Count; i++)
                    {
                        GrayProfileBandRun run = evidence.BackgroundBandRuns[i];
                    int row1, row2, col1, col2, wx0, wx1, wy0, wy1, cells;
                    if (run.IsColumn)
                    {
                        WorkRangeToSource(run.Start, run.End, workW, srcW, out int lc1, out int lc2);
                        row1 = originRow;
                        row2 = originRow + srcH - 1;
                        col1 = originCol + lc1;
                        col2 = originCol + lc2;
                        wx0 = run.Start;
                        wx1 = run.End;
                        wy0 = 0;
                        wy1 = workH - 1;
                        cells = run.End - run.Start + 1;
                    }
                    else
                    {
                        WorkRangeToSource(run.Start, run.End, workH, srcH, out int lr1, out int lr2);
                        row1 = originRow + lr1;
                        row2 = originRow + lr2;
                        col1 = originCol;
                        col2 = originCol + srcW - 1;
                        wx0 = 0;
                        wx1 = workW - 1;
                        wy0 = run.Start;
                        wy1 = run.End;
                        cells = run.End - run.Start + 1;
                    }
                    int peakRow = row1 + (row2 - row1) / 2;
                    int peakCol = col1 + (col2 - col1) / 2;
                    GrayRefinedDefectRegion region = new GrayRefinedDefectRegion
                    {
                        HillLabel = 0,
                        Source = GrayRefinedRegionSource.EdgeDarkBand,
                        HillCells = Math.Max(1, cells),
                        Row1 = row1,
                        Row2 = row2,
                        Col1 = col1,
                        Col2 = col2,
                        PeakRow = peakRow,
                        PeakCol = peakCol,
                        PeakHeight = 1.0,
                        SignedPeak = -1.0,
                        IsLight = false,
                        Score = GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(run.StrengthRatio),
                        Significance = GrayConspicuityScorer.ComputeV(run.StrengthRatio, 1.0)
                    };
                    MaskRun[] runs = DefectInstanceConsolidator.BuildRectRuns(wy0, wy1, wx0, wx1);
                    proposals.Add(CreateProposal(region, 0, runs, proposals.Count));
                    }
                }
            }
        }

        private static void WorkRangeToSource(int w0, int w1, int workLen, int srcLen, out int s0, out int s1)
        {
            s0 = (int)((long)w0 * srcLen / workLen);
            s1 = (int)((long)(w1 + 1) * srcLen / workLen) - 1;
            if (s1 < s0) s1 = s0;
            if (s1 >= srcLen) s1 = srcLen - 1;
        }

        private static DefectProposal CreateProposal(GrayRefinedDefectRegion region, int hillLabel,
            MaskRun[] runs, int order)
        {
            DefectProposal proposal = new DefectProposal
            {
                Region = region,
                HillLabel = hillLabel,
                Runs = runs ?? new MaskRun[0],
                Order = order
            };
            proposal.FinalizeMask();
            return proposal;
        }

        /// <summary>预计算网格行列到工作分辨率的裁剪范围，避免每个山丘候选重复除法与映射。</summary>
        private static void EnsureHillAxisMaps(Scratch scratch, int gridW, int gridH,
            int srcW, int srcH, int workW, int workH)
        {
            EnsureLength(ref scratch.HillRowFr0, gridH);
            EnsureLength(ref scratch.HillRowFr1, gridH);
            EnsureLength(ref scratch.HillColFc0, gridW);
            EnsureLength(ref scratch.HillColFc1, gridW);
            for (int gy = 0; gy < gridH; gy++)
            {
                int localR1 = (int)((long)gy * srcH / gridH);
                int localR2 = (int)((long)(gy + 1) * srcH / gridH) - 1;
                if (localR2 < localR1) localR2 = localR1;
                if (localR2 >= srcH) localR2 = srcH - 1;
                int fr0 = Math.Max(0, Math.Min(workH - 1, (int)((long)localR1 * workH / srcH)));
                int fr1 = Math.Max(fr0, Math.Min(workH - 1, (int)((long)(localR2 + 1) * workH / srcH) - 1));
                scratch.HillRowFr0[gy] = fr0;
                scratch.HillRowFr1[gy] = fr1;
            }
            for (int gx = 0; gx < gridW; gx++)
            {
                int localC1 = (int)((long)gx * srcW / gridW);
                int localC2 = (int)((long)(gx + 1) * srcW / gridW) - 1;
                if (localC2 < localC1) localC2 = localC1;
                if (localC2 >= srcW) localC2 = srcW - 1;
                int fc0 = Math.Max(0, Math.Min(workW - 1, (int)((long)localC1 * workW / srcW)));
                int fc1 = Math.Max(fc0, Math.Min(workW - 1, (int)((long)(localC2 + 1) * workW / srcW) - 1));
                scratch.HillColFc0[gx] = fc0;
                scratch.HillColFc1[gx] = fc1;
            }
        }

        /// <summary>将山丘网格标签直接映射为工作分辨率行游程掩码，避免每候选分配整幅 bool 掩码。</summary>
        private static MaskRun[] BuildHillMaskRuns(GrayHillDefectResult hill, HillLabelIndex index, int label,
            int gridW, int gridH, int workW, int workH, int srcW, int srcH, Scratch scratch)
        {
            if (hill == null || hill.Labels == null || label <= 0 || gridW <= 0 || gridH <= 0
                || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0
                || index == null || label > index.MaxLabel || scratch == null)
                return new MaskRun[0];
            int runStart = index.RunStart[label];
            int runEnd = index.RunStart[label + 1];
            if (runEnd <= runStart) return new MaskRun[0];
            HillGridRun[] gridRuns = index.Runs;
            int[] rowFr0 = scratch.HillRowFr0;
            int[] rowFr1 = scratch.HillRowFr1;
            int[] colFc0 = scratch.HillColFc0;
            int[] colFc1 = scratch.HillColFc1;
            if (rowFr0 == null || rowFr1 == null || colFc0 == null || colFc1 == null)
                return new MaskRun[0];
            List<MaskRun> runs = null;
            int idx = runStart;
            while (idx < runEnd)
            {
                int gy = gridRuns[idx].Row;
                int groupEnd = idx + 1;
                while (groupEnd < runEnd && gridRuns[groupEnd].Row == gy) groupEnd++;
                if (gy >= rowFr0.Length) { idx = groupEnd; continue; }
                int fr0 = rowFr0[gy];
                int fr1 = rowFr1[gy];
                // 行主序输出：同一网格行内所有列段按 y 展开，保证 runs 按 Row 非降序
                for (int y = fr0; y <= fr1; y++)
                {
                    for (int r = idx; r < groupEnd; r++)
                    {
                        HillGridRun gr = gridRuns[r];
                        int c1 = gr.Col1 < colFc0.Length ? gr.Col1 : colFc0.Length - 1;
                        int c2 = gr.Col2 < colFc0.Length ? gr.Col2 : colFc0.Length - 1;
                        if (c1 < 0) c1 = 0;
                        if (c2 < 0) c2 = 0;
                        if (runs == null) runs = new List<MaskRun>();
                        runs.Add(new MaskRun { Row = y, Col1 = colFc0[c1], Col2 = colFc1[c2] });
                    }
                }
                idx = groupEnd;
            }
            return runs == null ? new MaskRun[0] : runs.ToArray();
        }

        private static Dictionary<int, MaskRun[]> BuildWeakRunsByRoot(int[] labels, int workW, int workH,
            int xMin, int xMax, int yMin, int yMax,
            bool[] accepted, int[] parent, int regionTotal)
        {
            Dictionary<int, List<MaskRun>> lists = new Dictionary<int, List<MaskRun>>();
            if (labels == null) return new Dictionary<int, MaskRun[]>();
            for (int y = yMin; y < yMax; y++)
            {
                int off = y * workW;
                int x = xMin;
                while (x < xMax)
                {
                    int id = labels[off + x];
                    int root = RootOfAccepted(id, accepted, parent, regionTotal);
                    if (root < 0) { x++; continue; }
                    int start = x;
                    x++;
                    while (x < xMax && RootOfAccepted(labels[off + x], accepted, parent, regionTotal) == root) x++;
                    List<MaskRun> list;
                    if (!lists.TryGetValue(root, out list))
                    {
                        list = new List<MaskRun>();
                        lists[root] = list;
                    }
                    list.Add(new MaskRun { Row = y, Col1 = start, Col2 = x - 1 });
                }
            }
            Dictionary<int, MaskRun[]> result = new Dictionary<int, MaskRun[]>();
            foreach (KeyValuePair<int, List<MaskRun>> kv in lists)
                result[kv.Key] = kv.Value.ToArray();
            return result;
        }

        private static int RootOfAccepted(int id, bool[] accepted, int[] parent, int regionTotal)
        {
            if (id < 0 || id >= regionTotal || accepted == null || parent == null || !accepted[id]) return -1;
            return FindWeakRoot(parent, id);
        }

        /// <summary>计算 ROI 工作灰度 P5/P50/P75 分位（无有效像素返回 false）。</summary>
        private static bool TryComputeRoiGrayPercentiles(float[] work, bool[] workValid, int workW, int workH,
            Scratch scratch, out float p5, out float p75, out float p95)
        {
            p5 = p75 = p95 = 0f;
            if (work == null || workValid == null || workW <= 0 || workH <= 0 || scratch == null) return false;
            int workCount = workW * workH;
            if (work.Length < workCount || workValid.Length < workCount) return false;
            float[] samples = scratch.Samples;
            int sampleCount = 0;
            float minVal = float.MaxValue, maxVal = float.MinValue;
            for (int i = 0; i < workCount; i++)
            {
                if (!workValid[i]) continue;
                float v = work[i];
                samples[sampleCount++] = v;
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
            }
            if (sampleCount == 0) return false;
            int i5 = QuantileIndex(sampleCount, 0.05);
            int i75 = QuantileIndex(sampleCount, 0.75);
            int i95 = QuantileIndex(sampleCount, 0.95);
            int[] ranks = FastOrderStatistic.TlsRanks(3);
            float[] results = FastOrderStatistic.TlsResults(3);
            ranks[0] = i5; ranks[1] = i75; ranks[2] = i95;
            FastOrderStatistic.SelectBatch(samples, sampleCount, minVal, maxVal, ranks, 3, results);
            p5 = results[0];
            p75 = results[1];
            p95 = results[2];
            return true;
        }

        private static bool IsRoiGrayStatsUsable(float p5, float p75, float p95, GrayDefectRefineOptions options)
        {
            if (options == null) return true;
            double darkThreshold = options.DarkRoiBrightnessThreshold;
            if (darkThreshold > 0 && p75 < darkThreshold) return false;
            double flatRangeThreshold = options.FlatRoiDynamicRangeThreshold;
            if (flatRangeThreshold > 0 && p95 - p5 < flatRangeThreshold) return false;
            return true;
        }

        /// <summary>对提案执行 ROI 暗区/平坦/绝对幅值过滤。</summary>
        private static void FilterProposalsByAbsoluteAmplitude(List<DefectProposal> proposals,
            float[] work, bool[] workValid, int workW, int workH, int srcW, int srcH,
            int originRow, int originCol, GrayDefectRefineOptions options,
            bool hasStats, float p5, float p75, float p95, bool roiUsable)
        {
            if (proposals == null || options == null) return;
            double absThreshold = options.AbsoluteAmplitudeThreshold;
            double flatRangeThreshold = options.FlatRoiDynamicRangeThreshold;
            if (absThreshold <= 0 && flatRangeThreshold <= 0) return;
            if (work == null || workValid == null || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0) return;
            int workCount = workW * workH;
            if (work.Length < workCount || workValid.Length < workCount) return;
            if (!hasStats || !roiUsable)
            {
                proposals.Clear();
                return;
            }
            if (absThreshold > 0)
            {
                proposals.RemoveAll(proposal =>
                {
                    if (proposal == null || proposal.Region == null) return true;
                    return IsRegionBelowAbsoluteAmplitude(proposal.Region, work, workValid, workW, workH,
                        srcW, srcH, originRow, originCol, p75, absThreshold);
                });
            }
        }

        internal static bool IsRegionBelowAbsoluteAmplitude(GrayRefinedDefectRegion region,
            float[] work, bool[] workValid, int workW, int workH, int srcW, int srcH,
            int originRow, int originCol, double p75, double absThreshold)
        {
            int localC1 = Math.Max(0, region.Col1 - originCol);
            int localC2 = Math.Min(srcW - 1, region.Col2 - originCol);
            int localR1 = Math.Max(0, region.Row1 - originRow);
            int localR2 = Math.Min(srcH - 1, region.Row2 - originRow);
            if (localC2 < localC1 || localR2 < localR1) return true;
            int fc0 = Math.Max(0, Math.Min(workW - 1, (int)((long)localC1 * workW / srcW)));
            int fc1 = Math.Max(fc0, Math.Min(workW - 1, (int)((long)(localC2 + 1) * workW / srcW) - 1));
            int fr0 = Math.Max(0, Math.Min(workH - 1, (int)((long)localR1 * workH / srcH)));
            int fr1 = Math.Max(fr0, Math.Min(workH - 1, (int)((long)(localR2 + 1) * workH / srcH) - 1));
            double minGray = double.MaxValue;
            double maxGray = double.MinValue;
            for (int y = fr0; y <= fr1; y++)
            {
                int offset = y * workW;
                for (int x = fc0; x <= fc1; x++)
                {
                    int idx = offset + x;
                    if (!workValid[idx]) continue;
                    double gray = work[idx];
                    if (gray < minGray) minGray = gray;
                    if (gray > maxGray) maxGray = gray;
                }
            }
            if (minGray == double.MaxValue) return true;
            double amplitude = Math.Max(maxGray - p75, p75 - minGray);
            return amplitude < absThreshold;
        }

        private static int QuantileIndex(int count, double q)
        {
            int index = (int)Math.Round((count - 1) * q);
            if (index < 0) index = 0;
            if (index >= count) index = count - 1;
            return index;
        }

        private static float WorkPercentile(float[] sorted, double q)
        {
            if (sorted == null || sorted.Length == 0) return 0f;
            int index = (int)Math.Round((sorted.Length - 1) * q);
            if (index < 0) index = 0;
            if (index >= sorted.Length) index = sorted.Length - 1;
            return sorted[index];
        }

        private static GrayRefinedDefectRegion MapHillRegion(GraySurfaceData data, float[,] heights,
            GrayHillDefectRegion meta, int id, int originRow, int originCol, int srcW, int srcH, int gridW, int gridH)
        {
            int minRow = Math.Max(0, Math.Min(gridH - 1, meta.MinRow));
            int maxRow = Math.Max(minRow, Math.Min(gridH - 1, meta.MaxRow));
            int minCol = Math.Max(0, Math.Min(gridW - 1, meta.MinCol));
            int maxCol = Math.Max(minCol, Math.Min(gridW - 1, meta.MaxCol));
            int localR1 = (int)((long)minRow * srcH / gridH);
            int localR2 = (int)((long)(maxRow + 1) * srcH / gridH) - 1;
            if (localR2 < localR1) localR2 = localR1;
            if (localR2 >= srcH) localR2 = srcH - 1;
            int localC1 = (int)((long)minCol * srcW / gridW);
            int localC2 = (int)((long)(maxCol + 1) * srcW / gridW) - 1;
            if (localC2 < localC1) localC2 = localC1;
            if (localC2 >= srcW) localC2 = srcW - 1;

            int peakGridRow = Math.Max(0, Math.Min(gridH - 1, meta.PeakRow));
            int peakGridCol = Math.Max(0, Math.Min(gridW - 1, meta.PeakCol));
            int pr1 = (int)((long)peakGridRow * srcH / gridH);
            int pr2 = (int)((long)(peakGridRow + 1) * srcH / gridH) - 1;
            if (pr2 < pr1) pr2 = pr1;
            if (pr2 >= srcH) pr2 = srcH - 1;
            int pc1 = (int)((long)peakGridCol * srcW / gridW);
            int pc2 = (int)((long)(peakGridCol + 1) * srcW / gridW) - 1;
            if (pc2 < pc1) pc2 = pc1;
            if (pc2 >= srcW) pc2 = srcW - 1;

            double signedPeak = 0;
            if (heights != null && meta.PeakRow >= 0 && meta.PeakRow < heights.GetLength(0)
                && meta.PeakCol >= 0 && meta.PeakCol < heights.GetLength(1))
                signedPeak = heights[meta.PeakRow, meta.PeakCol];
            if (Math.Abs(signedPeak) < 1e-9)
                signedPeak = meta.PeakHeight >= 0 ? meta.PeakHeight : -meta.PeakHeight;
            return new GrayRefinedDefectRegion
            {
                HillLabel = id,
                Source = GrayRefinedRegionSource.Hill,
                HillCells = meta.HillCells,
                Row1 = originRow + localR1,
                Row2 = originRow + localR2,
                Col1 = originCol + localC1,
                Col2 = originCol + localC2,
                PeakRow = originRow + (pr1 + pr2) / 2,
                PeakCol = originCol + (pc1 + pc2) / 2,
                PeakHeight = meta.PeakHeight,
                SignedPeak = signedPeak,
                IsLight = signedPeak >= 0
            };
        }

        private static void BuildWorkMean(GrayRoiSource source, bool hasBytes, int srcW, int srcH,
            int workW, int workH, float[] work, bool[] valid)
        {
            byte[] bytes = hasBytes ? source.GrayBytes : null;
            float[] floats = hasBytes ? null : source.Gray;
            int[] colStart = new int[workW + 1];
            for (int wx = 0; wx <= workW; wx++) colStart[wx] = (int)((long)wx * srcW / workW);
            Parallel.For(0, workH, wy =>
            {
                int r0 = (int)((long)wy * srcH / workH);
                int r1 = (int)((long)(wy + 1) * srcH / workH);
                if (r1 <= r0) r1 = Math.Min(srcH, r0 + 1);
                int rowOffset = wy * workW;
                for (int wx = 0; wx < workW; wx++)
                {
                    int c0 = colStart[wx];
                    int c1 = colStart[wx + 1];
                    if (c1 <= c0) c1 = Math.Min(srcW, c0 + 1);
                    double sum = 0;
                    int count = 0;
                    for (int r = r0; r < r1; r++)
                    {
                        int off = r * srcW;
                        if (bytes != null)
                        {
                            for (int c = c0; c < c1; c++) { sum += bytes[off + c]; count++; }
                        }
                        else
                        {
                            for (int c = c0; c < c1; c++)
                            {
                                float v = floats[off + c];
                                if (float.IsNaN(v) || float.IsInfinity(v)) continue;
                                sum += v;
                                count++;
                            }
                        }
                    }
                    int idx = rowOffset + wx;
                    if (count > 0)
                    {
                        work[idx] = (float)(sum / count);
                        valid[idx] = true;
                    }
                    else
                    {
                        work[idx] = 0f;
                        valid[idx] = false;
                    }
                }
            });
        }

        private static float[] BuildColumnMedian(float[] work, bool[] valid, int workW, int workH, float[] sortBuf)
        {
            float[] profile = new float[workW];
            Parallel.For(0, workW, x =>
            {
                int baseIdx = x * workH;
                int m = 0;
                for (int y = 0; y < workH; y++)
                {
                    int idx = y * workW + x;
                    if (valid[idx]) sortBuf[baseIdx + m++] = work[idx];
                }
                if (m <= 0) { profile[x] = 0f; return; }
                Array.Sort(sortBuf, baseIdx, m);
                if ((m & 1) == 1) profile[x] = sortBuf[baseIdx + m / 2];
                else profile[x] = (sortBuf[baseIdx + m / 2 - 1] + sortBuf[baseIdx + m / 2]) * 0.5f;
            });
            return profile;
        }

        private static float MaxWorkResidual(GrayRefinedDefectRegion region, float[] work, bool[] valid,
            int workW, int workH, float[] colProfile, int srcW, int srcH, int originRow, int originCol)
        {
            int localC1 = Math.Max(0, region.Col1 - originCol);
            int localC2 = Math.Min(srcW - 1, region.Col2 - originCol);
            int localR1 = Math.Max(0, region.Row1 - originRow);
            int localR2 = Math.Min(srcH - 1, region.Row2 - originRow);
            if (localC2 < localC1 || localR2 < localR1) return 0f;
            int fc0 = Math.Max(0, Math.Min(workW - 1, (int)((long)localC1 * workW / srcW)));
            int fc1 = Math.Max(fc0, Math.Min(workW - 1, (int)((long)(localC2 + 1) * workW / srcW) - 1));
            int fr0 = Math.Max(0, Math.Min(workH - 1, (int)((long)localR1 * workH / srcH)));
            int fr1 = Math.Max(fr0, Math.Min(workH - 1, (int)((long)(localR2 + 1) * workH / srcH) - 1));
            float max = 0f;
            for (int y = fr0; y <= fr1; y++)
            {
                int off = y * workW;
                for (int x = fc0; x <= fc1; x++)
                {
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    float d = Math.Abs(work[idx] - colProfile[x]);
                    if (d > max) max = d;
                }
            }
            return max;
        }

        private const double HillScoreMinProminence = 0.05;
        private static readonly int[] HillNeighborDr = { -1, -1, -1, 0, 0, 1, 1, 1 };
        private static readonly int[] HillNeighborDc = { -1, 0, 1, -1, 1, -1, 0, 1 };

        /// <summary>
        /// 山丘候选分数：在候选区 DetectHeights 上按极性提取局部极大，用并查集计算 prominence，
        /// 主丘峰位置取未饱和原始响应 z（DetectRawSnr），取最强主丘原始响应经渐近曲线映射为分数。
        /// </summary>
        /// <summary>山丘候选取最强主丘未饱和原始响应 raw（无合格主丘时回退 PeakHeight×ZRef）。</summary>
        private static double ComputeHillMaxRaw(GraySurfaceData data, GrayHillDefectResult hill,
            HillLabelIndex index, float[,] heights, GrayRefinedDefectRegion region,
            Scratch scratch)
        {
            double fallbackRaw = HeightToRawResponse(region == null ? 0 : region.PeakHeight);
            if (data == null || hill == null || hill.Labels == null || heights == null
                || region == null || region.HillLabel <= 0)
                return fallbackRaw;
            if (index == null || scratch == null || region.HillLabel > index.MaxLabel)
                return fallbackRaw;
            float[,] rawSnr = data.DetectRawSnr;
            int gw = index.ScanWidth;
            int gh = index.ScanHeight;
            if (gw <= 0 || gh <= 0 || heights.GetLength(0) < gh || heights.GetLength(1) < gw)
                return fallbackRaw;
            int label = region.HillLabel;
            int sign = region.IsLight ? 1 : -1;
            int cellStart = index.CellStart[label];
            int cellEnd = index.CellStart[label + 1];
            int maxCells = cellEnd - cellStart;
            if (maxCells <= 0) return fallbackRaw;

            EnsureLength(ref scratch.HillLocalFlat, maxCells);
            EnsureLength(ref scratch.HillVal, maxCells);
            EnsureLength(ref scratch.HillRawVal, maxCells);
            EnsureLength(ref scratch.HillOrder, maxCells);
            EnsureLength(ref scratch.HillParent, maxCells);
            EnsureLength(ref scratch.HillCompPeak, maxCells);
            EnsureLength(ref scratch.HillCompRaw, maxCells);
            int gridCount = gw * gh;
            EnsureLength(ref scratch.HillCellStamp, gridCount);
            EnsureLength(ref scratch.HillCellLocal, gridCount);
            int[] localFlat = scratch.HillLocalFlat;
            double[] val = scratch.HillVal;
            double[] rawVal = scratch.HillRawVal;
            int[] flatCells = index.CellFlat;

            int m = 0;
            for (int ci = cellStart; ci < cellEnd; ci++)
            {
                int flat = flatCells[ci];
                int gr = flat / gw;
                int gc = flat - gr * gw;
                if (gr < 0 || gr >= gh || gc < 0 || gc >= gw) continue;
                float hv = heights[gr, gc];
                if (float.IsNaN(hv) || float.IsInfinity(hv)) continue;
                double v = sign * (double)hv;
                if (v <= 0) continue;
                double raw = 0;
                if (rawSnr != null && gr < rawSnr.GetLength(0) && gc < rawSnr.GetLength(1))
                    raw = Math.Abs((double)rawSnr[gr, gc]);
                if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 0)
                    raw = HeightToRawResponse(v);
                localFlat[m] = flat;
                val[m] = v;
                rawVal[m] = raw;
                m++;
            }
            if (m <= 0) return fallbackRaw;

            int generation = scratch.HillStampGeneration + 1;
            if (generation <= 0)
            {
                Array.Clear(scratch.HillCellStamp, 0, scratch.HillCellStamp.Length);
                generation = 1;
            }
            scratch.HillStampGeneration = generation;
            int[] stamp = scratch.HillCellStamp;
            int[] localOf = scratch.HillCellLocal;
            for (int i = 0; i < m; i++)
            {
                int flat = localFlat[i];
                stamp[flat] = generation;
                localOf[flat] = i;
            }

            int[] order = scratch.HillOrder;
            for (int i = 0; i < m; i++) order[i] = i;
            Array.Sort(order, 0, m, Comparer<int>.Create((a, b) => val[b].CompareTo(val[a])));
            int[] parent = scratch.HillParent;
            double[] compPeak = scratch.HillCompPeak;
            double[] compRaw = scratch.HillCompRaw;
            for (int i = 0; i < m; i++) parent[i] = -1;
            if (scratch.HillPeakHeights == null)
            {
                scratch.HillPeakHeights = new List<double>();
                scratch.HillPeakProminences = new List<double>();
                scratch.HillPeakRaws = new List<double>();
            }
            List<double> peakHeights = scratch.HillPeakHeights;
            List<double> peakProminences = scratch.HillPeakProminences;
            List<double> peakRaws = scratch.HillPeakRaws;
            peakHeights.Clear();
            peakProminences.Clear();
            peakRaws.Clear();

            for (int oi = 0; oi < m; oi++)
            {
                int idx = order[oi];
                parent[idx] = idx;
                compPeak[idx] = val[idx];
                compRaw[idx] = rawVal[idx];
                int flat = localFlat[idx];
                int gr = flat / gw;
                int gc = flat - gr * gw;
                double level = val[idx];
                for (int k = 0; k < 8; k++)
                {
                    int nr = gr + HillNeighborDr[k], nc = gc + HillNeighborDc[k];
                    if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                    int nflat = nr * gw + nc;
                    if (stamp[nflat] != generation) continue;
                    int nlocal = localOf[nflat];
                    if (parent[nlocal] < 0) continue;
                    int ra = FindHillRoot(parent, idx);
                    int rb = FindHillRoot(parent, nlocal);
                    if (ra == rb) continue;
                    bool swap = compPeak[rb] > compPeak[ra]
                        || (Math.Abs(compPeak[rb] - compPeak[ra]) <= 1e-12 && compRaw[rb] > compRaw[ra]);
                    if (swap)
                    {
                        int t = ra;
                        ra = rb;
                        rb = t;
                    }
                    peakHeights.Add(compPeak[rb]);
                    peakProminences.Add(Math.Max(0.0, compPeak[rb] - level));
                    peakRaws.Add(compRaw[rb]);
                    parent[rb] = ra;
                }
            }
            for (int i = 0; i < m; i++)
            {
                if (parent[i] != i) continue;
                peakHeights.Add(compPeak[i]);
                peakProminences.Add(compPeak[i]);
                peakRaws.Add(compRaw[i]);
            }
            // 取最强主丘的未饱和原始响应；无合格主丘时回退 PeakHeight * ZRef
            double maxRaw = 0;
            bool hasMain = false;
            // 主丘资格固定用评分参考基准，不随检测阈值变化
            double minHeight = GrayHillDetectionParams.ObviousnessReferenceThreshold - 1e-9;
            for (int i = 0; i < peakHeights.Count; i++)
            {
                if (peakHeights[i] < minHeight || peakProminences[i] < HillScoreMinProminence) continue;
                if (!hasMain || peakRaws[i] > maxRaw) maxRaw = peakRaws[i];
                hasMain = true;
            }
            if (!hasMain) maxRaw = fallbackRaw;
            return maxRaw;
        }

        /// <summary>山丘评分：门限固定为参考基准×ZRef（与检测阈值无关），V=raw/门限，score 走统一明显度曲线。</summary>
        private static void ApplyHillScore(GrayRefinedDefectRegion region, double raw)
        {
            double thresholdRaw = Math.Max(1e-9, GrayAnomalyEnhancer.ZRef * GrayHillDetectionParams.ObviousnessReferenceThreshold);
            double v = GrayConspicuityScorer.ComputeV(raw, thresholdRaw);
            region.Significance = v;
            region.Score = GrayConspicuityScorer.MapVToScore(v);
        }

        private static double HeightToRawResponse(double height)
        {
            double h = Math.Abs(height);
            if (double.IsNaN(h) || double.IsInfinity(h) || h <= 0) return 0;
            return h * GrayAnomalyEnhancer.ZRef;
        }

        private static int FindHillRoot(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        private static void AddBlobRegions(float[] work, bool[] workValid,
            int workW, int workH, float[] colProfile, int srcW, int srcH, int originRow, int originCol,
            double b, double peakThreshold, double weakLowRatio, GrayDefectRefineOptions options,
            Scratch scratch, List<DefectProposal> proposals)
        {
            int n = workW * workH;
            float[] residual = scratch.Residual;
            for (int y = 0; y < workH; y++)
            {
                int off = y * workW;
                for (int x = 0; x < workW; x++)
                {
                    int idx = off + x;
                    residual[idx] = workValid[idx] ? work[idx] - colProfile[x] : 0f;
                }
            }

            float[] resp = scratch.Resp;
            sbyte[] peakSign = scratch.PeakSign;
            byte[] peakScale = scratch.PeakScale;
            byte[] validBytes = scratch.ValidBytes;
            for (int i = 0; i < n; i++) validBytes[i] = workValid[i] ? (byte)1 : (byte)0;
            bool nativeDone = false;
            GCHandle hRes = default(GCHandle);
            GCHandle hValid = default(GCHandle);
            GCHandle hResp = default(GCHandle);
            GCHandle hSign = default(GCHandle);
            GCHandle hScale = default(GCHandle);
            try
            {
                hRes = GCHandle.Alloc(residual, GCHandleType.Pinned);
                hValid = GCHandle.Alloc(validBytes, GCHandleType.Pinned);
                hResp = GCHandle.Alloc(resp, GCHandleType.Pinned);
                hSign = GCHandle.Alloc(peakSign, GCHandleType.Pinned);
                hScale = GCHandle.Alloc(peakScale, GCHandleType.Pinned);
                nativeDone = fd_blob_response(hRes.AddrOfPinnedObject(), hValid.AddrOfPinnedObject(), workW, workH,
                    hResp.AddrOfPinnedObject(), hSign.AddrOfPinnedObject(), hScale.AddrOfPinnedObject()) == 0;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (BadImageFormatException) { }
            finally
            {
                if (hRes.IsAllocated) hRes.Free();
                if (hValid.IsAllocated) hValid.Free();
                if (hResp.IsAllocated) hResp.Free();
                if (hSign.IsAllocated) hSign.Free();
                if (hScale.IsAllocated) hScale.Free();
            }
            if (!nativeDone)
            {
                int blurCount = BlobScales.Length * 2;
                if (scratch.BlurOutput == null || scratch.BlurOutput.Length != blurCount
                    || scratch.BlurOutput[0] == null || scratch.BlurOutput[0].Length < n)
                {
                    scratch.BlurOutput = new float[blurCount][];
                    scratch.BlurBufA = new float[blurCount][];
                    scratch.BlurBufB = new float[blurCount][];
                    for (int i = 0; i < blurCount; i++)
                    {
                        scratch.BlurOutput[i] = new float[n];
                        scratch.BlurBufA[i] = new float[n];
                        scratch.BlurBufB[i] = new float[n];
                    }
                }
                Parallel.For(0, blurCount, task =>
                {
                    int si = task >> 1;
                    double sigma = BlobScales[si] * ((task & 1) == 0 ? 1.0 : 1.6);
                    int box = BoxSize(sigma);
                    BoxBlur3(residual, scratch.BlurOutput[task], scratch.BlurBufA[task], scratch.BlurBufB[task],
                        workW, workH, box);
                });
                Parallel.For(0, n, i =>
                {
                    if (!workValid[i])
                    {
                        resp[i] = 0f;
                        peakSign[i] = 0;
                        peakScale[i] = 0;
                        return;
                    }
                    float best = 0f;
                    sbyte sign = 0;
                    byte scale = 0;
                    for (int si = 0; si < BlobScales.Length; si++)
                    {
                        float d = scratch.BlurOutput[si * 2][i] - scratch.BlurOutput[si * 2 + 1][i];
                        float ad = d >= 0 ? d : -d;
                        if (ad > best)
                        {
                            best = ad;
                            sign = d >= 0 ? (sbyte)1 : (sbyte)-1;
                            scale = (byte)si;
                        }
                    }
                    resp[i] = best;
                    peakSign[i] = sign;
                    peakScale[i] = scale;
                });
            }

            int xMin = Math.Min(BlobInteriorLeft, workW);
            int xMax = Math.Max(xMin, workW - BlobInteriorRight);
            int yMin = Math.Min(BlobInteriorTop, workH);
            int yMax = Math.Max(yMin, workH - BlobInteriorBottom);
            double lowRatio = weakLowRatio;
            if (double.IsNaN(lowRatio) || double.IsInfinity(lowRatio)) lowRatio = 0.5;
            if (lowRatio < 0.1) lowRatio = 0.1;
            if (lowRatio > 0.95) lowRatio = 0.95;
            // 先确认存在满足高阈值与同极性条件的种子；无种子时提取结果必为空，可跳过阈值估计与全图扫描
            bool hasSeed = false;
            for (int y = yMin; y < yMax && !hasSeed; y++)
            {
                int off = y * workW;
                for (int x = xMin; x < xMax; x++)
                {
                    int idx = off + x;
                    if (!workValid[idx]) continue;
                    float sr = resp[idx];
                    if (float.IsNaN(sr) || sr < peakThreshold) continue;
                    if (peakSign[idx] == 0) continue;
                    hasSeed = true;
                    break;
                }
            }
            HysteresisExtractResult extracted;
            double lowThreshold = 0;
            if (!hasSeed)
            {
                extracted = new HysteresisExtractResult { HighThreshold = peakThreshold, LowThreshold = 0 };
            }
            else
            {
                lowThreshold = HysteresisRegionExtractor.EstimateLowThreshold(
                    resp, workValid, workW, workH, xMin, xMax, yMin, yMax, peakThreshold, lowRatio);
                extracted = HysteresisRegionExtractor.Extract(
                    resp, peakSign, workValid, workW, workH, xMin, xMax, yMin, yMax,
                    peakThreshold, lowThreshold, true,
                    scratch.HysteresisLabels, null, scratch.Queue);
            }
            List<HysteresisRegion> raws = extracted.Regions;
            int regionTotal = raws.Count;
            bool[] accepted = new bool[regionTotal];
            for (int i = 0; i < regionTotal; i++)
            {
                HysteresisRegion raw = raws[i];
                int bw = raw.MaxX - raw.MinX + 1;
                int bh = raw.MaxY - raw.MinY + 1;
                int longDim = Math.Max(bw, bh);
                int shortDim = Math.Min(bw, bh);
                if (raw.Area < 8 || longDim < 4) continue;
                if (longDim > 10 * Math.Max(1, shortDim)) continue;
                if (raw.Peak < peakThreshold) continue;
                int peakIdx = raw.PeakY * workW + raw.PeakX;
                int sc = peakScale[peakIdx];
                if (sc < 0 || sc >= BlobScales.Length) sc = 0;
                double sig = BlobScales[sc];
                bool shapeOk = false;
                if (longDim >= BlobBandMinLong && shortDim >= BlobBandMinShort
                    && longDim <= BlobBandMaxAspect * Math.Max(1, shortDim))
                    shapeOk = true;
                else if (shortDim >= BlobMinWidth && longDim <= BlobMaxCompactDim
                    && longDim <= BlobMaxAspect * Math.Max(1, shortDim)
                    && raw.Area >= BlobMinAreaRatio * sig * sig)
                    shapeOk = true;
                if (!shapeOk) continue;
                accepted[i] = true;
            }

            // 先收集通过形状门限区域的元数据，再按开关执行独立极值校验，或保留旧邻接合并路径（离线 A/B）
            int[] parent = new int[regionTotal];
            for (int i = 0; i < regionTotal; i++) parent[i] = i;
            int[] mArea = new int[regionTotal];
            int[] mMinX = new int[regionTotal];
            int[] mMaxX = new int[regionTotal];
            int[] mMinY = new int[regionTotal];
            int[] mMaxY = new int[regionTotal];
            float[] mPeak = new float[regionTotal];
            int[] mPeakX = new int[regionTotal];
            int[] mPeakY = new int[regionTotal];
            sbyte[] mSign = new sbyte[regionTotal];
            for (int i = 0; i < regionTotal; i++)
            {
                if (!accepted[i]) continue;
                HysteresisRegion raw = raws[i];
                mArea[i] = raw.Area;
                mMinX[i] = raw.MinX;
                mMaxX[i] = raw.MaxX;
                mMinY[i] = raw.MinY;
                mMaxY[i] = raw.MaxY;
                mPeak[i] = raw.Peak;
                mPeakX[i] = raw.PeakX;
                mPeakY[i] = raw.PeakY;
                mSign[i] = raw.PeakSign;
            }
            int[] labels = extracted.Labels;
            WeakExtremumEvidence?[] extremumEvidence = null;
            if (options != null && options.EnableWeakExtremumValidation)
            {
                // 独立同极性原始极值校验：旁瓣无独立极值被拒绝，亮/暗独立弱斑均保留
                extremumEvidence = new WeakExtremumEvidence?[regionTotal];
                WeakExtremumValidator.Filter(raws, accepted, labels, residual, workValid,
                    workW, workH, peakSign, peakScale, b,
                    options.WeakExtremumMinProminence, options.WeakExtremumNoiseSigmaMultiple,
                    extremumEvidence);
            }
            else
            {
                // 旧路径：紧挨暗亮成对合并，仅标签掩膜直接 8 邻接的异极性区域成对合并，不跨第三个区域
                bool[] mixed = new bool[regionTotal];
                HashSet<long> adjacentPairs = new HashSet<long>();
                if (labels != null)
                {
                    int[] nbrDr = { -1, -1, -1, 0, 0, 1, 1, 1 };
                    int[] nbrDc = { -1, 0, 1, -1, 1, -1, 0, 1 };
                    for (int y = yMin; y < yMax; y++)
                    {
                        int off = y * workW;
                        for (int x = xMin; x < xMax; x++)
                        {
                            int a = labels[off + x];
                            if (a < 0 || a >= regionTotal || !accepted[a]) continue;
                            for (int k = 0; k < 8; k++)
                            {
                                int ny = y + nbrDr[k];
                                int nx = x + nbrDc[k];
                                if (ny < yMin || ny >= yMax || nx < xMin || nx >= xMax) continue;
                                int nb = labels[ny * workW + nx];
                                if (nb < 0 || nb >= regionTotal || nb == a || !accepted[nb]) continue;
                                if (raws[a].PeakSign == raws[nb].PeakSign) continue;
                                int lo = a < nb ? a : nb;
                                int hi = a < nb ? nb : a;
                                adjacentPairs.Add(((long)lo << 32) | (uint)hi);
                            }
                        }
                    }
                }
                long[] edges = new long[adjacentPairs.Count];
                adjacentPairs.CopyTo(edges);
                Array.Sort(edges);
                for (int ei = 0; ei < edges.Length; ei++)
                {
                    int ea = (int)(edges[ei] >> 32);
                    int eb = (int)(edges[ei] & 0xFFFFFFFFL);
                    int ra = FindWeakRoot(parent, ea);
                    int rb = FindWeakRoot(parent, eb);
                    if (ra == rb || mixed[ra] || mixed[rb]) continue;
                    if (mSign[ra] == mSign[rb]) continue;
                    if (ra > rb)
                    {
                        int tmp = ra;
                        ra = rb;
                        rb = tmp;
                    }
                    parent[rb] = ra;
                    mixed[ra] = true;
                    mArea[ra] += mArea[rb];
                    if (mMinX[rb] < mMinX[ra]) mMinX[ra] = mMinX[rb];
                    if (mMaxX[rb] > mMaxX[ra]) mMaxX[ra] = mMaxX[rb];
                    if (mMinY[rb] < mMinY[ra]) mMinY[ra] = mMinY[rb];
                    if (mMaxY[rb] > mMaxY[ra]) mMaxY[ra] = mMaxY[rb];
                    if (mPeak[rb] > mPeak[ra])
                    {
                        mPeak[ra] = mPeak[rb];
                        mPeakX[ra] = mPeakX[rb];
                        mPeakY[ra] = mPeakY[rb];
                        mSign[ra] = mSign[rb];
                    }
                }
            }

            Dictionary<int, MaskRun[]> weakRunsByRoot = null;
            for (int i = 0; i < regionTotal; i++)
            {
                if (!accepted[i]) continue;
                weakRunsByRoot = BuildWeakRunsByRoot(labels, workW, workH, xMin, xMax, yMin, yMax,
                    accepted, parent, regionTotal);
                break;
            }
            for (int i = 0; i < regionTotal; i++)
            {
                if (!accepted[i] || FindWeakRoot(parent, i) != i) continue;
                int minX = mMinX[i], maxX = mMaxX[i], minY = mMinY[i], maxY = mMaxY[i];
                float peak = mPeak[i];
                int peakX = mPeakX[i], peakY = mPeakY[i];
                int area = mArea[i];
                sbyte peakSignValue = mSign[i];
                int sc1 = originCol + (int)((long)minX * srcW / workW);
                int sc2 = originCol + (int)((long)(maxX + 1) * srcW / workW) - 1;
                int sr1 = originRow + (int)((long)minY * srcH / workH);
                int sr2 = originRow + (int)((long)(maxY + 1) * srcH / workH) - 1;
                if (sc2 >= originCol + srcW) sc2 = originCol + srcW - 1;
                if (sr2 >= originRow + srcH) sr2 = originRow + srcH - 1;
                if (sc2 < sc1) sc2 = sc1;
                if (sr2 < sr1) sr2 = sr1;
                int peakCol = originCol + Math.Min(srcW - 1, (int)((peakX + 0.5) * srcW / workW));
                int peakRow = originRow + Math.Min(srcH - 1, (int)((peakY + 0.5) * srcH / workH));
                double peakH = Math.Min(1.0, peak / (1.5 * b));
                double signed = peakSignValue >= 0 ? peakH : -peakH;
                double peakV = GrayConspicuityScorer.ComputeV(peak, peakThreshold);
                GrayRefinedDefectRegion nr = new GrayRefinedDefectRegion
                {
                    HillLabel = 0,
                    Source = GrayRefinedRegionSource.WeakBlob,
                    HillCells = area,
                    Row1 = sr1,
                    Row2 = sr2,
                    Col1 = sc1,
                    Col2 = sc2,
                    PeakRow = peakRow,
                    PeakCol = peakCol,
                    PeakHeight = peakH,
                    SignedPeak = signed,
                    IsLight = signed >= 0,
                    Score = GrayConspicuityScorer.MapVToScore(peakV),
                    Significance = peakV
                };
                MaskRun[] runs;
                if (weakRunsByRoot == null || !weakRunsByRoot.TryGetValue(i, out runs)
                    || runs == null || runs.Length == 0)
                {
                    runs = DefectInstanceConsolidator.BuildRectRuns(minY, maxY, minX, maxX);
                }
                DefectProposal weakProposal = CreateProposal(nr, 0, runs, proposals.Count);
                if (extremumEvidence != null) weakProposal.ExtremumEvidence = extremumEvidence[i];
                proposals.Add(weakProposal);
            }
        }

        private static int FindWeakRoot(int[] parent, int x)
        {
            int root = x;
            while (parent[root] != root) root = parent[root];
            while (parent[x] != x)
            {
                int next = parent[x];
                parent[x] = root;
                x = next;
            }
            return root;
        }

        internal static bool OrientationConflict(GrayRefinedDefectRegion a, GrayRefinedDefectRegion b)
        {
            int aw = a.Col2 - a.Col1 + 1;
            int ah = a.Row2 - a.Row1 + 1;
            int bw = b.Col2 - b.Col1 + 1;
            int bh = b.Row2 - b.Row1 + 1;
            bool aH = aw >= 2 * ah;
            bool aV = ah >= 2 * aw;
            bool bH = bw >= 2 * bh;
            bool bV = bh >= 2 * bw;
            return (aH && bV) || (aV && bH);
        }

        /// <summary>区域外接框内工作灰度的列背景残差均值；无有效像素返回 NaN。</summary>
        internal static double BboxMeanResidual(GrayRefinedDefectRegion r, float[] work, bool[] workValid,
            float[] colProfile, int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            int localC1 = Math.Max(0, r.Col1 - originCol);
            int localC2 = Math.Min(srcW - 1, r.Col2 - originCol);
            int localR1 = Math.Max(0, r.Row1 - originRow);
            int localR2 = Math.Min(srcH - 1, r.Row2 - originRow);
            if (localC2 < localC1 || localR2 < localR1) return double.NaN;
            int fc0 = Math.Max(0, Math.Min(workW - 1, (int)((long)localC1 * workW / srcW)));
            int fc1 = Math.Max(fc0, Math.Min(workW - 1, (int)((long)(localC2 + 1) * workW / srcW) - 1));
            int fr0 = Math.Max(0, Math.Min(workH - 1, (int)((long)localR1 * workH / srcH)));
            int fr1 = Math.Max(fr0, Math.Min(workH - 1, (int)((long)(localR2 + 1) * workH / srcH) - 1));
            double sum = 0;
            int count = 0;
            for (int y = fr0; y <= fr1; y++)
            {
                int offset = y * workW;
                for (int x = fc0; x <= fc1; x++)
                {
                    int idx = offset + x;
                    if (!workValid[idx]) continue;
                    float g = work[idx];
                    if (float.IsNaN(g) || float.IsInfinity(g)) continue;
                    double residual = colProfile != null && colProfile.Length > x ? g - colProfile[x] : g;
                    sum += residual;
                    count++;
                }
            }
            return count > 0 ? sum / count : double.NaN;
        }

        private static int BoxSize(double sigma)
        {
            double w = Math.Sqrt(12.0 * sigma * sigma / 3.0 + 1.0);
            int size = (int)Math.Round(w);
            if (size < 1) size = 1;
            return size;
        }

        internal static void BoxBlur3(float[] src, float[] dst, float[] bufA, float[] bufB,
            int w, int h, int size)
        {
            if (size <= 1)
            {
                Array.Copy(src, dst, src.Length);
                return;
            }
            BoxHorizontal(src, bufA, w, h, size);
            BoxVertical(bufA, bufB, w, h, size);
            BoxHorizontal(bufB, bufA, w, h, size);
            BoxVertical(bufA, bufB, w, h, size);
            BoxHorizontal(bufB, bufA, w, h, size);
            BoxVertical(bufA, dst, w, h, size);
        }

        private static void BoxHorizontal(float[] src, float[] dst, int w, int h, int size)
        {
            int half = size / 2;
            int addOffset = size - half;
            double inv = 1.0 / size;
            if ((long)w * h >= 32768 && h > 1)
            {
                ParallelWork.Run(h, 8, CancellationToken.None,
                    y => BoxHorizontalRow(src, dst, w, size, half, addOffset, inv, y));
                return;
            }
            for (int y = 0; y < h; y++)
                BoxHorizontalRow(src, dst, w, size, half, addOffset, inv, y);
        }

        private static void BoxHorizontalRow(float[] src, float[] dst, int w, int size,
            int half, int addOffset, double inv, int y)
        {
            int off = y * w;
            double sum = 0;
            for (int k = 0; k < size; k++)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= w) idx = w - 1;
                sum += src[off + idx];
            }
            int x = 0;
            int leftEnd = half < w ? half : w;
            for (; x < leftEnd; x++)
            {
                dst[off + x] = (float)(sum * inv);
                int addIdx = x + addOffset;
                if (addIdx >= w) addIdx = w - 1;
                sum += src[off + addIdx] - src[off];
            }
            int upper = w - 1 - addOffset;
            for (; x <= upper; x++)
            {
                dst[off + x] = (float)(sum * inv);
                sum += src[off + x + addOffset] - src[off + x - half];
            }
            for (; x < w; x++)
            {
                dst[off + x] = (float)(sum * inv);
                sum += src[off + w - 1] - src[off + x - half];
            }
        }

        private static void BoxVertical(float[] src, float[] dst, int w, int h, int size)
        {
            int half = size / 2;
            int addOffset = size - half;
            double inv = 1.0 / size;
            if ((long)w * h >= 32768 && w > 1)
            {
                ParallelWork.Run(w, 8, CancellationToken.None,
                    x => BoxVerticalColumn(src, dst, w, h, size, half, addOffset, inv, x));
                return;
            }
            for (int x = 0; x < w; x++)
                BoxVerticalColumn(src, dst, w, h, size, half, addOffset, inv, x);
        }

        private static void BoxVerticalColumn(float[] src, float[] dst, int w, int h, int size,
            int half, int addOffset, double inv, int x)
        {
            double sum = 0;
            for (int k = 0; k < size; k++)
            {
                int idx = k - half;
                if (idx < 0) idx = 0;
                else if (idx >= h) idx = h - 1;
                sum += src[idx * w + x];
            }
            int y = 0;
            int topEnd = half < h ? half : h;
            for (; y < topEnd; y++)
            {
                dst[y * w + x] = (float)(sum * inv);
                int addIdx = y + addOffset;
                if (addIdx >= h) addIdx = h - 1;
                sum += src[addIdx * w + x] - src[x];
            }
            int upper = h - 1 - addOffset;
            for (; y <= upper; y++)
            {
                dst[y * w + x] = (float)(sum * inv);
                sum += src[(y + addOffset) * w + x] - src[(y - half) * w + x];
            }
            for (; y < h; y++)
            {
                dst[y * w + x] = (float)(sum * inv);
                sum += src[(h - 1) * w + x] - src[(y - half) * w + x];
            }
        }
    }
}
