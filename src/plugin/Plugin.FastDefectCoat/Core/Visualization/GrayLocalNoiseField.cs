using System;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>
    /// 局部噪声与响应下限：用高通残差的局部稳健尺度（均值绝对值 ×1.2533）估计噪声，
    /// 并设置按采集标定的绝对噪声下限，避免平坦区域零噪声把微弱全局漂移放大成高显著性。
    /// </summary>
    internal static class GrayLocalNoiseField
    {
        /// <summary>局部噪声窗口半径（工作像素，15×15）。</summary>
        public const int NoiseWindowRadius = 7;
        /// <summary>局部噪声绝对下限（工作灰度级，按 ROI 亮度系数缩放）。</summary>
        public const double NoiseFloorGray = 0.45;
        /// <summary>高斯噪声平均绝对值到标准差的换算系数 sqrt(pi/2)。</summary>
        private const double MeanAbsToSigma = 1.2533141373155;

        public static void Compute(float[] work, bool[] valid, int w, int h, double brightnessScale,
            GrayStructureWorkspace ws)
        {
            int n = w * h;
            float[] weight = ws.Weight;
            float[] hp = ws.Hp;
            // 3×3 均值高通：排除直流照明影响，保留传感器/量化噪声与局部异常
            GrayIlluminationBaseline.BoxBlurWeighted(work, weight, w, h, 1, ws.TempC, ws.TempA, ws.TempB, ws.TempD);
            double sumAbs = 0;
            int count = 0;
            for (int i = 0; i < n; i++)
            {
                if (!valid[i])
                {
                    hp[i] = 0f;
                    continue;
                }
                float d = work[i] - ws.TempC[i];
                hp[i] = Math.Abs(d);
                sumAbs += hp[i];
                count++;
            }
            double meanAbs = count > 0 ? sumAbs / count : 0;
            // 截断强结构对噪声估计的拉升，使线状缺陷不被自身抬高噪声而削弱
            double clip = Math.Max(2.5 * meanAbs, 0.30);
            float[] absTrim = ws.TempD;
            for (int i = 0; i < n; i++)
                absTrim[i] = valid[i] ? (float)Math.Min(hp[i], clip) : 0f;

            GrayIlluminationBaseline.BoxBlurWeighted(absTrim, weight, w, h, NoiseWindowRadius,
                ws.Noise, ws.TempA, ws.TempB, ws.Hp);

            double floor = Math.Max(0.05, NoiseFloorGray * brightnessScale);
            for (int i = 0; i < n; i++)
            {
                if (!valid[i])
                {
                    ws.Noise[i] = 0f;
                    continue;
                }
                double sigma = ws.Noise[i] * MeanAbsToSigma;
                if (sigma < floor) sigma = floor;
                ws.Noise[i] = (float)sigma;
            }
        }
    }
}
