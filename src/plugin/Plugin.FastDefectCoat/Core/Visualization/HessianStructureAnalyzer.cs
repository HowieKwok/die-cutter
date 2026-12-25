using System;
using System.Threading;
using System.Threading.Tasks;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 方向无关的多尺度 Hessian 结构分析器：
    /// 脊线（任意角度、显式亮暗极性、Sato/Meijering 式局部响应）与斑层分开输出；
    /// 尺度归一化 Hessian 按差分算子噪声增益校正为局部噪声单位；沿线支持长度用于区分有限线/孤立噪声。
    /// </summary>
    internal static class HessianStructureAnalyzer
    {
        /// <summary>脊线多尺度（工作像素），最大尺度是宽缓整行漂移与线状缺陷的基础分界。</summary>
        public static readonly double[] LineScales = { 1.0, 1.6, 2.6, 4.2 };
        /// <summary>斑尺度单独使用更粗尺度，避免长线在斑层获得过强响应。</summary>
        public static readonly double[] BlobScales = { 1.6, 2.6, 4.2 };
        /// <summary>Frangi 式线/斑偏向系数 β（2D）。</summary>
        private const double LineBeta = 0.5;
        private const double MinHessian = 1e-8;
        private const double SupportLowRatio = 0.35;
        private const int MaxSupportSteps = 32;

        private struct Kernel1D
        {
            public float[] G;
            public float[] D1;
            public float[] D2;
            public int Radius;
            public double NormG;
            public double NormD1;
            public double NormD2;
        }

        private struct ScaleInfo
        {
            public Kernel1D GX;
            public Kernel1D GY;
            public Kernel1D D1X;
            public Kernel1D D1Y;
            public Kernel1D D2X;
            public Kernel1D D2Y;
            public double NoiseGain;
        }

        public static GrayStructureFrame Analyze(float[] work, float[] colProfile, bool[] valid, int w, int h,
            double brightnessScale, GrayStructureWorkspace ws, CancellationToken token)
        {
            int n = w * h;
            GrayStructureFrame frame = ws.Frame;
            Array.Clear(frame.LineZ, 0, n);
            Array.Clear(frame.BlobZ, 0, n);
            Array.Clear(frame.CombinedZ, 0, n);
            Array.Clear(frame.LineHeight, 0, n);
            Array.Clear(frame.BlobHeight, 0, n);
            Array.Clear(frame.CombinedHeight, 0, n);
            Array.Clear(frame.LineContrastGray, 0, n);
            Array.Clear(frame.BlobContrastGray, 0, n);
            Array.Clear(frame.OrientationCos2, 0, n);
            Array.Clear(frame.OrientationSin2, 0, n);
            Array.Clear(frame.Coherence, 0, n);
            Array.Clear(frame.SupportLength, 0, n);
            Array.Clear(frame.SupportRatio, 0, n);
            Array.Clear(frame.LineScale, 0, n);
            Array.Clear(frame.BlobScale, 0, n);
            Array.Clear(frame.DominantType, 0, n);
            Array.Clear(frame.Polarity, 0, n);

            GrayIlluminationBaseline.Apply(work, colProfile, valid, w, h, ws);
            GrayLocalNoiseField.Compute(ws.Residual, valid, w, h, brightnessScale, ws);

            float[] localNoise = ws.Noise;
            float[] residual = ws.Residual;
            // 无效块残差置 0，边界外按最近有效处理（输出最终再屏蔽无效像素）
            for (int i = 0; i < n; i++)
            {
                frame.LocalNoise[i] = valid[i] ? localNoise[i] : 0f;
                if (!valid[i]) residual[i] = 0f;
            }

            // 脊线层与斑层共用同一组高斯导数，在各自尺度范围内分别取最佳响应
            float[] lineZ = frame.LineZ;
            float[] blobZ = frame.BlobZ;
            for (int si = 0; si < LineScales.Length; si++)
            {
                token.ThrowIfCancellationRequested();
                double sigma = LineScales[si];
                bool allowBlob = sigma >= BlobScales[0] - 1e-9;
                EvaluateScale(frame, ws, residual, valid, localNoise, w, h, sigma, si,
                    true, allowBlob, token);
            }

            // 沿线支持先于边界抑制与合并计算，边界长竖纹可按支持长度与方向识别
            ComputeLineSupport(frame, valid, w, h, token);
            SuppressBorderArtifacts(frame, valid, w, h);

            // 合并线与斑为组合高度/原始 z，保留各自分层响应
            for (int i = 0; i < n; i++)
            {
                if (!valid[i])
                {
                    frame.LineZ[i] = 0f;
                    frame.BlobZ[i] = 0f;
                    frame.CombinedZ[i] = 0f;
                    frame.LineHeight[i] = 0f;
                    frame.BlobHeight[i] = 0f;
                    frame.CombinedHeight[i] = 0f;
                    frame.LineContrastGray[i] = 0f;
                    frame.BlobContrastGray[i] = 0f;
                    frame.DominantType[i] = 0;
                    frame.Polarity[i] = 0;
                    frame.OrientationCos2[i] = 0f;
                    frame.OrientationSin2[i] = 0f;
                    frame.Coherence[i] = 0f;
                    frame.SupportLength[i] = 0f;
                    frame.SupportRatio[i] = 0f;
                    continue;
                }
                float lz = lineZ[i];
                float bz = blobZ[i];
                frame.LineHeight[i] = (float)GrayStructureScoreAdapter.ZToHeight(lz);
                frame.BlobHeight[i] = (float)GrayStructureScoreAdapter.ZToHeight(bz);
                if (Math.Abs(lz) >= Math.Abs(bz))
                {
                    frame.CombinedZ[i] = lz;
                    frame.DominantType[i] = Math.Abs(lz) > 1e-9 ? (byte)1 : (byte)0;
                    frame.Polarity[i] = lz > 0 ? (sbyte)1 : (lz < 0 ? (sbyte)-1 : (sbyte)0);
                }
                else
                {
                    frame.CombinedZ[i] = bz;
                    frame.DominantType[i] = Math.Abs(bz) > 1e-9 ? (byte)2 : (byte)0;
                    frame.Polarity[i] = bz > 0 ? (sbyte)1 : (bz < 0 ? (sbyte)-1 : (sbyte)0);
                }
                frame.CombinedHeight[i] = (float)GrayStructureScoreAdapter.ZToHeight(frame.CombinedZ[i]);
            }

            return frame;
        }

        /// <summary>
        /// ROI 左右边界自然边缘/滚降防护：边界带内沿法向延伸、支持很长的竖向脊线交给核心剖面通道，
        /// 二维结构层不重复报告；短小贴边缺陷（支持长度较短）仍保留给二维层。
        /// </summary>
        private static void SuppressBorderArtifacts(GrayStructureFrame frame, bool[] valid, int w, int h)
        {
            const int borderMarginWork = 12;
            const double minLongSupport = 16.0;
            const double minVerticality = 0.7;
            float[] lineZ = frame.LineZ;
            float[] contrast = frame.LineContrastGray;
            float[] cos2 = frame.OrientationCos2;
            float[] sin2 = frame.OrientationSin2;
            float[] coherence = frame.Coherence;
            float[] supportLen = frame.SupportLength;
            float[] supportRatio = frame.SupportRatio;
            byte[] lineScale = frame.LineScale;
            for (int y = 0; y < h; y++)
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    if (x >= borderMarginWork && x < w - borderMarginWork) continue;
                    int idx = off + x;
                    if (!valid[idx] || lineZ[idx] == 0f) continue;
                    if (coherence[idx] < 0.35f || supportLen[idx] < minLongSupport) continue;
                    double theta = 0.5 * Math.Atan2(sin2[idx], cos2[idx]);
                    if (Math.Abs(Math.Sin(theta)) < minVerticality) continue;
                    lineZ[idx] = 0f;
                    contrast[idx] = 0f;
                    cos2[idx] = 0f;
                    sin2[idx] = 0f;
                    coherence[idx] = 0f;
                    supportLen[idx] = 0f;
                    supportRatio[idx] = 0f;
                    lineScale[idx] = 0;
                }
            }
        }

        private static void EvaluateScale(GrayStructureFrame frame, GrayStructureWorkspace ws,
            float[] residual, bool[] valid, float[] localNoise, int w, int h, double sigma, int scaleIndex,
            bool allowLine, bool allowBlob, CancellationToken token)
        {
            Kernel1D gx = BuildKernel(sigma);
            double gainD2 = sigma * sigma * gx.NormD2 * gx.NormG;
            if (gainD2 < 1e-9) gainD2 = 1e-9;

            // Ixx = ConvY(ConvX(residual, D2X), GY)
            ConvolveX(residual, ws.TempA, w, h, gx.D2, gx.Radius, token);
            ConvolveY(ws.TempA, ws.Ixx, w, h, gx.G, gx.Radius, token);
            // Iyy = ConvX(ConvY(residual, D2Y), GX)
            ConvolveY(residual, ws.TempB, w, h, gx.D2, gx.Radius, token);
            ConvolveX(ws.TempB, ws.Iyy, w, h, gx.G, gx.Radius, token);
            // Ixy = ConvY(ConvX(residual, D1X), D1Y)
            ConvolveX(residual, ws.TempC, w, h, gx.D1, gx.Radius, token);
            ConvolveY(ws.TempC, ws.Ixy, w, h, gx.D1, gx.Radius, token);

            float[] ixx = ws.Ixx;
            float[] iyy = ws.Iyy;
            float[] ixy = ws.Ixy;
            float[] lineZ = frame.LineZ;
            float[] blobZ = frame.BlobZ;
            float[] lineContrast = frame.LineContrastGray;
            float[] blobContrast = frame.BlobContrastGray;
            float[] cos2 = frame.OrientationCos2;
            float[] sin2 = frame.OrientationSin2;
            float[] coherence = frame.Coherence;
            byte[] lineScale = frame.LineScale;
            byte[] blobScale = frame.BlobScale;
            double sigma2 = sigma * sigma;
            double invGain = 1.0 / gainD2;

            Parallel.For(0, h, y =>
            {
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    double noise = localNoise[idx];
                    if (noise <= 1e-9) noise = 1e-9;
                    // 尺度归一化 Hessian，并除以线性算子噪声增益（局部噪声单位）
                    double norm = invGain / noise;
                    double hxx = sigma2 * ixx[idx] * norm;
                    double hyy = sigma2 * iyy[idx] * norm;
                    double hxy = sigma2 * ixy[idx] * norm;
                    double trace = 0.5 * (hxx + hyy);
                    double diff = 0.5 * Math.Sqrt((hxx - hyy) * (hxx - hyy) + 4.0 * hxy * hxy);
                    double lamA = trace + diff;
                    double lamB = trace - diff;
                    double absA = Math.Abs(lamA);
                    double absB = Math.Abs(lamB);
                    double major, minor;
                    double majorAlg;
                    if (absA >= absB)
                    {
                        major = absA;
                        minor = absB;
                        majorAlg = lamA;
                    }
                    else
                    {
                        major = absB;
                        minor = absA;
                        majorAlg = lamB;
                    }
                    if (major < MinHessian) continue;
                    double ratio = minor / (major + 1e-12);
                    int polarity = majorAlg > 0 ? -1 : 1; // 亮脊/亮斑横跨曲率为负

                    if (allowLine)
                    {
                        double lineMag = major * Math.Exp(-0.5 * (ratio / LineBeta) * (ratio / LineBeta));
                        if (lineMag > 0)
                        {
                            double lineHeightZ = GrayStructureScoreAdapter.NormalizedToZ(lineMag);
                            if (lineHeightZ > Math.Abs(lineZ[idx]))
                            {
                                lineZ[idx] = (float)(polarity * lineHeightZ);
                                // 真实灰度落差直接从照明/背景残差读取，避免 Hessian 响应因子对不同线宽失真
                                double contrast = Math.Abs(residual[idx]);
                                lineContrast[idx] = (float)(polarity * contrast);
                                lineScale[idx] = (byte)scaleIndex;
                                // 主轴特征向量：大特征值对应法线，切线与其正交
                                double theta = 0.5 * Math.Atan2(2.0 * hxy, hxx - hyy);
                                double nx, ny;
                                if (absA >= absB)
                                {
                                    nx = Math.Cos(theta);
                                    ny = Math.Sin(theta);
                                }
                                else
                                {
                                    nx = -Math.Sin(theta);
                                    ny = Math.Cos(theta);
                                }
                                double tx = -ny;
                                double ty = nx;
                                cos2[idx] = (float)(tx * tx - ty * ty);
                                sin2[idx] = (float)(2.0 * tx * ty);
                                coherence[idx] = (float)((major - minor) / (major + minor + 1e-12));
                            }
                        }
                    }
                    if (allowBlob)
                    {
                        // 斑：两特征值同号且共同支持，天然各向同性；线状结构次特征值小，斑响应自然受抑
                        double blobMag = (lamA * lamB > 0) ? minor : 0.0;
                        if (blobMag > 0)
                        {
                            double blobHeightZ = GrayStructureScoreAdapter.NormalizedToZ(blobMag);
                            if (blobHeightZ > Math.Abs(blobZ[idx]))
                            {
                                blobZ[idx] = (float)(polarity * blobHeightZ);
                                double contrast = Math.Abs(residual[idx]);
                                blobContrast[idx] = (float)(polarity * contrast);
                                blobScale[idx] = (byte)scaleIndex;
                            }
                        }
                    }
                }
            });
        }

        private static void ComputeLineSupport(GrayStructureFrame frame, bool[] valid, int w, int h,
            CancellationToken token)
        {
            float[] lineZ = frame.LineZ;
            float[] cos2 = frame.OrientationCos2;
            float[] sin2 = frame.OrientationSin2;
            float[] supportLength = frame.SupportLength;
            float[] supportRatio = frame.SupportRatio;
            byte[] lineScale = frame.LineScale;
            int n = w * h;
            Parallel.For(0, h, y =>
            {
                if ((y & 15) == 0) token.ThrowIfCancellationRequested();
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    int idx = off + x;
                    if (!valid[idx]) continue;
                    float center = lineZ[idx];
                    double absCenter = Math.Abs(center);
                    if (absCenter <= 0.5)
                    {
                        supportLength[idx] = 0f;
                        supportRatio[idx] = 0f;
                        continue;
                    }
                    double c2 = cos2[idx];
                    double s2 = sin2[idx];
                    if (double.IsNaN(c2) || double.IsNaN(s2)) { c2 = 1; s2 = 0; }
                    double theta = 0.5 * Math.Atan2(s2, c2);
                    double tx = Math.Cos(theta);
                    double ty = Math.Sin(theta);
                    double threshold = absCenter * SupportLowRatio;
                    int sign = center > 0 ? 1 : -1;
                    int scale = lineScale[idx];
                    double sum = absCenter;
                    int count = 1;
                    for (int dir = -1; dir <= 1; dir += 2)
                    {
                        double px = x;
                        double py = y;
                        for (int step = 1; step <= MaxSupportSteps; step++)
                        {
                            px += dir * tx;
                            py += dir * ty;
                            int ix = (int)Math.Round(px);
                            int iy = (int)Math.Round(py);
                            if (ix < 0 || ix >= w || iy < 0 || iy >= h) break;
                            int ni = iy * w + ix;
                            if (ni == idx || !valid[ni]) break;
                            float nz = lineZ[ni];
                            if (nz == 0 || (nz > 0 ? 1 : -1) != sign) break;
                            double an = Math.Abs(nz);
                            if (an < threshold) break;
                            if (Math.Abs(lineScale[ni] - scale) > 1) break;
                            sum += an;
                            count++;
                        }
                    }
                    supportLength[idx] = count;
                    supportRatio[idx] = (float)(sum / (count * absCenter));
                }
            });
        }

        private static Kernel1D BuildKernel(double sigma)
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
            double normG = 0, normD1 = 0, normD2 = 0;
            for (int i = -radius; i <= radius; i++)
            {
                double gv = g[i + radius] * invSum;
                g[i + radius] = (float)gv;
                double v1 = -(double)i / s2 * gv;
                double v2 = (((double)i * i) / s4 - 1.0 / s2) * gv;
                d1[i + radius] = (float)v1;
                d2[i + radius] = (float)v2;
                normG += gv * gv;
                normD1 += v1 * v1;
                normD2 += v2 * v2;
            }
            return new Kernel1D
            {
                G = g,
                D1 = d1,
                D2 = d2,
                Radius = radius,
                NormG = Math.Sqrt(normG),
                NormD1 = Math.Sqrt(normD1),
                NormD2 = Math.Sqrt(normD2)
            };
        }

        private static void ConvolveX(float[] src, float[] dst, int w, int h, float[] kernel, int radius,
            CancellationToken token)
        {
            Parallel.For(0, h, y =>
            {
                if ((y & 15) == 0) token.ThrowIfCancellationRequested();
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    double sum = 0;
                    int k0 = -radius;
                    int k1 = radius;
                    for (int k = k0; k <= k1; k++)
                    {
                        int xx = Mirror(x + k, w);
                        sum += kernel[k + radius] * src[off + xx];
                    }
                    dst[off + x] = (float)sum;
                }
            });
        }

        private static void ConvolveY(float[] src, float[] dst, int w, int h, float[] kernel, int radius,
            CancellationToken token)
        {
            Parallel.For(0, h, y =>
            {
                if ((y & 15) == 0) token.ThrowIfCancellationRequested();
                int off = y * w;
                for (int x = 0; x < w; x++)
                {
                    double sum = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int yy = Mirror(y + k, h);
                        sum += kernel[k + radius] * src[yy * w + x];
                    }
                    dst[off + x] = (float)sum;
                }
            });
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

        /// <summary>供后续诊断/测试计算特定尺度噪声增益。</summary>
        internal static double ComputeScaleNoiseGain(double sigma)
        {
            Kernel1D k = BuildKernel(sigma);
            return sigma * sigma * k.NormD2 * k.NormG;
        }
    }
}
