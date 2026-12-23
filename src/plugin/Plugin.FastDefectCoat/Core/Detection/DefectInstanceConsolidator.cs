using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Visualization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>工作分辨率掩码行游程（同一行的一段连续列区间）。</summary>
    internal struct MaskRun
    {
        public int Row;
        public int Col1;
        public int Col2;
    }

    /// <summary>统一实例管线中的证据提案：保留现有候选区域信息，并携带工作分辨率掩码与生成顺序。</summary>
    internal sealed class DefectProposal
    {
        public GrayRefinedDefectRegion Region;
        public int HillLabel;
        public MaskRun[] Runs = new MaskRun[0];
        public int MaskArea;
        public int Order;
        public int WorkMinRow = int.MaxValue;
        public int WorkMaxRow = -1;
        public int WorkMinCol = int.MaxValue;
        public int WorkMaxCol = -1;
        /// <summary>历史极值证据字段（仅离线兼容）；统一生产路径不依赖该字段。</summary>
        public WeakExtremumEvidence? ExtremumEvidence;
        /// <summary>外接框列背景残差均值缓存（配对比较时复用，避免重复扫描工作图）。</summary>
        public double CachedResidualMean;
        public bool HasCachedResidualMean;

        public GrayRefinedRegionSource Source { get { return Region.Source; } }
        public bool IsLight { get { return Region.IsLight; } }
        public double Score { get { return Region.Score; } }

        public void FinalizeMask()
        {
            MaskArea = 0;
            WorkMinRow = int.MaxValue;
            WorkMaxRow = -1;
            WorkMinCol = int.MaxValue;
            WorkMaxCol = -1;
            if (Runs == null) { Runs = new MaskRun[0]; return; }
            for (int i = 0; i < Runs.Length; i++)
            {
                MaskRun r = Runs[i];
                if (r.Col2 < r.Col1) continue;
                MaskArea += r.Col2 - r.Col1 + 1;
                if (r.Row < WorkMinRow) WorkMinRow = r.Row;
                if (r.Row > WorkMaxRow) WorkMaxRow = r.Row;
                if (r.Col1 < WorkMinCol) WorkMinCol = r.Col1;
                if (r.Col2 > WorkMaxCol) WorkMaxCol = r.Col2;
            }
            if (MaskArea <= 0)
            {
                WorkMinRow = WorkMaxRow = WorkMinCol = WorkMaxCol = -1;
            }
        }
    }

    /// <summary>
    /// 统一实例合并器：所有来源提案进入同一连通图合并，作为唯一跨路径去重入口。
    /// 同极性使用原始掩码重叠 + 灰度相似；异极性使用置信提纯后的紧致框高重叠/包含 + 掩码邻近配对。
    /// </summary>
    internal static class DefectInstanceConsolidator
    {
        /// <summary>异极性配对：较大亮框相对暗框的面积比上限，防止大光晕标签吸收多个小暗斑；大暗框内的小亮核不受限。</summary>
        private const double OppositeMaxLightBoxAreaRatio = 16.0;

        private static bool OppositeBoxShapeAllowed(GrayRefinedDefectRegion a, GrayRefinedDefectRegion b)
        {
            return OppositeBoxShapeAllowed(a.Row1, a.Col1, a.Row2, a.Col2, a.IsLight,
                b.Row1, b.Col1, b.Row2, b.Col2, b.IsLight);
        }

        private static bool OppositeBoxShapeAllowed(int aRow1, int aCol1, int aRow2, int aCol2, bool aIsLight,
            int bRow1, int bCol1, int bRow2, int bCol2, bool bIsLight)
        {
            if (aIsLight == bIsLight) return true;
            long lightArea = aIsLight ? BoxArea(aRow1, aCol1, aRow2, aCol2) : BoxArea(bRow1, bCol1, bRow2, bCol2);
            long darkArea = aIsLight ? BoxArea(bRow1, bCol1, bRow2, bCol2) : BoxArea(aRow1, aCol1, aRow2, aCol2);
            if (lightArea <= darkArea || darkArea <= 0) return true;
            return lightArea <= darkArea * OppositeMaxLightBoxAreaRatio;
        }
        public static List<GrayRefinedDefectRegion> Consolidate(List<DefectProposal> proposals,
            GrayDefectRefineOptions options,
            float[] work, bool[] workValid, int workW, int workH, float[] colProfile,
            int srcW, int srcH, int originRow, int originCol)
        {
            List<GrayRefinedDefectRegion> output = new List<GrayRefinedDefectRegion>();
            if (proposals == null || proposals.Count == 0) return output;
            double maskCoverageMin = options == null ? 0.30 : options.ConsolidationMaskCoverageMin;
            double oppositeBoxCoverageMin = options == null ? 0.50 : options.ConsolidationOppositeBoxCoverageMin;
            int maskGapMax = options == null ? 2 : Math.Max(0, options.ConsolidationMaskGapMax);
            double nestedPeakRatio = options == null ? 1.05 : options.ConsolidationNestedPeakRatio;
            double grayMaxDiff = options == null ? GrayDefectRefiner.GrayOverlapMaxDiff : options.GrayMergeMaxDiff;
            if (double.IsNaN(grayMaxDiff) || double.IsInfinity(grayMaxDiff) || grayMaxDiff < 0)
                grayMaxDiff = GrayDefectRefiner.GrayOverlapMaxDiff;

            int n = proposals.Count;
            int[] parent = new int[n];
            for (int i = 0; i < n; i++)
            {
                parent[i] = i;
                if (proposals[i].MaskArea <= 0) proposals[i].FinalizeMask();
            }
            // 异极性配对按置信提纯后的紧致掩码/框判定（惰性计算），避免粗网格外接框稀释覆盖率导致嵌套漏合并
            TrimProbe[] trimProbes = new TrimProbe[n];
            bool[] trimReady = new bool[n];

            for (int i = 0; i < n; i++)
            {
                DefectProposal a = proposals[i];
                if (a == null || a.Region == null) continue;
                for (int j = i + 1; j < n; j++)
                {
                    DefectProposal b = proposals[j];
                    if (b == null || b.Region == null) continue;
                    if (Find(parent, i) == Find(parent, j)) continue;
                    if (!BboxesOverlap(a.Region, b.Region)) continue;
                    // 历史离线兼容：均带独立极值证据的重复提案合并
                    if (a.Source == GrayRefinedRegionSource.WeakBlob
                        && b.Source == GrayRefinedRegionSource.WeakBlob
                        && a.ExtremumEvidence.HasValue && b.ExtremumEvidence.HasValue)
                    {
                        WeakExtremumEvidence ea = a.ExtremumEvidence.Value;
                        WeakExtremumEvidence eb = b.ExtremumEvidence.Value;
                        if (a.IsLight == b.IsLight && ea.Sign == eb.Sign
                            && ea.PeakRow == eb.PeakRow && ea.PeakCol == eb.PeakCol)
                            Union(parent, i, j);
                        continue;
                    }
                    bool samePol = a.IsLight == b.IsLight;
                    long interMask = IntersectRuns(a.Runs, b.Runs);
                    if (GrayDefectRefiner.OrientationConflict(a.Region, a.Runs, b.Region, b.Runs)) continue;
                    if (IsProtectedNested(a, b, nestedPeakRatio)) continue;
                    bool merge = false;
                    if (interMask > 0 && a.MaskArea > 0 && b.MaskArea > 0)
                    {
                        double minArea = Math.Min(a.MaskArea, b.MaskArea);
                        double coverageMin = interMask / minArea;
                        bool strongOverlap = false;
                        if (IsTwoDimSource(a.Source) && interMask >= 0.35 * a.MaskArea) strongOverlap = true;
                        if (IsTwoDimSource(b.Source) && interMask >= 0.35 * b.MaskArea) strongOverlap = true;
                        if (coverageMin >= maskCoverageMin || strongOverlap)
                        {
                            if (!samePol)
                            {
                                // 异极性掩码重叠合并同样要求 bbox 形状可比，避免大光晕吸收小暗斑
                                if (OppositeBoxShapeAllowed(a.Region, b.Region)) merge = true;
                            }
                            else if (GraySimilar(a, b, work, workValid, workW, workH, colProfile,
                                    srcW, srcH, originRow, originCol, grayMaxDiff))
                            {
                                merge = true;
                            }
                        }
                    }
                    if (!merge)
                    {
                        if (!samePol)
                        {
                            // 异极性成对缺陷（亮暗伴生/DoG 正负旁瓣）：掩码邻近且框高重叠/包含时合并为复合实例；
                            // 框覆盖率同时看原始粗框与置信提纯紧致框，避免提纯后包含的伴生对因粗框覆盖率略低而漏合并
                            if (MaskGapWithin(a.Runs, b.Runs, maskGapMax))
                            {
                                long rawInter = BoxIntersectionArea(a.Region, b.Region);
                                long rawMin = Math.Min(BoxArea(a.Region), BoxArea(b.Region));
                                double rawCoverage = rawMin > 0 ? (double)rawInter / rawMin : 0;
                                if (rawCoverage >= oppositeBoxCoverageMin && OppositeBoxShapeAllowed(a.Region, b.Region))
                                {
                                    merge = true;
                                }
                                else
                                {
                                    if (!trimReady[i])
                                    {
                                        trimProbes[i] = BuildTrimProbe(a, work, workValid, colProfile,
                                            workW, workH, srcW, srcH, originRow, originCol);
                                        trimReady[i] = true;
                                    }
                                    if (!trimReady[j])
                                    {
                                        trimProbes[j] = BuildTrimProbe(b, work, workValid, colProfile,
                                            workW, workH, srcW, srcH, originRow, originCol);
                                        trimReady[j] = true;
                                    }
                                    TrimProbe ta = trimProbes[i];
                                    TrimProbe tb = trimProbes[j];
                                    long trimInter = BoxIntersectionArea(ta.Row1, ta.Col1, ta.Row2, ta.Col2,
                                        tb.Row1, tb.Col1, tb.Row2, tb.Col2);
                                    long trimMin = Math.Min(BoxArea(ta.Row1, ta.Col1, ta.Row2, ta.Col2),
                                        BoxArea(tb.Row1, tb.Col1, tb.Row2, tb.Col2));
                                    double trimCoverage = trimMin > 0 ? (double)trimInter / trimMin : 0;
                                    if (trimCoverage >= oppositeBoxCoverageMin
                                        && OppositeBoxShapeAllowed(ta.Row1, ta.Col1, ta.Row2, ta.Col2, a.IsLight,
                                            tb.Row1, tb.Col1, tb.Row2, tb.Col2, b.IsLight)) merge = true;
                                }
                            }
                        }
                        else
                        {
                            long boxInter = BoxIntersectionArea(a.Region, b.Region);
                            long boxMin = Math.Min(BoxArea(a.Region), BoxArea(b.Region));
                            double boxCoverageMin = boxMin > 0 ? (double)boxInter / boxMin : 0;
                            if (boxCoverageMin >= oppositeBoxCoverageMin
                                && a.Source == b.Source && MaskGapWithin(a.Runs, b.Runs, maskGapMax))
                            {
                                // 同源同极性且 bbox 高重叠、掩码相邻的碎片合并，仍需灰度相似
                                if (GraySimilar(a, b, work, workValid, workW, workH, colProfile,
                                        srcW, srcH, originRow, originCol, grayMaxDiff))
                                    merge = true;
                            }
                        }
                    }
                    if (merge) Union(parent, i, j);
                }
            }

            Dictionary<int, List<DefectProposal>> groups = new Dictionary<int, List<DefectProposal>>();
            for (int i = 0; i < n; i++)
            {
                if (proposals[i] == null || proposals[i].Region == null) continue;
                int root = Find(parent, i);
                List<DefectProposal> list;
                if (!groups.TryGetValue(root, out list))
                {
                    list = new List<DefectProposal>();
                    groups[root] = list;
                }
                list.Add(proposals[i]);
            }
            List<KeyValuePair<int, DefectProposal>> reps = new List<KeyValuePair<int, DefectProposal>>();
            foreach (KeyValuePair<int, List<DefectProposal>> kv in groups)
            {
                DefectProposal rep = null;
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    DefectProposal p = kv.Value[i];
                    if (rep == null || BetterRepresentative(p, rep)) rep = p;
                }
                if (rep == null) continue;
                // 合并实例输出并集外接框，保留被吸收候选的覆盖范围，避免 GT 命中下降
                int minRow = rep.Region.Row1, maxRow = rep.Region.Row2;
                int minCol = rep.Region.Col1, maxCol = rep.Region.Col2;
                for (int i = 0; i < kv.Value.Count; i++)
                {
                    GrayRefinedDefectRegion r = kv.Value[i].Region;
                    if (r == null) continue;
                    if (r.Row1 < minRow) minRow = r.Row1;
                    if (r.Row2 > maxRow) maxRow = r.Row2;
                    if (r.Col1 < minCol) minCol = r.Col1;
                    if (r.Col2 > maxCol) maxCol = r.Col2;
                }
                rep.Region.Row1 = minRow;
                rep.Region.Row2 = maxRow;
                rep.Region.Col1 = minCol;
                rep.Region.Col2 = maxCol;
                rep.Region.WorkMaskRuns = BuildUnionRuns(kv.Value);
                // 复合候选同时保留成员按极性的掩码，供候选亮/暗子区完整拆分
                rep.Region.LightMaskRuns = BuildUnionRuns(kv.Value, 1);
                rep.Region.DarkMaskRuns = BuildUnionRuns(kv.Value, -1);
                reps.Add(new KeyValuePair<int, DefectProposal>(rep.Order, rep));
            }
            reps.Sort((x, y) => x.Key.CompareTo(y.Key));
            for (int i = 0; i < reps.Count; i++)
            {
                GrayRefinedDefectRegion region = reps[i].Value.Region;
                region.Score = reps[i].Value.Score;
                output.Add(region);
            }
            return output;
        }

        private struct TrimProbe
        {
            public MaskRun[] Runs;
            public int Row1;
            public int Col1;
            public int Row2;
            public int Col2;
        }

        /// <summary>构建单提案置信提纯后的紧致掩码与源图框（剖面来源不提纯，直接沿用原掩码/框）。</summary>
        private static TrimProbe BuildTrimProbe(DefectProposal proposal,
            float[] work, bool[] workValid, float[] colProfile,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            GrayRefinedDefectRegion region = proposal.Region;
            TrimProbe raw = new TrimProbe
            {
                Runs = proposal.Runs,
                Row1 = region.Row1,
                Col1 = region.Col1,
                Row2 = region.Row2,
                Col2 = region.Col2
            };
            if (proposal.Source == GrayRefinedRegionSource.VerticalSliver
                || proposal.Source == GrayRefinedRegionSource.EdgeDarkBand
                || proposal.Runs == null || proposal.Runs.Length == 0)
                return raw;
            GrayRefinedDefectRegion probe = new GrayRefinedDefectRegion
            {
                Source = region.Source,
                IsLight = region.IsLight,
                HillLabel = region.HillLabel,
                Row1 = region.Row1,
                Col1 = region.Col1,
                Row2 = region.Row2,
                Col2 = region.Col2,
                PeakRow = region.PeakRow,
                PeakCol = region.PeakCol,
                PeakHeight = region.PeakHeight,
                SignedPeak = region.SignedPeak,
                HillCells = region.HillCells,
                Score = region.Score,
                WorkMaskRuns = proposal.Runs
            };
            GrayDefectGeometryRefiner.TrimRegionMaskByConfidence(probe, work, workValid, colProfile,
                workW, workH, srcW, srcH, originRow, originCol);
            if (probe.WorkMaskRuns == null || probe.WorkMaskRuns.Length == 0) return raw;
            return new TrimProbe
            {
                Runs = probe.WorkMaskRuns,
                Row1 = probe.Row1,
                Col1 = probe.Col1,
                Row2 = probe.Row2,
                Col2 = probe.Col2
            };
        }

        /// <summary>合并组内所有提案掩码为工作尺度并集行游程（按行合并重叠/相邻区间，避免重复计数）。</summary>
        private static MaskRun[] BuildUnionRuns(List<DefectProposal> group)
        {
            return BuildUnionRuns(group, 0);
        }

        /// <summary>按极性过滤（0=全部，1=亮，-1=暗）后合并组内掩码为工作尺度并集行游程。</summary>
        private static MaskRun[] BuildUnionRuns(List<DefectProposal> group, int polarity)
        {
            if (group == null || group.Count == 0) return new MaskRun[0];
            if (group.Count == 1)
            {
                DefectProposal only = group[0];
                if (polarity != 0 && only.IsLight != (polarity > 0)) return new MaskRun[0];
                MaskRun[] single = only.Runs;
                return single == null ? new MaskRun[0] : single;
            }
            List<MaskRun> all = new List<MaskRun>();
            for (int i = 0; i < group.Count; i++)
            {
                DefectProposal member = group[i];
                if (polarity != 0 && member.IsLight != (polarity > 0)) continue;
                MaskRun[] runs = member.Runs;
                if (runs == null) continue;
                for (int k = 0; k < runs.Length; k++)
                    if (runs[k].Col2 >= runs[k].Col1) all.Add(runs[k]);
            }
            if (all.Count == 0) return new MaskRun[0];
            all.Sort((a, b) =>
            {
                if (a.Row != b.Row) return a.Row.CompareTo(b.Row);
                if (a.Col1 != b.Col1) return a.Col1.CompareTo(b.Col1);
                return a.Col2.CompareTo(b.Col2);
            });
            List<MaskRun> merged = new List<MaskRun>(all.Count);
            MaskRun cur = all[0];
            for (int i = 1; i < all.Count; i++)
            {
                MaskRun next = all[i];
                if (next.Row == cur.Row && next.Col1 <= cur.Col2 + 1)
                {
                    if (next.Col2 > cur.Col2) cur.Col2 = next.Col2;
                }
                else
                {
                    merged.Add(cur);
                    cur = next;
                }
            }
            merged.Add(cur);
            return merged.ToArray();
        }

        private static bool IsTwoDimSource(GrayRefinedRegionSource source)
        {
            return source == GrayRefinedRegionSource.Hill || source == GrayRefinedRegionSource.WeakBlob;
        }

        private static bool BetterRepresentative(DefectProposal a, DefectProposal b)
        {
            if (a.Score > b.Score + 1e-12) return true;
            if (a.Score < b.Score - 1e-12) return false;
            int pa = SourceRank(a.Source);
            int pb = SourceRank(b.Source);
            if (pa != pb) return pa < pb;
            if (a.Region.PeakHeight > b.Region.PeakHeight + 1e-12) return true;
            if (a.Region.PeakHeight < b.Region.PeakHeight - 1e-12) return false;
            return a.Order < b.Order;
        }

        private static int SourceRank(GrayRefinedRegionSource source)
        {
            switch (source)
            {
                case GrayRefinedRegionSource.Hill: return 0;
                case GrayRefinedRegionSource.WeakBlob: return 1;
                case GrayRefinedRegionSource.VerticalSliver: return 2;
                default: return 3;
            }
        }

        private static bool IsProtectedNested(DefectProposal a, DefectProposal b, double peakRatio)
        {
            if (a.Source != b.Source || a.IsLight != b.IsLight) return false;
            long areaA = Math.Max(1, a.MaskArea);
            long areaB = Math.Max(1, b.MaskArea);
            DefectProposal small = areaA <= areaB ? a : b;
            DefectProposal large = areaA <= areaB ? b : a;
            if (small.MaskArea * 2 > large.MaskArea) return false;
            if (!BoxContains(large.Region, small.Region)) return false;
            return small.Region.PeakHeight >= large.Region.PeakHeight * peakRatio;
        }

        private static bool GraySimilar(DefectProposal a, DefectProposal b,
            float[] work, bool[] workValid, int workW, int workH, float[] colProfile,
            int srcW, int srcH, int originRow, int originCol, double grayMaxDiff)
        {
            double ga = GetCachedResidualMean(a, work, workValid, workW, workH, colProfile,
                srcW, srcH, originRow, originCol);
            double gb = GetCachedResidualMean(b, work, workValid, workW, workH, colProfile,
                srcW, srcH, originRow, originCol);
            if (double.IsNaN(ga) || double.IsNaN(gb)) return true;
            return Math.Abs(ga - gb) <= grayMaxDiff;
        }

        private static double GetCachedResidualMean(DefectProposal proposal,
            float[] work, bool[] workValid, int workW, int workH, float[] colProfile,
            int srcW, int srcH, int originRow, int originCol)
        {
            if (!proposal.HasCachedResidualMean)
            {
                proposal.CachedResidualMean = GrayDefectRefiner.BboxMeanResidual(proposal.Region,
                    work, workValid, colProfile, workW, workH, srcW, srcH, originRow, originCol);
                proposal.HasCachedResidualMean = true;
            }
            return proposal.CachedResidualMean;
        }

        private static bool BboxesOverlap(GrayRefinedDefectRegion a, GrayRefinedDefectRegion b)
        {
            return !(a.Col2 < b.Col1 || b.Col2 < a.Col1 || a.Row2 < b.Row1 || b.Row2 < a.Row1);
        }

        private static bool BoxContains(GrayRefinedDefectRegion large, GrayRefinedDefectRegion small)
        {
            return large.Col1 <= small.Col1 && large.Col2 >= small.Col2
                && large.Row1 <= small.Row1 && large.Row2 >= small.Row2;
        }

        private static long BoxArea(GrayRefinedDefectRegion r)
        {
            return BoxArea(r.Row1, r.Col1, r.Row2, r.Col2);
        }

        private static long BoxArea(int row1, int col1, int row2, int col2)
        {
            return Math.Max(1L, (long)(col2 - col1 + 1) * (row2 - row1 + 1));
        }

        private static long BoxIntersectionArea(GrayRefinedDefectRegion a, GrayRefinedDefectRegion b)
        {
            return BoxIntersectionArea(a.Row1, a.Col1, a.Row2, a.Col2, b.Row1, b.Col1, b.Row2, b.Col2);
        }

        private static long BoxIntersectionArea(int aRow1, int aCol1, int aRow2, int aCol2,
            int bRow1, int bCol1, int bRow2, int bCol2)
        {
            int ix1 = Math.Max(aCol1, bCol1);
            int ix2 = Math.Min(aCol2, bCol2);
            int iy1 = Math.Max(aRow1, bRow1);
            int iy2 = Math.Min(aRow2, bRow2);
            if (ix2 < ix1 || iy2 < iy1) return 0;
            return (long)(ix2 - ix1 + 1) * (iy2 - iy1 + 1);
        }

        internal static long IntersectRuns(MaskRun[] a, MaskRun[] b)
        {
            if (a == null || b == null || a.Length == 0 || b.Length == 0) return 0;
            long total = 0;
            int ia = 0, ib = 0;
            while (ia < a.Length && ib < b.Length)
            {
                if (a[ia].Row < b[ib].Row) { ia++; continue; }
                if (a[ia].Row > b[ib].Row) { ib++; continue; }
                int row = a[ia].Row;
                int ea = ia;
                while (ea < a.Length && a[ea].Row == row) ea++;
                int eb = ib;
                while (eb < b.Length && b[eb].Row == row) eb++;
                for (int x = ia; x < ea; x++)
                {
                    for (int y = ib; y < eb; y++)
                    {
                        int l = Math.Max(a[x].Col1, b[y].Col1);
                        int r = Math.Min(a[x].Col2, b[y].Col2);
                        if (r >= l) total += r - l + 1;
                    }
                }
                ia = ea;
                ib = eb;
            }
            return total;
        }

        private static bool MaskGapWithin(MaskRun[] a, MaskRun[] b, int gap)
        {
            if (a == null || b == null || a.Length == 0 || b.Length == 0) return false;
            for (int i = 0; i < a.Length; i++)
            {
                int rowMin = a[i].Row - gap;
                int rowMax = a[i].Row + gap;
                int idx = FirstRunAtOrAfter(b, rowMin);
                for (int j = idx; j < b.Length && b[j].Row <= rowMax; j++)
                {
                    int colGap = 0;
                    if (b[j].Col1 > a[i].Col2) colGap = b[j].Col1 - a[i].Col2 - 1;
                    else if (a[i].Col1 > b[j].Col2) colGap = a[i].Col1 - b[j].Col2 - 1;
                    if (colGap <= gap) return true;
                }
            }
            return false;
        }

        private static int FirstRunAtOrAfter(MaskRun[] runs, int row)
        {
            int lo = 0, hi = runs.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (runs[mid].Row < row) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        public static MaskRun[] BuildRectRuns(int minRow, int maxRow, int minCol, int maxCol)
        {
            if (maxRow < minRow || maxCol < minCol) return new MaskRun[0];
            MaskRun[] runs = new MaskRun[maxRow - minRow + 1];
            for (int r = minRow; r <= maxRow; r++)
                runs[r - minRow] = new MaskRun { Row = r, Col1 = minCol, Col2 = maxCol };
            return runs;
        }

        private static int Find(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        private static void Union(int[] parent, int a, int b)
        {
            int ra = Find(parent, a);
            int rb = Find(parent, b);
            if (ra != rb) parent[rb] = ra;
        }
    }
}
