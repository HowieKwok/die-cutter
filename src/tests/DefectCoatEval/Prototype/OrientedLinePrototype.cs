using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>统一方向无关长线证据层原型参数（离线测试工程，不改插件）。</summary>
    internal sealed class LineProtoOptions
    {
        /// <summary>低阈值滞后种子门限（未饱和线响应 z）。</summary>
        public double ZLow = 2.8;
        /// <summary>区域级沿线积分显著性门限（与统一曲线内部 z 门限 ZRef*0.5=8.55 同口径）。</summary>
        public double ZGate = 8.55;
        /// <summary>物理最大线宽（工作像素，按 FWHM 计）；用于剔除 OK 图宽缓亮脊。</summary>
        public double MaxWidthWork = 2.2;
        public double MinWidthWork = 0.35;
        /// <summary>线支持区域最少像素数（工作尺度，近似最短长度）。</summary>
        public int MinLengthPx = 16;
        public double MinCoherence = 0.35;
        /// <summary>法向两侧肩部最小灰度差（工作灰度级）。</summary>
        public double MinShoulderGray = 0.5;
        /// <summary>Steger 法向中心偏移容差与最小中心命中比例。</summary>
        public double CenterTolerance = 0.75;
        public double MinCenterFrac = 0.25;
        /// <summary>ROI 左右边界保护带宽度（工作像素）：边界强结构仍由剖面/边界通道负责。</summary>
        public int EdgeMarginWork = 4;
        /// <summary>阈值缩放基准亮度（默认 73 灰度，与评测固定口径一致）。</summary>
        public double BrightnessGray = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
        /// <summary>调试日志输出（为 null 时不输出）。</summary>
        public TextWriter Log;
        /// <summary>断续容忍：沿切线方向允许桥接的最大缺口（工作像素，0=关闭）。</summary>
        public int GapMaxWork = 0;
        /// <summary>线支持覆盖率下限（活跃像素/线长，0=关闭）。</summary>
        public double MinCoverage = 0.0;
        /// <summary>a-contrario NFA 阈值（ε，0=关闭）；>0 时要求 NFA ≤ ε。</summary>
        public double NfaEpsilon = 0.0;
        /// <summary>NFA 检验数用的离散方向数。</summary>
        public int NfaOrientations = 12;
        /// <summary>候选峰/局部噪声比下限。</summary>
        public double MinPeakNoiseRatio = 2.3;
        /// <summary>候选峰最小绝对灰度落差（工作灰度级）。</summary>
        public double MinPeakGray = 2.0;
        /// <summary>断续桥接只连接小碎片组件（活跃像素数上限），避免把连续大组件与邻近纹理合并污染剖面。</summary>
        public int BridgeMaxComponentPixels = 200;
    }

    internal sealed class LineProtoCandidate
    {
        public int Id;
        public int Row1;
        public int Row2;
        public int Col1;
        public int Col2;
        public int PeakRow;
        public int PeakCol;
        public bool IsLight;
        public double ZAccum;
        public double PeakZ;
        public double MeanZ;
        public double Score;
        public int PixelCount;
        public double WidthWork;
        public double PeakGray;
        public double PeakRatio;
        public double CenterFrac;
        public double ShoulderFrac;
        public double MeanCoherence;
        public int WorkMinCol;
        public int WorkMaxCol;
        public int WorkMinRow;
        public int WorkMaxRow;
    }

    /// <summary>
    /// 统一方向无关长线证据层离线原型：
    /// 1) 二维稳健背景（两遍加权归一化盒式，不扣除逐列中值剖面）；
    /// 2) 多尺度 Hessian 方向无关脊线响应（含 Steger 法向中心偏移）；
    /// 3) 低阈值滞后线支持区域 + 沿线积分显著性 + 线宽/两侧肩部物理约束；
    /// 4) 输出源图坐标候选，统一走 MapUnifiedZToScore 分数口径。
    /// 竖/横/任意斜线共用同一套数学。
    /// </summary>
    internal static class OrientedLinePrototype
    {
        private static readonly double[] Scales = { 1.0, 1.6, 2.6, 4.2 };

        private sealed class Kernel
        {
            public float[] G;
            public float[] D1;
            public float[] D2;
            public int Radius;
            public double NormG;
            public double NormD2;
            public double GainD2;
        }

        public static List<LineProtoCandidate> Analyze(float[] work, bool[] valid, int fw, int fh,
            int srcW, int srcH, int originRow, int originCol, LineProtoOptions opts)
        {
            List<LineProtoCandidate> result = new List<LineProtoCandidate>();
            if (work == null || valid == null || fw <= 0 || fh <= 0) return result;
            if (opts == null) opts = new LineProtoOptions();
            int n = fw * fh;
            if (work.Length < n || valid.Length < n) return result;

            // 1) 二维稳健背景：只用二维归一化加权盒式，不扣除逐列中值剖面（竖/横/斜线对称保留）
            float[] weight = new float[n];
            for (int i = 0; i < n; i++) weight[i] = valid[i] ? 1f : 0f;
            float[] base1 = new float[n];
            float[] base2 = new float[n];
            float[] tmpA = new float[n];
            float[] tmpB = new float[n];
            float[] tmpC = new float[n];
            float[] tmpD = new float[n];
            GrayIlluminationBaseline.BoxBlurWeighted(work, weight, fw, fh, 32, base1, tmpA, tmpB, tmpC);
            float[] w2 = new float[n];
            for (int i = 0; i < n; i++)
            {
                if (!valid[i]) { w2[i] = 0f; continue; }
                double d = (double)work[i] - (double)base1[i];
                w2[i] = (float)(1.0 / (1.0 + d * d / 4.0));
            }
            GrayIlluminationBaseline.BoxBlurWeighted(work, w2, fw, fh, 32, base2, tmpA, tmpB, tmpC);
            float[] residual = new float[n];
            for (int i = 0; i < n; i++)
                residual[i] = valid[i] ? work[i] - base2[i] : 0f;

            // 2) 局部噪声与响应下限：复用插件 GrayLocalNoiseField（需先写好权重掩膜）
            GrayStructureWorkspace ws = GrayStructureWorkspace.Acquire(false, n, fw, fh);
            for (int i = 0; i < n; i++) ws.Weight[i] = valid[i] ? 1f : 0f;
            double brightnessScale = Math.Max(0.05, opts.BrightnessGray) / GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
            GrayLocalNoiseField.Compute(residual, valid, fw, fh, brightnessScale, ws);
            float[] noise = ws.Noise;

            // 3) 多尺度 Hessian 方向无关脊线响应（与插件 HessianStructureAnalyzer 同公式）
            float[] bestZ = new float[n];
            byte[] bestScale = new byte[n];
            float[] bestCoh = new float[n];
            float[] bestCos2 = new float[n];
            float[] bestSin2 = new float[n];
            float[] centerOffset = new float[n];
            for (int i = 0; i < n; i++) centerOffset[i] = 99f;

            float[] ixxArr = new float[n];
            float[] iyyArr = new float[n];
            float[] ixyArr = new float[n];
            float[] gxArr = new float[n];
            float[] gyArr = new float[n];

            for (int si = 0; si < Scales.Length; si++)
            {
                double sigma = Scales[si];
                Kernel k = BuildKernel(sigma);
                ConvolveX(residual, tmpA, fw, fh, k.D2, k.Radius);
                ConvolveY(tmpA, ixxArr, fw, fh, k.G, k.Radius);
                ConvolveY(residual, tmpB, fw, fh, k.D2, k.Radius);
                ConvolveX(tmpB, iyyArr, fw, fh, k.G, k.Radius);
                ConvolveX(residual, tmpC, fw, fh, k.D1, k.Radius);
                ConvolveY(tmpC, ixyArr, fw, fh, k.D1, k.Radius);

                if (si == 0)
                {
                    ConvolveX(residual, tmpA, fw, fh, k.D1, k.Radius);
                    ConvolveY(tmpA, gxArr, fw, fh, k.G, k.Radius);
                    ConvolveY(residual, tmpB, fw, fh, k.D1, k.Radius);
                    ConvolveX(tmpB, gyArr, fw, fh, k.G, k.Radius);
                }

                double sigma2 = sigma * sigma;
                double invGain = 1.0 / Math.Max(k.GainD2, 1e-9);
                for (int y = 0; y < fh; y++)
                {
                    int off = y * fw;
                    for (int x = 0; x < fw; x++)
                    {
                        int idx = off + x;
                        if (!valid[idx]) continue;
                        double nz = noise[idx];
                        if (nz <= 1e-9) nz = 1e-9;
                        double norm = invGain / nz;
                        double hxx = sigma2 * ixxArr[idx] * norm;
                        double hyy = sigma2 * iyyArr[idx] * norm;
                        double hxy = sigma2 * ixyArr[idx] * norm;
                        double trace = 0.5 * (hxx + hyy);
                        double diff = 0.5 * Math.Sqrt((hxx - hyy) * (hxx - hyy) + 4.0 * hxy * hxy);
                        double lamA = trace + diff;
                        double lamB = trace - diff;
                        double absA = Math.Abs(lamA);
                        double absB = Math.Abs(lamB);
                        double major, minor, majorAlg;
                        bool useA;
                        if (absA >= absB)
                        {
                            major = absA; minor = absB; majorAlg = lamA; useA = true;
                        }
                        else
                        {
                            major = absB; minor = absA; majorAlg = lamB; useA = false;
                        }
                        if (major < 1e-8) continue;
                        double ratio = minor / (major + 1e-12);
                        double lineMag = major * Math.Exp(-0.5 * (ratio / 0.5) * (ratio / 0.5));
                        int polarity = majorAlg > 0 ? -1 : 1;
                        double z = polarity * GrayStructureScoreAdapter.NormalizedToZ(lineMag);
                        double theta = 0.5 * Math.Atan2(2.0 * hxy, hxx - hyy);
                        double nx, ny;
                        if (useA) { nx = Math.Cos(theta); ny = Math.Sin(theta); }
                        else { nx = -Math.Sin(theta); ny = Math.Cos(theta); }
                        double tx = -ny, ty = nx;
                        double c2 = tx * tx - ty * ty;
                        double s2 = 2.0 * tx * ty;

                        if (si == 0)
                        {
                            // Steger 法向一阶导过零亚像素偏移 t = -(n·grad) / (n^T H n)
                            double gn = nx * gxArr[idx] + ny * gyArr[idx];
                            double hpp = nx * nx * ixxArr[idx] + 2.0 * nx * ny * ixyArr[idx] + ny * ny * iyyArr[idx];
                            double t = Math.Abs(hpp) > 1e-9 ? -gn / hpp : 99.0;
                            centerOffset[idx] = (float)Math.Abs(t);
                        }

                        if (Math.Abs(z) > Math.Abs(bestZ[idx]))
                        {
                            bestZ[idx] = (float)z;
                            bestScale[idx] = (byte)si;
                            bestCoh[idx] = (float)((major - minor) / (major + minor + 1e-12));
                            bestCos2[idx] = (float)c2;
                            bestSin2[idx] = (float)s2;
                        }
                    }
                }
            }

            // 4) 低阈值活跃掩膜 + 线支持区域（同极性、切线连续、8 邻接）
            bool[] active = new bool[n];
            int margin = opts.EdgeMarginWork;
            if (margin < 0) margin = 0;
            if (margin * 2 >= fw) margin = 0;
            for (int y = 0; y < fh; y++)
            {
                int off = y * fw;
                for (int x = margin; x < fw - margin; x++)
                {
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    if (Math.Abs((double)bestZ[idx]) < opts.ZLow) continue;
                    if (bestCoh[idx] < opts.MinCoherence) continue;
                    active[idx] = true;
                }
            }

            // 背景活跃密度（同极性活跃像素/有效像素），供 a-contrario NFA 使用
            int validInterior = 0, activePos = 0, activeNeg = 0;
            for (int y = margin; y < fh - margin; y++)
            {
                int off = y * fw;
                for (int x = margin; x < fw - margin; x++)
                {
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    validInterior++;
                    if (!active[idx]) continue;
                    if (bestZ[idx] >= 0) activePos++; else activeNeg++;
                }
            }
            double bgPos = validInterior > 0 ? (double)activePos / validInterior : 0.0;
            double bgNeg = validInterior > 0 ? (double)activeNeg / validInterior : 0.0;

            // 先把活跃像素按原规则标成连通组件，记录各组件大小；桥接只发生在碎片组件之间
            int[] activeLabel = new int[n];
            for (int i = 0; i < n; i++) activeLabel[i] = -1;
            List<int> activeLabelSizes = new List<int>();
            {
                bool[] visA = new bool[n];
                int[] qA = new int[n];
                int[] cA = new int[n];
                for (int i = 0; i < n; i++)
                {
                    if (!active[i] || visA[i]) continue;
                    int head = 0, tail = 0;
                    qA[tail++] = i; visA[i] = true;
                    int cnt = 0;
                    int startSignA = bestZ[i] >= 0 ? 1 : -1;
                    while (head < tail)
                    {
                        int cur = qA[head++];
                        cA[cnt++] = cur;
                        int r = cur / fw;
                        int c = cur - r * fw;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int nr = r + dy;
                            if (nr < 0 || nr >= fh) continue;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dy == 0) continue;
                                int nc = c + dx;
                                if (nc < 0 || nc >= fw) continue;
                                int ni = nr * fw + nc;
                                if (!active[ni] || visA[ni]) continue;
                                if ((bestZ[ni] >= 0 ? 1 : -1) != startSignA) continue;
                                if (bestCoh[cur] >= opts.MinCoherence && bestCoh[ni] >= opts.MinCoherence)
                                {
                                    double dot = (double)bestCos2[cur] * bestCos2[ni] + (double)bestSin2[cur] * bestSin2[ni];
                                    if (dot < 0.0) continue;
                                }
                                visA[ni] = true;
                                qA[tail++] = ni;
                            }
                        }
                    }
                    int label = activeLabelSizes.Count;
                    activeLabelSizes.Add(cnt);
                    for (int k = 0; k < cnt; k++) activeLabel[cA[k]] = label;
                }
            }
            // 断续桥接：沿活跃像素切线方向寻找 GapMaxWork 内的同极性、走向一致活跃点，并标记中间缺口
            sbyte[] bridgeSign = new sbyte[n];
            if (opts.GapMaxWork > 0)
            {
                int maxBridgeComp = Math.Max(1, opts.BridgeMaxComponentPixels);
                int gapMax = opts.GapMaxWork;
                for (int idx = 0; idx < n; idx++)
                {
                    if (!active[idx]) continue;
                    if (activeLabel[idx] < 0 || activeLabelSizes[activeLabel[idx]] > maxBridgeComp) continue;
                    int r = idx / fw;
                    int c = idx - r * fw;
                    int sgn = bestZ[idx] >= 0 ? 1 : -1;
                    double th = 0.5 * Math.Atan2(bestSin2[idx], bestCos2[idx]);
                    double tx = Math.Cos(th), ty = Math.Sin(th);
                    for (int dir = -1; dir <= 1; dir += 2)
                    {
                        for (int g = 1; g <= gapMax; g++)
                        {
                            int rr = (int)Math.Round(r + ty * g * dir);
                            int cc = (int)Math.Round(c + tx * g * dir);
                            if (rr < 0 || rr >= fh || cc < 0 || cc >= fw) break;
                            int j = rr * fw + cc;
                            if (!valid[j]) break;
                            if (j == idx) continue;
                            if (active[j])
                            {
                                if (activeLabel[j] < 0 || activeLabelSizes[activeLabel[j]] > maxBridgeComp) break;
                                if ((bestZ[j] >= 0 ? 1 : -1) != sgn) break;
                                double dot = (double)bestCos2[idx] * bestCos2[j] + (double)bestSin2[idx] * bestSin2[j];
                                if (dot < 0.5) break;
                                for (int k = 1; k < g; k++)
                                {
                                    int mr = (int)Math.Round(r + ty * k * dir);
                                    int mc = (int)Math.Round(c + tx * k * dir);
                                    if (mr < 0 || mr >= fh || mc < 0 || mc >= fw) continue;
                                    int mi = mr * fw + mc;
                                    if (!active[mi] && bridgeSign[mi] == 0 && valid[mi]) bridgeSign[mi] = (sbyte)sgn;
                                }
                                break;
                            }
                            if (bridgeSign[j] != 0 && bridgeSign[j] != (sbyte)sgn) break;
                        }
                    }
                }
            }
            bool[] pass = new bool[n];
            for (int i = 0; i < n; i++) pass[i] = active[i] || bridgeSign[i] != 0;

            bool[] visited = new bool[n];
            int[] queue = new int[n];
            int[] comp = new int[n];
            List<PendingRegion> pending = new List<PendingRegion>();
            for (int i = 0; i < n; i++)
            {
                if (!active[i] || visited[i]) continue;
                int head = 0, tail = 0;
                queue[tail++] = i;
                visited[i] = true;
                int count = 0;
                int startSign = bestZ[i] >= 0 ? 1 : -1;
                while (head < tail)
                {
                    int cur = queue[head++];
                    comp[count++] = cur;
                    int r = cur / fw;
                    int c = cur - r * fw;
                    bool curActive = active[cur];
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int nr = r + dy;
                        if (nr < 0 || nr >= fh) continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            int nc = c + dx;
                            if (nc < 0 || nc >= fw) continue;
                            int ni = nr * fw + nc;
                            if (!pass[ni] || visited[ni]) continue;
                            if (active[ni])
                            {
                                if ((bestZ[ni] >= 0 ? 1 : -1) != startSign) continue;
                                if (curActive && bestCoh[cur] >= opts.MinCoherence && bestCoh[ni] >= opts.MinCoherence)
                                {
                                    double dot = (double)bestCos2[cur] * bestCos2[ni] + (double)bestSin2[cur] * bestSin2[ni];
                                    if (dot < 0.0) continue;
                                }
                            }
                            else if (bridgeSign[ni] != (sbyte)startSign) continue;
                            visited[ni] = true;
                            queue[tail++] = ni;
                        }
                    }
                }
                if (count < opts.MinLengthPx) continue;

                // 5) 区域级校验：沿线积分显著性 + 线宽/两侧肩部 + Steger 中心比例 + 覆盖率/NFA
                PendingRegion pr = EvaluateRegion(comp, count, active, bestZ, bestCoh, bestCos2, bestSin2,
                    centerOffset, residual, valid, noise, fw, fh, opts, bgPos, bgNeg);
                if (pr != null) pending.Add(pr);
            }

            // 6) 映射到源图坐标并生成候选
            for (int i = 0; i < pending.Count; i++)
            {
                PendingRegion pr = pending[i];
                LineProtoCandidate cand = new LineProtoCandidate();
                cand.Id = i + 1;
                cand.IsLight = pr.Sign > 0;
                MapWorkBox(pr.MinRow, pr.MaxRow, pr.MinCol, pr.MaxCol, fw, fh, srcW, srcH,
                    originRow, originCol, out cand.Row1, out cand.Col1, out cand.Row2, out cand.Col2);
                cand.PeakRow = originRow + (int)((long)(pr.PeakRow + 1) * srcH / fh) - 1;
                cand.PeakCol = originCol + (int)((long)(pr.PeakCol + 1) * srcW / fw) - 1;
                if (cand.PeakRow < cand.Row1) cand.PeakRow = cand.Row1;
                if (cand.PeakRow > cand.Row2) cand.PeakRow = cand.Row2;
                if (cand.PeakCol < cand.Col1) cand.PeakCol = cand.Col1;
                if (cand.PeakCol > cand.Col2) cand.PeakCol = cand.Col2;
                cand.ZAccum = pr.ZAccum;
                cand.PeakZ = pr.PeakZ;
                cand.MeanZ = pr.MeanZ;
                cand.PixelCount = pr.PixelCount;
                cand.WidthWork = pr.WidthMedian;
                cand.PeakGray = pr.PeakGray;
                cand.PeakRatio = pr.PeakRatio;
                cand.CenterFrac = pr.CenterFrac;
                cand.ShoulderFrac = pr.ShoulderFrac;
                cand.MeanCoherence = pr.MeanCoh;
                cand.Score = GrayHillDetectionParams.MapUnifiedZToScore(pr.ZAccum);
                cand.WorkMinRow = pr.MinRow;
                cand.WorkMaxRow = pr.MaxRow;
                cand.WorkMinCol = pr.MinCol;
                cand.WorkMaxCol = pr.MaxCol;
                result.Add(cand);
            }
            result.Sort(delegate(LineProtoCandidate a, LineProtoCandidate b)
            {
                return Math.Abs(b.ZAccum).CompareTo(Math.Abs(a.ZAccum));
            });
            for (int i = 0; i < result.Count; i++) result[i].Id = i + 1;
            return result;
        }

        private sealed class PendingRegion
        {
            public int MinRow, MaxRow, MinCol, MaxCol;
            public int PeakRow, PeakCol;
            public float Sign;
            public double ZAccum;
            public double PeakZ;
            public double MeanZ;
            public int PixelCount;
            public double WidthMedian;
            public double PeakGray;
            public double PeakRatio;
            public double CenterFrac;
            public double ShoulderFrac;
            public double MeanCoh;
        }

        private static PendingRegion EvaluateRegion(int[] comp, int count, bool[] active, float[] bestZ, float[] bestCoh,
            float[] bestCos2, float[] bestSin2, float[] centerOffset, float[] residual, bool[] valid, float[] noise,
            int fw, int fh, LineProtoOptions opts, double bgPos, double bgNeg)
        {
            int minRow = int.MaxValue, maxRow = int.MinValue, minCol = int.MaxValue, maxCol = int.MinValue;
            int peakIdx = -1;
            double sumZ = 0, sumCoh = 0, sumC2 = 0, sumS2 = 0;
            int activeCount = 0;
            int startSign = 1;
            for (int i = 0; i < count; i++)
            {
                int idx = comp[i];
                int r = idx / fw;
                int c = idx - r * fw;
                if (r < minRow) minRow = r;
                if (r > maxRow) maxRow = r;
                if (c < minCol) minCol = c;
                if (c > maxCol) maxCol = c;
                if (!active[idx]) continue;
                int sgn = bestZ[idx] >= 0 ? 1 : -1;
                if (activeCount == 0) startSign = sgn;
                if (sgn != startSign) continue;
                activeCount++;
                if (peakIdx < 0 || Math.Abs(bestZ[idx]) > Math.Abs(bestZ[peakIdx])) peakIdx = idx;
                sumZ += bestZ[idx];
                sumCoh += bestCoh[idx];
                sumC2 += bestCos2[idx];
                sumS2 += bestSin2[idx];
            }
            if (activeCount <= 0 || activeCount < opts.MinLengthPx) return null;
            float sign = startSign;
            double meanZ = sumZ / activeCount;
            double zAccum = sumZ / Math.Sqrt(activeCount);
            TextWriter log = opts.Log;
            if (log != null && activeCount >= opts.MinLengthPx)
                log.WriteLine("COMP work bbox rows=" + minRow + ".." + maxRow + " cols=" + minCol + ".." + maxCol
                    + " nAct=" + activeCount + " nAll=" + count + " sign=" + sign
                    + " zAccum=" + zAccum.ToString("F2", CultureInfo.InvariantCulture));
            int peakGrayIdx = peakIdx;
            if (Math.Abs(zAccum) < opts.ZGate)
            {
                if (log != null && activeCount >= opts.MinLengthPx) log.WriteLine("  REJECT zAccum");
                return null;
            }

            // 采样活跃点测量法向剖面（线宽 FWHM、两侧肩部、Steger 中心偏移比例）
            int stride = activeCount > 1200 ? Math.Max(1, activeCount / 800) : 1;
            List<double> widths = new List<double>();
            List<double> profilePeaks = new List<double>();
            List<double> profileNoises = new List<double>();
            int shoulderPass = 0, centerPass = 0, sampleCount = 0, activeSeen = 0;
            double centerTol = opts.CenterTolerance;
            int seen = 0;
            for (int i = 0; i < count; i++)
            {
                int idx = comp[i];
                if (!active[idx]) continue;
                if ((bestZ[idx] >= 0 ? 1 : -1) != startSign) continue;
                activeSeen++;
                bool centerHit = Math.Abs(centerOffset[idx]) <= centerTol;
                if (centerHit) centerPass++;
                if ((seen++ % stride) != 0) continue;
                if (!centerHit) continue;
                int r = idx / fw;
                int c = idx - r * fw;
                double theta = 0.5 * Math.Atan2(bestSin2[idx], bestCos2[idx]);
                double tx = Math.Cos(theta), ty = Math.Sin(theta);
                double nx = -ty, ny = tx;
                double centerRes, shoulderDiff, fwhm, profilePeak;
                if (!MeasureProfile(residual, valid, fw, fh, r, c, nx, ny, sign, out centerRes, out shoulderDiff, out fwhm, out profilePeak))
                    continue;
                widths.Add(fwhm);
                profilePeaks.Add(profilePeak);
                profileNoises.Add(noise != null && idx < noise.Length ? Math.Max(1e-6, noise[idx]) : 0.45);
                sampleCount++;
                if (shoulderDiff >= opts.MinShoulderGray) shoulderPass++;
            }
            if (sampleCount <= 0) return null;
            profilePeaks.Sort();
            profileNoises.Sort();
            double peakGray = profilePeaks[profilePeaks.Count / 2];
            double noiseAtPeak = profileNoises[profileNoises.Count / 2];
            double peakNoiseRatio = peakGray / Math.Max(noiseAtPeak, 1e-6);
            if (peakGray < opts.MinPeakGray || peakNoiseRatio < opts.MinPeakNoiseRatio)
            {
                if (log != null) log.WriteLine("  REJECT peakGray=" + peakGray.ToString("F2", CultureInfo.InvariantCulture)
                    + " ratio=" + peakNoiseRatio.ToString("F2", CultureInfo.InvariantCulture));
                return null;
            }
            widths.Sort();
            double widthMedian = widths[widths.Count / 2];
            int widthPass = 0;
            for (int i = 0; i < widths.Count; i++)
                if (widths[i] >= opts.MinWidthWork && widths[i] <= opts.MaxWidthWork) widthPass++;
            double widthPassFrac = (double)widthPass / widths.Count;
            double shoulderFrac = (double)shoulderPass / sampleCount;
            double centerFrac = activeSeen > 0 ? (double)centerPass / activeSeen : 0;
            if (log != null && activeCount >= opts.MinLengthPx)
                log.WriteLine("  METRICS peakGray=" + peakGray.ToString("F2", CultureInfo.InvariantCulture)
                    + " ratio=" + peakNoiseRatio.ToString("F2", CultureInfo.InvariantCulture)
                    + " widthMedian=" + widthMedian.ToString("F2", CultureInfo.InvariantCulture)
                    + " widthPass=" + widthPassFrac.ToString("F2", CultureInfo.InvariantCulture)
                    + " shoulder=" + shoulderFrac.ToString("F2", CultureInfo.InvariantCulture)
                    + " center=" + centerFrac.ToString("F2", CultureInfo.InvariantCulture)
                    + " meanZ=" + meanZ.ToString("F2", CultureInfo.InvariantCulture));
            if (widthMedian < opts.MinWidthWork || widthMedian > opts.MaxWidthWork)
            {
                if (log != null) log.WriteLine("  REJECT widthMedian");
                return null;
            }
            if (widthPassFrac < 0.6)
            {
                if (log != null) log.WriteLine("  REJECT widthPass");
                return null;
            }
            if (shoulderFrac < 0.6)
            {
                if (log != null) log.WriteLine("  REJECT shoulder");
                return null;
            }
            if (centerFrac < opts.MinCenterFrac)
            {
                if (log != null) log.WriteLine("  REJECT center");
                return null;
            }

            // 主轴投影长度与覆盖率（断续线覆盖率低于连续线，但不应是稀疏孤点）
            double thetaMean = 0.5 * Math.Atan2(sumS2, sumC2);
            double tmx = Math.Cos(thetaMean), tmy = Math.Sin(thetaMean);
            double minProj = double.MaxValue, maxProj = double.MinValue;
            for (int i = 0; i < count; i++)
            {
                int idx = comp[i];
                if (!active[idx]) continue;
                if ((bestZ[idx] >= 0 ? 1 : -1) != startSign) continue;
                int r = idx / fw;
                int c = idx - r * fw;
                double proj = c * tmx + r * tmy;
                if (proj < minProj) minProj = proj;
                if (proj > maxProj) maxProj = proj;
            }
            double span = Math.Max(1.0, maxProj - minProj + 1.0);
            double coverage = activeCount / (span * Math.Max(1.0, widthMedian));
            if (opts.MinCoverage > 0 && coverage < opts.MinCoverage)
            {
                if (log != null) log.WriteLine("  REJECT coverage=" + coverage.ToString("F2", CultureInfo.InvariantCulture));
                return null;
            }

            // a-contrario 对齐 NFA：沿线的独立点命中数 k 相对背景活跃密度 p0 的二项尾概率，
            // 乘以搜索空间检验数（方向 × 位置 × 极性），控制断续散点随机成线的全局虚警。
            if (opts.NfaEpsilon > 0)
            {
                double p0 = sign > 0 ? bgPos : bgNeg;
                if (p0 < 1e-6) p0 = 1e-6;
                int kEff = Math.Max(1, (int)Math.Round(activeCount / Math.Max(1.0, widthMedian)));
                int nLen = Math.Max(kEff, (int)Math.Round(span));
                double tail = BinomialTail(nLen, kEff, Math.Min(p0, 0.999));
                double nTests = Math.Max(1.0, opts.NfaOrientations * (double)fw * (double)fh * 2.0);
                double nfa = nTests * tail;
                if (nfa > opts.NfaEpsilon)
                {
                    if (log != null) log.WriteLine("  REJECT nfa=" + nfa.ToString("G3", CultureInfo.InvariantCulture));
                    return null;
                }
            }

            PendingRegion pr = new PendingRegion();
            pr.MinRow = minRow; pr.MaxRow = maxRow; pr.MinCol = minCol; pr.MaxCol = maxCol;
            pr.PeakRow = peakIdx / fw; pr.PeakCol = peakIdx % fw;
            pr.Sign = sign;
            pr.ZAccum = zAccum;
            pr.PeakZ = bestZ[peakIdx];
            pr.MeanZ = meanZ;
            pr.PixelCount = activeCount;
            pr.WidthMedian = widthMedian;
            pr.PeakGray = peakGray;
            pr.PeakRatio = peakNoiseRatio;
            pr.CenterFrac = centerFrac;
            pr.ShoulderFrac = shoulderFrac;
            pr.MeanCoh = sumCoh / activeCount;
            return pr;
        }

        private const int LogFactMax = 4096;
        private static readonly double[] LogFactTable = BuildLogFactTable();
        private static double[] BuildLogFactTable()
        {
            double[] t = new double[LogFactMax + 1];
            double s = 0;
            for (int i = 1; i <= LogFactMax; i++) { s += Math.Log(i); t[i] = s; }
            return t;
        }

        /// <summary>二项尾概率 P(Bin(n,p) ≥ k)，动态规划/对数求和稳定计算。</summary>
        private static double BinomialTail(int n, int k, double p)
        {
            if (k <= 0) return 1.0;
            if (k > n) return 0.0;
            if (p <= 1e-12) return 0.0;
            if (p >= 1.0 - 1e-12) return 1.0;
            if (n > LogFactMax) n = LogFactMax;
            if (k > n) k = n;
            double lp = Math.Log(p), lq = Math.Log(1.0 - p);
            double maxLog = double.NegativeInfinity, sum = 0.0;
            for (int j = k; j <= n; j++)
            {
                double lt = LogFactTable[n] - LogFactTable[j] - LogFactTable[n - j]
                    + j * lp + (n - j) * lq;
                if (lt > maxLog)
                {
                    sum = sum * Math.Exp(maxLog - lt) + 1.0;
                    maxLog = lt;
                }
                else
                {
                    sum += Math.Exp(lt - maxLog);
                }
            }
            if (double.IsNegativeInfinity(maxLog)) return 0.0;
            double logTail = maxLog + Math.Log(sum);
            if (logTail < -745.0) return 0.0;
            return Math.Exp(logTail);
        }

        /// <summary>沿法向双线性采样残差剖面：测量 FWHM、两侧肩部差；返回中心残差。</summary>
        private static bool MeasureProfile(float[] residual, bool[] valid, int fw, int fh,
            int row, int col, double nx, double ny, float sign,
            out double centerRes, out double shoulderDiff, out double fwhm, out double profilePeak)
        {
            centerRes = 0; shoulderDiff = 0; fwhm = 0; profilePeak = 0;
            const double step = 0.5;
            const int radiusSteps = 12; // ±6 工作像素
            const int len = radiusSteps * 2 + 1;
            double[] prof = new double[len];
            for (int i = 0; i < len; i++)
            {
                double t = (i - radiusSteps) * step;
                if (!SampleBilinear(residual, valid, fw, fh, col + nx * t, row + ny * t, out prof[i]))
                    return false;
            }
            int center = radiusSteps;
            // 基线：两端各 4 个样本的中位数
            double[] ends = new double[8];
            for (int i = 0; i < 4; i++) { ends[i] = prof[i]; ends[4 + i] = prof[len - 1 - i]; }
            Array.Sort(ends);
            double baseVal = 0.5 * (ends[3] + ends[4]);
            double centerVal = prof[center];
            centerRes = centerVal;
            double peak = 0;
            int peakIdx = center;
            for (int i = center - 4; i <= center + 4; i++)
            {
                double v = sign * (prof[i] - baseVal);
                if (v > peak) { peak = v; peakIdx = i; }
            }
            if (peak <= 0) return false;
            double half = peak * 0.5;
            // 左右半高交点（线性插值）
            int li = peakIdx;
            while (li > 0 && sign * (prof[li] - baseVal) >= half) li--;
            int ri = peakIdx;
            while (ri < len - 1 && sign * (prof[ri] - baseVal) >= half) ri++;
            if (li <= 0 && sign * (prof[0] - baseVal) >= half) return false;
            if (ri >= len - 1 && sign * (prof[len - 1] - baseVal) >= half) return false;
            double vl = sign * (prof[li] - baseVal);
            double vlNext = sign * (prof[Math.Min(li + 1, len - 1)] - baseVal);
            double tl = (li + step * (half - vl) / Math.Max(vlNext - vl, 1e-9)) * step - radiusSteps * step;
            if (li == peakIdx) tl = (peakIdx - radiusSteps) * step;
            double vr = sign * (prof[ri] - baseVal);
            double vrPrev = sign * (prof[Math.Max(ri - 1, 0)] - baseVal);
            double tr = (ri - 1 + (vrPrev - half) / Math.Max(vrPrev - vr, 1e-9)) * step - radiusSteps * step;
            if (ri == peakIdx) tr = (peakIdx - radiusSteps) * step;
            fwhm = Math.Max(0, tr - tl);
            // 两侧肩部差（相对剖面峰 ±2 工作像素，容忍亚像素中心偏差）
            int sh = (int)Math.Round(2.0 / step);
            int leftIdx = Math.Max(0, peakIdx - sh);
            int rightIdx = Math.Min(len - 1, peakIdx + sh);
            double peakVal = prof[peakIdx];
            double diffL = sign * (peakVal - prof[leftIdx]);
            double diffR = sign * (peakVal - prof[rightIdx]);
            shoulderDiff = Math.Min(diffL, diffR);
            profilePeak = sign * (peakVal - baseVal);
            return true;
        }

        private static bool SampleBilinear(float[] img, bool[] valid, int w, int h, double x, double y, out double value)
        {
            value = 0;
            if (x < 0 || y < 0 || x > w - 1 || y > h - 1) return false;
            int x0 = (int)Math.Floor(x);
            int y0 = (int)Math.Floor(y);
            int x1 = Math.Min(x0 + 1, w - 1);
            int y1 = Math.Min(y0 + 1, h - 1);
            if (x0 < 0 || y0 < 0 || x0 >= w || y0 >= h) return false;
            int i00 = y0 * w + x0, i10 = y0 * w + x1, i01 = y1 * w + x0, i11 = y1 * w + x1;
            if (!valid[i00] || !valid[i10] || !valid[i01] || !valid[i11]) return false;
            double fx = x - x0, fy = y - y0;
            double a = img[i00] * (1 - fx) + img[i10] * fx;
            double b = img[i01] * (1 - fx) + img[i11] * fx;
            value = a * (1 - fy) + b * fy;
            return true;
        }

        private static void MapWorkBox(int minRow, int maxRow, int minCol, int maxCol,
            int fw, int fh, int srcW, int srcH, int originRow, int originCol,
            out int row1, out int col1, out int row2, out int col2)
        {
            int lr1 = (int)((long)minRow * srcH / fh);
            int lr2 = (int)((long)(maxRow + 1) * srcH / fh) - 1;
            if (lr2 < lr1) lr2 = lr1;
            if (lr2 >= srcH) lr2 = srcH - 1;
            int lc1 = (int)((long)minCol * srcW / fw);
            int lc2 = (int)((long)(maxCol + 1) * srcW / fw) - 1;
            if (lc2 < lc1) lc2 = lc1;
            if (lc2 >= srcW) lc2 = srcW - 1;
            row1 = originRow + lr1;
            row2 = originRow + lr2;
            col1 = originCol + lc1;
            col2 = originCol + lc2;
        }

        private static Kernel BuildKernel(double sigma)
        {
            int radius = (int)(4.0 * sigma + 0.5);
            int len = 2 * radius + 1;
            float[] g = new float[len];
            float[] d1 = new float[len];
            float[] d2 = new float[len];
            double inv = 1.0 / (2.0 * sigma * sigma);
            double sum = 0;
            for (int i = -radius; i <= radius; i++)
            {
                double v = Math.Exp(-(double)(i * i) * inv);
                g[i + radius] = (float)v;
                sum += v;
            }
            double invSum = 1.0 / sum;
            double s2 = sigma * sigma;
            double s4 = s2 * s2;
            double normG = 0, normD2 = 0;
            for (int i = -radius; i <= radius; i++)
            {
                double gv = g[i + radius] * invSum;
                g[i + radius] = (float)gv;
                double v1 = -(double)i / s2 * gv;
                double v2 = (((double)i * i) / s4 - 1.0 / s2) * gv;
                d1[i + radius] = (float)v1;
                d2[i + radius] = (float)v2;
                normG += gv * gv;
                normD2 += v2 * v2;
            }
            Kernel k = new Kernel();
            k.G = g;
            k.D1 = d1;
            k.D2 = d2;
            k.Radius = radius;
            k.NormG = Math.Sqrt(normG);
            k.NormD2 = Math.Sqrt(normD2);
            k.GainD2 = sigma * sigma * k.NormD2 * k.NormG;
            return k;
        }

        private static void ConvolveX(float[] src, float[] dst, int w, int h, float[] kernel, int radius)
        {
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    double sum = 0;
                    for (int k = -radius; k <= radius; k++)
                        sum += kernel[k + radius] * src[off + Mirror(x + k, w)];
                    dst[off + x] = (float)sum;
                }
            }
        }

        private static void ConvolveY(float[] src, float[] dst, int w, int h, float[] kernel, int radius)
        {
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    double sum = 0;
                    for (int k = -radius; k <= radius; k++)
                        sum += kernel[k + radius] * src[Mirror(y + k, h) * w + x];
                    dst[off + x] = (float)sum;
                }
            }
        }

        private static int Mirror(int i, int n)
        {
            if (n <= 1) return 0;
            while (i < 0 || i >= n)
            {
                if (i < 0) i = -i;
                if (i >= n) i = 2 * n - 2 - i;
            }
            return i;
        }
    }

    internal static partial class Program
    {
        private static bool LineProtoOnlyMatch(EvalOptions opt, string group, string name)
        {
            if (string.IsNullOrEmpty(opt.Only)) return true;
            string[] parts = opt.Only.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string token = parts[i].Trim();
                if (token.Length == 0) continue;
                if (group.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static bool LineProtoOverlaps(LineProtoCandidate c, GtBox gt)
        {
            return !(c.Col2 < gt.Col1 - MatchTolerancePx
                || c.Col1 > gt.Col2 + MatchTolerancePx
                || c.Row2 < gt.Row1 - MatchTolerancePx
                || c.Row1 > gt.Row2 + MatchTolerancePx);
        }

        private static LineProtoOptions BuildLineProtoOptions(EvalOptions opt)
        {
            LineProtoOptions p = new LineProtoOptions();
            p.ZLow = opt.LineZLow;
            p.ZGate = opt.LineZGate;
            p.MaxWidthWork = opt.LineMaxWidthWork;
            p.MinLengthPx = opt.LineMinLenWork;
            p.MinCoherence = opt.LineMinCoherence;
            p.GapMaxWork = opt.LineGapMaxWork;
            p.MinCoverage = opt.LineMinCoverage;
            p.NfaEpsilon = opt.LineNfaEpsilon;
            p.MinPeakNoiseRatio = opt.LineMinPeakNoiseRatio;
            p.MinPeakGray = opt.LineMinPeakGray;
            return p;
        }

        private static int RunOrientedLinePrototype(EvalOptions opt)
        {
            LineProtoOptions protoOpt = BuildLineProtoOptions(opt);
            if (!string.IsNullOrEmpty(opt.Only)) protoOpt.Log = Console.Out;
            string outDir = opt.OutDir;
            Directory.CreateDirectory(outDir);
            List<LineProtoRow> rows = new List<LineProtoRow>();
            List<string> regionLines = new List<string>();
            regionLines.Add("group,file,id,minCol,maxCol,minRow,maxRow,peakCol,peakRow,bright,zAccum,peakZ,meanZ,score,pixels,widthWork,peakGray,peakRatio,centerFrac,shoulderFrac,meanCoh,matchedGt");
            int okTotal = 0, okFp = 0, defectTotal = 0, defectDetected = 0, gtTotal = 0, gtHit = 0;
            int okGroups = 0, defectGroups = 0;
            Stopwatch totalWatch = Stopwatch.StartNew();
            double algoSum = 0;
            string root = opt.Root;
            List<string[]> groups = new List<string[]>();
            groups.Add(new[] { "OK", "OK" });
            string[] defectFolders = { "其他缺陷", "特征较难提取的弱暗斑或弱亮斑", "弱暗斑或弱亮斑缺陷", "边缘缺陷" };
            for (int i = 0; i < defectFolders.Length; i++) groups.Add(new[] { defectFolders[i], "缺陷" });
            foreach (string[] g in groups)
            {
                string group = g[0];
                string actual = g[1];
                string dir = Path.Combine(root, group);
                if (!Directory.Exists(dir))
                {
                    if (group == "OK")
                    {
                        string alt = Path.Combine(root, "正常图");
                        if (!Directory.Exists(alt)) continue;
                        dir = alt;
                    }
                    else continue;
                }
                string origDir = dir;
                string annDir = null;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string sn = Path.GetFileName(sub);
                    if (sn.IndexOf("人为", StringComparison.Ordinal) >= 0) annDir = sub;
                    else if (sn.IndexOf("原图", StringComparison.Ordinal) >= 0) origDir = sub;
                }
                int groupCount = 0;
                string[] files = SortedFiles(origDir);
                for (int fi = 0; fi < files.Length; fi++)
                {
                    string file = files[fi];
                    if (!IsImageFile(file)) continue;
                    string name = Path.GetFileName(file);
                    if (!LineProtoOnlyMatch(opt, group, name)) continue;
                    if (opt.MaxImages > 0 && rows.Count >= opt.MaxImages) break;
                    List<GtBox> boxes = new List<GtBox>();
                    if (annDir != null)
                    {
                        string annPath = Path.Combine(annDir, name);
                        if (File.Exists(annPath)) boxes = ExtractRedBoxes(annPath);
                    }
                    int gw, gh;
                    byte[] gray = LoadGray(file, out gw, out gh);
                    int roiX0, roiX1;
                    if (!DetectGrayStrip(gray, gw, gh, out roiX0, out roiX1))
                    {
                        roiX0 = Math.Min(728, gw - 1);
                        roiX1 = Math.Min(2815, gw - 1);
                    }
                    if (roiX0 < 0) roiX0 = 0;
                    if (roiX1 >= gw) roiX1 = gw - 1;
                    if (roiX1 <= roiX0) { roiX0 = 0; roiX1 = gw - 1; }
                    TryApplyRoiOverride(opt, gw, gh, ref roiX0, ref roiX1);
                    int roiW = roiX1 - roiX0 + 1;
                    byte[] crop = new byte[roiW * gh];
                    for (int y = 0; y < gh; y++)
                        Buffer.BlockCopy(gray, y * gw + roiX0, crop, y * roiW, roiW);
                    GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = roiX0, Width = roiW, Height = gh, GrayBytes = crop };
                    double weakPeak = GrayHillDetectionParams.NormalizeWeakSpotPeakThreshold(
                        opt.WeakSpotPeakThreshold, GrayHillDetectionParams.DefaultWeakSpotPeakThreshold);
                    GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, opt.MaxGrid,
                        CancellationToken.None, GrayFeatureEnhancer.DefaultContrast, opt.Brightness, true, false,
                        opt.UseNoiseBrightness, opt.NoiseRef, opt.NoiseBand,
                        weakSpotPeakThreshold: weakPeak);
                    if (data == null || data.SourceWorkGray == null || data.FeatureValid == null)
                        continue;
                    int fw = data.FeatureWidth;
                    int fh = data.FeatureHeight;
                    double resolvedBrightness = data.RoiBrightnessGray > 0
                        ? data.RoiBrightnessGray
                        : (opt.Brightness > 0 ? GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(opt.Brightness) : GrayAnomalyEnhancer.DefaultRoiBrightnessGray);
                    protoOpt.BrightnessGray = resolvedBrightness;
                    Stopwatch sw = Stopwatch.StartNew();
                    List<LineProtoCandidate> cands = OrientedLinePrototype.Analyze(
                        data.SourceWorkGray, data.FeatureValid, fw, fh,
                        data.SourceWidth, data.SourceHeight, data.SourceRow0, data.SourceCol0, protoOpt);
                    sw.Stop();
                    algoSum += sw.Elapsed.TotalMilliseconds;

                    bool[] gtHitArr = new bool[boxes.Count];
                    int hitCount = 0;
                    double maxAbsZ = 0;
                    for (int ci = 0; ci < cands.Count; ci++)
                    {
                        LineProtoCandidate c = cands[ci];
                        if (Math.Abs(c.ZAccum) > maxAbsZ) maxAbsZ = Math.Abs(c.ZAccum);
                        bool matched = false;
                        for (int bi = 0; bi < boxes.Count; bi++)
                        {
                            if (!LineProtoOverlaps(c, boxes[bi])) continue;
                            matched = true;
                            if (!gtHitArr[bi]) { gtHitArr[bi] = true; hitCount++; }
                        }
                        regionLines.Add(string.Format(CultureInfo.InvariantCulture,
                            "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10:F3},{11:F3},{12:F3},{13:F4},{14},{15:F2},{16:F2},{17:F2},{18:F2},{19:F2},{20:F2},{21}",
                            group, name, c.Id, c.Col1, c.Col2, c.Row1, c.Row2, c.PeakCol, c.PeakRow,
                            c.IsLight ? 1 : 0, c.ZAccum, c.PeakZ, c.MeanZ, c.Score, c.PixelCount,
                            c.WidthWork, c.PeakGray, c.PeakRatio, c.CenterFrac, c.ShoulderFrac, c.MeanCoherence, matched ? 1 : 0));
                    }
                    int boxesCount = boxes.Count;
                    if (actual == "OK")
                    {
                        okTotal++;
                        if (cands.Count > 0) okFp++;
                    }
                    else
                    {
                        defectTotal++;
                        if (cands.Count > 0) defectDetected++;
                        gtTotal += boxesCount;
                        gtHit += hitCount;
                    }
                    rows.Add(new LineProtoRow
                    {
                        Group = group, File = name, Actual = actual,
                        RoiCol0 = roiX0, RoiCol1 = roiX1, Width = gw, Height = gh,
                        CandidateCount = cands.Count, MaxAbsZ = maxAbsZ,
                        GtCount = boxesCount, GtHit = hitCount,
                        AlgoMs = sw.Elapsed.TotalMilliseconds,
                        Note = MakeLineProtoNote(name, cands, boxesCount, hitCount, actual)
                    });
                    groupCount++;
                    if (actual == "OK") { if (groupCount > 0) okGroups++; }
                    else defectGroups++;
                }
            }
            totalWatch.Stop();
            // 输出 CSV 与汇总
            StringBuilder imageCsv = new StringBuilder();
            imageCsv.AppendLine("group,file,actual,roiCol0,roiCol1,width,height,candidates,maxAbsZAccum,gtBoxes,gtHit,algoMs,note");
            foreach (LineProtoRow r in rows)
            {
                imageCsv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0},{1},{2},{3},{4},{5},{6},{7},{8:F3},{9},{10},{11:F2},{12}",
                    r.Group, r.File, r.Actual, r.RoiCol0, r.RoiCol1, r.Width, r.Height,
                    r.CandidateCount, r.MaxAbsZ, r.GtCount, r.GtHit, r.AlgoMs, r.Note));
            }
            File.WriteAllText(Path.Combine(outDir, "line_prototype_images.csv"), imageCsv.ToString(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "line_prototype_regions.csv"), string.Join("\n", regionLines) + "\n", new UTF8Encoding(false));
            StringBuilder md = new StringBuilder();
            md.AppendLine("# 统一方向无关长线证据层离线原型汇总");
            md.AppendLine();
            md.AppendLine("- 测试根目录: " + root);
            md.AppendLine("- 图像数: " + rows.Count + "（OK " + okTotal + "，缺陷 " + defectTotal + "）");
            md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 参数: ZLow={0:F2} ZGate={1:F2} MaxWidthWork={2:F2} MinLengthPx={3}",
                protoOpt.ZLow, protoOpt.ZGate, protoOpt.MaxWidthWork, protoOpt.MinLengthPx));
            md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "- 原型耗时: 平均={0:F2} ms/图，总计={1:F2} s",
                rows.Count > 0 ? algoSum / rows.Count : 0, totalWatch.Elapsed.TotalSeconds));
            md.AppendLine();
            md.AppendLine("## 总览");
            md.AppendLine();
            md.AppendLine("| 项目 | 数值 |");
            md.AppendLine("|---|---|");
            md.AppendLine("| OK 图误报（候选>0） | " + okFp + " / " + okTotal + " |");
            md.AppendLine("| 缺陷图检出（候选>0） | " + defectDetected + " / " + defectTotal + " |");
            md.AppendLine("| GT 标注框命中（原型候选） | " + gtHit + " / " + gtTotal + " |");
            md.AppendLine();
            md.AppendLine("## 逐图明细（重点目标/误报）");
            md.AppendLine();
            md.AppendLine("| 分组 | 文件 | 实际 | 候选数 | max|zAccum| | GT 命中 | 备注 |");
            md.AppendLine("|---|---|---|---:|---:|---|---|");
            foreach (LineProtoRow r in rows)
            {
                if (r.Actual == "OK" && r.CandidateCount == 0) continue;
                if (r.Actual != "OK" && r.GtHit == r.GtCount && r.CandidateCount > 0) continue;
                md.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3} | {4:F2} | {5}/{6} | {7} |",
                    r.Group, r.File, r.Actual, r.CandidateCount, r.MaxAbsZ, r.GtHit, r.GtCount, r.Note));
            }
            File.WriteAllText(Path.Combine(outDir, "line_prototype_summary.md"), md.ToString(), new UTF8Encoding(false));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "LINE-PROTO: images={0} OK_FP={1}/{2} defect_detected={3}/{4} GT_hit={5}/{6} avgAlgoMs={7:F2} totalSec={8:F2}",
                rows.Count, okFp, okTotal, defectDetected, defectTotal, gtHit, gtTotal,
                rows.Count > 0 ? algoSum / rows.Count : 0, totalWatch.Elapsed.TotalSeconds));
            Console.WriteLine("LINE-PROTO 输出: " + Path.Combine(outDir, "line_prototype_summary.md"));
            return 0;
        }

        private sealed class LineProtoRow
        {
            public string Group;
            public string File;
            public string Actual;
            public int RoiCol0;
            public int RoiCol1;
            public int Width;
            public int Height;
            public int CandidateCount;
            public double MaxAbsZ;
            public int GtCount;
            public int GtHit;
            public double AlgoMs;
            public string Note;
        }

        private static string MakeLineProtoNote(string name, List<LineProtoCandidate> cands,
            int gtCount, int hitCount, string actual)
        {
            string target = "";
            if (name.IndexOf("亮痕-15-07-20-535", StringComparison.Ordinal) >= 0) target = "目标亮痕 ";
            else if (name.IndexOf("边缘漏箔-10-12-40-758", StringComparison.Ordinal) >= 0) target = "目标漏箔 ";
            if (actual == "OK")
                return target + (cands.Count > 0 ? "OK图候选" + cands.Count + "个" : "OK无候选");
            if (cands.Count == 0) return target + "漏判";
            return target + "GT " + hitCount + "/" + gtCount + (hitCount == gtCount ? " 全部命中" : " 部分命中");
        }

        /// <summary>多角度弱线合成自检：验证竖/横/斜线共用同一套方向无关判据。</summary>
        private static int RunOrientedLineSelfCheck(EvalOptions opt)
        {
            LineProtoOptions protoOpt = BuildLineProtoOptions(opt);
            protoOpt.ZLow = opt.LineZLow;
            protoOpt.ZGate = opt.LineZGate;
            protoOpt.MaxWidthWork = opt.LineMaxWidthWork;
            protoOpt.MinLengthPx = opt.LineMinLenWork;
            if (opt.Only == "line-debug") protoOpt.Log = Console.Out;
            int w = 640, h = 480;
            int failures = 0;
            Console.WriteLine("LINE-SELF-CHECK 参数: ZLow=" + protoOpt.ZLow.ToString("F2", CultureInfo.InvariantCulture)
                + " ZGate=" + protoOpt.ZGate.ToString("F2", CultureInfo.InvariantCulture)
                + " MaxWidthWork=" + protoOpt.MaxWidthWork.ToString("F2", CultureInfo.InvariantCulture));
            for (int deg = 0; deg < 180; deg += 15)
            {
                foreach (int sign in new[] { 1, -1 })
                {
                    byte[] img = MakeLineProtoCanvas(w, h);
                    double delta = sign > 0 ? 10.0 : -5.0;
                    DrawLineProto(img, w, h, w * 0.5, h * 0.5, deg, 360, 1.0, delta, 0, 0);
                    GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img };
                    GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128,
                        CancellationToken.None, GrayFeatureEnhancer.DefaultContrast,
                        GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
                    protoOpt.BrightnessGray = data != null && data.RoiBrightnessGray > 0
                        ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                    List<LineProtoCandidate> cands = data == null ? new List<LineProtoCandidate>()
                        : OrientedLinePrototype.Analyze(data.SourceWorkGray, data.FeatureValid,
                            data.FeatureWidth, data.FeatureHeight, data.SourceWidth, data.SourceHeight,
                            data.SourceRow0, data.SourceCol0, protoOpt);
                    bool hit = false;
                    foreach (LineProtoCandidate c in cands)
                    {
                        if (c.IsLight == (sign > 0)) { hit = true; break; }
                    }
                    if (!hit) failures++;
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "  angle={0,3} sign={1,2} candidates={2} {3}",
                        deg, sign, cands.Count, hit ? "PASS" : "FAIL"));
                }
            }
            if (protoOpt.GapMaxWork > 0)
            {
                Console.WriteLine("LINE-SELF-CHECK dashed 参数: GapMaxWork=" + protoOpt.GapMaxWork
                    + " NfaEpsilon=" + opt.LineNfaEpsilon.ToString("F2", CultureInfo.InvariantCulture)
                    + " MinCoverage=" + protoOpt.MinCoverage.ToString("F2", CultureInfo.InvariantCulture));
                for (int deg = 0; deg < 180; deg += 15)
                {
                    foreach (int sign in new[] { 1, -1 })
                    {
                        byte[] img = MakeLineProtoCanvas(w, h);
                        double delta = sign > 0 ? 8.0 : -4.0;
                        // 断续弱线：亮/暗两极性，线段 30 源像素 + 缺口 16 源像素（工作尺度约 10 像素缺口）
                        DrawLineProto(img, w, h, w * 0.5, h * 0.5, deg, 360, 1.0, delta, 30, 16);
                        GrayRoiSource source = new GrayRoiSource { Row0 = 0, Col0 = 0, Width = w, Height = h, GrayBytes = img };
                        GraySurfaceData data = GraySurfaceNormalizer.Build(source, null, 128,
                            CancellationToken.None, GrayFeatureEnhancer.DefaultContrast,
                            GrayAnomalyEnhancer.DefaultRoiBrightnessGray, false, false);
                        protoOpt.BrightnessGray = data != null && data.RoiBrightnessGray > 0
                            ? data.RoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray;
                        List<LineProtoCandidate> cands = data == null ? new List<LineProtoCandidate>()
                            : OrientedLinePrototype.Analyze(data.SourceWorkGray, data.FeatureValid,
                                data.FeatureWidth, data.FeatureHeight, data.SourceWidth, data.SourceHeight,
                                data.SourceRow0, data.SourceCol0, protoOpt);
                        bool hit = false;
                        foreach (LineProtoCandidate c in cands)
                        {
                            if (c.IsLight == (sign > 0)) { hit = true; break; }
                        }
                        if (!hit) failures++;
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "  dashed angle={0,3} sign={1,2} candidates={2} {3}",
                            deg, sign, cands.Count, hit ? "PASS" : "FAIL"));
                    }
                }
            }
            Console.WriteLine("LINE-SELF-CHECK failures=" + failures);
            return failures == 0 ? 0 : 1;
        }

        private static byte[] MakeLineProtoCanvas(int w, int h)
        {
            byte[] img = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    long hsh = (long)(x * 73856093) ^ (long)(y * 19349663);
                    hsh = (hsh * 6364136223846793005L + 1442695040888963407L) >> 33;
                    double noise = ((hsh & 1023) / 1023.0 - 0.5) * 6.0;
                    img[y * w + x] = ToByte(73.0 + noise);
                }
            }
            return img;
        }

        private static void DrawLineProto(byte[] img, int w, int h, double cx, double cy, double deg, double length,
            double halfWidth, double delta, double dashLen, double gapLen)
        {
            double rad = deg * Math.PI / 180.0;
            double tx = Math.Cos(rad), ty = Math.Sin(rad);
            double nx = -ty, ny = tx;
            double half = length * 0.5;
            int minX = Math.Max(0, (int)Math.Floor(cx - half * Math.Abs(tx) - halfWidth * Math.Abs(nx) - 1));
            int maxX = Math.Min(w - 1, (int)Math.Ceiling(cx + half * Math.Abs(tx) + halfWidth * Math.Abs(nx) + 1));
            int minY = Math.Max(0, (int)Math.Floor(cy - half * Math.Abs(ty) - halfWidth * Math.Abs(ny) - 1));
            int maxY = Math.Min(h - 1, (int)Math.Ceiling(cy + half * Math.Abs(ty) + halfWidth * Math.Abs(ny) + 1));
            double period = dashLen + gapLen;
            double sigma = Math.Max(0.5, halfWidth * 0.85);
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    double dx = x - cx, dy = y - cy;
                    double along = dx * tx + dy * ty;
                    double perp = dx * nx + dy * ny;
                    if (Math.Abs(perp) > halfWidth * 2.5 || Math.Abs(along) > half) continue;
                    if (period > 1e-9)
                    {
                        double m = ((along + half) % period + period) % period;
                        if (m > dashLen) continue;
                    }
                    double wgt = Math.Exp(-0.5 * (perp / sigma) * (perp / sigma));
                    double cur = img[y * w + x] + delta * wgt;
                    if (cur < 0) cur = 0; else if (cur > 255) cur = 255;
                    img[y * w + x] = (byte)Math.Round(cur);
                }
            }
        }
    }
}
