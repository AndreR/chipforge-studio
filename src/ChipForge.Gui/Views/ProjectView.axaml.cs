using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Gui.Controls;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

/// <summary>Project &amp; conversion workspace: presets, I/O, SID hardware, metadata, results and batch table.</summary>
public partial class ProjectView : UserControl
{
    private MainViewModel? _vm;

    public ProjectView()
    {
        InitializeComponent();
        MultispeedStepper.Formatter = ValueStepper.MultispeedFormatter;
        AttachedToVisualTree += (_, _) =>
        {
            Loc.Instance.PropertyChanged -= OnLocaleChanged;
            Loc.Instance.PropertyChanged += OnLocaleChanged;
            RefreshLocalizedVisuals();
        };
        DetachedFromVisualTree += (_, _) => Loc.Instance.PropertyChanged -= OnLocaleChanged;
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;
        RefreshLocalizedVisuals();
    }

    private void RefreshLocalizedVisuals()
    {
        RefreshPresetHighlights();
        RefreshMidiStats();
        RefreshResultVisuals();
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Session.PropertyChanged -= OnSessionChanged;
            _vm.Conversion.PropertyChanged -= OnConversionChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is null) return;
        _vm.Session.PropertyChanged += OnSessionChanged;
        _vm.Conversion.PropertyChanged += OnConversionChanged;
        RefreshLocalizedVisuals();
        PopulateQuickExamples();
    }

    private void PopulateQuickExamples()
    {
        QuickExamplesPanel.Children.Clear();
        foreach (string exPath in ProjectSession.GetBundledExamplePaths())
        {
            string p = exPath;
            var btn = new Button
            {
                Content = ProjectSession.FormatExampleDisplayName(p),
                Tag = p,
            };
            btn.Classes.Add("dense");
            ToolTip.SetTip(btn, System.IO.Path.GetFileName(p));
            btn.Click += OnOpenExampleClick;
            QuickExamplesPanel.Children.Add(btn);
        }
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectSession.ActivePresetKey) or nameof(ProjectSession.IsBatch))
            RefreshPresetHighlights();
        if (e.PropertyName is nameof(ProjectSession.MidiStats) or nameof(ProjectSession.HasMidi))
            RefreshMidiStats();
    }

    private void RefreshMidiStats()
    {
        if (_vm?.Session.MidiStats is not { } ms)
        {
            MidiStatTracksText.Text = "";
            MidiStatNotesText.Text = "";
            MidiStatBpmText.Text = "";
            MidiStatMeterText.Text = "";
            MidiStatDurationText.Text = "";
            return;
        }

        var culture = Loc.Instance.CurrentCulture;
        MidiStatTracksText.Text = Loc.Format("ProjectStatTracksFmt", ms.Tracks.ToString("N0", culture));
        MidiStatNotesText.Text = Loc.Format("ProjectStatNotesFmt", ms.Notes.ToString("N0", culture));
        MidiStatBpmText.Text = $"{ms.Bpm.ToString("F1", culture)} BPM";
        MidiStatMeterText.Text = ms.TimeSigText;
        MidiStatDurationText.Text = ms.DurationText;
    }

    private void OnConversionChanged(object? sender, PropertyChangedEventArgs e) => RefreshResultVisuals();

    private void RefreshPresetHighlights()
    {
        if (_vm is null) return;
        string? k = _vm.Session.ActivePresetKey;
        PresetStdBtn.Classes.Set("active", k == ProjectSession.PresetStandard);
        PresetMulti2Btn.Classes.Set("active", k == ProjectSession.PresetMulti2);
        PresetMulti3Btn.Classes.Set("active", k == ProjectSession.PresetMulti3);
        PresetRomBtn.Classes.Set("active", k == ProjectSession.PresetRomBudget);
        CustomPresetBadge.IsVisible = k is null;
        BrowseOutputBtn.Content = _vm.Session.IsBatch ? Loc.Instance["OutFolderBtn"] : Loc.Instance["Browse"];
    }

    private void RefreshResultVisuals()
    {
        if (_vm is null) return;
        var c = _vm.Conversion;
        if (c.LastFidelity is { } f)
        {
            var culture = Loc.Instance.CurrentCulture;
            double kept = f.NoteRetention * 100.0;
            ResultFidelityText.Text = Loc.Format("FidelityPill", kept.ToString("F0", culture));
            ResultFidelityBadge.Classes.Set("ok", f.NoteRetention >= 0.9);
            ResultFidelityBadge.Classes.Set("warn", f.NoteRetention is >= 0.6 and < 0.9);
            ResultFidelityBadge.Classes.Set("error", f.NoteRetention < 0.6);
            ResultFidelityBadge.IsVisible = true;

            FidelityRetentionMeter.Value = kept;
            FidelityRetentionMeter.ValueText = $"{kept.ToString("F1", culture)} %";
            FidelityPanel.IsVisible = true;
        }
        else
        {
            ResultFidelityBadge.IsVisible = false;
            FidelityPanel.IsVisible = false;
        }

        if (c.LastRelocatedBytes > 0 && c.LastRamLimit is > 0)
        {
            RamMeter.Maximum = c.LastRamLimit.Value;
            RamMeter.Value = c.LastRelocatedBytes;
            RamMeter.ValueText = c.RamText;
            RamMeter.IsVisible = true;
        }
        else
        {
            RamMeter.IsVisible = false;
        }
    }

    private void OnPresetStdClick(object? sender, RoutedEventArgs e) => _vm?.Session.ApplyPreset(ProjectSession.PresetStandard);
    private void OnPresetMulti2Click(object? sender, RoutedEventArgs e) => _vm?.Session.ApplyPreset(ProjectSession.PresetMulti2);
    private void OnPresetMulti3Click(object? sender, RoutedEventArgs e) => _vm?.Session.ApplyPreset(ProjectSession.PresetMulti3);
    private void OnPresetRomClick(object? sender, RoutedEventArgs e) => _vm?.Session.ApplyPreset(ProjectSession.PresetRomBudget);

    private void OnNewSongClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.NewStandaloneSongAsync(), "NewSong", showToast: true);
    private void OnOpenSngClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenSngAsync(), "OpenSng", showToast: true);
    private void OnOpenSidClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenSidAsync(), "OpenSid", showToast: true);
    private void OnLoadProjectClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.LoadProjectAsync(), "LoadProject", showToast: true);
    private void OnOpenExampleClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
            _vm.RunSafe(vm => vm.Actions.OpenExampleAsync(path), "OpenExample", showToast: true);
    }
    private void OnBrowseMidiClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenMidiAsync(), "OpenMidi", showToast: true);
    private void OnBrowseBatchClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenBatchFolderAsync(), "OpenBatch", showToast: true);
    private void OnBrowseOutputClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.BrowseOutputAsync(), "BrowseOutput", showToast: true);

    private void OnRamAdviceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: RamAdvice adv })
            _vm.RunSafe(vm => vm.Conversion.ApplyRamAdviceAsync(adv), "RamAdvice", showToast: true);
    }

    private void OnBatchRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BatchResultRow row }) return;
        _vm.RunSafe(async vm =>
        {
            if (!await vm.Actions.ConfirmReplaceActiveAsync()) return;
            vm.Session.SetMidiInput(row.MidiPath);
            vm.Session.OutputPath = row.Result.SngPath;
            vm.Session.ClearDirty();
            vm.ActiveWorkspace = Workspace.Tracks;
        }, "OpenBatchRow", showToast: true);
    }
}
