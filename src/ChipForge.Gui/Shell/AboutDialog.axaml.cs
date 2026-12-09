using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Core;
using ChipForge.Gui.Services;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>About dialog displaying the ChipForge Studio emblem, engine capabilities, update status, and global shortcuts.</summary>
public partial class AboutDialog : Window
{
    private readonly MainViewModel? _vm;
    private bool _syncingCheck;

    public AboutDialog() : this(null) { }

    public AboutDialog(MainViewModel? vm)
    {
        _vm = vm;
        InitializeComponent();
        var infoVer = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionBadgeText.Text = !string.IsNullOrWhiteSpace(infoVer)
            ? $"v{infoVer.Split('+')[0]}"
            : "v0.1.0-beta";
        bool dsp = NativeDsp.IsAvailable();
        bool cuda = dsp && NativeDsp.chipforge_cuda_available() != 0;
        CudaBadgeText.Text = cuda ? "CUDA GPU Active" : (dsp ? "Rust CPU DSP" : "Managed Fallback");

        if (_vm is not null)
        {
            UpdateCard.IsVisible = true;
            _vm.PropertyChanged += OnVmPropertyChanged;
            Closed += (_, _) => _vm.PropertyChanged -= OnVmPropertyChanged;
            SyncUpdateUi();
        }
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

        UpdateProgressBar.IsVisible = _vm.IsInstallingUpdate;
        UpdateProgressBar.Value = _vm.UpdateDownloadPercent;

        _syncingCheck = true;
        AutoCheckUpdatesBox.IsChecked = _vm.AutoCheckUpdates;
        _syncingCheck = false;
    }

    private async void OnCheckUpdatesClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            await _vm.CheckForUpdatesAsync(manual: true);
    }

    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        await _vm.InstallOrOpenUpdateAsync(exePath =>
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
        });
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
        catch { }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
