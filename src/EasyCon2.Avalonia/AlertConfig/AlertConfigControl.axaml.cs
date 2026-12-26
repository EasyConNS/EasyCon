using Avalonia.Controls;
using Avalonia.Interactivity;
using EasyCon.Core.Config;

namespace EasyCon2.Avalonia.AlertConfig;

public partial class AlertConfigControl : UserControl
{
    public event Action? SaveRequested;
    public event Action? CancelRequested;

    public AlertConfigControl()
    {
        InitializeComponent();
    }

    public async void LoadData()
    {
        if (DataContext is AlertConfigViewModel vm)
            await vm.LoadAsync();
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AlertConfigViewModel vm && await vm.SaveAsync())
            SaveRequested?.Invoke();
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        CancelRequested?.Invoke();
    }

    private void OnOpenFile(object? sender, RoutedEventArgs e)
    {
        var dir = Path.GetDirectoryName(AppPaths.AlertConfig);
        if (dir != null && Directory.Exists(dir))
            Native.FileManager.OpenInFileManager(dir);
    }
}