using System;
using System.Collections.Generic;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;

namespace DefectCoatEval
{
    /// <summary>
    /// 源分辨率候选轮廓精修原型（离线评估用，v2）：
    /// 1) 搜索窗口：Hill/WeakBlob 取候选峰值附近的工作尺度结构响应半高连通支撑域映射回源像素（加边距），
    ///    避免使用可能巨大的合并 bbox；VerticalSliver/EdgeDarkBand 保留条带窗口；
    /// 2) 背景：窗口周边环带稳健二次拟合（全高/全宽条带退化为行/列背景）；
    /// 3) 轮廓：极性对齐残差 3×3 平滑，峰值取 Top-K 均值（抗离群点），半高阈值取最大质量连通域；
    /// 4) 可靠性：面积下限 + 峰值/背景噪声比（SNR）给出 area_reliable 标记（不可靠时不应用于面积入分/UI 精确面积）。
    /// </summary>
    /// <summary>
    /// ROI 级稳健背景（中值分解：列中值 + 行残差中值，按抽样统计）：
    /// 对 ROI 裁剪平移不敏感（内部列/行统计不变），避免逐候选窗口环带拟合受峰值坐标抖动影响；
    /// 同时给出全局残差噪声估计用于面积可靠性判断。
    /// </summary>
    internal sealed class AreaBackground
    {
        public int W;
        public int H;
        public float[] Bg;
        public double NoiseSigma;

        public static AreaBackground Build(byte[] gray, int w, int h)
        {
            AreaBackground bg = new AreaBackground { W = w, H = h, Bg = new float[Math.Max(0, w * h)] };
            if (gray == null || w <= 0 || h <= 0) return bg;
            int sampleRows = Math.Min(h, 400);
            int sampleCols = Math.Min(w, 400);
            int[] hist = new int[512];
            float[] colMed = new float[w];
            for (int x = 0; x < w; x++)
            {
                Array.Clear(hist, 0, 256);
                int cnt = 0;
                for (int i = 0; i < sampleRows; i++)
                {
                    int y = (int)((long)(2 * i + 1) * h / (2L * sampleRows));
                    if (y >= h) y = h - 1;
                    hist[gray[y * w + x]]++;
                    cnt++;
                }
                colMed[x] = MedianHistogram(hist, 0, 256, cnt);
            }
            float[] rowMed = new float[h];
            for (int y = 0; y < h; y++)
            {
                Array.Clear(hist, 0, 512);
                int cnt = 0;
                for (int i = 0; i < sampleCols; i++)
                {
                    int x = (int)((long)(2 * i + 1) * w / (2L * sampleCols));
                    if (x >= w) x = w - 1;
                    int rv = gray[y * w + x] - (int)Math.Round(colMed[x]);
                    if (rv < -255) rv = -255; else if (rv > 255) rv = 255;
                    hist[rv + 255]++;
                    cnt++;
                }
                rowMed[y] = MedianHistogram(hist, 0, 512, cnt) - 255f;
            }
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                float rm = rowMed[y];
                for (int x = 0; x < w; x++) bg.Bg[off + x] = colMed[x] + rm;
            }
            // 全局残差噪声（抽样；MAD × 1.4826）
            int nr = Math.Min(h, 200), nc = Math.Min(w, 200);
            int[] absHist = new int[256];
            int total = 0;
            for (int iy = 0; iy < nr; iy++)
            {
                int y = (int)((long)(2 * iy + 1) * h / (2L * nr));
                if (y >= h) y = h - 1;
                int off = y * w;
                for (int ix = 0; ix < nc; ix++)
                {
                    int x = (int)((long)(2 * ix + 1) * w / (2L * nc));
                    if (x >= w) x = w - 1;
                    double d = Math.Abs(gray[off + x] - bg.Bg[off + x]);
                    if (d > 255) d = 255;
                    absHist[(int)Math.Round(d)]++;
                    total++;
                }
            }
            bg.NoiseSigma = total > 0 ? 1.4826 * MedianHistogram(absHist, 0, 256, total) : 0;
            return bg;
        }

