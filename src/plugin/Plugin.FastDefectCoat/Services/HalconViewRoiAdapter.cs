using Plugin.FastDefectCoat.Models;
using Plugin.FastDefectCoat.Core.Detection;
using DefectRuleClassifier.Core.Models;
using HalconDotNet;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using ViewROI;
using Frame_Core.pluginParams;

namespace Plugin.FastDefectCoat.Services
{
    /// <summary>
    /// 主 HALCON 图像窗口和 ViewROI 的适配器。
    /// 本类负责图像显示、Rectangle1 ROI 读写、运行结果叠加和鼠标灰度信息；
    /// 传入的图像、ROI Region、结果 Region、候选 Region 都只做显示引用，不在本类中 Dispose。
    /// </summary>
    public sealed class HalconViewRoiAdapter : IDisposable
    {
        /// <summary>主图 HALCON 控件，由 WPF WindowsFormsHost 承载。</summary>
        private readonly HWindowControl window;

        /// <summary>ROI 视图会话，统一窗口/控制器接线与释放。</summary>
        private readonly RoiViewSession session;

        /// <summary>ViewROI 窗口控制器，负责缩放、平移、ROI 绘制和重绘事件。</summary>
        private readonly HWndCtrl viewCtrl;

        /// <summary>ViewROI ROI 控制器，内部维护 ROIList 和当前活动 ROI。</summary>
        private readonly ROIController roiController;



        /// <summary>鼠标移动事件委托，保存字段用于 Dispose 时退订。</summary>
        private readonly HMouseEventHandler mouseMoveHandler;

        /// <summary>鼠标按下/抬起事件委托，用于按住查看原图、松开恢复渲染叠加。</summary>
        private readonly HMouseEventHandler mouseDownHandler;
        private readonly HMouseEventHandler mouseUpHandler;

        /// <summary>当前主图引用。该对象来自 Params.ho_Image，本类不拥有释放权。</summary>
        private HObject image;

        /// <summary>实际检测 ROI Region 引用，用于蓝色叠加显示；释放权属于 Params/检测结果。</summary>
        private HObject roiRegion;

        /// <summary>屏蔽 ROI 合并 Region 引用，用于橙色叠加显示；释放权属于 Params/检测结果。</summary>
        private HObject maskRegion;

        /// <summary>候选结果 Region 引用，用于红色叠加显示；释放权属于 Params/检测结果。</summary>
        private HObject resultRegion;

        private sealed class CandidateScoreLabel
        {
            public string Text;
            public string ColorName;
            /// <summary>文字标签左上角坐标（取候选最小外接旋转矩形的轴对齐外框左上角）。</summary>
            public double Row1;
            public double Col1;
            public double CenterRow;
            public double CenterCol;
            /// <summary>候选轮廓的最小面积外接旋转矩形（HALCON smallest_rectangle2 参数，GenRectangle2 直接绘制）。</summary>
            public bool HasRotatedRect;
            public double RectRow;
            public double RectCol;
            public double RectPhi;
            public double RectLength1;
            public double RectLength2;
        }

        /// <summary>候选分数标注快照：结果刷新时生成，绘制时只读，避免线程间访问结果集合。</summary>
        private List<CandidateScoreLabel> scoreLabels;

        /// <summary>当前检测 ROI 扣除屏蔽区后的灰度均值，仅用于鼠标状态栏显示。</summary>
        private HTuple grayMean=0;

        /// <summary>释放标记，防止重复退订事件。</summary>
        private bool disposed;

        /// <summary>批量或后台检测占用期间暂停交互式 HALCON 查询，避免与后台管线并发访问同一 HObject。</summary>
        private bool interactionSuspended;

        /// <summary>后台执行期间暂停叠加层重绘，防止访问正在被释放或重建的结果 Region。</summary>
        private bool redrawSuspended;

        /// <summary>按住鼠标查看原图：仅跳过检测/候选等叠加层绘制，ViewROI 框保持显示和可拖拽。</summary>
        private bool originalOnly;

