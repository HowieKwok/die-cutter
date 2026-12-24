using DefectRuleClassifier.Core.Models;
using Frame_Core;
using Frame_Core.pluginParams;
using FrameCommunity.公共类;
using HalconDotNet;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Xml.Serialization;

namespace Plugin.FastDefectCoat.Models
{
    /// <summary>
    /// 快速缺陷检测插件独立参数。
    /// 与共享 ParamsDefectCoat 完全独立，只保存 FastDefectCoat 自己的 ROI、三维检测与特征规则分类配置。
    /// 旧阈值、分区、ONNX 分类与 AI 分类参数不在此类中，避免影响其他涂布缺陷检测插件。
    /// </summary>
    [Serializable]
    public sealed class ParamsFastDefectCoat : PluginParamsBase
    {
        #region 运行输入

        /// <summary>输入图像。宿主运行时写入，插件只读取，不拥有释放权除非 OwnsInputImage=true。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("输入图像（运行时）")]
        public HObject ho_Image;

        /// <summary>输入图像是否由本插件加载并拥有释放权。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("输入图像是否由本模块创建并拥有释放权")]
        public bool OwnsInputImage;

        #endregion

        #region 运行输出

        /// <summary>实际参与检测的检测区域 ROI。运行后由插件回写，供界面和宿主读取。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("实际参与检测的检测区域ROI")]
        public HObject ho_DetectRegion;

        /// <summary>全部候选缺陷合并区域。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("全部候选缺陷合并区域")]
        public HObject ho_ResultRegion;

        /// <summary>已分类缺陷合并区域。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("已分类缺陷区域")]
        public HObject ho_ClassifiedRegion;

        /// <summary>未分类缺陷合并区域。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("未分类缺陷区域")]
        public HObject ho_UnclassifiedRegion;

        /// <summary>已命中类别但尺寸判定未达要求的合并区域。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("已命中类别但尺寸判定未达要求的区域")]
        public HObject ho_NotMeetRegion;

        /// <summary>屏蔽 ROI 合并区域。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("屏蔽ROI合并区域")]
        public HObject ho_MaskRoiRegion;

        /// <summary>预处理/检测叠加图使用的灰度图。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("预处理后的灰度图")]
        public HObject ho_PreprocessImage;

        /// <summary>暗缺陷区域（按山丘高度负向单元合并），用于叠加显示。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("暗缺陷区域")]
        public HObject ho_DarkRegion;

        /// <summary>亮缺陷区域（按山丘高度正向单元合并），用于叠加显示。</summary>
        [NonSerialized]
        [XmlIgnore]
        [Description("亮缺陷区域")]
        public HObject ho_LightRegion;

        /// <summary>最终缺陷结果列表。运行态集合不写入 XML。</summary>
        [XmlIgnore]
        [Description("最终缺陷结果列表")]
        public ObservableCollection<NgDefectResult> NgResults { get; set; } = new ObservableCollection<NgDefectResult>();

        /// <summary>最近一次检测实际采用的 ROI 灰度基准（运行时字段，不写入 XML）。</summary>
        [XmlIgnore]
        [Description("最近一次检测实际采用的ROI灰度基准（运行时）")]
        public double EffectiveRoiBrightnessGray { get; set; } = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;

        #endregion

        #region 模块入口与分类开关

        /// <summary>
        /// 是否启用特征值规则分类与二次筛选：旧 XML 兼容保留字段，界面已移除，
        /// 固定启用（setter 忽略写入）。
        /// </summary>
        [Description("是否启用特征值分类（旧配置兼容保留，固定启用）")]
        public bool EnableFeatureRuleClassify
        {
            get => true;
            set { }
        }

        /// <summary>特征值分类规则文件路径。分类规则明细独立保存，本参数只保存入口路径。</summary>
        [Description("分类规则文件路径")]
        public string RuleConfigPath { get; set; } = "";

        /// <summary>ROI 类型显示文本，保留给界面绑定和旧参数兼容。</summary>
        [Description("ROI类型显示文本")]
        public string RoiType { get; set; } = "矩形ROI";

        /// <summary>默认缺陷名称。</summary>
        [Description("默认缺陷名称")]
        public string SelectedDefectName { get; set; } = "默认缺陷";

        /// <summary>模块说明文本。</summary>
        [Description("模块说明文本")]
        public string LabelDescription { get; set; } = "三维统计检测主流程 + 特征值规则分类与二次筛选。";