        private static float MedianHistogram(int[] hist, int start, int end, int count)
        {
            if (count <= 0) return 0;
            int mid = count / 2;
            int acc = 0;
            for (int i = start; i < end; i++)
            {
                acc += hist[i];
                if (acc > mid)
                {
                    if (start == 255) return i - 255;
                    return i;
                }
            }
            return end - 1 - (start == 255 ? 255 : 0);
        }
    }

    internal static class AreaRefiner
    {
        internal const long MinReliableAreaPx2 = 16;
        internal const double MinReliableSnr = 2.0;

        internal sealed class Result
        {
            public bool Found;
            public bool Reliable;
            public string UnreliableReason = "";
            public long AreaPx2;
            public double PeakResidual;
            public double NoiseSigma;
            public double Snr;
            public int Row1, Col1, Row2, Col2;
            public int WindowRow1, WindowCol1, WindowRow2, WindowCol2;
        }

        public static Result Measure(byte[] gray, int w, int h, int originCol, int originRow,
            GrayRefinedDefectRegion region, GraySurfaceData data, AreaBackground background = null,
            int innerMargin = 6, int ringWidth = 12)
        {
            Result result = new Result();
            if (gray == null || w <= 0 || h <= 0 || region == null) return result;
            int sign = region.IsLight ? 1 : -1;
            int c1, c2, r1, r2;
            bool bandSource = region.Source == GrayRefinedRegionSource.VerticalSliver
                || region.Source == GrayRefinedRegionSource.EdgeDarkBand;
            if (bandSource)
            {
                c1 = region.Col1 - originCol - innerMargin;
                c2 = region.Col2 - originCol + innerMargin;
                r1 = region.Row1 - originRow - innerMargin;
                r2 = region.Row2 - originRow + innerMargin;
            }
            else
            {
                // 以候选峰值为中心的固定源像素窗口（半径 128px）：对 ROI 平移/亮度扰动稳定，避免大合并 bbox 破坏背景拟合
                const int halfWindow = 128;
                int pc = region.PeakCol - originCol;
                int pr = region.PeakRow - originRow;
                c1 = pc - halfWindow;
                c2 = pc + halfWindow;
                r1 = pr - halfWindow;
                r2 = pr + halfWindow;
            }
            bool clippedByRoi = c1 < 0 || r1 < 0 || c2 >= w || r2 >= h;
            if (c1 < 0) c1 = 0;
            if (r1 < 0) r1 = 0;
            if (c2 >= w) c2 = w - 1;
            if (r2 >= h) r2 = h - 1;
            if (c2 < c1 || r2 < r1 || (c2 - c1 + 1) * (r2 - r1 + 1) <= 4) return result;
            result.WindowCol1 = c1 + originCol;
            result.WindowCol2 = c2 + originCol;
            result.WindowRow1 = r1 + originRow;
            result.WindowRow2 = r2 + originRow;
            int bw = c2 - c1 + 1;
            int bh = r2 - r1 + 1;

            float[] res = new float[bw * bh];
            double noiseSigma = 0;
            bool tallBand = bh > h * 0.7 && bw < w * 0.5;
            bool wideBand = bw > w * 0.7 && bh < h * 0.5;
            bool usedGlobalBackground = false;
            if (tallBand)
            {
                FillRowBackgroundResidual(gray, w, h, c1, c2, r1, r2, innerMargin, sign, res, out noiseSigma);
            }
            else if (wideBand)
            {
                FillColBackgroundResidual(gray, w, h, c1, c2, r1, r2, innerMargin, sign, res, out noiseSigma);
            }
            else if (background != null && background.W == w && background.H == h && background.Bg != null)
            {
                // ROI 级稳健背景（与裁剪平移基本无关）+ 窗口周边环带中值偏置/局部噪声校正（慢变光照残差）
                float[] bg = background.Bg;
                float[] ringVals = new float[Math.Max(256, (2 * (bw + 2 * ringWidth) + 2 * (bh + 2 * ringWidth)) * ringWidth)];
                int rc = 0;
                int ox1 = Math.Max(0, c1 - ringWidth), ox2 = Math.Min(w - 1, c2 + ringWidth);
                int oy1 = Math.Max(0, r1 - ringWidth), oy2 = Math.Min(h - 1, r2 + ringWidth);
                for (int y = oy1; y <= oy2; y++)
                {
                    int rowOff = y * w;
                    for (int x = ox1; x <= ox2; x++)
                    {
                        if (x >= c1 && x <= c2 && y >= r1 && y <= r2) continue;
                        if (rc >= ringVals.Length) break;
                        ringVals[rc++] = (float)((gray[rowOff + x] - bg[rowOff + x]) * sign);
                    }
                    if (rc >= ringVals.Length) break;
                }
                double offset = 0;
                if (rc >= 24)
                {
                    Array.Sort(ringVals, 0, rc);
                    offset = (rc & 1) == 1 ? ringVals[rc / 2] : 0.5 * (ringVals[rc / 2 - 1] + ringVals[rc / 2]);
                    // 环带残差 MAD → 局部噪声sigma（对 ROI 平移/亮度增益更稳定）
                    float[] absDev = new float[rc];
                    for (int i = 0; i < rc; i++) absDev[i] = (float)Math.Abs(ringVals[i] - offset);
                    Array.Sort(absDev, 0, rc);
                    double mad = (rc & 1) == 1 ? absDev[rc / 2] : 0.5 * (absDev[rc / 2 - 1] + absDev[rc / 2]);
                    noiseSigma = 1.4826 * mad;
                }
                else
                {
                    noiseSigma = background.NoiseSigma;
                }
                for (int y = r1; y <= r2; y++)
                {
                    int rowOff = y * w;
                    int outOff = (y - r1) * bw;
                    for (int x = c1; x <= c2; x++)
                        res[outOff + (x - c1)] = (float)((gray[rowOff + x] - bg[rowOff + x]) * sign - offset);
                }
                usedGlobalBackground = true;
            }
            else
            {
                double[] coeff;
                double ringSigma;
                if (!FitQuadraticRing(gray, w, h, c1, c2, r1, r2, ringWidth, out coeff, out ringSigma))
                    return result;
                noiseSigma = ringSigma;
                FillQuadraticResidual(gray, w, h, c1, c2, r1, r2, coeff, sign, res);
            }

            // 5×5 平滑，降低真实图纹理/压缩噪声对半高轮廓边界的抖动（对锐利阶跃边界半高位置不变）
            float[] smooth = new float[bw * bh];
            for (int y = 0; y < bh; y++)
            {
                for (int x = 0; x < bw; x++)
                {
                    double sum = 0;
                    int cnt = 0;
                    for (int dy = -2; dy <= 2; dy++)
                    {
                        int yy = y + dy;
                        if (yy < 0 || yy >= bh) continue;
                        for (int dx = -2; dx <= 2; dx++)
                        {
                            int xx = x + dx;
                            if (xx < 0 || xx >= bw) continue;
                            sum += res[yy * bw + xx];
                            cnt++;
                        }
                    }
                    smooth[y * bw + x] = cnt > 0 ? (float)(sum / cnt) : 0f;
                }
            }

            // 稳健峰值：Top-K 正残差均值
            int total = bw * bh;
            int k = Math.Max(4, total / 200);
            List<float> positives = new List<float>(total / 4 + 16);
            for (int i = 0; i < smooth.Length; i++)
                if (smooth[i] > 0) positives.Add(smooth[i]);
            if (positives.Count == 0) return result;
            positives.Sort((a, b) => b.CompareTo(a));
            int top = Math.Min(k, positives.Count);
            double peakSum = 0;
            for (int i = 0; i < top; i++) peakSum += positives[i];
            float peak = (float)(peakSum / top);
            if (peak <= 1e-4f) return result;
            double high = 0.5 * peak;

            // 半高连通域：选质量（超过阈值部分之和）最大的连通域
            bool[] mask = new bool[total];
            bool[] visited = new bool[total];
            int[] stack = new int[total];
            int[] dxs = { -1, 0, 1, -1, 1, -1, 0, 1 };
            int[] dys = { -1, -1, -1, 0, 0, 1, 1, 1 };
            long bestArea = 0;
            double bestMass = -1;
            int bestMinX = 0, bestMaxX = 0, bestMinY = 0, bestMaxY = 0;
            for (int i = 0; i < total; i++)
            {
                if (visited[i] || smooth[i] < high) continue;
                int sp = 0;
                stack[sp++] = i;
                visited[i] = true;
                long area = 0;
                double mass = 0;
                int minX = bw, maxX = -1, minY = bh, maxY = -1;
                while (sp > 0)
                {
                    int idx = stack[--sp];
                    area++;
                    mass += smooth[idx] - high;
                    int y = idx / bw;
                    int x = idx - y * bw;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    for (int kk = 0; kk < 8; kk++)
                    {
                        int nx = x + dxs[kk];
                        int ny = y + dys[kk];
                        if (nx < 0 || nx >= bw || ny < 0 || ny >= bh) continue;
                        int nidx = ny * bw + nx;
                        if (visited[nidx] || smooth[nidx] < high) continue;
                        visited[nidx] = true;
                        stack[sp++] = nidx;
                    }
                }
                if (mass > bestMass)
                {
                    bestMass = mass;
                    bestArea = area;
                    bestMinX = minX;
                    bestMaxX = maxX;
                    bestMinY = minY;
                    bestMaxY = maxY;
                }
            }
            if (bestArea <= 0) return result;
            result.Found = true;
            result.AreaPx2 = bestArea;
            result.PeakResidual = peak;
            result.NoiseSigma = noiseSigma;
            result.Snr = noiseSigma > 1e-6 ? peak / noiseSigma : 999.0;
            result.Col1 = originCol + c1 + bestMinX;
            result.Col2 = originCol + c1 + bestMaxX;
            result.Row1 = originRow + r1 + bestMinY;
            result.Row2 = originRow + r1 + bestMaxY;
            result.Reliable = true;
            bool touchesWindowEdge = bestMinX <= 1 || bestMaxX >= bw - 2 || bestMinY <= 1 || bestMaxY >= bh - 2;
            if (bestArea < MinReliableAreaPx2)
            {
                result.Reliable = false;
                result.UnreliableReason = "面积过小";
            }
            else if (result.Snr < MinReliableSnr)
            {
                result.Reliable = false;
                result.UnreliableReason = "峰值噪声比不足";
            }
            else if (touchesWindowEdge && !tallBand && !wideBand)
            {
                result.Reliable = false;
                result.UnreliableReason = "轮廓触及窗口边界";
            }
            else if (clippedByRoi && !bandSource && !usedGlobalBackground)
            {
                result.Reliable = false;
                result.UnreliableReason = "靠近ROI边界";
            }
            else if (usedGlobalBackground
                && (result.Col1 <= originCol || result.Col2 >= originCol + w - 1
                    || result.Row1 <= originRow || result.Row2 >= originRow + h - 1))
            {
                // 紧凑可靠口径：精修轮廓不得贴 ROI 边界（避免被 ROI 裁断的轮廓面积误用）
                result.Reliable = false;
                result.UnreliableReason = "轮廓贴ROI边界";
            }
            return result;
        }

        private static bool TryGetWorkSupportWindow(GraySurfaceData data, GrayRefinedDefectRegion region,
            int originCol, int originRow, int srcW, int srcH, int margin,
            out int c1, out int c2, out int r1, out int r2)
        {
            c1 = c2 = r1 = r2 = 0;
            if (data == null || data.SourceFeature == null) return false;
            int workW = data.FeatureWidth;
            int workH = data.FeatureHeight;
            float[] z = data.SourceFeature;
            bool[] valid = data.FeatureValid;
            if (workW <= 0 || workH <= 0 || z.Length < workW * workH || srcW <= 0 || srcH <= 0) return false;
            int sign = region.IsLight ? 1 : -1;
            int relPeakCol = region.PeakCol - originCol;
            int relPeakRow = region.PeakRow - originRow;
            int wx = (int)((long)Math.Max(0, Math.Min(srcW - 1, relPeakCol)) * workW / srcW);
            int wy = (int)((long)Math.Max(0, Math.Min(srcH - 1, relPeakRow)) * workH / srcH);
            if (wx >= workW) wx = workW - 1;
            if (wy >= workH) wy = workH - 1;
            int seed = -1;
            float zPeak = 0f;
            for (int radius = 2; radius <= 6 && seed < 0; radius += 2)
            {
                for (int y = Math.Max(0, wy - radius); y <= Math.Min(workH - 1, wy + radius); y++)
                {
                    for (int x = Math.Max(0, wx - radius); x <= Math.Min(workW - 1, wx + radius); x++)
                    {
                        int idx = y * workW + x;
                        if (valid != null && idx < valid.Length && !valid[idx]) continue;
                        float v = z[idx] * sign;
                        if (v > zPeak)
                        {
                            zPeak = v;
                            seed = idx;
                        }
                    }
                }
            }
            if (seed < 0 || zPeak <= 1e-4f) return false;
            double high = 0.5 * zPeak;
            bool[] visited = new bool[workW * workH];
            int[] stack = new int[workW * workH];
            int sp = 0;
            stack[sp++] = seed;
            visited[seed] = true;
            int minWx = workW, maxWx = -1, minWy = workH, maxWy = -1;
            while (sp > 0)
            {
                int idx = stack[--sp];
                int y = idx / workW;
                int x = idx - y * workW;
                if (x < minWx) minWx = x;
                if (x > maxWx) maxWx = x;
                if (y < minWy) minWy = y;
                if (y > maxWy) maxWy = y;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = y + dy;
                    if (ny < 0 || ny >= workH) continue;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx;
                        if (nx < 0 || nx >= workW || (dx == 0 && dy == 0)) continue;
                        int nidx = ny * workW + nx;
                        if (visited[nidx]) continue;
                        if (valid != null && nidx < valid.Length && !valid[nidx]) continue;
                        if (z[nidx] * sign < high) continue;
                        visited[nidx] = true;
                        stack[sp++] = nidx;
                    }
                }
            }
            if (maxWx < minWx || maxWy < minWy) return false;
            c1 = Math.Max(0, minWx * srcW / workW - margin);
            r1 = Math.Max(0, minWy * srcH / workH - margin);
            c2 = Math.Min(srcW - 1, ((maxWx + 1) * srcW + workW - 1) / workW - 1 + margin);
            r2 = Math.Min(srcH - 1, ((maxWy + 1) * srcH + workH - 1) / workH - 1 + margin);
            return c2 >= c1 && r2 >= r1;
        }

        private static void FillQuadraticResidual(byte[] gray, int w, int h, int c1, int c2, int r1, int r2,
            double[] coeff, int sign, float[] res)
        {
            int bw = c2 - c1 + 1;
            double xc = 0.5 * (c1 + c2);
            double yc = 0.5 * (r1 + r2);
            double xs = Math.Max(1.0, 0.5 * bw);
            double ys = Math.Max(1.0, 0.5 * (r2 - r1 + 1));
            for (int y = r1; y <= r2; y++)
            {
                double v = (y - yc) / ys;
                int rowOff = y * w;
                int outOff = (y - r1) * bw;
                for (int x = c1; x <= c2; x++)
                {
                    double u = (x - xc) / xs;
                    double bg = coeff[0] + coeff[1] * u + coeff[2] * v
                        + coeff[3] * u * u + coeff[4] * u * v + coeff[5] * v * v;
                    res[outOff + (x - c1)] = (float)((gray[rowOff + x] - bg) * sign);
                }
            }
        }

        private static void FillRowBackgroundResidual(byte[] gray, int w, int h, int c1, int c2, int r1, int r2,
            int margin, int sign, float[] res, out double noiseSigma)
        {
            int bw = c2 - c1 + 1;
            float[] rowValues = new float[w];
            double sigmaSum = 0;
            int sigmaRows = 0;
            for (int y = r1; y <= r2; y++)
            {
                int rowOff = y * w;
                int m = 0;
                for (int x = 0; x < w; x++)
                    if (x < c1 - margin || x > c2 + margin) rowValues[m++] = gray[rowOff + x];
                double bg = 0;
                if (m > 0)
                {
                    bg = Median(rowValues, m);
                    double absSum = 0;
                    for (int i = 0; i < m; i++) absSum += Math.Abs(rowValues[i] - bg);
                    sigmaSum += absSum / m * 1.2533;
                    sigmaRows++;
                }
                int outOff = (y - r1) * bw;
                for (int x = c1; x <= c2; x++)
                    res[outOff + (x - c1)] = (float)((gray[rowOff + x] - bg) * sign);
            }
            noiseSigma = sigmaRows > 0 ? sigmaSum / sigmaRows : 0;
        }

        private static void FillColBackgroundResidual(byte[] gray, int w, int h, int c1, int c2, int r1, int r2,
            int margin, int sign, float[] res, out double noiseSigma)
        {
            int bw = c2 - c1 + 1;
            float[] colValues = new float[h];
            double sigmaSum = 0;
            int sigmaCols = 0;
            for (int x = c1; x <= c2; x++)
            {
                int m = 0;
                for (int y = 0; y < h; y++)
                    if (y < r1 - margin || y > r2 + margin) colValues[m++] = gray[y * w + x];
                double bg = 0;
                if (m > 0)
                {
                    bg = Median(colValues, m);
                    double absSum = 0;
                    for (int i = 0; i < m; i++) absSum += Math.Abs(colValues[i] - bg);
                    sigmaSum += absSum / m * 1.2533;
                    sigmaCols++;
                }
                for (int y = r1; y <= r2; y++)
                    res[(y - r1) * bw + (x - c1)] = (float)((gray[y * w + x] - bg) * sign);
            }
            noiseSigma = sigmaCols > 0 ? sigmaSum / sigmaCols : 0;
        }

        private static bool FitQuadraticRing(byte[] gray, int w, int h, int c1, int c2, int r1, int r2,
            int ringWidth, out double[] coeff, out double noiseSigma)
        {
            coeff = null;
            noiseSigma = 0;
            int ox1 = Math.Max(0, c1 - ringWidth);
            int ox2 = Math.Min(w - 1, c2 + ringWidth);
            int oy1 = Math.Max(0, r1 - ringWidth);
            int oy2 = Math.Min(h - 1, r2 + ringWidth);
            int bw = c2 - c1 + 1;
            int bh = r2 - r1 + 1;
            double xc = 0.5 * (c1 + c2);
            double yc = 0.5 * (r1 + r2);
            double xs = Math.Max(1.0, 0.5 * bw);
            double ys = Math.Max(1.0, 0.5 * bh);
            List<int> xsList = new List<int>();
            List<int> ysList = new List<int>();
            for (int y = oy1; y <= oy2; y++)
            {
                for (int x = ox1; x <= ox2; x++)
                {
                    if (x >= c1 && x <= c2 && y >= r1 && y <= r2) continue;
                    xsList.Add(x);
                    ysList.Add(y);
                }
            }
            int count = xsList.Count;
            if (count < 24) return false;
            int step = Math.Max(1, count / 3000);
            double[] values = new double[count];
            for (int i = 0; i < count; i++) values[i] = gray[ysList[i] * w + xsList[i]];
            double[] result = SolveQuadratic(xsList, ysList, values, w, xc, yc, xs, ys, step, null, 0);
            if (result == null) return false;
            List<double> absRes = new List<double>();
            for (int i = 0; i < count; i += step)
            {
                int x = xsList[i], y = ysList[i];
                double u = (x - xc) / xs, v = (y - yc) / ys;
                double bg = result[0] + result[1] * u + result[2] * v
                    + result[3] * u * u + result[4] * u * v + result[5] * v * v;
                absRes.Add(Math.Abs(values[i] - bg));
            }
            absRes.Sort();
            double mad = absRes.Count > 0 ? absRes[absRes.Count / 2] : 0;
            noiseSigma = 1.4826 * mad;
            double limit = Math.Max(2.0, 4.0 * mad);
            bool[] keep = new bool[count];
            int kept = 0;
            for (int i = 0; i < count; i++)
            {
                int x = xsList[i], y = ysList[i];
                double u = (x - xc) / xs, v = (y - yc) / ys;
                double bg = result[0] + result[1] * u + result[2] * v
                    + result[3] * u * u + result[4] * u * v + result[5] * v * v;
                if (Math.Abs(values[i] - bg) <= limit)
                {
                    keep[i] = true;
                    kept++;
                }
            }
            if (kept < 24) { coeff = result; return true; }
            double[] result2 = SolveQuadratic(xsList, ysList, values, w, xc, yc, xs, ys, step, keep, kept);
            coeff = result2 ?? result;
            return true;
        }

        private static double[] SolveQuadratic(List<int> xsList, List<int> ysList, double[] values, int w,
            double xc, double yc, double xs, double ys, int step, bool[] keep, int keptCount)
        {
            const int n = 6;
            double[,] normal = new double[n, n + 1];
            int used = 0;
            for (int i = 0; i < xsList.Count; i += step)
            {
                if (keep != null && !keep[i]) continue;
                double u = (xsList[i] - xc) / xs;
                double v = (ysList[i] - yc) / ys;
                double[] f = { 1.0, u, v, u * u, u * v, v * v };
                double yv = values[i];
                for (int r = 0; r < n; r++)
                {
                    for (int c = 0; c < n; c++) normal[r, c] += f[r] * f[c];
                    normal[r, n] += f[r] * yv;
                }
                used++;
            }
            if (used < n) return null;
            for (int i = 0; i < n; i++)
            {
                int pivot = i;
                for (int j = i + 1; j < n; j++)
                    if (Math.Abs(normal[j, i]) > Math.Abs(normal[pivot, i])) pivot = j;
                if (Math.Abs(normal[pivot, i]) < 1e-9) return null;
                if (pivot != i)
                    for (int c = i; c <= n; c++)
                    {
                        double tmp = normal[i, c];
                        normal[i, c] = normal[pivot, c];
                        normal[pivot, c] = tmp;
                    }
                double diag = normal[i, i];
                for (int c = i; c <= n; c++) normal[i, c] /= diag;
                for (int r = 0; r < n; r++)
                {
                    if (r == i) continue;
                    double factor = normal[r, i];
                    if (Math.Abs(factor) < 1e-15) continue;
                    for (int c = i; c <= n; c++) normal[r, c] -= factor * normal[i, c];
                }
            }
            double[] coeff = new double[n];
            for (int i = 0; i < n; i++) coeff[i] = normal[i, n];
            return coeff;
        }

        private static double Median(float[] values, int count)
        {
            Array.Sort(values, 0, count);
            return (count & 1) == 1 ? values[count / 2] : 0.5 * ((double)values[count / 2 - 1] + values[count / 2]);
        }
    }
}
