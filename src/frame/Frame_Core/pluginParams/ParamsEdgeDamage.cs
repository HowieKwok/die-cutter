using HalconDotNet;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Xml.Serialization;
using YYSD.UICore.Control;

namespace Frame_Core.pluginParams
{
    /// <summary>
    /// 边缘破损检测参数：在旋转矩形 ROI 内抓边、拟合基准直线，找出到基准直线距离超出设定范围的破损点。
    /// </summary>
    [Serializable]
    public class ParamsEdgeDamage : PluginParamsBase
    {
        [NonSerialized]
        [XmlIgnore]
        public HObject ho_Image;

        [ShowTextAttribute("判断是否启用")]
        [Description("判断是否启用")]
        public bool m_bIsEnable = true;

        [ShowTextAttribute("超时时间")]
        [Description("超时时间，单位ms")]
        public int m_nOverTime = 1000;

        [ShowTextAttribute("显示ViewROI")]
        [Description("是否显示ViewROI编辑框")]
        public bool m_bShowViewRoi = true;

        [ShowTextAttribute("启用位置跟随")]
        [Description("启用Base到Current的位置跟随")]
        public bool m_bUsePositionFollow = false;

        [ShowTextAttribute("对比度阈值")]
        [Description("抓边对比度阈值（HALCON measure_pos threshold）")]
        public double m_fMeasureThreshold = 10.0;

        [ShowTextAttribute("平滑Sigma")]
        [Description("抓边平滑系数（HALCON measure_pos sigma，最小0.4）")]
        public double m_fMeasureSigma = 1.0;

        [ShowTextAttribute("边缘极性")]
        [Description("0=任意(all)，1=由暗到亮(positive)，2=由亮到暗(negative)")]
        public int m_nEdgePolarity = 0;

        [ShowTextAttribute("边缘选取")]
        [Description("0=第一个(first)，1=最后一个(last)")]
        public int m_nEdgeSelect = 0;

        [ShowTextAttribute("采样间隔")]
        [Description("沿边缘方向采样间隔，单位像素")]
        public double m_fPointInterval = 5.0;

        [ShowTextAttribute("拟合剔除距离")]
        [Description("迭代拟合基准直线时剔除离群点的距离阈值，单位像素")]
        public double m_fFitMaxDistance = 2.0;

        [ShowTextAttribute("破损距离下限")]
        [Description("边缘点到基准直线距离小于该值判为破损点")]
        public double m_fMinPointDistance = 0.0;

        [ShowTextAttribute("破损距离上限")]
        [Description("边缘点到基准直线距离大于该值判为破损点")]
        public double m_fMaxPointDistance = 5.0;

        public double m_fBaseRow = 0;
        public double m_fBaseCol = 0;
        public double m_fBaseAngle = 0;
        public double m_fCurrentRow = 0;
        public double m_fCurrentCol = 0;
        public double m_fCurrentAngle = 0;

        [ShowTextAttribute("检测ROI列表")]
        [Description("多个旋转矩形检测ROI")]
        public List<EdgeDamageRoiParam> m_lRoiParams = new List<EdgeDamageRoiParam>();

        [NonSerialized]
        [XmlIgnore]
        public HObject m_ho_OutResultImage;

        [NonSerialized]
        [XmlIgnore]
        public HObject m_ho_OutFitLines;

        [NonSerialized]
        [XmlIgnore]
        public HObject m_ho_OutBrokenPoints;

        [NonSerialized]
        [XmlIgnore]
        public HObject m_ho_OutEdgePoints;

        [NonSerialized]
        [XmlIgnore]
        public HObject m_ho_OutRoiContours;

        [NonSerialized]
        [XmlIgnore]
        public List<EdgeDamageBrokenPointParam> m_lOutBrokenPoints = new List<EdgeDamageBrokenPointParam>();

        [NonSerialized]
        [XmlIgnore]
        public List<EdgeDamageRoiResultParam> m_lOutRoiResults = new List<EdgeDamageRoiResultParam>();

        [NonSerialized]
        [XmlIgnore]
        public int m_nBrokenCount = 0;

        [NonSerialized]
        [XmlIgnore]
        public bool m_bIsOK = false;

        [NonSerialized]
        [XmlIgnore]
        public bool m_bIsFind = false;

        public ParamsEdgeDamage()
        {
            m_lRoiParams.Add(new EdgeDamageRoiParam());
        }
    }

    /// <summary>
    /// 旋转矩形检测 ROI。CenterRow/CenterCol 为中心，AngleDeg 为角度（度），Length1/Length2 为半长/半宽，
    /// 语义与 ViewROI 的 ROIRectangle2 一致：Length1 沿边缘方向，Length2 为垂直于边缘的测量半宽。
    /// </summary>
    [Serializable]
    public class EdgeDamageRoiParam : XmlSerializationOperation
    {
        public int m_nDisplayNo = 1;
        public bool m_bIsEnable = true;
        public string m_strRoiName = "检测ROI";
        public double m_fCenterRow = 100;
        public double m_fCenterCol = 200;
        public double m_fAngleDeg = 0;
        public double m_fLength1 = 100;
        public double m_fLength2 = 20;
    }

    [Serializable]
    public class EdgeDamageBrokenPointParam : XmlSerializationOperation
    {
        public int m_nRoiIndex = 0;
        public double m_fRow = 0;
        public double m_fCol = 0;
        public double m_fDistance = 0;
    }

    [Serializable]
    public class EdgeDamageRoiResultParam : XmlSerializationOperation
    {
        public int m_nRoiIndex = 0;
        public int m_nEdgePointCount = 0;
        public int m_nBrokenCount = 0;
        public double m_fLineStartRow = 0;
        public double m_fLineStartCol = 0;
        public double m_fLineEndRow = 0;
        public double m_fLineEndCol = 0;
    }
}
