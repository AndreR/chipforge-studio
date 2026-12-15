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
        if (c.LastScore is { } s)
        {
            var culture = Loc.Instance.CurrentCulture;
            ResultScoreText.Text = $"{s.Total.ToString("F1", culture)} / 100 · {s.Tier}";
            ResultScoreBadge.Classes.Set("ok", s.Total >= 88);
            ResultScoreBadge.Classes.Set("accent", s.Total is >= 78 and < 88);
            ResultScoreBadge.Classes.Set("warn", s.Total is >= 65 and < 78);
            ResultScoreBadge.Classes.Set("error", s.Total < 65);
            ResultScoreBadge.IsVisible = true;

            ScorePolyMeter.Value = s.Breakdown.Polyphony; ScorePolyMeter.ValueText = $"{s.Breakdown.Polyphony.ToString("F1", culture)}/30";
            ScoreHarmMeter.Value = s.Breakdown.Harmonic; ScoreHarmMeter.ValueText = $"{s.Breakdown.Harmonic.ToString("F1", culture)}/20";
            ScoreRhyMeter.Value = s.Breakdown.RhythmPerc; ScoreRhyMeter.ValueText = $"{s.Breakdown.RhythmPerc.ToString("F1", culture)}/20";
            ScoreDurMeter.Value = s.Breakdown.Duration; ScoreDurMeter.ValueText = $"{s.Breakdown.Duration.ToString("F1", culture)}/15";
            ScoreFootMeter.Value = s.Breakdown.Footprint; ScoreFootMeter.ValueText = $"{s.Breakdown.Footprint.ToString("F1", culture)}/15";
            ScoreBreakdownPanel.IsVisible = true;
        }
        else
        {
            ResultScoreBadge.IsVisible = false;
            ScoreBreakdownPanel.IsVisible = false;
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

    private async void OnNewSongClick(object? sender, RoutedEventArgs e) { if (_vm is not null) await _vm.Actions.NewStandaloneSongAsync(); }
    private async void OnOpenSngClick(object? sender, RoutedEventArgs e) { if (_vm is not null) await _vm.Actions.OpenSngAsync(); }
    private async void OnLoadProjectClick(object? sender, RoutedEventArgs e) { if (_vm is not null) await _vm.Actions.LoadProjectAsync(); }
    private async void OnOpenExampleClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: string path })
            await _vm.Actions.OpenExampleAsync(path);
    }
    private async void OnBrowseMidiClick(object? sender, RoutedEventArgs e) { if (_vm is not null) await _vm.Actions.OpenMidiAsync(); }
    private async void OnBrowseBatchClick(object? sender, RoutedEventArgs e) { if (_vm is not null) await _vm.Actions.OpenBatchFolderAsync(); }
    private async void OnBrowseOutputClick(object? sender, RoutedEventArgs e) { if (_vm is not null) await _vm.Actions.BrowseOutputAsync(); }

    private async void OnRamAdviceClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is Button { Tag: RamAdvice adv })
            await _vm.Conversion.ApplyRamAdviceAsync(adv);
    }

    private async void OnBatchRowClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button { Tag: BatchResultRow row }) return;
        if (!await _vm.Actions.ConfirmReplaceActiveAsync()) return;
        _vm.Session.SetMidiInput(row.MidiPath);
        _vm.Session.OutputPath = row.Result.SngPath;
        _vm.Session.ClearDirty();
        _vm.ActiveWorkspace = Workspace.Tracks;
    }
}
