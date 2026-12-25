using HalconDotNet;
using Plugin.FastDefectCoat.Services;
using System;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;

namespace Plugin.FastDefectCoat.ViewModels
{
    /// <summary>
    /// 人工审核分拣 Tab：设置原图归档根目录，并把当前原图复制到“误判/”“漏判/”或“错判/”子目录。
    /// 只做文件归档，不修改检测结果与参数。
    /// </summary>
    public sealed partial class FastDefectCoatViewModel
    {
        private const string SortingSaveFailedMessage = "保存路径写入失败，请检查插件配置目录权限。";
        private string sortingRootPath = string.Empty;
        private string sortingStatusText = "尚未归档。";
        private bool sortingLastSaveOk = true;
        private bool sortingSettingsDirty;
        private DispatcherTimer sortingSaveTimer;

        /// <summary>选择分拣保存根目录命令。</summary>
        public ICommand SelectSortingRootPathCommand { get; private set; }
        /// <summary>标记误判并归档当前原图命令。</summary>
        public ICommand MarkMisjudgeCommand { get; private set; }
        /// <summary>标记漏判并归档当前原图命令。</summary>
        public ICommand MarkMissedCommand { get; private set; }
        /// <summary>标记错判（缺陷位置不对或分数虚高/虚低）并归档当前原图命令。</summary>
        public ICommand MarkWrongJudgeCommand { get; private set; }

        /// <summary>分拣归档保存根目录，修改后立即持久化到插件配置目录。</summary>
        public string SortingRootPath
        {
            get { return sortingRootPath; }
            set
            {
                string normalized = NormalizeSortingRootPath(value);
                if (string.Equals(sortingRootPath, normalized, StringComparison.Ordinal))
                {
                    // 旧值与新值相同也调度保存，覆盖上次写入失败后用户重试同路径的场景
                    ScheduleSortingSettingsSave();
                    return;
                }
                if (!SetProperty(ref sortingRootPath, normalized)) return;
                ScheduleSortingSettingsSave();
                RefreshSortingCommandStates();
            }
        }

        private void ScheduleSortingSettingsSave()
        {
            sortingSettingsDirty = true;
            if (sortingSaveTimer == null)
            {
                TrySaveSortingRootPath();
                return;
            }
            sortingSaveTimer.Stop();
            sortingSaveTimer.Start();
        }

        private void FlushSortingSettingsSave()
        {
            if (sortingSaveTimer != null) sortingSaveTimer.Stop();
            if (sortingSettingsDirty) TrySaveSortingRootPath();
        }

        /// <summary>最近一次分拣归档结果提示。</summary>
        public string SortingStatusText
        {
            get { return sortingStatusText; }
            private set
            {
                SetProperty(ref sortingStatusText, value ?? string.Empty);
            }
        }

        /// <summary>界面展示的当前可归档原图路径；路径不可用时给出提示。</summary>
        public string SortingSourceText
        {
            get
            {
                string path = ResolveCurrentArchiveSourcePath();
                return string.IsNullOrWhiteSpace(path) ? "未找到当前原图文件（请先加载图像或文件夹）" : path;
            }
        }

        /// <summary>分拣页可见就绪提示，说明当前按钮可用性或缺失条件。</summary>
        public string SortingHintText
        {
            get
            {
                if (!IsResultTabEnabled) return "检测或批量执行进行中，完成后再进行人工分拣。";
                if (string.IsNullOrWhiteSpace(sortingRootPath)) return "请先设置保存根目录，再点击“误判”“漏判”或“错判”归档当前原图。";
                if (!SortingArchiveService.IsValidRootPath(sortingRootPath))
                    return "保存根目录必须为完整绝对路径（如 D:\\样本），且不能包含非法字符。";
                string source = ResolveCurrentArchiveSourcePath();
                if (string.IsNullOrWhiteSpace(source)) return "当前没有可归档的原图文件，请先加载图像或文件夹。";
                if (!sortingLastSaveOk)
                    return "保存路径写入失败，当前仍可归档，但重启后可能丢失该路径配置。";
                return "就绪：点击“误判”“漏判”或“错判”会把当前原图复制到对应子目录，不修改检测结果。";
            }
        }

        /// <summary>在主构造函数末尾初始化分拣命令并读取持久化保存路径。</summary>
        internal void InitializeSortingFeature()
        {
            string loadedPath;
            SortingSettingsService.Load(out loadedPath);
            sortingRootPath = NormalizeSortingRootPath(loadedPath);
            sortingSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            sortingSaveTimer.Tick += OnSortingSaveTimerTick;
            SelectSortingRootPathCommand = new RelayCommand(SelectSortingRootPath, () => IsResultTabEnabled);
            MarkMisjudgeCommand = new RelayCommand(
                () => ArchiveCurrentImage(SortingArchiveService.MisjudgeFolderName),
                CanArchiveCurrentImage);
            MarkMissedCommand = new RelayCommand(
                () => ArchiveCurrentImage(SortingArchiveService.MissedFolderName),
                CanArchiveCurrentImage);
            MarkWrongJudgeCommand = new RelayCommand(
                () => ArchiveCurrentImage(SortingArchiveService.WrongJudgeFolderName),
                CanArchiveCurrentImage);
            RefreshSortingCommandStates();
        }

        private void OnSortingSaveTimerTick(object sender, EventArgs e)
        {
            if (sortingSaveTimer != null) sortingSaveTimer.Stop();
            if (sortingSettingsDirty) TrySaveSortingRootPath();
        }

