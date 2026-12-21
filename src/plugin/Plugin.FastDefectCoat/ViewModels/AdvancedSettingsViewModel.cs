using Plugin.FastDefectCoat.Core.Detection;
using Plugin.FastDefectCoat.Services;
using System;
using System.Windows.Input;

namespace Plugin.FastDefectCoat.ViewModels
{
    /// <summary>高级参数保存请求事件参数：由主界面负责写入插件参数文件并回填结果。</summary>
    public sealed class AdvancedSettingsSaveRequestedEventArgs : EventArgs
    {
        public AdvancedSettingsSaveRequestedEventArgs(AdvancedDetectionParams values)
        {
            Values = values;
        }

        /// <summary>待保存的高级参数快照。</summary>
        public AdvancedDetectionParams Values { get; }
        /// <summary>保存是否成功。</summary>
        public bool Success { get; set; }
        /// <summary>保存失败原因。</summary>
        public string ErrorMessage { get; set; } = "";
    }

    /// <summary>
    /// 高级检测参数设置视图模型：参数修改即时通过 ValuesChanged 通知主界面生效，
    /// 保存按钮通过 SaveRequested 由主界面写入插件参数文件，并跟踪未保存状态。
    /// </summary>
    public sealed class AdvancedSettingsViewModel : BindableBase
    {
        private readonly AdvancedDetectionParams values;
        private AdvancedDetectionParams savedBaseline;
        private bool suppressStatus;
        private string saveStatusText = "修改任意参数会立即生效；点击“保存”写入插件参数文件。";
        private string okImagePath = "";
        private string ngImagePath = "";
        private string ngAnnotationImagePath = "";
        private string calibrationStatusText = "标定状态：尚未开始";

        public AdvancedSettingsViewModel(AdvancedDetectionParams source)
        {
            values = AdvancedDetectionParams.From(source);
            savedBaseline = values.Clone();
            values.Changed += OnValuesChanged;
            SaveCommand = new RelayCommand(() => Save());
            ResetCommand = new RelayCommand(ResetToDefaults);
            SelectOkImagePathCommand = new RelayCommand(() =>
                SelectCalibrationFolder("选择 OK 图文件夹", okImagePath, path => OkImagePath = path));
            SelectNgImagePathCommand = new RelayCommand(() =>
                SelectCalibrationFolder("选择 NG 图文件夹", ngImagePath, path => NgImagePath = path));
            SelectNgAnnotationPathCommand = new RelayCommand(() =>
                SelectCalibrationFolder("选择 NG 标注图文件夹", ngAnnotationImagePath, path => NgAnnotationImagePath = path));
            CalibrateCommand = new RelayCommand(Calibrate, CanCalibrate);
        }

        /// <summary>窗口正在编辑的高级参数副本。</summary>
        public AdvancedDetectionParams Values => values;

        /// <summary>相对上次保存是否存在未保存修改。</summary>
        public bool HasUnsavedChanges => !values.ValueEquals(savedBaseline);

        public string SaveStatusText
        {
            get => saveStatusText;
            private set => SetProperty(ref saveStatusText, value);
        }

        /// <summary>任意参数变化后触发，主界面据此立即应用到当前参数并刷新三维统计图。</summary>
        public event EventHandler ValuesChanged;

        /// <summary>点击保存时触发，主界面写插件参数文件并回填 Success/ErrorMessage。</summary>
        public event EventHandler<AdvancedSettingsSaveRequestedEventArgs> SaveRequested;

        /// <summary>放弃未保存修改并还原为上次保存参数后触发。</summary>
        public event EventHandler ChangesDiscarded;

        /// <summary>OK 图文件夹路径（仅本次窗口会话使用，不写入参数文件）。</summary>
        public string OkImagePath
        {
            get => okImagePath;
            set
            {
                if (SetProperty(ref okImagePath, value))
                    RaiseCalibrateCanExecuteChanged();
            }
        }

        /// <summary>NG 图文件夹路径（仅本次窗口会话使用，不写入参数文件）。</summary>
        public string NgImagePath
        {
            get => ngImagePath;
            set
            {
                if (SetProperty(ref ngImagePath, value))
                    RaiseCalibrateCanExecuteChanged();
            }
        }

