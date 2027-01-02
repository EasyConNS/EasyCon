using Avalonia.Controls;
using EasyCon.Client;

namespace EasyCon2.Avalonia.AlertConfig;

public partial class AlertConfigWindow : Window
{
    public AlertConfigWindow(IAlertClient alerts) : this(new AlertConfigViewModel(alerts))
    {
        AlertConfig.LoadData();
    }

    public AlertConfigWindow(AlertConfigViewModel vm)
    {
        InitializeComponent();

        AlertConfig.DataContext = vm;
        AlertConfig.SaveRequested += Close;
        AlertConfig.CancelRequested += Close;

        Closed += (_, _) => vm.Dispose();
    }
}