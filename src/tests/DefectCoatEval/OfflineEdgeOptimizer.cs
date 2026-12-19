using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>离线评测直接复用插件检测后处理 GrayDefectRefiner，保证评测口径与插件一致。</summary>
    internal static partial class Program
    {
        private static List<RegionInfo> OfflineRefineRegions(GraySurfaceData data, GrayHillDefectResult hill,
            GrayRoiSource source, EvalOptions opt)
        {
            List<RegionInfo> list = new List<RegionInfo>();
            double weakPeak = opt == null
                ? GrayHillDetectionParams.DefaultWeakSpotPeakThreshold
                : GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            GrayDefectRefineOptions options = new GrayDefectRefineOptions
            {
                WeakSpotPeakThreshold = weakPeak,
                RoiBrightnessGray = opt == null ? GrayAnomalyEnhancer.DefaultRoiBrightnessGray : opt.Brightness
            };
            List<GrayRefinedDefectRegion> refined = GrayDefectRefiner.Refine(data, hill, source, options);
            if (refined == null) return list;
            int id = 0;
            foreach (GrayRefinedDefectRegion rr in refined)
            {
                if (rr == null) continue;
                list.Add(new RegionInfo
                {
                    Id = ++id,
                    Row1 = rr.Row1,
                    Col1 = rr.Col1,
                    Row2 = rr.Row2,
                    Col2 = rr.Col2,
                    PeakRow = rr.PeakRow,
                    PeakCol = rr.PeakCol,
                    PeakHeight = rr.PeakHeight,
                    SignedPeak = rr.SignedPeak,
                    Bright = rr.IsLight,
                    AreaPx2 = (long)(rr.Col2 - rr.Col1 + 1) * (rr.Row2 - rr.Row1 + 1),
                    HillCells = rr.HillCells,
                    BridgeCells = 0,
                    MatchedGt = false
                });
            }
            return list;
        }
    }
}
