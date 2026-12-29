using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

/// <summary>ViewModel for the interactive .sidfont Visualizer &amp; Tester workspace.</summary>
public sealed partial class SidFontViewModel : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;

    private static IBrush LossVeryClose => new SolidColorBrush(Color.Parse(ThemeHelper.IsLightTheme ? "#059669" : "#10B981"));
    private static IBrush LossGood => new SolidColorBrush(Color.Parse(ThemeHelper.IsLightTheme ? "#65A30D" : "#84CC16"));
    private static IBrush LossAmber => new SolidColorBrush(Color.Parse(ThemeHelper.IsLightTheme ? "#CA8A04" : "#FACC15"));
    private static IBrush LossRed => ThemeHelper.ResolveBrush("ErrorBrush", "#D63A3F");
    private static IBrush MutedBorder => ThemeHelper.ResolveBrush("LineStrongBrush", "#BFC6D2");
    private static IBrush SelectedBorder => ThemeHelper.ResolveBrush("AccentBrush", "#D97706");
    private static IBrush PrunedBrush => ThemeHelper.ResolveBrush("TextMutedBrush", "#7B8494");

    private static bool IsPercussionEntry(SidFontEntryItem entry) =>
        entry.Entry.GmPercNote is not null || string.Equals(entry.Category, "Drums", StringComparison.OrdinalIgnoreCase);

    private static IBrush GetLossBrush(float loss, bool isPerc)
    {
        var (vcMax, gMax, cMax) = SidFontLossScale.GetThresholds(isPerc);
        return loss <= vcMax ? LossVeryClose : loss <= gMax ? LossGood : loss <= cMax ? LossAmber : LossRed;
    }

    private static Color InterpolateHeatmapColor(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        // 4-stop perceptual gradient: Emerald -> Yellow -> Orange -> Coral Red
        (byte R, byte G, byte B) c0, c1;
        float localT;
        if (t < 0.35f)
        {
            c0 = (16, 185, 129);  // #10B981
            c1 = (234, 179, 8);   // #EAB308
            localT = t / 0.35f;
        }
        else if (t < 0.70f)
        {
            c0 = (234, 179, 8);   // #EAB308
            c1 = (249, 115, 22);  // #F97316
            localT = (t - 0.35f) / 0.35f;
        }
        else
        {
            c0 = (249, 115, 22);  // #F97316
            c1 = (239, 68, 68);   // #EF4444
            localT = (t - 0.70f) / 0.30f;
        }
        byte r = (byte)Math.Round(c0.R + (c1.R - c0.R) * localT);
        byte g = (byte)Math.Round(c0.G + (c1.G - c0.G) * localT);
        byte b = (byte)Math.Round(c0.B + (c1.B - c0.B) * localT);
        return Color.FromRgb(r, g, b);
    }

    private static readonly (string Kind, string Name, int Voices, int Chips, bool Filter, int MaxWt, string Spec)[] AllTierSpecs =
    [
        (SidFontTierKinds.Minimal,    "Minimal",      1, 1, false, 4,   "1V · 1-SID · ≤4 WT"),
        (SidFontTierKinds.Compact,    "Compact",      1, 1, true,  6,   "1V · 1-SID · ≤6 WT"),
        (SidFontTierKinds.Dry1v,      "Dry 1V",       1, 1, false, 16,  "1V · 1-SID · Dry"),
        (SidFontTierKinds.Filtered1v, "Filtered 1V",  1, 1, true,  16,  "1V · 1-SID · Filter"),
        (SidFontTierKinds.SameChip2v, "Same-Chip 2V", 2, 1, true,  16,  "2V · 1-SID"),
        (SidFontTierKinds.SameChip3v, "Same-Chip 3V", 3, 1, true,  16,  "3V · 1-SID"),
        (SidFontTierKinds.CrossSid2v, "Cross-SID 2V", 2, 2, true,  16,  "2V · 2-SID Stereo"),
        (SidFontTierKinds.CrossSid3v, "Cross-SID 3V", 3, 3, true,  16,  "3V · 3-SID Stereo"),
        (SidFontTierKinds.CrossSid4v, "Cross-SID 4V", 4, 2, true,  16,  "4V · 2-SID Stereo+Mod"),
        (SidFontTierKinds.CrossSid6v, "Cross-SID 6V", 6, 3, true,  16,  "6V · 3-SID Stereo+Mod"),
    ];

    private readonly SidFontAuditionService _audition = new();
    private SidFontStack _stack = new();
    private readonly List<string> _loadedPaths = [];
    private readonly HashSet<string> _collapsedCategories = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _liveVisualCts;

    public ObservableCollection<SidFontPackItem> LoadedPacks { get; } = [];
    public ObservableCollection<SidFontSpeedOption> AvailableSpeedVariants { get; } = [];
    public ObservableCollection<SidFontCategoryGroup> CategoryGroups { get; } = [];
    public ObservableCollection<SidFontMatrixCell> SamplerMatrixCells { get; } = [];
    public ObservableCollection<SidFontMatrixCell> CrossEvalMatrixCells { get; } = [];
    public ObservableCollection<SidFontTierCardItem> TierCards { get; } = [];
    public ObservableCollection<SidFontTierCardItem> SingleSid1vCards { get; } = [];
    public ObservableCollection<SidFontTierCardItem> SingleSidMultiVCards { get; } = [];
    public ObservableCollection<SidFontTierCardItem> MultiSidStereoCards { get; } = [];
    public ObservableCollection<SidFontLayerInspectorItem> LayerDetails { get; } = [];
    private bool _suppressCellRefresh;

    public string[] RegisterOptions { get; } = ["low", "mid", "high"];
    public string[] DurationOptions { get; } = ["short", "long", "sustained"];
    public string[] VelocityOptions { get; } = ["soft", "mid", "hard"];
    public string[] ArticulationOptions { get; } = ["retrigger", "legato"];
    private (SidFontCell Cell, bool IsExactMatch, SidFontCellAlias? ResolvedAlias)? _lastResolvedCell;
    private int? _speedOverride;

    public int EffectiveMultispeed => _speedOverride ?? Math.Max(1, _session.Multispeed);
    public bool HasMultipleSpeedVariants => AvailableSpeedVariants.Count > 1;

    [ObservableProperty] private string _searchQuery = "";
    [ObservableProperty] private bool _hasPacks;
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty] private SidFontEntryItem? _selectedEntry;
    [ObservableProperty] private int _selectedRegisterIndex = 1; // mid
    [ObservableProperty] private int _selectedDurationIndex = 1; // long
    [ObservableProperty] private int _selectedVelocityIndex = 1; // mid
    [ObservableProperty] private int _selectedArticulationIndex; // retrigger
    [ObservableProperty] private string _selectedTierKind = SidFontTierKinds.Filtered1v;
    [ObservableProperty] private SidFontTier? _activeTier;
    [ObservableProperty] private SidFontCell? _activeCell;
    [ObservableProperty] private string _activeCellSummary = "";
    [ObservableProperty] private string _crossEvalSummaryText = "";
    [ObservableProperty] private string _lossBreakdownText = "";
    [ObservableProperty] private string _totalLossHeaderText = "";
    [ObservableProperty] private string _lossHeaderTooltip = "";
    [ObservableProperty] private bool _isRenderingVisuals;
    [ObservableProperty] private bool _isExpandedDiagnostics;
    [ObservableProperty] private bool _isPackListExpanded;
    [ObservableProperty] private SidFontVisualRecord? _referenceVisual;
    [ObservableProperty] private SidFontVisualRecord? _liveSidVisual;

    public bool HasCrossEvalSummary => !string.IsNullOrEmpty(CrossEvalSummaryText);
    partial void OnCrossEvalSummaryTextChanged(string value) => OnPropertyChanged(nameof(HasCrossEvalSummary));

    public event Action? VisualsUpdated;
    public event Action? StackChanged;
    public event Action<string?, SidFontEntry>? OptimizeInForgeRequested;
    public event Action<string?, SidFontComboSpec>? ForgeComboRequested;
    public event Action? CollapsedCategoriesChanged;

    [ObservableProperty] private bool _isComboComposerOpen;
    [ObservableProperty] private string _comboName = "";
    private bool _isComboNameAuto = true;
    private bool _updatingComboNameInternal;

    public ObservableCollection<ComboLayerVm> ComboLayers { get; } = [];

    public bool CanPreviewComboMix => ComboLayers.Count > 0;
    public bool CanForgeCombo => ComboLayers.Count >= 2;

    public IReadOnlyCollection<string> CollapsedCategories => _collapsedCategories;

    public void SetCollapsedCategories(IEnumerable<string>? categories)
    {
        _collapsedCategories.Clear();
        if (categories is not null)
        {
            foreach (var c in categories)
                if (!string.IsNullOrWhiteSpace(c))
                    _collapsedCategories.Add(c);
        }
        RebuildCategoryBrowser();
    }

    public SidFontStack ActiveStack => _stack;
    public string ActiveStackBadgeText => HasPacks ? $"✦ SidFont ({LoadedPacks.Sum(p => p.EntryCount)})" : "";
    public string PackStackSummaryText => HasPacks
        ? $"{Loc.Format("SidFontPackStackHeader", LoadedPacks.Count)} · {string.Join(" / ", LoadedPacks.Select(p => $"{p.Multispeed}×").Distinct())}"
        : "";

    private string? _lastLoadedStatusPath;
    private int _lastLoadedEntryCount;
    private int _lastLoadedVisualCount;
    private int _lastLoadedNoWfEntries;
    private int _lastLoadedNoWfLayers;

    public SidFontViewModel(ProjectSession session)
    {
        _session = session;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
    }

    private void OnLocaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;

        OnPropertyChanged(nameof(PackStackSummaryText));
        OnPropertyChanged(nameof(Sf2RefTooltip));
        OnPropertyChanged(nameof(AbTooltip));

        if (!string.IsNullOrWhiteSpace(_lastLoadedStatusPath) && HasPacks)
            StatusMessage = FormatLoadedPackStatus(_lastLoadedStatusPath, _lastLoadedEntryCount, _lastLoadedVisualCount, _lastLoadedNoWfEntries, _lastLoadedNoWfLayers);

        for (int i = 0; i < LoadedPacks.Count && i < _stack.Packs.Count; i++)
            LoadedPacks[i] = BuildPackItem(_loadedPaths[i], _stack.Packs[i]);
        RefreshPackOrderMetadata();
        RefreshAvailableSpeedVariants();
        RefreshActiveCellAndTiers();
    }

    public bool HasActiveEntry => SelectedEntry is not null;
    public bool HasActiveTier => ActiveTier is not null;
    public bool IsSelectedEntryPercussion => SelectedEntry is not null && IsPercussionEntry(SelectedEntry);
    public string PercussionBadgeText => SelectedEntry is { Entry.GmPercNote: { } pn } ? $"DR {pn:D2}" : "PERC";
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasGmReference => SelectedEntry is { Entry: var e }
        && (e.GmProgram is not null || e.GmPercNote is not null || e.ComboLayers is { Count: >= 2 });
    public bool CanAuditionSf2 => HasGmReference && !string.IsNullOrWhiteSpace(ResolveSf2Path());
    public bool CanAuditionAb => HasActiveTier && CanAuditionSf2;
    public string Sf2RefTooltip => !HasGmReference
        ? Loc.Instance["SidFontNoGmRefTip"]
        : string.IsNullOrWhiteSpace(ResolveSf2Path())
            ? Loc.Instance["SidFontNoSf2FileTip"]
            : Loc.Instance["SidFontPlaySf2Tip"];
    public string AbTooltip => !HasGmReference
        ? Loc.Instance["SidFontNoGmRefTip"]
        : string.IsNullOrWhiteSpace(ResolveSf2Path())
            ? Loc.Instance["SidFontNoSf2FileTip"]
            : Loc.Instance["SidFontPlayAbTip"];

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));

    private string? ResolveTargetPackPath()
    {
        string? packPath = null;
        if (SelectedEntry is not null)
        {
            for (int i = 0; i < _stack.Packs.Count && i < LoadedPacks.Count; i++)
            {
                if (ReferenceEquals(_stack.Packs[i], SelectedEntry.Pack))
                {
                    packPath = LoadedPacks[i].Path;
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(packPath))
            packPath = LoadedPacks.FirstOrDefault()?.Path;
        return packPath;
    }

    public void RequestOptimizeInForge()
    {
        if (SelectedEntry is null) return;
        OptimizeInForgeRequested?.Invoke(ResolveTargetPackPath(), SelectedEntry.Entry);
    }

    partial void OnComboNameChanged(string value)
    {
        if (_updatingComboNameInternal)
            return;
        _isComboNameAuto = string.IsNullOrWhiteSpace(value);
    }

    private string BuildAutoComboName() =>
        string.Join(" + ", ComboLayers.Select(l => Catalog.GmShortName(l.Program)).Distinct());

    private void RefreshAutoComboName()
    {
        if (!_isComboNameAuto && !string.IsNullOrWhiteSpace(ComboName))
            return;
        _updatingComboNameInternal = true;
        try
        {
            ComboName = BuildAutoComboName();
            _isComboNameAuto = true;
        }
        finally
        {
            _updatingComboNameInternal = false;
        }
    }

    private ComboLayerVm CreateComboLayer(int program)
    {
        var layer = new ComboLayerVm
        {
            Program = Math.Clamp(program, 0, 127),
            Bank = 0,
            Gain = 1.0f,
            Transpose = 0,
        };
        layer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ComboLayerVm.Program))
                RefreshAutoComboName();
        };
        return layer;
    }

    public void ToggleComboComposer()
    {
        if (!IsComboComposerOpen && ComboLayers.Count == 0)
        {
            _isComboNameAuto = string.IsNullOrWhiteSpace(ComboName);
            ComboLayers.Add(CreateComboLayer(0));
            ComboLayers.Add(CreateComboLayer(48));
            RefreshAutoComboName();
            NotifyComboComposerChanged();
        }
        IsComboComposerOpen = !IsComboComposerOpen;
    }

    public void OpenComboComposerWithPrograms(IEnumerable<int> gmPrograms, string? suggestedName = null)
    {
        ComboLayers.Clear();
        foreach (int p in gmPrograms.Select(p => Math.Clamp(p, 0, 127)).Distinct())
            ComboLayers.Add(CreateComboLayer(p));
        if (ComboLayers.Count == 0)
            ComboLayers.Add(CreateComboLayer(0));

        if (!string.IsNullOrWhiteSpace(suggestedName))
        {
            _updatingComboNameInternal = true;
            try
            {
                ComboName = suggestedName.Trim();
                _isComboNameAuto = false;
            }
            finally
            {
                _updatingComboNameInternal = false;
            }
        }
        else
        {
            _isComboNameAuto = true;
            RefreshAutoComboName();
        }
        IsComboComposerOpen = true;
        NotifyComboComposerChanged();
    }

    public void AddComboLayer(int program = 0)
    {
        ComboLayers.Add(CreateComboLayer(program));
        RefreshAutoComboName();
        NotifyComboComposerChanged();
    }

    public void RemoveComboLayer(ComboLayerVm layer)
    {
        if (ComboLayers.Remove(layer))
        {
            RefreshAutoComboName();
            NotifyComboComposerChanged();
        }
    }

    private void NotifyComboComposerChanged()
    {
        OnPropertyChanged(nameof(CanPreviewComboMix));
        OnPropertyChanged(nameof(CanForgeCombo));
    }

    public async Task AuditionComboSf2Mix()
    {
        if (ComboLayers.Count == 0) return;
        string sf2 = ResolveSf2Path() ?? "";
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        int midiVel = ResolveAuditMidiVelocity();
        var layers = ComboLayers.Select(l => l.ToModel()).ToList();
        var mono = await Task.Run(() => SidFontRenderer.RenderSf2ComboReferenceMono(
            sf2,
            layers,
            pitch,
            gate,
            MathF.Max(0.35f, gate + 0.55f),
            SidFontAuditionService.SampleRate,
            (byte)Math.Clamp(midiVel, 1, 127)));
        if (mono.Length > 0)
            await Dispatcher.UIThread.InvokeAsync(() => PlayAudition(SidFontRenderer.MonoToStereo(mono)));
    }

    public void RequestForgeCombo()
    {
        if (ComboLayers.Count < 2) return;
        var layers = ComboLayers.Select(l => l.ToModel()).ToList();
        string key = SidFontEntry.BuildComboProgramKey(layers.Select(l => l.Program));
        string name = string.IsNullOrWhiteSpace(ComboName)
            ? string.Join(" + ", layers.Select(l => Catalog.GmShortName(l.Program)).Distinct())
            : ComboName.Trim();
        var spec = new SidFontComboSpec
        {
            Id = $"combo:gm_{key}",
            Name = name,
            Layers = layers,
        };
        ForgeComboRequested?.Invoke(ResolveTargetPackPath(), spec);
    }

    private string? _sf2OverridePath;
    private bool _speedOverrideExplicit;

    public string? ActiveSf2Path => ResolveSf2Path();

    private string? ResolveSf2Path()
    {
        if (!string.IsNullOrWhiteSpace(_sf2OverridePath) && File.Exists(_sf2OverridePath))
            return _sf2OverridePath;
        if (!string.IsNullOrWhiteSpace(_session.SoundFontPath) && File.Exists(_session.SoundFontPath))
            return _session.SoundFontPath;
        string? envSf2 = Environment.GetEnvironmentVariable("CHIPFORGE_DEFAULT_SF2");
        return !string.IsNullOrWhiteSpace(envSf2) && File.Exists(envSf2) ? envSf2 : null;
    }

    partial void OnSearchQueryChanged(string value) => RebuildCategoryBrowser();

    partial void OnSelectedEntryChanged(SidFontEntryItem? oldValue, SidFontEntryItem? newValue)
    {
        ClearShowcaseHighlight();
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
        OnPropertyChanged(nameof(HasActiveEntry));
        OnPropertyChanged(nameof(IsSelectedEntryPercussion));
        OnPropertyChanged(nameof(PercussionBadgeText));
        OnPropertyChanged(nameof(HasGmReference));
        OnPropertyChanged(nameof(CanAuditionSf2));
        OnPropertyChanged(nameof(CanAuditionAb));
        OnPropertyChanged(nameof(Sf2RefTooltip));
        OnPropertyChanged(nameof(AbTooltip));
        RefreshAvailableSpeedVariants();
        RefreshActiveCellAndTiers();
    }

    partial void OnActiveTierChanged(SidFontTier? value)
    {
        OnPropertyChanged(nameof(HasActiveTier));
        OnPropertyChanged(nameof(CanAuditionAb));
        OnPropertyChanged(nameof(AbTooltip));
    }

    partial void OnSelectedRegisterIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }
    partial void OnSelectedDurationIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }
    partial void OnSelectedVelocityIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }
    partial void OnSelectedArticulationIndexChanged(int value) { if (!_suppressCellRefresh) RefreshActiveCellAndTiers(); }

    public void SelectSamplerQuad(int registerIndex, int velocityIndex, int durationIndex, int articulationIndex, bool audition = false)
    {
        _suppressCellRefresh = true;
        SelectedRegisterIndex = Math.Clamp(registerIndex, 0, RegisterOptions.Length - 1);
        SelectedVelocityIndex = Math.Clamp(velocityIndex, 0, VelocityOptions.Length - 1);
        SelectedDurationIndex = Math.Clamp(durationIndex, 0, DurationOptions.Length - 1);
        SelectedArticulationIndex = Math.Clamp(articulationIndex, 0, ArticulationOptions.Length - 1);
        _suppressCellRefresh = false;
        RefreshActiveCellAndTiers();
        if (audition)
            AuditionSingleNote();
    }

    public void LoadPackFile(string path, bool append = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        _packMutationSeq++;
        try
        {
            var pack = SidFontArchive.Load(path, profile: ResolveAutoLoadProfileForPath(path, _session.Multispeed), loadAllProfiles: false);
            EnsureProfileMatchesMultispeed(pack, _session.Multispeed);
            ApplyLoadedPack(path, pack, append);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{Path.GetFileName(path)}: {ex.Message}";
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
    }

    public void ClearPacks()
    {
        _packMutationSeq++;
        _audition.Stop();
        _loadedPaths.Clear();
        LoadedPacks.Clear();
        CategoryGroups.Clear();
        TierCards.Clear();
        LayerDetails.Clear();
        _stack = new SidFontStack();
        HasPacks = false;
        OnPropertyChanged(nameof(ActiveStackBadgeText));
        OnPropertyChanged(nameof(PackStackSummaryText));
        SelectedEntry = null;
        ActiveCell = null;
        ActiveTier = null;
        ReferenceVisual = null;
        LiveSidVisual = null;
        _lastLoadedStatusPath = null;
        _lastLoadedNoWfEntries = 0;
        _lastLoadedNoWfLayers = 0;
        StatusMessage = "";
        VisualsUpdated?.Invoke();
        StackChanged?.Invoke();
    }

    public void MovePackUp(SidFontPackItem? item) => MovePack(item, -1);
    public void MovePackDown(SidFontPackItem? item) => MovePack(item, +1);

    private void MovePack(SidFontPackItem? item, int delta)
    {
        if (item is null) return;
        _packMutationSeq++;
        int idx = LoadedPacks.IndexOf(item);
        int target = idx + delta;
        if (idx < 0 || target < 0 || target >= LoadedPacks.Count) return;

        var tmpPath = _loadedPaths[idx];
        _loadedPaths[idx] = _loadedPaths[target];
        _loadedPaths[target] = tmpPath;

        RebuildStackFromLoadedPaths();
    }

    public void MovePackTo(SidFontPackItem source, SidFontPackItem target)
    {
        _packMutationSeq++;
        int srcIdx = LoadedPacks.IndexOf(source);
        int dstIdx = LoadedPacks.IndexOf(target);
        if (srcIdx < 0 || dstIdx < 0 || srcIdx == dstIdx || srcIdx >= _loadedPaths.Count || dstIdx >= _loadedPaths.Count)
            return;

        string path = _loadedPaths[srcIdx];
        _loadedPaths.RemoveAt(srcIdx);
        _loadedPaths.Insert(dstIdx, path);
        RebuildStackFromLoadedPaths();
    }

    public void RemovePack(SidFontPackItem? item)
    {
        if (item is null) return;
        _packMutationSeq++;
        int idx = LoadedPacks.IndexOf(item);
        if (idx < 0) return;

        _loadedPaths.RemoveAt(idx);
        if (_loadedPaths.Count == 0)
        {
            ClearPacks();
            return;
        }
        RebuildStackFromLoadedPaths();
    }

    private void RebuildStackFromLoadedPaths()
    {
        var newStack = new SidFontStack();
        var newItems = new List<SidFontPackItem>(_loadedPaths.Count);
        foreach (string p in _loadedPaths)
        {
            if (!File.Exists(p)) continue;
            var pack = p.EndsWith(".ins", StringComparison.OrdinalIgnoreCase)
                ? BuildInsOverlayPack(p).Pack
                : SidFontArchive.Load(p, profile: ResolveAutoLoadProfileForPath(p, _session.Multispeed), loadAllProfiles: false);
            newStack.AddPack(pack);
            newItems.Add(BuildPackItem(p, pack));
        }

        _stack = newStack;
        LoadedPacks.Clear();
        foreach (var it in newItems)
            LoadedPacks.Add(it);
        RefreshPackOrderMetadata();
        HasPacks = LoadedPacks.Count > 0;
        OnPropertyChanged(nameof(ActiveStackBadgeText));
        OnPropertyChanged(nameof(PackStackSummaryText));
        RebuildCategoryBrowser();
        StackChanged?.Invoke();
    }

    private void RefreshPackOrderMetadata()
    {
        int n = LoadedPacks.Count;
        for (int i = 0; i < n; i++)
        {
            var cur = LoadedPacks[i];
            LoadedPacks[i] = cur with
            {
                OrderBadge = $"#{i + 1}",
                CanMoveUp = i > 0,
                CanMoveDown = i < n - 1,
            };
        }
    }

    public void SelectEntry(SidFontEntryItem? item)
    {
        if (item is null) return;
        SelectedEntry = item;
    }

    public void SelectTierCard(string kind)
    {
        SelectedTierKind = kind;
        RefreshTierSelectionAndDetails();
    }

    public void ExportLayerToIns(string path, int layerIndex = 0)
    {
        if (ActiveTier is not { } tier || tier.Layers.Count == 0) return;
        int idx = Math.Clamp(layerIndex, 0, tier.Layers.Count - 1);
        string name = SelectedEntry?.Name ?? "SidFont Inst";
        int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;
        SidFontInsCodec.ExportToInsFile(path, tier.Layers[idx], name, ms);
        StatusMessage = Loc.Format("SidFontInsExported", Path.GetFileName(path), idx + 1);
    }

    private static (SidFontFile Pack, SidFontEntry Entry) BuildInsOverlayPack(string path)
    {
        var entry = SidFontInsCodec.ImportFromInsFile(path);
        var manifest = new SidFontManifest
        {
            Id = "user-ins-overlay",
            Name = "User (.ins Import)",
            Author = "User",
            Version = "1.0.0",
            PrimaryChip = "8580",
            Multispeed = 1,
        };
        var pack = new SidFontFile
        {
            Manifest = manifest,
            Bank = new SidFontBank { Entries = [entry] },
            Visuals = [],
        };
        return (pack, entry);
    }

    public void ImportInsIntoUserOverlay(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        _packMutationSeq++;
        var (pack, entry) = BuildInsOverlayPack(path);
        var manifest = pack.Manifest;
        _loadedPaths.Add(path);
        _stack.AddPack(pack);
        LoadedPacks.Add(new SidFontPackItem(path, manifest.Name, manifest.Version, manifest.PrimaryChip, manifest.Multispeed, 1,
            Loc.Format("SidFontInsOverlaySummary", manifest.PrimaryChip, manifest.Multispeed)));
        RefreshPackOrderMetadata();
        HasPacks = true;
        RebuildCategoryBrowser();
        StatusMessage = Loc.Format("SidFontInsImported", entry.Name);

        foreach (var grp in CategoryGroups)
        {
            var match = grp.Entries.FirstOrDefault(e => e.Id == entry.Id);
            if (match is not null)
            {
                SelectedEntry = match;
                break;
            }
        }
    }

    public void SelectSpeedVariant(int multispeed)
    {
        if (multispeed <= 0 || EffectiveMultispeed == multispeed)
            return;
        _speedOverride = multispeed;
        _speedOverrideExplicit = true;
        bool switched = SwitchStackPacksToMultispeed(multispeed);
        if (switched)
            RefreshPackStackUi();
        else
            RebuildCategoryBrowser();
    }

    private bool EnsureProfileMatchesMultispeed(SidFontFile pack, int targetMultispeed)
    {
        string targetProfile = SidFontManifest.BuildProfileKey(pack.Manifest.PrimaryChip, targetMultispeed);
        if (string.Equals(pack.ResolveActiveProfile(), targetProfile, StringComparison.OrdinalIgnoreCase))
            return false;
        if (pack.Manifest.Profiles.Count > 0
            && !pack.Manifest.Profiles.Any(p => string.Equals(p, targetProfile, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (!pack.ProfileBanks.ContainsKey(targetProfile))
        {
            if (string.IsNullOrWhiteSpace(pack.SourcePath) || !File.Exists(pack.SourcePath))
                return false;
            var loadedBank = SidFontArchive.LoadProfile(pack.SourcePath, targetProfile);
            pack.ProfileBanks[targetProfile] = loadedBank;
        }
        return pack.SwitchProfile(targetProfile);
    }

    private bool SwitchStackPacksToMultispeed(int multispeed)
    {
        bool anySwitched = false;
        foreach (var pack in _stack.Packs)
        {
            if (pack.Manifest.Profiles.Count > 1 && EnsureProfileMatchesMultispeed(pack, multispeed))
                anySwitched = true;
        }
        if (anySwitched)
            _stack.RebuildIndexes();
        return anySwitched;
    }

    private void RefreshPackStackUi()
    {
        for (int i = 0; i < LoadedPacks.Count && i < _stack.Packs.Count; i++)
            LoadedPacks[i] = BuildPackItem(_loadedPaths[i], _stack.Packs[i]);
        RefreshPackOrderMetadata();
        RefreshAvailableSpeedVariants();
        RebuildCategoryBrowser();
        RefreshActiveCellAndTiers();
    }

    private static SidFontTier? ResolveEffectiveTierForCell(SidFontCell cell, string primaryChip, string tierKind)
    {
        var exact = cell.Tiers
            .Where(t => string.Equals(t.Kind, tierKind, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Chips.Any(c => string.Equals(c, primaryChip, StringComparison.OrdinalIgnoreCase)))
            .ThenBy(t => t.Loss)
            .FirstOrDefault();
        if (exact is not null)
            return exact;

        foreach (var spec in AllTierSpecs)
        {
            if (!string.Equals(spec.Kind, tierKind, StringComparison.OrdinalIgnoreCase))
                continue;
            string[] availChips = Enumerable.Repeat(primaryChip, spec.Chips).ToArray();
            int maxVpc = SidFontTierKinds.ComputeMaxVoicesPerChip(spec.Voices, spec.Chips);
            if (SidFontStack.SelectBestTier(cell, spec.Voices, availChips, spec.Filter, spec.MaxWt, maxVoicesPerChip: maxVpc)?.Tier is { } best)
                return best;
            break;
        }

        return cell.Tiers.FirstOrDefault();
    }

    private bool EnsureAllDeclaredProfilesLoaded()
    {
        bool loadedAny = false;
        foreach (var pack in _stack.Packs)
        {
            if (pack.Manifest.Profiles.Count <= 1 || string.IsNullOrWhiteSpace(pack.SourcePath) || !File.Exists(pack.SourcePath))
                continue;

            foreach (string pk in pack.Manifest.Profiles)
            {
                if (pack.ProfileBanks.ContainsKey(pk))
                    continue;
                pack.ProfileBanks[pk] = SidFontArchive.LoadProfile(pack.SourcePath, pk);
                loadedAny = true;
            }
        }
        if (loadedAny)
            _stack.RebuildIndexes();
        return loadedAny;
    }

    private static string ResolveChipForMultispeed(SidFontFile pack, int multispeed)
    {
        foreach (string pk in pack.Manifest.Profiles)
        {
            var (chip, ms) = SidFontManifest.ParseProfileKey(pk);
            if (ms == multispeed && !string.IsNullOrWhiteSpace(chip))
                return chip;
        }
        return string.IsNullOrWhiteSpace(pack.Manifest.PrimaryChip) ? "8580" : pack.Manifest.PrimaryChip;
    }

    private void RefreshAvailableSpeedVariants()
    {
        AvailableSpeedVariants.Clear();
        if (SelectedEntry is { } entryItem)
        {
            int activeMs = Math.Max(1, entryItem.Pack.GetActiveMultispeed());
            bool isPerc = IsPercussionEntry(entryItem);
            string reg = isPerc ? "any" : RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
            string dur = isPerc ? "short" : DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
            string vel = VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
            string art = ArticulationOptions[Math.Clamp(SelectedArticulationIndex, 0, ArticulationOptions.Length - 1)];

            var speedMap = new SortedDictionary<int, (SidFontEntry? Entry, SidFontFile Pack, string Chip)>();
            foreach (var (ms, entry, pack) in _stack.GetSpeedVariantsById(entryItem.Id))
                speedMap[ms] = (entry, pack, ResolveChipForMultispeed(pack, ms));

            // Include sibling profiles declared in Manifest.Profiles even if not yet lazy-loaded from disk.
            foreach (var pack in _stack.Packs)
            {
                foreach (string pk in pack.Manifest.Profiles)
                {
                    if (pack.ProfileBanks.ContainsKey(pk))
                        continue; // Already loaded: only show if entryItem.Id actually exists in that profile.
                    var (chip, rawMs) = SidFontManifest.ParseProfileKey(pk);
                    int ms = Math.Max(1, rawMs);
                    if (!speedMap.ContainsKey(ms))
                        speedMap[ms] = (null, pack, string.IsNullOrWhiteSpace(chip) ? "8580" : chip);
                }
            }

            foreach (var (ms, (entry, pack, chip)) in speedMap)
            {
                string lossPart = "";
                if (entry is not null && SidFontStack.ResolveCell(entry, reg, dur, vel, art) is { } res)
                {
                    var tier = ResolveEffectiveTierForCell(res.Cell, chip, SelectedTierKind);
                    if (tier is not null)
                        lossPart = string.Format(Loc.Instance.CurrentCulture, " · Loss {0:F3}", tier.Loss);
                }
                AvailableSpeedVariants.Add(new SidFontSpeedOption(
                    ms,
                    $"{ms}×",
                    ms == activeMs,
                    $"{pack.Manifest.Name} ({chip} · {ms}×{lossPart})"));
            }
        }
        OnPropertyChanged(nameof(HasMultipleSpeedVariants));
    }

    private void RebuildCategoryBrowser()
    {
        string prevId = SelectedEntry?.Id ?? "";
        CategoryGroups.Clear();
        int targetMs = EffectiveMultispeed;
        var byCat = _stack.GetEntriesByCategory(targetMs);
        string q = (SearchQuery ?? "").Trim();

        var orderedCats = new List<string>();
        foreach (var c in SidFontCategories.AllCategories)
            if (byCat.ContainsKey(c)) orderedCats.Add(c);
        foreach (var c in byCat.Keys)
            if (!orderedCats.Contains(c, StringComparer.OrdinalIgnoreCase)) orderedCats.Add(c);

        SidFontEntryItem? toSelect = null;
        foreach (var cat in orderedCats)
        {
            if (!byCat.TryGetValue(cat, out var entries)) continue;
            var items = new List<SidFontEntryItem>();
            foreach (var e in entries)
            {
                if (q.Length > 0 &&
                    !e.Name.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !e.Id.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !cat.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                    !(e.Tags?.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)) ?? false))
                    continue;

                var resolved = _stack.ResolveById(e.Id, targetMs);
                if (resolved is null) continue;
                string badge = e.ComboLayers is { Count: >= 2 } ? "CMB"
                    : e.GmProgram is { } gp ? $"GM {gp:D3}"
                    : e.GmPercNote is { } pn ? $"DR {pn:D2}"
                    : "C64";
                var item = new SidFontEntryItem(e.Id, e.Name, cat, resolved.Value.Pack.Manifest.Name, badge, e.UserLocked, e.Cells.Count, e, resolved.Value.Pack);
                items.Add(item);
                if (e.Id == prevId) toSelect = item;
            }
            if (items.Count > 0)
            {
                bool expanded = !string.IsNullOrWhiteSpace(q) || !_collapsedCategories.Contains(cat);
                CategoryGroups.Add(new SidFontCategoryGroup(cat, items.Count, items, expanded, (c, exp) =>
                {
                    if (!string.IsNullOrWhiteSpace(SearchQuery)) return;
                    bool changed = exp ? _collapsedCategories.Remove(c) : _collapsedCategories.Add(c);
                    if (changed) CollapsedCategoriesChanged?.Invoke();
                }));
            }
        }

        if (toSelect is not null)
            SelectedEntry = toSelect;
        else if (CategoryGroups.Count > 0 && CategoryGroups[0].Entries.Count > 0)
            SelectedEntry = CategoryGroups[0].Entries[0];
        else
            SelectedEntry = null;
    }

    private void RefreshActiveCellAndTiers()
    {
        if (SelectedEntry is not { } item)
        {
            ActiveCell = null;
            ActiveTier = null;
            SamplerMatrixCells.Clear();
            CrossEvalMatrixCells.Clear();
            TierCards.Clear();
            SingleSid1vCards.Clear();
            SingleSidMultiVCards.Clear();
            MultiSidStereoCards.Clear();
            LayerDetails.Clear();
            ActiveCellSummary = "";
            CrossEvalSummaryText = "";
            LossBreakdownText = "";
            TotalLossHeaderText = "";
            LossHeaderTooltip = Loc.Instance["SidFontLossInfoTip"];
            ReferenceVisual = null;
            LiveSidVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }

        string reg = RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
        string dur = DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        string vel = VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        string art = ArticulationOptions[Math.Clamp(SelectedArticulationIndex, 0, ArticulationOptions.Length - 1)];

        var resolved = SidFontStack.ResolveCell(item.Entry, reg, dur, vel, art);
        _lastResolvedCell = resolved;
        string? activeSourceKey = resolved?.Cell is { } srcCell ? FormatCellKey(srcCell) : null;
        bool isPerc = IsPercussionEntry(item);
        RebuildSamplerMatrix(item.Entry, isPerc, activeSourceKey);
        var cell = resolved?.Cell;
        ActiveCell = cell;
        if (cell is null)
        {
            ActiveCellSummary = Loc.Instance["SidFontNoCellAvailable"];
            CrossEvalSummaryText = "";
            TierCards.Clear();
            SingleSid1vCards.Clear();
            SingleSidMultiVCards.Clear();
            MultiSidStereoCards.Clear();
            LayerDetails.Clear();
            ActiveTier = null;
            ReferenceVisual = null;
            LiveSidVisual = null;
            VisualsUpdated?.Invoke();
            return;
        }

        // Load SF2 Reference Visual from visuals.bin only when the entry actually has a GM/DR/Combo reference
        ReferenceVisual = (item.Entry.GmProgram is not null || item.Entry.GmPercNote is not null || item.Entry.ComboLayers is { Count: >= 2 })
            && cell.VisualId is { } vid && vid >= 0 && vid < item.Pack.Visuals.Count
            ? item.Pack.Visuals[vid]
            : null;

        RefreshTierSelectionAndDetails();
    }

    private void UpdateActiveCellSummary(SidFontEntryItem item, SidFontCell cell, SidFontTier? activeTier)
    {
        string reg = RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
        string dur = DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        string vel = VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        string art = ArticulationOptions[Math.Clamp(SelectedArticulationIndex, 0, ArticulationOptions.Length - 1)];

        var culture = Loc.Instance.CurrentCulture;
        string cellTag;
        if (IsPercussionEntry(item))
        {
            cellTag = Loc.Instance["SidFontOneShotPercussion"];
        }
        else if (_lastResolvedCell is { ResolvedAlias: { } alias })
        {
            string reasonPart = string.IsNullOrWhiteSpace(alias.Reason) ? "" : $" · {alias.Reason}";
            string evalPart = alias.EvalLoss is { } ev ? string.Format(culture, " · Eval {0:F3}", ev) : "";
            string deltaPart = alias.DeltaLoss is { } dl ? string.Format(culture, " · Δ {0:+0.000;-0.000;0.000}", dl) : "";
            cellTag = $"{reg}/{dur}/{vel}/{art} (AL → {alias.Target}{reasonPart}{evalPart}{deltaPart})";
        }
        else if (_lastResolvedCell is { IsExactMatch: false })
            cellTag = $"{reg}/{dur}/{vel}/{art} (Fallback → {cell.Register}/{cell.Duration}/{cell.VelocityBand}/{cell.Articulation})";
        else
            cellTag = $"{cell.Register}/{cell.Duration}/{cell.VelocityBand}/{cell.Articulation}";

        float loudDb = activeTier?.LoudnessDb ?? cell.LoudnessDb;
        var meta = new List<string>(8)
        {
            item.Name,
            cellTag,
            string.Format(culture, "{0:+0.0;-0.0;0.0} dB", loudDb),
            Loc.Format("SidFontTiersCount", cell.Tiers.Count),
        };
        if (!string.IsNullOrWhiteSpace(cell.Effort))
            meta.Add(cell.Effort);
        if (cell.TotalRestarts > 0)
            meta.Add($"{cell.TotalRestarts}R");
        if (activeTier is not null)
            meta.Add($"{activeTier.EstimateSidMemoryBytes().ToString(culture)} B");
        string updatedShort = FormatUtcShort(item.Entry.UpdatedUtc);
        if (updatedShort.Length > 0)
            meta.Add(updatedShort);
        ActiveCellSummary = string.Join("  ·  ", meta);

        string cellKey = FormatCellKey(cell);
        if (ResolveCrossEvalRow(item.Entry, cellKey, activeTier) is { Count: > 0 } crossRow)
        {
            float sum = 0f;
            string bestKey = "";
            float bestVal = float.MaxValue;
            string worstKey = "";
            float worstVal = float.MinValue;
            foreach (var kv in crossRow)
            {
                sum += kv.Value;
                if (kv.Value < bestVal) { bestVal = kv.Value; bestKey = kv.Key; }
                if (kv.Value > worstVal) { worstVal = kv.Value; worstKey = kv.Key; }
            }
            float avg = sum / crossRow.Count;
            CrossEvalSummaryText = Loc.Format("SidFontCrossEvalSummary", crossRow.Count, avg, bestVal, bestKey, worstVal, worstKey);
        }
        else
        {
            CrossEvalSummaryText = "";
        }
    }

    private void EnsureTierCardsInitialized()
    {
        if (TierCards.Count == AllTierSpecs.Length) return;
        TierCards.Clear();
        SingleSid1vCards.Clear();
        SingleSidMultiVCards.Clear();
        MultiSidStereoCards.Clear();
        foreach (var spec in AllTierSpecs)
        {
            var card = new SidFontTierCardItem(spec.Kind, spec.Name, spec.Spec, spec.Voices, spec.Chips, spec.Filter);
            TierCards.Add(card);
            if (spec.Chips >= 2)
                MultiSidStereoCards.Add(card);
            else if (spec.Voices >= 2)
                SingleSidMultiVCards.Add(card);
            else
                SingleSid1vCards.Add(card);
        }
    }

    private void RefreshTierSelectionAndDetails()
    {
        LayerDetails.Clear();

        if (ActiveCell is not { } cell || SelectedEntry is not { } entryItem)
        {
            TierCards.Clear();
            ActiveTier = null;
            OnPropertyChanged(nameof(HasActiveTier));
            return;
        }

        EnsureTierCardsInitialized();
        string primaryChip = string.IsNullOrWhiteSpace(entryItem.Pack.Manifest.PrimaryChip) ? "8580" : entryItem.Pack.Manifest.PrimaryChip;
        var storedByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
        foreach (var tier in cell.Tiers)
        {
            if (!storedByKind.TryGetValue(tier.Kind, out var existing))
            {
                storedByKind[tier.Kind] = tier;
            }
            else
            {
                bool tMatchesChip = tier.Chips.Any(c => string.Equals(c, primaryChip, StringComparison.OrdinalIgnoreCase));
                bool eMatchesChip = existing.Chips.Any(c => string.Equals(c, primaryChip, StringComparison.OrdinalIgnoreCase));
                if ((tMatchesChip && !eMatchesChip) || (tMatchesChip == eMatchesChip && tier.Loss < existing.Loss))
                    storedByKind[tier.Kind] = tier;
            }
        }

        // Compute baseline (cheapest stored tier) for Δloss display
        float baselineLoss = cell.Tiers.Count > 0
            ? cell.Tiers.OrderBy(t => SidFontTierKinds.GetOrderRank(t.Kind)).First().Loss
            : 0f;

        SidFontTier? chosenEffective = null;
        bool isPerc = IsPercussionEntry(entryItem);
        int targetMs = Math.Max(1, entryItem.Pack.GetActiveMultispeed());

        var culture = Loc.Instance.CurrentCulture;
        for (int idx = 0; idx < AllTierSpecs.Length; idx++)
        {
            var spec = AllTierSpecs[idx];
            var card = TierCards[idx];
            bool isStored = storedByKind.TryGetValue(spec.Kind, out var storedTier);
            bool isSelected = string.Equals(SelectedTierKind, spec.Kind, StringComparison.OrdinalIgnoreCase);

            string[] availChips = Enumerable.Repeat(primaryChip, spec.Chips).ToArray();
            int maxVpc = SidFontTierKinds.ComputeMaxVoicesPerChip(spec.Voices, spec.Chips);
            SidFontTierSelection? sel = SidFontStack.SelectBestTier(cell, spec.Voices, availChips, spec.Filter, spec.MaxWt, maxVoicesPerChip: maxVpc);
            SidFontTier? effective = isStored ? storedTier : sel?.Tier;

            if (isSelected)
                chosenEffective = effective;

            float loss = effective?.Loss ?? 0f;
            float dLoss = effective is not null ? Math.Max(0f, baselineLoss - effective.Loss) : 0f;
            int wt = effective?.TableCost?.WtRows ?? (effective?.Layers.Sum(l => l.Genome?.WtRows.Count ?? 0) ?? 0);

            card.IsStored = isStored;
            card.IsSelected = isSelected;
            card.UsesFilter = effective?.Layers.Any(l => l.Filter is { Enabled: > 0 }) ?? spec.Filter;
            card.FallbackLabel = isStored
                ? ""
                : (effective is not null
                    ? Loc.Format("SidFontFallbackTip", FormatTierKindName(effective.Kind), effective.Loss.ToString("F3", culture))
                    : Loc.Instance["SidFontNotAvailable"]);
            card.LossText = effective is not null ? string.Format(culture, "Loss {0:F3}", loss) : "—";
            card.ShortLossText = effective is not null ? loss.ToString("F3", culture) : "—";
            card.TableLossText = isStored && effective is not null
                ? loss.ToString("F3", culture)
                : (effective is not null ? $"→ {FormatShortTierName(effective.Kind)}" : "—");
            float pctGain = baselineLoss > 0.001f ? dLoss / baselineLoss * 100f : 0f;
            card.DeltaLossText = isStored && dLoss > 0.0005f
                ? (baselineLoss > 0.001f ? Loc.Format("SidFontDeltaPctVsBase", dLoss, pctGain) : Loc.Format("SidFontDeltaVsBase", dLoss))
                : (isStored ? Loc.Instance["SidFontBase1vRef"] : "");
            card.TableDeltaText = !isStored
                ? "—"
                : dLoss > 0.0005f
                    ? (baselineLoss > 0.001f
                        ? string.Format(culture, "−{0:F0} %", pctGain)
                        : string.Format(culture, "−{0:F3}", dLoss))
                    : Loc.Instance["SidFontBaseShort"];
            card.DeltaLossBrush = !isStored || dLoss <= 0.0005f
                ? PrunedBrush
                : (pctGain >= 15f ? LossVeryClose : pctGain >= 5f ? LossGood : PrunedBrush);
            string tierDbTxt = effective?.LoudnessDb is { } tDb && MathF.Abs(tDb) >= 0.05f
                ? string.Format(culture, " · {0:+0.0;-0.0;0.0} dB", tDb)
                : "";
            int memBytes = effective?.EstimateSidMemoryBytes() ?? 0;
            card.SizeText = effective is not null ? $"{memBytes.ToString(culture)} B" : "—";
            card.CostText = effective is not null ? $"WT {wt} · {memBytes.ToString(culture)} B · {effective.Voices}V/{Math.Max(1, effective.Chips.Count)}S{tierDbTxt}" : "";
            bool anyRm = false, anySync = false;
            if (effective is not null)
            {
                foreach (var layer in effective.Layers)
                {
                    var (hasRm, hasSync) = GetLayerModulationFlags(effective.Kind, layer);
                    anyRm |= hasRm;
                    anySync |= hasSync;
                }
            }
            card.FlagModText = (anyRm, anySync) switch
            {
                (true, true) => "RM+S",
                (true, false) => "RM",
                (false, true) => "SYNC",
                _ => card.IsStereo ? "ST" : "",
            };
            card.HasFlagMod = !string.IsNullOrEmpty(card.FlagModText);
            card.LayerSummary = effective is not null
                ? string.Join(" + ", effective.Layers.Select(l =>
                {
                    var (hasRm, hasSync) = GetLayerModulationFlags(effective.Kind, l);
                    string modTag = (hasRm, hasSync) switch
                    {
                        (true, true) => "RM+SYNC",
                        (true, false) => "RM",
                        (false, true) => "SYNC",
                        _ => "",
                    };
                    string rmTag = modTag.Length > 0 && l.Genome is { RingModRatio: > 0.01f } gm
                        ? string.Format(culture, " {0} {1:F2}×", modTag, gm.RingModRatio)
                        : "";
                    string detuneTag = MathF.Abs(l.DetuneCents) > 0.5f
                        ? string.Format(culture, " {0:+0;-0}c", l.DetuneCents)
                        : "";
                    return $"{l.Chip}{(l.Filter is { Enabled: > 0 } ? " FLT" : "")}{rmTag}{detuneTag} V${l.LayerVol:X1}";
                }))
                : "";
            card.AccentBrush = !isStored ? PrunedBrush : GetLossBrush(loss, isPerc);
            card.BorderBrush = isSelected ? SelectedBorder : MutedBorder;
            card.EffectiveTier = effective;
            if (isStored && storedTier is not null && (storedTier.IsInherited || storedTier.IsInheritedPolished))
            {
                int srcMs = storedTier.SourceMultispeed ?? 1;
                card.OriginBadge = storedTier.IsInheritedPolished ? $"{srcMs}x→{targetMs}x+" : $"{srcMs}x→{targetMs}x";
                card.HasOriginBadge = true;
            }
            else
            {
                card.OriginBadge = "";
                card.HasOriginBadge = false;
            }
            var tipParts = new List<string>(4) { $"{card.DisplayName} ({card.SpecSummary})" };
            if (!string.IsNullOrWhiteSpace(card.FallbackLabel)) tipParts.Add(card.FallbackLabel);
            if (!string.IsNullOrWhiteSpace(card.DeltaLossText)) tipParts.Add(card.DeltaLossText);
            if (!string.IsNullOrWhiteSpace(card.CostText)) tipParts.Add(card.CostText);
            if (!string.IsNullOrWhiteSpace(card.LayerSummary)) tipParts.Add(card.LayerSummary);
            card.RowTooltip = string.Join("\n", tipParts);
        }

        ActiveTier = chosenEffective ?? cell.Tiers.FirstOrDefault();
        OnPropertyChanged(nameof(HasActiveTier));
        UpdateActiveCellSummary(entryItem, cell, ActiveTier);
        RebuildCrossEvalMatrix(entryItem.Entry, isPerc, FormatCellKey(cell), ActiveTier);

        if (ActiveTier is { } t)
        {
            string totalLossTxt = Loc.Format("SidFontTotalLoss", t.Loss);
            TotalLossHeaderText = totalLossTxt;
            LossBreakdownText = t.LossBreakdown is { } lb
                ? string.Format(culture, "{0}  ·  ERB {1:F3} · ENV {2:F3} · VIB {3:F3} · CHR {4:F3} · CLK {5:F3}",
                    totalLossTxt, lb.Erb, lb.Env, lb.Vib, lb.Chroma, lb.Click)
                : totalLossTxt;
            LossHeaderTooltip = t.LossBreakdown is { } lbt
                ? string.Format(culture, "ERB {0:F3} · ENV {1:F3} · VIB {2:F3} · CHR {3:F3} · CLK {4:F3}\n\n{5}",
                    lbt.Erb, lbt.Env, lbt.Vib, lbt.Chroma, lbt.Click, Loc.Instance["SidFontLossInfoTip"])
                : Loc.Instance["SidFontLossInfoTip"];

            for (int i = 0; i < t.Layers.Count; i++)
            {
                var l = t.Layers[i];
                var g = l.Genome;
                var (hasRm, hasSync) = GetLayerModulationFlags(t.Kind, l);
                bool hasModVoice = hasRm || hasSync;
                string modLabel = (hasRm, hasSync) switch
                {
                    (true, true) => Loc.Instance["SidFontModRingModSync"],
                    (true, false) => Loc.Instance["SidFontModRingMod"],
                    (false, true) => Loc.Instance["SidFontModHardSync"],
                    _ => Loc.Instance["SidFontModMultiVoice"],
                };
                bool isSameChip = t.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
                    || t.Chips.Count <= 1;
                int sidNum = isSameChip ? 1 : Math.Min(i + 1, t.Chips.Count);
                string layerTitle = hasModVoice || (t.Voices >= 2 && t.Layers.Count == 1)
                    ? Loc.Format("SidFontLayerSidModTitle", i + 1, sidNum, Math.Max(2, t.Voices), modLabel)
                    : Loc.Format("SidFontLayerSidTitle", i + 1, sidNum);
                string adsr = g is not null ? FormatAdsrDetailed(g.Ad, g.Sr, g.FirstWave, g.GateTimer, culture) : "—";
                string pulse = g is not null
                    ? Loc.Format("SidFontPulseRowFmt", (g.PtInit * 100.0 / 4095.0).ToString("F0", culture), g.PtInit, g.PtAttTicks, g.PtAttDelta, g.PtLfoTicks, g.PtLfoSpeed)
                    : "—";
                bool hasActiveFilter = l.Filter is { Enabled: > 0 };
                string flt = l.Filter is { Enabled: > 0 } f
                    ? Loc.Format("SidFontFilterRowFmt", FormatFilterMode(f.Mode), (f.Cutoff * 100 / 255).ToString(culture), f.Cutoff, f.Res, f.EnvStart, f.EnvTicks)
                    : Loc.Instance["SidFontNoFilterDry"];
                int layerBytes = l.ComputeTableCost().SidMemoryBytes(1);
                string dv = Loc.Format("SidFontVoiceDetuneVol", l.Chip, l.DetuneCents.ToString("+0.0;-0.0;0.0", culture), l.LayerVol, l.LayerVol, layerBytes);
                bool hasWtSteps = g is not null && g.WtRows.Count > 0;
                string wtStr = hasWtSteps
                    ? string.Join("  →  ", g!.WtRows.Select((r, rowIdx) => $"{rowIdx:D2}: {FormatWtStep(r.Wave, r.Note)}"))
                    : Loc.Instance["SidFontNoWavetableSteps"];

                string secTitle = "";
                string secDetail = "";
                if (t.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v && i == 0)
                {
                    if (hasModVoice)
                    {
                        string ratioPart = g is { RingModRatio: > 0.01f } ? Loc.Format("SidFontFreqRatio", g.RingModRatio) : "";
                        if (t.Voices >= 3)
                        {
                            secTitle = Loc.Format("SidFontSecModAndLayerTitle", i + 1);
                            secDetail = Loc.Format("SidFontSecModAndLayerDetail", modLabel, ratioPart);
                        }
                        else
                        {
                            secTitle = Loc.Format("SidFontSecModTitle", i + 1);
                            secDetail = $"{modLabel}{ratioPart}";
                        }
                    }
                    else
                    {
                        secTitle = t.Voices >= 3
                            ? Loc.Format("SidFontSecVoices23Title", i + 1)
                            : Loc.Format("SidFontSecVoice2Title", i + 1);
                        secDetail = Loc.Instance["SidFontSecUnisonDetail"];
                    }
                }

                LayerDetails.Add(new SidFontLayerInspectorItem(i + 1, layerTitle, adsr, pulse, flt, dv, wtStr, l, hasActiveFilter, hasWtSteps, secTitle, secDetail));
            }

            _ = RenderLiveVisualAsync(t);
        }
        else
        {
            LossBreakdownText = "";
            TotalLossHeaderText = "";
            LossHeaderTooltip = Loc.Instance["SidFontLossInfoTip"];
            LiveSidVisual = null;
            VisualsUpdated?.Invoke();
        }
    }

    private async Task RenderLiveVisualAsync(SidFontTier tier)
    {
        _liveVisualCts?.Cancel();
        _liveVisualCts?.Dispose();
        var cts = new CancellationTokenSource();
        _liveVisualCts = cts;
        var ct = cts.Token;

        IsRenderingVisuals = true;
        try
        {
            int pitch = ResolveAuditPitch();
            float gate = ResolveAuditGateSec();
            float vel = ResolveAuditVelocity();
            int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;

            var (_, vis) = await Task.Run(() => SidFontAuditionService.RenderMonoAndVisual(tier, pitch, gate, vel, ms), ct);
            if (!ct.IsCancellationRequested && ReferenceEquals(ActiveTier, tier))
            {
                LiveSidVisual = vis;
                VisualsUpdated?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer cell/tier selection
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_liveVisualCts, cts))
                IsRenderingVisuals = false;
        }
    }

    private int ResolveAuditPitch()
    {
        if (SelectedEntry?.Entry.GmPercNote is { } perc) return perc;
        string reg = ActiveCell?.Register ?? RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
        return reg switch { "low" => 48, "high" => 79, _ => 60 }; // C3 / C4 / G5
    }

    private float ResolveAuditGateSec()
    {
        string dur = ActiveCell?.Duration ?? DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        return dur switch
        {
            "short" => 0.18f,
            "sustained" => 2.40f,
            _ => 1.00f,
        };
    }

    private float ResolveAuditVelocity()
    {
        string vel = ActiveCell?.VelocityBand ?? VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        return vel switch { "soft" => 0.45f, "hard" => 1.0f, _ => 0.78f };
    }

    private int ResolveAuditMidiVelocity()
    {
        string vel = ActiveCell?.VelocityBand ?? VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        return vel switch { "soft" => 48, "hard" => 127, _ => 96 };
    }

    private bool ResolveAuditIsLegato()
    {
        string art = ActiveCell?.Articulation ?? ArticulationOptions[Math.Clamp(SelectedArticulationIndex, 0, ArticulationOptions.Length - 1)];
        return string.Equals(art, "legato", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatAttackMs(int index) => index switch
    {
        0 => "2 ms",
        1 => "8 ms",
        2 => "16 ms",
        3 => "24 ms",
        4 => "38 ms",
        5 => "56 ms",
        6 => "68 ms",
        7 => "80 ms",
        8 => "100 ms",
        9 => "250 ms",
        10 => "500 ms",
        11 => "800 ms",
        12 => "1 s",
        13 => "3 s",
        14 => "5 s",
        _ => "8 s",
    };

    private static string FormatDecayRelMs(int index, System.Globalization.CultureInfo culture) => index switch
    {
        0 => "6 ms",
        1 => "24 ms",
        2 => "48 ms",
        3 => "72 ms",
        4 => "114 ms",
        5 => "168 ms",
        6 => "204 ms",
        7 => "240 ms",
        8 => "300 ms",
        9 => "750 ms",
        10 => string.Format(culture, "{0:F1} s", 1.5),
        11 => string.Format(culture, "{0:F1} s", 2.4),
        12 => "3 s",
        13 => "9 s",
        14 => "15 s",
        _ => "24 s",
    };

    private static string FormatAdsrDetailed(byte ad, byte sr, byte fw, byte gt, System.Globalization.CultureInfo culture)
    {
        int a = (ad >> 4) & 0x0F, d = ad & 0x0F;
        int s = (sr >> 4) & 0x0F, r = sr & 0x0F;
        return Loc.Format(
            "SidFontAdsrRowFmt",
            FormatAttackMs(a),
            FormatDecayRelMs(d, culture),
            s * 100 / 15,
            FormatDecayRelMs(r, culture),
            a, d, s, r);
    }

    private static (bool HasRm, bool HasSync) GetLayerModulationFlags(string? tierKind, SidFontLayer layer)
    {
        if (tierKind is not (SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
            or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v))
            return (false, false);
        if (layer.Genome?.WtRows is not { Count: > 0 } rows)
            return (false, false);

        bool hasRm = false, hasSync = false;
        foreach (var r in rows)
        {
            if (r.Wave is >= 0x10 and < 0xF0)
            {
                if ((r.Wave & 0x04) != 0) hasRm = true;
                if ((r.Wave & 0x02) != 0) hasSync = true;
            }
        }
        return (hasRm, hasSync);
    }

    private static string FormatWtStep(byte wave, byte note)
    {
        if (wave is >= 0x01 and <= 0x0F) return Loc.Format("SidFontWtHoldFrames", wave);
        if (wave >= 0xF0) return Loc.Format("SidFontWtControl", wave, note);
        int hi = (wave >> 4) & 0x0F;
        var w = new List<string>(5);
        if ((hi & 1) != 0) w.Add(Loc.Instance["SidFontWaveTri"]);
        if ((hi & 2) != 0) w.Add(Loc.Instance["SidFontWaveSaw"]);
        if ((hi & 4) != 0) w.Add(Loc.Instance["SidFontWavePulse"]);
        if ((hi & 8) != 0) w.Add(Loc.Instance["SidFontWaveNoise"]);
        if ((wave & 0x04) != 0) w.Add("RingMod");
        if ((wave & 0x02) != 0) w.Add("Sync");
        string ws = w.Count > 0 ? string.Join("+", w) : $"${wave:X2}";
        string ns = note == 0x80 ? Loc.Instance["SidFontWtNoteHold"] : note == 0x00 ? Loc.Instance["SidFontWtNoteZero"] : $"${note:X2}";
        return $"{ws} ({ns})";
    }

    private static string FormatFilterMode(byte mode)
    {
        int bits = mode >= 0x10 ? (mode >> 4) & 0x07 : mode & 0x07;
        var parts = new List<string>(3);
        if ((bits & 1) != 0) parts.Add(Loc.Instance["SidFontFilterLp"]);
        if ((bits & 2) != 0) parts.Add(Loc.Instance["SidFontFilterBp"]);
        if ((bits & 4) != 0) parts.Add(Loc.Instance["SidFontFilterHp"]);
        return parts.Count > 0 ? $"{string.Join(" + ", parts)} (${mode:X2})" : $"Filter ${mode:X2}";
    }

    private static SidFontCell? FindBestMatchingCell(IReadOnlyList<SidFontCell> cells, string reg, string dur, string vel, string art)
    {
        if (cells.Count == 0) return null;
        return cells
            .OrderByDescending(c => (c.Register == reg ? 8 : c.Register == "any" ? 4 : 0)
                                  + (c.Duration == dur ? 4 : c.Duration == "any" ? 2 : 0)
                                  + (c.VelocityBand == vel ? 2 : 0)
                                  + (c.Articulation == art ? 1 : 0))
            .First();
    }

    private const string DefaultPackFileName = "Default_GM_8580.sidfont";

    internal static bool IsDefaultManagedPackFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string fileName = Path.GetFileName(path);
        return string.Equals(fileName, DefaultPackFileName, StringComparison.OrdinalIgnoreCase);
    }

    internal static string GetPreferredDefaultPackFileName() => DefaultPackFileName;

    internal static string? ResolveDefaultPackPathForMultispeed(
        int multispeed,
        string? currentPackPath = null,
        bool honorEnvOverride = true)
    {
        if (honorEnvOverride)
        {
            string? envSidFont = Environment.GetEnvironmentVariable("CHIPFORGE_DEFAULT_SIDFONT");
            if (!string.IsNullOrWhiteSpace(envSidFont) && File.Exists(envSidFont))
                return envSidFont;
        }

        string? currentDir = string.IsNullOrWhiteSpace(currentPackPath)
            ? null
            : Path.GetDirectoryName(currentPackPath);
        string appSidFontsDir = Path.Combine(AppContext.BaseDirectory, "sidfonts");
        string localAppDataSidFontsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChipForge",
            "sidfonts");

        if (!string.IsNullOrEmpty(currentDir))
        {
            string currentCandidate = Path.Combine(currentDir, DefaultPackFileName);
            if (File.Exists(currentCandidate))
                return currentCandidate;
        }

        string appCandidate = Path.Combine(appSidFontsDir, DefaultPackFileName);
        if (File.Exists(appCandidate))
            return appCandidate;

        string localCandidate = Path.Combine(localAppDataSidFontsDir, DefaultPackFileName);
        if (File.Exists(localCandidate))
            return localCandidate;

        var parent = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Parent;
        for (int i = 0; i < 6 && parent is not null; i++, parent = parent.Parent)
        {
            string repoCandidate = Path.Combine(parent.FullName, "sidfonts", DefaultPackFileName);
            if (File.Exists(repoCandidate))
                return repoCandidate;
        }

        return null;
    }

    private static bool AreSameFullPath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SyncDefaultPackForMultispeed(int multispeed)
    {
        _speedOverride = null;
        _speedOverrideExplicit = false;
        if (SwitchStackPacksToMultispeed(multispeed))
        {
            RefreshPackStackUi();
            return;
        }

        if (HasPacks)
            RebuildCategoryBrowser();
    }

    public Task AutoLoadKnownSidFontsAsync() =>
        AutoLoadKnownSidFontsCoreAsync(path => SidFontArchive.Load(
            path,
            profile: ResolveAutoLoadProfileForPath(path, _session.Multispeed),
            loadAllProfiles: false));

    private static string? ResolveAutoLoadProfileForPath(string path, int multispeed)
    {
        try
        {
            var manifest = SidFontArchive.ReadManifestOnly(path);
            string candidate = SidFontManifest.BuildProfileKey(manifest.PrimaryChip, multispeed);
            if (manifest.Profiles.Count == 0 || manifest.Profiles.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                return candidate;
            return manifest.ResolveDefaultProfile();
        }
        catch
        {
            return null;
        }
    }

    internal async Task AutoLoadKnownSidFontsCoreAsync(Func<string, SidFontFile> archiveLoader)
    {
        if (HasPacks) return;
        long seqBefore = _packMutationSeq;
        int targetMs = _session.Multispeed;
        string? found = ResolveDefaultPackPathForMultispeed(targetMs, honorEnvOverride: true);
        if (string.IsNullOrWhiteSpace(found)) return;

        try
        {
            var pack = await Task.Run(() => archiveLoader(found));
            if (_packMutationSeq != seqBefore || HasPacks)
                return;

            while (_session.Multispeed != targetMs)
            {
                targetMs = _session.Multispeed;
                string? updatedFound = ResolveDefaultPackPathForMultispeed(targetMs, honorEnvOverride: true);
                if (string.IsNullOrWhiteSpace(updatedFound))
                    return;
                if (AreSameFullPath(updatedFound, found))
                {
                    EnsureProfileMatchesMultispeed(pack, targetMs);
                    break;
                }
                found = updatedFound;
                pack = await Task.Run(() => archiveLoader(found));
                if (_packMutationSeq != seqBefore || HasPacks)
                    return;
            }

            // Ensure initial profile also matches session.Multispeed even when no mid-flight change occurred.
            if (!_speedOverrideExplicit)
                EnsureProfileMatchesMultispeed(pack, _session.Multispeed);

            ApplyLoadedPack(found, pack, append: false);
        }
        catch (Exception ex)
        {
            if (_packMutationSeq != seqBefore || HasPacks)
                return;
            ErrorMessage = $"{Path.GetFileName(found)}: {ex.Message}";
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
    }

    private void ApplyLoadedPack(string path, SidFontFile pack, bool append)
    {
        _packMutationSeq++;
        if (!append)
        {
            _stack = new SidFontStack();
            LoadedPacks.Clear();
            _loadedPaths.Clear();
        }

        _stack.AddPack(pack);
        _loadedPaths.Add(path);
        LoadedPacks.Add(BuildPackItem(path, pack));
        RefreshPackOrderMetadata();
        HasPacks = true;
        OnPropertyChanged(nameof(ActiveStackBadgeText));
        OnPropertyChanged(nameof(PackStackSummaryText));
        ErrorMessage = "";
        UpdateStatusForLoadedPack(path, pack);
        RebuildCategoryBrowser();
        StackChanged?.Invoke();
    }

    private void UpdateStatusForLoadedPack(string path, SidFontFile pack)
    {
        _lastLoadedStatusPath = path;
        _lastLoadedEntryCount = pack.Bank.Entries.Count;
        _lastLoadedVisualCount = pack.Visuals.Count;
        var (affectedEntries, affectedLayers) = SidFontArchive.CountNoWaveformLayers(pack.Bank);
        _lastLoadedNoWfEntries = affectedEntries;
        _lastLoadedNoWfLayers = affectedLayers;

        string status = FormatLoadedPackStatus(
            path, _lastLoadedEntryCount, _lastLoadedVisualCount, affectedEntries, affectedLayers);
        StatusMessage = status;
        if (affectedLayers > 0)
            _session.NotifyStatus(status);
    }

    private static string FormatLoadedPackStatus(
        string path,
        int entryCount,
        int visualCount,
        int noWfEntries,
        int noWfLayers) =>
        noWfLayers > 0
            ? Loc.Format("SidFontLegacyNoWfWarning", Path.GetFileName(path), noWfLayers, noWfEntries)
            : Loc.Format("SidFontPackLoaded", Path.GetFileName(path), entryCount, visualCount);

    private static SidFontPackItem BuildPackItem(string path, SidFontFile pack)
    {
        var culture = Loc.Instance.CurrentCulture;
        var m = pack.Manifest;
        string name = string.IsNullOrWhiteSpace(m.Name) ? Path.GetFileNameWithoutExtension(path) : m.Name;
        string summary = Loc.Format("SidFontPackSummaryFmt", m.PrimaryChip, m.Multispeed, pack.Bank.Entries.Count);

        var metaParts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(m.SourceSf2?.FileName))
            metaParts.Add(Path.GetFileNameWithoutExtension(m.SourceSf2.FileName));
        if (!string.IsNullOrWhiteSpace(m.Engine?.LossVersion))
            metaParts.Add(m.Engine.LossVersion);
        string dateTxt = FormatUtcShort(string.IsNullOrWhiteSpace(m.UpdatedUtc) ? m.CreatedUtc : m.UpdatedUtc);
        if (dateTxt.Length > 0)
            metaParts.Add(dateTxt);
        string metaLine = string.Join(" · ", metaParts);

        var tipLines = new List<string>(6) { $"{name} (v{m.Version})", summary };
        if (!string.IsNullOrWhiteSpace(m.SourceSf2?.FileName))
            tipLines.Add(Loc.Format("SidFontPackTipSource", m.SourceSf2.FileName));
        if (m.Engine is { } eng)
            tipLines.Add($"Engine: Loss {eng.LossVersion} · {eng.Effort} · {(eng.SampleRate / 1000).ToString(culture)} kHz");
        if (m.Coverage is { } cov && (cov.MedianLoss1v.HasValue || cov.MedianLossBest.HasValue))
        {
            string m1 = cov.MedianLoss1v is { } l1 ? string.Format(culture, "1V {0:F3}", l1) : "—";
            string mb = cov.MedianLossBest is { } lb ? string.Format(culture, "Best {0:F3}", lb) : "—";
            tipLines.Add($"Median-Loss: {m1} · {mb}");
        }
        string created = FormatUtcShort(m.CreatedUtc);
        string updated = FormatUtcShort(m.UpdatedUtc);
        if (created.Length > 0) tipLines.Add(Loc.Format("SidFontPackTipCreated", created));
        if (updated.Length > 0 && updated != created) tipLines.Add(Loc.Format("SidFontPackTipUpdated", updated));

        return new SidFontPackItem(path, name, m.Version, m.PrimaryChip, m.Multispeed, pack.Bank.Entries.Count, summary, metaLine, string.Join("\n", tipLines));
    }

    private static string FormatUtcShort(string? isoUtc)
    {
        if (string.IsNullOrWhiteSpace(isoUtc)) return "";
        if (DateTimeOffset.TryParse(isoUtc, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var dto))
            return dto.ToLocalTime().ToString("g", Loc.Instance.CurrentCulture);
        return isoUtc.Length >= 10 ? isoUtc[..10] : isoUtc;
    }

    private static string FormatTierKindName(string? kind)
    {
        foreach (var spec in AllTierSpecs)
            if (string.Equals(spec.Kind, kind, StringComparison.OrdinalIgnoreCase))
                return spec.Name;
        return kind ?? "";
    }

    private static string FormatShortTierName(string? kind) => kind switch
    {
        SidFontTierKinds.Minimal => "Min",
        SidFontTierKinds.Compact => "Cmp",
        SidFontTierKinds.Dry1v => "Dry",
        SidFontTierKinds.Filtered1v => "Flt",
        SidFontTierKinds.SameChip2v => "SC2V",
        SidFontTierKinds.SameChip3v => "SC3V",
        SidFontTierKinds.CrossSid2v => "2S",
        SidFontTierKinds.CrossSid3v => "3S",
        SidFontTierKinds.CrossSid4v => "4V",
        SidFontTierKinds.CrossSid6v => "6V",
        _ => kind ?? "",
    };

    private long _packMutationSeq;

    private static string? TryGetFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
        {
            System.Diagnostics.Debug.WriteLine($"[SidFont] Invalid path '{path}': {ex.Message}");
            return null;
        }
    }

    public bool IsPackLoaded(string? path)
    {
        if (TryGetFullPath(path) is not { } full)
            return false;
        return _loadedPaths.Any(p => string.Equals(TryGetFullPath(p), full, StringComparison.OrdinalIgnoreCase));
    }

    public void ApplyLiveEntryUpdate(
        string outputPath,
        SidFontEntry updatedEntry,
        IReadOnlyList<SidFontVisualRecord>? updatedVisuals = null)
    {
        if (string.IsNullOrWhiteSpace(outputPath) || updatedEntry is null)
            return;

        _packMutationSeq++;

        if (TryGetFullPath(outputPath) is not { } targetFull)
            return;

        int matchIdx = -1;
        for (int i = 0; i < _loadedPaths.Count; i++)
        {
            if (string.Equals(TryGetFullPath(_loadedPaths[i]), targetFull, StringComparison.OrdinalIgnoreCase))
            {
                matchIdx = i;
                break;
            }
        }
        if (matchIdx < 0)
            return;
        var prevPack = _stack.Packs[matchIdx];
        if (!_stack.ReplacePackEntry(matchIdx, updatedEntry, updatedVisuals))
            return;

        var updatedPack = _stack.Packs[matchIdx];
        if (matchIdx < LoadedPacks.Count)
        {
            LoadedPacks[matchIdx] = BuildPackItem(_loadedPaths[matchIdx], updatedPack);
            RefreshPackOrderMetadata();
        }
        OnPropertyChanged(nameof(ActiveStackBadgeText));

        var resolvedWinner = _stack.ResolveById(updatedEntry.Id, EffectiveMultispeed);
        bool isWinningPack = resolvedWinner is { } rw && ReferenceEquals(rw.Pack, updatedPack);

        bool foundInBrowser = false;
        foreach (var grp in CategoryGroups)
        {
            foreach (var item in grp.Entries)
            {
                if (string.Equals(item.Id, updatedEntry.Id, StringComparison.Ordinal)
                    && (ReferenceEquals(item.Pack, prevPack) || isWinningPack))
                {
                    item.UpdateLive(updatedEntry, updatedPack);
                    foundInBrowser = true;
                    break;
                }
            }
            if (foundInBrowser)
                break;
        }
        if (!foundInBrowser)
        {
            bool matchesFilter = string.IsNullOrWhiteSpace(SearchQuery)
                || updatedEntry.Name.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)
                || updatedEntry.Id.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase);
            if (matchesFilter)
                RebuildCategoryBrowser();
        }

        if (SelectedEntry is { } curSel
            && string.Equals(curSel.Id, updatedEntry.Id, StringComparison.Ordinal)
            && (ReferenceEquals(curSel.Pack, prevPack) || ReferenceEquals(curSel.Pack, updatedPack) || isWinningPack))
        {
            curSel.UpdateLive(updatedEntry, updatedPack);
            RefreshAvailableSpeedVariants();
            RefreshActiveCellAndTiers();
        }
    }

    public async Task HotReloadPackAsync(string path, string? sf2Path = null)
    {
        if (!string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            _sf2OverridePath = sf2Path;
            OnPropertyChanged(nameof(CanAuditionSf2));
            OnPropertyChanged(nameof(CanAuditionAb));
            OnPropertyChanged(nameof(Sf2RefTooltip));
            OnPropertyChanged(nameof(AbTooltip));
        }
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        long seqBefore = ++_packMutationSeq;
        try
        {
            var pack = await Task.Run(() => SidFontArchive.Load(path, profile: ResolveAutoLoadProfileForPath(path, _session.Multispeed), loadAllProfiles: false));
            if (_packMutationSeq != seqBefore)
                return;
            string fullPath = Path.GetFullPath(path);
            int existingIdx = -1;
            for (int i = 0; i < _loadedPaths.Count; i++)
            {
                if (string.Equals(TryGetFullPath(_loadedPaths[i]), fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    existingIdx = i;
                    break;
                }
            }
            if (existingIdx >= 0)
            {
                _loadedPaths[existingIdx] = fullPath;
                var newStack = new SidFontStack();
                for (int i = 0; i < _stack.Packs.Count; i++)
                    newStack.AddPack(i == existingIdx ? pack : _stack.Packs[i]);
                _stack = newStack;
                if (existingIdx < LoadedPacks.Count)
                    LoadedPacks[existingIdx] = BuildPackItem(fullPath, pack);
                RefreshPackOrderMetadata();
                OnPropertyChanged(nameof(ActiveStackBadgeText));
                UpdateStatusForLoadedPack(fullPath, pack);
                RebuildCategoryBrowser();
                StackChanged?.Invoke();
            }
            else
            {
                ApplyLoadedPack(path, pack, append: _loadedPaths.Count > 0);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore transient reload error if file is being replaced
            System.Diagnostics.Debug.WriteLine($"[SidFont] Transient hot-reload error: {ex.Message}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SidFont] Hot-reload failed: {ex.Message}");
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
    }

    public async Task InspectFromForgeAsync(string outputPath, string sf2Path, string entryId, string cellKey)
    {
        if (!string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            _sf2OverridePath = sf2Path;
            OnPropertyChanged(nameof(CanAuditionSf2));
            OnPropertyChanged(nameof(CanAuditionAb));
            OnPropertyChanged(nameof(Sf2RefTooltip));
            OnPropertyChanged(nameof(AbTooltip));
        }

        if (!string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))
        {
            string fullOut = Path.GetFullPath(outputPath);
            if (!IsPackLoaded(fullOut))
                await HotReloadPackAsync(fullOut, sf2Path);
        }

        SelectEntryAndCell(entryId, cellKey);
    }

    public void SelectEntryAndCell(string entryId, string cellKey)
    {
        foreach (var grp in CategoryGroups)
        {
            var match = grp.Entries.FirstOrDefault(e => string.Equals(e.Id, entryId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                SelectedEntry = match;
                break;
            }
        }

        if (SidFontCellKey.TryParse(cellKey, out string reg, out string dur, out string vel, out string art))
        {
            int ri = Array.FindIndex(RegisterOptions, x => string.Equals(x, reg, StringComparison.OrdinalIgnoreCase));
            int di = Array.FindIndex(DurationOptions, x => string.Equals(x, dur, StringComparison.OrdinalIgnoreCase));
            int vi = Array.FindIndex(VelocityOptions, x => string.Equals(x, vel, StringComparison.OrdinalIgnoreCase));
            int ai = Array.FindIndex(ArticulationOptions, x => string.Equals(x, art, StringComparison.OrdinalIgnoreCase));
            SelectSamplerQuad(ri >= 0 ? ri : SelectedRegisterIndex, vi >= 0 ? vi : SelectedVelocityIndex, di >= 0 ? di : SelectedDurationIndex, ai >= 0 ? ai : SelectedArticulationIndex, audition: false);
        }
    }

    public void Dispose()
    {
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        ClearShowcaseHighlight();
        _audition.Dispose();
        _stack = new SidFontStack();
        LoadedPacks.Clear();
        _loadedPaths.Clear();
        CategoryGroups.Clear();
        AvailableSpeedVariants.Clear();
        SelectedEntry = null;
        ActiveTier = null;
        ReferenceVisual = null;
        LiveSidVisual = null;
        HasPacks = false;
    }
}
