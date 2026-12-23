using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 候选显示几何精修器。
    /// 检测与弱斑掩码只在工作分辨率（最长边 384 / 网格 128）生成，显式轮廓由合并后的完整候选掩码
    /// （WorkMaskRuns）映射到源图；本类以同一完整候选掩码为支撑、源图列背景残差为极性权重，
    /// 在源图分辨率上重算缺陷能量中心与主轴，输出圆形中心及 HALCON gen_rectangle2 口径的旋转矩形。
    /// 矩形范围与右侧 NG Region 预览的候选区域同源，圆心/矩形中心落在主缺陷能量中心与中轴线上。
    /// </summary>
    internal static class GrayDefectGeometryRefiner
    {
        internal const string CenterRowKey = "geom_center_row";
        internal const string CenterColKey = "geom_center_col";
        internal const string RectRowKey = "geom_rect_row";
        internal const string RectColKey = "geom_rect_col";
        internal const string RectPhiKey = "geom_rect_phi";
        internal const string RectLength1Key = "geom_rect_length1";
        internal const string RectLength2Key = "geom_rect_length2";
        internal const string ValidKey = "geom_valid";

        private const double MinWeight = 1e-6;
        /// <summary>候选掩码置信提纯：相对列背景的绝对残差下限（工作灰度级），剔除低嫌疑尾部。</summary>
        private const double MaskConfidenceFloor = 5.0;
        /// <summary>残差下限相对候选峰值的比例保护，避免强缺陷只保留峰值尖点。</summary>
        private const double MaskConfidencePeakRatio = 0.15;
        /// <summary>提纯后连通块保留比例：面积小于最大连通块该比例的孤立噪声块剔除。</summary>
        private const double MaskComponentMinAreaRatio = 0.03;
        /// <summary>主轴/次轴方差比低于该值时视为近各向同性，矩形按图像坐标轴对齐，避免随机角度抖动。</summary>
        private const double MinAnisotropyRatio = 1.15;
        private const double AxisEps = 1e-12;

        /// <summary>为全部精修候选计算源图分辨率显示几何。</summary>
        public static void Apply(GraySurfaceData data, GrayRoiSource source,
            List<GrayRefinedDefectRegion> regions,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol,
            float[] colProfile, float[] work, bool[] workValid)
        {
            if (data == null || regions == null || regions.Count == 0
                || workW <= 0 || workH <= 0 || srcW <= 0 || srcH <= 0) return;
            float[] bgCol = BuildSourceColumnBackground(colProfile, workW, srcW);
            if (regions.Count >= 4)
            {
                // 各候选几何精修互相独立：并行处理以缩短多候选图像的插件耗时
                int degree = Math.Min(8, regions.Count);
                System.Threading.Tasks.Parallel.For(0, regions.Count,
                    new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = degree }, i =>
                {
                    GrayRefinedDefectRegion region = regions[i];
                    if (region == null) return;
                    SourceReader reader = SourceReader.TryCreate(source, srcW, srcH, originRow, originCol);
                    if (region.Source != GrayRefinedRegionSource.VerticalSliver
                        && region.Source != GrayRefinedRegionSource.EdgeDarkBand)
                    {
                        TrimRegionMaskByConfidence(region, work, workValid, colProfile,
                            workW, workH, srcW, srcH, originRow, originCol);
                    }
                    ComputeRegionGeometry(region, region.WorkMaskRuns, reader, bgCol,
                        workW, workH, srcW, srcH, originRow, originCol);
                });
                return;
            }
            SourceReader seqReader = SourceReader.TryCreate(source, srcW, srcH, originRow, originCol);
            for (int i = 0; i < regions.Count; i++)
            {
                GrayRefinedDefectRegion region = regions[i];
                if (region == null) continue;
                // 置信提纯：低响应尾部和孤立噪声不参与 Region 与矩形范围，中心仍按源图残差加权
                if (region.Source != GrayRefinedRegionSource.VerticalSliver
                    && region.Source != GrayRefinedRegionSource.EdgeDarkBand)
                {
                    TrimRegionMaskByConfidence(region, work, workValid, colProfile,
                        workW, workH, srcW, srcH, originRow, originCol);
                }
                ComputeRegionGeometry(region, region.WorkMaskRuns, seqReader, bgCol,
                    workW, workH, srcW, srcH, originRow, originCol);
            }
        }

        /// <summary>
        /// 按工作灰度相对列背景的同极性残差对候选掩码做置信提纯：
        /// 只保留残差达到候选峰值固定比例的像素，并同步更新 WorkMaskRuns、亮暗子掩码与源图外接框。
        /// 合并判定探针调用时亮暗子掩码为空，按 region.IsLight 单极性提纯；合并后对最终候选调用则处理复合掩码。
        /// </summary>
        internal static void TrimRegionMaskByConfidence(GrayRefinedDefectRegion region,
            float[] work, bool[] workValid, float[] colProfile,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            if (region == null || work == null || work.Length < workW * workH) return;
            MaskRun[] unionRuns = region.WorkMaskRuns;
            if (unionRuns == null || unionRuns.Length == 0) return;
            bool hasLight = region.LightMaskRuns != null && region.LightMaskRuns.Length > 0;
            bool hasDark = region.DarkMaskRuns != null && region.DarkMaskRuns.Length > 0;
            int unionMode = hasLight && hasDark ? 0 : (region.IsLight ? 1 : -1);
            // 原峰值映射到工作坐标：若峰值像素保留则保护其连通块，否则后续把峰值重定位到保留核心内
            bool peakMapped = TryMapSourceToWork(region.PeakRow, region.PeakCol,
                originRow, originCol, workW, workH, srcW, srcH, out int peakWy, out int peakWx);
            MaskRun[] trimmedUnion = TrimRuns(unionRuns, unionMode, work, workValid, colProfile, workW, workH);
            if (trimmedUnion == null || trimmedUnion.Length == 0) return;
            // 峰值源坐标落在保留掩码块附近（允许 1 个工作像素映射误差）时保护该连通块并保留原峰值
            int protectWy = -1, protectWx = -1;
            bool protectPeak = false;
            if (peakMapped)
                protectPeak = TryFindNearbyWorkPixel(trimmedUnion, peakWy, peakWx, 1, out protectWy, out protectWx);
            trimmedUnion = FilterSmallComponents(trimmedUnion,
                protectPeak ? protectWy : -1, protectPeak ? protectWx : -1, protectPeak);
            if (trimmedUnion == null || trimmedUnion.Length == 0) return;
            region.WorkMaskRuns = trimmedUnion;
            if (hasLight)
            {
                MaskRun[] light = TrimRuns(region.LightMaskRuns, 1, work, workValid, colProfile, workW, workH);
                int lightWy = -1, lightWx = -1;
                bool protectLightPeak = protectPeak && !hasDark
                    && TryFindNearbyWorkPixel(light, peakWy, peakWx, 1, out lightWy, out lightWx);
                light = FilterSmallComponents(light,
                    protectLightPeak ? lightWy : -1, protectLightPeak ? lightWx : -1, protectLightPeak);
                if (light != null && light.Length > 0) region.LightMaskRuns = light;
            }
            if (hasDark)
            {
                MaskRun[] dark = TrimRuns(region.DarkMaskRuns, -1, work, workValid, colProfile, workW, workH);
                int darkWy = -1, darkWx = -1;
                bool protectDarkPeak = protectPeak && !hasLight
                    && TryFindNearbyWorkPixel(dark, peakWy, peakWx, 1, out darkWy, out darkWx);
                dark = FilterSmallComponents(dark,
                    protectDarkPeak ? darkWy : -1, protectDarkPeak ? darkWx : -1, protectDarkPeak);
                if (dark != null && dark.Length > 0) region.DarkMaskRuns = dark;
            }
            UpdateSourceBoundingBox(region, trimmedUnion, workW, workH, srcW, srcH, originRow, originCol);
            bool peakInside = protectPeak
                && region.PeakRow >= region.Row1 && region.PeakRow <= region.Row2
                && region.PeakCol >= region.Col1 && region.PeakCol <= region.Col2;
            // 原峰值不在最终保留区域范围内时，把峰值位置对齐到保留核心内的最大置信点
            if (!peakInside)
            {
                if (FindBestConfidencePoint(trimmedUnion, unionMode, work, workValid, colProfile, workW, workH,
                        out int bestWy, out int bestWx))
                {
                    region.PeakRow = originRow + (int)((bestWy + 0.5) * srcH / workH);
                    region.PeakCol = originCol + (int)((bestWx + 0.5) * srcW / workW);
                    if (region.PeakRow >= originRow + srcH) region.PeakRow = originRow + srcH - 1;
                    if (region.PeakCol >= originCol + srcW) region.PeakCol = originCol + srcW - 1;
                }
            }
        }

        private static bool TryMapSourceToWork(int peakRow, int peakCol,
            int originRow, int originCol, int workW, int workH, int srcW, int srcH,
            out int workRow, out int workCol)
        {
            workRow = workCol = -1;
            int localRow = peakRow - originRow;
            int localCol = peakCol - originCol;
            if (localRow < 0 || localRow >= srcH || localCol < 0 || localCol >= srcW) return false;
            workRow = (int)(((long)localRow + 1) * workH - 1) / srcH;
            workCol = (int)(((long)localCol + 1) * workW - 1) / srcW;
            if (workRow < 0) workRow = 0; else if (workRow >= workH) workRow = workH - 1;
            if (workCol < 0) workCol = 0; else if (workCol >= workW) workCol = workW - 1;
            return true;
        }

        private static bool TryFindNearbyWorkPixel(MaskRun[] runs, int workRow, int workCol, int radius,
            out int foundRow, out int foundCol)
        {
            foundRow = foundCol = -1;
            if (runs == null || workRow < 0 || workCol < 0) return false;
            int bestDist = int.MaxValue;
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                int dr = Math.Abs(run.Row - workRow);
                if (dr > radius) continue;
                int c = workCol;
                if (c < run.Col1) c = run.Col1;
                else if (c > run.Col2) c = run.Col2;
                int dist = dr + Math.Abs(c - workCol);
                if (dist <= radius && dist < bestDist)
                {
                    bestDist = dist;
                    foundRow = run.Row;
                    foundCol = c;
                }
            }
            return foundRow >= 0;
        }

        private static bool FindBestConfidencePoint(MaskRun[] runs, int mode,
            float[] work, bool[] workValid, float[] colProfile, int workW, int workH,
            out int bestRow, out int bestCol)
        {
            bestRow = bestCol = -1;
            double best = double.NegativeInfinity;
            if (runs == null) return false;
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                if (run.Col2 < run.Col1 || run.Row < 0 || run.Row >= workH) continue;
                int c1 = Math.Max(0, run.Col1);
                int c2 = Math.Min(workW - 1, run.Col2);
                int rowOffset = run.Row * workW;
                for (int c = c1; c <= c2; c++)
                {
                    double w = PixelConfidence(rowOffset + c, c, mode, work, workValid, colProfile);
                    if (w > best)
                    {
                        best = w;
                        bestRow = run.Row;
                        bestCol = c;
                    }
                }
            }
            return bestRow >= 0 && best > 0;
        }

        /// <summary>按残差置信阈值裁剪工作掩码行游程；mode=0 取残差绝对值，1/-1 取亮/暗极性正残差。</summary>
        private static MaskRun[] TrimRuns(MaskRun[] runs, int mode, float[] work, bool[] workValid,
            float[] colProfile, int workW, int workH)
        {
            if (runs == null || runs.Length == 0) return null;
            double maxWeight = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                if (run.Col2 < run.Col1 || run.Row < 0 || run.Row >= workH) continue;
                int c1 = Math.Max(0, run.Col1);
                int c2 = Math.Min(workW - 1, run.Col2);
                int rowOffset = run.Row * workW;
                for (int c = c1; c <= c2; c++)
                {
                    double w = PixelConfidence(rowOffset + c, c, mode, work, workValid, colProfile);
                    if (w > maxWeight) maxWeight = w;
                }
            }
            if (maxWeight <= MinWeight) return null;
            double threshold = Math.Max(MaskConfidenceFloor, maxWeight * MaskConfidencePeakRatio);
            if (threshold >= maxWeight) threshold = maxWeight * 0.5;
            List<MaskRun> kept = new List<MaskRun>();
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                if (run.Col2 < run.Col1 || run.Row < 0 || run.Row >= workH) continue;
                int c1 = Math.Max(0, run.Col1);
                int c2 = Math.Min(workW - 1, run.Col2);
                int rowOffset = run.Row * workW;
                int start = -1;
                for (int c = c1; c <= c2; c++)
                {
                    bool keep = PixelConfidence(rowOffset + c, c, mode, work, workValid, colProfile) >= threshold;
                    if (keep)
                    {
                        if (start < 0) start = c;
                    }
                    else if (start >= 0)
                    {
                        kept.Add(new MaskRun { Row = run.Row, Col1 = start, Col2 = c - 1 });
                        start = -1;
                    }
                }
                if (start >= 0)
                    kept.Add(new MaskRun { Row = run.Row, Col1 = start, Col2 = c2 });
            }
            return kept.Count == 0 ? null : kept.ToArray();
        }


        /// <summary>按 8 邻域连通块面积过滤提纯后的掩码碎片，防止零星噪声点拉大外接范围。</summary>
        private static MaskRun[] FilterSmallComponents(MaskRun[] runs, int protectRow, int protectCol, bool protect)
        {
            if (runs == null || runs.Length <= 1) return runs;
            int n = runs.Length;
            int[] parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            // 相邻行滑窗比较行游程区间，8 邻域覆盖对角相邻
            int rowStart = 0;
            while (rowStart < n)
            {
                int row = runs[rowStart].Row;
                int rowEnd = rowStart + 1;
                while (rowEnd < n && runs[rowEnd].Row == row) rowEnd++;
                if (rowEnd < n)
                {
                    int nextRow = runs[rowEnd].Row;
                    if (nextRow == row + 1)
                    {
                        int nextEnd = rowEnd + 1;
                        while (nextEnd < n && runs[nextEnd].Row == nextRow) nextEnd++;
                        int a = rowStart, b = rowEnd;
                        while (a < rowEnd && b < nextEnd)
                        {
                            if (runs[a].Col2 + 1 < runs[b].Col1) { a++; continue; }
                            if (runs[b].Col2 + 1 < runs[a].Col1) { b++; continue; }
                            UnionRun(parent, a, b);
                            if (runs[a].Col2 <= runs[b].Col2) a++; else b++;
                        }
                    }
                }
                rowStart = rowEnd;
            }
            long[] area = new long[n];
            for (int i = 0; i < n; i++)
            {
                int root = FindRunRoot(parent, i);
                area[root] += runs[i].Col2 - runs[i].Col1 + 1;
            }
            long maxArea = 0;
            for (int i = 0; i < n; i++)
                if (area[i] > maxArea) maxArea = area[i];
            if (maxArea <= 0) return runs;
            double minArea = Math.Max(2.0, maxArea * MaskComponentMinAreaRatio);
            int protectRoot = -1;
            if (protect)
            {
                for (int i = 0; i < n; i++)
                {
                    if (runs[i].Row == protectRow && protectCol >= runs[i].Col1 && protectCol <= runs[i].Col2)
                    {
                        protectRoot = FindRunRoot(parent, i);
                        break;
                    }
                }
            }
            List<MaskRun> kept = new List<MaskRun>();
            for (int i = 0; i < n; i++)
            {
                int root = FindRunRoot(parent, i);
                if (area[root] >= minArea || root == protectRoot) kept.Add(runs[i]);
            }
            return kept.Count == 0 ? null : kept.ToArray();
        }

        private static int FindRunRoot(int[] parent, int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }
            return x;
        }

        private static void UnionRun(int[] parent, int a, int b)
        {
            int ra = FindRunRoot(parent, a);
            int rb = FindRunRoot(parent, b);
            if (ra != rb) parent[rb] = ra;
        }

        private static double PixelConfidence(int index, int col, int mode,
            float[] work, bool[] workValid, float[] colProfile)
        {
            if (workValid != null && index < workValid.Length && !workValid[index]) return 0;
            double gray = work[index];
            if (double.IsNaN(gray) || double.IsInfinity(gray)) return 0;
            double bg = colProfile != null && col < colProfile.Length ? colProfile[col] : 0;
            double d = gray - bg;
            if (mode > 0) return d > 0 ? d : 0;
            if (mode < 0) return d < 0 ? -d : 0;
            return Math.Abs(d);
        }

        private static void UpdateSourceBoundingBox(GrayRefinedDefectRegion region, MaskRun[] runs,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            if (runs == null || runs.Length == 0) return;
            int minRow = int.MaxValue, maxRow = int.MinValue, minCol = int.MaxValue, maxCol = int.MinValue;
            for (int i = 0; i < runs.Length; i++)
            {
                if (!TryMapRunRect(runs[i], workW, workH, srcW, srcH,
                        out int sr0, out int sr1, out int sc0, out int sc1)) continue;
                if (sr0 < minRow) minRow = sr0;
                if (sr1 > maxRow) maxRow = sr1;
                if (sc0 < minCol) minCol = sc0;
                if (sc1 > maxCol) maxCol = sc1;
            }
            if (minRow > maxRow || minCol > maxCol) return;
            region.Row1 = originRow + minRow;
            region.Row2 = originRow + maxRow;
            region.Col1 = originCol + minCol;
            region.Col2 = originCol + maxCol;
        }

        /// <summary>按工作列剖面双线性展开到源图列，作为源像素残差背景。</summary>
        private static float[] BuildSourceColumnBackground(float[] colProfile, int workW, int srcW)
        {
            if (colProfile == null || colProfile.Length == 0 || workW <= 0 || srcW <= 0) return null;
            float[] bg = new float[srcW];
            int profileLen = Math.Min(workW, colProfile.Length);
            if (profileLen <= 0) return null;
            for (int c = 0; c < srcW; c++)
            {
                double wx = (c + 0.5) * profileLen / (double)srcW - 0.5;
                if (wx <= 0) { bg[c] = colProfile[0]; continue; }
                if (wx >= profileLen - 1) { bg[c] = colProfile[profileLen - 1]; continue; }
                int i0 = (int)wx;
                double f = wx - i0;
                bg[c] = (float)(colProfile[i0] * (1.0 - f) + colProfile[i0 + 1] * f);
            }
            return bg;
        }

        private static void ComputeRegionGeometry(GrayRefinedDefectRegion region, MaskRun[] runs,
            SourceReader reader, float[] bgCol,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            if (runs == null || runs.Length == 0)
            {
                SetBBoxFallback(region, srcW, srcH, originRow, originCol);
                return;
            }
            if (region.Source == GrayRefinedRegionSource.VerticalSliver
                || region.Source == GrayRefinedRegionSource.EdgeDarkBand)
            {
                // 剖面通道候选本身就是整高/整宽条带，直接按候选掩码几何计算，不做灰度加权
                if (!ComputeMaskGeometry(region, runs, workW, workH, srcW, srcH, originRow, originCol))
                    SetBBoxFallback(region, srcW, srcH, originRow, originCol);
                return;
            }
            bool weightedOk = TryComputeWeightedGeometry(region, runs, reader, bgCol,
                workW, workH, srcW, srcH, originRow, originCol);
            if (!weightedOk)
            {
                if (!ComputeMaskGeometry(region, runs, workW, workH, srcW, srcH, originRow, originCol))
                    SetBBoxFallback(region, srcW, srcH, originRow, originCol);
            }
        }

        /// <summary>
        /// 源图分辨率极性残差加权几何：权重取完整候选掩码内像素相对列背景的同极性正残差，
        /// 由一阶矩求能量中心、二阶中心矩求主轴，再由候选掩码块投影求矩形半长/半宽。
        /// </summary>
        private static bool TryComputeWeightedGeometry(GrayRefinedDefectRegion region, MaskRun[] runs,
            SourceReader reader, float[] bgCol,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            if (reader == null || bgCol == null || bgCol.Length < srcW) return false;
            double sign = region.IsLight ? 1.0 : -1.0;
            double sumW = 0, sumX = 0, sumY = 0, sumXX = 0, sumXY = 0, sumYY = 0;
            int minSr = int.MaxValue, maxSr = -1, minSc = int.MaxValue, maxSc = -1;
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                if (run.Col2 < run.Col1 || run.Row < 0 || run.Row >= workH) continue;
                int c1 = Math.Max(0, run.Col1);
                int c2 = Math.Min(workW - 1, run.Col2);
                if (c2 < c1) continue;
                MapWorkRowToSource(run.Row, srcH, workH, out int sr0, out int sr1);
                int sc0 = (int)((long)c1 * srcW / workW);
                int sc1 = (int)((long)(c2 + 1) * srcW / workW) - 1;
                if (sc1 < sc0) sc1 = sc0;
                if (sc0 < 0) sc0 = 0;
                if (sc1 >= srcW) sc1 = srcW - 1;
                if (sr0 < minSr) minSr = sr0;
                if (sr1 > maxSr) maxSr = sr1;
                if (sc0 < minSc) minSc = sc0;
                if (sc1 > maxSc) maxSc = sc1;
                int count = sc1 - sc0 + 1;
                if (reader.IsNativePointer)
                {
                    for (int sr = sr0; sr <= sr1; sr++)
                        reader.AccumulateWeightedRow(sr, sc0, count, sign, bgCol,
                            ref sumW, ref sumX, ref sumY, ref sumXX, ref sumXY, ref sumYY);
                }
                else
                {
                    for (int sr = sr0; sr <= sr1; sr++)
                    {
                        if (!reader.CopyRow(sr, sc0, count)) continue;
                        for (int k = 0; k < count; k++)
                        {
                            double gray = reader.Get(k);
                            if (double.IsNaN(gray) || double.IsInfinity(gray)) continue;
                            int c = sc0 + k;
                            double d = sign * (gray - bgCol[c]);
                            if (d <= 0) continue;
                            double w = d;
                            sumW += w;
                            sumX += w * c;
                            sumY += w * sr;
                            sumXX += w * c * c;
                            sumXY += w * c * sr;
                            sumYY += w * sr * sr;
                        }
                    }
                }
            }
            if (sumW <= MinWeight || maxSr < minSr || maxSc < minSc) return false;
            double invW = 1.0 / sumW;
            double cx = sumX * invW;
            double cy = sumY * invW;
            if (cx < minSc - 2 || cx > maxSc + 2 || cy < minSr - 2 || cy > maxSr + 2) return false;
            double covXX = sumXX * invW - cx * cx;
            double covXY = sumXY * invW - cx * cy;
            double covYY = sumYY * invW - cy * cy;
            SetGeometryFromMoments(region, runs, cx, cy, covXX, covXY, covYY,
                workW, workH, srcW, srcH, originRow, originCol);
            return region.HasGeometry;
        }

        /// <summary>完整候选掩码无灰度权重时的退路：按掩码块面积均匀加权求中心/主轴/范围。</summary>
        private static bool ComputeMaskGeometry(GrayRefinedDefectRegion region, MaskRun[] runs,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            double sumW = 0, sumX = 0, sumY = 0, sumXX = 0, sumXY = 0, sumYY = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                if (!TryMapRunRect(runs[i], workW, workH, srcW, srcH,
                        out int sr0, out int sr1, out int sc0, out int sc1)) continue;
                double x0 = sc0, x1 = sc1, y0 = sr0, y1 = sr1;
                double xc = (x0 + x1) * 0.5;
                double yc = (y0 + y1) * 0.5;
                double w = (x1 - x0 + 1.0) * (y1 - y0 + 1.0);
                // 矩形块的二阶矩：块内均匀分布，方差为跨度平方/12
                double varX = (x1 - x0) * (x1 - x0) / 12.0;
                double varY = (y1 - y0) * (y1 - y0) / 12.0;
                sumW += w;
                sumX += w * xc;
                sumY += w * yc;
                sumXX += w * (xc * xc + varX);
                sumXY += w * xc * yc;
                sumYY += w * (yc * yc + varY);
            }
            if (sumW <= MinWeight) return false;
            double invW = 1.0 / sumW;
            double cx = sumX * invW;
            double cy = sumY * invW;
            double covXX = sumXX * invW - cx * cx;
            double covXY = sumXY * invW - cx * cy;
            double covYY = sumYY * invW - cy * cy;
            SetGeometryFromMoments(region, runs, cx, cy, covXX, covXY, covYY,
                workW, workH, srcW, srcH, originRow, originCol);
            return region.HasGeometry;
        }

        /// <summary>由中心与二阶矩求主轴，再按候选掩码块投影求旋转矩形并写入候选几何字段。</summary>
        private static void SetGeometryFromMoments(GrayRefinedDefectRegion region, MaskRun[] runs,
            double cx, double cy, double covXX, double covXY, double covYY,
            int workW, int workH, int srcW, int srcH, int originRow, int originCol)
        {
            double vx, vy;
            double trace = covXX + covYY;
            double diff = covXX - covYY;
            double disc = Math.Sqrt(diff * diff + 4.0 * covXY * covXY);
            double lambda1 = (trace + disc) * 0.5;
            double lambda2 = (trace - disc) * 0.5;
            double anisotropy = lambda2 > 1e-9 ? lambda1 / lambda2 : double.PositiveInfinity;
            if (anisotropy < MinAnisotropyRatio || (Math.Abs(covXY) <= AxisEps && Math.Abs(diff) <= AxisEps))
            {
                vx = 1.0;
                vy = 0.0;
            }
            else
            {
                double theta = 0.5 * Math.Atan2(2.0 * covXY, diff);
                vx = Math.Cos(theta);
                vy = Math.Sin(theta);
            }

            // 候选掩码块相对中心在主轴/次轴上的投影范围
            double uMin = double.PositiveInfinity, uMax = double.NegativeInfinity;
            double vMin = double.PositiveInfinity, vMax = double.NegativeInfinity;
            bool any = false;
            for (int i = 0; i < runs.Length; i++)
            {
                if (!TryMapRunRect(runs[i], workW, workH, srcW, srcH,
                        out int sr0, out int sr1, out int sc0, out int sc1)) continue;
                double xc = (sc0 + sc1) * 0.5 - cx;
                double yc = (sr0 + sr1) * 0.5 - cy;
                double halfW = (sc1 - sc0) * 0.5;
                double halfH = (sr1 - sr0) * 0.5;
                double uc = xc * vx + yc * vy;
                double vc = -xc * vy + yc * vx;
                double du = halfW * Math.Abs(vx) + halfH * Math.Abs(vy);
                double dv = halfW * Math.Abs(vy) + halfH * Math.Abs(vx);
                if (uc - du < uMin) uMin = uc - du;
                if (uc + du > uMax) uMax = uc + du;
                if (vc - dv < vMin) vMin = vc - dv;
                if (vc + dv > vMax) vMax = vc + dv;
                any = true;
            }
            if (!any) return;
            // 主轴方向：矩形沿候选掩码投影两端取中点，垂直主轴方向保持能量中心（矩形中心落在缺陷中轴线上）
            double uCenter = (uMin + uMax) * 0.5;
            double halfL1 = Math.Max(0.5, (uMax - uMin) * 0.5);
            double halfL2 = Math.Max(0.5, Math.Max(Math.Abs(vMin), Math.Abs(vMax)));
            double rectLocalCol = cx + uCenter * vx;
            double rectLocalRow = cy + uCenter * vy;
            // 主轴方向归一化为 vx>=0（竖直时取 vy<0），使 HALCON Phi 落在 [-π/2, π/2]
            if (vx < -AxisEps || (Math.Abs(vx) <= AxisEps && vy > 0))
            {
                vx = -vx;
                vy = -vy;
            }
            double phi = Math.Atan2(-vy, vx);
            region.CenterRow = originRow + cy;
            region.CenterCol = originCol + cx;
            region.RectRow = originRow + rectLocalRow;
            region.RectCol = originCol + rectLocalCol;
            region.RectPhi = phi;
            region.RectLength1 = halfL1;
            region.RectLength2 = halfL2;
            region.HasGeometry = true;
        }

        private static void SetBBoxFallback(GrayRefinedDefectRegion region, int srcW, int srcH,
            int originRow, int originCol)
        {
            double r1 = Math.Max(0, Math.Min(srcH - 1, region.Row1 - originRow));
            double c1 = Math.Max(0, Math.Min(srcW - 1, region.Col1 - originCol));
            double r2 = Math.Max(r1, Math.Min(srcH - 1, region.Row2 - originRow));
            double c2 = Math.Max(c1, Math.Min(srcW - 1, region.Col2 - originCol));
            double cx = originCol + (c1 + c2) * 0.5;
            double cy = originRow + (r1 + r2) * 0.5;
            double hw = (c2 - c1) * 0.5;
            double hh = (r2 - r1) * 0.5;
            region.CenterRow = cy;
            region.CenterCol = cx;
            region.RectRow = cy;
            region.RectCol = cx;
            if (hh >= hw)
            {
                region.RectPhi = Math.PI * 0.5;
                region.RectLength1 = Math.Max(0.5, hh);
                region.RectLength2 = Math.Max(0.5, hw);
            }
            else
            {
                region.RectPhi = 0;
                region.RectLength1 = Math.Max(0.5, hw);
                region.RectLength2 = Math.Max(0.5, hh);
            }
            region.HasGeometry = true;
        }

        private static void MapWorkRowToSource(int wy, int srcH, int workH, out int sr0, out int sr1)
        {
            sr0 = (int)((long)wy * srcH / workH);
            sr1 = (int)((long)(wy + 1) * srcH / workH) - 1;
            if (sr1 < sr0) sr1 = sr0;
            if (sr0 < 0) sr0 = 0;
            if (sr1 >= srcH) sr1 = srcH - 1;
        }

        private static bool TryMapRunRect(MaskRun run, int workW, int workH, int srcW, int srcH,
            out int sr0, out int sr1, out int sc0, out int sc1)
        {
            sr0 = sr1 = sc0 = sc1 = 0;
            if (run.Col2 < run.Col1 || run.Row < 0 || run.Row >= workH) return false;
            int c1 = Math.Max(0, run.Col1);
            int c2 = Math.Min(workW - 1, run.Col2);
            if (c2 < c1) return false;
            MapWorkRowToSource(run.Row, srcH, workH, out sr0, out sr1);
            sc0 = (int)((long)c1 * srcW / workW);
            sc1 = (int)((long)(c2 + 1) * srcW / workW) - 1;
            if (sc1 < sc0) sc1 = sc0;
            if (sc0 < 0) sc0 = 0;
            if (sc1 >= srcW) sc1 = srcW - 1;
            return sr1 >= sr0 && sc1 >= sc0;
        }

        /// <summary>源图 ROI 像素只读访问器：兼容托管 byte/float 与原生指针视图，指针模式按行拷贝。</summary>
        private sealed class SourceReader
        {
            private int kind; // 1=byte[], 2=float[], 3=byte*, 4=float*
            private byte[] bytes;
            private float[] floats;
            private IntPtr pointer;
            private int stride;
            private int width;
            private byte[] rowBytes = new byte[0];
            private float[] rowFloats = new float[0];
            private int rowBase;
            private unsafe byte* ptrBytes;
            private unsafe float* ptrFloats;

            public bool IsNativePointer { get { return kind == 3 || kind == 4; } }

            public static SourceReader TryCreate(GrayRoiSource source, int srcW, int srcH,
                int originRow, int originCol)
            {
                if (source == null || source.Width != srcW || source.Height != srcH
                    || source.Row0 != originRow || source.Col0 != originCol) return null;
                int count = srcW * srcH;
                if (source.GrayBytes != null && source.GrayBytes.Length >= count)
                    return new SourceReader { kind = 1, bytes = source.GrayBytes, width = srcW };
                if (source.Gray != null && source.Gray.Length >= count)
                    return new SourceReader { kind = 2, floats = source.Gray, width = srcW };
                if (source.HasNativePointer)
                {
                    SourceReader reader = new SourceReader
                    {
                        kind = source.PixelIsFloat ? 4 : 3,
                        pointer = source.PixelPointer,
                        stride = source.Stride,
                        width = srcW
                    };
                    unsafe
                    {
                        if (reader.kind == 3) reader.ptrBytes = (byte*)source.PixelPointer.ToPointer();
                        else reader.ptrFloats = (float*)source.PixelPointer.ToPointer();
                    }
                    return reader;
                }
                return null;
            }

            /// <summary>原生指针模式逐行累加源图残差矩，避免每行 Marshal.Copy 托管拷贝。</summary>
            public unsafe void AccumulateWeightedRow(int localRow, int colStart, int count, double sign,
                float[] bgCol, ref double sumW, ref double sumX, ref double sumY,
                ref double sumXX, ref double sumXY, ref double sumYY)
            {
                if (count <= 0 || localRow < 0 || colStart < 0 || colStart + count > width) return;
                if (kind == 3)
                {
                    byte* row = ptrBytes + (long)localRow * stride + colStart;
                    for (int k = 0; k < count; k++)
                    {
                        int c = colStart + k;
                        double d = sign * (row[k] - bgCol[c]);
                        if (d <= 0) continue;
                        double w = d;
                        sumW += w;
                        sumX += w * c;
                        sumY += w * localRow;
                        sumXX += w * c * c;
                        sumXY += w * c * localRow;
                        sumYY += w * localRow * localRow;
                    }
                    return;
                }
                if (kind == 4)
                {
                    float* row = (float*)((byte*)ptrFloats + (long)localRow * stride) + colStart;
                    for (int k = 0; k < count; k++)
                    {
                        double gray = row[k];
                        if (double.IsNaN(gray) || double.IsInfinity(gray)) continue;
                        int c = colStart + k;
                        double d = sign * (gray - bgCol[c]);
                        if (d <= 0) continue;
                        double w = d;
                        sumW += w;
                        sumX += w * c;
                        sumY += w * localRow;
                        sumXX += w * c * c;
                        sumXY += w * c * localRow;
                        sumYY += w * localRow * localRow;
                    }
                }
            }

            public bool CopyRow(int localRow, int colStart, int count)
            {
                if (count <= 0 || localRow < 0 || colStart < 0 || colStart + count > width) return false;
                if (kind == 1 || kind == 2)
                {
                    rowBase = localRow * width + colStart;
                    return true;
                }
                if (kind == 3)
                {
                    if (rowBytes.Length < count) rowBytes = new byte[count];
                    IntPtr src = IntPtr.Add(pointer, localRow * stride + colStart);
                    Marshal.Copy(src, rowBytes, 0, count);
                    return true;
                }
                if (kind == 4)
                {
                    if (rowFloats.Length < count) rowFloats = new float[count];
                    IntPtr src = IntPtr.Add(pointer, localRow * stride + colStart * 4);
                    Marshal.Copy(src, rowFloats, 0, count);
                    return true;
                }
                return false;
            }

            public double Get(int offset)
            {
                if (kind == 1) return bytes[rowBase + offset];
                if (kind == 2) return floats[rowBase + offset];
                if (kind == 3) return rowBytes[offset];
                if (kind == 4) return rowFloats[offset];
                return double.NaN;
            }
        }
    }
}
