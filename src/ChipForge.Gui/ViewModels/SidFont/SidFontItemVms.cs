using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core.SidFont;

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

    private static IBrush VfdCyanBrushCached => ThemeHelper.ResolveBrush("VfdCyanTextBrush", "#00FFFF");
    private static IBrush MutedValueBrushCached => ThemeHelper.ResolveBrush("TextMutedBrush", "#808080");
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
