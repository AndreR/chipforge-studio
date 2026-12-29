using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>About dialog displaying the ChipForge Studio emblem, engine capabilities, update status, and global shortcuts.</summary>
public partial class AboutDialog : Window
{
    private readonly MainViewModel? _vm;
    private readonly bool _hasDsp;
    private readonly bool _hasCuda;
    private bool _syncingCheck;

    public AboutDialog() : this(null) { }

    public AboutDialog(MainViewModel? vm)
    {
        _vm = vm;
        InitializeComponent();
        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string ver = !string.IsNullOrWhiteSpace(infoVer)
            ? infoVer.Split('+')[0]
            : asm.GetName().Version?.ToString(3) ?? "0.0.0";
        VersionText.Text = $"v{ver}";
        SidFontFormatText.Text = $".sidfont v{SidFontArchive.FormatVersion} · GTS5";
        _hasDsp = NativeDsp.IsAvailable();
        _hasCuda = _hasDsp && NativeDsp.chipforge_cuda_available() != 0;

        Loc.Instance.PropertyChanged += OnLocaleChanged;
        if (_vm is not null)
        {
            UpdateSection.IsVisible = true;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
        Closed += (_, _) =>
        {
            Loc.Instance.PropertyChanged -= OnLocaleChanged;
            if (_vm is not null)
                _vm.PropertyChanged -= OnVmPropertyChanged;
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };

        RefreshLocalizedText();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
        => RefreshLocalizedText();

    private void RefreshLocalizedText()
    {
        string key = _hasCuda
            ? "AboutBackendCuda"
            : (_hasDsp ? "AboutBackendCpu" : "AboutBackendManaged");
        BackendStatusText.Text = Loc.Instance[key];
        BackendStatusText.Opacity = _hasDsp ? 1.0 : 0.6;
        SyncUpdateUi();
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.HasAvailableUpdate)
            or nameof(MainViewModel.AvailableUpdateVersion)
            or nameof(MainViewModel.IsCheckingUpdates)
            or nameof(MainViewModel.IsInstallingUpdate)
            or nameof(MainViewModel.UpdateDownloadPercent)
            or nameof(MainViewModel.UpdateStatusText)
            or nameof(MainViewModel.AutoCheckUpdates)
            or nameof(MainViewModel.CanInstallWindowsUpdate))
        {
            SyncUpdateUi();
        }
    }

    private void SyncUpdateUi()
    {
        if (_vm is null) return;
        CheckUpdatesBtn.IsEnabled = !_vm.IsCheckingUpdates && !_vm.IsInstallingUpdate;
        UpdateStatusLabel.Text = _vm.UpdateStatusText;

        InstallUpdateBtn.IsVisible = _vm.HasAvailableUpdate;
        InstallUpdateBtn.IsEnabled = !_vm.IsInstallingUpdate;
        InstallUpdateBtn.Content = _vm.CanInstallWindowsUpdate
            ? Loc.Instance["UpdateInstallBtn"]
            : Loc.Instance["UpdateOpenBtn"];

        UpdateStatusRow.IsVisible = !string.IsNullOrWhiteSpace(_vm.UpdateStatusText) || _vm.HasAvailableUpdate;

        UpdateProgressBar.IsVisible = _vm.IsInstallingUpdate;
        UpdateProgressBar.Value = _vm.UpdateDownloadPercent;

        _syncingCheck = true;
        AutoCheckUpdatesBox.IsChecked = _vm.AutoCheckUpdates;
        _syncingCheck = false;
    }

    private void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
    {
        _vm.RunSafe(vm => vm.CheckForUpdatesAsync(manual: true), "CheckUpdates");
    }

    private void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.RunSafe(vm => vm.InstallOrOpenUpdateAsync(exePath =>
        {
            if (Owner is Window mainWin)
            {
                bool launched = false;
                void OnMainClosed(object? s, EventArgs args)
                {
                    mainWin.Closed -= OnMainClosed;
                    if (!launched)
                    {
                        launched = true;
                        UpdateCheckService.LaunchWindowsInstaller(exePath);
                    }
                }

                mainWin.Closed += OnMainClosed;
                Close();
                mainWin.Close();
                if (mainWin.IsVisible)
                    mainWin.Closed -= OnMainClosed;
            }
            else
            {
                Close();
                UpdateCheckService.LaunchWindowsInstaller(exePath);
            }
        }), "InstallUpdate");
    }

    private void OnAutoCheckUpdatesChanged(object? sender, RoutedEventArgs e)
    {
        if (_syncingCheck || _vm is null) return;
        _vm.AutoCheckUpdates = AutoCheckUpdatesBox.IsChecked == true;
    }

    private void OnTwitchClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.twitch.tv/von_blankenburg") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            _vm?.Log.Append($"[About] Failed to open Twitch URL: {ex.Message}");
            Debug.WriteLine($"[About] Failed to open Twitch URL: {ex.Message}");
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
