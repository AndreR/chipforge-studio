using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ChipForge.Core;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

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
    private bool _committingTables;
    private bool _suppressSelectionClear;
    private bool _restoringUndo;
    private bool _suppressUndoPush;
    private CancellationTokenSource? _liveSpecCts;
    private CancellationTokenSource? _mixOptCts;

    private readonly MidiInputService _midiIn;
    private readonly bool _ownsMidiIn;
    private readonly HashSet<int> _heldAuditionNotes = [];
    private readonly HashSet<int> _heldMidiNotes = [];
    private bool _disposed;

    public SynthViewModel(
        ProjectSession session,
        PreviewController preview,
        AppProgressService? progress = null,
        MidiInputService? midiInput = null)
    {
        _session = session;
        _preview = preview;
        _progress = progress ?? new AppProgressService();
        _ownsMidiIn = midiInput is null;
        _midiIn = midiInput ?? new MidiInputService();
        _session.MidiLoaded += RefreshInstruments;
        _session.TracksChanged += RefreshInstruments;
        _session.PropertyChanged += OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged += OnLocPropertyChanged;
        PreviewAudioService.InstrumentsCustomized += OnPreviewInstrumentsCustomized;
        _midiIn.NoteOn += OnMidiNoteOn;
        _midiIn.NoteOff += OnMidiNoteOff;
        _midiIn.SelectedDeviceIndexChanged += OnMidiSelectedDeviceIndexChanged;
        _midiIn.DevicesRefreshed += OnMidiDevicesRefreshed;
        Sf2Programs = [.. Catalog.GmNames];
        Sf2ProgramsOptional = [Loc.Instance["SynthSf2None"], .. Catalog.GmNames];
        if (_ownsMidiIn)
            _midiIn.RefreshDevices();
        RefreshInstruments();
    }

    public void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        _session.MidiLoaded -= RefreshInstruments;
        _session.TracksChanged -= RefreshInstruments;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        Loc.Instance.PropertyChanged -= OnLocPropertyChanged;
        PreviewAudioService.InstrumentsCustomized -= OnPreviewInstrumentsCustomized;
        _midiIn.NoteOn -= OnMidiNoteOn;
        _midiIn.NoteOff -= OnMidiNoteOff;
        _midiIn.SelectedDeviceIndexChanged -= OnMidiSelectedDeviceIndexChanged;
        _midiIn.DevicesRefreshed -= OnMidiDevicesRefreshed;
        ReleaseAllAuditionNotes();
        if (_ownsMidiIn)
            _midiIn.Dispose();
        _liveSpecCts?.Cancel();
        _liveSpecCts?.Dispose();
        _liveSpecCts = null;
        _mixOptCts?.Cancel();
        _mixOptCts?.Dispose();
        _mixOptCts = null;
    }

    private void OnLocPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]")) return;
        if (_ownsMidiIn)
            _midiIn.RefreshDevices();
        int savedEffort = _mixOptEffortIndex;
        int savedReg = _ruleRegisterIndex;
        int savedVel = _ruleVelocityIndex;
        int savedDur = _ruleDurationIndex;
        int savedArt = _ruleArticulationIndex;
        int savedSf2P2 = Sf2Prog2;
        int savedSf2P3 = Sf2Prog3;

        if (Sf2ProgramsOptional.Count > 0)
            Sf2ProgramsOptional[0] = Loc.Instance["SynthSf2None"];
        Sf2Prog2 = savedSf2P2;
        Sf2Prog3 = savedSf2P3;
        OnPropertyChanged(nameof(Sf2Prog2));
        OnPropertyChanged(nameof(Sf2Prog3));

        foreach (var pt in PtSteps) pt.RefreshLocale();
        foreach (var ft in FtSteps) ft.RefreshLocale();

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
        if (Current is { } cur)
            LoadEditor(cur);
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProjectSession.HasMidi))
        {
            OnPropertyChanged(nameof(CanOptimizeMix));
            OnPropertyChanged(nameof(CanUseLoadedInstrumentsOnly));
            OnPropertyChanged(nameof(CanAutotuneAll));
            OnPropertyChanged(nameof(CanResetAuto));
            OnPropertyChanged(nameof(ShowVariantRouting));
            OnPropertyChanged(nameof(ShowSf2SpectrogramHint));
        }
        if (e.PropertyName is nameof(ProjectSession.SoundFontPath) or nameof(ProjectSession.HasSoundFont))
        {
            OnPropertyChanged(nameof(ShowSf2SpectrogramHint));
            if (IsSpectrogramMode && HasSelection)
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
            if (_restoringUndo)
                return;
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
                OnPropertyChanged(nameof(CanExportSelectedToIns));
                RefreshMixOptimizationState();
                if (!_committingTables)
                    RebuildStRows();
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
    public ObservableCollection<PtStepVm> PtSteps { get; } = [];
    public ObservableCollection<FtStepVm> FtSteps { get; } = [];
    public ObservableCollection<StRowVm> StRows { get; } = [];
    public List<string> Sf2Programs { get; }
    public ObservableCollection<string> Sf2ProgramsOptional { get; }

    [ObservableProperty] private string _searchText = "";
    private InstrumentItem? _selected;
    public InstrumentItem? Selected
    {
        get => _selected;
        set
        {
            if (_suppressSelectionClear && value is null)
                return;
            int? prevId = _selected?.Id;
            if (SetProperty(ref _selected, value))
            {
                if (prevId is not null && prevId != value?.Id)
                    ReleaseAllAuditionNotes();
                OnSelectedChanged(value);
            }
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
    [ObservableProperty] private bool _filterLp = true;
    [ObservableProperty] private bool _filterBp;
    [ObservableProperty] private bool _filterHp;
    [ObservableProperty] private bool _filterV1 = true;
    [ObservableProperty] private bool _filterV2 = true;
    [ObservableProperty] private bool _filterV3 = true;
    [ObservableProperty] private bool _filterExt;
    [ObservableProperty] private double _cutoff = 128;
    [ObservableProperty] private double _resonance;
    [ObservableProperty] private double _pulseWidth = 2048;
    [ObservableProperty] private double _pulseLfo;
    [ObservableProperty] private bool _vibratoEnabled;
    [ObservableProperty] private double _vibratoDelay = 18;
    [ObservableProperty] private double _vibratoDepth = 3;
    [ObservableProperty] private double _vibratoSpeed = 4;
    [ObservableProperty] private string _firstWaveText = "0x09";
    [ObservableProperty] private string _gateTimerText = "0x02";
    [ObservableProperty] private string _vibDelayText = "0x00";
    [ObservableProperty] private bool _hardRestartEnabled = true;
    [ObservableProperty] private bool _gateOffEnabled = true;
    [ObservableProperty] private int _hardRestartTicks = 2;
    [ObservableProperty] private bool _firstWaveTestGate = true;
    [ObservableProperty] private bool _firstWaveLegatoNoReset;
    private byte _lastActiveFirstWave = 0x09;

    public decimal? HardRestartTicksDec
    {
        get => HardRestartTicks;
        set { if (value is { } v) HardRestartTicks = Math.Clamp((int)decimal.Round(v), 0, 63); }
    }
    [ObservableProperty] private string _pointersText = "";
    [ObservableProperty] private List<string> _loopItems = [Loc.Instance["WtLoopOff"]];
    [ObservableProperty] private int _loopIndex;
    [ObservableProperty] private int _tableEditorTabIndex;
    [ObservableProperty] private List<string> _ptLoopItems = [Loc.Instance["WtLoopOff"]];
    [ObservableProperty] private int _ptLoopIndex;
    [ObservableProperty] private List<string> _ftLoopItems = [Loc.Instance["WtLoopOff"]];
    [ObservableProperty] private int _ftLoopIndex;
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
    partial void OnHasVariantRoutingChanged(bool value) => OnPropertyChanged(nameof(ShowVariantRouting));
    public bool ShowVariantRouting => _session.HasMidi || HasVariantRouting;
    public bool ShowSf2SpectrogramHint => _session.HasMidi && !_session.HasSoundFont;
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
    [ObservableProperty] private string _mixStatLossValue = FormatLossRange(0.0, 0.0);
    [ObservableProperty] private bool _isMixLossImproved;
    [ObservableProperty] private string? _mixReportNoSf2Warning;

    public ObservableCollection<ComboSuggestionRowVm> ComboSuggestions { get; } = [];
    public bool HasComboSuggestions => ComboSuggestions.Count > 0;
    public bool CanExportSelectedToCustomSidFont => Current is not null && !IsBusy && !IsMixOptimizing;
    public bool CanExportSelectedToIns => Current is not null && !IsBusy && !IsMixOptimizing;
    public bool CanImportIns => !IsBusy && !IsMixOptimizing;
    public bool CanExportBank => HasInstruments && !IsBusy && !IsMixOptimizing;
    public bool CanOptimizeMix => _session.HasMidi && !IsBusy && !IsMixOptimizing;
    public bool CanAutotuneAll => _session.HasMidi && !IsBusy && !IsMixOptimizing;
    public bool CanResetMixOpt => HasMixOptimizationOverlay && !IsBusy && !IsMixOptimizing;
    public bool CanResetAuto => _session.HasMidi && !IsBusy && !IsMixOptimizing;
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
        OnPropertyChanged(nameof(CanDuplicateSelected));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        OnPropertyChanged(nameof(CanExportSelectedToIns));
        OnPropertyChanged(nameof(CanImportIns));
        OnPropertyChanged(nameof(CanExportBank));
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
        OnPropertyChanged(nameof(CanDuplicateSelected));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        OnPropertyChanged(nameof(CanExportSelectedToIns));
        OnPropertyChanged(nameof(CanImportIns));
        OnPropertyChanged(nameof(CanExportBank));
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
    public IReadOnlyList<string> RuleDurationOptions
    {
        get
        {
            var c = Loc.Instance.CurrentCulture;
            return
            [
                Loc.Instance["SynthRuleAll"],
                Loc.Format("SynthRuleDurShort", 0.35.ToString("0.##", c)),
                Loc.Format("SynthRuleDurLong", 0.35.ToString("0.##", c), 1.5.ToString("0.#", c)),
                Loc.Format("SynthRuleDurSustained", 1.5.ToString("0.#", c)),
                Loc.Instance["PresetCustom"],
            ];
        }
    }
    public IReadOnlyList<string> RuleArticulationOptions => [Loc.Instance["SynthRuleAll"], "Retrigger", "Legato"];

    public bool IsRackMode { get => WorkspaceModeIndex == 0; set { if (value) WorkspaceModeIndex = 0; } }
    public bool IsSpectrogramMode { get => WorkspaceModeIndex == 1; set { if (value) WorkspaceModeIndex = 1; } }
    public bool IsSidFontImportMode { get => WorkspaceModeIndex == 2; set { if (value) WorkspaceModeIndex = 2; } }
    public bool ShowRightWorkspace => HasSelection || IsSidFontImportMode;
    public bool IsComboInstrument => ResolveComboRoot(Current) is not null;
    public bool IsSelectedModifiedFromBaseline => Current is { } c && PreviewAudioService.IsInstrumentModifiedFromBaseline(c.Id);
    public bool ShowEmptyState => IsRackMode && !HasSelection;
    public string ReplaceSlotLabel => Selected is { } s
        ? Loc.Format("SynthReplaceSlot", $"#{s.Id:D2}")
        : Loc.Instance["SynthReplaceNoSelection"];
    public string AddVariantLabel => Selected is { } s
        ? Loc.Format("SynthAddVariant", $"#{s.Id:D2}")
        : "";

    public ObservableCollection<string> MidiInDevices => _midiIn.DeviceNames;
    private int? _pendingRevertedMidiIndex;
    private int _suppressMidiSelectionDepth;

    /// <summary>Temporarily suppresses TwoWay ComboBox selection writebacks while re-syncing the control.</summary>
    internal IDisposable SuppressMidiSelectionScope()
    {
        _suppressMidiSelectionDepth++;
        return new MidiSelectionSuppressScope(this);
    }

    private sealed class MidiSelectionSuppressScope(SynthViewModel owner) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            owner._suppressMidiSelectionDepth = Math.Max(0, owner._suppressMidiSelectionDepth - 1);
        }
    }

    public int MidiInDeviceIndex
    {
        get => _pendingRevertedMidiIndex ?? _midiIn.SelectedDeviceIndex;
        set
        {
            if (_suppressMidiSelectionDepth > 0 || value < 0)
                return;
            _midiIn.SelectedDeviceIndex = value;
            if (_midiIn.SelectedDeviceIndex != value)
            {
                _pendingRevertedMidiIndex = value;
                OnPropertyChanged(nameof(MidiInDeviceIndex));
                Dispatcher.UIThread.Post(() =>
                {
                    _pendingRevertedMidiIndex = null;
                    if (!_disposed)
                        OnPropertyChanged(nameof(MidiInDeviceIndex));
                }, DispatcherPriority.Normal);
            }
        }
    }
    public bool IsMidiRoutingActive { get; set; } = true;
    public bool HasHeldAuditionNotes => _heldAuditionNotes.Count > 0 || _heldMidiNotes.Count > 0;
    public event Action<int, bool>? MidiHeldNoteChanged;
    public event Action? MidiDevicesRefreshed;

    public void RefreshMidiDevices() => _midiIn.RefreshDevices();

    private void OnMidiDevicesRefreshed() => MidiDevicesRefreshed?.Invoke();

    private void OnMidiSelectedDeviceIndexChanged(int idx)
    {
        OnPropertyChanged(nameof(MidiInDeviceIndex));
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                OnPropertyChanged(nameof(MidiInDeviceIndex));
        }, DispatcherPriority.Normal);
    }

    private void OnMidiNoteOn(int pitch, int velocity) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsMidiRoutingActive)
                HandleMidiNoteOn(pitch, velocity);
        });

    private void OnMidiNoteOff(int pitch) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && IsMidiRoutingActive)
                HandleMidiNoteOff(pitch);
        });

    private void PushLiveAuditionParamsIfHeld()
    {
        if (_loading || Current is null || !HasHeldAuditionNotes)
            return;
        PreviewAudioService.UpdateLiveAuditionParams(Current, _session.Multispeed);
    }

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
    public bool CanAddPtStep => PtSteps.Count < 15;
    public bool CanAddFtStep => FtSteps.Count < 15;
    public bool CanAddStRow => StRows.Count < Gt2Constants.MaxTableRows;
    public bool IsPtTab => TableEditorTabIndex == 0;
    public bool IsFtTab => TableEditorTabIndex == 1;
    public bool IsStTab => TableEditorTabIndex == 2;
    public InstrumentDef? Current => Selected?.Def;

    partial void OnTableEditorTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsPtTab));
        OnPropertyChanged(nameof(IsFtTab));
        OnPropertyChanged(nameof(IsStTab));
    }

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
        foreach (var ins in insts)
        {
            if (ins.BakedFromInstId > 0 && subLayerToParent.TryGetValue(ins.BakedFromInstId, out int parentId))
                subLayerToParent.TryAdd(ins.Id, parentId);
        }

        int? prevId = Selected?.Id;
        var prevDefs = new Dictionary<int, InstrumentDef>();
        foreach (var existing in Instruments)
            prevDefs.TryAdd(existing.Id, existing.Def);

        InstrumentDef ReuseIfUnchanged(InstrumentDef def) =>
            prevDefs.TryGetValue(def.Id, out var prev) && IsEquivalentInstrumentSnapshot(prev, def)
                ? prev
                : def;

        _suppressSelectionClear = true;
        try
        {
            Instruments.Clear();

            // Group variants and multi-voice sub-layers next to their primary slot while preserving song order
            var emitted = new HashSet<int>();
            foreach (var rawInst in insts)
            {
                var i = ReuseIfUnchanged(rawInst);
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
                        ReuseIfUnchanged(m),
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
        OnPropertyChanged(nameof(CanExportSelectedToIns));
        OnPropertyChanged(nameof(CanExportBank));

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

    private static bool IsEquivalentInstrumentSnapshot(InstrumentDef a, InstrumentDef b) =>
        a.Id == b.Id
        && string.Equals(a.Name, b.Name, StringComparison.Ordinal)
        && a.Ad == b.Ad
        && a.Sr == b.Sr
        && a.FirstWave == b.FirstWave
        && a.WtPtr == b.WtPtr
        && a.PtPtr == b.PtPtr
        && a.FtPtr == b.FtPtr
        && a.StPtr == b.StPtr
        && a.VibDelay == b.VibDelay
        && a.GateTimer == b.GateTimer
        && a.DrumLayerInstId == b.DrumLayerInstId
        && a.DualLayerInstId == b.DualLayerInstId
        && a.BakedFromInstId == b.BakedFromInstId
        && a.IsPerNoteFilter == b.IsPerNoteFilter
        && Equals(a.AutoVariantRule, b.AutoVariantRule)
        && AreExtraLayersEqual(a.ExtraLayers, b.ExtraLayers);

    private static bool AreExtraLayersEqual(List<ExtraVoiceLayerSpec>? a, List<ExtraVoiceLayerSpec>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (!Equals(a[i], b[i])) return false;
        return true;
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
        OnPropertyChanged(nameof(CanDuplicateSelected));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(AddVariantLabel));
        OnPropertyChanged(nameof(IsComboInstrument));
        OnPropertyChanged(nameof(IsSelectedModifiedFromBaseline));
        OnPropertyChanged(nameof(CanExportSelectedToCustomSidFont));
        OnPropertyChanged(nameof(CanExportSelectedToIns));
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
        var before = CaptureSynthUndoState();
        PreviewAudioService.SetVariantRule(Current.Id, rule ?? BuildRuleFromUi(Current));
        HasVariantRouting = true;
        RefreshInstruments();
        PushSynthUndo("Variant Rule", before, CaptureSynthUndoState());
    }

    public void CloneCurrentAsVariant()
    {
        if (Current is null) return;
        var before = CaptureSynthUndoState();
        var cloned = PreviewAudioService.CloneAsVariant(Current.Id);
        if (cloned is null) return;
        RefreshInstruments();
        Select(cloned.Id);
        PushSynthUndo("Clone Variant", before, CaptureSynthUndoState());
    }

    public bool CanDeleteSelected => Selected is not null && !IsBusy && !IsMixOptimizing;
    public bool CanDuplicateSelected => Selected is not null && !IsBusy && !IsMixOptimizing;

    [RelayCommand]
    public void DuplicateSelectedInstrument()
    {
        if (Current is not { } cur || !CanDuplicateSelected)
            return;
        var before = CaptureSynthUndoState();
        int newId = PreviewAudioService.DuplicateInstrument(cur.Id);
        if (newId <= 0)
        {
            _session.NotifyStatus(Loc.Format("SynthDuplicateCapReached", Gt2Constants.MaxInstruments));
            return;
        }
        RefreshInstruments();
        Select(newId);
        WorkspaceModeIndex = 0;
        PushSynthUndo("Duplicate Instrument", before, CaptureSynthUndoState());
    }

    public void DeleteSelectedInstrument()
    {
        if (Selected is not { } item || !CanDeleteSelected)
            return;
        var before = CaptureSynthUndoState();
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
        PushSynthUndo("Delete Instrument", before, CaptureSynthUndoState());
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
        if (!_session.HasMidi || IsBusy || IsMixOptimizing) return;
        var before = CaptureSynthUndoState();
        IsBusy = true;
        try
        {
            PreviewAudioService.ResetInstrumentCustomizations();
            await _preview.AutotuneAndRefreshAsync();
            PushSynthUndo("Reset Auto Instruments", before, CaptureSynthUndoState());
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ResetSelectedToBaseline()
    {
        if (Current is not { } cur) return;
        var before = CaptureSynthUndoState();
        if (!PreviewAudioService.ResetInstrumentToBaseline(cur.Id)) return;
        RefreshInstruments();
        Select(cur.Id);
        PushSynthUndo("Reset Instrument", before, CaptureSynthUndoState());
    }

    public void CreateFreeInstrument()
    {
        var before = CaptureSynthUndoState();
        var created = PreviewAudioService.CreateCustomInstrument(Loc.Format("SynthCustomInstName", PreviewAudioService.LastSidInstruments.Count + 1));
        if (created is null)
        {
            _session.NotifyStatus(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments));
            return;
        }
        RefreshInstruments();
        Select(created.Id);
        WorkspaceModeIndex = 0;
        PushSynthUndo("New Instrument", before, CaptureSynthUndoState());
    }

    public InstrumentDef? ImportFromIns(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanImportIns)
            return null;
        var before = CaptureSynthUndoState();
        string sidModel = _session.Is6581 ? "6581" : "8580";
        int ms = Math.Max(1, _session.Multispeed);
        var ins = PreviewAudioService.ImportInstrumentFromIns(path, sidModel, ms);
        if (ins is null)
        {
            _session.NotifyStatus(Loc.Format("SidInstrumentCapReached", Gt2Constants.MaxInstruments));
            return null;
        }
        RefreshInstruments();
        Select(ins.Id);
        WorkspaceModeIndex = 0;
        _session.NotifyMessage(Loc.Format("SynthInsImported", ins.Name, ins.Id));
        PushSynthUndo("Import .INS", before, CaptureSynthUndoState());
        return ins;
    }

    public void ExportSelectedToIns(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Current is not { } cur)
            return;
        string sidModel = _session.Is6581 ? "6581" : "8580";
        int ms = Math.Max(1, _session.Multispeed);
        PreviewAudioService.ExportInstrumentToIns(path, cur.Id, sidModel, ms);
        _session.NotifyMessage(Loc.Format("SynthInsExported", Path.GetFileName(path), cur.Id));
    }

    public void ExportInstrumentBank(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        InstrumentBankService.SerializeInstrumentBank(path);
        _session.NotifyStatus(Loc.Format("TrackerExportBankOk", path));
    }

    public int ImportInstrumentBank(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanImportIns)
            return 0;
        var before = CaptureSynthUndoState();
        var (added, skipped) = InstrumentBankService.DeserializeAndApplyInstrumentBank(path);
        if (added > 0)
        {
            RefreshInstruments();
            RebuildStRows();
            _session.MarkDirty();
            _preview.NotifySidInstrumentsRefreshed();
            PushSynthUndo("Import Instrument Bank", before, CaptureSynthUndoState());
            _session.NotifyStatus(skipped > 0
                ? Loc.Format("TrackerImportBankCapReached", added, Gt2Constants.MaxInstruments)
                : Loc.Format("TrackerImportBankOk", added));
        }
        else if (skipped > 0)
        {
            _session.NotifyStatus(Loc.Format("TrackerImportBankCapReached", 0, Gt2Constants.MaxInstruments));
        }
        return added;
    }

    [RelayCommand]
    public async Task ImportBankInteractiveAsync()
    {
        if (!CanImportIns) return;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } top })
            return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.Instance["TrackerImportBankTitle"],
                AllowMultiple = false,
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "bank", _session.InputPath),
                FileTypeFilter =
                [
                    new FilePickerFileType(Loc.Instance["TrackerPatchBankFileType"]) { Patterns = ["*.chipforge-bank.json", "*.json"] },
                    FilePickerFileTypes.All,
                ],
            });
            string? path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                PickerFolderHelper.Remember("bank", path);
                ImportInstrumentBank(path);
            }
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR importing bank: {ex.Message}");
        }
    }

    [RelayCommand]
    public async Task ExportBankInteractiveAsync()
    {
        if (!CanExportBank) return;
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime { MainWindow: { } top })
            return;
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc.Instance["TrackerExportBankTitle"],
                DefaultExtension = "chipforge-bank.json",
                SuggestedFileName = "sid_favorites.chipforge-bank.json",
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(top.StorageProvider, "bank", _session.InputPath),
                FileTypeChoices =
                [
                    new FilePickerFileType(Loc.Instance["TrackerPatchBankFileType"]) { Patterns = ["*.chipforge-bank.json", "*.json"] },
                ],
            });
            string? path = file?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(path))
            {
                PickerFolderHelper.Remember("bank", path);
                ExportInstrumentBank(path);
            }
        }
        catch (Exception ex)
        {
            _session.NotifyMessage($"ERROR exporting bank: {ex.Message}");
        }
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

        var before = CaptureSynthUndoState();
        var ins = PreviewAudioService.ImportOrReplaceFromSidFontTier(
            tier, entryItem.Entry.Name, replaceId, rule, attachGroupId);
        if (ins is null)
            return;
        RefreshInstruments();
        Select(ins.Id);
        WorkspaceModeIndex = 0;
        PushSynthUndo("Import SidFont", before, CaptureSynthUndoState());
    }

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
            SyncGateAndFirstWaveFlags(ins);
            UpdatePointersText(ins);

            var filt = PreviewAudioService.GetInstrumentFilterData(ins.Id);
            FilterEnabled = filt.Enabled != 0;
            byte modeBits = (byte)(filt.Mode & 0x70);
            if (modeBits == 0 && filt.Enabled != 0 && filt.FtRows is not { Count: > 0 } && (filt.Mode & 0x80) == 0)
                modeBits = 0x10;
            FilterLp = (modeBits & 0x10) != 0;
            FilterBp = (modeBits & 0x20) != 0;
            FilterHp = (modeBits & 0x40) != 0;
            byte mask = (byte)(filt.VoiceMask & 0x0F);
            FilterV1 = (mask & 0x01) != 0;
            FilterV2 = (mask & 0x02) != 0;
            FilterV3 = (mask & 0x04) != 0;
            FilterExt = (mask & 0x08) != 0;
            Cutoff = filt.Cutoff;
            Resonance = Math.Clamp((int)filt.Res, 0, 15);

            var genome = PreviewAudioService.GetInstrumentGenomeData(ins.Id, ins);
            PulseWidth = Math.Clamp((int)genome.PtInit, 0, 4095);
            PulseLfo = Math.Clamp((int)genome.PtLfoSpeed, 0, 64);
            VibratoEnabled = genome.HasVib != 0;
            VibratoDelay = genome.VibDelay;
            // Map GT2 right-shift (7=subtle..2=strong) to intuitive UI depth (1..6, 0=off)
            VibratoDepth = genome.HasVib != 0 && genome.VibShift is >= 2 and <= 7
                ? 8 - genome.VibShift
                : 0;
            VibratoSpeed = genome.HasVib != 0 && genome.VibCmp >= 2
                ? Math.Clamp(genome.VibCmp & 0x7E, 2, 126)
                : 4;
            UpdateRegisterHex(ins);
            RebuildSteps(ins);
            RebuildPtSteps(ins, genome);
            RebuildFtSteps(ins, filt);
            RebuildStRows();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdatePointersText(InstrumentDef ins) =>
        PointersText = PreviewAudioService.GetInstrumentRegressionInfo(ins.Id)
            ?? $"WtPtr:{ins.WtPtr}  PtPtr:{ins.PtPtr}  FtPtr:{ins.FtPtr}  StPtr:{ins.StPtr}";

    private void UpdateRegisterHex(InstrumentDef ins) => RegisterHex = $"AD=${ins.Ad:X2}  SR=${ins.Sr:X2}";

    // ───────────────────────────── Editor → model ─────────────────────────────

    public void CommitName()
    {
        if (_loading || Current is null || string.IsNullOrWhiteSpace(InstName)) return;
        string trimmed = InstName.Trim();
        if (string.Equals(Current.Name, trimmed, StringComparison.Ordinal)) return;
        var before = CaptureSynthUndoState();
        Current.Name = trimmed;
        PreviewAudioService.MarkInstrumentCustomized(Current);
        RefreshInstruments();
        PushSynthUndo("Rename Instrument", before, CaptureSynthUndoState());
    }

    partial void OnAttackChanged(int value) => ApplyAdsr("attack");
    partial void OnDecayChanged(int value) => ApplyAdsr("decay");
    partial void OnSustainChanged(int value) => ApplyAdsr("sustain");
    partial void OnReleaseChanged(int value) => ApplyAdsr("release");

    private void ApplyAdsr(string propKey)
    {
        if (_loading || Current is null) return;
        int a = Math.Clamp(Attack, 0, 15), d = Math.Clamp(Decay, 0, 15), s = Math.Clamp(Sustain, 0, 15), r = Math.Clamp(Release, 0, 15);
        byte nextAd = (byte)((a << 4) | d);
        byte nextSr = (byte)((s << 4) | r);
        if (Current.Ad == nextAd && Current.Sr == nextSr) return;
        var before = CaptureSynthUndoState();
        Current.Ad = nextAd;
        Current.Sr = nextSr;
        PreviewAudioService.MarkInstrumentCustomized(Current);
        UpdateRegisterHex(Current);
        Selected?.NotifyAdsrChanged();
        PushLiveAuditionParamsIfHeld();
        PushSynthCoalesced(propKey, "ADSR", before, CaptureSynthUndoState());
    }

    partial void OnFilterEnabledChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterLpChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterBpChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterHpChanged(bool value) => ApplyFilter2(null);
    partial void OnFilterV1Changed(bool value) => ApplyFilter2(null);
    partial void OnFilterV2Changed(bool value) => ApplyFilter2(null);
    partial void OnFilterV3Changed(bool value) => ApplyFilter2(null);
    partial void OnFilterExtChanged(bool value) => ApplyFilter2(null);
    partial void OnCutoffChanged(double value) => ApplyFilter2("cutoff");
    partial void OnResonanceChanged(double value) => ApplyFilter2("res");

    private void ApplyFilter2(string? coalescePropKey)
    {
        if (_loading || Current is null) return;
        var before = CaptureSynthUndoState();
        byte cutoff = (byte)Math.Clamp((int)Math.Round(Cutoff), 0, 255);
        byte res = (byte)Math.Clamp((int)Math.Round(Resonance), 0, 15);
        byte modeBits = 0;
        if (FilterLp) modeBits |= 0x10;
        if (FilterBp) modeBits |= 0x20;
        if (FilterHp) modeBits |= 0x40;
        byte mode = (byte)(0x80 | modeBits);

        byte mask = 0;
        if (FilterV1) mask |= 0x01;
        if (FilterV2) mask |= 0x02;
        if (FilterV3) mask |= 0x04;
        if (FilterExt) mask |= 0x08;

        var existing = PreviewAudioService.GetInstrumentFilterData(Current.Id);
        List<SidFontWtRow>? nextFtRows = null;
        sbyte? nextFtLoop = null;
        if (existing.FtRows is { Count: > 0 } ftRows)
        {
            nextFtRows = [.. ftRows];
            nextFtLoop = existing.FtLoop;
            byte resMask = (byte)((res << 4) | mask);
            int modeIdx = nextFtRows.FindIndex(r => r.Wave >= 0x80 && r.Wave != Gt2Constants.TableEndJump);
            if (modeIdx >= 0)
            {
                nextFtRows[modeIdx] = new SidFontWtRow(mode, resMask);
            }
            else if (nextFtRows.Count < 15)
            {
                nextFtRows.Insert(0, new SidFontWtRow(mode, resMask));
                modeIdx = 0;
                if (nextFtLoop is >= 0 and var loopIdx)
                    nextFtLoop = (sbyte)Math.Min(loopIdx + 1, nextFtRows.Count - 1);
            }

            if (FilterEnabled)
            {
                int cutIdx = nextFtRows.FindIndex(r => r.Wave == 0x00);
                if (cutIdx >= 0)
                {
                    nextFtRows[cutIdx] = new SidFontWtRow(0x00, cutoff);
                }
                else if (coalescePropKey == "cutoff" && nextFtRows.Count < 15)
                {
                    int insertAt = modeIdx >= 0 ? modeIdx + 1 : 0;
                    nextFtRows.Insert(insertAt, new SidFontWtRow(0x00, cutoff));
                    if (nextFtLoop is >= 0 and var loopIdx && loopIdx >= insertAt)
                        nextFtLoop = (sbyte)Math.Min(loopIdx + 1, nextFtRows.Count - 1);
                }
            }
        }

        var filt = existing with
        {
            Enabled = FilterEnabled ? (byte)1 : (byte)0,
            Mode = mode,
            Cutoff = cutoff,
            Res = res,
            VoiceMask = mask,
            FtLoop = nextFtLoop,
            FtRows = nextFtRows,
        };
        Current.FtPtr = FilterEnabled ? Math.Max(1, Current.FtPtr) : 0;
        Current.IsPerNoteFilter = FilterEnabled;
        _committingTables = true;
        try
        {
            PreviewAudioService.SetInstrumentFilterData(Current.Id, filt);
        }
        finally
        {
            _committingTables = false;
        }
        UpdatePointersText(Current);
        RebuildFtSteps(Current, filt);
        PushLiveAuditionParamsIfHeld();
        var after = CaptureSynthUndoState();
        if (coalescePropKey is not null)
            PushSynthCoalesced(coalescePropKey, "Filter", before, after);
        else
            PushSynthUndo("Filter", before, after);
    }

    partial void OnPulseWidthChanged(double value) => ApplyPulse("pw");
    partial void OnPulseLfoChanged(double value) => ApplyPulse("lfo");

    private void ApplyPulse(string propKey)
    {
        if (_loading || Current is null) return;
        var before = CaptureSynthUndoState();
        ushort pw = (ushort)Math.Clamp((int)Math.Round(PulseWidth), 0, 4095);
        byte lfo = (byte)Math.Clamp((int)Math.Round(PulseLfo), 0, 64);
        var existing = PreviewAudioService.GetInstrumentGenomeData(Current.Id, Current);

        List<SidFontWtRow>? nextPtRows = null;
        sbyte? nextPtLoop = null;
        byte nextLfoSpeed = existing.PtLfoSpeed;
        byte nextLfoTicks = existing.PtLfoTicks;

        if (existing.PtRows is { Count: > 0 } ptRows)
        {
            nextPtRows = [.. ptRows];
            nextPtLoop = existing.PtLoop;
            byte pwHi = (byte)(0x80 | ((pw >> 8) & 0x0F));
            byte pwLo = (byte)(pw & 0xFF);
            int pwIdx = nextPtRows.FindIndex(r => r.Wave >= 0x80 && r.Wave != Gt2Constants.TableEndJump);
            if (pwIdx >= 0)
            {
                nextPtRows[pwIdx] = new SidFontWtRow(pwHi, pwLo);
            }
            else if (nextPtRows.Count < 15)
            {
                nextPtRows.Insert(0, new SidFontWtRow(pwHi, pwLo));
                if (nextPtLoop is >= 0 and var loopIdx)
                    nextPtLoop = (sbyte)Math.Min(loopIdx + 1, nextPtRows.Count - 1);
            }

            if (propKey == "lfo")
            {
                nextLfoSpeed = lfo;
                byte lfoTicks = 24;
                int lfoIdx = -1;
                if (nextPtRows.Count >= 2)
                {
                    var a = nextPtRows[^2];
                    var b = nextPtRows[^1];
                    if (a.Wave is >= 1 and < 0x80 && b.Wave == a.Wave
                        && a.Note != 0 && b.Note != 0
                        && ((a.Note + b.Note) & 0xFF) == 0)
                    {
                        lfoIdx = nextPtRows.Count - 2;
                        lfoTicks = a.Wave;
                    }
                }

                if (lfo > 0)
                {
                    nextLfoTicks = lfoTicks;
                    byte spd = Math.Min(lfo, (byte)127);
                    byte negSpd = (byte)((256 - spd) & 0xFF);
                    if (lfoIdx >= 0)
                    {
                        nextPtRows[lfoIdx] = new SidFontWtRow(lfoTicks, spd);
                        nextPtRows[lfoIdx + 1] = new SidFontWtRow(lfoTicks, negSpd);
                    }
                    else if (nextPtRows.Count <= 13)
                    {
                        int insertAt = nextPtRows.Count;
                        nextPtRows.Add(new SidFontWtRow(lfoTicks, spd));
                        nextPtRows.Add(new SidFontWtRow(lfoTicks, negSpd));
                        if (nextPtLoop is null or < 0)
                            nextPtLoop = (sbyte)insertAt;
                    }
                }
                else
                {
                    nextLfoTicks = 0;
                    if (lfoIdx >= 0)
                    {
                        nextPtRows.RemoveRange(lfoIdx, 2);
                        if (nextPtLoop is >= 0 and var loopIdx)
                        {
                            if (nextPtRows.Count == 0)
                                nextPtLoop = null;
                            else if (loopIdx >= lfoIdx)
                                nextPtLoop = -1;
                        }
                    }
                }
            }
        }
        else
        {
            nextLfoSpeed = lfo;
            nextLfoTicks = lfo > 0 ? (byte)24 : (byte)0;
        }

        var updated = existing with
        {
            PtInit = pw,
            PtLfoSpeed = nextLfoSpeed,
            PtLfoTicks = nextLfoTicks,
            PtLoop = nextPtLoop,
            PtRows = nextPtRows,
        };
        Current.PtPtr = (pw > 0 || nextLfoSpeed > 0 || updated.PtAttDelta != 0 || nextPtRows is { Count: > 0 })
            ? Math.Max(1, Current.PtPtr)
            : 0;
        _committingTables = true;
        try
        {
            PreviewAudioService.SetInstrumentGenomeData(Current.Id, updated);
        }
        finally
        {
            _committingTables = false;
        }
        UpdatePointersText(Current);
        RebuildPtSteps(Current, updated);
        PushLiveAuditionParamsIfHeld();
        PushSynthCoalesced(propKey, "Pulse", before, CaptureSynthUndoState());
    }

    partial void OnVibratoEnabledChanged(bool value)
    {
        if (!_loading && value && VibratoDepth < 1)
        {
            bool prev = _loading;
            _loading = true;
            try { VibratoDepth = 3; }
            finally { _loading = prev; }
        }
        ApplyVibrato(null);
    }
    partial void OnVibratoDelayChanged(double value) => ApplyVibrato("vibdelay");
    partial void OnVibratoDepthChanged(double value) => ApplyVibrato("vibdepth");
    partial void OnVibratoSpeedChanged(double value) => ApplyVibrato("vibspeed");

    private static void SyncInstrumentDefInServiceList(InstrumentDef ins)
    {
        var list = PreviewAudioService.LastSidInstruments;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Id == ins.Id && !ReferenceEquals(list[i], ins))
            {
                list[i].StPtr = ins.StPtr;
                list[i].VibDelay = ins.VibDelay;
            }
        }
    }

    private void ApplyVibrato(string? coalescePropKey)
    {
        if (_loading || Current is null) return;
        var before = CaptureSynthUndoState();
        bool hasVib = VibratoEnabled && VibratoDepth >= 1;
        byte delay = (byte)Math.Clamp((int)Math.Round(VibratoDelay), 0, 255);
        int uiDepth = Math.Clamp((int)Math.Round(VibratoDepth), 0, 6);
        byte gt2Shift = uiDepth > 0 ? (byte)Math.Clamp(8 - uiDepth, 2, 7) : (byte)0;
        int rawSpeed = Math.Clamp((int)Math.Round(VibratoSpeed), 2, 126);
        byte vibCmp = (byte)Math.Clamp(rawSpeed & 0x7E, 2, 126);

        var existing = PreviewAudioService.GetInstrumentGenomeData(Current.Id, Current);
        var updated = existing with
        {
            HasVib = hasVib ? (byte)1 : (byte)0,
            VibDelay = hasVib ? delay : (byte)0,
            VibShift = gt2Shift,
            VibCmp = hasVib ? vibCmp : (byte)0,
        };
        Current.VibDelay = hasVib ? delay : (byte)0;

        _committingTables = true;
        try
        {
            if (hasVib)
            {
                byte stL = (byte)(0x80 | (vibCmp & 0x7E));
                int ptr = PreviewAudioService.EnsureSpeedTableRow(stL, gt2Shift);
                Current.StPtr = ptr > 0 ? ptr : 0;
            }
            else
            {
                var st = PreviewAudioService.GetCustomSpeedTable();
                bool keepsNonVibRow = Current.StPtr >= 1
                    && Current.StPtr <= st.Count
                    && (st[Current.StPtr - 1].L & 0x80) == 0;
                if (!keepsNonVibRow)
                    Current.StPtr = 0;
            }

            SyncInstrumentDefInServiceList(Current);
            PreviewAudioService.SetInstrumentGenomeData(Current.Id, updated);
        }
        finally
        {
            _committingTables = false;
        }
        _loading = true;
        try { VibDelayText = $"0x{Current.VibDelay:X2}"; }
        finally { _loading = false; }
        UpdatePointersText(Current);
        RebuildStRows();
        PushLiveAuditionParamsIfHeld();
        var after = CaptureSynthUndoState();
        if (coalescePropKey is not null)
            PushSynthCoalesced(coalescePropKey, "Vibrato", before, after);
        else
            PushSynthUndo("Vibrato", before, after);
    }

    public void CommitRegisters()
    {
        if (_loading || Current is null) return;
        bool hasFw = TryParseHexByte(FirstWaveText, out byte fw);
        bool hasGt = TryParseHexByte(GateTimerText, out byte gt);
        bool hasVd = TryParseHexByte(VibDelayText, out byte vd);
        bool changed = (hasFw && fw != Current.FirstWave)
            || (hasGt && gt != Current.GateTimer)
            || (hasVd && vd != Current.VibDelay);

        var before = changed ? CaptureSynthUndoState() : null;
        if (hasFw) Current.FirstWave = fw;
        if (hasGt) Current.GateTimer = gt;
        if (hasVd) Current.VibDelay = vd;
        if (changed)
            PreviewAudioService.MarkInstrumentCustomized(Current);
        FirstWaveText = $"0x{Current.FirstWave:X2}";
        GateTimerText = $"0x{Current.GateTimer:X2}";
        VibDelayText = $"0x{Current.VibDelay:X2}";
        SyncGateAndFirstWaveFlags(Current);
        _loading = true;
        try { VibratoDelay = Current.VibDelay; }
        finally { _loading = false; }
        UpdatePointersText(Current);
        if (before is not null)
        {
            PushLiveAuditionParamsIfHeld();
            PushSynthUndo("Registers", before, CaptureSynthUndoState());
        }
    }

    private void SyncGateAndFirstWaveFlags(InstrumentDef ins)
    {
        bool prevLoading = _loading;
        _loading = true;
        try
        {
            HardRestartEnabled = (ins.GateTimer & 0x80) == 0;
            GateOffEnabled = (ins.GateTimer & 0x40) == 0;
            HardRestartTicks = ins.GateTimer & 0x3F;
            OnPropertyChanged(nameof(HardRestartTicksDec));
            FirstWaveTestGate = ins.FirstWave == 0x09;
            FirstWaveLegatoNoReset = ins.FirstWave >= 0xFE;
            _lastActiveFirstWave = ins.FirstWave < 0xFE ? ins.FirstWave : (byte)0x01;
        }
        finally
        {
            _loading = prevLoading;
        }
    }

    partial void OnHardRestartEnabledChanged(bool value) => ApplyGateTimerFlags(null);
    partial void OnGateOffEnabledChanged(bool value) => ApplyGateTimerFlags(null);
    partial void OnHardRestartTicksChanged(int value)
    {
        int clamped = Math.Clamp(value, 0, 63);
        if (clamped != value)
        {
            HardRestartTicks = clamped;
            return;
        }
        OnPropertyChanged(nameof(HardRestartTicksDec));
        ApplyGateTimerFlags("hr_ticks");
    }

    private void ApplyGateTimerFlags(string? coalesceKey)
    {
        if (_loading || Current is null) return;
        int ticks = Math.Clamp(HardRestartTicks, 0, 63);
        byte nextGt = (byte)((HardRestartEnabled ? 0x00 : 0x80) | (GateOffEnabled ? 0x00 : 0x40) | ticks);
        if (Current.GateTimer == nextGt) return;
        var before = CaptureSynthUndoState();
        Current.GateTimer = nextGt;
        GateTimerText = $"0x{nextGt:X2}";
        PreviewAudioService.MarkInstrumentCustomized(Current);
        PushLiveAuditionParamsIfHeld();
        var after = CaptureSynthUndoState();
        if (coalesceKey is not null)
            PushSynthCoalesced(coalesceKey, "Hard Restart", before, after);
        else
            PushSynthUndo("Hard Restart", before, after);
    }

    partial void OnFirstWaveTestGateChanged(bool value)
    {
        if (_loading || Current is null) return;
        if (value && FirstWaveLegatoNoReset)
        {
            _loading = true;
            try { FirstWaveLegatoNoReset = false; }
            finally { _loading = false; }
        }
        byte nextFw = value ? (byte)0x09 : (byte)0x01;
        _lastActiveFirstWave = nextFw;
        ApplyFirstWaveByte(nextFw);
    }

    partial void OnFirstWaveLegatoNoResetChanged(bool value)
    {
        if (_loading || Current is null) return;
        if (value)
        {
            _lastActiveFirstWave = Current.FirstWave < 0xFE
                ? Current.FirstWave
                : (FirstWaveTestGate ? (byte)0x09 : (byte)0x01);
            if (FirstWaveTestGate)
            {
                _loading = true;
                try { FirstWaveTestGate = false; }
                finally { _loading = false; }
            }
            ApplyFirstWaveByte(Current.FirstWave >= 0xFE ? Current.FirstWave : (byte)0xFE);
        }
        else
        {
            byte restored = _lastActiveFirstWave < 0xFE
                ? _lastActiveFirstWave
                : (FirstWaveTestGate ? (byte)0x09 : (byte)0x01);
            bool restoreTestGate = restored == 0x09;
            if (FirstWaveTestGate != restoreTestGate)
            {
                _loading = true;
                try { FirstWaveTestGate = restoreTestGate; }
                finally { _loading = false; }
            }
            ApplyFirstWaveByte(restored);
        }
    }

    private void ApplyFirstWaveByte(byte nextFw)
    {
        if (Current is null || Current.FirstWave == nextFw) return;
        var before = CaptureSynthUndoState();
        Current.FirstWave = nextFw;
        FirstWaveText = $"0x{nextFw:X2}";
        PreviewAudioService.MarkInstrumentCustomized(Current);
        PushLiveAuditionParamsIfHeld();
        PushSynthUndo("FirstWave", before, CaptureSynthUndoState());
    }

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

    public void Audition(int midi, float autoReleaseSec = 0.0f, float? velocityOverride = null)
    {
        if (Current is null) return;
        int clamped = Math.Clamp(midi, 24, 96);
        if (autoReleaseSec <= 0.0f)
            _heldAuditionNotes.Add(clamped);

        int velMidi = velocityOverride is { } vo
            ? Math.Clamp((int)Math.Round(vo * 127.0f), 1, 127)
            : AuditionVelocity;
        float velNorm = Math.Clamp(velocityOverride ?? (AuditionVelocity / 127.0f), 0.0f, 1.0f);

        int resolvedId = PreviewAudioService.ResolveVariantInstrumentId(Current.Id, clamped, velMidi, 0.75f, false);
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
            PreviewAudioService.AuditionSidInstrumentLayers(layers, clamped, _session.Is6581, _session.Multispeed, autoReleaseSec, velNorm);
            return;
        }

        PreviewAudioService.AuditionSidInstrument(resolvedDef, clamped, _session.Is6581, _session.Multispeed, autoReleaseSec, velNorm);
    }

    public void HandleMidiNoteOn(int midiPitch, int velocity = 127)
    {
        if (Current is null) return;
        int clamped = Math.Clamp(midiPitch, 24, 96);
        _heldMidiNotes.Add(clamped);
        float velNorm = Math.Clamp(velocity / 127.0f, 0.0f, 1.0f);
        Audition(clamped, autoReleaseSec: 0.0f, velocityOverride: velNorm);
        MidiHeldNoteChanged?.Invoke(clamped, true);
    }

    public void HandleMidiNoteOff(int midiPitch)
    {
        int clamped = Math.Clamp(midiPitch, 24, 96);
        _heldMidiNotes.Remove(clamped);
        ReleaseNote(clamped);
        MidiHeldNoteChanged?.Invoke(clamped, false);
    }

    public void ReleaseAllMidiNotes()
    {
        if (_heldMidiNotes.Count == 0) return;
        foreach (int p in _heldMidiNotes.ToList())
        {
            _heldAuditionNotes.Remove(p);
            PreviewAudioService.ReleaseAuditionNote(p);
            MidiHeldNoteChanged?.Invoke(p, false);
        }
        _heldMidiNotes.Clear();
    }

    public void ReleaseNote(int midi)
    {
        int clamped = Math.Clamp(midi, 24, 96);
        _heldAuditionNotes.Remove(clamped);
        _heldMidiNotes.Remove(clamped);
        PreviewAudioService.ReleaseAuditionNote(clamped);
    }

    public void ReleaseAllAuditionNotes()
    {
        ReleaseAllMidiNotes();
        _heldAuditionNotes.Clear();
        PreviewAudioService.ReleaseAudition();
    }

    public static void ReleaseAuditionNote(int midi) => PreviewAudioService.ReleaseAuditionNote(midi);

    public static void ReleaseAudition() => PreviewAudioService.ReleaseAudition();
}
