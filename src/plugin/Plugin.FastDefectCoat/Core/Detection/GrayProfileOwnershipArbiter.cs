using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Visualization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 剖面通道与二维结构层的所有权仲裁：
    /// 核心剖面通道已认领的整高竖向条带或整宽/整高贴边暗带，其在源图上的对应区段归剖面所有，
    /// 二维统一候选落在认领段内时让位，避免同一结构被二维层重复报告或抢占来源/合并外接框。
    /// 未被认领的区域仍完整归二维结构层。
    /// </summary>
    internal static class GrayProfileOwnershipArbiter
    {
        public static void SuppressOwnedByProfile(GraySurfaceData data,
            List<GrayRefinedDefectRegion> hillRegions,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            if (data == null || hillRegions == null || hillRegions.Count == 0) return;
            GrayProfileEvidence profile = data.ProfileEvidence;
            if (profile == null) return;
            bool hasSlivers = profile.SliverRuns != null && profile.SliverRuns.Count > 0;
            bool hasBands = profile.BackgroundBandRuns != null && profile.BackgroundBandRuns.Count > 0;
            if (!hasSlivers && !hasBands) return;
            if (workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0) return;

            for (int i = hillRegions.Count - 1; i >= 0; i--)
            {
                GrayRefinedDefectRegion region = hillRegions[i];
                if (region == null)
                {
                    hillRegions.RemoveAt(i);
                    continue;
                }
                bool owned = false;
                bool coarseRegion = IsCoarseUnifiedRegion(data, region, srcW, srcH, originRow, originCol);
                bool touchesEdge = region.Row1 <= originRow || region.Row2 >= originRow + srcH - 1
                    || region.Col1 <= originCol || region.Col2 >= originCol + srcW - 1;
                if (hasSlivers)
                {
                    for (int k = 0; k < profile.SliverRuns.Count; k++)
                    {
                        GrayProfileSliverRun run = profile.SliverRuns[k];
                        int c1 = originCol + (int)((long)run.StartCol * srcW / workW);
                        int c2 = originCol + (int)((long)(run.EndCol + 1) * srcW / workW) - 1;
                        if (c2 < c1) c2 = c1;
                        int ov = Math.Min(region.Col2, c2) - Math.Max(region.Col1, c1) + 1;
                        if (OverlapCoverage(region.Col1, region.Col2, c1, c2, region.PeakCol)
                            || (coarseRegion && touchesEdge && ov > 0))
                        {
                            owned = true;
                            break;
                        }
                    }
                }
                if (!owned && hasBands)
                {
                    for (int k = 0; k < profile.BackgroundBandRuns.Count; k++)
                    {
                        GrayProfileBandRun run = profile.BackgroundBandRuns[k];
                        if (run.IsColumn)
                        {
                            int c1 = originCol + (int)((long)run.Start * srcW / workW);
                            int c2 = originCol + (int)((long)(run.End + 1) * srcW / workW) - 1;
                            if (c2 < c1) c2 = c1;
                            int ov = Math.Min(region.Col2, c2) - Math.Max(region.Col1, c1) + 1;
                            if (OverlapCoverage(region.Col1, region.Col2, c1, c2, region.PeakCol)
                                || (coarseRegion && touchesEdge && ov > 0))
                            {
                                owned = true;
                                break;
                            }
                        }
                        else
                        {
                            int r1 = originRow + (int)((long)run.Start * srcH / workH);
                            int r2 = originRow + (int)((long)(run.End + 1) * srcH / workH) - 1;
                            if (r2 < r1) r2 = r1;
                            int ov = Math.Min(region.Row2, r2) - Math.Max(region.Row1, r1) + 1;
                            if (OverlapCoverage(region.Row1, region.Row2, r1, r2, region.PeakRow)
                                || (coarseRegion && touchesEdge && ov > 0))
                            {
                                owned = true;
                                break;
                            }
                        }
                    }
                }
                if (owned) hillRegions.RemoveAt(i);
            }
        }

        /// <summary>候选峰值是否落在粗尺度斑主导格（细结构未达种子级）。</summary>
        private static bool IsCoarseUnifiedRegion(GraySurfaceData data, GrayRefinedDefectRegion region,
            int srcW, int srcH, int originRow, int originCol)
        {
            if (data == null || data.StructureGrid == null || region == null || srcW <= 0 || srcH <= 0) return false;
            GrayStructureGrid grid = data.StructureGrid;
            if (grid.HasCoarseBlob == null || grid.CoarseBlobScale == null) return false;
            int gw = data.GridWidth, gh = data.GridHeight;
            if (gw <= 0 || gh <= 0) return false;
            int lr = region.PeakRow - originRow;
            int lc = region.PeakCol - originCol;
            int gr = Math.Max(0, Math.Min(gh - 1, (int)((long)lr * gh / srcH)));
            int gc = Math.Max(0, Math.Min(gw - 1, (int)((long)lc * gw / srcW)));
            if (!grid.HasCoarseBlob[gr, gc] || grid.CoarseBlobScale[gr, gc] < 4f) return false;
            float maxFine = grid.HasStructure != null && grid.HasStructure[gr, gc]
                ? Math.Max(Math.Abs(grid.LineHeight[gr, gc]), Math.Abs(grid.BlobHeight[gr, gc])) : 0f;
            return maxFine < 0.5f - 1e-6f;
        }

        private static bool OverlapCoverage(int a1, int a2, int b1, int b2, int peak)
        {
            if (peak >= b1 && peak <= b2) return true;
            if (a2 < b1 || a1 > b2) return false;
            int overlap = (a2 < b2 ? a2 : b2) - (a1 > b1 ? a1 : b1) + 1;
            if (overlap <= 0) return false;
            int len = a2 - a1 + 1;
            return len > 0 && overlap * 2 >= len;
        }
    }
}
