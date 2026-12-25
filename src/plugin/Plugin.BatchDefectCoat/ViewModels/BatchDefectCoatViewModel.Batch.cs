using DefectRuleClassifier.Core.Classifiers;
using DefectRuleClassifier.Core.Features;
using DefectRuleClassifier.Core.Models;
using DefectRuleClassifier.ViewModels;
using Frame_Core;
using Frame_Core.pluginParams;
using FrameCommunity.公共类;
using HalconDotNet;
using Plugin.BatchDefectCoat.Models;
using Plugin.BatchDefectCoat.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;

namespace Plugin.BatchDefectCoat.ViewModels
{
    /// <summary>
    /// 批量涂布检测页面的文件夹、批量状态机、结果记录表和配置热加载逻辑。
    /// 与主文件拆分为 partial，避免把页面调度和热加载细节继续堆进主 ViewModel。
    /// </summary>
    public sealed partial class BatchDefectCoatViewModel
    {
        private const double MinBatchIntervalMs = 10;
        private const double MaxBatchIntervalMs = 5000;
        private const double DefaultBatchIntervalMs = 1000;

        private static readonly string[] SupportedImageExtensions = { ".bmp", ".jpg", ".jpeg", ".png", ".tif", ".tiff" };

        private readonly Dispatcher uiDispatcher = Dispatcher.CurrentDispatcher;
        private readonly List<BatchImageItem> batchImages = new List<BatchImageItem>();
        private readonly List<BatchRecordRow> batchRecordsMaster = new List<BatchRecordRow>();
        private readonly ObservableCollection<BatchRecordRow> batchRecordsBufferA = new ObservableCollection<BatchRecordRow>();
        private readonly ObservableCollection<BatchRecordRow> batchRecordsBufferB = new ObservableCollection<BatchRecordRow>();
        private ObservableCollection<BatchRecordRow> activeBatchRecords;

        private ConfigHotReloadWatcher configWatcher;
        private string folderPath = "未加载文件夹";
        private int folderImageCount;
        private bool folderLoaded;
        private int currentFolderIndex = -1;
        private double folderIndexInput = 1;
        private string currentImagePath = "--";
        private double batchIntervalMs = DefaultBatchIntervalMs;
        private BatchRunState batchState = BatchRunState.Idle;
        private BatchAction batchSelectedAction = BatchAction.Pause;
        private bool isDetectionBusy;
        private bool isFolderScanning;
        private bool isClosed;
        private int batchGeneration;
        private CancellationTokenSource folderScanCts;
        private CancellationTokenSource batchCts;
        private bool pendingXmlReload;
        private bool pendingJsonReload;
        private Action pendingRuleSettingsAction;
        private string batchExportPath = string.Empty;
        private bool exportThresholdRegions = true;
        private string batchExportError = string.Empty;
        private BatchExcelExporter batchExporter;

        /// <summary>页面是否已关闭；关闭后后台续体不得再更新界面。</summary>
        private bool IsClosed => isClosed;

        /// <summary>加载文件夹命令：递归扫描支持的图像并自动显示索引 0 第一张。</summary>
        public ICommand LoadFolderCommand { get; private set; }
        /// <summary>执行当前图像索引的上一张，首张时环绕到最后一张。</summary>
        public ICommand PrevImageCommand { get; private set; }
        /// <summary>执行当前图像索引的下一张，末张时环绕到第一张。</summary>
        public ICommand NextImageCommand { get; private set; }
        /// <summary>批量执行主按钮命令；运行/暂停态下按所选动作暂停、继续或结束。</summary>
        public ICommand BatchRunCommand { get; private set; }
        /// <summary>清空批量结果记录表命令。</summary>
        public ICommand ClearBatchRecordsCommand { get; private set; }
        /// <summary>选择批量记录 Excel 保存路径命令。</summary>
        public ICommand SelectBatchExportPathCommand { get; private set; }

        /// <summary>当前加载的文件夹路径。</summary>
        public string FolderPath
        {
            get { return folderPath; }
            private set
            {
                if (SetProperty(ref folderPath, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(FolderPath));
                    OnPropertyChanged(nameof(CurrentImageDisplayPath));
                }
            }
        }

        /// <summary>文件夹内（含子文件夹）支持的图像数量。</summary>
        public int FolderImageCount
        {
            get { return folderImageCount; }
            private set { if (SetProperty(ref folderImageCount, value)) OnPropertyChanged(nameof(FolderImageCount)); }
        }

        /// <summary>当前正在加载或已加载的图像完整路径。</summary>
        public string CurrentImagePath
        {
            get { return currentImagePath; }
            private set
            {
                if (SetProperty(ref currentImagePath, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(CurrentImagePath));
                    OnPropertyChanged(nameof(CurrentImageDisplayPath));
                    OnPropertyChanged(nameof(CurrentImageIndexText));
                    OnSortingCurrentImageChanged();
                }
            }
        }

