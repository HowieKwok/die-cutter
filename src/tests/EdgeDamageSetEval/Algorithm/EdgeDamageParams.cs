using HalconDotNet;
using System;
using System.Collections.Generic;
using System.Xml.Serialization;

namespace Plugin.EdgeDamage.Models
{
    /// <summary>边缘极性：all / positive（由暗到亮）/ negative（由亮到暗）。</summary>
    public enum EdgePolarity
    {
        All = 0,
        Positive = 1,
        Negative = 2
    }

    /// <summary>边缘选取：沿测量方向取第一个或最后一个边缘点。</summary>
    public enum EdgeSelect
    {
        First = 0,
        Last = 1
    }

    /// <summary>算法运行时使用的旋转矩形 ROI（Length1/Length2 为半长/半宽，AngleDeg 为 ViewROI 角度）。</summary>
    public sealed class EdgeDamageRoi
    {
        public bool Enabled { get; set; } = true;
        public int Index { get; set; }
        public string Name { get; set; } = "检测ROI";
        public double CenterRow { get; set; }
        public double CenterCol { get; set; }
        public double AngleDeg { get; set; }
        public double Length1 { get; set; } = 100;
        public double Length2 { get; set; } = 20;

        public EdgeDamageRoi Clone()
        {
            return (EdgeDamageRoi)MemberwiseClone();
        }
    }

    /// <summary>边缘破损检测算法输入（运行时 DTO，不参与 XML 保存）。</summary>
    [Serializable]
    public class EdgeDamageParams
    {
        [NonSerialized]
        [XmlIgnore]
        public HObject InputImage;

        public bool EnablePositionFollow { get; set; }
        public double MeasureThreshold { get; set; } = 10.0;
        public double MeasureSigma { get; set; } = 1.0;
        public EdgePolarity Polarity { get; set; } = EdgePolarity.All;
        public EdgeSelect Select { get; set; } = EdgeSelect.First;
        public double PointInterval { get; set; } = 5.0;

        public double FitMaxDistance { get; set; } = 2.0;
        public double MinPointDistance { get; set; } = 0.0;
        public double MaxPointDistance { get; set; } = 5.0;

        public double BaseRow { get; set; }
        public double BaseCol { get; set; }
        public double BaseAngle { get; set; }
        public double CurrentRow { get; set; }
        public double CurrentCol { get; set; }
        public double CurrentAngle { get; set; }

        public List<EdgeDamageRoi> Rois { get; set; } = new List<EdgeDamageRoi>();
    }
}
