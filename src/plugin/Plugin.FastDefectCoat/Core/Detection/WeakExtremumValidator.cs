using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>弱斑候选的原始残差独立同极性极值证据（工作尺度坐标与灰度级显著度）。</summary>
    internal struct WeakExtremumEvidence
    {
        public int PeakRow;
        public int PeakCol;
        public sbyte Sign;
        public byte ScaleIndex;
        public float Prominence;
        public float NoiseSigma;
        public bool EdgeClipped;
    }

    /// <summary>
    /// 弱斑候选独立极值校验：缺陷存在性与极性由原始去背景残差（work - colProfile）上的
    /// 同极性独立极值决定，DoG 响应只提供候选掩码、匹配尺度与峰值定位。
    /// 卷积旁瓣在原始残差上无独立极值（仅单调肩部），双向 prominence 不足被拒绝；
    /// 相邻的亮/暗独立弱斑各自具备同极性极值，均保留。
    /// </summary>
    internal static class WeakExtremumValidator
    {
        private const float PlateauEps = 1e-4f;
        private const int MinNoiseSamples = 16;

        /// <summary>可选诊断输出（评测工具设置，生产路径为 null）；输出被拒弱斑的原始极值统计。</summary>
        internal static System.IO.TextWriter DiagnosticWriter { get; set; }
        internal static string DiagnosticContext { get; set; }

        private struct SearchBest
        {
            public float P;
            public float U;
            public int D2;
            public int Row;
            public int Col;
            public bool Clipped;
        }

        private sealed class Buffers
        {
            public int Capacity;
            public float[] NumA;
            public float[] NumB;
            public float[] DenA;
            public float[] DenB;
            public float[] Smoothed;
            public byte[] DomainA;
            public byte[] DomainB;
            public float[] Samples;
            public SearchBest[] SearchCandidates;
            // 多尺度并发平滑缓冲（最多 3 个唯一 sigma）
            public float[][] SmoothSlots;
            public float[][] SmoothScratchA;
            public float[][] SmoothScratchB;
        }

        private static void EnsureSmoothSlots(Buffers buf, int n)
        {
            if (buf.SmoothSlots == null)
            {
                buf.SmoothSlots = new float[3][];
                buf.SmoothScratchA = new float[3][];
                buf.SmoothScratchB = new float[3][];
            }
            for (int i = 0; i < 3; i++)
            {
                if (buf.SmoothSlots[i] == null || buf.SmoothSlots[i].Length < n)
                {
                    buf.SmoothSlots[i] = new float[n];
                    buf.SmoothScratchA[i] = new float[n];
                    buf.SmoothScratchB[i] = new float[n];
                }
            }
        }

        private static SearchBest[] EnsureSearchCandidates(Buffers buf, int count)
        {
            if (buf.SearchCandidates == null || buf.SearchCandidates.Length < count)
                buf.SearchCandidates = new SearchBest[Math.Max(256, count)];
            return buf.SearchCandidates;
        }

        [ThreadStatic]
        private static Buffers tlsBuffers;

        private static Buffers GetBuffers(int count)
        {
            Buffers b = tlsBuffers;
            if (b == null)
            {
                b = new Buffers();
                tlsBuffers = b;
            }
            if (b.Capacity < count)
            {
                b.Capacity = count;
                b.NumA = new float[count];
                b.NumB = new float[count];
                b.DenA = new float[count];
                b.DenB = new float[count];
                b.Smoothed = new float[count];
                b.DomainA = new byte[count];
                b.DomainB = new byte[count];
                b.Samples = new float[count];
            }
            return b;
        }

        /// <summary>对全部已接受弱斑区域做独立极值校验，无证据的区域将 accepted 置 false。</summary>
        public static void Filter(List<HysteresisRegion> raws, bool[] accepted, int[] labels,
            float[] residual, bool[] valid, int workW, int workH,
            sbyte[] peakSign, byte[] peakScale, double brightnessScale,
            double minProminence, double noiseSigmaMultiple,
            WeakExtremumEvidence?[] evidenceOut)
        {
            if (raws == null || raws.Count == 0 || accepted == null || labels == null
                || residual == null || valid == null || workW <= 0 || workH <= 0)
                return;
            int n = workW * workH;
            if (residual.Length < n || valid.Length < n || labels.Length < n)
                return;
            Buffers buf = GetBuffers(n);
            double[] scales = GrayDefectRefiner.BlobScales;
            int regionTotal = raws.Count;
            int scaleCount = scales.Length;
            byte[] regionScale = new byte[regionTotal];
            bool[] needScale = new bool[scaleCount];
            for (int i = 0; i < regionTotal; i++)
            {
                if (!accepted[i]) continue;
                HysteresisRegion raw = raws[i];
                int peakIdx = raw.PeakY * workW + raw.PeakX;
                int sc = peakScale != null && peakIdx >= 0 && peakIdx < peakScale.Length
                    ? peakScale[peakIdx] : 0;
                if (sc < 0 || sc >= scaleCount) sc = 0;
                regionScale[i] = (byte)sc;
                needScale[sc] = true;
            }
            double[] uniqueSigmas = new double[scaleCount];
            int[] scaleSlot = new int[scaleCount];
            int uniqueCount = 0;
            for (int sc = 0; sc < scaleCount; sc++)
            {
                if (!needScale[sc]) { scaleSlot[sc] = -1; continue; }
                double sigma = Math.Min(4.0, Math.Max(1.5, 0.5 * scales[sc]));
                int slot = -1;
                for (int u = 0; u < uniqueCount; u++)
                    if (Math.Abs(uniqueSigmas[u] - sigma) <= 1e-9) { slot = u; break; }
                if (slot < 0)
                {
                    slot = uniqueCount;
                    uniqueSigmas[uniqueCount++] = sigma;
                }
                scaleSlot[sc] = slot;
            }
            // 常见无屏蔽路径：不同 sigma 的精确盒式平滑互相独立，可并行到原生精确模糊执行
            bool batchReady = false;
            float[][] smoothBySlot = null;
            float[] fallbackBySlot = null;
            if (uniqueCount > 0 && GrayAnomalyEnhancer.NativeExactBlurAvailable)
            {
                bool anyInvalid = false;
                for (int i = 0; i < n; i++) if (!valid[i]) { anyInvalid = true; break; }
                if (!anyInvalid)
                {
                    EnsureSmoothSlots(buf, n);
                    int[] batchBoxes = new int[uniqueCount];
                    for (int u = 0; u < uniqueCount; u++)
                    {
                        double sigma = uniqueSigmas[u];
                        int box = (int)Math.Round(Math.Sqrt(12.0 * sigma * sigma / 3.0 + 1.0));
                        batchBoxes[u] = box < 1 ? 1 : box;
                    }
                    if (!GrayAnomalyEnhancer.TryBoxBlur3ExactBatch(residual, workW, workH,
                            buf.SmoothSlots, buf.SmoothScratchA, buf.SmoothScratchB, batchBoxes, uniqueCount))
                    {
                        Parallel.For(0, uniqueCount, u =>
                        {
                            GrayDefectRefiner.BoxBlur3(residual, buf.SmoothSlots[u],
                                buf.SmoothScratchA[u], buf.SmoothScratchB[u], workW, workH, batchBoxes[u]);
                        });
                    }
                    smoothBySlot = new float[uniqueCount][];
                    fallbackBySlot = new float[uniqueCount];
                    for (int u = 0; u < uniqueCount; u++)
                    {
                        smoothBySlot[u] = buf.SmoothSlots[u];
                        fallbackBySlot[u] = EstimateFallbackNoise(buf.SmoothSlots[u], valid, labels, accepted,
                            regionTotal, workW, workH, buf);
                    }
                    batchReady = true;
                }
            }
            double lastSigma = -1;
            float fallbackNoise = 0f;
            for (int sc = 0; sc < scaleCount; sc++)
            {
                if (!needScale[sc]) continue;
                double sigma = Math.Min(4.0, Math.Max(1.5, 0.5 * scales[sc]));
                float[] smooth;
                float curFallback;
                if (batchReady)
                {
                    int slot = scaleSlot[sc];
                    smooth = smoothBySlot[slot];
                    curFallback = fallbackBySlot[slot];
                }
                else
                {
                    // scale 9 与 12 平滑系数一致（clamp 4.0），复用同一平滑场与噪声估计
                    if (lastSigma < 0 || Math.Abs(sigma - lastSigma) > 1e-9)
                    {
                        SmoothResidual(residual, valid, workW, workH, sigma, buf);
                        fallbackNoise = EstimateFallbackNoise(buf.Smoothed, valid, labels, accepted,
                            regionTotal, workW, workH, buf);
                        lastSigma = sigma;
                    }
                    smooth = buf.Smoothed;
                    curFallback = fallbackNoise;
                }
                List<int> pending = null;
                for (int i = 0; i < regionTotal; i++)
                {
                    if (!accepted[i] || regionScale[i] != sc) continue;
                    if (pending == null) pending = new List<int>();
                    pending.Add(i);
                }
                if (pending == null) continue;
                if (pending.Count > 1)
                {
                    // 同尺度候选批量并行校验：各候选只读冻结的 accepted 快照，结果按原顺序回收
                    bool[] snapshot = (bool[])accepted.Clone();
                    WeakExtremumEvidence?[] results = new WeakExtremumEvidence?[pending.Count];
                    int count = pending.Count;
                    int workPixelCount = n;
                    Parallel.For(0, count, pi =>
                    {
                        int idx = pending[pi];
                        Buffers workerBuf = GetBuffers(workPixelCount);
                        results[pi] = ValidateRegion(raws[idx], idx, snapshot, labels,
                            valid, workW, workH, peakSign, smooth, sc, sigma,
                            brightnessScale, minProminence, noiseSigmaMultiple, curFallback, workerBuf);
                    });
                    for (int pi = 0; pi < count; pi++)
                    {
                        int idx = pending[pi];
                        WeakExtremumEvidence? ev = results[pi];
                        if (ev.HasValue)
                        {
                            if (evidenceOut != null) evidenceOut[idx] = ev;
                        }
                        else
                        {
                            accepted[idx] = false;
                        }
                    }
                }
                else
                {
                    int idx = pending[0];
                    WeakExtremumEvidence? ev = ValidateRegion(raws[idx], idx, accepted, labels,
                        valid, workW, workH, peakSign, smooth, sc, sigma,
                        brightnessScale, minProminence, noiseSigmaMultiple, curFallback, buf);
                    if (ev.HasValue)
                    {
                        if (evidenceOut != null) evidenceOut[idx] = ev;
                    }
                    else
                    {
                        accepted[idx] = false;
                    }
                }
            }
        }

        /// <summary>每个平滑尺度只计算一次 ROI 非候选像素背景噪声（抽样 MAD，供环形样本不足时回退）。</summary>
        private static float EstimateFallbackNoise(float[] smooth, bool[] valid, int[] labels,
            bool[] accepted, int regionTotal, int w, int h, Buffers buf)
        {
            int n = w * h;
            int stride = Math.Max(1, n / 4096);
            float[] samples = buf.Samples;
            int count = 0;
            for (int pass = 0; pass < 2 && count < MinNoiseSamples; pass++)
            {
                if (pass == 1) { stride = 1; count = 0; }
                for (int i = 0; i < n; i += stride)
                {
                    if (!valid[i]) continue;
                    int lab = labels[i];
                    if (lab >= 0 && lab < regionTotal && accepted[lab]) continue;
                    samples[count++] = smooth[i];
                }
            }
            if (count < MinNoiseSamples) return 0f;
            float median, mad;
            MedianAndMad(samples, count, out median, out mad);
            return (float)(1.4826 * mad);
        }

        /// <summary>有效像素归一化平滑（复用盒式高斯近似）：G*(r*valid)/G*valid，避免屏蔽边界当零值地形。</summary>
        private static void SmoothResidual(float[] residual, bool[] valid, int w, int h,
            double sigma, Buffers buf)
        {
            int box = (int)Math.Round(Math.Sqrt(12.0 * sigma * sigma / 3.0 + 1.0));
            if (box < 1) box = 1;
            int n = w * h;
            float[] num = buf.NumA;
            bool anyInvalid = false;
            for (int i = 0; i < n; i++)
            {
                if (valid[i]) num[i] = residual[i];
                else { num[i] = 0f; anyInvalid = true; }
            }
            float[] smooth = buf.Smoothed;
            if (!anyInvalid)
            {
                GrayDefectRefiner.BoxBlur3(num, smooth, buf.NumB, buf.DenB, w, h, box);
                return;
            }
            float[] den = buf.DenA;
            for (int i = 0; i < n; i++) den[i] = valid[i] ? 1f : 0f;
            // 分子平滑到 NumB，分母（有效掩码）平滑到 Smoothed，最后归一化
            GrayDefectRefiner.BoxBlur3(num, buf.NumB, buf.DenB, smooth, w, h, box);
            GrayDefectRefiner.BoxBlur3(den, smooth, num, buf.DenB, w, h, box);
            for (int i = 0; i < n; i++)
            {
                float d = smooth[i];
                smooth[i] = valid[i] && d > 1e-5f ? buf.NumB[i] / d : 0f;
            }
        }

        private static WeakExtremumEvidence? ValidateRegion(HysteresisRegion raw, int targetId,
            bool[] accepted, int[] labels, bool[] valid, int workW, int workH,
            sbyte[] peakSign, float[] smooth, int scaleIndex, double sigma,
            double brightnessScale, double minProminence, double noiseSigmaMultiple,
            float fallbackNoiseSigma, Buffers buf)
        {
            int regionTotal = labels.Length > 0 ? accepted.Length : 0;
            int scaleIdx = scaleIndex;
            int sign = raw.PeakSign;
            if (sign == 0 && peakSign != null)
            {
                int pi = raw.PeakY * workW + raw.PeakX;
                if (pi >= 0 && pi < peakSign.Length) sign = peakSign[pi];
            }
            if (sign == 0) return null;
            float sSign = sign > 0 ? 1f : -1f;

            // 掩码 PCA：长条带沿短轴（法向）检查，紧凑斑点检查 x/y 两轴
            double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0, sumYY = 0;
            int maskCount = 0;
            for (int y = raw.MinY; y <= raw.MaxY; y++)
            {
                int off = y * workW;
                for (int x = raw.MinX; x <= raw.MaxX; x++)
                {
                    if (labels[off + x] != targetId) continue;
                    sumX += x;
                    sumY += y;
                    sumXX += (double)x * x;
                    sumXY += (double)x * y;
                    sumYY += (double)y * y;
                    maskCount++;
                }
            }
            if (maskCount <= 0) return null;

            int dil = (int)Math.Ceiling(sigma);
            int by0 = Math.Max(0, raw.MinY);
            int by1 = Math.Min(workH - 1, raw.MaxY);
            int ey0 = Math.Max(0, raw.MinY - dil);
            int ey1 = Math.Min(workH - 1, raw.MaxY + dil);
            int ex0 = Math.Max(0, raw.MinX - dil);
            int ex1 = Math.Min(workW - 1, raw.MaxX + dil);
            if (ex1 < ex0 || ey1 < ey0) return null;
            byte[] domA = buf.DomainA;
            byte[] domB = buf.DomainB;
            // 水平膨胀（仅掩码所在行；其余行在垂直窗口计数中按 0 处理）
            for (int y = by0; y <= by1; y++)
            {
                int off = y * workW;
                int count = 0;
                int w0 = ex0 - dil;
                int w1 = ex0 + dil;
                for (int xx = w0; xx <= w1; xx++)
                    if (xx >= 0 && xx < workW && labels[off + xx] == targetId) count++;
                for (int x = ex0; x <= ex1; x++)
                {
                    domA[off + x] = count > 0 ? (byte)1 : (byte)0;
                    int add = x + dil + 1;
                    int rem = x - dil;
                    if (add >= 0 && add < workW && labels[off + add] == targetId) count++;
                    if (rem >= 0 && rem < workW && labels[off + rem] == targetId) count--;
                }
            }
            // 垂直膨胀生成方形膨胀域
            for (int x = ex0; x <= ex1; x++)
            {
                int count = 0;
                int yStart = ey0 - dil;
                int yEnd = ey0 + dil;
                for (int yy = yStart; yy <= yEnd; yy++)
                    if (yy >= by0 && yy <= by1 && domA[yy * workW + x] != 0) count++;
                for (int y = ey0; y <= ey1; y++)
                {
                    int idx = y * workW + x;
                    domB[idx] = count > 0 ? (byte)1 : (byte)0;
                    int add = y + dil + 1;
                    int rem = y - dil;
                    if (add >= by0 && add <= by1 && domA[add * workW + x] != 0) count++;
                    if (rem >= by0 && rem <= by1 && domA[rem * workW + x] != 0) count--;
                }
            }

            double mx = sumX / maskCount;
            double my = sumY / maskCount;
            double cxx = sumXX / maskCount - mx * mx;
            double cyy = sumYY / maskCount - my * my;
            double cxy = sumXY / maskCount - mx * my;
            double trace = cxx + cyy;
            double disc = Math.Sqrt(Math.Max(0.0, (cxx - cyy) * (cxx - cyy) * 0.25 + cxy * cxy));
            double l1 = trace * 0.5 + disc;
            double l2 = trace * 0.5 - disc;
            bool elongated = maskCount >= 3 && l1 > 1e-9 && l2 > 0 && l1 / l2 >= 2.25;
            double angle = 0.5 * Math.Atan2(2.0 * cxy, cxx - cyy);
            double normalX = -Math.Sin(angle);
            double normalY = Math.Cos(angle);

            int rayLimit = (int)Math.Ceiling(3.0 * GrayDefectRefiner.BlobScales[scaleIndex] + 2.0 * sigma);
            if (rayLimit < 1) rayLimit = 1;
            int edgeMargin = (int)Math.Ceiling(2.0 * sigma) + 1;
            int minSteps = Math.Max(1, (int)Math.Ceiling(sigma));
            // 原始极值定位限定在 DoG 峰值邻域（仍受候选膨胀域约束），避免大区域逐像素射线
            int searchRadius = Math.Max(8, (int)Math.Ceiling(4.0 * sigma));
            int sx0 = Math.Max(ex0, raw.PeakX - searchRadius);
            int sx1 = Math.Min(ex1, raw.PeakX + searchRadius);
            int sy0 = Math.Max(ey0, raw.PeakY - searchRadius);
            int sy1 = Math.Min(ey1, raw.PeakY + searchRadius);

            float bestP = 0f;
            float bestU = float.NegativeInfinity;
            int bestD2 = int.MaxValue;
            int bestRow = -1, bestCol = -1;
            bool bestClipped = false;
            int searchRows = sy1 - sy0 + 1;
            int searchCols = sx1 - sx0 + 1;
            if (searchRows > 1 && searchCols > 1 && (long)searchRows * searchCols >= 4096)
            {
                SearchBest[] candidates = EnsureSearchCandidates(buf, searchRows * searchCols);
                int sxStart = sx0;
                int peakX = raw.PeakX;
                int peakY = raw.PeakY;
                double nx = normalX;
                double ny = normalY;
                ParallelWork.RunByWork(searchRows, searchRows * searchCols, 96, CancellationToken.None, ri =>
                {
                    int y = sy0 + ri;
                    EvaluateSearchRow(smooth, valid, labels, accepted, regionTotal, targetId,
                        workW, workH, sxStart, sx1, y, peakX, peakY, sSign, elongated, nx, ny,
                        rayLimit, edgeMargin, minSteps, domB, candidates, ri * searchCols);
                });
                // 并行只负责单像素评估，仍按原行主序回收，保证择优比较顺序完全一致
                for (int ri = 0; ri < searchRows; ri++)
                {
                    int baseIdx = ri * searchCols;
                    for (int ci = 0; ci < searchCols; ci++)
                    {
                        SearchBest cand = candidates[baseIdx + ci];
                        if (cand.Row < 0) continue;
                        float p = cand.P;
                        float uq = cand.U;
                        int dist = cand.D2;
                        bool better = p > bestP + 1e-6f
                            || (Math.Abs(p - bestP) <= 1e-6f && (uq > bestU + 1e-6f
                                || (Math.Abs(uq - bestU) <= 1e-6f && dist < bestD2)));
                        if (better)
                        {
                            bestP = p;
                            bestU = uq;
                            bestD2 = dist;
                            bestRow = cand.Row;
                            bestCol = cand.Col;
                            bestClipped = cand.Clipped;
                        }
                    }
                }
            }
            else
            {
                for (int y = sy0; y <= sy1; y++)
                {
                    int off = y * workW;
                    for (int x = sx0; x <= sx1; x++)
                    {
                        int idx = off + x;
                        if (domB[idx] == 0 || !valid[idx]) continue;
                        int other = labels[idx];
                        if (other >= 0 && other < regionTotal && other != targetId && accepted[other]) continue;
                        float uq = sSign * smooth[idx];
                        float p;
                        bool clipped;
                        if (elongated)
                        {
                            if (!AxisAllowsLocalMax(smooth, valid, labels, accepted, regionTotal,
                                    targetId, workW, workH, x, y, uq, normalX, normalY)) continue;
                            p = AxisProminence(smooth, valid, labels, accepted, regionTotal,
                                targetId, workW, workH, x, y, uq, normalX, normalY, rayLimit,
                                edgeMargin, minSteps, out clipped);
                        }
                        else
                        {
                            bool okX = AxisAllowsLocalMax(smooth, valid, labels, accepted, regionTotal,
                                targetId, workW, workH, x, y, uq, 1.0, 0.0);
                            bool okY = AxisAllowsLocalMax(smooth, valid, labels, accepted, regionTotal,
                                targetId, workW, workH, x, y, uq, 0.0, 1.0);
                            if (!okX && !okY) continue;
                            bool clipX = false, clipY = false;
                            float px = 0f, py = 0f;
                            if (okX)
                                px = AxisProminence(smooth, valid, labels, accepted, regionTotal,
                                    targetId, workW, workH, x, y, uq, 1.0, 0.0, rayLimit,
                                    edgeMargin, minSteps, out clipX);
                            if (okY)
                                py = AxisProminence(smooth, valid, labels, accepted, regionTotal,
                                    targetId, workW, workH, x, y, uq, 0.0, 1.0, rayLimit,
                                    edgeMargin, minSteps, out clipY);
                            if (!okY || py <= px) { p = px; clipped = okX && clipX; }
                            else { p = py; clipped = clipY; }
                        }
                        if (p < 0f) p = 0f;
                        int dist = (x - raw.PeakX) * (x - raw.PeakX) + (y - raw.PeakY) * (y - raw.PeakY);
                        bool better = p > bestP + 1e-6f
                            || (Math.Abs(p - bestP) <= 1e-6f && (uq > bestU + 1e-6f
                                || (Math.Abs(uq - bestU) <= 1e-6f && dist < bestD2)));
                        if (better)
                        {
                            bestP = p;
                            bestU = uq;
                            bestD2 = dist;
                            bestRow = y;
                            bestCol = x;
                            bestClipped = clipped;
                        }
                    }
                }
            }
            if (bestRow < 0) return null;

            double noiseSigma;
            if (!EstimateNoise(smooth, valid, labels, accepted, regionTotal, workW, workH,
                    bestCol, bestRow, sigma, rayLimit, buf, out noiseSigma))
                noiseSigma = fallbackNoiseSigma;
            double floorNoise = 0.25 * brightnessScale;
            if (noiseSigma < floorNoise) noiseSigma = floorNoise;
            double threshold = Math.Max(minProminence, noiseSigmaMultiple * noiseSigma);
            if (bestP + 1e-5f < threshold)
            {
                if (DiagnosticWriter != null)
                {
                    DiagnosticWriter.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "REJECT context={0} mask=({1},{2})-({3},{4}) doGPeak=({5},{6}) sign={7} scale={8} sigma={9:F2} elongated={10} prominence={11:F3} noiseSigma={12:F3} threshold={13:F3} rawPeak=({14},{15}) edgeClipped={16}",
                        DiagnosticContext ?? "", raw.MinX, raw.MinY, raw.MaxX, raw.MaxY, raw.PeakX, raw.PeakY,
                        sign, scaleIndex, sigma, elongated, bestP, noiseSigma, threshold,
                        bestCol, bestRow, bestClipped));
                }
                return null;
            }

            return new WeakExtremumEvidence
            {
                PeakRow = bestRow,
                PeakCol = bestCol,
                Sign = (sbyte)sign,
                ScaleIndex = (byte)scaleIdx,
                Prominence = bestP,
                NoiseSigma = (float)noiseSigma,
                EdgeClipped = bestClipped
            };
        }

        /// <summary>并行搜索按行评估单像素候选；不依赖全图最优状态，结果写入行段缓冲。</summary>
        private static void EvaluateSearchRow(float[] smooth, bool[] valid, int[] labels, bool[] accepted,
            int regionTotal, int targetId, int workW, int workH, int sx0, int sx1, int y,
            int rawPeakX, int rawPeakY, float sSign, bool elongated, double normalX, double normalY,
            int rayLimit, int edgeMargin, int minSteps, byte[] domB,
            SearchBest[] output, int outputOffset)
        {
            int off = y * workW;
            for (int x = sx0; x <= sx1; x++)
            {
                int outIdx = outputOffset + (x - sx0);
                int idx = off + x;
                if (domB[idx] == 0 || !valid[idx]) { output[outIdx].Row = -1; continue; }
                int other = labels[idx];
                if (other >= 0 && other < regionTotal && other != targetId && accepted[other])
                {
                    output[outIdx].Row = -1;
                    continue;
                }
                float uq = sSign * smooth[idx];
                float p;
                bool clipped;
                if (elongated)
                {
                    if (!AxisAllowsLocalMax(smooth, valid, labels, accepted, regionTotal,
                            targetId, workW, workH, x, y, uq, normalX, normalY))
                    {
                        output[outIdx].Row = -1;
                        continue;
                    }
                    p = AxisProminence(smooth, valid, labels, accepted, regionTotal,
                        targetId, workW, workH, x, y, uq, normalX, normalY, rayLimit,
                        edgeMargin, minSteps, out clipped);
                }
                else
                {
                    bool okX = AxisAllowsLocalMax(smooth, valid, labels, accepted, regionTotal,
                        targetId, workW, workH, x, y, uq, 1.0, 0.0);
                    bool okY = AxisAllowsLocalMax(smooth, valid, labels, accepted, regionTotal,
                        targetId, workW, workH, x, y, uq, 0.0, 1.0);
                    if (!okX && !okY)
                    {
                        output[outIdx].Row = -1;
                        continue;
                    }
                    bool clipX = false, clipY = false;
                    float px = 0f, py = 0f;
                    if (okX)
                        px = AxisProminence(smooth, valid, labels, accepted, regionTotal,
                            targetId, workW, workH, x, y, uq, 1.0, 0.0, rayLimit,
                            edgeMargin, minSteps, out clipX);
                    if (okY)
                        py = AxisProminence(smooth, valid, labels, accepted, regionTotal,
                            targetId, workW, workH, x, y, uq, 0.0, 1.0, rayLimit,
                            edgeMargin, minSteps, out clipY);
                    if (!okY || py <= px) { p = px; clipped = okX && clipX; }
                    else { p = py; clipped = clipY; }
                }
                if (p < 0f) p = 0f;
                int dist = (x - rawPeakX) * (x - rawPeakX) + (y - rawPeakY) * (y - rawPeakY);
                output[outIdx] = new SearchBest
                {
                    P = p,
                    U = uq,
                    D2 = dist,
                    Row = y,
                    Col = x,
                    Clipped = clipped
                };
            }
        }

        private static int FastRound(double v)
        {
            return (int)Math.Floor(v + 0.5);
        }

        /// <summary>快速预筛：轴上两侧紧邻有效像素不得明显高于当前值（平台允许），否则不可能是该轴局部极大。</summary>
        private static bool AxisAllowsLocalMax(float[] smooth, bool[] valid, int[] labels, bool[] accepted,
            int regionTotal, int targetId, int w, int h, int x, int y, float uq, double dx, double dy)
        {
            for (int dir = -1; dir <= 1; dir += 2)
            {
                int nx = FastRound(x + dx * dir);
                int ny = FastRound(y + dy * dir);
                if (nx == x && ny == y) continue;
                if (nx < 0 || nx >= w || ny < 0 || ny >= h) continue;
                int idx = ny * w + nx;
                if (!valid[idx]) continue;
                int lab = labels[idx];
                if (lab >= 0 && lab < regionTotal && lab != targetId && accepted[lab]) continue;
                if (smooth[idx] > uq + PlateauEps) return false;
            }
            return true;
        }

        /// <summary>沿指定轴双向射线计算 prominence；支持平台与单侧边界截断。</summary>
        private static float AxisProminence(float[] smooth, bool[] valid, int[] labels, bool[] accepted,
            int regionTotal, int targetId, int w, int h, int x, int y, float uq,
            double dx, double dy, int rayLimit, int edgeMargin, int minSteps, out bool edgeClipped)
        {
            edgeClipped = false;
            RayResult plus;
            RayResult minus;
            bool axisX = dy == 0.0 && Math.Abs(Math.Abs(dx) - 1.0) < 1e-9;
            bool axisY = dx == 0.0 && Math.Abs(Math.Abs(dy) - 1.0) < 1e-9;
            if (axisX)
            {
                int dir = dx > 0 ? 1 : -1;
                plus = CastRayX(smooth, valid, labels, accepted, regionTotal, targetId, w, y, x, uq, dir, rayLimit);
                minus = CastRayX(smooth, valid, labels, accepted, regionTotal, targetId, w, y, x, uq, -dir, rayLimit);
            }
            else if (axisY)
            {
                int dir = dy > 0 ? 1 : -1;
                plus = CastRayY(smooth, valid, labels, accepted, regionTotal, targetId, w, h, x, y, uq, dir, rayLimit);
                minus = CastRayY(smooth, valid, labels, accepted, regionTotal, targetId, w, h, x, y, uq, -dir, rayLimit);
            }
            else
            {
                plus = CastRay(smooth, valid, labels, accepted, regionTotal, targetId, w, h,
                    x, y, uq, dx, dy, rayLimit);
                minus = CastRay(smooth, valid, labels, accepted, regionTotal, targetId, w, h,
                    x, y, uq, -dx, -dy, rayLimit);
            }
            if (plus.EdgeTruncated && minus.EdgeTruncated) return 0f;
            if (plus.EdgeTruncated || minus.EdgeTruncated)
            {
                RayResult trunc = plus.EdgeTruncated ? plus : minus;
                RayResult measure = plus.EdgeTruncated ? minus : plus;
                if (trunc.FirstInvalidStep > edgeMargin) return 0f;
                if (measure.Blocked || measure.EdgeTruncated || measure.Steps < minSteps) return 0f;
                if (measure.MinVal >= uq - PlateauEps) return 0f;
                edgeClipped = true;
                return uq - measure.MinVal;
            }
            float ePlus = plus.Blocked && plus.Steps == 0 ? uq : plus.MinVal;
            float eMinus = minus.Blocked && minus.Steps == 0 ? uq : minus.MinVal;
            if (plus.Steps == 0) ePlus = uq;
            if (minus.Steps == 0) eMinus = uq;
            float shallow = Math.Max(ePlus, eMinus);
            float p = uq - shallow;
            return p > 0f ? p : 0f;
        }

        private struct RayResult
        {
            public float MinVal;
            public int Steps;
            public bool EdgeTruncated;
            public int FirstInvalidStep;
            public bool Blocked;
        }

        /// <summary>整数 X 轴射线（紧凑斑 x 方向专用）。</summary>
        private static RayResult CastRayX(float[] smooth, bool[] valid, int[] labels, bool[] accepted,
            int regionTotal, int targetId, int w, int y, int x, float uq, int dir, int limit)
        {
            RayResult r = new RayResult
            {
                MinVal = uq,
                Steps = 0,
                EdgeTruncated = false,
                FirstInvalidStep = limit + 1,
                Blocked = false
            };
            int stepsWalked = 0;
            int rowOff = y * w;
            for (int k = 1; k <= limit; k++)
            {
                int nx = x + dir * k;
                if (nx < 0 || nx >= w)
                {
                    r.EdgeTruncated = true;
                    r.FirstInvalidStep = stepsWalked + 1;
                    break;
                }
                int idx = rowOff + nx;
                if (!valid[idx])
                {
                    r.EdgeTruncated = true;
                    r.FirstInvalidStep = stepsWalked + 1;
                    break;
                }
                int lab = labels[idx];
                if (lab >= 0 && lab < regionTotal && lab != targetId && accepted[lab])
                {
                    r.Blocked = true;
                    break;
                }
                float val = smooth[idx];
                if (val > uq + PlateauEps) break;
                stepsWalked++;
                r.Steps = stepsWalked;
                if (val < r.MinVal) r.MinVal = val;
                if (stepsWalked >= limit) break;
            }
            return r;
        }

        /// <summary>整数 Y 轴射线（紧凑斑 y 方向专用）。</summary>
        private static RayResult CastRayY(float[] smooth, bool[] valid, int[] labels, bool[] accepted,
            int regionTotal, int targetId, int w, int h, int x, int y, float uq, int dir, int limit)
        {
            RayResult r = new RayResult
            {
                MinVal = uq,
                Steps = 0,
                EdgeTruncated = false,
                FirstInvalidStep = limit + 1,
                Blocked = false
            };
            int stepsWalked = 0;
            for (int k = 1; k <= limit; k++)
            {
                int ny = y + dir * k;
                if (ny < 0 || ny >= h)
                {
                    r.EdgeTruncated = true;
                    r.FirstInvalidStep = stepsWalked + 1;
                    break;
                }
                int idx = ny * w + x;
                if (!valid[idx])
                {
                    r.EdgeTruncated = true;
                    r.FirstInvalidStep = stepsWalked + 1;
                    break;
                }
                int lab = labels[idx];
                if (lab >= 0 && lab < regionTotal && lab != targetId && accepted[lab])
                {
                    r.Blocked = true;
                    break;
                }
                float val = smooth[idx];
                if (val > uq + PlateauEps) break;
                stepsWalked++;
                r.Steps = stepsWalked;
                if (val < r.MinVal) r.MinVal = val;
                if (stepsWalked >= limit) break;
            }
            return r;
        }

        private static RayResult CastRay(float[] smooth, bool[] valid, int[] labels, bool[] accepted,
            int regionTotal, int targetId, int w, int h, int x, int y, float uq,
            double dx, double dy, int limit)
        {
            RayResult r = new RayResult
            {
                MinVal = uq,
                Steps = 0,
                EdgeTruncated = false,
                FirstInvalidStep = limit + 1,
                Blocked = false
            };
            int lastX = x, lastY = y;
            bool integerAxis = (dy == 0.0 && Math.Abs(Math.Abs(dx) - 1.0) < 1e-9)
                || (dx == 0.0 && Math.Abs(Math.Abs(dy) - 1.0) < 1e-9);
            int stepX = dx > 0 ? 1 : (dx < 0 ? -1 : 0);
            int stepY = dy > 0 ? 1 : (dy < 0 ? -1 : 0);
            // 从 q 向外走，必须保持低于峰值方向；平台允许继续
            int stepsWalked = 0;
            for (int k = 1; k <= limit; k++)
            {
                int nx = integerAxis ? x + stepX * k : FastRound(x + dx * k);
                int ny = integerAxis ? y + stepY * k : FastRound(y + dy * k);
                if (nx == lastX && ny == lastY) continue;
                if (nx < 0 || nx >= w || ny < 0 || ny >= h)
                {
                    r.EdgeTruncated = true;
                    r.FirstInvalidStep = stepsWalked + 1;
                    break;
                }
                int idx = ny * w + nx;
                if (!valid[idx])
                {
                    r.EdgeTruncated = true;
                    r.FirstInvalidStep = stepsWalked + 1;
                    break;
                }
                int lab = labels[idx];
                if (lab >= 0 && lab < regionTotal && lab != targetId && accepted[lab])
                {
                    r.Blocked = true;
                    break;
                }
                float val = smooth[idx];
                if (val > uq + PlateauEps)
                {
                    // 遇到明显高于当前峰值的像素，不折算外部更高结构
                    break;
                }
                stepsWalked++;
                r.Steps = stepsWalked;
                if (val < r.MinVal) r.MinVal = val;
                lastX = nx;
                lastY = ny;
                if (stepsWalked >= limit) break;
            }
            return r;
        }

        /// <summary>环形背景噪声估计；样本不足时回退 ROI 内非候选掩码像素 MAD。</summary>
        private static bool EstimateNoise(float[] smooth, bool[] valid, int[] labels, bool[] accepted,
            int regionTotal, int w, int h, int cx, int cy, double sigma, int rayLimit,
            Buffers buf, out double sigmaNoise)
        {
            sigmaNoise = 0;
            int inner = (int)Math.Ceiling(2.0 * sigma) + 1;
            int outer = inner + Math.Max(4, (int)Math.Ceiling(rayLimit / 3.0));
            float[] samples = buf.Samples;
            int count = 0;
            int y0 = Math.Max(0, cy - outer);
            int y1 = Math.Min(h - 1, cy + outer);
            int x0 = Math.Max(0, cx - outer);
            int x1 = Math.Min(w - 1, cx + outer);
            int inner2 = inner * inner;
            int outer2 = outer * outer;
            for (int y = y0; y <= y1; y++)
            {
                int dy = y - cy;
                int off = y * w;
                for (int x = x0; x <= x1; x++)
                {
                    int dx = x - cx;
                    int d2 = dx * dx + dy * dy;
                    if (d2 < inner2 || d2 > outer2) continue;
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    int lab = labels[idx];
                    if (lab >= 0 && lab < regionTotal && accepted[lab]) continue;
                    samples[count++] = smooth[idx];
                }
            }
            if (count < MinNoiseSamples) return false;
            float median, mad;
            MedianAndMad(samples, count, out median, out mad);
            sigmaNoise = 1.4826 * mad;
            return true;
        }

        private static void MedianAndMad(float[] values, int count, out float median, out float mad)
        {
            median = 0f;
            mad = 0f;
            if (count <= 0) return;
            float minVal = values[0], maxVal = values[0];
            for (int i = 1; i < count; i++)
            {
                float v = values[i];
                if (v < minVal) minVal = v;
                if (v > maxVal) maxVal = v;
            }
            bool even = (count & 1) == 0;
            int mid = count / 2;
            int[] ranks = FastOrderStatistic.TlsRanks(2);
            float[] results = FastOrderStatistic.TlsResults(2);
            int rankCount = even ? 2 : 1;
            if (even) { ranks[0] = mid - 1; ranks[1] = mid; } else ranks[0] = mid;
            FastOrderStatistic.SelectBatch(values, count, minVal, maxVal, ranks, rankCount, results);
            median = even ? (results[0] + results[1]) * 0.5f : results[0];
            float firstMad = Math.Abs(values[0] - median);
            values[0] = firstMad;
            float madMin = firstMad, madMax = firstMad;
            for (int i = 1; i < count; i++)
            {
                float d = Math.Abs(values[i] - median);
                values[i] = d;
                if (d < madMin) madMin = d;
                if (d > madMax) madMax = d;
            }
            FastOrderStatistic.SelectBatch(values, count, madMin, madMax, ranks, rankCount, results);
            mad = even ? (results[0] + results[1]) * 0.5f : results[0];
        }
    }
}
