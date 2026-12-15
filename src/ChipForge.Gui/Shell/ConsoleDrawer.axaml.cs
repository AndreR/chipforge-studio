using System;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Collapsible, resizable diagnostic console drawer.</summary>
public partial class ConsoleDrawer : UserControl
{
    public const double DefaultConsoleHeight = 135;

    public static readonly IValueConverter LevelLabelConverter =
        new FuncValueConverter<LogLevel, string>(lvl => lvl switch
        {
            LogLevel.Success => "OK",
            LogLevel.Warning => "WARN",
            LogLevel.Error => "ERR",
            _ => "INFO",
        });

    private MainViewModel? _vm;
    private bool _resizing;
    private double _dragStartY;
    private double _startHeight;

    public ConsoleDrawer()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Log.Visible.CollectionChanged -= OnLogChanged;
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
            _vm.Log.Visible.CollectionChanged += OnLogChanged;
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (IsVisible)
            LogScroller.ScrollToEnd();
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await _vm.Actions.CopyTextAsync(_vm.Log.ExportText(visibleOnly: true));
    }

    private void OnClearClick(object? sender, RoutedEventArgs e) => _vm?.Log.Clear();

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ConsoleOpen = false;
    }

    // ── drag resize ──
    private void OnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _resizing = true;
        _dragStartY = e.GetPosition(TopLevel.GetTopLevel(this)).Y;
        _startHeight = _vm.ConsoleHeight;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!_resizing || _vm is null) return;
        double y = e.GetPosition(TopLevel.GetTopLevel(this)).Y;
        double delta = _dragStartY - y;
        _vm.ConsoleHeight = Math.Clamp(_startHeight + delta, 96, 520);
    }

    private void OnResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_resizing) return;
        _resizing = false;
        e.Pointer.Capture(null);
        _vm?.ScheduleSave();
    }
}
