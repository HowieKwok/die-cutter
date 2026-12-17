using System;
using System.Collections.Generic;
using System.Threading;

namespace Plugin.BatchDefectCoat.Core.Visualization
{
    /// <summary>山丘缺陷判定参数：阈值均为 [0,1] 归一化高度，R 为 ROI 源像素区间。</summary>
    public sealed class GrayHillDefectOptions
    {
        public double StandardThreshold { get; set; } = 0.5;
        public double MinThreshold { get; set; } = 0.25;
        public int IntervalPx { get; set; } = 10;
        /// <summary>最小面积（源像素²），区域总面积严格大于该值才判定为缺陷；0=不限制。</summary>
        public long MinAreaPx2 { get; set; } = 0;
    }

    /// <summary>三维统计图窗口本地参数（仅窗口内生效，不写入检测参数与主界面）。</summary>
    public sealed class GraySurfaceViewSettings
    {
        public bool EnableHillDefectJudge { get; set; }
        public double Contrast { get; set; } = GrayFeatureEnhancer.DefaultContrast;
        public double StandardThreshold { get; set; } = 0.5;
        public double MinThreshold { get; set; } = 0.25;
        public int IntervalPx { get; set; } = 10;
        public long MinAreaPx2 { get; set; }

        public GrayHillDefectOptions ToHillOptions()
        {
            return new GrayHillDefectOptions
            {
                StandardThreshold = StandardThreshold,
                MinThreshold = MinThreshold,
                IntervalPx = IntervalPx,
                MinAreaPx2 = MinAreaPx2
            };
        }
    }

    /// <summary>供主图叠加显示的合并缺陷区域矩形快照（整图像素坐标，行优先水平连续段）。</summary>
    public sealed class GrayHillDefectOverlay
    {
        public int RegionCount { get; set; }
        public List<RoiRect> Rectangles { get; set; } = new List<RoiRect>();

        public static GrayHillDefectOverlay Build(GraySurfaceData data, GrayHillDefectResult result)
        {
            if (data == null || result == null || result.Labels == null || result.RegionCount <= 0)
                return null;
            int gw = data.GridWidth;
            int gh = data.GridHeight;
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            if (gw <= 0 || gh <= 0 || srcW <= 0 || srcH <= 0
                || result.Labels.GetLength(0) < gh || result.Labels.GetLength(1) < gw)
                return null;
            int[] colStart = new int[gw];
            int[] colEnd = new int[gw];
            int[] rowStart = new int[gh];
            int[] rowEnd = new int[gh];
            for (int gx = 0; gx < gw; gx++)
            {
                colStart[gx] = (int)((long)gx * srcW / gw);
                int end = (int)((long)(gx + 1) * srcW / gw) - 1;
                if (end < colStart[gx]) end = colStart[gx];
                if (end >= srcW) end = srcW - 1;
                colEnd[gx] = end;
            }
            for (int gy = 0; gy < gh; gy++)
            {
                rowStart[gy] = (int)((long)gy * srcH / gh);
                int end = (int)((long)(gy + 1) * srcH / gh) - 1;
                if (end < rowStart[gy]) end = rowStart[gy];
                if (end >= srcH) end = srcH - 1;
                rowEnd[gy] = end;
            }
            bool[,] masked = data.Masked;
            List<RoiRect> rects = new List<RoiRect>();
            for (int gy = 0; gy < gh; gy++)
            {
                int gx = 0;
                while (gx < gw)
                {
                    if (result.Labels[gy, gx] <= 0 || (masked != null && masked[gy, gx]))
                    {
                        gx++;
                        continue;
                    }
                    int startGx = gx;
                    while (gx < gw && result.Labels[gy, gx] > 0
                        && !(masked != null && masked[gy, gx]))
                        gx++;
                    rects.Add(new RoiRect(
                        data.SourceRow0 + rowStart[gy],
                        data.SourceCol0 + colStart[startGx],
                        data.SourceRow0 + rowEnd[gy],
                        data.SourceCol0 + colEnd[gx - 1]));
                }
            }
            if (rects.Count == 0) return null;
            return new GrayHillDefectOverlay
            {
                RegionCount = result.RegionCount,
                Rectangles = rects
            };
        }
    }

