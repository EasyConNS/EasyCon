using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using EasyCon2.Avalonia.Services;
using System;
using System.ComponentModel;

namespace EasyCon2.Avalonia.Connection;

/// <summary>
/// 双格式导出选择浮层：与未保存退出确认同风格的灰色蒙版模态。
/// 两种格式以水平并排的自绘圆角卡片独立点选；不可生成者置灰，导出按钮只导出选中格式。
/// </summary>
public partial class ExportFormatDialogView : UserControl
{
    private FlashFirmwareViewModel? _viewModel;

    public ExportFormatDialogView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        DetachViewModel();
        _viewModel = DataContext as FlashFirmwareViewModel;
        if (_viewModel == null)
            return;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        if (_viewModel.IsExportDialogOpen)
            SyncSelection();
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
        if (e.PropertyName is nameof(FlashFirmwareViewModel.IsExportDialogOpen)
            or nameof(FlashFirmwareViewModel.SelectedFormat)
            or nameof(FlashFirmwareViewModel.Can10B)
            or nameof(FlashFirmwareViewModel.CanEcx1))
            Dispatcher.UIThread.Post(SyncSelection, DispatcherPriority.Input);
    }

    private void SyncSelection()
    {
        if (_viewModel?.IsExportDialogOpen != true)
            return;
        UpdateCards();
        this.FindControl<Button>("CancelButton")?.Focus();
    }

    private void UpdateCards()
    {
        if (_viewModel == null)
            return;
        IBrush? accent = this.TryFindResource("WorkbenchAccentBrush", null, out var a) ? a as IBrush : null;
        IBrush? border = this.TryFindResource("WorkbenchBorderBrush", null, out var b) ? b as IBrush : null;
        ApplyCard(this.FindControl<Border>("Card10B"), _viewModel.SelectedFormat == EcxFormat.Ecx10B, _viewModel.Can10B, accent, border);
        ApplyCard(this.FindControl<Border>("CardEcx1"), _viewModel.SelectedFormat == EcxFormat.Ecx1, _viewModel.CanEcx1, accent, border);
    }

    private static void ApplyCard(Border? card, bool selected, bool enabled, IBrush? accent, IBrush? border)
    {
        if (card == null)
            return;
        card.BorderBrush = selected && enabled ? accent : border;
        card.Opacity = enabled ? 1.0 : 0.45;
    }

    private void OnCard10BPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is { Can10B: true })
        {
            _viewModel.SelectedFormat = EcxFormat.Ecx10B;
            UpdateCards();
        }
        e.Handled = true;
    }

    private void OnCardEcx1Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is { CanEcx1: true })
        {
            _viewModel.SelectedFormat = EcxFormat.Ecx1;
            UpdateCards();
        }
        e.Handled = true;
    }

    private void OnScrimPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _viewModel?.CancelExportCommand.Execute(null);
        e.Handled = true;
    }
}