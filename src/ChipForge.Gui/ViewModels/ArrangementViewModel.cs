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

/// <summary>An original MIDI voice row (either Lead or a secondary MIDI track) inside a strophe.</summary>
public sealed partial class MidiVoiceVm : ObservableObject
{
    private readonly ArrangementViewModel _owner;
    private readonly StrophePlanEntry _entry;

    public MidiVoiceVm(
        ArrangementViewModel owner,
        StrophePlanEntry entry,
        StropheAccompanimentSlot? slot,
        string trackTitle,
        string metaBadge,
        IBrush colorBrush,
        bool isLead)
    {
        _owner = owner;
        _entry = entry;
        Slot = slot;
        TrackTitle = trackTitle;
        MetaBadge = metaBadge;
        ColorBrush = colorBrush;
        IsLead = isLead;
    }

    public StropheAccompanimentSlot? Slot { get; }
    public bool IsLead { get; }
    public string TrackTitle { get; }
    public string MetaBadge { get; }
    public IBrush ColorBrush { get; }
    public List<string> InstrumentItems => _owner.InstrumentItems;
    public string SidFontProposalText => _owner.GetMidiVoiceSidFontProposalText(this);
    public int? SidInstrumentId => IsLead ? _entry.LeadSidInstrumentId : Slot?.SidInstrumentId;

    public bool IsMuted
    {
        get => IsLead ? _entry.LeadMuted : (Slot?.Muted ?? false);
        set
        {
            if (IsMuted == value) return;
            _owner.ExecuteWithUndo("Arrangement Mute", () =>
            {
                if (IsLead) _entry.LeadMuted = value;
                else if (Slot is not null) Slot.Muted = value;
                OnPropertyChanged();
                _owner.OnSlotMuteChanged();
            });
        }
    }

    public bool IsSolo
    {
        get => _owner.IsMidiVoiceSolo(this);
        set => _owner.SetMidiVoiceSolo(this, value);
    }

