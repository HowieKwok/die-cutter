using System;
using Plugin.FastDefectCoat.Core.Detection;
using System.Collections.Generic;
using System.Threading;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 离线原型：复制自插件 GrayHillDefectAnalyzer，仅把同极性桥接从“整连通分量完全图”
    /// 改为“同一连通分量内有限网格邻域”。仅测试工程使用，不参与插件生产构建。
    /// </summary>
    internal static class OfflineBridgeAnalyzer
{
        /// <summary>离线抑制正光晕：正极性块自身掩码内平均残差下限（工作灰度级，&lt;=0 不约束）。</summary>
        public static double LightMinMeanResidual = 0.0;
        /// <summary>离线抑制正光晕：正极性块自身掩码内最大残差下限（工作灰度级，&lt;=0 不约束）。</summary>
        public static double LightMinPeakResidual = 0.0;
        /// <summary>离线抑制正光晕：仅抑制网格邻域内存在暗块的弱正块（&lt;=0 不要求邻接暗块）。</summary>
        public static int LightSuppressNearDarkRadius = 0;
        /// <summary>离线鞍部显著性约束：同极性合并要求两峰相对鞍部的 prominence（高度单位）不超过该值；&lt;=0 不约束。</summary>
        public static double SaddleProminenceThreshold = 0.0;
        /// <summary>最近一次合并中由鞍部显著性否决的次数（离线诊断）。</summary>
        public static int SaddleVetoCount = 0;
        /// <summary>离线 h-maxima 语义：低鞍部显著性（prominence &lt;= 阈值）的同极性块强制合并，忽略走向/灰度/嵌套否决。</summary>
        public static bool SaddleForceMergeLow = false;
        /// <summary>离线连通属性滤波：弱正块所在的正极性连通分量至少邻接多少个暗块才允许抑制；&lt;=1 不启用多暗块条件。</summary>
        public static int LightHaloMinDarkNeighbors = 0;
        /// <summary>离线原型：弱正块延迟到 MergeSimilarBlocks 之后删除，保留其对暗块连通分量的桥接作用。</summary>
        public static bool DeferLightSuppression = false;
        private static bool[] tlsDroppedLightSeed;
        /// <summary>离线原型：同极性桥接要求至少一端块各向异性达到该值（0=不约束，用于只桥接条纹型碎片）。</summary>
        public static double BridgeMinAnisotropy = 0.0;
        /// <summary>最近一次合并中由鞍部强制合并的次数（离线诊断）。</summary>
        public static int SaddleForceMergeCount = 0;
        /// <summary>最近一次检测中尚未被抑制的正极性块诊断文本（离线诊断用）。</summary>
        public static string LastLightDiag = "";
        private const int BackgroundSigmaMultiplier = 3;
        private const double MinBackgroundFloor = 1e-4;
        private const double BackgroundCapRatio = 0.85;
        // 形态走向合并置信度与阈值：各向异性不足视为方向不可信，不做方向否决
        private const double OrientationMinAnisotropy = 0.65;
        private const int OrientationMinCells = 3;
        private const double OrientationMaxAngleRad = Math.PI / 3.0;
        // 灰度相似阈值（工作尺度灰度级，列背景残差均值差），超过才否决合并
        private const double GrayMergeMaxDiff = 8.0;

        private static readonly int[] NeighborDr = { -1, -1, -1, 0, 0, 1, 1, 1 };
        private static readonly int[] NeighborDc = { -1, 0, 1, -1, 1, -1, 0, 1 };

        public static GrayHillDefectResult Detect(GraySurfaceData data, GrayHillDefectOptions options,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            return DetectCore(data, options, cancellationToken, null, -1);
        }

        internal static GrayHillDefectResult Detect(GraySurfaceData data, GrayHillDefectOptions options,
            CancellationToken cancellationToken, out GrayHillMergeDiagnostics diagnostics)
        {
            diagnostics = new GrayHillMergeDiagnostics();
            return DetectCore(data, options, cancellationToken, diagnostics, -1);
        }

        /// <summary>离线原型入口：bridgeMaxCellDistance 为同极性桥接允许的最大网格切比雪夫距离（&lt;0 沿用原无限连通分量桥接）。</summary>
        public static GrayHillDefectResult Detect(GraySurfaceData data, GrayHillDefectOptions options,
            CancellationToken cancellationToken, int bridgeMaxCellDistance)
        {
            return DetectCore(data, options, cancellationToken, null, bridgeMaxCellDistance);
        }

        public static GrayHillDefectResult Detect(GraySurfaceData data, GrayHillDefectOptions options,
            CancellationToken cancellationToken, int bridgeMaxCellDistance, out GrayHillMergeDiagnostics diagnostics)
        {
            diagnostics = new GrayHillMergeDiagnostics();
            return DetectCore(data, options, cancellationToken, diagnostics, bridgeMaxCellDistance);
        }

