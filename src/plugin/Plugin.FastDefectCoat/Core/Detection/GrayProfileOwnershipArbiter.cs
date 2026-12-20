using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Visualization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 剖面通道与二维结构层的所有权仲裁：
    /// 核心剖面通道已认领的整高竖向条带或整宽/整高贴边暗带，其在源图上的对应区段归剖面所有，
    /// 二维山丘提案落在认领段内时让位，避免同一结构被二维层重复报告或抢占来源/合并外接框。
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
                if (hasSlivers)
                {
                    for (int k = 0; k < profile.SliverRuns.Count; k++)
                    {
                        GrayProfileSliverRun run = profile.SliverRuns[k];
                        int c1 = originCol + (int)((long)run.StartCol * srcW / workW);
                        int c2 = originCol + (int)((long)(run.EndCol + 1) * srcW / workW) - 1;
                        if (c2 < c1) c2 = c1;
                        if (OverlapCoverage(region.Col1, region.Col2, c1, c2, region.PeakCol))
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
                            if (OverlapCoverage(region.Col1, region.Col2, c1, c2, region.PeakCol))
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
                            if (OverlapCoverage(region.Row1, region.Row2, r1, r2, region.PeakRow))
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
