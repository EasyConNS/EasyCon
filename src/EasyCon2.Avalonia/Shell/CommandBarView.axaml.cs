using Avalonia.Controls;

namespace EasyCon2.Avalonia.Shell;

/// <summary>
/// 统一命令条：文档/页面导航、命令面板入口与紧凑运行控制。
/// 经典与卡片两套外观共享同一实例，避免导航随主题风格换位置。
/// </summary>
public partial class CommandBarView : UserControl
{
    public CommandBarView()
    {
        InitializeComponent();
    }
}