        /// <summary>是否允许按住鼠标查看原图（批量运行中关闭，暂停/单次/结束后恢复）。</summary>
        private bool originalViewAllowed = true;

        /// <summary>
        /// 创建主图窗口适配器并启用 ViewROI 操作。
        /// 构造时只创建控制器和事件绑定，不读取图像，也不改变业务参数。
        /// </summary>
        public HalconViewRoiAdapter(HWindowControl windowControl)
        {
            // RoiViewSession 负责窗口与控制器接线；本适配器保留图像、ROI 读写与叠加逻辑。
            session = new RoiViewSession(windowControl, true);
            window = session.WindowControl;
            viewCtrl = session.ViewCtrl;
            roiController = session.RoiController;

            mouseMoveHandler = OnMouseMove;
            mouseDownHandler = OnMouseDown;
            mouseUpHandler = OnMouseUp;
            session.Redraw += OnRedraw;
            session.RoiChanged += OnRoiChanged;
            window.HMouseMove += mouseMoveHandler;
            window.HMouseDown += mouseDownHandler;
            window.HMouseUp += mouseUpHandler;
        }

        /// <summary>ROI 被创建、拖动或更新时触发，ViewModel 负责把 Rectangle1 四坐标写回参数。</summary>
        public event Action RoiChanged;

        /// <summary>鼠标移动时触发，向 ViewModel 输出 Row/Col/Gray 和灰度均值文本。</summary>
        public event Action<HalconMouseInfoArgs> MouseMoved;

        /// <summary>暴露底层 HALCON 控件，供极少数外层需要访问控件对象的场景使用。</summary>
        public HWindowControl Window => window;

        /// <summary>设置交互暂停状态：暂停时关闭 ViewROI 拖拽并忽略鼠标/ROI 的 HALCON 查询。</summary>
        public void SetInteractionSuspended(bool suspended)
        {
            if (disposed || interactionSuspended == suspended) return;
            interactionSuspended = suspended;
            // 进入挂起时清掉按住查看原图状态，避免批量期间卡在原图模式
            if (suspended) SetOriginalMode(false);
            session.SetRoiOperate(!suspended);
        }

        /// <summary>设置是否允许按住鼠标查看原图；关闭时立即退出原图模式恢复叠加层。</summary>
        public void SetOriginalViewEnabled(bool enabled)
        {
            if (disposed || originalViewAllowed == enabled) return;
            originalViewAllowed = enabled;
            if (!enabled) SetOriginalMode(false);
        }

        /// <summary>后台检测执行期间暂停叠加层重绘，执行完成后恢复并主动刷新一次。</summary>
        public void SetRedrawSuspended(bool suspended)
        {
            if (disposed || redrawSuspended == suspended) return;
            redrawSuspended = suspended;
            if (!suspended) Repaint();
        }

        /// <summary>
        /// 根据参数刷新主图和当前 ViewROI。
        /// 当前实现优先使用 Params.LocalRoi 的 Row1/Col1/Row2/Col2 创建 Rectangle1。
        /// </summary>
        public void RefreshFromParams(ParamsFastDefectCoat parameters, bool fit)
        {
            if (disposed || parameters == null) return;
            SetViewRoiVisible(parameters.ShowViewRoi);
            if (parameters.ShowViewRoi)
                EnsureRectangle(parameters);
            ShowImage(parameters.ho_Image, fit);
        }

        /// <summary>
        /// 自动同步 ViewROI 框与参数：图像变化时重载图像，否则只刷新 ROI 显示和坐标，
        /// 供宿主执行回调、打开统计窗等路径调用，避免必须点击“绘制/刷新ROI”按钮。
        /// </summary>
        public void SyncRoiFromParams(ParamsFastDefectCoat parameters)
        {
            if (disposed || parameters == null) return;
            bool imageChanged = !ReferenceEquals(image, parameters.ho_Image) || !HasObject(image);
            if (imageChanged)
            {
                RefreshFromParams(parameters, true);
                return;
            }
            SetViewRoiVisible(parameters.ShowViewRoi);
            if (parameters.ShowViewRoi)
            {
                EnsureRectangle(parameters);
                Repaint();
            }
        }

