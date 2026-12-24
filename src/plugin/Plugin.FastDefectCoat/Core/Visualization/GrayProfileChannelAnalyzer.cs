using System;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>核心剖面通道：竖向条带工作尺度列范围与强度（行方向覆盖整幅 ROI 高度）。</summary>
    internal struct GrayProfileSliverRun
    {
        public int StartCol;
        public int EndCol;
        public float PeakHeight;
        public double SignedPeak;
        public bool IsLight;
        public double StrengthRatio;
    }

    /// <summary>核心剖面通道：ROI 贴边背景溢出暗带工作尺度范围与强度（列带覆盖整高，行带覆盖整宽）。</summary>
    internal struct GrayProfileBandRun
    {
        public bool IsColumn;
        /// <summary>列带为起始列、行带为起始行（工作尺度）。</summary>
        public int Start;
        /// <summary>列带为结束列、行带为结束行（工作尺度）。</summary>
        public int End;
        public double StrengthRatio;
    }

    /// <summary>核心剖面通道可调选项（默认值与生产常量一致）。</summary>
    public sealed class GrayProfileChannelOptions
    {
        /// <summary>竖向条带：列剖面局部趋势偏差门限（灰度级）。</summary>
        public double VerticalSliverDeviationThreshold { get; set; } = GrayProfileChannelAnalyzer.VerticalSliverDeviationThreshold;
        /// <summary>贴边背景暗带：相对 ROI 主体亮度（P75）的平均暗降门限（灰度级）。</summary>
        public double BackgroundBandGrayDrop { get; set; } = GrayProfileChannelAnalyzer.BackgroundBandGrayDrop;
    }

    /// <summary>
    /// 核心剖面异常通道分析器：
    /// 将原精修阶段的“ROI 越界黑带（边缘暗带/溢出黑区）”与“列剖面竖向条带”统一为核心特征层的剖面通道。
    /// 通道一次统计 ROI 灰度 P5/P75/P95，按列剖面局部趋势偏差与贴边多数暗列/暗行输出工作尺度区段记录；
    /// 区段不强制写入山丘高度场，避免与山丘响应双计并抢占来源与分数；
    /// 由精修阶段映射为统一来源（region_source=2/3）并进入绝对幅值保护与 DefectInstanceConsolidator 合并。
    /// 未来新增同类方向性异常只需扩展本核心通道，不再在精修阶段另起独立阈值扫描规则。
    /// </summary>
    internal static class GrayProfileChannelAnalyzer
    {
        /// <summary>背景溢出暗带：相对 ROI 主体亮度（P75）的平均暗降门限（灰度级）。</summary>
        public const double BackgroundBandGrayDrop = 30.0;
        /// <summary>背景溢出暗带：贴边暗带宽度占对应 ROI 边长最小比例（与原边缘暗带门限一致）。</summary>
        public const double BackgroundBandMinRatio = 0.013;
        /// <summary>竖向条带：列剖面局部趋势偏差门限（灰度级，按灰度均值亮度系数缩放）。</summary>
        public const double VerticalSliverDeviationThreshold = 15.0;

        private sealed class Buffers
        {
            public int PixelCapacity;
            public int WidthCapacity;
            public int HeightCapacity;
            public float[] Samples;
            public byte[] DarkCol;
            public byte[] DarkRow;
            public float[] ColumnDev;
            public float[] ColumnZ;
            public float[] Window;
            public int[] ColDarkCount;
            public int[] ColValidCount;
        }

        [ThreadStatic]
        private static Buffers tlsBuffers;

        private static Buffers GetBuffers(int pixels, int width, int height)
        {
            Buffers b = tlsBuffers;
            if (b == null)
            {
                b = new Buffers();
                tlsBuffers = b;
            }
            if (b.PixelCapacity < pixels)
            {
                b.PixelCapacity = pixels;
                b.Samples = new float[pixels];
            }
            if (b.WidthCapacity < width)
            {
                b.WidthCapacity = width;
                b.DarkCol = new byte[width];
                b.ColumnDev = new float[width];
                b.ColumnZ = new float[width];
                b.ColDarkCount = new int[width];
                b.ColValidCount = new int[width];
            }
            if (b.HeightCapacity < height)
            {
                b.HeightCapacity = height;
                b.DarkRow = new byte[height];
            }
            if (b.Window == null || b.Window.Length < 21) b.Window = new float[21];
            return b;
        }

        /// <summary>
        /// 在核心特征结果上应用剖面异常通道：一次计算 ROI 灰度分位（P5/P75/P95），
        /// 识别竖向条带与贴边背景溢出暗带工作尺度区段并输出强度，不修改山丘高度场与原始特征。
        /// 仅使用线程本地工作缓冲，不分配整幅工作/网格数组；结果仅携带少量区段记录。
        /// </summary>
        public static void Apply(GrayFeatureResult result, double roiBrightnessGray, GrayProfileChannelOptions options = null)
        {
            if (result == null) return;
            double sliverDeviation = options == null ? VerticalSliverDeviationThreshold : options.VerticalSliverDeviationThreshold;
            if (double.IsNaN(sliverDeviation) || double.IsInfinity(sliverDeviation) || sliverDeviation <= 0)
                sliverDeviation = VerticalSliverDeviationThreshold;
            double backgroundBandGrayDrop = options == null ? BackgroundBandGrayDrop : options.BackgroundBandGrayDrop;
            if (double.IsNaN(backgroundBandGrayDrop) || double.IsInfinity(backgroundBandGrayDrop) || backgroundBandGrayDrop <= 0)
                backgroundBandGrayDrop = BackgroundBandGrayDrop;
            int w = result.Width;
            int h = result.Height;
            if (w <= 0 || h <= 0) return;
            int n = w * h;
            float[] work = result.WorkGray;
            bool[] valid = result.OutputValid;
            float[] colProfile = result.ColumnProfile;
            if (work == null || valid == null || work.Length < n || valid.Length < n)
                return;

            Buffers scratch = GetBuffers(n, w, h);
            float[] samples = scratch.Samples;

            // 1) 核心 ROI 灰度分位（P5/P75/P95）：与旧精修路径同一顺序统计口径，精修阶段直接复用
            int sampleCount = 0;
            float minVal = float.MaxValue;
            float maxVal = float.MinValue;
            int[] ranks = FastOrderStatistic.TlsRanks(3);
            float[] stat = FastOrderStatistic.TlsResults(3);
            if (result.AllValid)
            {
                // byte 全有效路径：样本即 work[0..n)，值域固定 [0,255]，免去拷贝与折返
                sampleCount = n;
                ranks[0] = QuantileIndex(n, 0.05);
                ranks[1] = QuantileIndex(n, 0.75);
                ranks[2] = QuantileIndex(n, 0.95);
                FastOrderStatistic.SelectBatch(work, n, 0f, 255f, ranks, 3, stat);
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    if (!valid[i]) continue;
                    float v = work[i];
                    if (float.IsNaN(v) || float.IsInfinity(v)) continue;
                    samples[sampleCount++] = v;
                    if (v < minVal) minVal = v;
                    if (v > maxVal) maxVal = v;
                }
                if (sampleCount <= 0) return;
                ranks[0] = QuantileIndex(sampleCount, 0.05);
                ranks[1] = QuantileIndex(sampleCount, 0.75);
                ranks[2] = QuantileIndex(sampleCount, 0.95);
                FastOrderStatistic.SelectBatch(samples, sampleCount, minVal, maxVal, ranks, 3, stat);
            }
            if (sampleCount <= 0) return;
            float p5 = stat[0], p75 = stat[1], p95 = stat[2];
            GraySignalResult signals = result.Signals;
            if (signals == null)
            {
                signals = new GraySignalResult();
                result.Signals = signals;
            }
            GrayProfileEvidence profile = signals.Profile;
            if (profile == null)
            {
                profile = new GrayProfileEvidence();
                signals.Profile = profile;
            }
            profile.RoiGrayP5 = p5;
            profile.RoiGrayP75 = p75;
            profile.RoiGrayP95 = p95;
            profile.HasRoiGrayStats = true;

            double brightnessScale = GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(roiBrightnessGray)
                / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;

            // 2) 列剖面局部趋势偏差与垂直 z：与核心垂直列剖面通道同口径
            float[] columnDev = scratch.ColumnDev;
            float[] columnZ = scratch.ColumnZ;
            if (colProfile != null && colProfile.Length >= w)
                ComputeColumnProfileZ(colProfile, w, brightnessScale, columnDev, columnZ, scratch.Window);
            else
            {
                Array.Clear(columnDev, 0, w);
                Array.Clear(columnZ, 0, w);
            }

            // 3) 竖向条带区段：与原列剖面偏差门限扫描口径一致（gap<=2 合并、整高条带）
            List<GrayProfileSliverRun> sliverRuns = null;
            double devThreshold = sliverDeviation * brightnessScale;
            int xCur = 0;
            while (xCur < w)
            {
                if (Math.Abs(columnDev[xCur]) < devThreshold) { xCur++; continue; }
                int start = xCur;
                int end = xCur;
                int gap = 0;
                int probe = xCur + 1;
                while (probe < w)
                {
                    if (Math.Abs(columnDev[probe]) >= devThreshold)
                    {
                        end = probe;
                        gap = 0;
                    }
                    else
                    {
                        gap++;
                        if (gap > 2) break;
                    }
                    probe++;
                }
                int bestX = start;
                double bestAbs = 0;
                double maxAbsDev = 0;
                for (int x = start; x <= end; x++)
                {
                    double a = Math.Abs(columnZ[x]);
                    if (a > bestAbs) { bestAbs = a; bestX = x; }
                    double ad = Math.Abs(columnDev[x]);
                    if (ad > maxAbsDev) maxAbsDev = ad;
                }
                if (bestAbs > 0)
                {
                    double peakH = Math.Min(1.0, bestAbs / GrayAnomalyEnhancer.ZRef);
                    double signed = columnZ[bestX] >= 0 ? peakH : -peakH;
                    if (sliverRuns == null) sliverRuns = new List<GrayProfileSliverRun>();
                    sliverRuns.Add(new GrayProfileSliverRun
                    {
                        StartCol = start,
                        EndCol = end,
                        PeakHeight = (float)peakH,
                        SignedPeak = signed,
                        IsLight = signed >= 0,
                        StrengthRatio = devThreshold > 1e-6 ? maxAbsDev / devThreshold : 1.0
                    });
                }
                xCur = probe;
            }

            // 4) 背景溢出暗带区段：ROI 贴边连续多数暗列/暗行相对主体亮度 P75 的平均暗降
            List<GrayProfileBandRun> bandRuns = null;
            double darkLimit = p75 - backgroundBandGrayDrop;
            if (darkLimit > 0)
            {
                byte[] darkCol = scratch.DarkCol;
                byte[] darkRow = scratch.DarkRow;
                int[] colDark = scratch.ColDarkCount;
                int[] colValid = scratch.ColValidCount;
                Array.Clear(colDark, 0, w);
                Array.Clear(colValid, 0, w);
                // 行主序一次扫描同时统计行、列暗像素与有效像素，减少一次跨步列扫描
                bool allValid = result.AllValid;
                for (int y = 0; y < h; y++)
                {
                    int off = y * w, dark = 0, v = 0;
                    if (allValid)
                    {
                        for (int x = 0; x < w; x++)
                        {
                            if (work[off + x] < darkLimit)
                            {
                                dark++;
                                colDark[x]++;
                            }
                            colValid[x]++;
                        }
                        darkRow[y] = (byte)(dark * 2 >= w ? 1 : 0);
                    }
                    else
                    {
                        for (int x = 0; x < w; x++)
                        {
                            int idx = off + x;
                            if (!valid[idx]) continue;
                            v++;
                            if (work[idx] < darkLimit)
                            {
                                dark++;
                                colDark[x]++;
                            }
                            colValid[x]++;
                        }
                        darkRow[y] = (byte)(v > 0 && dark * 2 >= v ? 1 : 0);
                    }
                }
                for (int x = 0; x < w; x++)
                    darkCol[x] = (byte)(colValid[x] > 0 && colDark[x] * 2 >= colValid[x] ? 1 : 0);
                int minCols = Math.Max(4, (int)Math.Ceiling(w * BackgroundBandMinRatio));
                int minRows = Math.Max(4, (int)Math.Ceiling(h * BackgroundBandMinRatio));
                int run = 0;
                while (run < w && darkCol[run] != 0) run++;
                if (run >= minCols)
                    CollectBackgroundBandRun(ref bandRuns, work, valid, w, h, p75, darkLimit, backgroundBandGrayDrop, true, 0, run - 1);
                run = 0;
                while (run < w && darkCol[w - 1 - run] != 0) run++;
                if (run >= minCols)
                    CollectBackgroundBandRun(ref bandRuns, work, valid, w, h, p75, darkLimit, backgroundBandGrayDrop, true, w - run, w - 1);
                run = 0;
                while (run < h && darkRow[run] != 0) run++;
                if (run >= minRows)
                    CollectBackgroundBandRun(ref bandRuns, work, valid, w, h, p75, darkLimit, backgroundBandGrayDrop, false, 0, run - 1);
                run = 0;
                while (run < h && darkRow[h - 1 - run] != 0) run++;
                if (run >= minRows)
                    CollectBackgroundBandRun(ref bandRuns, work, valid, w, h, p75, darkLimit, backgroundBandGrayDrop, false, h - run, h - 1);
            }

            profile.SliverRuns = sliverRuns;
            profile.BackgroundBandRuns = bandRuns;
        }

        /// <summary>记录一条贴边背景暗带区段与补充强度，不修改山丘高度场/原始特征，避免与山丘来源竞争。</summary>
        private static void CollectBackgroundBandRun(ref List<GrayProfileBandRun> runs,
            float[] work, bool[] valid, int w, int h, float p75, double darkLimit, double grayDrop,
            bool isColumn, int from, int to)
        {
            double dropSum = 0;
            int darkCount = 0;
            if (isColumn)
            {
                for (int x = from; x <= to; x++)
                    for (int y = 0; y < h; y++)
                    {
                        int idx = y * w + x;
                        if (!valid[idx] || work[idx] >= darkLimit) continue;
                        dropSum += p75 - work[idx];
                        darkCount++;
                    }
            }
            else
            {
                for (int y = from; y <= to; y++)
                {
                    int off = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int idx = off + x;
                        if (!valid[idx] || work[idx] >= darkLimit) continue;
                        dropSum += p75 - work[idx];
                        darkCount++;
                    }
                }
            }
            double ratio = darkCount > 0
                ? (dropSum / darkCount) / grayDrop : 1.0;
            if (runs == null) runs = new List<GrayProfileBandRun>();
            runs.Add(new GrayProfileBandRun
            {
                IsColumn = isColumn,
                Start = from,
                End = to,
                StrengthRatio = ratio
            });
        }

        /// <summary>列剖面局部趋势偏差与垂直信噪比 z（与原生核心垂直列剖面通道同口径，供核心特征与剖面通道共用）。</summary>
        internal static void ComputeColumnProfileZ(float[] colProfile, int w, double brightnessScale,
            float[] deviation, float[] z, float[] window)
        {
            if (colProfile == null || colProfile.Length < w || deviation == null || deviation.Length < w
                || z == null || z.Length < w || window == null || window.Length < 21)
                return;
            double boundDead = GrayAnomalyEnhancer.VBoundDead * brightnessScale;
            double boundScale = GrayAnomalyEnhancer.VBoundScale * brightnessScale;
            double intDead = GrayAnomalyEnhancer.VIntDead * brightnessScale;
            double intScale = GrayAnomalyEnhancer.VIntScale * brightnessScale;
            for (int x = 0; x < w; x++)
            {
                bool hasNaN = false;
                for (int k = -10; k <= 10; k++)
                {
                    float wv = colProfile[ReflectIndex(x + k, w)];
                    window[k + 10] = wv;
                    if (float.IsNaN(wv)) hasNaN = true;
                }
                if (hasNaN)
                {
                    Array.Sort(window, 0, 21);
                }
                else
                {
                    for (int si = 1; si < 21; si++)
                    {
                        float sv = window[si];
                        int sj = si - 1;
                        while (sj >= 0 && window[sj] > sv)
                        {
                            window[sj + 1] = window[sj];
                            sj--;
                        }
                        window[sj + 1] = sv;
                    }
                }
                float d = colProfile[x] - window[10];
                deviation[x] = d;
                double ad = Math.Abs(d);
                double val = 0;
                if (x < 3 || x >= w - 5)
                {
                    if (ad > boundDead) val = (d < 0 ? -1.0 : 1.0) * (ad - boundDead) / boundScale;
                }
                else
                {
                    if (ad > intDead) val = (d < 0 ? -1.0 : 1.0) * (ad - intDead) / intScale;
                }
                z[x] = (float)val;
            }
        }

        private static int QuantileIndex(int count, double q)
        {
            int index = (int)Math.Round((count - 1) * q);
            if (index < 0) index = 0;
            if (index >= count) index = count - 1;
            return index;
        }

        private static int ReflectIndex(int i, int n)
        {
            if (n <= 1) return 0;
            while (i < 0 || i >= n)
            {
                if (i < 0) i = -i - 1;
                if (i >= n) i = 2 * n - i - 1;
            }
            return i;
        }
    }
}
