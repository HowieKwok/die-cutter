using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>三维山丘检测后的离线式补充判定参数（边缘抑制、竖向条带与弱斑匹配滤波）。</summary>
    public sealed class GrayDefectRefineOptions
    {
        /// <summary>弱斑匹配滤波峰值阈值（归一化 0.01~1，默认 0.15，1=关闭；内部映射为工作尺度响应阈值并按 ROI 灰度/73 缩放）。</summary>
        public double WeakSpotPeakThreshold { get; set; } = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold;
        /// <summary>当前山丘标准阈值（用于候选评分时筛选主丘高度，默认 0.5）。</summary>
        public double HillStandardThreshold { get; set; } = GrayHillDetectionParams.ObviousnessReferenceThreshold;
        /// <summary>ROI 典型灰度，用于缩放灰度阈值。</summary>
        public double RoiBrightnessGray { get; set; } = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
        /// <summary>绝对幅值保护：候选相对 ROI 主体亮度（P75）的最小绝对灰度差（工作尺度灰度级），低于该值视为暗区噪声剔除；0 表示关闭。</summary>
        public double AbsoluteAmplitudeThreshold { get; set; } = 4.0;
        /// <summary>平坦 ROI 判定：ROI 工作灰度 P95-P5 低于该值视为没有有效灰度带（如纯黑 ROI），直接不输出候选；0 表示关闭。</summary>
        public double FlatRoiDynamicRangeThreshold { get; set; } = 6.0;
        /// <summary>暗区 ROI 判定：ROI 工作灰度主体亮度（P75）低于该值视为没有有效灰度带（如纯黑 ROI），不输出候选；0 表示关闭。</summary>
        public double DarkRoiBrightnessThreshold { get; set; } = 15.0;
        /// <summary>弱斑滞回低阈值相对峰值阈值上限（0.1~0.95，默认 0.5），用于弱斑响应场高阈值种子/低阈值生长。</summary>
        public double WeakHysteresisLowRatio { get; set; } = 0.5;
        /// <summary>溢出黑区告警：ROI 贴边暗条带宽度占对应 ROI 边长超过该比例时，补充输出暗缺陷提示 ROI 超出灰度带；0 表示关闭。</summary>
        public double OverflowDarkMinRatio { get; set; } = 0.013;
        /// <summary>溢出黑区告警：低于 ROI 主体亮度（P75）该灰度级数的像素视为暗区像素。</summary>
        public double OverflowDarkGrayDrop { get; set; } = 30.0;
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
    }

    /// <summary>优化后候选来源，用于区分山丘与各类补充候选。</summary>
    public enum GrayRefinedRegionSource
    {
        Hill = 0,
        WeakBlob = 1,
        VerticalSliver = 2,
        OverflowDark = 3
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
    }

    /// <summary>
    /// 山丘检测后处理（纯算法，不依赖 HALCON）：
    /// 1) 左右最外列网格候选按边缘残差筛选，抑制自然边缘起伏与贴边大面积低对比折边阴影；
    /// 2) 列中值剖面偏差恢复贴左右边缘/近边竖向漏箔条带；
    /// 3) 箱式高斯差分匹配滤波补充面内低对比弱暗斑/弱亮斑，峰值阈值由 WeakSpotPeakThreshold 独立控制（归一化 1=关闭）。
    /// </summary>
    public static class GrayDefectRefiner
    {
        private const double EdgeSliverDevThreshold = 15.0;
        private const double EdgeOuterMinResidual = 19.5;
        private const double EdgeOuterMaxResidual = 30.0;
        private const double EdgeShadowMaxResidual = 22.0;
        // 重叠补充候选与已有区域灰度残差均值差阈值（工作尺度灰度级），超过才视为不同缺陷保留
        internal const double GrayOverlapMaxDiff = 8.0;

        private static readonly double[] BlobScales = { 3.0, 6.5, 9.0, 12.0 };
        private const double BlobComponentThreshold = 0.5;
        private const double BlobPeakThreshold = 0.75;
        private const int BlobInteriorLeft = 15;
        private const int BlobInteriorRight = 15;
        private const int BlobInteriorTop = 3;
        private const int BlobInteriorBottom = 3;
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
            public bool[] Visited;
            public int[] Queue;
            public float[][] BlurOutput;
            public float[][] BlurBufA;
            public float[][] BlurBufB;
            public byte[] ValidBytes;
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
                s.Visited = new bool[n];
                s.Queue = new int[n];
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

            double brightness = GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(
                options == null ? GrayAnomalyEnhancer.DefaultRoiBrightnessGray : options.RoiBrightnessGray);
            double b = brightness / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            double weakPeakThreshold = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                options == null ? GrayHillDetectionParams.DefaultWeakSpotPeakThreshold : options.WeakSpotPeakThreshold,
                GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            double weakLowRatio = options == null ? 0.5 : options.WeakHysteresisLowRatio;
            double hillStandardThreshold = GrayHillDetectionParams.NormalizeThreshold(
                options == null ? GrayHillDetectionParams.ObviousnessReferenceThreshold : options.HillStandardThreshold,
                GrayHillDetectionParams.ObviousnessReferenceThreshold);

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
                b, weakPeakThreshold, weakLowRatio, hillStandardThreshold, scratch);
        }

        /// <summary>收集通过边缘/折边阴影过滤的山丘候选并计算分数。</summary>
        private static void CollectHillRegions(GraySurfaceData data, GrayHillDefectResult hill, float[,] heights,
            int gridW, int gridH, int srcW, int srcH, int originRow, int originCol,
            float[] work, bool[] workValid, int workW, int workH, float[] colProfile, double b,
            double hillStandardThreshold, List<GrayRefinedDefectRegion> result)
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

            // 山丘候选评分：提取主丘（prominence 过滤）后取最强主丘原始响应映射为分数
            for (int i = 0; i < result.Count; i++)
            {
                GrayRefinedDefectRegion hr = result[i];
                if (hr != null && hr.Source == GrayRefinedRegionSource.Hill)
                    hr.Score = ComputeHillScore(data, hill, heights, hr, hillStandardThreshold);
            }
        }

        /// <summary>统一实例管线：四路证据产出提案，统一绝对幅值过滤后进入单一合并/输出去重入口。</summary>
        private static List<GrayRefinedDefectRegion> RefineUnified(
            GraySurfaceData data, GrayHillDefectResult hill, GrayDefectRefineOptions options,
            float[] work, bool[] workValid, float[] colProfile, int srcW, int srcH, int workW, int workH,
            int originRow, int originCol, int gridW, int gridH, float[,] heights,
            double b, double weakPeakThreshold, double weakLowRatio, double hillStandardThreshold, Scratch scratch)
        {
            List<DefectProposal> proposals = new List<DefectProposal>();
            List<GrayRefinedDefectRegion> hillRegions = new List<GrayRefinedDefectRegion>();
            CollectHillRegions(data, hill, heights, gridW, gridH, srcW, srcH, originRow, originCol,
                work, workValid, workW, workH, colProfile, b, hillStandardThreshold, hillRegions);
            foreach (GrayRefinedDefectRegion hr in hillRegions)
            {
                if (hr == null) continue;
                MaskRun[] runs = BuildHillMaskRuns(hill, hr.HillLabel, gridW, gridH, workW, workH, srcW, srcH);
                proposals.Add(CreateProposal(hr, hr.HillLabel, runs, proposals.Count));
            }

            AddVerticalSliverRegions(work, workW, workH, colProfile, srcW, srcH, originRow, originCol, b, proposals);
            if (!GrayHillDetectionParams.IsWeakSpotDisabled(weakPeakThreshold))
            {
                double weakResponseThreshold = GrayHillDetectionParams.MapWeakSpotResponseThreshold(weakPeakThreshold, b);
                AddBlobRegions(work, workValid, workW, workH, colProfile, srcW, srcH,
                    originRow, originCol, b, weakResponseThreshold, weakLowRatio, scratch, proposals);
            }
            FilterProposalsByAbsoluteAmplitude(proposals, work, workValid, workW, workH, srcW, srcH,
                originRow, originCol, options, scratch);
            return DefectInstanceConsolidator.Consolidate(proposals, options,
                work, workValid, workW, workH, colProfile, srcW, srcH, originRow, originCol);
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

        /// <summary>将山丘网格标签映射到工作分辨率并生成行游程掩码。</summary>
        private static MaskRun[] BuildHillMaskRuns(GrayHillDefectResult hill, int label,
            int gridW, int gridH, int workW, int workH, int srcW, int srcH)
        {
            if (hill == null || hill.Labels == null || label <= 0 || gridW <= 0 || gridH <= 0
                || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0)
                return new MaskRun[0];
            bool[] mask = new bool[workW * workH];
            int maxR = Math.Min(gridH, hill.Labels.GetLength(0));
            int maxC = Math.Min(gridW, hill.Labels.GetLength(1));
            for (int gy = 0; gy < maxR; gy++)
            {
                if (hill.Labels.GetLength(0) <= gy) continue;
                int localR1 = (int)((long)gy * srcH / gridH);
                int localR2 = (int)((long)(gy + 1) * srcH / gridH) - 1;
                if (localR2 < localR1) localR2 = localR1;
                if (localR2 >= srcH) localR2 = srcH - 1;
                int fr0 = Math.Max(0, Math.Min(workH - 1, (int)((long)localR1 * workH / srcH)));
                int fr1 = Math.Max(fr0, Math.Min(workH - 1, (int)((long)(localR2 + 1) * workH / srcH) - 1));
                for (int gx = 0; gx < maxC; gx++)
                {
                    if (hill.Labels[gy, gx] != label) continue;
                    int localC1 = (int)((long)gx * srcW / gridW);
                    int localC2 = (int)((long)(gx + 1) * srcW / gridW) - 1;
                    if (localC2 < localC1) localC2 = localC1;
                    if (localC2 >= srcW) localC2 = srcW - 1;
                    int fc0 = Math.Max(0, Math.Min(workW - 1, (int)((long)localC1 * workW / srcW)));
                    int fc1 = Math.Max(fc0, Math.Min(workW - 1, (int)((long)(localC2 + 1) * workW / srcW) - 1));
                    for (int y = fr0; y <= fr1; y++)
                    {
                        int off = y * workW;
                        for (int x = fc0; x <= fc1; x++) mask[off + x] = true;
                    }
                }
            }
            return BuildRunsFromMask(mask, workW, workH);
        }

        private static MaskRun[] BuildRunsFromMask(bool[] mask, int workW, int workH)
        {
            List<MaskRun> runs = new List<MaskRun>();
            for (int y = 0; y < workH; y++)
            {
                int off = y * workW;
                int x = 0;
                while (x < workW)
                {
                    if (!mask[off + x]) { x++; continue; }
                    int start = x;
                    while (x < workW && mask[off + x]) x++;
                    runs.Add(new MaskRun { Row = y, Col1 = start, Col2 = x - 1 });
                }
            }
            return runs.ToArray();
        }

        private static Dictionary<int, MaskRun[]> BuildWeakRunsByRoot(int[] labels, int workW, int workH,
            bool[] accepted, int[] parent, int regionTotal)
        {
            Dictionary<int, List<MaskRun>> lists = new Dictionary<int, List<MaskRun>>();
            if (labels == null) return new Dictionary<int, MaskRun[]>();
            for (int y = 0; y < workH; y++)
            {
                int off = y * workW;
                int x = 0;
                while (x < workW)
                {
                    int id = labels[off + x];
                    int root = RootOfAccepted(id, accepted, parent, regionTotal);
                    if (root < 0) { x++; continue; }
                    int start = x;
                    x++;
                    while (x < workW && RootOfAccepted(labels[off + x], accepted, parent, regionTotal) == root) x++;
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

        private static bool IsDarkWorkColumn(float[] work, bool[] workValid, int workW, int workH, int x, float darkLimit)
        {
            int dark = 0;
            int valid = 0;
            for (int y = 0; y < workH; y++)
            {
                int idx = y * workW + x;
                if (!workValid[idx]) continue;
                valid++;
                if (work[idx] < darkLimit) dark++;
            }
            return valid > 0 && dark * 2 >= valid;
        }

        private static bool IsDarkWorkRow(float[] work, bool[] workValid, int workW, int workH, int y, float darkLimit)
        {
            int dark = 0;
            int valid = 0;
            int offset = y * workW;
            for (int x = 0; x < workW; x++)
            {
                int idx = offset + x;
                if (!workValid[idx]) continue;
                valid++;
                if (work[idx] < darkLimit) dark++;
            }
            return valid > 0 && dark * 2 >= valid;
        }

        private static GrayRefinedDefectRegion BuildOverflowDarkRegion(
            float[] work, bool[] workValid, int workW, int workH,
            int srcW, int srcH, int originRow, int originCol, int wx0, int wx1, int wy0, int wy1, int cells,
            float referenceBrightness, double dropThreshold)
        {
            double dropSum = 0;
            int darkCount = 0;
            double darkLimit = referenceBrightness - dropThreshold;
            if (work != null && workValid != null)
            {
                for (int y = wy0; y <= wy1; y++)
                {
                    int off = y * workW;
                    for (int x = wx0; x <= wx1; x++)
                    {
                        int idx = off + x;
                        if (!workValid[idx] || work[idx] >= darkLimit) continue;
                        dropSum += referenceBrightness - work[idx];
                        darkCount++;
                    }
                }
            }
            double dropRatio = dropThreshold > 1e-6 && darkCount > 0
                ? (dropSum / darkCount) / dropThreshold : 1.0;
            double overflowScore = GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(dropRatio);
            int localC1 = (int)((long)wx0 * srcW / workW);
            int localC2 = (int)((long)(wx1 + 1) * srcW / workW) - 1;
            if (localC2 < localC1) localC2 = localC1;
            if (localC2 >= srcW) localC2 = srcW - 1;
            int localR1 = (int)((long)wy0 * srcH / workH);
            int localR2 = (int)((long)(wy1 + 1) * srcH / workH) - 1;
            if (localR2 < localR1) localR2 = localR1;
            if (localR2 >= srcH) localR2 = srcH - 1;
            int col1 = originCol + localC1;
            int col2 = originCol + localC2;
            int row1 = originRow + localR1;
            int row2 = originRow + localR2;
            return new GrayRefinedDefectRegion
            {
                HillLabel = 0,
                Source = GrayRefinedRegionSource.OverflowDark,
                HillCells = Math.Max(1, cells),
                Row1 = row1,
                Row2 = row2,
                Col1 = col1,
                Col2 = col2,
                PeakRow = row1 + (row2 - row1) / 2,
                PeakCol = col1 + (col2 - col1) / 2,
                PeakHeight = 1.0,
                SignedPeak = -1.0,
                IsLight = false,
                Score = overflowScore
            };
        }

        private static void AppendOverflowDarkProposals(List<DefectProposal> proposals, float[] work,
            bool[] workValid, int workW, int workH, int srcW, int srcH, int originRow, int originCol,
            float referenceBrightness, GrayDefectRefineOptions options)
        {
            double ratio = options.OverflowDarkMinRatio;
            double drop = options.OverflowDarkGrayDrop;
            if (ratio <= 0 || work == null || workValid == null || workW <= 0 || workH <= 0) return;
            if (drop <= 0) drop = 30.0;
            double darkLimit = referenceBrightness - drop;
            if (darkLimit <= 0) return;
            int minCols = Math.Max(4, (int)Math.Ceiling(workW * ratio));
            int minRows = Math.Max(4, (int)Math.Ceiling(workH * ratio));

            int count = 0;
            while (count < workW && IsDarkWorkColumn(work, workValid, workW, workH, count, (float)darkLimit)) count++;
            if (count >= minCols)
                AddOverflowDarkProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    0, count - 1, 0, workH - 1, count, referenceBrightness, drop);
            count = 0;
            while (count < workW && IsDarkWorkColumn(work, workValid, workW, workH, workW - 1 - count, (float)darkLimit)) count++;
            if (count >= minCols)
                AddOverflowDarkProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    workW - count, workW - 1, 0, workH - 1, count, referenceBrightness, drop);
            count = 0;
            while (count < workH && IsDarkWorkRow(work, workValid, workW, workH, count, (float)darkLimit)) count++;
            if (count >= minRows)
                AddOverflowDarkProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    0, workW - 1, 0, count - 1, count, referenceBrightness, drop);
            count = 0;
            while (count < workH && IsDarkWorkRow(work, workValid, workW, workH, workH - 1 - count, (float)darkLimit)) count++;
            if (count >= minRows)
                AddOverflowDarkProposal(proposals, work, workValid, workW, workH, srcW, srcH, originRow, originCol,
                    0, workW - 1, workH - count, workH - 1, count, referenceBrightness, drop);
        }

        private static void AddOverflowDarkProposal(List<DefectProposal> proposals,
            float[] work, bool[] workValid, int workW, int workH,
            int srcW, int srcH, int originRow, int originCol, int wx0, int wx1, int wy0, int wy1, int cells,
            float referenceBrightness, double dropThreshold)
        {
            GrayRefinedDefectRegion nr = BuildOverflowDarkRegion(work, workValid, workW, workH,
                srcW, srcH, originRow, originCol, wx0, wx1, wy0, wy1, cells, referenceBrightness, dropThreshold);
            MaskRun[] runs = DefectInstanceConsolidator.BuildRectRuns(wy0, wy1, wx0, wx1);
            proposals.Add(CreateProposal(nr, 0, runs, proposals.Count));
        }

        /// <summary>对提案执行 ROI 暗区/平坦/绝对幅值过滤，并补充溢出黑区提案。</summary>
        private static void FilterProposalsByAbsoluteAmplitude(List<DefectProposal> proposals,
            float[] work, bool[] workValid, int workW, int workH, int srcW, int srcH,
            int originRow, int originCol, GrayDefectRefineOptions options, Scratch scratch)
        {
            if (proposals == null || options == null) return;
            double absThreshold = options.AbsoluteAmplitudeThreshold;
            double flatRangeThreshold = options.FlatRoiDynamicRangeThreshold;
            double overflowRatio = options.OverflowDarkMinRatio;
            if (absThreshold <= 0 && flatRangeThreshold <= 0 && overflowRatio <= 0) return;
            if (work == null || workValid == null || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0) return;
            int workCount = workW * workH;
            if (work.Length < workCount || workValid.Length < workCount) return;

            float[] samples = scratch.Samples;
            int sampleCount = 0;
            for (int i = 0; i < workCount; i++)
                if (workValid[i]) samples[sampleCount++] = work[i];
            if (sampleCount == 0)
            {
                proposals.Clear();
                return;
            }
            float p5 = OrderStatistic(samples, sampleCount, 0.05);
            float p75 = OrderStatistic(samples, sampleCount, 0.75);
            float p95 = OrderStatistic(samples, sampleCount, 0.95);
            double darkThreshold = options.DarkRoiBrightnessThreshold;
            if (darkThreshold > 0 && p75 < darkThreshold)
            {
                proposals.Clear();
                return;
            }
            if (flatRangeThreshold > 0 && p95 - p5 < flatRangeThreshold)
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
            if (overflowRatio > 0)
                AppendOverflowDarkProposals(proposals, work, workValid, workW, workH, srcW, srcH,
                    originRow, originCol, p75, options);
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

        /// <summary>取数组前 count 个元素中 q 分位的顺序统计值（原地部分划分，结果与先排序取同一下标一致）。</summary>
        private static float OrderStatistic(float[] data, int count, double q)
        {
            if (data == null || count <= 0) return 0f;
            int index = (int)Math.Round((count - 1) * q);
            if (index < 0) index = 0;
            if (index >= count) index = count - 1;
            return SelectKthRange(data, 0, count - 1, index);
        }

        /// <summary>Hoare 快速选择：使 data[k] 为 [left,right] 区间第 k 小值，返回该值。</summary>
        private static float SelectKthRange(float[] data, int left, int right, int k)
        {
            while (left < right)
            {
                float pivot = data[(left + right) >> 1];
                int i = left, j = right;
                while (i <= j)
                {
                    while (data[i] < pivot) i++;
                    while (data[j] > pivot) j--;
                    if (i <= j)
                    {
                        float tmp = data[i];
                        data[i] = data[j];
                        data[j] = tmp;
                        i++;
                        j--;
                    }
                }
                if (k <= j) right = j;
                else if (k >= i) left = i;
                else break;
            }
            return data[k];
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

        private static void AddVerticalSliverRegions(float[] work,
            int workW, int workH, float[] colProfile, int srcW, int srcH, int originRow, int originCol, double b,
            List<DefectProposal> proposals)
        {
            double[] dev = new double[workW];
            double[] zVert = new double[workW];
            float[] window = new float[21];
            for (int x = 0; x < workW; x++)
            {
                for (int k = -10; k <= 10; k++) window[k + 10] = colProfile[ReflectIndex(x + k, workW)];
                Array.Sort(window);
                double trend = window[10];
                double d = colProfile[x] - trend;
                dev[x] = d;
                double ad = Math.Abs(d);
                bool boundaryCol = x < 3 || x >= workW - 5;
                double dead = (boundaryCol ? 10.0 : 2.5) * b;
                double scale = (boundaryCol ? 1.0 : 0.25) * b;
                if (ad > dead)
                {
                    double z = (ad - dead) / scale;
                    zVert[x] = d >= 0 ? z : -z;
                }
            }
            double devThresh = EdgeSliverDevThreshold * b;
            int xCur = 0;
            while (xCur < workW)
            {
                if (Math.Abs(dev[xCur]) < devThresh) { xCur++; continue; }
                int start = xCur;
                int end = xCur;
                int gap = 0;
                int probe = xCur + 1;
                while (probe < workW)
                {
                    if (Math.Abs(dev[probe]) >= devThresh)
                    {
                        end = probe;
                        gap = 0;
                    }
                    else
                    {
                        gap++;
                        if (gap > 2) break;
                    }
                    probe++;
                }
                int localC1 = (int)((long)start * srcW / workW);
                int localC2 = (int)((long)(end + 1) * srcW / workW) - 1;
                if (localC2 < localC1) localC2 = localC1;
                if (localC2 >= srcW) localC2 = srcW - 1;
                int col1 = originCol + localC1;
                int col2 = originCol + localC2;

                int bestX = start;
                double bestAbs = 0;
                double maxAbsDev = 0;
                for (int x = start; x <= end; x++)
                {
                    double a = Math.Abs(zVert[x]);
                    if (a > bestAbs) { bestAbs = a; bestX = x; }
                    double ad = Math.Abs(dev[x]);
                    if (ad > maxAbsDev) maxAbsDev = ad;
                }
                double sliverRatio = devThresh > 1e-6 ? maxAbsDev / devThresh : 1.0;
                double sliverScore = GrayHillDetectionParams.MapSupplementStrengthToObviousnessScore(sliverRatio);
                if (bestAbs > 0)
                {
                    double peakH = Math.Min(1.0, bestAbs / GrayAnomalyEnhancer.ZRef);
                    double signed = zVert[bestX] >= 0 ? peakH : -peakH;
                    GrayRefinedDefectRegion nr = new GrayRefinedDefectRegion
                    {
                        HillLabel = 0,
                        Source = GrayRefinedRegionSource.VerticalSliver,
                        HillCells = Math.Max(1, end - start + 1),
                        Row1 = originRow,
                        Row2 = originRow + srcH - 1,
                        Col1 = col1,
                        Col2 = col2,
                        PeakRow = originRow + srcH / 2,
                        PeakCol = (col1 + col2) / 2,
                        PeakHeight = peakH,
                        SignedPeak = signed,
                        IsLight = signed >= 0,
                        Score = sliverScore
                    };
                    MaskRun[] runs = DefectInstanceConsolidator.BuildRectRuns(0, workH - 1, start, end);
                    proposals.Add(CreateProposal(nr, 0, runs, proposals.Count));
                }
                xCur = probe;
            }
        }

        private const double HillScoreMinProminence = 0.05;

        /// <summary>
        /// 山丘候选分数：在候选区 DetectHeights 上按极性提取局部极大，用并查集计算 prominence，
        /// 主丘峰位置取未饱和原始响应 z（DetectRawSnr），取最强主丘原始响应经渐近曲线映射为分数。
        /// </summary>
        private static double ComputeHillScore(GraySurfaceData data, GrayHillDefectResult hill,
            float[,] heights, GrayRefinedDefectRegion region, double hillThreshold)
        {
            double fallbackRaw = HeightToRawResponse(region == null ? 0 : region.PeakHeight);
            double fallback = GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(fallbackRaw);
            if (data == null || hill == null || hill.Labels == null || heights == null
                || region == null || region.HillLabel <= 0)
                return fallback;
            float[,] rawSnr = data.DetectRawSnr;
            int gw = Math.Min(data.GridWidth, hill.Labels.GetLength(1));
            int gh = Math.Min(data.GridHeight, hill.Labels.GetLength(0));
            if (gw <= 0 || gh <= 0 || heights.GetLength(0) < gh || heights.GetLength(1) < gw)
                return fallback;
            int label = region.HillLabel;
            int sign = region.IsLight ? 1 : -1;
            int gridCount = gw * gh;
            int[] localOf = new int[gridCount];
            for (int i = 0; i < gridCount; i++) localOf[i] = -1;
            List<int> flatCells = new List<int>(64);
            List<double> cellVals = new List<double>(64);
            List<double> cellRaws = new List<double>(64);
            for (int gr = 0; gr < gh; gr++)
            {
                int row = gr * gw;
                for (int gc = 0; gc < gw; gc++)
                {
                    if (hill.Labels[gr, gc] != label) continue;
                    float hv = heights[gr, gc];
                    if (float.IsNaN(hv) || float.IsInfinity(hv)) continue;
                    double v = sign * (double)hv;
                    if (v <= 0) continue;
                    double raw = 0;
                    if (rawSnr != null && gr < rawSnr.GetLength(0) && gc < rawSnr.GetLength(1))
                        raw = Math.Abs((double)rawSnr[gr, gc]);
                    if (double.IsNaN(raw) || double.IsInfinity(raw) || raw <= 0)
                        raw = HeightToRawResponse(v);
                    int flat = row + gc;
                    localOf[flat] = flatCells.Count;
                    flatCells.Add(flat);
                    cellVals.Add(v);
                    cellRaws.Add(raw);
                }
            }
            int m = flatCells.Count;
            if (m <= 0) return fallback;
            double[] val = cellVals.ToArray();
            double[] rawVal = cellRaws.ToArray();
            int[] order = new int[m];
            for (int i = 0; i < m; i++) order[i] = i;
            Array.Sort(order, (a, b) => val[b].CompareTo(val[a]));
            int[] parent = new int[m];
            double[] compPeak = new double[m];
            double[] compRaw = new double[m];
            for (int i = 0; i < m; i++) parent[i] = -1;
            List<double> peakHeights = new List<double>();
            List<double> peakProminences = new List<double>();
            List<double> peakRaws = new List<double>();
            int[] dr = { -1, -1, -1, 0, 0, 1, 1, 1 };
            int[] dc = { -1, 0, 1, -1, 1, -1, 0, 1 };
            for (int oi = 0; oi < m; oi++)
            {
                int idx = order[oi];
                parent[idx] = idx;
                compPeak[idx] = val[idx];
                compRaw[idx] = rawVal[idx];
                int flat = flatCells[idx];
                int gr = flat / gw;
                int gc = flat - gr * gw;
                double level = val[idx];
                for (int k = 0; k < 8; k++)
                {
                    int nr = gr + dr[k], nc = gc + dc[k];
                    if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                    int nlocal = localOf[nr * gw + nc];
                    if (nlocal < 0 || parent[nlocal] < 0) continue;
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
            double minHeight = Math.Max(0.0, hillThreshold) - 1e-9;
            for (int i = 0; i < peakHeights.Count; i++)
            {
                if (peakHeights[i] < minHeight || peakProminences[i] < HillScoreMinProminence) continue;
                if (!hasMain || peakRaws[i] > maxRaw) maxRaw = peakRaws[i];
                hasMain = true;
            }
            if (!hasMain) maxRaw = fallbackRaw;
            return GrayHillDetectionParams.MapHillRawResponseToObviousnessScore(maxRaw);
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
            double b, double peakThreshold, double weakLowRatio, Scratch scratch,
            List<DefectProposal> proposals)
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
            double lowThreshold = HysteresisRegionExtractor.EstimateLowThreshold(
                resp, workValid, workW, workH, xMin, xMax, yMin, yMax, peakThreshold, lowRatio);
            HysteresisExtractResult extracted = HysteresisRegionExtractor.Extract(
                resp, peakSign, workValid, workW, workH, xMin, xMax, yMin, yMax,
                peakThreshold, lowThreshold, true);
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

            // 紧挨暗亮成对合并：仅标签掩膜直接 8 邻接的异极性区域成对合并，不跨第三个区域
            int[] parent = new int[regionTotal];
            for (int i = 0; i < regionTotal; i++) parent[i] = i;
            bool[] mixed = new bool[regionTotal];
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
            HashSet<long> adjacentPairs = new HashSet<long>();
            int[] labels = extracted.Labels;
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

            Dictionary<int, MaskRun[]> weakRunsByRoot = BuildWeakRunsByRoot(labels, workW, workH, accepted, parent, regionTotal);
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
                    Score = GrayHillDetectionParams.MapWeakPeakResponseToObviousnessScore(peak, b)
                };
                MaskRun[] runs;
                if (weakRunsByRoot == null || !weakRunsByRoot.TryGetValue(i, out runs)
                    || runs == null || runs.Length == 0)
                {
                    runs = DefectInstanceConsolidator.BuildRectRuns(minY, maxY, minX, maxX);
                }
                proposals.Add(CreateProposal(nr, 0, runs, proposals.Count));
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

        private static void BoxBlur3(float[] src, float[] dst, float[] bufA, float[] bufB,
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
            for (int y = 0; y < h; y++)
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
        }

        private static void BoxVertical(float[] src, float[] dst, int w, int h, int size)
        {
            int half = size / 2;
            int addOffset = size - half;
            double inv = 1.0 / size;
            for (int x = 0; x < w; x++)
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
}
