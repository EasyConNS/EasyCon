using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.ComponentModel;

namespace EasyCon2.Avalonia.Shell;

/// <summary>
/// 未保存修改关闭确认浮层：与命令面板同风格，默认焦点落在「取消」，
/// 关闭后由主窗口把焦点恢复到编辑器，避免键盘输入失效。
/// </summary>
public partial class CloseConfirmDialogView : UserControl
{
    private MainWindowViewModel? _viewModel;

    public CloseConfirmDialogView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        DetachViewModel();
        _viewModel = DataContext as MainWindowViewModel;
        if (_viewModel == null)
            return;

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (_viewModel.IsCloseConfirmOpen)
            FocusCancelButton();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachViewModel();
        base.OnDetachedFromVisualTree(e);
    }

    private void DetachViewModel()
    {
        if (_viewModel == null)
            return;

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsCloseConfirmOpen) && _viewModel?.IsCloseConfirmOpen == true)
            FocusCancelButton();
    }

    private void FocusCancelButton()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel?.IsCloseConfirmOpen != true)
                return;

            this.FindControl<Button>("CancelButton")?.Focus();
        }, DispatcherPriority.Input);
    }

    private void OnScrimPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _viewModel?.CancelCloseConfirmCommand.Execute(null);
        e.Handled = true;
    }
}