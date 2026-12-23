using System;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 显著性评分曲线基础层（不含面积）：
    /// MapVToScore 保留 Naka–Rushton 曲线 V^n/(V^n+V50^n)（V50=2、n=3，V=1≈0.111，V=2=0.5），
    /// 剖面通道强度比（MapSupplementStrengthToObviousnessScore）与统一响应 z 峰值（MapUnifiedZToScore）共用此曲线。
    /// 二维候选统一使用单一曲线：统一响应场 z 峰值 / (ZRef×0.5)，不再区分山丘/弱斑路线或分数分带。
    /// 检测内部阈值固定，界面判定分数 S 只做 score≥S 切点。
    /// </summary>
    public static class GrayConspicuityScorer
    {
        /// <summary>半分数相对幅值 V50：V=2.0 时 score=0.5（明显缺陷参考点）；检测门限 V=1 对应约 0.111。</summary>
        public const double HalfScoreV = 2.0;

        /// <summary>Naka–Rushton 形状指数 n=3：压低门限附近弱响应，拉大与尖锐强缺陷的区分。</summary>
        public const double ShapePower = 3.0;

        /// <summary>候选分数上限（与显示规则保持一致，永不为 1）。</summary>
        public const double ScoreCap = GrayHillDetectionParams.MaxCandidateScore;

        /// <summary>幅值相对门限倍数：V = (|Δ|/σ) / (|Δ|/σ)_门限；非法/非正返回 0。</summary>
        public static double ComputeV(double amplitude, double threshold)
        {
            if (double.IsNaN(amplitude) || amplitude <= 0) return 0;
            if (double.IsNaN(threshold) || double.IsInfinity(threshold) || threshold <= 0) return 0;
            return amplitude / threshold;
        }

        /// <summary>V 映射为显著性分数：V=0→0，V=V50(2.0)→0.5，严格单调递增，渐近并钳位于 0.999。</summary>
        public static double MapVToScore(double v)
        {
            if (double.IsNaN(v) || v <= 0) return 0;
            if (double.IsInfinity(v)) return ScoreCap;
            double p = Math.Pow(v, ShapePower);
            if (double.IsNaN(p) || double.IsInfinity(p)) return ScoreCap;
            double s = p / (p + Math.Pow(HalfScoreV, ShapePower));
            if (double.IsNaN(s)) return ScoreCap;
            return s >= ScoreCap ? ScoreCap : s;
        }

        /// <summary>直接由幅值与门限计算显著性分数。</summary>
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