    /// <summary>单个合并后的山丘缺陷区域元数据。</summary>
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
        /// <summary>区域覆盖的源像素总面积（含低谷桥接格）。</summary>
        public long AreaPx2 { get; set; }
    }

    /// <summary>山丘缺陷判定结果：Labels[行,列] 0=非缺陷，1..N=合并缺陷区域编号。</summary>
    public sealed class GrayHillDefectResult
    {
        public int GridWidth { get; set; }
        public int GridHeight { get; set; }
        public int[,] Labels { get; set; }
        public List<GrayHillDefectRegion> Regions { get; set; } = new List<GrayHillDefectRegion>();
        public int RegionCount => Regions == null ? 0 : Regions.Count;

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
    /// 山丘缺陷判定：在统计图显示网格上按 |h| 取高/低双阈值，弱山丘集 W 构造距离 R 的格块邻域图，
    /// 保留含种子 (|h|>标准阈值) 的连通分量（等价单链接聚类/MST），并用最小生成树最近点对桥接低谷格。
    /// 屏蔽/无效格不参与判定且阻断跨屏蔽连线。
    /// </summary>
    public static class GrayHillDefectAnalyzer
    {
        /// <summary>区间 R 上界（源像素），防止极端参数导致候选枚举失控。</summary>
        public const int MaxIntervalPx = 2000;

        private struct CandidateEdge
        {
            public int CompA;
            public int CompB;
            public int CellA;
            public int CellB;
            public long DistSq;
        }

        public static GrayHillDefectResult Detect(GraySurfaceData data, GrayHillDefectOptions options,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (data == null)
                return GrayHillDefectResult.Empty(0, 0);
            int gw = data.GridWidth;
            int gh = data.GridHeight;
            float[,] heights = data.DetectHeights ?? data.Heights;
            if (gw <= 0 || gh <= 0 || heights == null
                || heights.GetLength(0) < gh || heights.GetLength(1) < gw)
                return GrayHillDefectResult.Empty(Math.Max(0, gw), Math.Max(0, gh));

            double tstd = NormalizeThreshold(options == null ? 0.5 : options.StandardThreshold, 0.5);
            double tmin = NormalizeThreshold(options == null ? 0.25 : options.MinThreshold, 0.25);
            if (tmin > tstd) tmin = tstd;
            int rPx = options == null ? 10 : options.IntervalPx;
            if (rPx < 0) rPx = 0;
            if (rPx > MaxIntervalPx) rPx = MaxIntervalPx;
            long minAreaPx2 = options == null ? 0 : options.MinAreaPx2;
            if (minAreaPx2 < 0) minAreaPx2 = 0;

            int srcW = data.SourceWidth > 0 ? data.SourceWidth : gw;
            int srcH = data.SourceHeight > 0 ? data.SourceHeight : gh;
            if (srcW < gw) srcW = gw;
            if (srcH < gh) srcH = gh;

            int[] colStart = new int[gw];
            int[] colEnd = new int[gw];
            int[] rowStart = new int[gh];
            int[] rowEnd = new int[gh];
            int[] colCell = new int[srcW];
            int[] rowCell = new int[srcH];
            BuildAxisBounds(gw, srcW, colStart, colEnd, colCell);
            BuildAxisBounds(gh, srcH, rowStart, rowEnd, rowCell);

            int cellCount = gw * gh;
            float[] absHeight = new float[cellCount];
            bool[] weak = new bool[cellCount];
            bool[] seed = new bool[cellCount];
            bool[,] masked = data.Masked;
            bool[] blocked = new bool[cellCount];
            bool hasBlocked = false;
            bool hasSeed = false;
            bool hasWeak = false;
            for (int r = 0; r < gh; r++)
            {
                if ((r & 31) == 0) cancellationToken.ThrowIfCancellationRequested();
                int rowOffset = r * gw;
                for (int c = 0; c < gw; c++)
                {
                    int idx = rowOffset + c;
                    if (masked != null && masked[r, c])
                    {
                        blocked[idx] = true;
                        hasBlocked = true;
                        continue;
                    }
                    float v = heights[r, c];
                    if (float.IsNaN(v) || float.IsInfinity(v))
                    {
                        blocked[idx] = true;
                        hasBlocked = true;
                        continue;
                    }
                    double a = Math.Abs((double)v);
                    absHeight[idx] = (float)a;
                    if (a > tmin) { weak[idx] = true; hasWeak = true; }
                    if (a > tstd) { seed[idx] = true; hasSeed = true; }
                }
            }
            if (!hasSeed || !hasWeak)
                return GrayHillDefectResult.Empty(gw, gh);

            if (rPx <= 0)
            {
                GrayHillDefectResult seedOnly = DetectSeedsOnly(absHeight, seed, blocked,
                    colStart, colEnd, rowStart, rowEnd, gw, gh, cancellationToken);
                return FilterByMinArea(seedOnly, minAreaPx2, gw, gh);
            }

            int[] comp = new int[cellCount];
            for (int i = 0; i < comp.Length; i++) comp[i] = -1;
            List<bool> compHasSeed = new List<bool>();
            int[] queue = new int[cellCount];
            int connectivity = rPx >= 2 ? 8 : 4;
            int compCount = 0;
            for (int start = 0; start < cellCount; start++)
            {
                if ((start & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!weak[start] || comp[start] >= 0) continue;
                int head = 0;
                int tail = 0;
                queue[tail++] = start;
                comp[start] = compCount;
                bool compSeed = false;
                while (head < tail)
                {
                    int cur = queue[head++];
                    if (seed[cur]) compSeed = true;
                    int r = cur / gw;
                    int c = cur - r * gw;
                    if (r > 0)
                    {
                        VisitWeak(weak, comp, compCount, queue, ref tail, cur - gw);
                        if (connectivity == 8)
                        {
                            if (c > 0) VisitWeakDiagonal(weak, comp, compCount, queue, ref tail, cur - gw - 1, r, c, r - 1, c - 1, blocked, gw);
                            if (c < gw - 1) VisitWeakDiagonal(weak, comp, compCount, queue, ref tail, cur - gw + 1, r, c, r - 1, c + 1, blocked, gw);
                        }
                    }
                    if (r < gh - 1)
                    {
                        VisitWeak(weak, comp, compCount, queue, ref tail, cur + gw);
                        if (connectivity == 8)
                        {
                            if (c > 0) VisitWeakDiagonal(weak, comp, compCount, queue, ref tail, cur + gw - 1, r, c, r + 1, c - 1, blocked, gw);
                            if (c < gw - 1) VisitWeakDiagonal(weak, comp, compCount, queue, ref tail, cur + gw + 1, r, c, r + 1, c + 1, blocked, gw);
                        }
                    }
                    if (c > 0) VisitWeak(weak, comp, compCount, queue, ref tail, cur - 1);
                    if (c < gw - 1) VisitWeak(weak, comp, compCount, queue, ref tail, cur + 1);
                }
                compHasSeed.Add(compSeed);
                compCount++;
            }
            if (compCount <= 0)
                return GrayHillDefectResult.Empty(gw, gh);

            List<int> boundary = new List<int>();
            for (int idx = 0; idx < cellCount; idx++)
            {
                if (!weak[idx]) continue;
                int r = idx / gw;
                int c = idx - r * gw;
                bool isBoundary = false;
                for (int dr = -1; dr <= 1 && !isBoundary; dr++)
                {
                    int nr = r + dr;
                    if (nr < 0 || nr >= gh) { isBoundary = true; break; }
                    for (int dc = -1; dc <= 1; dc++)
                    {
                        if (dr == 0 && dc == 0) continue;
                        int nc = c + dc;
                        if (nc < 0 || nc >= gw) { isBoundary = true; break; }
                        int nidx = nr * gw + nc;
                        if (!weak[nidx] || comp[nidx] != comp[idx]) { isBoundary = true; break; }
                    }
                }
                if (isBoundary) boundary.Add(idx);
            }

            int minCellW = int.MaxValue;
            for (int c = 0; c < gw; c++)
            {
                int w = colEnd[c] - colStart[c] + 1;
                if (w < minCellW) minCellW = w;
            }
            int minCellH = int.MaxValue;
            for (int r = 0; r < gh; r++)
            {
                int h = rowEnd[r] - rowStart[r] + 1;
                if (h < minCellH) minCellH = h;
            }
            int maxStepCol = rPx / Math.Max(1, minCellW) + 2;
            int maxStepRow = rPx / Math.Max(1, minCellH) + 2;
            if (maxStepCol > gw - 1) maxStepCol = gw - 1;
            if (maxStepRow > gh - 1) maxStepRow = gh - 1;
            long rSq = (long)rPx * rPx;
            int[] parent = new int[compCount];
            int[] rank = new int[compCount];
            for (int i = 0; i < compCount; i++) parent[i] = i;
            List<CandidateEdge> accepted = new List<CandidateEdge>();
            int remaining = compCount;

            // shortcut: 按格索引环逐环枚举并在所有弱分量连通后提前停止（近似全局距离序，变量格宽可能略偏序）；
            // 若极端场景下大量分量彼此超出 R 而无法提前收敛，会退化为扫到 R 对应最大环。
            int maxRing = Math.Max(maxStepRow, maxStepCol);
            List<int> offsetDr = new List<int>();
            List<int> offsetDc = new List<int>();
            List<CandidateEdge> ringEdges = new List<CandidateEdge>();
            Dictionary<long, CandidateEdge> ringMap = new Dictionary<long, CandidateEdge>();
            int[] compRoot = new int[compCount];
            for (int ring = 1; ring <= maxRing && remaining > 1; ring++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                offsetDr.Clear();
                offsetDc.Clear();
                if (ring <= maxStepRow)
                {
                    int dcLimit = Math.Min(ring, maxStepCol);
                    for (int dc = -dcLimit; dc <= dcLimit; dc++)
                    {
                        offsetDr.Add(ring);
                        offsetDc.Add(dc);
                    }
                }
                if (ring <= maxStepCol)
                {
                    int maxDr = Math.Min(ring - 1, maxStepRow);
                    for (int dr = 0; dr <= maxDr; dr++)
                    {
                        offsetDr.Add(dr);
                        offsetDc.Add(ring);
                        if (dr > 0)
                        {
                            offsetDr.Add(dr);
                            offsetDc.Add(-ring);
                        }
                    }
                }
                if (offsetDr.Count == 0) continue;
                for (int k = 0; k < compCount; k++) compRoot[k] = DsuFind(parent, k);
                ringMap.Clear();
                for (int bi = 0; bi < boundary.Count; bi++)
                {
                    if ((bi & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    int idx = boundary[bi];
                    int r = idx / gw;
                    int c = idx - r * gw;
                    int ca = comp[idx];
                    int rootA = compRoot[ca];
                    for (int oi = 0; oi < offsetDr.Count; oi++)
                    {
                        int rr = r + offsetDr[oi];
                        if (rr < 0 || rr >= gh) continue;
                        int cc = c + offsetDc[oi];
                        if (cc < 0 || cc >= gw) continue;
                        int idx2 = rr * gw + cc;
                        int cb = comp[idx2];
                        if (cb < 0 || cb == ca) continue;
                        if (compRoot[cb] == rootA) continue;
                        if (!TryNearestPixelPair(idx, idx2, gw, colStart, colEnd, rowStart, rowEnd,
                            out int x1, out int y1, out int x2, out int y2))
                            continue;
                        long dx = x2 - x1;
                        long dy = y2 - y1;
                        long d2 = dx * dx + dy * dy;
                        if (d2 > rSq) continue;
                        if (hasBlocked && TraceLine(x1, y1, x2, y2, colCell, rowCell, colStart, colEnd,
                            rowStart, rowEnd, gw, gh, blocked, null)) continue;
                        int lo = ca < cb ? ca : cb;
                        int hi = ca < cb ? cb : ca;
                        long key = ((long)lo << 32) | (uint)hi;
                        CandidateEdge edge = new CandidateEdge
                        {
                            CompA = lo,
                            CompB = hi,
                            CellA = idx,
                            CellB = idx2,
                            DistSq = d2
                        };
                        CandidateEdge exist;
                        if (!ringMap.TryGetValue(key, out exist) || d2 < exist.DistSq
                            || (d2 == exist.DistSq && (idx < exist.CellA
                                || (idx == exist.CellA && idx2 < exist.CellB))))
                            ringMap[key] = edge;
                    }
                }
                if (ringMap.Count == 0) continue;
                ringEdges.Clear();
                ringEdges.AddRange(ringMap.Values);
                ringEdges.Sort((a, b) =>
                {
                    int cmp = a.DistSq.CompareTo(b.DistSq);
                    if (cmp != 0) return cmp;
                    cmp = a.CellA.CompareTo(b.CellA);
                    if (cmp != 0) return cmp;
                    return a.CellB.CompareTo(b.CellB);
                });
                for (int i = 0; i < ringEdges.Count; i++)
                {
                    CandidateEdge edge = ringEdges[i];
                    if (DsuUnion(parent, rank, edge.CompA, edge.CompB))
                    {
                        accepted.Add(edge);
                        remaining--;
                    }
                }
            }

            // 桥线穿过第三个弱连通域时并入该连通域（桥接格不作为新种子扩张）
            List<int> pathScratch = new List<int>();
            for (int i = 0; i < accepted.Count; i++)
            {
                CandidateEdge edge = accepted[i];
                if (!TryNearestPixelPair(edge.CellA, edge.CellB, gw, colStart, colEnd, rowStart, rowEnd,
                    out int x1, out int y1, out int x2, out int y2))
                    continue;
                pathScratch.Clear();
                TraceLine(x1, y1, x2, y2, colCell, rowCell, colStart, colEnd, rowStart, rowEnd,
                    gw, gh, blocked, pathScratch);
                for (int p = 0; p < pathScratch.Count; p++)
                {
                    int cell = pathScratch[p];
                    int otherComp = comp[cell];
                    if (otherComp < 0) continue;
                    if (DsuFind(parent, otherComp) != DsuFind(parent, edge.CompA))
                        DsuUnion(parent, rank, edge.CompA, otherComp);
                }
            }

            bool[] rootActive = new bool[compCount];
            for (int k = 0; k < compCount; k++)
            {
                if (!compHasSeed[k]) continue;
                int root = DsuFind(parent, k);
                rootActive[root] = true;
            }
            int[] rootMin = new int[compCount];
            for (int i = 0; i < compCount; i++) rootMin[i] = int.MaxValue;
            for (int idx = 0; idx < cellCount; idx++)
            {
                if (!weak[idx]) continue;
                int root = DsuFind(parent, comp[idx]);
                if (idx < rootMin[root]) rootMin[root] = idx;
            }
            List<int> activeRoots = new List<int>();
            for (int k = 0; k < compCount; k++)
            {
                if (parent[k] == k && rootActive[k]) activeRoots.Add(k);
            }
            activeRoots.Sort((a, b) => rootMin[a].CompareTo(rootMin[b]));
            if (activeRoots.Count == 0)
                return GrayHillDefectResult.Empty(gw, gh);
            int[] rootLabel = new int[compCount];
            for (int i = 0; i < activeRoots.Count; i++) rootLabel[activeRoots[i]] = i + 1;

            int regionCount = activeRoots.Count;
            int[] hillCount = new int[regionCount + 1];
            int[] bridgeCount = new int[regionCount + 1];
            double[] peak = new double[regionCount + 1];
            int[] peakRow = new int[regionCount + 1];
            int[] peakCol = new int[regionCount + 1];
            int[] minRow = new int[regionCount + 1];
            int[] maxRow = new int[regionCount + 1];
            int[] minCol = new int[regionCount + 1];
            int[] maxCol = new int[regionCount + 1];
            long[] areaPx2 = new long[regionCount + 1];
            for (int i = 1; i <= regionCount; i++)
            {
                minRow[i] = int.MaxValue;
                minCol[i] = int.MaxValue;
                maxRow[i] = -1;
                maxCol[i] = -1;
            }
            int[,] labels = new int[gh, gw];
            for (int idx = 0; idx < cellCount; idx++)
            {
                if (!weak[idx]) continue;
                int root = DsuFind(parent, comp[idx]);
                int id = rootLabel[root];
                if (id <= 0) continue;
                int r = idx / gw;
                int c = idx - r * gw;
                labels[r, c] = id;
                hillCount[id]++;
                areaPx2[id] += (long)(colEnd[c] - colStart[c] + 1) * (rowEnd[r] - rowStart[r] + 1);
                UpdateMeta(id, r, c, absHeight[idx], peakRow, peakCol, minRow, maxRow, minCol, maxCol, peak);
            }
            for (int i = 0; i < accepted.Count; i++)
            {
                CandidateEdge edge = accepted[i];
                int root = DsuFind(parent, edge.CompA);
                int id = rootLabel[root];
                if (id <= 0) continue;
                if (!TryNearestPixelPair(edge.CellA, edge.CellB, gw, colStart, colEnd, rowStart, rowEnd,
                    out int x1, out int y1, out int x2, out int y2))
                    continue;
                pathScratch.Clear();
                TraceLine(x1, y1, x2, y2, colCell, rowCell, colStart, colEnd, rowStart, rowEnd,
                    gw, gh, blocked, pathScratch);
                for (int p = 0; p < pathScratch.Count; p++)
                {
                    int cell = pathScratch[p];
                    int r = cell / gw;
                    int c = cell - r * gw;
                    if (hasBlocked && blocked[cell]) continue;
                    if (labels[r, c] != 0) continue;
                    labels[r, c] = id;
                    bridgeCount[id]++;
                    areaPx2[id] += (long)(colEnd[c] - colStart[c] + 1) * (rowEnd[r] - rowStart[r] + 1);
                    UpdateMeta(id, r, c, absHeight[cell], peakRow, peakCol, minRow, maxRow, minCol, maxCol, peak);
                }
            }

            List<GrayHillDefectRegion> regions = new List<GrayHillDefectRegion>(regionCount);
            for (int i = 1; i <= regionCount; i++)
            {
                regions.Add(new GrayHillDefectRegion
                {
                    Id = i,
                    HillCells = hillCount[i],
                    BridgeCells = bridgeCount[i],
                    TotalCells = hillCount[i] + bridgeCount[i],
                    PeakHeight = peak[i],
                    PeakRow = peakRow[i],
                    PeakCol = peakCol[i],
                    MinRow = minRow[i] == int.MaxValue ? 0 : minRow[i],
                    MaxRow = maxRow[i],
                    MinCol = minCol[i] == int.MaxValue ? 0 : minCol[i],
                    MaxCol = maxCol[i],
                    AreaPx2 = areaPx2[i]
                });
            }
            return FilterByMinArea(new GrayHillDefectResult
            {
                GridWidth = gw,
                GridHeight = gh,
                Labels = labels,
                Regions = regions
            }, minAreaPx2, gw, gh);
        }

        private static GrayHillDefectResult FilterByMinArea(GrayHillDefectResult result, long minAreaPx2, int gw, int gh)
        {
            if (result == null || result.Regions == null || result.Regions.Count == 0 || minAreaPx2 <= 0)
                return result;
            int count = result.Regions.Count;
            int[] idMap = new int[count + 1];
            List<GrayHillDefectRegion> kept = new List<GrayHillDefectRegion>();
            for (int i = 0; i < count; i++)
            {
                GrayHillDefectRegion region = result.Regions[i];
                if (region == null) continue;
                if (region.AreaPx2 <= minAreaPx2) continue;
                int oldId = region.Id;
                region.Id = kept.Count + 1;
                if (oldId > 0 && oldId <= count) idMap[oldId] = region.Id;
                kept.Add(region);
            }
            if (kept.Count == count) return result;
            if (kept.Count == 0) return GrayHillDefectResult.Empty(gw, gh);
            int[,] newLabels = new int[gh, gw];
            int[,] labels = result.Labels;
            if (labels != null)
            {
                for (int r = 0; r < gh; r++)
                {
                    int rowOffset = r * gw;
                    for (int c = 0; c < gw; c++)
                    {
                        int oldId = labels[r, c];
                        if (oldId > 0 && oldId <= count)
                        {
                            int newId = idMap[oldId];
                            if (newId > 0) newLabels[r, c] = newId;
                        }
                    }
                }
            }
            return new GrayHillDefectResult
            {
                GridWidth = gw,
                GridHeight = gh,
                Labels = newLabels,
                Regions = kept
            };
        }

        private static GrayHillDefectResult DetectSeedsOnly(float[] absHeight, bool[] seed,
            bool[] blocked, int[] colStart, int[] colEnd, int[] rowStart, int[] rowEnd,
            int gw, int gh, CancellationToken cancellationToken)
        {
            int cellCount = gw * gh;
            int[] comp = new int[cellCount];
            for (int i = 0; i < comp.Length; i++) comp[i] = -1;
            int[] queue = new int[cellCount];
            int[,] labels = new int[gh, gw];
            List<GrayHillDefectRegion> regions = new List<GrayHillDefectRegion>();
            int nextId = 0;
            for (int start = 0; start < cellCount; start++)
            {
                if ((start & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!seed[start] || comp[start] >= 0) continue;
                int id = ++nextId;
                int head = 0;
                int tail = 0;
                queue[tail++] = start;
                comp[start] = 1;
                double peak = 0;
                int peakRow = 0, peakCol = 0, minRow = gh, maxRow = 0, minCol = gw, maxCol = 0;
                int count = 0;
                long areaPx2 = 0;
                while (head < tail)
                {
                    int cur = queue[head++];
                    int r = cur / gw;
                    int c = cur - r * gw;
                    labels[r, c] = id;
                    count++;
                    areaPx2 += (long)(colEnd[c] - colStart[c] + 1) * (rowEnd[r] - rowStart[r] + 1);
                    double a = absHeight[cur];
                    if (a > peak) { peak = a; peakRow = r; peakCol = c; }
                    if (r < minRow) minRow = r;
                    if (r > maxRow) maxRow = r;
                    if (c < minCol) minCol = c;
                    if (c > maxCol) maxCol = c;
                    for (int dr = -1; dr <= 1; dr++)
                    {
                        int nr = r + dr;
                        if (nr < 0 || nr >= gh) continue;
                        for (int dc = -1; dc <= 1; dc++)
                        {
                            if (dr == 0 && dc == 0) continue;
                            int nc = c + dc;
                            if (nc < 0 || nc >= gw) continue;
                            if (dr != 0 && dc != 0 && !CanDiagonalStep(blocked, gw, r, c, nr, nc)) continue;
                            int nidx = nr * gw + nc;
                            if (seed[nidx] && comp[nidx] < 0)
                            {
                                comp[nidx] = 1;
                                queue[tail++] = nidx;
                            }
                        }
                    }
                }
                regions.Add(new GrayHillDefectRegion
                {
                    Id = id,
                    HillCells = count,
                    BridgeCells = 0,
                    TotalCells = count,
                    PeakHeight = peak,
                    PeakRow = peakRow,
                    PeakCol = peakCol,
                    MinRow = minRow,
                    MaxRow = maxRow,
                    MinCol = minCol,
                    MaxCol = maxCol,
                    AreaPx2 = areaPx2
                });
            }
            return new GrayHillDefectResult
            {
                GridWidth = gw,
                GridHeight = gh,
                Labels = labels,
                Regions = regions
            };
        }

        private static double NormalizeThreshold(double value, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < 0) return 0;
            if (value > 1) return 1;
            return value;
        }

        private static void BuildAxisBounds(int gridSize, int sourceSize, int[] starts, int[] ends, int[] pixelToCell)
        {
            for (int g = 0; g < gridSize; g++)
            {
                int start = (int)((long)g * sourceSize / gridSize);
                int end = (int)((long)(g + 1) * sourceSize / gridSize) - 1;
                if (end < start) end = start;
                if (end >= sourceSize) end = sourceSize - 1;
                starts[g] = start;
                ends[g] = end;
                for (int p = start; p <= end && p < pixelToCell.Length; p++)
                    pixelToCell[p] = g;
            }
        }

        private static void VisitWeak(bool[] weak, int[] comp, int compId, int[] queue, ref int tail, int idx)
        {
            if (idx < 0 || idx >= weak.Length) return;
            if (!weak[idx] || comp[idx] >= 0) return;
            comp[idx] = compId;
            queue[tail++] = idx;
        }

        private static void VisitWeakDiagonal(bool[] weak, int[] comp, int compId, int[] queue, ref int tail,
            int idx, int r, int c, int nr, int nc, bool[] blocked, int gw)
        {
            if (!CanDiagonalStep(blocked, gw, r, c, nr, nc)) return;
            VisitWeak(weak, comp, compId, queue, ref tail, idx);
        }

        /// <summary>对角跨越时两侧正交共享邻格任一被屏蔽/无效则禁止，避免穿过对角相接的屏蔽墙。</summary>
        private static bool CanDiagonalStep(bool[] blocked, int gw, int r, int c, int nr, int nc)
        {
            if (blocked == null) return true;
            int h = blocked.Length / gw;
            if (nc >= 0 && nc < gw && r >= 0 && r < h && blocked[r * gw + nc]) return false;
            if (c >= 0 && c < gw && nr >= 0 && nr < h && blocked[nr * gw + c]) return false;
            return true;
        }

        private static int DsuFind(int[] parent, int x)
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

        private static bool DsuUnion(int[] parent, int[] rank, int a, int b)
        {
            int ra = DsuFind(parent, a);
            int rb = DsuFind(parent, b);
            if (ra == rb) return false;
            if (rank[ra] < rank[rb])
            {
                int tmp = ra;
                ra = rb;
                rb = tmp;
            }
            parent[rb] = ra;
            if (rank[ra] == rank[rb]) rank[ra]++;
            return true;
        }

        private static bool TryNearestPixelPair(int cellA, int cellB, int gw,
            int[] colStart, int[] colEnd, int[] rowStart, int[] rowEnd,
            out int x1, out int y1, out int x2, out int y2)
        {
            x1 = y1 = x2 = y2 = 0;
            int r1 = cellA / gw;
            int c1 = cellA - r1 * gw;
            int r2 = cellB / gw;
            int c2 = cellB - r2 * gw;
            if (colEnd[c1] < colStart[c2])
            {
                x1 = colEnd[c1];
                x2 = colStart[c2];
            }
            else if (colEnd[c2] < colStart[c1])
            {
                x1 = colStart[c1];
                x2 = colEnd[c2];
            }
            else
            {
                int x = Math.Max(colStart[c1], colStart[c2]);
                if (x > Math.Min(colEnd[c1], colEnd[c2]))
                    x = Math.Min(colEnd[c1], colEnd[c2]);
                x1 = x;
                x2 = x;
            }
            if (rowEnd[r1] < rowStart[r2])
            {
                y1 = rowEnd[r1];
                y2 = rowStart[r2];
            }
            else if (rowEnd[r2] < rowStart[r1])
            {
                y1 = rowStart[r1];
                y2 = rowEnd[r2];
            }
            else
            {
                int y = Math.Max(rowStart[r1], rowStart[r2]);
                if (y > Math.Min(rowEnd[r1], rowEnd[r2]))
                    y = Math.Min(rowEnd[r1], rowEnd[r2]);
                y1 = y;
                y2 = y;
            }
            return true;
        }

        /// <summary>沿最近源像素点对的 supercover 线遍历格块；返回 true 表示经过屏蔽/无效格。</summary>
        private static bool TraceLine(int x1, int y1, int x2, int y2,
            int[] colCell, int[] rowCell,
            int[] colStart, int[] colEnd, int[] rowStart, int[] rowEnd,
            int gw, int gh, bool[] blocked, List<int> path)
        {
            int maxX = colCell.Length - 1;
            int maxY = rowCell.Length - 1;
            if (x1 < 0) x1 = 0;
            else if (x1 > maxX) x1 = maxX;
            if (x2 < 0) x2 = 0;
            else if (x2 > maxX) x2 = maxX;
            if (y1 < 0) y1 = 0;
            else if (y1 > maxY) y1 = maxY;
            if (y2 < 0) y2 = 0;
            else if (y2 > maxY) y2 = maxY;
            int c = colCell[x1];
            int r = rowCell[y1];
            int cTarget = colCell[x2];
            int rTarget = rowCell[y2];
            if (path != null) path.Add(r * gw + c);
            if (blocked != null && blocked[r * gw + c]) return true;
            if (c == cTarget && r == rTarget) return false;
            int dc = x2 > x1 ? 1 : (x2 < x1 ? -1 : 0);
            int dr = y2 > y1 ? 1 : (y2 < y1 ? -1 : 0);
            int guard = gw + gh + 8;
            while ((c != cTarget || r != rTarget) && guard-- > 0)
            {
                double tx = double.PositiveInfinity;
                double ty = double.PositiveInfinity;
                if (dc > 0 && c < cTarget && x2 != x1)
                    tx = (colEnd[c] + 0.5 - x1) / (double)(x2 - x1);
                else if (dc < 0 && c > cTarget && x2 != x1)
                    tx = (colStart[c] - 0.5 - x1) / (double)(x2 - x1);
                if (dr > 0 && r < rTarget && y2 != y1)
                    ty = (rowEnd[r] + 0.5 - y1) / (double)(y2 - y1);
                else if (dr < 0 && r > rTarget && y2 != y1)
                    ty = (rowStart[r] - 0.5 - y1) / (double)(y2 - y1);
                if (double.IsPositiveInfinity(tx) && double.IsPositiveInfinity(ty)) break;
                if (tx < ty) c += dc;
                else if (ty < tx) r += dr;
                else
                {
                    if (dc != 0 && dr != 0)
                    {
                        int sideC = c + dc;
                        if (sideC >= 0 && sideC < gw)
                        {
                            if (blocked != null && blocked[r * gw + sideC]) return true;
                            if (path != null) path.Add(r * gw + sideC);
                        }
                        int sideR = r + dr;
                        if (sideR >= 0 && sideR < gh)
                        {
                            if (blocked != null && blocked[sideR * gw + c]) return true;
                            if (path != null) path.Add(sideR * gw + c);
                        }
                    }
                    if (dc != 0 && c != cTarget) c += dc;
                    if (dr != 0 && r != rTarget) r += dr;
                }
                if (c < 0 || c >= gw || r < 0 || r >= gh) return true;
                if (path != null) path.Add(r * gw + c);
                if (blocked != null && blocked[r * gw + c]) return true;
            }
            return false;
        }

        private static void UpdateMeta(int id, int r, int c, double height,
            int[] peakRow, int[] peakCol,
            int[] minRow, int[] maxRow, int[] minCol, int[] maxCol, double[] peak)
        {
            if (height > peak[id])
            {
                peak[id] = height;
                peakRow[id] = r;
                peakCol[id] = c;
            }
            if (r < minRow[id]) minRow[id] = r;
            if (r > maxRow[id]) maxRow[id] = r;
            if (c < minCol[id]) minCol[id] = c;
            if (c > maxCol[id]) maxCol[id] = c;
        }
    }
}
