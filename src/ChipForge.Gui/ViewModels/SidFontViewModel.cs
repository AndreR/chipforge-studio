using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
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

public sealed partial class SidFontSpeedOption(
    int multispeed,
    string label,
    bool isSelected,
    string tooltip) : ObservableObject
{
    public int Multispeed { get; } = multispeed;
    public string Label { get; } = label;
    public bool IsSelected { get; } = isSelected;
    public string Tooltip { get; } = tooltip;

    [ObservableProperty] private bool _isPlaying;
}

public sealed record SidFontPackItem(
    string Path,
    string Name,
    string Version,
    string Chip,
    int Multispeed,
    int EntryCount,
    string Summary,
    string MetaLine = "",
    string Tooltip = "",
    string OrderBadge = "#1",
    bool CanMoveUp = false,
    bool CanMoveDown = false);

public sealed partial class SidFontCategoryGroup : ObservableObject
{
    private readonly Action<string, bool>? _onExpandedChanged;

    public SidFontCategoryGroup(
        string category,
        int count,
        IReadOnlyList<SidFontEntryItem> entries,
        bool isExpanded = true,
        Action<string, bool>? onExpandedChanged = null)
    {
        Category = category;
        Count = count;
        Entries = entries;
        _isExpanded = isExpanded;
        _onExpandedChanged = onExpandedChanged;
    }

    public string Category { get; }
    public int Count { get; }
    public IReadOnlyList<SidFontEntryItem> Entries { get; }

    [ObservableProperty] private bool _isExpanded;

    partial void OnIsExpandedChanged(bool value) => _onExpandedChanged?.Invoke(Category, value);
}

public sealed partial class SidFontEntryItem(
    string id,
    string name,
    string category,
    string packName,
    string badgeText,
    bool userLocked,
    int cellCount,
    SidFontEntry entry,
    SidFontFile pack) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Category { get; } = category;
    public string PackName { get; } = packName;
    public string BadgeText { get; } = badgeText;
    public bool UserLocked { get; } = userLocked;
    [ObservableProperty] private int _cellCount = cellCount;
    public SidFontEntry Entry { get; private set; } = entry;
    public SidFontFile Pack { get; private set; } = pack;

    public void UpdateLive(SidFontEntry entry, SidFontFile pack)
    {
        Entry = entry;
        Pack = pack;
        CellCount = entry.Cells.Count;
    }

    [ObservableProperty] private bool _isSelected;
}

/// <summary>One row in the 10-tier Variant Comparison Table (updated in-place to avoid visual tree teardown/jumps).</summary>
public sealed partial class SidFontTierCardItem : ObservableObject
{
    public SidFontTierCardItem(string kind, string displayName, string specSummary, int voiceCount, int chipCount, bool hasFilterSpec)
    {
        Kind = kind;
        DisplayName = displayName;
        SpecSummary = specSummary;
        VoiceCount = voiceCount;
        ChipCount = chipCount;
        HasFilterSpec = hasFilterSpec;
        VoicesText = $"{voiceCount}V/{chipCount}S";
    }

    public string Kind { get; }
    public string DisplayName { get; }
    public string SpecSummary { get; }
    public int VoiceCount { get; }
    public int ChipCount { get; }
    public bool HasFilterSpec { get; }
    public bool IsStereo => ChipCount >= 2;
    public string VoicesText { get; }

    [ObservableProperty] private bool _isStored;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _usesFilter;
    [ObservableProperty] private string _fallbackLabel = "";
    [ObservableProperty] private string _lossText = "—";
    [ObservableProperty] private string _shortLossText = "—";
    [ObservableProperty] private string _tableLossText = "—";
    [ObservableProperty] private string _sizeText = "—";
    [ObservableProperty] private string _tableDeltaText = "—";
    [ObservableProperty] private string _deltaLossText = "";
    [ObservableProperty] private IBrush _deltaLossBrush = Brushes.Gray;
    [ObservableProperty] private string _costText = "";
    [ObservableProperty] private string _layerSummary = "";
    [ObservableProperty] private string _flagModText = "";
    [ObservableProperty] private bool _hasFlagMod;
    [ObservableProperty] private string _rowTooltip = "";
    [ObservableProperty] private IBrush _accentBrush = Brushes.Gray;
    [ObservableProperty] private IBrush _borderBrush = Brushes.Transparent;
    [ObservableProperty] private SidFontTier? _effectiveTier;
    [ObservableProperty] private string _originBadge = "";
    [ObservableProperty] private bool _hasOriginBadge;
}

public sealed record SidFontLayerInspectorItem(
    int Index,
    string Title,
    string AdsrText,
    string PulseText,
    string FilterText,
    string DetuneVolText,
    string WavetableText,
    SidFontLayer Layer,
    bool HasActiveFilter = false,
    bool HasWavetableSteps = false,
    string SecondaryVoiceTitle = "",
    string SecondaryVoiceDetail = "")
{
    public bool HasSecondaryVoice => !string.IsNullOrWhiteSpace(SecondaryVoiceTitle);
    public IBrush FilterBrush => HasActiveFilter ? VfdCyanBrushCached : MutedValueBrushCached;
    public IBrush WaveformBrush => HasWavetableSteps ? VfdCyanBrushCached : MutedValueBrushCached;

    private static IBrush VfdCyanBrushCached =>
        Avalonia.Application.Current is { } app
        && Avalonia.Controls.ResourceNodeExtensions.TryFindResource(app, "VfdCyanTextBrush", out var res)
        && res is IBrush b
            ? b
            : Brushes.Cyan;

    private static IBrush MutedValueBrushCached =>
        Avalonia.Application.Current is { } app
        && Avalonia.Controls.ResourceNodeExtensions.TryFindResource(app, "TextMutedBrush", out var res)
        && res is IBrush b
            ? b
            : Brushes.Gray;
}

public sealed partial class SidFontQuadCell(int registerIndex, int velocityIndex, int durationIndex, int articulationIndex) : ObservableObject
{
    public int RegisterIndex { get; } = registerIndex;
    public int VelocityIndex { get; } = velocityIndex;
    public int DurationIndex { get; } = durationIndex;
    public int ArticulationIndex { get; } = articulationIndex;
    public string CellKey { get; set; } = "";
    public string? AliasTargetKey { get; set; }

    [ObservableProperty] private bool _isExact;
    [ObservableProperty] private bool _isAlias;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isPlayingCell;
    [ObservableProperty] private bool _isAliasTargetHighlighted;
    [ObservableProperty] private bool _isAliasSourceHighlighted;
    [ObservableProperty] private string _mainText = "·";
    [ObservableProperty] private string _tooltip = "";
    [ObservableProperty] private IBrush _accentBrush = Brushes.Gray;
    [ObservableProperty] private IBrush _textBrush = Brushes.Gray;
    [ObservableProperty] private IBrush _borderBrush = Brushes.Transparent;
    [ObservableProperty] private IBrush? _heatmapBackground;
    [ObservableProperty] private double _contentOpacity = 0.45;
}

public sealed record SidFontMatrixCell(
    int RegisterIndex,
    int VelocityIndex,
    IReadOnlyList<SidFontQuadCell> Quads);

public sealed record ComboGmOption(
    int Program,
    string Name,
    string Family,
    int FamilyIndex)
{
    public string Code => $"{Program:D3}";
    public string DisplayLabel => $"{Program:D3} · {Name}";
}

public sealed partial class ComboLayerVm : ObservableObject
{
    private static readonly string[] GmShortFamilies =
    [
        "Piano", "Chromatic", "Organ", "Guitar", "Bass", "Strings", "Ensemble", "Brass",
        "Reed", "Pipe", "Synth Lead", "Synth Pad", "Synth FX", "Ethnic", "Percussive", "SFX",
    ];

