using System;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>边界明显亮暗结构的工作尺度行游程。</summary>
    internal struct GrayBoundaryRun
    {
        public int Row;
        public int Col1;
        public int Col2;
    }

    /// <summary>逐帧边界明显亮暗结构区域（统一亮/暗极性，不区分黑带/白缺口专名）。</summary>
    internal sealed class GrayBoundaryRegion
    {
        public GrayBoundaryRun[] Runs = new GrayBoundaryRun[0];
        public int MinRow;
        public int MaxRow;
        public int MinCol;
        public int MaxCol;
        public int Area;
        public int PeakRow;
        public int PeakCol;
        public bool IsLight;
        public double PeakSignedContrast;
        public double PeakContrastGray;
        public double MeanSignedContrast;
        public double MeanContrastGray;
        public double BackgroundGray;
        public bool TouchesRoiEdge;
        public bool IsFullHeight;
        public bool IsFullWidth;
    }

    /// <summary>逐帧有效域与边界结构证据：BoundaryMask 0=正常 1=暗边界结构 2=亮边界结构；FaceValid 为面部有效像素。</summary>
    internal sealed class GrayBoundaryEvidence
    {
        public int Width;
        public int Height;
        public bool HasStats;
        public float RoiGrayP5;
        public float RoiGrayP25;
        public float RoiGrayP50;
        public float RoiGrayP75;
        public float RoiGrayP95;
        public byte[] BoundaryMask;
        public bool[] FaceValid;
        public System.Collections.Generic.List<GrayBoundaryRegion> Regions = new System.Collections.Generic.List<GrayBoundaryRegion>();
    }

    /// <summary>
    /// 工作尺度逐帧有效域与边界明显亮暗结构分析（托管参考实现）：
    /// 分块稳健中值背景（剔除离群块后双线性插值）→ 相对背景偏差滞后连通域 → 接触 ROI 边界且满足
    /// 通用区域属性的亮/暗结构；不按黑带/白缺口专名区分，每帧重新计算以适应横向漂移。
    /// 输出边界掩膜（用于面部有效域剔除）与候选证据（供精修阶段统一生成候选）。
    /// </summary>
    internal static class GrayBoundaryDomainAnalyzer
    {
        public const int BlockSize = 24;
        public const double BlockOutlierGrayDiff = 10.0;
        public const double HighContrastGray = 2.5;
        public const double LowContrastGray = 1.25;
        public const double HighNoiseMultiple = 4.0;
        public const double LowNoiseMultiple = 2.0;
        public const int MinRegionAreaWork = 4;
        public const double MinCandidatePeakContrastGray = 6.0;
        /// <summary>边界结构进入掩膜/候选的强对比度下限（灰度，按亮度缩放）；抑制 ROI 边缘照明滚降的弱碎片。</summary>
        public const double StrongBoundaryMinPeakContrastGray = 4.0;
        public const double MinCandidateMeanContrastGray = 6.0;
        private const double BandExtentRatio = 0.9;

        private static readonly int[] NeighborDr = { -1, -1, -1, 0, 0, 1, 1, 1 };
        private static readonly int[] NeighborDc = { -1, 0, 1, -1, 1, -1, 0, 1 };

        public static GrayBoundaryEvidence Analyze(float[] work, bool[] rawValid, int w, int h,
            double brightnessScale, out byte[] boundaryMask, out bool[] faceValid)
        {
            boundaryMask = new byte[Math.Max(0, w * h)];
            faceValid = new bool[Math.Max(0, w * h)];
            GrayBoundaryEvidence evidence = new GrayBoundaryEvidence
            {
                Width = w,
                Height = h,
                BoundaryMask = boundaryMask,
                FaceValid = faceValid
            };
            int n = w * h;
            if (work == null || rawValid == null || w <= 0 || h <= 0 || work.Length < n || rawValid.Length < n)
            {
                if (n > 0 && rawValid != null)
                {
                    for (int i = 0; i < n; i++) faceValid[i] = rawValid[i];
                }
                return evidence;
            }
            if (double.IsNaN(brightnessScale) || double.IsInfinity(brightnessScale) || brightnessScale <= 0)
                brightnessScale = 1.0;

            float[] background;
            float[] dev;
            PopulateBackgroundAndStats(work, rawValid, w, h, brightnessScale, evidence,
                out background, out dev);

            // 工作尺度噪声估计（4 邻域高通绝对偏差均值 × 1.2533）
            double sumHp = 0;
            int hpCount = 0;
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = off + x;
                    if (!rawValid[idx]) continue;
                    double sum = 0;
                    int cnt = 0;
                    if (x > 0 && rawValid[idx - 1]) { sum += work[idx - 1]; cnt++; }
                    if (x + 1 < w && rawValid[idx + 1]) { sum += work[idx + 1]; cnt++; }
                    if (y > 0 && rawValid[idx - w]) { sum += work[idx - w]; cnt++; }
                    if (y + 1 < h && rawValid[idx + w]) { sum += work[idx + w]; cnt++; }
                    if (cnt < 2) continue;
                    sumHp += Math.Abs(work[idx] - sum / cnt);
                    hpCount++;
                }
            }
            double meanAbs = hpCount > 0 ? sumHp / hpCount : 0.0;
            double sigmaNoise = Math.Max(0.05, meanAbs * 1.2533141373155);
            double hiThresh = Math.Max(HighContrastGray * brightnessScale, HighNoiseMultiple * sigmaNoise);
            double loThresh = Math.Max(LowContrastGray * brightnessScale, LowNoiseMultiple * sigmaNoise);

            sbyte[] lowPol = new sbyte[n];
            bool[] seed = new bool[n];
            int seedCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (!rawValid[i]) continue;
                double d = dev[i];
                if (d >= loThresh)
                {
                    lowPol[i] = 1;
                    if (d >= hiThresh) { seed[i] = true; seedCount++; }
                }
                else if (d <= -loThresh)
                {
                    lowPol[i] = -1;
                    if (d <= -hiThresh) { seed[i] = true; seedCount++; }
                }
            }
            if (seedCount > 0)
            {
                bool[] visited = new bool[n];
                int[] stack = new int[n];
                List<int> comp = new List<int>(256);
                for (int start = 0; start < n; start++)
                {
                    if (visited[start] || lowPol[start] == 0) continue;
                    sbyte pol = lowPol[start];
                    comp.Clear();
                    int head = 0, tail = 0;
                    stack[tail++] = start;
                    visited[start] = true;
                    bool hasSeed = false;
                    bool seedTouchesBorder = false;
                    double compPeakAbs = 0;
                    while (head < tail)
                    {
                        int cur = stack[head++];
                        comp.Add(cur);
                        int r = cur / w;
                        int c = cur - r * w;
                        double cdev = Math.Abs(dev[cur]);
                        if (cdev > compPeakAbs) compPeakAbs = cdev;
                        if (seed[cur])
                        {
                            hasSeed = true;
                            int edgeDist = Math.Min(Math.Min(r, h - 1 - r), Math.Min(c, w - 1 - c));
                            if (edgeDist <= 1) seedTouchesBorder = true;
                        }
                        for (int k = 0; k < 8; k++)
                        {
                            int nr = r + NeighborDr[k];
                            int nc = c + NeighborDc[k];
                            if (nr < 0 || nr >= h || nc < 0 || nc >= w) continue;
                            int ni = nr * w + nc;
                            if (visited[ni] || lowPol[ni] != pol) continue;
                            visited[ni] = true;
                            stack[tail++] = ni;
                        }
                    }
                    // 仅当高门限种子本身接触/贴边（≤1 工作像素）才归边界通道，避免内部真实缺陷经弱晕带连到边界被误认领
                    if (!hasSeed || !seedTouchesBorder || comp.Count < MinRegionAreaWork) continue;
                    byte code = pol > 0 ? (byte)2 : (byte)1;
                    for (int i = 0; i < comp.Count; i++) boundaryMask[comp[i]] = code;
                }
            }
            for (int i = 0; i < n; i++) faceValid[i] = rawValid[i] && boundaryMask[i] == 0;
            BuildEvidenceRegions(work, background, dev, boundaryMask, w, h, brightnessScale, evidence);
            return evidence;
        }

        /// <summary>原生 v3 路径：由原生边界掩膜与面部有效掩膜重建区域证据（不重新分割）。</summary>
        public static GrayBoundaryEvidence BuildEvidenceFromMask(float[] work, byte[] boundaryMask, bool[] faceValid,
            int w, int h, double brightnessScale)
        {
            GrayBoundaryEvidence evidence = new GrayBoundaryEvidence
            {
                Width = w,
                Height = h,
                BoundaryMask = boundaryMask,
                FaceValid = faceValid
            };
            int n = w * h;
            if (work == null || boundaryMask == null || w <= 0 || h <= 0 || work.Length < n || boundaryMask.Length < n)
                return evidence;
            if (double.IsNaN(brightnessScale) || double.IsInfinity(brightnessScale) || brightnessScale <= 0)
                brightnessScale = 1.0;
            bool[] valid = new bool[n];
            for (int i = 0; i < n; i++)
                valid[i] = faceValid != null && i < faceValid.Length && faceValid[i] ? true : boundaryMask[i] != 0;
            float[] background;
            float[] dev;
            PopulateBackgroundAndStats(work, valid, w, h, brightnessScale, evidence,
                out background, out dev);
            BuildEvidenceRegions(work, background, dev, boundaryMask, w, h, brightnessScale, evidence);
            return evidence;
        }

        private static void PopulateBackgroundAndStats(float[] work, bool[] valid, int w, int h,
            double brightnessScale, GrayBoundaryEvidence evidence, out float[] background, out float[] dev)
        {
            int n = w * h;
            background = new float[n];
            dev = new float[n];
            int[] globalHist = new int[256];
            int validCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (!valid[i]) continue;
                float v = work[i];
                if (float.IsNaN(v) || float.IsInfinity(v)) continue;
                globalHist[ToBin(v)]++;
                validCount++;
            }
            if (validCount == 0)
            {
                evidence.HasStats = false;
                return;
            }
            evidence.HasStats = true;
            evidence.RoiGrayP5 = HistPercentile(globalHist, 0.05);
            evidence.RoiGrayP25 = HistPercentile(globalHist, 0.25);
            evidence.RoiGrayP50 = HistPercentile(globalHist, 0.50);
            evidence.RoiGrayP75 = HistPercentile(globalHist, 0.75);
            evidence.RoiGrayP95 = HistPercentile(globalHist, 0.95);
            double globalMedian = evidence.RoiGrayP50;

            // 稳健三次多项式列背景：拟合材料横向照明/边缘滚降，迭代降权剔除黑带/白缺口/整高异常列
            float[] colMed = new float[w];
            bool[] colUsed = new bool[w];
            float[] colBuf = new float[Math.Max(1, h)];
            int minColValid = Math.Max(4, h / 4);
            int usedCols = 0;
            for (int x = 0; x < w; x++)
            {
                int m = 0;
                for (int y = 0; y < h; y++)
                {
                    int idx = y * w + x;
                    if (!valid[idx]) continue;
                    float v = work[idx];
                    if (float.IsNaN(v) || float.IsInfinity(v)) continue;
                    colBuf[m++] = v;
                }
                if (m >= minColValid)
                {
                    colMed[x] = MedianSmall(colBuf, m);
                    colUsed[x] = true;
                    usedCols++;
                }
            }
            double[] coef = new double[4];
            bool polyOk = false;
            if (usedCols >= 4)
            {
                double[] weights = new double[w];
                for (int x = 0; x < w; x++) weights[x] = colUsed[x] ? 1.0 : 0.0;
                List<double> absRes = new List<double>(usedCols);
                for (int iter = 0; iter < 6; iter++)
                {
                    double[,] mat = new double[4, 4];
                    double[] rhs = new double[4];
                    for (int x = 0; x < w; x++)
                    {
                        if (!colUsed[x] || weights[x] <= 0) continue;
                        double[] b = PolyBasis(x, w);
                        double wt = weights[x];
                        for (int i = 0; i < 4; i++)
                        {
                            rhs[i] += wt * b[i] * colMed[x];
                            for (int j = 0; j < 4; j++) mat[i, j] += wt * b[i] * b[j];
                        }
                    }
                    for (int i = 0; i < 4; i++) mat[i, i] += 1e-6;
                    double[] sol;
                    if (!Solve4x4(mat, rhs, out sol)) { polyOk = false; break; }
                    coef = sol;
                    polyOk = true;
                    absRes.Clear();
                    for (int x = 0; x < w; x++)
                    {
                        if (!colUsed[x]) continue;
                        double pred = EvalPoly(coef, PolyBasis(x, w));
                        double r = Math.Abs(colMed[x] - pred);
                        absRes.Add(r);
                    }
                    if (absRes.Count == 0) break;
                    absRes.Sort();
                    double mad = absRes[absRes.Count / 2];
                    double scale = Math.Max(1.0, 1.4826 * mad);
                    double cutoff = Math.Max(10.0 * brightnessScale, 2.0 * scale);
                    for (int x = 0; x < w; x++)
                    {
                        if (!colUsed[x]) { weights[x] = 0; continue; }
                        double pred = EvalPoly(coef, PolyBasis(x, w));
                        double r = Math.Abs(colMed[x] - pred);
                        weights[x] = r <= cutoff ? 1.0 : (cutoff / r) * (cutoff / r);
                    }
                }
            }
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    double b = polyOk ? EvalPoly(coef, PolyBasis(x, w)) : (float)globalMedian;
                    int idx = off + x;
                    background[idx] = (float)b;
                    dev[idx] = valid[idx] ? (float)(work[idx] - b) : 0f;
                }
            }
        }

        private static double[] PolyBasis(int x, int w)
        {
            double t = w > 1 ? (2.0 * x / (w - 1)) - 1.0 : 0.0;
            double t2 = t * t;
            return new double[] { 1.0, t, t2, t2 * t };
        }

        private static double EvalPoly(double[] coef, double[] b)
        {
            return coef[0] * b[0] + coef[1] * b[1] + coef[2] * b[2] + coef[3] * b[3];
        }

        private static bool Solve4x4(double[,] a, double[] b, out double[] x)
        {
            x = new double[4];
            double[,] m = new double[4, 5];
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++) m[i, j] = a[i, j];
                m[i, 4] = b[i];
            }
            for (int col = 0; col < 4; col++)
            {
                int pivot = col;
                double best = Math.Abs(m[col, col]);
                for (int r = col + 1; r < 4; r++)
                {
                    double v = Math.Abs(m[r, col]);
                    if (v > best) { best = v; pivot = r; }
                }
                if (best < 1e-12) return false;
                if (pivot != col)
                {
                    for (int j = col; j < 5; j++)
                    {
                        double tmp = m[col, j];
                        m[col, j] = m[pivot, j];
                        m[pivot, j] = tmp;
                    }
                }
                double diag = m[col, col];
                for (int j = col; j < 5; j++) m[col, j] /= diag;
                for (int r = 0; r < 4; r++)
                {
                    if (r == col) continue;
                    double factor = m[r, col];
                    if (Math.Abs(factor) < 1e-18) continue;
                    for (int j = col; j < 5; j++) m[r, j] -= factor * m[col, j];
                }
            }
            for (int i = 0; i < 4; i++) x[i] = m[i, 4];
            return true;
        }

        private static void BuildEvidenceRegions(float[] work, float[] background, float[] dev,
            byte[] boundaryMask, int w, int h, double brightnessScale, GrayBoundaryEvidence evidence)
        {
            int n = w * h;
            evidence.Regions.Clear();
            bool[] visited = new bool[n];
            int[] stack = new int[n];
            List<int> comp = new List<int>(256);
            byte[] inSubset = new byte[n];
            for (int start = 0; start < n; start++)
            {
                if (visited[start] || boundaryMask[start] == 0) continue;
                byte code = boundaryMask[start];
                comp.Clear();
                int head = 0, tail = 0;
                stack[tail++] = start;
                visited[start] = true;
                while (head < tail)
                {
                    int cur = stack[head++];
                    comp.Add(cur);
                    int r = cur / w;
                    int c = cur - r * w;
                    for (int k = 0; k < 8; k++)
                    {
                        int nr = r + NeighborDr[k];
                        int nc = c + NeighborDc[k];
                        if (nr < 0 || nr >= h || nc < 0 || nc >= w) continue;
                        int ni = nr * w + nc;
                        if (visited[ni] || boundaryMask[ni] != code) continue;
                        visited[ni] = true;
                        stack[tail++] = ni;
                    }
                }
                if (comp.Count < MinRegionAreaWork) continue;
                bool isLight = code == 2;
                int minR = h, maxR = -1, minC = w, maxC = -1;
                for (int i = 0; i < comp.Count; i++)
                {
                    int p = comp[i];
                    int r = p / w;
                    int c = p - r * w;
                    if (r < minR) minR = r;
                    if (r > maxR) maxR = r;
                    if (c < minC) minC = c;
                    if (c > maxC) maxC = c;
                }
                bool needSplit = (maxR - minR + 1) * 4 >= h * 3 && (maxC - minC + 1) * 4 >= w * 3;
                if (needSplit)
                {
                    List<int>[] sides = new List<int>[4];
                    for (int i = 0; i < comp.Count; i++)
                    {
                        int p = comp[i];
                        int r = p / w;
                        int c = p - r * w;
                        int side = DominantSide(c, r, w, h);
                        if (sides[side] == null) sides[side] = new List<int>();
                        sides[side].Add(p);
                    }
                    for (int s = 0; s < 4; s++)
                    {
                        if (sides[s] == null || sides[s].Count < MinRegionAreaWork) continue;
                        AddBoundaryRegion(sides[s], isLight, background, dev, inSubset, w, h,
                            brightnessScale, evidence);
                    }
                }
                else
                {
                    AddBoundaryRegion(comp, isLight, background, dev, inSubset, w, h,
                        brightnessScale, evidence);
                }
            }
        }

        private static void AddBoundaryRegion(List<int> pixels, bool isLight, float[] background, float[] dev,
            byte[] inSubset, int w, int h, double brightnessScale, GrayBoundaryEvidence evidence)
        {
            if (pixels == null || pixels.Count == 0) return;
            int minR = h, maxR = -1, minC = w, maxC = -1;
            double sumAbs = 0;
            double peakAbs = 0;
            double peakSigned = 0;
            int peakIdx = pixels[0];
            for (int i = 0; i < pixels.Count; i++)
            {
                int p = pixels[i];
                inSubset[p] = 1;
                int r = p / w;
                int c = p - r * w;
                if (r < minR) minR = r;
                if (r > maxR) maxR = r;
                if (c < minC) minC = c;
                if (c > maxC) maxC = c;
                double d = dev[p];
                double a = Math.Abs(d);
                sumAbs += a;
                if (a > peakAbs) { peakAbs = a; peakSigned = d; peakIdx = p; }
            }
            int area = pixels.Count;
            double meanAbs = sumAbs / area;
            bool touches = minR == 0 || maxR == h - 1 || minC == 0 || maxC == w - 1;
            bool fullHeight = touches && (maxR - minR + 1) >= (int)Math.Ceiling(h * BandExtentRatio);
            bool fullWidth = touches && (maxC - minC + 1) >= (int)Math.Ceiling(w * BandExtentRatio);
            int bwv = maxC - minC + 1;
            int bhv = maxR - minR + 1;
            // 通用贴边块状结构要求最小厚度，抑制 1-2 列 ROI 边亮暗细丝的碎片误报；整高/整宽条带保留窄宽度兼容
            bool elongated = bwv > 4 * bhv || bhv > 4 * bwv;
            bool shapeOk = fullHeight || fullWidth || (bwv >= 3 && bhv >= 3 && area >= 6 && !elongated);
            bool isCandidate = shapeOk && peakAbs >= MinCandidatePeakContrastGray * brightnessScale
                && meanAbs >= MinCandidateMeanContrastGray * brightnessScale
                && area >= MinRegionAreaWork;
            if (isCandidate)
            {
                List<GrayBoundaryRun> runs = new List<GrayBoundaryRun>();
                for (int r = minR; r <= maxR; r++)
                {
                    int off = r * w;
                    int c = minC;
                    while (c <= maxC)
                    {
                        if (inSubset[off + c] == 0) { c++; continue; }
                        int start = c;
                        while (c + 1 <= maxC && inSubset[off + c + 1] != 0) c++;
                        runs.Add(new GrayBoundaryRun { Row = r, Col1 = start, Col2 = c });
                        c++;
                    }
                }
                int pr = peakIdx / w;
                int pc = peakIdx - pr * w;
                GrayBoundaryRegion region = new GrayBoundaryRegion
                {
                    Runs = runs.ToArray(),
                    MinRow = minR,
                    MaxRow = maxR,
                    MinCol = minC,
                    MaxCol = maxC,
                    Area = area,
                    PeakRow = pr,
                    PeakCol = pc,
                    IsLight = isLight,
                    PeakSignedContrast = peakSigned,
                    PeakContrastGray = peakAbs,
                    MeanSignedContrast = isLight ? meanAbs : -meanAbs,
                    MeanContrastGray = meanAbs,
                    BackgroundGray = background[peakIdx],
                    TouchesRoiEdge = touches,
                    IsFullHeight = fullHeight,
                    IsFullWidth = fullWidth
                };
                evidence.Regions.Add(region);
            }
            for (int i = 0; i < pixels.Count; i++) inSubset[pixels[i]] = 0;
        }

        private static int DominantSide(int x, int y, int w, int h)
        {
            int dl = x;
            int dr = w - 1 - x;
            int dt = y;
            int db = h - 1 - y;
            int min = dl;
            int side = 0;
            if (dr < min) { min = dr; side = 1; }
            if (dt < min) { min = dt; side = 2; }
            if (db < min) { side = 3; }
            return side;
        }

        private static int ToBin(float v)
        {
            int bin = (int)(v + 0.5f);
            if (bin < 0) return 0;
            if (bin > 255) return 255;
            return bin;
        }

        private static float HistPercentile(int[] hist, double q)
        {
            long total = 0;
            for (int i = 0; i < hist.Length; i++) total += hist[i];
            if (total <= 0) return 0f;
            double target = q * (total - 1);
            long acc = 0;
            for (int i = 0; i < hist.Length; i++)
            {
                long next = acc + hist[i];
                if (next > target) return i;
                acc = next;
            }
            return 255f;
        }

        private static float MedianSmall(float[] values, int count)
        {
            float[] copy = new float[count];
            Array.Copy(values, copy, count);
            Array.Sort(copy);
            return count % 2 == 1 ? copy[count / 2] : (copy[count / 2 - 1] + copy[count / 2]) * 0.5f;
        }
    }
}
