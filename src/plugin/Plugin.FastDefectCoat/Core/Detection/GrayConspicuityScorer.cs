using System;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 评分映射基础层：
    /// - 现行曲线为近比例单调映射 MapProportionalVToScore（默认 Vsaturation=10：x=V/Vsat≤0.9 时 score=x，
    ///   顶部 0.9~0.999 连续软饱和，无中段陡跳）；V=1→0.10、V=2→0.20、V=5→0.50、V=9→0.90；
    /// - 旧 Naka–Rushton 三次曲线仅保留为 MapLegacyVToScore，用于历史 XML 分数阈值迁移；
    /// - 二维统一响应 z 与剖面来源强度比均先换算为“相对内部检测门限的幅值倍数 V”，
    ///   再由综合明显度评分层叠加尺寸因子后映射为 score。
    /// </summary>
    public static class GrayConspicuityScorer
    {
        /// <summary>历史曲线半分数幅值（仅旧曲线/迁移使用）。</summary>
        public const double HalfScoreV = 2.0;
        /// <summary>历史曲线形状指数（仅旧曲线/迁移使用）。</summary>
        public const double ShapePower = 3.0;
        /// <summary>现行近比例曲线默认饱和参考幅值（V=Vsat 对应线性端点；0.9*Vsat 处开始软饱和）。</summary>
        public const double DefaultScoreVSaturation = 10.0;
        /// <summary>线性区上限比例：x≤该值为严格线性 score=x，之上连续软饱和到 0.999。</summary>
        public const double ScoreLinearFraction = 0.9;
        /// <summary>候选分数上限（与显示规则保持一致，永不为 1）。</summary>
        public const double ScoreCap = GrayHillDetectionParams.MaxCandidateScore;

        /// <summary>幅值相对门限倍数：V = (|Δ|/σ) / (|Δ|/σ)_门限；非法/非正返回 0。</summary>
        public static double ComputeV(double amplitude, double threshold)
        {
            if (double.IsNaN(amplitude) || amplitude <= 0) return 0;
            if (double.IsNaN(threshold) || double.IsInfinity(threshold) || threshold <= 0) return 0;
            return amplitude / threshold;
        }

        /// <summary>现行 V→score：默认 Vsaturation=10 的近比例+顶部软饱和映射。</summary>
        public static double MapVToScore(double v)
        {
            return MapProportionalVToScore(v, DefaultScoreVSaturation);
        }

        /// <summary>近比例软饱和映射：x=v/vSat≤0.9 时 score=x；x&gt;0.9 时 C1 连续软饱和并钳位 0.999。</summary>
        public static double MapProportionalVToScore(double v, double vSat)
        {
            if (double.IsNaN(v) || v <= 0) return 0;
            if (double.IsPositiveInfinity(v)) return ScoreCap;
            if (double.IsNaN(vSat) || double.IsInfinity(vSat) || vSat <= 1e-6) vSat = DefaultScoreVSaturation;
            double x = v / vSat;
            if (x <= ScoreLinearFraction)
                return x >= ScoreCap ? ScoreCap : x;
            double range = ScoreCap - ScoreLinearFraction;
            double s = ScoreLinearFraction + range * (1.0 - Math.Exp(-(x - ScoreLinearFraction) / range));
            if (double.IsNaN(s) || s >= ScoreCap) return ScoreCap;
            return s;
        }

        /// <summary>旧 Naka–Rushton 曲线 V³/(V³+2³)：仅历史 XML 阈值迁移/对照使用。</summary>
        public static double MapLegacyVToScore(double v)
        {
            if (double.IsNaN(v) || v <= 0) return 0;
            if (double.IsInfinity(v)) return ScoreCap;
            double p = Math.Pow(v, ShapePower);
            if (double.IsNaN(p) || double.IsInfinity(p)) return ScoreCap;
            double s = p / (p + Math.Pow(HalfScoreV, ShapePower));
            if (double.IsNaN(s)) return ScoreCap;
            return s >= ScoreCap ? ScoreCap : s;
        }

        /// <summary>旧曲线 score 反推 V（仅历史阈值迁移使用）；非法/非正返回 0。</summary>
        public static double LegacyScoreToV(double score)
        {
            if (double.IsNaN(score) || score <= 0) return 0;
            if (score > 0.998999999) score = 0.998999999;
            double p = Math.Pow(HalfScoreV, ShapePower) * score / Math.Max(1e-12, 1.0 - score);
            return Math.Pow(p, 1.0 / ShapePower);
        }

        /// <summary>直接由幅值与门限计算现行显著性分数。</summary>
        public static double ScoreFromAmplitude(double amplitude, double threshold)
        {
            return MapVToScore(ComputeV(amplitude, threshold));
        }

        /// <summary>统一物理观测量：候选掩码内 极性×结构归一化响应 z 的峰值（山丘/弱斑共用同一口径）。</summary>
        internal static double ComputeUnifiedZ(MaskRun[] runs, bool isLight, float[] response,
            bool[] valid, int workW, int workH)
        {
            if (runs == null || runs.Length == 0 || response == null || workW <= 0 || workH <= 0) return 0;
            double sign = isLight ? 1.0 : -1.0;
            int total = workW * workH;
            double peak = 0;
            for (int i = 0; i < runs.Length; i++)
            {
                MaskRun run = runs[i];
                if (run.Row < 0 || run.Row >= workH) continue;
                int c1 = run.Col1 < 0 ? 0 : run.Col1;
                int c2 = run.Col2 >= workW ? workW - 1 : run.Col2;
                if (c2 < c1) continue;
                int off = run.Row * workW;
                for (int x = c1; x <= c2; x++)
                {
                    int idx = off + x;
                    if (idx < 0 || idx >= total || idx >= response.Length) continue;
                    if (valid != null && (idx >= valid.Length || !valid[idx])) continue;
                    double e = sign * response[idx];
                    if (double.IsNaN(e) || double.IsInfinity(e) || e <= peak) continue;
                    peak = e;
                }
            }
            return peak;
        }
    }
}