        /// <summary>NG 标注图文件夹路径（仅本次窗口会话使用，不写入参数文件）。</summary>
        public string NgAnnotationImagePath
        {
            get => ngAnnotationImagePath;
            set
            {
                if (SetProperty(ref ngAnnotationImagePath, value))
                    RaiseCalibrateCanExecuteChanged();
            }
        }

        /// <summary>标定状态提示文本（逻辑待实现）。</summary>
        public string CalibrationStatusText
        {
            get => calibrationStatusText;
            private set => SetProperty(ref calibrationStatusText, value);
        }

        public ICommand SaveCommand { get; }
        public ICommand ResetCommand { get; }
        public ICommand SelectOkImagePathCommand { get; }
        public ICommand SelectNgImagePathCommand { get; }
        public ICommand SelectNgAnnotationPathCommand { get; }
        public ICommand CalibrateCommand { get; }

        /// <summary>归一化并保存到插件参数文件；成功返回 true 并清除未保存标记。</summary>
        public bool Save()
        {
            bool oldSuppress = suppressStatus;
            suppressStatus = true;
            values.Normalize();
            suppressStatus = oldSuppress;
            OnPropertyChanged(nameof(Values));
            AdvancedSettingsSaveRequestedEventArgs args = new AdvancedSettingsSaveRequestedEventArgs(values.Clone());
            SaveRequested?.Invoke(this, args);
            if (args.Success)
            {
                MarkSaved();
                return true;
            }
            SaveStatusText = string.IsNullOrEmpty(args.ErrorMessage) ? "保存失败。" : "保存失败：" + args.ErrorMessage;
            return false;
        }

        /// <summary>放弃未保存修改并恢复为上次保存的参数；主界面会同步回滚运行参数和三维统计图。</summary>
        public void DiscardUnsavedChanges()
        {
            if (!HasUnsavedChanges)
            {
                SaveStatusText = "当前无未保存修改。";
                return;
            }
            bool oldSuppress = suppressStatus;
            suppressStatus = true;
            values.CopyFrom(savedBaseline);
            suppressStatus = oldSuppress;
            OnPropertyChanged(nameof(Values));
            OnPropertyChanged(nameof(HasUnsavedChanges));
            SaveStatusText = "已还原为上次保存的参数。";
            ChangesDiscarded?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>主界面已将当前参数写入参数文件时调用，刷新已保存基线。</summary>
        public void MarkSaved()
        {
            savedBaseline = values.Clone();
            OnPropertyChanged(nameof(HasUnsavedChanges));
            SaveStatusText = "已保存到插件参数文件。";
        }

        private void ResetToDefaults()
        {
            values.CopyFrom(AdvancedDetectionParams.CreateDefault());
            OnPropertyChanged(nameof(Values));
        }

        private void SelectCalibrationFolder(string title, string current, Action<string> apply)
        {
            string initial = string.IsNullOrWhiteSpace(current) ? null : current;
            string selected = ModernFolderPicker.PickFolder(title, initial);
            if (string.IsNullOrWhiteSpace(selected)) return;
            apply(selected);
            CalibrationStatusText = "标定状态：已选择标定图路径，尚未开始";
        }

        private void Calibrate()
        {
            // 标定逻辑后续实现
        }

        /// <summary>三个标定图路径均非空时才允许开始标定。</summary>
        private bool CanCalibrate()
        {
            return !string.IsNullOrWhiteSpace(okImagePath)
                && !string.IsNullOrWhiteSpace(ngImagePath)
                && !string.IsNullOrWhiteSpace(ngAnnotationImagePath);
        }

        private void RaiseCalibrateCanExecuteChanged()
        {
            (CalibrateCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        private void OnValuesChanged(object sender, EventArgs e)
        {
            OnPropertyChanged(nameof(HasUnsavedChanges));
            if (!suppressStatus) SaveStatusText = "参数已修改并立即生效，尚未保存到参数文件。";
            ValuesChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
