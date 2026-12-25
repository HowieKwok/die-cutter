using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Plugin.FastDefectCoat.Core.Visualization;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>统一尺度空间证据标定参数（生产默认值即 Phase 0 标定值）。</summary>
    public sealed class UnifiedScaleSpaceOptions
    {
        public double CoarseScale { get; set; } = 1.0;
        public double CoarseOverwriteRatio { get; set; } = 0.9;
        public double ValidationMinProminence { get; set; } = 0.8;
        public double ValidationNoiseSigmaMultiple { get; set; } = 1.5;
    }

    /// <summary>
    /// 统一尺度空间证据层（Phase 1 生产路径）：
    /// 在结构层网格上补充粗尺度斑（DoG）证据数组，与细尺度 Hessian 线/斑证据共同组成统一响应场；
    /// 不再作为独立弱斑路线产出候选，后续由 GrayStructureRegionAnalyzer 双类型种子统一检测。
    /// </summary>
    internal static class UnifiedScaleSpaceEvidence
    {
        /// <summary>粗尺度 DoG 响应相对弱斑门限的统一 z 缩放系数（Phase 0 标定值）。</summary>
        internal const double CoarseScale = 1.0;
        /// <summary>粗尺度响应覆盖格判定比例（Phase 0 标定值）：粗斑 top10% 响应需高于原细结构 raw 的该比例。</summary>
        internal const double CoarseOverwriteRatio = 0.9;
        internal const int MarginLeft = 15;
        internal const int MarginRight = 15;
        internal const int MarginTop = 3;
        internal const int MarginBottom = 8;
        /// <summary>粗尺度斑候选统一极值校验：最小原始残差 prominence（Phase 0 标定值）。</summary>
        internal const double CoarseValidationMinProminence = 0.8;
        /// <summary>粗尺度斑候选统一极值校验：局部噪声 σ 倍数（Phase 0 标定值）。</summary>
        internal const double CoarseValidationNoiseSigmaMultiple = 1.5;

        [DllImport("FastDefectCoatAlgo.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int fd_blob_response(IntPtr residual, IntPtr valid, int w, int h,
            IntPtr outResp, IntPtr outSign, IntPtr outScale);

        [ThreadStatic]
        private static double[] tlsPosMags;
        [ThreadStatic]
        private static double[] tlsNegMags;
        [ThreadStatic]
        private static double[] tlsPosHeights;
        [ThreadStatic]
        private static double[] tlsNegHeights;
        [ThreadStatic]
        private static int[] tlsCoarseLabels;
        [ThreadStatic]
        private static byte[] tlsCoarsePeakScale;
        [ThreadStatic]
        private static float[] tlsCoarseResidual;

        /// <summary>在曲面数据上构建统一尺度空间证据（幂等：已完成网格合并时直接返回）。</summary>
        public static bool Apply(GraySurfaceData data,
            double weakPeakThreshold = GrayHillDetectionParams.DefaultWeakSpotPeakThreshold,
            UnifiedScaleSpaceOptions options = null)
        {
            if (data == null || data.FeatureWidth <= 0 || data.FeatureHeight <= 0
                || data.GridWidth <= 0 || data.GridHeight <= 0
                || data.SourceWorkGray == null || data.SourceColumnProfile == null || data.FeatureValid == null)
                return false;
            if (data.UnifiedEvidenceApplied)
                return true;
            double earlyPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                weakPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
            if (GrayHillDetectionParams.IsWeakSpotDisabled(earlyPeak))
                return false;
            int ww = data.FeatureWidth;
            int wh = data.FeatureHeight;
            int n = ww * wh;
            if (data.SourceWorkGray.Length < n || data.FeatureValid.Length < n
                || data.SourceColumnProfile.Length < ww)
                return false;

            double overwriteRatio = options != null && options.CoarseOverwriteRatio > 0
                && !double.IsNaN(options.CoarseOverwriteRatio) ? options.CoarseOverwriteRatio : CoarseOverwriteRatio;

            float[] unifiedZ;
            float[] unifiedHeight;
            float[] coarseZ;
            byte[] dogScale;
            bool nativeUnified = data.NativeUnifiedCoarseZ != null && data.NativeUnifiedZ != null
                && data.NativeUnifiedHeight != null && data.NativeUnifiedDogScale != null
                && data.NativeUnifiedCoarseZ.Length >= n && data.NativeUnifiedZ.Length >= n
                && data.NativeUnifiedHeight.Length >= n && data.NativeUnifiedDogScale.Length >= n;
            if (nativeUnified)
            {
                // v3 原生路径已同帧产出统一响应/粗尺度数组，这里不再分配整幅像素缓冲或二次 P/Invoke
                coarseZ = data.NativeUnifiedCoarseZ;
                unifiedZ = data.NativeUnifiedZ;
                unifiedHeight = data.NativeUnifiedHeight;
                dogScale = data.NativeUnifiedDogScale;
            }
            else
            {
                // 托管回退：与 v3 同公式的残差/DoG/统一响应计算
                float[] residual = new float[n];
                byte[] validBytes = new byte[n];
                for (int y = 0; y < wh; y++)
                {
                    int off = y * ww;
                    for (int x = 0; x < ww; x++)
                    {
                        int idx = off + x;
                        if (!data.FeatureValid[idx]) { residual[idx] = 0f; validBytes[idx] = 0; continue; }
                        residual[idx] = data.SourceWorkGray[idx] - data.SourceColumnProfile[x];
                        validBytes[idx] = 1;
                    }
                }
                float[] dogResp = new float[n];
                sbyte[] dogSign = new sbyte[n];
                dogScale = new byte[n];
                if (!ComputeBlobResponse(residual, validBytes, ww, wh, dogResp, dogSign, dogScale))
                    return false;

                double b = data.ThresholdScale > 0 && !double.IsNaN(data.ThresholdScale) && !double.IsInfinity(data.ThresholdScale)
                    ? data.ThresholdScale
                    : (data.RoiBrightnessGray > 0
                        ? GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(data.RoiBrightnessGray) / GrayAnomalyEnhancer.DefaultRoiBrightnessGray
                        : 1.0);
                double weakScale = Math.Max(b, GrayHillDetectionParams.MinWeakSpotThresholdScale);
                double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                    weakPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
                double weakThreshold = GrayHillDetectionParams.MapWeakSpotResponseThreshold(weakPeak, weakScale);
                // 检测高度使用当前阈值归一化（保留阈值对候选集合的作用）；
                // 统一响应/评分固定按默认粗尺度阈值标定，避免调阈值改变已有候选的分数刻度。
                double weakReference = GrayHillDetectionParams.MapWeakSpotResponseThreshold(
                    GrayHillDetectionParams.DefaultWeakSpotPeakThreshold, weakScale);
                double zGate = GrayHillDetectionParams.ObviousnessReferenceThreshold * GrayAnomalyEnhancer.ZRef;
                double coarseScale = options != null && options.CoarseScale > 0 && !double.IsNaN(options.CoarseScale)
                    ? options.CoarseScale : CoarseScale;
                double detectGain = zGate / Math.Max(1e-6, weakThreshold) * coarseScale;
                double scoreGain = zGate / Math.Max(1e-6, weakReference) * coarseScale;

                float[] fineZ = data.SourceFeature;
                int fineLen = fineZ == null ? 0 : fineZ.Length;
                unifiedZ = new float[n];
                unifiedHeight = new float[n];
                coarseZ = new float[n];
                int interiorX0 = Math.Min(MarginLeft, ww);
                int interiorX1 = Math.Max(interiorX0, ww - MarginRight);
                int interiorY0 = Math.Min(MarginTop, wh);
                int interiorY1 = Math.Max(interiorY0, wh - MarginBottom);
                for (int y = 0; y < wh; y++)
                {
                    int off = y * ww;
                    bool yInside = y >= interiorY0 && y < interiorY1;
                    for (int x = 0; x < ww; x++)
                    {
                        int i = off + x;
                        if (!data.FeatureValid[i]) { unifiedZ[i] = 0f; unifiedHeight[i] = 0f; coarseZ[i] = 0f; continue; }
                        bool inside = yInside && x >= interiorX0 && x < interiorX1;
                        double sign = inside ? dogSign[i] : 0.0;
                        double czDetect = sign * (double)dogResp[i] * detectGain;
                        coarseZ[i] = (float)czDetect;
                        double czScore = sign * (double)dogResp[i] * scoreGain;
                        double fz = i < fineLen && !float.IsNaN(fineZ[i]) && !float.IsInfinity(fineZ[i]) ? fineZ[i] : 0.0;
                        double uz = Math.Abs(czScore) > Math.Abs(fz) ? czScore : fz;
                        if (double.IsNaN(uz) || double.IsInfinity(uz)) uz = 0;
                        unifiedZ[i] = (float)uz;
                        unifiedHeight[i] = (float)GrayStructureScoreAdapter.ZToHeight(uz);
                    }
                }
            }

            // 网格聚合：复用结构网格与线程本地临时数组，避免克隆整份网格与逐格分配 List
            int gw = data.GridWidth;
            int gh = data.GridHeight;
            float[,] origHeights = data.DetectHeights ?? data.Heights;
            float[,] origRaw = data.DetectRawSnr;
            GrayStructureGrid grid = data.StructureGrid;
            if (grid == null || grid.Width != gw || grid.Height != gh)
                grid = CreateBlankStructureGrid(gw, gh);
            if (grid.CoarseBlobHeight == null) grid.CoarseBlobHeight = new float[gh, gw];
            if (grid.CoarseBlobContrast == null) grid.CoarseBlobContrast = new float[gh, gw];
            if (grid.CoarseBlobScale == null) grid.CoarseBlobScale = new float[gh, gw];
            if (grid.HasCoarseBlob == null) grid.HasCoarseBlob = new bool[gh, gw];
            bool inPlace = origHeights != null && origRaw != null && ReferenceEquals(data.Heights, data.DetectHeights);
            float[,] newHeights = origHeights != null && inPlace ? origHeights : new float[gh, gw];
            float[,] newRaw = origRaw != null && inPlace ? origRaw : new float[gh, gw];
            float[] workGray = data.SourceWorkGray;
            float[] colProfile = data.SourceColumnProfile;
            bool[] featureValid = data.FeatureValid;
            bool[,] masked = data.Masked;
            int maxCellW = (ww + gw - 1) / gw + 1;
            int maxCellH = (wh + gh - 1) / gh + 1;
            int cellCapacity = Math.Max(1, maxCellW * maxCellH);
            ParallelWork.RunByWork(gh, gw * gh, 1024, System.Threading.CancellationToken.None, gy =>
            {
                double[] posMags = tlsPosMags;
                if (posMags == null || posMags.Length < cellCapacity) { posMags = new double[cellCapacity]; tlsPosMags = posMags; }
                double[] negMags = tlsNegMags;
                if (negMags == null || negMags.Length < cellCapacity) { negMags = new double[cellCapacity]; tlsNegMags = negMags; }
                double[] posHeights = tlsPosHeights;
                if (posHeights == null || posHeights.Length < cellCapacity) { posHeights = new double[cellCapacity]; tlsPosHeights = posHeights; }
                double[] negHeights = tlsNegHeights;
                if (negHeights == null || negHeights.Length < cellCapacity) { negHeights = new double[cellCapacity]; tlsNegHeights = negHeights; }
                int frStart = gy * wh / gh;
                int frEnd = (gy + 1) * wh / gh;
                if (frEnd <= frStart) frEnd = Math.Min(wh, frStart + 1);
                if (frStart >= wh) frStart = wh - 1;
                if (frEnd > wh) frEnd = wh;
                for (int gx = 0; gx < gw; gx++)
                {
                    grid.HasCoarseBlob[gy, gx] = false;
                    grid.CoarseBlobHeight[gy, gx] = 0f;
                    grid.CoarseBlobContrast[gy, gx] = 0f;
                    grid.CoarseBlobScale[gy, gx] = 0f;
                    if (masked != null && gy < masked.GetLength(0) && gx < masked.GetLength(1) && masked[gy, gx])
                    {
                        newHeights[gy, gx] = 0f;
                        newRaw[gy, gx] = 0f;
                        continue;
                    }
                    int fcStart = gx * ww / gw;
                    int fcEnd = (gx + 1) * ww / gw;
                    if (fcEnd <= fcStart) fcEnd = Math.Min(ww, fcStart + 1);
                    if (fcStart >= ww) fcStart = ww - 1;
                    if (fcEnd > ww) fcEnd = ww;
                    // 正负极性分开聚合：符号、尺度与对比度均取同一主导极性，避免混合幅值后按单点赋号
                    int posCount = 0, negCount = 0;
                    double posMaxAbs = 0, negMaxAbs = 0;
                    double posContrast = 0, negContrast = 0;
                    double posScale = 0, negScale = 0;
                    for (int r = frStart; r < frEnd; r++)
                    {
                        int off = r * ww;
                        for (int c = fcStart; c < fcEnd; c++)
                        {
                            int idx = off + c;
                            if (!featureValid[idx]) continue;
                            double cz = coarseZ[idx];
                            if (cz > 0)
                            {
                                posMags[posCount] = cz;
                                posHeights[posCount] = Math.Abs(GrayStructureScoreAdapter.ZToHeight(cz));
                                if (cz > posMaxAbs)
                                {
                                    posMaxAbs = cz;
                                    posScale = dogScale[idx];
                                    posContrast = workGray[idx] - colProfile[c];
                                }
                                posCount++;
                            }
                            else if (cz < 0)
                            {
                                double mag = -cz;
                                negMags[negCount] = mag;
                                negHeights[negCount] = Math.Abs(GrayStructureScoreAdapter.ZToHeight(cz));
                                if (mag > negMaxAbs)
                                {
                                    negMaxAbs = mag;
                                    negScale = dogScale[idx];
                                    negContrast = workGray[idx] - colProfile[c];
                                }
                                negCount++;
                            }
                        }
                    }
                    double posTop = TopTenMean(posMags, posCount);
                    double negTop = TopTenMean(negMags, negCount);
                    bool light = posTop >= negTop;
                    double coarseRawTop = light ? posTop : negTop;
                    double coarseHeightTop = TopTenMean(light ? posHeights : negHeights, light ? posCount : negCount);
                    double coarseContrastAtMax = light ? posContrast : negContrast;
                    double coarseScaleAtMax = light ? posScale : negScale;
                    bool hasOrigRaw = origRaw != null && gy < origRaw.GetLength(0) && gx < origRaw.GetLength(1);
                    double fineRawMag = hasOrigRaw ? Math.Abs(origRaw[gy, gx]) : 0.0;
                    bool coarseDominates = coarseRawTop > fineRawMag * overwriteRatio && coarseRawTop > 0.1;
                    bool hasOrigHeights = origHeights != null && gy < origHeights.GetLength(0) && gx < origHeights.GetLength(1);
                    if (coarseDominates && hasOrigHeights)
                    {
                        double fineHeight = origHeights[gy, gx];
                        double coarseSign = light ? 1.0 : -1.0;
                        // 粗尺度反极性旁瓣不得覆写已达标准阈值的细尺度结构，避免小暗斑被亮粗响应覆盖
                        if (Math.Abs(fineHeight) >= GrayHillDetectionParams.ObviousnessReferenceThreshold
                            && fineHeight * coarseSign < 0)
                            coarseDominates = false;
                    }
                    if (coarseRawTop > 0.1 && coarseHeightTop > 1e-6)
                    {
                        grid.HasCoarseBlob[gy, gx] = true;
                        grid.CoarseBlobHeight[gy, gx] = (float)(light ? coarseHeightTop : -coarseHeightTop);
                        grid.CoarseBlobContrast[gy, gx] = (float)(light ? Math.Abs(coarseContrastAtMax) : -Math.Abs(coarseContrastAtMax));
                        grid.CoarseBlobScale[gy, gx] = 4f + (float)coarseScaleAtMax;
                    }
                    if (coarseDominates)
                    {
                        newRaw[gy, gx] = (float)(light ? coarseRawTop : -coarseRawTop);
                        newHeights[gy, gx] = (float)(light ? coarseHeightTop : -coarseHeightTop);
                    }
                    else
                    {
                        newRaw[gy, gx] = hasOrigRaw ? origRaw[gy, gx] : 0f;
                        newHeights[gy, gx] = hasOrigHeights ? origHeights[gy, gx] : 0f;
                    }
                }
            });
            data.Heights = newHeights;
            data.DetectHeights = newHeights;
            data.DetectRawSnr = newRaw;
            data.StructureGrid = grid;
            data.SourceFeature = unifiedZ;
            data.SourceFeatureHeight = unifiedHeight;
            data.UnifiedEvidenceApplied = true;
            return true;
        }

        /// <summary>粗尺度斑候选（峰值落在粗尺度主导格且细结构未达种子级）的原始残差独立极值/prominence 校验。</summary>
        public static List<GrayRefinedDefectRegion> FilterCoarseCandidates(GraySurfaceData data,
            List<GrayRefinedDefectRegion> regions, UnifiedScaleSpaceOptions options = null)
        {
            if (regions == null || regions.Count == 0 || data == null || data.StructureGrid == null) return regions;
            int srcW = data.SourceWidth;
            int srcH = data.SourceHeight;
            int workW = data.FeatureWidth;
            int workH = data.FeatureHeight;
            int gw = data.GridWidth;
            int gh = data.GridHeight;
            if (srcW <= 0 || srcH <= 0 || workW <= 0 || workH <= 0 || gw <= 0 || gh <= 0) return regions;
            if (data.SourceWorkGray == null || data.SourceColumnProfile == null || data.FeatureValid == null) return regions;
            int n = workW * workH;
            if (data.SourceWorkGray.Length < n || data.FeatureValid.Length < n
                || data.SourceColumnProfile.Length < workW) return regions;
            GrayStructureGrid grid = data.StructureGrid;
            if (grid.HasCoarseBlob == null || grid.CoarseBlobScale == null) return regions;
            int[] regionToCompact = new int[regions.Count];
            for (int i = 0; i < regionToCompact.Length; i++) regionToCompact[i] = -1;
            List<int> coarseRegionIdx = new List<int>();
            for (int i = 0; i < regions.Count; i++)
            {
                GrayRefinedDefectRegion r = regions[i];
                if (r == null) continue;
                if (r.Source != GrayRefinedRegionSource.Hill && r.Source != GrayRefinedRegionSource.WeakBlob) continue;
                int lr = r.PeakRow - data.SourceRow0;
                int lc = r.PeakCol - data.SourceCol0;
                int gr = Math.Max(0, Math.Min(gh - 1, (int)((long)lr * gh / srcH)));
                int gc = Math.Max(0, Math.Min(gw - 1, (int)((long)lc * gw / srcW)));
                if (!IsCoarseGridCell(grid, gr, gc)) continue;
                regionToCompact[i] = coarseRegionIdx.Count;
                coarseRegionIdx.Add(i);
            }
            if (coarseRegionIdx.Count == 0) return regions;

            int[] labels = tlsCoarseLabels;
            if (labels == null || labels.Length < n) { labels = new int[n]; tlsCoarseLabels = labels; }
            for (int i = 0; i < n; i++) labels[i] = -1;
            byte[] peakScale = tlsCoarsePeakScale;
            if (peakScale == null || peakScale.Length < n) { peakScale = new byte[n]; tlsCoarsePeakScale = peakScale; }
            else Array.Clear(peakScale, 0, n);
            List<HysteresisRegion> raws = new List<HysteresisRegion>();
            bool[] accepted = new bool[coarseRegionIdx.Count];
            for (int k = 0; k < coarseRegionIdx.Count; k++)
            {
                GrayRefinedDefectRegion r = regions[coarseRegionIdx[k]];
                int minX = int.MaxValue, maxX = -1, minY = int.MaxValue, maxY = -1, area = 0;
                MaskRun[] runs = r.WorkMaskRuns;
                if (runs != null)
                {
                    for (int i = 0; i < runs.Length; i++)
                    {
                        MaskRun run = runs[i];
                        if (run.Row < 0 || run.Row >= workH) continue;
                        int c1 = Math.Max(0, run.Col1);
                        int c2 = Math.Min(workW - 1, run.Col2);
                        if (c2 < c1) continue;
                        for (int x = c1; x <= c2; x++)
                        {
                            int idx = run.Row * workW + x;
                            if (labels[idx] < 0) labels[idx] = k;
                        }
                        area += c2 - c1 + 1;
                        if (c1 < minX) minX = c1;
                        if (c2 > maxX) maxX = c2;
                        if (run.Row < minY) minY = run.Row;
                        if (run.Row > maxY) maxY = run.Row;
                    }
                }
                if (area <= 0 || maxX < minX || maxY < minY)
                {
                    int localC1 = Math.Max(0, r.Col1 - data.SourceCol0);
                    int localC2 = Math.Min(srcW - 1, r.Col2 - data.SourceCol0);
                    int localR1 = Math.Max(0, r.Row1 - data.SourceRow0);
                    int localR2 = Math.Min(srcH - 1, r.Row2 - data.SourceRow0);
                    minX = Math.Max(0, (int)((long)localC1 * workW / srcW));
                    maxX = Math.Min(workW - 1, (int)((long)localC2 * workW / srcW));
                    minY = Math.Max(0, (int)((long)localR1 * workH / srcH));
                    maxY = Math.Min(workH - 1, (int)((long)localR2 * workH / srcH));
                    area = Math.Max(1, (maxX - minX + 1) * (maxY - minY + 1));
                    for (int y = minY; y <= maxY; y++)
                        for (int x = minX; x <= maxX; x++)
                            if (labels[y * workW + x] < 0) labels[y * workW + x] = k;
                }
                int peakLocalC = Math.Max(0, Math.Min(srcW - 1, r.PeakCol - data.SourceCol0));
                int peakLocalR = Math.Max(0, Math.Min(srcH - 1, r.PeakRow - data.SourceRow0));
                int peakX = Math.Max(minX, Math.Min(maxX, (int)((long)peakLocalC * workW / srcW)));
                int peakY = Math.Max(minY, Math.Min(maxY, (int)((long)peakLocalR * workH / srcH)));
                int lr = r.PeakRow - data.SourceRow0;
                int lc = r.PeakCol - data.SourceCol0;
                int gr = Math.Max(0, Math.Min(gh - 1, (int)((long)lr * gh / srcH)));
                int gc2 = Math.Max(0, Math.Min(gw - 1, (int)((long)lc * gw / srcW)));
                int sc = Math.Max(0, Math.Min(3, (int)Math.Round(grid.CoarseBlobScale[gr, gc2] - 4f)));
                peakScale[peakY * workW + peakX] = (byte)sc;
                raws.Add(new HysteresisRegion
                {
                    Id = k,
                    Area = area,
                    MinX = minX,
                    MaxX = maxX,
                    MinY = minY,
                    MaxY = maxY,
                    PeakX = peakX,
                    PeakY = peakY,
                    Peak = (float)r.UnifiedZ,
                    PeakSign = r.IsLight ? (sbyte)1 : (sbyte)-1
                });
                accepted[k] = true;
            }
            float[] residual = tlsCoarseResidual;
            if (residual == null || residual.Length < n) { residual = new float[n]; tlsCoarseResidual = residual; }
            for (int y = 0; y < workH; y++)
            {
                int off = y * workW;
                for (int x = 0; x < workW; x++)
                {
                    int idx = off + x;
                    residual[idx] = data.FeatureValid[idx]
                        ? data.SourceWorkGray[idx] - data.SourceColumnProfile[x] : 0f;
                }
            }
            double brightnessScale = data.ThresholdScale > 0 && !double.IsNaN(data.ThresholdScale)
                ? data.ThresholdScale
                : (data.RoiBrightnessGray > 0
                    ? GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(data.RoiBrightnessGray) / GrayAnomalyEnhancer.DefaultRoiBrightnessGray
                    : 1.0);
            double minProminence = options != null && options.ValidationMinProminence >= 0
                && !double.IsNaN(options.ValidationMinProminence)
                ? options.ValidationMinProminence : CoarseValidationMinProminence;
            double noiseMultiple = options != null && options.ValidationNoiseSigmaMultiple >= 0
                && !double.IsNaN(options.ValidationNoiseSigmaMultiple)
                ? options.ValidationNoiseSigmaMultiple : CoarseValidationNoiseSigmaMultiple;
            WeakExtremumValidator.Filter(raws, accepted, labels, residual, data.FeatureValid,
                workW, workH, null, peakScale, brightnessScale, minProminence, noiseMultiple, null);
            List<GrayRefinedDefectRegion> kept = new List<GrayRefinedDefectRegion>(regions.Count);
            for (int i = 0; i < regions.Count; i++)
            {
                int compact = regionToCompact[i];
                if (compact >= 0 && !accepted[compact]) continue;
                if (regions[i] != null) kept.Add(regions[i]);
            }
            return kept;
        }

        /// <summary>判断候选峰值是否落在粗尺度斑主导格（细结构未达种子级）。</summary>
        public static bool IsCoarseUnifiedRegion(GraySurfaceData data, GrayRefinedDefectRegion region,
            int gridW, int gridH, int srcW, int srcH, int originRow, int originCol)
        {
            if (data == null || data.StructureGrid == null || region == null
                || gridW <= 0 || gridH <= 0 || srcW <= 0 || srcH <= 0) return false;
            int lr = region.PeakRow - originRow;
            int lc = region.PeakCol - originCol;
            int gr = Math.Max(0, Math.Min(gridH - 1, (int)((long)lr * gridH / srcH)));
            int gc = Math.Max(0, Math.Min(gridW - 1, (int)((long)lc * gridW / srcW)));
            return IsCoarseGridCell(data.StructureGrid, gr, gc);
        }

        private static bool IsCoarseGridCell(GrayStructureGrid grid, int gr, int gc)
        {
            if (grid == null || grid.HasCoarseBlob == null || grid.CoarseBlobScale == null
                || grid.CoarseBlobHeight == null) return false;
            if (gr < 0 || gr >= grid.Height || gc < 0 || gc >= grid.Width) return false;
            if (!grid.HasCoarseBlob[gr, gc] || grid.CoarseBlobScale[gr, gc] < 4f) return false;
            float maxFine = grid.HasStructure != null && grid.HasStructure[gr, gc]
                ? Math.Max(Math.Abs(grid.LineHeight[gr, gc]), Math.Abs(grid.BlobHeight[gr, gc])) : 0f;
            return maxFine < (float)GrayHillDetectionParams.ObviousnessReferenceThreshold - 1e-6f;
        }

        private static bool ComputeBlobResponse(float[] residual, byte[] validBytes, int w, int h,
            float[] resp, sbyte[] sign, byte[] scale)
        {
            GCHandle hRes = default(GCHandle), hValid = default(GCHandle), hResp = default(GCHandle), hSign = default(GCHandle), hScale = default(GCHandle);
            try
            {
                hRes = GCHandle.Alloc(residual, GCHandleType.Pinned);
                hValid = GCHandle.Alloc(validBytes, GCHandleType.Pinned);
                hResp = GCHandle.Alloc(resp, GCHandleType.Pinned);
                hSign = GCHandle.Alloc(sign, GCHandleType.Pinned);
                hScale = GCHandle.Alloc(scale, GCHandleType.Pinned);
                if (fd_blob_response(hRes.AddrOfPinnedObject(), hValid.AddrOfPinnedObject(), w, h,
                        hResp.AddrOfPinnedObject(), hSign.AddrOfPinnedObject(), hScale.AddrOfPinnedObject()) == 0)
                    return true;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (BadImageFormatException) { }
            finally
            {
                if (hRes.IsAllocated) hRes.Free();
                if (hValid.IsAllocated) hValid.Free();
                if (hResp.IsAllocated) hResp.Free();
                if (hSign.IsAllocated) hSign.Free();
                if (hScale.IsAllocated) hScale.Free();
            }
            // 托管回退：与原生 RunBlobResponse 同尺度/同盒式 DoG
            int n = w * h;
            double[] scales = GrayDefectRefiner.BlobScales;
            int blurCount = scales.Length * 2;
            bool anyInvalid = false;
            for (int i = 0; i < n; i++)
            {
                if (validBytes[i] == 0) { anyInvalid = true; break; }
            }
            float[][] blur = new float[blurCount][];
            float[][] bufA = anyInvalid ? null : new float[blurCount][];
            float[][] bufB = anyInvalid ? null : new float[blurCount][];
            for (int i = 0; i < blurCount; i++)
            {
                blur[i] = new float[n];
                if (!anyInvalid)
                {
                    bufA[i] = new float[n];
                    bufB[i] = new float[n];
                }
            }
            Parallel.For(0, blurCount, task =>
            {
                int si = task >> 1;
                double sigma = scales[si] * ((task & 1) == 0 ? 1.0 : 1.6);
                double boxW = Math.Sqrt(12.0 * sigma * sigma / 3.0 + 1.0);
                int box = (int)Math.Round(boxW);
                if (box < 1) box = 1;
                if (!anyInvalid)
                {
                    GrayDefectRefiner.BoxBlur3(residual, blur[task], bufA[task], bufB[task], w, h, box);
                    return;
                }
                // 归一化卷积：只统计有效像素，避免屏蔽/无效像素按 0 参与模糊产生边缘伪响应
                float[] numDst = new float[n];
                float[] denSrc = new float[n];
                float[] denDst = new float[n];
                float[] scratchA = new float[n];
                float[] scratchB = new float[n];
                float[] src = blur[task];
                for (int i = 0; i < n; i++)
                {
                    bool ok = validBytes[i] != 0;
                    src[i] = ok ? residual[i] : 0f;
                    denSrc[i] = ok ? 1f : 0f;
                }
                GrayDefectRefiner.BoxBlur3(src, numDst, scratchA, scratchB, w, h, box);
                GrayDefectRefiner.BoxBlur3(denSrc, denDst, src, scratchB, w, h, box);
                for (int i = 0; i < n; i++)
                    src[i] = denDst[i] > 1e-6f ? numDst[i] / denDst[i] : 0f;
            });
            for (int i = 0; i < n; i++)
            {
                if (validBytes[i] == 0) { resp[i] = 0f; sign[i] = 0; scale[i] = 0; continue; }
                float best = 0f;
                sbyte s = 0;
                byte sc = 0;
                for (int si = 0; si < scales.Length; si++)
                {
                    float d = blur[si * 2][i] - blur[si * 2 + 1][i];
                    float ad = d >= 0 ? d : -d;
                    if (ad > best)
                    {
                        best = ad;
                        s = d >= 0 ? (sbyte)1 : (sbyte)-1;
                        sc = (byte)si;
                    }
                }
                resp[i] = best;
                sign[i] = s;
                scale[i] = sc;
            }
            return true;
        }

        internal static double TopTenMean(double[] values, int count)
        {
            if (values == null || count <= 0) return 0;
            int top = Math.Max(1, (count + 9) / 10);
            if (top >= count)
            {
                for (int i = 1; i < count; i++)
                {
                    double v = values[i];
                    int j = i - 1;
                    while (j >= 0 && values[j] > v) { values[j + 1] = values[j]; j--; }
                    values[j + 1] = v;
                }
                double total = 0;
                for (int i = 0; i < count; i++) total += values[i];
                return total / count;
            }
            if (top == 1)
            {
                double max = values[0];
                for (int i = 1; i < count; i++) if (values[i] > max) max = values[i];
                return max;
            }
            for (int i = 1; i < count; i++)
            {
                double v = values[i];
                int j = i - 1;
                while (j >= 0 && values[j] > v) { values[j + 1] = values[j]; j--; }
                values[j + 1] = v;
            }
            double sum = 0;
            for (int i = count - top; i < count; i++) sum += values[i];
            return sum / top;
        }

        private static GrayStructureGrid CreateBlankStructureGrid(int gw, int gh)
        {
            return new GrayStructureGrid
            {
                Width = gw,
                Height = gh,
                LineHeight = new float[gh, gw],
                BlobHeight = new float[gh, gw],
                LineContrast = new float[gh, gw],
                BlobContrast = new float[gh, gw],
                OrientationCos2 = new float[gh, gw],
                OrientationSin2 = new float[gh, gw],
                Coherence = new float[gh, gw],
                SupportLength = new float[gh, gw],
                SupportRatio = new float[gh, gw],
                LineScale = new float[gh, gw],
                BlobScale = new float[gh, gw],
                DominantType = new byte[gh, gw],
                Polarity = new sbyte[gh, gw],
                HasStructure = new bool[gh, gw]
            };
        }

        private static GrayStructureGrid CloneStructureGrid(GrayStructureGrid s, int gw, int gh)
        {
            GrayStructureGrid g = CreateBlankStructureGrid(gw, gh);
            for (int r = 0; r < gh; r++)
            {
                for (int c = 0; c < gw; c++)
                {
                    g.LineHeight[r, c] = s.LineHeight[r, c];
                    g.BlobHeight[r, c] = s.BlobHeight[r, c];
                    g.LineContrast[r, c] = s.LineContrast[r, c];
                    g.BlobContrast[r, c] = s.BlobContrast[r, c];
                    g.OrientationCos2[r, c] = s.OrientationCos2[r, c];
                    g.OrientationSin2[r, c] = s.OrientationSin2[r, c];
                    g.Coherence[r, c] = s.Coherence[r, c];
                    g.SupportLength[r, c] = s.SupportLength[r, c];
                    g.SupportRatio[r, c] = s.SupportRatio[r, c];
                    g.LineScale[r, c] = s.LineScale[r, c];
                    g.BlobScale[r, c] = s.BlobScale[r, c];
                    g.DominantType[r, c] = s.DominantType[r, c];
                    g.Polarity[r, c] = s.Polarity[r, c];
                    g.HasStructure[r, c] = s.HasStructure[r, c];
                }
            }
            return g;
        }
    }
}
