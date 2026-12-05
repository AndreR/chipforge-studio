using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

/// <summary>Interactive .sidfont Visualizer &amp; Tester workspace view.</summary>
public partial class SidFontView : UserControl
{
    private MainViewModel? _vm;

    public SidFontView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.SidFont.VisualsUpdated -= SyncVisuals;
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.SidFont.VisualsUpdated += SyncVisuals;
            SyncVisuals();
        }
    }

    private void SyncVisuals()
    {
        if (_vm is null) return;
        SpecControl.RefVisual = _vm.SidFont.ReferenceVisual;
        SpecControl.SidVisual = _vm.SidFont.LiveSidVisual;
        ExpandedSpecControl.RefVisual = _vm.SidFont.ReferenceVisual;
        ExpandedSpecControl.SidVisual = _vm.SidFont.LiveSidVisual;
    }

    private async void OnOpenPackClick(object? sender, RoutedEventArgs e) => await PickAndLoadPackAsync(append: false);
    private async void OnStackPackClick(object? sender, RoutedEventArgs e) => await PickAndLoadPackAsync(append: true);

    private void OnMovePackUpClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SidFontPackItem item })
            _vm?.SidFont.MovePackUp(item);
    }

    private void OnMovePackDownClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SidFontPackItem item })
            _vm?.SidFont.MovePackDown(item);
    }

    private void OnRemovePackClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SidFontPackItem item })
            _vm?.SidFont.RemovePack(item);
    }

    private async Task PickAndLoadPackAsync(bool append)
    {
        if (_vm is null || TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["SidFontOpenBtn"],
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("ChipForge SidFont (.sidfont)") { Patterns = ["*.sidfont"] },
                FilePickerFileTypes.All,
            ],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
            _vm.SidFont.LoadPackFile(path, append);
    }

    private async void OnImportInsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["SidFontImportInsBtn"],
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("GoatTracker2 Instrument (.ins)") { Patterns = ["*.ins"] },
                FilePickerFileTypes.All,
            ],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path))
            _vm.SidFont.ImportInsIntoUserOverlay(path);
    }

    private async void OnExportInsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.SidFont.HasActiveTier || TopLevel.GetTopLevel(this) is not { } top) return;
        string suggested = $"{_vm.SidFont.SelectedEntry?.Id ?? "instrument"}_{_vm.SidFont.SelectedTierKind}.ins";
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["SidFontExportInsBtn"],
            SuggestedFileName = suggested,
            DefaultExtension = "ins",
            FileTypeChoices = [new FilePickerFileType("GoatTracker2 Instrument (.ins)") { Patterns = ["*.ins"] }],
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            _vm.SidFont.ExportLayerToIns(path, layerIndex: 0);
    }

    private void OnSelectEntryClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: SidFontEntryItem item })
            _vm.SidFont.SelectEntry(item);
    }

    private void OnSelectTierCardClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: string kind })
            _vm.SidFont.SelectTierCard(kind);
    }

    private void OnMatrixQuadClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: SidFontQuadCell q })
            _vm.SidFont.SelectSamplerQuad(q.RegisterIndex, q.VelocityIndex, q.DurationIndex, q.ArticulationIndex, audition: false);
    }

    private void OnMatrixQuadDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: SidFontQuadCell q })
            _vm.SidFont.SelectSamplerQuad(q.RegisterIndex, q.VelocityIndex, q.DurationIndex, q.ArticulationIndex, audition: true);
    }

    private void OnAuditionNoteClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionSingleNote();
    private void OnAuditionSf2Click(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionSf2Reference();
    private void OnAuditionAbClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionAbCompare();
    private void OnAuditionChordClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionChordOrPattern();
    private void OnAuditionMelodyClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionTestMelody();
    private void OnAuditionShowcaseClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionFullMatrixShowcase();
    private void OnStopAuditionClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.StopAudition();

    private void OnQuickAbClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: string kind })
            _vm.SidFont.QuickSwitchAndAudition(kind);
    }

    private void OnSelectSpeedVariantClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: int ms })
            _vm.SidFont.SelectSpeedVariant(ms);
    }

    private void OnAuditionSpeedCompareClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionSpeedCompare();

    private void OnOptimizeInForgeClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.RequestOptimizeInForge();
}