    public static IReadOnlyList<string> FamilyOptions =>
    [
        Loc.Instance["SidFontComboAllFamilies"],
        "Piano (0–7)",
        "Chromatic (8–15)",
        "Organ (16–23)",
        "Guitar (24–31)",
        "Bass (32–39)",
        "Strings (40–47)",
        "Ensemble (48–55)",
        "Brass (56–63)",
        "Reed (64–71)",
        "Pipe (72–79)",
        "Synth Lead (80–87)",
        "Synth Pad (88–95)",
        "Synth FX (96–103)",
        "Ethnic (104–111)",
        "Percussive (112–119)",
        "SFX (120–127)",
    ];

    public static IReadOnlyList<ComboGmOption> AllProgramOptions { get; } =
        Enumerable.Range(0, 128)
            .Select(p => new ComboGmOption(
                p,
                SidFontGmCatalog.GetMelodicName(p),
                GmShortFamilies[Math.Clamp(p / 8, 0, 15)],
                (p / 8) + 1))
            .ToList();

    private int _program;
    [ObservableProperty] private int _bank;
    [ObservableProperty] private float _gain = 1.0f;
    [ObservableProperty] private int _transpose;
    [ObservableProperty] private string _pickerSearch = "";
    [ObservableProperty] private int _selectedFamilyIndex;

    public ObservableCollection<ComboGmOption> FilteredPrograms { get; } = new(AllProgramOptions);

    public int Program
    {
        get => _program;
        set
        {
            if (value < 0) return;
            int clamped = Math.Clamp(value, 0, 127);
            if (SetProperty(ref _program, clamped))
            {
                OnPropertyChanged(nameof(ProgramLabel));
                OnPropertyChanged(nameof(ProgramFamily));
            }
        }
    }

    public string BankText
    {
        get => Bank.ToString(System.Globalization.CultureInfo.InvariantCulture);
        set
        {
            if (int.TryParse(value?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v))
                Bank = Math.Clamp(v, 0, 128);
            OnPropertyChanged(nameof(BankText));
        }
    }

    public string GainText
    {
        get => Gain.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        set
        {
            string norm = (value ?? "").Trim().Replace(',', '.');
            if (float.TryParse(norm, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float v))
                Gain = Math.Clamp((float)Math.Round(v, 2), 0.1f, 2.0f);
            OnPropertyChanged(nameof(GainText));
        }
    }

    public string TransposeText
    {
        get => Transpose > 0 ? $"+{Transpose}" : Transpose.ToString(System.Globalization.CultureInfo.InvariantCulture);
        set
        {
            string norm = (value ?? "").Trim().TrimStart('+');
            if (int.TryParse(norm, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v))
                Transpose = Math.Clamp(v, -24, 24);
            OnPropertyChanged(nameof(TransposeText));
        }
    }

    public string ProgramLabel => $"{Program:D3} · {SidFontGmCatalog.GetMelodicName(Program)}";
    public string ProgramFamily => GmShortFamilies[Math.Clamp(Program / 8, 0, 15)];

    public void SelectProgram(int program) => Program = program;
    public void StepBank(int delta) => Bank = Math.Clamp(Bank + delta, 0, 128);
    public void StepGain(float delta) => Gain = Math.Clamp((float)Math.Round(Gain + delta, 2), 0.1f, 2.0f);
    public void StepTranspose(int delta) => Transpose = Math.Clamp(Transpose + delta, -24, 24);

    partial void OnPickerSearchChanged(string value) => RebuildFilteredPrograms();
    partial void OnSelectedFamilyIndexChanged(int value) => RebuildFilteredPrograms();

    private void RebuildFilteredPrograms()
    {
        string q = (PickerSearch ?? "").Trim();
        int fam = SelectedFamilyIndex;
        FilteredPrograms.Clear();
        foreach (var opt in AllProgramOptions)
        {
            if (fam > 0 && opt.FamilyIndex != fam)
                continue;
            if (!string.IsNullOrEmpty(q)
                && !opt.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !opt.Family.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !opt.Code.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;
            FilteredPrograms.Add(opt);
        }
    }

    partial void OnBankChanged(int value)
    {
        int clamped = Math.Max(0, value);
        if (clamped != value)
        {
            Bank = clamped;
            return;
        }
        OnPropertyChanged(nameof(BankText));
    }

    partial void OnGainChanged(float value)
    {
        float clamped = Math.Clamp(value, 0.1f, 2.0f);
        if (Math.Abs(clamped - value) > 0.0001f)
        {
            Gain = clamped;
            return;
        }
        OnPropertyChanged(nameof(GainText));
    }

    partial void OnTransposeChanged(int value)
    {
        int clamped = Math.Clamp(value, -24, 24);
        if (clamped != value)
        {
            Transpose = clamped;
            return;
        }
        OnPropertyChanged(nameof(TransposeText));
    }

    public SidFontComboLayer ToModel() => new()
    {
        Bank = Math.Max(0, Bank),
        Program = Math.Clamp(Program, 0, 127),
        Gain = Math.Clamp(Gain, 0.1f, 2.0f),
        Transpose = Math.Clamp(Transpose, -24, 24),
    };
}

/// <summary>ViewModel for the interactive .sidfont Visualizer &amp; Tester workspace.</summary>
public sealed partial class SidFontViewModel : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;
    private static IBrush ResolveThemeBrush(string key, string fallbackHex)
        => Avalonia.Application.Current is { } app
           && Avalonia.Controls.ResourceNodeExtensions.TryFindResource(app, key, out var res)
           && res is IBrush b
            ? b
            : new SolidColorBrush(Color.Parse(fallbackHex));

    private static IBrush LossVeryClose => new SolidColorBrush(Color.Parse(IsLightTheme ? "#059669" : "#10B981"));
    private static IBrush LossGood => new SolidColorBrush(Color.Parse(IsLightTheme ? "#65A30D" : "#84CC16"));
    private static IBrush LossAmber => new SolidColorBrush(Color.Parse(IsLightTheme ? "#CA8A04" : "#FACC15"));
    private static IBrush LossRed => ResolveThemeBrush("ErrorBrush", "#D63A3F");
    private static IBrush MutedBorder => ResolveThemeBrush("LineStrongBrush", "#BFC6D2");
    private static IBrush SelectedBorder => ResolveThemeBrush("AccentBrush", "#D97706");
    private static IBrush PrunedBrush => ResolveThemeBrush("TextMutedBrush", "#7B8494");

    private static bool IsLightTheme =>
        Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;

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
    private CancellationTokenSource? _speedCompareCts;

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
    [ObservableProperty] private string _showcaseStatusText = "";

    private sealed record ShowcaseSpan(float StartSec, float EndSec, int RegIdx, int VelIdx, int DurIdx, int ArtIdx, string Label);
    private readonly Stopwatch _showcaseClock = new();
    private DispatcherTimer? _showcaseTimer;
    private List<ShowcaseSpan> _showcaseSpans = [];
    private readonly List<(float StartSec, float EndSec, int Multispeed)> _speedCompareSpans = [];
    private float _showcaseTotalSec;

    public bool IsShowcasePlaying => !string.IsNullOrEmpty(ShowcaseStatusText);
    partial void OnShowcaseStatusTextChanged(string value) => OnPropertyChanged(nameof(IsShowcasePlaying));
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

    private void PlayAudition(float[] interleavedStereo)
    {
        if (interleavedStereo.Length < 2) return;
        int mode = _session.ViceStereoModeIndex;
        if (mode == 0)
        {
            var monoOut = new float[interleavedStereo.Length];
            for (int i = 0; i + 1 < interleavedStereo.Length; i += 2)
            {
                float m = 0.5f * (interleavedStereo[i] + interleavedStereo[i + 1]);
                monoOut[i] = m;
                monoOut[i + 1] = m;
            }
            PreviewAudioService.LoadStereoPcmAndPlay(monoOut, SidFontAuditionService.SampleRate, mode);
            return;
        }
        if (mode == 2)
        {
            var cross = new float[interleavedStereo.Length];
            for (int i = 0; i + 1 < interleavedStereo.Length; i += 2)
            {
                float l = interleavedStereo[i];
                float r = interleavedStereo[i + 1];
                cross[i] = Math.Clamp(0.85f * l + 0.25f * r, -1f, 1f);
                cross[i + 1] = Math.Clamp(0.85f * r + 0.25f * l, -1f, 1f);
            }
            PreviewAudioService.LoadStereoPcmAndPlay(cross, SidFontAuditionService.SampleRate, mode);
            return;
        }
        PreviewAudioService.LoadStereoPcmAndPlay(interleavedStereo, SidFontAuditionService.SampleRate, mode);
    }

