using Avalonia.Controls;
using Avalonia.Input;

namespace EasyCon2.Avalonia.Shell;

/// <summary>
/// 配置模态框：与命令面板同风格，左侧菜单切换用户配置与功能中心。
/// </summary>
public partial class ConfigModalView : UserControl
{
    public ConfigModalView()
    {
        InitializeComponent();
    }

    private void OnScrimPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.CloseConfigModalCommand.Execute(null);
        e.Handled = true;
    }
}