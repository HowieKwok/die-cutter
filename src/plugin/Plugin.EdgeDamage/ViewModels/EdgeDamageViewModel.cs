using CommunityToolkit.Mvvm.Input;
using Frame_Core.pluginParams;
using HalconDotNet;
using Plugin.EdgeDamage.Core;
using Plugin.EdgeDamage.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;

namespace Plugin.EdgeDamage.ViewModels
{
    /// <summary>
    /// 边缘破损检测界面 ViewModel。
    /// 唯一参数源是 Frame_Core.pluginParams.ParamsEdgeDamage；EdgeDamageParams 仅作算法运行时 DTO。
    /// 界面不释放 ParamsEdgeDamage.ho_Image（输入图像归上游流程或主框架管理）。
    /// </summary>
    public partial class EdgeDamageViewModel : BindableBase
    {
        private readonly IEdgeDamageEngine engine;
        private ParamsEdgeDamage frameParams;
        private EdgeDamageParams parameters;
        private EdgeDamageResult lastResult;
        private RoiParamViewModel selectedRoi;
        private EdgeDamageBrokenPoint selectedBrokenPoint;
        private string statusText = "等待加载图像";
        private string referenceSourceText = "未绑定";
        private string referenceStatusText = string.Empty;
        private string imageInfo = "图像大小: -";
        private string mouseInfo = "Row:-  Col:-  Gray:-";
        private string runSummary = "成功: -    结果: -    破损点: -    耗时: -";

        public event Action RoiEdited;

        public EdgeDamageViewModel() : this(new EdgeDamageEngine()) { }

        public EdgeDamageViewModel(IEdgeDamageEngine engine)
        {
            this.engine = engine;
            parameters = new EdgeDamageParams();
            AddRoiCommand = new RelayCommand(AddRoi);
            DeleteRoiCommand = new RelayCommand(DeleteSelectedRoi, () => SelectedRoi != null);
            ReloadCollections();
        }

        public ParamsEdgeDamage FrameParams { get { return frameParams; } }
        public HObject Image { get { return frameParams == null ? null : frameParams.ho_Image; } }
        public EdgeDamageParams Parameters { get { return parameters; } }
        public ObservableCollection<RoiParamViewModel> Rois { get; } = new ObservableCollection<RoiParamViewModel>();
        public ObservableCollection<EdgeDamageBrokenPoint> BrokenPoints { get; } = new ObservableCollection<EdgeDamageBrokenPoint>();
        public ObservableCollection<EdgeDamageRoiResult> RoiResults { get; } = new ObservableCollection<EdgeDamageRoiResult>();

        public IReadOnlyList<KeyValuePair<EdgePolarity, string>> PolarityItems { get; } = new List<KeyValuePair<EdgePolarity, string>>
        {
            new KeyValuePair<EdgePolarity, string>(EdgePolarity.All, "任意 all"),
            new KeyValuePair<EdgePolarity, string>(EdgePolarity.Positive, "由暗到亮 positive"),
            new KeyValuePair<EdgePolarity, string>(EdgePolarity.Negative, "由亮到暗 negative")
        };

        public IReadOnlyList<KeyValuePair<EdgeSelect, string>> SelectItems { get; } = new List<KeyValuePair<EdgeSelect, string>>
        {
            new KeyValuePair<EdgeSelect, string>(EdgeSelect.First, "第一个 first"),
            new KeyValuePair<EdgeSelect, string>(EdgeSelect.Last, "最后一个 last")
        };

        public RelayCommand AddRoiCommand { get; set; }
        public RelayCommand DeleteRoiCommand { get; set; }

        public RoiParamViewModel SelectedRoi
        {
            get { return selectedRoi; }
            set
            {
                if (SetProperty(ref selectedRoi, value)) DeleteRoiCommand.NotifyCanExecuteChanged();
            }
        }

        public EdgeDamageBrokenPoint SelectedBrokenPoint { get { return selectedBrokenPoint; } set { SetProperty(ref selectedBrokenPoint, value); } }
        public string StatusText { get { return statusText; } set { SetProperty(ref statusText, value); } }
        public string ReferenceSourceText { get { return referenceSourceText; } private set { SetProperty(ref referenceSourceText, value); } }
        public string ReferenceStatusText { get { return referenceStatusText; } private set { SetProperty(ref referenceStatusText, value); } }
        public string ImageInfo { get { return imageInfo; } set { SetProperty(ref imageInfo, value); } }
        public string MouseInfo { get { return mouseInfo; } set { SetProperty(ref mouseInfo, value); } }
        public string RunSummary { get { return runSummary; } set { SetProperty(ref runSummary, value); } }
        public EdgeDamageResult LastResult { get { return lastResult; } }

        public bool m_bIsEnable
        {
            get { return frameParams == null || frameParams.m_bIsEnable; }
            set { if (frameParams != null) frameParams.m_bIsEnable = value; OnPropertyChanged(); }
        }

