using Frame_Core;
using Frame_Core.pluginParams;
using HalconDotNet;
using Plugin.EdgeDamage.Core;
using Plugin.EdgeDamage.Services;
using Plugin.EdgeDamage.ViewModels;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Forms;
using System.Windows.Media;

namespace Plugin.EdgeDamage.WPFArchitecture
{
    public partial class WPFEdgeDamage : System.Windows.Controls.UserControl, IPluginWpfView
    {
        // 界面唯一参数源是 ParamsEdgeDamage；EdgeDamageParams 只是算法运行时 DTO。
        private EdgeDamageViewModel vm = new EdgeDamageViewModel();
        private HalconViewRoiAdapter mainDisplay;
        private HalconViewRoiAdapter resultDisplay;
        private HWindowControl mainHalcon;
        private HWindowControl resultHalcon;
        private bool switchingRoi;
        private bool viewDisposed;

        public EdgeDamageObj PluginObject { get; private set; }
        public PluginParamsBase PluginParams { get; private set; }
        IPlugin IPluginWpfView.PluginObject { get { return PluginObject; } }
        PluginParamsBase IPluginWpfView.PluginParams { get { return PluginParams; } }

        public WPFEdgeDamage()
        {
            // 令牌字典必须挂在控件自身：本应用没有 WPF Application 对象，缺这一步 DynamicResource 会静默回退。
            Frame_UI.Wpf.ThemeScope.Ensure(this);
            InitializeComponent();

            DataContext = vm;
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.RoiEdited += OnRoiEdited;
        }

        public void BindPlugin(IPlugin plugin)
        {
            // 宿主 WPFFormPluginBase 打开页面时调用。
            PluginObject = plugin as EdgeDamageObj;
            PluginParams = PluginObject == null ? null : PluginObject.PluginParams;
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return;

            vm.BindFrameParams(p);
            vm.RefreshReferenceInfo(PluginObject);
            ShowFrameImage(true);
        }

        public void RefreshBindings()
        {
            DataContext = null;
            DataContext = vm;
        }

        public PluginViewActionResult RunFromHost()
        {
            // 所有执行入口都汇总到 RunFromHost：宿主底部“执行”按钮和页面内部“运行检测”按钮行为一致。
            Stopwatch watch = Stopwatch.StartNew();
            bool success = false;
            PluginViewActionResult actionResult = null;
            try
            {
                BeforeRun();
                success = PluginObject != null ? PluginObject.ExecuteObj() : RunLocalOnly();
                watch.Stop();
                actionResult = BuildRunResult(success, watch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                if (watch.IsRunning) watch.Stop();
                ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
                if (p != null)
                {
                    p.m_bRunSuccess = false;
                    p.m_bIsFind = false;
                    p.m_bIsOK = false;
                    p.m_strRunMessage = ex.Message;
                }
                actionResult = PluginViewActionResult.Fail("边缘破损检测异常：" + ex.Message, watch.ElapsedMilliseconds);
            }
            finally
            {
                if (watch.IsRunning) watch.Stop();
                AfterRun(success, watch.ElapsedMilliseconds, true);
            }

            return actionResult;
        }

        public PluginViewActionResult SaveFromHost(string filePath)
        {
            Stopwatch watch = Stopwatch.StartNew();
            bool success = false;
            PluginViewActionResult actionResult = null;
            try
            {
                BeforeSave();
                if (PluginObject != null)
                {
                    PluginObject.moduleInfo.filePath = filePath;
                    if (PluginObject.PluginParams != null) PluginObject.PluginParams.filePath = filePath;
                    success = PluginObject.saveParams();
                }
                else if (PluginParams != null)
                {
                    PluginParams.filePath = filePath;
                    success = PluginParams.Save();
                }

                watch.Stop();
                actionResult = success ? PluginViewActionResult.Ok("边缘破损参数已保存", watch.ElapsedMilliseconds) : PluginViewActionResult.Fail("边缘破损参数保存失败", watch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                if (watch.IsRunning) watch.Stop();
                actionResult = PluginViewActionResult.Fail("边缘破损参数保存异常：" + ex.Message, watch.ElapsedMilliseconds);
            }
            finally
            {
                if (watch.IsRunning) watch.Stop();
                AfterSave(success);
            }

            return actionResult;
        }

        public void CloseFromHost()
        {
            // 关闭只提交界面当前值并释放界面局部资源，不写 XML。
            BeforeSave();
            DisposeView();
        }

        private PluginViewActionResult BuildRunResult(bool success, long elapsedMs)
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return PluginViewActionResult.Fail("边缘破损参数对象为空", elapsedMs);

            string message = success
                ? (p.m_bIsOK ? "边缘破损检测完成：OK" : "边缘破损检测完成：发现 " + p.m_nBrokenCount + " 个破损点")
                : "边缘破损检测失败：" + p.m_strRunMessage;
            return new PluginViewActionResult { Success = success, Message = message, ElapsedMs = elapsedMs };
        }

        public void BeforeRun()
        {
            // 运行前提交界面绑定和当前 ViewROI 参数，再回写到 ParamsEdgeDamage。
            CommitBindings();
            SaveCurrentViewRoi();
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return;
            vm.CommitToFrameParams();
        }

        public void AfterRun(bool success, long elapsedMs)
        {
            // 流程外部触发时不合成整图结果图，避免拖慢节拍
            AfterRun(success, elapsedMs, false);
        }

        private void AfterRun(bool success, long elapsedMs, bool renderResultImage)
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            // 整图结果图不参与 ExecuteObj 关键路径，界面单次运行时按需合成
            if (renderResultImage && success && p != null) EdgeDamageParamsMapper.RenderResultImage(p);
            if (p != null)
            {
                vm.LoadResultsFromParams(p);
                vm.StatusText = success ? "边缘破损检测完成" : "边缘破损检测失败: " + p.m_strRunMessage;
            }
            ShowFrameImage(false);
            mainDisplay?.Repaint();
            resultDisplay?.Repaint();
            RefreshBindings();
        }