        /// <summary>显示主图。传入图像只保存引用，不 CopyObj，不 Dispose。</summary>
        public void ShowImage(HObject hoImage, bool fit)
        {
            if (disposed) return;
            image = hoImage;
            if (HasObject(image))
            {
              
                viewCtrl.addIconicVar(image);
                viewCtrl.resetflag = fit;
                viewCtrl.resetAll();
                viewCtrl.repaint();
                return;
            }

            ClearImage();
        }

        /// <summary>清空显示引用和窗口内容，不释放外部图像或结果 Region。</summary>
        public void ClearImage()
        {
            if (disposed) return;
            image = null;
            roiRegion = null;
            maskRegion = null;
            resultRegion = null;
            scoreLabels = null;
            viewCtrl.ho_Image = null;
            viewCtrl.ho_Image_Changed = null;
            try
            {
                window.HalconWindow.ClearWindow();
            }
            catch
            {
            }
        }

        /// <summary>兼容旧调用：只显示检测 ROI 和结果 Region，不显示屏蔽 ROI。</summary>
        public void ShowRunResult(HObject roi, HObject result)
        {
            ShowRunResult(roi, null, result);
        }

        /// <summary>设置运行后叠加显示的检测 ROI、屏蔽 ROI 和结果 Region。只保存显示引用。</summary>
        public void ShowRunResult(HObject roi, HObject mask, HObject result)
        {
            ShowRunResult(roi, mask, result, null);
        }

        /// <summary>设置运行后叠加显示区域，并刷新每个候选的分数标注。</summary>
        public void ShowRunResult(HObject roi, HObject mask, HObject result, IEnumerable<NgDefectResult> results)
        {
            roiRegion = roi;
            maskRegion = mask;
            resultRegion = result;
            scoreLabels = BuildScoreLabels(results);
            Repaint();
        }

        /// <summary>清空运行结果叠加显示，不释放外部 HObject。</summary>
        public void ClearRunResult()
        {
            roiRegion = null;
            maskRegion = null;
            resultRegion = null;
            scoreLabels = null;
            Repaint();
        }

