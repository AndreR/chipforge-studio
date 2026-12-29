using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

/// <summary>One MIDI track channel strip.</summary>
public sealed partial class TrackVm : ObservableObject
{
    private readonly TracksViewModel _owner;

    public TrackVm(TracksViewModel owner, MidiTrackSummary summary, TrackOverride ov, int position)
    {
        _owner = owner;
        Summary = summary;
        Override = ov;
        ColorBrush = Catalog.TraceBrush(position);
        GmItems = Catalog.GmItemsWithAuto(summary.DefaultProgram);
    }

    public MidiTrackSummary Summary { get; }
    public TrackOverride Override { get; }
    public IBrush ColorBrush { get; }
    public List<string> GmItems { get; }
    public int TrackIndex => Summary.TrackIndex;
    public string Name => $"{Loc.Instance["ColTrack"]} {Summary.TrackIndex}";
    public string NotesText => $"{Summary.NoteCount} {Loc.Instance["NotesUnit"]}";
    public string RangeText => Summary.NoteCount > 0
        ? $"{Catalog.NoteName(Summary.MinPitch)}–{Catalog.NoteName(Summary.MaxPitch)}"
        : "—";
    public string CompactDetailsText => Summary.NoteCount > 0
        ? $"{Summary.NoteCount} · {RangeText}"
        : "0 · —";
    public int Low => Summary.MinPitch;
    public int High => Summary.MaxPitch;
    public bool IsPercussion => Summary.IsPercussion;
    public string CoverageText => $"{(int)Math.Round(Summary.StartFrac * 100)}–{(int)Math.Round(Summary.EndFrac * 100)} %";
    public bool IsPartialCoverage => Summary.StartFrac > 0.05 || Summary.EndFrac < 0.90;
    public string TargetBadgeText => _owner.GetTargetBadgeText(this);
    public bool IsDetectedLead => _owner.DetectedLeadTrackIndex == TrackIndex && !IsMuted;
    public bool HasManualSidFont => !string.IsNullOrWhiteSpace(Override.SidFontEntryId);
    public string SidFontProposalText => _owner.GetSidFontProposalText(this);

    public bool IsMuted
    {
        get => !Override.Enabled;
        set
        {
            if (Override.Enabled == !value) return;
            _owner.ExecuteTrackEdit("Track Mute", () =>
            {
                Override.Enabled = !value;
                OnPropertyChanged();
                _owner.OnTrackEdited();
            });
        }
    }

    public bool IsSolo
    {
        get => Override.Enabled && _owner.Tracks.Count > 1 && _owner.Tracks.Where(t => t != this).All(t => !t.Override.Enabled);
        set => _owner.ToggleSolo(this);
    }

    public int ProgramIndex
    {
        get => Override.ProgramOverride.HasValue ? Override.ProgramOverride.Value + 1 : 0;
        set
        {
            if (value < 0) return;
            int? prog = value > 0 ? value - 1 : null;
            if (Override.ProgramOverride == prog) return;
            _owner.ExecuteTrackEdit("Track Program", () =>
            {
                Override.ProgramOverride = prog;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SidFontProposalText));
                _owner.OnTrackEdited();
            });
        }
    }

    public int RoleIndex
    {
        get => (int)Override.Role;
        set
        {
            if (value < 0 || (int)Override.Role == value) return;
            _owner.ExecuteTrackEdit("Track Role", () =>
            {
                Override.Role = (TrackRoleOverride)value;
                OnPropertyChanged();
                _owner.OnTrackEdited();
            });
        }
    }

    [ObservableProperty] private bool _isAuditioning;
    [ObservableProperty] private bool _isSelectedForCombo;

    public bool CanSelectForCombo => !IsPercussion && Override.Role != TrackRoleOverride.Percussion;

    partial void OnIsSelectedForComboChanged(bool value) => _owner.OnComboSelectionChanged();

    internal void RefreshState()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(NotesText));
        OnPropertyChanged(nameof(RoleIndex));
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(IsSolo));
        OnPropertyChanged(nameof(TargetBadgeText));
        OnPropertyChanged(nameof(IsDetectedLead));
        OnPropertyChanged(nameof(HasManualSidFont));
        OnPropertyChanged(nameof(SidFontProposalText));
        OnPropertyChanged(nameof(CanSelectForCombo));
    }
}

