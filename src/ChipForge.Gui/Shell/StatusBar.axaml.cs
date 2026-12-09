using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Bottom 26 px status strip: conversion state, warn/error badges, score summary and CLI preview.</summary>
public partial class StatusBar : UserControl
{
    private static readonly Avalonia.Input.Cursor HandCursor = new(Avalonia.Input.StandardCursorType.Hand);
    private MainViewModel? _vm;

    public StatusBar()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Conversion.PropertyChanged -= OnChanged;
            _vm.Progress.PropertyChanged -= OnChanged;
            _vm.Log.PropertyChanged -= OnChanged;
            _vm.Forge.PropertyChanged -= OnChanged;
            Loc.Instance.PropertyChanged -= OnChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is null) return;
        _vm.Conversion.PropertyChanged += OnChanged;
        _vm.Progress.PropertyChanged += OnChanged;
        _vm.Log.PropertyChanged += OnChanged;
        _vm.Forge.PropertyChanged += OnChanged;
        Loc.Instance.PropertyChanged += OnChanged;
        Refresh();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_vm is null) return;
        var c = _vm.Conversion;
        var log = _vm.Log;
        bool isBusy = c.IsConverting || _vm.Progress.IsActive;

        StatusLabel.Text = c.IsConverting
            ? c.StatusText
            : string.IsNullOrWhiteSpace(c.StatusText) ? Loc.Instance["StatusReady"] : c.StatusText;

        StatusLed.Classes.Set("busy", isBusy);
        StatusLed.Classes.Set("error", !isBusy && log.ErrorCount > 0);
        StatusLed.Classes.Set("warn", !isBusy && log.ErrorCount == 0 && log.WarningCount > 0);
        StatusLed.Classes.Set("ok", !isBusy && log.ErrorCount == 0 && log.WarningCount == 0);

        ForgeLed.Classes.Set("busy", _vm.Forge.IsRunning && !_vm.Forge.IsPaused);
        ForgeLed.Classes.Set("warn", _vm.Forge.IsRunning && _vm.Forge.IsPaused);
        ForgeLed.Classes.Set("ok", !_vm.Forge.IsRunning && _vm.Forge.CompletedCount > 0);

        if (_vm.Conversion.LastResult is { RelocSucceeded: false } && !_vm.Conversion.IsConverting)
            StatusLabel.Cursor = HandCursor;
        else
            StatusLabel.Cursor = Avalonia.Input.Cursor.Default;

        if (c.LastScore is { } s)
        {
            ScorePillText.Text = $"Score {s.Total:F1} · {s.Tier}";
            ScorePill.Classes.Set("ok", s.Total >= 88);
            ScorePill.Classes.Set("accent", s.Total is >= 78 and < 88);
            ScorePill.Classes.Set("warn", s.Total is >= 65 and < 78);
            ScorePill.Classes.Set("error", s.Total < 65);
            ScorePill.IsVisible = true;
        }
        else
        {
            ScorePill.IsVisible = false;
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

    private async void OnUpdatePillClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && TopLevel.GetTopLevel(this) is Window owner)
            await new AboutDialog(_vm).ShowDialog(owner);
    }

    private async void OnCopyCliClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await _vm.Actions.CopyTextAsync(_vm.CliPreview, "[UI] CLI command copied to clipboard.");
    }
}