        /// <summary>界面显示的图像路径：来自已加载文件夹时显示相对文件夹的路径，否则显示完整路径。</summary>
        public string CurrentImageDisplayPath
        {
            get
            {
                if (string.IsNullOrWhiteSpace(currentImagePath) || currentImagePath == "--")
                    return currentImagePath;
                if (folderLoaded && !string.IsNullOrWhiteSpace(folderPath))
                {
                    string normalizedFolder = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (currentImagePath.StartsWith(normalizedFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        string remainder = currentImagePath.Substring(normalizedFolder.Length);
                        if (remainder.Length > 0 &&
                            (remainder[0] == Path.DirectorySeparatorChar || remainder[0] == Path.AltDirectorySeparatorChar))
                            return remainder.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    }
                }
                return currentImagePath;
            }
        }

        /// <summary>当前文件夹图像索引（内部 0 基，界面显示为 +1），未加载文件夹时为 -1。</summary>
        public int CurrentFolderIndex
        {
            get { return currentFolderIndex; }
            private set
            {
                if (SetProperty(ref currentFolderIndex, value)) OnPropertyChanged(nameof(CurrentFolderIndex));
                OnPropertyChanged(nameof(CurrentImageIndexText));
                SyncFolderIndexInput();
            }
        }

        /// <summary>索引输入框绑定值（1 基），设置后立即读取对应索引图像，并作为“下一张”和“批量执行”的起点。</summary>
        public double FolderIndexInput
        {
            get { return folderIndexInput; }
            set
            {
                if (!folderLoaded || batchImages.Count == 0 || !IsUiEditable)
                {
                    SyncFolderIndexInput();
                    return;
                }
                double normalized = double.IsNaN(value) || double.IsInfinity(value) ? currentFolderIndex + 1 : Math.Round(value);
                int target = (int)Math.Max(1, Math.Min(batchImages.Count, normalized));
                if (Math.Abs(folderIndexInput - target) > 0.0001)
                {
                    folderIndexInput = target;
                    OnPropertyChanged(nameof(FolderIndexInput));
                }
                JumpToFolderIndex(target - 1);
            }
        }

        /// <summary>同步索引输入框为当前图像索引（1 基），不触发跳转。</summary>
        private void SyncFolderIndexInput()
        {
            double display = folderLoaded && currentFolderIndex >= 0 ? currentFolderIndex + 1 : 1;
            if (Math.Abs(folderIndexInput - display) < 0.0001) return;
            folderIndexInput = display;
            OnPropertyChanged(nameof(FolderIndexInput));
        }

        /// <summary>当前图像索引显示文本：来自已加载文件夹的图像显示索引号，未加载或不在文件夹内显示 -- / -。</summary>
        public string CurrentImageIndexText
        {
            get { return folderLoaded && batchImages.Count > 0 ? GetCurrentImageIndexText() : "--"; }
        }

        /// <summary>是否已加载文件夹。</summary>
        public bool HasFolder => folderLoaded;

        /// <summary>批量执行间隔，单位毫秒，界面限制 10~5000。</summary>
        public double BatchIntervalMs
        {
            get { return batchIntervalMs; }
            set
            {
                double normalized = double.IsNaN(value) || double.IsInfinity(value)
                    ? DefaultBatchIntervalMs
                    : Math.Round(value);
                if (normalized < MinBatchIntervalMs) normalized = MinBatchIntervalMs;
                if (normalized > MaxBatchIntervalMs) normalized = MaxBatchIntervalMs;
                SetProperty(ref batchIntervalMs, normalized);
            }
        }

        /// <summary>当前批量运行状态。</summary>
        public BatchRunState BatchState
        {
            get { return batchState; }
            private set
            {
                if (SetProperty(ref batchState, value))
                    NotifyBatchStateChanged();
            }
        }

        /// <summary>批量记录 Excel 保存根路径，修改后持久化到插件配置文件。</summary>
        public string BatchExportPath
        {
            get { return batchExportPath; }
            set
            {
                string normalized = value == null ? string.Empty : value.Trim();
                if (SetProperty(ref batchExportPath, normalized))
                {
                    SaveBatchExportSettings();
                    OnPropertyChanged(nameof(BatchExportPath));
                }
            }
        }

        /// <summary>是否同时导出预处理窗口的蓝/黄阈值区域诊断数据。</summary>
        public bool ExportThresholdRegions
        {
            get { return exportThresholdRegions; }
            set
            {
                if (SetProperty(ref exportThresholdRegions, value))
                {
                    SaveBatchExportSettings();
                    OnPropertyChanged(nameof(ExportThresholdRegions));
                }
            }
        }

        private void SaveBatchExportSettings()
        {
            BatchExportSettingsService.Save(batchExportPath, exportThresholdRegions);
        }

        /// <summary>批量运行中下拉菜单当前选中的动作。</summary>
        public BatchAction BatchSelectedAction => batchSelectedAction;

        /// <summary>批量主按钮显示文本，随状态和下拉动作变化。</summary>
        public string BatchButtonText
        {
            get
            {
                if (batchState == BatchRunState.Idle) return "批量执行";
                if (batchSelectedAction == BatchAction.Stop) return "结束";
                return batchState == BatchRunState.Paused ? "继续" : "暂停";
            }
        }

        /// <summary>下拉菜单第一项文案：运行态显示“暂停”，暂停态显示“继续”。</summary>
        public string BatchPauseActionText => batchState == BatchRunState.Paused ? "继续" : "暂停";

        /// <summary>批量是否处于运行或暂停态（用于显示下拉箭头）。</summary>
        public bool IsBatchActive => batchState != BatchRunState.Idle;

        /// <summary>界面参数与单图操作是否可用；批量运行、检测执行或扫描文件夹时统一锁定。</summary>
        public bool IsUiEditable => !isClosed && !isDetectionBusy && !isFolderScanning && batchState == BatchRunState.Idle;

        /// <summary>批量结果表当前绑定的集合，切换缓存时整表一次性通知，避免逐行刷新闪烁。</summary>
        public ObservableCollection<BatchRecordRow> ActiveBatchRecords => activeBatchRecords;

        /// <summary>批量结果记录数量摘要。</summary>
        public string BatchRecordSummaryText => string.Format("记录数：{0}", batchRecordsMaster.Count);

        /// <summary>在主构造函数末尾初始化批量命令、双缓存集合和配置监听。</summary>
        internal void InitializeBatchFeature()
        {
            activeBatchRecords = batchRecordsBufferA;
            BatchExportSettingsService.Load(out batchExportPath, out exportThresholdRegions);
            LoadFolderCommand = new RelayCommand(LoadFolder, () => IsUiEditable);
            PrevImageCommand = new RelayCommand(() => NavigateAndExecute(-1), () => HasFolder && batchImages.Count > 0 && IsUiEditable);
            NextImageCommand = new RelayCommand(() => NavigateAndExecute(1), () => HasFolder && batchImages.Count > 0 && IsUiEditable);
            BatchRunCommand = new RelayCommand(ExecuteBatchCommand, () =>
                batchState != BatchRunState.Idle || (HasFolder && batchImages.Count > 0 && !isFolderScanning && !isClosed));
            ClearBatchRecordsCommand = new RelayCommand(ClearBatchRecords, () => batchRecordsMaster.Count > 0);
            SelectBatchExportPathCommand = new RelayCommand(SelectBatchExportPath, () => IsUiEditable);
            InitializeConfigWatcher();
            RefreshBatchCommandStates();
        }

        /// <summary>切换批量下拉动作，由界面下拉项点击调用。</summary>
        public void SelectBatchAction(BatchAction action)
        {
            if (batchSelectedAction == action)
            {
                OnPropertyChanged(nameof(BatchSelectedAction));
                OnPropertyChanged(nameof(BatchButtonText));
                return;
            }
            batchSelectedAction = action;
            OnPropertyChanged(nameof(BatchSelectedAction));
            OnPropertyChanged(nameof(BatchButtonText));
        }

        /// <summary>页面重新绑定宿主插件对象前，停止批量任务并清理文件夹/记录状态。</summary>
        internal void ResetBatchForRebind()
        {
            batchGeneration++;
            CancelFolderScan();
            CancelBatchTask();
            DisposeBatchExporter();
            DisposeConfigWatcher();
            batchState = BatchRunState.Idle;
            batchSelectedAction = BatchAction.Pause;
            isDetectionBusy = false;
            isFolderScanning = false;
            pendingXmlReload = false;
            pendingJsonReload = false;
            pendingRuleSettingsAction = null;
            batchImages.Clear();
            folderLoaded = false;
            FolderPath = "未加载文件夹";
            FolderImageCount = 0;
            CurrentFolderIndex = -1;
            loadedImageObject = null;
            loadedImagePath = null;
            CurrentImagePath = "--";
            ClearBatchRecordsCore();
            halconView?.SetRedrawSuspended(false);
            halconView?.SetInteractionSuspended(false);
            NotifyBatchStateChanged();
            ResetSortingForRebind();
        }

        /// <summary>页面关闭时停止批量任务、文件夹扫描和配置监听，防止后台续体访问已释放控件。</summary>
        internal void ShutdownBatchAndWatcher()
        {
            isClosed = true;
            batchGeneration++;
            CancelFolderScan();
            CancelBatchTask();
            DisposeBatchExporter();
            DisposeConfigWatcher();
            pendingXmlReload = false;
            pendingJsonReload = false;
            pendingRuleSettingsAction = null;
            isDetectionBusy = false;
            isFolderScanning = false;
            batchState = BatchRunState.Idle;
        }

        private void CancelFolderScan()
        {
            try { folderScanCts?.Cancel(); } catch { }
            folderScanCts = null;
        }

        private void CancelBatchTask()
        {
            try { batchCts?.Cancel(); } catch { }
        }

        private void NotifyBatchStateChanged()
        {
            // 批量执行期间（含暂停）自动隐藏三维统计窗并取消图标选中；结束后保持隐藏由用户手动再开
            if (IsBatchActive && isGraySurfaceVisible)
                IsGraySurfaceVisible = false;
            OnPropertyChanged(nameof(BatchState));
            OnPropertyChanged(nameof(BatchButtonText));
            OnPropertyChanged(nameof(BatchPauseActionText));
            OnPropertyChanged(nameof(IsBatchActive));
            OnPropertyChanged(nameof(IsUiEditable));
            RefreshBatchCommandStates();
        }

        private void NotifyUiEditableChanged()
        {
            OnPropertyChanged(nameof(IsUiEditable));
            RefreshBatchCommandStates();
        }

        private void RefreshBatchCommandStates()
        {
            (LoadFolderCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (PrevImageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (NextImageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (BatchRunCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ClearBatchRecordsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (SelectBatchExportPathCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (LoadImageCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (DetectCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (SaveParamsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (LoadParamsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ShowRuleSettingsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (SelectFeatureRulePathCommand as RelayCommand)?.RaiseCanExecuteChanged();
            RefreshSortingCommandStates();
        }

        #region 文件夹加载与导航

        private void LoadFolder()
        {
            if (!IsUiEditable) return;
            string folder = ModernFolderPicker.PickFolder("选择批量检测图像文件夹（包含子文件夹）", folderLoaded ? folderPath : null);
            if (string.IsNullOrWhiteSpace(folder)) return;
            StartFolderScan(folder);
        }

        private void SyncUiParamsForFolderSnapshot()
        {
            SyncParamsFromAdapterItems();
            PullViewRoiToEditModel();
            SyncParamsFromAdapterItems();
        }

        private void SaveFolderParamsForCurrentFolder()
        {
            if (isClosed || !folderLoaded || string.IsNullOrWhiteSpace(folderPath)) return;
            if (batchState != BatchRunState.Idle) return;
            if (!Directory.Exists(folderPath)) return;
            try
            {
                SyncUiParamsForFolderSnapshot();
                string error;
                if (FolderParamsService.Save(folderPath, Params, out error))
                    AddDebug("已保存文件夹参数配置：" + FolderParamsService.GetConfigFilePath(folderPath));
                else
                    AddDebug("文件夹参数配置保存失败：" + error);
            }
            catch (Exception ex)
            {
                AddDebug("文件夹参数配置保存失败：" + ex.Message);
            }
        }

        private bool LoadFolderParamsIfExists(string folder)
        {
            try
            {
                string filePath = FolderParamsService.GetConfigFilePath(folder);
                if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
                ParamsDefectCoat loaded;
                string error;
                if (!FolderParamsService.TryLoad(folder, out loaded, out error))
                {
                    AddDebug("文件夹参数配置读取失败，沿用当前参数：" + error);
                    return false;
                }
                ApplyLoadedParams(loaded, null, false, false);
                AddDebug("已加载文件夹保存的参数配置：" + filePath);
                return true;
            }
            catch (Exception ex)
            {
                AddDebug("文件夹参数配置应用失败，沿用当前参数：" + ex.Message);
                return false;
            }
        }

        private void SelectBatchExportPath()
        {
            if (!IsUiEditable) return;
            string initial = string.IsNullOrWhiteSpace(batchExportPath) ? null : batchExportPath;
            string folder = ModernFolderPicker.PickFolder("选择批量记录保存路径", initial);
            if (string.IsNullOrWhiteSpace(folder)) return;
            BatchExportPath = folder;
            StatusText = "批量记录保存路径已设置：" + folder;
            AddDebug(StatusText);
        }

        private async void StartFolderScan(string folder)
        {
            CancelFolderScan();
            SaveFolderParamsForCurrentFolder();
            folderScanCts = new CancellationTokenSource();
            CancellationToken token = folderScanCts.Token;
            isFolderScanning = true;
            NotifyUiEditableChanged();
            try
            {
                StatusText = "正在扫描文件夹...";
                List<BatchImageItem> items = await Task.Run(() => ScanFolderImages(folder, token), token);
                if (token.IsCancellationRequested || IsClosed) return;

                batchImages.Clear();
                batchImages.AddRange(items);
                folderLoaded = true;
                FolderPath = folder;
                FolderImageCount = items.Count;
                CurrentFolderIndex = items.Count > 0 ? 0 : -1;
                OnPropertyChanged(nameof(HasFolder));
                bool configLoaded = LoadFolderParamsIfExists(folder);
                if (items.Count == 0)
                {
                    CurrentImagePath = "--";
                    StatusText = "文件夹内没有支持的图像。" + (configLoaded ? "已自动加载该文件夹保存的参数。" : string.Empty);
                    AddDebug("文件夹扫描完成但未找到支持格式图像：" + folder);
                    return;
                }

                CurrentImagePath = items[0].FullPath;
                try
                {
                    LoadImageFile(items[0].FullPath);
                    StatusText = string.Format("已加载文件夹：{0}，共 {1} 张，当前显示索引 1。{2}", folder, items.Count,
                        configLoaded ? "已自动加载该文件夹保存的参数。" : string.Empty);
                    AddDebug(StatusText);
                }
                catch (Exception ex)
                {
                    StatusText = "加载第一张图像失败：" + ex.Message;
                    AddDebug(StatusText);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsClosed)
                {
                    StatusText = "扫描文件夹失败：" + ex.Message;
                    AddDebug(StatusText);
                }
            }
            finally
            {
                isFolderScanning = false;
                if (!IsClosed)
                {
                    NotifyUiEditableChanged();
                    RefreshBatchCommandStates();
                    TryApplyPendingReloadsNow();
                }
            }
        }

        private static List<BatchImageItem> ScanFolderImages(string folder, CancellationToken token)
        {
            HashSet<string> allowedExtensions = new HashSet<string>(SupportedImageExtensions, StringComparer.OrdinalIgnoreCase);
            List<string> files = new List<string>();
            Stack<string> directories = new Stack<string>();
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                directories.Push(folder);

            while (directories.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string currentDirectory = directories.Pop();
                try
                {
                    foreach (string subDirectory in Directory.GetDirectories(currentDirectory))
                    {
                        try
                        {
                            if ((File.GetAttributes(subDirectory) & FileAttributes.ReparsePoint) != 0) continue;
                        }
                        catch
                        {
                            continue;
                        }
                        directories.Push(subDirectory);
                    }
                    foreach (string file in Directory.GetFiles(currentDirectory))
                    {
                        if (allowedExtensions.Contains(Path.GetExtension(file)))
                            files.Add(file);
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
                catch (Exception) { }
            }

            files.Sort(StringComparer.OrdinalIgnoreCase);
            List<BatchImageItem> result = new List<BatchImageItem>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                result.Add(new BatchImageItem
                {
                    Index = i,
                    FullPath = files[i],
                    FileName = Path.GetFileName(files[i])
                });
            }
            return result;
        }

        private void NavigateAndExecute(int delta)
        {
            if (!IsUiEditable || !folderLoaded || batchImages.Count == 0) return;
            int count = batchImages.Count;
            int baseIndex = currentFolderIndex < 0 ? 0 : currentFolderIndex;
            int targetIndex = ((baseIndex + delta) % count + count) % count;
            CurrentFolderIndex = targetIndex;
            BatchImageItem item = batchImages[targetIndex];
            CurrentImagePath = item.FullPath;
            try
            {
                LoadImageFile(item.FullPath);
            }
            catch (Exception ex)
            {
                AppendBatchRecord(CreateRecordRow((targetIndex + 1).ToString(), item.FullPath, false, 0, "读取图像失败：" + ex.Message));
                StatusText = "读取图像失败：" + ex.Message;
                AddDebug(StatusText);
                return;
            }
            ExecuteCurrentImageSingle(true);
        }

        /// <summary>跳转到指定文件夹下标（0 基）并读取对应图像，不执行检测。</summary>
        private void JumpToFolderIndex(int targetIndex)
        {
            if (!folderLoaded || targetIndex < 0 || targetIndex >= batchImages.Count) return;
            CurrentFolderIndex = targetIndex;
            BatchImageItem item = batchImages[targetIndex];
            try
            {
                LoadImageFile(item.FullPath);
                StatusText = string.Format("当前索引：{0}，已读取图像：{1}", targetIndex + 1, item.FileName);
            }
            catch (Exception ex)
            {
                StatusText = "读取图像失败：" + ex.Message;
                AddDebug(StatusText);
            }
        }

        #endregion

        #region 批量执行状态机

        private void ExecuteBatchCommand()
        {
            if (IsClosed) return;
            if (batchState == BatchRunState.Idle)
            {
                StartBatch();
                return;
            }
            if (batchSelectedAction == BatchAction.Stop)
            {
                StopBatch();
                return;
            }
            if (batchState == BatchRunState.Running)
                PauseBatch();
            else if (batchState == BatchRunState.Paused)
                ResumeBatch();
        }

        private void StartBatch()
        {
            if (!IsUiEditable || !folderLoaded || batchImages.Count == 0) return;
            SaveFolderParamsForCurrentFolder();
            string exportError;
            if (!ValidateBatchExportPath(out exportError))
            {
                StatusText = "无法开始批量执行：" + exportError;
                AddDebug(StatusText);
                return;
            }
            ClearBatchRecordsCore();
            int startIndex = currentFolderIndex < 0 ? 0 : Math.Min(currentFolderIndex, batchImages.Count - 1);
            CurrentFolderIndex = startIndex;
            batchSelectedAction = BatchAction.Pause;
            CancellationTokenSource cts = new CancellationTokenSource();
            batchCts = cts;
            batchState = BatchRunState.Running;
            halconView?.SetInteractionSuspended(true);
            NotifyBatchStateChanged();
            OnPropertyChanged(nameof(BatchSelectedAction));
            OnPropertyChanged(nameof(BatchButtonText));
            DisposeBatchExporter();
            batchExportError = string.Empty;
            BatchExcelExporter exporter = new BatchExcelExporter(batchExportPath, folderPath, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            batchExporter = exporter;
            StatusText = string.Format("开始批量执行：从索引 {0} 开始，剩余 {1} 张，记录保存至：{2}", startIndex + 1, batchImages.Count - startIndex, batchExportPath);
            AddDebug(StatusText);
            _ = RunBatchLoopAsync(batchGeneration, cts, exporter, startIndex);
        }

        private void PauseBatch()
        {
            if (batchState != BatchRunState.Running) return;
            BatchState = BatchRunState.Paused;
            StatusText = "批量执行已暂停。";
            AddDebug(StatusText);
            RequestBatchExporterFlush();
        }

        private void ResumeBatch()
        {
            if (batchState != BatchRunState.Paused) return;
            BatchState = BatchRunState.Running;
            StatusText = "批量执行继续。";
            AddDebug(StatusText);
        }

        private void StopBatch()
        {
            if (batchState == BatchRunState.Idle) return;
            StatusText = "正在结束批量执行...";
            AddDebug(StatusText);
            try { batchCts?.Cancel(); } catch { }
            RequestBatchExporterFlush();
        }

        private void RequestBatchExporterFlush()
        {
            BatchExcelExporter exporter = batchExporter;
            if (exporter == null) return;
            Task.Run(() =>
            {
                try { exporter.Flush(); }
                catch (Exception ex)
                {
                    if (IsClosed) return;
                    uiDispatcher.BeginInvoke(new Action(() =>
                    {
                        batchExportError = ex.Message;
                        AddDebug("批量记录写入 Excel 失败：" + ex.Message);
                    }));
                }
            });
        }

        private async Task RunBatchLoopAsync(int generation, CancellationTokenSource cts, BatchExcelExporter exporter, int startIndex)
        {
            CancellationToken token = cts.Token;
            bool canceled = false;
            bool completed = false;
            try
            {
                GetRoiData();
                List<BatchImageItem> snapshot = batchImages.ToList();
                for (int i = startIndex; i < snapshot.Count; i++)
                {
                    if (IsBatchStale(generation) || token.IsCancellationRequested) { canceled = true; break; }
                    if (!await WaitWhilePausedAsync(generation, token)) { canceled = true; break; }
                    if (IsBatchStale(generation) || token.IsCancellationRequested) { canceled = true; break; }
                    ApplyPendingReloads();

                    BatchImageItem item = snapshot[i];
                    CurrentFolderIndex = i;
                    CurrentImagePath = item.FullPath;
                    StatusText = string.Format("批量执行中：[{0}/{1}] 正在加载 {2}", i + 1, snapshot.Count, item.FileName);
                    try
                    {
                        LoadImageFile(item.FullPath);
                    }
                    catch (Exception ex)
                    {
                        if (IsBatchStale(generation)) return;
                        string readError = "读取图像失败：" + ex.Message;
                        BatchRecordRow failedRow = CreateRecordRow((i + 1).ToString(), item.FullPath, false, 0, readError);
                        AppendBatchRecord(failedRow);
                        StatusText = string.Format("批量执行：第 {0} 张读取失败 - {1}", i + 1, ex.Message);
                        AddDebug(StatusText);
                        await ExportBatchImageAsync(BuildFailedBatchImageExportData(i, item, readError), exporter);
                        if (IsBatchStale(generation)) return;
                        if (i < snapshot.Count - 1)
                        {
                            if (!await WaitWhilePausedAsync(generation, token)) { canceled = true; break; }
                            if (!await WaitIntervalAsync(generation, token)) { canceled = true; break; }
                        }
                        continue;
                    }

                    PrepareDetectionUi(false);
                    SetDetectionBusy(true, generation);
                    halconView?.SetRedrawSuspended(true);
                    long elapsedMs = 0;
                    bool success = false;
                    string errorMessage = string.Empty;
                    try
                    {
                        await Task.Run(() =>
                        {
                            Stopwatch watch = Stopwatch.StartNew();
                            success = plugin.ExecuteObj();
                            watch.Stop();
                            elapsedMs = watch.ElapsedMilliseconds;
                        });
                    }
                    catch (Exception ex)
                    {
                        success = false;
                        errorMessage = ex.Message;
                    }

                    if (IsBatchStale(generation))
                        return;
                    if (!success && string.IsNullOrWhiteSpace(errorMessage))
                        errorMessage = Params.m_strRunMessage;

                    // 先刷新界面主图、预处理窗和记录表，保证检测完立即出画面；完整特征和 Excel 追加放到后台。
                    ApplyDetectionResultUi(success, elapsedMs, false);
                    BatchRecordRow row = CreateRecordRow((i + 1).ToString(), item.FullPath, success, elapsedMs, success ? string.Empty : errorMessage);
                    AppendBatchRecord(row);
                    halconView?.SetRedrawSuspended(false);
                    StatusText = string.Format("批量执行中：{0}/{1} {2} {3}",
                        i + 1, snapshot.Count, item.FileName, success ? row.Result : "失败");

                    // 后台提取全特征/阈值区域并追加到 Excel 内存工作簿；期间保持检测占用态并暂停主图叠加层重绘，避免并发访问 HObject。
                    halconView?.SetRedrawSuspended(true);
                    try
                    {
                        await Task.Run(() =>
                        {
                            BatchImageExportData exportData;
                            try
                            {
                                exportData = BuildBatchImageExportData(i, item, success, elapsedMs, success ? string.Empty : errorMessage);
                            }
                            catch (Exception ex)
                            {
                                exportData = BuildFailedBatchImageExportData(i, item, "导出数据整理失败：" + ex.Message);
                            }
                            if (exportData != null)
                                exporter.AppendImage(exportData);
                        });
                    }
                    catch (Exception ex)
                    {
                        if (!IsClosed && !IsBatchStale(generation))
                        {
                            batchExportError = ex.Message;
                            AddDebug("批量记录写入 Excel 失败：" + ex.Message);
                        }
                    }
                    halconView?.SetRedrawSuspended(false);
                    SetDetectionBusy(false, generation);
                    if (IsBatchStale(generation)) return;
                    ApplyPendingReloads();

                    if (token.IsCancellationRequested) { canceled = true; break; }
                    if (i < snapshot.Count - 1)
                    {
                        if (!await WaitWhilePausedAsync(generation, token)) { canceled = true; break; }
                        if (!await WaitIntervalAsync(generation, token)) { canceled = true; break; }
                    }
                }
                completed = !canceled && !token.IsCancellationRequested;
            }
            catch (Exception ex)
            {
                if (!IsClosed && !IsBatchStale(generation))
                {
                    StatusText = "批量执行异常：" + ex.Message;
                    AddDebug(StatusText);
                }
            }
            finally
            {
                if (!IsClosed && !IsBatchStale(generation))
                {
                    isDetectionBusy = false;
                    halconView?.SetRedrawSuspended(false);
                    halconView?.SetInteractionSuspended(false);
                    batchSelectedAction = BatchAction.Pause;
                    batchState = BatchRunState.Idle;
                    NotifyBatchStateChanged();
                    OnPropertyChanged(nameof(BatchSelectedAction));
                    OnPropertyChanged(nameof(BatchButtonText));
                    StatusText = completed
                        ? string.Format("批量执行完成，共 {0} 张。{1}", batchRecordsMaster.Count, string.IsNullOrWhiteSpace(batchExportError) ? string.Empty : " Excel写入存在失败，详见调试日志。")
                        : "批量执行已结束。";
                    AddDebug(StatusText);
                    ApplyPendingReloads();
                }
                if (exporter != null)
                {
                    try { await Task.Run(() => exporter.Dispose()); }
                    catch { }
                }
                if (ReferenceEquals(batchExporter, exporter))
                    batchExporter = null;
                try { cts.Dispose(); } catch { }
                if (ReferenceEquals(batchCts, cts))
                    batchCts = null;
            }
        }

        private bool ValidateBatchExportPath(out string error)
        {
            error = string.Empty;
            string root = (batchExportPath ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(root))
            {
                error = "请先在“批量记录”页面配置记录保存路径。";
                return false;
            }
            try
            {
                string fullPath = Path.GetFullPath(root);
                Directory.CreateDirectory(fullPath);
                string probePath = Path.Combine(fullPath, ".batch_export_write_test_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probePath, "test");
                File.Delete(probePath);
                return true;
            }
            catch (Exception ex)
            {
                error = "保存路径不可用：" + ex.Message;
                return false;
            }
        }

        private void DisposeBatchExporter()
        {
            BatchExcelExporter exporter = batchExporter;
            batchExporter = null;
            if (exporter != null)
            {
                try { exporter.Dispose(); } catch { }
            }
        }

        private async Task ExportBatchImageAsync(BatchImageExportData data, BatchExcelExporter exporter)
        {
            if (data == null || exporter == null || IsClosed) return;
            try
            {
                await Task.Run(() => exporter.AppendImage(data));
            }
            catch (Exception ex)
            {
                if (IsClosed) return;
                batchExportError = ex.Message;
                AddDebug("批量记录写入 Excel 失败：" + ex.Message);
            }
        }

        private BatchImageExportData BuildBatchImageExportData(int folderIndex, BatchImageItem item, bool success, long elapsedMs, string failureMessage)
        {
            BatchImageExportSummary summary = CreateBatchExportSummaryBase(folderIndex, item, elapsedMs, failureMessage);
            BatchImageExportData data = new BatchImageExportData { Summary = summary };
            List<NgDefectResult> results = Params.NgResults == null ? new List<NgDefectResult>() : Params.NgResults.ToList();
            int candidateCount = success ? results.Count : 0;
            summary.CandidateCount = candidateCount;
            summary.Result = success ? (candidateCount > 0 ? "NG" : "OK") : "失败";
            summary.ClassSummary = success ? BuildClassSummary(results) : "-";
            summary.IsOverflowMerged = IsBatchResultOverflowMerged(success, results);
            if (!success) return data;

            DefectFeatureExtractor extractor = new DefectFeatureExtractor();
            HObject featureImage = GetExportFeatureImage();
            foreach (NgDefectResult result in results)
            {
                if (result == null) continue;
                try
                {
                    if (featureImage != null && result.Features != null)
                    {
                        DefectFeatureContext context = new DefectFeatureContext
                        {
                            Image = featureImage,
                            DefectRegion = result.Region,
                            DarkRegion = result.DarkRegion,
                            LightRegion = result.LightRegion,
                            InvalidRegion = result.InvalidRegion,
                            WidthPx = result.WidthPx,
                            HeightPx = result.HeightPx,
                            PixelToMmH = result.PixelToMmH,
                            PixelToMmV = result.PixelToMmV,
                            ReferenceGray = result.ReferenceGray
                        };
                        extractor.ExtractAll(context, result.Features);
                    }
                }
                catch
                {
                }

                BatchDefectExportRow row = new BatchDefectExportRow
                {
                    IndexText = result.Index.ToString(),
                    ClassName = result.ClassName ?? string.Empty,
                    Source = result.Source ?? string.Empty,
                    HitRule = result.HitRule ?? string.Empty,
                    Polarity = result.Polarity ?? string.Empty,
                    ClassIndex = result.ClassIndex,
                    Confidence = result.Confidence,
                    Features = SnapshotDefectFeatures(result.Features)
                };
                FillBoundingBox(result, row);
                data.Defects.Add(row);
            }
            if (exportThresholdRegions)
                AppendThresholdRegionDiagnostics(data, results, featureImage, extractor);
            return data;
        }

        private void AppendThresholdRegionDiagnostics(BatchImageExportData data, List<NgDefectResult> results, HObject featureImage, DefectFeatureExtractor extractor)
        {
            double pixelToMmH = Params.PixelToMmH <= 0 ? 1 : Params.PixelToMmH;
            double pixelToMmV = Params.PixelToMmV <= 0 ? 1 : Params.PixelToMmV;
            double pixelArea = pixelToMmH * pixelToMmV;
            List<CandidateGeometry> candidates = BuildCandidateGeometries(results);
            HObject emptyRegion = null;
            try { HOperatorSet.GenEmptyRegion(out emptyRegion); }
            catch { }

            try
            {
                CollectThresholdRegions(data, Params.ho_DarkRegion, true, candidates, featureImage, emptyRegion, extractor, pixelToMmH, pixelToMmV, pixelArea);
                CollectThresholdRegions(data, Params.ho_LightRegion, false, candidates, featureImage, emptyRegion, extractor, pixelToMmH, pixelToMmV, pixelArea);
            }
            finally
            {
                if (emptyRegion != null)
                {
                    try { emptyRegion.Dispose(); }
                    catch { }
                }
            }
            data.Summary.DarkRegionCount = data.ThresholdRegions.Count(item => item.IsDark);
            data.Summary.LightRegionCount = data.ThresholdRegions.Count(item => !item.IsDark);
        }

        private void CollectThresholdRegions(
            BatchImageExportData data,
            HObject sourceRegion,
            bool isDark,
            List<CandidateGeometry> candidates,
            HObject featureImage,
            HObject emptyRegion,
            DefectFeatureExtractor extractor,
            double pixelToMmH,
            double pixelToMmV,
            double pixelArea)
        {
            if (!IsExportHalconObjectValid(sourceRegion)) return;
            HObject connected = null;
            try
            {
                HOperatorSet.Connection(sourceRegion, out connected);
                HOperatorSet.CountObj(connected, out HTuple count);
                int regionIndex = 0;
                for (int i = 1; i <= count.I; i++)
                {
                    HObject one = null;
                    try
                    {
                        HOperatorSet.SelectObj(connected, out one, i);
                        if (!IsExportHalconObjectValid(one)) continue;

                        HOperatorSet.AreaCenter(one, out HTuple areaTuple, out HTuple rowTuple, out HTuple colTuple);
                        double areaPx = areaTuple.TupleLength() > 0 ? areaTuple.D : 0;
                        if (areaPx <= 0.5) continue;
                        regionIndex++;
                        double centerRow = rowTuple.TupleLength() > 0 ? rowTuple.D : double.NaN;
                        double centerCol = colTuple.TupleLength() > 0 ? colTuple.D : double.NaN;

                        HOperatorSet.SmallestRectangle1(one, out HTuple row1T, out HTuple col1T, out HTuple row2T, out HTuple col2T);
                        double row1 = row1T.TupleLength() > 0 ? row1T.D : double.NaN;
                        double col1 = col1T.TupleLength() > 0 ? col1T.D : double.NaN;
                        double row2 = row2T.TupleLength() > 0 ? row2T.D : double.NaN;
                        double col2 = col2T.TupleLength() > 0 ? col2T.D : double.NaN;
                        double widthPx = double.IsNaN(col1) || double.IsNaN(col2) ? 0 : Math.Max(0, col2 - col1 + 1);
                        double heightPx = double.IsNaN(row1) || double.IsNaN(row2) ? 0 : Math.Max(0, row2 - row1 + 1);
                        double widthMm = widthPx * pixelToMmH;
                        double heightMm = heightPx * pixelToMmV;
                        double areaMm = areaPx * pixelArea;
                        double shortSide = Math.Min(widthMm, heightMm);
                        double length = Math.Max(widthMm, heightMm);

                        double meanGray = double.NaN;
                        if (IsExportHalconObjectValid(featureImage))
                        {
                            try
                            {
                                HOperatorSet.Intensity(one, featureImage, out HTuple meanTuple, out HTuple _);
                                if (meanTuple.TupleLength() > 0)
                                    meanGray = meanTuple.D;
                            }
                            catch { }
                        }

                        DefectFeatureBag bag = new DefectFeatureBag();
                        bag.Set("area", areaMm);
                        bag.Set("area_px", areaPx);
                        bag.Set("length", length);
                        bag.Set("width", shortSide);
                        bag.Set("height", heightMm);
                        bag.Set("width_px", widthPx);
                        bag.Set("height_px", heightPx);
                        bag.Set("mean_gray", meanGray);
                        bag.Set("row", centerRow);
                        bag.Set("column", centerCol);
                        bag.Set("polarity_id", isDark ? -1 : 1);
                        bag.Set("bbox_width", widthMm);

                        string candidateIndex;
                        string candidateClass;
                        bool becameCandidate = TryMatchThresholdCandidate(one, areaPx, row1, col1, row2, col2, candidates, out candidateIndex, out candidateClass);
                        bool coveredByMask = IsThresholdRegionCoveredByMask(one, areaPx);
                        bool belowMinArea = areaMm < Params.MinCandidateArea;

                        // 仅对未成为最终候选、面积达到最小面积且未被屏蔽的区域补算完整 37 项特征；
                        // 已成为候选的区域在“缺陷特征”表已有全特征，低于最小面积的噪点只保留基础几何与灰度信息。
                        if (!becameCandidate && !belowMinArea && !coveredByMask && IsExportHalconObjectValid(featureImage))
                        {
                            try
                            {
                                DefectFeatureContext context = new DefectFeatureContext
                                {
                                    Image = featureImage,
                                    DefectRegion = one,
                                    DarkRegion = isDark ? one : emptyRegion,
                                    LightRegion = isDark ? emptyRegion : one,
                                    InvalidRegion = IsExportHalconObjectValid(Params.ho_MaskRoiRegion) ? Params.ho_MaskRoiRegion : emptyRegion,
                                    WidthPx = widthPx,
                                    HeightPx = heightPx,
                                    PixelToMmH = pixelToMmH,
                                    PixelToMmV = pixelToMmV,
                                    ReferenceGray = Params.ReferenceGray
                                };
                                extractor.ExtractAll(context, bag);
                            }
                            catch { }
                        }
                        BatchThresholdRegionRow row = new BatchThresholdRegionRow
                        {
                            IsDark = isDark,
                            RegionType = isDark ? "暗区(蓝)" : "亮区(黄)",
                            IndexText = regionIndex.ToString(),
                            CenterRow = centerRow,
                            CenterCol = centerCol,
                            Row1 = row1,
                            Col1 = col1,
                            Row2 = row2,
                            Col2 = col2,
                            AreaPx = areaPx,
                            AreaMm = areaMm,
                            WidthPx = widthPx,
                            HeightPx = heightPx,
                            WidthMm = widthMm,
                            HeightMm = heightMm,
                            MeanGray = meanGray,
                            PolarityId = isDark ? -1 : 1,
                            BecameCandidate = becameCandidate,
                            CandidateIndex = candidateIndex,
                            CandidateClass = candidateClass,
                            BelowMinArea = belowMinArea,
                            CoveredByMask = coveredByMask,
                            Features = SnapshotDefectFeatures(bag)
                        };
                        data.ThresholdRegions.Add(row);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        if (one != null)
                        {
                            try { one.Dispose(); }
                            catch { }
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (connected != null)
                {
                    try { connected.Dispose(); }
                    catch { }
                }
            }
        }

        private static List<CandidateGeometry> BuildCandidateGeometries(List<NgDefectResult> results)
        {
            List<CandidateGeometry> geometries = new List<CandidateGeometry>();
            if (results == null) return geometries;
            foreach (NgDefectResult result in results)
            {
                if (result == null) continue;
                CandidateGeometry geometry = new CandidateGeometry { Result = result };
                if (IsExportHalconObjectValid(result.Region))
                {
                    try
                    {
                        HOperatorSet.SmallestRectangle1(result.Region, out HTuple row1T, out HTuple col1T, out HTuple row2T, out HTuple col2T);
                        if (row1T.TupleLength() > 0 && col1T.TupleLength() > 0 && row2T.TupleLength() > 0 && col2T.TupleLength() > 0)
                        {
                            geometry.Row1 = row1T.D;
                            geometry.Col1 = col1T.D;
                            geometry.Row2 = row2T.D;
                            geometry.Col2 = col2T.D;
                            geometry.HasBox = true;
                        }
                    }
                    catch { }
                }
                geometries.Add(geometry);
            }
            return geometries;
        }

        private static bool TryMatchThresholdCandidate(
            HObject region,
            double areaPx,
            double row1,
            double col1,
            double row2,
            double col2,
            List<CandidateGeometry> candidates,
            out string candidateIndex,
            out string candidateClass)
        {
            candidateIndex = string.Empty;
            candidateClass = string.Empty;
            if (candidates == null || candidates.Count == 0 || areaPx <= 0) return false;
            double bestRatio = 0;
            CandidateGeometry best = null;
            foreach (CandidateGeometry candidate in candidates)
            {
                if (candidate == null || candidate.Result == null || !IsExportHalconObjectValid(candidate.Result.Region)) continue;
                if (candidate.HasBox && !BoundingBoxesOverlap(row1, col1, row2, col2, candidate)) continue;
                HObject intersection = null;
                try
                {
                    HOperatorSet.Intersection(region, candidate.Result.Region, out intersection);
                    double intersectionArea = GetExportRegionAreaPx(intersection);
                    double ratio = intersectionArea / areaPx;
                    if (ratio > bestRatio)
                    {
                        bestRatio = ratio;
                        best = candidate;
                    }
                }
                catch { }
                finally
                {
                    if (intersection != null)
                    {
                        try { intersection.Dispose(); }
                        catch { }
                    }
                }
            }
            if (best == null || bestRatio < 0.5) return false;
            candidateIndex = best.Result.Index.ToString();
            candidateClass = best.Result.ClassName ?? string.Empty;
            return true;
        }

        private static bool BoundingBoxesOverlap(double row1, double col1, double row2, double col2, CandidateGeometry candidate)
        {
            if (double.IsNaN(row1) || double.IsNaN(col1) || double.IsNaN(row2) || double.IsNaN(col2) || !candidate.HasBox)
                return true;
            if (candidate.Row2 < row1 || candidate.Row1 > row2) return false;
            if (candidate.Col2 < col1 || candidate.Col1 > col2) return false;
            return true;
        }

        private bool IsThresholdRegionCoveredByMask(HObject region, double areaPx)
        {
            if (areaPx <= 0 || !IsExportHalconObjectValid(Params.ho_MaskRoiRegion)) return false;
            HObject intersection = null;
            try
            {
                HOperatorSet.Intersection(region, Params.ho_MaskRoiRegion, out intersection);
                return GetExportRegionAreaPx(intersection) > 0.5;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (intersection != null)
                {
                    try { intersection.Dispose(); }
                    catch { }
                }
            }
        }

        private static double GetExportRegionAreaPx(HObject region)
        {
            if (!IsExportHalconObjectValid(region)) return 0;
            try
            {
                HOperatorSet.AreaCenter(region, out HTuple areaTuple, out HTuple _, out HTuple __);
                return areaTuple.TupleLength() > 0 ? areaTuple.D : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static bool IsExportHalconObjectValid(HObject obj)
        {
            try { return obj != null && obj.IsInitialized(); }
            catch { return false; }
        }

        private sealed class CandidateGeometry
        {
            public NgDefectResult Result;
            public bool HasBox;
            public double Row1 = double.NaN;
            public double Col1 = double.NaN;
            public double Row2 = double.NaN;
            public double Col2 = double.NaN;
        }

        private BatchImageExportData BuildFailedBatchImageExportData(int folderIndex, BatchImageItem item, string message)
        {
            BatchImageExportSummary summary = CreateBatchExportSummaryBase(folderIndex, item, 0, message);
            summary.Result = "失败";
            summary.CandidateCount = 0;
            summary.ClassSummary = "-";
            return new BatchImageExportData { Summary = summary };
        }

        private BatchImageExportSummary CreateBatchExportSummaryBase(int folderIndex, BatchImageItem item, long elapsedMs, string message)
        {
            string fullPath = item == null ? string.Empty : item.FullPath;
            string relativePath = GetRelativeImagePathForExport(fullPath);
            BatchImageExportSummary summary = new BatchImageExportSummary
            {
                RelativeImagePath = relativePath,
                FolderLabel = GetFolderLabelForExport(relativePath),
                FileName = item == null ? string.Empty : item.FileName,
                FolderIndexText = (folderIndex + 1).ToString(),
                ElapsedMs = elapsedMs,
                Message = message ?? string.Empty,
                ExecuteTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")
            };
            try
            {
                summary.ReferenceGray = Params.ReferenceGray;
                summary.UpGrayOffset = Params.UpGrayOffset;
                summary.DownGrayOffset = Params.DownGrayOffset;
                summary.OpenRadius = Params.OpenRadius;
                summary.CloseRadius = Params.CloseRadius;
                summary.MinCandidateArea = Params.MinCandidateArea;
                summary.EnableBackgroundGrayScale = Params.EnableBackgroundGrayScale;
                summary.MaxGrayScaleAbs = Params.MaxGrayScaleAbs;
                summary.EnableSmallRegionMerge = Params.EnableSmallRegionMerge;
                summary.PartitionCount = Params.PartitionCount;
                summary.PartitionDirectionText = Params.PartitionDirection == PartitionSplitDirection.WideSide ? "宽向分段" : "长向分段";
                summary.PixelToMmH = Params.PixelToMmH;
                summary.PixelToMmV = Params.PixelToMmV;
                summary.RoiText = FormatRoiTextForExport(Params.LocalRoi);
                summary.PartitionsText = BuildPartitionsTextForExport(Params.Partitions);
                summary.PreprocessInfo = Params.PreprocessInfo ?? string.Empty;
            }
            catch
            {
            }
            return summary;
        }

        private string GetRelativeImagePathForExport(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return string.Empty;
            if (folderLoaded && !string.IsNullOrWhiteSpace(folderPath))
            {
                string normalizedFolder = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (fullPath.StartsWith(normalizedFolder, StringComparison.OrdinalIgnoreCase))
                {
                    string remainder = fullPath.Substring(normalizedFolder.Length);
                    if (remainder.Length > 0 &&
                        (remainder[0] == Path.DirectorySeparatorChar || remainder[0] == Path.AltDirectorySeparatorChar))
                        return remainder.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
            }
            return Path.GetFileName(fullPath);
        }

        private string GetFolderLabelForExport(string relativePath)
        {
            try
            {
                string directory = Path.GetDirectoryName(relativePath ?? string.Empty);
                if (!string.IsNullOrWhiteSpace(directory))
                    return directory.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
                string rootName = Path.GetFileName((folderPath ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                return string.IsNullOrWhiteSpace(rootName) ? "-" : rootName;
            }
            catch
            {
                return "-";
            }
        }

        private static string FormatRoiTextForExport(CoatRoiParam roi)
        {
            if (roi == null) return "--";
            return string.Format("Row1={0:F1}, Col1={1:F1}, Row2={2:F1}, Col2={3:F1}", roi.Row1, roi.Col1, roi.Row2, roi.Col2);
        }

        private static string BuildPartitionsTextForExport(IEnumerable<CoatPartitionParam> partitions)
        {
            if (partitions == null) return string.Empty;
            List<string> items = new List<string>();
            int index = 0;
            foreach (CoatPartitionParam partition in partitions)
            {
                index++;
                if (partition == null) continue;
                items.Add(string.Format(
                    "#{0}:{1},Enabled={2},Ref={3},Up={4},Down={5},MinArea={6:F4},Open={7},Close={8},BG={9},Merge={10}",
                    index, partition.Name ?? string.Empty, partition.Enabled, partition.ReferenceGray, partition.UpGrayOffset, partition.DownGrayOffset,
                    partition.MinCandidateArea, partition.OpenRadius, partition.CloseRadius, partition.EnableBackgroundGrayScale, partition.EnableSmallRegionMerge));
            }
            return string.Join("；", items);
        }

        private HObject GetExportFeatureImage()
        {
            try
            {
                if (Params.ho_PreprocessImage != null && Params.ho_PreprocessImage.IsInitialized())
                    return Params.ho_PreprocessImage;
                if (Params.ho_Image != null && Params.ho_Image.IsInitialized())
                    return Params.ho_Image;
            }
            catch
            {
            }
            return null;
        }

        private static Dictionary<string, double> SnapshotDefectFeatures(DefectFeatureBag bag)
        {
            Dictionary<string, double> snapshot = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (bag == null || bag.Values == null) return snapshot;
            foreach (KeyValuePair<string, double> pair in bag.Values)
                snapshot[pair.Key] = pair.Value;
            return snapshot;
        }

        private static void FillBoundingBox(NgDefectResult result, BatchDefectExportRow row)
        {
            if (result == null || row == null || result.Region == null || !result.Region.IsInitialized()) return;
            try
            {
                HOperatorSet.SmallestRectangle1(result.Region, out HTuple row1, out HTuple col1, out HTuple row2, out HTuple col2);
                if (row1.TupleLength() > 0) row.Row1 = row1.D;
                if (col1.TupleLength() > 0) row.Col1 = col1.D;
                if (row2.TupleLength() > 0) row.Row2 = row2.D;
                if (col2.TupleLength() > 0) row.Col2 = col2.D;
            }
            catch
            {
            }
        }

        private bool IsBatchResultOverflowMerged(bool success, IEnumerable<NgDefectResult> results)
        {
            if (!success) return false;
            try
            {
                if (plugin != null && plugin.LastRunResult != null && plugin.LastRunResult.DetectResult != null &&
                    plugin.LastRunResult.DetectResult.IsCandidateCountOverflow)
                    return true;
            }
            catch
            {
            }
            if (results == null) return false;
            foreach (NgDefectResult result in results)
            {
                if (result == null) continue;
                if (string.Equals(result.Polarity, "多区域合并", StringComparison.Ordinal)) return true;
                if (!string.IsNullOrEmpty(result.Source) && result.Source.IndexOf("数量超限", StringComparison.Ordinal) >= 0) return true;
                if (!string.IsNullOrEmpty(result.HitRule) && result.HitRule.IndexOf("数量超限", StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        private bool IsBatchStale(int generation)
        {
            return isClosed || generation != batchGeneration;
        }

        private void SetDetectionBusy(bool busy, int generation)
        {
            if (generation != batchGeneration) return;
            isDetectionBusy = busy;
            OnPropertyChanged(nameof(IsUiEditable));
            RefreshBatchCommandStates();
        }

        private async Task<bool> WaitWhilePausedAsync(int generation, CancellationToken token)
        {
            while (!IsBatchStale(generation) && !token.IsCancellationRequested && batchState == BatchRunState.Paused)
                await Task.Delay(50);
            return !IsBatchStale(generation) && !token.IsCancellationRequested;
        }

        private async Task<bool> WaitIntervalAsync(int generation, CancellationToken token)
        {
            double interval = BatchIntervalMs;
            if (interval <= 0) return !IsBatchStale(generation) && !token.IsCancellationRequested;
            Stopwatch watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < interval)
            {
                if (IsBatchStale(generation) || token.IsCancellationRequested) return false;
                if (batchState == BatchRunState.Paused)
                {
                    watch.Stop();
                    await Task.Delay(50);
                    if (IsBatchStale(generation) || token.IsCancellationRequested) return false;
                    watch.Start();
                    continue;
                }
                double remaining = interval - watch.ElapsedMilliseconds;
                int delay = remaining <= 50 ? (int)Math.Max(1, remaining) : 50;
                await Task.Delay(delay);
            }
            return !IsBatchStale(generation) && !token.IsCancellationRequested;
        }

        #endregion

        #region 结果记录表（双缓存）

        private void ClearBatchRecords()
        {
            ClearBatchRecordsCore();
            StatusText = "批量记录已清空。";
        }

        private void ClearBatchRecordsCore()
        {
            batchRecordsMaster.Clear();
            ObservableCollection<BatchRecordRow> next = ReferenceEquals(activeBatchRecords, batchRecordsBufferA)
                ? batchRecordsBufferB
                : batchRecordsBufferA;
            next.Clear();
            activeBatchRecords = next;
            OnPropertyChanged(nameof(ActiveBatchRecords));
            ObservableCollection<BatchRecordRow> other = ReferenceEquals(next, batchRecordsBufferA)
                ? batchRecordsBufferB
                : batchRecordsBufferA;
            other.Clear();
            OnPropertyChanged(nameof(BatchRecordSummaryText));
            RefreshBatchCommandStates();
        }

        private void AppendBatchRecord(BatchRecordRow row)
        {
            if (row == null || isClosed) return;
            batchRecordsMaster.Add(row);
            ObservableCollection<BatchRecordRow> inactive = ReferenceEquals(activeBatchRecords, batchRecordsBufferA)
                ? batchRecordsBufferB
                : batchRecordsBufferA;
            inactive.Clear();
            foreach (BatchRecordRow item in batchRecordsMaster)
                inactive.Add(item);
            activeBatchRecords = inactive;
            OnPropertyChanged(nameof(ActiveBatchRecords));
            OnPropertyChanged(nameof(BatchRecordSummaryText));
            (ClearBatchRecordsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        private BatchRecordRow CreateRecordRow(string indexText, string fullPath, bool success, long elapsedMs, string failureMessage)
        {
            string result;
            int candidateCount = 0;
            string classSummary = "-";
            string message = failureMessage ?? string.Empty;
            if (!success)
            {
                result = "失败";
            }
            else
            {
                candidateCount = Results.Count;
                classSummary = BuildClassSummary(Results);
                result = candidateCount > 0 ? "NG" : "OK";
            }
            return new BatchRecordRow
            {
                IndexText = indexText ?? "-",
                FileName = string.IsNullOrWhiteSpace(fullPath) ? string.Empty : Path.GetFileName(fullPath),
                FullPath = fullPath ?? string.Empty,
                Result = result,
                CandidateCount = candidateCount,
                ClassSummary = classSummary,
                ElapsedMs = elapsedMs,
                Message = message
            };
        }

        private static string BuildClassSummary(IEnumerable<NgDefectResult> results)
        {
            if (results == null) return "-";
            List<string> summaries = new List<string>();
            foreach (IGrouping<string, NgDefectResult> group in results
                .Where(item => item != null)
                .GroupBy(item => string.IsNullOrWhiteSpace(item.ClassName) ? "未分类" : item.ClassName))
            {
                summaries.Add(string.Format("{0}×{1}", group.Key, group.Count()));
            }
            return summaries.Count == 0 ? "-" : string.Join("，", summaries);
        }

        private string GetCurrentImageIndexText()
        {
            if (folderLoaded && !string.IsNullOrWhiteSpace(loadedImagePath))
            {
                for (int i = 0; i < batchImages.Count; i++)
                {
                    if (string.Equals(batchImages[i].FullPath, loadedImagePath, StringComparison.OrdinalIgnoreCase))
                        return (batchImages[i].Index + 1).ToString();
                }
            }
            return "-";
        }

        #endregion

        #region 单图执行与界面刷新辅助

        private void PrepareDetectionUi(bool clearLogs)
        {
            ClearUiResultReferences();
            halconView?.ClearRunResult();
            Results.Clear();
            ClassifyResults.Clear();
            FeatureRows.Clear();
            FeatureDetailRows.Clear();
            if (clearLogs) DebugLogs.Clear();
        }

        private void ApplyDetectionResultUi(bool success, long elapsedMs, bool updateStatus)
        {
            RunElapsedText = string.Format("耗时：{0} ms", elapsedMs);
            if (plugin.LastRunResult != null && plugin.LastRunResult.DetectResult != null)
            {
                halconView?.ShowRunResult(Params.ho_DetectRegion, Params.ho_MaskRoiRegion, Params.ho_ResultRegion);
                ShowPreprocessPreview(true);
                OnPropertyChanged(nameof(Params));
                OnPropertyChanged(nameof(PreprocessPreviewTitle));

                foreach (string log in plugin.LastRunResult.DetectResult.DebugLogs)
                    AddDebug(log);

                RefreshResultCollectionsFromParams();
            }
            AddDebug("Elapsed=" + RunElapsedText);
            AddDebug("检测结束：Success=" + success + "，候选数=" + Results.Count + "，外层表已同步规则分类结果。");
            if (updateStatus)
            {
                StatusText = success
                    ? string.Format("检测完成，候选缺陷数：{0}。分类特征按规则按需计算，全部特征请点按钮获取。", Results.Count)
                    : Params.m_strRunMessage;
            }
        }

        private BatchRecordRow ExecuteCurrentImageSingle(bool collectGc)
        {
            if (IsClosed) return null;
            GetRoiData();
            PrepareDetectionUi(true);
            AddDebug("开始检测。");
            AddDebug(string.Format(
                "参数：ReferenceGray={0}, UpOffset={1}, DownOffset={2}, Open={3}, Close={4}, MinArea={5}",
                Params.ReferenceGray, Params.UpGrayOffset, Params.DownGrayOffset, Params.OpenRadius, Params.CloseRadius, Params.MinCandidateArea));

            Stopwatch watch = Stopwatch.StartNew();
            bool success = plugin.ExecuteObj();
            watch.Stop();
            ApplyDetectionResultUi(success, watch.ElapsedMilliseconds, true);
            BatchRecordRow row = CreateRecordRow(
                GetCurrentImageIndexText(),
                string.IsNullOrWhiteSpace(loadedImagePath) ? CurrentImagePath : loadedImagePath,
                success,
                watch.ElapsedMilliseconds,
                success ? string.Empty : Params.m_strRunMessage);
            AppendBatchRecord(row);
            if (collectGc)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced);
            return row;
        }

        #endregion

        #region 配置热加载

        private void InitializeConfigWatcher()
        {
            if (configWatcher != null) return;
            configWatcher = new ConfigHotReloadWatcher();
            configWatcher.Changed += OnConfigWatcherChanged;
            RefreshWatcherTargets();
        }

        private void DisposeConfigWatcher()
        {
            if (configWatcher == null) return;
            try
            {
                configWatcher.Changed -= OnConfigWatcherChanged;
                configWatcher.Dispose();
            }
            catch { }
            configWatcher = null;
        }

        private void OnConfigWatcherChanged(ConfigWatchKind kind)
        {
            if (IsClosed) return;
            if (!uiDispatcher.CheckAccess())
            {
                uiDispatcher.BeginInvoke(new Action<ConfigWatchKind>(OnConfigWatcherChanged), kind);
                return;
            }
            if (IsClosed) return;
            if (kind == ConfigWatchKind.ParamsXml) pendingXmlReload = true;
            else pendingJsonReload = true;
            AddDebug("检测到配置文件变化：" + (kind == ConfigWatchKind.ParamsXml ? "主参数 XML" : "分类规则 JSON"));
            TryApplyPendingReloadsNow();
        }

        private void TryApplyPendingReloadsNow()
        {
            if (!CanApplyReloadNow()) return;
            ApplyPendingReloads();
        }

        private bool CanApplyReloadNow()
        {
            return !isClosed && !isFolderScanning && !isDetectionBusy &&
                   (batchState == BatchRunState.Idle || batchState == BatchRunState.Paused);
        }

        private void ApplyPendingReloads()
        {
            if (isClosed) return;
            Action ruleAction = pendingRuleSettingsAction;
            pendingRuleSettingsAction = null;
            if (ruleAction != null)
            {
                try { ruleAction(); }
                catch (Exception ex)
                {
                    StatusText = "分类规则应用失败：" + ex.Message;
                    AddDebug(StatusText);
                }
            }
            if (pendingXmlReload)
            {
                pendingXmlReload = false;
                ApplyXmlHotReload();
            }
            if (pendingJsonReload)
            {
                pendingJsonReload = false;
                ApplyJsonHotReload();
            }
        }

        /// <summary>分类规则窗口保存事件按安全时机应用：繁忙时挂起，不直接打断当前检测。</summary>
        private void RequestRuleSettingsApply(RuleSettingsViewModel vm)
        {
            if (vm == null) return;
            if (!CanApplyReloadNow())
            {
                pendingRuleSettingsAction = () => ApplyRuleSettingsFromWindow(vm);
                AddDebug("分类规则已保存，等待当前检测结束后应用。");
                return;
            }
            ApplyRuleSettingsFromWindow(vm);
        }

        private void ApplyRuleSettingsFromWindow(RuleSettingsViewModel vm)
        {
            if (isClosed || vm == null) return;
            Params.RuleConfigPath = vm.RuleConfigPath;
            CopyFeatureRuleConfig(vm.FeatureRuleConfig, plugin.FeatureRuleConfig);
            plugin.CopyClassifierConfigs(vm.ModelRuleConfig, vm.AiRuleConfig);
            plugin.InitObj();
            SelectedNgType = plugin.FeatureRuleConfig.NgTypes.FirstOrDefault();
            SelectedFeature = SelectedNgType == null ? null : SelectedNgType.Features.FirstOrDefault();
            StatusText = "分类规则已保存并重新加载。";
            AddDebug("分类规则保存事件触发：已执行 InitObj() 重新加载分类对象。");
            OnPropertyChanged(nameof(Params));
            OnPropertyChanged(nameof(FeatureRuleConfig));
            OnPropertyChanged(nameof(ModelClassifierConfig));
            MarkOwnConfigFilesSaved();
            RefreshWatcherTargets();
        }

        private void RefreshWatcherTargets()
        {
            if (configWatcher == null || isClosed) return;
            List<ConfigWatchTarget> targets = new List<ConfigWatchTarget>();
            string paramsXml = GetActiveParamsXmlFile();
            if (!string.IsNullOrWhiteSpace(paramsXml))
                targets.Add(new ConfigWatchTarget(paramsXml, ConfigWatchKind.ParamsXml));

            string ruleJson = ResolveRuleJsonFile();
            if (!string.IsNullOrWhiteSpace(ruleJson))
                targets.Add(new ConfigWatchTarget(ruleJson, ConfigWatchKind.ClassifierJson));
            if (plugin != null && plugin.FeatureRuleConfig != null)
            {
                string modelJson = ResolveJsonFile(plugin.FeatureRuleConfig.ModelClassifierConfigPath);
                if (!string.IsNullOrWhiteSpace(modelJson))
                    targets.Add(new ConfigWatchTarget(modelJson, ConfigWatchKind.ClassifierJson));
                string aiJson = ResolveJsonFile(plugin.FeatureRuleConfig.AiClassifierConfigPath);
                if (!string.IsNullOrWhiteSpace(aiJson))
                    targets.Add(new ConfigWatchTarget(aiJson, ConfigWatchKind.ClassifierJson));
            }
            configWatcher.UpdateTargets(targets);
        }

        private void MarkOwnConfigFilesSaved()
        {
            if (configWatcher == null) return;
            try
            {
                configWatcher.MarkSaved(GetActiveParamsXmlFile());
                configWatcher.MarkSaved(ResolveRuleJsonFile());
                if (plugin != null && plugin.FeatureRuleConfig != null)
                {
                    configWatcher.MarkSaved(ResolveJsonFile(plugin.FeatureRuleConfig.ModelClassifierConfigPath));
                    configWatcher.MarkSaved(ResolveJsonFile(plugin.FeatureRuleConfig.AiClassifierConfigPath));
                }
            }
            catch { }
        }

        private string GetActiveParamsXmlFile()
        {
            string basePath = Params == null ? string.Empty : Params.filePath;
            if (string.IsNullOrWhiteSpace(basePath) && plugin != null && plugin.moduleInfo != null)
                basePath = plugin.moduleInfo.filePath;
            if (string.IsNullOrWhiteSpace(basePath)) return string.Empty;
            string resolved = DefaultConfigPathService.ResolvePath(basePath);
            return DefaultConfigPathService.ResolveParamsXmlFile(resolved);
        }

        private string ResolveRuleJsonFile()
        {
            string rulePath = plugin != null && plugin.FeatureRuleConfig != null
                ? plugin.FeatureRuleConfig.ConfigPath
                : string.Empty;
            if (string.IsNullOrWhiteSpace(rulePath) && Params != null)
                rulePath = Params.RuleConfigPath;
            return ResolveJsonFile(rulePath);
        }

        private static string ResolveJsonFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            string resolved = DefaultConfigPathService.ResolvePath(path.Trim());
            if (string.IsNullOrWhiteSpace(resolved)) return string.Empty;
            return resolved.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? resolved : resolved + ".json";
        }

        private static bool WaitForStableFile(string filePath, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                error = "文件路径为空";
                return false;
            }
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (File.Exists(filePath))
                {
                    try
                    {
                        using (FileStream stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            if (stream.Length > 0) return true;
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException ex) { error = ex.Message; return false; }
                }
                Thread.Sleep(120);
            }
            error = File.Exists(filePath) ? "文件内容为空或无法读取" : "文件不存在";
            return false;
        }

        private static bool TryLoadJsonWithRetry<T>(string filePath, out T parsed, out string error) where T : class
        {
            parsed = null;
            error = string.Empty;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (File.Exists(filePath))
                {
                    T value = Frame_Core.JsonSerialization.JsonFileToObject<T>(filePath);
                    if (value != null)
                    {
                        parsed = value;
                        return true;
                    }
                    error = "JSON 解析失败：" + filePath;
                }
                else
                {
                    error = "文件不存在：" + filePath;
                }
                Thread.Sleep(120);
            }
            parsed = null;
            return false;
        }

        private void ApplyXmlHotReload()
        {
            if (isClosed) return;
            string xmlFile = GetActiveParamsXmlFile();
            string error;
            if (!WaitForStableFile(xmlFile, out error))
            {
                StatusText = "主参数热加载跳过：" + error;
                AddDebug(StatusText);
                return;
            }
            ParamsDefectCoat loaded = null;
            bool loadedOk = false;
            for (int attempt = 0; attempt < 3 && !isClosed; attempt++)
            {
                if (BatchDefectCoatObj.TryLoadParamsFile(xmlFile, out loaded, out error))
                {
                    loadedOk = true;
                    break;
                }
                Thread.Sleep(120);
            }
            if (!loadedOk)
            {
                StatusText = "主参数热加载失败，保留当前参数：" + error;
                AddDebug(StatusText);
                return;
            }
            try
            {
                ApplyLoadedParams(loaded, null, false, true);
                StatusText = "主参数配置已热加载：" + xmlFile;
                AddDebug(StatusText);
            }
            catch (Exception ex)
            {
                StatusText = "主参数热加载应用失败，保留当前参数：" + ex.Message;
                AddDebug(StatusText);
            }
        }

        private void ApplyJsonHotReload()
        {
            if (isClosed) return;
            string ruleFile = ResolveRuleJsonFile();
            string error;
            if (!WaitForStableFile(ruleFile, out error))
            {
                StatusText = "分类规则热加载跳过：" + error;
                AddDebug(StatusText);
                return;
            }
            FeatureRuleClassifierConfig parsedRule;
            if (!TryLoadJsonWithRetry(ruleFile, out parsedRule, out error))
            {
                StatusText = "分类规则热加载失败，保留当前配置：" + error;
                AddDebug(StatusText);
                return;
            }

            string modelFile = !string.IsNullOrWhiteSpace(parsedRule.ModelClassifierConfigPath)
                ? ResolveJsonFile(parsedRule.ModelClassifierConfigPath)
                : ResolveJsonFile(plugin.FeatureRuleConfig.ModelClassifierConfigPath);
            string aiFile = !string.IsNullOrWhiteSpace(parsedRule.AiClassifierConfigPath)
                ? ResolveJsonFile(parsedRule.AiClassifierConfigPath)
                : ResolveJsonFile(plugin.FeatureRuleConfig.AiClassifierConfigPath);
            if (File.Exists(modelFile))
            {
                ModelClassifierConfig modelCheck;
                if (!TryLoadJsonWithRetry(modelFile, out modelCheck, out error))
                {
                    StatusText = "分类规则热加载失败，保留当前配置：" + error;
                    AddDebug(StatusText);
                    return;
                }
            }
            if (File.Exists(aiFile))
            {
                AiClassifierConfig aiCheck;
                if (!TryLoadJsonWithRetry(aiFile, out aiCheck, out error))
                {
                    StatusText = "分类规则热加载失败，保留当前配置：" + error;
                    AddDebug(StatusText);
                    return;
                }
            }

            try
            {
                plugin.InitObj();
                SelectedNgType = FeatureRuleConfig.NgTypes.FirstOrDefault();
                SelectedFeature = SelectedNgType == null ? null : SelectedNgType.Features.FirstOrDefault();
                OnPropertyChanged(nameof(Params));
                OnPropertyChanged(nameof(FeatureRuleConfig));
                OnPropertyChanged(nameof(ModelClassifierConfig));
                StatusText = "分类规则配置已热加载：" + ruleFile;
                AddDebug(StatusText);
                RefreshWatcherTargets();
            }
            catch (Exception ex)
            {
                StatusText = "分类规则热加载应用失败，保留当前配置：" + ex.Message;
                AddDebug(StatusText);
            }
        }

        private void ApplyLoadedParams(ParamsDefectCoat loaded, string paramsBasePath, bool updateParamsFilePath, bool fromHotReload)
        {
            ClearResults();
            CopyLoadedParams(loaded);
            if (updateParamsFilePath)
                Params.filePath = DefaultConfigPathService.NormalizeParamsBasePath(paramsBasePath);
            plugin.InitObj();
            SelectedNgType = FeatureRuleConfig.NgTypes.FirstOrDefault();
            SelectedFeature = SelectedNgType == null ? null : SelectedNgType.Features.FirstOrDefault();
            RebuildUiAdaptersFromParams();
            if (Params.ho_Image != null)
            {
                halconView?.RefreshFromParams(Params, true);
                regionPreview?.ShowImage(Params.ho_Image, true);
                smallPreview?.ShowImage(Params.ho_Image, true);
                preprocessPreview?.ShowImage(Params.ho_Image, true);
            }
            else
            {
                halconView?.ClearImage();
                regionPreview?.Clear();
                smallPreview?.Clear();
                preprocessPreview?.Clear();
            }
            SyncRectangle1FieldsFromEditRoi();
            SyncViewFromEditRoi();
            OnPropertyChanged(nameof(Params));
            OnPropertyChanged(nameof(EnableMaskRoi));
            OnPropertyChanged(nameof(PartitionDirection));
            OnPropertyChanged(nameof(PartitionTotalLengthText));
            OnPropertyChanged(nameof(PartitionFixedWidthText));
            OnPropertyChanged(nameof(FeatureRuleConfig));
            OnPropertyChanged(nameof(ModelClassifierConfig));
            RefreshWatcherTargets();
        }

        #endregion
    }
}
