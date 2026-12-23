using DefectRuleClassifier.Core.Models;
using Plugin.FastDefectCoat.Core.Rules;
using Plugin.FastDefectCoat.Models;
using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Core.Visualization;
using Plugin.FastDefectCoat.Services;
using Plugin.FastDefectCoat.Views;
using Frame_Core;
using HalconDotNet;
using Microsoft.Win32;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using WinForms = System.Windows.Forms;
using Frame_Core.pluginParams;

using FrameCommunity.公共类;

namespace Plugin.FastDefectCoat.ViewModels
{
    /// <summary>
    /// 快速缺陷检测插件页面的 ViewModel。
    /// 主界面只负责参数绑定、ROI 同步、结果显示和宿主生命周期转发；
    /// 检测算法、分类调度和输出对象回写统一交给 FastDefectCoatObj/DefectDetectPipeline。
    /// </summary>
    public sealed partial class FastDefectCoatViewModel : BindableBase, IPluginWpfView
    {
        /// <summary>当前页面绑定的插件对象。独立调试时默认创建；接入框架时由 BindPlugin 替换为宿主传入对象。</summary>
        private FastDefectCoatObj plugin = new FastDefectCoatObj();
        /// <summary>主图 HALCON/ViewROI 适配器，只负责显示、拖拽 ROI 和读取 Rectangle1 四坐标，不承载检测算法。</summary>
        private HalconViewRoiAdapter halconView;
        /// <summary>NG Region 预览窗口的 HALCON 控件引用，生命周期由 WPF 页面创建，ViewModel 只做显示适配。</summary>
        private HWindowControl regionWindow;
        /// <summary>NG 小图预览窗口的 HALCON 控件引用，用于显示当前选中缺陷的裁剪图。</summary>
        private HWindowControl smallWindow;
        /// <summary>预处理/阈值叠加预览窗口的 HALCON 控件引用，用于查看灰度归一化和亮暗区域结果。</summary>
        private HWindowControl preprocessWindow;
        /// <summary>NG Region 预览适配器；内部会复制显示用 HObject，Dispose 时只释放自己的显示副本。</summary>
        private HalconPreviewAdapter regionPreview;
        /// <summary>NG 小图预览适配器；显示当前缺陷 CropImage 的副本，不释放业务结果对象。</summary>
        private HalconPreviewAdapter smallPreview;
        /// <summary>预处理图预览适配器；用于显示 ho_PreprocessImage 和分类叠加区域。</summary>
        private HalconPreviewAdapter preprocessPreview;
        /// <summary>三维灰度分布统计窗协调器；负责窗口显隐、防抖刷新和关闭拦截。</summary>
        private GraySurfaceController graySurface;
        /// <summary>三维灰度分布统计窗是否可见，与主图标题栏图标选中状态双向绑定。</summary>
        private bool isGraySurfaceVisible;
        /// <summary>ROI 拖动中延迟到左键松开后再刷新三维统计图的计时器。</summary>
        private System.Windows.Threading.DispatcherTimer roiReleaseTimer;
        /// <summary>ROI 拖动期间存在待执行的松开后刷新。</summary>
        private bool pendingRoiReleaseRefresh;
        /// <summary>主界面状态栏文本，仅用于界面提示，不参与参数保存。</summary>
        private string statusText = "等待导入图像";
        /// <summary>主图鼠标所在位置、灰度等信息文本，由 HalconViewRoiAdapter 鼠标事件刷新。</summary>
        private string mouseInfo = "图像:-  行:--  列:--  灰度:-";
        /// <summary>预处理预览窗口鼠标信息文本，由 preprocessPreview 鼠标事件刷新。</summary>
        private string preprocessMouseInfo = "预处理图:-  行:--  列:--  灰度:-";
        /// <summary>当前输入图像尺寸显示文本，只用于界面显示，不保存到 XML。</summary>
        private string imageInfo = "图像大小(W*H): --";
        /// <summary>当前手动导入图像的文件名；正式宿主运行时可为空或保持上次调试值。</summary>
        private string imageName = "--";
        /// <summary>当前正在编辑的局部 ROI 或屏蔽 ROI 的 Rectangle1 四坐标摘要。</summary>
        private string roiInfo = "ROI: --";
        /// <summary>检测结果表当前选中的缺陷结果，驱动 Region/小图/特征明细预览。</summary>
        private NgDefectResult selectedResult;
        /// <summary>特征摘要表当前选中的行，与 SelectedResult 按缺陷 Index 双向联动。</summary>
        private FastDefectSummaryRow selectedFeatureRow;
        /// <summary>屏蔽 ROI 列表当前选中项；EditRole 为 Mask 时它就是参数面板和 ViewROI 的编辑目标。</summary>
        private CoatRoiParamViewModel selectedMaskRoi;
        /// <summary>Fast 分类规则设置窗口实例缓存，避免重复打开多个规则窗口。</summary>
        private FastRuleSettingsWindow ruleSettingsWindow;
        /// <summary>高级检测参数设置窗口实例缓存，避免重复打开多个设置窗口。</summary>
        private AdvancedSettingsWindow advancedSettingsWindow;
        /// <summary>分类结果窗口实例缓存，重复点击时复用窗口并刷新 DataContext。</summary>
        private ClassifyResultWindow classifyResultWindow;
        /// <summary>界面调试用的最近一次手动加载图像路径，不写入 ParamsDefectCoat，正式插件运行只依赖 Params.ho_Image。</summary>
        private string loadedImagePath;
        /// <summary>与 loadedImagePath 对应的已加载 HObject 引用，用于检测宿主是否替换了输入图像。</summary>
        private HObject loadedImageObject;
        /// <summary>最近一次检测耗时显示文本，只用于界面状态栏，不写入参数文件。</summary>
        private string runElapsedText = "耗时：-- ms";

        /// <summary>
        /// 构造界面 ViewModel 的默认参数、绑定集合和命令。
        /// 注意：这里创建的 plugin 只用于独立调试；接入宿主后必须通过 BindPlugin 绑定真实插件对象。
        /// </summary>
        public FastDefectCoatViewModel()
        {
            Params = plugin.Params;
            Results = new ObservableCollection<NgDefectResult>();
            ClassifyResults = new ObservableCollection<NgDefectResult>();
            MaskRoiItems = new ObservableCollection<CoatRoiParamViewModel>();
            FeatureRows = new ObservableCollection<FastDefectSummaryRow>();
            FeatureDetailRows = new ObservableCollection<FeatureValueRow>();
            DebugLogs = new ObservableCollection<string>();
      
            LoadImageCommand = new RelayCommand(LoadImage, () => IsUiEditable);
            DrawRoiCommand = new RelayCommand(DrawRoi);
            GetRoiDataCommand = new RelayCommand(GetRoiData);
            DetectCommand = new RelayCommand(Detect, () => IsUiEditable);
            ShowClassifyCommand = new RelayCommand(ShowClassifyResult);
            ShowRuleSettingsCommand = new RelayCommand(ShowRuleSettings, () => IsUiEditable);
            ShowAdvancedSettingsCommand = new RelayCommand(ShowAdvancedSettings, () => IsUiEditable);
            SortFeatureRowsCommand = new RelayCommand(SortFeatureRows);
            GetAllFeaturesCommand = new RelayCommand(GetAllFeaturesForSelected, () => SelectedResult != null);
            ClearResultsCommand = new RelayCommand(ClearResults);
            SaveParamsCommand = new RelayCommand(SaveParams, () => IsUiEditable);
            LoadParamsCommand = new RelayCommand(LoadParams, () => IsUiEditable);
            SelectFeatureRulePathCommand = new RelayCommand(SelectFeatureRulePath, () => IsUiEditable);
            AddMaskRoiCommand = new RelayCommand(AddMaskRoi);
            DeleteMaskRoiCommand = new RelayCommand(DeleteMaskRoi, () => SelectedMaskRoi != null);

            plugin.InitObj();
            OnPropertyChanged(nameof(Params));
            UpdateRoiInfo();
            graySurface = new GraySurfaceController(OnGraySurfaceVisibilityChanged, AddDebug);
            InitializeBatchFeature();
            InitializeSortingFeature();
            AddDebug("模块初始化完成。");
            // 页面打开即预热检测链路，避免首次点击检测承担 JIT、原生和算子初始化开销
            long warmupMs = plugin.Warmup();
            if (warmupMs > 0)
                AddDebug("检测预热完成：" + warmupMs + " ms，候选=" + plugin.WarmupCandidateCount);
        }

        /// <summary>当前界面绑定的强类型参数。BindPlugin 或读取参数后会保持与 plugin.PluginParams 同步。</summary>
        public ParamsFastDefectCoat Params { get; private set; }
        /// <summary>提供给宿主框架读取的插件对象引用，始终返回当前绑定的 FastDefectCoatObj。</summary>
        public IPlugin PluginObject => plugin;
        /// <summary>提供给宿主框架读取的参数基类引用，实际类型应为 ParamsFastDefectCoat。</summary>
        public PluginParamsBase PluginParams => plugin.PluginParams;

        /// <summary>
        /// 三维灰度分布统计窗是否可见，与主图标题栏切换图标双向绑定。
        /// 设为 true 时显示并刷新；设为 false 时隐藏。
        /// </summary>
        public bool IsGraySurfaceVisible
        {
            get { return isGraySurfaceVisible; }
            set
            {
                if (isGraySurfaceVisible == value) return;
                if (value && IsBatchActive)
                {
                    OnPropertyChanged(nameof(IsGraySurfaceVisible));
                    return;
                }
                if (value)
                {
                    if (graySurface == null || !graySurface.SetVisible(true))
                    {
                        // 窗口创建或显示失败时保持未选中，避免状态与界面不一致
                        OnPropertyChanged(nameof(IsGraySurfaceVisible));
                        return;
                    }
                    isGraySurfaceVisible = true;
                    OnPropertyChanged(nameof(IsGraySurfaceVisible));
                    if (IsUiEditable) halconView?.SyncRoiFromParams(Params);
                    RefreshGraySurface();
                }
                else
                {
                    isGraySurfaceVisible = false;
                    OnPropertyChanged(nameof(IsGraySurfaceVisible));
                    graySurface?.SetVisible(false);
                }
            }
        }

        /// <summary>启用屏蔽ROI开关的界面包装；Params 本身不通知属性变更，切换后需要主动刷新三维灰度图。</summary>
        public bool EnableMaskRoi
        {
            get { return Params != null && Params.EnableMaskRoi; }
            set
            {
                if (Params == null || Params.EnableMaskRoi == value) return;
                Params.EnableMaskRoi = value;
                OnPropertyChanged(nameof(EnableMaskRoi));
                RefreshGraySurface();
            }
        }

