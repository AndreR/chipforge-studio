using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed class InstrumentItem(
    InstrumentDef Def,
    InstrumentVariantRule? Rule = null,
    bool IsGroupChild = false,
    bool IsGroupHeader = false,
    int GroupVariantCount = 1,
    bool IsCollapsed = false,
    int GroupKey = 0,
    bool IsSubLayer = false) : ObservableObject
{
    public InstrumentDef Def { get; } = Def;
    public InstrumentVariantRule? Rule { get; } = Rule;
    public bool IsGroupChild { get; } = IsGroupChild;
    public bool IsGroupHeader { get; } = IsGroupHeader;
    public int GroupVariantCount { get; } = GroupVariantCount;
    public bool IsCollapsed { get; } = IsCollapsed;
    public int GroupKey { get; } = GroupKey;
    public bool IsSubLayer { get; } = IsSubLayer;

    public int Id => Def.Id;
    public string IdText => IsGroupChild ? $"↳ #{Def.Id:D2}" : $"#{Def.Id:D2}";
    public string Name => Def.Name;
    public string AdsrText => $"{Def.Ad:X2}·{Def.Sr:X2}";
    public string VariantBadge => IsSubLayer
        ? "Layer"
        : (Rule is { } r && (IsGroupChild || IsGroupHeader) ? r.FormatBadge() : "");
    public bool HasVariantBadge => !string.IsNullOrEmpty(VariantBadge);
    public double LeftIndent => IsGroupChild ? 14.0 : 0.0;
    public Avalonia.Thickness LeftIndentMargin => new(LeftIndent, 0, 0, 0);
    public bool ShowGroupExpander => IsGroupHeader && GroupVariantCount > 1;
    public string GroupExpanderLabel => $"{(IsCollapsed ? "▸" : "▾")} {GroupVariantCount}×";

    internal void NotifyAdsrChanged() => OnPropertyChanged(nameof(AdsrText));
}

/// <summary>One row of the wavetable / arpeggio sequencer.</summary>
public sealed partial class WtStepVm : ObservableObject
{
    private readonly SynthViewModel _owner;

    public WtStepVm(SynthViewModel owner, int index, byte wave, byte note)
    {
        _owner = owner;
        Index = index;
        Wave = wave;
        Note = note;
        WaveChoices = SynthViewModel.WaveChoices.ToList();
        if (!WaveChoices.Any(w => w.Wave == wave))
            WaveChoices.Add((wave is >= 0x01 and <= 0x0F ? $"{Loc.Instance["WtHold"]}: {wave} Ticks (${wave:X2})" : Loc.Format("SynthWtSpecial", $"{wave:X2}"), wave));
        NoteChoices = SynthViewModel.NoteChoices.ToList();
        if (!NoteChoices.Any(n => n.Note == note))
            NoteChoices.Add((Loc.Format("SynthWtRaw", $"{note:X2}"), note));
    }

    public int Index { get; }
    public string IndexText => $"{Index + 1:D2}";
    public List<(string Label, byte Wave)> WaveChoices { get; }
    public List<(string Label, byte Note)> NoteChoices { get; }
    public List<string> WaveLabels => WaveChoices.Select(w => w.Label).ToList();
    public List<string> NoteLabels => NoteChoices.Select(n => n.Label).ToList();
    public byte Wave { get; private set; }
    public byte Note { get; private set; }
    public string WaveHex => $"${Wave:X2}";
    public bool CanMoveUp => Index > 0;
    public bool CanMoveDown => Index + 1 < _owner.WtSteps.Count;
    public bool CanDelete => _owner.WtSteps.Count > 1;
    [ObservableProperty] private bool _isLoopTarget;

    public int WaveIndex
    {
        get => WaveChoices.FindIndex(w => w.Wave == Wave);
        set
        {
            if (value < 0 || value >= WaveChoices.Count || WaveChoices[value].Wave == Wave) return;
            Wave = WaveChoices[value].Wave;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WaveHex));
            _owner.CommitSteps();
        }
    }

    public int NoteIndex
    {
        get => NoteChoices.FindIndex(n => n.Note == Note);
        set
        {
            if (value < 0 || value >= NoteChoices.Count || NoteChoices[value].Note == Note) return;
            Note = NoteChoices[value].Note;
            OnPropertyChanged();
            _owner.CommitSteps();
        }
    }

    internal void RefreshNav()
    {
        OnPropertyChanged(nameof(CanMoveUp));
        OnPropertyChanged(nameof(CanMoveDown));
        OnPropertyChanged(nameof(CanDelete));
    }
}

/// <summary>One suggested song-local combo instrument surfaced by the Mix &amp; Filter Optimizer.</summary>
public sealed partial class ComboSuggestionRowVm : ObservableObject
{
    public ComboSuggestionRowVm(ComboInstrumentSuggestion model, string savingsBadge, string localizedReason)
    {
        _model = model;
        _savingsBadge = savingsBadge;
        _localizedReason = localizedReason;
        _isApplied = model.IsApplied;
        _builtInstrumentId = model.BuiltInstrumentId;
    }

    [ObservableProperty] private ComboInstrumentSuggestion _model;
    [ObservableProperty] private string _savingsBadge;
    [ObservableProperty] private string _localizedReason;
    [ObservableProperty] private bool _isApplied;
    [ObservableProperty] private int? _builtInstrumentId;

    public string SuggestionId => Model.SuggestionId;
    public string Label => Model.Label;
    public string Reason => LocalizedReason;
    public bool CanBuild => !IsApplied;
    public bool CanExportToSidFont => IsApplied && BuiltInstrumentId.HasValue;
    public string BuiltInstrumentBadge => BuiltInstrumentId is { } id ? $"#{id:D2}" : "";

    partial void OnModelChanged(ComboInstrumentSuggestion value)
    {
        OnPropertyChanged(nameof(SuggestionId));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(Reason));
    }

    partial void OnLocalizedReasonChanged(string value)
    {
        OnPropertyChanged(nameof(Reason));
    }

    partial void OnIsAppliedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanBuild));
        OnPropertyChanged(nameof(CanExportToSidFont));
    }

    partial void OnBuiltInstrumentIdChanged(int? value)
    {
        OnPropertyChanged(nameof(CanExportToSidFont));
        OnPropertyChanged(nameof(BuiltInstrumentBadge));
    }
}

