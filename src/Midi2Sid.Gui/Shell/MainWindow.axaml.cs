using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Midi2Sid.Gui.Services;
using Midi2Sid.Gui.ViewModels;

namespace Midi2Sid.Gui;

/// <summary>
/// Single-window workstation shell: header, workspace rail, workspace host, transport,
/// monitor dock, console drawer and status bar. Owns global shortcuts and drag &amp; drop.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        _vm = new MainViewModel();
        _vm.Actions = new ShellActions(this, _vm);
        DataContext = _vm;
        InitializeComponent();

        RestoreWindowBounds();
        AddHandler(DragDrop.DragOverEvent, (_, e) => ShellActions.OnDragOver(e));
        AddHandler(DragDrop.DropEvent, (_, e) => _vm.Actions.OnDrop(e));
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        Opened += (_, _) => _vm.Preview.Start();
        Closing += (_, _) =>
        {
            CaptureWindowBounds();
            _vm.Shutdown();
        };
    }

    private void RestoreWindowBounds()
    {
        var s = _vm.Settings;
        if (s.WindowWidth is double w and >= 1024 && s.WindowHeight is double h and >= 680)
        {
            Width = w;
            Height = h;
        }
        if (s.WindowMaximized == true)
            WindowState = WindowState.Maximized;
    }

    private void CaptureWindowBounds()
    {
        var s = _vm.Settings;
        s.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            s.WindowWidth = Math.Round(Bounds.Width);
            s.WindowHeight = Math.Round(Bounds.Height);
        }
    }

    private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool inText = FocusManager?.GetFocusedElement() is TextBox;

        switch (e.Key)
        {
            case Key.O when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                e.Handled = true;
                await _vm.Actions.LoadProjectAsync();
                break;
            case Key.O when ctrl:
                e.Handled = true;
                await _vm.Actions.OpenMidiAsync();
                break;
            case Key.S when ctrl:
                e.Handled = true;
                await _vm.Actions.SaveProjectAsync();
                break;
            case Key.F5:
                e.Handled = true;
                await _vm.Conversion.ConvertAsync();
                break;
            case Key.F11:
                e.Handled = true;
                _vm.MonitorStageOpen = !_vm.MonitorStageOpen;
                break;
            case Key.Escape when _vm.MonitorStageOpen:
                e.Handled = true;
                _vm.MonitorStageOpen = false;
                break;
            case Key.Escape when _vm.Conversion.IsConverting:
                e.Handled = true;
                _vm.Conversion.Cancel();
                break;
            case Key.D1 or Key.D2 or Key.D3 or Key.D4 or Key.D5 when ctrl:
                e.Handled = true;
                _vm.ActiveWorkspace = (Workspace)(e.Key - Key.D1);
                break;
            case Key.OemTilde when ctrl:
                e.Handled = true;
                _vm.ConsoleOpen = !_vm.ConsoleOpen;
                break;
            case Key.Space when ctrl && !inText:
                e.Handled = true;
                await _vm.Preview.TogglePlayAsync();
                break;
        }
    }
}