    public void AuditionSingleNote()
    {
        if (ActiveTier is not { } tier) return;
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        float vel = ResolveAuditVelocity();
        int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;
        SidFontRenderer.RenderAndPlayMultiTierStereoSequence(
            [tier],
            [new SidSequenceNoteInput(0f, gate, pitch, vel, Channel: 0)],
            totalSec: MathF.Max(0.35f, gate + 0.65f),
            multispeed: ms,
            sampleRate: (int)SidFontAuditionService.SampleRate,
            aaDecimation: true,
            viceStereoMode: _session.ViceStereoModeIndex,
            centerChipIndex: _session.NumSids >= 3 ? 2 : 0);
    }

    public void AuditionSf2Reference()
    {
        var sf2 = ResolveSf2Path();
        if (SelectedEntry is not { } item || string.IsNullOrWhiteSpace(sf2)) return;
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        int midiVel = ResolveAuditMidiVelocity();
        float[] mono;
        if (item.Entry.ComboLayers is { Count: >= 2 } comboLayers)
        {
            mono = SidFontRenderer.RenderSf2ComboReferenceMono(
                sf2,
                comboLayers,
                pitch,
                gate,
                MathF.Max(0.35f, gate + 0.55f),
                SidFontAuditionService.SampleRate,
                (byte)Math.Clamp(midiVel, 1, 127));
        }
        else
        {
            bool isPerc = item.Entry.GmPercNote is not null;
            int progOrPerc = item.Entry.GmPercNote ?? item.Entry.GmProgram ?? 0;
            bool isLegato = ResolveAuditIsLegato();
            mono = SidFontRenderer.RenderSf2ReferenceMono(sf2, progOrPerc, isPerc, pitch, gate, midiVelocity: midiVel, legato: isLegato);
        }
        if (mono.Length > 0)
            PlayAudition(SidFontRenderer.MonoToStereo(mono));
    }

    public void AuditionAbCompare()
    {
        if (ActiveTier is not { } tier || SelectedEntry is not { } item) return;
        var sf2 = ResolveSf2Path();
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        float vel = ResolveAuditVelocity();
        int midiVel = ResolveAuditMidiVelocity();
        bool isLegato = ResolveAuditIsLegato();
        int ms = item.Pack.GetActiveMultispeed();

        var sidStereo = SidFontAuditionService.RenderStereoNote(tier, pitch, gate, vel, ms);
        if (string.IsNullOrWhiteSpace(sf2))
        {
            PlayAudition(sidStereo);
            return;
        }
        float[] sf2Mono;
        if (item.Entry.ComboLayers is { Count: >= 2 } comboLayers)
        {
            sf2Mono = SidFontRenderer.RenderSf2ComboReferenceMono(
                sf2,
                comboLayers,
                pitch,
                gate,
                MathF.Max(0.35f, gate + 0.55f),
                SidFontAuditionService.SampleRate,
                (byte)Math.Clamp(midiVel, 1, 127));
        }
        else
        {
            bool isPerc = item.Entry.GmPercNote is not null;
            int progOrPerc = item.Entry.GmPercNote ?? item.Entry.GmProgram ?? 0;
            sf2Mono = SidFontRenderer.RenderSf2ReferenceMono(sf2, progOrPerc, isPerc, pitch, gate, midiVelocity: midiVel, legato: isLegato);
        }
        var sf2Stereo = SidFontRenderer.MonoToStereo(sf2Mono);
        var ab = SidFontRenderer.ConcatStereoWithGap(sf2Stereo, sidStereo, gapSec: 0.22f);
        PlayAudition(ab);
    }

    public async Task AuditionSpeedCompare()
    {
        if (SelectedEntry is not { } item) return;

        bool isPerc = IsPercussionEntry(item);
        string reg = isPerc ? "any" : RegisterOptions[Math.Clamp(SelectedRegisterIndex, 0, RegisterOptions.Length - 1)];
        string dur = isPerc ? "short" : DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        string vel = VelocityOptions[Math.Clamp(SelectedVelocityIndex, 0, VelocityOptions.Length - 1)];
        string art = ArticulationOptions[Math.Clamp(SelectedArticulationIndex, 0, ArticulationOptions.Length - 1)];
        int pitch = ResolveAuditPitch();
        float gate = ResolveAuditGateSec();
        float auditVel = ResolveAuditVelocity();
        float totalSec = MathF.Max(0.35f, gate + 0.65f);
        int stereoMode = _session.ViceStereoModeIndex;
        int centerChip = _session.NumSids >= 3 ? 2 : 0;

        ClearShowcaseHighlight();
        var cts = new CancellationTokenSource();
        _speedCompareCts = cts;
        var ct = cts.Token;

        try
        {
            if (EnsureAllDeclaredProfilesLoaded())
                RefreshAvailableSpeedVariants();

            var variants = _stack.GetSpeedVariantsById(item.Id);
            if (variants.Count < 2) return;
            foreach (var (ms, entry, pack) in variants)
            {
                if (ct.IsCancellationRequested) break;
                var res = SidFontStack.ResolveCell(entry, reg, dur, vel, art);
                if (res is null) continue;
                string primaryChip = ResolveChipForMultispeed(pack, ms);
                var tier = ResolveEffectiveTierForCell(res.Value.Cell, primaryChip, SelectedTierKind);
                if (tier is null) continue;

                foreach (var opt in AvailableSpeedVariants)
                    opt.IsPlaying = opt.Multispeed == ms;

                await Task.Run(() => SidFontRenderer.RenderAndPlayMultiTierStereoSequence(
                    [tier],
                    [new SidSequenceNoteInput(0f, gate, pitch, auditVel, Channel: 0)],
                    totalSec: totalSec,
                    multispeed: ms,
                    sampleRate: (int)SidFontAuditionService.SampleRate,
                    aaDecimation: true,
                    viceStereoMode: stereoMode,
                    centerChipIndex: centerChip), ct);

                if (ct.IsCancellationRequested) break;
                await Task.Delay(TimeSpan.FromSeconds(totalSec + 0.14f), ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_speedCompareCts, cts))
            {
                _speedCompareCts = null;
                foreach (var opt in AvailableSpeedVariants)
                    if (opt.IsPlaying)
                        opt.IsPlaying = false;
            }
            cts.Dispose();
        }
    }