/// <summary>
/// View model of the "Synth" workspace: SID instrument browser, ADSR / filter / pulse / vibrato rack,
/// wavetable sequencer, GT2 expert registers, SF2 layer builder and keyboard audition.
/// All edits are written straight into the live instrument definitions held by <see cref="PreviewAudioService"/>.
/// </summary>
public sealed partial class SynthViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly PreviewController _preview;
    private readonly AppProgressService _progress;
    private bool _loading;
    private bool _suppressSelectionClear;
    private CancellationTokenSource? _liveSpecCts;
    private CancellationTokenSource? _mixOptCts;

    public SynthViewModel(ProjectSession session, PreviewController preview, AppProgressService? progress = null)
    {
        _session = session;
        _preview = preview;
        _progress = progress ?? new AppProgressService();
        _session.MidiLoaded += RefreshInstruments;
        _session.TracksChanged += RefreshInstruments;
        _session.PropertyChanged += OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged += OnLocPropertyChanged;
        PreviewAudioService.InstrumentsCustomized += OnPreviewInstrumentsCustomized;
        Sf2Programs = [.. Catalog.GmNames];
        Sf2ProgramsOptional = [Loc.Instance["SynthSf2None"], .. Catalog.GmNames];
        RefreshInstruments();
    }

    public void Shutdown()
    {
        _session.MidiLoaded -= RefreshInstruments;
        _session.TracksChanged -= RefreshInstruments;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged -= OnLocPropertyChanged;
        PreviewAudioService.InstrumentsCustomized -= OnPreviewInstrumentsCustomized;
        _liveSpecCts?.Cancel();
        _liveSpecCts?.Dispose();
        _liveSpecCts = null;
        _mixOptCts?.Cancel();
        _mixOptCts?.Dispose();
        _mixOptCts = null;
    }

    private void OnLocPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        int savedEffort = _mixOptEffortIndex;
        int savedReg = _ruleRegisterIndex;
        int savedVel = _ruleVelocityIndex;
        int savedDur = _ruleDurationIndex;
        int savedArt = _ruleArticulationIndex;

        OnPropertyChanged(nameof(MixOptEffortOptions));
        OnPropertyChanged(nameof(RuleRegisterOptions));
        OnPropertyChanged(nameof(RuleVelocityOptions));
        OnPropertyChanged(nameof(RuleDurationOptions));
        OnPropertyChanged(nameof(RuleArticulationOptions));

        _mixOptEffortIndex = savedEffort;
        _ruleRegisterIndex = savedReg;
        _ruleVelocityIndex = savedVel;
        _ruleDurationIndex = savedDur;
        _ruleArticulationIndex = savedArt;

        OnPropertyChanged(nameof(MixOptEffortIndex));
        OnPropertyChanged(nameof(RuleRegisterIndex));
        OnPropertyChanged(nameof(RuleVelocityIndex));
        OnPropertyChanged(nameof(RuleDurationIndex));
        OnPropertyChanged(nameof(RuleArticulationIndex));

        RefreshMixOptimizationState();
        OnPropertyChanged(nameof(MixComboSuggestionsLabel));
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectSession.HasMidi))
        {
            OnPropertyChanged(nameof(CanOptimizeMix));
            OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
            OnPropertyChanged(nameof(CanAutotuneAll));
        }
        if (e.PropertyName is nameof(ProjectSession.SoundFontPath) or nameof(ProjectSession.HasSoundFont)
            && IsSpectrogramMode && HasSelection)
        {
            _ = RefreshLiveSpectrogramAsync();
        }
    }

    private void OnPreviewInstrumentsCustomized()
    {
        bool shouldMarkDirty = _session.HasActiveSong && !_session.IsLoadingProject;
        void Apply()
        {
            if (shouldMarkDirty)
                _session.MarkDirty();
            var svcList = PreviewAudioService.LastSidInstruments;
            bool listChanged = svcList.Count != Instruments.Count
                || svcList.Any(ins => !Instruments.Any(item => ReferenceEquals(item.Def, ins)));
            if (listChanged)
            {
                RefreshInstruments();
            }
            else
            {
                OnPropertyChanged(nameof(IsSelectedModifiedFromBaseline));
                OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
                RefreshMixOptimizationState();
            }
        }
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>Raised after the instrument list changed (names, new instruments) so dependent views can refresh.</summary>
    public event Action? InstrumentsChanged;

    public ObservableCollection<InstrumentItem> Instruments { get; } = [];
    public ObservableCollection<InstrumentItem> FilteredInstruments { get; } = [];
    public ObservableCollection<WtStepVm> WtSteps { get; } = [];
    public List<string> Sf2Programs { get; }
    public List<string> Sf2ProgramsOptional { get; }

    [ObservableProperty] private string _searchText = "";
    private InstrumentItem? _selected;
    public InstrumentItem? Selected
    {
        get => _selected;
        set
        {
            if (_suppressSelectionClear && value is null)
                return;
            if (SetProperty(ref _selected, value))
                OnSelectedChanged(value);
        }
    }
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private string _idText = "";
    [ObservableProperty] private string _instName = "";
    [ObservableProperty] private string _registerHex = "";
    [ObservableProperty] private int _attack;
    [ObservableProperty] private int _decay;
    [ObservableProperty] private int _sustain;
    [ObservableProperty] private int _release;
    [ObservableProperty] private bool _filterEnabled;
    [ObservableProperty] private int _filterModeIndex;
    [ObservableProperty] private double _cutoff = 128;
    [ObservableProperty] private double _resonance;
    [ObservableProperty] private double _pulseWidth = 2048;
    [ObservableProperty] private double _pulseLfo;
    [ObservableProperty] private bool _vibratoEnabled;
    [ObservableProperty] private double _vibratoDelay = 18;
    [ObservableProperty] private double _vibratoDepth = 32;
    [ObservableProperty] private string _firstWaveText = "0x09";
    [ObservableProperty] private string _gateTimerText = "0x02";
    [ObservableProperty] private string _vibDelayText = "0x00";
    [ObservableProperty] private string _pointersText = "";
    [ObservableProperty] private List<string> _loopItems = [Loc.Instance["WtLoopOff"]];
    [ObservableProperty] private int _loopIndex;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private int _sf2Prog1 = 73;
    [ObservableProperty] private int _sf2Prog2;
    [ObservableProperty] private int _sf2Prog3;
    [ObservableProperty] private bool _isBuildingSf2;
    [ObservableProperty] private int _workspaceModeIndex;
    [ObservableProperty] private SidFontVisualRecord? _liveSpecVisual;
    [ObservableProperty] private SidFontVisualRecord? _liveRefVisual;
    [ObservableProperty] private bool _isRenderingVisuals;
    [ObservableProperty] private bool _proRoutingMode;
    [ObservableProperty] private bool _hasVariantRouting;
    [ObservableProperty] private bool _preferTrackOverrides = true;
    [ObservableProperty] private bool _useLoadedInstrumentsOnly;
    public bool CanUseLoadedInstrumentsOnly => CanOptimizeMix && HasInstruments;
    public bool HasManualArrangementOrInstrumentEdits => _session.IsArrangementEdited || PreviewAudioService.IsManualInstrumentMode;
    private int _ruleRegisterIndex;
    public int RuleRegisterIndex
    {
        get => _ruleRegisterIndex;
        set { if (value >= 0 && SetProperty(ref _ruleRegisterIndex, value)) OnRuleRegisterIndexChanged(value); }
    }
    private int _ruleVelocityIndex;
    public int RuleVelocityIndex
    {
        get => _ruleVelocityIndex;
        set { if (value >= 0 && SetProperty(ref _ruleVelocityIndex, value)) OnRuleVelocityIndexChanged(value); }
    }
    private int _ruleDurationIndex;
    public int RuleDurationIndex
    {
        get => _ruleDurationIndex;
        set { if (value >= 0 && SetProperty(ref _ruleDurationIndex, value)) OnRuleDurationIndexChanged(value); }
    }
    private int _ruleArticulationIndex;
    public int RuleArticulationIndex
    {
        get => _ruleArticulationIndex;
        set { if (value >= 0 && SetProperty(ref _ruleArticulationIndex, value)) OnRuleArticulationIndexChanged(value); }
    }

    [ObservableProperty] private int _ruleMinPitch;
    [ObservableProperty] private int _ruleMaxPitch = 127;
    [ObservableProperty] private int _ruleMinVel = 1;
    [ObservableProperty] private int _ruleMaxVel = 127;
    [ObservableProperty] private double _ruleMinDurSec;
    [ObservableProperty] private double _ruleMaxDurSec = 99.0;
    [ObservableProperty] private int _auditionVelocity = 96;

    public decimal? RuleMinPitchDec { get => RuleMinPitch; set { if (value is { } v) RuleMinPitch = Math.Clamp((int)decimal.Round(v), 0, 127); } }
    public decimal? RuleMaxPitchDec { get => RuleMaxPitch; set { if (value is { } v) RuleMaxPitch = Math.Clamp((int)decimal.Round(v), 0, 127); } }
    public decimal? RuleMinVelDec { get => RuleMinVel; set { if (value is { } v) RuleMinVel = Math.Clamp((int)decimal.Round(v), 1, 127); } }
    public decimal? RuleMaxVelDec { get => RuleMaxVel; set { if (value is { } v) RuleMaxVel = Math.Clamp((int)decimal.Round(v), 1, 127); } }
    public decimal? RuleMinDurSecDec { get => (decimal)Math.Round(RuleMinDurSec, 2); set { if (value is { } v) RuleMinDurSec = Math.Clamp((double)v, 0.0, 99.0); } }
    public decimal? RuleMaxDurSecDec { get => (decimal)Math.Round(RuleMaxDurSec, 2); set { if (value is { } v) RuleMaxDurSec = Math.Clamp((double)v, 0.0, 99.0); } }
    public decimal? AuditionVelocityDec { get => AuditionVelocity; set { if (value is { } v) AuditionVelocity = Math.Clamp((int)decimal.Round(v), 1, 127); } }
    [ObservableProperty] private bool _auditionSelectedLayerOnly;
    [ObservableProperty] private bool _isMixOptimizing;
    private int _mixOptEffortIndex;
    public int MixOptEffortIndex
    {
        get => _mixOptEffortIndex;
        set
        {
            if (value < 0) return;
            SetProperty(ref _mixOptEffortIndex, Math.Clamp(value, 0, 2));
        }
    }

    public IReadOnlyList<string> MixOptEffortOptions =>
    [
        Loc.Instance["MixOptEffortFast"],
        Loc.Instance["MixOptEffortStandard"],
        Loc.Instance["MixOptEffortThorough"],
    ];

    private MixOptimizationEffort SelectedMixEffort => MixOptEffortIndex switch
    {
        1 => MixOptimizationEffort.Standard,
        2 => MixOptimizationEffort.Thorough,
        _ => MixOptimizationEffort.Fast,
    };
    [ObservableProperty] private bool _hasMixOptimizationOverlay;
    [ObservableProperty] private bool _isMixReportExpanded = true;
    [ObservableProperty] private string _mixReportHeaderText = "";
    [ObservableProperty] private string _mixReportMetricsText = "";
    [ObservableProperty] private string _mixStatFiltersValue = "0";
    [ObservableProperty] private string _mixStatVolValue = "0";
    [ObservableProperty] private string _mixStatTiersValue = "0";
    [ObservableProperty] private string _mixStatSubVarsValue = "0";
    [ObservableProperty] private string _mixStatLossValue = "0.000 → 0.000";
    [ObservableProperty] private bool _isMixLossImproved;
    [ObservableProperty] private string? _mixReportNoSf2Warning;

    public ObservableCollection<ComboSuggestionRowVm> ComboSuggestions { get; } = [];
    public bool HasComboSuggestions => ComboSuggestions.Count > 0;
    public bool CanExportSelectedToCustomSidFont => Current is not null && !IsBusy && !IsMixOptimizing;
    public bool CanOptimizeMix => _session.HasMidi && !IsBusy && !IsMixOptimizing;
    public bool CanAutotuneAll => _session.HasMidi && !IsBusy && !IsMixOptimizing;
    public bool CanResetMixOpt => HasMixOptimizationOverlay && !IsBusy && !IsMixOptimizing;
    public bool CanResetAuto => !IsBusy && !IsMixOptimizing;
    public bool CanRunMixAction => !IsBusy && !IsMixOptimizing;
    public bool CanBuildSf2 => !IsBuildingSf2 && !IsMixOptimizing;
    public bool HasMixReportNoSf2Warning => !string.IsNullOrWhiteSpace(MixReportNoSf2Warning);
    public bool ShowComboSuggestionsPanel => HasMixOptimizationOverlay && HasComboSuggestions && IsMixReportExpanded;
    public string MixComboSuggestionsLabel => Loc.Format("MixOptComboSuggestionsChip", ComboSuggestions.Count);

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOptimizeMix));
        OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
        OnPropertyChanged(nameof(CanAutotuneAll));
        OnPropertyChanged(nameof(CanResetMixOpt));
        OnPropertyChanged(nameof(CanResetAuto));
        OnPropertyChanged(nameof(CanRunMixAction));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
    }

    partial void OnIsMixOptimizingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOptimizeMix));
        OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
        OnPropertyChanged(nameof(CanAutotuneAll));
        OnPropertyChanged(nameof(CanResetMixOpt));
        OnPropertyChanged(nameof(CanResetAuto));
        OnPropertyChanged(nameof(CanRunMixAction));
        OnPropertyChanged(nameof(CanBuildSf2));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
    }

    partial void OnIsBuildingSf2Changed(bool value)
    {
        OnPropertyChanged(nameof(CanBuildSf2));
    }

    partial void OnHasMixOptimizationOverlayChanged(bool value)
    {
        OnPropertyChanged(nameof(CanResetMixOpt));
        OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
    }

    partial void OnIsMixReportExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
    }

    partial void OnMixReportNoSf2WarningChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMixReportNoSf2Warning));
    }

    private bool _loadingRule;

    public IReadOnlyList<string> RuleRegisterOptions => [Loc.Instance["SynthRuleAllRange0_127"], "Low (0–54)", "Mid (55–72)", "High (73–127)", Loc.Instance["PresetCustom"]];
    public IReadOnlyList<string> RuleVelocityOptions => [Loc.Instance["SynthRuleAllRange1_127"], "Soft (1–63)", "Mid (64–99)", "Hard (100–127)", Loc.Instance["PresetCustom"]];
    public IReadOnlyList<string> RuleDurationOptions => [Loc.Instance["SynthRuleAll"], "Short (<0.35s)", "Long (0.35–1.5s)", "Sustained (>1.5s)", Loc.Instance["PresetCustom"]];
    public IReadOnlyList<string> RuleArticulationOptions => [Loc.Instance["SynthRuleAll"], "Retrigger", "Legato"];

    public bool IsRackMode => WorkspaceModeIndex == 0;
    public bool IsSpectrogramMode => WorkspaceModeIndex == 1;
    public bool IsSidFontImportMode => WorkspaceModeIndex == 2;
    public bool ShowRightWorkspace => HasSelection || IsSidFontImportMode;
    public bool IsComboInstrument => ResolveComboRoot(Current) is not null;
    public bool IsSelectedModifiedFromBaseline => Current is { } c && PreviewAudioService.IsInstrumentModifiedFromBaseline(c.Id);
    public bool ShowEmptyState => !HasSelection && !IsSidFontImportMode;
    public string ReplaceSlotLabel => Selected is { } s
        ? Loc.Format("SynthReplaceSlot", $"#{s.Id:D2}")
        : Loc.Instance["SynthReplaceNoSelection"];
    public string AddVariantLabel => Selected is { } s
        ? Loc.Format("SynthAddVariant", $"#{s.Id:D2}")
        : "";

    public event Action? VisualsUpdated;

    partial void OnWorkspaceModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsRackMode));
        OnPropertyChanged(nameof(IsSpectrogramMode));
        OnPropertyChanged(nameof(IsSidFontImportMode));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        if (value == 1)
            _ = RefreshLiveSpectrogramAsync();
    }

    public bool HasInstruments => Instruments.Count > 0;
    public bool CanAddStep => WtSteps.Count < 15;
    public InstrumentDef? Current => Selected?.Def;

    // ───────────────────────────── Instrument list ─────────────────────────────

    private readonly HashSet<int> _collapsedGroups = [];
    private readonly HashSet<int> _knownGroups = [];

    public void ToggleGroupCollapse(InstrumentItem? item)
    {
        int gid = item?.GroupKey > 0 ? item.GroupKey : (item?.Rule?.GroupId ?? 0);
        if (gid <= 0) return;
        if (!_collapsedGroups.Add(gid))
            _collapsedGroups.Remove(gid);
        RefreshInstruments();
    }

    public void RefreshInstruments()
    {
        var insts = PreviewAudioService.LastSidInstruments;
        var rules = PreviewAudioService.GetAllVariantRules();
        var subLayerToParent = new Dictionary<int, int>();
        foreach (var ins in insts)
        {
            if (ins.DualLayerInstId > 0)
                subLayerToParent.TryAdd(ins.DualLayerInstId, ins.Id);
            if (ins.ExtraLayers is { Count: > 0 })
            {
                foreach (var ex in ins.ExtraLayers)
                    if (ex.InstId > 0) subLayerToParent.TryAdd(ex.InstId, ins.Id);
            }
        }

        int? prevId = Selected?.Id;
        _suppressSelectionClear = true;
        try
        {
            Instruments.Clear();

            // Group variants and multi-voice sub-layers next to their primary slot while preserving song order
            var emitted = new HashSet<int>();
            foreach (var i in insts)
            {
                if (!emitted.Add(i.Id)) continue;
                rules.TryGetValue(i.Id, out var r);
                int ruleGid = r?.GroupId > 0 ? r.GroupId : 0;

                var children = new List<(InstrumentDef Def, InstrumentVariantRule? Rule, bool IsSub)>();
                if (ruleGid > 0)
                {
                    foreach (var m in insts)
                    {
                        if (m.Id == i.Id) continue;
                        if (subLayerToParent.ContainsKey(m.Id)) continue;
                        if (rules.TryGetValue(m.Id, out var mr) && mr.GroupId == ruleGid)
                            children.Add((m, mr, false));
                    }
                }

                // Collect sub-layers belonging to i (and any variant members in i's group)
                var groupMemberIds = new HashSet<int> { i.Id };
                foreach (var c in children) groupMemberIds.Add(c.Def.Id);
                foreach (var m in insts)
                {
                    if (m.Id == i.Id || children.Any(c => c.Def.Id == m.Id)) continue;
                    if (subLayerToParent.TryGetValue(m.Id, out int parentId) && groupMemberIds.Contains(parentId))
                        children.Add((m, null, true));
                }

                int groupKey = ruleGid > 0 ? ruleGid : (children.Count > 0 ? i.Id : 0);
                int totalCount = 1 + children.Count;
                bool isMulti = totalCount > 1;
                if (isMulti && groupKey > 0 && _knownGroups.Add(groupKey))
                    _collapsedGroups.Add(groupKey);
                bool collapsed = isMulti && groupKey > 0 && _collapsedGroups.Contains(groupKey);

                Instruments.Add(new InstrumentItem(
                    i,
                    r,
                    IsGroupChild: isMulti && ruleGid > 0 && i.Id != ruleGid,
                    IsGroupHeader: isMulti && (ruleGid <= 0 || i.Id == ruleGid),
                    GroupVariantCount: totalCount,
                    IsCollapsed: collapsed,
                    GroupKey: groupKey,
                    IsSubLayer: subLayerToParent.ContainsKey(i.Id)));

                foreach (var (m, mr, isSub) in children)
                {
                    if (!emitted.Add(m.Id)) continue;
                    Instruments.Add(new InstrumentItem(
                        m,
                        mr,
                        IsGroupChild: true,
                        IsGroupHeader: false,
                        GroupVariantCount: totalCount,
                        IsCollapsed: collapsed,
                        GroupKey: groupKey,
                        IsSubLayer: isSub));
                }
            }

            ApplyFilterCore();
        }
        finally
        {
            _suppressSelectionClear = false;
        }

        OnPropertyChanged(nameof(HasInstruments));
        OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(AddVariantLabel));
        OnPropertyChanged(nameof(IsComboInstrument));
        OnPropertyChanged(nameof(IsSelectedModifiedFromBaseline));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));

        var keep = prevId is { } pid ? FilteredInstruments.FirstOrDefault(i => i.Id == pid) : null;
        if (keep is null && prevId is { } childPid && Instruments.FirstOrDefault(i => i.Id == childPid) is { IsGroupChild: true } prevChild)
        {
            int gk = prevChild.GroupKey > 0 ? prevChild.GroupKey : (prevChild.Rule?.GroupId ?? 0);
            keep = FilteredInstruments.FirstOrDefault(x => x.IsGroupHeader && (x.GroupKey == gk || x.Id == gk));
        }
        keep ??= FilteredInstruments.FirstOrDefault() ?? Instruments.FirstOrDefault();
        Selected = keep;
        RefreshMixOptimizationState();
        InstrumentsChanged?.Invoke();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var sel = Selected;
        _suppressSelectionClear = true;
        try
        {
            ApplyFilterCore();
        }
        finally
        {
            _suppressSelectionClear = false;
        }
        if (sel is not null)
        {
            if (FilteredInstruments.Contains(sel))
            {
                if (ReferenceEquals(Selected, sel))
                    OnPropertyChanged(nameof(Selected));
                else
                    Selected = sel;
            }
            else if (string.IsNullOrWhiteSpace(SearchText) && sel.IsGroupChild)
            {
                int gk = sel.GroupKey > 0 ? sel.GroupKey : (sel.Rule?.GroupId ?? 0);
                var header = FilteredInstruments.FirstOrDefault(x => x.IsGroupHeader && (x.GroupKey == gk || x.Id == gk));
                if (header is not null)
                    Selected = header;
            }
        }
    }

    private void ApplyFilterCore()
    {
        FilteredInstruments.Clear();
        string q = SearchText?.Trim() ?? "";
        foreach (var i in Instruments)
        {
            if (q.Length == 0)
            {
                int gk = i.GroupKey > 0 ? i.GroupKey : (i.Rule?.GroupId ?? 0);
                if (i.IsGroupChild && gk > 0 && _collapsedGroups.Contains(gk))
                    continue;
                FilteredInstruments.Add(i);
            }
            else if (i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.IdText.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredInstruments.Add(i);
            }
        }
    }

    public void Select(int? id)
    {
        if (id is { } v && Instruments.FirstOrDefault(i => i.Id == v) is { } item)
        {
            if (!FilteredInstruments.Contains(item)) SearchText = "";
            Selected = item;
        }
    }

    private void OnSelectedChanged(InstrumentItem? value)
    {
        HasSelection = value is not null;
        OnPropertyChanged(nameof(CanDeleteSelected));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(AddVariantLabel));
        OnPropertyChanged(nameof(IsComboInstrument));
        OnPropertyChanged(nameof(IsSelectedModifiedFromBaseline));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        if (value is not null)
        {
            LoadEditor(value.Def);
            LoadVariantRule(value.Def);
            if (IsSpectrogramMode)
                _ = RefreshLiveSpectrogramAsync();
        }
        else
        {
            HasVariantRouting = false;
        }
    }

    private void LoadVariantRule(InstrumentDef ins)
    {
        _loadingRule = true;
        try
        {
            var r = PreviewAudioService.GetVariantRule(ins.Id);
            HasVariantRouting = r is not null;
            r ??= new InstrumentVariantRule { GroupId = ins.Id, GroupName = ins.Name };
            RuleMinPitch = r.MinPitch;
            RuleMaxPitch = r.MaxPitch;
            RuleMinVel = r.MinVelocity;
            RuleMaxVel = r.MaxVelocity;
            RuleMinDurSec = r.MinDurationSec;
            RuleMaxDurSec = r.MaxDurationSec;
            RuleRegisterIndex = r.RegisterPreset switch { "low" => 1, "mid" => 2, "high" => 3, "custom" => 4, _ => 0 };
            RuleVelocityIndex = r.VelocityPreset switch { "soft" => 1, "mid" => 2, "hard" => 3, "custom" => 4, _ => 0 };
            RuleDurationIndex = r.DurationPreset switch { "short" => 1, "long" => 2, "sustained" => 3, "custom" => 4, _ => 0 };
            RuleArticulationIndex = r.Articulation switch { "retrigger" => 1, "legato" => 2, _ => 0 };
        }
        finally
        {
            _loadingRule = false;
        }
    }

    private void OnRuleRegisterIndexChanged(int value)
    {
        if (_loadingRule || value == 4) return;
        string p = value switch { 1 => "low", 2 => "mid", 3 => "high", _ => "any" };
        var (minP, maxP) = InstrumentVariantRule.RegisterBounds(p);
        _loadingRule = true;
        RuleMinPitch = minP;
        RuleMaxPitch = maxP;
        _loadingRule = false;
        CommitVariantRule();
    }

    private void OnRuleVelocityIndexChanged(int value)
    {
        if (_loadingRule || value == 4) return;
        string p = value switch { 1 => "soft", 2 => "mid", 3 => "hard", _ => "any" };
        var (minV, maxV) = InstrumentVariantRule.VelocityBounds(p);
        _loadingRule = true;
        RuleMinVel = minV;
        RuleMaxVel = maxV;
        _loadingRule = false;
        CommitVariantRule();
    }

    private void OnRuleDurationIndexChanged(int value)
    {
        if (_loadingRule || value == 4) return;
        string p = value switch { 1 => "short", 2 => "long", 3 => "sustained", _ => "any" };
        var (minD, maxD) = InstrumentVariantRule.DurationBounds(p);
        _loadingRule = true;
        RuleMinDurSec = Math.Round(minD, 2);
        RuleMaxDurSec = Math.Round(maxD, 2);
        _loadingRule = false;
        CommitVariantRule();
    }

    private void OnRuleArticulationIndexChanged(int value)
    {
        if (!_loadingRule) CommitVariantRule();
    }

    partial void OnRuleMinPitchChanged(int value) { OnPropertyChanged(nameof(RuleMinPitchDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMaxPitchChanged(int value) { OnPropertyChanged(nameof(RuleMaxPitchDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMinVelChanged(int value) { OnPropertyChanged(nameof(RuleMinVelDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMaxVelChanged(int value) { OnPropertyChanged(nameof(RuleMaxVelDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMinDurSecChanged(double value) { OnPropertyChanged(nameof(RuleMinDurSecDec)); SyncNumericRuleAndCommit(); }
    partial void OnRuleMaxDurSecChanged(double value) { OnPropertyChanged(nameof(RuleMaxDurSecDec)); SyncNumericRuleAndCommit(); }
    partial void OnAuditionVelocityChanged(int value) => OnPropertyChanged(nameof(AuditionVelocityDec));

    private void SyncNumericRuleAndCommit()
    {
        if (_loadingRule || Current is null) return;
        var temp = BuildRuleFromUi(Current);
        _loadingRule = true;
        RuleRegisterIndex = temp.RegisterPreset switch { "low" => 1, "mid" => 2, "high" => 3, "custom" => 4, _ => 0 };
        RuleVelocityIndex = temp.VelocityPreset switch { "soft" => 1, "mid" => 2, "hard" => 3, "custom" => 4, _ => 0 };
        RuleDurationIndex = temp.DurationPreset switch { "short" => 1, "long" => 2, "sustained" => 3, "custom" => 4, _ => 0 };
        _loadingRule = false;
        CommitVariantRule(temp);
    }

    private InstrumentVariantRule BuildRuleFromUi(InstrumentDef ins)
    {
        var existing = PreviewAudioService.GetVariantRule(ins.Id);
        int minP = Math.Clamp(RuleMinPitch, 0, 127);
        int maxP = Math.Clamp(RuleMaxPitch, minP, 127);
        int minV = Math.Clamp(RuleMinVel, 1, 127);
        int maxV = Math.Clamp(RuleMaxVel, minV, 127);
        float minD = (float)Math.Clamp(RuleMinDurSec, 0.0, 99.0);
        float maxD = (float)Math.Clamp(RuleMaxDurSec, minD, 99.0);
        string art = RuleArticulationIndex switch { 1 => "retrigger", 2 => "legato", _ => "any" };
        return new InstrumentVariantRule
        {
            GroupId = existing?.GroupId > 0 ? existing.GroupId : ins.Id,
            GroupName = !string.IsNullOrWhiteSpace(existing?.GroupName) ? existing.GroupName : ins.Name,
            MinPitch = minP,
            MaxPitch = maxP,
            MinVelocity = minV,
            MaxVelocity = maxV,
            MinDurationSec = minD,
            MaxDurationSec = maxD,
            Articulation = art,
        };
    }

    private void CommitVariantRule(InstrumentVariantRule? rule = null)
    {
        if (Current is null) return;
        PreviewAudioService.SetVariantRule(Current.Id, rule ?? BuildRuleFromUi(Current));
        HasVariantRouting = true;
        RefreshInstruments();
    }

    public void CloneCurrentAsVariant()
    {
        if (Current is null) return;
        var cloned = PreviewAudioService.CloneAsVariant(Current.Id);
        if (cloned is null) return;
        RefreshInstruments();
        Select(cloned.Id);
    }

    public bool CanDeleteSelected => Selected is not null && !IsBusy && !IsMixOptimizing;

    public void DeleteSelectedInstrument()
    {
        if (Selected is not { } item || !CanDeleteSelected)
            return;
        int idx = Instruments.IndexOf(item);
        var beforeIds = PreviewAudioService.LastSidInstruments.Select(i => i.Id).ToHashSet();
        bool ok = item.IsGroupHeader && item.Rule is { GroupId: > 0 } r
            ? PreviewAudioService.DeleteInstrumentGroup(r.GroupId)
            : PreviewAudioService.DeleteInstrument(item.Id);
        if (!ok)
            return;

        var afterIds = PreviewAudioService.LastSidInstruments.Select(i => i.Id).ToHashSet();
        beforeIds.ExceptWith(afterIds);
        if (beforeIds.Count > 0)
            CleanupDeletedInstrumentReferences(beforeIds);

        RefreshMixOptimizationState();
        RefreshInstruments();
        if (Instruments.Count > 0)
        {
            int nextIdx = Math.Clamp(idx, 0, Instruments.Count - 1);
            Select(Instruments[nextIdx].Id);
        }
    }

    private void CleanupDeletedInstrumentReferences(HashSet<int> removedIds)
    {
        foreach (var entry in _session.StrophePlan)
        {
            if (entry.LeadSidInstrumentId is { } lid && removedIds.Contains(lid))
                entry.LeadSidInstrumentId = null;

            if (entry.LeadBarOverrides is { Count: > 0 } leadBars)
            {
                foreach (var b in leadBars)
                    if (b.SidInstrumentId is { } bid && removedIds.Contains(bid))
                        b.SidInstrumentId = null;
                leadBars.RemoveAll(b => !b.HasAnyOverride);
                if (leadBars.Count == 0)
                    entry.LeadBarOverrides = null;
            }

            foreach (var slot in entry.AccompanimentSlots)
            {
                if (slot.SidInstrumentId is { } sid && removedIds.Contains(sid))
                    slot.SidInstrumentId = null;

                if (slot.BarOverrides is { Count: > 0 } slotBars)
                {
                    foreach (var b in slotBars)
                        if (b.SidInstrumentId is { } bid && removedIds.Contains(bid))
                            b.SidInstrumentId = null;
                    slotBars.RemoveAll(b => !b.HasAnyOverride);
                    if (slotBars.Count == 0)
                        slot.BarOverrides = null;
                }
            }
        }

        bool trackerChanged = false;
        foreach (var ov in _session.TrackerOverrides)
        {
            if (ov.Inst is { } instId && removedIds.Contains(instId))
            {
                ov.Inst = null;
                trackerChanged = true;
            }
        }
        if (trackerChanged)
        {
            _session.TrackerOverrides.RemoveAll(ov => !ov.HasAnyChange);
            _session.NotifyTrackerOverridesChanged();
        }

        foreach (var row in ComboSuggestions)
        {
            if (row.BuiltInstrumentId is { } bid && removedIds.Contains(bid))
            {
                row.Model = row.Model with { IsApplied = false, BuiltInstrumentId = null };
                row.IsApplied = false;
                row.BuiltInstrumentId = null;
            }
        }
    }

    public async Task ResetAutoInstrumentsAsync()
    {
        if (IsBusy || IsMixOptimizing) return;
        IsBusy = true;
        try
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            if (_session.HasMidi)
                await _preview.AutotuneAndRefreshAsync();
            else
                RefreshInstruments();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ResetSelectedToBaseline()
    {
        if (Current is not { } cur) return;
        if (!PreviewAudioService.ResetInstrumentToBaseline(cur.Id)) return;
        RefreshInstruments();
        Select(cur.Id);
    }

    public void CreateFreeInstrument()
    {
        var created = PreviewAudioService.CreateCustomInstrument(Loc.Format("SynthCustomInstName", PreviewAudioService.LastSidInstruments.Count + 1));
        RefreshInstruments();
        Select(created.Id);
        WorkspaceModeIndex = 0;
    }

    public void ImportFromSidFont(SidFontViewModel sidFontVm, bool replaceSelected, bool asVariant = false)
    {
        if (sidFontVm.ActiveTier is not { } tier || sidFontVm.SelectedEntry is not { } entryItem)
            return;
        int? replaceId = replaceSelected ? Selected?.Id : null;
        int? attachGroupId = null;
        InstrumentVariantRule? rule = null;

        if (asVariant && Selected is { } sel)
        {
            var existingRule = PreviewAudioService.GetVariantRule(sel.Id);
            attachGroupId = existingRule?.GroupId > 0 ? existingRule.GroupId : sel.Id;
        }
        if (sidFontVm.ActiveCell is { } cell && (asVariant || PreviewAudioService.GetVariantRule(replaceId ?? 0) is not null))
        {
            var (minP, maxP) = InstrumentVariantRule.RegisterBounds(cell.Register);
            var (minV, maxV) = InstrumentVariantRule.VelocityBounds(cell.VelocityBand);
            var (minD, maxD) = InstrumentVariantRule.DurationBounds(cell.Duration);
            rule = new InstrumentVariantRule
            {
                GroupId = attachGroupId ?? replaceId ?? 0,
                GroupName = Selected?.Name ?? entryItem.Entry.Name,
                MinPitch = minP,
                MaxPitch = maxP,
                MinVelocity = minV,
                MaxVelocity = maxV,
                MinDurationSec = minD,
                MaxDurationSec = maxD,
                Articulation = cell.Articulation is "legato" or "retrigger" ? cell.Articulation : "any",
            };
        }

        var ins = PreviewAudioService.ImportOrReplaceFromSidFontTier(
            tier, entryItem.Entry.Name, replaceId, rule, attachGroupId);
        if (ins is null)
            return;
        RefreshInstruments();
        Select(ins.Id);
        WorkspaceModeIndex = 0;
    }

    public async Task RefreshLiveSpectrogramAsync()
    {
        _liveSpecCts?.Cancel();
        _liveSpecCts?.Dispose();
        _liveSpecCts = null;

        if (Selected is not { } item)
        {
            LiveSpecVisual = null;
            LiveRefVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }
        var cts = new CancellationTokenSource();
        _liveSpecCts = cts;
        var ct = cts.Token;

        var ins = item.Def;
        var genome = PreviewAudioService.GetInstrumentGenome(ins.Id, ins);
        var filter = PreviewAudioService.GetInstrumentFilter(ins.Id);
        string chip = _session.Is6581 ? "6581" : "8580";
        int ms = Math.Max(1, _session.Multispeed);
        var layer = SidFontLayer.FromNative(in genome, in filter, chip);
        var tier = new SidFontTier
        {
            Kind = filter.FiltEnabled != 0 ? SidFontTierKinds.Filtered1v : SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = [chip],
            NeedsFilter = filter.FiltEnabled != 0,
            Layers = [layer],
        };

        string? sf2Path = _session.HasSoundFont ? _session.SoundFontPath : null;
        bool isPerc = ins.IsAutotunedPerc || (ins.BaseProg is int bp && bp >= GmPrograms.PercTimpani);
        int? gmProg = isPerc ? 0 : ResolveGmProgramForInstrument(ins);
        int refPitch = isPerc ? (ResolvePercNoteForInstrument(ins) ?? 38) : 60;

        IsRenderingVisuals = true;
        try
        {
            var (vis, refVis) = await Task.Run(() =>
            {
                var (_, sidVis) = SidFontRenderer.RenderTierMonoAndVisual(tier, 60, 0.85f, 0.85f, ms);
                SidFontVisualRecord? sf2Vis = null;
                if (!string.IsNullOrWhiteSpace(sf2Path) && gmProg is int prog)
                {
                    float[] sf2Mono = SidFontRenderer.RenderSf2ReferenceMono(
                        sf2Path, prog, isPerc, refPitch, 0.85f,
                        SidFontRenderer.DefaultSampleRate, midiVelocity: 96, legato: false);
                    if (sf2Mono.Length > 0)
                        sf2Vis = SidFontVisuals.ComputeVisualRecord(sf2Mono, (int)SidFontRenderer.DefaultSampleRate);
                }
                return (sidVis, sf2Vis);
            }, ct);

            if (!ct.IsCancellationRequested && ReferenceEquals(Selected, item))
            {
                LiveSpecVisual = vis;
                LiveRefVisual = refVis;
                VisualsUpdated?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection or SF2 change
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(Selected, item))
            {
                LiveSpecVisual = null;
                LiveRefVisual = null;
                VisualsUpdated?.Invoke();
            }
            _session.NotifyMessage($"ERROR rendering spectrogram: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_liveSpecCts, cts))
                IsRenderingVisuals = false;
        }
    }

    private static int? ResolveGmProgramForInstrument(InstrumentDef ins)
    {
        if (ins.BaseProg is int bp and >= 0 and <= 127)
            return bp;

        foreach (var ev in PreviewAudioService.LastPreviewTimeline)
        {
            if (ev.SidInstId == ins.Id && ev.Prog is >= 0 and <= 127)
                return ev.Prog;
        }

        string name = ins.Name?.Trim() ?? "";
        if (name.Length == 0)
            return null;

        if (name.Length >= 3 && int.TryParse(name.AsSpan(0, 3), NumberStyles.Integer, CultureInfo.InvariantCulture, out int prefixProg)
            && prefixProg is >= 0 and <= 127)
        {
            return prefixProg;
        }

        int? bestProg = null;
        int bestLen = 0;
        for (int p = 0; p < Catalog.GmNames.Length; p++)
        {
            string shortName = Catalog.GmShortName(p);
            if (shortName.Length > bestLen && name.Contains(shortName, StringComparison.OrdinalIgnoreCase))
            {
                bestLen = shortName.Length;
                bestProg = p;
            }
        }
        return bestProg;
    }

    private static int? ResolvePercNoteForInstrument(InstrumentDef ins)
    {
        foreach (var ev in PreviewAudioService.LastPreviewTimeline)
        {
            if (ev.SidInstId == ins.Id && ev.Pitch is >= 27 and <= 87)
                return ev.Pitch;
        }
        return ins.BaseProg switch
        {
            GmPrograms.PercTimpani => 47,
            GmPrograms.PercSnare => 38,
            GmPrograms.PercCymbal => 49,
            GmPrograms.PercHighBell => 56,
            GmPrograms.PercWoodblock => 76,
            GmPrograms.PercShaker => 70,
            GmPrograms.PercTambourine => 54,
            _ => 38,
        };
    }

    public async Task BuildFromSf2Async()
    {
        var progs = new List<int>();
        if (Sf2Prog1 >= 0) progs.Add(Sf2Prog1);
        if (Sf2Prog2 > 0) progs.Add(Sf2Prog2 - 1);
        if (Sf2Prog3 > 0) progs.Add(Sf2Prog3 - 1);
        if (progs.Count == 0) progs.Add(73);
        string name = string.Join("+", progs.Select(p => Catalog.GmShortName(p).Split(' ')[0]));

        bool is6581 = _session.Is6581;
        int ms = _session.Multispeed;
        double bright = _session.Brightness;
        string? sf2 = ProjectSession.NullIfBlank(_session.SoundFontPath);

        IsBuildingSf2 = true;
        using var activity = _progress.Begin(
            status: Loc.Format("SynthBuildingSf2Status", name),
            isIndeterminate: true,
            animateScope: true,
            showInTaskbar: false,
            priority: ActivityPriority.Foreground);
        try
        {
            var built = await Task.Run(() => PreviewAudioService.BuildInstrumentFromSf2Progs(sf2, progs.ToArray(), name, is6581, ms, bright));
            RefreshInstruments();
            Select(built.Id);
        }
        finally
        {
            IsBuildingSf2 = false;
        }
    }

    /// <summary>Renders the SID preview (runs autotune when enabled) and refreshes the instrument list.</summary>
    public async Task AutotuneAllAsync()
    {
        if (!_session.HasMidi || IsBusy || IsMixOptimizing) return;
        IsBusy = true;
        try
        {
            await _preview.AutotuneAndRefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ───────────────────────────── Mix & Filter Optimization ─────────────────────────────

    private sealed class UiMixProgress(Action<MixOptimizationProgress> onReport) : IProgress<MixOptimizationProgress>
    {
        public void Report(MixOptimizationProgress value) => onReport(value);
    }

    public async Task OptimizeMixAndFiltersAsync()
    {
        if (!_session.HasMidi || IsBusy || IsMixOptimizing)
            return;
        if (!_session.TryBuildOptions(out var opts, out string? error) || opts is null)
        {
            _session.NotifyMessage($"ERROR: {error ?? "Invalid conversion options."}");
            return;
        }

        var effort = SelectedMixEffort;
        var cts = new CancellationTokenSource();
        _mixOptCts?.Cancel();
        _mixOptCts?.Dispose();
        _mixOptCts = cts;

        IsMixOptimizing = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var activity = _progress.Begin(
            status: Loc.Instance["MixOptStarting"],
            isIndeterminate: false,
            animateScope: true,
            showInTaskbar: true,
            priority: ActivityPriority.Foreground,
            onCancel: CancelMixOptimization);

        var progress = new UiMixProgress(p =>
        {
            if (!ReferenceEquals(_mixOptCts, cts))
                return;
            string stageLabel = FormatMixOptStage(p.Stage);
            int sec = (int)sw.Elapsed.TotalSeconds;
            string statusText = sec > 0
                ? $"{p.Percent}% · {stageLabel} ({sec}s)"
                : $"{p.Percent}% · {stageLabel}";
            activity.Report(status: statusText, percent: p.Percent, isIndeterminate: false);
        });

        bool preferTrackOverrides = PreferTrackOverrides;
        bool useLoadedOnly = UseLoadedInstrumentsOnly && HasInstruments;
        try
        {
            bool cancelled = await Task.Run(() =>
            {
                try
                {
                    PreviewAudioService.RunPostImportMixOptimization(opts, effort, progress, cts.Token, preferTrackOverrides, useLoadedOnly);
                    return false;
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested)
                {
                    return true;
                }
            }, cts.Token);

            if (cancelled || cts.IsCancellationRequested)
            {
                _session.NotifyMessage(Loc.Instance["MixOptCancelled"]);
                return;
            }

            IsMixReportExpanded = true;
            RefreshMixOptimizationState();
            RefreshInstruments();
            await _preview.AutotuneAndRefreshAsync();
            _session.NotifyMessage(MixReportMetricsText);
        }
        catch (OperationCanceledException)
        {
            _session.NotifyMessage(Loc.Instance["MixOptCancelled"]);
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR in Mix & Filter optimization: {ex.Message}");
        }
        finally
        {
            IsMixOptimizing = false;
            if (ReferenceEquals(_mixOptCts, cts))
                _mixOptCts = null;
            cts.Dispose();
        }
    }

    public void CancelMixOptimization() => _mixOptCts?.Cancel();

    public async Task ResetMixOptimizationOverlayAsync()
    {
        if (IsBusy || IsMixOptimizing)
            return;
        IsBusy = true;
        try
        {
            PreviewAudioService.ClearMixOptimizationOverlay();
            RefreshMixOptimizationState();
            RefreshInstruments();
            if (_session.HasMidi)
                await _preview.AutotuneAndRefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task BuildComboSuggestionAsync(ComboSuggestionRowVm? row)
    {
        if (row is null || row.IsApplied || !_session.HasMidi || IsBusy || IsMixOptimizing)
            return;
        if (!_session.TryBuildOptions(out var opts, out string? error) || opts is null)
        {
            _session.NotifyMessage($"ERROR: {error ?? "Invalid conversion options."}");
            return;
        }

        var effort = SelectedMixEffort;
        IsBusy = true;
        try
        {
            var built = await Task.Run(
                () => PreviewAudioService.BuildSongLocalCombo(opts, row.Model, effort, CancellationToken.None));
            if (built is null)
            {
                _session.NotifyMessage(Loc.Instance["MixOptComboBuildFailed"]);
                return;
            }

            row.Model = row.Model with { IsApplied = true, BuiltInstrumentId = built.InstrumentId };
            row.IsApplied = true;
            row.BuiltInstrumentId = built.InstrumentId;
            RefreshMixOptimizationState();
            RefreshInstruments();
            Select(built.InstrumentId);
            await _preview.AutotuneAndRefreshAsync();
            _session.NotifyMessage(Loc.Format("MixOptBuiltComboLog", built.InstrumentId, built.Instrument.Name));
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR building combo instrument: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ExportComboToCustomSidFontAsync(string targetPath, int instId, IReadOnlyList<int>? comboProgs = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            return;
        string sidModel = _session.Is6581 ? "6581" : "8580";
        int multispeed = Math.Max(1, _session.Multispeed);
        try
        {
            await Task.Run(() => PreviewAudioService.ExportInstrumentToCustomSidFont(
                targetPath,
                instId,
                sidModel,
                multispeed,
                comboProgs));
            _session.NotifyMessage(Loc.Format("MixOptExportedSidFont", Path.GetFileName(targetPath), instId));
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR exporting .sidfont: {ex.Message}");
        }
    }

    public void RefreshMixOptimizationState()
    {
        var layer = PreviewAudioService.GetActiveMixOptimizationLayer();
        if (layer is not { IsActive: true, Report: { } report })
        {
            HasMixOptimizationOverlay = false;
            MixReportHeaderText = "";
            MixReportMetricsText = "";
            MixStatFiltersValue = "0";
            MixStatVolValue = "0";
            MixStatTiersValue = "0";
            MixStatSubVarsValue = "0";
            MixStatLossValue = "0.000 → 0.000";
            IsMixLossImproved = false;
            MixReportNoSf2Warning = null;
            if (ComboSuggestions.Count > 0)
                ComboSuggestions.Clear();
            OnPropertyChanged(nameof(HasComboSuggestions));
            OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
            OnPropertyChanged(nameof(MixComboSuggestionsLabel));
            return;
        }

        HasMixOptimizationOverlay = true;
        string effortLabel = (layer.Effort ?? "").Trim().ToLowerInvariant() switch
        {
            "standard" => Loc.Instance["MixOptEffortStandard"],
            "thorough" => Loc.Instance["MixOptEffortThorough"],
            _ => Loc.Instance["MixOptEffortFast"],
        };
        MixReportHeaderText = Loc.Format("MixOptReportHeader", effortLabel, report.ElapsedSeconds);
        MixReportMetricsText = Loc.Format(
            "MixOptReportMetrics",
            report.ResolvedFilterConflicts,
            report.ChipVolumeAdjustments,
            report.TierChanges,
            report.UnifiedSubVariants,
            report.BeforeMixLoss,
            report.AfterMixLoss);
        MixStatFiltersValue = report.ResolvedFilterConflicts.ToString(CultureInfo.CurrentUICulture);
        MixStatVolValue = report.ChipVolumeAdjustments.ToString(CultureInfo.CurrentUICulture);
        MixStatTiersValue = report.TierChanges.ToString(CultureInfo.CurrentUICulture);
        MixStatSubVarsValue = report.UnifiedSubVariants.ToString(CultureInfo.CurrentUICulture);
        MixStatLossValue = $"{report.BeforeMixLoss:F3} → {report.AfterMixLoss:F3}";
        IsMixLossImproved = report.AfterMixLoss + 0.0005 < report.BeforeMixLoss;
        MixReportNoSf2Warning = report.RanWithSf2 ? null : Loc.Instance["MixOptNoSf2Info"];

        var incoming = report.ComboSuggestions ?? [];
        bool sameIds = ComboSuggestions.Count == incoming.Count;
        if (sameIds)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                if (!string.Equals(ComboSuggestions[i].SuggestionId, incoming[i].SuggestionId, StringComparison.Ordinal))
                {
                    sameIds = false;
                    break;
                }
            }
        }

        if (sameIds)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                var s = incoming[i];
                var row = ComboSuggestions[i];
                row.Model = s;
                row.SavingsBadge = FormatVoiceSavingsBadge(s.EstimatedVoiceSavings);
                row.LocalizedReason = FormatComboReason(s);
                row.IsApplied = s.IsApplied;
                row.BuiltInstrumentId = s.BuiltInstrumentId;
            }
        }
        else
        {
            ComboSuggestions.Clear();
            foreach (var s in incoming)
                ComboSuggestions.Add(new ComboSuggestionRowVm(s, FormatVoiceSavingsBadge(s.EstimatedVoiceSavings), FormatComboReason(s)));
        }

        OnPropertyChanged(nameof(HasComboSuggestions));
        OnPropertyChanged(nameof(ShowComboSuggestionsPanel));
        OnPropertyChanged(nameof(MixComboSuggestionsLabel));
    }

    private static string FormatVoiceSavingsBadge(int savings) =>
        savings == 1
            ? Loc.Instance["MixOptVoiceSavingsSingular"]
            : Loc.Format("MixOptVoiceSavingsPlural", savings);

    private static string FormatComboReason(ComboInstrumentSuggestion s)
    {
        if (s.OverlapRatio is not { } overlap)
            return s.Reason;

        string pct = $"{Math.Round(overlap * 100):0}%";
        string voices = FormatVoiceSavingsBadge(s.EstimatedVoiceSavings);
        string core = !string.IsNullOrWhiteSpace(s.MatchedSidFontComboId)
            ? Loc.Format("MixOptComboReasonSidFont", s.MatchedSidFontComboId, pct, voices)
            : s.IsParallelInterval
                ? Loc.Format("MixOptComboReasonParallel", pct, voices)
                : Loc.Format("MixOptComboReasonRhythmic", pct, voices);

        return s.SavesFilterContention
            ? $"{core} · {Loc.Instance["MixOptComboFilterContention"]}"
            : core;
    }

    private static string FormatMixOptStage(string? stage) => (stage ?? "").Trim() switch
    {
        "Stage A" => Loc.Instance["MixOptStageA"],
        "Stage B" => Loc.Instance["MixOptStageB"],
        "Stage C1" => Loc.Instance["MixOptStageC1"],
        "Stage C2" => Loc.Instance["MixOptStageC2"],
        "Stage C3" => Loc.Instance["MixOptStageC3"],
        "Finalize" => Loc.Instance["MixOptStageFinalize"],
        "Done" => Loc.Instance["MixOptStageDone"],
        _ => Loc.Instance["MixOptStarting"],
    };

    // ───────────────────────────── Editor load ─────────────────────────────

    private void LoadEditor(InstrumentDef ins)
    {
        _loading = true;
        try
        {
            IdText = $"#{ins.Id:D2}";
            InstName = ins.Name;
            Attack = (ins.Ad >> 4) & 0x0F;
            Decay = ins.Ad & 0x0F;
            Sustain = (ins.Sr >> 4) & 0x0F;
            Release = ins.Sr & 0x0F;
            FirstWaveText = $"0x{ins.FirstWave:X2}";
            GateTimerText = $"0x{ins.GateTimer:X2}";
            VibDelayText = $"0x{ins.VibDelay:X2}";
            PointersText = PreviewAudioService.GetInstrumentRegressionInfo(ins.Id)
                ?? $"WtPtr:{ins.WtPtr}  PtPtr:{ins.PtPtr}  FtPtr:{ins.FtPtr}  StPtr:{ins.StPtr}";

            var filt = PreviewAudioService.GetInstrumentFilter(ins.Id);
            FilterEnabled = filt.FiltEnabled != 0;
            FilterModeIndex = filt.FiltMode switch { Gt2Constants.FilterBp => 1, Gt2Constants.FilterHp => 2, _ => 0 };
            Cutoff = filt.FiltCutoff;
            Resonance = Math.Clamp((int)filt.FiltRes, 0, 15);

            var genome = PreviewAudioService.GetInstrumentGenome(ins.Id, ins);
            PulseWidth = Math.Clamp((int)genome.PtInit, 0, 4095);
            PulseLfo = Math.Clamp((int)genome.PtLfoSpeed, 0, 64);
            VibratoEnabled = genome.HasVib != 0;
            VibratoDelay = genome.VibDelay;
            // Map GT2 right-shift (7=subtle..2=strong) to intuitive UI depth (1..6, 0=off)
            VibratoDepth = genome.HasVib != 0 && genome.VibShift is >= 2 and <= 7
                ? 8 - genome.VibShift
                : 0;
            UpdateRegisterHex(ins);
            RebuildSteps(ins);
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateRegisterHex(InstrumentDef ins) => RegisterHex = $"AD=${ins.Ad:X2}  SR=${ins.Sr:X2}";

    // ───────────────────────────── Editor → model ─────────────────────────────

    public void CommitName()
    {
        if (_loading || Current is null || string.IsNullOrWhiteSpace(InstName)) return;
        Current.Name = InstName.Trim();
        PreviewAudioService.MarkInstrumentCustomized(Current);
        RefreshInstruments();
    }

    partial void OnAttackChanged(int value) => ApplyAdsr();
    partial void OnDecayChanged(int value) => ApplyAdsr();
    partial void OnSustainChanged(int value) => ApplyAdsr();
    partial void OnReleaseChanged(int value) => ApplyAdsr();

    private void ApplyAdsr()
    {
        if (_loading || Current is null) return;
        int a = Math.Clamp(Attack, 0, 15), d = Math.Clamp(Decay, 0, 15), s = Math.Clamp(Sustain, 0, 15), r = Math.Clamp(Release, 0, 15);
        Current.Ad = (byte)((a << 4) | d);
        Current.Sr = (byte)((s << 4) | r);
        PreviewAudioService.MarkInstrumentCustomized(Current);
        UpdateRegisterHex(Current);
        Selected?.NotifyAdsrChanged();
    }

    partial void OnFilterEnabledChanged(bool value) => ApplyFilter2();
    partial void OnFilterModeIndexChanged(int value) => ApplyFilter2();
    partial void OnCutoffChanged(double value) => ApplyFilter2();
    partial void OnResonanceChanged(double value) => ApplyFilter2();

    private void ApplyFilter2()
    {
        if (_loading || Current is null) return;
        byte cutoff = (byte)Math.Clamp((int)Math.Round(Cutoff), 0, 255);
        byte res = (byte)Math.Clamp((int)Math.Round(Resonance), 0, 15);
        byte mode = FilterModeIndex switch { 1 => Gt2Constants.FilterBp, 2 => Gt2Constants.FilterHp, _ => Gt2Constants.FilterLp };
        var filt = PreviewAudioService.GetInstrumentFilter(Current.Id);
        filt.FiltEnabled = FilterEnabled ? (byte)1 : (byte)0;
        filt.FiltMode = mode;
        filt.FiltCutoff = cutoff;
        filt.FiltRes = res;
        filt.FiltVoiceMask = 0x07;
        Current.FtPtr = FilterEnabled ? Math.Max(1, Current.FtPtr) : 0;
        PreviewAudioService.SetInstrumentFilter(Current.Id, filt);
    }

    partial void OnPulseWidthChanged(double value) => ApplyPulse();
    partial void OnPulseLfoChanged(double value) => ApplyPulse();

    private void ApplyPulse()
    {
        if (_loading || Current is null) return;
        ushort pw = (ushort)Math.Clamp((int)Math.Round(PulseWidth), 0, 4095);
        byte lfo = (byte)Math.Clamp((int)Math.Round(PulseLfo), 0, 64);
        var g = PreviewAudioService.GetInstrumentGenome(Current.Id, Current);
        g.PtInit = pw;
        g.PtLfoSpeed = lfo;
        g.PtLfoTicks = lfo > 0 ? (byte)24 : (byte)0;
        Current.PtPtr = pw > 0 ? Math.Max(1, Current.PtPtr) : 0;
        PreviewAudioService.SetInstrumentGenome(Current.Id, g);
    }

    partial void OnVibratoEnabledChanged(bool value) => ApplyVibrato();
    partial void OnVibratoDelayChanged(double value) => ApplyVibrato();
    partial void OnVibratoDepthChanged(double value) => ApplyVibrato();

    private void ApplyVibrato()
    {
        if (_loading || Current is null) return;
        bool hasVib = VibratoEnabled && VibratoDepth >= 1;
        byte delay = (byte)Math.Clamp((int)Math.Round(VibratoDelay), 0, 255);
        int uiDepth = Math.Clamp((int)Math.Round(VibratoDepth), 0, 6);
        byte gt2Shift = uiDepth > 0 ? (byte)Math.Clamp(8 - uiDepth, 2, 7) : (byte)0;
        var g = PreviewAudioService.GetInstrumentGenome(Current.Id, Current);
        g.HasVib = hasVib ? (byte)1 : (byte)0;
        g.VibDelay = hasVib ? delay : (byte)0;
        g.VibShift = gt2Shift;
        g.VibCmp = hasVib ? (byte)(g.VibCmp >= 2 ? (g.VibCmp & 0x7E) : 4) : (byte)0;
        Current.VibDelay = hasVib ? delay : (byte)0;
        PreviewAudioService.SetInstrumentGenome(Current.Id, g);
        _loading = true;
        try { VibDelayText = $"0x{Current.VibDelay:X2}"; }
        finally { _loading = false; }
    }

    public void CommitRegisters()
    {
        if (_loading || Current is null) return;
        if (TryParseHexByte(FirstWaveText, out byte fw)) Current.FirstWave = fw;
        if (TryParseHexByte(GateTimerText, out byte gt)) Current.GateTimer = gt;
        if (TryParseHexByte(VibDelayText, out byte vd)) Current.VibDelay = vd;
        PreviewAudioService.MarkInstrumentCustomized(Current);
        FirstWaveText = $"0x{Current.FirstWave:X2}";
        GateTimerText = $"0x{Current.GateTimer:X2}";
        VibDelayText = $"0x{Current.VibDelay:X2}";
    }

    // ───────────────────────────── Wavetable sequencer ─────────────────────────────

    internal static (string Label, byte Wave)[] WaveChoices =>
    [
        (Loc.Instance["SynthWaveTri"], 0x11), (Loc.Instance["SynthWaveSaw"], 0x21), (Loc.Instance["SynthWavePul"], 0x41), (Loc.Instance["SynthWaveNoi"], 0x81),
        (Loc.Instance["SynthWaveTs"], 0x31), (Loc.Instance["SynthWaveTp"], 0x51), (Loc.Instance["SynthWaveSp"], 0x61),
        (Loc.Instance["SynthWaveTsp"], 0x71), ("RING · Ring-Mod ($15)", 0x15), ("SYNC · Hard-Sync ($23)", 0x23),
        ("TRI Release ($10)", 0x10), ("SAW Release ($20)", 0x20), ("PUL Release ($40)", 0x40), ("NOI Release ($80)", 0x80),
        ($"{Loc.Instance["WtHold"]}: 1 Tick ($01)", 0x01), ($"{Loc.Instance["WtHold"]}: 2 Ticks ($02)", 0x02), ($"{Loc.Instance["WtHold"]}: 3 Ticks ($03)", 0x03),
        ($"{Loc.Instance["WtHold"]}: 4 Ticks ($04)", 0x04), ($"{Loc.Instance["WtHold"]}: 6 Ticks ($06)", 0x06), ($"{Loc.Instance["WtHold"]}: 8 Ticks ($08)", 0x08),
        ($"{Loc.Instance["WtHold"]}: 9 Ticks ($09)", 0x09), ($"{Loc.Instance["WtHold"]}: 12 Ticks ($0C)", 0x0C), ($"{Loc.Instance["WtHold"]}: 15 Ticks ($0F)", 0x0F),
    ];

    internal static (string Label, byte Note)[] NoteChoices => BuildNoteChoices();

    private static (string Label, byte Note)[] BuildNoteChoices()
    {
        var list = new List<(string, byte)> { (Loc.Instance["SynthNoteUnchanged"], 0x80) };
        for (int st = -12; st <= -1; st++)
            list.Add((Loc.Format("SynthNoteSemiMinus", -st), (byte)((128 + st) & 0x7F)));
        list.Add((Loc.Instance["SynthNoteRoot"], 0x00));
        for (int st = 1; st <= 24; st++)
            list.Add((Loc.Format("SynthNoteSemiPlus", st), (byte)st));
        string[] noteNames = ["C-", "C#", "D-", "D#", "E-", "F-", "F#", "G-", "G#", "A-", "A#", "B-"];
        for (int midi = 12; midi <= 95; midi++)
        {
            byte gtAbs = (byte)(0x80 + midi);
            list.Add((Loc.Format("SynthNoteFixed", $"{noteNames[midi % 12]}{midi / 12}", $"{gtAbs:X2}"), gtAbs));
        }
        return list.ToArray();
    }

    private void RebuildSteps(InstrumentDef ins)
    {
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(ins);
        var active = raw.Where(s => s.Wave != 0xFF).ToList();
        int loop = raw.FirstOrDefault(s => s.Wave == 0xFF).Note;
        WtSteps.Clear();
        for (int i = 0; i < active.Count; i++)
            WtSteps.Add(new WtStepVm(this, i, active[i].Wave, active[i].Note));
        foreach (var s in WtSteps) s.RefreshNav();

        bool prev = _loading;
        _loading = true;
        try
        {
            var items = new List<string> { Loc.Instance["WtLoopOff"] };
            items.AddRange(Enumerable.Range(1, WtSteps.Count).Select(s => s.ToString("D2", CultureInfo.InvariantCulture)));
            LoopItems = items;
            LoopIndex = Math.Clamp(loop, 0, WtSteps.Count);
        }
        finally { _loading = prev; }
        UpdateLoopMarkers();
        OnPropertyChanged(nameof(CanAddStep));
    }

    private void UpdateLoopMarkers()
    {
        foreach (var s in WtSteps) s.IsLoopTarget = LoopIndex > 0 && s.Index == LoopIndex - 1;
    }

    internal void CommitSteps()
    {
        if (_loading || Current is null) return;
        var merged = WtSteps.Select(s => (s.Wave, s.Note)).ToList();
        merged.Add((0xFF, (byte)Math.Clamp(LoopIndex, 0, WtSteps.Count)));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, merged);
    }

    partial void OnLoopIndexChanged(int value)
    {
        UpdateLoopMarkers();
        if (_loading || Current is null || value < 0) return;
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(Current);
        var active = raw.Where(s => s.Wave != 0xFF).Select(s => (s.Wave, s.Note)).ToList();
        active.Add((0xFF, (byte)value));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, active);
    }

    public void AddStep()
    {
        if (Current is null) return;
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(Current);
        var active = raw.Where(s => s.Wave != 0xFF).Select(s => (s.Wave, s.Note)).ToList();
        byte loop = raw.FirstOrDefault(s => s.Wave == 0xFF).Note;
        if (active.Count < 15)
            active.Add((0x41, 0x00));
        active.Add((0xFF, loop));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, active);
        RebuildSteps(Current);
    }

    public void MoveStep(WtStepVm step, int delta)
    {
        if (Current is null) return;
        int i = step.Index, j = i + delta;
        if (j < 0 || j >= WtSteps.Count) return;
        var list = WtSteps.Select(s => (s.Wave, s.Note)).ToList();
        (list[i], list[j]) = (list[j], list[i]);
        list.Add((0xFF, (byte)Math.Clamp(LoopIndex, 0, list.Count)));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, list);
        RebuildSteps(Current);
    }

    public void DeleteStep(WtStepVm step)
    {
        if (Current is null || WtSteps.Count <= 1) return;
        var list = WtSteps.Where(s => s != step).Select(s => (s.Wave, s.Note)).ToList();
        int loop = Math.Min(LoopIndex, list.Count);
        list.Add((0xFF, (byte)loop));
        PreviewAudioService.SetInstrumentWavetableSteps(Current, list);
        RebuildSteps(Current);
    }

    public void ApplyPreset(params (byte Wave, byte Note)[] steps)
    {
        if (Current is null) return;
        PreviewAudioService.SetInstrumentWavetableSteps(Current, steps);
        RebuildSteps(Current);
    }

    public void PresetMajor() => ApplyPreset((0x41, 0), (0x41, 4), (0x41, 7), (0xFF, 1));
    public void PresetMinor() => ApplyPreset((0x41, 0), (0x41, 3), (0x41, 7), (0xFF, 1));
    public void PresetOctave() => ApplyPreset((0x21, 0), (0x21, 12), (0xFF, 1));
    public void PresetDrum() => ApplyPreset((0x81, 0), (0x11, 0), (0x11, 0), (0xFF, 0));

    // ───────────────────────────── Audition ─────────────────────────────

    private static InstrumentDef? ResolveComboRoot(InstrumentDef? ins)
    {
        if (ins is null)
            return null;
        if (ins.ExtraLayers is { Count: > 0 } || ins.DualLayerInstId > 0)
            return ins;
        return PreviewAudioService.LastSidInstruments.FirstOrDefault(p =>
            p.DualLayerInstId == ins.Id || (p.ExtraLayers?.Any(e => e.InstId == ins.Id) ?? false));
    }

    public void Audition(int midi, float autoReleaseSec = 0.0f)
    {
        if (Current is null) return;
        int resolvedId = PreviewAudioService.ResolveVariantInstrumentId(Current.Id, midi, AuditionVelocity, 0.75f, false);
        var all = PreviewAudioService.LastSidInstruments;
        var resolvedDef = all.FirstOrDefault(i => i.Id == resolvedId) ?? Current;

        if (!AuditionSelectedLayerOnly && ResolveComboRoot(resolvedDef) is { } comboRoot)
        {
            var layers = new List<(InstrumentDef Ins, float DetuneCents, byte LayerVol)>
            {
                (comboRoot, 0.0f, (byte)15)
            };
            if (comboRoot.ExtraLayers is { Count: > 0 } extra)
            {
                foreach (var ex in extra)
                {
                    if (all.FirstOrDefault(i => i.Id == ex.InstId) is { } subDef)
                        layers.Add((subDef, ex.DetuneCents, ex.LayerVol));
                }
            }
            else if (comboRoot.DualLayerInstId > 0 && all.FirstOrDefault(i => i.Id == comboRoot.DualLayerInstId) is { } dualDef)
            {
                layers.Add((dualDef, 0.0f, (byte)15));
            }
            PreviewAudioService.AuditionSidInstrumentLayers(layers, midi, _session.Is6581, _session.Multispeed, autoReleaseSec);
            return;
        }

        PreviewAudioService.AuditionSidInstrument(resolvedDef, midi, _session.Is6581, _session.Multispeed, autoReleaseSec);
    }

    public static void ReleaseAuditionNote(int midi) => PreviewAudioService.ReleaseAuditionNote(midi);

    public static void ReleaseAudition() => PreviewAudioService.ReleaseAudition();

    private static bool TryParseHexByte(string? text, out byte value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        else if (s.StartsWith('$')) s = s[1..];
        return byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
