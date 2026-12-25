using System;
using System.Collections.Generic;
using System.Threading;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>自适应判定原型诊断信息，便于离线对比与排查。</summary>
    public sealed class AdaptiveHillDiagnostics
    {
        /// <summary>自动背景噪声底（同时用作自动滞回低阈值/max-tree 区域下界）。</summary>
        public double BackgroundLow { get; set; }
        /// <summary>背景 |h| 中值。</summary>
        public double BackgroundMedian { get; set; }
        /// <summary>背景 |h| 稳健标准差（1.4826*MAD）。</summary>
        public double BackgroundSigma { get; set; }
        /// <summary>max-tree 峰-鞍持续量归并阈值。</summary>
        public double MergeTau { get; set; }
        /// <summary>局部极大值数量（max-tree 原型）。</summary>
        public int LocalMaxCount { get; set; }
        /// <summary>峰值超过标准阈值的种子峰数量（max-tree 原型）。</summary>
        public int DefectPeakCount { get; set; }
        /// <summary>因持续量不足被归并的种子峰数量。</summary>
        public int MergedPeakCount { get; set; }
        /// <summary>最终保留下来的独立峰组数量。</summary>
        public int SurvivingGroupCount { get; set; }
    }

    /// <summary>
    /// 判定参数自适应离线原型（仅 DefectCoatEval 使用，不参与插件运行）：
    /// 1) DetectAutoHysteresis：背景 |h| 中值 + 3*稳健标准差的自动低阈值，做滞回连通分量，移除固定 Tmin 与 R；
    /// 2) DetectMaxTreePersistence：按 |h| 降序并查集构建 merge tree（0D 持续性），
    ///    峰-鞍持续量小于背景尺度时归并多个种子峰，再以背景噪声底为区域下界做记号分水岭划分。
    /// 两者共用同一高度网格与标准阈值语义：只有峰值严格大于 standardThreshold 的峰才会成为候选缺陷。
    /// </summary>
    public static class AdaptiveHillAnalyzer
    {
        private const int BackgroundSigmaMultiplier = 3;
        private const double MinBackgroundFloor = 1e-4;
        private const double BackgroundCapRatio = 0.85;

        private static readonly int[] NeighborDr = { -1, -1, -1, 0, 0, 1, 1, 1 };
        private static readonly int[] NeighborDc = { -1, 0, 1, -1, 1, -1, 0, 1 };

        /// <summary>自动滞回阈值原型：低阈值由背景分布自动推导，不再使用固定最小阈值和区间 R。</summary>
        public static GrayHillDefectResult DetectAutoHysteresis(GraySurfaceData data,
            double standardThreshold, long minAreaPx2, out AdaptiveHillDiagnostics diagnostics)
        {
            return DetectAutoHysteresis(data, standardThreshold, minAreaPx2, CancellationToken.None, out diagnostics);
        }

        public static GrayHillDefectResult DetectAutoHysteresis(GraySurfaceData data,
            double standardThreshold, long minAreaPx2, CancellationToken cancellationToken,
            out AdaptiveHillDiagnostics diagnostics)
        {
            diagnostics = new AdaptiveHillDiagnostics();
            float[,] absHeight;
            bool[,] blocked;
            int gw, gh;
            if (!TryPrepare(data, out gw, out gh, out absHeight, out blocked))
                return GrayHillDefectResult.Empty(Math.Max(0, data == null ? 0 : data.GridWidth),
                    Math.Max(0, data == null ? 0 : data.GridHeight));

            double tstd = NormalizeThreshold(standardThreshold, 0.5);
            double median, sigma, low;
            EstimateBackground(absHeight, blocked, gw, gh, tstd, out median, out sigma, out low);
            diagnostics.BackgroundLow = low;
            diagnostics.BackgroundMedian = median;
            diagnostics.BackgroundSigma = sigma;

            int n = gw * gh;
            float[] flatH = new float[n];
            bool[] flatBlocked = ExtractFlat(absHeight, blocked, gw, gh, flatH);
            int[] labelsFlat = new int[n];
            bool[] visited = new bool[n];
            int[] queue = new int[n];
            int regionId = 0;
            for (int start = 0; start < n; start++)
            {
                if ((start & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (visited[start] || flatBlocked[start] || flatH[start] <= low) continue;
                int head = 0;
                int tail = 0;
                queue[tail++] = start;
                visited[start] = true;
                double peak = 0;
                while (head < tail)
                {
                    int cur = queue[head++];
                    int r = cur / gw;
                    int c = cur - r * gw;
                    double h = flatH[cur];
                    if (h > peak) peak = h;
                    for (int k = 0; k < 8; k++)
                    {
                        int nr = r + NeighborDr[k];
                        int nc = c + NeighborDc[k];
                        if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                        if (NeighborDr[k] != 0 && NeighborDc[k] != 0
                            && IsDiagonalBlocked(flatBlocked, gw, r, c, nr, nc)) continue;
                        int nidx = nr * gw + nc;
                        if (visited[nidx] || flatBlocked[nidx] || flatH[nidx] <= low) continue;
                        visited[nidx] = true;
                        queue[tail++] = nidx;
                    }
                }
                if (peak > tstd)
                {
                    regionId++;
                    for (int i = 0; i < tail; i++) labelsFlat[queue[i]] = regionId;
                }
            }
            return BuildResultFromLabels(data, flatH, labelsFlat, gw, gh, minAreaPx2);
        }

        /// <summary>
        /// max-tree / 0D 持续性原型：降序并查集记录每个峰与鞍点的持续量，
        /// 持续量小于背景尺度的低峰并入高峰；保留下来的峰组从峰顶标记做分水岭扩展至背景噪声底。
        /// </summary>
        public static GrayHillDefectResult DetectMaxTreePersistence(GraySurfaceData data,
            double standardThreshold, long minAreaPx2, out AdaptiveHillDiagnostics diagnostics)
        {
            return DetectMaxTreePersistence(data, standardThreshold, minAreaPx2, CancellationToken.None, out diagnostics);
        }

        public static GrayHillDefectResult DetectMaxTreePersistence(GraySurfaceData data,
            double standardThreshold, long minAreaPx2, CancellationToken cancellationToken,
            out AdaptiveHillDiagnostics diagnostics)
        {
            diagnostics = new AdaptiveHillDiagnostics();
            float[,] absHeight;
            bool[,] blocked;
            int gw, gh;
            if (!TryPrepare(data, out gw, out gh, out absHeight, out blocked))
                return GrayHillDefectResult.Empty(Math.Max(0, data == null ? 0 : data.GridWidth),
                    Math.Max(0, data == null ? 0 : data.GridHeight));

            double tstd = NormalizeThreshold(standardThreshold, 0.5);
            double median, sigma, low;
            EstimateBackground(absHeight, blocked, gw, gh, tstd, out median, out sigma, out low);
            double tau = low;
            diagnostics.BackgroundLow = low;
            diagnostics.BackgroundMedian = median;
            diagnostics.BackgroundSigma = sigma;
            diagnostics.MergeTau = tau;

            int n = gw * gh;
            float[] flatH = new float[n];
            bool[] flatBlocked = ExtractFlat(absHeight, blocked, gw, gh, flatH);
            List<int> activeCells = new List<int>(n);
            for (int idx = 0; idx < n; idx++)
            {
                if (!flatBlocked[idx] && flatH[idx] > low) activeCells.Add(idx);
            }
            activeCells.Sort((a, b) =>
            {
                int cmp = flatH[b].CompareTo(flatH[a]);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });

            int[] dsuParent = new int[n];
            int[] peakCell = new int[n];
            int[] peakParentCell = new int[n];
            double[] peakSaddle = new double[n];
            bool[] isActive = new bool[n];
            bool[] isLocalMax = new bool[n];
            for (int i = 0; i < n; i++)
            {
                dsuParent[i] = -1;
                peakParentCell[i] = -1;
            }

            for (int ai = 0; ai < activeCells.Count; ai++)
            {
                if ((ai & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                int idx = activeCells[ai];
                int r = idx / gw;
                int c = idx - r * gw;
                isActive[idx] = true;
                dsuParent[idx] = idx;
                peakCell[idx] = idx;
                bool hasActiveNeighbor = false;
                for (int k = 0; k < 8; k++)
                {
                    int nr = r + NeighborDr[k];
                    int nc = c + NeighborDc[k];
                    if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                    if (NeighborDr[k] != 0 && NeighborDc[k] != 0
                        && IsDiagonalBlocked(flatBlocked, gw, r, c, nr, nc)) continue;
                    int nidx = nr * gw + nc;
                    if (!isActive[nidx]) continue;
                    hasActiveNeighbor = true;
                    UnionComponents(dsuParent, peakCell, peakParentCell, peakSaddle, flatH,
                        idx, nidx, flatH[idx]);
                }
                if (!hasActiveNeighbor) isLocalMax[idx] = true;
            }

            Dictionary<int, int> groupLabelByPeak = new Dictionary<int, int>();
            List<int> groupRootPeaks = new List<int>();
            int localMaxCount = 0;
            int defectPeakCount = 0;
            for (int idx = 0; idx < n; idx++)
            {
                if (!isLocalMax[idx]) continue;
                localMaxCount++;
                if (flatH[idx] <= tstd) continue;
                defectPeakCount++;
                int rootPeak = ResolveGroupRoot(idx, peakParentCell, peakSaddle, flatH, tstd, tau);
                if (rootPeak < 0) continue;
                if (!groupLabelByPeak.ContainsKey(rootPeak))
                {
                    int label = groupRootPeaks.Count + 1;
                    groupLabelByPeak[rootPeak] = label;
                    groupRootPeaks.Add(rootPeak);
                }
            }
            diagnostics.LocalMaxCount = localMaxCount;
            diagnostics.DefectPeakCount = defectPeakCount;
            diagnostics.SurvivingGroupCount = groupRootPeaks.Count;
            diagnostics.MergedPeakCount = Math.Max(0, defectPeakCount - groupRootPeaks.Count);

            int[] labelsFlat = new int[n];
            if (groupRootPeaks.Count > 0)
            {
                CellMaxHeap heap = new CellMaxHeap(flatH, activeCells.Count + groupRootPeaks.Count);
                for (int gi = 0; gi < groupRootPeaks.Count; gi++)
                {
                    int marker = groupRootPeaks[gi];
                    labelsFlat[marker] = gi + 1;
                    heap.Push(marker);
                }
                while (heap.Count > 0)
                {
                    int cur = heap.Pop();
                    int label = labelsFlat[cur];
                    int r = cur / gw;
                    int c = cur - r * gw;
                    for (int k = 0; k < 8; k++)
                    {
                        int nr = r + NeighborDr[k];
                        int nc = c + NeighborDc[k];
                        if (nr < 0 || nr >= gh || nc < 0 || nc >= gw) continue;
                        if (NeighborDr[k] != 0 && NeighborDc[k] != 0
                            && IsDiagonalBlocked(flatBlocked, gw, r, c, nr, nc)) continue;
                        int nidx = nr * gw + nc;
                        if (!isActive[nidx] || labelsFlat[nidx] != 0) continue;
                        labelsFlat[nidx] = label;
                        heap.Push(nidx);
                    }
                }
            }
            return BuildResultFromLabels(data, flatH, labelsFlat, gw, gh, minAreaPx2);
        }

        private static bool TryPrepare(GraySurfaceData data, out int gw, out int gh,
            out float[,] absHeight, out bool[,] blocked)
        {
            gw = 0;
            gh = 0;
            absHeight = null;
            blocked = null;
            if (data == null) return false;
            gw = data.GridWidth;
            gh = data.GridHeight;
            if (gw <= 0 || gh <= 0) return false;
            float[,] heights = data.DetectHeights ?? data.Heights;
            if (heights == null || heights.GetLength(0) < gh || heights.GetLength(1) < gw) return false;
            absHeight = new float[gh, gw];
            blocked = new bool[gh, gw];
            int maskH = data.Masked == null ? 0 : data.Masked.GetLength(0);
            int maskW = data.Masked == null ? 0 : data.Masked.GetLength(1);
            for (int r = 0; r < gh; r++)
            {
                for (int c = 0; c < gw; c++)
                {
                    bool b = data.Masked != null && r < maskH && c < maskW && data.Masked[r, c];
                    if (!b)
                    {
                        float v = heights[r, c];
                        if (float.IsNaN(v) || float.IsInfinity(v))
                        {
                            b = true;
                        }
                        else
                        {
                            absHeight[r, c] = (float)Math.Abs(v);
                        }
                    }
                    blocked[r, c] = b;
                }
            }
            return true;
        }

        /// <summary>背景噪声底：仅统计 |h| ≤ 标准阈值的有效格，中值 + 3*1.4826*MAD，限制在标准阈值下方。</summary>
        private static void EstimateBackground(float[,] absHeight, bool[,] blocked, int gw, int gh,
            double tstd, out double median, out double sigma, out double low)
        {
            List<float> values = new List<float>(gw * gh);
            for (int r = 0; r < gh; r++)
            {
                for (int c = 0; c < gw; c++)
                {
                    if (blocked[r, c]) continue;
                    float v = absHeight[r, c];
                    if (v <= tstd) values.Add(v);
                }
            }
            if (values.Count < 16)
            {
                values.Clear();
                for (int r = 0; r < gh; r++)
                    for (int c = 0; c < gw; c++)
                        if (!blocked[r, c]) values.Add(absHeight[r, c]);
            }
            if (values.Count == 0)
            {
                median = 0;
                sigma = 0;
                low = tstd > 0 ? 0.5 * tstd : 0;
                return;
            }
            median = MedianOf(values);
            List<float> deviations = new List<float>(values.Count);
            for (int i = 0; i < values.Count; i++)
                deviations.Add((float)Math.Abs(values[i] - median));
            double mad = MedianOf(deviations);
            sigma = 1.4826 * mad;
            if (tstd <= 0)
            {
                low = 0;
                return;
            }
            // 低阈值必须严格落在 (0, tstd) 内：下限与上限都随标准阈值缩放
            double floor = Math.Min(MinBackgroundFloor, 0.5 * tstd);
            double cap = BackgroundCapRatio * tstd;
            low = median + BackgroundSigmaMultiplier * sigma;
            if (low < floor) low = floor;
            if (low > cap) low = cap;
            if (low >= tstd) low = 0.5 * tstd;
            if (low < 0) low = 0;
        }

        private static double MedianOf(List<float> values)
        {
            int count = values.Count;
            if (count == 0) return 0;
            float[] arr = values.ToArray();
            Array.Sort(arr);
            if ((count & 1) == 1) return arr[count / 2];
            return ((double)arr[count / 2 - 1] + arr[count / 2]) * 0.5;
        }

        private static bool[] ExtractFlat(float[,] absHeight, bool[,] blocked, int gw, int gh, float[] flatH)
        {
            bool[] flatBlocked = new bool[gw * gh];
            for (int r = 0; r < gh; r++)
            {
                for (int c = 0; c < gw; c++)
                {
                    int idx = r * gw + c;
                    flatH[idx] = absHeight[r, c];
                    flatBlocked[idx] = blocked[r, c];
                }
            }
            return flatBlocked;
        }

        private static bool IsDiagonalBlocked(bool[] blocked, int gw, int r, int c, int nr, int nc)
        {
            if (blocked != null)
            {
                if (blocked[r * gw + nc]) return true;
                if (blocked[nr * gw + c]) return true;
            }
            return false;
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

        private static void UnionComponents(int[] dsuParent, int[] peakCell, int[] peakParentCell,
            double[] peakSaddle, float[] flatH, int a, int b, double saddle)
        {
            int ra = FindRoot(dsuParent, a);
            int rb = FindRoot(dsuParent, b);
            if (ra == rb) return;
            int pa = peakCell[ra];
            int pb = peakCell[rb];
            float ha = flatH[pa];
            float hb = flatH[pb];
            bool aWins = ha > hb || (ha == hb && pa < pb);
            if (!aWins)
            {
                int tmpRoot = ra;
                ra = rb;
                rb = tmpRoot;
                int tmpPeak = pa;
                pa = pb;
                pb = tmpPeak;
            }
            // ra/pCell[ra] 为更高峰，rb 对应峰在当前鞍点高度并入更高峰。
            peakParentCell[pb] = pa;
            peakSaddle[pb] = saddle;
            dsuParent[rb] = ra;
        }

        /// <summary>沿峰死亡链向上查找：持续量足够且峰值超过标准阈值的最近祖先峰，即为该峰所属缺陷组。</summary>
        private static int ResolveGroupRoot(int peakCellIdx, int[] peakParentCell, double[] peakSaddle,
            float[] flatH, double tstd, double tau)
        {
            int cur = peakCellIdx;
            while (cur >= 0)
            {
                double h = flatH[cur];
                int parent = peakParentCell[cur];
                if (parent < 0) return h > tstd ? cur : -1;
                double saddle = peakSaddle[cur];
                double persistence = h - saddle;
                // 鞍点高于标准阈值说明两峰在标准阈值以上已经连通，必须并入更高峰；
                // 鞍点低于标准阈值时才按峰-鞍持续量判断是否为独立缺陷。
                if (h > tstd && saddle <= tstd && persistence >= tau) return cur;
                cur = parent;
            }
            return -1;
        }

        private static GrayHillDefectResult BuildResultFromLabels(GraySurfaceData data, float[] flatH,
            int[] labelsFlat, int gw, int gh, long minAreaPx2)
        {
            int maxId = 0;
            for (int i = 0; i < labelsFlat.Length; i++)
            {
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
                for (int c = 0; c < gw; c++)
                {
                    int idx = r * gw + c;
                    int id = labelsFlat[idx];
                    if (id <= 0 || id >= size) continue;
                    hillCells[id]++;
                    areaPx2[id] += (long)(colEnd[c] - colStart[c] + 1) * (rowEnd[r] - rowStart[r] + 1);
                    if (r < minRow[id]) minRow[id] = r;
                    if (r > maxRow[id]) maxRow[id] = r;
                    if (c < minCol[id]) minCol[id] = c;
                    if (c > maxCol[id]) maxCol[id] = c;
                    double h = flatH[idx];
                    if (h > peakHeight[id])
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

        /// <summary>按高度最大优先的二叉堆，用于记号分水岭泛洪。</summary>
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
