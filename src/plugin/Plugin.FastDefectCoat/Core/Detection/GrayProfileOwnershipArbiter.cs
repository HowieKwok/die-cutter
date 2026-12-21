using System;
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
        /// <summary>边界强结构（暗背景边列/黑带）的二维结构保护带宽度（工作像素），覆盖最大 DoG/卷积核支撑范围（约 19 工作像素）。</summary>
        private const double BoundaryBackgroundMarginWork = 20.0;

        public static void SuppressOwnedByProfile(GraySurfaceData data,
            List<GrayRefinedDefectRegion> hillRegions,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol,
            double boundaryMarginWork = BoundaryBackgroundMarginWork)
        {
            if (data == null || hillRegions == null || hillRegions.Count == 0) return;
            GrayProfileEvidence profile = data.ProfileEvidence;
            if (profile == null) return;
            bool hasSlivers = profile.SliverRuns != null && profile.SliverRuns.Count > 0;
            bool hasBands = profile.BackgroundBandRuns != null && profile.BackgroundBandRuns.Count > 0;
            bool hasBoundary = profile.LeftBoundaryBackground || profile.RightBoundaryBackground;
            if (!hasSlivers && !hasBands && !hasBoundary) return;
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
                if (!owned && IsInBoundaryBackgroundProtection(data, region, workW, workH, srcW, srcH, originRow, originCol,
                        boundaryMarginWork))
                    owned = true;
                if (owned) hillRegions.RemoveAt(i);
            }
        }

        /// <summary>
        /// 边界强结构保护带内的二维结构候选（Hill/WeakBlob）属物料-边界过渡/强阶跃旁瓣伪响应，不输出：
        /// 1) ROI 左/右边界切入暗背景（边界列背景级暗）时，该侧保护带；
        /// 2) 剖面通道已认领的贴边背景暗带（黑带等，列带/行带）及其两侧保护带。
        /// 剖面通道的边界结构候选（EdgeDarkBand 等）不受此限制。
        /// </summary>
        internal static bool IsInBoundaryBackgroundProtection(GraySurfaceData data, GrayRefinedDefectRegion region,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol,
            double boundaryMarginWork = BoundaryBackgroundMarginWork)
        {
            if (data == null || region == null || srcW <= 0 || srcH <= 0 || workW <= 0 || workH <= 0) return false;
            if (double.IsNaN(boundaryMarginWork) || double.IsInfinity(boundaryMarginWork) || boundaryMarginWork < 0)
                boundaryMarginWork = BoundaryBackgroundMarginWork;
            if (region.Source != GrayRefinedRegionSource.Hill && region.Source != GrayRefinedRegionSource.WeakBlob)
                return false;
            GrayProfileEvidence profile = data.ProfileEvidence;
            if (profile == null) return false;
            int marginCols = Math.Max(4, (int)Math.Ceiling(boundaryMarginWork * srcW / workW));
            int marginRows = Math.Max(4, (int)Math.Ceiling(boundaryMarginWork * srcH / workH));
            int relPeakCol = region.PeakCol - originCol;
            int relPeakRow = region.PeakRow - originRow;
            if (profile.LeftBoundaryBackground && relPeakCol <= marginCols) return true;
            if (profile.RightBoundaryBackground && relPeakCol >= srcW - 1 - marginCols) return true;
            if (profile.BackgroundBandRuns != null)
            {
                for (int k = 0; k < profile.BackgroundBandRuns.Count; k++)
                {
                    GrayProfileBandRun run = profile.BackgroundBandRuns[k];
                    if (run.IsColumn)
                    {
                        int c1 = (int)((long)run.Start * srcW / workW);
                        int c2 = (int)((long)(run.End + 1) * srcW / workW) - 1;
                        if (c2 < c1) c2 = c1;
                        if (relPeakCol >= c1 - marginCols && relPeakCol <= c2 + marginCols) return true;
                    }
                    else
                    {
                        int r1 = (int)((long)run.Start * srcH / workH);
                        int r2 = (int)((long)(run.End + 1) * srcH / workH) - 1;
                        if (r2 < r1) r2 = r1;
                        if (relPeakRow >= r1 - marginRows && relPeakRow <= r2 + marginRows) return true;
                    }
                }
            }
            return false;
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
