using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System;
using System.ComponentModel;

namespace EasyCon2.Avalonia.Shell;

/// <summary>
/// 命令面板视图：只负责键盘路由与打开时聚焦搜索框，状态全部在 <see cref="CommandPaletteViewModel"/>。
/// </summary>
public partial class CommandPaletteView : UserControl
{
    private CommandPaletteViewModel? _palette;

    public CommandPaletteView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        DetachPalette();
        _palette = DataContext as CommandPaletteViewModel;
        if (_palette == null)
            return;

        _palette.PropertyChanged += OnPalettePropertyChanged;
        if (_palette.IsOpen)
            FocusSearchBox();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        DetachPalette();
        base.OnDetachedFromVisualTree(e);
    }

    private void DetachPalette()
    {
        if (_palette == null)
            return;

        _palette.PropertyChanged -= OnPalettePropertyChanged;
        _palette = null;
    }

    private void OnPalettePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CommandPaletteViewModel.IsOpen) && _palette?.IsOpen == true)
            FocusSearchBox();
    }

    private void FocusSearchBox()
    {
        Dispatcher.UIThread.Post(() =>
        {
            TextBox? box = this.FindControl<TextBox>("SearchBox");
            if (box == null || _palette?.IsOpen != true)
                return;

            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_palette == null)
            return;

        switch (e.Key)
        {
            case Key.Down:
                _palette.MoveSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                _palette.MoveSelection(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                _palette.ExecuteSelected();
                e.Handled = true;
                break;
            case Key.Escape:
                _palette.Close();
                e.Handled = true;
                break;
        }
    }

    private void OnScrimPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _palette?.Close();
        e.Handled = true;
    }

    private void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        _palette?.ExecuteSelected();
        e.Handled = true;
    }
}