        public void BeforeSave()
        {
            // 保存前只回写 ParamsEdgeDamage，实际保存由 PluginObject.saveParams()/PluginParams.Save() 完成。
            CommitBindings();
            SaveCurrentViewRoi();
            vm.CommitToFrameParams();
        }

        public void AfterSave(bool success)
        {
            vm.StatusText = success ? "保存参数成功" : "保存参数失败";
            RefreshBindings();
        }

        public void BeforeClose()
        {
            BeforeSave();
            DisposeView();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            InitHalconViews();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
        }

        private void InitHalconViews()
        {
            if (mainDisplay != null) return;
            mainHalcon = CreateHalconControl();
            resultHalcon = CreateHalconControl();
            MainHost.Child = mainHalcon;
            ResultHost.Child = resultHalcon;
            mainDisplay = new HalconViewRoiAdapter(mainHalcon, true);
            resultDisplay = new HalconViewRoiAdapter(resultHalcon, false);
            mainDisplay.Redraw += DrawMainOverlay;
            mainDisplay.RoiChanged += OnRoiChanged;
            mainHalcon.HMouseMove += OnMainMouseMove;

            // 重新打开参数页面时，ParamsEdgeDamage.ho_Image 可能已经由流程或上一次加载保留。
            ShowFrameImage(true);
        }

        private static HWindowControl CreateHalconControl()
        {
            return new HWindowControl { Dock = DockStyle.Fill, BackColor = System.Drawing.Color.FromArgb(1, 3, 8) };
        }

