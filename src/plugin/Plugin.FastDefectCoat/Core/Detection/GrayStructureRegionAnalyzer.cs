using System;
using System.Collections.Generic;
using System.Threading;
using Plugin.FastDefectCoat.Core.Visualization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 基于方向无关结构证据的区域分析器：
    /// 1) 脊线/斑分别按局部极大平台产生种子，要求显著性与跨截面真实灰度落差、线支持长度；
    /// 2) 生长过程固定极性/结构类型，只允许同极性连通；脊线要求切线连续并限制最大转角；
    /// 3) 弱延伸段不能仅凭连通并入强种子区域，避免弱横带被贴边亮缺陷吞并。
    /// </summary>
    internal static class GrayStructureRegionAnalyzer
    {
        [ThreadStatic] private static int[] tlsLabels;
        [ThreadStatic] private static sbyte[] tlsPolarity;
        [ThreadStatic] private static float[] tlsAbsH;
        [ThreadStatic] private static float[] tlsElev;
        [ThreadStatic] private static bool[] tlsIsMaxCell;
        [ThreadStatic] private static bool[] tlsVisited;
        [ThreadStatic] private static int[] tlsQueue;
        [ThreadStatic] private static List<int> tlsSeedPolarity;
        [ThreadStatic] private static List<int> tlsSeedType;
        [ThreadStatic] private static List<double> tlsSeedPeakAbs;
        [ThreadStatic] private static int[] tlsHeapBuf;
        /// <summary>线状种子最小跨截面真实灰度落差（工作灰度级）。</summary>
        public const double MinLineSeedContrastGray = 2.0;
        /// <summary>上下贴边强局部边缘缺陷最小灰度落差（工作灰度级，保留原有强贴边判定）。</summary>
        public const double BorderLineSeedContrastGray = 20.0;
        /// <summary>上下贴边长带最小沿线支持长度。</summary>
        public const double BorderLineSeedMinSupport = 18.0;
        /// <summary>贴边长脊线判定：沿线支持长度下限（工作像素，与边界延拓抑制带一致）。</summary>
        public const double BorderAlignedLongSupport = 16.0;
        /// <summary>贴边长脊线判定：切线方向与边界平行的 |cos2θ| 下限（约 ±30° 内）。</summary>
        public const double BorderAlignedCos2 = 0.5;
        /// <summary>贴左右边界线状种子的未饱和显著性下限（z，等于饱和参考 ZRef=17.1）：替代原固定 20 灰度落差门限，抑制边缘弱起伏。</summary>
        public const double BorderLineSeedMinRawZ = GrayAnomalyEnhancer.ZRef;
        /// <summary>长弱脊线剔除：沿线支持长度下限（工作像素）。</summary>
        public const double LongWeakRidgeMinSupport = 30.0;
        /// <summary>长弱脊线剔除：方向一致性下限（留出生产/评测两种亮度噪声配置下的一致性波动）。</summary>
        public const double LongWeakRidgeMinCoherence = 0.6;
        /// <summary>长弱脊线剔除：真实灰度落差上限（工作灰度级），低于此值视为带状照明起伏。</summary>
        public const double LongWeakRidgeMaxContrastGray = 6.0;
        /// <summary>长弱脊线剔除：仅针对最粗匹配尺度（尺度索引 3，即线尺度 sigma=4.2 工作像素）的宽缓起伏。</summary>
        public const double LongWeakRidgeMinScale = 2.5;
        /// <summary>长弱脊线剔除：未饱和显著性上限（z）。仅剔除极弱的长带（如 876 中部长亮带 z≈9.1~9.5），保留 z≥9.8 的弱缺陷。</summary>
        public const double LongWeakRidgeMaxRawZ = 9.8;
        /// <summary>斑种子最小真实灰度落差（工作灰度级）。</summary>
        public const double MinBlobSeedContrastGray = 2.5;
        /// <summary>线状种子最小沿线支持长度（工作像素）。</summary>
        public const double MinLineSeedSupport = 2.5;
        /// <summary>线状生长最小沿线支持长度（工作像素）。</summary>
        public const double MinLineGrowSupport = 1.5;
        /// <summary>方向确定性门限，低于该值视为交叉/噪声允许通过。</summary>
        public const double OrientationMinCoherence = 0.35;
        /// <summary>相邻网格步允许的最大切线转角（度）。</summary>
        public const double MaxGrowTurnDegrees = 45.0;
        /// <summary>弱延伸段并入强种子区域时相对种子峰值的最小高度比例。</summary>
        public const double GrowRelativeMin = 0.35;
        /// <summary>线状生长格最小支持比（沿线响应一致性）。</summary>
        public const double MinLineGrowSupportRatio = 0.5;

        private static readonly int[] NeighborDr = { -1, -1, -1, 0, 0, 1, 1, 1 };
        private static readonly int[] NeighborDc = { -1, 0, 1, -1, 1, -1, 0, 1 };

        private sealed class CellHeap
        {
            private readonly float[] keys;
            private int[] heap;
            private int count;

            public CellHeap(float[] keys, int capacity, int[] buffer = null)
            {
                this.keys = keys;
                int need = Math.Max(4, capacity);
                heap = buffer != null && buffer.Length >= need ? buffer : new int[need];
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

        public static int[] Detect(GraySurfaceData data, float[] signedH, bool[] blocked,
            int gw, int gh, double low, double tstd, CancellationToken cancellationToken,
            GrayHillMergeDiagnostics diagnostics, GrayHillDefectOptions hillOptions = null)
        {
            int n = gw * gh;
            int[] labels = tlsLabels;
            if (labels == null || labels.Length != n) { labels = new int[n]; tlsLabels = labels; }
            Array.Clear(labels, 0, n);
            GrayStructureGrid grid = data == null ? null : data.StructureGrid;
            if (grid == null || signedH == null || gw <= 0 || gh <= 0)
                return labels;
            float[,] coarseHeight = grid.CoarseBlobHeight;
            float[,] coarseContrast = grid.CoarseBlobContrast;
            float[,] coarseScale = grid.CoarseBlobScale;
            bool[,] hasCoarse = grid.HasCoarseBlob;
            bool hasCoarseEvidence = hasCoarse != null && coarseHeight != null && coarseContrast != null
                && hasCoarse.GetLength(0) >= gh && hasCoarse.GetLength(1) >= gw
                && coarseHeight.GetLength(0) >= gh && coarseHeight.GetLength(1) >= gw
                && coarseContrast.GetLength(0) >= gh && coarseContrast.GetLength(1) >= gw;
            double minLineSeedContrast = hillOptions == null ? MinLineSeedContrastGray : hillOptions.MinLineSeedContrastGray;
            if (double.IsNaN(minLineSeedContrast) || double.IsInfinity(minLineSeedContrast) || minLineSeedContrast < 0)
                minLineSeedContrast = MinLineSeedContrastGray;
            double minBlobSeedContrast = hillOptions == null ? MinBlobSeedContrastGray : hillOptions.MinBlobSeedContrastGray;
            if (double.IsNaN(minBlobSeedContrast) || double.IsInfinity(minBlobSeedContrast) || minBlobSeedContrast < 0)
                minBlobSeedContrast = MinBlobSeedContrastGray;

            sbyte[] polarity = tlsPolarity;
            if (polarity == null || polarity.Length != n) { polarity = new sbyte[n]; tlsPolarity = polarity; }
            Array.Clear(polarity, 0, n);
            float[] absH = tlsAbsH;
            if (absH == null || absH.Length != n) { absH = new float[n]; tlsAbsH = absH; }
            float[] elev = tlsElev;
            if (elev == null || elev.Length != n) { elev = new float[n]; tlsElev = elev; }
            Array.Clear(elev, 0, n);
            for (int i = 0; i < n; i++)
            {
                if (blocked[i])
                {
                    absH[i] = 0f;
                    continue;
                }
                float h = signedH[i];
                float ah = Math.Abs(h);
                absH[i] = ah;
                if (ah <= (float)low) continue;
                polarity[i] = h > 0 ? (sbyte)1 : (sbyte)-1;
                elev[i] = ah;
            }

            bool[] isMaxCell = tlsIsMaxCell;
            if (isMaxCell == null || isMaxCell.Length != n) { isMaxCell = new bool[n]; tlsIsMaxCell = isMaxCell; }
            Array.Clear(isMaxCell, 0, n);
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

            bool[] visited = tlsVisited;
            if (visited == null || visited.Length != n) { visited = new bool[n]; tlsVisited = visited; }
            Array.Clear(visited, 0, n);
            int[] queue = tlsQueue;
            if (queue == null || queue.Length != n) { queue = new int[n]; tlsQueue = queue; }
            List<int> seedPolarity = tlsSeedPolarity;
            if (seedPolarity == null) { seedPolarity = new List<int>(); tlsSeedPolarity = seedPolarity; }
            seedPolarity.Clear();
            List<int> seedType = tlsSeedType;
            if (seedType == null) { seedType = new List<int>(); tlsSeedType = seedType; }
            seedType.Clear();
            List<double> seedPeakAbs = tlsSeedPeakAbs;
            if (seedPeakAbs == null) { seedPeakAbs = new List<double>(); tlsSeedPeakAbs = seedPeakAbs; }
            seedPeakAbs.Clear();
            int seedCount = 0;
            for (int start = 0; start < n; start++)
            {
                if ((start & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!isMaxCell[start] || visited[start]) continue;
                int head = 0, tail = 0;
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
                if (plateau <= tstd) continue;
                // 台地代表格：优先取未饱和原始响应 |z| 最大的格（饱和高度并列时不再取行序首格），其次取结构灰度落差最大的格
                int peakCell = queue[0];
                float[,] rawGrid = data.DetectRawSnr;
                bool hasRawGrid = rawGrid != null && rawGrid.GetLength(0) >= gh && rawGrid.GetLength(1) >= gw;
                double bestRaw = -1;
                double bestContrast = -1;
                for (int i = 0; i < tail; i++)
                {
                    int ci = queue[i];
                    int cr = ci / gw;
                    int cc = ci - cr * gw;
                    double raw = 0;
                    if (hasRawGrid)
                    {
                        double rv = rawGrid[cr, cc];
                        if (!double.IsNaN(rv) && !double.IsInfinity(rv)) raw = Math.Abs(rv);
                    }
                    double contrast = Math.Max(Math.Abs(grid.LineContrast[cr, cc]), Math.Abs(grid.BlobContrast[cr, cc]));
                    if (raw > bestRaw + 1e-9
                        || (Math.Abs(raw - bestRaw) <= 1e-9 && contrast > bestContrast + 1e-9))
                    {
                        bestRaw = raw;
                        bestContrast = contrast;
                        peakCell = ci;
                    }
                }
                int pr = peakCell / gw;
                int pc = peakCell - pr * gw;
                if (grid.Width != gw || grid.Height != gh) continue;
                byte seedTypeValue = 0;
                if (hasCoarseEvidence)
                {
                    bool fineLine = false, fineBlob = false, coarseBlob = false;
                    if (grid.HasStructure[pr, pc])
                    {
                        byte ft = grid.DominantType[pr, pc];
                        if (ft == 1 && Math.Abs(grid.LineHeight[pr, pc]) >= tstd - 1e-6)
                        {
                            double contrast = Math.Abs(grid.LineContrast[pr, pc]);
                            double support = grid.SupportLength[pr, pc];
                            bool nearSideBorder = pc < 4 || pc >= gw - 4;
                            bool nearTopBottom = pr < 4 || pr >= gh - 4;
                            double peakRawZ = hasRawGrid ? bestRaw : plateau * GrayAnomalyEnhancer.ZRef;
                            bool ok = true;
                            if (nearSideBorder)
                            {
                                if (contrast < BorderLineSeedContrastGray && peakRawZ < BorderLineSeedMinRawZ) ok = false;
                            }
                            else if (nearTopBottom)
                            {
                                bool strongEdge = contrast >= BorderLineSeedContrastGray;
                                bool longBand = support >= BorderLineSeedMinSupport
                                    && contrast >= minLineSeedContrast;
                                if (!strongEdge && !longBand) ok = false;
                                if (ok && !strongEdge && IsBorderAlignedLongRidge(grid, pr, pc, gw, gh)
                                    && peakRawZ < BorderLineSeedMinRawZ)
                                    ok = false;
                            }
                            else if (contrast < minLineSeedContrast)
                            {
                                ok = false;
                            }
                            if (ok && support >= LongWeakRidgeMinSupport && grid.Coherence[pr, pc] >= LongWeakRidgeMinCoherence
                                && grid.LineScale[pr, pc] >= LongWeakRidgeMinScale
                                && contrast < LongWeakRidgeMaxContrastGray && peakRawZ < LongWeakRidgeMaxRawZ)
                                ok = false;
                            if (ok && support < MinLineSeedSupport) ok = false;
                            fineLine = ok;
                        }
                        else if (ft == 2 && Math.Abs(grid.BlobHeight[pr, pc]) >= tstd - 1e-6)
                        {
                            if (Math.Abs(grid.BlobContrast[pr, pc]) >= minBlobSeedContrast) fineBlob = true;
                        }
                    }
                    if (!fineLine && !fineBlob && hasCoarse[pr, pc]
                        && Math.Abs(coarseHeight[pr, pc]) >= tstd - 1e-6
                        && ((coarseHeight[pr, pc] > 0) ? (sbyte)1 : (sbyte)-1) == pol)
                        coarseBlob = true;
                    if (fineLine) seedTypeValue = 1;
                    else if (fineBlob || coarseBlob) seedTypeValue = 2;
                    if (seedTypeValue == 0) continue;
                }
                else
                {
                    if (!grid.HasStructure[pr, pc]) continue;
                    byte type = grid.DominantType[pr, pc];
                    if (type == 0) continue;
                    if (type == 1)
                    {
                        double contrast = Math.Abs(grid.LineContrast[pr, pc]);
                        double support = grid.SupportLength[pr, pc];
                        bool nearSideBorder = pc < 4 || pc >= gw - 4;
                        bool nearTopBottom = pr < 4 || pr >= gh - 4;
                        double peakRawZ = hasRawGrid ? bestRaw : plateau * GrayAnomalyEnhancer.ZRef;
                        if (nearSideBorder)
                        {
                            if (contrast < BorderLineSeedContrastGray && peakRawZ < BorderLineSeedMinRawZ) continue;
                        }
                        else if (nearTopBottom)
                        {
                            bool strongEdge = contrast >= BorderLineSeedContrastGray;
                            bool longBand = support >= BorderLineSeedMinSupport
                                && contrast >= minLineSeedContrast;
                            if (!strongEdge && !longBand) continue;
                            if (!strongEdge && IsBorderAlignedLongRidge(grid, pr, pc, gw, gh)
                                && peakRawZ < BorderLineSeedMinRawZ)
                                continue;
                        }
                        else if (contrast < minLineSeedContrast)
                        {
                            continue;
                        }
                        if (support >= LongWeakRidgeMinSupport && grid.Coherence[pr, pc] >= LongWeakRidgeMinCoherence
                            && grid.LineScale[pr, pc] >= LongWeakRidgeMinScale
                            && contrast < LongWeakRidgeMaxContrastGray && peakRawZ < LongWeakRidgeMaxRawZ)
                            continue;
                        if (support < MinLineSeedSupport) continue;
                    }
                    else
                    {
                        if (Math.Abs(grid.BlobContrast[pr, pc]) < minBlobSeedContrast) continue;
                    }
                    seedTypeValue = type;
                }
                seedCount++;
                seedPolarity.Add(pol);
                seedType.Add(seedTypeValue);
                seedPeakAbs.Add(plateau);
                for (int i = 0; i < tail; i++) labels[queue[i]] = seedCount;
            }
            if (diagnostics != null) diagnostics.SeedBlocks = seedCount;
            if (seedCount == 0) return labels;

            // 高度优先泛洪：同极性 + 结构类型一致 + 切线连续（交叉/低确定性放宽）
            int heapNeed = Math.Max(4, n + seedCount);
            int[] heapBuf = tlsHeapBuf;
            if (heapBuf == null || heapBuf.Length < heapNeed) { heapBuf = new int[heapNeed]; tlsHeapBuf = heapBuf; }
            CellHeap heap = new CellHeap(absH, heapNeed, heapBuf);
            for (int i = 0; i < n; i++)
                if (labels[i] > 0) heap.Push(i);
            double maxCosTurn = Math.Cos(2.0 * MaxGrowTurnDegrees * Math.PI / 180.0);
            while (heap.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int cur = heap.Pop();
                int label = labels[cur];
                sbyte labelPol = (sbyte)seedPolarity[label - 1];
                int labelType = seedType[label - 1];
                double growFloor = Math.Max(low, seedPeakAbs[label - 1] * GrowRelativeMin);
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
                    if (labels[nidx] != 0 || blocked[nidx]) continue;
                    if (polarity[nidx] != labelPol) continue;
                    if (absH[nidx] < (float)growFloor) continue;
                    if (hasCoarseEvidence)
                    {
                        bool hasFine = grid.HasStructure[nr, nc];
                        bool hasCoarseCell = hasCoarse[nr, nc];
                        if (!hasFine && !hasCoarseCell) continue;
                        byte ntype = hasFine ? grid.DominantType[nr, nc] : (byte)2;
                        double lineWeight = hasFine ? Math.Abs(grid.LineHeight[nr, nc]) : 0.0;
                        double blobWeight = Math.Max(hasFine ? Math.Abs(grid.BlobHeight[nr, nc]) : 0.0,
                            hasCoarseCell ? Math.Abs(coarseHeight[nr, nc]) : 0.0);
                        if (labelType == 1)
                        {
                            if (!hasFine) continue;
                            if (ntype != 1 && lineWeight < blobWeight * 0.8) continue;
                            if (grid.SupportLength[nr, nc] < MinLineGrowSupport) continue;
                            if (grid.SupportRatio[nr, nc] < MinLineGrowSupportRatio) continue;
                            double c2a = grid.OrientationCos2[r, c], s2a = grid.OrientationSin2[r, c];
                            double c2b = grid.OrientationCos2[nr, nc], s2b = grid.OrientationSin2[nr, nc];
                            if (grid.Coherence[r, c] >= OrientationMinCoherence
                                && grid.Coherence[nr, nc] >= OrientationMinCoherence)
                            {
                                double dot = c2a * c2b + s2a * s2b;
                                if (dot < maxCosTurn) continue;
                            }
                        }
                        else
                        {
                            if (ntype == 1 && blobWeight < lineWeight * 0.8) continue;
                        }
                    }
                    else
                    {
                        if (!grid.HasStructure[nr, nc]) continue;
                        byte ntype = grid.DominantType[nr, nc];
                        double lineWeight = Math.Abs(grid.LineHeight[nr, nc]);
                        double blobWeight = Math.Abs(grid.BlobHeight[nr, nc]);
                        if (labelType == 1)
                        {
                            if (ntype != 1 && lineWeight < blobWeight * 0.8) continue;
                            if (grid.SupportLength[nr, nc] < MinLineGrowSupport) continue;
                            if (grid.SupportRatio[nr, nc] < MinLineGrowSupportRatio) continue;
                            double c2a = grid.OrientationCos2[r, c], s2a = grid.OrientationSin2[r, c];
                            double c2b = grid.OrientationCos2[nr, nc], s2b = grid.OrientationSin2[nr, nc];
                            if (grid.Coherence[r, c] >= OrientationMinCoherence
                                && grid.Coherence[nr, nc] >= OrientationMinCoherence)
                            {
                                double dot = c2a * c2b + s2a * s2b;
                                if (dot < maxCosTurn) continue;
                            }
                        }
                        else
                        {
                            if (ntype == 1 && blobWeight < lineWeight * 0.8) continue;
                        }
                    }
                    labels[nidx] = label;
                    heap.Push(nidx);
                }
            }
            return labels;
        }

        /// <summary>
        /// 贴边长脊线判定：靠近 ROI 边界、沿线支持足够长、方向确定且切线主要平行于所在边界（左右边看竖直、上下边看水平），
        /// 视为 ROI 边缘/照明滚降而非局部缺陷。
        /// </summary>
        private static bool IsBorderAlignedLongRidge(GrayStructureGrid grid, int pr, int pc, int gw, int gh)
        {
            if (grid == null) return false;
            bool nearSide = pc < 4 || pc >= gw - 4;
            bool nearTopBottom = pr < 4 || pr >= gh - 4;
            if (!nearSide && !nearTopBottom) return false;
            if (grid.SupportLength[pr, pc] < BorderAlignedLongSupport) return false;
            if (grid.Coherence[pr, pc] < OrientationMinCoherence) return false;
            double c2 = grid.OrientationCos2[pr, pc];
            if (nearSide && -c2 >= BorderAlignedCos2) return true;
            if (nearTopBottom && c2 >= BorderAlignedCos2) return true;
            return false;
        }

        private static bool IsDiagonalBlocked(bool[] blocked, int gw, int r, int c, int nr, int nc)
        {
            if (blocked == null) return false;
            return blocked[r * gw + nc] || blocked[nr * gw + c];
        }
    }
}