    public void AuditionChordOrPattern()
    {
        if (ActiveTier is not { } tier) return;
        int root = ResolveAuditPitch();
        float vel = SelectedVelocityIndex switch { 0 => 0.48f, 2 => 0.98f, _ => 0.78f };
        int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;
        bool isPerc = SelectedEntry?.Entry.GmPercNote is not null;

        bool monoOnly = tier.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
            or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v;
        List<SidSequenceNoteInput> notes = isPerc
            ? [
                new(0.00f, 0.18f, root, vel,        Channel: 0),
                new(0.25f, 0.18f, root, vel * 0.8f, Channel: 0),
                new(0.50f, 0.18f, root, vel,        Channel: 0),
                new(0.75f, 0.22f, root, vel * 0.9f, Channel: 0),
              ]
            : monoOnly
                ? [
                    // Multi-voice-per-chip tier (Same-Chip 2V/3V or Cross-SID 4V/6V): play monophonic on Channel 0
                    new(0.00f, 0.20f, root,     vel,         Channel: 0),
                    new(0.22f, 0.20f, root + 4, vel * 0.90f, Channel: 0),
                    new(0.44f, 0.35f, root + 7, vel * 0.95f, Channel: 0),
                    new(0.86f, 0.85f, root,     vel * 0.85f, Channel: 0),
                  ]
                : [
                    // 3-note arpeggio on channels 0..2 followed by a 3-voice chord re-triggering channels 0..2
                    new(0.00f, 0.35f, root,     vel,         Channel: 0),
                    new(0.22f, 0.35f, root + 4, vel * 0.90f, Channel: 1),
                    new(0.44f, 0.40f, root + 7, vel * 0.95f, Channel: 2),
                    new(0.86f, 0.85f, root,     vel * 0.85f, Channel: 0),
                    new(0.86f, 0.85f, root + 4, vel * 0.80f, Channel: 1),
                    new(0.86f, 0.85f, root + 7, vel * 0.85f, Channel: 2),
                  ];

        float maxEnd = notes.Count > 0 ? notes.Max(n => n.StartSec + n.GateSec + 0.65f) : 0.35f;
        SidFontRenderer.RenderAndPlayMultiTierStereoSequence(
            [tier],
            notes,
            totalSec: MathF.Max(0.35f, maxEnd),
            multispeed: ms,
            sampleRate: (int)SidFontAuditionService.SampleRate,
            aaDecimation: true,
            viceStereoMode: _session.ViceStereoModeIndex,
            centerChipIndex: _session.NumSids >= 3 ? 2 : 0);
    }