        private HObject CurrentResultImage()
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p != null && p.m_ho_OutResultImage != null && p.m_ho_OutResultImage.IsInitialized())
                return p.m_ho_OutResultImage;
            return vm.Image;
        }

        private void ShowFrameImage(bool fit)
        {
            if (mainDisplay == null || vm.Image == null || !vm.Image.IsInitialized()) return;

            mainDisplay.ShowImage(vm.Image, fit);
            HObject resultImage = CurrentResultImage();
            if (resultImage != null && resultImage.IsInitialized()) resultDisplay.ShowImage(resultImage, fit);
            EnsureViewRoi();
        }

        private void OnLoadImageClick(object sender, RoutedEventArgs e)
        {
            Microsoft.Win32.OpenFileDialog dialog = new Microsoft.Win32.OpenFileDialog { Title = "加载图像", Filter = "图像文件|*.bmp;*.jpg;*.jpeg;*.png;*.tif;*.tiff|所有文件|*.*" };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            vm.LoadImageToFrameParams(dialog.FileName);
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p != null)
            {
                EdgeDamageParamsMapper.ReleaseOutputHObjects(p);
                vm.LoadResultsFromParams(p);
            }
            ShowFrameImage(true);
        }

        private void OnRunClick(object sender, RoutedEventArgs e)
        {
            // 页面内部按钮也走 RunFromHost，保证和宿主窗口底部执行按钮行为一致。
            RunFromHost();
        }

        private bool RunLocalOnly()
        {
            vm.RunLocalOnly();
            return vm.LastResult != null && vm.LastResult.Success;
        }

        private void OnSaveParamsClick(object sender, RoutedEventArgs e)
        {
            string filePath = PluginObject == null || PluginObject.moduleInfo == null ? (PluginParams == null ? string.Empty : PluginParams.filePath) : PluginObject.moduleInfo.filePath;
            SaveFromHost(filePath);
        }

        private void OnLoadParamsClick(object sender, RoutedEventArgs e)
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return;
            object read = p.Read();
            ParamsEdgeDamage loaded = read as ParamsEdgeDamage;
            if (loaded == null)
            {
                vm.StatusText = "读取参数失败";
                return;
            }
            loaded.ho_Image = p.ho_Image;
            loaded.filePath = p.filePath;
            if (PluginObject != null) PluginObject.SetParams(loaded);
            PluginParams = loaded;
            vm.BindFrameParams(loaded);
            ShowFrameImage(true);
            mainDisplay?.Repaint();
            vm.StatusText = "读取参数成功";
            RefreshBindings();
        }

        private void OnFitImageClick(object sender, RoutedEventArgs e)
        {
            mainDisplay?.FitImage();
            EnsureViewRoi();
        }

        private void OnFitResultClick(object sender, RoutedEventArgs e)
        {
            resultDisplay?.FitImage();
        }

        private void OnRoiChanged(int eventValue)
        {
            if (switchingRoi) return;
            if (eventValue != ViewROI.ROIController.EVENT_MOVING_ROI && eventValue != ViewROI.ROIController.EVENT_UPDATE_ROI && eventValue != ViewROI.ROIController.EVENT_CREATED_ROI) return;
            SaveCurrentViewRoi();
        }

        private void OnRoiEdited()
        {
            if (switchingRoi) return;
            EnsureViewRoi();
            mainDisplay?.Repaint();
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(vm.ShowViewRoi) || e.PropertyName == nameof(vm.SelectedRoi) || e.PropertyName == nameof(vm.m_bIsEnable))
                EnsureViewRoi();
        }

        private void EnsureViewRoi()
        {
            if (mainDisplay == null || vm.Image == null || !vm.Image.IsInitialized()) return;
            switchingRoi = true;
            try
            {
                mainDisplay.SetRoiOperate(vm.ShowViewRoi);
                if (!vm.ShowViewRoi) { mainDisplay.ClearRoi(); return; }
                RoiParamViewModel selected = vm.SelectedRoi;
                if (selected == null || !selected.Enabled) { mainDisplay.ClearRoi(); return; }
                mainDisplay.EnsureRectangle2Roi(selected.CenterRow, selected.CenterCol, selected.AngleDeg, selected.Length1, selected.Length2);
            }
            finally { switchingRoi = false; }
        }

        private void SaveCurrentViewRoi()
        {
            if (mainDisplay == null || vm.SelectedRoi == null) return;
            if (!mainDisplay.TryGetRectangle2Roi(out double centerRow, out double centerCol, out double angleDeg, out double length1, out double length2)) return;
            switchingRoi = true;
            try
            {
                RoiParamViewModel selected = vm.SelectedRoi;
                selected.CenterRow = centerRow;
                selected.CenterCol = centerCol;
                selected.AngleDeg = angleDeg;
                selected.Length1 = length1;
                selected.Length2 = length2;
            }
            finally { switchingRoi = false; }
        }

        private void OnMainMouseMove(object sender, HMouseEventArgs e)
        {
            if (mainDisplay == null) return;
            try { vm.MouseInfo = mainDisplay.GetMouseText(e); }
            catch { }
        }

        private void DrawMainOverlay()
        {
            if (mainDisplay == null || vm.Image == null || !vm.Image.IsInitialized()) return;
            DrawRois(mainDisplay.HalconWindow);
            DrawResultXlds(mainDisplay.HalconWindow);
            DrawFollowPoints(mainDisplay.HalconWindow);
        }

        private void DrawRois(HWindow window)
        {
            try
            {
                HOperatorSet.SetDraw(window, "margin");
                HOperatorSet.SetLineWidth(window, 2);
                HOperatorSet.SetColor(window, "cyan");
                foreach (RoiParamViewModel roi in vm.Rois)
                {
                    if (roi == null || !roi.Enabled) continue;
                    // 选中的 ROI 由 ViewROI 交互绘制，这里只画其余启用的 ROI。
                    if (ReferenceEquals(roi, vm.SelectedRoi) && vm.ShowViewRoi) continue;
                    double phi = -roi.AngleDeg * Math.PI / 180.0;
                    HOperatorSet.DispRectangle2(window, roi.CenterRow, roi.CenterCol, phi, roi.Length1, roi.Length2);
                    HOperatorSet.SetTposition(window, roi.CenterRow - roi.Length2, roi.CenterCol - roi.Length1);
                    HOperatorSet.WriteString(window, "ROI#" + roi.Index);
                }
            }
            catch { }
        }

        private void DrawResultXlds(HWindow window)
        {
            ParamsEdgeDamage p = PluginParams as ParamsEdgeDamage;
            if (p == null) return;
            try
            {
                HOperatorSet.SetDraw(window, "margin");
                if (p.m_ho_OutEdgePoints != null && p.m_ho_OutEdgePoints.IsInitialized())
                {
                    HOperatorSet.SetColor(window, "green");
                    HOperatorSet.SetLineWidth(window, 1);
                    HOperatorSet.DispObj(p.m_ho_OutEdgePoints, window);
                }
                if (p.m_ho_OutFitLines != null && p.m_ho_OutFitLines.IsInitialized())
                {
                    HOperatorSet.SetColor(window, "yellow");
                    HOperatorSet.SetLineWidth(window, 2);
                    HOperatorSet.DispObj(p.m_ho_OutFitLines, window);
                }
                if (p.m_ho_OutBrokenPoints != null && p.m_ho_OutBrokenPoints.IsInitialized())
                {
                    HOperatorSet.SetColor(window, "red");
                    HOperatorSet.SetLineWidth(window, 2);
                    HOperatorSet.DispObj(p.m_ho_OutBrokenPoints, window);
                }
            }
            catch { }
        }

        private void DrawFollowPoints(HWindow window)
        {
            try
            {
                HOperatorSet.SetDraw(window, "fill");
                HOperatorSet.SetColor(window, "green");
                HOperatorSet.DispCircle(window, vm.BaseRow, vm.BaseCol, 8);
                HOperatorSet.SetTposition(window, vm.BaseRow + 12, vm.BaseCol + 12);
                HOperatorSet.WriteString(window, "Base");
                HOperatorSet.SetColor(window, "yellow");
                HOperatorSet.DispCircle(window, vm.CurrentRow, vm.CurrentCol, 8);
                HOperatorSet.SetTposition(window, vm.CurrentRow + 12, vm.CurrentCol + 12);
                HOperatorSet.WriteString(window, "Current");
            }
            catch { }
        }

        public void DisposeView()
        {
            if (viewDisposed) return;
            viewDisposed = true;

            // 输入图像 vm.Image/ParamsEdgeDamage.ho_Image 不在这里释放。
            if (mainHalcon != null) mainHalcon.HMouseMove -= OnMainMouseMove;
            mainDisplay?.Dispose();
            resultDisplay?.Dispose();
            mainDisplay = null;
            resultDisplay = null;

            MainHost.Child = null;
            ResultHost.Child = null;
            mainHalcon?.Dispose();
            resultHalcon?.Dispose();
            mainHalcon = null;
            resultHalcon = null;

            vm.RoiEdited -= OnRoiEdited;
            vm.clearMethod();
            vm.ReleaseViewResources();
            vm.PropertyChanged -= OnViewModelPropertyChanged;
            vm = null;
            this.DataContext = null;
        }

        private void CommitBindings()
        {
            System.Windows.Input.FocusManager.SetFocusedElement(this, this);
            UpdateBindingSources(this);
        }

        private void UpdateBindingSources(DependencyObject parent)
        {
            if (parent == null) return;
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                System.Windows.Controls.TextBox textBox = child as System.Windows.Controls.TextBox;
                if (textBox != null)
                {
                    BindingExpression expression = textBox.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty);
                    if (expression != null) expression.UpdateSource();
                }
                System.Windows.Controls.CheckBox checkBox = child as System.Windows.Controls.CheckBox;
                if (checkBox != null)
                {
                    BindingExpression expression = checkBox.GetBindingExpression(System.Windows.Controls.CheckBox.IsCheckedProperty);
                    if (expression != null) expression.UpdateSource();
                }
                System.Windows.Controls.ComboBox comboBox = child as System.Windows.Controls.ComboBox;
                if (comboBox != null)
                {
                    BindingExpression expression = comboBox.GetBindingExpression(System.Windows.Controls.ComboBox.SelectedItemProperty);
                    if (expression != null) expression.UpdateSource();
                    expression = comboBox.GetBindingExpression(System.Windows.Controls.ComboBox.SelectedValueProperty);
                    if (expression != null) expression.UpdateSource();
                    expression = comboBox.GetBindingExpression(System.Windows.Controls.ComboBox.TextProperty);
                    if (expression != null) expression.UpdateSource();
                }
                UpdateBindingSources(child);
            }
        }

        public void OnPluginExecutedFromOutside(PluginExecuteCompletedEventArgs e)
        {
            if (e == null || PluginParams == null) return;
            if (!ReferenceEquals(e.Param, PluginParams)) return;
            AfterRun(PluginParams.m_bRunSuccess, (long)PluginParams.m_fElapsedMs);
        }
    }
}