        /// <summary>启用检测区域ROI开关；影响三维统计图 ROI 范围，切换后刷新三维窗口。</summary>
        public bool EnableLocalRoi
        {
            get => Params.EnableLocalRoi;
            set { if (Params.EnableLocalRoi == value) return; Params.EnableLocalRoi = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>位置跟随开关；影响 ROI/屏蔽区域，切换后刷新三维窗口。</summary>
        public bool EnablePositionFollow
        {
            get => Params.EnablePositionFollow;
            set { if (Params.EnablePositionFollow == value) return; Params.EnablePositionFollow = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>检测范围模式；切换后刷新三维窗口。</summary>
        public DetectRangeMode DetectMode
        {
            get => Params.DetectMode;
            set { if (Params.DetectMode == value) return; Params.DetectMode = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>位置跟随基准行坐标；改变后刷新三维窗口。</summary>
        public double BaseRow
        {
            get => Params.BaseRow;
            set { if (Params.BaseRow == value) return; Params.BaseRow = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>位置跟随基准列坐标；改变后刷新三维窗口。</summary>
        public double BaseCol
        {
            get => Params.BaseCol;
            set { if (Params.BaseCol == value) return; Params.BaseCol = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>位置跟随基准角度；改变后刷新三维窗口。</summary>
        public double BaseAngle
        {
            get => Params.BaseAngle;
            set { if (Params.BaseAngle == value) return; Params.BaseAngle = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>当前位置行坐标；改变后刷新三维窗口。</summary>
        public double CurrentRow
        {
            get => Params.CurrentRow;
            set { if (Params.CurrentRow == value) return; Params.CurrentRow = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>当前位置列坐标；改变后刷新三维窗口。</summary>
        public double CurrentCol
        {
            get => Params.CurrentCol;
            set { if (Params.CurrentCol == value) return; Params.CurrentCol = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>当前位置角度；改变后刷新三维窗口。</summary>
        public double CurrentAngle
        {
            get => Params.CurrentAngle;
            set { if (Params.CurrentAngle == value) return; Params.CurrentAngle = value; OnPropertyChanged(); RefreshGraySurface(); }
        }

        /// <summary>页面加载后把宿主窗口交给三维统计窗协调器，用于设置 Owner 与初始位置。</summary>
        public void AttachHostWindow(Window owner)
        {
            graySurface?.AttachHostWindow(owner);
        }

        /// <summary>
        /// 请求刷新三维灰度分布统计窗：统计窗隐藏时由控制器缓存最新参数，
        /// 窗口显示时自动补刷，不依赖调用方再点刷新按钮。
        /// </summary>
        private void RefreshGraySurface()
        {
            if (graySurface == null) return;
            if (IsBatchActive) return;
            graySurface.RequestRefresh(Params);
        }

        /// <summary>通知主界面刷新判定标准参数绑定。</summary>
        private void NotifyDetectionParamsChanged()
        {
            OnPropertyChanged(nameof(ObviousnessThreshold));
            OnPropertyChanged(nameof(RoiBrightnessGray));
        }

        /// <summary>通知主界面刷新 ROI 范围与位置跟随参数绑定。</summary>
        private void NotifyDetectionRoiParamsChanged()
        {
            OnPropertyChanged(nameof(EnableLocalRoi));
            OnPropertyChanged(nameof(EnableMaskRoi));
            OnPropertyChanged(nameof(ShowViewRoi));
            OnPropertyChanged(nameof(EditRole));
            OnPropertyChanged(nameof(EnablePositionFollow));
            OnPropertyChanged(nameof(DetectMode));
            OnPropertyChanged(nameof(BaseRow));
            OnPropertyChanged(nameof(BaseCol));
            OnPropertyChanged(nameof(BaseAngle));
            OnPropertyChanged(nameof(CurrentRow));
            OnPropertyChanged(nameof(CurrentCol));
            OnPropertyChanged(nameof(CurrentAngle));
        }

        /// <summary>统计窗被用户点击关闭按钮（等同隐藏）时同步图标状态，不反向调用 SetVisible。</summary>
        private void OnGraySurfaceVisibilityChanged(bool visible)
        {
            if (isGraySurfaceVisible == visible) return;
            isGraySurfaceVisible = visible;
            OnPropertyChanged(nameof(IsGraySurfaceVisible));
        }

        /// <summary>主检测结果表数据源。集合项持有 HObject 结果引用，清空或释放前必须先解除选中引用。</summary>
        public ObservableCollection<NgDefectResult> Results { get; }
        /// <summary>分类结果窗口数据源。与 Params.NgResults 同步，不单独拥有结果对象释放权。</summary>
        public ObservableCollection<NgDefectResult> ClassifyResults { get; }
        /// <summary>屏蔽 ROI 界面适配集合；每一项包装 Params.MaskRois 中的一个 CoatRoiParam。</summary>
        public ObservableCollection<CoatRoiParamViewModel> MaskRoiItems { get; }
        /// <summary>局部检测 ROI 的界面适配对象，包装 Params.LocalRoi。</summary>
        public CoatRoiParamViewModel LocalRoiItem { get; private set; }
        /// <summary>结果表的 Fast 特征摘要集合，展示 18 项规则特征对应的常用字段。</summary>
        public ObservableCollection<FastDefectSummaryRow> FeatureRows { get; }
        /// <summary>当前选中缺陷的完整特征明细集合，点击“获取全部特征”后会补齐更多特征。</summary>
        public ObservableCollection<FeatureValueRow> FeatureDetailRows { get; }
        /// <summary>界面调试日志集合，只用于排查流程，不写入参数文件。</summary>
        public ObservableCollection<string> DebugLogs { get; }
        /// <summary>Fast 特征分类规则配置对象，由插件对象持有并负责保存。</summary>
        public FastRuleConfig FastRuleConfig => plugin.FastRuleConfig;
        /// <summary>手动导入测试图像命令；正式宿主流程通常直接写入 Params.ho_Image。</summary>
        public ICommand LoadImageCommand { set; get; }
        /// <summary>刷新/创建当前编辑 ROI 的命令，不做检测，只同步 ViewROI 显示。</summary>
        public ICommand DrawRoiCommand { set; get; }
        /// <summary>从 ViewROI 拖拽框回读 Rectangle1 四坐标到当前编辑 ROI 的命令。</summary>
        public ICommand GetRoiDataCommand { set; get; }
        /// <summary>界面手动执行检测命令，内部仍通过 FastDefectCoatObj.ExecuteObj 进入主逻辑。</summary>
        public ICommand DetectCommand { set; get; }
        /// <summary>打开分类结果窗口命令，按当前 LastRunResult 重新执行分类结果刷新。</summary>
        public ICommand ShowClassifyCommand { set; get; }
        /// <summary>打开规则配置窗口命令，规则保存后会重新初始化分类对象。</summary>
        public ICommand ShowRuleSettingsCommand { set; get; }
        /// <summary>打开高级检测参数设置窗口命令（开发调试）。</summary>
        public ICommand ShowAdvancedSettingsCommand { set; get; }
        /// <summary>按面积降序重排特征摘要显示命令，不改变 Params.NgResults 原始顺序。</summary>
        public ICommand SortFeatureRowsCommand { set; get; }
        /// <summary>为当前选中缺陷补算完整特征命令，用于规则选型调试。</summary>
        public ICommand GetAllFeaturesCommand { set; get; }
        /// <summary>清空界面结果和插件运行输出命令，会释放插件拥有的输出 HObject。</summary>
        public ICommand ClearResultsCommand { set; get; }
        /// <summary>手动保存参数命令，会先同步 ROI/分区适配集合到 Params。</summary>
        public ICommand SaveParamsCommand { set; get; }
        /// <summary>手动读取参数命令，只替换算法参数，不随意释放宿主输入图像。</summary>
        public ICommand LoadParamsCommand { set; get; }
        /// <summary>选择特征规则文件路径命令，分类器参数路径会随规则路径自动维护。</summary>
        public ICommand SelectFeatureRulePathCommand { set; get; }
        /// <summary>新增屏蔽 ROI 命令，新 ROI 默认基于局部 ROI 中心生成 Rectangle1。</summary>
        public ICommand AddMaskRoiCommand { set; get; }
        /// <summary>删除当前屏蔽 ROI 命令，删除后会重排 Index/Name 并刷新 ViewROI。</summary>
        public ICommand DeleteMaskRoiCommand { set; get; }

        /// <summary>状态栏显示文本，所有长流程入口都会更新它，便于现场快速判断当前步骤。</summary>
        public string StatusText { get => statusText; set => SetProperty(ref statusText, value); }
        /// <summary>主图鼠标信息文本，来自主 HALCON 窗口坐标和灰度读取。</summary>
        public string MouseInfo { get => mouseInfo; set => SetProperty(ref mouseInfo, value); }
        /// <summary>预处理预览窗口鼠标信息文本，文字前缀与主图区分开。</summary>
        public string PreprocessMouseInfo { get => preprocessMouseInfo; set => SetProperty(ref preprocessMouseInfo, value); }
        /// <summary>图像尺寸文本，单位为像素，来源于 HALCON GetImageSize。</summary>
        public string ImageInfo { get => imageInfo; set => SetProperty(ref imageInfo, value); }
        /// <summary>当前调试图像文件名。宿主运行传图时不一定有文件名。</summary>
        public string ImageName { get => imageName; set => SetProperty(ref imageName, value); }
        /// <summary>当前编辑 ROI 的四坐标摘要，跟随 EditRole 在局部 ROI 和屏蔽 ROI 之间切换。</summary>
        public string RoiInfo { get => roiInfo; set => SetProperty(ref roiInfo, value); }
        /// <summary>本次手动执行或宿主执行耗时显示文本，不写入参数。</summary>
        public string RunElapsedText { get => runElapsedText; set => SetProperty(ref runElapsedText, value); }
        /// <summary>
        /// 当前 ROI 编辑角色。
        /// Local 表示参数面板和 ViewROI 操作 Params.LocalRoi；Mask 表示操作 SelectedMaskRoi.Model。
        /// </summary>
        public RoiEditRole EditRole
        {
            get => Params.EditRole;
            set
            {
                if (Params.EditRole == value) return;
                Params.EditRole = value;
                if (Params.EditRole == RoiEditRole.Mask && SelectedMaskRoi == null && MaskRoiItems.Count > 0)
                    SelectedMaskRoi = MaskRoiItems[0];
                SyncRectangle1FieldsFromEditRoi();
                SyncViewFromEditRoi();
                OnPropertyChanged();
            }
        }
        /// <summary>
        /// 是否显示主图 ViewROI 控制框。
        /// 只影响界面上的 ROI 框显示和拖拽，不清空已经保存的 Rectangle1 四坐标。
        /// </summary>
        public bool ShowViewRoi
        {
            get => Params.ShowViewRoi;
            set
            {
                if (Params.ShowViewRoi == value) return;
                Params.ShowViewRoi = value;
                OnPropertyChanged();

                if (value)
                {
                    halconView?.RefreshFromParams(Params, false);
                    SyncViewFromEditRoi();
                }
                else
                {
                    halconView?.SetViewRoiVisible(false);
                }
            }
        }
        /// <summary>当前编辑 Rectangle1 的 Row1。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditRoiRow1 { get => GetEditRoiValue(item => item.Row1); set => SetEditRoiValue(value, (item, newValue) => item.Row1 = newValue); }
        /// <summary>当前编辑 Rectangle1 的 Col1。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditRoiCol1 { get => GetEditRoiValue(item => item.Col1); set => SetEditRoiValue(value, (item, newValue) => item.Col1 = newValue); }
        /// <summary>当前编辑 Rectangle1 的 Row2。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditRoiRow2 { get => GetEditRoiValue(item => item.Row2); set => SetEditRoiValue(value, (item, newValue) => item.Row2 = newValue); }
        /// <summary>当前编辑 Rectangle1 的 Col2。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditRoiCol2 { get => GetEditRoiValue(item => item.Col2); set => SetEditRoiValue(value, (item, newValue) => item.Col2 = newValue); }

        /// <summary>当前编辑 Rectangle1 的 TopOffsetRow。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditTopOffsetRow { get => GetEditRoiValue(item => item.TopOffsetRow); set => SetEditRoiValue(value, (item, newValue) => item.TopOffsetRow = newValue); }


        /// <summary>当前编辑 Rectangle1 的 BottomOffsetRow。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditBottomOffsetRow { get => GetEditRoiValue(item => item.BottomOffsetRow); set => SetEditRoiValue(value, (item, newValue) => item.BottomOffsetRow = newValue); }

        /// <summary>当前编辑 Rectangle1 的 LeftOffsetCol。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditLeftOffsetCol { get => GetEditRoiValue(item => item.LeftOffsetCol); set => SetEditRoiValue(value, (item, newValue) => item.LeftOffsetCol = newValue); }


        /// <summary>当前编辑 Rectangle1 的 LeftOffsetCol。它不是独立字段，读写会直接落到局部 ROI 或选中屏蔽 ROI。</summary>
        public double EditRightOffsetCol { get => GetEditRoiValue(item => item.RightOffsetCol); set => SetEditRoiValue(value, (item, newValue) => item.RightOffsetCol = newValue); }



        /// <summary>检测分数（0.01~1，默认 0.10；统一响应 z 单曲线，z=8.55≈0.111、z=17.1=0.5；内部阈值固定，仅按 score≥S 过滤）。</summary>
        public double ObviousnessThreshold
        {
            get => Params.ObviousnessThreshold;
            set
            {
                double normalized = GrayHillDetectionParams.NormalizeObviousnessThreshold(value, Params.ObviousnessThreshold);
                if (Params.ObviousnessThreshold == normalized) return;
                Params.ObviousnessThreshold = normalized;
                OnPropertyChanged();
                RefreshGraySurface();
            }
        }

        /// <summary>灰度均值：旧参数兼容只读属性（界面已隐藏，生产检测按 ROI 自动估计）。</summary>
        public double RoiBrightnessGray => Params.RoiBrightnessGray;

        /// <summary>NG Region 预览标题，随 SelectedResult 改变。</summary>
        public string RegionPreviewTitle => SelectedResult == null ? "NG Region：未选择缺陷" : string.Format("NG Region：#{0} {1} {2}", SelectedResult.Index, SelectedResult.ClassName, SelectedResult.Polarity);
        /// <summary>NG 小图预览标题，随 SelectedResult 改变。</summary>
        public string SmallPreviewTitle => SelectedResult == null ? "NG小图：未选择缺陷" : string.Format("NG小图：#{0} {1}", SelectedResult.Index, SelectedResult.ClassName);
        /// <summary>预处理预览固定标题，说明叠加颜色含义。</summary>
        public string PreprocessPreviewTitle => "检测叠加图：原图灰度 + 暗区(蓝) + 亮区(黄) + 未分类(绿) + 未达要求(橙) + 已分类(红)";
        /// <summary>
        /// 当前选中的屏蔽 ROI。
        /// 切换时会刷新参数面板四坐标，并在 Mask 编辑模式下同步主图 ViewROI。
        /// </summary>
        public CoatRoiParamViewModel SelectedMaskRoi
        {
            get => selectedMaskRoi;
            set
            {
                if (SetProperty(ref selectedMaskRoi, value))
                {
                    (DeleteMaskRoiCommand as RelayCommand)?.RaiseCanExecuteChanged();
                    if (value != null && Params.EditRole == RoiEditRole.Mask)
                    {
                        NormalizeRoiDerivedFields(value.Model);
                        UpdateRoiInfo();
                    }
                    RefreshEditRoiBindings();
                    if (value != null && Params.EditRole == RoiEditRole.Mask)
                        SyncViewFromEditRoi();
                }
            }
        }
        /// <summary>当前选中的缺陷结果。改变后刷新预览图、特征明细和“获取全部特征”命令状态。</summary>
        public NgDefectResult SelectedResult
        {
            get => selectedResult;
            set
            {
                if (SetProperty(ref selectedResult, value))
                {
                    if (value != null && (selectedFeatureRow == null || selectedFeatureRow.DefectIndex != value.Index))
                        SelectedFeatureRow = FeatureRows.FirstOrDefault(item => item.DefectIndex == value.Index);
                    OnPropertyChanged(nameof(RegionPreviewTitle));
                    OnPropertyChanged(nameof(SmallPreviewTitle));
                    RefreshFeatureDetailRows();
                    RefreshSelectedPreview();
                    (GetAllFeaturesCommand as RelayCommand)?.RaiseCanExecuteChanged();
                }
            }
        }

        /// <summary>当前选中的特征摘要行。表格选行时按 DefectIndex 反向定位 SelectedResult。</summary>
        public FastDefectSummaryRow SelectedFeatureRow
        {
            get => selectedFeatureRow;
            set
            {
                if (SetProperty(ref selectedFeatureRow, value) && value != null)
                    SelectedResult = Results.FirstOrDefault(item => item.Index == value.DefectIndex);
            }
        }

        /// <summary>
        /// 框架把 MEF 创建的插件对象绑定到页面时调用。
        /// 页面不重新创建参数，只引用宿主插件已有的 PluginParams，保证保存、运行、输出都落在同一个对象上。
        /// </summary>
        public void BindPlugin(IPlugin pluginObject)
        {
            FastDefectCoatObj typed = pluginObject as FastDefectCoatObj;
            if (typed == null)
            {
                StatusText = "绑定插件失败：传入对象不是 FastDefectCoatObj。";
                AddDebug(StatusText);
                return;
            }

            ResetBatchForRebind();
            if (!ReferenceEquals(plugin, typed))
                plugin.ReleaseOutputs();

            plugin = typed;
            if (!(plugin.PluginParams is ParamsFastDefectCoat))
                plugin.SetParams(new ParamsFastDefectCoat());

            Params = plugin.Params;
            plugin.InitObj();
            RebuildUiAdaptersFromParams();
            RefreshBindings();
            InitializeConfigWatcher();
            NotifyUiEditableChanged();
            AddDebug("已绑定宿主插件对象。");
        }

        /// <summary>
        /// 从插件参数刷新界面绑定和 ROI 显示。
        /// 宿主加载 XML 参数、外部流程运行后都会调用该入口。
        /// </summary>
        public void RefreshBindings()
        {
            if (!IsLoadedImageStillCurrent())
                InvalidateImagePathForExternalExecution();
            OnPropertyChanged(nameof(Params));
            OnPropertyChanged(nameof(PluginParams));
            OnPropertyChanged(nameof(FastRuleConfig));
            NotifyDetectionParamsChanged();
            NotifyDetectionRoiParamsChanged();
            OnPropertyChanged(nameof(ShowViewRoi));
            OnPropertyChanged(nameof(EnableMaskRoi));
            SyncRectangle1FieldsFromEditRoi();
            UpdateRoiInfo();
            halconView?.RefreshFromParams(Params, Params.ho_Image != null && Params.ho_Image.IsInitialized());
            SyncViewFromEditRoi();
            RefreshResultCollectionsFromParams();
            RefreshGraySurface();
            RefreshWatcherTargets();
        }

        /// <summary>
        /// 宿主点击“执行”入口。
        /// 先同步当前 ROI 参数，再调用插件对象 ExecuteObj，最后刷新结果表和 HALCON 叠加显示。
        /// </summary>
        public PluginViewActionResult RunFromHost()
        {
            if (!IsUiEditable)
                return PluginViewActionResult.Fail(IsClosed ? "插件页面已关闭。" : "批量执行或检测进行中，无法单次执行。");
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                Detect();
                watch.Stop();
                return Params.m_bRunSuccess
                    ? PluginViewActionResult.Ok(Params.m_strRunMessage, watch.ElapsedMilliseconds)
                    : PluginViewActionResult.Fail(Params.m_strRunMessage, watch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                watch.Stop();
                StatusText = "宿主执行失败：" + ex.Message;
                AddDebug(StatusText);
                return PluginViewActionResult.Fail(StatusText, watch.ElapsedMilliseconds);
            }
        }

        /// <summary>
        /// 宿主点击“保存”入口。
        /// 保存顺序固定为：分类规则独立参数 -> 主检测参数，避免主参数保存成功但规则 XML 未更新。
        /// </summary>
        public PluginViewActionResult SaveFromHost(string filePath)
        {
            if (!IsUiEditable)
                return PluginViewActionResult.Fail(IsClosed ? "插件页面已关闭。" : "批量执行或检测进行中，无法保存参数。");
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                BeforeSave();
                string basePath = DefaultConfigPathService.NormalizeParamsBasePath(filePath);
                EnsureRuleConfigPathForParamFile(basePath);
                if (!SaveCurrentRuleConfig())
                {
                    watch.Stop();
                    AfterSave(false);
                    return PluginViewActionResult.Fail(StatusText, watch.ElapsedMilliseconds);
                }
                plugin.moduleInfo.filePath = basePath;
                plugin.Params.filePath = basePath;
                bool success = plugin.saveParams();
                if (success)
                {
                    MarkOwnConfigFilesSaved();
                    RefreshWatcherTargets();
                    MarkAdvancedSettingsSaved();
                }
                AfterSave(success);
                watch.Stop();
                return success
                    ? PluginViewActionResult.Ok("快速缺陷检测参数保存成功。", watch.ElapsedMilliseconds)
                    : PluginViewActionResult.Fail("快速缺陷检测参数保存失败。", watch.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                watch.Stop();
                AfterSave(false);
                StatusText = "宿主保存失败：" + ex.Message;
                AddDebug(StatusText);
                return PluginViewActionResult.Fail(StatusText, watch.ElapsedMilliseconds);
            }
        }

        /// <summary>
        /// 宿主关闭插件可视化页面入口。
        /// 这里只释放页面显示资源，不释放检测输出；检测输出由下次 ExecuteObj 前或插件对象 DisPoseObj 时释放。
        /// </summary>
        public void CloseFromHost()
        {
            Close();
            GC.Collect();
        }

        /// <summary>宿主执行前通知入口，只更新界面状态，不修改检测参数。</summary>
        public void BeforeRun()
        {
            StatusText = "准备执行快速缺陷检测。";
        }

        /// <summary>宿主执行后通知入口，刷新耗时和成功/失败状态文本。</summary>
        public void AfterRun(bool success, long elapsedMs)
        {
            // 宿主可能已替换输入图或 ROI，自动同步主图 ROI 框，无需用户再点“绘制/刷新ROI”
            if (IsUiEditable && Params != null && Params.ho_Image != null)
                halconView?.SyncRoiFromParams(Params);
            RunElapsedText = string.Format("耗时：{0} ms", elapsedMs);
            StatusText = success
                ? (string.IsNullOrWhiteSpace(Params.m_strRunMessage) ? "宿主执行完成。" : Params.m_strRunMessage)
                : Params.m_strRunMessage;
        }

        /// <summary>宿主保存前通知入口，先回读当前 ViewROI 四坐标到参数。</summary>
        public void BeforeSave()
        {
            GetRoiData();
            StatusText = "准备保存快速缺陷检测参数。";
        }

        /// <summary>宿主保存后通知入口，更新界面状态和调试日志。</summary>
        public void AfterSave(bool success)
        {
            StatusText = success ? "参数保存成功，分类规则已同步保存。" : "参数保存失败。";
            AddDebug(StatusText);
        }

        /// <summary>宿主关闭前通知入口，只更新状态；实际释放由 CloseFromHost/Close 完成。</summary>
        public void BeforeClose()
        {
            StatusText = "插件页面准备关闭。";
        }

        /// <summary>
        /// 插件对象在页面外部被宿主流程调用后，页面从 PluginParams 回读输出并刷新显示。
        /// </summary>
        public void OnPluginExecutedFromOutside(PluginExecuteCompletedEventArgs e)
        {
            if (!IsLoadedImageStillCurrent())
                InvalidateImagePathForExternalExecution();
            if (!IsUiEditable) return;
            RefreshResultCollectionsFromParams();
            halconView?.SyncRoiFromParams(Params);
            halconView?.ShowRunResult(Params.ho_DetectRegion, Params.ho_MaskRoiRegion, Params.ho_ResultRegion, Params.NgResults);
            ShowPreprocessPreview(true);
            RefreshGraySurface();
            RunElapsedText = string.Format("耗时：{0} ms", e == null ? Params.m_fElapsedMs : e.ElapsedMs);
            StatusText = e == null ? Params.m_strRunMessage : e.Message;
        }

        /// <summary>
        /// 绑定主图 HALCON 显示适配器。
        /// 适配器负责 ViewROI 拖拽事件，ViewModel 在 OnRoiChanged 中把四坐标回写到当前编辑 ROI。
        /// </summary>
        public void AttachHalconView(HalconViewRoiAdapter view)
        {
            halconView = view;
            halconView.RoiChanged += OnRoiChanged;
            halconView.MouseMoved += e => MouseInfo = e.Text;
            halconView.RefreshFromParams(Params, true);
            AddDebug("HALCON显示控件已初始化：WindowsFormsHost + HWindowControl + ViewROI。");
        }

        /// <summary>
        /// 绑定三个预览 HALCON 窗口。
        /// 这里仅创建显示适配器，不接管 Params 或 NgDefectResult 中业务 HObject 的所有权。
        /// </summary>
        public void AttachPreviewWindows(HWindowControl region, HWindowControl small, HWindowControl preprocess)
        {
            regionWindow = region;
            smallWindow = small;
            preprocessWindow = preprocess;
            regionPreview = new HalconPreviewAdapter(regionWindow);
            smallPreview = new HalconPreviewAdapter(smallWindow);
            preprocessPreview = new HalconPreviewAdapter(preprocessWindow);
            if (preprocessPreview != null)
                preprocessPreview.MouseMoved += OnPreprocessMouseMove;
            AddDebug("NG Region、NG小图、预处理阈值图显示控件已初始化。");
        }

        /// <summary>
        /// 释放页面显示资源。
        /// 只关闭适配器和显示副本，不释放宿主输入图像，也不直接释放插件输出结果。
        /// </summary>
        public void Close()
        {
            SaveFolderParamsForCurrentFolder();
            ShutdownBatchAndWatcher();
            pendingRoiReleaseRefresh = false;
            if (roiReleaseTimer != null)
            {
                roiReleaseTimer.Stop();
                roiReleaseTimer.Tick -= OnRoiReleaseTimerTick;
                roiReleaseTimer = null;
            }
            if (graySurface != null)
            {
                graySurface.Dispose();
                graySurface = null;
            }
            isGraySurfaceVisible = false;
            if (halconView != null)
            {
                halconView.RoiChanged -= OnRoiChanged;
                halconView.Dispose();
                halconView = null;
            }
            if (preprocessPreview != null)
                preprocessPreview.MouseMoved -= OnPreprocessMouseMove;
            LoadImageCommand = null;
            DrawRoiCommand = null;
            GetRoiDataCommand = null;
            DetectCommand = null;
            ShowClassifyCommand = null;
            ShowRuleSettingsCommand = null;
            ShowAdvancedSettingsCommand = null;
            if (advancedSettingsWindow != null)
            {
                advancedSettingsWindow.Close();
                advancedSettingsWindow = null;
            }
            SortFeatureRowsCommand = null;
            GetAllFeaturesCommand = null;
            ClearResultsCommand = null;
            SaveParamsCommand = null;
            LoadParamsCommand = null;
            SelectFeatureRulePathCommand = null;
            AddMaskRoiCommand = null;
            DeleteMaskRoiCommand = null;
            LoadFolderCommand = null;
            PrevImageCommand = null;
            NextImageCommand = null;
            BatchRunCommand = null;
            ClearBatchRecordsCommand = null;
            SelectBatchExportPathCommand = null;
            ClearSortingCommands();



            regionPreview?.Dispose();
            smallPreview?.Dispose();
            preprocessPreview?.Dispose();
            regionPreview = null;
            smallPreview = null;
            preprocessPreview = null;

            Results.Clear();
            ClassifyResults.Clear();
            MaskRoiItems.Clear();
            Results.Clear();
            ClassifyResults.Clear();
            FeatureRows.Clear();
            FeatureDetailRows.Clear();
            DebugLogs.Clear();
           



        }

        /// <summary>主图和当前预览图全部自适应显示，不改变任何参数。</summary>
        public void FitAllViews()
        {
            halconView?.ShowImage(Params.ho_Image, true);
            RefreshSelectedPreview();
        }

        /// <summary>NG Region 预览窗口自适应显示，不改变 SelectedResult。</summary>
        public void FitRegionView()
        {
            ShowRegionPreview(true);
        }

        /// <summary>NG 小图预览窗口自适应显示，不改变 SelectedResult。</summary>
        public void FitSmallView()
        {
            ShowSmallPreview(true);
        }

        /// <summary>预处理/阈值预览窗口自适应显示，不重新执行检测。</summary>
        public void FitPreprocessView()
        {
            ShowPreprocessPreview(true);
        }

        /// <summary>
        /// 文本框手动输入 ROI 后的同步入口。
        /// 会把当前编辑 Rectangle1 四坐标归一化后同步到 Params 和 ViewROI。
        /// </summary>
        public void SyncRoiFromText()
        {
            CommitEditRoiFieldsToModel();
            SyncViewFromEditRoi();
            UpdateRoiInfo();
        }

        /// <summary>
        /// Demo 手动读图入口。
        /// 自己读入的图像由 Params.OwnsInputImage 标记为插件拥有，后续 Clear/Release 时才允许释放。
        /// </summary>
        private void LoadImage()
        {
            if (!IsUiEditable) return;
            OpenFileDialog dialog = new OpenFileDialog { Filter = "图像文件|*.bmp;*.jpg;*.jpeg;*.png;*.tif;*.tiff|所有文件|*.*" };
            if (dialog.ShowDialog() != true) return;
            try
            {
                LoadImageFile(dialog.FileName);
            }
            catch (Exception ex)
            {
                StatusText = "导入图像失败：" + ex.Message;
                AddDebug(StatusText);
            }
        }

        /// <summary>
        /// 统一图像加载入口：加载图像、文件夹首图、批量执行和上一张/下一张共用。
        /// </summary>
        private void LoadImageFile(string filePath)
        {
            ClearResults();
            halconView?.ClearImage();
            Params.ReleaseOwnedInputImage();
            loadedImageObject = null;
            loadedImagePath = null;
            if (!string.Equals(CurrentImagePath, "--", StringComparison.Ordinal))
                CurrentImagePath = "--";
            HOperatorSet.ReadImage(out Params.ho_Image, filePath);
            Params.OwnsInputImage = true;
            loadedImageObject = Params.ho_Image;
            loadedImagePath = filePath;
            CurrentImagePath = filePath;
            ImageName = Path.GetFileName(filePath);
            HOperatorSet.GetImageSize(Params.ho_Image, out HTuple width, out HTuple height);
            ImageInfo = string.Format("图像大小(W*H): {0}*{1}", width, height);

            halconView?.RefreshFromParams(Params, true);
            regionPreview?.ShowImage(Params.ho_Image, true);
            smallPreview?.ShowImage(Params.ho_Image, true);
            preprocessPreview?.ShowImage(Params.ho_Image, true);
            RefreshGraySurface();

            AddDebug("导入图像：" + filePath);
            StatusText = "已导入图像：" + ImageName;
        }

        /// <summary>
        /// 刷新当前编辑 ROI 到主图 ViewROI。
        /// 只更新 ROI 显示，不执行检测，也不修改检测算法参数以外的状态。
        /// </summary>
        private void DrawRoi()
        {
            SyncParamsFromAdapterItems();
            CommitEditRoiFieldsToModel();
            halconView?.RefreshFromParams(Params, false);
            SyncViewFromEditRoi();
            AddDebug("刷新矩形ROI，可在图像窗口拖动调整。");
            StatusText = "已创建/刷新矩形ROI，可在图像窗口拖动调整。";
        }

        /// <summary>
        /// 从 ViewROI 回读当前 Rectangle1 四坐标，并同步到局部 ROI 或选中屏蔽 ROI。
        /// 这是拖拽后让界面参数跟着变化的关键入口。
        /// </summary>
        private void GetRoiData()
        {
            SyncParamsFromAdapterItems();
            PullViewRoiToEditModel();
            OnPropertyChanged(nameof(Params));
            RefreshEditRoiBindings();
            UpdateRoiInfo();
            RefreshGraySurface();
            AddDebug("ROI数据已同步：" + RoiInfo);
            StatusText = "ROI数据已同步到参数。";
        }

        /// <summary>
        /// 手动检测入口。
        /// 先回读 ROI，再调用插件主逻辑 ExecuteObj；界面层只刷新结果，不在这里改检测算法。
        /// </summary>
        private void Detect()
        {
            if (!IsUiEditable) return;
            ExecuteCurrentImageSingle(true);
        }

        /// <summary>
        /// 打开分类规则设置窗口。
        /// 规则窗口编辑的是分类模块独立配置，保存后再回写到插件持有的配置对象。
        /// </summary>
        private void ShowRuleSettings()
        {
            if (!IsUiEditable) return;
            plugin.EnsureDefaultConfigPaths();
            OnPropertyChanged(nameof(Params));
            if (ruleSettingsWindow != null)
            {
                ruleSettingsWindow.Activate();
                return;
            }

            ClearRuleCollectionEditState();
            var ruleVm = new FastRuleSettingsViewModel(
                plugin.FastRuleConfig,
                Params.RuleConfigPath,
                DefaultConfigPathService.GetDefaultFeatureRulePath());
            ruleVm.Saved += OnRuleSettingsSaved;
            ruleSettingsWindow = new FastRuleSettingsWindow
            {
                DataContext = ruleVm
            };
            SetSafeOwner(ruleSettingsWindow);
            ruleSettingsWindow.Closed += (s, e) =>
            {
                ruleVm.Saved -= OnRuleSettingsSaved;
                ruleSettingsWindow = null;
                AddDebug("分类规则设置窗口已关闭。");
            };
            ruleSettingsWindow.Show();
        }

        /// <summary>
        /// 打开高级检测参数设置窗口（开发调试）。
        /// 参数修改即时写回 Params 并刷新三维统计图；保存按钮写插件参数文件，关闭时提示未保存。
        /// </summary>
        private void ShowAdvancedSettings()
        {
            if (!IsUiEditable) return;
            if (advancedSettingsWindow != null)
            {
                advancedSettingsWindow.Activate();
                return;
            }
            if (Params.AdvancedDetection == null)
                Params.AdvancedDetection = new AdvancedDetectionParams();
            var advancedVm = new AdvancedSettingsViewModel(Params.AdvancedDetection);
            advancedVm.ValuesChanged += OnAdvancedSettingsChanged;
            advancedVm.SaveRequested += OnAdvancedSettingsSaveRequested;
            advancedVm.ChangesDiscarded += OnAdvancedSettingsDiscarded;
            advancedSettingsWindow = new AdvancedSettingsWindow
            {
                DataContext = advancedVm
            };
            SetSafeOwner(advancedSettingsWindow);
            advancedSettingsWindow.Closed += (s, e) =>
            {
                advancedVm.ValuesChanged -= OnAdvancedSettingsChanged;
                advancedVm.SaveRequested -= OnAdvancedSettingsSaveRequested;
                advancedVm.ChangesDiscarded -= OnAdvancedSettingsDiscarded;
                advancedSettingsWindow = null;
                AddDebug("高级参数设置窗口已关闭。");
            };
            advancedSettingsWindow.Show();
        }

        /// <summary>高级参数实时变化回调：立即应用到当前参数并刷新三维统计图，无需点击保存。</summary>
        private void OnAdvancedSettingsChanged(object sender, EventArgs e)
        {
            AdvancedSettingsViewModel vm = sender as AdvancedSettingsViewModel;
            if (vm == null) return;
            Params.AdvancedDetection = vm.Values.CloneNormalized();
            OnPropertyChanged(nameof(Params));
            RefreshGraySurface();
            StatusText = "高级参数已生效（尚未保存到参数文件）。";
        }

        /// <summary>高级参数放弃未保存修改后回调：运行参数已回滚，更新状态提示。</summary>
        private void OnAdvancedSettingsDiscarded(object sender, EventArgs e)
        {
            StatusText = "已恢复为上次保存的高级参数。";
            AddDebug(StatusText);
        }

        /// <summary>主界面保存参数成功后，同步刷新已打开高级窗口的已保存基线。</summary>
        private void MarkAdvancedSettingsSaved()
        {
            AdvancedSettingsViewModel vm = advancedSettingsWindow == null
                ? null : advancedSettingsWindow.DataContext as AdvancedSettingsViewModel;
            vm?.MarkSaved();
        }

        /// <summary>高级参数保存回调：写入插件参数文件并刷新配置监听状态。</summary>
        private void OnAdvancedSettingsSaveRequested(object sender, AdvancedSettingsSaveRequestedEventArgs e)
        {
            if (e == null) return;
            Params.AdvancedDetection = e.Values.CloneNormalized();
            OnPropertyChanged(nameof(Params));
            RefreshGraySurface();
            try
            {
                string basePath = !string.IsNullOrWhiteSpace(plugin.moduleInfo.filePath)
                    ? plugin.moduleInfo.filePath
                    : Params.filePath;
                if (!plugin.SaveParams(string.IsNullOrWhiteSpace(basePath) ? "" : basePath))
                {
                    e.ErrorMessage = "插件参数文件写入失败";
                    return;
                }
                e.Success = true;
                MarkOwnConfigFilesSaved();
                RefreshWatcherTargets();
                StatusText = "高级参数已保存到参数文件。";
                AddDebug(StatusText + "：" + DefaultConfigPathService.ResolveParamsXmlFile(Params.filePath));
            }
            catch (Exception ex)
            {
                e.ErrorMessage = ex.Message;
            }
        }

        /// <summary>
        /// 插件运行在框架宿主中时，宿主不一定由标准 WPF Application 启动。
        /// 因此 Application.Current 或 MainWindow 可能为空，打开子窗口前必须防空；
        /// 有宿主主窗口时设置 Owner，便于窗口跟随宿主；没有时直接独立显示，避免空引用。
        /// </summary>
        private static void SetSafeOwner(Window window)
        {
            if (window == null)
                return;

            Application app = Application.Current;
            if (app == null || app.MainWindow == null || ReferenceEquals(app.MainWindow, window))
                return;

            window.Owner = app.MainWindow;
        }

        /// <summary>
        /// 分类规则窗口保存事件回调。
        /// 这里只同步规则配置并重新 InitObj，不改检测参数、ROI 参数或当前图像。
        /// </summary>
        private void OnRuleSettingsSaved(object sender, EventArgs e)
        {
            FastRuleSettingsViewModel vm = sender as FastRuleSettingsViewModel;
            if (vm == null) return;
            RequestRuleSettingsApply(vm);
        }

        /// <summary>
        /// 清理规则窗口中 DataGrid 使用的集合视图编辑状态。
        /// 避免关闭窗口时 DataGrid 仍在编辑单元格，下次 Show 重新刷新视图时报 DeferRefresh 异常。
        /// </summary>
        private void ClearRuleCollectionEditState()
        {
            ClearEditableView(FastRuleConfig.NgTypes);
            ClearEditableView(ClassifyResults);
        }

        /// <summary>
        /// 尝试提交或取消集合视图中的 DataGrid 编辑事务。
        /// 这是窗口复用前的界面状态清理，不影响业务参数内容。
        /// </summary>
        private static void ClearEditableView(System.Collections.IEnumerable source)
        {
            if (source == null) return;
            IEditableCollectionView view = CollectionViewSource.GetDefaultView(source) as IEditableCollectionView;
            if (view == null) return;

            try
            {
                if (view.IsAddingNew)
                    view.CommitNew();
                if (view.IsEditingItem)
                    view.CommitEdit();
            }
            catch
            {
                try
                {
                    if (view.IsAddingNew)
                        view.CancelNew();
                    if (view.IsEditingItem)
                        view.CancelEdit();
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// 显示按规则重新分类后的结果窗口。
        /// 该入口复用 LastRunResult 的检测结果，不重新跑阈值检测。
        /// </summary>
        private void ShowClassifyResult()
        {
            if (plugin.LastRunResult == null || plugin.LastRunResult.DetectResult == null)
            {
                StatusText = "请先执行检测，再Show分类结果。";
                MessageBox.Show("请先执行检测，再Show分类结果。", "分类结果", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var refreshed = plugin.ClassifyLastResult();
            ClearUiResultReferences();
            Results.Clear();
            ClassifyResults.Clear();
            FeatureRows.Clear();
            FeatureDetailRows.Clear();
            foreach (NgDefectResult item in Params.NgResults)
                item.Dispose();
            Params.NgResults.Clear();
            foreach (NgDefectResult item in refreshed)
                Params.NgResults.Add(item);

            HObject classifyDetailImage = Params.ho_PreprocessImage ?? Params.ho_Image;
            foreach (NgDefectResult item in Params.NgResults)
            {
                // 分类结果窗口需要小图与灰度均值，显示前统一补算
                ResultDetailMaterializer.Materialize(item, classifyDetailImage, true, true);
                ClassifyResults.Add(item);
                Results.Add(item);
                FeatureRows.Add(CreateSummaryRow(item));
            }

            SelectedResult = Results.FirstOrDefault();
            SelectedFeatureRow = FeatureRows.FirstOrDefault();
            plugin.RefreshClassifiedDisplayRegions();
            RefreshGraySurface();

            foreach (NgDefectResult item in ClassifyResults)
                AddDebug(string.Format("分类#{0}：{1}，来源={2}，规则={3}", item.Index, item.ClassName, item.Source, item.HitRule));

            if (classifyResultWindow != null)
            {
                classifyResultWindow.DataContext = ClassifyResults;
                classifyResultWindow.Activate();
            }
            else
            {
                classifyResultWindow = new ClassifyResultWindow
                {
                    DataContext = ClassifyResults
                };
                SetSafeOwner(classifyResultWindow);
                classifyResultWindow.Closed += (s, e) => classifyResultWindow = null;
                classifyResultWindow.Show();
            }
            StatusText = "分类结果窗口已显示。NG列表顺序即优先级，靠前优先。";
        }

        /// <summary>仅重排界面摘要表显示顺序，不修改检测结果集合和分类结果集合。</summary>
        private void SortFeatureRows()
        {
            var sorted = FeatureRows.OrderByDescending(item => item.Length).ToList();
            FeatureRows.Clear();
            foreach (var item in sorted) FeatureRows.Add(item);
            AddDebug("特征输出已按长度降序排序。");
        }

        /// <summary>
        /// 新增屏蔽 ROI。
        /// 默认在局部 ROI 中心附近生成 Rectangle1，并切换到 Mask 编辑角色，方便立即拖动。
        /// </summary>
        private void AddMaskRoi()
        {
            int index = Params.MaskRois.Count + 1;
            CoatRoiParam roi = new CoatRoiParam
            {
                Index = index,
                Enabled = true,
                Name = "屏蔽ROI-" + index,
                Row1 = GetRoiCenterRow(Params.LocalRoi) - GetRoiHeight(Params.LocalRoi) / 4.0,
                Row2 = GetRoiCenterRow(Params.LocalRoi) + GetRoiHeight(Params.LocalRoi) / 4.0,
                Col1 = GetRoiCenterCol(Params.LocalRoi) - GetRoiWidth(Params.LocalRoi) / 4.0,
                Col2 = GetRoiCenterCol(Params.LocalRoi) + GetRoiWidth(Params.LocalRoi) / 4.0
            };
            NormalizeRoiDerivedFields(roi);
            Params.MaskRois.Add(roi);
            CoatRoiParamViewModel roiItem = CreateMaskRoiItem(roi);
            MaskRoiItems.Add(roiItem);
            SelectedMaskRoi = roiItem;
            EditRole = RoiEditRole.Mask;
            SyncRectangle1FieldsFromEditRoi();
            halconView?.RefreshFromParams(Params, false);
            SyncViewFromEditRoi();
            AddDebug("新增屏蔽ROI：" + roi.Name);
        }

        /// <summary>
        /// 删除当前屏蔽 ROI。
        /// 删除后重新编号并重建 UI 适配项，避免界面集合与 Params.MaskRois 不一致。
        /// </summary>
        private void DeleteMaskRoi()
        {
            if (SelectedMaskRoi == null) return;
            Params.MaskRois.Remove(SelectedMaskRoi.Model);
            MaskRoiItems.Remove(SelectedMaskRoi);
            for (int i = 0; i < Params.MaskRois.Count; i++)
            {
                Params.MaskRois[i].Index = i + 1;
                Params.MaskRois[i].Name = "屏蔽ROI-" + (i + 1);
            }
            RebuildMaskRoiItemsFromParams();
            SelectedMaskRoi = MaskRoiItems.FirstOrDefault();
            if (SelectedMaskRoi == null) Params.EditRole = RoiEditRole.Local;
            SyncRectangle1FieldsFromEditRoi();
            halconView?.RefreshFromParams(Params, false);
            SyncViewFromEditRoi();
            AddDebug("删除屏蔽ROI。");
        }

        /// <summary>
        /// 清空当前界面结果并释放插件拥有的运行输出。
        /// 注意：手动导入图像是否释放由 Params.OwnsInputImage 决定，宿主图像不在这里无条件释放。
        /// </summary>
        private void ClearResults()
        {
            ClearUiResultReferences();
            halconView?.ClearRunResult();
            Results.Clear();
            ClassifyResults.Clear();
            FeatureRows.Clear();
            FeatureDetailRows.Clear();
            DebugLogs.Clear();
            plugin.ReleaseOutputs();
            regionPreview?.Clear();
            smallPreview?.Clear();
            preprocessPreview?.Clear();
            AddDebug("已清空检测结果、分类结果和特征列表。");
        }

        /// <summary>
        /// 手动保存参数。
        /// 保存前先把 ROI/分区 UI 适配集合写回 Params，再保存主 XML 和分类规则配置。
        /// </summary>
        private void SaveParams()
        {
            if (!IsUiEditable) return;
            SyncParamsFromAdapterItems();
            SaveFileDialog dialog = new SaveFileDialog { Filter = "XML参数|*.xml", FileName = "ParamsFastDefectCoat.xml" };
            if (dialog.ShowDialog() != true) return;

            string basePath = DefaultConfigPathService.NormalizeParamsBasePath(dialog.FileName);
            EnsureRuleConfigPathForParamFile(basePath);
            if (!SaveCurrentRuleConfig())
            {
                StatusText = "参数保存失败：分类规则保存失败";
                AddDebug(StatusText);
                return;
            }
            bool saved = plugin.SaveParams(basePath);
            StatusText = saved ? "参数保存成功" : "参数保存失败";
            AddDebug(StatusText + "：" + DefaultConfigPathService.ResolveParamsXmlFile(basePath));
            if (saved)
            {
                MarkOwnConfigFilesSaved();
                RefreshWatcherTargets();
                MarkAdvancedSettingsSaved();
            }
        }

        /// <summary>当主参数文件没有指定规则路径时，给它补一个默认分类规则路径。</summary>
        private void EnsureRuleConfigPathForParamFile(string paramFilePath)
        {
            if (!string.IsNullOrWhiteSpace(Params.RuleConfigPath))
                return;

            Params.RuleConfigPath = DefaultConfigPathService.GetDefaultFeatureRulePath();
            OnPropertyChanged(nameof(Params));
        }

        /// <summary>保存当前特征值分类规则；FastDefectCoat 只维护特征规则文件。</summary>
        private bool SaveCurrentRuleConfig()
        {
            plugin.EnsureDefaultConfigPaths();
            OnPropertyChanged(nameof(Params));

            try
            {
                plugin.FastRuleConfig.Save(Params.RuleConfigPath);
                string ruleFile = DefaultConfigPathService.ResolvePath(Params.RuleConfigPath ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(ruleFile) && !ruleFile.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    ruleFile += ".json";
                if (!string.IsNullOrWhiteSpace(ruleFile) && !File.Exists(ruleFile))
                {
                    StatusText = "分类规则保存失败：未生成规则文件 " + ruleFile;
                    AddDebug(StatusText);
                    return false;
                }
                AddDebug("分类规则参数已保存：" + Params.RuleConfigPath);
                MarkOwnConfigFilesSaved();
                return true;
            }
            catch (Exception ex)
            {
                StatusText = "分类规则保存失败：" + ex.Message;
                AddDebug(StatusText);
                return false;
            }
        }

        /// <summary>
        /// 选择特征规则保存路径。
        /// 路径改变后立即保存规则和分类器配置，并重新初始化分类对象。
        /// </summary>
        private void SelectFeatureRulePath()
        {
            if (!IsUiEditable) return;
            SaveFileDialog dialog = new SaveFileDialog
            {
                Filter = "分类规则参数|*.json",
                FileName = Path.GetFileName(DefaultConfigPathService.EnsureFeatureRulePath(Params.RuleConfigPath)),
                InitialDirectory = Path.GetDirectoryName(DefaultConfigPathService.EnsureFeatureRulePath(Params.RuleConfigPath)),
                Title = "选择分类规则保存路径"
            };
            if (dialog.ShowDialog() != true) return;

            try
            {
                Params.RuleConfigPath = dialog.FileName;
                OnPropertyChanged(nameof(Params));
                plugin.FastRuleConfig.Save(Params.RuleConfigPath);
                plugin.EnsureDefaultConfigPaths();
                StatusText = "分类规则保存路径已设置。";
                AddDebug("已设置分类规则保存路径：" + dialog.FileName);
                plugin.InitObj();
                OnPropertyChanged(nameof(Params));
                OnPropertyChanged(nameof(FastRuleConfig));
                MarkOwnConfigFilesSaved();
                RefreshWatcherTargets();
            }
            catch (Exception ex)
            {
                StatusText = "分类规则路径设置失败：" + ex.Message;
                AddDebug(StatusText);
            }
        }

        /// <summary>
        /// 手动读取 XML 参数。
        /// 只复制可保存的算法参数和 ROI/分区集合，不替换当前 FastDefectCoatObj，也不无条件释放输入图像。
        /// </summary>
        private void LoadParams()
        {
            if (!IsUiEditable) return;
            OpenFileDialog dialog = new OpenFileDialog { Filter = "XML参数|*.xml" };
            if (dialog.ShowDialog() != true) return;
            try
            {
                ParamsFastDefectCoat loaded;
                string error;
                if (!FastDefectCoatObj.TryLoadParamsFile(dialog.FileName, out loaded, out error))
                {
                    StatusText = "参数读取失败：" + error;
                    AddDebug(StatusText);
                    return;
                }
                ApplyLoadedParams(loaded, dialog.FileName, true, false);
                AddDebug("读取参数：" + dialog.FileName);
                StatusText = Params.ho_Image != null ? "参数读取成功，保留当前图像并刷新参数和ROI。" : "参数读取成功，当前未传入图像，仅刷新参数和ROI。";
            }
            catch (Exception ex)
            {
                StatusText = "参数读取失败：" + ex.Message;
                AddDebug(StatusText);
            }
        }

        /// <summary>
        /// 把从 XML 加载的参数复制到当前 Params。
        /// 复制范围只限检测、ROI、分类路径等配置项；运行态图像和窗口引用不从文件导入。
        /// </summary>
        private void CopyLoadedParams(ParamsFastDefectCoat loaded)
        {
            Params.EnableFeatureRuleClassify = loaded.EnableFeatureRuleClassify;
            Params.RuleConfigPath = loaded.RuleConfigPath;
            if (string.IsNullOrWhiteSpace(Params.RuleConfigPath))
                Params.RuleConfigPath = DefaultConfigPathService.GetDefaultFeatureRulePath();
            Params.PixelToMmH = loaded.PixelToMmH;
            Params.PixelToMmV = loaded.PixelToMmV;
            Params.DetectMode = loaded.DetectMode;
            Params.EditRole = loaded.EditRole;
            Params.EnableLocalRoi = loaded.EnableLocalRoi;
            Params.EnableMaskRoi = loaded.EnableMaskRoi;
            Params.ShowViewRoi = loaded.ShowViewRoi;
            Params.EnablePositionFollow = loaded.EnablePositionFollow;
            Params.LocalRoi = loaded.LocalRoi ?? Params.LocalRoi;
            Params.BaseRow = loaded.BaseRow;
            Params.BaseCol = loaded.BaseCol;
            Params.BaseAngle = loaded.BaseAngle;
            Params.CurrentRow = loaded.CurrentRow;
            Params.CurrentCol = loaded.CurrentCol;
            Params.CurrentAngle = loaded.CurrentAngle;
            Params.HillGridSize = GraySurfaceNormalizer.DefaultMaxGridSize;
            loaded.MigrateLegacyScoreCurve();
            Params.ObviousnessThreshold = GrayHillDetectionParams.NormalizeObviousnessThreshold(
                loaded.ObviousnessThreshold, GrayHillDetectionParams.DefaultObviousnessThreshold);
            Params.ScoreCurveVersion = loaded.ScoreCurveVersion;
            Params.AdvancedDetection = (loaded.AdvancedDetection ?? new AdvancedDetectionParams()).CloneNormalized();
            Params.RoiBrightnessGray = GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(loaded.RoiBrightnessGray);
            Params.MinCandidateArea = loaded.MinCandidateArea > 0 ? loaded.MinCandidateArea : 0;
            Params.MaskRois.Clear();
            if (loaded.MaskRois != null)
                foreach (CoatRoiParam item in loaded.MaskRois) Params.MaskRois.Add(item);
            RebuildMaskRoiItemsFromParams();
            SelectedMaskRoi = MaskRoiItems.FirstOrDefault();
        }

        /// <summary>创建屏蔽 ROI 的 ViewModel 适配项，并挂接统一的 ROI 参数变化回调。</summary>
        private CoatRoiParamViewModel CreateMaskRoiItem(CoatRoiParam model)
        {
            return new CoatRoiParamViewModel(model, OnRoiAdapterChanged);
        }

        /// <summary>
        /// 根据当前 Params 重建所有 UI 适配对象。
        /// BindPlugin 或加载参数后调用，确保界面集合包装的是当前参数对象。
        /// </summary>
        private void RebuildUiAdaptersFromParams()
        {
            LocalRoiItem = new CoatRoiParamViewModel(Params.LocalRoi, OnRoiAdapterChanged);
            RebuildMaskRoiItemsFromParams();
            if (SelectedMaskRoi == null || !MaskRoiItems.Contains(SelectedMaskRoi))
                SelectedMaskRoi = MaskRoiItems.FirstOrDefault();
            OnPropertyChanged(nameof(LocalRoiItem));
        }

        /// <summary>用 Params.MaskRois 重建屏蔽 ROI 界面集合，保持集合顺序和参数顺序一致。</summary>
        private void RebuildMaskRoiItemsFromParams()
        {
            MaskRoiItems.Clear();
            if (Params.MaskRois != null)
            {
                foreach (CoatRoiParam item in Params.MaskRois)
                    MaskRoiItems.Add(CreateMaskRoiItem(item));
            }
            OnPropertyChanged(nameof(MaskRoiItems));
        }

        /// <summary>
        /// 把 UI 适配集合写回 Params。
        /// 保存、绘制、检测和分区归一化前都要调用，避免界面改动停留在适配层。
        /// </summary>
        private void SyncParamsFromAdapterItems()
        {
            if (LocalRoiItem != null && LocalRoiItem.Model != null)
                Params.LocalRoi = LocalRoiItem.Model;

            Params.MaskRois.Clear();
            foreach (CoatRoiParamViewModel item in MaskRoiItems)
                if (item.Model != null) Params.MaskRois.Add(item.Model);
        }

        /// <summary>
        /// ROI 适配项属性变化回调。
        /// 根据当前 EditRole 把局部 ROI 或屏蔽 ROI 的 Rectangle1 四坐标同步到界面和 ViewROI。
        /// </summary>
        private void OnRoiAdapterChanged()
        {
            CoatRoiParam roi = GetCurrentEditRoi();
            NormalizeRoiDerivedFields(roi);
            RefreshCurrentRoiItem();
            RefreshEditRoiBindings();
            SyncViewFromEditRoi();
            UpdateRoiInfo();
        }

        /// <summary>
        /// 把当前编辑 ROI 归一化并刷新四坐标绑定。
        /// 当前参数只保留 Rectangle1 四坐标，不再维护中心点、角度或半宽半高兼容字段。
        /// </summary>
        private void SyncRectangle1FieldsFromEditRoi()
        {
            CoatRoiParam roi = Params.EditRole == RoiEditRole.Mask ? (SelectedMaskRoi == null ? null : SelectedMaskRoi.Model) : Params.LocalRoi;
            if (roi == null) roi = Params.LocalRoi;
            NormalizeRoiDerivedFields(roi);
            UpdateRoiInfo();
            RefreshEditRoiBindings();
        }

        /// <summary>
        /// 获取当前正在编辑的 ROI 对象。
        /// Local 编辑 Params.LocalRoi；Mask 编辑 SelectedMaskRoi.Model，未选中时兜底取第一个屏蔽 ROI。
        /// </summary>
        private CoatRoiParam GetCurrentEditRoi()
        {
            // 当前界面只允许编辑 Rectangle1：局部 ROI 或选中的屏蔽 ROI。
            if (Params.EditRole == RoiEditRole.Mask)
            {
                if (SelectedMaskRoi != null && SelectedMaskRoi.Model != null)
                    return SelectedMaskRoi.Model;

                if (Params.MaskRois != null && Params.MaskRois.Count > 0)
                    return Params.MaskRois[0];
            }

            return Params.LocalRoi;
        }

        /// <summary>读取当前编辑 ROI 的某个四坐标字段；无 ROI 时返回 0 供界面显示。</summary>
        private double GetEditRoiValue(Func<CoatRoiParam, double> getter)
        {
            CoatRoiParam roi = GetCurrentEditRoi();
            return roi == null ? 0 : getter(roi);
        }

        /// <summary>
        /// 写入当前编辑 ROI 的某个四坐标字段。
        /// 写入后立即归一化、刷新文本绑定并同步 ViewROI，保证界面和图上框一致。
        /// </summary>
        private void SetEditRoiValue(double value, Action<CoatRoiParam, double> setter)
        {
            CoatRoiParam roi = GetCurrentEditRoi();
            if (roi == null) return;

            setter(roi, value);
            CommitEditRoiFieldsToModel();
            RefreshEditRoiBindings();
            SyncViewFromEditRoi();
        }

        /// <summary>
        /// 提交当前编辑 ROI 的文本坐标。
        /// 这里只归一化 Rectangle1 四坐标，不新增 ROI、不改检测流程，也不恢复中心点/角度/半宽半高等旧参数。
        /// </summary>
        private void CommitEditRoiFieldsToModel()
        {
            CoatRoiParam roi = GetCurrentEditRoi();
            if (roi == null) return;

            NormalizeRoiDerivedFields(roi);
            UpdateRoiInfo();
            RefreshCurrentRoiItem();
        }

        /// <summary>
        /// 从主图 ViewROI 读取当前 Rectangle1 四坐标并写回当前编辑 ROI。
        /// ViewROI 读取失败时退回文本坐标提交，避免拖拽框为空导致参数丢失。
        /// </summary>
        private void PullViewRoiToEditModel()
        {
            CoatRoiParam roi = GetCurrentEditRoi();
            if (roi == null) return;

            if (halconView != null && halconView.TryGetActiveRectangle1(out double row1, out double col1, out double row2, out double col2))
            {
                roi.Row1 = row1;
                roi.Col1 = col1;
                roi.Row2 = row2;
                roi.Col2 = col2;
                NormalizeRoiDerivedFields(roi);
                UpdateRoiInfo();
                RefreshCurrentRoiItem();
                RefreshEditRoiBindings();
                return;
            }

            CommitEditRoiFieldsToModel();
        }

        /// <summary>
        /// 把当前编辑 ROI 的四坐标推送到主图 ViewROI。
        /// 只同步显示框，不重新生成检测结果。
        /// </summary>
        private void SyncViewFromEditRoi()
        {
            CoatRoiParam roi = GetCurrentEditRoi();
            if (roi == null) return;

            NormalizeRoiDerivedFields(roi);
            halconView?.SyncActiveRectangle1(roi.Row1, roi.Col1, roi.Row2, roi.Col2);
            RefreshGraySurface();
        }

        /// <summary>刷新当前编辑 ROI 对应的适配项属性通知。</summary>
        private void RefreshCurrentRoiItem()
        {
            if (Params.EditRole == RoiEditRole.Mask && SelectedMaskRoi != null)
                SelectedMaskRoi.RefreshAll();
            else
                LocalRoiItem?.RefreshAll();
        }

        /// <summary>
        /// 刷新 ROI 文本框和分区长度显示。
        /// 四坐标代理属性没有自己的 backing field，必须显式通知界面重读当前编辑 ROI。
        /// </summary>
        private void RefreshEditRoiBindings()
        {
            OnPropertyChanged(nameof(EditRoiRow1));
            OnPropertyChanged(nameof(EditRoiCol1));
            OnPropertyChanged(nameof(EditRoiRow2));
            OnPropertyChanged(nameof(EditRoiCol2));
        }

        /// <summary>
        /// 归一化 Rectangle1 四坐标。
        /// Row/Col 四坐标是唯一 ROI 参数，中心、角度、半宽半高都不再保存。
        /// </summary>
        private static void NormalizeRoiDerivedFields(CoatRoiParam roi)
        {
            if (roi == null) return;
            double row1 = Math.Min(roi.Row1, roi.Row2);
            double row2 = Math.Max(roi.Row1, roi.Row2);
            double col1 = Math.Min(roi.Col1, roi.Col2);
            double col2 = Math.Max(roi.Col1, roi.Col2);
            roi.Row1 = row1;
            roi.Row2 = row2;
            roi.Col1 = col1;
            roi.Col2 = col2;
        }

        /// <summary>
        /// 计算 Rectangle1 的像素宽度。
        /// 宽度只从 Col1/Col2 临时计算，不再保存 Width、Length1 等派生参数，避免界面显示和真实 ROI 坐标脱节。
        /// </summary>
        private static double GetRoiWidth(CoatRoiParam roi)
        {
            return roi == null ? 1 : Math.Max(1, Math.Abs(roi.Col2 - roi.Col1));
        }

        /// <summary>
        /// 计算 Rectangle1 的像素高度。
        /// 高度只从 Row1/Row2 临时计算，不再保存 Height、Length2 等派生参数。
        /// </summary>
        private static double GetRoiHeight(CoatRoiParam roi)
        {
            return roi == null ? 1 : Math.Max(1, Math.Abs(roi.Row2 - roi.Row1));
        }

        /// <summary>
        /// 计算 Rectangle1 中心行坐标。
        /// 该值只用于新增屏蔽 ROI 时给一个合理默认框，不写入参数文件，也不作为可编辑 ROI 参数显示。
        /// </summary>
        private static double GetRoiCenterRow(CoatRoiParam roi)
        {
            return roi == null ? 0 : (Math.Min(roi.Row1, roi.Row2) + Math.Max(roi.Row1, roi.Row2)) / 2.0;
        }

        /// <summary>
        /// 计算 Rectangle1 中心列坐标。
        /// 该值只用于界面辅助生成默认屏蔽 ROI，不恢复旧的 CenterCol 参数。
        /// </summary>
        private static double GetRoiCenterCol(CoatRoiParam roi)
        {
            return roi == null ? 0 : (Math.Min(roi.Col1, roi.Col2) + Math.Max(roi.Col1, roi.Col2)) / 2.0;
        }

        /// <summary>
        /// 主图 ViewROI 变化回调：拖动过程中为 EVENT_MOVING_ROI，松开鼠标为 EVENT_UPDATE_ROI。
        /// 四坐标立即回写；三维统计图按决策只在松开鼠标后刷新，避免拖动期间重算卡住鼠标。
        /// </summary>
        private void OnRoiChanged()
        {
            PullViewRoiToEditModel();
            UpdateRoiInfo();
            if (IsLeftMouseButtonDown())
            {
                pendingRoiReleaseRefresh = true;
                EnsureRoiReleaseTimer();
                roiReleaseTimer.Stop();
                roiReleaseTimer.Start();
                return;
            }
            StopRoiReleaseTimer();
            pendingRoiReleaseRefresh = false;
            RefreshGraySurface();
        }

        /// <summary>判断左键是否仍按下，用于区分 ViewROI 拖动中回调与鼠标松开回调。</summary>
        private static bool IsLeftMouseButtonDown()
        {
            try
            {
                return (System.Windows.Forms.Control.MouseButtons & System.Windows.Forms.MouseButtons.Left) != System.Windows.Forms.MouseButtons.None;
            }
            catch
            {
                return false;
            }
        }

        private void EnsureRoiReleaseTimer()
        {
            if (roiReleaseTimer != null) return;
            roiReleaseTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background);
            roiReleaseTimer.Interval = TimeSpan.FromMilliseconds(120);
            roiReleaseTimer.Tick += OnRoiReleaseTimerTick;
        }

        private void OnRoiReleaseTimerTick(object sender, EventArgs e)
        {
            if (IsLeftMouseButtonDown()) return;
            StopRoiReleaseTimer();
            if (!pendingRoiReleaseRefresh) return;
            pendingRoiReleaseRefresh = false;
            RefreshGraySurface();
        }

        private void StopRoiReleaseTimer()
        {
            if (roiReleaseTimer != null && roiReleaseTimer.IsEnabled)
                roiReleaseTimer.Stop();
        }

        /// <summary>更新当前编辑 ROI 的四坐标摘要文本。</summary>
        private void UpdateRoiInfo()
        {
            CoatRoiParam roi = GetCurrentEditRoi();
            if (roi == null)
                RoiInfo = "ROI: --";
            else
                RoiInfo = string.Format("ROI: Row1={0:F2}, Col1={1:F2}, Row2={2:F2}, Col2={3:F2}",
                    roi.Row1, roi.Col1, roi.Row2, roi.Col2);
            OnPropertyChanged(nameof(RoiInfo));
        }

        /// <summary>向界面调试日志追加一行带毫秒时间戳的文本。</summary>
        private void AddDebug(string text)
        {
            DebugLogs.Add(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + text);
        }

        /// <summary>
        /// 从 Params.NgResults 刷新主结果表、分类结果表和默认特征摘要表。
        /// 注意：这里只读取插件输出，不重新计算检测或分类，保证界面层不承载算法逻辑。
        /// </summary>
        private static FastDefectSummaryRow CreateSummaryRow(NgDefectResult item)
        {
            FastDefectSummaryRow row = new FastDefectSummaryRow { DefectIndex = item == null ? 0 : item.Index };
            if (item != null) row.LoadFromFeatures(item.Features);
            return row;
        }

        private void RefreshResultCollectionsFromParams()
        {
            ClearUiResultReferences();
            Results.Clear();
            ClassifyResults.Clear();
            FeatureRows.Clear();
            FeatureDetailRows.Clear();

            if (Params.NgResults != null)
            {
                HObject detailImage = Params.ho_PreprocessImage ?? Params.ho_Image;
                foreach (NgDefectResult item in Params.NgResults)
                {
                    // 检测阶段只输出几何与基础特征，灰度均值在结果刷新时按需补算
                    ResultDetailMaterializer.Materialize(item, detailImage, false, true);
                    Results.Add(item);
                    ClassifyResults.Add(item);
                    FeatureRows.Add(CreateSummaryRow(item));
                }
            }

            SelectedResult = Results.FirstOrDefault();
            SelectedFeatureRow = FeatureRows.FirstOrDefault();
        }

        /// <summary>
        /// 解除界面对旧结果对象的引用。
        /// 释放 Params.NgResults 或 LastRunResult 前必须先调用，避免 SelectedResult 继续指向已释放的 Region/小图。
        /// </summary>
        private void ClearUiResultReferences()
        {
            SelectedResult = null;
            SelectedFeatureRow = null;
            FeatureDetailRows.Clear();
            OnPropertyChanged(nameof(RegionPreviewTitle));
            OnPropertyChanged(nameof(SmallPreviewTitle));
            (GetAllFeaturesCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        /// <summary>刷新当前选中缺陷对应的三个预览窗口，不改变检测结果集合。</summary>
        private void RefreshSelectedPreview()
        {
            ShowRegionPreview(true);
            ShowSmallPreview(true);
            ShowPreprocessPreview(false);
        }

        /// <summary>
        /// 为当前缺陷补算完整特征。
        /// 检测阶段只写入基础特征，完整特征按需计算，避免每次检测都付出全部特征开销。
        /// </summary>
        private void GetAllFeaturesForSelected()
        {
            if (SelectedResult == null || SelectedResult.Features == null)
            {
                StatusText = "请先选择一个缺陷。";
                return;
            }

            FastFeatureExtractor extractor = new FastFeatureExtractor();
            extractor.ExtractAll(new FastFeatureContext
            {
                Image = Params.ho_PreprocessImage ?? Params.ho_Image,
                DefectRegion = SelectedResult.Region,
                WidthPx = SelectedResult.WidthPx,
                HeightPx = SelectedResult.HeightPx,
                PixelToMmH = SelectedResult.PixelToMmH,
                PixelToMmV = SelectedResult.PixelToMmV,
                RoiBrightnessGray = GrayAnomalyEnhancer.NormalizeRoiBrightnessGray(
                    ResultBrightnessContext.Get(SelectedResult,
                        Params.EffectiveRoiBrightnessGray > 0
                            ? Params.EffectiveRoiBrightnessGray : GrayAnomalyEnhancer.DefaultRoiBrightnessGray)),
                FeatureBag = SelectedResult.Features
            }, SelectedResult.Features);

            RefreshFeatureDetailRows();
            RefreshSelectedFeatureSummary();
            AddDebug(string.Format("已获取缺陷#{0}全部Fast特征={1}项，可用于选择分类特征和设定规则范围。", SelectedResult.Index, FastFeatureCatalog.All.Count));
            StatusText = string.Format("已获取缺陷#{0}的全部Fast特征，可用于分类规则选型和范围设定。", SelectedResult.Index);
        }

        /// <summary>把当前选中缺陷中新补算的特征同步回摘要表对应行。</summary>
        private void RefreshSelectedFeatureSummary()
        {
            if (SelectedResult == null) return;
            FastDefectSummaryRow row = FeatureRows.FirstOrDefault(item => item.DefectIndex == SelectedResult.Index);
            if (row == null) return;
            row.LoadFromFeatures(SelectedResult.Features);
        }

        /// <summary>刷新当前选中缺陷的特征明细表，先按 FastFeatureCatalog 顺序显示，再补充未登记的扩展特征。</summary>
        private void RefreshFeatureDetailRows()
        {
            FeatureDetailRows.Clear();
            if (SelectedResult == null || SelectedResult.Features == null) return;

            var featureOptions = FastFeatureCatalog.All;
            var catalogKeys = featureOptions.Select(item => item.Key).ToList();
            foreach (FastFeatureOption option in featureOptions)
            {
                double value;
                if (!SelectedResult.Features.TryGet(option.Key, out value)) continue;
                FeatureDetailRows.Add(new FeatureValueRow
                {
                    DefectIndex = SelectedResult.Index,
                    FeatureName = option.Key,
                    DisplayName = option.DisplayName,
                    Value = value
                });
            }

            foreach (var item in SelectedResult.Features.Values.OrderBy(item => item.Key))
            {
                if (catalogKeys.Any(key => string.Equals(key, item.Key, StringComparison.OrdinalIgnoreCase))) continue;

                FeatureDetailRows.Add(new FeatureValueRow
                {
                    DefectIndex = SelectedResult.Index,
                    FeatureName = item.Key,
                    DisplayName = FastFeatureCatalog.GetDisplayNameByKey(item.Key),
                    Value = item.Value
                });
            }

            AddDebug(string.Format("缺陷#{0} 当前已缓存特征项={1}", SelectedResult.Index, FeatureDetailRows.Count));
        }

        /// <summary>
        /// 显示当前选中缺陷的 Region 叠加预览。
        /// GetSelectedRegion 返回的是结果 Region 的副本，本方法 finally 中负责释放该副本。
        /// </summary>
        private void ShowRegionPreview(bool fit)
        {
            if (regionPreview == null) return;
            if (Params.ho_Image == null || !Params.ho_Image.IsInitialized())
            {
                regionPreview.Clear();
                return;
            }

            HObject region = GetSelectedRegion();
            try
            {
                regionPreview.ShowImage(Params.ho_Image, fit);
                HObject red = IsSelectedClassified() ? region : null;
                HObject green = IsSelectedUnclassified() ? region : null;
                HObject orange = IsSelectedNotMeet() ? region : null;
                regionPreview.ShowOverlay(null, null, red, green, orange);
            }
            finally
            {
                region?.Dispose();
            }
        }

        /// <summary>
        /// 显示当前选中缺陷的小图预览。
        /// CropImage 使用副本显示，显示结束后释放副本，避免释放结果对象持有的原始小图。
        /// </summary>
        private void ShowSmallPreview(bool fit)
        {
            if (smallPreview == null) return;
            HObject crop = GetSelectedCropImage();
            if (crop == null)
            {
                smallPreview.ShowImage(Params.ho_Image, fit);
                return;
            }

            try
            {
                smallPreview.ShowImage(crop, fit);
                smallPreview.ShowOverlay(null, null, null, null, null);
            }
            finally
            {
                crop.Dispose();
            }
        }

        /// <summary>
        /// 显示预处理图和分类叠加区域。
        /// 这里直接把 Params 输出对象交给预览适配器显示，适配器不接管业务 HObject 所有权。
        /// </summary>
        private void ShowPreprocessPreview(bool fit)
        {
            if (preprocessPreview == null) return;
            HObject image = Params.ho_PreprocessImage ?? Params.ho_Image;
            if (image == null || !image.IsInitialized())
            {
                preprocessPreview.Clear();
                return;
            }

            preprocessPreview.ShowImage(image, fit);
            preprocessPreview.ShowOverlay(Params.ho_DarkRegion, Params.ho_LightRegion, Params.ho_ClassifiedRegion, Params.ho_UnclassifiedRegion, Params.ho_NotMeetRegion);
        }

        /// <summary>判断当前结果是否属于“未达到设定要求”的橙色预览类别。</summary>
        private bool IsSelectedNotMeet()
        {
            return SelectedResult != null && string.Equals(SelectedResult.Source, "未达到设定要求", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>判断当前结果是否属于未分类候选，用于绿色预览叠加。</summary>
        private bool IsSelectedUnclassified()
        {
            return SelectedResult != null
                && !IsSelectedNotMeet()
                && (string.Equals(SelectedResult.ClassName, "未分类", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(SelectedResult.Source, "未分类", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>判断当前结果是否已被某个分类规则或分类器命中，用于红色预览叠加。</summary>
        private bool IsSelectedClassified()
        {
            return SelectedResult != null && !IsSelectedNotMeet() && !IsSelectedUnclassified();
        }

        /// <summary>复制当前选中缺陷的 Region，调用方负责 Dispose 返回值。</summary>
        private HObject GetSelectedRegion()
        {
            if (SelectedResult == null || SelectedResult.Region == null || !SelectedResult.Region.IsInitialized()) return null;
            return SelectedResult.Region.CopyObj(1, -1);
        }

        /// <summary>复制当前选中缺陷的小图，调用方负责 Dispose 返回值。</summary>
        private HObject GetSelectedCropImage()
        {
            if (SelectedResult == null) return null;
            // 小图改为按需补算：检测阶段不再做全分辨率 CropRectangle2
            ResultDetailMaterializer.Materialize(SelectedResult, Params.ho_PreprocessImage ?? Params.ho_Image, true, false);
            if (SelectedResult.CropImage == null || !SelectedResult.CropImage.IsInitialized()) return null;
            return SelectedResult.CropImage.CopyObj(1, -1);
        }

        /// <summary>预处理预览窗口鼠标移动回调，只替换显示前缀，不改变坐标值。</summary>
        private void OnPreprocessMouseMove(HalconMouseInfoArgs e)
        {
            PreprocessMouseInfo = e.Text.Replace("图像", "预处理图");
        }
    }
}


