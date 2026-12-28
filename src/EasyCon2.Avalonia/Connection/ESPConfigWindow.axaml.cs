using Avalonia.Controls;
using Avalonia.Input;

namespace EasyCon2.Avalonia.Connection;

public partial class ESPConfigWindow : Window
{
    public ESPConfigWindow()
    {
        InitializeComponent();
    }

    private void OnModeCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is ESPConfigViewModel viewModel
            && sender is Control { Tag: string tag }
            && byte.TryParse(tag, out byte mode))
        {
            viewModel.SelectModeCommand.Execute(mode);
        }
        e.Handled = true;
    }
}