using System;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

public partial class Mp4ExportWindow : Window
{
    private readonly MainViewModel _vm = null!;
    private CancellationTokenSource? _exportCts;
    private bool _isExporting;
    private bool _nvencAvailable;
    private bool _isClosed;

    public Mp4ExportWindow()
    {
        InitializeComponent();
    }

    public Mp4ExportWindow(MainViewModel vm) : this()
    {
        _vm = vm;

        // Pre-populate stage options from current MainViewModel state
        StageHudToggle.IsChecked = vm.StageHud;
        StageGlowToggle.IsChecked = vm.StageGlow;
        StageVfdToggle.IsChecked = vm.StageVfdMode;
        StageVfdL10nToggle.IsChecked = vm.StageVfdLocalizeFilters;
        StageChipBusToggle.IsChecked = vm.StageChipBus;
        StageRollToggle.IsChecked = vm.StageRoll;
        StageSpecToggle.IsChecked = vm.StageSpectrum;
        StageSwapSid23Toggle.IsChecked = vm.StageSwapSid23;
        StageSwapSid23Toggle.IsVisible = vm.Session.IsTripleSid;

        // Default to Stage mode if the Stage is currently open, otherwise Compact Visualizer
        bool startStage = vm.MonitorStageOpen;
        SetMode(startStage ? VideoExportMode.Stage : VideoExportMode.CompactVisualizer);

        Closed += (_, _) => _isClosed = true;

        // Probe NVENC availability off the UI thread so dialog opens instantaneously
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            bool ok = SidVideoExporter.IsNvencAvailable();
            Dispatcher.UIThread.Post(() =>
            {
                if (_isClosed) return;
                _nvencAvailable = ok;
                NvencStatusText.Text = ok ? Loc.Instance["Mp4CudaReady"] : Loc.Instance["Mp4CudaUnavailable"];
                NvencStatusText.Foreground = ok
                    ? SolidColorBrush.Parse("#3DD6C6")
                    : SolidColorBrush.Parse("#9FB5D6");
                if (!_isExporting)
                {
                    CudaNvencCheck.IsEnabled = ok;
                    CudaNvencCheck.IsChecked = ok;
                }
            });
        });

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_isExporting)
            {
                e.Handled = true;
                Close();
            }
        };

        Closing += (_, e) =>
        {
            if (_isExporting)
            {
                _exportCts?.Cancel();
                e.Cancel = true;
            }
        };
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnModeCompactClick(object? sender, RoutedEventArgs e) => SetMode(VideoExportMode.CompactVisualizer);
    private void OnModeStageClick(object? sender, RoutedEventArgs e) => SetMode(VideoExportMode.Stage);

    private void SetMode(VideoExportMode mode)
    {
        bool isStage = mode == VideoExportMode.Stage;
        ModeCompactBtn.IsChecked = !isStage;
        ModeStageBtn.IsChecked = isStage;
        StageOptionsPanel.IsVisible = isStage;

        // Pick sensible defaults when switching modes
        if (isStage)
        {
            if (ResolutionCombo.SelectedIndex < 0 || ResolutionCombo.SelectedIndex == 0)
                ResolutionCombo.SelectedIndex = 1; // 1920x1080
            if (FpsCombo.SelectedIndex == 1)
                FpsCombo.SelectedIndex = 3; // 60 fps
        }
        else
        {
            if (ResolutionCombo.SelectedIndex < 0)
                ResolutionCombo.SelectedIndex = 0; // 1280x720
        }
    }

    private void OnResolutionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CustomSizePanel is null) return;
        CustomSizePanel.IsVisible = ResolutionCombo.SelectedIndex == 6;
    }

    private (int Width, int Height) GetSelectedResolution() => ResolutionCombo.SelectedIndex switch
    {
        0 => (1280, 720),
        1 => (1920, 1080),
        2 => (2560, 1440),
        3 => (3840, 2160),
        4 => (1080, 1920),
        5 => (720, 1280),
        _ => (
            Math.Clamp((int)(CustomWidthBox.Value ?? 1920), 320, 3840) & ~1,
            Math.Clamp((int)(CustomHeightBox.Value ?? 1080), 240, 2160) & ~1),
    };

    private int GetSelectedFps() => FpsCombo.SelectedIndex switch
    {
        0 => 24,
        1 => 30,
        2 => 50,
        3 => 60,
        _ => 30,
    };

    private int GetSelectedCrf() => QualityCombo.SelectedIndex switch
    {
        0 => 15,
        1 => 18,
        2 => 23,
        _ => 18,
    };

    private void SetControlsEnabled(bool enabled)
    {
        ModeCompactBtn.IsEnabled = enabled;
        ModeStageBtn.IsEnabled = enabled;
        ResolutionCombo.IsEnabled = enabled;
        FpsCombo.IsEnabled = enabled;
        CustomWidthBox.IsEnabled = enabled;
        CustomHeightBox.IsEnabled = enabled;
        QualityCombo.IsEnabled = enabled;
        CudaNvencCheck.IsEnabled = enabled && _nvencAvailable;
        StageOptionsPanel.IsEnabled = enabled;
        ExportBtn.IsEnabled = enabled;
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (_isExporting)
        {
            _exportCts?.Cancel();
            CancelBtn.IsEnabled = false;
        }
        else
        {
            Close();
        }
    }

    internal VideoExportOptions BuildExportOptions()
    {
        var (w, h) = GetSelectedResolution();
        int fps = GetSelectedFps();
        int crf = GetSelectedCrf();
        var mode = ModeStageBtn.IsChecked == true ? VideoExportMode.Stage : VideoExportMode.CompactVisualizer;

        var stageCfg = mode == VideoExportMode.Stage
            ? new ScopeStageView.OfflineStageConfig(
                ShowHud: StageHudToggle.IsChecked == true,
                StageGlow: StageGlowToggle.IsChecked == true,
                ShowVfd: StageVfdToggle.IsChecked == true,
                VfdLocalizeFilters: StageVfdL10nToggle.IsChecked == true,
                ShowChipBus: StageChipBusToggle.IsChecked == true,
                ShowRoll: StageRollToggle.IsChecked == true,
                ShowSpectrum: StageSpecToggle.IsChecked == true,
                SwapSid23: StageSwapSid23Toggle.IsChecked == true,
                TargetFps: fps,
                HideHeader: true)
            : (ScopeStageView.OfflineStageConfig?)null;

        return new VideoExportOptions(
            Mode: mode,
            Width: w,
            Height: h,
            Fps: fps,
            UseCudaNvenc: CudaNvencCheck.IsChecked == true,
            QualityCrf: crf,
            StageConfig: stageCfg);
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        if (_isExporting) return;

        try
        {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["DlgExportMp4"],
            SuggestedFileName = _vm.Preview.SuggestedExportName("mp4"),
            DefaultExtension = "mp4",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "export", _vm.Session.InputPath),
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        PickerFolderHelper.Remember("export", path);

        var opts = BuildExportOptions();

        _isExporting = true;
        _exportCts = new CancellationTokenSource();
        SetControlsEnabled(false);
        ExportProgress.Value = 0;
        StatusText.Text = Loc.Instance["Mp4StatusPreparing"];
        StatusText.Foreground = SolidColorBrush.Parse("#9FB5D6");

        var progress = new Progress<(int Frame, int TotalFrames)>(p =>
        {
            int pct = p.TotalFrames > 0 ? Math.Clamp((int)Math.Round(p.Frame * 100.0 / p.TotalFrames), 0, 100) : 0;
            ExportProgress.Value = pct;
            StatusText.Text = Loc.Format("Mp4StatusProgress", p.Frame, p.TotalFrames, pct);
        });

        try
        {
            bool ok = await _vm.Preview.ExportMp4Async(path, opts, _vm, progress, _exportCts.Token);
            if (ok)
            {
                _isExporting = false;
                ExportProgress.Value = 100;
                StatusText.Text = Loc.Instance["Mp4StatusDone"];
                StatusText.Foreground = SolidColorBrush.Parse("#3DD6C6");
                Close();
            }
            else
            {
                StatusText.Text = Loc.Instance["Mp4StatusCancelled"];
                StatusText.Foreground = SolidColorBrush.Parse("#FFB257");
            }
        }
        finally
        {
            _isExporting = false;
            _exportCts?.Dispose();
            _exportCts = null;
            CancelBtn.IsEnabled = true;
            SetControlsEnabled(true);
        }
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            StatusText.Foreground = SolidColorBrush.Parse("#FF5252");
        }
    }
}
