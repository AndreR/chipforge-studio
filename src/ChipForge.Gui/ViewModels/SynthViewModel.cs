using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed record InstrumentItem(
    InstrumentDef Def,
    InstrumentVariantRule? Rule = null,
    bool IsGroupChild = false,
    bool IsGroupHeader = false,
    int GroupVariantCount = 1,
    bool IsCollapsed = false)
{
    public int Id => Def.Id;
    public string IdText => IsGroupChild ? $"↳ #{Def.Id:D2}" : $"#{Def.Id:D2}";
    public string Name => Def.Name;
    public string AdsrText => $"{Def.Ad:X2}·{Def.Sr:X2}";
    public string VariantBadge => Rule is { } r && (IsGroupChild || IsGroupHeader) ? r.FormatBadge() : "";
    public bool HasVariantBadge => !string.IsNullOrEmpty(VariantBadge);
    public double LeftIndent => IsGroupChild ? 14.0 : 0.0;
    public Avalonia.Thickness LeftIndentMargin => new(LeftIndent, 0, 0, 0);
    public bool ShowGroupExpander => IsGroupHeader && GroupVariantCount > 1;
    public string GroupExpanderLabel => $"{(IsCollapsed ? "▸" : "▾")} {GroupVariantCount}×";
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

/// <summary>
/// View model of the "Synth" workspace: SID instrument browser, ADSR / filter / pulse / vibrato rack,
/// wavetable sequencer, GT2 expert registers, SF2 layer builder and keyboard audition.
/// All edits are written straight into the live instrument definitions held by <see cref="PreviewAudioService"/>.
/// </summary>
public sealed partial class SynthViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private bool _loading;

    public SynthViewModel(ProjectSession session)
    {
        _session = session;
        _session.MidiLoaded += RefreshInstruments;
        Sf2Programs = [.. Catalog.GmNames];
        Sf2ProgramsOptional = [Loc.Instance["SynthSf2None"], .. Catalog.GmNames];
        RefreshInstruments();
    }

    /// <summary>Raised after the instrument list changed (names, new instruments) so dependent views can refresh.</summary>
    public event Action? InstrumentsChanged;

    public ObservableCollection<InstrumentItem> Instruments { get; } = [];
    public ObservableCollection<InstrumentItem> FilteredInstruments { get; } = [];
    public ObservableCollection<WtStepVm> WtSteps { get; } = [];
    public List<string> Sf2Programs { get; }
    public List<string> Sf2ProgramsOptional { get; }

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private InstrumentItem? _selected;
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
    [ObservableProperty] private bool _isRenderingVisuals;
    [ObservableProperty] private bool _proRoutingMode;
    [ObservableProperty] private bool _hasVariantRouting;
    [ObservableProperty] private int _ruleRegisterIndex;
    [ObservableProperty] private int _ruleVelocityIndex;
    [ObservableProperty] private int _ruleDurationIndex;
    [ObservableProperty] private int _ruleArticulationIndex;
    [ObservableProperty] private int _ruleMinPitch;
    [ObservableProperty] private int _ruleMaxPitch = 127;
    [ObservableProperty] private int _ruleMinVel = 1;
    [ObservableProperty] private int _ruleMaxVel = 127;
    [ObservableProperty] private double _ruleMinDurSec;
    [ObservableProperty] private double _ruleMaxDurSec = 99.0;
    [ObservableProperty] private int _auditionVelocity = 96;

    private bool _loadingRule;

    public IReadOnlyList<string> RuleRegisterOptions { get; } = ["Alle (0–127)", "Low (0–54)", "Mid (55–72)", "High (73–127)", "Custom"];
    public IReadOnlyList<string> RuleVelocityOptions { get; } = ["Alle (1–127)", "Soft (1–63)", "Mid (64–99)", "Hard (100–127)", "Custom"];
    public IReadOnlyList<string> RuleDurationOptions { get; } = ["Alle", "Short (<0.35s)", "Long (0.35–1.5s)", "Sustained (>1.5s)", "Custom"];
    public IReadOnlyList<string> RuleArticulationOptions { get; } = ["Alle", "Retrigger", "Legato"];

    public bool IsRackMode => WorkspaceModeIndex == 0;
    public bool IsSpectrogramMode => WorkspaceModeIndex == 1;
    public bool IsSidFontImportMode => WorkspaceModeIndex == 2;
    public bool ShowRightWorkspace => HasSelection || IsSidFontImportMode;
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
        if (item?.Rule is not { GroupId: > 0 } r) return;
        int gid = r.GroupId;
        if (!_collapsedGroups.Add(gid))
            _collapsedGroups.Remove(gid);
        RefreshInstruments();
    }

    public void RefreshInstruments()
    {
        var insts = PreviewAudioService.LastSidInstruments;
        var rules = PreviewAudioService.GetAllVariantRules();
        int? prevId = Selected?.Id;
        Instruments.Clear();

        // Group variants next to their primary slot while preserving song order
        var emitted = new HashSet<int>();
        foreach (var i in insts)
        {
            if (!emitted.Add(i.Id)) continue;
            rules.TryGetValue(i.Id, out var r);
            int gid = r?.GroupId > 0 ? r.GroupId : 0;
            if (gid > 0)
            {
                var members = insts.Where(x => rules.TryGetValue(x.Id, out var xr) && xr.GroupId == gid).ToList();
                bool isMulti = members.Count > 1;
                if (isMulti && _knownGroups.Add(gid))
                    _collapsedGroups.Add(gid);
                bool collapsed = isMulti && _collapsedGroups.Contains(gid);
                Instruments.Add(new InstrumentItem(i, r, IsGroupChild: isMulti && i.Id != gid, IsGroupHeader: isMulti && i.Id == gid, GroupVariantCount: members.Count, IsCollapsed: collapsed));
                foreach (var m in members)
                {
                    if (!emitted.Add(m.Id)) continue;
                    rules.TryGetValue(m.Id, out var mr);
                    Instruments.Add(new InstrumentItem(m, mr, IsGroupChild: isMulti && m.Id != gid, IsGroupHeader: false, GroupVariantCount: members.Count, IsCollapsed: collapsed));
                }
            }
            else
            {
                Instruments.Add(new InstrumentItem(i));
            }
        }

        ApplyFilter();
        OnPropertyChanged(nameof(HasInstruments));
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(AddVariantLabel));
        var keep = Instruments.FirstOrDefault(i => i.Id == prevId) ?? Instruments.FirstOrDefault();
        Selected = null;
        Selected = keep;
        InstrumentsChanged?.Invoke();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var sel = Selected;
        FilteredInstruments.Clear();
        string q = SearchText?.Trim() ?? "";
        foreach (var i in Instruments)
        {
            if (q.Length == 0)
            {
                if (i.IsGroupChild && i.Rule is { GroupId: > 0 } r && _collapsedGroups.Contains(r.GroupId))
                    continue;
                FilteredInstruments.Add(i);
            }
            else if (i.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || i.IdText.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredInstruments.Add(i);
            }
        }
        if (sel is not null && FilteredInstruments.Contains(sel))
            Selected = sel;
    }

    public void Select(int? id)
    {
        if (id is { } v && Instruments.FirstOrDefault(i => i.Id == v) is { } item)
        {
            if (!FilteredInstruments.Contains(item)) SearchText = "";
            Selected = item;
        }
    }

    partial void OnSelectedChanged(InstrumentItem? value)
    {
        HasSelection = value is not null;
        OnPropertyChanged(nameof(ShowRightWorkspace));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ReplaceSlotLabel));
        OnPropertyChanged(nameof(AddVariantLabel));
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

    partial void OnRuleRegisterIndexChanged(int value)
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

    partial void OnRuleVelocityIndexChanged(int value)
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

    partial void OnRuleDurationIndexChanged(int value)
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

    partial void OnRuleArticulationIndexChanged(int value)
    {
        if (!_loadingRule) CommitVariantRule();
    }

    partial void OnRuleMinPitchChanged(int value) => SyncNumericRuleAndCommit();
    partial void OnRuleMaxPitchChanged(int value) => SyncNumericRuleAndCommit();
    partial void OnRuleMinVelChanged(int value) => SyncNumericRuleAndCommit();
    partial void OnRuleMaxVelChanged(int value) => SyncNumericRuleAndCommit();
    partial void OnRuleMinDurSecChanged(double value) => SyncNumericRuleAndCommit();
    partial void OnRuleMaxDurSecChanged(double value) => SyncNumericRuleAndCommit();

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
        if (Selected is not { } item)
        {
            LiveSpecVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }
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
        IsRenderingVisuals = true;
        try
        {
            var (_, vis) = await Task.Run(() => SidFontRenderer.RenderTierMonoAndVisual(tier, 60, 0.85f, 0.85f, ms));
            if (ReferenceEquals(Selected, item))
            {
                LiveSpecVisual = vis;
                VisualsUpdated?.Invoke();
            }
        }
        finally
        {
            IsRenderingVisuals = false;
        }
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
        if (!_session.HasMidi) return;
        IsBusy = true;
        try
        {
            var opts = _session.BuildPreviewOptions();
            await Task.Run(() => PreviewAudioService.LoadSidPreview(opts));
            RefreshInstruments();
        }
        finally
        {
            IsBusy = false;
        }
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
        UpdateRegisterHex(Current);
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
        PreviewAudioService.SetInstrumentFilter(Current.Id, filt);
        Current.FtPtr = FilterEnabled ? Math.Max(1, Current.FtPtr) : 0;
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
        PreviewAudioService.SetInstrumentGenome(Current.Id, g);
        Current.PtPtr = pw > 0 ? Math.Max(1, Current.PtPtr) : 0;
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
        PreviewAudioService.SetInstrumentGenome(Current.Id, g);
        Current.VibDelay = hasVib ? delay : (byte)0;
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

    public void Audition(int midi, float autoReleaseSec = 0.0f)
    {
        if (Current is null) return;
        int resolvedId = PreviewAudioService.ResolveVariantInstrumentId(Current.Id, midi, AuditionVelocity, 0.75f, false);
        var resolvedDef = PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == resolvedId) ?? Current;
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
