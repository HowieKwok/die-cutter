using System;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 大尺度照明基线：带有效掩膜的稳健归一化盒式卷积。
    /// 只估计缓慢照明/暗角，不使用逐列中值剖面，避免删除真实竖向结构；
    /// 两遍加权：第一遍按有效掩膜估计基线，第二遍按残差降权抑制强缺陷对基线的牵引。
    /// </summary>
    internal static class GrayIlluminationBaseline
    {
        /// <summary>基线盒式卷积半径（工作像素），窗口 65，仅覆盖大尺度照明变化。</summary>
        public const int BaselineRadius = 32;
        /// <summary>第二遍降权的灰度尺度（灰度级），残差远大于该值时权重趋近 0。</summary>
        public const double OutlierDownweightScale = 2.0;

        public static void Apply(float[] work, float[] colProfile, bool[] valid, int w, int h,
            GrayStructureWorkspace ws)
        {
            int n = w * h;
            float[] weight = ws.Weight;
            float[] weight2 = ws.Weight2;
            // 先扣除整列中值剖面：消除照明曲率、ROI 边界列阴影与整高列异常；
            // 有限长度竖线/斜线不受列中值影响，仍保留在二维残差中；整高竖条由剖面通道认领。
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = off + x;
                    weight[idx] = valid[idx] ? 1f : 0f;
                    float cp = colProfile != null && x < colProfile.Length ? colProfile[x] : 0f;
                    ws.Residual[idx] = valid[idx] ? work[idx] - cp : 0f;
                }
            }
            BoxBlurWeighted(ws.Residual, weight, w, h, BaselineRadius, ws.Baseline, ws.TempA, ws.TempB, ws.TempC);

            double invScale = 1.0 / (OutlierDownweightScale * OutlierDownweightScale);
            for (int i = 0; i < n; i++)
            {
                if (!valid[i])
                {
                    weight2[i] = 0f;
                    continue;
                }
                double d = ws.Residual[i] - ws.Baseline[i];
                weight2[i] = (float)(1.0 / (1.0 + d * d * invScale));
            }
            BoxBlurWeighted(ws.Residual, weight2, w, h, BaselineRadius, ws.TempC, ws.TempA, ws.TempB, ws.TempD);

            for (int i = 0; i < n; i++)
            {
                if (!valid[i])
                {
                    ws.Baseline[i] = 0f;
                    ws.Residual[i] = 0f;
                    continue;
                }
                float b = ws.TempC[i];
                ws.Baseline[i] = b;
                ws.Residual[i] = ws.Residual[i] - b;
            }
        }

        /// <summary>
        /// 带权归一化盒式卷积：窗口按图像边界裁剪并用前缀和归一化，避免钳位复制把边界列/行重复加权。
        /// </summary>
        public static void BoxBlurWeighted(float[] src, float[] weight, int w, int h, int radius,
            float[] dst, float[] tmpV, float[] tmpW, float[] tmpDummy)
        {
            if (radius < 0) radius = 0;
            int r = radius;
            int maxLen = Math.Max(w, h) + 1;
            double[] prefV = new double[maxLen];
            double[] prefW = new double[maxLen];
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                prefV[0] = 0;
                prefW[0] = 0;
                for (int x = 0; x < w; x++)
                {
                    int idx = off + x;
                    double wt = weight[idx];
                    prefV[x + 1] = prefV[x] + src[idx] * wt;
                    prefW[x + 1] = prefW[x] + wt;
                }
                for (int x = 0; x < w; x++)
                {
                    int l = x - r;
                    if (l < 0) l = 0;
                    int rr = x + r + 1;
                    if (rr > w) rr = w;
                    tmpV[off + x] = (float)(prefV[rr] - prefV[l]);
                    tmpW[off + x] = (float)(prefW[rr] - prefW[l]);
                }
            }
            for (int x = 0; x < w; x++)
            {
                prefV[0] = 0;
                prefW[0] = 0;
                for (int y = 0; y < h; y++)
                {
                    int idx = y * w + x;
                    prefV[y + 1] = prefV[y] + tmpV[idx];
                    prefW[y + 1] = prefW[y] + tmpW[idx];
                }
                for (int y = 0; y < h; y++)
                {
                    int l = y - r;
                    if (l < 0) l = 0;
                    int rr = y + r + 1;
                    if (rr > h) rr = h;
                    double sumW = prefW[rr] - prefW[l];
                    dst[y * w + x] = sumW > 1e-12 ? (float)((prefV[rr] - prefV[l]) / sumW) : 0f;
                }
            }
        }

        private static int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }
}
