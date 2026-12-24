using Microsoft.Win32;
using Plugin.FastDefectCoat.Core.Rules;
using Plugin.FastDefectCoat.Services;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows.Input;

namespace Plugin.FastDefectCoat.ViewModels
{
    /// <summary>
    /// FastDefectCoat 独立分类规则编辑视图模型。
    /// 只编辑 FastRuleConfig（NG 类别、特征范围、数量限制），保存后通过 Saved 事件通知主界面。
    /// </summary>
    public sealed class FastRuleSettingsViewModel : BindableBase
    {
        private readonly string defaultRuleConfigPath;
        private FastNgTypeRule selectedNgType;
        private FastFeatureRule selectedFeature;
        private string ruleConfigPath;
        private string saveStatusText = "尚未保存";

        public FastRuleSettingsViewModel(FastRuleConfig sourceConfig, string rulePath, string defaultRuleConfigPath)
        {
            this.defaultRuleConfigPath = defaultRuleConfigPath;
            RuleConfig = FastRuleConfig.CreateCopy(sourceConfig ?? new FastRuleConfig());
            FeatureTypes = new ObservableCollection<FastFeatureOption>(FastFeatureCatalog.All);
            RuleConfigPath = string.IsNullOrWhiteSpace(rulePath)
                ? (defaultRuleConfigPath ?? DefaultConfigPathService.GetDefaultFeatureRulePath())
                : rulePath;

            AddNgTypeCommand = new RelayCommand(AddNgType);
            DeleteNgTypeCommand = new RelayCommand(DeleteNgType, () => SelectedNgType != null);
            MoveNgUpCommand = new RelayCommand(() => MoveNgType(-1), () => SelectedNgType != null);
            MoveNgDownCommand = new RelayCommand(() => MoveNgType(1), () => SelectedNgType != null);
            AddFeatureCommand = new RelayCommand(AddFeature, () => SelectedNgType != null);
            DeleteFeatureCommand = new RelayCommand(DeleteFeature, () => SelectedFeature != null);
            SelectPathCommand = new RelayCommand(SelectPath);
            SaveCommand = new RelayCommand(SaveToCurrentPath);

            SelectedNgType = RuleConfig.NgTypes.FirstOrDefault();
            SelectedFeature = SelectedNgType == null ? null : SelectedNgType.Features.FirstOrDefault();
            if (RuleConfig.UsesScoreFeature())
                saveStatusText = "提示：规则使用了 score 特征，评分口径已更新（尺寸相关综合明显度、近比例软饱和映射、默认判定0.075），请按新口径重标定旧阈值";
            if (RuleConfig.UsesLegacySourceFeature())
                saveStatusText += (saveStatusText.Length > 0 ? "；" : "") + "规则使用了 region_source/weak_spot 诊断来源，统一尺度空间检测后其语义已改为主导证据诊断，请复核旧规则";
        }

        /// <summary>窗口正在编辑的规则配置副本。</summary>
        public FastRuleConfig RuleConfig { get; }

        /// <summary>特征类型下拉框数据源。</summary>
        public ObservableCollection<FastFeatureOption> FeatureTypes { get; }

        /// <summary>规则保存成功后触发，主界面据此重新加载规则。</summary>
        public event EventHandler Saved;

        public string SaveStatusText
        {
            get => saveStatusText;
            set => SetProperty(ref saveStatusText, value);
        }

        public string RuleConfigPath
        {
            get => ruleConfigPath;
            set
            {
                if (SetProperty(ref ruleConfigPath, value))
                    RuleConfig.ConfigPath = value;
            }
        }

        public FastNgTypeRule SelectedNgType
        {
            get => selectedNgType;
            set
            {
                if (SetProperty(ref selectedNgType, value))
                {
                    SelectedFeature = selectedNgType == null ? null : selectedNgType.Features.FirstOrDefault();
                    RaiseRuleCommands();
                }
            }
        }

