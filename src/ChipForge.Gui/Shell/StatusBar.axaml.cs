using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Bottom 26 px status strip: conversion state, warn/error badges, conversion fidelity summary and CLI preview.</summary>
public partial class StatusBar : UserControl
{
    private static readonly Avalonia.Input.Cursor HandCursor = new(Avalonia.Input.StandardCursorType.Hand);
    private MainViewModel? _vm;

    public StatusBar()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged -= OnChanged;
        Loc.Instance.PropertyChanged += OnChanged;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.PropertyChanged -= OnChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Conversion.PropertyChanged -= OnChanged;
            _vm.Preview.PropertyChanged -= OnChanged;
            _vm.Progress.PropertyChanged -= OnChanged;
            _vm.Log.PropertyChanged -= OnChanged;
            _vm.Forge.PropertyChanged -= OnChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is null) return;
        _vm.Conversion.PropertyChanged += OnChanged;
        _vm.Preview.PropertyChanged += OnChanged;
        _vm.Progress.PropertyChanged += OnChanged;
        _vm.Log.PropertyChanged += OnChanged;
        _vm.Forge.PropertyChanged += OnChanged;
        Refresh();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_vm is null) return;
        var c = _vm.Conversion;
        var log = _vm.Log;
        bool previewBusy = _vm.Preview.IsBusy;
        bool progressActive = _vm.Progress.IsActive;
        bool isBusy = c.IsConverting || previewBusy || progressActive;

        StatusLabel.Text = c.IsConverting
            ? c.StatusText
            : previewBusy
                ? Loc.Instance["StatusRenderingPreview"]
                : progressActive
                    ? Loc.Instance["StatusWorking"]
                    : (string.IsNullOrWhiteSpace(c.StatusText) ? Loc.Instance["StatusReady"] : c.StatusText);

        StatusLed.Classes.Set("busy", isBusy);
        StatusLed.Classes.Set("error", !isBusy && log.ErrorCount > 0);
        StatusLed.Classes.Set("warn", !isBusy && log.ErrorCount == 0 && log.WarningCount > 0);
        StatusLed.Classes.Set("ok", !isBusy && log.ErrorCount == 0 && log.WarningCount == 0);

        DiagnosticsButton.IsVisible = log.WarningCount > 0 || log.ErrorCount > 0;

        ForgeLed.Classes.Set("busy", _vm.Forge.IsRunning && !_vm.Forge.IsPaused);
        ForgeLed.Classes.Set("warn", _vm.Forge.IsRunning && _vm.Forge.IsPaused);
        ForgeLed.Classes.Set("ok", !_vm.Forge.IsRunning && _vm.Forge.CompletedCount > 0);

        if (_vm.Conversion.LastResult is { RelocSucceeded: false } && !_vm.Conversion.IsConverting)
            StatusLabel.Cursor = HandCursor;
        else
            StatusLabel.Cursor = Avalonia.Input.Cursor.Default;

        if (c.LastFidelity is { } f)
        {
            FidelityPillText.Text = Loc.Format("FidelityPill", (f.NoteRetention * 100.0).ToString("F0", Loc.Instance.CurrentCulture));
            FidelityPill.Classes.Set("ok", f.NoteRetention >= 0.9);
            FidelityPill.Classes.Set("warn", f.NoteRetention is >= 0.6 and < 0.9);
            FidelityPill.Classes.Set("error", f.NoteRetention < 0.6);
            FidelityPill.IsVisible = true;
        }
        else
        {
            FidelityPill.IsVisible = false;
        }
    }

    private void OnToggleConsoleClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ConsoleOpen = !_vm.ConsoleOpen;
    }

    private void OnOpenForgeClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Forge.RequestOpenWindow();
    }

    private void OnCancelProgressClick(object? sender, RoutedEventArgs e)
    {
        _vm?.Progress.CancelActive();
    }

    private void OnStatusLabelPointerPressed(object? sender, Avalonia.Input.PointerPressedEventArgs e)
    {
        if (_vm is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (_vm.Conversion.LastResult is { RelocSucceeded: false } && !_vm.Conversion.IsConverting)
        {
            _vm.ActiveWorkspace = Workspace.Tools;
            e.Handled = true;
        }
    }

    private void OnUpdatePillClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && TopLevel.GetTopLevel(this) is Window owner)
            TaskExtensions.RunUiSafe(() => new AboutDialog(_vm).ShowDialog(owner), "OpenAbout", _vm);
    }

    private void OnCopyCliClick(object? sender, RoutedEventArgs e)
        => _vm.RunSafe(vm => vm.Actions.CopyTextAsync(vm.CliPreview, "[UI] CLI command copied to clipboard."), "CopyCli");
}
