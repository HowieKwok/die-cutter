using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 层 A 离线原型：全局/大尺度上下文候选校验。
    /// 在精修候选之后按工作尺度残差的背景环带显著度/绝对幅值/全局局部极大排名（经验 NFA 近似）
    /// 过滤低分候选，用于评估“局部峰在大上下文不显著”方向在测试集上的可行性与召回代价。
    /// </summary>
    internal static partial class Program
    {
        private static void ApplyGlobalContextFilter(GraySurfaceData data, List<RegionInfo> regions, EvalOptions opt)
        {
            if (data == null || regions == null || regions.Count == 0) return;
            float[] work = data.SourceWorkGray;
            float[] colProf = data.SourceColumnProfile;
            bool[] valid = data.FeatureValid;
            int fw = data.FeatureWidth, fh = data.FeatureHeight;
            int srcW = data.SourceWidth, srcH = data.SourceHeight;
            if (work == null || colProf == null || valid == null || fw <= 0 || fh <= 0 || srcW <= 0 || srcH <= 0) return;
            int originRow = data.SourceRow0, originCol = data.SourceCol0;
            int n = fw * fh;
            int ringRadius = Math.Max(4, opt.ContextRingWork);
            int innerRadius = 4;

            // 每个候选的峰/环带/全局排名特征（NFA 近似：同极性 3x3 局部极大中 ≥ 峰值 的个数）
            List<double>[] localMaxByPolarity = null;
            if (opt.ContextMaxNfa > 0)
            {
                localMaxByPolarity = new List<double>[2];
                localMaxByPolarity[0] = new List<double>();
                localMaxByPolarity[1] = new List<double>();
                for (int y = 1; y < fh - 1; y++)
                {
                    int off = y * fw;
                    for (int x = 1; x < fw - 1; x++)
                    {
                        int idx = off + x;
                        if (!valid[idx]) continue;
                        double v = work[idx] - colProf[x];
                        bool isMax = true;
                        for (int dy = -1; dy <= 1 && isMax; dy++)
                        {
                            int noff = (y + dy) * fw;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int ni = noff + x + dx;
                                if (!valid[ni]) continue;
                                double nv = work[ni] - colProf[x + dx];
                                if (v >= 0 ? nv > v : nv < v) { isMax = false; break; }
                            }
                        }
                        if (isMax) localMaxByPolarity[v >= 0 ? 0 : 1].Add(v);
                    }
                }
                localMaxByPolarity[0].Sort();
                localMaxByPolarity[1].Sort();
            }

            for (int i = regions.Count - 1; i >= 0; i--)
            {
                RegionInfo r = regions[i];
                if (r == null) { regions.RemoveAt(i); continue; }
                if (r.Score > opt.ContextScoreMax) continue;
                int lc = r.PeakCol - originCol;
                int lr = r.PeakRow - originRow;
                int px = Math.Max(0, Math.Min(fw - 1, (int)((long)lc * fw / srcW)));
                int py = Math.Max(0, Math.Min(fh - 1, (int)((long)lr * fh / srcH)));
                double sign = r.Bright ? 1.0 : -1.0;
                double peakRes = 0;
                for (int y = Math.Max(0, py - 2); y <= Math.Min(fh - 1, py + 2); y++)
                {
                    int off = y * fw;
                    for (int x = Math.Max(0, px - 2); x <= Math.Min(fw - 1, px + 2); x++)
                    {
                        int idx = off + x;
                        if (!valid[idx]) continue;
                        double v = sign * (work[idx] - colProf[x]);
                        if (v > peakRes) peakRes = v;
                    }
                }
                // 环带同极性 p95
                List<double> ring = new List<double>();
                for (int y = Math.Max(0, py - ringRadius); y <= Math.Min(fh - 1, py + ringRadius); y++)
                {
                    int dy = y - py;
                    int off = y * fw;
                    for (int x = Math.Max(0, px - ringRadius); x <= Math.Min(fw - 1, px + ringRadius); x++)
                    {
                        int dx = x - px;
                        int d2 = dx * dx + dy * dy;
                        if (d2 > ringRadius * ringRadius || d2 < innerRadius * innerRadius) continue;
                        int idx = off + x;
                        if (!valid[idx]) continue;
                        ring.Add(sign * (work[idx] - colProf[x]));
                    }
                }
                double ringP95 = 0;
                if (ring.Count > 0)
                {
                    ring.Sort();
                    ringP95 = ring[(int)Math.Min(ring.Count - 1, Math.Round((ring.Count - 1) * 0.95))];
                }
                double ratio = ringP95 > 1e-6 ? peakRes / ringP95 : 0;

                double nfa = 0;
                if (localMaxByPolarity != null)
                {
                    List<double> list = localMaxByPolarity[r.Bright ? 0 : 1];
                    double signedPeak = sign * peakRes;
                    // 列表升序；同一极性下统计 ≥ signedPeak 的局部极大个数
                    int lo = 0, hi = list.Count;
                    if (r.Bright)
                    {
                        while (lo < hi) { int mid = (lo + hi) >> 1; if (list[mid] < signedPeak - 1e-6) lo = mid + 1; else hi = mid; }
                        nfa = list.Count - lo;
                    }
                    else
                    {
                        double thr = -signedPeak;
                        while (lo < hi) { int mid = (lo + hi) >> 1; if (list[mid] > thr + 1e-6) hi = mid; else lo = mid + 1; }
                        nfa = lo;
                    }
                }

                bool reject = false;
                if (opt.ContextMinRingRatio > 0 && ratio < opt.ContextMinRingRatio) reject = true;
                if (opt.ContextMinAbsPeak > 0 && peakRes < opt.ContextMinAbsPeak) reject = true;
                if (opt.ContextMaxNfa > 0 && nfa > opt.ContextMaxNfa) reject = true;
                if (reject) regions.RemoveAt(i);
            }
        }
    }
}