        /// <summary>检测预处理摘要信息。</summary>
        [Description("预处理调试信息")]
        public string PreprocessInfo { get; set; } = "预处理：--";

        #endregion

        #region ROI 与位置跟随

        /// <summary>当前 ViewROI 编辑对象：检测 ROI 或屏蔽 ROI。</summary>
        [Description("当前ViewROI编辑对象")]
        public RoiEditRole EditRole { get; set; } = RoiEditRole.Local;

        /// <summary>检测范围模式。</summary>
        [Description("检测范围模式")]
        public DetectRangeMode DetectMode { get; set; } = DetectRangeMode.LocalRoi;

        /// <summary>是否启用检测区域 ROI；关闭时退化为全图检测。</summary>
        [Description("是否启用检测区域ROI")]
        public bool EnableLocalRoi { get; set; } = true;

        /// <summary>是否启用屏蔽 ROI。</summary>
        [Description("是否启用屏蔽ROI")]
        public bool EnableMaskRoi { get; set; } = true;

        /// <summary>是否在主图显示 ViewROI 控制框。</summary>
        [Description("是否在主图显示ViewROI控制框")]
        public bool ShowViewRoi { get; set; } = true;

        /// <summary>是否启用位置跟随。启用后按基准位姿与当前位姿做刚性平移/旋转。</summary>
        [Description("是否启用位置跟随")]
        public bool EnablePositionFollow { get; set; }

        /// <summary>检测区域 ROI，统一使用 Rectangle1。</summary>
        [Description("检测区域ROI")]
        public CoatRoiParam LocalRoi { get; set; } = new CoatRoiParam
        {
            Index = 1,
            Name = "检测区域ROI",
            Shape = RoiShapeType.Rectangle1,
            Row1 = 140,
            Col1 = 90,
            Row2 = 460,
            Col2 = 510,
            CenterRow = 300,
            CenterCol = 300,
            Angle = 0,
            Length1 = 160,
            Length2 = 210
        };

        /// <summary>屏蔽 ROI 列表，运行时合并为 ho_MaskRoiRegion。</summary>
        [XmlArrayItem("CoatRoiParam", typeof(CoatRoiParam))]
        [Description("屏蔽ROI列表")]
        public ObservableCollection<CoatRoiParam> MaskRois { get; set; } = new ObservableCollection<CoatRoiParam>();

        /// <summary>位置跟随基准行坐标。</summary>
        [Description("位置跟随基准行坐标")]
        public double BaseRow { get; set; }

        /// <summary>位置跟随基准列坐标。</summary>
        [Description("位置跟随基准列坐标")]
        public double BaseCol { get; set; }

        /// <summary>位置跟随基准角度，单位度。</summary>
        [Description("位置跟随基准角度(度)")]
        public double BaseAngle { get; set; }

        /// <summary>当前产品定位行坐标。</summary>
        [Description("当前产品定位行坐标")]
        public double CurrentRow { get; set; }

        /// <summary>当前产品定位列坐标。</summary>
        [Description("当前产品定位列坐标")]
        public double CurrentCol { get; set; }

        /// <summary>当前产品定位角度，单位度。</summary>
        [Description("当前产品定位角度(度)")]
        public double CurrentAngle { get; set; }

        #endregion

        #region 像素单位

        /// <summary>横向像素单量，单位 mm/pixel。</summary>
        [Description("横向像素单量(mm/pixel)")]
        public double PixelToMmH { get; set; } = 1;

        /// <summary>纵向像素单量，单位 mm/pixel。</summary>
        [Description("纵向像素单量(mm/pixel)")]
        public double PixelToMmV { get; set; } = 1;

        #endregion

        #region 判定标准

        /// <summary>三维统计网格最大边格数（兼容旧 XML 保留字段；插件固定使用默认网格 128）。</summary>
        [Description("三维统计网格最大边格数")]
        public int HillGridSize
        {
            get => GraySurfaceNormalizer.DefaultMaxGridSize;
            set { }
        }