        public bool ShowViewRoi
        {
            get { return frameParams == null || frameParams.m_bShowViewRoi; }
            set { if (frameParams != null) frameParams.m_bShowViewRoi = value; OnPropertyChanged(); }
        }

        public bool EnablePositionFollow { get { return parameters.EnablePositionFollow; } set { parameters.EnablePositionFollow = value; OnPropertyChanged(); } }
        public double MeasureThreshold { get { return parameters.MeasureThreshold; } set { parameters.MeasureThreshold = value; OnPropertyChanged(); } }
        public double MeasureSigma { get { return parameters.MeasureSigma; } set { parameters.MeasureSigma = value; OnPropertyChanged(); } }
        public EdgePolarity Polarity { get { return parameters.Polarity; } set { parameters.Polarity = value; OnPropertyChanged(); } }
        public EdgeSelect Select { get { return parameters.Select; } set { parameters.Select = value; OnPropertyChanged(); } }
        public double PointInterval { get { return parameters.PointInterval; } set { parameters.PointInterval = value; OnPropertyChanged(); } }
        public double FitMaxDistance { get { return parameters.FitMaxDistance; } set { parameters.FitMaxDistance = value; OnPropertyChanged(); } }
        public double MinPointDistance { get { return parameters.MinPointDistance; } set { parameters.MinPointDistance = value; OnPropertyChanged(); } }
        public double MaxPointDistance { get { return parameters.MaxPointDistance; } set { parameters.MaxPointDistance = value; OnPropertyChanged(); } }
        public double BaseRow { get { return parameters.BaseRow; } set { parameters.BaseRow = value; OnPropertyChanged(); } }
        public double BaseCol { get { return parameters.BaseCol; } set { parameters.BaseCol = value; OnPropertyChanged(); } }
        public double BaseAngle { get { return parameters.BaseAngle; } set { parameters.BaseAngle = value; OnPropertyChanged(); } }
        public double CurrentRow { get { return parameters.CurrentRow; } set { parameters.CurrentRow = value; OnPropertyChanged(); } }
        public double CurrentCol { get { return parameters.CurrentCol; } set { parameters.CurrentCol = value; OnPropertyChanged(); } }
        public double CurrentAngle { get { return parameters.CurrentAngle; } set { parameters.CurrentAngle = value; OnPropertyChanged(); } }

        /// <summary>绑定流程参数类，界面显示和保存都以 ParamsEdgeDamage 为准。</summary>
        public void BindFrameParams(ParamsEdgeDamage source)
        {
            frameParams = source;
            parameters = EdgeDamageParamsMapper.ToRuntime(frameParams);
            UpdateImageInfo("流程输入图像");
            ReloadCollections();
            OnPropertyChanged(string.Empty);
        }

