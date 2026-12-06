using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ChipForge.Gui.Controls;
using ChipForge.Gui.Services;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

public partial class ForgeWindow : Window
{
    private readonly ForgeViewModel? _vm;
    private readonly DispatcherTimer? _pulseTimer;

    public ForgeWindow()
    {
        InitializeComponent();
    }

    public ForgeWindow(ForgeViewModel vm) : this()
    {
        _vm = vm;
        DataContext = vm;

        ClusterMap.SetTiles(vm.ClusterTiles);
        ClusterMap.TileClicked += vm.NotifyTileClicked;
        vm.TilesReplaced += OnTilesReplaced;
        vm.TilesUpdated += OnTilesUpdated;
        vm.TelemetrySampled += OnTelemetrySampled;

        _pulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _pulseTimer.Tick += (_, _) =>
        {
            if (_vm is { IsRunning: true, IsPaused: false })
                ClusterMap.TickPulse(0.12);
        };

        Opened += (_, _) =>
        {
            _vm?.SetWindowOpen(true);
            _pulseTimer?.Start();
        };
        Closing += (_, _) =>
        {
            _pulseTimer?.Stop();
            if (_vm is not null)
            {
                _vm.SetWindowOpen(false);
                _vm.TilesReplaced -= OnTilesReplaced;
                _vm.TilesUpdated -= OnTilesUpdated;
                _vm.TelemetrySampled -= OnTelemetrySampled;
                ClusterMap.TileClicked -= _vm.NotifyTileClicked;
            }
        };
    }

    private void OnTilesReplaced(System.Collections.Generic.IReadOnlyList<ForgeClusterTile> tiles) =>
        ClusterMap.SetTiles(tiles);

    private void OnTilesUpdated() =>
        ClusterMap.RefreshVisual();

    private void OnTelemetrySampled(HardwareTelemetrySample s)
    {
        TelemetryChart.PushSample(s.CpuPercent, s.HasGpu, s.GpuPercent, s.GpuTempC, s.GpuPowerWatts);
        _vm?.OnTelemetrySampled(s);
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private async void OnStartClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (string.IsNullOrWhiteSpace(_vm.Sf2Path) || !System.IO.File.Exists(_vm.Sf2Path))
            await BrowseSf2Async();
        await _vm.StartAsync();
    }
    private void OnPauseClick(object? sender, RoutedEventArgs e) => _vm?.TogglePause();
    private void OnCancelClick(object? sender, RoutedEventArgs e) => _vm?.Cancel();
    private void OnOpenSummaryInTesterClick(object? sender, RoutedEventArgs e) => _vm?.OpenSummaryInTester();
    private void OnDismissSummaryClick(object? sender, RoutedEventArgs e) => _vm?.DismissRunSummary();
    private void OnSummaryCellClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ForgeSummaryCellItem item })
            _vm?.InspectSummaryCell(item);
    }

    private void OnGmPickerItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Avalonia.Controls.Primitives.ToggleButton { DataContext: ForgeGmPickerItemVm item })
            _vm?.ToggleGmPickerItem(item);
    }

    private async void OnBrowseSf2Click(object? sender, RoutedEventArgs e) => await BrowseSf2Async();

    private async System.Threading.Tasks.Task<bool> BrowseSf2Async()
    {
        if (_vm is null) return false;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["ForgePickSf2Title"],
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("SoundFont (.sf2)") { Patterns = ["*.sf2"] },
                FilePickerFileTypes.All,
            ],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            _vm.Sf2Path = path;
            return true;
        }
        return false;
    }

    private async void OnBrowseOutputClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["ForgePickOutputTitle"],
            DefaultExtension = "sidfont",
            SuggestedFileName = "Default_GM_8580_1x.sidfont",
            FileTypeChoices = [new FilePickerFileType("ChipForge SidFont (.sidfont)") { Patterns = ["*.sidfont"] }],
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            _vm.OutputPath = path;
    }

    private async void OnSyncFromBaseClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.CanStart) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["ForgePickSyncBaseTitle"],
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("ChipForge SidFont (.sidfont)") { Patterns = ["*.sidfont"] },
                FilePickerFileTypes.All,
            ],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
            await _vm.SyncFromBaseAsync(path);
    }

    private async void OnBackportFromHigherClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.CanStart) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["ForgePickBackportSourceTitle"],
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("ChipForge SidFont (.sidfont)") { Patterns = ["*.sidfont"] },
                FilePickerFileTypes.All,
            ],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
            await _vm.BackportFromHigherAsync(path);
    }

    private void OnClearPendingComboClick(object? sender, RoutedEventArgs e) => _vm?.ClearPendingCombo();
}
