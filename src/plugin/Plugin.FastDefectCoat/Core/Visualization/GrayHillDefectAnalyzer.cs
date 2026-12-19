using System;
using System.Collections.Generic;
using System.Threading;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 山丘缺陷判定参数：仅保留业务语义的标准阈值；低阈值与区域合并由分析器根据当前高度场自动推导。
    /// </summary>
    public sealed class GrayHillDefectOptions
    {
        /// <summary>标准阈值 [0,1]：|h| 严格大于该值的峰才可能成为缺陷种子。</summary>
        public double StandardThreshold { get; set; } = 0.5;
        /// <summary>最小面积（源像素²），区域总面积严格大于该值才判定为缺陷；0=不限制。</summary>
        public long MinAreaPx2 { get; set; } = 0;
    }

    /// <summary>单个山丘缺陷区域元数据。</summary>
    public sealed class GrayHillDefectRegion
    {
        public int Id { get; set; }
        public int TotalCells { get; set; }
        public int HillCells { get; set; }
        public int BridgeCells { get; set; }
        public double PeakHeight { get; set; }
        public int PeakRow { get; set; }
        public int PeakCol { get; set; }
        public int MinRow { get; set; }
        public int MaxRow { get; set; }
        public int MinCol { get; set; }
        public int MaxCol { get; set; }
        /// <summary>区域覆盖的源像素总面积。</summary>
        public long AreaPx2 { get; set; }
    }

    /// <summary>山丘缺陷判定结果：Labels[行,列] 0=非缺陷，1..N=缺陷区域编号。</summary>
    public sealed class GrayHillDefectResult
    {
        public int GridWidth { get; set; }
        public int GridHeight { get; set; }
        public int[,] Labels { get; set; }
        public List<GrayHillDefectRegion> Regions { get; set; } = new List<GrayHillDefectRegion>();
        public int RegionCount => Regions == null ? 0 : Regions.Count;
        /// <summary>本次判定自动推导出的背景低阈值（用于诊断显示）。</summary>
        public double AdaptiveLowThreshold { get; set; }

        public static GrayHillDefectResult Empty(int gridWidth, int gridHeight)
        {
            int gw = Math.Max(0, gridWidth);
            int gh = Math.Max(0, gridHeight);
            return new GrayHillDefectResult
            {
                GridWidth = gw,
                GridHeight = gh,
                Labels = new int[gh, gw],
                Regions = new List<GrayHillDefectRegion>()
            };
        }
    }

    /// <summary>
    /// 山丘缺陷判定（自适应滞回）：以 |h| 为地形高度，标准阈值选出缺陷种子；
    /// 低阈值从当前高度场背景分布自动推导（有效非种子格 |h| 中值 + 3×1.4826×MAD），
    /// 在 |h| &gt; 低阈值的连通分量中保留含种子的分量作为缺陷区域。
    /// 屏蔽/无效格不参与判定且阻断连通；不再使用固定最小阈值与区间 R。
    /// </summary>
    public static class GrayHillDefectAnalyzer
    {
        private const int BackgroundSigmaMultiplier = 3;
        private const double MinBackgroundFloor = 1e-4;
        private const double BackgroundCapRatio = 0.85;

        private static readonly int[] NeighborDr = { -1, -1, -1, 0, 0, 1, 1, 1 };
        private static readonly int[] NeighborDc = { -1, 0, 1, -1, 1, -1, 0, 1 };

        public static GrayHillDefectResult Detect(GraySurfaceData data, GrayHillDefectOptions options,
            CancellationToken cancellationToken = default(CancellationToken))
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
                        else flatH[idx] = (float)Math.Abs(v);
                    }
                    blocked[idx] = b;
                }
            }

            double low = EstimateBackgroundLow(flatH, blocked, tstd, cancellationToken);
            int[] labelsFlat = new int[n];
            bool[] visited = new bool[n];
            int[] queue = new int[n];
            int regionId = 0;
            for (int start = 0; start < n; start++)
            {
                if ((start & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (visited[start] || blocked[start] || flatH[start] <= low) continue;
                int head = 0;
                int tail = 0;
                queue[tail++] = start;
                visited[start] = true;
                double peak = 0;
                while (head < tail)
                {
                    if ((head & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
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
                            && IsDiagonalBlocked(blocked, gw, r, c, nr, nc)) continue;
                        int nidx = nr * gw + nc;
                        if (visited[nidx] || blocked[nidx] || flatH[nidx] <= low) continue;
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

            GrayHillDefectResult result = BuildResult(data, flatH, labelsFlat, gw, gh, minAreaPx2, cancellationToken);
            result.AdaptiveLowThreshold = low;
            return result;
        }

        /// <summary>
        /// 自适应背景低阈值：仅统计有效非种子格（|h| ≤ 标准阈值）的 |h|，
        /// 取中值 + 3×1.4826×MAD，限制在 (0, 标准阈值) 内。
        /// </summary>
        private static double EstimateBackgroundLow(float[] flatH, bool[] blocked, double tstd,
            CancellationToken cancellationToken)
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
            double floor = Math.Min(MinBackgroundFloor, 0.5 * tstd);
            double cap = BackgroundCapRatio * tstd;
            double low = median + BackgroundSigmaMultiplier * sigma;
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
    }
}