        public FastFeatureRule SelectedFeature
        {
            get => selectedFeature;
            set
            {
                if (SetProperty(ref selectedFeature, value))
                    RaiseRuleCommands();
            }
        }

        public ICommand AddNgTypeCommand { get; }
        public ICommand DeleteNgTypeCommand { get; }
        public ICommand MoveNgUpCommand { get; }
        public ICommand MoveNgDownCommand { get; }
        public ICommand AddFeatureCommand { get; }
        public ICommand DeleteFeatureCommand { get; }
        public ICommand SelectPathCommand { get; }
        public ICommand SaveCommand { get; }

        private void AddNgType()
        {
            FastNgTypeRule rule = new FastNgTypeRule { Name = "新类别" };
            RuleConfig.NgTypes.Add(rule);
            SelectedNgType = rule;
            UpdateSaveStatus("已新增 NG 类型，点击保存写入规则");
        }

        private void DeleteNgType()
        {
            if (SelectedNgType == null) return;
            RuleConfig.NgTypes.Remove(SelectedNgType);
            SelectedNgType = RuleConfig.NgTypes.FirstOrDefault();
            UpdateSaveStatus("已删除 NG 类型，点击保存写入规则");
        }

        private void MoveNgType(int direction)
        {
            if (SelectedNgType == null) return;
            int oldIndex = RuleConfig.NgTypes.IndexOf(SelectedNgType);
            int newIndex = oldIndex + direction;
            if (oldIndex < 0 || newIndex < 0 || newIndex >= RuleConfig.NgTypes.Count) return;
            RuleConfig.NgTypes.Move(oldIndex, newIndex);
            UpdateSaveStatus("已调整 NG 优先级，点击保存写入规则");
        }

        private void AddFeature()
        {
            if (SelectedNgType == null) return;
            FastFeatureRule rule = new FastFeatureRule { FeatureKey = FastFeatureCatalog.Length, MinValue = 0, MaxValue = 999999999 };
            SelectedNgType.Features.Add(rule);
            SelectedFeature = rule;
            UpdateSaveStatus("已新增特征条件，点击保存写入规则");
        }

        private void DeleteFeature()
        {
            if (SelectedNgType == null || SelectedFeature == null) return;
            SelectedNgType.Features.Remove(SelectedFeature);
            SelectedFeature = SelectedNgType.Features.FirstOrDefault();
            UpdateSaveStatus("已删除特征条件，点击保存写入规则");
        }

        private void SelectPath()
        {
            string currentPath = string.IsNullOrWhiteSpace(RuleConfigPath)
                ? (defaultRuleConfigPath ?? DefaultConfigPathService.GetDefaultFeatureRulePath())
                : RuleConfigPath;
            SaveFileDialog dialog = new SaveFileDialog
            {
                Filter = "分类规则参数|*.json",
                FileName = Path.GetFileName(currentPath),
                InitialDirectory = Path.GetDirectoryName(Path.IsPathRooted(currentPath) ? currentPath : DefaultConfigPathService.ResolvePath(currentPath)),
                Title = "选择分类规则保存路径"
            };
            if (dialog.ShowDialog() != true) return;
            RuleConfigPath = dialog.FileName;
            UpdateSaveStatus("规则路径已设置，点击保存写入规则");
        }

        private void SaveToCurrentPath()
        {
            if (string.IsNullOrWhiteSpace(RuleConfigPath))
                RuleConfigPath = defaultRuleConfigPath ?? DefaultConfigPathService.GetDefaultFeatureRulePath();

            bool saved = RuleConfig.Save(RuleConfigPath);
            if (!saved)
            {
                UpdateSaveStatus("规则保存失败");
                return;
            }
            UpdateSaveStatus("规则保存成功");
            Saved?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateSaveStatus(string text)
        {
            SaveStatusText = text;
        }

        private void RaiseRuleCommands()
        {
            (DeleteNgTypeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MoveNgUpCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (MoveNgDownCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (AddFeatureCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (DeleteFeatureCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }
}
