using HalconDotNet;
using System;
using System.Collections.Generic;
using System.Xml.Serialization;

namespace Plugin.EdgeDamage.Models
{
    /// <summary>单个破损点：所属 ROI、图像坐标与到基准直线的距离。</summary>
    public sealed class EdgeDamageBrokenPoint
    {
        public int RoiIndex { get; set; }
        public double Row { get; set; }
        public double Col { get; set; }
        public double Distance { get; set; }
    }

    /// <summary>单个 ROI 的检测结果摘要。</summary>
    public sealed class EdgeDamageRoiResult
    {
        public int RoiIndex { get; set; }
        public int EdgePointCount { get; set; }
        public int BrokenCount { get; set; }
        public double LineStartRow { get; set; }
        public double LineStartCol { get; set; }
        public double LineEndRow { get; set; }
        public double LineEndCol { get; set; }
    }

    /// <summary>边缘破损检测算法输出（临时结果，写回参数类后由调用方释放）。</summary>
    public sealed class EdgeDamageResult : IDisposable
    {
        public bool Success { get; set; }
        public bool IsOK { get; set; }
        public string Message { get; set; } = string.Empty;
        public long ElapsedMs { get; set; }
        public int EdgePointCount { get; set; }
        public List<EdgeDamageBrokenPoint> BrokenPoints { get; } = new List<EdgeDamageBrokenPoint>();
        public List<EdgeDamageRoiResult> RoiResults { get; } = new List<EdgeDamageRoiResult>();

        [XmlIgnore]
        public HObject ResultImage { get; set; }

        [XmlIgnore]
        public HObject FitLines { get; set; }

        [XmlIgnore]
        public HObject BrokenPointsXld { get; set; }

        [XmlIgnore]
        public HObject EdgePointsXld { get; set; }

        [XmlIgnore]
        public HObject RoiContours { get; set; }

        public void Dispose()
        {
            ResultImage?.Dispose();
            ResultImage = null;
            FitLines?.Dispose();
            FitLines = null;
            BrokenPointsXld?.Dispose();
            BrokenPointsXld = null;
            EdgePointsXld?.Dispose();
            EdgePointsXld = null;
            RoiContours?.Dispose();
            RoiContours = null;
        }
    }
}
