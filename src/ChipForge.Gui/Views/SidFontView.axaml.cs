using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

/// <summary>Interactive .sidfont Visualizer &amp; Tester workspace view.</summary>
public partial class SidFontView : UserControl
{
    private MainViewModel? _vm;
    private SidFontPackItem? _dragCandidate;
    private PointerPressedEventArgs? _dragPressArgs;
    private Point _dragStartPoint;
    private SidFontPackItem? _draggedPack;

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

    private void OnOpenPackClick(object? sender, RoutedEventArgs e)
        => _vm.RunSafe(_ => PickAndLoadPackAsync(append: false), "OpenSidFontPack", showToast: true);
    private void OnStackPackClick(object? sender, RoutedEventArgs e)
        => _vm.RunSafe(_ => PickAndLoadPackAsync(append: true), "StackSidFontPack", showToast: true);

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

    private void OnPackCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border { Tag: SidFontPackItem item } || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (e.Source is Visual v && FindAncestorButton(v) is not null)
            return;
        _dragCandidate = item;
        _dragPressArgs = e;
        _dragStartPoint = e.GetPosition(this);
    }

    private async void OnPackCardPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragCandidate is not { } item || _dragPressArgs is not { } pressArgs || _draggedPack is not null)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _dragCandidate = null;
            _dragPressArgs = null;
            return;
        }

        Point pos = e.GetPosition(this);
        double dx = pos.X - _dragStartPoint.X;
        double dy = pos.Y - _dragStartPoint.Y;
        if (dx * dx + dy * dy < 16.0)
            return;

        _draggedPack = item;
        _dragCandidate = null;
        _dragPressArgs = null;
        try
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText(item.Path));
            await DragDrop.DoDragDropAsync(pressArgs, data, DragDropEffects.Move);
        }
        catch (Exception ex)
        {
            _vm?.Log.Append($"[SidFontDrag] ERROR: {ex.Message}");
        }
        finally
        {
            _draggedPack = null;
        }
    }

    private void OnPackCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _dragCandidate = null;
        _dragPressArgs = null;
    }

    private static Button? FindAncestorButton(Visual? v) => v?.FindAncestorOfType<Button>(includeSelf: true);

    private void OnPackCardDragOver(object? sender, DragEventArgs e)
    {
        if (_draggedPack is not null && sender is Border { Tag: SidFontPackItem target } && !ReferenceEquals(_draggedPack, target))
            e.DragEffects = DragDropEffects.Move;
        else
            e.DragEffects = DragDropEffects.None;
        e.Handled = true;
    }

    private void OnPackCardDrop(object? sender, DragEventArgs e)
    {
        if (_vm is not null && _draggedPack is not null && sender is Border { Tag: SidFontPackItem target } && !ReferenceEquals(_draggedPack, target))
            _vm.SidFont.MovePackTo(_draggedPack, target);
        _draggedPack = null;
        _dragCandidate = null;
        e.Handled = true;
    }

    private async Task PickAndLoadPackAsync(bool append)
    {
        if (_vm is null || TopLevel.GetTopLevel(this) is not { } top) return;

        bool effectiveAppend = append;
        if (!append && _vm.SidFont.LoadedPacks.Count > 1 && top is Window owner)
        {
            var choice = await ConfirmReplaceMultiPackAsync(owner, _vm.SidFont.LoadedPacks.Count);
            if (choice is null) return;
            effectiveAppend = choice.Value;
        }

        string? packFallback = _vm.SidFont.LoadedPacks.Count > 0 ? _vm.SidFont.LoadedPacks[0].Path : null;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance[effectiveAppend ? "SidFontStackBtn" : "SidFontOpenBtn"],
            AllowMultiple = true,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "sidfont", packFallback),
            FileTypeFilter =
            [
                new FilePickerFileType("ChipForge SidFont (.sidfont)") { Patterns = ["*.sidfont"] },
                FilePickerFileTypes.All,
            ],
        });
        bool nextAppend = effectiveAppend;
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                PickerFolderHelper.Remember("sidfont", path);
                _vm.SidFont.LoadPackFile(path, nextAppend);
                nextAppend = true;
            }
        }
    }

    private static async Task<bool?> ConfirmReplaceMultiPackAsync(Window owner, int count)
    {
        var dlg = new Shell.StudioConfirmDialog(
                title: Loc.Instance["SidFontReplaceMultiPackTitle"],
                primaryText: Loc.Instance["SidFontReplaceAllBtn"],
                cancelText: Loc.Instance["SidFontCancelBtn"],
                secondaryText: Loc.Instance["SidFontStackInsteadBtn"],
                tone: Shell.StudioDialogTone.Info,
                iconResourceKey: "IconFolderOpen")
            .WithMessage(Loc.Format("SidFontReplaceMultiPackPrompt", count));

        return await dlg.ShowDialogAsync(owner) switch
        {
            Shell.StudioDialogResult.Primary => false,
            Shell.StudioDialogResult.Secondary => true,
            _ => null,
        };
    }

    private void OnImportInsClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        _vm.RunSafe(async vm =>
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.Instance["SidFontImportInsBtn"],
                AllowMultiple = false,
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "ins", vm.Session.InputPath),
                FileTypeFilter =
                [
                    new FilePickerFileType("GoatTracker2 Instrument (.ins)") { Patterns = ["*.ins"] },
                    FilePickerFileTypes.All,
                ],
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                PickerFolderHelper.Remember("ins", path);
                vm.SidFont.ImportInsIntoUserOverlay(path);
            }
        }, "SidFontImportIns", showToast: true);
    }

    private void OnExportInsClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.SidFont.HasActiveTier || TopLevel.GetTopLevel(this) is not { } top) return;
        _vm.RunSafe(async vm =>
        {
            string suggested = $"{vm.SidFont.SelectedEntry?.Id ?? "instrument"}_{vm.SidFont.SelectedTierKind}.ins";
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.Instance["SidFontExportInsBtn"],
                SuggestedFileName = suggested,
                DefaultExtension = "ins",
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "ins", vm.Session.InputPath),
                FileTypeChoices = [new FilePickerFileType("GoatTracker2 Instrument (.ins)") { Patterns = ["*.ins"] }],
            });
            var path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                PickerFolderHelper.Remember("ins", path);
                vm.SidFont.ExportLayerToIns(path, layerIndex: 0);
            }
        }, "SidFontExportIns", showToast: true);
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

    private SidFontQuadCell? _hoveredQuad;

    private void OnMatrixQuadPointerEntered(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: SidFontQuadCell q })
        {
            _hoveredQuad = q;
            _vm.SidFont.SetHoveredMatrixQuad(q);
        }
    }

    private void OnMatrixQuadPointerExited(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        if (sender is Button { Tag: SidFontQuadCell q } && ReferenceEquals(q, _hoveredQuad))
        {
            _hoveredQuad = null;
            _vm?.SidFont.SetHoveredMatrixQuad(null);
        }
    }

    private void OnAuditionNoteClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionSingleNote();
    private void OnAuditionSf2Click(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionSf2Reference();
    private void OnAuditionAbClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionAbCompare();
    private void OnAuditionChordClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AuditionChordOrPattern();
    private void OnAuditionMelodyClick(object? sender, RoutedEventArgs e)
        => _vm.RunSafe(vm => vm.SidFont.AuditionTestMelody(), "SidFontAuditionMelody");
    private void OnAuditionShowcaseClick(object? sender, RoutedEventArgs e)
        => _vm.RunSafe(vm => vm.SidFont.AuditionFullMatrixShowcase(), "SidFontAuditionShowcase");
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

    private void OnAuditionSpeedCompareClick(object? sender, RoutedEventArgs e)
        => _vm.RunSafe(vm => vm.SidFont.AuditionSpeedCompare(), "SidFontSpeedCompare");

    private void OnOptimizeInForgeClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.RequestOptimizeInForge();

    private void OnToggleComboComposerClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.ToggleComboComposer();

    private void OnCloseComboComposerClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.SidFont.IsComboComposerOpen = false;
    }

    private void OnAddComboLayerClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.AddComboLayer();

    private void OnRemoveComboLayerClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: ComboLayerVm layer })
            _vm.SidFont.RemoveComboLayer(layer);
    }

    private void OnAuditionComboMixClick(object? sender, RoutedEventArgs e)
        => _vm.RunSafe(vm => vm.SidFont.AuditionComboSf2Mix(), "SidFontComboMix");

    private void OnForgeComboClick(object? sender, RoutedEventArgs e) => _vm?.SidFont.RequestForgeCombo();

    private void OnComboProgramOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ComboGmOption opt } btn)
        {
            var layer = FindParentComboLayer(btn);
            layer?.SelectProgram(opt.Program);
            CloseEnclosingFlyout(btn);
        }
    }

    private void OnComboStepBankClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ComboLayerVm layer, CommandParameter: string s }
            && int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int delta))
        {
            layer.StepBank(delta);
        }
    }

    private void OnComboStepGainClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ComboLayerVm layer, CommandParameter: string s }
            && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float delta))
        {
            layer.StepGain(delta);
        }
    }

    private void OnComboStepTransposeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ComboLayerVm layer, CommandParameter: string s }
            && int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int delta))
        {
            layer.StepTranspose(delta);
        }
    }

    private static ComboLayerVm? FindParentComboLayer(Control start)
    {
        StyledElement? cur = start;
        while (cur is not null)
        {
            if (cur.DataContext is ComboLayerVm layer)
                return layer;
            cur = cur.Parent;
        }
        return null;
    }

    private static void CloseEnclosingFlyout(Control start)
    {
        StyledElement? cur = start;
        while (cur is not null)
        {
            if (cur is Avalonia.Controls.Primitives.Popup popup)
            {
                popup.Close();
                return;
            }
            cur = cur.Parent;
        }
    }
}