        public void clearMethod()
        {
            try
            {
                Rois.Clear();
                BrokenPoints.Clear();
                RoiResults.Clear();
                AddRoiCommand = null;
                DeleteRoiCommand = null;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>将界面修改回写到 ParamsEdgeDamage。保存和运行前必须调用。</summary>
        public void CommitToFrameParams()
        {
            if (frameParams == null) return;
            EdgeDamageParamsMapper.ApplyToFrame(parameters, frameParams);
        }

        /// <summary>加载图像到 ParamsEdgeDamage.ho_Image。</summary>
        public void LoadImageToFrameParams(string path)
        {
            if (frameParams == null) return;
            HOperatorSet.ReadImage(out HObject image, path);
            frameParams.ho_Image?.Dispose();
            frameParams.ho_Image = image;
            UpdateImageInfo(Path.GetFileName(path));
            OnPropertyChanged(nameof(Image));
        }

        public void RunLocalOnly()
        {
            lastResult?.Dispose();
            CommitToFrameParams();
            lastResult = engine.Run(Image, parameters);
            BrokenPoints.Clear();
            foreach (EdgeDamageBrokenPoint item in lastResult.BrokenPoints) BrokenPoints.Add(item);
            RoiResults.Clear();
            foreach (EdgeDamageRoiResult item in lastResult.RoiResults) RoiResults.Add(item);
            SelectedBrokenPoint = BrokenPoints.Count > 0 ? BrokenPoints[0] : null;
            RunSummary = string.Format(CultureInfo.InvariantCulture, "成功: {0}    结果: {1}    破损点: {2}    耗时: {3} ms",
                lastResult.Success, lastResult.IsOK ? "OK" : "NG", BrokenPoints.Count, lastResult.ElapsedMs);
            StatusText = lastResult.Success ? "边缘破损检测完成" : "边缘破损检测失败: " + lastResult.Message;
            OnPropertyChanged(nameof(LastResult));
        }

        public void LoadResultsFromParams(ParamsEdgeDamage source)
        {
            BrokenPoints.Clear();
            RoiResults.Clear();
            if (source != null)
            {
                if (source.m_lOutBrokenPoints != null)
                {
                    foreach (EdgeDamageBrokenPointParam item in source.m_lOutBrokenPoints)
                    {
                        BrokenPoints.Add(new EdgeDamageBrokenPoint
                        {
                            RoiIndex = item.m_nRoiIndex,
                            Row = item.m_fRow,
                            Col = item.m_fCol,
                            Distance = item.m_fDistance
                        });
                    }
                }
                if (source.m_lOutRoiResults != null)
                {
                    foreach (EdgeDamageRoiResultParam item in source.m_lOutRoiResults)
                    {
                        RoiResults.Add(new EdgeDamageRoiResult
                        {
                            RoiIndex = item.m_nRoiIndex,
                            EdgePointCount = item.m_nEdgePointCount,
                            BrokenCount = item.m_nBrokenCount,
                            LineStartRow = item.m_fLineStartRow,
                            LineStartCol = item.m_fLineStartCol,
                            LineEndRow = item.m_fLineEndRow,
                            LineEndCol = item.m_fLineEndCol
                        });
                    }
                }
            }
            SelectedBrokenPoint = BrokenPoints.Count > 0 ? BrokenPoints[0] : null;
            RunSummary = source == null
                ? "成功: -    结果: -    破损点: -    耗时: -"
                : string.Format(CultureInfo.InvariantCulture, "成功: {0}    结果: {1}    破损点: {2}    耗时: {3:0.###} ms",
                    source.m_bRunSuccess, source.m_bIsOK ? "OK" : "NG", source.m_nBrokenCount, source.m_fElapsedMs);
            StatusText = source == null ? "未执行" : source.m_strRunMessage;
            OnPropertyChanged(nameof(LastResult));
        }

        /// <summary>释放界面私有资源；不释放 frameParams.ho_Image。</summary>
        public void ReleaseViewResources()
        {
            lastResult?.Dispose();
            lastResult = null;
        }

        /// <summary>刷新位置跟随的基准点来源与当前展示值。</summary>
        public void RefreshReferenceInfo(Frame_Core.IPlugin plugin)
        {
            string source = frameParams == null ? null : frameParams.m_strReferenceSourceModule;
            ReferenceSourceText = string.IsNullOrWhiteSpace(source) ? "未绑定（手动参数）" : source;
            ReferenceStatusText = frameParams == null
                ? string.Empty
                : string.Format(CultureInfo.InvariantCulture,
                    "Base R={0:F2} C={1:F2} A={2:F2} / Current R={3:F2} C={4:F2} A={5:F2}",
                    frameParams.m_fBaseRow, frameParams.m_fBaseCol, frameParams.m_fBaseAngle,
                    frameParams.m_fCurrentRow, frameParams.m_fCurrentCol, frameParams.m_fCurrentAngle);
        }

        private void AddRoi()
        {
            int index = parameters.Rois.Count + 1;
            double centerRow = 100;
            double centerCol = 200;
            if (Image != null && Image.IsInitialized())
            {
                HOperatorSet.GetImageSize(Image, out HTuple width, out HTuple height);
                centerRow = height.D / 2.0;
                centerCol = width.D / 2.0;
            }
            EdgeDamageRoi roi = new EdgeDamageRoi
            {
                Index = index,
                Enabled = true,
                Name = "检测ROI-" + index,
                CenterRow = centerRow,
                CenterCol = centerCol,
                AngleDeg = 0,
                Length1 = 100,
                Length2 = 20
            };
            parameters.Rois.Add(roi);
            RoiParamViewModel item = new RoiParamViewModel(roi, OnRoiEdited);
            Rois.Add(item);
            SelectedRoi = item;
            OnRoiEdited();
        }

        private void DeleteSelectedRoi()
        {
            if (SelectedRoi == null) return;
            parameters.Rois.Remove(SelectedRoi.Model);
            Rois.Remove(SelectedRoi);
            for (int i = 0; i < Rois.Count; i++)
            {
                Rois[i].Index = i + 1;
                Rois[i].Name = "检测ROI-" + (i + 1).ToString(CultureInfo.InvariantCulture);
            }
            SelectedRoi = Rois.Count > 0 ? Rois[0] : null;
            OnRoiEdited();
        }

        private void ReloadCollections()
        {
            Rois.Clear();
            if (parameters.Rois != null)
            {
                foreach (EdgeDamageRoi roi in parameters.Rois) Rois.Add(new RoiParamViewModel(roi, OnRoiEdited));
            }
            SelectedRoi = Rois.Count > 0 ? Rois[0] : null;
        }

        private void OnRoiEdited()
        {
            RoiEdited?.Invoke();
        }

        private void UpdateImageInfo(string name)
        {
            if (Image != null && Image.IsInitialized())
            {
                HOperatorSet.GetImageSize(Image, out HTuple width, out HTuple height);
                ImageInfo = string.Format(CultureInfo.InvariantCulture, "图像大小: {0} x {1}", width.I, height.I);
                StatusText = "图像已绑定: " + name;
            }
            else
            {
                ImageInfo = "图像大小: -";
            }
        }
    }
}