        private static List<CandidateScoreLabel> BuildScoreLabels(IEnumerable<NgDefectResult> results)
        {
            List<CandidateScoreLabel> labels = new List<CandidateScoreLabel>();
            if (results == null) return labels;
            foreach (NgDefectResult item in results)
            {
                if (item == null || double.IsNaN(item.Score) || double.IsInfinity(item.Score)) continue;
                double width = item.WidthPx > 0 ? item.WidthPx : 0;
                double height = item.HeightPx > 0 ? item.HeightPx : 0;
                bool light = !string.IsNullOrEmpty(item.Polarity)
                    && item.Polarity.IndexOf("亮", StringComparison.Ordinal) >= 0;
                bool hasRotatedRect = false;
                double centerRow = item.Row, centerCol = item.Column;
                double rectRow = item.Row, rectCol = item.Column, rectPhi = 0, rectL1 = 0, rectL2 = 0;
                double labelRow = Math.Max(0, item.Row - height / 2.0);
                double labelCol = Math.Max(0, item.Column - width / 2.0);
                // 优先使用检测层输出的源图核心几何，避免并集掩码 Region 把圆心/矩形中心带偏
                if (TryReadGeometry(item, out double gCenterRow, out double gCenterCol,
                        out double gRectRow, out double gRectCol, out double gRectPhi,
                        out double gRectL1, out double gRectL2))
                {
                    centerRow = gCenterRow;
                    centerCol = gCenterCol;
                    rectRow = gRectRow;
                    rectCol = gRectCol;
                    rectPhi = gRectPhi;
                    rectL1 = Math.Max(0.5, gRectL1);
                    rectL2 = Math.Max(0.5, gRectL2);
                    hasRotatedRect = true;
                }
                else if (HasObject(item.Region))
                {
                    try
                    {
                        HOperatorSet.SmallestRectangle2(item.Region,
                            out HTuple rowTuple, out HTuple colTuple, out HTuple phiTuple,
                            out HTuple l1Tuple, out HTuple l2Tuple);
                        if (rowTuple.TupleLength() > 0 && colTuple.TupleLength() > 0
                            && phiTuple.TupleLength() > 0 && l1Tuple.TupleLength() > 0 && l2Tuple.TupleLength() > 0)
                        {
                            rectRow = rowTuple.D;
                            rectCol = colTuple.D;
                            rectPhi = phiTuple.D;
                            rectL1 = Math.Max(0.5, l1Tuple.D);
                            rectL2 = Math.Max(0.5, l2Tuple.D);
                            hasRotatedRect = true;
                        }
                    }
                    catch
                    {
                        hasRotatedRect = false;
                    }
                }
                if (hasRotatedRect)
                {
                    // 标签锚点取旋转矩形四顶点中最靠左上者（row+col 最小），避免轴对齐外框角离长条矩形太远
                    double sn = Math.Sin(rectPhi);
                    double cs = Math.Cos(rectPhi);
                    double minSum = double.MaxValue;
                    for (int s1 = -1; s1 <= 1; s1 += 2)
                    {
                        for (int s2 = -1; s2 <= 1; s2 += 2)
                        {
                            // HALCON gen_rectangle2 口径：主轴 (row=-sinφ, col=cosφ)，次轴 (row=cosφ, col=sinφ)
                            double vr = rectRow - s1 * rectL1 * sn + s2 * rectL2 * cs;
                            double vc = rectCol + s1 * rectL1 * cs + s2 * rectL2 * sn;
                            if (vr + vc < minSum)
                            {
                                minSum = vr + vc;
                                labelRow = Math.Max(0, vr);
                                labelCol = Math.Max(0, vc);
                            }
                        }
                    }
                }
                labels.Add(new CandidateScoreLabel
                {
                    Text = string.Format(CultureInfo.InvariantCulture, "{0} {1}",
                        light ? "亮" : "暗", GrayHillDetectionParams.FormatCandidateScore(item.Score)),
                    ColorName = light ? "red" : "cyan",
                    Row1 = labelRow,
                    Col1 = labelCol,
                    CenterRow = centerRow,
                    CenterCol = centerCol,
                    HasRotatedRect = hasRotatedRect,
                    RectRow = rectRow,
                    RectCol = rectCol,
                    RectPhi = rectPhi,
                    RectLength1 = rectL1,
                    RectLength2 = rectL2
                });
            }
            return labels;
        }

