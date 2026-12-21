using System;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 统一显著性/明显度评分层（不含面积）：
    /// 观测量 V = 候选幅值/噪声 相对检测门限的倍数，V=1 恰好位于检测门限；
    /// 各来源门限均按噪声缩放（山丘=局部噪声归一 raw z 门限 ZRef×0.5；弱斑=ROI 噪声缩放响应门限；剖面=噪声缩放灰度门限），
    /// 曲线 score = V^n / (V^n + V50^n)，V50=2.0、n=3：
    /// V=0（灰度极度均匀）→0；V=1（检测门限）≈0.111；V=2→0.5（明显缺陷参考）；V 越大越尖锐，渐近并钳位 0.999。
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
    }
}
