using HalconDotNet;
using System;
using System.Windows.Forms;
using ViewROI;

namespace Plugin.EdgeDamage.Services
{
    /// <summary>EdgeDamage 的 ROI 显示适配器：薄封装 RoiViewSession，支持单个旋转矩形 ROI 的交互编辑。</summary>
    public sealed class HalconViewRoiAdapter : IDisposable
    {
        private readonly RoiViewSession session;

        public HalconViewRoiAdapter(HWindowControl windowControl, bool enableRoi)
        {
            // A 类插件沿用旧版 != null 语义：有待建 ROI 时点击创建，否则选择/拖动。
            session = new RoiViewSession(windowControl, enableRoi);
        }

        public event Action<int> RoiChanged
        {
            add { session.RoiChanged += value; }
            remove { session.RoiChanged -= value; }
        }

        public event Action Redraw
        {
            add { session.Redraw += value; }
            remove { session.Redraw -= value; }
        }

        public HWindow HalconWindow { get { return session.HalconWindow; } }
        public HWndCtrl ViewCtrl { get { return session.ViewCtrl; } }
        public ROIController RoiController { get { return session.RoiController; } }

        public void SetRoiOperate(bool enabled)
        {
            session.SetRoiOperate(enabled);
        }

        public void ShowImage(HObject hoImage, bool fit)
        {
            session.ShowImage(hoImage, fit);
        }

        public void FitImage()
        {
            session.FitImage();
        }

        public void ClearRoi()
        {
            session.ClearRoi();
        }

        public void Repaint()
        {
            session.Repaint();
        }

        /// <summary>创建或刷新一个旋转矩形 ROI（角度为度，Length1/Length2 为半长/半宽）。</summary>
        public void EnsureRectangle2Roi(double centerRow, double centerCol, double angleDeg, double length1, double length2)
        {
            session.RoiController.reset();
            RoiGeometry geometry = new RoiGeometry
            {
                Shape = RoiShapeKind.Rectangle2,
                CenterRow = centerRow,
                CenterCol = centerCol,
                AngleDeg = angleDeg,
                Length1 = Math.Max(1, length1),
                Length2 = Math.Max(1, length2)
            };
            ROI roi = RoiBinding.CreateRoi(geometry);
            if (roi == null) return;
            session.RoiController.ROIList.Add(roi);
            session.RoiController.activeROIidx = 0;
            session.Repaint();
        }

        /// <summary>读取当前激活旋转矩形 ROI 的参数。</summary>
        public bool TryGetRectangle2Roi(out double centerRow, out double centerCol, out double angleDeg, out double length1, out double length2)
        {
            centerRow = centerCol = angleDeg = length1 = length2 = 0;

            ROI roi = session.RoiController.getActiveROI();
            if (roi == null && session.RoiController.ROIList.Count > 0)
                roi = session.RoiController.ROIList[0] as ROI;
            if (roi == null) return false;

            RoiGeometry geometry = RoiBinding.ReadRoi(roi);
            if (geometry == null || geometry.Shape != RoiShapeKind.Rectangle2) return false;

            centerRow = geometry.CenterRow;
            centerCol = geometry.CenterCol;
            angleDeg = geometry.AngleDeg;
            length1 = geometry.Length1;
            length2 = geometry.Length2;
            return true;
        }

        public string GetMouseText(HMouseEventArgs e)
        {
            return session.GetMouseText(e);
        }

        public void Dispose()
        {
            session.Dispose();
        }
    }
}
