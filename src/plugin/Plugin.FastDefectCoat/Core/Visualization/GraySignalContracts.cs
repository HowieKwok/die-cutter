using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Visualization
{
    /// <summary>核心信号帧：工作尺度灰度、有效掩膜、局部噪声与列剖面，供结构层与剖面通道共享。</summary>
    internal sealed class GraySignalFrame
    {
        public int Width;
        public int Height;
        public bool[] Valid;
        public float[] WorkGray;
        public float[] LocalNoise;
        public float[] ColumnProfile;
    }

    /// <summary>
    /// 方向无关的二维结构帧（工作分辨率）：
    /// 脊线层与斑层分开保存，带符号响应以局部噪声单位标定后映射为 z 尺度；
    /// 方向使用切线 cos2θ/sin2θ 存储以避免 0°/180° 跳变。
    /// </summary>
    internal sealed class GrayStructureFrame
    {
        public int Width;
        public int Height;
        public float[] LineZ;
        public float[] BlobZ;
        public float[] CombinedZ;
        public float[] LineHeight;
        public float[] BlobHeight;
        public float[] CombinedHeight;
        public float[] LineContrastGray;
        public float[] BlobContrastGray;
        public float[] OrientationCos2;
        public float[] OrientationSin2;
        public float[] Coherence;
        public float[] SupportLength;
        public float[] SupportRatio;
        public byte[] LineScale;
        public byte[] BlobScale;
        public byte[] DominantType;
        public sbyte[] Polarity;
        public float[] LocalNoise;
        /// <summary>v3 原生统一尺度空间输出：粗尺度响应（含门限增益）、统一响应场、统一高度与粗尺度索引。</summary>
        public float[] UnifiedCoarseZ;
        public float[] UnifiedZ;
        public float[] UnifiedHeight;
        public byte[] UnifiedDogScale;
        /// <summary>本帧是否由原生 v3 产出统一尺度空间数组（复用工作区时避免误用上一帧残留）。</summary>
        public bool HasNativeUnified;
    }

    /// <summary>结构帧聚合到判定网格后的结构化证据，供区域生长、所有权仲裁和诊断使用。</summary>
    internal sealed class GrayStructureGrid
    {
        public int Width;
        public int Height;
        public float[,] LineHeight;
        public float[,] BlobHeight;
        public float[,] LineContrast;
        public float[,] BlobContrast;
        public float[,] OrientationCos2;
        public float[,] OrientationSin2;
        public float[,] Coherence;
        public float[,] SupportLength;
        public float[,] SupportRatio;
        public float[,] LineScale;
        public float[,] BlobScale;
        public byte[,] DominantType;
        public sbyte[,] Polarity;
        public bool[,] HasStructure;
        /// <summary>统一尺度空间粗尺度斑证据（旧手工/合成数据可为 null）。</summary>
        public float[,] CoarseBlobHeight;
        public float[,] CoarseBlobContrast;
        public float[,] CoarseBlobScale;
        public bool[,] HasCoarseBlob;
    }

    /// <summary>核心剖面通道证据：ROI 分位与一维竖向条带/贴边背景暗带区段。</summary>
    internal sealed class GrayProfileEvidence
    {
        public bool HasRoiGrayStats;
        public float RoiGrayP5;
        public float RoiGrayP75;
        public float RoiGrayP95;
        public List<GrayProfileSliverRun> SliverRuns;
        public List<GrayProfileBandRun> BackgroundBandRuns;
        /// <summary>ROI 左/右边界列切入暗背景（边界列灰度低于主体列剖面中位数一半且构成暗偏差）：该侧保护带内二维结构响应属边界过渡伪响应。</summary>
        public bool LeftBoundaryBackground;
        public bool RightBoundaryBackground;
    }

    /// <summary>一次特征分析携带的统一信号集合。</summary>
    internal sealed class GraySignalResult
    {
        public GraySignalFrame Signal;
        public GrayStructureFrame Structure;
        public GrayProfileEvidence Profile;
    }
}
