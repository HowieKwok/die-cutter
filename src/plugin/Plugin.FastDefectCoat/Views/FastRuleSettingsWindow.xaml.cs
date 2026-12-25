using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Plugin.FastDefectCoat.Views
{
    /// <summary>
    /// FastDefectCoat 独立分类规则设置窗口。
    /// </summary>
    public partial class FastRuleSettingsWindow : Window
    {
        public FastRuleSettingsWindow()
        {
            // 令牌字典必须挂在窗口自身：本应用没有 WPF Application 对象，缺这一步 DynamicResource 会静默回退。
            Frame_UI.Wpf.ThemeScope.Ensure(this);
            InitializeComponent();
            Loaded += (s, e) => EndAllDataGridEdits();
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            Keyboard.ClearFocus();
            EndAllDataGridEdits();
            (DataContext as ViewModels.FastRuleSettingsViewModel)?.SaveCommand.Execute(null);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            Keyboard.ClearFocus();
            EndAllDataGridEdits();
            base.OnClosing(e);
        }

        private void EndAllDataGridEdits()
        {
            foreach (DataGrid grid in FindVisualChildren<DataGrid>(this))
            {
                try
                {
                    grid.CommitEdit(DataGridEditingUnit.Cell, true);
                    grid.CommitEdit(DataGridEditingUnit.Row, true);
                }
                catch
                {
                    try
                    {
                        grid.CancelEdit(DataGridEditingUnit.Cell);
                        grid.CancelEdit(DataGridEditingUnit.Row);
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
        {
            if (root == null) yield break;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                T typed = child as T;
                if (typed != null) yield return typed;
                foreach (T nested in FindVisualChildren<T>(child)) yield return nested;
            }
        }
    }
}