        /// <summary>
        /// 判定分数（检测分数）：范围 0.01~1，默认 0.075。
        /// 综合明显度：V_eff = 原始对比度 V（z/8.55 或剖面强度比）× 尺寸软因子（0.75~1.35），
        /// 按近比例软饱和映射 score（Vsat=10：V=1→0.10、V=2→0.20、V=5→0.50、V=9→0.90、上限0.999）。
        /// 内部检测阈值固定，本值只做最终 score≥S 切点；旧曲线 XML 默认值加载时迁移为新默认，显式旧阈值按旧曲线反推 V 后映射。
        /// </summary>
        [Description("检测分数")]
        public double ObviousnessThreshold { get; set; } = GrayHillDetectionParams.DefaultObviousnessThreshold;

        /// <summary>评分曲线版本（缺省 0=旧曲线 XML；保存时更新为当前版本，用于旧 XML 检测分数默认值迁移）。</summary>
        [Description("评分曲线版本（自动维护）")]
        public int ScoreCurveVersion { get; set; }

        /// <summary>
        /// 高级检测参数（开发调试）：随主参数 XML 一并保存；旧 XML 缺省该节点时保持默认值。
        /// </summary>
        [Description("高级检测参数（开发调试）")]
        public AdvancedDetectionParams AdvancedDetection { get; set; } = new AdvancedDetectionParams();

        /// <summary>旧评分曲线 XML 的检测分数迁移（旧默认 0.50/0.15/0.10→0.075；显式旧阈值按旧曲线反推 V 映射；幂等）。</summary>
        public void MigrateLegacyScoreCurve()
        {
            if (ScoreCurveVersion >= GrayHillDetectionParams.CurrentScoreCurveVersion) return;
            ObviousnessThreshold = GrayHillDetectionParams.MigrateLegacyObviousnessThreshold(
                ObviousnessThreshold, ScoreCurveVersion);
            ScoreCurveVersion = GrayHillDetectionParams.CurrentScoreCurveVersion;
        }

        /// <summary>
        /// 灰度均值：旧 XML 兼容保留字段，界面隐藏且不再影响生产阈值缩放；
        /// 检测内部仍按 ROI 有效像素稳健中位数自动估计，用于 gray_contrast 特征与暗区/平坦保护；
        /// 阈值缩放改由 ROI 噪声σ基准控制（DefaultRoiNoiseSigma=0.26，±10% 标定回差）。
        /// </summary>
        [Description("灰度均值（旧配置兼容保留，特征基准按ROI中位数自动估计，阈值按噪声σ缩放）")]
        public double RoiBrightnessGray { get; set; } = GrayAnomalyEnhancer.DefaultRoiBrightnessGray;

        /// <summary>
        /// 最小候选面积(mm²)：旧 XML 兼容保留字段，界面已移除；
        /// 检测阶段改由分类规则配置 FastRuleConfig.MinCandidateArea 控制。
        /// </summary>
        [Description("最小候选面积(mm²)（旧配置兼容保留，以分类规则配置为准）")]
        public double MinCandidateArea { get; set; }

        #endregion

        #region 输出释放

        /// <summary>释放运行输出对象与结果列表，不释放输入图像。</summary>
        public void ReleaseOutputHObjects()
        {
            ho_DetectRegion?.Dispose();
            ho_DetectRegion = null;
            ho_ResultRegion?.Dispose();
            ho_ResultRegion = null;
            ho_ClassifiedRegion?.Dispose();
            ho_ClassifiedRegion = null;
            ho_UnclassifiedRegion?.Dispose();
            ho_UnclassifiedRegion = null;
            ho_NotMeetRegion?.Dispose();
            ho_NotMeetRegion = null;
            ho_MaskRoiRegion?.Dispose();
            ho_MaskRoiRegion = null;
            ho_PreprocessImage?.Dispose();
            ho_PreprocessImage = null;
            ho_DarkRegion?.Dispose();
            ho_DarkRegion = null;
            ho_LightRegion?.Dispose();
            ho_LightRegion = null;
            if (NgResults != null)
            {
                foreach (NgDefectResult item in NgResults)
                    item?.Dispose();
                NgResults.Clear();
            }
        }

        /// <summary>仅在输入图像由本模块加载时释放。</summary>
        public void ReleaseOwnedInputImage()
        {
            if (!OwnsInputImage) return;
            ho_Image?.Dispose();
            ho_Image = null;
            OwnsInputImage = false;
        }

        /// <summary>释放运行输出和本模块拥有的输入图像。</summary>
        public void ReleaseOwnedRuntimeHObjects()
        {
            ReleaseOutputHObjects();
            ReleaseOwnedInputImage();
        }

        #endregion
    }
}