        private static GrayHillDefectResult DetectCore(GraySurfaceData data, GrayHillDefectOptions options,
            CancellationToken cancellationToken, GrayHillMergeDiagnostics diagnostics, int bridgeMaxCellDistance)
        {
            double tstd = NormalizeThreshold(options == null ? 0.5 : options.StandardThreshold, 0.5);
            double fallbackLow = tstd > 0 ? 0.5 * tstd : 0;
            if (data == null)
            {
                GrayHillDefectResult empty = GrayHillDefectResult.Empty(0, 0);
                empty.AdaptiveLowThreshold = fallbackLow;
                return empty;
            }
            int gw = data.GridWidth;
            int gh = data.GridHeight;
            float[,] heights = data.DetectHeights ?? data.Heights;
            if (gw <= 0 || gh <= 0 || heights == null
                || heights.GetLength(0) < gh || heights.GetLength(1) < gw)
            {
                GrayHillDefectResult empty = GrayHillDefectResult.Empty(Math.Max(0, gw), Math.Max(0, gh));
                empty.AdaptiveLowThreshold = fallbackLow;
                return empty;
            }

            long minAreaPx2 = options == null ? 0 : options.MinAreaPx2;
            if (minAreaPx2 < 0) minAreaPx2 = 0;

            int n = gw * gh;
            float[] flatH = new float[n];
            float[] signedH = new float[n];
            bool[] blocked = new bool[n];
            int maskH = data.Masked == null ? 0 : data.Masked.GetLength(0);
            int maskW = data.Masked == null ? 0 : data.Masked.GetLength(1);
            for (int r = 0; r < gh; r++)
            {
                if ((r & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (int c = 0; c < gw; c++)
                {
                    int idx = r * gw + c;
                    bool b = data.Masked != null && r < maskH && c < maskW && data.Masked[r, c];
                    if (!b)
                    {
                        float v = heights[r, c];
                        if (float.IsNaN(v) || float.IsInfinity(v)) b = true;
                        else
                        {
                            signedH[idx] = v;
                            flatH[idx] = (float)Math.Abs(v);
                        }
                    }
                    blocked[idx] = b;
                }
            }

            double sigmaMultiplier = options == null ? BackgroundSigmaMultiplier : options.BackgroundSigmaMultiplier;
            double grayMergeMaxDiff = options == null ? GrayMergeMaxDiff : options.GrayMergeMaxDiff;
            double low = EstimateBackgroundLow(flatH, blocked, tstd, sigmaMultiplier, cancellationToken);
            sbyte[] blockPolarity;
            int[] labelsFlat;
            if (data.StructureGrid != null)
            {
                // 方向无关结构证据可用：按结构类型/方向/真实灰度落差产生种子与生长
                labelsFlat = GrayStructureRegionAnalyzer.Detect(data, signedH, blocked, gw, gh, low, tstd,
                    cancellationToken, diagnostics, options);
                int maxSeedLabel = 0;
                for (int i = 0; i < labelsFlat.Length; i++)
                    if (labelsFlat[i] > maxSeedLabel) maxSeedLabel = labelsFlat[i];
                blockPolarity = new sbyte[maxSeedLabel + 1];
                for (int i = 0; i < labelsFlat.Length; i++)
                {
                    int label = labelsFlat[i];
                    if (label <= 0 || blockPolarity[label] != 0) continue;
                    blockPolarity[label] = signedH[i] >= 0 ? (sbyte)1 : (sbyte)-1;
                }
                int[] origSeedLabels = null;
                if (LightMinMeanResidual > 0 || LightMinPeakResidual > 0)
                {
                    if (DeferLightSuppression) origSeedLabels = (int[])labelsFlat.Clone();
                    SuppressWeakLightBlocks(data, labelsFlat, blockPolarity, gw, gh, maxSeedLabel);
                }
                MergeSimilarBlocks(data, labelsFlat, blockPolarity, gw, gh, cancellationToken, diagnostics, false,
                    grayMergeMaxDiff, bridgeMaxCellDistance, signedH, blocked);
                if (origSeedLabels != null && tlsDroppedLightSeed != null)
                    DropDeferredLightLabels(labelsFlat, origSeedLabels, tlsDroppedLightSeed, maxSeedLabel);
            }
            else
            {
                labelsFlat = BuildSeedBlocks(signedH, blocked, gw, gh, low, tstd, cancellationToken,
                    out blockPolarity);
                MergeSimilarBlocks(data, labelsFlat, blockPolarity, gw, gh, cancellationToken, diagnostics, true,
                    grayMergeMaxDiff, bridgeMaxCellDistance, signedH, blocked);
            }
            GrayHillDefectResult result = BuildResult(data, flatH, labelsFlat, gw, gh, minAreaPx2, cancellationToken);
            result.AdaptiveLowThreshold = low;
            return result;
        }

        /// <summary>
        /// 按极性取地形，在高出标准阈值的局部极大平台处放种子，按高度优先泛洪划分分块；
        /// 泛洪允许吞并跨符号的低幅值尾部格，保证旧实现中“峰 &gt; 标准阈值分量”的全部活动格仍被覆盖（不丢检测）；
        /// 无种子的分量保持 0，不产生候选（与旧实现“分量峰 &gt; 标准阈值才输出”一致）。
        /// </summary>
        private static int[] BuildSeedBlocks(float[] signedH, bool[] blocked, int gw, int gh,
            double low, double tstd, CancellationToken cancellationToken, out sbyte[] blockPolarity)
        {
            int n = gw * gh;
            int[] labels = new int[n];
            sbyte[] seedPolarity = new sbyte[n + 1];
            blockPolarity = seedPolarity;
            sbyte[] polarity = new sbyte[n];
            float[] elev = new float[n];
            for (int i = 0; i < n; i++)
            {
                if (blocked[i]) continue;
                float h = signedH[i];
                if (h > low)
                {
                    polarity[i] = 1;
                    elev[i] = h;
                }
                else if (h < -low)
                {
                    polarity[i] = -1;
                    elev[i] = -h;
                }
            }

            // 局部极大平台判定：同极性活动邻居中不存在更高高度
            bool[] isMaxCell = new bool[n];
            for (int r = 0; r < gh; r++)
            {
                if ((r & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (int c = 0; c < gw; c++)
                {
                    int idx = r * gw + c;
                    if (polarity[idx] == 0) continue;
                    bool isMax = true;
                    float e = elev[idx];
                    for (int k = 0; k < 8; k++)
                    {
                        int nr = r + NeighborDr[k];
                        int nc = c + NeighborDc[k];
                        if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                        if (NeighborDr[k] != 0 && NeighborDc[k] != 0
                            && IsDiagonalBlocked(blocked, gw, r, c, nr, nc)) continue;
                        int nidx = nr * gw + nc;
                        if (polarity[nidx] != polarity[idx]) continue;
                        if (elev[nidx] > e)
                        {
                            isMax = false;
                            break;
                        }
                    }
                    isMaxCell[idx] = isMax;
                }
            }

            // 等高极大平台合并为一个种子；高度未超过标准阈值的平台不作为种子
            bool[] visited = new bool[n];
            int[] queue = new int[n];
            int seedCount = 0;
            for (int start = 0; start < n; start++)
            {
                if ((start & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!isMaxCell[start] || visited[start]) continue;
                int head = 0;
                int tail = 0;
                queue[tail++] = start;
                visited[start] = true;
                float plateau = elev[start];
                sbyte pol = polarity[start];
                while (head < tail)
                {
                    int cur = queue[head++];
                    int r = cur / gw;
                    int c = cur - r * gw;
                    for (int k = 0; k < 8; k++)
                    {
                        int nr = r + NeighborDr[k];
                        int nc = c + NeighborDc[k];
                        if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                        if (NeighborDr[k] != 0 && NeighborDc[k] != 0
                            && IsDiagonalBlocked(blocked, gw, r, c, nr, nc)) continue;
                        int nidx = nr * gw + nc;
                        if (visited[nidx] || !isMaxCell[nidx]) continue;
                        if (polarity[nidx] != pol || elev[nidx] != plateau) continue;
                        visited[nidx] = true;
                        queue[tail++] = nidx;
                    }
                }
                if (plateau > tstd)
                {
                    seedCount++;
                    seedPolarity[seedCount] = pol;
                    for (int i = 0; i < tail; i++) labels[queue[i]] = seedCount;
                }
            }
            if (seedCount == 0) return labels;

            CellMaxHeap heap = new CellMaxHeap(elev, n + seedCount);
            for (int i = 0; i < n; i++)
                if (labels[i] > 0) heap.Push(i);
            while (heap.Count > 0)
            {
                int cur = heap.Pop();
                int label = labels[cur];
                int r = cur / gw;
                int c = cur - r * gw;
                for (int k = 0; k < 8; k++)
                {
                    int nr = r + NeighborDr[k];
                    int nc = c + NeighborDc[k];
                    if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                    if (NeighborDr[k] != 0 && NeighborDc[k] != 0
                        && IsDiagonalBlocked(blocked, gw, r, c, nr, nc)) continue;
                    int nidx = nr * gw + nc;
                    if (labels[nidx] != 0 || polarity[nidx] == 0) continue;
                    labels[nidx] = label;
                    heap.Push(nidx);
                }
            }
            return labels;
        }

        /// <summary>
        /// 区域邻接图相似性合并（原地重映射 labelsFlat）：
        /// 相邻分块（含同一绝对高度连通分量内的桥接分块）须走向（双方各向异性足够且夹角 &lt;= 60°）兼容；
        /// 同极性分块再比较灰度（列背景残差均值差 &lt;= 阈值），异极性/混合簇紧挨时允许合并（贴左右边界区域除外）；
        /// 被单个分块完全包围且峰值更高的内部小分块保持独立，不被大缺陷吞并。
        /// 返回是否存在多分块（maxLabel &gt; 1）。
        /// </summary>
        /// <summary>
        /// 离线抑制正光晕：按正极性块自身网格掩码统计工作图列背景残差，平均/最大残差低于阈值的正块直接清空。
        /// </summary>
        private static void SuppressWeakLightBlocks(GraySurfaceData data, int[] labelsFlat, sbyte[] blockPolarity,
            int gw, int gh, int maxLabel)
        {
            LastLightDiag = "";
            if (data == null || labelsFlat == null || blockPolarity == null || maxLabel <= 0) return;
            float[] workGray = data.SourceWorkGray;
            float[] profile = data.SourceColumnProfile;
            bool[] valid = data.FeatureValid;
            int fw = data.FeatureWidth;
            int fh = data.FeatureHeight;
            if (workGray == null || profile == null || valid == null || fw <= 0 || fh <= 0) return;
            if (workGray.Length < fw * fh || valid.Length < fw * fh || profile.Length < fw) return;
            int size = maxLabel + 1;
            double[] sum = new double[size];
            double[] peak = new double[size];
            long[] count = new long[size];
            int[] cells = new int[size];
            for (int r = 0; r < gh; r++)
            {
                int frStart = r * fh / gh;
                int frEnd = (r + 1) * fh / gh;
                if (frEnd <= frStart) frEnd = Math.Min(fh, frStart + 1);
                if (frStart >= fh) frStart = fh - 1;
                if (frEnd > fh) frEnd = fh;
                for (int c = 0; c < gw; c++)
                {
                    int id = labelsFlat[r * gw + c];
                    if (id <= 0 || id > maxLabel || blockPolarity[id] <= 0) continue;
                    cells[id]++;
                    int fcStart = c * fw / gw;
                    int fcEnd = (c + 1) * fw / gw;
                    if (fcEnd <= fcStart) fcEnd = Math.Min(fw, fcStart + 1);
                    if (fcStart >= fw) fcStart = fw - 1;
                    if (fcEnd > fw) fcEnd = fw;
                    for (int fr = frStart; fr < frEnd; fr++)
                    {
                        int off = fr * fw;
                        for (int fc = fcStart; fc < fcEnd; fc++)
                        {
                            int idx = off + fc;
                            if (!valid[idx]) continue;
                            double res = (double)workGray[idx] - profile[fc];
                            sum[id] += res;
                            count[id]++;
                            if (res > peak[id]) peak[id] = res;
                        }
                    }
                }
            }
            bool[] nearDark = new bool[size];
            if (LightSuppressNearDarkRadius > 0)
            {
                int rad = Math.Max(1, LightSuppressNearDarkRadius);
                for (int r = 0; r < gh; r++)
                {
                    for (int c = 0; c < gw; c++)
                    {
                        int id = labelsFlat[r * gw + c];
                        if (id <= 0 || id > maxLabel || blockPolarity[id] <= 0 || nearDark[id]) continue;
                        int rMin = Math.Max(0, r - rad);
                        int rMax = Math.Min(gh - 1, r + rad);
                        int cMin = Math.Max(0, c - rad);
                        int cMax = Math.Min(gw - 1, c + rad);
                        for (int nr = rMin; nr <= rMax && !nearDark[id]; nr++)
                        {
                            for (int nc = cMin; nc <= cMax; nc++)
                            {
                                int nid = labelsFlat[nr * gw + nc];
                                if (nid > 0 && nid <= maxLabel && blockPolarity[nid] < 0)
                                {
                                    nearDark[id] = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            // 连通属性：正极性块按 8 邻接合并成连通分量，统计每个分量邻接的不同暗块数量
            int[] posParent = new int[size];
            for (int i = 0; i < size; i++) posParent[i] = i;
            for (int r = 0; r < gh; r++)
            {
                for (int c = 0; c < gw; c++)
                {
                    int id = labelsFlat[r * gw + c];
                    if (id <= 0 || id > maxLabel || blockPolarity[id] <= 0) continue;
                    for (int dr = -1; dr <= 1; dr++)
                    {
                        int nr = r + dr;
                        if (nr < 0 || nr >= gh) continue;
                        for (int dc = -1; dc <= 1; dc++)
                        {
                            if (dr == 0 && dc == 0) continue;
                            int nc = c + dc;
                            if (nc < 0 || nc >= gw) continue;
                            int nid = labelsFlat[nr * gw + nc];
                            if (nid <= 0 || nid > maxLabel || blockPolarity[nid] <= 0 || nid == id) continue;
                            int ra = FindLightRoot(posParent, id);
                            int rb = FindLightRoot(posParent, nid);
                            if (ra != rb) posParent[rb] = ra;
                        }
                    }
                }
            }
            Dictionary<int, HashSet<int>> compDark = new Dictionary<int, HashSet<int>>();
            if (LightHaloMinDarkNeighbors > 1)
            {
                for (int r = 0; r < gh; r++)
                {
                    for (int c = 0; c < gw; c++)
                    {
                        int id = labelsFlat[r * gw + c];
                        if (id <= 0 || id > maxLabel || blockPolarity[id] <= 0) continue;
                        int root = FindLightRoot(posParent, id);
                        HashSet<int> set;
                        if (!compDark.TryGetValue(root, out set))
                        {
                            set = new HashSet<int>();
                            compDark[root] = set;
                        }
                        for (int dr = -1; dr <= 1; dr++)
                        {
                            int nr = r + dr;
                            if (nr < 0 || nr >= gh) continue;
                            for (int dc = -1; dc <= 1; dc++)
                            {
                                int nc = c + dc;
                                if (nc < 0 || nc >= gw) continue;
                                int nid = labelsFlat[nr * gw + nc];
                                if (nid > 0 && nid <= maxLabel && blockPolarity[nid] < 0) set.Add(nid);
                            }
                        }
                    }
                }
            }
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            bool[] drop = new bool[size];
            bool anyDrop = false;
            for (int id = 1; id <= maxLabel; id++)
            {
                if (blockPolarity[id] <= 0 || cells[id] <= 0) continue;
                double mean = count[id] > 0 ? sum[id] / count[id] : 0;
                double pk = peak[id];
                bool meanWeak = LightMinMeanResidual > 0 && mean < LightMinMeanResidual;
                bool peakWeak = LightMinPeakResidual > 0 && pk < LightMinPeakResidual;
                bool weak = LightMinMeanResidual > 0 && LightMinPeakResidual > 0
                    ? (meanWeak && peakWeak)
                    : (meanWeak || peakWeak);
                bool allowed = LightSuppressNearDarkRadius <= 0 || nearDark[id];
                if (allowed && LightHaloMinDarkNeighbors > 1)
                {
                    int root = FindLightRoot(posParent, id);
                    HashSet<int> set;
                    int darkCount = compDark.TryGetValue(root, out set) ? set.Count : 0;
                    allowed = darkCount >= LightHaloMinDarkNeighbors;
                }
                sb.Append(id).Append(":c=").Append(cells[id])
                    .Append(",m=").Append(mean.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(",p=").Append(pk.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
                    .Append(nearDark[id] ? ",nd" : "").Append(' ');
                if (weak && allowed)
                {
                    drop[id] = true;
                    anyDrop = true;
                }
            }
            LastLightDiag = sb.ToString().Trim();
            tlsDroppedLightSeed = anyDrop ? drop : null;
            if (!anyDrop) return;
            if (DeferLightSuppression) return;
            for (int i = 0; i < labelsFlat.Length; i++)
            {
                int id = labelsFlat[i];
                if (id > 0 && id < size && drop[id]) labelsFlat[i] = 0;
            }
        }

        private static int FindLightRoot(int[] parent, int x)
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

        private static void DropDeferredLightLabels(int[] labelsFlat, int[] origSeedLabels,
            bool[] droppedSeed, int maxSeedLabel)
        {
            int size = maxSeedLabel + 1;
            bool[] finalHasKept = new bool[size];
            for (int i = 0; i < labelsFlat.Length; i++)
            {
                int fin = labelsFlat[i];
                if (fin <= 0 || fin >= size) continue;
                int seed = origSeedLabels[i];
                if (seed > 0 && seed < droppedSeed.Length && !droppedSeed[seed]) finalHasKept[fin] = true;
            }
            for (int i = 0; i < labelsFlat.Length; i++)
            {
                int fin = labelsFlat[i];
                if (fin > 0 && fin < size && !finalHasKept[fin]) labelsFlat[i] = 0;
            }
        }

        private static bool MergeSimilarBlocks(GraySurfaceData data, int[] labelsFlat, sbyte[] blockPolarity,
            int gw, int gh, CancellationToken cancellationToken, GrayHillMergeDiagnostics diagnostics = null,
            bool allowOppositePolarityMerge = true, double grayMaxDiff = GrayMergeMaxDiff, int bridgeMaxCellDistance = -1,
            float[] signedH = null, bool[] blocked = null)
        {
            if (double.IsNaN(grayMaxDiff) || double.IsInfinity(grayMaxDiff) || grayMaxDiff < 0)
                grayMaxDiff = GrayMergeMaxDiff;
            int n = gw * gh;
            int maxLabel = 0;
            for (int i = 0; i < n; i++)
                if (labelsFlat[i] > maxLabel) maxLabel = labelsFlat[i];
            if (diagnostics != null)
            {
                diagnostics.SeedBlocks = maxLabel;
                diagnostics.FinalBlocks = maxLabel;
            }
            if (maxLabel <= 1) return false;
            sbyte[] clusterPolarity = new sbyte[maxLabel + 1];
            for (int i = 1; i <= maxLabel && i < blockPolarity.Length; i++)
                clusterPolarity[i] = blockPolarity[i];

            float[] cellGray = BuildGridGray(data, gw, gh);
            double dx = data.SourceWidth > 0 ? data.SourceWidth / (double)gw : 1.0;
            double dy = data.SourceHeight > 0 ? data.SourceHeight / (double)gh : 1.0;
            int size = maxLabel + 1;
            double[] sumX = new double[size];
            double[] sumY = new double[size];
            double[] sumXX = new double[size];
            double[] sumXY = new double[size];
            double[] sumYY = new double[size];
            int[] cellCount = new int[size];
            double[] graySum = new double[size];
            int[] grayCount = new int[size];
            int[] firstNbr = new int[size];
            bool[] multiNbr = new bool[size];
            bool[] gridEdgeRegion = new bool[size];
            double[] blockPeak = new double[size];
            float[,] rawHeights = data.DetectHeights ?? data.Heights;
            HashSet<long> edgeSet = new HashSet<long>();

            for (int r = 0; r < gh; r++)
            {
                if ((r & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                double y = (r + 0.5) * dy;
                for (int c = 0; c < gw; c++)
                {
                    int idx = r * gw + c;
                    int b = labelsFlat[idx];
                    if (b <= 0) continue;
                    if (c == 0 || c == gw - 1) gridEdgeRegion[b] = true;
                    double x = (c + 0.5) * dx;
                    sumX[b] += x;
                    sumY[b] += y;
                    sumXX[b] += x * x;
                    sumXY[b] += x * y;
                    sumYY[b] += y * y;
                    cellCount[b]++;
                    if (rawHeights != null)
                    {
                        double ah = Math.Abs((double)rawHeights[r, c]);
                        if (ah > blockPeak[b]) blockPeak[b] = ah;
                    }
                    if (cellGray != null)
                    {
                        float gv = cellGray[idx];
                        if (!float.IsNaN(gv))
                        {
                            graySum[b] += gv;
                            grayCount[b]++;
                        }
                    }
                    for (int k = 0; k < 8; k++)
                    {
                        int nr = r + NeighborDr[k];
                        int nc = c + NeighborDc[k];
                        if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                        int nidx = nr * gw + nc;
                        int nb = labelsFlat[nidx];
                        if (nb <= 0) continue;
                        if (nb == b) continue;
                        if (firstNbr[b] == 0) firstNbr[b] = nb;
                        else if (firstNbr[b] != nb) multiNbr[b] = true;
                        int lo = b < nb ? b : nb;
                        int hi = b < nb ? nb : b;
                        edgeSet.Add(((long)lo << 32) | (uint)hi);
                    }
                }
            }

            // 仅与一个大分块相邻、规模不足其一半且自身峰值明显高于大块的分块视为大块内部/伴生小缺陷（防大吞小）；
            // 大块边缘的低幅值尾块不在此列，按普通分块参与相似合并。
            bool[] nested = new bool[size];
            for (int id = 1; id <= maxLabel; id++)
            {
                int neighborId = firstNbr[id];
                if (multiNbr[id] || neighborId <= 0 || neighborId > maxLabel) continue;
                if (cellCount[id] * 2 > cellCount[neighborId]) continue;
                if (blockPeak[id] >= blockPeak[neighborId] * 1.05) nested[id] = true;
            }

            double[] blockAniso = null;
            if (BridgeMinAnisotropy > 0)
            {
                blockAniso = new double[size];
                for (int id = 1; id <= maxLabel; id++)
                {
                    if (cellCount[id] <= 0) continue;
                    double ang, an;
                    ComputeOrientation(sumX[id], sumY[id], sumXX[id], sumXY[id], sumYY[id], cellCount[id], out ang, out an);
                    blockAniso[id] = an;
                }
            }
            // 同极性桥接：同一绝对高度连通分量内被异极性分块隔开的同极性分块补边，
            // 使亮暗交替的条纹可按极性分别合并，同时保持亮暗候选彼此独立。
            int[] compParent = new int[size];
            for (int i = 0; i < size; i++) compParent[i] = i;
            long[] directEdges = new long[edgeSet.Count];
            edgeSet.CopyTo(directEdges);
            for (int ei = 0; ei < directEdges.Length; ei++)
            {
                int a = (int)(directEdges[ei] >> 32);
                int b = (int)(directEdges[ei] & 0xFFFFFFFFL);
                UnionSimple(compParent, a, b);
            }
            if (bridgeMaxCellDistance < 0)
            {
                Dictionary<long, List<int>> samePolGroups = new Dictionary<long, List<int>>();
                for (int id = 1; id <= maxLabel; id++)
                {
                    if (cellCount[id] <= 0) continue;
                    int root = FindSimple(compParent, id);
                    long key = ((long)root << 2) | (long)(blockPolarity[id] + 1);
                    List<int> list;
                    if (!samePolGroups.TryGetValue(key, out list))
                    {
                        list = new List<int>();
                        samePolGroups[key] = list;
                    }
                    list.Add(id);
                }
                foreach (KeyValuePair<long, List<int>> kv in samePolGroups)
                {
                    List<int> list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        for (int j = i + 1; j < list.Count; j++)
                        {
                            int lo = list[i] < list[j] ? list[i] : list[j];
                            int hi = list[i] < list[j] ? list[j] : list[i];
                            if (blockAniso != null && blockAniso[lo] < BridgeMinAnisotropy && blockAniso[hi] < BridgeMinAnisotropy)
                                continue;
                            edgeSet.Add(((long)lo << 32) | (uint)hi);
                        }
                    }
                }
            }
            else
            {
                // 有限邻域桥接：同一绝对高度连通分量内，仅对网格距离不超过 bridgeMaxCellDistance 的同极性分块补边
                int radius = bridgeMaxCellDistance;
                for (int r = 0; r < gh; r++)
                {
                    for (int c = 0; c < gw; c++)
                    {
                        int idx = r * gw + c;
                        int a = labelsFlat[idx];
                        if (a <= 0 || a > maxLabel || cellCount[a] <= 0) continue;
                        int ra = FindSimple(compParent, a);
                        int rMin = Math.Max(0, r - radius);
                        int rMax = Math.Min(gh - 1, r + radius);
                        int cMin = Math.Max(0, c - radius);
                        int cMax = Math.Min(gw - 1, c + radius);
                        for (int nr = rMin; nr <= rMax; nr++)
                        {
                            int nRow = nr * gw;
                            for (int nc = cMin; nc <= cMax; nc++)
                            {
                                if (nr == r && nc == c) continue;
                                int b = labelsFlat[nRow + nc];
                                if (b <= 0 || b == a || b > maxLabel || cellCount[b] <= 0) continue;
                                if (blockPolarity[a] != blockPolarity[b]) continue;
                                if (FindSimple(compParent, b) != ra) continue;
                                int lo = a < b ? a : b;
                                int hi = a < b ? b : a;
                                if (blockAniso != null && blockAniso[lo] < BridgeMinAnisotropy && blockAniso[hi] < BridgeMinAnisotropy)
                                    continue;
                                edgeSet.Add(((long)lo << 32) | (uint)hi);
                            }
                        }
                    }
                }
            }
            long[] edges = new long[edgeSet.Count];
            edgeSet.CopyTo(edges);
            Array.Sort(edges);
            Dictionary<long, float> saddles = SaddleProminenceThreshold > 0 && signedH != null
                ? ComputeSeedSaddles(signedH, blocked, labelsFlat, blockPolarity, gw, gh, maxLabel)
                : null;
            SaddleVetoCount = 0;
            SaddleForceMergeCount = 0;

            int[] parent = new int[size];
            for (int i = 0; i < size; i++) parent[i] = i;
            bool changed = true;
            bool countedFirstPass = false;
            while (changed)
            {
                changed = false;
                cancellationToken.ThrowIfCancellationRequested();
                for (int ei = 0; ei < edges.Length; ei++)
                {
                    int a = (int)(edges[ei] >> 32);
                    int b = (int)(edges[ei] & 0xFFFFFFFFL);
                    int ra = FindRoot(parent, a);
                    int rb = FindRoot(parent, b);
                    if (ra == rb) continue;
                    int veto = GetMergeVeto(ra, rb, clusterPolarity, nested, gridEdgeRegion, cellCount, grayCount, graySum,
                        sumX, sumY, sumXX, sumXY, sumYY, allowOppositePolarityMerge, grayMaxDiff);
                    bool forceLowProminence = false;
                    if (saddles != null && blockPolarity[a] == blockPolarity[b])
                    {
                        long skey = ((long)(a < b ? a : b) << 32) | (uint)(a < b ? b : a);
                        float saddle;
                        if (saddles.TryGetValue(skey, out saddle))
                        {
                            double peakA = blockPeak[a];
                            double peakB = blockPeak[b];
                            double prominence = Math.Min(peakA, peakB) - saddle;
                            if (prominence > SaddleProminenceThreshold)
                            {
                                if (veto == 0) veto = 5;
                            }
                            else if (SaddleForceMergeLow && veto != 1)
                            {
                                veto = 0;
                                forceLowProminence = true;
                            }
                        }
                    }
                    if (veto != 0)
                    {
                        if (diagnostics != null && !countedFirstPass)
                        {
                            if (veto == 1) diagnostics.EdgeVeto++;
                            else if (veto == 2) diagnostics.NestedVeto++;
                            else if (veto == 3) diagnostics.OrientationVeto++;
                            else if (veto == 4) diagnostics.GrayVeto++;
                            else if (veto == 5) SaddleVetoCount++;
                        }
                        continue;
                    }
                    // 合并到下标较小者，聚合统计量
                    if (ra > rb)
                    {
                        int tmp = ra;
                        ra = rb;
                        rb = tmp;
                    }
                    parent[rb] = ra;
                    if (clusterPolarity[ra] != clusterPolarity[rb]) clusterPolarity[ra] = 0;
                    nested[ra] = nested[ra] || nested[rb];
                    gridEdgeRegion[ra] = gridEdgeRegion[ra] || gridEdgeRegion[rb];
                    sumX[ra] += sumX[rb];
                    sumY[ra] += sumY[rb];
                    sumXX[ra] += sumXX[rb];
                    sumXY[ra] += sumXY[rb];
                    sumYY[ra] += sumYY[rb];
                    cellCount[ra] += cellCount[rb];
                    graySum[ra] += graySum[rb];
                    grayCount[ra] += grayCount[rb];
                    if (diagnostics != null) diagnostics.MergedPairs++;
                    if (forceLowProminence) SaddleForceMergeCount++;
                    changed = true;
                }
                countedFirstPass = true;
            }

            int[] rootToNew = new int[size];
            int newCount = 0;
            for (int id = 1; id <= maxLabel; id++)
            {
                if (FindRoot(parent, id) != id) continue;
                if (cellCount[id] <= 0) continue;
                rootToNew[id] = ++newCount;
            }
            for (int i = 0; i < n; i++)
            {
                int b = labelsFlat[i];
                if (b > 0) labelsFlat[i] = rootToNew[FindRoot(parent, b)];
            }
            if (diagnostics != null) diagnostics.FinalBlocks = newCount;
            return newCount > 1;
        }

        /// <summary>返回合并否决原因：0=允许，1=异极性/混合簇贴左右边界保护，2=内部小缺陷保护，3=走向冲突，4=灰度差异过大。</summary>
        /// <summary>
        /// 离线原型：按极性分离的地形上用降序并查集计算种子块两两之间的最宽路径鞍部高度。
        /// 暗极性地形 = max(0,-h)，亮极性地形 = max(0,h)；异极性/背景格在该极性地形中高度为 0。
        /// </summary>
        private static Dictionary<long, float> ComputeSeedSaddles(float[] signedH, bool[] blocked,
            int[] labelsFlat, sbyte[] blockPolarity, int gw, int gh, int maxLabel)
        {
            Dictionary<long, float> result = new Dictionary<long, float>();
            int n = gw * gh;
            if (n <= 0) return result;
            int[] order = new int[n];
            float[] keys = new float[n];
            int[] cellParent = new int[n];
            List<int>[] compLabels = new List<int>[n];
            for (int sbyteSign = -1; sbyteSign <= 1; sbyteSign += 2)
            {
                int count = 0;
                for (int i = 0; i < n; i++)
                {
                    if (blocked != null && blocked[i]) continue;
                    float v = signedH[i];
                    float typed = sbyteSign < 0 ? (v < 0 ? -v : 0f) : (v > 0 ? v : 0f);
                    keys[count] = typed;
                    order[count] = i;
                    count++;
                }
                Array.Sort(keys, order, 0, count);
                for (int i = 0; i < n; i++)
                {
                    cellParent[i] = -1;
                    compLabels[i] = null;
                }
                // 降序处理：从高到低加入连通分量
                for (int k = count - 1; k >= 0; k--)
                {
                    float level = keys[k];
                    int idx = order[k];
                    cellParent[idx] = idx;
                    List<int> own = new List<int>(1);
                    int lab = labelsFlat[idx];
                    if (lab > 0 && lab <= maxLabel && blockPolarity[lab] == sbyteSign)
                        own.Add(lab);
                    compLabels[idx] = own;
                    int r = idx / gw;
                    int c = idx - r * gw;
                    for (int dr = -1; dr <= 1; dr++)
                    {
                        int nr = r + dr;
                        if (nr < 0 || nr >= gh) continue;
                        for (int dc = -1; dc <= 1; dc++)
                        {
                            if (dr == 0 && dc == 0) continue;
                            int nc = c + dc;
                            if (nc < 0 || nc >= gw) continue;
                            int nidx = nr * gw + nc;
                            if (cellParent[nidx] < 0) continue;
                            UnionSaddle(cellParent, compLabels, nidx, idx, level, blockPolarity, result);
                        }
                    }
                }
            }
            return result;
        }

        private static int FindCellRoot(int[] parent, int x)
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

        private static void UnionSaddle(int[] parent, List<int>[] compLabels, int a, int b, float level,
            sbyte[] blockPolarity, Dictionary<long, float> result)
        {
            int ra = FindCellRoot(parent, a);
            int rb = FindCellRoot(parent, b);
            if (ra == rb) return;
            List<int> la = compLabels[ra];
            List<int> lb = compLabels[rb];
            if (la == null) { la = new List<int>(); compLabels[ra] = la; }
            if (lb == null) { lb = new List<int>(); compLabels[rb] = lb; }
            for (int i = 0; i < la.Count; i++)
            {
                int x = la[i];
                for (int j = 0; j < lb.Count; j++)
                {
                    int y = lb[j];
                    if (x == y) continue;
                    long key = ((long)(x < y ? x : y) << 32) | (uint)(x < y ? y : x);
                    if (!result.ContainsKey(key)) result[key] = level;
                }
            }
            if (la.Count < lb.Count)
            {
                parent[ra] = rb;
                for (int i = 0; i < la.Count; i++)
                    if (!lb.Contains(la[i])) lb.Add(la[i]);
                compLabels[ra] = null;
            }
            else
            {
                parent[rb] = ra;
                for (int i = 0; i < lb.Count; i++)
                    if (!la.Contains(lb[i])) la.Add(lb[i]);
                compLabels[rb] = null;
            }
        }

        private static int GetMergeVeto(int ra, int rb, sbyte[] clusterPolarity, bool[] nested, bool[] gridEdgeRegion,
            int[] cellCount, int[] grayCount, double[] graySum, double[] sumX, double[] sumY,
            double[] sumXX, double[] sumXY, double[] sumYY, bool allowOppositePolarityMerge, double grayMaxDiff)
        {
            if (!allowOppositePolarityMerge && clusterPolarity[ra] != clusterPolarity[rb]) return 1;
            sbyte pa = clusterPolarity[ra];
            sbyte pb = clusterPolarity[rb];
            bool samePolarity = pa != 0 && pb != 0 && pa == pb;
            // 异极性或混合簇合并时，贴左右边界的区域继续交给 Refiner 边缘/折边阴影过滤，不参与合并
            if (!samePolarity && (gridEdgeRegion[ra] || gridEdgeRegion[rb])) return 1;
            // 被单块包围的内部小分块不参与合并（大吞小保护）
            if (nested[ra] || nested[rb]) return 2;
            double angleA, anisoA, angleB, anisoB;
            ComputeOrientation(sumX[ra], sumY[ra], sumXX[ra], sumXY[ra], sumYY[ra], cellCount[ra],
                out angleA, out anisoA);
            ComputeOrientation(sumX[rb], sumY[rb], sumXX[rb], sumXY[rb], sumYY[rb], cellCount[rb],
                out angleB, out anisoB);
            if (anisoA >= OrientationMinAnisotropy && anisoB >= OrientationMinAnisotropy)
            {
                double diff = Math.Abs(angleA - angleB);
                if (diff > Math.PI * 0.5) diff = Math.PI - diff;
                if (diff > OrientationMaxAngleRad) return 3;
            }
            if (samePolarity && grayCount[ra] > 0 && grayCount[rb] > 0)
            {
                double ga = graySum[ra] / grayCount[ra];
                double gb = graySum[rb] / grayCount[rb];
                if (Math.Abs(ga - gb) > grayMaxDiff) return 4;
            }
            return 0;
        }

        private static int FindSimple(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        private static void UnionSimple(int[] parent, int a, int b)
        {
            int ra = FindSimple(parent, a);
            int rb = FindSimple(parent, b);
            if (ra != rb) parent[rb] = ra;
        }

        private static int FindRoot(int[] parent, int x)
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

        /// <summary>由源像素坐标二阶矩计算形态主轴方向（相对水平轴，无向）与各向异性置信度。</summary>
        private static void ComputeOrientation(double sx, double sy, double sxx, double sxy, double syy,
            int count, out double angle, out double anisotropy)
        {
            angle = 0;
            anisotropy = 0;
            if (count < OrientationMinCells) return;
            double inv = 1.0 / count;
            double mx = sx * inv;
            double my = sy * inv;
            double cxx = sxx - count * mx * mx;
            double cyy = syy - count * my * my;
            double cxy = sxy - count * mx * my;
            double trace = cxx + cyy;
            if (trace <= 1e-12) return;
            double diff = cxx - cyy;
            double root = Math.Sqrt(diff * diff + 4.0 * cxy * cxy);
            double l1 = 0.5 * (trace + root);
            double l2 = 0.5 * (trace - root);
            anisotropy = l1 > 1e-12 ? Math.Max(0.0, (l1 - l2) / (l1 + l2)) : 0;
            angle = 0.5 * Math.Atan2(2.0 * cxy, diff);
        }

        /// <summary>
        /// 按网格分块映射计算每格工作灰度（列背景残差，有效像素平均）；数据缺失返回 null（不做灰度否决）。
        /// </summary>
        private static float[] BuildGridGray(GraySurfaceData data, int gw, int gh)
        {
            float[] workGray = data.SourceWorkGray;
            int fw = data.FeatureWidth;
            int fh = data.FeatureHeight;
            if (workGray == null || fw <= 0 || fh <= 0 || workGray.Length < fw * fh) return null;
            int[] rowGy = new int[fh];
            int[] colGx = new int[fw];
            for (int i = 0; i < fh; i++) rowGy[i] = -1;
            for (int i = 0; i < fw; i++) colGx[i] = -1;
            for (int gy = 0; gy < gh; gy++)
            {
                int start = gy * fh / gh;
                int end = (gy + 1) * fh / gh;
                if (end <= start) end = Math.Min(fh, start + 1);
                if (start >= fh) start = fh - 1;
                if (end > fh) end = fh;
                for (int fr = start; fr < end; fr++)
                    if (rowGy[fr] < 0) rowGy[fr] = gy;
            }
            for (int gx = 0; gx < gw; gx++)
            {
                int start = gx * fw / gw;
                int end = (gx + 1) * fw / gw;
                if (end <= start) end = Math.Min(fw, start + 1);
                if (start >= fw) start = fw - 1;
                if (end > fw) end = fw;
                for (int fc = start; fc < end; fc++)
                    if (colGx[fc] < 0) colGx[fc] = gx;
            }
            float[] profile = data.SourceColumnProfile;
            bool useProfile = profile != null && profile.Length >= fw;
            bool[] valid = data.FeatureValid;
            bool hasValid = valid != null && valid.Length >= fw * fh;
            int n = gw * gh;
            double[] sum = new double[n];
            int[] cnt = new int[n];
            for (int fr = 0; fr < fh; fr++)
            {
                int gy = rowGy[fr];
                if (gy < 0) continue;
                int off = fr * fw;
                for (int fc = 0; fc < fw; fc++)
                {
                    int gx = colGx[fc];
                    if (gx < 0) continue;
                    if (hasValid && !valid[off + fc]) continue;
                    float gv = workGray[off + fc];
                    if (float.IsNaN(gv) || float.IsInfinity(gv)) continue;
                    if (useProfile) gv -= profile[fc];
                    int idx = gy * gw + gx;
                    sum[idx] += gv;
                    cnt[idx]++;
                }
            }
            float[] result = new float[n];
            for (int i = 0; i < n; i++)
                result[i] = cnt[i] > 0 ? (float)(sum[i] / cnt[i]) : float.NaN;
            return result;
        }

        /// <summary>
        /// 自适应背景低阈值：仅统计有效非种子格（|h| ≤ 标准阈值）的 |h|，
        /// 取中值 + 3×1.4826×MAD，限制在 (0, 标准阈值) 内。
        /// </summary>
        private static double EstimateBackgroundLow(float[] flatH, bool[] blocked, double tstd,
            double sigmaMultiplier, CancellationToken cancellationToken)
        {
            int n = flatH.Length;
            List<float> values = new List<float>(n);
            for (int i = 0; i < n; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (blocked[i]) continue;
                float v = flatH[i];
                if (v <= tstd) values.Add(v);
            }
            if (values.Count < 16)
            {
                values.Clear();
                for (int i = 0; i < n; i++)
                    if (!blocked[i]) values.Add(flatH[i]);
            }
            if (values.Count == 0)
                return tstd > 0 ? 0.5 * tstd : 0;
            cancellationToken.ThrowIfCancellationRequested();
            double median = MedianOf(values);
            cancellationToken.ThrowIfCancellationRequested();
            List<float> deviations = new List<float>(values.Count);
            for (int i = 0; i < values.Count; i++)
                deviations.Add((float)Math.Abs(values[i] - median));
            double mad = MedianOf(deviations);
            double sigma = 1.4826 * mad;
            if (tstd <= 0) return 0;
            if (double.IsNaN(sigmaMultiplier) || double.IsInfinity(sigmaMultiplier) || sigmaMultiplier < 0)
                sigmaMultiplier = BackgroundSigmaMultiplier;
            double floor = Math.Min(MinBackgroundFloor, 0.5 * tstd);
            double cap = BackgroundCapRatio * tstd;
            double low = median + sigmaMultiplier * sigma;
            if (low < floor) low = floor;
            if (low > cap) low = cap;
            if (low >= tstd) low = 0.5 * tstd;
            if (low < 0) low = 0;
            return low;
        }

        private static double MedianOf(List<float> values)
        {
            int count = values.Count;
            if (count == 0) return 0;
            float[] arr = values.ToArray();
            int mid = count / 2;
            float hi = SelectKth(arr, 0, count - 1, mid);
            if ((count & 1) == 1) return hi;
            float lo = SelectKth(arr, 0, count - 1, mid - 1);
            return ((double)lo + (double)hi) * 0.5;
        }

        /// <summary>Hoare 快速选择：返回区间第 k 小元素，值与原排序后取 arr[k] 完全一致。</summary>
        private static float SelectKth(float[] data, int left, int right, int k)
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

        private static bool IsDiagonalBlocked(bool[] blocked, int gw, int r, int c, int nr, int nc)
        {
            if (blocked[r * gw + nc]) return true;
            if (blocked[nr * gw + c]) return true;
            return false;
        }

        private static GrayHillDefectResult BuildResult(GraySurfaceData data, float[] flatH,
            int[] labelsFlat, int gw, int gh, long minAreaPx2, CancellationToken cancellationToken)
        {
            int maxId = 0;
            for (int i = 0; i < labelsFlat.Length; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (labelsFlat[i] > maxId) maxId = labelsFlat[i];
            }
            if (maxId <= 0) return GrayHillDefectResult.Empty(gw, gh);

            int srcW = data.SourceWidth > 0 ? data.SourceWidth : gw;
            int srcH = data.SourceHeight > 0 ? data.SourceHeight : gh;
            if (srcW < gw) srcW = gw;
            if (srcH < gh) srcH = gh;
            int[] colStart = new int[gw];
            int[] colEnd = new int[gw];
            int[] rowStart = new int[gh];
            int[] rowEnd = new int[gh];
            BuildAxisBounds(gw, srcW, colStart, colEnd);
            BuildAxisBounds(gh, srcH, rowStart, rowEnd);

            int size = maxId + 1;
            int[] hillCells = new int[size];
            long[] areaPx2 = new long[size];
            double[] peakHeight = new double[size];
            int[] peakRow = new int[size];
            int[] peakCol = new int[size];
            int[] minRow = new int[size];
            int[] maxRow = new int[size];
            int[] minCol = new int[size];
            int[] maxCol = new int[size];
            for (int i = 1; i < size; i++)
            {
                peakHeight[i] = -1;
                peakRow[i] = -1;
                peakCol[i] = -1;
                minRow[i] = gh;
                minCol[i] = gw;
                maxRow[i] = -1;
                maxCol[i] = -1;
            }
            for (int r = 0; r < gh; r++)
            {
                if ((r & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (int c = 0; c < gw; c++)
                {
                    int id = labelsFlat[r * gw + c];
                    if (id <= 0 || id >= size) continue;
                    hillCells[id]++;
                    areaPx2[id] += (long)(colEnd[c] - colStart[c] + 1) * (rowEnd[r] - rowStart[r] + 1);
                    if (r < minRow[id]) minRow[id] = r;
                    if (r > maxRow[id]) maxRow[id] = r;
                    if (c < minCol[id]) minCol[id] = c;
                    if (c > maxCol[id]) maxCol[id] = c;
                    double h = flatH[r * gw + c];
                    bool betterPeak = h > peakHeight[id];
                    if (!betterPeak && Math.Abs(h - peakHeight[id]) <= 1e-12 && peakRow[id] >= 0)
                    {
                        bool curEdge = peakCol[id] == 0 || peakCol[id] == gw - 1
                            || peakRow[id] == 0 || peakRow[id] == gh - 1;
                        bool cellEdge = c == 0 || c == gw - 1 || r == 0 || r == gh - 1;
                        if (curEdge && !cellEdge) betterPeak = true;
                    }
                    if (betterPeak)
                    {
                        peakHeight[id] = h;
                        peakRow[id] = r;
                        peakCol[id] = c;
                    }
                }
            }

            int[] idMap = new int[size];
            List<GrayHillDefectRegion> regions = new List<GrayHillDefectRegion>();
            for (int id = 1; id < size; id++)
            {
                if (hillCells[id] <= 0) continue;
                if (minAreaPx2 > 0 && areaPx2[id] <= minAreaPx2) continue;
                int newId = regions.Count + 1;
                idMap[id] = newId;
                regions.Add(new GrayHillDefectRegion
                {
                    Id = newId,
                    HillCells = hillCells[id],
                    BridgeCells = 0,
                    TotalCells = hillCells[id],
                    PeakHeight = peakHeight[id],
                    PeakRow = peakRow[id],
                    PeakCol = peakCol[id],
                    MinRow = minRow[id],
                    MaxRow = maxRow[id],
                    MinCol = minCol[id],
                    MaxCol = maxCol[id],
                    AreaPx2 = areaPx2[id]
                });
            }
            if (regions.Count == 0) return GrayHillDefectResult.Empty(gw, gh);

            int[,] labels = new int[gh, gw];
            for (int r = 0; r < gh; r++)
            {
                if ((r & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (int c = 0; c < gw; c++)
                {
                    int oldId = labelsFlat[r * gw + c];
                    if (oldId > 0 && oldId < size) labels[r, c] = idMap[oldId];
                }
            }
            return new GrayHillDefectResult
            {
                GridWidth = gw,
                GridHeight = gh,
                Labels = labels,
                Regions = regions
            };
        }

        private static void BuildAxisBounds(int gridSize, int sourceSize, int[] starts, int[] ends)
        {
            for (int g = 0; g < gridSize; g++)
            {
                int start = (int)((long)g * sourceSize / gridSize);
                int end = (int)((long)(g + 1) * sourceSize / gridSize) - 1;
                if (end < start) end = start;
                if (end >= sourceSize) end = sourceSize - 1;
                starts[g] = start;
                ends[g] = end;
            }
        }

        private static double NormalizeThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < 0) return 0;
            if (value > 1) return 1;
            return value;
        }

        /// <summary>按高度最大优先的二叉堆，用于高度优先分水岭泛洪。</summary>
        private sealed class CellMaxHeap
        {
            private readonly float[] keys;
            private int[] heap;
            private int count;

            public CellMaxHeap(float[] keys, int capacity)
            {
                this.keys = keys;
                heap = new int[Math.Max(4, capacity)];
            }

            public int Count { get { return count; } }

            private bool Higher(int a, int b)
            {
                float ha = keys[a];
                float hb = keys[b];
                return ha > hb || (ha == hb && a < b);
            }

            public void Push(int idx)
            {
                if (count >= heap.Length) Array.Resize(ref heap, heap.Length * 2);
                int pos = count++;
                heap[pos] = idx;
                while (pos > 0)
                {
                    int parent = (pos - 1) >> 1;
                    if (!Higher(heap[pos], heap[parent])) break;
                    int tmp = heap[parent];
                    heap[parent] = heap[pos];
                    heap[pos] = tmp;
                    pos = parent;
                }
            }

            public int Pop()
            {
                int top = heap[0];
                count--;
                if (count > 0)
                {
                    heap[0] = heap[count];
                    int pos = 0;
                    while (true)
                    {
                        int left = pos * 2 + 1;
                        if (left >= count) break;
                        int right = left + 1;
                        int best = left;
                        if (right < count && Higher(heap[right], heap[left])) best = right;
                        if (!Higher(heap[best], heap[pos])) break;
                        int tmp = heap[pos];
                        heap[pos] = heap[best];
                        heap[best] = tmp;
                        pos = best;
                    }
                }
                return top;
            }
        }
    }
}