        private void TrySaveSortingRootPath()
        {
            sortingLastSaveOk = SortingSettingsService.Save(sortingRootPath);
            if (sortingLastSaveOk)
            {
                sortingSettingsDirty = false;
                if (string.Equals(sortingStatusText, SortingSaveFailedMessage, StringComparison.Ordinal))
                    SortingStatusText = "尚未归档。";
            }
            else
            {
                // 保留 dirty，页面关闭 Flush 时自动重试
                sortingSettingsDirty = true;
                SortingStatusText = SortingSaveFailedMessage;
            }
            RefreshSortingCommandStates();
        }

        private bool CanArchiveCurrentImage()
        {
            if (!IsResultTabEnabled || !SortingArchiveService.IsValidRootPath(sortingRootPath)) return false;
            return !string.IsNullOrWhiteSpace(ResolveCurrentArchiveSourcePath());
        }

        /// <summary>重新绑定插件对象时清理提示并刷新分拣按钮状态，保存路径设置保留。</summary>
        internal void ResetSortingForRebind()
        {
            SortingStatusText = sortingLastSaveOk ? "尚未归档。" : SortingSaveFailedMessage;
            RefreshSortingCommandStates();
        }

        /// <summary>页面关闭清理命令引用，并刷写尚未落盘的分拣路径。</summary>
        internal void ClearSortingCommands()
        {
            FlushSortingSettingsSave();
            if (sortingSaveTimer != null)
            {
                sortingSaveTimer.Stop();
                sortingSaveTimer.Tick -= OnSortingSaveTimerTick;
                sortingSaveTimer = null;
            }
            SelectSortingRootPathCommand = null;
            MarkMisjudgeCommand = null;
            MarkMissedCommand = null;
            MarkWrongJudgeCommand = null;
        }

        /// <summary>刷新分拣相关命令可用状态与提示文本。</summary>
        internal void RefreshSortingCommandStates()
        {
            (SelectSortingRootPathCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkMisjudgeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkMissedCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MarkWrongJudgeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(SortingSourceText));
            OnPropertyChanged(nameof(SortingHintText));
        }

        /// <summary>宿主外部替换输入图像后清空本地原图路径，避免把旧文件误归档。</summary>
        internal void InvalidateImagePathForExternalExecution()
        {
            loadedImageObject = null;
            loadedImagePath = null;
            if (!string.Equals(CurrentImagePath, "--", StringComparison.Ordinal))
                CurrentImagePath = "--";
            else
                RefreshSortingCommandStates();
        }

        /// <summary>判断当前 Params.ho_Image 是否仍是本页面从文件加载的那张图像。</summary>
        internal bool IsLoadedImageStillCurrent()
        {
            if (loadedImageObject == null || string.IsNullOrWhiteSpace(loadedImagePath)) return false;
            HObject current = Params == null ? null : Params.ho_Image;
            return current != null && current.IsInitialized() && ReferenceEquals(current, loadedImageObject);
        }

        /// <summary>当前图像变化时重置上次归档提示并刷新分拣状态。</summary>
        internal void OnSortingCurrentImageChanged()
        {
            if (!sortingLastSaveOk)
                SortingStatusText = SortingSaveFailedMessage;
            else if (!string.Equals(sortingStatusText, "尚未归档。", StringComparison.Ordinal))
                SortingStatusText = "尚未归档。";
            RefreshSortingCommandStates();
        }

        private void SelectSortingRootPath()
        {
            if (!IsResultTabEnabled) return;
            string initial = string.IsNullOrWhiteSpace(sortingRootPath) ? null : sortingRootPath;
            string folder = ModernFolderPicker.PickFolder("选择分拣归档根目录", initial);
            if (string.IsNullOrWhiteSpace(folder)) return;
            SortingRootPath = folder;
            FlushSortingSettingsSave();
            if (sortingLastSaveOk)
                SetSortingStatus("保存路径已设置：" + folder);
            else
                SetSortingStatus(SortingSaveFailedMessage);
        }

        private void ArchiveCurrentImage(string category)
        {
            if (!IsResultTabEnabled) return;
            if (string.IsNullOrWhiteSpace(sortingRootPath))
            {
                SetSortingStatus("归档失败：请先设置保存根目录。");
                return;
            }
            if (!IsLoadedImageStillCurrent())
            {
                InvalidateImagePathForExternalExecution();
                SetSortingStatus("归档失败：当前原图已被替换或不可用，请重新加载图像。");
                return;
            }
            string source = ResolveCurrentArchiveSourcePath();
            if (string.IsNullOrWhiteSpace(source))
            {
                SetSortingStatus("归档失败：未找到当前原图文件，请先加载图像或文件夹。");
                return;
            }
            SortingArchiveResult result = SortingArchiveService.Archive(source, sortingRootPath, category);
            if (result.Success)
            {
                string message = string.Equals(result.Message, "已归档", StringComparison.Ordinal)
                    ? "已归档[" + category + "]：" + result.DestinationPath
                    : result.Message + " " + result.DestinationPath;
                SetSortingStatus(message);
            }
            else
            {
                SetSortingStatus(result.Message);
            }
            RefreshSortingCommandStates();
        }

        private void SetSortingStatus(string message)
        {
            SortingStatusText = message;
            StatusText = message;
            AddDebug(message);
        }

        private string ResolveCurrentArchiveSourcePath()
        {
            if (!IsLoadedImageStillCurrent()) return string.Empty;
            string path = CurrentImagePath;
            return IsUsableImagePath(path) ? path : string.Empty;
        }

        private static bool IsUsableImagePath(string path)
        {
            return !string.IsNullOrWhiteSpace(path)
                && !string.Equals(path, "--", StringComparison.Ordinal)
                && File.Exists(path);
        }

        private static string NormalizeSortingRootPath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            return value.Trim().Trim('"').Trim();
        }
    }
}
