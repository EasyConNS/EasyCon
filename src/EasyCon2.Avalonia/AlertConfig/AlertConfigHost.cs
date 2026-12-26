using EasyCon.Client;

namespace EasyCon2.Avalonia.AlertConfig;

public static class AlertConfigHost
{
    public static AlertConfigControl CreateControl(Action? onSave, IAlertClient alerts)
    {
        AvaloniaRuntime.EnsureInitialized();
        var vm = new AlertConfigViewModel(alerts) { OnSaveCallback = onSave };
        var control = new AlertConfigControl { DataContext = vm };
        control.LoadData();
        control.DetachedFromVisualTree += (_, _) => vm.Dispose();
        return control;
    }
}