        /// <summary>读取检测层写入候选特征袋的源图核心几何；缺失或非有限时返回 false 走旧 Region 兜底。</summary>
        private static bool TryReadGeometry(NgDefectResult item,
            out double centerRow, out double centerCol,
            out double rectRow, out double rectCol, out double rectPhi,
            out double rectL1, out double rectL2)
        {
            centerRow = centerCol = rectRow = rectCol = rectPhi = rectL1 = rectL2 = 0;
            if (item == null || item.Features == null) return false;
            if (!item.Features.TryGet(GrayDefectGeometryRefiner.ValidKey, out double valid) || valid <= 0.5)
                return false;
            if (!item.Features.TryGet(GrayDefectGeometryRefiner.RectRowKey, out rectRow)
                || !item.Features.TryGet(GrayDefectGeometryRefiner.RectColKey, out rectCol)
                || !item.Features.TryGet(GrayDefectGeometryRefiner.RectPhiKey, out rectPhi)
                || !item.Features.TryGet(GrayDefectGeometryRefiner.RectLength1Key, out rectL1)
                || !item.Features.TryGet(GrayDefectGeometryRefiner.RectLength2Key, out rectL2))
                return false;
            if (!item.Features.TryGet(GrayDefectGeometryRefiner.CenterRowKey, out centerRow))
                centerRow = rectRow;
            if (!item.Features.TryGet(GrayDefectGeometryRefiner.CenterColKey, out centerCol))
                centerCol = rectCol;
            return IsFinite(centerRow) && IsFinite(centerCol) && IsFinite(rectRow) && IsFinite(rectCol)
                && IsFinite(rectPhi) && IsFinite(rectL1) && IsFinite(rectL2) && rectL1 > 0 && rectL2 > 0;
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>
        /// 把当前活动 ViewROI 同步为 Rectangle1 四坐标。
        /// row/col 坐标单位为像素；如果当前没有 ROI，则创建一个 ROIRectangle1。
        /// </summary>
        public void SyncActiveRectangle1(double row1, double col1, double row2, double col2)
        {
            if (disposed) return;
            ROIRectangle1 roi = GetActiveRectangle();
            if (roi == null)
            {
                roiController.reset();
                roi = (ROIRectangle1)RoiBinding.CreateRoi(new RoiGeometry
                {
                    Shape = RoiShapeKind.Rectangle1,
                    Row1 = row1,
                    Col1 = col1,
                    Row2 = row2,
                    Col2 = col2
                });
                roiController.setROIShape(roi);
                roiController.ROIList.Add(roi);
                roiController.EndCreateRoi();
                roiController.activeROIidx = 0;
            }

            SetRectangle1Data(roi, row1, col1, row2, col2);
            Repaint();
        }

        /// <summary>
        /// 读取当前活动 ROIRectangle1 的四坐标。
        /// 返回 false 表示当前没有可用 Rectangle1；不会修改任何参数对象。
        /// </summary>
        public bool TryGetActiveRectangle1(out double row1, out double col1, out double row2, out double col2)
        {
            row1 = col1 = row2 = col2 = 0;
            ROIRectangle1 roi = GetActiveRectangle();
            if (roi == null) return false;

            RoiGeometry geometry = RoiBinding.ReadRoi(roi);
            if (geometry == null || geometry.Shape != RoiShapeKind.Rectangle1) return false;

            row1 = geometry.Row1;
            col1 = geometry.Col1;
            row2 = geometry.Row2;
            col2 = geometry.Col2;
            return true;
        }

        /// <summary>设置 ViewROI 框是否显示和响应拖拽；不影响已经保存的 ROI 四坐标。</summary>
        public void SetViewRoiVisible(bool visible)
        {
            if (disposed) return;
            viewCtrl.bl_RoiOperateFlag = visible;
            viewCtrl.setDispLevel(visible ? HWndCtrl.MODE_INCLUDE_ROI : HWndCtrl.MODE_EXCLUDE_ROI);
            Repaint();
        }

        /// <summary>切换原图/渲染图显示：只改叠加层开关并重绘，不重置缩放和平移。</summary>
        public void SetOriginalMode(bool originalOnly)
        {
            if (disposed || this.originalOnly == originalOnly) return;
            this.originalOnly = originalOnly;
            Repaint();
        }

        /// <summary>请求 ViewROI 控制器重绘主图、ROI 和业务叠加区域。</summary>
        public void Repaint()
        {
            if (disposed) return;
            viewCtrl.repaint();
        }

        /// <summary>退订 ViewROI 和鼠标事件。本类没有外部 HObject 所有权，因此不释放 image/region 字段。</summary>
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try
            {
                window.HMouseMove -= mouseMoveHandler;
                window.HMouseDown -= mouseDownHandler;
                window.HMouseUp -= mouseUpHandler;
                session.Redraw -= OnRedraw;
                session.RoiChanged -= OnRoiChanged;
                session.Dispose();
            }
            catch
            {
            }
        }