/// <summary>View model of the "Tracks" workspace.</summary>
public sealed partial class TracksViewModel : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;
    private readonly PreviewController _preview;

    public TracksViewModel(ProjectSession session, PreviewController preview)
    {
        _session = session;
        _preview = preview;
        _session.MidiLoaded += OnSessionMidiLoaded;
        _session.OptionsChanged += OnSessionOptionsChanged;
        _session.TracksChanged += OnSessionTracksChanged;
        _preview.PropertyChanged += OnPreviewPropertyChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        Rebuild();
    }

    private void OnSessionMidiLoaded() => Rebuild();

    private void OnSessionOptionsChanged()
    {
        foreach (var t in Tracks) t.RefreshState();
    }

    private void OnSessionTracksChanged()
    {
        if (!_editing) Rebuild();
    }

    private void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PreviewController.PlayingTrackIndex))
            foreach (var t in Tracks) t.IsAuditioning = _preview.PlayingTrackIndex == t.TrackIndex;
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;
        string[] nextRoles =
        [
            Loc.Instance["RoleAuto"], Loc.Instance["RoleLead"], Loc.Instance["RoleBass"],
            Loc.Instance["RoleAccompaniment"], Loc.Instance["RolePercussion"],
        ];
        for (int i = 0; i < nextRoles.Length && i < RoleNames.Count; i++)
        {
            if (RoleNames[i] != nextRoles[i])
                RoleNames[i] = nextRoles[i];
        }
        foreach (var t in Tracks) t.RefreshState();
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ComboFromSelectionButtonText));
        if (IsPickingSidFont)
        {
            OnPropertyChanged(nameof(PickerTitle));
            OnPropertyChanged(nameof(AssignButtonText));
        }
    }

    public void Dispose()
    {
        _session.MidiLoaded -= OnSessionMidiLoaded;
        _session.OptionsChanged -= OnSessionOptionsChanged;
        _session.TracksChanged -= OnSessionTracksChanged;
        _preview.PropertyChanged -= OnPreviewPropertyChanged;
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
    }

    private bool _editing;
    private bool _restoringUndo;

    private sealed record TracksUndoState(
        List<TrackOverride> TrackOverrides,
        bool UseSidFont,
        int NumSidsIndex,
        List<StrophePlanEntry> StrophePlan,
        bool ArrangementEdited,
        ProjectInstrumentsData Instruments);

    private TracksUndoState CaptureUndoState() => new(
        TrackOverrides: _session.TrackOverrides.Select(o => o.Clone()).ToList(),
        UseSidFont: _session.UseSidFont,
        NumSidsIndex: _session.NumSidsIndex,
        StrophePlan: ProjectSession.CloneStrophePlan(_session.StrophePlan),
        ArrangementEdited: _session.IsArrangementEdited,
        Instruments: PreviewAudioService.ExportProjectInstruments());

    private void RestoreUndoState(TracksUndoState state)
    {
        _restoringUndo = true;
        try
        {
            for (int i = 0; i < _session.TrackOverrides.Count && i < state.TrackOverrides.Count; i++)
            {
                var dst = _session.TrackOverrides[i];
                var src = state.TrackOverrides[i];
                dst.Enabled = src.Enabled;
                dst.ProgramOverride = src.ProgramOverride;
                dst.Role = src.Role;
                dst.SidFontEntryId = src.SidFontEntryId;
                dst.SidFontEntryName = src.SidFontEntryName;
                dst.SidFontTierKind = src.SidFontTierKind;
            }
            _session.UseSidFont = state.UseSidFont;
            _session.NumSidsIndex = state.NumSidsIndex;
            PreviewAudioService.RestoreProjectInstruments(state.Instruments);
            if (!ProjectSession.StrophePlansEqual(_session.StrophePlan, state.StrophePlan)
                || _session.IsArrangementEdited != state.ArrangementEdited)
            {
                _session.RestoreStrophePlan(state.StrophePlan, state.ArrangementEdited);
            }
            Rebuild();
            _session.NotifyTracksChanged();
            _preview.NotifySidInstrumentsRefreshed();
            _session.MarkDirty();
        }
        finally
        {
            _restoringUndo = false;
        }
    }

    internal void ExecuteTrackEdit(string label, Action mutate)
    {
        if (_restoringUndo || _session.UndoHistory.IsRestoring)
        {
            mutate();
            return;
        }
        var before = CaptureUndoState();
        mutate();
        var after = CaptureUndoState();
        _session.UndoHistory.Push(new DelegateUndoCommand(
            label,
            undo: () => RestoreUndoState(before),
            redo: () => RestoreUndoState(after)));
    }

    public ObservableCollection<TrackVm> Tracks { get; } = [];
    public ObservableCollection<string> RoleNames { get; } =
    [
        Loc.Instance["RoleAuto"], Loc.Instance["RoleLead"], Loc.Instance["RoleBass"],
        Loc.Instance["RoleAccompaniment"], Loc.Instance["RolePercussion"],
    ];
    [ObservableProperty] private TrackVm? _pickingForTrack;
    public bool IsPickingSidFont => PickingForTrack is not null;
    public string PickerTitle => PickingForTrack is { } t ? Loc.Format("TrackPickerTitle", t.Name) : "";
    public string AssignButtonText => PickingForTrack is { } t ? Loc.Format("TrackAssignSidFont", t.Name) : "";

    partial void OnPickingForTrackChanged(TrackVm? value)
    {
        OnPropertyChanged(nameof(IsPickingSidFont));
        OnPropertyChanged(nameof(PickerTitle));
        OnPropertyChanged(nameof(AssignButtonText));
    }
    public bool HasTracks => Tracks.Count > 0;
    public int? DetectedLeadTrackIndex { get; private set; }
    public int? DetectedBassTrackIndex { get; private set; }
    public string Summary => Tracks.Count == 0 ? "" : $"{Tracks.Count} · {Tracks.Sum(t => t.Summary.NoteCount)} {Loc.Instance["NotesUnit"]}";

    public int UniqueInstrumentCount => Tracks
        .Where(t => !t.IsMuted && !t.IsPercussion && t.Override.Role != TrackRoleOverride.Percussion)
        .Select(t => t.Override.ProgramOverride ?? t.Summary.DefaultProgram)
        .Distinct()
        .Count();

    public string UniqueInstrumentsText => $"{UniqueInstrumentCount} / 36 Inst.";
    public bool IsHighInstrumentPressure => UniqueInstrumentCount > 24;
    public bool IsCriticalInstrumentPressure => UniqueInstrumentCount > 36;

    private List<int> GetSelectedDistinctComboPrograms() => Tracks
        .Where(t => t.IsSelectedForCombo && t.CanSelectForCombo)
        .Select(t => Math.Clamp(t.Override.ProgramOverride ?? t.Summary.DefaultProgram, 0, 127))
        .Distinct()
        .ToList();

    public int SelectedComboTrackCount => Tracks.Count(t => t.IsSelectedForCombo && t.CanSelectForCombo);
    public bool CanCreateComboFromSelection => GetSelectedDistinctComboPrograms().Count >= 2;
    public string ComboFromSelectionButtonText => Loc.Format("TracksComboFromSelectionBtn", SelectedComboTrackCount);

    public event Action<IReadOnlyList<int>, string>? OpenComboComposerRequested;

    public void RequestComboFromSelection()
    {
        var progs = GetSelectedDistinctComboPrograms();
        if (progs.Count < 2) return;
        string suggestedName = string.Join(" + ", progs.Select(Catalog.GmShortName));
        OpenComboComposerRequested?.Invoke(progs, suggestedName);
    }

    internal void OnComboSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedComboTrackCount));
        OnPropertyChanged(nameof(CanCreateComboFromSelection));
        OnPropertyChanged(nameof(ComboFromSelectionButtonText));
    }

    private void NotifyInstrumentPressureChanged()
    {
        OnPropertyChanged(nameof(UniqueInstrumentCount));
        OnPropertyChanged(nameof(UniqueInstrumentsText));
        OnPropertyChanged(nameof(IsHighInstrumentPressure));
        OnPropertyChanged(nameof(IsCriticalInstrumentPressure));
    }

    private void RecomputeDetectedRoles()
    {
        var activeMel = Tracks
            .Where(t => !t.IsMuted && !t.IsPercussion && t.Override.Role != TrackRoleOverride.Percussion)
            .ToList();
        if (activeMel.Count == 0)
        {
            DetectedLeadTrackIndex = null;
            DetectedBassTrackIndex = null;
            return;
        }
        int maxLen = activeMel.Max(t => t.Summary.NoteCount);
        var lead = activeMel.MaxBy(t =>
            (t.Override.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
            + t.Summary.AvgPitch
            + (t.Summary.NoteCount >= 0.4 * maxLen ? 12.0 : -24.0));
        DetectedLeadTrackIndex = lead?.TrackIndex;

        var bassCand = activeMel.Where(t => t.TrackIndex != DetectedLeadTrackIndex).ToList();
        var explicitBass = bassCand.FirstOrDefault(t => t.Override.Role == TrackRoleOverride.Bass);
        if (explicitBass is not null)
        {
            DetectedBassTrackIndex = explicitBass.TrackIndex;
        }
        else if (bassCand.Count > 0)
        {
            var lowest = bassCand.MinBy(t => t.Summary.AvgPitch);
            DetectedBassTrackIndex = lowest is not null && (activeMel.Count >= 3 || lowest.Summary.AvgPitch < 57.0)
                ? lowest.TrackIndex
                : null;
        }
        else
        {
            DetectedBassTrackIndex = null;
        }
    }

    internal string GetSidFontProposalText(TrackVm t)
    {
        if (!string.IsNullOrWhiteSpace(t.Override.SidFontEntryId))
        {
            string name = t.Override.SidFontEntryName ?? t.Override.SidFontEntryId!;
            string tier = string.IsNullOrWhiteSpace(t.Override.SidFontTierKind) ? "" : $" ({t.Override.SidFontTierKind})";
            return Loc.Format("ProposalManualFmt", name, tier);
        }

        if (!_session.UseSidFont || _session.ActiveSidFontStack is not { Packs.Count: > 0 } stack)
            return Loc.Instance["ProposalFallbackClassicGm"];

        int prog = t.Override.ProgramOverride ?? t.Summary.DefaultProgram;
        SidFontResolvedCell? resolved = t.IsPercussion
            ? stack.ResolveGmPercussion(36, "mid", "retrigger", _session.Multispeed)
            : stack.ResolveGmProgram(prog, "mid", "long", "mid", "retrigger", _session.Multispeed);

        if (resolved is null)
            return Loc.Instance["ProposalFallbackClassicGm"];

        var chipModels = Enumerable.Repeat(_session.Is6581 ? "6581" : "8580", Math.Max(1, _session.NumSids)).ToArray();
        var sel = SidFontStack.SelectBestTier(
            resolved.Cell,
            _session.VoiceCount,
            chipModels,
            filterAllowed: true,
            maxWtRows: 16);
        string packName = Path.GetFileNameWithoutExtension(resolved.SourcePack.Manifest.Name ?? resolved.SourcePack.Manifest.Id ?? "SidFont");
        string tierPart = sel is not null ? $" ({sel.Tier.Kind})" : "";
        return $"Auto → {packName} · {resolved.Entry.Name}{tierPart}";
    }

    public void AssignSidFontToPickingTrack(SidFontViewModel sidFontVm)
    {
        if (PickingForTrack is not { } t || sidFontVm.SelectedEntry is not { } entryItem)
            return;
        ExecuteTrackEdit("Assign SidFont", () =>
        {
            if (!_session.UseSidFont)
                _session.UseSidFont = true;
            if (sidFontVm.ActiveTier is { } tier && tier.Chips.Count > _session.NumSids)
                _session.NumSidsIndex = Math.Clamp(tier.Chips.Count - 1, 0, 2);

            t.Override.SidFontEntryId = entryItem.Entry.Id;
            t.Override.SidFontEntryName = entryItem.Entry.Name;
            t.Override.SidFontTierKind = sidFontVm.ActiveTier?.Kind;

            if (PreviewAudioService.IsAutoAllocationSuppressed && sidFontVm.ActiveTier is { } activeTier)
            {
                var imported = PreviewAudioService.ImportOrReplaceFromSidFontTier(activeTier, entryItem.Entry.Name);
                if (imported is not null && _session.StrophePlan.Count > 0)
                {
                    bool isLead = t.TrackIndex == DetectedLeadTrackIndex || t.Override.Role == TrackRoleOverride.Lead;
                    foreach (var sp in _session.StrophePlan)
                    {
                        if (isLead)
                            sp.LeadSidInstrumentId = imported.Id;
                        foreach (var slot in sp.AccompanimentSlots)
                        {
                            if (slot.SourceTrackIndex == t.TrackIndex)
                                slot.SidInstrumentId = imported.Id;
                        }
                    }
                    _session.MarkArrangementEdited();
                }
            }

            t.RefreshState();
            PickingForTrack = null;
            OnTrackEdited();
        });
    }

    public void ClearTrackSidFont(TrackVm t)
    {
        ExecuteTrackEdit("Clear SidFont", () =>
        {
            t.Override.SidFontEntryId = null;
            t.Override.SidFontEntryName = null;
            t.Override.SidFontTierKind = null;
            t.RefreshState();
            OnTrackEdited();
        });
    }

    internal string GetTargetBadgeText(TrackVm t)
    {
        if (t.IsMuted) return Loc.Instance["TargetMuted"];
        if (t.IsPercussion || t.Override.Role == TrackRoleOverride.Percussion) return "→ percussion";
        if (t.TrackIndex == DetectedLeadTrackIndex) return "→ Lead";
        if (t.TrackIndex == DetectedBassTrackIndex || t.Override.Role == TrackRoleOverride.Bass) return "→ bass";
        return "→ discantus";
    }

    private void Rebuild()
    {
        Tracks.Clear();
        for (int i = 0; i < _session.TrackSummaries.Count && i < _session.TrackOverrides.Count; i++)
            Tracks.Add(new TrackVm(this, _session.TrackSummaries[i], _session.TrackOverrides[i], i));
        RecomputeDetectedRoles();
        foreach (var t in Tracks) t.RefreshState();
        OnPropertyChanged(nameof(HasTracks));
        OnPropertyChanged(nameof(Summary));
        NotifyInstrumentPressureChanged();
        OnComboSelectionChanged();
    }

    internal void OnTrackEdited()
    {
        RecomputeDetectedRoles();
        foreach (var t in Tracks) t.RefreshState();
        NotifyInstrumentPressureChanged();
        OnComboSelectionChanged();
        _editing = true;
        try { _session.NotifyTracksChanged(); }
        finally { _editing = false; }
    }

    internal void ToggleSolo(TrackVm track)
    {
        ExecuteTrackEdit("Track Solo", () =>
        {
            bool allOthersDisabled = Tracks.Where(t => t != track).All(t => !t.Override.Enabled);
            foreach (var t in Tracks)
                t.Override.Enabled = allOthersDisabled || t == track;
            OnTrackEdited();
        });
    }

    public void EnableAll()
    {
        ExecuteTrackEdit("Enable All Tracks", () =>
        {
            foreach (var t in Tracks) t.Override.Enabled = true;
            OnTrackEdited();
        });
    }

    public async Task Audition(TrackVm track)
    {
        try { await _preview.ToggleTrackAuditionAsync(track.TrackIndex); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Track audition failed: {ex.Message}"); }
    }
}
