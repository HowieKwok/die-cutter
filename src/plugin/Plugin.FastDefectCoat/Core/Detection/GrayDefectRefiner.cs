using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>统一尺度空间检测后的精修参数（统一绝对幅值/平坦保护、粗尺度斑极值校验与统一实例合并；剖面异常由核心特征层剖面通道统一计算）。</summary>
    public sealed class GrayDefectRefineOptions
    {
        /// <summary>兼容保留字段：原弱斑峰值阈值，实际生效于 GraySurfaceNormalizer/UnifiedScaleSpaceEvidence 粗尺度证据构建阶段。</summary>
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
        /// <summary>统一合并：同极性/跨路径掩码较小面积覆盖率阈值。</summary>
        public double ConsolidationMaskCoverageMin { get; set; } = 0.30;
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
        /// <summary>统一尺度空间粗尺度证据标定参数（为空使用生产默认值）。</summary>
        public UnifiedScaleSpaceOptions UnifiedScaleSpace { get; set; }
    }

    /// <summary>优化后候选来源（兼容编码；生产二维候选最终按主导证据诊断写入 0/1，2/3 为剖面通道）。</summary>
    public enum GrayRefinedRegionSource
    {
        Hill = 0,
        WeakBlob = 1,
        VerticalSliver = 2,
        EdgeDarkBand = 3,
        RoiAnomaly = 4
    }

    /// <summary>统一实例合并后的候选缺陷区域（源图坐标）。HillLabel&gt;0 来自统一网格区域，0 为剖面通道区域；Source 为兼容诊断来源。</summary>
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
        /// <summary>候选缺陷综合明显度分数（0~1，越大越明显；由对比度 V × 有界尺寸软因子经近比例软饱和映射得到）。</summary>
        public double Score { get; set; }
        /// <summary>内部中间量：原始统一观测量（二维候选为统一响应场 z 峰值，剖面来源为强度比；仅离线标定/诊断使用，不对外输出）。</summary>
        public double Significance { get; set; }
        /// <summary>内部中间量：统一后的原始对比度观测量 V_base（二维为 |z|/8.55，剖面为强度比）。</summary>
        internal double ContrastV { get; set; }
        /// <summary>内部中间量：源像素²有效面积与尺寸因子（仅诊断/离线复核使用，不对外输出）。</summary>
        internal double EffectiveAreaPx2 { get; set; }
        internal double SupportMaskAreaPx2 { get; set; }
        internal double LocalStableAreaPx2 { get; set; }
        internal double SizeFactor { get; set; } = 1.0;
        /// <summary>内部中间量：统一响应场 z 峰值（仅离线标定/诊断使用）。</summary>
        internal double UnifiedZ { get; set; }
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
    /// 统一尺度空间检测后处理（纯算法，不依赖 HALCON）：
    /// 1) 统一区域边界过滤与单曲线分数计算；
    /// 2) 核心剖面通道区段映射（竖向条带/边缘暗带由核心特征层计算，这里只映射来源、精确范围与分数）；
    /// 3) 统一尺度空间证据（粗尺度 DoG）在曲面构建阶段并入，精修阶段不再存在独立弱斑路线；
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
        // 合并走向否决口径与山丘层一致：掩码主轴各向异性达标且夹角超过 60° 才视为交叉走向
        private const double OrientationMinAnisotropy = 0.65;
        private const int OrientationMinPixels = 4;
        private const double OrientationMaxAngleRad = Math.PI / 3.0;

        /// <summary>每线程复用工作缓冲，避免每次检测分配多份大数组触发 GC。</summary>
        private sealed class Scratch
        {
            public float[] Work;
            public bool[] WorkValid;
            public float[] ColumnSort;
            public float[] Residual;
            public float[] Samples;
            public int[] Queue;
            public int[] HysteresisLabels;
            public float[][] BlurOutput;
            public float[][] BlurBufA;
            public float[][] BlurBufB;
            public byte[] ValidBytes;
            // 山丘标签索引与评分复用缓冲
            public HillLabelIndex HillIndex;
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
                b, scratch, pixelSource);
        }

        /// <summary>判断候选峰值是否落在粗尺度斑主导格（细结构未达种子级）。</summary>
        private static bool IsUnifiedCoarseRegion(GraySurfaceData data, GrayRefinedDefectRegion region,
            int gridW, int gridH, int srcW, int srcH, int originRow, int originCol)
        {
            if (data == null || data.StructureGrid == null || region == null || gridW <= 0 || gridH <= 0
                || srcW <= 0 || srcH <= 0) return false;
            GrayStructureGrid grid = data.StructureGrid;
            if (grid.HasCoarseBlob == null || grid.CoarseBlobScale == null) return false;
            int lr = region.PeakRow - originRow;
            int lc = region.PeakCol - originCol;
            int gr = Math.Max(0, Math.Min(gridH - 1, (int)((long)lr * gridH / srcH)));
            int gc = Math.Max(0, Math.Min(gridW - 1, (int)((long)lc * gridW / srcW)));
            if (!grid.HasCoarseBlob[gr, gc] || grid.CoarseBlobScale[gr, gc] < 4f) return false;
            float maxFine = grid.HasStructure != null && grid.HasStructure[gr, gc]
                ? Math.Max(Math.Abs(grid.LineHeight[gr, gc]), Math.Abs(grid.BlobHeight[gr, gc])) : 0f;
            return maxFine < 0.5f - 1e-6f;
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

                    bool protoCoarse = IsUnifiedCoarseRegion(data, region, gridW, gridH, srcW, srcH, originRow, originCol);
                    if (!protoCoarse)
                    {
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
                    }
                    result.Add(region);
                }
            }
        }

        /// <summary>统一实例管线：统一二维候选与剖面候选经统一绝对幅值过滤后进入单一合并/输出去重入口。</summary>
        private static List<GrayRefinedDefectRegion> RefineUnified(
            GraySurfaceData data, GrayHillDefectResult hill, GrayDefectRefineOptions options,
            float[] work, bool[] workValid, float[] colProfile, int srcW, int srcH, int workW, int workH,
            int originRow, int originCol, int gridW, int gridH, float[,] heights,
            double b, Scratch scratch, GrayRoiSource pixelSource)
        {
            List<DefectProposal> proposals = new List<DefectProposal>();
            List<GrayRefinedDefectRegion> hillRegions = new List<GrayRefinedDefectRegion>();
            CollectHillRegions(data, hill, heights, gridW, gridH, srcW, srcH, originRow, originCol,
                work, workValid, workW, workH, colProfile, b, hillRegions);
            GrayProfileOwnershipArbiter.SuppressOwnedByProfile(data, hillRegions,
                workW, workH, srcW, srcH, originRow, originCol);
            HillLabelIndex hillIndex = null;
            if (hill != null && hill.Labels != null && gridW > 0 && gridH > 0 && hillRegions.Count > 0)
            {
                if (scratch.HillIndex == null) scratch.HillIndex = new HillLabelIndex();
                hillIndex = scratch.HillIndex;
                hillIndex.Build(hill, gridW, gridH);
            }
            if (hillIndex != null)
                EnsureHillAxisMaps(scratch, gridW, gridH, srcW, srcH, workW, workH);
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
            // 统一尺度空间检测：二维候选全部由统一响应场 + 单区域器产生，原弱斑独立路线移除
            // 统一物理观测量（结构归一化响应 z 峰值）：统一单曲线评分，不再按路线分带
            {
                float[] response = data != null ? data.SourceFeature : null;
                bool[] responseValid = data != null ? data.FeatureValid : null;
                for (int i = 0; i < proposals.Count; i++)
                {
                    DefectProposal proposal = proposals[i];
                    if (proposal == null || proposal.Region == null) continue;
                    if (proposal.Source != GrayRefinedRegionSource.Hill) continue;
                    double z = GrayConspicuityScorer.ComputeUnifiedZ(
                        proposal.Runs, proposal.IsLight, response, responseValid, workW, workH);
                    double rawV = Math.Abs(z) / (GrayAnomalyEnhancer.ZRef * GrayHillDetectionParams.ObviousnessReferenceThreshold);
                    proposal.Region.UnifiedZ = z;
                    proposal.Region.Significance = z;
                    proposal.Region.ContrastV = rawV;
                    proposal.Region.Score = GrayHillDetectionParams.MapContrastVToScore(rawV);
                }
            }
            FilterProposalsByAbsoluteAmplitude(proposals, work, workValid, workW, workH, srcW, srcH,
                originRow, originCol, options, hasStats, p5, p75, p95, roiUsable);
            List<GrayRefinedDefectRegion> consolidated = DefectInstanceConsolidator.Consolidate(proposals, options,
                work, workValid, workW, workH, colProfile, srcW, srcH, originRow, originCol);
            // 源图分辨率显示几何精修：圆心/矩形中心取自主成员核心能量中心，矩形长轴贴合主缺陷中轴
            GrayDefectGeometryRefiner.Apply(data, pixelSource, consolidated,
                workW, workH, srcW, srcH, originRow, originCol, colProfile, work, workValid);
            // 粗尺度斑候选统一极值校验（原始残差独立极值/prominence），并写入兼容诊断来源
            consolidated = UnifiedScaleSpaceEvidence.FilterCoarseCandidates(data, consolidated,
                options == null ? null : options.UnifiedScaleSpace);
            for (int i = 0; i < consolidated.Count; i++)
            {
                GrayRefinedDefectRegion region = consolidated[i];
                if (region == null) continue;
                if (region.Source != GrayRefinedRegionSource.Hill && region.Source != GrayRefinedRegionSource.WeakBlob) continue;
                region.Source = UnifiedScaleSpaceEvidence.IsCoarseUnifiedRegion(data, region,
                    gridW, gridH, srcW, srcH, originRow, originCol)
                    ? GrayRefinedRegionSource.WeakBlob : GrayRefinedRegionSource.Hill;
            }
            ApplyCompositeScores(data, pixelSource, consolidated);
            return consolidated;
        }

        /// <summary>对所有最终候选统一施加尺寸软因子并写入综合明显度分数（对比度主导，尺寸次之）。</summary>
        private static void ApplyCompositeScores(GraySurfaceData data, GrayRoiSource pixelSource,
            List<GrayRefinedDefectRegion> regions)
        {
            if (regions == null || regions.Count == 0) return;
            Action<int> scoreOne = i =>
            {
                GrayRefinedDefectRegion region = regions[i];
                if (region == null) return;
                double rawV = ResolveContrastV(region);
                double area = DefectSizeEstimator.ComputeEffectiveAreaPx2(data, pixelSource, region,
                    out double maskArea, out double localArea);
                double sizeFactor = DefectSizeEstimator.ComputeSizeFactor(area);
                region.ContrastV = rawV;
                region.EffectiveAreaPx2 = area;
                region.SupportMaskAreaPx2 = maskArea;
                region.LocalStableAreaPx2 = localArea;
                region.SizeFactor = sizeFactor;
                region.Score = GrayHillDetectionParams.MapCompositeScore(rawV, sizeFactor);
            };
            if (regions.Count >= 4)
            {
                // 各候选尺寸/评分互相独立：缓冲均为线程本地，按候选并行缩短多候选图像耗时
                int degree = Math.Min(Environment.ProcessorCount, regions.Count);
                System.Threading.Tasks.Parallel.For(0, regions.Count,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = degree }, scoreOne);
                return;
            }
            for (int i = 0; i < regions.Count; i++) scoreOne(i);
        }

        private static double ResolveContrastV(GrayRefinedDefectRegion region)
        {
            if (region.ContrastV > 0 && !double.IsNaN(region.ContrastV) && !double.IsInfinity(region.ContrastV))
                return region.ContrastV;
            bool is2d = region.Source == GrayRefinedRegionSource.Hill || region.Source == GrayRefinedRegionSource.WeakBlob;
            if (is2d)
            {
                double z = Math.Abs(region.UnifiedZ);
                if (z > 0 && !double.IsNaN(z) && !double.IsInfinity(z))
                    return z / (GrayAnomalyEnhancer.ZRef * GrayHillDetectionParams.ObviousnessReferenceThreshold);
            }
            else if (region.Significance > 0 && !double.IsNaN(region.Significance) && !double.IsInfinity(region.Significance))
            {
                return Math.Abs(region.Significance);
            }
            return GrayConspicuityScorer.LegacyScoreToV(region.Score);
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
                        ContrastV = run.StrengthRatio,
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
                        ContrastV = run.StrengthRatio,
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

        internal static bool OrientationConflict(GrayRefinedDefectRegion a, GrayRefinedDefectRegion b)
        {
            return OrientationConflict(a, null, b, null);
        }

        /// <summary>
        /// 真实掩码走向冲突判定：仅当双方掩码都呈明显伸长（主轴各向异性达标）且主轴夹角超过 60° 时才否决合并。
        /// 大候选外接框包含较小候选（面积不超半）时按“大吞小”优先不做走向否决；强峰独立由 IsProtectedNested 保护。
        /// </summary>
        internal static bool OrientationConflict(GrayRefinedDefectRegion a, MaskRun[] runsA,
            GrayRefinedDefectRegion b, MaskRun[] runsB)
        {
            if (a == null || b == null) return false;
            double areaA = BoxAreaEstimate(a);
            double areaB = BoxAreaEstimate(b);
            GrayRefinedDefectRegion large = areaA >= areaB ? a : b;
            GrayRefinedDefectRegion small = areaA >= areaB ? b : a;
            if (BoxAreaEstimate(small) * 2 <= BoxAreaEstimate(large) && BoxContains(large, small))
                return false;
            if (!TryMaskOrientation(runsA ?? a.WorkMaskRuns, out double angleA, out double anisoA)
                || !TryMaskOrientation(runsB ?? b.WorkMaskRuns, out double angleB, out double anisoB))
                return false;
            if (anisoA < OrientationMinAnisotropy || anisoB < OrientationMinAnisotropy) return false;
            double diff = Math.Abs(angleA - angleB);
            if (diff > Math.PI * 0.5) diff = Math.PI - diff;
            return diff > OrientationMaxAngleRad;
        }

        private static double BoxAreaEstimate(GrayRefinedDefectRegion r)
        {
            return Math.Max(1.0, (double)(r.Col2 - r.Col1 + 1) * (r.Row2 - r.Row1 + 1));
        }

        private static bool BoxContains(GrayRefinedDefectRegion large, GrayRefinedDefectRegion small)
        {
            return large.Col1 <= small.Col1 && large.Col2 >= small.Col2
                && large.Row1 <= small.Row1 && large.Row2 >= small.Row2;
        }

        /// <summary>由掩码行游程像素二阶矩计算无向主轴角（弧度）与各向异性置信度；掩码过小返回 false。</summary>
        private static bool TryMaskOrientation(MaskRun[] runs, out double angle, out double anisotropy)
        {
            angle = 0;
            anisotropy = 0;
            if (runs == null || runs.Length == 0) return false;
            double sx = 0, sy = 0, sxx = 0, syy = 0, sxy = 0;
            long count = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                if (run.Col2 < run.Col1) continue;
                int c1 = run.Col1;
                int c2 = run.Col2;
                long n = c2 - c1 + 1L;
                double sumX = (c1 + c2) * n * 0.5;
                double y = run.Row;
                sx += sumX;
                sy += y * n;
                sxx += SumSquares(c1, c2);
                syy += y * y * n;
                sxy += y * sumX;
                count += n;
            }
            if (count < OrientationMinPixels) return false;
            double inv = 1.0 / count;
            double mx = sx * inv;
            double my = sy * inv;
            double cxx = sxx * inv - mx * mx;
            double cyy = syy * inv - my * my;
            double cxy = sxy * inv - mx * my;
            double trace = cxx + cyy;
            if (trace <= 1e-12) return false;
            double diff = cxx - cyy;
            double root = Math.Sqrt(diff * diff + 4.0 * cxy * cxy);
            double l1 = 0.5 * (trace + root);
            double l2 = 0.5 * (trace - root);
            anisotropy = l1 > 1e-12 ? Math.Max(0.0, (l1 - l2) / (l1 + l2)) : 0;
            angle = 0.5 * Math.Atan2(2.0 * cxy, diff);
            return true;
        }

        private static double SumSquares(int from, int to)
        {
            return (double)(SumSquaresUpTo(to) - SumSquaresUpTo(from - 1));
        }

        private static long SumSquaresUpTo(int value)
        {
            if (value <= 0) return 0;
            long n = value;
            return n * (n + 1) * (2 * n + 1) / 6;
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

        internal static void BoxBlur3(float[] src, float[] dst, float[] bufA, float[] bufB,
            int w, int h, int size)
        {
            if (size <= 1)
            {
                Array.Copy(src, dst, src.Length);
                return;
            }
            if (GrayAnomalyEnhancer.TryBoxBlur3Exact(src, dst, bufA, bufB, w, h, size))
                return;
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