        private void EnsureRectangle(ParamsFastDefectCoat parameters)
        {
            CoatRoiParam localRoi = parameters.LocalRoi ?? new CoatRoiParam { Row1 = 140, Col1 = 90, Row2 = 460, Col2 = 510 };
            double row1 = localRoi.Row1;
            double col1 = localRoi.Col1;
            double row2 = localRoi.Row2;
            double col2 = localRoi.Col2;

            ROIRectangle1 roi = GetActiveRectangle();
            if (roi == null)
            {
                roiController.reset();
                roi = new ROIRectangle1();
                roi.createROI((col1 + col2) / 2.0, (row1 + row2) / 2.0);
                roiController.setROIShape(roi);
                roiController.ROIList.Add(roi);
                roiController.EndCreateRoi();
                roiController.activeROIidx = 0;
            }

            SetRectangle1Data(roi, row1, col1, row2, col2);
        }

        /// <summary>获取当前活动 Rectangle1；若活动 ROI 不是 Rectangle1，则回退到 ROIList 第一个 Rectangle1。</summary>
        private ROIRectangle1 GetActiveRectangle()
        {
            if (roiController.ROIList == null || roiController.ROIList.Count == 0) return null;
            ROIRectangle1 active = roiController.getActiveROI() as ROIRectangle1;
            return active ?? roiController.ROIList[0] as ROIRectangle1;
        }

        /// <summary>
        /// ViewROI 通知 ROI 变化时触发。
        /// 这里顺便计算检测 ROI 扣除屏蔽 ROI 后的灰度均值，真正的参数回写交给 ViewModel 处理。
        /// </summary>
        private void OnRoiChanged(int value)
        {
            if (disposed || interactionSuspended) return;
            // 拖动过程中跳过 HALCON 灰度均值计算，避免每次鼠标移动都做 Region 运算卡住拖拽
            if (value != ROIController.EVENT_MOVING_ROI && HasObject(image))
            {
                HOperatorSet.GenEmptyObj(out HObject tempRegion);
                if(maskRegion!=null)
                {
                    tempRegion = maskRegion.CopyObj(1,-1);

                }
                if(roiRegion!=null)
                {
                    HOperatorSet.Difference(roiRegion, tempRegion, out HObject regionDifference);
                    HOperatorSet.Intensity(regionDifference, image, out grayMean, out HTuple deviation);
                    regionDifference?.Dispose();
                }

                tempRegion?.Dispose();
            }
            RoiChanged?.Invoke();
        }

        /// <summary>ViewROI 重绘后补画检测 ROI、屏蔽 ROI 和结果 Region。</summary>
        private void OnRedraw()
        {
            if (disposed || redrawSuspended) return;
            // 原图模式跳过检测 ROI/屏蔽/候选框/结果叠加，ViewROI 框仍由 ViewROI 自身绘制
            if (originalOnly) return;
            try
            {
                if (HasObject(roiRegion))
                {
                    window.HalconWindow.SetColor("green");
                    window.HalconWindow.SetDraw("margin");
                    window.HalconWindow.DispObj(roiRegion);
                }
                if (HasObject(maskRegion))
                {
                    window.HalconWindow.SetColor("orange");
                    window.HalconWindow.SetDraw("margin");
                    window.HalconWindow.DispObj(maskRegion);
                }
                if (scoreLabels != null && scoreLabels.Count > 0)
                {
                    window.HalconWindow.SetDraw("margin");
                    window.HalconWindow.SetLineWidth(2);
                    foreach (CandidateScoreLabel label in scoreLabels)
                    {
                        try
                        {
                            window.HalconWindow.SetColor(label.ColorName);
                            // 绘制候选真实轮廓的最小面积外接旋转矩形（仿射矩形），不画轮廓或轴对齐 bbox
                            if (label.HasRotatedRect)
                            {
                                HOperatorSet.GenRectangle2(out HObject rect, label.RectRow, label.RectCol,
                                    label.RectPhi, label.RectLength1, label.RectLength2);
                                try { window.HalconWindow.DispObj(rect); }
                                finally { rect?.Dispose(); }
                            }
                            HOperatorSet.GenCircle(out HObject circle, label.CenterRow, label.CenterCol, 8.0);
                            try { window.HalconWindow.DispObj(circle); }
                            finally { circle?.Dispose(); }
                            HOperatorSet.DispText(window.HalconWindow, label.Text, "image",
                                label.Row1, label.Col1, label.ColorName, "box", "true");
                        }
                        catch
                        {
                        }
                    }
                    window.HalconWindow.SetLineWidth(1);
                }
                else if (HasObject(resultRegion))
                {
                    window.HalconWindow.SetColor("red");
                    window.HalconWindow.SetDraw("margin");
                    window.HalconWindow.DispObj(resultRegion);
                }
            }
            catch
            {
            }
        }