    public int InstrumentIndex
    {
        get => ArrangementViewModel.FindInstrumentIndex(SidInstrumentId);
        set
        {
            if (_owner._suppressInstrumentIndexSet || value < 0) return;
            int? id = ArrangementViewModel.InstrumentIdAt(value);
            if (SidInstrumentId == id) return;
            _owner.ExecuteWithUndo("Arrangement Instrument", () =>
            {
                if (IsLead) _entry.LeadSidInstrumentId = id;
                else if (Slot is not null) Slot.SidInstrumentId = id;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SidFontProposalText));
                _owner.OnEdited();
            });
        }
    }

    public int OctaveShift
    {
        get => IsLead ? _entry.LeadOctaveShift : (Slot?.OctaveShift ?? 0);
        set
        {
            int v = Math.Clamp(value, -2, 2);
            if (OctaveShift == v) return;
            _owner.ExecuteWithUndo("Arrangement Octave", () =>
            {
                if (IsLead) _entry.LeadOctaveShift = v;
                else if (Slot is not null) Slot.OctaveShift = v;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public double Dynamics
    {
        get => IsLead ? _entry.LeadDynamicsScale : (Slot?.DynamicsScale ?? 1.0);
        set
        {
            double v = Math.Round(Math.Clamp(value, 0.5, 1.25), 2);
            if (Math.Abs(Dynamics - v) < 0.0001) return;
            _owner.ExecuteWithUndo("Arrangement Dynamics", () =>
            {
                if (IsLead) _entry.LeadDynamicsScale = v;
                else if (Slot is not null) Slot.DynamicsScale = v;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public int OrnamentLevel
    {
        get => Math.Clamp(IsLead ? _entry.LeadOrnamentLevel : (Slot?.OrnamentLevel ?? 0), 0, 3);
        set
        {
            int v = Math.Clamp(value, 0, 3);
            if (OrnamentLevel == v) return;
            _owner.ExecuteWithUndo("Arrangement Ornament", () =>
            {
                if (IsLead) _entry.LeadOrnamentLevel = v;
                else if (Slot is not null) Slot.OrnamentLevel = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasOrnament));
                OnPropertyChanged(nameof(OrnamentBadge));
                OnPropertyChanged(nameof(OrnamentTooltip));
                _owner.OnEdited();
            });
        }
    }

    public bool HasOrnament => OrnamentLevel > 0;
    public string OrnamentBadge => OrnamentLevel switch { 1 => "I", 2 => "II", >= 3 => "III", _ => "—" };
    public string OrnamentTooltip
    {
        get
        {
            string lvl = OrnamentLevel switch
            {
                1 => Loc.Instance["OrnSubtle"],
                2 => Loc.Instance["OrnMedium"],
                >= 3 => Loc.Instance["OrnRich"],
                _ => Loc.Instance["OrnOff"]
            };
            return $"{Loc.Instance["Ornament"]}: {lvl} — {Loc.Instance["OrnamentTip"]}";
        }
    }

    public void CycleOrnament() => OrnamentLevel = (OrnamentLevel + 1) % 4;

    public int StereoPan
    {
        get => Math.Clamp(IsLead ? _entry.LeadStereoPan : (Slot?.StereoPan ?? 0), 0, 3);
        set
        {
            int v = Math.Clamp(value, 0, 3);
            if (StereoPan == v) return;
            _owner.ExecuteWithUndo("Arrangement Pan", () =>
            {
                if (IsLead) _entry.LeadStereoPan = v;
                else if (Slot is not null) Slot.StereoPan = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasStereoPan));
                OnPropertyChanged(nameof(PanBadge));
                OnPropertyChanged(nameof(PanTooltip));
                _owner.OnEdited();
            });
        }
    }

    public bool HasStereoPan => StereoPan > 0;
    public string PanBadge => StereoPan switch { 1 => "L", 2 => "C", 3 => "R", _ => "·" };
    public string PanTooltip => $"{Loc.Instance["ColPan"]}: {ArrangementViewModel.FormatPanName(StereoPan)} — {Loc.Instance["PanCycleTip"]}";

    public void CyclePan()
    {
        int next = (StereoPan + 1) % 4;
        if (next == 2 && _owner.NumSids < 3) next = 3;
        StereoPan = next;
    }

    internal void NotifyMuteSoloChanged()
    {
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(IsSolo));
    }

    internal void RefreshLists()
    {
        _owner._suppressInstrumentIndexSet = true;
        try
        {
            OnPropertyChanged(nameof(InstrumentItems));
            OnPropertyChanged(nameof(SidFontProposalText));
            OnPropertyChanged(nameof(InstrumentIndex));
            OnPropertyChanged(nameof(OrnamentTooltip));
            OnPropertyChanged(nameof(PanTooltip));
        }
        finally
        {
            _owner._suppressInstrumentIndexSet = false;
        }
    }
}

/// <summary>Accompaniment slot strip inside a strophe.</summary>
public sealed partial class SlotVm : ObservableObject
{
    private readonly ArrangementViewModel _owner;

    public SlotVm(ArrangementViewModel owner, StropheAccompanimentSlot slot)
    {
        _owner = owner;
        Slot = slot;
    }

    public StropheAccompanimentSlot Slot { get; }
    public IBrush RoleBrush => Catalog.RoleBrush(Slot.RoleId);
    public List<string> SourceItems => _owner.SourceItems;
    public List<string> InstrumentItems => _owner.InstrumentItems;

    public bool IsMuted
    {
        get => Slot.Muted;
        set
        {
            if (Slot.Muted == value) return;
            _owner.ExecuteWithUndo("Slot Mute", () =>
            {
                Slot.Muted = value;
                OnPropertyChanged();
                _owner.OnSlotMuteChanged();
            });
        }
    }

    public bool IsSolo
    {
        get => _owner.IsSlotSolo(this);
        set => _owner.SetSlotSolo(this, value);
    }

    public int OrnamentLevel
    {
        get => Math.Clamp(Slot.OrnamentLevel, 0, 3);
        set
        {
            int v = Math.Clamp(value, 0, 3);
            if (Slot.OrnamentLevel == v) return;
            _owner.ExecuteWithUndo("Slot Ornament", () =>
            {
                Slot.OrnamentLevel = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Ornament));
                OnPropertyChanged(nameof(HasOrnament));
                OnPropertyChanged(nameof(OrnamentBadge));
                OnPropertyChanged(nameof(OrnamentTooltip));
                _owner.OnEdited();
            });
        }
    }

    public bool Ornament
    {
        get => Slot.OrnamentLevel > 0;
        set => OrnamentLevel = value ? Math.Max(1, Slot.OrnamentLevel) : 0;
    }

    public bool HasOrnament => Slot.OrnamentLevel > 0;

    public string OrnamentBadge => Slot.OrnamentLevel switch
    {
        1 => "I",
        2 => "II",
        >= 3 => "III",
        _ => "—"
    };

    public string OrnamentTooltip
    {
        get
        {
            string lvl = Slot.OrnamentLevel switch
            {
                1 => Loc.Instance["OrnSubtle"],
                2 => Loc.Instance["OrnMedium"],
                >= 3 => Loc.Instance["OrnRich"],
                _ => Loc.Instance["OrnOff"]
            };
            return $"{Loc.Instance["Ornament"]}: {lvl} — {Loc.Instance["SlotOrnTip"]}";
        }
    }

    public void CycleOrnament() => OrnamentLevel = (OrnamentLevel + 1) % 4;

    public int StereoPan
    {
        get => Math.Clamp(Slot.StereoPan, 0, 3);
        set
        {
            int v = Math.Clamp(value, 0, 3);
            if (Slot.StereoPan == v) return;
            _owner.ExecuteWithUndo("Slot Pan", () =>
            {
                Slot.StereoPan = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasStereoPan));
                OnPropertyChanged(nameof(PanBadge));
                OnPropertyChanged(nameof(PanTooltip));
                _owner.OnEdited();
            });
        }
    }

    public bool HasStereoPan => Slot.StereoPan > 0;

    public string PanBadge => Slot.StereoPan switch
    {
        1 => "L",
        2 => "C",
        3 => "R",
        _ => "·"
    };

    public string PanTooltip => $"{Loc.Instance["ColPan"]}: {ArrangementViewModel.FormatPanName(Slot.StereoPan)} — {Loc.Instance["PanCycleTip"]}";

    public void CyclePan()
    {
        int next = (StereoPan + 1) % 4;
        if (next == 2 && _owner.NumSids < 3) next = 3; // 2x SID has only L (SID 1) and R (SID 2)
        StereoPan = next;
    }

    public double Activity
    {
        get => Slot.ActivityScale;
        set
        {
            double v = Math.Round(Math.Clamp(value, 0.25, 1.50), 2);
            if (Math.Abs(Slot.ActivityScale - v) < 0.0001) return;
            _owner.ExecuteWithUndo("Slot Activity", () =>
            {
                Slot.ActivityScale = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ActivityLabel));
                _owner.OnEdited();
            });
        }
    }

    public string ActivityLabel => Slot.ActivityScale switch
    {
        < 0.55 => Loc.Instance["ActSparse"],
        < 0.85 => Loc.Instance["ActCalm"],
        <= 1.15 => Loc.Instance["ActNormal"],
        < 1.35 => Loc.Instance["ActLively"],
        _ => Loc.Instance["ActBusy"]
    };

    internal void NotifyMuteSoloChanged()
    {
        OnPropertyChanged(nameof(IsMuted));
        OnPropertyChanged(nameof(IsSolo));
    }

    public int RoleIndex
    {
        get => Math.Max(0, Array.IndexOf(Catalog.AccompRoles, Slot.RoleId));
        set
        {
            if (value < 0 || value >= Catalog.AccompRoles.Length || Slot.RoleId == Catalog.AccompRoles[value]) return;
            _owner.ExecuteWithUndo("Slot Role", () =>
            {
                Slot.RoleId = Catalog.AccompRoles[value];
                Slot.ProgramOverride = Slot.RoleId switch
                {
                    "bordun" => 46,
                    "discantus" => 73,
                    "bass" => 42,
                    "percussion" => 47,
                    "arpeggio" => 24,
                    "organum" => 19,
                    _ => Slot.ProgramOverride
                };
                OnPropertyChanged();
                OnPropertyChanged(nameof(RoleBrush));
                _owner.OnEdited();
            });
        }
    }

    public int SourceIndex
    {
        get => Slot.SourceTrackIndex is { } st ? Math.Max(0, _owner.TrackIndices.IndexOf(st) + 1) : 0;
        set
        {
            if (_owner._suppressInstrumentIndexSet || value < 0) return;
            int? src = value > 0 && value - 1 < _owner.TrackIndices.Count ? _owner.TrackIndices[value - 1] : null;
            if (Slot.SourceTrackIndex == src) return;
            _owner.ExecuteWithUndo("Slot Source", () =>
            {
                Slot.SourceTrackIndex = src;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public int InstrumentIndex
    {
        get => ArrangementViewModel.FindInstrumentIndex(Slot.SidInstrumentId);
        set
        {
            if (_owner._suppressInstrumentIndexSet || value < 0) return;
            int? id = ArrangementViewModel.InstrumentIdAt(value);
            if (Slot.SidInstrumentId == id) return;
            _owner.ExecuteWithUndo("Slot Instrument", () =>
            {
                Slot.SidInstrumentId = id;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public int OctaveShift
    {
        get => Slot.OctaveShift;
        set
        {
            int v = Math.Clamp(value, -2, 2);
            if (Slot.OctaveShift == v) return;
            _owner.ExecuteWithUndo("Slot Octave", () =>
            {
                Slot.OctaveShift = v;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public double Dynamics
    {
        get => Slot.DynamicsScale;
        set
        {
            double v = Math.Round(Math.Clamp(value, 0.5, 1.25), 2);
            if (Math.Abs(Slot.DynamicsScale - v) < 0.0001) return;
            _owner.ExecuteWithUndo("Slot Dynamics", () =>
            {
                Slot.DynamicsScale = v;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    internal void RefreshLists()
    {
        _owner._suppressInstrumentIndexSet = true;
        try
        {
            OnPropertyChanged(nameof(SourceItems));
            OnPropertyChanged(nameof(InstrumentItems));
            OnPropertyChanged(nameof(SourceIndex));
            OnPropertyChanged(nameof(InstrumentIndex));
            OnPropertyChanged(nameof(ActivityLabel));
        }
        finally
        {
            _owner._suppressInstrumentIndexSet = false;
        }
    }
}

/// <summary>A strophe block in the overview lane plus its lead settings.</summary>
public sealed partial class StropheVm : ObservableObject
{
    private readonly ArrangementViewModel _owner;

    public StropheVm(ArrangementViewModel owner, StrophePlanEntry entry, int position)
    {
        _owner = owner;
        Entry = entry;
        Position = position;
    }

    public StrophePlanEntry Entry { get; }
    public int Position { get; }
    public string Title => Loc.Format("StropheTitleFmt", Position + 1);
    public string ShortTitle => $"S{Position + 1}";
    public int ActiveVoiceCount => (Entry.LeadMuted ? 0 : 1) + Entry.AccompanimentSlots.Count(a => !a.Muted);
    public string VoiceBudgetText => $"{ActiveVoiceCount}/{_owner.SidVoiceLimit}";
    public bool IsOverVoiceBudget => ActiveVoiceCount > _owner.SidVoiceLimit;
    public string Summary => Entry.LeadMuted
        ? $"0 + {Entry.AccompanimentSlots.Count(a => !a.Muted)}"
        : $"Lead + {Entry.AccompanimentSlots.Count(a => !a.Muted)}";
    public IEnumerable<IBrush> LaneBrushes => Entry.AccompanimentSlots.Select(s => s.Muted ? (IBrush)Brushes.Transparent : Catalog.RoleBrush(s.RoleId));
    public IEnumerable<StropheLane> Lanes =>
        new[] { new StropheLane("Lead", Entry.LeadSidInstrumentId is { } id ? ArrangementViewModel.InstrumentName(id) : "Auto", Catalog.TraceBrush(0), Entry.LeadMuted) }
        .Concat(Entry.AccompanimentSlots.Select(s => new StropheLane(
            s.SourceTrackIndex is { } trk ? $"{Loc.Instance["ColTrack"]} {trk}" : s.RoleId,
            s.SidInstrumentId is { } sid ? ArrangementViewModel.InstrumentName(sid) : s.ProgramOverride is { } p ? Catalog.GmShortName(p) : "Auto",
            s.SourceTrackIndex is { } ti ? Catalog.TraceBrush(ti) : Catalog.RoleBrush(s.RoleId), s.Muted)));

    [ObservableProperty] private bool _isSelected;

    public bool LeadMuted
    {
        get => Entry.LeadMuted;
        set
        {
            if (Entry.LeadMuted == value) return;
            _owner.ExecuteWithUndo("Lead Mute", () =>
            {
                Entry.LeadMuted = value;
                OnPropertyChanged();
                _owner.OnSlotMuteChanged();
            });
        }
    }

    public int LeadInstrumentIndex
    {
        get => ArrangementViewModel.FindInstrumentIndex(Entry.LeadSidInstrumentId);
        set
        {
            if (_owner._suppressInstrumentIndexSet || value < 0) return;
            int? id = ArrangementViewModel.InstrumentIdAt(value);
            if (Entry.LeadSidInstrumentId == id) return;
            _owner.ExecuteWithUndo("Lead Instrument", () =>
            {
                Entry.LeadSidInstrumentId = id;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public int LeadOctave
    {
        get => Entry.LeadOctaveShift;
        set
        {
            int v = Math.Clamp(value, -2, 2);
            if (Entry.LeadOctaveShift == v) return;
            _owner.ExecuteWithUndo("Lead Octave", () =>
            {
                Entry.LeadOctaveShift = v;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public double LeadDynamics
    {
        get => Entry.LeadDynamicsScale;
        set
        {
            double v = Math.Round(Math.Clamp(value, 0.5, 1.25), 2);
            if (Math.Abs(Entry.LeadDynamicsScale - v) < 0.0001) return;
            _owner.ExecuteWithUndo("Lead Dynamics", () =>
            {
                Entry.LeadDynamicsScale = v;
                OnPropertyChanged();
                _owner.OnEdited();
            });
        }
    }

    public int LeadOrnamentLevel
    {
        get => Math.Clamp(Entry.LeadOrnamentLevel, 0, 3);
        set
        {
            int v = Math.Clamp(value, 0, 3);
            if (Entry.LeadOrnamentLevel == v) return;
            _owner.ExecuteWithUndo("Lead Ornament", () =>
            {
                Entry.LeadOrnamentLevel = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Ornament));
                _owner.OnEdited();
            });
        }
    }

    public bool Ornament
    {
        get => Entry.EnableOrnament;
        set => LeadOrnamentLevel = value ? Math.Max(1, Entry.LeadOrnamentLevel) : 0;
    }

    public int LeadStereoPan
    {
        get => Math.Clamp(Entry.LeadStereoPan, 0, 3);
        set
        {
            int v = Math.Clamp(value, 0, 3);
            if (Entry.LeadStereoPan == v) return;
            _owner.ExecuteWithUndo("Lead Pan", () =>
            {
                Entry.LeadStereoPan = v;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasLeadStereoPan));
                OnPropertyChanged(nameof(LeadPanBadge));
                OnPropertyChanged(nameof(LeadPanTooltip));
                _owner.OnEdited();
            });
        }
    }

    public bool HasLeadStereoPan => Entry.LeadStereoPan > 0;
    public string LeadPanBadge => Entry.LeadStereoPan switch { 1 => "L", 2 => "C", 3 => "R", _ => "·" };
    public string LeadPanTooltip => $"{Loc.Instance["ColPan"]}: {ArrangementViewModel.FormatPanName(Entry.LeadStereoPan)} — {Loc.Instance["PanCycleTip"]}";

    public void CycleLeadPan()
    {
        int next = (LeadStereoPan + 1) % 4;
        if (next == 2 && _owner.NumSids < 3) next = 3;
        LeadStereoPan = next;
    }

    internal void RefreshSummary()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(ActiveVoiceCount));
        OnPropertyChanged(nameof(VoiceBudgetText));
        OnPropertyChanged(nameof(IsOverVoiceBudget));
        OnPropertyChanged(nameof(LeadMuted));
        OnPropertyChanged(nameof(Ornament));
        OnPropertyChanged(nameof(LeadOrnamentLevel));
        OnPropertyChanged(nameof(Lanes));
        OnPropertyChanged(nameof(LaneBrushes));
        OnPropertyChanged(nameof(LeadInstrumentIndex));
    }
}

public sealed record StropheLane(string Role, string Instrument, IBrush Brush, bool Muted)
{
    public double Opacity => Muted ? 0.58 : 1.0;
    public string Text => $"{Role} · {Instrument}";
}

/// <summary>View model of the "Arrangement" workspace (strophes & accompaniment).</summary>
public sealed partial class ArrangementViewModel : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;
    private readonly PreviewController? _preview;
    internal bool _suppressInstrumentIndexSet;
    private bool _restoringUndo;

    private sealed record ArrangementUndoState(
        List<StrophePlanEntry> Plan,
        int StrophesIndex,
        bool ArrangementEdited,
        int SelectedIndex,
        ProjectInstrumentsData? Instruments = null);

    private ArrangementUndoState CaptureUndoState(bool includeInstruments = false) => new(
        Plan: ProjectSession.CloneStrophePlan(_session.StrophePlan),
        StrophesIndex: _session.StrophesIndex,
        ArrangementEdited: _session.IsArrangementEdited,
        SelectedIndex: Selected?.Position ?? 0,
        Instruments: includeInstruments ? PreviewAudioService.ExportProjectInstruments() : null);

    private void RestoreUndoState(ArrangementUndoState state)
    {
        _restoringUndo = true;
        try
        {
            if (state.Instruments is not null)
                PreviewAudioService.RestoreProjectInstruments(state.Instruments);
            _session.RestoreStrophePlan(state.Plan, state.ArrangementEdited, state.StrophesIndex);
            if (state.Instruments is not null)
            {
                RefreshInstrumentItems();
                _preview?.NotifySidInstrumentsRefreshed();
            }
            if (Strophes.Count > 0)
                Selected = Strophes[Math.Clamp(state.SelectedIndex, 0, Strophes.Count - 1)];
            _session.MarkDirty();
        }
        finally
        {
            _restoringUndo = false;
        }
    }

    internal void ExecuteWithUndo(string label, Action mutate, bool includeInstruments = false)
    {
        if (_restoringUndo || _session.UndoHistory.IsRestoring)
        {
            mutate();
            return;
        }
        var before = CaptureUndoState(includeInstruments);
        mutate();
        var after = CaptureUndoState(includeInstruments);
        _session.UndoHistory.Push(new DelegateUndoCommand(
            label,
            undo: () => RestoreUndoState(before),
            redo: () => RestoreUndoState(after)));
    }

    public ArrangementViewModel(ProjectSession session, PreviewController? preview = null)
    {
        _session = session;
        _preview = preview;
        _session.StrophePlanReplaced += Rebuild;
        _session.MidiLoaded += OnSessionMidiLoaded;
        _session.TracksChanged += OnSessionTracksChanged;
        _session.PropertyChanged += OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        OrnamentLevelItems = BuildOrnamentLevelItems();
        Rebuild();
    }

    private void OnSessionMidiLoaded()
    {
        RefreshSources();
        OnPropertyChanged(nameof(ShowMidiLoadedNoPlan));
    }

    private void OnSessionTracksChanged()
    {
        RefreshLeadSourceSummary();
        _suppressInstrumentIndexSet = true;
        try { PopulateSelectedStropheLists(Selected); }
        finally { _suppressInstrumentIndexSet = false; }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectSession.NumSidsIndex) or nameof(ProjectSession.VoiceCount))
        {
            OnPropertyChanged(nameof(SidVoiceLimit));
            foreach (var s in Strophes) s.RefreshSummary();
        }
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;
        string offText = Loc.Instance["StrophesOff"];
        if (StrophesItems[1] != offText)
        {
            StrophesItems[1] = offText;
            _session.RefreshStrophesIndexBinding();
        }
        OrnamentLevelItems = BuildOrnamentLevelItems();
        RefreshInstrumentItems();
        RefreshSources();
        foreach (var s in Strophes) s.RefreshSummary();
        foreach (var mv in MidiVoices) mv.RefreshLists();
        foreach (var s in Slots) s.RefreshLists();
    }

    public void Dispose()
    {
        _session.StrophePlanReplaced -= Rebuild;
        _session.MidiLoaded -= OnSessionMidiLoaded;
        _session.TracksChanged -= OnSessionTracksChanged;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
    }

    public ObservableCollection<StropheVm> Strophes { get; } = [];
    public ObservableCollection<MidiVoiceVm> MidiVoices { get; } = [];
    public ObservableCollection<SlotVm> Slots { get; } = [];
    public List<string> RoleItems { get; } = [.. Catalog.AccompRoles];
    public ObservableCollection<string> StrophesItems { get; } =
        ["Auto", Loc.Instance["StrophesOff"], "2", "3", "4", "5", "6"];
    [ObservableProperty] private List<string> _ornamentLevelItems = [];
    [ObservableProperty] private StropheVm? _selected;
    [ObservableProperty] private List<string> _sourceItems = ["Auto"];
    [ObservableProperty] private List<string> _instrumentItems = [Loc.Instance["ArrangementAutoSidFontTrack"]];
    [ObservableProperty] private bool _showMidiTracks;
    [ObservableProperty] private string _leadSourceSummary = "";

    public List<int> TrackIndices { get; private set; } = [];
    public int NumSids => _session.NumSids;
    public int SidVoiceLimit => _session.VoiceCount;

    internal static string FormatPanName(int pan) => pan switch
    {
        1 => Loc.Instance["PanLeft"],
        2 => Loc.Instance["PanCenter"],
        3 => Loc.Instance["PanRight"],
        _ => Loc.Instance["PanAuto"]
    };
    public bool HasPlan => Strophes.Count > 0;
    public bool ShowMidiLoadedNoPlan => _session.HasMidi && !HasPlan;
    public bool CanDeleteStrophe => Strophes.Count > 1;
    public bool CanMoveLeft => Selected is { Position: > 0 };
    public bool CanMoveRight => Selected is not null && Selected.Position < Strophes.Count - 1;

    /// <summary>Raised when the user wants to edit a SID instrument (switch to Synth workspace).</summary>
    public event Action<int?>? EditInstrumentRequested;

    /// <summary>Raised when the user wants to compose a combo instrument from a strophe's melodic programs.</summary>
    public event Action<IReadOnlyList<int>, string>? OpenComboComposerRequested;

    public void RequestComboForStrophe(StropheVm strophe)
    {
        var programs = new List<int>();
        if (!strophe.Entry.LeadMuted)
        {
            var activeTracks = _session.TrackSummaries
                .Select((s, i) => (Summary: s, Override: i < _session.TrackOverrides.Count ? _session.TrackOverrides[i] : null))
                .Where(x => (x.Override is null || x.Override.Enabled) && !x.Summary.IsPercussion && x.Override?.Role != TrackRoleOverride.Percussion)
                .ToList();
            if (activeTracks.Count > 0)
            {
                int maxLen = activeTracks.Max(x => x.Summary.NoteCount);
                var lead = activeTracks.MaxBy(x =>
                    (x.Override?.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
                    + x.Summary.AvgPitch
                    + (x.Summary.NoteCount >= 0.4 * maxLen ? 12.0 : -24.0));
                programs.Add(Math.Clamp(lead.Override?.ProgramOverride ?? lead.Summary.DefaultProgram, 0, 127));
            }
        }

        foreach (var slot in strophe.Entry.AccompanimentSlots)
        {
            if (slot.Muted) continue;
            if (slot.SourceTrackIndex is { } trkIdx)
            {
                int pos = _session.TrackSummaries.FindIndex(t => t.TrackIndex == trkIdx);
                var sum = pos >= 0 ? _session.TrackSummaries[pos] : null;
                if (sum is { IsPercussion: true }) continue;
                var ov = pos >= 0 && pos < _session.TrackOverrides.Count ? _session.TrackOverrides[pos] : null;
                if (ov?.Role == TrackRoleOverride.Percussion) continue;
                int prog = slot.ProgramOverride ?? ov?.ProgramOverride ?? sum?.DefaultProgram ?? 73;
                programs.Add(Math.Clamp(prog, 0, 127));
            }
            else if (slot.ProgramOverride is { } slotProg)
            {
                programs.Add(Math.Clamp(slotProg, 0, 127));
            }
        }

        var distinct = programs.Distinct().ToList();
        if (distinct.Count == 0)
            distinct.AddRange([0, 48]);

        string suggestedName = $"{strophe.Title}: {string.Join(" + ", distinct.Select(Catalog.GmShortName))}";
        OpenComboComposerRequested?.Invoke(distinct, suggestedName);
    }

    private static List<string> BuildOrnamentLevelItems() =>
        [Loc.Instance["OrnOff"], Loc.Instance["OrnSubtle"], Loc.Instance["OrnMedium"], Loc.Instance["OrnRich"]];

    // ── instrument lookups (PreviewAudioService holds the current SID instrument list) ──
    internal static int FindInstrumentIndex(int? id)
    {
        if (id is not { } v) return 0;
        int idx = PreviewAudioService.LastSidInstruments.FindIndex(i => i.Id == v);
        return idx >= 0 ? idx + 1 : 0;
    }

    internal static int? InstrumentIdAt(int comboIndex) =>
        comboIndex > 0 && comboIndex - 1 < PreviewAudioService.LastSidInstruments.Count
            ? PreviewAudioService.LastSidInstruments[comboIndex - 1].Id
            : null;

    internal static string InstrumentName(int id) =>
        PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == id)?.Name ?? $"#{id:D2}";

    internal string GetMidiVoiceSidFontProposalText(MidiVoiceVm m)
    {
        if (m.InstrumentIndex > 0 && m.InstrumentIndex < InstrumentItems.Count)
            return $"SID → {InstrumentItems[m.InstrumentIndex]}";

        int? trkIdx = m.Slot?.SourceTrackIndex;
        if (!trkIdx.HasValue && m.IsLead && _session.TrackSummaries.Count > 0)
        {
            var mel = _session.TrackSummaries
                .Where(s => !s.IsPercussion && (_session.TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex)?.Enabled ?? true))
                .ToList();
            if (mel.Count > 0)
            {
                int maxNotes = mel.Max(s => s.NoteCount);
                trkIdx = mel.MaxBy(s =>
                {
                    var ov = _session.TrackOverrides.FirstOrDefault(o => o.TrackIndex == s.TrackIndex);
                    return (ov?.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
                        + s.AvgPitch
                        + (s.NoteCount >= 0.4 * maxNotes ? 12.0 : -24.0);
                })?.TrackIndex;
            }
        }

        var trkOv = trkIdx.HasValue ? _session.TrackOverrides.FirstOrDefault(o => o.TrackIndex == trkIdx.Value) : null;
        if (!string.IsNullOrWhiteSpace(trkOv?.SidFontEntryId))
        {
            string name = trkOv.SidFontEntryName ?? trkOv.SidFontEntryId!;
            string tier = string.IsNullOrWhiteSpace(trkOv.SidFontTierKind) ? "" : $" ({trkOv.SidFontTierKind})";
            return Loc.Format("ProposalManualFmt", name, tier);
        }

        if (!_session.UseSidFont || _session.ActiveSidFontStack is not { Packs.Count: > 0 } stack)
            return Loc.Instance["ProposalFallbackClassicGm"];

        var summary = trkIdx.HasValue ? _session.TrackSummaries.FirstOrDefault(s => s.TrackIndex == trkIdx.Value) : null;
        if (summary is null)
            return Loc.Instance["ProposalAutoSidFont"];

        int prog = trkOv?.ProgramOverride ?? summary.DefaultProgram;
        SidFontResolvedCell? resolved = summary.IsPercussion
            ? stack.ResolveGmPercussion(36, "mid", "retrigger", _session.Multispeed)
            : stack.ResolveGmProgram(prog, "mid", "long", "mid", "retrigger", _session.Multispeed);
        if (resolved is null)
            return Loc.Instance["ProposalFallbackClassicGm"];

        var chipModels = Enumerable.Repeat(_session.Is6581 ? "6581" : "8580", Math.Max(1, _session.NumSids)).ToArray();
        var sel = SidFontStack.SelectBestTier(resolved.Cell, _session.VoiceCount, chipModels, filterAllowed: true, maxWtRows: 16);
        string packName = Path.GetFileNameWithoutExtension(resolved.SourcePack.Manifest.Name ?? resolved.SourcePack.Manifest.Id ?? "SidFont");
        string tierPart = sel is not null ? $" ({sel.Tier.Kind})" : "";
        return $"Auto → {packName} · {resolved.Entry.Name}{tierPart}";
    }

    public void RefreshInstrumentItems()
    {
        var insts = PreviewAudioService.LastSidInstruments;
        var rules = PreviewAudioService.GetAllVariantRules();
        var subLayerIds = new HashSet<int>();
        foreach (var ins in insts)
        {
            if (ins.DualLayerInstId > 0) subLayerIds.Add(ins.DualLayerInstId);
            if (ins.ExtraLayers is { Count: > 0 })
            {
                foreach (var ex in ins.ExtraLayers)
                    if (ex.InstId > 0) subLayerIds.Add(ex.InstId);
            }
        }
        foreach (var ins in insts)
        {
            if (ins.BakedFromInstId > 0 && subLayerIds.Contains(ins.BakedFromInstId))
                subLayerIds.Add(ins.Id);
        }

        var items = new List<string>(insts.Count + 1) { Loc.Instance["ArrangementAutoSidFontTrack"] };
        foreach (var i in insts)
        {
            int extraCount = i.ExtraLayers is { Count: > 0 } el
                ? el.Count
                : (i.DualLayerInstId > 0 ? 1 : 0);
            rules.TryGetValue(i.Id, out var r);
            int gid = r?.GroupId > 0 ? r.GroupId : 0;

            if (subLayerIds.Contains(i.Id))
            {
                items.Add($"  ↳ #{i.Id:D2}  {i.Name} ({Loc.Instance["InstTagSubLayer"]})");
                continue;
            }
            if (gid > 0 && gid != i.Id)
            {
                items.Add($"  ↳ #{i.Id:D2}  {i.Name} ({Loc.Instance["InstTagVariant"]})");
                continue;
            }

            int varCount = gid > 0
                ? insts.Count(x => !subLayerIds.Contains(x.Id) && rules.TryGetValue(x.Id, out var xr) && xr.GroupId == gid)
                : 0;

            string tag = (extraCount > 0, varCount > 1) switch
            {
                (true, true) => $" ({Loc.Format("InstTagMultiLayerGroupFmt", 1 + extraCount, varCount)})",
                (true, false) => $" ({Loc.Format("InstTagMultiLayerFmt", 1 + extraCount)})",
                (false, true) => $" ({Loc.Format("InstTagGroupFmt", varCount)})",
                _ => "",
            };
            items.Add($"#{i.Id:D2}  {i.Name}{tag}");
        }
        _suppressInstrumentIndexSet = true;
        try
        {
            InstrumentItems = items;
            foreach (var mv in MidiVoices) mv.RefreshLists();
            foreach (var s in Slots) s.RefreshLists();
            foreach (var s in Strophes) s.RefreshSummary();
        }
        finally
        {
            _suppressInstrumentIndexSet = false;
        }
    }

    private void RefreshSources()
    {
        TrackIndices = _session.TrackSummaries.Select(t => t.TrackIndex).ToList();
        var items = new List<string> { "Auto" };
        items.AddRange(TrackIndices.Select(t => $"{Loc.Instance["ColTrack"]} {t}"));
        SourceItems = items;
        foreach (var s in Slots) s.RefreshLists();
        RefreshLeadSourceSummary();
    }

    private void RefreshLeadSourceSummary()
    {
        var active = _session.TrackSummaries
            .Select((s, i) => (Summary: s, Override: i < _session.TrackOverrides.Count ? _session.TrackOverrides[i] : null))
            .Where(x => (x.Override is null || x.Override.Enabled) && !x.Summary.IsPercussion && x.Override?.Role != TrackRoleOverride.Percussion)
            .ToList();
        if (active.Count == 0)
        {
            LeadSourceSummary = "";
            return;
        }
        int maxLen = active.Max(x => x.Summary.NoteCount);
        var lead = active.MaxBy(x =>
            (x.Override?.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
            + x.Summary.AvgPitch
            + (x.Summary.NoteCount >= 0.4 * maxLen ? 12.0 : -24.0));
        int prog = lead.Override?.ProgramOverride ?? lead.Summary.DefaultProgram;
        string cov = $"{(int)Math.Round(lead.Summary.StartFrac * 100)}–{(int)Math.Round(lead.Summary.EndFrac * 100)} %";
        LeadSourceSummary = $"{Loc.Instance["ColTrack"]} {lead.Summary.TrackIndex} · {Catalog.GmShortName(prog)} · {lead.Summary.NoteCount} {Loc.Instance["NotesUnit"]} ({cov})";
    }

    private void Rebuild()
    {
        int prevSel = Selected?.Position ?? 0;
        RefreshSources();
        RefreshInstrumentItems();
        Strophes.Clear();
        for (int i = 0; i < _session.StrophePlan.Count; i++)
        {
            _session.StrophePlan[i].StropheIndex = i + 1;
            Strophes.Add(new StropheVm(this, _session.StrophePlan[i], i));
        }
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(ShowMidiLoadedNoPlan));
        OnPropertyChanged(nameof(CanDeleteStrophe));
        Selected = Strophes.Count == 0 ? null : Strophes[Math.Clamp(prevSel, 0, Strophes.Count - 1)];
    }

    private void PopulateSelectedStropheLists(StropheVm? value)
    {
        MidiVoices.Clear();
        Slots.Clear();
        if (value is null) return;

        // 1. Lead original MIDI track
        var activeTracks = _session.TrackSummaries
            .Select((s, i) => (Summary: s, Override: i < _session.TrackOverrides.Count ? _session.TrackOverrides[i] : null, Pos: i))
            .Where(x => (x.Override is null || x.Override.Enabled) && !x.Summary.IsPercussion && x.Override?.Role != TrackRoleOverride.Percussion)
            .ToList();
        string leadTitle = "Lead";
        string leadMeta = "Lead";
        IBrush leadBrush = Catalog.TraceBrush(0);
        if (activeTracks.Count > 0)
        {
            int maxLen = activeTracks.Max(x => x.Summary.NoteCount);
            var lead = activeTracks.MaxBy(x =>
                (x.Override?.Role == TrackRoleOverride.Lead ? 100.0 : 0.0)
                + x.Summary.AvgPitch
                + (x.Summary.NoteCount >= 0.4 * maxLen ? 12.0 : -24.0));
            int prog = lead.Override?.ProgramOverride ?? lead.Summary.DefaultProgram;
            string cov = $"{(int)Math.Round(lead.Summary.StartFrac * 100)}–{(int)Math.Round(lead.Summary.EndFrac * 100)} %";
            leadTitle = $"{Loc.Instance["ColTrack"]} {lead.Summary.TrackIndex} · {Catalog.GmShortName(prog)}";
            leadMeta = $"Lead · {cov}";
            leadBrush = Catalog.TraceBrush(lead.Pos);
        }
        MidiVoices.Add(new MidiVoiceVm(this, value.Entry, null, leadTitle, leadMeta, leadBrush, isLead: true));

        // 2. Additional original MIDI tracks (slots with SourceTrackIndex != null)
        foreach (var slot in value.Entry.AccompanimentSlots)
        {
            if (slot.SourceTrackIndex is { } trkIdx)
            {
                int pos = _session.TrackSummaries.FindIndex(t => t.TrackIndex == trkIdx);
                var sum = pos >= 0 ? _session.TrackSummaries[pos] : null;
                int prog = slot.ProgramOverride ?? sum?.DefaultProgram ?? 73;
                string title = $"{Loc.Instance["ColTrack"]} {trkIdx} · {Catalog.GmShortName(prog)}";
                string meta = sum is not null
                    ? $"{(int)Math.Round(sum.StartFrac * 100)}–{(int)Math.Round(sum.EndFrac * 100)} %"
                    : "MIDI";
                IBrush brush = Catalog.TraceBrush(pos >= 0 ? pos : trkIdx);
                MidiVoices.Add(new MidiVoiceVm(this, value.Entry, slot, title, meta, brush, isLead: false));
            }
            else
            {
                Slots.Add(new SlotVm(this, slot));
            }
        }
    }

    partial void OnSelectedChanged(StropheVm? value)
    {
        foreach (var s in Strophes) s.IsSelected = s == value;
        OnPropertyChanged(nameof(CanMoveLeft));
        OnPropertyChanged(nameof(CanMoveRight));
        PopulateSelectedStropheLists(value);
    }

    internal void OnEdited()
    {
        Selected?.RefreshSummary();
        _session.MarkArrangementEdited();
    }

    internal void OnSlotMuteChanged()
    {
        foreach (var mv in MidiVoices) mv.NotifyMuteSoloChanged();
        foreach (var s in Slots) s.NotifyMuteSoloChanged();
        OnEdited();
    }

    internal bool IsMidiVoiceSolo(MidiVoiceVm voice)
    {
        if (Selected is null || voice.IsMuted) return false;
        return MidiVoices.All(m => ReferenceEquals(m, voice) || m.IsMuted)
            && Slots.All(s => s.Slot.Muted);
    }

    internal void SetMidiVoiceSolo(MidiVoiceVm voice, bool solo)
    {
        if (Selected is null) return;
        ExecuteWithUndo("Solo MIDI Voice", () =>
        {
            if (solo)
            {
                Selected.Entry.LeadMuted = !voice.IsLead;
                foreach (var sl in Selected.Entry.AccompanimentSlots)
                    sl.Muted = !ReferenceEquals(sl, voice.Slot);
            }
            else
            {
                Selected.Entry.LeadMuted = false;
                foreach (var sl in Selected.Entry.AccompanimentSlots)
                    sl.Muted = false;
            }
            Selected.RefreshSummary();
            foreach (var mv in MidiVoices) mv.NotifyMuteSoloChanged();
            foreach (var s in Slots) s.NotifyMuteSoloChanged();
            _session.MarkArrangementEdited();
        });
    }

    internal bool IsSlotSolo(SlotVm slot)
    {
        if (Selected is null || slot.Slot.Muted) return false;
        return Selected.Entry.LeadMuted
            && Selected.Entry.AccompanimentSlots.All(s => ReferenceEquals(s, slot.Slot) || s.Muted);
    }

    internal void SetSlotSolo(SlotVm slot, bool solo)
    {
        if (Selected is null) return;
        ExecuteWithUndo("Solo Slot", () =>
        {
            if (solo)
            {
                Selected.Entry.LeadMuted = true;
                foreach (var sl in Selected.Entry.AccompanimentSlots)
                    sl.Muted = !ReferenceEquals(sl, slot.Slot);
            }
            else
            {
                Selected.Entry.LeadMuted = false;
                foreach (var sl in Selected.Entry.AccompanimentSlots)
                    sl.Muted = false;
            }
            Selected.RefreshSummary();
            foreach (var mv in MidiVoices) mv.NotifyMuteSoloChanged();
            foreach (var s in Slots) s.NotifyMuteSoloChanged();
            _session.MarkArrangementEdited();
        });
    }

    private void RenumberStrophePlan()
    {
        for (int i = 0; i < _session.StrophePlan.Count; i++)
            _session.StrophePlan[i].StropheIndex = i + 1;
    }

    public void DuplicateSelectedStrophe()
    {
        if (Selected is null) return;
        ExecuteWithUndo("Duplicate Strophe", () =>
        {
            int idx = Selected.Position;
            var clone = Selected.Entry.Clone();
            _session.StrophePlan.Insert(idx + 1, clone);
            RenumberStrophePlan();
            _session.MarkArrangementEdited();
            if (_session.StrophePlan.Count <= 6)
                _session.StrophesIndex = _session.StrophePlan.Count;
            Rebuild();
            Selected = Strophes[Math.Min(idx + 1, Strophes.Count - 1)];
        });
    }

    public void MoveSelectedStrophe(int delta)
    {
        if (Selected is null) return;
        int idx = Selected.Position;
        int target = idx + delta;
        if (target < 0 || target >= _session.StrophePlan.Count) return;
        ExecuteWithUndo("Move Strophe", () =>
        {
            var item = _session.StrophePlan[idx];
            _session.StrophePlan.RemoveAt(idx);
            _session.StrophePlan.Insert(target, item);
            RenumberStrophePlan();
            _session.MarkArrangementEdited();
            Rebuild();
            Selected = Strophes[target];
        });
    }

    public void ApplyStrophePreset(string preset)
    {
        if (Selected is null) return;
        ExecuteWithUndo("Strophe Preset", () =>
        {
            var e = Selected.Entry;
            switch (preset)
            {
                case "solo":
                    e.LeadMuted = false;
                    e.LeadOrnamentLevel = 0;
                    foreach (var sl in e.AccompanimentSlots)
                    {
                        sl.Muted = sl.SourceTrackIndex.HasValue || sl.RoleId != "bordun";
                        if (!sl.SourceTrackIndex.HasValue)
                        {
                            sl.ActivityScale = 0.50;
                            sl.OrnamentLevel = 0;
                        }
                    }
                    break;
                case "chamber":
                    e.LeadMuted = false;
                    e.LeadOrnamentLevel = 0;
                    foreach (var sl in e.AccompanimentSlots)
                    {
                        sl.Muted = !sl.SourceTrackIndex.HasValue && sl.RoleId == "percussion";
                        if (!sl.SourceTrackIndex.HasValue)
                        {
                            sl.ActivityScale = 0.90;
                            sl.OrnamentLevel = 0;
                        }
                    }
                    break;
                case "tutti":
                    e.LeadMuted = false;
                    e.LeadOrnamentLevel = 2;
                    foreach (var sl in e.AccompanimentSlots)
                    {
                        sl.Muted = false;
                        if (!sl.SourceTrackIndex.HasValue)
                        {
                            sl.ActivityScale = 1.25;
                            sl.OrnamentLevel = Math.Max(1, sl.OrnamentLevel);
                        }
                    }
                    break;
                case "interlude":
                    e.LeadMuted = true;
                    e.LeadOrnamentLevel = 0;
                    foreach (var sl in e.AccompanimentSlots)
                    {
                        sl.Muted = sl.SourceTrackIndex.HasValue;
                        if (!sl.SourceTrackIndex.HasValue)
                        {
                            sl.ActivityScale = 1.15;
                            sl.OrnamentLevel = 0;
                        }
                    }
                    break;
            }
            PopulateSelectedStropheLists(Selected);
            Selected.RefreshSummary();
            _session.MarkArrangementEdited();
        });
    }

    public void AddStrophe()
    {
        ExecuteWithUndo("Add Strophe", () =>
        {
            var template = _session.StrophePlan.LastOrDefault()?.Clone()
                ?? _session.BuildNeutralMidiStrophePlan().FirstOrDefault()
                ?? new StrophePlanEntry();
            _session.StrophePlan.Add(template);
            RenumberStrophePlan();
            _session.MarkArrangementEdited();
            if (_session.StrophePlan.Count <= 6)
                _session.StrophesIndex = _session.StrophePlan.Count;
            Rebuild();
            Selected = Strophes.LastOrDefault();
        });
    }

    public void DeleteSelectedStrophe()
    {
        if (Selected is null || _session.StrophePlan.Count <= 1) return;
        ExecuteWithUndo("Delete Strophe", () =>
        {
            int idx = Selected.Position;
            _session.StrophePlan.RemoveAt(idx);
            RenumberStrophePlan();
            _session.MarkArrangementEdited();
            if (_session.StrophePlan.Count <= 6)
                _session.StrophesIndex = _session.StrophePlan.Count;
            Rebuild();
            Selected = Strophes.Count == 0 ? null : Strophes[Math.Max(0, idx - 1)];
        });
    }

    public void AddSlot()
    {
        if (Selected is null) return;
        ExecuteWithUndo("Add Slot", () =>
        {
            var slot = new StropheAccompanimentSlot { RoleId = "bordun", ProgramOverride = 46, DynamicsScale = 0.95 };
            Selected.Entry.AccompanimentSlots.Add(slot);
            Slots.Add(new SlotVm(this, slot));
            OnEdited();
        });
    }

    public void RemoveSlot(SlotVm slot)
    {
        if (Selected is null) return;
        ExecuteWithUndo("Remove Slot", () =>
        {
            Selected.Entry.AccompanimentSlots.Remove(slot.Slot);
            Slots.Remove(slot);
            OnEdited();
        });
    }

    public async Task RegenerateAutoPlan()
    {
        try
        {
            var before = CaptureUndoState();
            await _session.RegenerateDefaultPlanAsync(markEdited: false);
            if (!_restoringUndo && !_session.UndoHistory.IsRestoring)
            {
                var after = CaptureUndoState();
                _session.UndoHistory.Push(new DelegateUndoCommand(
                    "Regenerate Plan",
                    undo: () => RestoreUndoState(before),
                    redo: () => RestoreUndoState(after)));
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"RegenerateAutoPlan failed: {ex.Message}"); }
    }

    public void RequestEditInstrument(int? id) => EditInstrumentRequested?.Invoke(id);

    public void CreateInstrumentAndEdit()
    {
        InstrumentDef? created = null;
        ExecuteWithUndo("Create Instrument", () =>
        {
            created = PreviewAudioService.CreateCustomInstrument($"Custom #{PreviewAudioService.LastSidInstruments.Count + 1}");
            RefreshInstrumentItems();
        }, includeInstruments: true);
        if (created is not null)
            EditInstrumentRequested?.Invoke(created.Id);
    }
}
