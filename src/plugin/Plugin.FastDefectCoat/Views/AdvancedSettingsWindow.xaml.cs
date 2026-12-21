using Plugin.FastDefectCoat.ViewModels;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace Plugin.FastDefectCoat.Views
{
    /// <summary>
    /// FastDefectCoat 高级检测参数设置窗口。
    /// 参数修改即时生效；关闭时如存在未保存修改则提示保存到插件参数文件。
    /// </summary>
    public partial class AdvancedSettingsWindow : Window
    {
        public AdvancedSettingsWindow()
        {
            // 令牌字典必须挂在窗口自身：本应用没有 WPF Application 对象，缺这一步 DynamicResource 会静默回退。
            Frame_UI.Wpf.ThemeScope.Ensure(this);
            InitializeComponent();
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            Keyboard.ClearFocus();
            ((AdvancedSettingsViewModel)DataContext)?.SaveCommand.Execute(null);
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            Keyboard.ClearFocus();
            AdvancedSettingsViewModel vm = DataContext as AdvancedSettingsViewModel;
            if (vm != null && vm.HasUnsavedChanges)
            {
                MessageBoxResult result = MessageBox.Show(this,
                    "高级参数已修改但尚未保存到插件参数文件。\n\n是：保存到参数文件并关闭\n否：放弃修改并还原为上次保存的参数\n取消：返回继续编辑",
                    "高级参数未保存",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);
                if (result == MessageBoxResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }
                if (result == MessageBoxResult.Yes)
                {
                    if (!vm.Save())
                    {
                        e.Cancel = true;
                        return;
                    }
                }
                else
                {
                    vm.DiscardUnsavedChanges();
                }
            }
            base.OnClosing(e);
        }
    }
}