        /// <summary>鼠标按下时临时切换为原图，便于对比原始画面。</summary>
        private void OnMouseDown(object sender, HMouseEventArgs e)
        {
            // 按住看原图只受显示开关控制；批量暂停时 interactionSuspended 仍为 true，但应允许对比原图
            if (disposed || !originalViewAllowed) return;
            SetOriginalMode(true);
        }

        /// <summary>鼠标抬起时恢复渲染叠加；无检测结果时叠加层为空，画面仍是原图。</summary>
        private void OnMouseUp(object sender, HMouseEventArgs e)
        {
            if (disposed) return;
            SetOriginalMode(false);
        }

        /// <summary>鼠标移动时输出坐标、灰度和当前 ROI 灰度均值。</summary>
        private void OnMouseMove(object sender, HMouseEventArgs e)
        {
            if (disposed || interactionSuspended) return;
            MouseMoved?.Invoke(new HalconMouseInfoArgs
            {
                Row = e.Y,
                Column = e.X,
                Text = BuildMouseText(e.Y, e.X) + string.Format("_灰度均值:{0}", grayMean.D.ToString("0.0"))
            });
        }

        /// <summary>构造主图窗口状态栏文本。多通道图像只读取第 1 通道灰度。</summary>
        private string BuildMouseText(double rowValue, double colValue)
        {
            if (!HasObject(image)) return "图像:-  行:--  列:--  灰度:-";
            try
            {
                int row = (int)Math.Round(rowValue);
                int col = (int)Math.Round(colValue);
                HOperatorSet.GetImageSize(image, out HTuple width, out HTuple height);
                if (row < 0 || col < 0 || row >= height.I || col >= width.I)
                    return "图像:-  行:--  列:--  灰度:-";

                HObject read = image;
                HObject channel = null;
                try
                {
                    HOperatorSet.CountChannels(image, out HTuple channels);
                    if (channels.I > 1)
                    {
                        HOperatorSet.AccessChannel(image, out channel, 1);
                        read = channel;
                    }
                    HOperatorSet.GetGrayval(read, row, col, out HTuple gray);
                    return string.Format("图像:-  行:{0}  列:{1}  灰度:{2}", row, col, gray);
                }
                finally
                {
                    channel?.Dispose();
                }
            }
            catch
            {
                return "图像:-  行:--  列:--  灰度:-";
            }
        }

        /// <summary>判断 HALCON 对象是否已初始化且包含对象，避免空对象显示异常。</summary>
        private static bool HasObject(HObject obj)
        {
            if (obj == null || !obj.IsInitialized()) return false;
            try
            {
                HOperatorSet.CountObj(obj, out HTuple count);
                return count.I > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 通过反射写入 ROIRectangle1 的私有坐标字段。
        /// ViewROI 原类未暴露 setter，因此适配层统一在这里写入并保持 row/col 顺序归一化。
        /// </summary>
        private static void SetRectangle1Data(ROIRectangle1 roi, double row1, double col1, double row2, double col2)
        {
            RoiBinding.ApplyRoi(roi, new RoiGeometry
            {
                Shape = RoiShapeKind.Rectangle1,
                Row1 = row1,
                Col1 = col1,
                Row2 = row2,
                Col2 = col2
            });
        }

    }
}