    public async Task AuditionTestMelody()
    {
        if (ActiveTier is not { } tier) return;
        try
        {
        int root = ResolveAuditPitch();
        float vel = ResolveAuditVelocity();
        bool isLegato = ResolveAuditIsLegato();
        string durBand = ActiveCell?.Duration ?? DurationOptions[Math.Clamp(SelectedDurationIndex, 0, DurationOptions.Length - 1)];
        int ms = SelectedEntry?.Pack.GetActiveMultispeed() ?? 1;
        bool isPerc = SelectedEntry?.Entry.GmPercNote is not null;

        // Keep bass (root - 12) and high melody (root + 12) in a clean SID pitch range while respecting low/mid/high
        if (!isPerc)
            root = Math.Clamp(root, 48, 79);

        List<SidSequenceNoteInput> notes;
        if (isPerc)
        {
            float stepScale = durBand switch { "short" => 0.78f, "sustained" => 1.35f, _ => 1.0f };
            float g1 = 0.16f * stepScale;
            float s1 = 0.34f * stepScale;
            float t2 = s1 * 4f + 0.14f;
            float t3 = t2 + 1.15f * stepScale;
            notes =
            [
                // 1V: steady pulse (monophonic channel 0 — each hit cuts off the previous tail)
                new(0.00f,          g1, root, vel,         Channel: 0),
                new(s1,             g1, root, vel * 0.85f, Channel: 0),
                new(s1 * 2f,        g1, root, vel,         Channel: 0),
                new(s1 * 3f,        g1, root, vel * 0.85f, Channel: 0),
                // 2V: syncopated double hits
                new(t2,                     0.14f * stepScale, root, vel,         Channel: 0),
                new(t2 + 0.18f * stepScale, 0.12f * stepScale, root, vel * 0.72f, Channel: 0),
                new(t2 + 0.52f * stepScale, 0.14f * stepScale, root, vel,         Channel: 0),
                new(t2 + 0.70f * stepScale, 0.12f * stepScale, root, vel * 0.78f, Channel: 0),
                // 3V: dense roll + accent
                new(t3,                     0.10f * stepScale, root, vel * 0.70f, Channel: 0),
                new(t3 + 0.13f * stepScale, 0.10f * stepScale, root, vel * 0.82f, Channel: 0),
                new(t3 + 0.26f * stepScale, 0.10f * stepScale, root, vel * 0.92f, Channel: 0),
                new(t3 + 0.40f * stepScale, 0.24f * stepScale, root, vel,         Channel: 0),
            ];
        }
        else
        {
            // Adapt phrasing tempo & note durations directly to real tuned short (0.18s) / long (1.00s) / sustained (2.40s) + retrigger / legato
            (float step1, float step2, float step3, float finalGate, float partGap) = durBand switch
            {
                "short"     => (0.22f, 0.24f, 0.28f, 0.36f, 0.16f),
                "sustained" => (1.35f, 1.80f, 2.20f, 2.60f, 0.40f),
                _           => (0.65f, 0.85f, 1.00f, 1.35f, 0.28f),
            };
            // Legato overlaps slightly on the same channel (bound phrasing); retrigger leaves a crisp gate-off breath
            float duty = isLegato ? 1.03f : 0.82f;
            float g1 = step1 * duty;
            float g2 = step2 * duty;
            float g3 = step3 * duty;

            float p1End = step1 * 3f + step1 * 1.25f;
            float p2Start = p1End + partGap;
            float p2End = p2Start + step2 * 3f + step2 * 1.20f;
            float p3Start = p2End + partGap;

            bool monoOnly = tier.Kind is SidFontTierKinds.SameChip2v or SidFontTierKinds.SameChip3v
                or SidFontTierKinds.CrossSid4v or SidFontTierKinds.CrossSid6v;
            notes = monoOnly
                ? [
                    // Part 1: 1-voice solo phrase on Channel 0
                    new(0.00f,       g1,            root,     vel,         Channel: 0),
                    new(step1,       g1,            root + 2, vel * 0.92f, Channel: 0),
                    new(step1 * 2f,  g1,            root + 4, vel * 0.95f, Channel: 0),
                    new(step1 * 3f,  step1 * 1.25f, root + 7, vel,         Channel: 0),

                    // Part 2: Suppress harmony Channel 1 (multi-voice-per-chip tier is monophonic per chip)
                    new(p2Start,              g2,            root + 7, vel,         Channel: 0),
                    new(p2Start + step2,      g2,            root + 5, vel * 0.95f, Channel: 0),
                    new(p2Start + step2 * 2f, g2,            root + 4, vel * 0.95f, Channel: 0),
                    new(p2Start + step2 * 3f, step2 * 1.20f, root + 2, vel * 0.92f, Channel: 0),

                    // Part 3: Suppress lower chord voices; keep lead melody on Channel 0
                    new(p3Start,              g3,        root + 7,  vel * 0.95f, Channel: 0),
                    new(p3Start + step3,      g3,        root + 9,  vel * 0.95f, Channel: 0),
                    new(p3Start + step3 * 2f, g3,        root + 7,  vel * 0.96f, Channel: 0),
                    new(p3Start + step3 * 3f, finalGate, root + 12, vel,         Channel: 0),
                  ]
                : [
                    // Part 1: 1-voice solo phrase on Channel 0 (true monophonic cutoff / hard-restart)
                    new(0.00f,       g1,            root,     vel,         Channel: 0),
                    new(step1,       g1,            root + 2, vel * 0.92f, Channel: 0),
                    new(step1 * 2f,  g1,            root + 4, vel * 0.95f, Channel: 0),
                    new(step1 * 3f,  step1 * 1.25f, root + 7, vel,         Channel: 0),

                    // Part 2: 2-voice harmony on Channels 0 & 1
                    new(p2Start,              g2,            root + 7, vel,         Channel: 0), new(p2Start,              g2,            root + 4, vel * 0.82f, Channel: 1),
                    new(p2Start + step2,      g2,            root + 5, vel * 0.95f, Channel: 0), new(p2Start + step2,      g2,            root + 2, vel * 0.80f, Channel: 1),
                    new(p2Start + step2 * 2f, g2,            root + 4, vel * 0.95f, Channel: 0), new(p2Start + step2 * 2f, g2,            root,     vel * 0.82f, Channel: 1),
                    new(p2Start + step2 * 3f, step2 * 1.20f, root + 2, vel * 0.92f, Channel: 0), new(p2Start + step2 * 3f, step2 * 1.20f, root - 3, vel * 0.78f, Channel: 1),

                    // Part 3: 3-voice polyphonic cadence I -> IV -> V -> I on Channels 0, 1, 2
                    new(p3Start,              g3,        root - 12, vel * 0.82f, Channel: 0), new(p3Start,              g3,        root + 4,  vel * 0.80f, Channel: 1), new(p3Start,              g3,        root + 7,  vel * 0.95f, Channel: 2),
                    new(p3Start + step3,      g3,        root - 7,  vel * 0.82f, Channel: 0), new(p3Start + step3,      g3,        root + 5,  vel * 0.80f, Channel: 1), new(p3Start + step3,      g3,        root + 9,  vel * 0.95f, Channel: 2),
                    new(p3Start + step3 * 2f, g3,        root - 5,  vel * 0.84f, Channel: 0), new(p3Start + step3 * 2f, g3,        root + 2,  vel * 0.80f, Channel: 1), new(p3Start + step3 * 2f, g3,        root + 7,  vel * 0.96f, Channel: 2),
                    new(p3Start + step3 * 3f, finalGate, root - 12, vel * 0.85f, Channel: 0), new(p3Start + step3 * 3f, finalGate, root + 4,  vel * 0.82f, Channel: 1), new(p3Start + step3 * 3f, finalGate, root + 12, vel,         Channel: 2),
                  ];
        }

        if (notes.Count > 0 && ReferenceEquals(ActiveTier, tier))
        {
            float maxEnd = notes.Max(n => n.StartSec + n.GateSec + 0.65f);
            int mode = _session.ViceStereoModeIndex;
            int centerChip = _session.NumSids >= 3 ? 2 : 0;
            await Task.Run(() => SidFontRenderer.RenderAndPlayMultiTierStereoSequence(
                [tier],
                notes,
                totalSec: MathF.Max(0.35f, maxEnd),
                multispeed: ms,
                sampleRate: (int)SidFontAuditionService.SampleRate,
                aaDecimation: true,
                viceStereoMode: mode,
                centerChipIndex: centerChip));
        }
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
    }

    /// <summary>
    /// Plays a full-range musical showcase piece that dynamically switches between resolved cells
    /// (Low/Mid/High × Short/Long/Sustained × Soft/Mid/Hard × Retrigger/Legato) using
    /// <see cref="SidFontAuditionService.RenderMultiTierStereoSequence"/> and highlights the active
    /// cell(s) live in the Sampler-Map.
    /// </summary>
    public async Task AuditionFullMatrixShowcase()
    {
        if (SelectedEntry is not { } item || ActiveTier is not { } fallbackTier) return;
        try
        {
        ClearShowcaseHighlight();

        string preferredKind = SelectedTierKind;
        int ms = item.Pack.GetActiveMultispeed();
        bool isPerc = item.Entry.GmPercNote is not null;
        int percNote = item.Entry.GmPercNote ?? 36;

        var tiers = new List<SidFontTier>();
        var tierMap = new Dictionary<SidFontTier, int>();
        int RegisterTier(string reg, string dur, string vel, string art)
        {
            var cell = FindBestMatchingCell(item.Entry.Cells, reg, dur, vel, art);
            SidFontTier resolved = cell?.Tiers.FirstOrDefault(t => string.Equals(t.Kind, preferredKind, StringComparison.OrdinalIgnoreCase))
                                   ?? cell?.Tiers.OrderBy(t => t.Loss).FirstOrDefault()
                                   ?? fallbackTier;
            if (!tierMap.TryGetValue(resolved, out int idx))
            {
                idx = tiers.Count;
                tiers.Add(resolved);
                tierMap[resolved] = idx;
            }
            return idx;
        }

        var notes = new List<SidSequenceNoteInput>();
        var spans = new List<ShowcaseSpan>();
        float t = 0f;

        if (isPerc)
        {
            int tiShortSoft = RegisterTier("mid", "short", "soft", "retrigger");
            int tiShortMid  = RegisterTier("mid", "short", "mid",  "retrigger");
            int tiShortHard = RegisterTier("mid", "short", "hard", "retrigger");
            int tiLongMid   = RegisterTier("mid", "long",  "mid",  "retrigger");
            int tiLongHard  = RegisterTier("mid", "long",  "hard", "retrigger");

            spans.Add(new(t, t + 0.92f, 1, 0, 0, 0, Loc.Instance["SidFontShowPerc1"]));
            for (int k = 0; k < 4; k++)
                notes.Add(new(t + k * 0.22f, 0.16f, percNote, 0.45f, Channel: 0, TierIndex: tiShortSoft));
            t += 1.02f;

            spans.Add(new(t, t + 0.92f, 1, 1, 0, 0, Loc.Instance["SidFontShowPerc2"]));
            for (int k = 0; k < 4; k++)
                notes.Add(new(t + k * 0.22f, 0.18f, percNote, 0.78f, Channel: 0, TierIndex: tiShortMid));
            t += 1.02f;

            spans.Add(new(t, t + 0.92f, 1, 2, 0, 0, Loc.Instance["SidFontShowPerc3"]));
            for (int k = 0; k < 4; k++)
                notes.Add(new(t + k * 0.22f, 0.18f, percNote, 1.00f, Channel: 0, TierIndex: tiShortHard));
            t += 1.05f;

            spans.Add(new(t, t + 1.80f, 1, 1, 1, 0, Loc.Instance["SidFontShowPerc4"]));
            notes.Add(new(t + 0.00f, 0.85f, percNote, 0.78f, Channel: 0, TierIndex: tiLongMid));
            notes.Add(new(t + 0.92f, 0.85f, percNote, 0.82f, Channel: 0, TierIndex: tiLongMid));
            t += 1.90f;

            spans.Add(new(t, t + 2.10f, 1, 2, 1, 0, Loc.Instance["SidFontShowPerc5"]));
            notes.Add(new(t + 0.00f, 0.90f, percNote, 0.95f, Channel: 0, TierIndex: tiLongHard));
            notes.Add(new(t + 0.96f, 1.10f, percNote, 1.00f, Channel: 0, TierIndex: tiLongHard));
            t += 2.25f;
        }
        else
        {
            // Cohesive Baroque Canon in C (Pachelbel-inspired I–V–vi–iii–IV–I–IV–V–I)
            // naturally stepping through Low/Mid/High × Short/Long/Sustained × Soft/Mid/Hard × Retrigger/Legato.
            int tiLowLongSoft    = RegisterTier("low",  "long",      "soft", "retrigger");
            int tiLowLongMid     = RegisterTier("low",  "long",      "mid",  "retrigger");
            int tiLowLongHard    = RegisterTier("low",  "long",      "hard", "retrigger");
            int tiLowShortMid    = RegisterTier("low",  "short",     "mid",  "retrigger");
            int tiMidShortMid    = RegisterTier("mid",  "short",     "mid",  "retrigger");
            int tiHighShortHard  = RegisterTier("high", "short",     "hard", "retrigger");
            int tiMidLongSoftLeg = RegisterTier("mid",  "long",      "soft", "legato");
            int tiMidLongHard    = RegisterTier("mid",  "long",      "hard", "retrigger");
            int tiHighLongMidLeg = RegisterTier("high", "long",      "mid",  "legato");
            int tiLowSustSoft    = RegisterTier("low",  "sustained", "soft", "retrigger");
            int tiMidSustSoft    = RegisterTier("mid",  "sustained", "soft", "retrigger");
            int tiHighSustSoft   = RegisterTier("high", "sustained", "soft", "retrigger");
            int tiLowSustHard    = RegisterTier("low",  "sustained", "hard", "retrigger");
            int tiMidSustHard    = RegisterTier("mid",  "sustained", "hard", "retrigger");
            int tiHighSustHard   = RegisterTier("high", "sustained", "hard", "retrigger");

            // 1/6 Intro: Iconic descending ground bass (C3 → G2 → A2 → E2), Low · Long · Soft (1V)
            const float beatLong = 0.92f;
            spans.Add(new(t, t + beatLong * 4f, 0, 0, 1, 0, Loc.Instance["SidFontShowIntro"]));
            int[] groundBass = [48, 43, 45, 40];
            for (int i = 0; i < 4; i++)
                notes.Add(new(t + i * beatLong, 0.84f, groundBass[i], 0.48f, Channel: 0, TierIndex: tiLowLongSoft));
            t += beatLong * 4f;

            // 2/6 Cantabile Theme: Descending legato melody (E4 → D4 → C4 → B3) over ground bass (2V)
            spans.Add(new(t, t + beatLong * 4f, 0, 1, 1, 0, Loc.Instance["SidFontShowTheme"]));
            spans.Add(new(t, t + beatLong * 4f, 1, 0, 1, 1, Loc.Instance["SidFontShowTheme"]));
            int[] themeMid = [64, 62, 60, 59];
            for (int i = 0; i < 4; i++)
            {
                notes.Add(new(t + i * beatLong, 0.86f, groundBass[i], 0.72f, Channel: 0, TierIndex: tiLowLongMid));
                notes.Add(new(t + i * beatLong, 0.95f, themeMid[i],   0.52f, Channel: 1, TierIndex: tiMidLongSoftLeg));
            }
            t += beatLong * 4f;

            // 3/6 Baroque Staccato Variation: IV – I – IV – V dancing across Low/Mid/High Short cells (3V)
            const float eighth = 0.23f;
            (int Bass, int Mid1, int Mid2, int High1, int High2)[] staccBars =
            [
                (41, 57, 60, 77, 81), // F major
                (48, 64, 67, 79, 76), // C major
                (41, 57, 60, 77, 74), // F major -> D
                (43, 59, 62, 79, 83), // G major
            ];
            float staccLen = staccBars.Length * 4 * eighth;
            spans.Add(new(t, t + staccLen, 0, 1, 0, 0, Loc.Instance["SidFontShowVar"]));
            spans.Add(new(t, t + staccLen, 1, 1, 0, 0, Loc.Instance["SidFontShowVar"]));
            spans.Add(new(t, t + staccLen, 2, 2, 0, 0, Loc.Instance["SidFontShowVar"]));
            foreach (var bar in staccBars)
            {
                notes.Add(new(t + 0 * eighth, 0.19f, bar.Bass,  0.76f, Channel: 0, TierIndex: tiLowShortMid));
                notes.Add(new(t + 1 * eighth, 0.17f, bar.Mid1,  0.76f, Channel: 1, TierIndex: tiMidShortMid));
                notes.Add(new(t + 2 * eighth, 0.19f, bar.Bass,  0.72f, Channel: 0, TierIndex: tiLowShortMid));
                notes.Add(new(t + 2 * eighth, 0.17f, bar.High1, 0.98f, Channel: 2, TierIndex: tiHighShortHard));
                notes.Add(new(t + 3 * eighth, 0.17f, bar.Mid2,  0.78f, Channel: 1, TierIndex: tiMidShortMid));
                notes.Add(new(t + 3 * eighth, 0.17f, bar.High2, 0.96f, Channel: 2, TierIndex: tiHighShortHard));
                t += 4 * eighth;
            }

            // 4/6 Climax: Full 3-voice fortissimo chorale with soaring high legato line (C6 → B5 → A5 → G5)
            const float climaxBeat = 0.94f;
            int[] climaxHigh = [84, 83, 81, 79];
            spans.Add(new(t, t + climaxBeat * 4f, 0, 2, 1, 0, Loc.Instance["SidFontShowClimax"]));
            spans.Add(new(t, t + climaxBeat * 4f, 1, 2, 1, 0, Loc.Instance["SidFontShowClimax"]));
            spans.Add(new(t, t + climaxBeat * 4f, 2, 1, 1, 1, Loc.Instance["SidFontShowClimax"]));
            for (int i = 0; i < 4; i++)
            {
                notes.Add(new(t + i * climaxBeat, 0.88f, groundBass[i], 0.94f, Channel: 0, TierIndex: tiLowLongHard));
                notes.Add(new(t + i * climaxBeat, 0.88f, themeMid[i],   0.88f, Channel: 1, TierIndex: tiMidLongHard));
                notes.Add(new(t + i * climaxBeat, 0.98f, climaxHigh[i], 0.86f, Channel: 2, TierIndex: tiHighLongMidLeg));
            }
            t += climaxBeat * 4f;

            // 5/6 Soft Sustained Subdominant (F major, 2.15s) -> Dominant G major (1.05s)
            const float softSustGate = 2.15f;
            spans.Add(new(t, t + softSustGate, 0, 0, 2, 0, Loc.Instance["SidFontShowCadence"]));
            spans.Add(new(t, t + softSustGate, 1, 0, 2, 0, Loc.Instance["SidFontShowCadence"]));
            spans.Add(new(t, t + softSustGate, 2, 0, 2, 0, Loc.Instance["SidFontShowCadence"]));
            notes.Add(new(t, softSustGate, 41, 0.48f, Channel: 0, TierIndex: tiLowSustSoft));
            notes.Add(new(t, softSustGate, 57, 0.46f, Channel: 1, TierIndex: tiMidSustSoft));
            notes.Add(new(t, softSustGate, 77, 0.50f, Channel: 2, TierIndex: tiHighSustSoft));
            t += softSustGate + 0.08f;

            // Dominant G major leading into final C major
            const float domGate = 1.02f;
            spans.Add(new(t, t + domGate, 0, 2, 1, 0, Loc.Instance["SidFontShowDom"]));
            spans.Add(new(t, t + domGate, 1, 2, 1, 0, Loc.Instance["SidFontShowDom"]));
            spans.Add(new(t, t + domGate, 2, 1, 1, 1, Loc.Instance["SidFontShowDom"]));
            notes.Add(new(t, domGate, 43, 0.90f, Channel: 0, TierIndex: tiLowLongHard));
            notes.Add(new(t, domGate, 62, 0.88f, Channel: 1, TierIndex: tiMidLongHard));
            notes.Add(new(t, domGate, 79, 0.90f, Channel: 2, TierIndex: tiHighLongMidLeg));
            t += domGate + 0.06f;

            // 6/6 Finale: Grand C major sustained chord across all 3 registers (2.50s)
            const float finaleGate = 2.50f;
            spans.Add(new(t, t + finaleGate, 0, 2, 2, 0, Loc.Instance["SidFontShowFinale"]));
            spans.Add(new(t, t + finaleGate, 1, 2, 2, 0, Loc.Instance["SidFontShowFinale"]));
            spans.Add(new(t, t + finaleGate, 2, 2, 2, 0, Loc.Instance["SidFontShowFinale"]));
            notes.Add(new(t, finaleGate, 48, 0.94f, Channel: 0, TierIndex: tiLowSustHard));
            notes.Add(new(t, finaleGate, 64, 0.92f, Channel: 1, TierIndex: tiMidSustHard));
            notes.Add(new(t, finaleGate, 79, 1.00f, Channel: 2, TierIndex: tiHighSustHard));
            t += finaleGate + 0.50f;
        }

        if (notes.Count == 0 || !ReferenceEquals(SelectedEntry, item))
            return;

        float maxEnd = notes.Max(n => n.StartSec + n.GateSec + 0.65f);
        int mode = _session.ViceStereoModeIndex;
        int centerChip = _session.NumSids >= 3 ? 2 : 0;
        await Task.Run(() => SidFontRenderer.RenderAndPlayMultiTierStereoSequence(
            tiers,
            notes,
            totalSec: MathF.Max(0.35f, maxEnd),
            multispeed: ms,
            sampleRate: (int)SidFontAuditionService.SampleRate,
            aaDecimation: true,
            viceStereoMode: mode,
            centerChipIndex: centerChip));
        if (!ReferenceEquals(SelectedEntry, item))
            return;

        _showcaseSpans = spans;
        _showcaseTotalSec = t;
        _showcaseClock.Restart();

        _showcaseTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _showcaseTimer.Tick -= OnShowcaseTick;
        _showcaseTimer.Tick += OnShowcaseTick;
        _showcaseTimer.Start();
        OnShowcaseTick(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusMessage = Loc.Format("SidFontLoadError", ex.Message);
        }
    }

    private void OnShowcaseTick(object? sender, EventArgs e)
    {
        float sec = (float)_showcaseClock.Elapsed.TotalSeconds;
        if (sec >= _showcaseTotalSec)
        {
            ClearShowcaseHighlight();
            return;
        }

        string activeLabel = "";
        foreach (var cell in SamplerMatrixCells)
        {
            foreach (var q in cell.Quads)
            {
                bool hit = false;
                foreach (var sp in _showcaseSpans)
                {
                    if (sec >= sp.StartSec && sec <= sp.EndSec)
                    {
                        if (activeLabel.Length == 0)
                            activeLabel = sp.Label;
                        if (q.RegisterIndex == sp.RegIdx && q.VelocityIndex == sp.VelIdx
                            && q.DurationIndex == sp.DurIdx && q.ArticulationIndex == sp.ArtIdx)
                        {
                            hit = true;
                            break;
                        }
                    }
                }
                if (q.IsPlayingCell != hit)
                    q.IsPlayingCell = hit;
            }
        }
        foreach (var opt in AvailableSpeedVariants)
        {
            bool playing = _speedCompareSpans.Any(s => s.Multispeed == opt.Multispeed && sec >= s.StartSec && sec <= s.EndSec);
            if (opt.IsPlaying != playing)
                opt.IsPlaying = playing;
        }

        ShowcaseStatusText = activeLabel;
    }

    private void ClearShowcaseHighlight()
    {
        _speedCompareCts?.Cancel();
        _speedCompareCts = null;
        _showcaseTimer?.Stop();
        _showcaseClock.Reset();
        _showcaseSpans.Clear();
        _speedCompareSpans.Clear();
        ShowcaseStatusText = "";
        foreach (var opt in AvailableSpeedVariants)
            if (opt.IsPlaying)
                opt.IsPlaying = false;
        foreach (var cell in SamplerMatrixCells)
            foreach (var q in cell.Quads)
                if (q.IsPlayingCell)
                    q.IsPlayingCell = false;
    }

    public void QuickSwitchAndAudition(string tierKind)
    {
        SelectTierCard(tierKind);
        AuditionSingleNote();
    }

    public void StopAudition()
    {
        ClearShowcaseHighlight();
        PreviewAudioService.Stop();
        _audition.Stop();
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

    private void EnsureMatrixInitialized(ObservableCollection<SidFontMatrixCell> target)
    {
        if (target.Count == 9) return;
        target.Clear();
        // Outer 3x3: Hard (2) -> Mid (1) -> Soft (0) × Low (0) -> Mid (1) -> High (2)
        // Inner 3x2 per cell: [Short, Long, Sust] × [Retrig, Legato]
        int[] velOrder = [2, 1, 0];
        (int DurIdx, int ArtIdx)[] quadOrder = [(0, 0), (1, 0), (2, 0), (0, 1), (1, 1), (2, 1)];
        foreach (int vi in velOrder)
        {
            for (int ri = 0; ri < RegisterOptions.Length; ri++)
            {
                var quads = new List<SidFontQuadCell>(6);
                foreach (var (di, ai) in quadOrder)
                    quads.Add(new SidFontQuadCell(ri, vi, di, ai));
                target.Add(new SidFontMatrixCell(ri, vi, quads));
            }
        }
    }

    private static string FormatCellKey(SidFontCell c) => $"{c.Register}/{c.Duration}/{c.VelocityBand}/{c.Articulation}";

    private void RebuildSamplerMatrix(SidFontEntry entry, bool isPerc, string? activeSourceKey = null)
    {
        EnsureMatrixInitialized(SamplerMatrixCells);
        var culture = Loc.Instance.CurrentCulture;
        IBrush primaryText = ResolveThemeBrush("TextPrimaryBrush", "#E6E9EF");
        IBrush soloBrush = ResolveThemeBrush("SoloBrush", "#4DA3FF");

        // Update all 54 quadrant ViewModels in-place so Avalonia never destroys clicked buttons or breaks DoubleTapped
        foreach (var outer in SamplerMatrixCells)
        {
            foreach (var q in outer.Quads)
            {
                string reg = RegisterOptions[q.RegisterIndex];
                string vel = VelocityOptions[q.VelocityIndex];
                string dur = DurationOptions[q.DurationIndex];
                string art = ArticulationOptions[q.ArticulationIndex];
                q.CellKey = SidFontCellKey.Format(reg, dur, vel, art);
                q.AliasTargetKey = null;
                q.IsAlias = false;
                q.IsAliasTargetHighlighted = false;
                q.IsAliasSourceHighlighted = false;
                bool isSel = q.RegisterIndex == SelectedRegisterIndex
                          && q.VelocityIndex == SelectedVelocityIndex
                          && q.DurationIndex == SelectedDurationIndex
                          && q.ArticulationIndex == SelectedArticulationIndex;

                var resolved = SidFontStack.ResolveCell(entry, reg, dur, vel, art);

                string quadKeyNa = SidFontCellKey.Format(reg, dur, vel, art);
                if (entry.Aliases is not null && entry.Aliases.TryGetValue(quadKeyNa, out var directAlias) && directAlias.IsSilentProbe)
                {
                    q.IsExact = false;
                    q.IsSelected = isSel;
                    q.AliasTargetKey = null;
                    q.MainText = "n/a";
                    q.Tooltip = $"{reg} / {dur} / {vel} / {art}  ·  {Loc.Instance["SidFontSilentProbeTip"]}";
                    q.AccentBrush = MutedBorder;
                    q.TextBrush = soloBrush;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 0.50;
                }
                else if (resolved is { IsExactMatch: true } hit)
                {
                    float bestLoss = hit.Cell.Tiers.Count > 0 ? hit.Cell.Tiers.Min(t => t.Loss) : 0f;
                    string effortInfo = !string.IsNullOrWhiteSpace(hit.Cell.Effort) ? $" · {hit.Cell.Effort}" : "";
                    string restartInfo = hit.Cell.TotalRestarts > 0 ? $" · {Loc.Format("SidFontRestartsCount", hit.Cell.TotalRestarts)}" : "";
                    q.IsExact = true;
                    q.IsSelected = isSel;
                    q.MainText = string.Format(culture, "{0}T·{1:F2}", hit.Cell.Tiers.Count, bestLoss);
                    q.Tooltip = string.Format(culture, "{0} / {1} / {2} / {3}  ·  {4}  ·  Loss {5:F3}{6}{7} {8}",
                        reg, dur, vel, art, Loc.Format("SidFontTiersCount", hit.Cell.Tiers.Count), bestLoss, effortInfo, restartInfo, Loc.Instance["SidFontDblClickAudition"]);
                    q.AccentBrush = GetLossBrush(bestLoss, isPerc);
                    q.TextBrush = primaryText;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 1.0;
                }
                else if (resolved is { ResolvedAlias: { } alias })
                {
                    IBrush aliasBrush = alias.EvalLoss is { } evLoss ? GetLossBrush(evLoss, isPerc) : soloBrush;
                    string reasonTxt = string.IsNullOrWhiteSpace(alias.Reason) ? "" : $" · {alias.Reason}";
                    string evalTxt = alias.EvalLoss is { } ev ? string.Format(culture, " · Eval {0:F3}", ev) : "";
                    string deltaTxt = alias.DeltaLoss is { } dl ? string.Format(culture, " · Δ {0:+0.000;-0.000;0.000}", dl) : "";
                    string restartTxt = alias.TotalRestarts > 0 ? $" · {Loc.Format("SidFontRestartsCount", alias.TotalRestarts)}" : "";
                    q.IsExact = false;
                    q.IsAlias = true;
                    q.IsSelected = isSel;
                    q.AliasTargetKey = SidFontCellKey.TryParse(alias.Target, out string tR, out string tD, out string tV, out string tA)
                        ? SidFontCellKey.Format(tR, tD, tV, tA)
                        : alias.Target;
                    q.MainText = alias.EvalLoss is { } evShort ? evShort.ToString("F2", culture) : "";
                    q.Tooltip = $"{reg} / {dur} / {vel} / {art}  (AL → {alias.Target}{reasonTxt}{evalTxt}{deltaTxt}{restartTxt})";
                    q.AccentBrush = aliasBrush;
                    q.TextBrush = aliasBrush;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 0.50;
                }
                else
                {
                    var fb = resolved?.Cell;
                    string quadKey = $"{reg}/{dur}/{vel}/{art}";
                    string? fbKey = fb is not null ? FormatCellKey(fb) : null;
                    q.IsExact = false;
                    q.IsSelected = isSel;
                    q.AliasTargetKey = fbKey;
                    if (fbKey is not null
                        && entry.CrossEvalMatrix is { } fbCem
                        && fbCem.TryGetValue(fbKey, out var fbRow)
                        && fbRow.TryGetValue(quadKey, out float fbCrossLoss))
                    {
                        IBrush fbBrush = GetLossBrush(fbCrossLoss, isPerc);
                        q.MainText = string.Format(culture, "· {0:F2}", fbCrossLoss);
                        q.Tooltip = string.Format(culture, "{0} / {1} / {2} / {3}  (Fallback → {4} · Cross-Eval {5:F3})", reg, dur, vel, art, fbKey, fbCrossLoss);
                        q.AccentBrush = fbBrush;
                        q.TextBrush = fbBrush;
                        q.ContentOpacity = 0.55;
                    }
                    else
                    {
                        q.MainText = "·";
                        q.Tooltip = fb is not null
                            ? $"{reg} / {dur} / {vel} / {art}  (Fallback → {fb.Register}/{fb.Duration}/{fb.VelocityBand}/{fb.Articulation})"
                            : $"{reg} / {dur} / {vel} / {art}  {Loc.Instance["SidFontNoCellTag"]}";
                        q.AccentBrush = PrunedBrush;
                        q.TextBrush = PrunedBrush;
                        q.ContentOpacity = 0.45;
                    }
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                }

                if (!string.IsNullOrWhiteSpace(activeSourceKey))
                {
                    string targetKey = $"{reg}/{dur}/{vel}/{art}";
                    if (!string.Equals(targetKey, activeSourceKey, StringComparison.OrdinalIgnoreCase)
                        && entry.CrossEvalMatrix is { } activeCem
                        && activeCem.TryGetValue(activeSourceKey, out var activeRow)
                        && activeRow.TryGetValue(targetKey, out float activeCrossLoss))
                    {
                        q.Tooltip = $"{q.Tooltip}\n{Loc.Format("SidFontCrossEvalHover", activeSourceKey, activeCrossLoss)}";
                    }
                }
            }
        }
    }

    public void SetHoveredMatrixQuad(SidFontQuadCell? hovered)
    {
        string? targetKey = hovered?.AliasTargetKey;
        string? hoveredKey = hovered is not null && string.IsNullOrEmpty(targetKey) ? hovered.CellKey : null;
        foreach (var outer in SamplerMatrixCells)
        {
            foreach (var q in outer.Quads)
            {
                q.IsAliasTargetHighlighted = targetKey is not null
                    && !ReferenceEquals(q, hovered)
                    && string.Equals(q.CellKey, targetKey, StringComparison.OrdinalIgnoreCase);
                q.IsAliasSourceHighlighted = hoveredKey is not null
                    && !ReferenceEquals(q, hovered)
                    && q.AliasTargetKey is not null
                    && string.Equals(q.AliasTargetKey, hoveredKey, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static Dictionary<string, float>? ResolveCrossEvalRow(SidFontEntry entry, string? cellKey, SidFontTier? tier)
    {
        if (tier?.CrossEvalMatrix is { Count: > 0 } tierRow)
            return tierRow;
        if (!string.IsNullOrWhiteSpace(cellKey)
            && entry.CrossEvalMatrix is { } entryCem
            && entryCem.TryGetValue(cellKey, out var entryRow)
            && entryRow.Count > 0)
            return entryRow;
        return null;
    }

    private void RebuildCrossEvalMatrix(SidFontEntry entry, bool isPerc, string? activeSourceKey, SidFontTier? activeTier)
    {
        EnsureMatrixInitialized(CrossEvalMatrixCells);
        Dictionary<string, float>? row = ResolveCrossEvalRow(entry, activeSourceKey, activeTier);

        float? selfLoss = row is not null && !string.IsNullOrWhiteSpace(activeSourceKey) && row.TryGetValue(activeSourceKey, out float sl)
            ? sl
            : null;
        float minLoss = float.MaxValue;
        float maxLoss = float.MinValue;
        if (row is not null)
        {
            foreach (var v in row.Values)
            {
                if (v < minLoss) minLoss = v;
                if (v > maxLoss) maxLoss = v;
            }
        }
        float span = maxLoss > minLoss ? Math.Max(0.25f, maxLoss - minLoss) : 0.25f;
        byte tintAlpha = IsLightTheme ? (byte)0x42 : (byte)0x4A;
        var culture = Loc.Instance.CurrentCulture;
        IBrush primaryText = ResolveThemeBrush("TextPrimaryBrush", "#E6E9EF");

        foreach (var outer in CrossEvalMatrixCells)
        {
            foreach (var q in outer.Quads)
            {
                string reg = RegisterOptions[q.RegisterIndex];
                string vel = VelocityOptions[q.VelocityIndex];
                string dur = DurationOptions[q.DurationIndex];
                string art = ArticulationOptions[q.ArticulationIndex];
                string targetKey = $"{reg}/{dur}/{vel}/{art}";
                bool isSel = q.RegisterIndex == SelectedRegisterIndex
                          && q.VelocityIndex == SelectedVelocityIndex
                          && q.DurationIndex == SelectedDurationIndex
                          && q.ArticulationIndex == SelectedArticulationIndex;
                bool isSource = !string.IsNullOrWhiteSpace(activeSourceKey)
                             && string.Equals(targetKey, activeSourceKey, StringComparison.OrdinalIgnoreCase);

                q.IsSelected = isSel;
                if (row is not null && row.TryGetValue(targetKey, out float loss))
                {
                    string deltaTxt = selfLoss.HasValue && !isSource
                        ? string.Format(culture, " · Δ {0:+0.000;-0.000;0.000}", loss - selfLoss.Value)
                        : "";
                    float norm = Math.Clamp((loss - minLoss) / span, 0f, 1f);
                    Color baseColor = InterpolateHeatmapColor(norm);
                    q.IsExact = true;
                    q.MainText = loss.ToString("F2", culture);
                    q.Tooltip = string.Format(culture, "{0}  ·  Cross-Eval {1:F3}{2}", targetKey, loss, deltaTxt);
                    q.AccentBrush = new SolidColorBrush(baseColor);
                    q.HeatmapBackground = new SolidColorBrush(Color.FromArgb(tintAlpha, baseColor.R, baseColor.G, baseColor.B));
                    q.TextBrush = primaryText;
                    q.BorderBrush = (isSel || isSource) ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 1.0;
                }
                else
                {
                    q.IsExact = false;
                    q.MainText = "·";
                    q.Tooltip = $"{targetKey}  ·  {Loc.Instance["SidFontCrossEvalNoData"]}";
                    q.AccentBrush = PrunedBrush;
                    q.HeatmapBackground = Brushes.Transparent;
                    q.TextBrush = PrunedBrush;
                    q.BorderBrush = isSel ? SelectedBorder : MutedBorder;
                    q.ContentOpacity = 0.35;
                }
            }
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
