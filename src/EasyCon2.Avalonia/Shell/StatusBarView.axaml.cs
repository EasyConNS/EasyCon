using Avalonia.Controls;
using Avalonia.Input;

namespace EasyCon2.Avalonia.Shell;

/// <summary>
/// 统一状态栏：连接状态聚合 pill（单片机/采集卡/音频/手柄）+ 文档保存状态。
/// 位于窗口最底部，两种外观风格共用；点击设备胶囊打开设备连接抽屉。
/// </summary>
public partial class StatusBarView : UserControl
{
    public StatusBarView()
    {
        InitializeComponent();
    }

    private void OnDevicePillPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.ToggleDevicePanelCommand.CanExecute(null))
            vm.ToggleDevicePanelCommand.Execute(null);
        e.Handled = true;
    }
}