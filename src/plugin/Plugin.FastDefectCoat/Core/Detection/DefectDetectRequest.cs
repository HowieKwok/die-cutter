using Frame_Core.pluginParams;
using Plugin.FastDefectCoat.Core.Visualization;
using FrameCommunity.公共类;
using HalconDotNet;
using System.Collections.Generic;

namespace Plugin.FastDefectCoat.Core.Detection
{
    /// <summary>
    /// 检测器输入请求对象。
    /// Pipeline 从 ParamsFastDefectCoat 拷贝检测所需参数到这里，检测器只依赖该请求。
    /// </summary>
    public sealed class DefectDetectRequest
    {
        /// <summary>输入图像。必须是已初始化的 HObject，检测器内部会转为灰度图。</summary>
        public HObject Image { get; set; }

        /// <summary>检测范围模式。LocalRoi 且启用 LocalRoi 时按局部 ROI，其余按全图。</summary>
        public DetectRangeMode DetectMode { get; set; }

        /// <summary>是否启用检测 ROI。</summary>
        public bool EnableLocalRoi { get; set; }

        /// <summary>是否启用屏蔽 ROI。</summary>
        public bool EnableMaskRoi { get; set; }

        /// <summary>是否启用位置跟随。启用后 ROI/屏蔽 ROI 使用 HALCON 刚性仿射旋转、平移。</summary>
        public bool EnablePositionFollow { get; set; }

        /// <summary>主检测 ROI。当前要求 Rectangle1。</summary>
        public CoatRoiParam LocalRoi { get; set; }

        /// <summary>屏蔽 ROI 列表。每个 ROI 跟随变换后作为三维算法的矩形屏蔽掩码。</summary>
        public IList<CoatRoiParam> MaskRois { get; set; }

        /// <summary>位置跟随基准行坐标，单位 px。</summary>
        public double BaseRow { get; set; }

        /// <summary>位置跟随基准列坐标，单位 px。</summary>
        public double BaseCol { get; set; }

        /// <summary>位置跟随基准角度，单位度。</summary>
        public double BaseAngle { get; set; }

        /// <summary>当前产品定位行坐标，单位 px。</summary>
        public double CurrentRow { get; set; }

        /// <summary>当前产品定位列坐标，单位 px。</summary>
        public double CurrentCol { get; set; }

        /// <summary>当前产品定位角度，单位度。</summary>
        public double CurrentAngle { get; set; }

        /// <summary>横向像素单量，单位 mm/pixel。</summary>
        public double PixelToMmH { get; set; } = 1;

        /// <summary>纵向像素单量，单位 mm/pixel。</summary>
        public double PixelToMmV { get; set; } = 1;

        /// <summary>最小候选面积，单位 mm²；0 表示不筛选（按网格块/矩形面积近似）。</summary>
        public double MinCandidateArea { get; set; }

        /// <summary>三维统计网格最大边格数。</summary>
        public int HillGridSize { get; set; } = 128;

        /// <summary>判定分数 S（0.01~1，默认 0.075）：只做候选综合明显度分数下限过滤，不改写内部检测阈值。</summary>
        public double DetectionScore { get; set; } = GrayHillDetectionParams.DefaultObviousnessThreshold;

        /// <summary>高级检测参数快照（开发调试）；默认值为生产标定口径。</summary>
        public AdvancedDetectionParams Advanced { get; set; } = AdvancedDetectionParams.CreateDefault();

        /// <summary>山丘缺陷标准阈值（默认 0.5），范围 [0,1]；代理到 Advanced 保持单一来源。</summary>
        public double HillStandardThreshold
        {
            get => Advanced.HillStandardThreshold;
            set => Advanced.HillStandardThreshold = value;
        }

        /// <summary>粗尺度匹配滤波（原弱斑 DoG）峰值阈值（默认 0.15；归一化 0.01~1，1=关闭粗尺度补充）；代理到 Advanced。</summary>
        public double WeakSpotPeakThreshold
        {
            get => Advanced.WeakSpotPeakThreshold;
            set => Advanced.WeakSpotPeakThreshold = value;
        }

        /// <summary>
        /// 灰度均值：代表 ROI 典型灰度（19~255，默认 73=标定基准），用于 gray_contrast 特征与暗区/平坦保护。
        /// 请求值恰好为 0（AutoRoiBrightnessGray）时按当前 ROI 有效像素中位数自动估计。
        /// 阈值缩放由 UseNoiseThresholdScale 控制（生产固定启用噪声σ基准）。
        /// </summary>
        public double RoiBrightnessGray { get; set; } = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;

        /// <summary>是否使用 ROI 噪声σ阈值缩放基准（生产固定启用；关闭时回退亮度基准缩放）。</summary>
        public bool UseNoiseThresholdScale { get; set; }

        /// <summary>是否启用检测阶段候选数量硬上限。</summary>
        public bool EnableCandidateCountLimit { get; set; }

        /// <summary>允许生成单个候选的最大数量。</summary>
        public int MaxCandidateCount { get; set; }

        /// <summary>候选数量超限时输出的类别名称。</summary>
        public string OverflowClassName { get; set; }
    }
}
