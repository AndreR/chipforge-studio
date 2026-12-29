using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Controls;
using ChipForge.Gui.Services;
using ChipForge.Gui.State;

namespace ChipForge.Gui.ViewModels;

public sealed record ForgeTargetPackOption(string Path, string Label);

public sealed partial class ForgeWorkerVm(int workerId) : ObservableObject
{
    public int WorkerId { get; } = workerId;
    public string WorkerTag => $"W{WorkerId + 1}";

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private string _cellLabel = Loc.Instance["ForgeWorkerIdle"];
    [ObservableProperty] private string _stageText = "—";
    [ObservableProperty] private double _subPercent;
    [ObservableProperty] private int _stageIndex = -1;
    [ObservableProperty] private double _stageFill;
    [ObservableProperty] private string _lossText = "—";
    [ObservableProperty] private string _lossTooltip = "";
    [ObservableProperty] private string _elapsedText = "—";
    [ObservableProperty] private string _stepTempText = "—";
    [ObservableProperty] private string _topRestartsText = "";
    [ObservableProperty] private bool _hasImprovedLive;
    [ObservableProperty] private bool _isLossFlashing;

    private static readonly IBrush FlashBgActive = new SolidColorBrush(Color.Parse("#4410B981"));
    private static readonly IBrush FlashBorderActive = new SolidColorBrush(Color.Parse("#9934D399"));
    private static readonly IBrush FlashFgActive = new SolidColorBrush(Color.Parse("#ECFDF5"));
    private static readonly IBrush NormalFg = new SolidColorBrush(Color.Parse("#10B981"));

    public IBrush LossFlashBackground => IsLossFlashing ? FlashBgActive : Brushes.Transparent;
    public IBrush LossFlashBorderBrush => IsLossFlashing ? FlashBorderActive : Brushes.Transparent;
    public IBrush LossForeground => IsLossFlashing ? FlashFgActive : NormalFg;

    partial void OnIsLossFlashingChanged(bool value)
    {
        OnPropertyChanged(nameof(LossFlashBackground));
        OnPropertyChanged(nameof(LossFlashBorderBrush));
        OnPropertyChanged(nameof(LossForeground));
    }

    private int _lossFlashGen;

    private void TriggerLossFlash()
    {
        int gen = ++_lossFlashGen;
        IsLossFlashing = true;
        if (Application.Current is null)
            return;
        DispatcherTimer.RunOnce(() =>
        {
            if (_lossFlashGen == gen)
                IsLossFlashing = false;
        }, TimeSpan.FromMilliseconds(260));
    }

    public string? AutoTrainerReason { get; set; }
    public bool IsInExternalStage { get; set; }
    public DateTime StartedUtc { get; set; }
    public float? BaselineLoss { get; set; }
    public float? BestRunLoss { get; set; }

    [ObservableProperty] private string? _currentEntryId;
    [ObservableProperty] private string? _currentCellKey;
    public bool HasPlayableCell => !string.IsNullOrWhiteSpace(CurrentEntryId) && !string.IsNullOrWhiteSpace(CurrentCellKey);
    partial void OnCurrentEntryIdChanged(string? value) => OnPropertyChanged(nameof(HasPlayableCell));
    partial void OnCurrentCellKeyChanged(string? value) => OnPropertyChanged(nameof(HasPlayableCell));

    public double RowOpacity => IsActive ? 1.0 : 0.42;
    public double OverallPercent => IsActive ? OverallCellFraction * 100.0 : 0.0;
    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(RowOpacity));
        OnPropertyChanged(nameof(OverallPercent));
    }
    partial void OnStageIndexChanged(int value) => OnPropertyChanged(nameof(OverallPercent));
    partial void OnStageFillChanged(double value) => OnPropertyChanged(nameof(OverallPercent));

    public void UpdateLiveLoss(float? candidateLoss, bool isSurrogate = false)
    {
        var culture = Loc.Instance.CurrentCulture;
        string prevText = LossText;
        if (isSurrogate && candidateLoss is { } sc && float.IsFinite(sc))
        {
            HasImprovedLive = false;
            if (BaselineLoss is { } baseL)
            {
                LossText = string.Format(culture, "~{0:F3} / {1:F3}", sc, baseL);
                LossTooltip = Loc.Format("ForgeWorkerBestRunTip", sc, baseL);
            }
            else
            {
                LossText = string.Format(culture, "~{0:F3}", sc);
                LossTooltip = Loc.Format("ForgeWorkerBestSoFarTip", sc);
            }
        }
        else
        {
            if (candidateLoss is { } c && float.IsFinite(c))
            {
                if (BestRunLoss is not { } cur || c < cur)
                    BestRunLoss = c;
            }

            if (BaselineLoss is { } b && BestRunLoss is { } best)
            {
                float delta = best - b;
                if (delta < -0.0005f)
                {
                    HasImprovedLive = true;
                    LossText = string.Format(culture, "▲ {0:F3} ({1:+0.00;-0.00})", best, delta);
                    LossTooltip = Loc.Format("ForgeWorkerNewBestTip", b, best, delta);
                }
                else
                {
                    HasImprovedLive = false;
                    LossText = string.Format(culture, "{0:F3} / {1:F3}", best, b);
                    LossTooltip = Loc.Format("ForgeWorkerBestRunTip", best, b);
                }
            }
            else if (BestRunLoss is { } bestOnly)
            {
                HasImprovedLive = false;
                LossText = bestOnly.ToString("F3", culture);
                LossTooltip = Loc.Format("ForgeWorkerBestSoFarTip", bestOnly);
            }
            else if (BaselineLoss is { } baseOnly)
            {
                HasImprovedLive = false;
                LossText = Loc.Format("ForgeWorkerTargetLoss", baseOnly);
                LossTooltip = Loc.Format("ForgeWorkerPrevBestTip", baseOnly);
            }
            else
            {
                HasImprovedLive = false;
                LossText = "—";
                LossTooltip = "";
            }
        }

        if (IsActive && LossText != "—" && !string.Equals(prevText, LossText, StringComparison.Ordinal))
            TriggerLossFlash();
    }

    public int CurrentPass { get; set; } = 1;
    public int TotalPasses { get; set; } = 1;

    /// <summary>Estimated 0..0.99 completion fraction of this worker's currently running cell across all passes and pipeline stages.</summary>
    public double OverallCellFraction
    {
        get
        {
            if (!IsActive || StageIndex < 0) return 0.0;
            double f = Math.Clamp(StageFill, 0.0, 1.0);
            double passFrac = StageIndex switch
            {
                0 => 0.15 * f,
                1 => 0.15 + 0.35 * f,
                2 => 0.50 + 0.28 * f,
                3 => 0.78 + 0.22 * f,
                _ => 0.0,
            };
            int total = Math.Max(1, TotalPasses);
            int curPass = Math.Clamp(CurrentPass, 1, total);
            return Math.Clamp(((curPass - 1) + Math.Clamp(passFrac, 0.0, 0.99)) / total, 0.0, 0.99);
        }
    }
}

public sealed record ForgeSummaryCellItem(string EntryId, string CellKey, string Label, string LossText);

public sealed record ForgeMaxRestartChoice(int Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class ForgeGmPickerItemVm : ObservableObject
{
    public int Number { get; init; }
    public string? ComboId { get; init; }
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public bool IsDrum { get; init; }
    public bool IsCombo => ComboId is not null;
    [ObservableProperty] private bool _isSelected;
    public string Label => IsCombo
        ? $"CMB {Name}"
        : (IsDrum ? $"{Number:D2} {Name}" : $"{Number:D3} {Name}");
}

public sealed record ForgeRunSummaryVm(
    string StatusBadge,
    bool IsCancelled,
    string DurationText,
    string AvgPerCellText,
    string FileSizeText,
    string CellsPrimaryText,
    string CellsDetailText,
    string MedianLossText,
    string AvgLossText,
    int VeryCloseCount,
    int GoodCount,
    int CompromiseCount,
    int WeakCount,
    int AliasedCount,
    string HardwareText,
    IReadOnlyList<ForgeSummaryCellItem> BestCells,
    IReadOnlyList<ForgeSummaryCellItem> WorstCells);

public sealed partial class ForgeAuditTierStatVm : ObservableObject
{
    public string Kind { get; init; } = "";
    [ObservableProperty] private int _newCount;
    [ObservableProperty] private int _improvedCount;
    [ObservableProperty] private int _inheritedCount;
    [ObservableProperty] private int _keptCount;
    [ObservableProperty] private int _prunedCount;
}

public sealed record ForgeMutationTierDiffVm(
    string Kind,
    string BeforeText,
    string AfterText,
    string Action,
    IBrush ActionBrush);

public sealed record ForgeMutationRowVm(
    string TimestampText,
    string EntryId,
    string EntryName,
    string CellKey,
    SidFontMutationKind Kind,
    string KindLabel,
    IBrush KindBrush,
    string SourceText,
    string DeltaText,
    IBrush DeltaBrush,
    string Summary,
    string TierSummaryText,
    IReadOnlyList<ForgeMutationTierDiffVm> TierDiffs,
    int WorkerId = -1);

public sealed partial class ForgeAuditWorkerGroupVm : ObservableObject
{
    private static readonly IBrush ActiveBorder = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush SubtleBorder = new SolidColorBrush(Color.Parse("#263042"));
    private static readonly IBrush ActiveHeaderBg = new SolidColorBrush(Color.Parse("#132238"));
    private static readonly IBrush IdleHeaderBg = new SolidColorBrush(Color.Parse("#0F172A"));
    private static readonly IBrush BadgeActiveFg = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush BadgeOkFg = new SolidColorBrush(Color.Parse("#10B981"));
    private static readonly IBrush BadgeMutedFg = new SolidColorBrush(Color.Parse("#94A3B8"));
    private static readonly IBrush BadgeFailFg = new SolidColorBrush(Color.Parse("#F2555A"));

    public long Sequence { get; }
    public int WorkerId { get; }
    public ForgeWorkerVm? Worker { get; }
    public string? EntryId { get; set; }
    public string? CellKey { get; set; }
    public bool HasWorker => Worker is not null;
    public bool HasPlayableCell => !string.IsNullOrWhiteSpace(EntryId) && !string.IsNullOrWhiteSpace(CellKey);

    public List<ForgeMutationRowVm> AllRows { get; } = [];
    public ObservableCollection<ForgeMutationRowVm> FilteredRows { get; } = [];

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isCompleted;
    [ObservableProperty] private bool _isExpanded = true;
    [ObservableProperty] private int _filteredCount;
    [ObservableProperty] private string _badgeText;
    [ObservableProperty] private IBrush _badgeForeground;
    [ObservableProperty] private string _completedTitle = "";
    [ObservableProperty] private string _completedStatusText = "";
    [ObservableProperty] private string _completedElapsed = "—";
    [ObservableProperty] private string _completedLoss = "—";

    public bool ShowLiveTelemetry => HasWorker && IsActive;
    public bool HasEvents => FilteredCount > 0;
    public bool ShowEventsBody => IsExpanded && HasEvents;
    public CornerRadius HeaderCornerRadius => ShowEventsBody ? new CornerRadius(4, 4, 0, 0) : new CornerRadius(4);
    public double GroupOpacity => Worker is null || IsActive ? 1.0 : 0.72;
    public IBrush GroupBorderBrush => IsActive ? ActiveBorder : SubtleBorder;
    public IBrush GroupHeaderBackground => IsActive ? ActiveHeaderBg : IdleHeaderBg;
    public string CountText => FilteredCount == 1
        ? Loc.Instance["ForgeAuditEventSingular"]
        : Loc.Format("ForgeAuditEventPlural", FilteredCount);
    public string ExpandChevron => IsExpanded ? "▾" : "▸";

    private string? _savedCompletedBadge;
    private IBrush? _savedCompletedBadgeFg;

    public void ReactivateForExternalStage(string workerTag)
    {
        _savedCompletedBadge ??= BadgeText;
        _savedCompletedBadgeFg ??= BadgeForeground;
        IsActive = true;
        IsCompleted = false;
        BadgeText = workerTag;
        BadgeForeground = BadgeActiveFg;
    }

    public void RestoreCompletedAfterExternalStage()
    {
        IsActive = false;
        IsCompleted = true;
        if (_savedCompletedBadge is not null)
            BadgeText = _savedCompletedBadge;
        if (_savedCompletedBadgeFg is not null)
            BadgeForeground = _savedCompletedBadgeFg;
        _savedCompletedBadge = null;
        _savedCompletedBadgeFg = null;
    }

    public ForgeAuditWorkerGroupVm(long sequence, int workerId, ForgeWorkerVm? worker, string? entryId, string? cellKey, string title)
    {
        Sequence = sequence;
        WorkerId = workerId;
        Worker = worker;
        EntryId = entryId;
        CellKey = cellKey;
        _badgeText = worker is not null ? worker.WorkerTag : "Post";
        _badgeForeground = worker is not null ? BadgeActiveFg : BadgeMutedFg;
        _completedTitle = title;
        _isActive = worker?.IsActive ?? false;
    }

    public void MarkCompleted(string title, string statusText, string elapsed, string loss, bool improved, bool failed)
    {
        IsActive = false;
        IsCompleted = true;
        IsExpanded = false;
        CompletedTitle = title;
        CompletedStatusText = statusText;
        CompletedElapsed = elapsed;
        CompletedLoss = loss;
        BadgeText = failed ? "✗" : "✓";
        BadgeForeground = failed ? BadgeFailFg : (improved ? BadgeOkFg : BadgeMutedFg);
    }

    partial void OnIsActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLiveTelemetry));
        OnPropertyChanged(nameof(GroupOpacity));
        OnPropertyChanged(nameof(GroupBorderBrush));
        OnPropertyChanged(nameof(GroupHeaderBackground));
    }

    partial void OnFilteredCountChanged(int value)
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(HasEvents));
        OnPropertyChanged(nameof(ShowEventsBody));
        OnPropertyChanged(nameof(HeaderCornerRadius));
    }

    partial void OnIsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ExpandChevron));
        OnPropertyChanged(nameof(ShowEventsBody));
        OnPropertyChanged(nameof(HeaderCornerRadius));
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (FilteredCount == 0) return;
        IsExpanded = !IsExpanded;
    }
}

/// <summary>
/// ViewModel for the background Win95/98-Defrag-inspired SidFont Forge engine.
/// Drives <see cref="SidFontBuilderService"/> in-process with pause/resume, auto-pause on audio playback,
/// lock-free Rust worker sub-progress polling, and CPU/NVML-GPU hardware telemetry.
/// </summary>
public sealed partial class DiscoverBucketTileVm : ObservableObject
{
    public DiscoverBucketTileVm(
        string entryId,
        string displayName,
        string fillText,
        double fillPct,
        IBrush barColor,
        string badgeText,
        bool hasBadge,
        int activeSeeds = 0,
        float bestScore = float.PositiveInfinity,
        int ringModSeeds = 0)
    {
        EntryId = entryId;
        _displayName = displayName;
        _fillText = fillText;
        _fillPct = fillPct;
        _barColor = barColor;
        _badgeText = badgeText;
        _hasBadge = hasBadge;
        _activeSeeds = activeSeeds;
        _bestScore = bestScore;
        _ringModSeeds = ringModSeeds;
    }

    public string EntryId { get; }
    [ObservableProperty] private string _displayName;
    [ObservableProperty] private string _fillText;
    [ObservableProperty] private double _fillPct;
    [ObservableProperty] private IBrush _barColor;
    [ObservableProperty] private string _badgeText;
    [ObservableProperty] private bool _hasBadge;
    [ObservableProperty] private int _activeSeeds;
    [ObservableProperty] private float _bestScore;
    [ObservableProperty] private int _ringModSeeds;
}

public sealed partial class ForgeViewModel : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;
    private readonly PreviewController _preview;
    private readonly SidFontViewModel _sidFont;
    private readonly HardwareTelemetryService _telemetry = new();
    private readonly DispatcherTimer _pollTimer;

    private SidFontBuilderService? _builder;
    private CancellationTokenSource? _cts;
    private bool _pausedByPlayback;
    private bool _isWindowOpen;
    private bool _disposed;
    private string _lastAutoOutputPath = "";
    private int _runSampleCount;
    private double _runGpuUtilSum;
    private double _runCpuUtilSum;
    private double _runPeakGpuTemp;
    private double _runPeakGpuWatts;
    private bool _runHadGpu;
    private readonly List<ForgeClusterTile> _tiles = [];
    private readonly Dictionary<int, int> _workerToSlot = [];
    private readonly Dictionary<int, int> _slotToTileIndex = [];

    public ForgeViewModel(ProjectSession session, PreviewController preview, SidFontViewModel sidFont)
    {
        _session = session;
        _preview = preview;
        _sidFont = sidFont;

        Sf2Path = ResolveInitialSf2Path();
        OutputPath = ResolveInitialOutputPath();
        _lastAutoOutputPath = OutputPath;
        RefreshTargetPackOptions();

        SyncWorkerRows(Workers);
        UpdateAuditCountersText();
        UpdateFilterPreview();

        _preview.PropertyChanged += OnPreviewPropertyChanged;
        _sidFont.StackChanged += OnSidFontStackChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pollTimer.Tick += OnPollTick;
    }

    private void OnLocaleChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;

        int savedMaxRestarts = MaxRestarts;
        int savedDeviationMetric = DeviationMetricIndex;
        int savedAuditKind = AuditKindFilterIndex;
        int savedDiscoverBudget = DiscoverPatchBudgetIndex;

        MaxRestartChoices[0] = new(0, Loc.Instance["ForgeMaxRestartsUnlimited"]);
        MaxRestarts = savedMaxRestarts;
        OnPropertyChanged(nameof(SelectedMaxRestartChoice));

        OnPropertyChanged(nameof(DeviationMetricOptions));
        DeviationMetricIndex = savedDeviationMetric;
        OnPropertyChanged(nameof(DeviationMetricIndex));

        OnPropertyChanged(nameof(AuditKindFilterOptions));
        AuditKindFilterIndex = savedAuditKind;
        OnPropertyChanged(nameof(AuditKindFilterIndex));

        string unlimitedBudget = Loc.Instance["ForgeDiscoverBudgetUnlimited"];
        if (DiscoverPatchBudgetOptions[4] != unlimitedBudget)
            DiscoverPatchBudgetOptions[4] = unlimitedBudget;
        if (savedDiscoverBudget >= 0)
            DiscoverPatchBudgetIndex = savedDiscoverBudget;
        OnPropertyChanged(nameof(DiscoverPatchBudgetIndex));

        OnPropertyChanged(nameof(ProgressPercentText));
        OnPropertyChanged(nameof(PauseButtonLabel));
        OnPropertyChanged(nameof(ProgramFilterPlaceholder));
        OnPropertyChanged(nameof(GmPickerTitle));
        OnPropertyChanged(nameof(DiscoverSortButtonLabel));
        OnPropertyChanged(nameof(PendingComboBannerText));
        OnPropertyChanged(nameof(WorkerDrawerToggleLabel));
        OnPropertyChanged(nameof(TelemetryCenterText));
        UpdateAuditCountersText();
        UpdateStatusBarText();
        if (!IsRunning)
        {
            SummaryText = _tiles.Count > 0
                ? Loc.Format("ForgeBankLoadedSummary", _tiles.Count)
                : Loc.Instance["ForgeReady"];
            UpdateFilterPreview();
        }
        SyncWorkerRows(Workers);
        if (_isWindowOpen)
            SampleTelemetryOnce();
    }

    public string[] ChipOptions { get; } = ["8580", "6581"];
    public string[] MultispeedOptions { get; } = ["1×", "2×", "4×"];

    private static int IndexToMultispeed(int idx) => idx switch
    {
        1 => 2,
        >= 2 => 4,
        _ => 1,
    };

    private static int MultispeedToIndex(int ms) => ms switch
    {
        2 => 1,
        4 => 2,
        _ => 0,
    };
    public string[] EffortOptions { get; } = ["Draft", "Normal", "Studio", "Master"];
    public string[] WorkerChoices { get; } = ["1", "2", "3", "4", "Auto"];
    public int[] RestartChoices { get; } = [1, 2, 4, 6, 8, 12, 16, 24, 32, 48, 64];
    public ObservableCollection<ForgeMaxRestartChoice> MaxRestartChoices { get; } =
    [
        new(0, Loc.Instance["ForgeMaxRestartsUnlimited"]),
        new(12, "12"),
        new(24, "24"),
        new(36, "36"),
        new(48, "48"),
        new(64, "64"),
        new(96, "96"),
        new(128, "128"),
    ];
    public ObservableCollection<ForgeWorkerVm> ActiveWorkers { get; } = [];
    public ObservableCollection<ForgeAuditWorkerGroupVm> AuditWorkerGroups { get; } = [];
    private readonly Dictionary<int, ForgeAuditWorkerGroupVm> _activeJobGroupByWorker = [];
    private readonly Dictionary<int, ForgeAuditWorkerGroupVm> _lastJobGroupByWorker = [];
    private long _jobGroupSeq;
    private readonly Dictionary<string, SidFontEntry> _entryCache = new(StringComparer.Ordinal);
    public ObservableCollection<ForgeGmPickerItemVm> FilteredGmPickerItems { get; } = [];
    private readonly List<ForgeGmPickerItemVm> _allGmPickerItems = [];
    private bool _suppressPickerSync;
    public IReadOnlyList<ForgeClusterTile> ClusterTiles => _tiles;

    public event Action<IReadOnlyList<ForgeClusterTile>>? TilesReplaced;
    public event Action? TilesUpdated;
    public event Action<HardwareTelemetrySample>? TelemetrySampled;
    public event Action<string, string, string>? InstrumentFinished; // (toastText, outputPath, sf2Path)
    public event Action<string, SidFontEntry, IReadOnlyList<SidFontVisualRecord>?>? EntryUpdated; // (outputPath, updatedEntry, updatedVisuals)
    public event Action<string, string, string, string>? InspectTileRequested; // (outputPath, sf2Path, entryId, cellKey)
    public event Action? OpenWindowRequested;

    // ── Configuration ──
    [ObservableProperty] private string _sf2Path = "";
    [ObservableProperty] private string _outputPath = "";
    [ObservableProperty] private bool _isTargetArchiveExisting;
    public ObservableCollection<ForgeTargetPackOption> TargetPackOptions { get; } = [];

    public ForgeTargetPackOption? SelectedTargetPackOption
    {
        get => TargetPackOptions.FirstOrDefault(o => string.Equals(o.Path, OutputPath, StringComparison.OrdinalIgnoreCase));
        set
        {
            if (value is not null && !string.Equals(OutputPath, value.Path, StringComparison.OrdinalIgnoreCase))
                OutputPath = value.Path;
        }
    }
    [ObservableProperty] private int _chipIndex; // 0=8580, 1=6581
    [ObservableProperty] private int _multispeedIndex; // 0=1x
    [ObservableProperty] private bool _isImproveMode;
    [ObservableProperty] private bool _isReevaluateMode;
    [ObservableProperty] private bool _isMultiVoiceMode;
    [ObservableProperty] private bool _isAutoTrainerMode;
    [ObservableProperty] private bool _isDiscoverMode;
    [ObservableProperty] private bool _bucketDrainOnly;
    [ObservableProperty] private string _improveAboveText = "0.30";
    [ObservableProperty] private string _deviationMinText = "0";
    [ObservableProperty] private int _deviationMetricIndex;
    public IReadOnlyList<string> DeviationMetricOptions =>
    [
        Loc.Instance["ForgeDeviationOptAll"],
        Loc.Instance["ForgeDeviationOptAlias"],
        Loc.Instance["ForgeDeviationOptOutlier"],
    ];
    public bool ShowDeviationFilter => IsImproveMode || IsAutoTrainerMode;
    public bool ShowPrefilterLoss => IsImproveMode || IsAutoTrainerMode;
    public bool ShowAutoTrainerStats => IsAutoTrainerMode && IsRunning;
    public bool ShowClusterMap => !IsDiscoverMode && !ShowAuditLog;
    public bool ShowAuditView => !IsDiscoverMode && ShowAuditLog;
    public bool ShowDiscoverOverview => IsDiscoverMode;

    [ObservableProperty] private bool _showAuditLog;
    partial void OnShowAuditLogChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowClusterMap));
        OnPropertyChanged(nameof(ShowAuditView));
    }

    [ObservableProperty] private string _auditSearchText = "";
    partial void OnAuditSearchTextChanged(string value) => RebuildFilteredMutationRows();
    [ObservableProperty] private int _auditKindFilterIndex;
    partial void OnAuditKindFilterIndexChanged(int value) => RebuildFilteredMutationRows();
    public IReadOnlyList<string> AuditKindFilterOptions =>
    [
        Loc.Instance["ForgeAuditFilterAll"],
        Loc.Instance["ForgeAuditFilterChanges"],
        Loc.Instance["ForgeAuditFilterSplits"],
        Loc.Instance["ForgeAuditFilterCrossEval"],
        Loc.Instance["ForgeAuditFilterCrossEntry"],
        Loc.Instance["ForgeAuditFilterAliasBreak"],
        Loc.Instance["ForgeAuditFilterNoGain"],
    ];
    [ObservableProperty] private string _auditCountersText = "Splits: 0 · Upgrades: 0 · Reloc: 0 · Cross-Entry: 0 · Alias-Break: 0 · No-Gain: 0";
    [ObservableProperty] private ForgeMutationRowVm? _selectedMutationRow;
    public ObservableCollection<ForgeAuditTierStatVm> AuditTierStats { get; } =
    [
        new() { Kind = SidFontTierKinds.Minimal },
        new() { Kind = SidFontTierKinds.Compact },
        new() { Kind = SidFontTierKinds.Dry1v },
        new() { Kind = SidFontTierKinds.Filtered1v },
        new() { Kind = SidFontTierKinds.SameChip2v },
        new() { Kind = SidFontTierKinds.SameChip3v },
        new() { Kind = SidFontTierKinds.CrossSid2v },
        new() { Kind = SidFontTierKinds.CrossSid3v },
        new() { Kind = SidFontTierKinds.CrossSid4v },
        new() { Kind = SidFontTierKinds.CrossSid6v },
    ];
    private readonly List<ForgeMutationRowVm> _allMutationRows = [];
    public ObservableCollection<ForgeMutationRowVm> FilteredMutationRows { get; } = [];
    private int _mutImproved, _mutTierImproved, _mutSplits, _mutAliases, _mutReloc, _mutCrossEntry, _mutAliasBreak, _mutNoGain, _mutSilent;
    [ObservableProperty] private string _discoverBucketSummaryText = Loc.Instance["ForgeDiscoverNoSeeds"];
    [ObservableProperty] private int _discoverPatchBudgetIndex = 2;
    [ObservableProperty] private int _discoverSortModeIndex;
    [ObservableProperty] private bool _showDiscoverDetail;
    [ObservableProperty] private string _discoverDetailTitle = "";
    [ObservableProperty] private string _discoverDetailSummary = "";
    public ObservableCollection<DiscoverBucketCellDetail> DiscoverDetailCells { get; } = [];
    public ObservableCollection<DiscoverBucketSeedDetail> DiscoverDetailSeeds { get; } = [];
    private readonly List<DiscoverInstrumentBucketSummary> _lastDiscoverSummaries = [];
    public string DiscoverSortButtonLabel => DiscoverSortModeIndex switch
    {
        1 => Loc.Instance["ForgeDiscoverSortBest"],
        2 => Loc.Instance["ForgeDiscoverSortFill"],
        3 => Loc.Instance["ForgeDiscoverSortRingMod"],
        _ => Loc.Instance["ForgeDiscoverSortGm"],
    };
    public ObservableCollection<string> DiscoverPatchBudgetOptions { get; } =
        ["32k / Reg", "128k / Reg", "512k / Reg", "2M / Reg", Loc.Instance["ForgeDiscoverBudgetUnlimited"]];
    public ObservableCollection<DiscoverBucketTileVm> DiscoverBuckets { get; } = [];

    [RelayCommand]
    private void CycleDiscoverSort()
    {
        DiscoverSortModeIndex = (DiscoverSortModeIndex + 1) % 4;
        OnPropertyChanged(nameof(DiscoverSortButtonLabel));
        RebuildDiscoverBucketTiles();
    }

    private static readonly IBrush DiscoverBrushFull = new SolidColorBrush(Color.Parse("#10B981")).ToImmutable();
    private static readonly IBrush DiscoverBrushHalf = new SolidColorBrush(Color.Parse("#84CC16")).ToImmutable();
    private static readonly IBrush DiscoverBrushLow = new SolidColorBrush(Color.Parse("#FACC15")).ToImmutable();
    private static readonly IBrush DiscoverBrushEmpty = new SolidColorBrush(Color.Parse("#343F54")).ToImmutable();
    private long _discoverDiskSeq;
    private long _discoverDetailSeq;

    [RelayCommand]
    private async Task OpenDiscoverBucketAsync(DiscoverBucketTileVm? tile)
    {
        if (tile is null || string.IsNullOrWhiteSpace(OutputPath))
            return;
        long seq = ++_discoverDetailSeq;
        string outPath = OutputPath;
        string bPath = SidFontBucketStore.GetDefaultBucketPath(outPath);
        if (!File.Exists(bPath))
            return;

        DiscoverInstrumentDetail? detail;
        try
        {
            detail = await Task.Run(() =>
            {
                var store = SidFontBucketStore.LoadOrCreate(outPath);
                return store.GetInstrumentDetail(tile.EntryId);
            });
        }
        catch (Exception ex)
        {
            if (!_disposed && seq == _discoverDetailSeq)
                LastLogLine = Loc.Format("ForgeDiscoverLoadError", bPath, ex.Message);
            return;
        }
        if (_disposed || seq != _discoverDetailSeq || detail is null)
            return;

        var culture = Loc.Instance.CurrentCulture;
        DiscoverDetailTitle = tile.DisplayName;
        string bestStr = float.IsFinite(detail.BestScore) ? detail.BestScore.ToString("F3", culture) : "—";
        string medStr = float.IsFinite(detail.MedianScore) ? detail.MedianScore.ToString("F3", culture) : "—";
        string mvPart = (detail.Multi2vSeeds > 0 || detail.Multi3vSeeds > 0)
            ? $" · 2V: {detail.Multi2vSeeds} · 3V: {detail.Multi3vSeeds}"
            : "";
        DiscoverDetailSummary = Loc.Format(
            "ForgeDiscoverDetailSummary",
            detail.TotalBuckets, detail.FullBuckets, detail.TotalSeeds, mvPart,
            detail.RingModSeeds, bestStr, medStr);

        DiscoverDetailCells.Clear();
        foreach (var c in detail.Cells)
            DiscoverDetailCells.Add(c);

        DiscoverDetailSeeds.Clear();
        foreach (var s in detail.TopSeeds)
            DiscoverDetailSeeds.Add(s);

        ShowDiscoverDetail = true;
    }

    [RelayCommand]
    private void CloseDiscoverDetail()
    {
        _discoverDetailSeq++;
        ShowDiscoverDetail = false;
    }
    [ObservableProperty] private string _autoTrainerStatsText = "";
    [ObservableProperty] private double _autoTrainerHitRatePct;
    [ObservableProperty] private string _autoTrainerHitRateText = "0 %";
    [ObservableProperty] private string _autoTrainerMedianRangeText = "—";
    [ObservableProperty] private Avalonia.Collections.AvaloniaList<Avalonia.Point> _autoTrainerMedianPoints = [];
    public ObservableCollection<ForgeSummaryCellItem> AutoTrainerTopGains { get; } = [];
    public ObservableCollection<ForgeSummaryCellItem> AutoTrainerRecentGains { get; } = [];
    private readonly List<float> _autoTrainerMedianHistory = [];
    private int _autoTrainerRuns;
    private int _autoTrainerImproved;
    [ObservableProperty] private int _maxRestarts = 24;
    public ForgeMaxRestartChoice SelectedMaxRestartChoice
    {
        get => MaxRestartChoices.FirstOrDefault(c => c.Value == MaxRestarts) ?? MaxRestartChoices[0];
        set { if (value is not null) MaxRestarts = value.Value; }
    }
    partial void OnMaxRestartsChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedMaxRestartChoice));
        UpdateFilterPreview();
    }
    [ObservableProperty] private string _programFilterText = "";
    [ObservableProperty] private bool _isGmPickerOpen;
    [ObservableProperty] private string _gmPickerSearch = "";
    [ObservableProperty] private bool _includeMelodic = true;
    [ObservableProperty] private bool _includeCombos = true;
    [ObservableProperty] private bool _includeDrums = true;
    [ObservableProperty] private bool _regLow = true;
    [ObservableProperty] private bool _regMid = true;
    [ObservableProperty] private bool _regHigh = true;
    [ObservableProperty] private bool _durShort = true;
    [ObservableProperty] private bool _durLong = true;
    [ObservableProperty] private bool _durSustained;
    [ObservableProperty] private bool _velSoft;
    [ObservableProperty] private bool _velMid = true;
    [ObservableProperty] private bool _velHard;
    [ObservableProperty] private bool _includeLegato;
    [ObservableProperty] private int _effortIndex = 2; // Thorough
    [ObservableProperty] private int _restarts = 4;
    [ObservableProperty] private string _targetLossText = "0";
    [ObservableProperty] private bool _crossSid = true;
    [ObservableProperty] private bool _sameChipMultiVoice;
    [ObservableProperty] private bool _compact = true;
    [ObservableProperty] private bool _detectMelodicGhostHits;
    [ObservableProperty] private bool _useNeuralSeeds = true;
    [ObservableProperty] private bool _discoverContinueWhenFull;
    [ObservableProperty] private string _selectedWorkerChoice = "2";
    [ObservableProperty] private int _workers = 2;

    public bool IsAutoWorkers => string.Equals(SelectedWorkerChoice, "Auto", StringComparison.OrdinalIgnoreCase);

    partial void OnSelectedWorkerChoiceChanged(string value)
    {
        if (string.Equals(value, "Auto", StringComparison.OrdinalIgnoreCase))
            Workers = 2;
        else if (int.TryParse(value, out int n))
            Workers = Math.Clamp(n, 1, 24);
    }

    private readonly Queue<(float Cpu, float Gpu, bool HasGpu)> _telemetryWindow = new(12);
    private DateTime _lastAutoScaleUtc = DateTime.MinValue;

    public void OnTelemetrySampled(HardwareTelemetrySample s)
    {
        if (!IsRunning || !IsAutoWorkers || _builder is not { } b)
        {
            if (_telemetryWindow.Count > 0)
                _telemetryWindow.Clear();
            return;
        }

        if (_telemetryWindow.Count >= 10)
            _telemetryWindow.Dequeue();
        _telemetryWindow.Enqueue(((float)s.CpuPercent, (float)s.GpuPercent, s.HasGpu));

        if (_telemetryWindow.Count < 6 || (DateTime.UtcNow - _lastAutoScaleUtc).TotalSeconds < 12.0)
            return;

        float avgCpu = 0f;
        float avgGpu = 0f;
        int gpuCount = 0;
        foreach (var item in _telemetryWindow)
        {
            avgCpu += item.Cpu;
            if (item.HasGpu)
            {
                avgGpu += item.Gpu;
                gpuCount++;
            }
        }
        avgCpu /= _telemetryWindow.Count;
        if (gpuCount > 0)
            avgGpu /= gpuCount;

        int activeBusy = 0;
        for (int i = 0; i < ActiveWorkers.Count; i++)
        {
            if (ActiveWorkers[i].IsActive) activeBusy++;
        }

        double vramUsedFrac = (s.HasGpu && s.VramTotalMb > 0) ? (double)s.VramUsedMb / s.VramTotalMb : 0.0;
        int vramFreeMb = (s.HasGpu && s.VramTotalMb > 0) ? (s.VramTotalMb - s.VramUsedMb) : int.MaxValue;
        var gcMem = GC.GetGCMemoryInfo();
        double ramUsedFrac = gcMem.TotalAvailableMemoryBytes > 0
            ? (double)gcMem.MemoryLoadBytes / gcMem.TotalAvailableMemoryBytes
            : 0.0;

        int remaining = TotalCount > 0 ? Math.Max(1, TotalCount - CompletedCount) : 24;
        int maxDyn = Math.Min(Math.Clamp(Environment.ProcessorCount, 4, gpuCount > 0 ? 12 : 16), remaining);
        bool memoryHeadroomOk = vramUsedFrac < 0.80 && vramFreeMb > 2048 && ramUsedFrac < 0.82;
        bool memoryPressure = vramUsedFrac > 0.88 || ramUsedFrac > 0.88;

        if (memoryPressure && Workers > 1)
        {
            Workers--;
            b.SetTargetWorkerLimit(Workers);
            _lastAutoScaleUtc = DateTime.UtcNow;
        }
        else if (activeBusy >= Workers && memoryHeadroomOk && avgCpu < 70f && (gpuCount == 0 || (avgGpu < 72f && s.GpuPercent < 85.0)) && Workers < maxDyn)
        {
            Workers++;
            b.SetTargetWorkerLimit(Workers);
            _lastAutoScaleUtc = DateTime.UtcNow;
        }
        else if ((avgCpu > 90f || (gpuCount > 0 && (avgGpu > 92f || s.GpuTempC > 84f))) && Workers > 1)
        {
            Workers--;
            b.SetTargetWorkerLimit(Workers);
            _lastAutoScaleUtc = DateTime.UtcNow;
        }
    }
    [ObservableProperty] private bool _autoPauseOnPlayback = true;

    // ── Live Status ──
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private int _completedCount;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _statusBarText = "Forge";
    [ObservableProperty] private string _summaryText = Loc.Instance["ForgeReady"];
    [ObservableProperty] private string _filterMatchSummary = "";
    [ObservableProperty] private string _telemetrySummaryText = "";
    [ObservableProperty] private string _telemetryBarText = "CPU 0 %";
    [ObservableProperty] private string _lastLogLine = "";
    [ObservableProperty] private ForgeRunSummaryVm? _lastRunSummary;
    [ObservableProperty] private bool _showRunSummary;
    [ObservableProperty] private bool _isWorkerDrawerOpen;

    public bool HasRunSummary => LastRunSummary is not null;
    public bool ShowWorkerPanel => !ShowRunSummary && !IsDiscoverMode && (IsRunning || IsWorkerDrawerOpen);
    public string ProgressPercentText => string.Format(Loc.Instance.CurrentCulture, "{0:F1} %", ProgressPercent);
    public string WorkerDrawerToggleLabel => $"{Loc.Format("ForgeWorkersCountBtn", ActiveWorkers.Count)} {(ShowWorkerPanel ? "▴" : "▾")}";
    public string TelemetryCenterText => AuditCountersText;

    partial void OnProgressPercentChanged(double value) => OnPropertyChanged(nameof(ProgressPercentText));
    partial void OnAuditCountersTextChanged(string value) => OnPropertyChanged(nameof(TelemetryCenterText));
    partial void OnLastRunSummaryChanged(ForgeRunSummaryVm? value) => OnPropertyChanged(nameof(HasRunSummary));
    partial void OnShowRunSummaryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(WorkerDrawerToggleLabel));
    }
    partial void OnIsWorkerDrawerOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(WorkerDrawerToggleLabel));
    }

    public bool CanStart => !IsRunning;
    public bool CanEditMultispeed => CanStart && (!IsTargetArchiveExisting || _targetArchiveProfiles.Count > 1);
    private List<string> _targetArchiveProfiles = [];
    public bool CanEditMelodicDims => CanStart && (IncludeMelodic || IncludeCombos);

    partial void OnIsTargetArchiveExistingChanged(bool value) => OnPropertyChanged(nameof(CanEditMultispeed));

    partial void OnOutputPathChanged(string value)
    {
        _discoverDetailSeq++;
        ShowDiscoverDetail = false;
        _targetArchiveProfiles = [];
        if (!string.IsNullOrWhiteSpace(value) && File.Exists(value))
        {
            try
            {
                var manifest = SidFontArchive.ReadManifestOnly(value);
                _targetArchiveProfiles = manifest.Profiles.Count > 0
                    ? [.. manifest.Profiles]
                    : [SidFontManifest.BuildProfileKey(manifest.PrimaryChip, manifest.Multispeed)];
                MultispeedIndex = MultispeedToIndex(manifest.Multispeed);
                ChipIndex = string.Equals(manifest.PrimaryChip, "6581", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                IsTargetArchiveExisting = true;
                OnPropertyChanged(nameof(CanEditMultispeed));
                RefreshTargetPackOptions();
                if (IsDiscoverMode) RefreshDiscoverBucketsFromDiskAsync().FireAndForget(msg => LastLogLine = msg, "DiscoverBuckets");
                return;
            }
            catch
            {
                // Ignore malformed archive metadata while typing path
            }
        }
        IsTargetArchiveExisting = false;
        OnPropertyChanged(nameof(CanEditMultispeed));
        RefreshTargetPackOptions();
        if (IsDiscoverMode) RefreshDiscoverBucketsFromDiskAsync().FireAndForget(msg => LastLogLine = msg, "DiscoverBuckets");
    }

    private void RefreshTargetPackOptions()
    {
        var desired = new List<ForgeTargetPackOption>();
        foreach (var p in _sidFont.LoadedPacks)
        {
            if (string.IsNullOrWhiteSpace(p.Path)) continue;
            desired.Add(new ForgeTargetPackOption(p.Path, $"{p.OrderBadge} {p.Name} ({p.Chip} · {p.Multispeed}×)"));
        }

        if (!string.IsNullOrWhiteSpace(OutputPath)
            && !desired.Any(o => string.Equals(o.Path, OutputPath, StringComparison.OrdinalIgnoreCase)))
        {
            desired.Add(new ForgeTargetPackOption(OutputPath, Path.GetFileName(OutputPath)));
        }

        if (!TargetPackOptions.SequenceEqual(desired))
        {
            TargetPackOptions.Clear();
            foreach (var item in desired)
                TargetPackOptions.Add(item);
        }
        OnPropertyChanged(nameof(SelectedTargetPackOption));
    }
    public bool ShowOptimizationOptions => !IsReevaluateMode && !IsDiscoverMode;
    public bool ShowBucketDrainOption => !IsReevaluateMode && !IsDiscoverMode;
    public bool ShowNeuralSeedsOption => ShowOptimizationOptions && !BucketDrainOnly;
    public bool ShowChipAndSpeedOptions => !IsReevaluateMode;
    public bool CanToggleDiscoverUnsupported => CanStart && !IsDiscoverMode;
    public double MelodicDimsOpacity => (IncludeMelodic || IncludeCombos) ? 1.0 : 0.42;
    public string ProgramFilterPlaceholder => (IncludeMelodic, IncludeCombos) switch
    {
        (true, _) => Loc.Instance["ForgeFilterMelodicHint"],
        (false, true) => Loc.Instance["ForgeFilterCombosHint"],
        _ => Loc.Instance["ForgeFilterDrumsHint"],
    };
    public bool IsBuildMode
    {
        get => !IsImproveMode && !IsReevaluateMode && !IsMultiVoiceMode && !IsAutoTrainerMode && !IsDiscoverMode;
        set
        {
            if (value)
            {
                IsImproveMode = false;
                IsReevaluateMode = false;
                IsMultiVoiceMode = false;
                IsAutoTrainerMode = false;
                IsDiscoverMode = false;
            }
        }
    }
    public string PauseButtonLabel => IsPaused ? Loc.Instance["ForgeResumeBtn"] : Loc.Instance["ForgePauseBtn"];

    partial void OnIsImproveModeChanged(bool value)
    {
        if (value)
        {
            IsReevaluateMode = false;
            IsMultiVoiceMode = false;
            IsAutoTrainerMode = false;
            IsDiscoverMode = false;
        }
        OnPropertyChanged(nameof(IsBuildMode));
        OnPropertyChanged(nameof(ShowOptimizationOptions));
        OnPropertyChanged(nameof(ShowChipAndSpeedOptions));
        OnPropertyChanged(nameof(CanToggleDiscoverUnsupported));
        OnPropertyChanged(nameof(ShowDeviationFilter));
        OnPropertyChanged(nameof(ShowPrefilterLoss));
        OnPropertyChanged(nameof(ShowBucketDrainOption));
        OnPropertyChanged(nameof(ShowNeuralSeedsOption));
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(ShowClusterMap));
        OnPropertyChanged(nameof(ShowAuditView));
        OnPropertyChanged(nameof(ShowDiscoverOverview));
        UpdateFilterPreview();
    }
    partial void OnIsReevaluateModeChanged(bool value)
    {
        if (value)
        {
            IsImproveMode = false;
            IsMultiVoiceMode = false;
            IsAutoTrainerMode = false;
            IsDiscoverMode = false;
        }
        OnPropertyChanged(nameof(IsBuildMode));
        OnPropertyChanged(nameof(ShowOptimizationOptions));
        OnPropertyChanged(nameof(ShowChipAndSpeedOptions));
        OnPropertyChanged(nameof(CanToggleDiscoverUnsupported));
        OnPropertyChanged(nameof(ShowDeviationFilter));
        OnPropertyChanged(nameof(ShowPrefilterLoss));
        OnPropertyChanged(nameof(ShowBucketDrainOption));
        OnPropertyChanged(nameof(ShowNeuralSeedsOption));
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(ShowClusterMap));
        OnPropertyChanged(nameof(ShowAuditView));
        OnPropertyChanged(nameof(ShowDiscoverOverview));
        UpdateFilterPreview();
    }
    partial void OnIsMultiVoiceModeChanged(bool value)
    {
        if (value)
        {
            IsImproveMode = false;
            IsReevaluateMode = false;
            IsAutoTrainerMode = false;
            IsDiscoverMode = false;
        }
        OnPropertyChanged(nameof(IsBuildMode));
        OnPropertyChanged(nameof(ShowOptimizationOptions));
        OnPropertyChanged(nameof(ShowChipAndSpeedOptions));
        OnPropertyChanged(nameof(CanToggleDiscoverUnsupported));
        OnPropertyChanged(nameof(ShowDeviationFilter));
        OnPropertyChanged(nameof(ShowPrefilterLoss));
        OnPropertyChanged(nameof(ShowBucketDrainOption));
        OnPropertyChanged(nameof(ShowNeuralSeedsOption));
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(ShowClusterMap));
        OnPropertyChanged(nameof(ShowAuditView));
        OnPropertyChanged(nameof(ShowDiscoverOverview));
        UpdateFilterPreview();
    }
    partial void OnIsAutoTrainerModeChanged(bool value)
    {
        if (value)
        {
            IsImproveMode = false;
            IsReevaluateMode = false;
            IsMultiVoiceMode = false;
            IsDiscoverMode = false;
        }
        OnPropertyChanged(nameof(IsBuildMode));
        OnPropertyChanged(nameof(ShowOptimizationOptions));
        OnPropertyChanged(nameof(ShowChipAndSpeedOptions));
        OnPropertyChanged(nameof(CanToggleDiscoverUnsupported));
        OnPropertyChanged(nameof(ShowDeviationFilter));
        OnPropertyChanged(nameof(ShowPrefilterLoss));
        OnPropertyChanged(nameof(ShowBucketDrainOption));
        OnPropertyChanged(nameof(ShowNeuralSeedsOption));
        OnPropertyChanged(nameof(ShowAutoTrainerStats));
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(WorkerDrawerToggleLabel));
        OnPropertyChanged(nameof(ShowClusterMap));
        OnPropertyChanged(nameof(ShowAuditView));
        OnPropertyChanged(nameof(ShowDiscoverOverview));
        UpdateFilterPreview();
    }
    partial void OnBucketDrainOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowNeuralSeedsOption));
    }
    partial void OnIsDiscoverModeChanged(bool value)
    {
        if (value)
        {
            IsImproveMode = false;
            IsReevaluateMode = false;
            IsMultiVoiceMode = false;
            IsAutoTrainerMode = false;
        }
        OnPropertyChanged(nameof(IsBuildMode));
        OnPropertyChanged(nameof(ShowOptimizationOptions));
        OnPropertyChanged(nameof(ShowChipAndSpeedOptions));
        OnPropertyChanged(nameof(CanToggleDiscoverUnsupported));
        OnPropertyChanged(nameof(ShowDeviationFilter));
        OnPropertyChanged(nameof(ShowPrefilterLoss));
        OnPropertyChanged(nameof(ShowBucketDrainOption));
        OnPropertyChanged(nameof(ShowNeuralSeedsOption));
        OnPropertyChanged(nameof(ShowAutoTrainerStats));
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(WorkerDrawerToggleLabel));
        OnPropertyChanged(nameof(ShowClusterMap));
        OnPropertyChanged(nameof(ShowAuditView));
        OnPropertyChanged(nameof(ShowDiscoverOverview));
        if (value) RefreshDiscoverBucketsFromDiskAsync().FireAndForget(msg => LastLogLine = msg, "DiscoverBuckets");
        UpdateFilterPreview();
    }

    private async Task RefreshDiscoverBucketsFromDiskAsync()
    {
        long seq = ++_discoverDiskSeq;
        if (string.IsNullOrWhiteSpace(OutputPath))
        {
            DiscoverBucketSummaryText = Loc.Instance["ForgeDiscoverNoTarget"];
            DiscoverBuckets.Clear();
            return;
        }
        string outPath = OutputPath;
        string bPath = SidFontBucketStore.GetDefaultBucketPath(outPath);
        if (!File.Exists(bPath))
        {
            DiscoverBucketSummaryText = Loc.Instance["ForgeDiscoverNoSeedsHint"];
            DiscoverBuckets.Clear();
            return;
        }
        try
        {
            var (stats, summaries) = await Task.Run(() =>
            {
                var store = SidFontBucketStore.LoadOrCreate(outPath);
                return (store.GetStats(0), store.GetInstrumentSummaries());
            });
            if (_disposed || seq != _discoverDiskSeq)
                return;
            ApplyDiscoverSummaries(stats, summaries);
        }
        catch (Exception ex)
        {
            if (_disposed || seq != _discoverDiskSeq)
                return;
            DiscoverBucketSummaryText = Loc.Format("ForgeDiscoverReadError", ex.Message);
        }
    }

    private void ApplyDiscoverSummaries(DiscoverBucketStats stats, IReadOnlyList<DiscoverInstrumentBucketSummary>? summaries)
    {
        double kb = stats.FileBytes / 1024.0;
        DiscoverBucketSummaryText = Loc.Format(
            "ForgeDiscoverSummary",
            stats.BucketsWithAny, stats.BucketsFull, stats.TotalActiveHits, stats.ConsumedHashCount, kb);
        if (summaries is null)
            return;
        _lastDiscoverSummaries.Clear();
        _lastDiscoverSummaries.AddRange(summaries);
        RebuildDiscoverBucketTiles();
    }

    private int GetExpectedMelodicCellsPerInst()
    {
        int r = (RegLow ? 1 : 0) + (RegMid ? 1 : 0) + (RegHigh ? 1 : 0);
        int d = (DurShort ? 1 : 0) + (DurLong ? 1 : 0) + (DurSustained ? 1 : 0);
        int v = (VelSoft ? 1 : 0) + (VelMid ? 1 : 0) + (VelHard ? 1 : 0);
        return Math.Max(1, Math.Max(1, r) * Math.Max(1, d) * Math.Max(1, v));
    }

    private void RebuildDiscoverBucketTiles()
    {
        IEnumerable<DiscoverInstrumentBucketSummary> ordered = DiscoverSortModeIndex switch
        {
            1 => _lastDiscoverSummaries.OrderBy(s => float.IsFinite(s.BestScore) ? s.BestScore : float.MaxValue).ThenBy(s => s.EntryId, StringComparer.Ordinal),
            2 => _lastDiscoverSummaries.OrderByDescending(s => s.ActiveSeeds).ThenBy(s => s.BestScore),
            3 => _lastDiscoverSummaries.OrderByDescending(s => s.RingModSeeds).ThenBy(s => s.BestScore),
            _ => _lastDiscoverSummaries.OrderBy(s => s.EntryId, StringComparer.Ordinal),
        };
        var nextData = new List<(string EntryId, string Name, string FillText, double Pct, IBrush Color, string Badge, bool HasBadge, int ActiveSeeds, float BestScore, int Rm)>(_lastDiscoverSummaries.Count);
        foreach (var s in ordered)
        {
            string name = s.EntryId;
            if (s.EntryId.StartsWith("gm:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(s.EntryId.AsSpan(3), out int prog) &&
                prog >= 0 && prog < SidFontGmCatalog.MelodicNames.Length)
            {
                name = $"{prog:D3} {SidFontGmCatalog.MelodicNames[prog]}";
            }
            else if (s.EntryId.StartsWith("perc:", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(s.EntryId.AsSpan(5), out int note))
            {
                name = $"PERC {note:D2} {SidFontGmCatalog.GetPercussionName(note)}";
            }
            else if (s.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase))
            {
                name = $"CMB {s.EntryId[6..]}";
            }
            int expectedCells = s.EntryId.StartsWith("perc:", StringComparison.OrdinalIgnoreCase)
                ? Math.Max(1, s.BucketCount)
                : Math.Max(s.BucketCount, GetExpectedMelodicCellsPerInst());
            double pct = Math.Clamp(100.0 * s.ActiveSeeds / (expectedCells * 128.0), 0.0, 100.0);
            IBrush color = s.FullBuckets >= expectedCells
                ? DiscoverBrushFull
                : (pct >= 50.0 ? DiscoverBrushHalf : (s.ActiveSeeds > 0 ? DiscoverBrushLow : DiscoverBrushEmpty));
            string bestStr = float.IsFinite(s.BestScore) ? $"★{s.BestScore.ToString("F2", Loc.Instance.CurrentCulture)}" : "—";
            string mvTile = (s.Multi2vSeeds > 0 || s.Multi3vSeeds > 0)
                ? $" · 2V:{s.Multi2vSeeds} 3V:{s.Multi3vSeeds}"
                : "";
            nextData.Add((
                s.EntryId,
                name,
                $"{s.ActiveSeeds} Seeds ({s.BucketCount}) · {bestStr}{mvTile}",
                pct,
                color,
                s.RingModSeeds > 0 ? $"RM {s.RingModSeeds}" : "",
                s.RingModSeeds > 0,
                s.ActiveSeeds,
                s.BestScore,
                s.RingModSeeds));
        }

        // Update existing ViewModels in-place when EntryIds match to keep Avalonia containers & scroll intact
        bool sameOrder = DiscoverBuckets.Count == nextData.Count;
        if (sameOrder)
        {
            for (int i = 0; i < nextData.Count; i++)
            {
                if (!string.Equals(DiscoverBuckets[i].EntryId, nextData[i].EntryId, StringComparison.Ordinal))
                {
                    sameOrder = false;
                    break;
                }
            }
        }
        if (sameOrder)
        {
            for (int i = 0; i < nextData.Count; i++)
            {
                var d = nextData[i];
                var vm = DiscoverBuckets[i];
                vm.DisplayName = d.Name;
                vm.FillText = d.FillText;
                vm.FillPct = d.Pct;
                vm.BarColor = d.Color;
                vm.BadgeText = d.Badge;
                vm.HasBadge = d.HasBadge;
                vm.ActiveSeeds = d.ActiveSeeds;
                vm.BestScore = d.BestScore;
                vm.RingModSeeds = d.Rm;
            }
        }
        else
        {
            DiscoverBuckets.Clear();
            foreach (var d in nextData)
            {
                DiscoverBuckets.Add(new DiscoverBucketTileVm(
                    d.EntryId, d.Name, d.FillText, d.Pct, d.Color, d.Badge, d.HasBadge,
                    d.ActiveSeeds, d.BestScore, d.Rm));
            }
        }
    }
    partial void OnImproveAboveTextChanged(string value) => UpdateFilterPreview();
    partial void OnDeviationMinTextChanged(string value) => UpdateFilterPreview();
    partial void OnDeviationMetricIndexChanged(int value) => UpdateFilterPreview();
    public string GmPickerTitle => (!IncludeMelodic && !IncludeCombos && IncludeDrums)
        ? Loc.Instance["ForgeGmPickerDrumsTitle"]
        : ((!IncludeMelodic && IncludeCombos)
            ? Loc.Instance["ForgeGmPickerCombosTitle"]
            : Loc.Instance["ForgeGmPickerMelodicTitle"]);

    partial void OnIsGmPickerOpenChanged(bool value)
    {
        if (value) RebuildGmPickerItems();
    }

    partial void OnGmPickerSearchChanged(string value) => FilterGmPickerItems();

    partial void OnProgramFilterTextChanged(string value)
    {
        UpdateFilterPreview();
        if (IsGmPickerOpen && !_suppressPickerSync)
            SyncGmPickerSelectionFromText();
    }

    partial void OnIncludeMelodicChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditMelodicDims));
        OnPropertyChanged(nameof(MelodicDimsOpacity));
        OnPropertyChanged(nameof(ProgramFilterPlaceholder));
        OnPropertyChanged(nameof(GmPickerTitle));
        UpdateFilterPreview();
        if (IsGmPickerOpen) RebuildGmPickerItems();
    }

    partial void OnIncludeCombosChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditMelodicDims));
        OnPropertyChanged(nameof(MelodicDimsOpacity));
        OnPropertyChanged(nameof(ProgramFilterPlaceholder));
        OnPropertyChanged(nameof(GmPickerTitle));
        UpdateFilterPreview();
        if (IsGmPickerOpen) RebuildGmPickerItems();
    }

    partial void OnIncludeDrumsChanged(bool value)
    {
        OnPropertyChanged(nameof(GmPickerTitle));
        UpdateFilterPreview();
        if (IsGmPickerOpen) RebuildGmPickerItems();
    }
    partial void OnRegLowChanged(bool value) => UpdateFilterPreview();
    partial void OnRegMidChanged(bool value) => UpdateFilterPreview();
    partial void OnRegHighChanged(bool value) => UpdateFilterPreview();
    partial void OnDurShortChanged(bool value) => UpdateFilterPreview();
    partial void OnDurLongChanged(bool value) => UpdateFilterPreview();
    partial void OnDurSustainedChanged(bool value) => UpdateFilterPreview();
    partial void OnVelSoftChanged(bool value) => UpdateFilterPreview();
    partial void OnVelMidChanged(bool value) => UpdateFilterPreview();
    partial void OnVelHardChanged(bool value) => UpdateFilterPreview();
    partial void OnIncludeLegatoChanged(bool value) => UpdateFilterPreview();
    partial void OnWorkersChanged(int value) => SyncWorkerRows(value);

    private void SyncWorkerRows(int count)
    {
        int target = Math.Clamp(count, 1, 64);
        while (ActiveWorkers.Count < target)
            ActiveWorkers.Add(new ForgeWorkerVm(ActiveWorkers.Count));
        while (ActiveWorkers.Count > target && !ActiveWorkers[^1].IsActive)
            ActiveWorkers.RemoveAt(ActiveWorkers.Count - 1);

        string idleTxt = Loc.Instance["ForgeWorkerIdle"];
        string pausedTxt = Loc.Instance["ForgeWorkerPausedOverload"];
        int effectiveLimit = (_builder is not null && IsRunning && IsAutoWorkers) ? _builder.TargetWorkerLimit : target;
        for (int i = 0; i < ActiveWorkers.Count; i++)
        {
            var row = ActiveWorkers[i];
            if (!row.IsActive)
                row.CellLabel = (IsRunning && IsAutoWorkers && i >= effectiveLimit) ? pausedTxt : idleTxt;
        }
        SyncAuditWorkerGroups();
        OnPropertyChanged(nameof(WorkerDrawerToggleLabel));
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanEditMultispeed));
        OnPropertyChanged(nameof(CanEditMelodicDims));
        OnPropertyChanged(nameof(CanToggleDiscoverUnsupported));
        OnPropertyChanged(nameof(ShowAutoTrainerStats));
        OnPropertyChanged(nameof(ShowWorkerPanel));
        OnPropertyChanged(nameof(WorkerDrawerToggleLabel));
        UpdateTimerState();
        UpdateStatusBarText();
        if (!value)
            UpdateFilterPreview();
    }

    partial void OnIsPausedChanged(bool value)
    {
        OnPropertyChanged(nameof(PauseButtonLabel));
        UpdateStatusBarText();
    }

    [RelayCommand]
    private void ShowFullBank()
    {
        if (IsRunning) return;
        ShowRunSummary = false;
        PopulatePreviewFromLoadedSidFont();
    }

    partial void OnSf2PathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) && File.Exists(value) && string.IsNullOrWhiteSpace(_session.SoundFontPath))
            _session.SoundFontPath = value;
    }

    internal void MarkOutputPathAuto(string path) => _lastAutoOutputPath = path;

    public void RequestOpenWindow() => OpenWindowRequested?.Invoke();

    [ObservableProperty] private SidFontComboSpec? _pendingComboSpec;

    public bool HasPendingCombo => PendingComboSpec is not null;
    public string PendingComboBannerText => PendingComboSpec is { } c
        ? Loc.Format("ForgePendingComboBanner", c.Name, c.Layers.Count)
        : "";

    partial void OnPendingComboSpecChanged(SidFontComboSpec? value)
    {
        OnPropertyChanged(nameof(HasPendingCombo));
        OnPropertyChanged(nameof(PendingComboBannerText));
    }

    public void ClearPendingCombo() => PendingComboSpec = null;

    public void OpenForEntry(string? packPath, SidFontEntry entry)
    {
        if (entry.ComboLayers is { Count: >= 2 })
        {
            OpenForCombo(packPath, new SidFontComboSpec
            {
                Id = entry.Id,
                Name = entry.Name,
                Layers = entry.ComboLayers.ToList(),
            }, improve: true);
            return;
        }

        if (!IsRunning)
        {
            PendingComboSpec = null;
            if (string.IsNullOrWhiteSpace(Sf2Path) || !File.Exists(Sf2Path))
            {
                string resolved = ResolveInitialSf2Path();
                if (!string.IsNullOrWhiteSpace(resolved))
                    Sf2Path = resolved;
            }
            if (!string.IsNullOrWhiteSpace(packPath))
            {
                OutputPath = packPath;
                _lastAutoOutputPath = packPath;
            }

            IsImproveMode = true;
            ImproveAboveText = "0";

            if (entry.GmPercNote is int drumNote)
            {
                IncludeMelodic = false;
                IncludeCombos = false;
                IncludeDrums = true;
                ProgramFilterText = drumNote.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (entry.GmProgram is int gmProgram)
            {
                IncludeMelodic = true;
                IncludeCombos = false;
                IncludeDrums = false;
                ProgramFilterText = gmProgram.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (entry.Id.StartsWith("combo:", StringComparison.OrdinalIgnoreCase))
            {
                IncludeMelodic = false;
                IncludeCombos = true;
                IncludeDrums = false;
                ProgramFilterText = entry.Id;
            }
            else
            {
                IncludeMelodic = true;
                IncludeCombos = true;
                IncludeDrums = true;
                ProgramFilterText = "";
            }

            UpdateFilterPreview();
        }

        RequestOpenWindow();
    }

    public void OpenForCombo(string? packPath, SidFontComboSpec comboSpec, bool improve = false)
    {
        if (!IsRunning)
        {
            if (string.IsNullOrWhiteSpace(Sf2Path) || !File.Exists(Sf2Path))
            {
                string resolved = ResolveInitialSf2Path();
                if (!string.IsNullOrWhiteSpace(resolved))
                    Sf2Path = resolved;
            }
            if (!string.IsNullOrWhiteSpace(packPath))
            {
                OutputPath = packPath;
                _lastAutoOutputPath = packPath;
            }

            PendingComboSpec = comboSpec;
            if (improve)
            {
                IsImproveMode = true;
                ImproveAboveText = "0";
            }
            else
            {
                IsBuildMode = true;
            }
            IncludeMelodic = false;
            IncludeCombos = false;
            IncludeDrums = false;
            ProgramFilterText = "";
            SummaryText = Loc.Format("ForgeComboReadySummary", comboSpec.Name, comboSpec.Layers.Count);
            UpdateFilterPreview();
        }

        RequestOpenWindow();
    }

    public void SetWindowOpen(bool open)
    {
        _isWindowOpen = open;
        UpdateTimerState();
        if (open)
        {
            SampleTelemetryOnce();
            if (!IsRunning)
            {
                if (string.IsNullOrWhiteSpace(Sf2Path) || !File.Exists(Sf2Path))
                {
                    string resolved = ResolveInitialSf2Path();
                    if (!string.IsNullOrWhiteSpace(resolved))
                        Sf2Path = resolved;
                }
                SyncOutputPathFromLoadedSidFont();
                if (_tiles.Count == 0)
                    PopulatePreviewFromLoadedSidFont();
            }
        }
    }

    private void OnSidFontStackChanged()
    {
        if (!IsRunning)
            SyncOutputPathFromLoadedSidFont();
        RefreshTargetPackOptions();
    }

    private void SyncOutputPathFromLoadedSidFont()
    {
        if (_sidFont.LoadedPacks.Count == 0)
            return;
        int desiredMs = _sidFont.EffectiveMultispeed;
        var matched = _sidFont.LoadedPacks.FirstOrDefault(p => p.Multispeed == desiredMs && !string.IsNullOrWhiteSpace(p.Path))
                      ?? _sidFont.LoadedPacks.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Path));
        if (matched is null)
            return;
        string loadedPath = matched.Path;
        if (string.IsNullOrWhiteSpace(OutputPath) || string.Equals(OutputPath, _lastAutoOutputPath, StringComparison.OrdinalIgnoreCase))
        {
            OutputPath = loadedPath;
            _lastAutoOutputPath = loadedPath;
        }
    }

    private void PopulatePreviewFromLoadedSidFont()
    {
        if (_sidFont.CategoryGroups.Count == 0) return;
        _tiles.Clear();
        int idx = 0;
        foreach (var grp in _sidFont.CategoryGroups)
        {
            foreach (var item in grp.Entries)
            {
                bool isDrum = item.Entry.GmPercNote is not null || string.Equals(item.Category, "Drums", StringComparison.OrdinalIgnoreCase);
                int? gmNum = isDrum ? item.Entry.GmPercNote : item.Entry.GmProgram;
                float? entryMedian = SidFontDeviationHelper.ComputeEntryMedianLoss(item.Entry);
                foreach (var cell in item.Entry.Cells)
                {
                    float? bestLoss = cell.Tiers.Count > 0 ? cell.Tiers.Min(t => t.Loss) : null;
                    float outlierDev = SidFontDeviationHelper.ComputeOutlierDeviation(item.Entry, cell, entryMedian);
                    _tiles.Add(new ForgeClusterTile
                    {
                        Index = idx++,
                        EntryId = item.Id,
                        EntryName = item.Name,
                        GmNumber = gmNum,
                        IsDrum = isDrum,
                        Category = item.Category,
                        CellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation),
                        State = ForgeTileVisualState.Done,
                        BestLoss = bestLoss,
                        DeviationMaxDelta = outlierDev,
                        DeviationAliasDelta = 0f,
                        DeviationOutlierDelta = outlierDev,
                        TotalRestarts = cell.TotalRestarts,
                    });
                }
                if (item.Entry.Aliases is { Count: > 0 })
                {
                    foreach (var kv in item.Entry.Aliases)
                    {
                        bool isSilent = kv.Value.IsSilentProbe;
                        float aliasDev = isSilent ? 0f : SidFontDeviationHelper.ComputeAliasDeviation(item.Entry, kv.Value);
                        _tiles.Add(new ForgeClusterTile
                        {
                            Index = idx++,
                            EntryId = item.Id,
                            EntryName = item.Name,
                            GmNumber = gmNum,
                            IsDrum = isDrum,
                            Category = item.Category,
                            CellKey = kv.Key,
                            State = isSilent ? ForgeTileVisualState.Skipped : ForgeTileVisualState.Aliased,
                            BestLoss = isSilent ? null : kv.Value.EvalLoss,
                            DeviationMaxDelta = aliasDev,
                            DeviationAliasDelta = aliasDev,
                            DeviationOutlierDelta = 0f,
                            AliasReason = kv.Value.Reason,
                            TotalRestarts = kv.Value.TotalRestarts,
                        });
                    }
                }
            }
        }
        if (_tiles.Count > 0)
        {
            TotalCount = _tiles.Count;
            CompletedCount = _tiles.Count;
            SummaryText = Loc.Format("ForgeBankLoadedSummary", _tiles.Count);
            TilesReplaced?.Invoke(_tiles);
        }
        UpdateFilterPreview();
    }

    public void NotifyTileClicked(ForgeClusterTile tile)
    {
        if (tile.State is ForgeTileVisualState.Done or ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved or ForgeTileVisualState.Worsened or ForgeTileVisualState.Aliased)
            InspectTileRequested?.Invoke(OutputPath, Sf2Path, tile.EntryId, tile.CellKey);
    }

    public void InspectSummaryCell(ForgeSummaryCellItem item) =>
        InspectTileRequested?.Invoke(OutputPath, Sf2Path, item.EntryId, item.CellKey);

    public void OpenSummaryInTester()
    {
        var first = LastRunSummary?.BestCells.FirstOrDefault();
        if (first is not null)
            InspectTileRequested?.Invoke(OutputPath, Sf2Path, first.EntryId, first.CellKey);
        else if (_tiles.FirstOrDefault(t => t.State is ForgeTileVisualState.Done or ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved or ForgeTileVisualState.Worsened or ForgeTileVisualState.Aliased) is { } any)
            InspectTileRequested?.Invoke(OutputPath, Sf2Path, any.EntryId, any.CellKey);
    }

    public void DismissRunSummary()
    {
        ShowRunSummary = false;
        UpdateFilterPreview();
    }

    private float ParseDeviationMin()
    {
        return float.TryParse(DeviationMinText?.Replace(',', '.'),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float dm)
            ? Math.Max(0f, dm) : 0f;
    }

    private float? GetTileDeviation(ForgeClusterTile t) => DeviationMetricIndex switch
    {
        SidFontDeviationHelper.MetricAliasOnly => t.DeviationAliasDelta,
        SidFontDeviationHelper.MetricOutlierOnly => t.DeviationOutlierDelta,
        _ => t.DeviationMaxDelta,
    };

    private (List<string> Regs, List<string> Durs, List<string> Vels, int[]? Progs, string[]? ComboIds, int[]? Drums, float ImproveAbove, float TargetLoss) ResolveScopeFilters()
    {
        var regs = new List<string>(3);
        if (RegLow) regs.Add("low");
        if (RegMid) regs.Add("mid");
        if (RegHigh) regs.Add("high");
        if (regs.Count == 0) regs.Add("mid");

        var durs = new List<string>(3);
        if (DurShort) durs.Add("short");
        if (DurLong) durs.Add("long");
        if (DurSustained) durs.Add("sustained");
        if (durs.Count == 0) durs.Add("long");

        var vels = new List<string>(3);
        if (VelSoft) vels.Add("soft");
        if (VelMid) vels.Add("mid");
        if (VelHard) vels.Add("hard");
        if (vels.Count == 0) vels.Add("mid");

        bool hasRangeFilter = !string.IsNullOrWhiteSpace(ProgramFilterText);
        var (parsedProgs, parsedCombos) = ParseMelodicAndComboFilter(ProgramFilterText);
        int[]? progs = IncludeMelodic ? parsedProgs : [];
        string[]? comboIds = IncludeCombos ? parsedCombos : [];
        int[]? drums = IncludeDrums
            ? ((!IncludeMelodic && !IncludeCombos) ? ParseRangeFilter(ProgramFilterText, SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote) : (hasRangeFilter ? [] : null))
            : [];
        float improveAbove = float.TryParse(ImproveAboveText?.Replace(',', '.'),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float ia)
            ? Math.Max(0f, ia) : 0f;
        float targetLoss = float.TryParse(TargetLossText?.Replace(',', '.'),
            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float tl)
            ? Math.Max(0f, tl) : 0f;

        return (regs, durs, vels, progs, comboIds, drums, improveAbove, targetLoss);
    }

    private void UpdateFilterPreview()
    {
        if (IsRunning) return;

        var (regs, durs, vels, progs, comboIds, drums, improveAbove, _) = ResolveScopeFilters();
        var regSet = new HashSet<string>(regs, StringComparer.OrdinalIgnoreCase);
        var durSet = new HashSet<string>(durs, StringComparer.OrdinalIgnoreCase);
        var velSet = new HashSet<string>(vels, StringComparer.OrdinalIgnoreCase);
        HashSet<int>? progSet = progs is not null ? [.. progs] : null;
        HashSet<string>? comboSet = comboIds is not null ? new(comboIds, StringComparer.OrdinalIgnoreCase) : null;
        HashSet<int>? drumSet = drums is not null ? [.. drums] : null;

        int matchedCells = 0;
        var matchedMelodicIds = new HashSet<string>(StringComparer.Ordinal);
        var matchedDrumIds = new HashSet<string>(StringComparer.Ordinal);
        int maxR = IsImproveMode ? Math.Max(0, MaxRestarts) : 0;
        float deviationMin = ShowDeviationFilter ? ParseDeviationMin() : 0f;

        bool isNarrowingFilter = IsImproveMode
            || IsAutoTrainerMode
            || !IncludeMelodic
            || !IncludeCombos
            || !IncludeDrums
            || !string.IsNullOrWhiteSpace(ProgramFilterText)
            || !RegLow || !RegMid || !RegHigh
            || !DurShort || !DurLong || DurSustained
            || VelSoft || !VelMid || VelHard || IncludeLegato;

        int distinctCombosInBank = 0;
        var seenBankComboIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _tiles)
        {
            bool isCombo = t.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase);
            if (isCombo && seenBankComboIds.Add(t.EntryId))
                distinctCombosInBank++;

            int? gmNum = t.GmNumber ?? TryParseGmNumber(t.EntryId);
            bool typeMatch = t.IsDrum ? IncludeDrums : (isCombo ? IncludeCombos : IncludeMelodic);
            bool gmMatch = t.IsDrum
                ? (drumSet is null || (gmNum.HasValue && drumSet.Contains(gmNum.Value)))
                : (isCombo
                    ? (comboSet is null || comboSet.Contains(t.EntryId))
                    : (progSet is null || (gmNum.HasValue && progSet.Contains(gmNum.Value))));

            bool dimMatch = true;
            if (!t.IsDrum)
            {
                string[] parts = t.CellKey.Split('/');
                if (parts.Length >= 3)
                {
                    bool artOk = parts.Length < 4 || !string.Equals(parts[3], "legato", StringComparison.OrdinalIgnoreCase) || IncludeLegato;
                    dimMatch = regSet.Contains(parts[0]) && durSet.Contains(parts[1]) && velSet.Contains(parts[2]) && artOk;
                }
            }

            bool improveMatch = !IsImproveMode
                || ((!t.BestLoss.HasValue || t.BestLoss.Value > improveAbove) && (maxR <= 0 || t.TotalRestarts < maxR));
            bool deviationMatch = deviationMin <= 0f
                || (GetTileDeviation(t) is { } td && td > deviationMin);

            bool matched = typeMatch && gmMatch && dimMatch && improveMatch && deviationMatch;
            bool keepBrightResult = ShowRunSummary;
            t.IsFilterMatched = keepBrightResult || matched;
            t.IsFilterPreviewHighlighted = !keepBrightResult && matched && isNarrowingFilter;
            if (matched)
            {
                matchedCells++;
                if (t.IsDrum) matchedDrumIds.Add(t.EntryId);
                else matchedMelodicIds.Add(t.EntryId);
            }
        }

        if (IsImproveMode || IsReevaluateMode || IsAutoTrainerMode)
        {
            string suffix = IsReevaluateMode
                ? Loc.Instance["ForgeReevalSuffix"]
                : (IsAutoTrainerMode ? Loc.Instance["ForgeAutoTrainerSuffix"] : "");
            FilterMatchSummary = _tiles.Count == 0
                ? Loc.Instance["ForgeMatchesNoBank"]
                : Loc.Format(_tiles.Count == 1 ? "ForgeMatchesSummarySingular" : "ForgeMatchesSummary", matchedCells, _tiles.Count, matchedMelodicIds.Count, matchedDrumIds.Count, suffix);
        }
        else
        {
            int targetProgs = (IncludeMelodic ? (progs?.Length ?? 128) : 0)
                + (IncludeCombos ? (comboIds?.Length ?? distinctCombosInBank) : 0);
            int targetDrums = IncludeDrums ? (drums?.Length ?? SidFontGmCatalog.PercussionNames.Length) : 0;
            int velsPerCombo = vels.Count + (IncludeLegato ? 1 : 0);
            int targetCells = targetProgs * regs.Count * durs.Count * velsPerCombo + targetDrums;
            FilterMatchSummary = _tiles.Count > 0
                ? Loc.Format(targetCells == 1 ? "ForgeScopeSummaryWithBankSingular" : "ForgeScopeSummaryWithBank", targetCells, targetProgs, targetDrums, matchedCells)
                : Loc.Format(targetCells == 1 ? "ForgeScopeSummarySingular" : "ForgeScopeSummary", targetCells, targetProgs, targetDrums);
        }

        TilesUpdated?.Invoke();
    }

    public async Task StartAsync()
    {
        if (IsRunning) return;

        string sf2 = (Sf2Path ?? "").Trim();
        string outPath = (OutputPath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(sf2) || !File.Exists(sf2))
        {
            SummaryText = Loc.Instance["ForgeErrSelectSf2"];
            return;
        }
        if (string.IsNullOrWhiteSpace(outPath))
        {
            outPath = ResolveInitialOutputPath();
            OutputPath = outPath;
        }

        var (regs, durs, vels, progs, comboIds, drums, improveAbove, targetLoss) = ResolveScopeFilters();

        var effort = EffortIndex switch
        {
            0 => AutotuneEffort.Draft,
            1 => AutotuneEffort.Normal,
            3 => AutotuneEffort.Master,
            _ => AutotuneEffort.Studio,
        };

        var options = new SidFontBuildOptions
        {
            Sf2Path = sf2,
            OutputPath = outPath,
            Chip = ChipOptions[Math.Clamp(ChipIndex, 0, ChipOptions.Length - 1)],
            Multispeed = IndexToMultispeed(MultispeedIndex),
            Programs = progs,
            IncludeMelodic = IncludeMelodic,
            Combos = PendingComboSpec is not null ? [PendingComboSpec] : null,
            IncludeCombos = IncludeCombos,
            ComboIds = comboIds,
            Drums = drums,
            IncludeDrums = IncludeDrums,
            Registers = [.. regs],
            Durations = [.. durs],
            Velocities = [.. vels],
            Legato = IncludeLegato && !IsDiscoverMode,
            Effort = effort,
            Restarts = Math.Clamp(Restarts, 1, 128),
            MaxRestarts = IsImproveMode ? Math.Max(0, MaxRestarts) : 0,
            CrossSid = CrossSid,
            SameChipMultiVoice = SameChipMultiVoice || IsMultiVoiceMode,
            OnlyMultiVoiceCandidates = IsMultiVoiceMode,
            Compact = Compact,
            DetectMelodicGhostHits = DetectMelodicGhostHits,
            Improve = IsImproveMode || IsMultiVoiceMode || IsAutoTrainerMode,
            Reevaluate = IsReevaluateMode,
            ImproveAbove = (IsImproveMode || IsAutoTrainerMode) ? improveAbove : 0f,
            DeviationMin = ShowDeviationFilter ? ParseDeviationMin() : 0f,
            DeviationMetric = Math.Clamp(DeviationMetricIndex, 0, 2),
            AutoTrainer = IsAutoTrainerMode,
            BucketDrainOnly = BucketDrainOnly && ShowBucketDrainOption,
            UseNeuralSeeds = UseNeuralSeeds && !(BucketDrainOnly && ShowBucketDrainOption),
            Discover = IsDiscoverMode,
            DiscoverContinueWhenFull = DiscoverContinueWhenFull,
            DiscoverPatchesPerRegister = Math.Clamp(DiscoverPatchBudgetIndex, 0, 4) switch
            {
                0 => 32768,
                1 => 131072,
                2 => 524288,
                3 => 2097152,
                _ => 0,
            },
            TargetLoss = targetLoss,
            Resume = File.Exists(outPath) && !IsImproveMode && !IsReevaluateMode && !IsMultiVoiceMode && !IsAutoTrainerMode && !IsDiscoverMode,
            Workers = Math.Clamp(Workers, 1, 24),
            DynamicWorkers = IsAutoWorkers,
            MaxDynamicWorkers = Math.Clamp(Environment.ProcessorCount, 4, 24),
            IntraThreads = 1,
            IncludeVisuals = true,
        };

        _cts = new CancellationTokenSource();
        var builder = new SidFontBuilderService();
        _builder = builder;
        _pausedByPlayback = false;
        _workerToSlot.Clear();
        _slotToTileIndex.Clear();
        _entryCache.Clear();
        _runSampleCount = 0;
        _runGpuUtilSum = 0;
        _runCpuUtilSum = 0;
        _runPeakGpuTemp = 0;
        _runPeakGpuWatts = 0;
        _runHadGpu = false;
        _autoTrainerRuns = 0;
        _autoTrainerImproved = 0;
        AutoTrainerStatsText = "";
        AutoTrainerHitRatePct = 0;
        AutoTrainerHitRateText = "0 %";
        AutoTrainerMedianRangeText = "—";
        _autoTrainerMedianHistory.Clear();
        AutoTrainerMedianPoints = [];
        AutoTrainerTopGains.Clear();
        AutoTrainerRecentGains.Clear();
        ResetAuditTelemetry();
        ShowRunSummary = false;
        OnPropertyChanged(nameof(ShowAutoTrainerStats));
        CompletedCount = 0;
        TotalCount = 0;
        ProgressPercent = 0;
        IsPaused = false;
        IsRunning = true;
        SummaryText = Loc.Instance["ForgePlanning"];

        builder.OnPlanReady += slots => Dispatcher.UIThread.Post(() => { if (!_disposed) HandlePlanReady(slots); });
        builder.OnCellStarted += (slotIdx, workerId, entryId, cellKey) =>
            Dispatcher.UIThread.Post(() => { if (!_disposed) HandleCellStarted(slotIdx, workerId, entryId, cellKey); });
        builder.OnWorkerPassChanged += (workerId, pass, total, bestSoFar) =>
            Dispatcher.UIThread.Post(() => { if (!_disposed) HandleWorkerPassChanged(workerId, pass, total, bestSoFar); });
        builder.OnCellCompleted += (slotIdx, workerId, entryId, cellKey, state, bestLoss, aliasReason, wasImproved, totalRestarts) =>
            Dispatcher.UIThread.Post(() => { if (!_disposed) HandleCellCompleted(slotIdx, workerId, state, bestLoss, aliasReason, wasImproved, totalRestarts); });
        builder.OnInstrumentCompleted += (entryId, entryName, bestLoss, completedCells, path) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                string toast = Loc.Format("ForgeInstrumentFinishedToast", entryName, completedCells, bestLoss);
                InstrumentFinished?.Invoke(toast, path, sf2);
            });
        builder.OnEntryUpdated += (path, entry, visuals) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _entryCache[entry.Id] = entry;
                SyncEntryTiles(entry);
                EntryUpdated?.Invoke(path, entry, visuals);
            });
        builder.OnWorkerStageChanged += (workerId, label, stageText) =>
            Dispatcher.UIThread.Post(() => { if (!_disposed) HandleWorkerStageChanged(workerId, label, stageText); });
        builder.OnMutation += ev => Dispatcher.UIThread.Post(() => { if (!_disposed) HandleMutation(ev); });
        builder.OnLog += line => Dispatcher.UIThread.Post(() => { if (!_disposed) LastLogLine = line; });
        builder.OnAutoTrainerWorkerAssigned += (workerId, reason) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || workerId < 0 || workerId >= ActiveWorkers.Count) return;
                ActiveWorkers[workerId].AutoTrainerReason = reason;
            });
        builder.DiscoverProgress += p =>
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                int tot = Math.Max(1, p.Stats.TotalTargetBuckets);
                double fillPct = Math.Clamp(100.0 * p.Stats.TotalActiveHits / (tot * 128.0), 0.0, 100.0);
                double kb = p.Stats.FileBytes / 1024.0;
                int regCount = (RegLow ? 1 : 0) + (RegMid ? 1 : 0) + (RegHigh ? 1 : 0);
                long budgetPerReg = Math.Clamp(DiscoverPatchBudgetIndex, 0, 4) switch
                {
                    0 => 32768L,
                    1 => 131072L,
                    2 => 524288L,
                    3 => 2097152L,
                    _ => 0L,
                };
                int activeRegCount = (IncludeMelodic ? Math.Max(1, regCount) : 0) + (IncludeDrums ? 1 : 0);
                long totalBudget = budgetPerReg > 0 ? budgetPerReg * Math.Max(1, activeRegCount) : 0L;
                ProgressPercent = totalBudget > 0
                    ? Math.Clamp(100.0 * p.PatchesEvaluated / totalBudget, 0.0, 100.0)
                    : fillPct;
                string multiPart = (p.Stats.Multi2vHits > 0 || p.Stats.Multi3vHits > 0)
                    ? $" · 2V: {p.Stats.Multi2vHits} · 3V: {p.Stats.Multi3vHits}"
                    : "";
                SummaryText = Loc.Format(
                    "ForgeDiscoverProgress",
                    p.CurrentRegister, p.Stats.BucketsFull, tot, fillPct, p.PatchesPerSec);
                LastLogLine = Loc.Format(
                    "ForgeDiscoverProgressLog",
                    p.Stats.TotalActiveHits, multiPart, p.Stats.ConsumedHashCount, kb);
                ApplyDiscoverSummaries(p.Stats, p.InstrumentSummaries);
            });
        builder.OnAutoTrainerStats += st =>
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                var culture = Loc.Instance.CurrentCulture;
                OnPropertyChanged(nameof(ShowAutoTrainerStats));
                int hitPct = st.TotalRuns > 0 ? (int)Math.Round(100.0 * st.ImprovedRuns / st.TotalRuns) : 0;
                AutoTrainerHitRatePct = hitPct;
                AutoTrainerHitRateText = $"{st.ImprovedRuns}/{st.TotalRuns} ({hitPct} %)";
                float meanDelta = st.CurrentMeanLoss - st.InitialMeanLoss;
                AutoTrainerMedianRangeText = string.Format(culture, "{0:F2} → {1:F2} ({2:+0.00;-0.00;0.00})", st.InitialMeanLoss, st.CurrentMeanLoss, meanDelta);
                string topStr = st.BestHitLabel is { Length: > 0 }
                    ? string.Format(culture, " · Top: {0} (-{1:F2})", st.BestHitLabel, st.BestHitGain)
                    : "";
                AutoTrainerStatsText = Loc.Format(
                    "ForgeAutoTrainerStats",
                    st.TotalRuns, st.ImprovedRuns, hitPct,
                    st.InitialMeanLoss, st.CurrentMeanLoss, meanDelta,
                    st.CurrentMedianLoss, st.TotalGain,
                    st.CooldownCount, st.AliasBreaks, st.Ripples, st.MvEscalations, topStr);

                if (float.IsFinite(st.CurrentMeanLoss))
                {
                    _autoTrainerMedianHistory.Add(st.CurrentMeanLoss);
                    if (_autoTrainerMedianHistory.Count > 48)
                        _autoTrainerMedianHistory.RemoveAt(0);
                    AutoTrainerMedianPoints = BuildSparklinePoints(_autoTrainerMedianHistory, 174.0, 32.0);
                }

                for (int i = 0; i < st.TopGains.Count; i++)
                {
                    var h = st.TopGains[i];
                    string lbl = h.EntryId.StartsWith("perc:", StringComparison.OrdinalIgnoreCase)
                        ? h.EntryName
                        : $"{h.EntryName} · {h.CellKey}";
                    var next = new ForgeSummaryCellItem(h.EntryId, h.CellKey, lbl, string.Format(culture, "-{0:F2} ({1:F2})", h.Gain, h.NewLoss));
                    if (i < AutoTrainerTopGains.Count)
                    {
                        if (!Equals(AutoTrainerTopGains[i], next)) AutoTrainerTopGains[i] = next;
                    }
                    else
                    {
                        AutoTrainerTopGains.Add(next);
                    }
                }
                while (AutoTrainerTopGains.Count > st.TopGains.Count)
                    AutoTrainerTopGains.RemoveAt(AutoTrainerTopGains.Count - 1);

                for (int i = 0; i < st.RecentGains.Count; i++)
                {
                    var h = st.RecentGains[i];
                    string lbl = h.EntryId.StartsWith("perc:", StringComparison.OrdinalIgnoreCase)
                        ? $"{h.EntryName} [{h.Reason}]"
                        : $"{h.EntryName} · {h.CellKey} [{h.Reason}]";
                    string gainTxt = h.Gain >= 0.005f
                        ? string.Format(culture, "-{0:F2}", h.Gain)
                        : (h.Gain > 0f ? string.Format(culture, "-{0:F3}", h.Gain) : "Tier ▲");
                    var next = new ForgeSummaryCellItem(h.EntryId, h.CellKey, lbl, gainTxt);
                    if (i < AutoTrainerRecentGains.Count)
                    {
                        if (!Equals(AutoTrainerRecentGains[i], next)) AutoTrainerRecentGains[i] = next;
                    }
                    else
                    {
                        AutoTrainerRecentGains.Add(next);
                    }
                }
                while (AutoTrainerRecentGains.Count > st.RecentGains.Count)
                    AutoTrainerRecentGains.RemoveAt(AutoTrainerRecentGains.Count - 1);
            });

        try
        {
            var summary = await Task.Run(() => builder.RunAsync(options, _cts.Token), _cts.Token);
            if (IsDiscoverMode)
            {
                SummaryText = summary.Cancelled
                    ? Loc.Format("ForgeDiscoverCancelled", summary.ComputedCells, summary.ElapsedSec)
                    : Loc.Format("ForgeDiscoverDone", summary.ComputedCells, summary.ElapsedSec);
            }
            else
            {
                SummaryText = summary.Cancelled
                    ? Loc.Format("ForgeRunCancelledSummary", summary.ComputedCells, summary.ElapsedSec)
                    : Loc.Format("ForgeRunDoneSummary", summary.ComputedCells, summary.SkippedCells, summary.ElapsedSec);
                LastRunSummary = BuildRunSummary(summary);
                ShowRunSummary = true;
#if DEBUG
                if (!summary.Cancelled && !string.IsNullOrWhiteSpace(options.OutputPath) && File.Exists(options.OutputPath))
                {
                    string builtOutPath = options.OutputPath;
                    string? devUnpackWarn = await Task.Run(() =>
                    {
                        var builtFile = SidFontArchive.Load(builtOutPath, loadAllProfiles: true);
                        return TryAutoUnpackDevSidFont(builtOutPath, builtFile);
                    });
                    if (!string.IsNullOrWhiteSpace(devUnpackWarn))
                        LastLogLine = devUnpackWarn;
                }
#endif
            }
        }
        catch (OperationCanceledException)
        {
            SummaryText = Loc.Instance["ForgeCancelled"];
        }
        catch (Exception ex)
        {
            SummaryText = Loc.Format("ForgeErrorPrefix", ex.Message);
            LastLogLine = ex.Message;
        }
        finally
        {
            _builder = null;
            builder.Dispose();
            _cts?.Dispose();
            _cts = null;
            if (!_disposed)
            {
                IsRunning = false;
                IsPaused = false;
                OnPropertyChanged(nameof(ShowAutoTrainerStats));
                foreach (var w in ActiveWorkers)
                {
                    w.IsActive = false;
                    w.CellLabel = Loc.Instance["ForgeWorkerIdle"];
                    w.StageText = "—";
                    w.SubPercent = 0;
                    w.StageIndex = -1;
                    w.StageFill = 0;
                    w.LossText = "—";
                }
                UpdateStatusBarText();
            }
        }
    }

    private static string BuildDerivedPackName(
        string sf2Path,
        SidFontManifest sourceManifest,
        string chip,
        int multispeed,
        string fallbackOutPath)
    {
        string sf2Stem = !string.IsNullOrWhiteSpace(sf2Path)
            ? Path.GetFileNameWithoutExtension(sf2Path)
            : !string.IsNullOrWhiteSpace(sourceManifest.SourceSf2?.FileName)
                ? Path.GetFileNameWithoutExtension(sourceManifest.SourceSf2.FileName)
                : "";
        if (!string.IsNullOrWhiteSpace(sf2Stem))
            return $"ChipForge {sf2Stem} (MOS {chip}, {multispeed}x)";
        return Path.GetFileNameWithoutExtension(fallbackOutPath);
    }

    public async Task SyncFromBaseAsync(string basePath)
    {
        if (IsRunning || string.IsNullOrWhiteSpace(basePath) || !File.Exists(basePath))
            return;

        string outPath = (OutputPath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(outPath))
        {
            outPath = ResolveInitialOutputPath();
            OutputPath = outPath;
        }

        string sf2 = (Sf2Path ?? "").Trim();
        string selectedChip = ChipOptions[Math.Clamp(ChipIndex, 0, ChipOptions.Length - 1)];
        int selectedMs = IndexToMultispeed(MultispeedIndex);

        IsRunning = true;
        ShowRunSummary = false;
        TotalCount = 0;
        CompletedCount = 0;
        ProgressPercent = 0;
        SummaryText = Loc.Instance["ForgeSyncRunning"];
        LastLogLine = Path.GetFileName(basePath);

        try
        {
            int effectiveTargetMs = selectedMs;
#if DEBUG
            string? devUnpackWarn = null;
#endif
            var result = await Task.Run(() =>
            {
                SidFontFile baseFont = SidFontArchive.Load(basePath);
                if (!File.Exists(outPath) && effectiveTargetMs <= baseFont.Manifest.Multispeed)
                {
                    effectiveTargetMs = baseFont.Manifest.Multispeed == 1 ? 2 : 4;
                }

                SidFontFile targetFont = File.Exists(outPath)
                    ? SidFontArchive.Load(outPath, profile: SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs), loadAllProfiles: true)
                    : new SidFontFile
                    {
                        Manifest = new SidFontManifest
                        {
                            FormatVersion = SidFontArchive.FormatVersion,
                            Id = Path.GetFileNameWithoutExtension(outPath),
                            Name = BuildDerivedPackName(sf2, baseFont.Manifest, selectedChip, effectiveTargetMs, outPath),
                            PrimaryChip = selectedChip,
                            Multispeed = effectiveTargetMs,
                            DefaultProfile = SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs),
                            Profiles = [SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs)],
                            Author = "ChipForge",
                        },
                        Bank = new SidFontBank(),
                        ActiveProfile = SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs),
                    };

                int targetMs = targetFont.GetActiveMultispeed();
                int baseMs = baseFont.GetActiveMultispeed();
                string targetChip = SidFontManifest.ParseProfileKey(targetFont.ResolveActiveProfile()).Chip;
                if (targetMs <= baseMs)
                    return (SyncResult: (SidFontCascadeSyncResult?)null, Error: Loc.Format("ForgeSyncMultispeedError", targetMs, baseMs));

                Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?>? reevaluator =
                    !string.IsNullOrWhiteSpace(sf2) && File.Exists(sf2)
                        ? SidFontBuilderService.CreateCascadeReevaluator(
                            sf2,
                            targetChip,
                            targetMs)
                        : null;

                var syncResult = SidFontCascadeSync.SyncFromLowerMultispeed(
                    baseFont,
                    targetFont,
                    reevaluator,
                    onProgress: (done, total, entryName) => Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed) return;
                        TotalCount = total;
                        CompletedCount = done;
                        ProgressPercent = total > 0 ? 100.0 * done / total : 0.0;
                        LastLogLine = $"{done}/{total} · {entryName}";
                    }),
                    maxDegreeOfParallelism: Math.Max(1, Workers));
                SidFontArchive.Save(outPath, syncResult.File);
#if DEBUG
                devUnpackWarn = TryAutoUnpackDevSidFont(outPath, syncResult.File);
#endif
                return (SyncResult: (SidFontCascadeSyncResult?)syncResult, Error: (string?)null);
            });

            if (result.Error is not null || result.SyncResult is null)
            {
                SummaryText = Loc.Format("ForgeErrorPrefix", result.Error ?? "Sync failed.");
                LastLogLine = result.Error ?? "";
                return;
            }
#if DEBUG
            if (!string.IsNullOrWhiteSpace(devUnpackWarn))
                LastLogLine = devUnpackWarn;
#endif

            int targetMsIdx = MultispeedToIndex(result.SyncResult.Stats.TargetMultispeed);
            if (MultispeedIndex != targetMsIdx)
                MultispeedIndex = targetMsIdx;

            var s = result.SyncResult.Stats;
            ProgressPercent = 100;
            SummaryText = Loc.Format(
                "ForgeSyncDoneSummary",
                s.SourceMultispeed,
                s.TargetMultispeed,
                s.ImportedNewTiers,
                s.UpdatedInheritedTiers,
                s.ReplacedNativeWithBetterTiers,
                s.SkippedUnchangedTiers);
            LastLogLine = $"{Path.GetFileName(basePath)} → {Path.GetFileName(outPath)}";
            PopulatePreviewFromLoadedSidFont();
        }
        catch (Exception ex)
        {
            SummaryText = Loc.Format("ForgeErrorPrefix", ex.Message);
            LastLogLine = ex.Message;
        }
        finally
        {
            IsRunning = false;
        }
    }

    public async Task BackportFromHigherAsync(string sourcePath)
    {
        if (IsRunning || string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return;

        string sf2 = (Sf2Path ?? "").Trim();
        if (string.IsNullOrWhiteSpace(sf2) || !File.Exists(sf2))
        {
            SummaryText = Loc.Instance["ForgeBackportNeedsSf2"];
            return;
        }

        string outPath = (OutputPath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(outPath))
        {
            outPath = ResolveInitialOutputPath();
            OutputPath = outPath;
        }

        string selectedChip = ChipOptions[Math.Clamp(ChipIndex, 0, ChipOptions.Length - 1)];
        int selectedMs = IndexToMultispeed(MultispeedIndex);

        IsRunning = true;
        ShowRunSummary = false;
        TotalCount = 0;
        CompletedCount = 0;
        ProgressPercent = 0;
        SummaryText = Loc.Instance["ForgeBackportRunning"];
        LastLogLine = Path.GetFileName(sourcePath);

        try
        {
            int effectiveTargetMs = selectedMs;
#if DEBUG
            string? devUnpackWarn = null;
#endif
            var result = await Task.Run(() =>
            {
                SidFontFile sourceFont = SidFontArchive.Load(sourcePath);
                if (!File.Exists(outPath) && effectiveTargetMs >= sourceFont.Manifest.Multispeed)
                {
                    effectiveTargetMs = sourceFont.Manifest.Multispeed >= 4 ? 2 : 1;
                }

                SidFontFile targetFont = File.Exists(outPath)
                    ? SidFontArchive.Load(outPath, profile: SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs), loadAllProfiles: true)
                    : new SidFontFile
                    {
                        Manifest = new SidFontManifest
                        {
                            FormatVersion = SidFontArchive.FormatVersion,
                            Id = Path.GetFileNameWithoutExtension(outPath),
                            Name = BuildDerivedPackName(sf2, sourceFont.Manifest, selectedChip, effectiveTargetMs, outPath),
                            PrimaryChip = selectedChip,
                            Multispeed = effectiveTargetMs,
                            DefaultProfile = SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs),
                            Profiles = [SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs)],
                            Author = "ChipForge",
                        },
                        Bank = new SidFontBank(),
                        ActiveProfile = SidFontManifest.BuildProfileKey(selectedChip, effectiveTargetMs),
                    };

                int sourceMs = sourceFont.GetActiveMultispeed();
                int targetMs = targetFont.GetActiveMultispeed();
                string targetChip = SidFontManifest.ParseProfileKey(targetFont.ResolveActiveProfile()).Chip;
                if (sourceMs <= targetMs || sourceMs % targetMs != 0)
                    return (SyncResult: (SidFontCascadeSyncResult?)null, Error: Loc.Format("ForgeBackportMultispeedError", sourceMs, targetMs));

                var reevaluator = SidFontBuilderService.CreateCascadeReevaluator(
                    sf2,
                    targetChip,
                    targetMs);

                var syncResult = SidFontCascadeSync.SyncFromHigherMultispeed(
                    sourceFont,
                    targetFont,
                    reevaluator,
                    onProgress: (done, total, entryName) => Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed) return;
                        TotalCount = total;
                        CompletedCount = done;
                        ProgressPercent = total > 0 ? 100.0 * done / total : 0.0;
                        LastLogLine = $"{done}/{total} · {entryName}";
                    }),
                    maxDegreeOfParallelism: Math.Max(1, Workers));
                SidFontArchive.Save(outPath, syncResult.File);
#if DEBUG
                devUnpackWarn = TryAutoUnpackDevSidFont(outPath, syncResult.File);
#endif
                return (SyncResult: (SidFontCascadeSyncResult?)syncResult, Error: (string?)null);
            });

            if (result.Error is not null || result.SyncResult is null)
            {
                SummaryText = Loc.Format("ForgeErrorPrefix", result.Error ?? "Backport failed.");
                LastLogLine = result.Error ?? "";
                return;
            }
#if DEBUG
            if (!string.IsNullOrWhiteSpace(devUnpackWarn))
                LastLogLine = devUnpackWarn;
#endif

            int targetMsIdx = MultispeedToIndex(result.SyncResult.Stats.TargetMultispeed);
            if (MultispeedIndex != targetMsIdx)
                MultispeedIndex = targetMsIdx;

            var s = result.SyncResult.Stats;
            ProgressPercent = 100;
            SummaryText = Loc.Format(
                "ForgeSyncDoneSummary",
                s.SourceMultispeed,
                s.TargetMultispeed,
                s.ImportedNewTiers,
                s.UpdatedInheritedTiers,
                s.ReplacedNativeWithBetterTiers,
                s.SkippedUnchangedTiers);
            LastLogLine = $"{Path.GetFileName(sourcePath)} → {Path.GetFileName(outPath)}";
            IsTargetArchiveExisting = File.Exists(outPath);
            PopulatePreviewFromLoadedSidFont();
        }
        catch (Exception ex)
        {
            SummaryText = Loc.Format("ForgeErrorPrefix", ex.Message);
            LastLogLine = ex.Message;
        }
        finally
        {
            if (!_disposed)
            {
                IsRunning = false;
                UpdateStatusBarText();
            }
        }
    }

    public void TogglePause()
    {
        if (!IsRunning || _builder is null) return;
        _pausedByPlayback = false;
        if (_builder.IsPaused)
        {
            _builder.Resume();
            IsPaused = false;
        }
        else
        {
            _builder.Pause();
            IsPaused = true;
        }
    }

    public void Cancel()
    {
        if (!IsRunning) return;
        if (_builder?.IsPaused == true)
            _builder.Resume();
        _cts?.Cancel();
        SummaryText = Loc.Instance["ForgeStoppingAfterCell"];
    }

    private void HandlePlanReady(IReadOnlyList<SidFontClusterSlot> slots)
    {
        _tiles.Clear();
        _slotToTileIndex.Clear();
        bool onlyQueued = (IsImproveMode || IsAutoTrainerMode) && slots.Any(s => s.InitialState == SidFontClusterState.Queued);
        if (IsAutoWorkers)
        {
            int queued = slots.Count(s => s.InitialState == SidFontClusterState.Queued);
            if (queued > 0 && Workers > queued)
            {
                Workers = queued;
                _builder?.SetTargetWorkerLimit(Workers);
            }
        }
        int done = 0;
        foreach (var s in slots)
        {
            if (onlyQueued && s.InitialState != SidFontClusterState.Queued)
                continue;
            var st = MapState(s.InitialState);
            if (st is ForgeTileVisualState.Done or ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved or ForgeTileVisualState.Worsened or ForgeTileVisualState.Aliased or ForgeTileVisualState.Skipped)
                done++;
            _slotToTileIndex[s.Index] = _tiles.Count;
            _tiles.Add(new ForgeClusterTile
            {
                Index = _tiles.Count,
                EntryId = s.EntryId,
                EntryName = s.EntryName,
                GmNumber = TryParseGmNumber(s.EntryId),
                IsDrum = s.IsDrum,
                Category = s.Category,
                CellKey = s.CellKey,
                State = st,
                BestLoss = s.InitialLoss,
                AliasReason = s.AliasReason,
                TotalRestarts = s.TotalRestarts,
            });
        }
        TotalCount = _tiles.Count;
        CompletedCount = done;
        ProgressPercent = TotalCount > 0 ? done * 100.0 / TotalCount : 0;
        SummaryText = Loc.Format("ForgeProgressCells", CompletedCount, TotalCount);
        TilesReplaced?.Invoke(_tiles);
        UpdateStatusBarText();
    }

    private void HandleCellStarted(int slotIdx, int workerId, string entryId, string cellKey)
    {
        if (workerId >= ActiveWorkers.Count)
            SyncWorkerRows(workerId + 1);

        if (_slotToTileIndex.TryGetValue(slotIdx, out int tileIdx) && tileIdx >= 0 && tileIdx < _tiles.Count)
        {
            var t = _tiles[tileIdx];
            if (t.BestLoss is not null)
                t.PreviousLoss = t.BestLoss;
            t.State = ForgeTileVisualState.Running;
            t.CompletedUnchangedInRun = false;
            t.ActiveWorkerId = workerId;
            _workerToSlot[workerId] = slotIdx;

            if (workerId >= 0 && workerId < ActiveWorkers.Count)
            {
                var w = ActiveWorkers[workerId];
                w.IsInExternalStage = false;
                w.IsActive = true;
                w.CurrentEntryId = entryId;
                w.CurrentCellKey = cellKey;
                w.CurrentPass = 1;
                w.TotalPasses = 1;
                w.BaselineLoss = t.BestLoss;
                w.BestRunLoss = null;
                w.StartedUtc = DateTime.UtcNow;
                w.ElapsedText = "0:00";
                string rTag = t.TotalRestarts > 0 ? $" ({t.TotalRestarts}R)" : "";
                string reasonTag = !string.IsNullOrWhiteSpace(w.AutoTrainerReason) ? $" [{w.AutoTrainerReason}]" : "";
                w.CellLabel = t.IsDrum ? $"{t.EntryName}{rTag}{reasonTag}" : $"{t.EntryName} · {cellKey}{rTag}{reasonTag}";
                w.StageText = Loc.Instance["ForgeWorkerStarting"];
                w.SubPercent = 0;
                w.StageIndex = 0;
                w.StageFill = 0.04;
                w.UpdateLiveLoss(null);
                StartAuditJobGroup(workerId, w, entryId, cellKey, w.CellLabel);
            }
            SyncAuditWorkerGroups();
            TilesUpdated?.Invoke();
            UpdateStatusBarText();
        }
        else if (workerId >= 0 && workerId < ActiveWorkers.Count)
        {
            var w = ActiveWorkers[workerId];
            w.IsInExternalStage = false;
            w.IsActive = true;
            w.CurrentEntryId = entryId;
            w.CurrentCellKey = cellKey;
            w.CurrentPass = 1;
            w.TotalPasses = 1;
            w.BaselineLoss = null;
            w.BestRunLoss = null;
            w.StartedUtc = DateTime.UtcNow;
            w.ElapsedText = "0:00";
            string reasonTag = !string.IsNullOrWhiteSpace(w.AutoTrainerReason) ? $" [{w.AutoTrainerReason}]" : "";
            w.CellLabel = $"{entryId} · {cellKey}{reasonTag}";
            w.StageText = Loc.Instance["ForgeWorkerStarting"];
            w.SubPercent = 0;
            w.StageIndex = 0;
            w.StageFill = 0.04;
            w.UpdateLiveLoss(null);
            StartAuditJobGroup(workerId, w, entryId, cellKey, w.CellLabel);
            SyncAuditWorkerGroups();
            UpdateStatusBarText();
        }
    }

    private void HandleWorkerStageChanged(int workerId, string label, string stageText)
    {
        if (workerId < 0) return;
        if (workerId >= ActiveWorkers.Count)
            SyncWorkerRows(workerId + 1);
        if (workerId >= ActiveWorkers.Count) return;

        var w = ActiveWorkers[workerId];
        if (!string.IsNullOrWhiteSpace(stageText))
        {
            w.IsInExternalStage = true;
            w.IsActive = true;
            if (!string.IsNullOrWhiteSpace(label))
                w.CellLabel = $"{label} · {stageText}";
            w.StageText = stageText;
            w.StageIndex = 3;
            w.StageFill = 1.0;
            w.SubPercent = 100;
            w.StepTempText = "Cross-Eval";
            w.TopRestartsText = "";
            if (!_activeJobGroupByWorker.ContainsKey(workerId) && _lastJobGroupByWorker.TryGetValue(workerId, out var lastGrp))
            {
                lastGrp.ReactivateForExternalStage(w.WorkerTag);
                _activeJobGroupByWorker[workerId] = lastGrp;
            }
        }
        else
        {
            w.IsInExternalStage = false;
            w.IsActive = false;
            w.StageIndex = -1;
            w.StageFill = 0;
            w.StageText = "—";
            w.SubPercent = 0;
            w.StepTempText = "—";
            w.TopRestartsText = "";
            if (_activeJobGroupByWorker.Remove(workerId, out var activeGrp))
            {
                activeGrp.RestoreCompletedAfterExternalStage();
                _lastJobGroupByWorker[workerId] = activeGrp;
            }
            SyncWorkerRows(Workers);
        }
        SyncAuditWorkerGroups();
        UpdateStatusBarText();
    }

    private void HandleWorkerPassChanged(int workerId, int pass, int totalPasses, float? bestSoFar)
    {
        if (workerId < 0 || workerId >= ActiveWorkers.Count) return;
        var w = ActiveWorkers[workerId];
        if (!w.IsActive) return;
        w.CurrentPass = Math.Max(1, pass);
        w.TotalPasses = Math.Max(1, totalPasses);
        w.StageIndex = 0;
        w.StageFill = 0.04;
        if (w.TotalPasses > 1)
            w.StageText = Loc.Format("ForgeWorkerPassSweep", w.CurrentPass, w.TotalPasses);
        w.UpdateLiveLoss(bestSoFar);
        RecomputeEffectiveProgress();
    }

    private void HandleCellCompleted(int slotIdx, int workerId, SidFontClusterState state, float? bestLoss, string? aliasReason, bool wasImproved, int totalRestarts)
    {
        string cleanTitle = "";
        if (_slotToTileIndex.TryGetValue(slotIdx, out int tileIdx) && tileIdx >= 0 && tileIdx < _tiles.Count)
        {
            var t = _tiles[tileIdx];
            t.State = MapState(state);
            t.CompletedUnchangedInRun = !wasImproved && state is SidFontClusterState.Done or SidFontClusterState.Aliased;
            t.BestLoss = bestLoss;
            t.AliasReason = aliasReason;
            t.TotalRestarts = totalRestarts;
            t.ActiveWorkerId = -1;
            cleanTitle = t.IsDrum ? t.EntryName : $"{t.EntryName} · {t.CellKey}";
        }
        if (workerId >= 0 && workerId < ActiveWorkers.Count)
        {
            var w = ActiveWorkers[workerId];
            string finishedTitle = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : w.CellLabel;
            string finishedElapsed = w.ElapsedText;
            CompleteAuditJobGroup(workerId, finishedTitle, state, w.BaselineLoss, bestLoss, aliasReason, finishedElapsed, wasImproved);

            w.AutoTrainerReason = null;
            w.IsActive = false;
            w.StageText = "—";
            w.SubPercent = 0;
            w.StageIndex = -1;
            w.StageFill = 0;
            SyncWorkerRows(Workers);
            w.ElapsedText = "—";
            w.LossText = "—";
            w.LossTooltip = "";
            w.HasImprovedLive = false;
        }
        _workerToSlot.Remove(workerId);

        if (IsAutoTrainerMode)
        {
            _autoTrainerRuns++;
            if (wasImproved || state == SidFontClusterState.TierImproved)
                _autoTrainerImproved++;
        }
        CompletedCount = _tiles.Count(x => x.State is ForgeTileVisualState.Done or ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved or ForgeTileVisualState.Worsened or ForgeTileVisualState.Aliased or ForgeTileVisualState.Skipped or ForgeTileVisualState.Failed);
        RecomputeEffectiveProgress();
        TilesUpdated?.Invoke();
        UpdateStatusBarText();
    }

    /// <summary>
    /// Synchronizes all non-running cluster tiles of <paramref name="entry"/> after alias
    /// consolidation or cell updates so transparent/aliased tiles immediately reflect new losses and colors.
    /// </summary>
    private void SyncEntryTiles(SidFontEntry entry)
    {
        if (_tiles.Count == 0 || string.IsNullOrEmpty(entry.Id)) return;

        Dictionary<string, SidFontCell>? cellMap = null;
        float? entryMedian = null;
        bool anyChanged = false;

        foreach (var t in _tiles)
        {
            if (!string.Equals(t.EntryId, entry.Id, StringComparison.Ordinal)) continue;
            if (t.State == ForgeTileVisualState.Running) continue;

            if (cellMap is null)
            {
                cellMap = new Dictionary<string, SidFontCell>(entry.Cells.Count, StringComparer.Ordinal);
                foreach (var c in entry.Cells)
                {
                    string key = SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation);
                    cellMap[key] = c;
                }
                entryMedian = SidFontDeviationHelper.ComputeEntryMedianLoss(entry);
            }

            if (cellMap.TryGetValue(t.CellKey, out var cell))
            {
                float? nextLoss = cell.Tiers.Count > 0 ? cell.Tiers.Min(x => x.Loss) : null;
                float outlierDev = SidFontDeviationHelper.ComputeOutlierDeviation(entry, cell, entryMedian);
                var nextState = t.State == ForgeTileVisualState.Aliased ? ForgeTileVisualState.Done : t.State;
                if (t.State != nextState || t.BestLoss != nextLoss || t.AliasReason is not null ||
                    t.TotalRestarts != cell.TotalRestarts ||
                    t.DeviationOutlierDelta != outlierDev || t.DeviationAliasDelta != 0f)
                {
                    t.State = nextState;
                    t.BestLoss = nextLoss;
                    t.AliasReason = null;
                    t.TotalRestarts = cell.TotalRestarts;
                    t.DeviationOutlierDelta = outlierDev;
                    t.DeviationAliasDelta = 0f;
                    t.DeviationMaxDelta = outlierDev;
                    anyChanged = true;
                }
            }
            else if (entry.Aliases is not null && entry.Aliases.TryGetValue(t.CellKey, out var alias))
            {
                bool isSilent = alias.IsSilentProbe;
                float aliasDev = isSilent ? 0f : SidFontDeviationHelper.ComputeAliasDeviation(entry, alias);
                var nextState = isSilent
                    ? ForgeTileVisualState.Skipped
                    : (t.State == ForgeTileVisualState.Queued ? ForgeTileVisualState.Queued : ForgeTileVisualState.Aliased);
                float? nextLoss = isSilent ? null : alias.EvalLoss;
                if (t.State != nextState || t.BestLoss != nextLoss ||
                    !string.Equals(t.AliasReason, alias.Reason, StringComparison.Ordinal) ||
                    t.TotalRestarts != alias.TotalRestarts ||
                    t.DeviationAliasDelta != aliasDev || t.DeviationOutlierDelta != 0f)
                {
                    t.State = nextState;
                    t.BestLoss = nextLoss;
                    t.AliasReason = alias.Reason;
                    t.TotalRestarts = alias.TotalRestarts;
                    t.DeviationAliasDelta = aliasDev;
                    t.DeviationOutlierDelta = 0f;
                    t.DeviationMaxDelta = aliasDev;
                    anyChanged = true;
                }
            }
        }

        if (anyChanged)
            TilesUpdated?.Invoke();
    }

    private void OnPollTick(object? sender, EventArgs e)
    {
        SampleTelemetryOnce();

        if (!IsRunning) return;
        var culture = Loc.Instance.CurrentCulture;
        for (int i = 0; i < ActiveWorkers.Count; i++)
        {
            var w = ActiveWorkers[i];
            if (!w.IsActive) continue;
            var elapsed = DateTime.UtcNow - w.StartedUtc;
            w.ElapsedText = elapsed.TotalMinutes >= 60
                ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
                : $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
            if (w.IsInExternalStage) continue;
            var sub = SidFontBuilderService.ReadWorkerSubProgress(i);
            if (sub is { } sp)
            {
                string passPrefix = w.TotalPasses > 1 ? Loc.Format("ForgeWorkerPassShort", w.CurrentPass, w.TotalPasses) : "";
                string stageDesc = FormatSubStage(sp.SubStage, sp.FunnelActive, sp.FunnelTotal);
                w.StageText = $"{passPrefix}{stageDesc} ({sp.SubPercent} %)";
                w.SubPercent = sp.SubPercent;
                (int segIdx, double segFill) = MapSubStageToSegment(sp.SubStage, sp.SubPercent);
                if (segIdx > w.StageIndex || (segIdx == 0 && w.StageIndex >= 2))
                {
                    w.StageIndex = segIdx;
                    w.StageFill = segFill;
                }
                else if (segIdx == w.StageIndex)
                {
                    w.StageFill = Math.Max(w.StageFill, segFill);
                }
                if (sp.BestLoss is { } bl)
                {
                    bool isSurrogateStage = sp.SubStage is "Cross2v" or "Cross3v" or "FilterGrid";
                    w.UpdateLiveLoss(bl, isSurrogateStage);
                }
            }
            var det = SidFontBuilderService.ReadWorkerDetail(i);
            if (det is { } wd && wd.TotalSteps > 0)
            {
                w.StepTempText = string.Format(culture, "Step {0}/{1} · T={2:F2}", wd.Step, wd.TotalSteps, wd.Temperature);
                if (wd.TopRestartLosses.Length > 0)
                {
                    var sb = new System.Text.StringBuilder(64);
                    for (int ri = 0; ri < wd.TopRestartLosses.Length; ri++)
                    {
                        if (ri > 0) sb.Append("  ·  ");
                        sb.Append('R').Append(ri + 1).Append(':').Append(' ').Append(wd.TopRestartLosses[ri].ToString("F3", culture));
                    }
                    w.TopRestartsText = sb.ToString();
                }
                else
                {
                    w.TopRestartsText = "";
                }
            }
            else if (!w.IsInExternalStage)
            {
                w.StepTempText = "—";
                w.TopRestartsText = "";
            }
        }
        RecomputeEffectiveProgress();
        UpdateStatusBarText();
    }

    private void RecomputeEffectiveProgress()
    {
        if (IsDiscoverMode)
            return;
        if (TotalCount <= 0)
        {
            ProgressPercent = 0;
            return;
        }
        double inFlight = 0.0;
        if (IsRunning)
        {
            foreach (var w in ActiveWorkers)
                if (w.IsActive && !w.IsInExternalStage)
                    inFlight += w.OverallCellFraction;
        }
        double effective = Math.Min(TotalCount, CompletedCount + inFlight);
        ProgressPercent = Math.Clamp(effective * 100.0 / TotalCount, 0.0, 100.0);
        if (IsRunning)
            SummaryText = IsAutoTrainerMode
                ? Loc.Format("ForgeAutoTrainerProgress", _autoTrainerRuns, _autoTrainerImproved, TotalCount)
                : Loc.Format("ForgeProgressCells", CompletedCount, TotalCount);
    }

    private static string FormatSubStage(string subStage, int active, int total)
    {
        string count = total > 0 ? $" ({active}/{total})" : "";
        return subStage switch
        {
            "CoarseSweep" => $"Sweep{count}",
            "FunnelS1" => $"Funnel 1/3{count}",
            "FunnelS2" => $"Funnel 2/3{count}",
            "FunnelS3" => $"Funnel 3/3{count}",
            "LocalPolish" => "Polish",
            "CoordPolish" => Loc.Instance["ForgeSubStageCoordPolish"],
            "FilterGrid" => "Filter-Grid",
            "RingMod" => "Ring-Mod",
            "Cross2v" => "Cross-SID 2V",
            "Cross3v" => "Cross-SID 3V",
            "SameChip" => Loc.Instance["ForgeSubStageSameChip"],
            "Finalize" => Loc.Instance["ForgeSubStageFinalize"],
            "Legato" => Loc.Instance["ForgeSubStageLegato"],
            "CrossEval" => Loc.Instance["ForgeSubStageCrossEval"],
            _ => $"{subStage}{count}",
        };
    }

    private static (int StageIndex, double StageFill) MapSubStageToSegment(string subStage, int subPct)
    {
        double p = Math.Clamp(subPct, 0, 100) / 100.0;
        return subStage switch
        {
            "CoarseSweep" => (0, p),
            "FunnelS1" => (1, p / 3.0),
            "FunnelS2" => (1, (1.0 + p) / 3.0),
            "FunnelS3" => (1, (2.0 + p) / 3.0),
            "LocalPolish" => (2, p * 0.40),
            "CoordPolish" => (2, 0.40 + p * 0.35),
            "FilterGrid" => (2, 0.75 + p * 0.25),
            "RingMod" => (3, p * 0.25),
            "Cross2v" => (3, 0.25 + p * 0.25),
            "Cross3v" => (3, 0.50 + p * 0.25),
            "SameChip" => (3, 0.75 + p * 0.15),
            "Finalize" => (3, 0.90 + p * 0.04),
            "Legato" => (3, 0.94 + p * 0.03),
            "CrossEval" => (3, 0.97 + p * 0.03),
            _ => (0, p),
        };
    }

    private void SampleTelemetryOnce()
    {
        var sample = _telemetry.Sample();
        if (IsRunning)
        {
            _runSampleCount++;
            _runCpuUtilSum += sample.CpuPercent;
            if (sample.HasGpu)
            {
                _runHadGpu = true;
                _runGpuUtilSum += sample.GpuPercent;
                _runPeakGpuTemp = Math.Max(_runPeakGpuTemp, sample.GpuTempC);
                _runPeakGpuWatts = Math.Max(_runPeakGpuWatts, sample.GpuPowerWatts);
            }
        }
        var culture = Loc.Instance.CurrentCulture;
        TelemetrySummaryText = sample.HasGpu && sample.VramTotalMb > 0
            ? string.Format(culture, "{0} · VRAM {1:F1} / {2:F1} GB", sample.GpuName, sample.VramUsedMb / 1024.0, sample.VramTotalMb / 1024.0)
            : sample.HasGpu ? sample.GpuName : string.Format(culture, "CPU {0:F0} %", sample.CpuPercent);
        TelemetryBarText = sample.HasGpu
            ? string.Format(culture, "GPU {0:F0} % · {1} °C · {2:F0} W  |  CPU {3:F0} %", sample.GpuPercent, sample.GpuTempC, sample.GpuPowerWatts, sample.CpuPercent)
            : string.Format(culture, "CPU {0:F0} %", sample.CpuPercent);
        TelemetrySampled?.Invoke(sample);
    }

    private ForgeRunSummaryVm BuildRunSummary(SidFontBuildSummary s)
    {
        int veryClose = 0, good = 0, compromise = 0, weak = 0, aliased = 0, improved = 0, failed = 0;
        var scoredTiles = new List<ForgeClusterTile>();
        foreach (var t in _tiles)
        {
            if (t.State == ForgeTileVisualState.Aliased) { aliased++; continue; }
            if (t.State == ForgeTileVisualState.Failed) { failed++; continue; }
            if (t.State is ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved) improved++;
            if (t.State is not (ForgeTileVisualState.Done or ForgeTileVisualState.Improved or ForgeTileVisualState.TierImproved or ForgeTileVisualState.Worsened) || t.BestLoss is not { } l)
                continue;
            scoredTiles.Add(t);
            var (vcMax, gMax, cMax) = SidFontLossScale.GetThresholds(t.IsDrum);
            if (l <= vcMax) veryClose++;
            else if (l <= gMax) good++;
            else if (l <= cMax) compromise++;
            else weak++;
        }

        var culture = Loc.Instance.CurrentCulture;
        string medianTxt = "—";
        string avgTxt = "—";
        if (scoredTiles.Count > 0)
        {
            var sorted = scoredTiles.Select(x => x.BestLoss!.Value).OrderBy(x => x).ToList();
            float med = sorted.Count % 2 == 1
                ? sorted[sorted.Count / 2]
                : 0.5f * (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]);
            float avg = sorted.Average();
            medianTxt = string.Format(culture, "Median {0:F3}", med);
            avgTxt = improved > 0 ? Loc.Format("ForgeAvgWithImproved", avg, improved) : Loc.Format("ForgeAvgLoss", avg);
        }

        static string FormatSummaryCellLabel(ForgeClusterTile t) =>
            t.IsDrum ? t.EntryName : $"{t.EntryName} · {t.CellKey}";

        var best = scoredTiles
            .OrderBy(t => t.BestLoss!.Value)
            .Take(3)
            .Select(t => new ForgeSummaryCellItem(t.EntryId, t.CellKey, FormatSummaryCellLabel(t), t.BestLoss!.Value.ToString("F3", culture)))
            .ToList();
        var worst = scoredTiles
            .OrderByDescending(t => t.BestLoss!.Value)
            .Take(3)
            .Select(t => new ForgeSummaryCellItem(t.EntryId, t.CellKey, FormatSummaryCellLabel(t), t.BestLoss!.Value.ToString("F3", culture)))
            .ToList();

        var ts = TimeSpan.FromSeconds(Math.Max(0, s.ElapsedSec));
        string durTxt = ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        string avgPerCell = s.ComputedCells > 0 ? Loc.Format("ForgeAvgSecPerCell", s.ElapsedSec / s.ComputedCells) : "—";

        string fileSizeTxt = "";
        if (!string.IsNullOrWhiteSpace(s.OutputPath) && File.Exists(s.OutputPath))
        {
            long bytes = new FileInfo(s.OutputPath).Length;
            fileSizeTxt = bytes >= 1024 * 1024
                ? string.Format(culture, "{0:F2} MB", bytes / (1024.0 * 1024.0))
                : string.Format(culture, "{0:F0} KB", bytes / 1024.0);
        }

        string cellsDetail = Loc.Format("ForgeSummaryCellsDetail", s.TotalEntries, aliased, s.SkippedCells) + (failed > 0 ? $" · {failed} Err" : "");
        string hwTxt = _runSampleCount > 0 && _runHadGpu
            ? Loc.Format("ForgeHwGpuSummary", _runGpuUtilSum / _runSampleCount, _runPeakGpuTemp, _runPeakGpuWatts)
            : _runSampleCount > 0
                ? Loc.Format("ForgeHwCpuSummary", _runCpuUtilSum / _runSampleCount)
                : "—";

        string badge = s.Cancelled ? Loc.Instance["ForgeBadgeCancelled"] : s.StoppedByTimeLimit ? Loc.Instance["ForgeBadgeTimeLimit"] : Loc.Instance["ForgeBadgeCompleted"];
        return new ForgeRunSummaryVm(
            badge, s.Cancelled, durTxt, avgPerCell, fileSizeTxt,
            Loc.Format("ForgeSummaryComputedCells", s.ComputedCells),
            cellsDetail,
            medianTxt, avgTxt,
            veryClose, good, compromise, weak, aliased,
            hwTxt, best, worst);
    }

    private void OnPreviewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PreviewController.IsPlaying) || !AutoPauseOnPlayback || !IsRunning || _builder is null)
            return;

        if (_preview.IsPlaying && !_builder.IsPaused)
        {
            _builder.Pause();
            _pausedByPlayback = true;
            IsPaused = true;
        }
        else if (!_preview.IsPlaying && _pausedByPlayback && _builder.IsPaused)
        {
            _builder.Resume();
            _pausedByPlayback = false;
            IsPaused = false;
        }
    }

    private void UpdateTimerState()
    {
        bool shouldRun = IsRunning || _isWindowOpen;
        if (shouldRun && !_pollTimer.IsEnabled)
            _pollTimer.Start();
        else if (!shouldRun && _pollTimer.IsEnabled)
            _pollTimer.Stop();
    }

    private void UpdateStatusBarText()
    {
        var culture = Loc.Instance.CurrentCulture;
        if (!IsRunning)
        {
            StatusBarText = TotalCount > 0 ? $"Forge {CompletedCount}/{TotalCount}" : "Forge";
            return;
        }
        if (IsPaused)
        {
            StatusBarText = Loc.Format("ForgeStatusPaused", CompletedCount, TotalCount);
            return;
        }
        if (IsDiscoverMode)
        {
            StatusBarText = string.Format(culture, "Discover ({0:F0} %)", ProgressPercent);
            return;
        }
        var active = ActiveWorkers.FirstOrDefault(w => w.IsActive);
        string detail = active is not null ? string.Format(culture, " · {0} {1:F0} %", active.StageText, active.SubPercent) : "";
        StatusBarText = string.Format(culture, "Forge {0}/{1} ({2:F0} %){3}", CompletedCount, TotalCount, ProgressPercent, detail);
    }

    private static ForgeTileVisualState MapState(SidFontClusterState s) => s switch
    {
        SidFontClusterState.Running => ForgeTileVisualState.Running,
        SidFontClusterState.Done => ForgeTileVisualState.Done,
        SidFontClusterState.Improved => ForgeTileVisualState.Improved,
        SidFontClusterState.TierImproved => ForgeTileVisualState.TierImproved,
        SidFontClusterState.Worsened => ForgeTileVisualState.Worsened,
        SidFontClusterState.Aliased => ForgeTileVisualState.Aliased,
        SidFontClusterState.Skipped => ForgeTileVisualState.Skipped,
        SidFontClusterState.Failed => ForgeTileVisualState.Failed,
        _ => ForgeTileVisualState.Queued,
    };

    private void RebuildGmPickerItems()
    {
        _allGmPickerItems.Clear();
        bool drumsOnly = !IncludeMelodic && !IncludeCombos && IncludeDrums;
        if (drumsOnly)
        {
            for (int n = SidFontGmCatalog.MinPercNote; n <= SidFontGmCatalog.MaxPercNote; n++)
            {
                _allGmPickerItems.Add(new ForgeGmPickerItemVm
                {
                    Number = n,
                    Name = SidFontGmCatalog.GetPercussionName(n),
                    Category = "Drums",
                    IsDrum = true,
                });
            }
        }
        else
        {
            if (IncludeCombos)
            {
                var seenCombos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in _tiles)
                {
                    if (t.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase) && seenCombos.Add(t.EntryId))
                    {
                        _allGmPickerItems.Add(new ForgeGmPickerItemVm
                        {
                            ComboId = t.EntryId,
                            Name = string.IsNullOrWhiteSpace(t.EntryName) ? t.EntryId : t.EntryName,
                            Category = "Combo",
                            IsDrum = false,
                        });
                    }
                }
            }
            if (IncludeMelodic || !IncludeCombos)
            {
                for (int p = 0; p < 128; p++)
                {
                    _allGmPickerItems.Add(new ForgeGmPickerItemVm
                    {
                        Number = p,
                        Name = SidFontGmCatalog.GetMelodicName(p),
                        Category = SidFontCategories.ForGmProgram(p),
                        IsDrum = false,
                    });
                }
            }
        }
        SyncGmPickerSelectionFromText();
        FilterGmPickerItems();
    }

    private void SyncGmPickerSelectionFromText()
    {
        bool drumsOnly = !IncludeMelodic && !IncludeCombos && IncludeDrums;
        if (drumsOnly)
        {
            int[]? parsed = ParseRangeFilter(ProgramFilterText, SidFontGmCatalog.MinPercNote, SidFontGmCatalog.MaxPercNote);
            HashSet<int> selected = parsed is not null ? [.. parsed] : [];
            foreach (var item in _allGmPickerItems)
                item.IsSelected = selected.Contains(item.Number);
            return;
        }

        var (parsedProgs, parsedCombos) = ParseMelodicAndComboFilter(ProgramFilterText);
        HashSet<int> selectedProgs = parsedProgs is not null ? [.. parsedProgs] : [];
        HashSet<string>? selectedCombos = parsedCombos is not null
            ? new(parsedCombos, StringComparer.OrdinalIgnoreCase)
            : null;
        bool selectAllCombos = !string.IsNullOrWhiteSpace(ProgramFilterText) && parsedCombos is null;
        foreach (var item in _allGmPickerItems)
        {
            item.IsSelected = item.IsCombo
                ? (selectAllCombos || (selectedCombos is not null && selectedCombos.Contains(item.ComboId!)))
                : selectedProgs.Contains(item.Number);
        }
    }

    private void FilterGmPickerItems()
    {
        FilteredGmPickerItems.Clear();
        string q = (GmPickerSearch ?? "").Trim();
        foreach (var item in _allGmPickerItems)
        {
            if (q.Length == 0
                || item.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredGmPickerItems.Add(item);
            }
        }
    }

    public void ToggleGmPickerItem(ForgeGmPickerItemVm item)
    {
        item.IsSelected = !item.IsSelected;
        var nums = _allGmPickerItems.Where(x => !x.IsCombo && x.IsSelected).Select(x => x.Number).OrderBy(x => x).ToList();
        var combos = _allGmPickerItems.Where(x => x.IsCombo && x.IsSelected).Select(x => x.ComboId!).ToList();
        _suppressPickerSync = true;
        try
        {
            ProgramFilterText = FormatSelectionTokens(nums, combos);
        }
        finally
        {
            _suppressPickerSync = false;
        }
    }

    [RelayCommand]
    private void ClearGmPickerSelection()
    {
        _suppressPickerSync = true;
        try
        {
            foreach (var item in _allGmPickerItems) item.IsSelected = false;
            ProgramFilterText = "";
        }
        finally
        {
            _suppressPickerSync = false;
        }
    }

    [RelayCommand]
    private void SelectInBankInGmPicker()
    {
        bool drumsOnly = !IncludeMelodic && !IncludeCombos && IncludeDrums;
        var inBank = new SortedSet<int>();
        var combosInBank = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in _tiles)
        {
            if (drumsOnly)
            {
                if (t.IsDrum && (t.GmNumber ?? TryParseGmNumber(t.EntryId)) is int dn)
                    inBank.Add(dn);
            }
            else if (!t.IsDrum)
            {
                if (t.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase))
                {
                    if (IncludeCombos)
                        combosInBank.Add(t.EntryId);
                }
                else if (IncludeMelodic && (t.GmNumber ?? TryParseGmNumber(t.EntryId)) is int mn)
                {
                    inBank.Add(mn);
                }
            }
        }
        _suppressPickerSync = true;
        try
        {
            foreach (var item in _allGmPickerItems)
            {
                item.IsSelected = item.IsCombo
                    ? combosInBank.Contains(item.ComboId!)
                    : inBank.Contains(item.Number);
            }
            ProgramFilterText = FormatSelectionTokens([.. inBank], [.. combosInBank.OrderBy(c => c, StringComparer.OrdinalIgnoreCase)]);
        }
        finally
        {
            _suppressPickerSync = false;
        }
    }

    private static string FormatSelectionTokens(IReadOnlyList<int> sortedNums, IReadOnlyList<string> combos)
    {
        string numPart = FormatCompactRanges(sortedNums);
        if (combos.Count == 0) return numPart;
        string comboPart = string.Join(", ", combos);
        return string.IsNullOrEmpty(numPart) ? comboPart : $"{numPart}, {comboPart}";
    }

    private (int[]? Progs, string[]? ComboIds) ParseMelodicAndComboFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);

        var progSet = new SortedSet<int>();
        var comboSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool allCombos = false;

        foreach (var rawPart in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            string part = rawPart.Trim();
            if (part.Length == 0) continue;

            if (part.Equals("combo", StringComparison.OrdinalIgnoreCase)
                || part.Equals("combos", StringComparison.OrdinalIgnoreCase)
                || part.Equals("cmb", StringComparison.OrdinalIgnoreCase))
            {
                allCombos = true;
                continue;
            }

            if (part.StartsWith("combo:", StringComparison.OrdinalIgnoreCase)
                || part.StartsWith("gm_", StringComparison.OrdinalIgnoreCase))
            {
                string cid = part.StartsWith("combo:", StringComparison.OrdinalIgnoreCase)
                    ? part
                    : $"combo:{part}";
                comboSet.Add(cid);
                continue;
            }

            int dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out int a) && int.TryParse(part[(dash + 1)..], out int b))
            {
                int lo = Math.Clamp(Math.Min(a, b), 0, 127);
                int hi = Math.Clamp(Math.Max(a, b), 0, 127);
                for (int p = lo; p <= hi; p++) progSet.Add(p);
            }
            else if (int.TryParse(part, out int single) && single >= 0 && single <= 127)
            {
                progSet.Add(single);
            }
            else
            {
                // Match combo by partial name if user typed text
                foreach (var t in _tiles)
                {
                    if (t.EntryId.StartsWith("combo:", StringComparison.OrdinalIgnoreCase)
                        && (t.EntryId.Contains(part, StringComparison.OrdinalIgnoreCase)
                            || t.EntryName.Contains(part, StringComparison.OrdinalIgnoreCase)))
                    {
                        comboSet.Add(t.EntryId);
                    }
                }
            }
        }

        return ([.. progSet], allCombos ? null : [.. comboSet]);
    }

    private static string FormatCompactRanges(IReadOnlyList<int> sorted)
    {
        if (sorted.Count == 0) return "";
        var sb = new System.Text.StringBuilder();
        int start = sorted[0], prev = sorted[0];
        void Flush()
        {
            if (sb.Length > 0) sb.Append(',');
            if (start == prev) sb.Append(start);
            else sb.Append(start).Append('-').Append(prev);
        }
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i] == prev + 1) prev = sorted[i];
            else { Flush(); start = prev = sorted[i]; }
        }
        Flush();
        return sb.ToString();
    }

    private static int? TryParseGmNumber(string? entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId)) return null;
        int colon = entryId.IndexOf(':');
        return colon >= 0 && int.TryParse(entryId.AsSpan(colon + 1), out int n) ? n : null;
    }

    private static int[]? ParseRangeFilter(string? raw, int minVal, int maxVal)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = new SortedSet<int>();
        foreach (var part in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            int dash = part.IndexOf('-');
            if (dash > 0 && int.TryParse(part[..dash], out int a) && int.TryParse(part[(dash + 1)..], out int b))
            {
                int lo = Math.Clamp(Math.Min(a, b), minVal, maxVal);
                int hi = Math.Clamp(Math.Max(a, b), minVal, maxVal);
                for (int p = lo; p <= hi; p++) set.Add(p);
            }
            else if (int.TryParse(part, out int single) && single >= minVal && single <= maxVal)
            {
                set.Add(single);
            }
        }
        return [.. set];
    }

    private string ResolveInitialSf2Path()
    {
        if (!string.IsNullOrWhiteSpace(_session.SoundFontPath) && File.Exists(_session.SoundFontPath))
            return _session.SoundFontPath;
        if (!string.IsNullOrWhiteSpace(_sidFont.ActiveSf2Path) && File.Exists(_sidFont.ActiveSf2Path))
            return _sidFont.ActiveSf2Path;
        string? envSf2 = Environment.GetEnvironmentVariable("CHIPFORGE_DEFAULT_SF2");
        return !string.IsNullOrWhiteSpace(envSf2) && File.Exists(envSf2) ? envSf2 : "";
    }

    private string ResolveInitialOutputPath()
    {
        if (_sidFont.LoadedPacks.Count > 0 && !string.IsNullOrWhiteSpace(_sidFont.LoadedPacks[0].Path))
            return _sidFont.LoadedPacks[0].Path;
        string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseDir, "ChipForgeStudio", "SidFonts", "Default_GM_8580.sidfont");
    }

    private static Avalonia.Collections.AvaloniaList<Avalonia.Point> BuildSparklinePoints(
        IReadOnlyList<float> values,
        double width,
        double height)
    {
        var pts = new Avalonia.Collections.AvaloniaList<Avalonia.Point>();
        if (values.Count == 0)
            return pts;
        if (values.Count == 1)
        {
            pts.Add(new Avalonia.Point(0, height * 0.5));
            pts.Add(new Avalonia.Point(width, height * 0.5));
            return pts;
        }
        float min = float.PositiveInfinity;
        float max = float.NegativeInfinity;
        foreach (float v in values)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }
        float span = Math.Max(0.001f, max - min);
        double pad = 2.0;
        double innerH = Math.Max(2.0, height - pad * 2.0);
        for (int i = 0; i < values.Count; i++)
        {
            double x = width * i / (values.Count - 1);
            double norm = (values[i] - min) / span;
            double y = pad + innerH * (1.0 - norm);
            pts.Add(new Avalonia.Point(x, y));
        }
        return pts;
    }

    [RelayCommand]
    private void CloseAuditLog() => ShowAuditLog = false;

    [RelayCommand]
    private void ClearAuditLog() => ResetAuditTelemetry();

    private void ResetAuditTelemetry()
    {
        _mutImproved = _mutTierImproved = _mutSplits = _mutAliases = _mutReloc = _mutCrossEntry = _mutAliasBreak = _mutNoGain = _mutSilent = 0;
        _allMutationRows.Clear();
        FilteredMutationRows.Clear();
        _activeJobGroupByWorker.Clear();
        _lastJobGroupByWorker.Clear();
        AuditWorkerGroups.Clear();
        SelectedMutationRow = null;
        foreach (var ts in AuditTierStats)
        {
            ts.NewCount = 0;
            ts.ImprovedCount = 0;
            ts.InheritedCount = 0;
            ts.KeptCount = 0;
            ts.PrunedCount = 0;
        }
        UpdateAuditCountersText();
    }

    private void UpdateAuditCountersText()
    {
        AuditCountersText = Loc.Format(
            "ForgeAuditCountersFmt",
            _mutSplits, _mutAliases, _mutReloc, _mutCrossEntry, _mutAliasBreak,
            _mutTierImproved, _mutImproved, _mutNoGain, _mutSilent);
    }

    private void HandleMutation(SidFontMutationEvent ev)
    {
        switch (ev.Kind)
        {
            case SidFontMutationKind.CellImproved: _mutImproved++; break;
            case SidFontMutationKind.TierImproved: _mutTierImproved++; break;
            case SidFontMutationKind.CrossEvalTierSplit: _mutSplits++; break;
            case SidFontMutationKind.CrossEvalAlias: _mutAliases++; break;
            case SidFontMutationKind.CrossEvalRelocation: _mutReloc++; break;
            case SidFontMutationKind.CrossEntryInherited: _mutCrossEntry++; break;
            case SidFontMutationKind.AliasBreak: _mutAliasBreak++; break;
            case SidFontMutationKind.NoImprovement: _mutNoGain++; break;
            case SidFontMutationKind.SilentSkipped: _mutSilent++; break;
        }
        UpdateAuditCountersText();

        foreach (var td in ev.TierDiffs)
        {
            var stat = AuditTierStats.FirstOrDefault(s => string.Equals(s.Kind, td.Kind, StringComparison.OrdinalIgnoreCase));
            if (stat is null) continue;
            switch (td.Action)
            {
                case "new": stat.NewCount++; break;
                case "improved": stat.ImprovedCount++; break;
                case "inherited": stat.InheritedCount++; break;
                case "kept": stat.KeptCount++; break;
                case "pruned": stat.PrunedCount++; break;
            }
        }

        var (kindLabel, kindHex) = ev.Kind switch
        {
            SidFontMutationKind.CellImproved => ("Best+", "#10B981"),
            SidFontMutationKind.TierImproved => ("Tier+", "#84CC16"),
            SidFontMutationKind.AliasBreak => ("Alias-Break", "#38BDF8"),
            SidFontMutationKind.CrossEvalTierSplit => ("Tier-Split", "#A78BFA"),
            SidFontMutationKind.CrossEvalAlias => ("Cross-Alias", "#60A5FA"),
            SidFontMutationKind.CrossEvalRelocation => ("Relocation", "#F59E0B"),
            SidFontMutationKind.CrossEntryInherited => ("Cross-Entry", "#2DD4BF"),
            SidFontMutationKind.SilentSkipped => ("n/a", "#64748B"),
            _ => ("No-Gain", "#64748B"),
        };

        var culture = Loc.Instance.CurrentCulture;
        string deltaTxt = "—";
        IBrush deltaBrush = new SolidColorBrush(Color.Parse("#64748B"));
        if (ev.BeforeLoss is { } bl && ev.AfterLoss is { } al)
        {
            float d = al - bl;
            if (ev.Kind == SidFontMutationKind.NoImprovement && MathF.Abs(d) <= 1e-4f)
            {
                deltaTxt = "—";
            }
            else
            {
                deltaTxt = d.ToString("+0.000;-0.000;0.000", culture);
                deltaBrush = d < -1e-4f
                    ? new SolidColorBrush(Color.Parse("#10B981"))
                    : (d > 1e-4f ? new SolidColorBrush(Color.Parse("#F59E0B")) : new SolidColorBrush(Color.Parse("#64748B")));
            }
        }
        else if (ev.AfterLoss is { } alOnly)
        {
            deltaTxt = alOnly.ToString("F3", culture);
            deltaBrush = new SolidColorBrush(Color.Parse("#38BDF8"));
        }

        var diffVms = new List<ForgeMutationTierDiffVm>(ev.TierDiffs.Count);
        var tierShortParts = new List<string>(ev.TierDiffs.Count);
        foreach (var td in ev.TierDiffs)
        {
            IBrush aBrush = td.Action switch
            {
                "improved" => new SolidColorBrush(Color.Parse("#10B981")),
                "inherited" => new SolidColorBrush(Color.Parse("#2DD4BF")),
                "new" => new SolidColorBrush(Color.Parse("#38BDF8")),
                "pruned" => new SolidColorBrush(Color.Parse("#F59E0B")),
                _ => new SolidColorBrush(Color.Parse("#94A3B8")),
            };
            diffVms.Add(new ForgeMutationTierDiffVm(
                td.Kind,
                td.BeforeLoss is { } tb ? tb.ToString("F3", culture) : "—",
                td.AfterLoss is { } ta ? ta.ToString("F3", culture) : "—",
                td.Action,
                aBrush));
            if (td.Action is not "kept")
                tierShortParts.Add($"{td.Kind}:{td.Action}");
        }

        var row = new ForgeMutationRowVm(
            ev.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
            ev.EntryId,
            ev.EntryName,
            ev.CellKey,
            ev.Kind,
            kindLabel,
            new SolidColorBrush(Color.Parse(kindHex)),
            ev.SourceKey ?? "—",
            deltaTxt,
            deltaBrush,
            ev.Summary,
            tierShortParts.Count > 0 ? string.Join(" · ", tierShortParts) : ev.Summary,
            diffVms,
            ev.WorkerId);

        _allMutationRows.Insert(0, row);
        if (_allMutationRows.Count > 2000)
            _allMutationRows.RemoveRange(2000, _allMutationRows.Count - 2000);

        var grp = GetOrCreateAuditWorkerGroup(ev.WorkerId);
        grp.AllRows.Insert(0, row);
        if (grp.AllRows.Count > 400)
            grp.AllRows.RemoveRange(400, grp.AllRows.Count - 400);

        if (MatchesAuditFilter(row))
        {
            FilteredMutationRows.Insert(0, row);
            if (FilteredMutationRows.Count > 500)
                FilteredMutationRows.RemoveAt(FilteredMutationRows.Count - 1);
            grp.FilteredRows.Insert(0, row);
            if (grp.FilteredRows.Count > 120)
                grp.FilteredRows.RemoveAt(grp.FilteredRows.Count - 1);
            grp.FilteredCount = grp.FilteredRows.Count;
            SelectedMutationRow ??= row;
        }
    }

    private bool MatchesAuditFilter(ForgeMutationRowVm row)
    {
        bool kindOk = AuditKindFilterIndex switch
        {
            1 => row.Kind is not (SidFontMutationKind.NoImprovement or SidFontMutationKind.SilentSkipped),
            2 => row.Kind == SidFontMutationKind.CrossEvalTierSplit,
            3 => row.Kind is SidFontMutationKind.CrossEvalAlias or SidFontMutationKind.CrossEvalRelocation,
            4 => row.Kind == SidFontMutationKind.CrossEntryInherited,
            5 => row.Kind == SidFontMutationKind.AliasBreak,
            6 => row.Kind == SidFontMutationKind.NoImprovement,
            _ => true,
        };
        if (!kindOk) return false;
        string q = (AuditSearchText ?? "").Trim();
        if (q.Length == 0) return true;
        return row.EntryName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || row.CellKey.Contains(q, StringComparison.OrdinalIgnoreCase)
            || row.SourceText.Contains(q, StringComparison.OrdinalIgnoreCase)
            || row.Summary.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildFilteredMutationRows()
    {
        FilteredMutationRows.Clear();
        foreach (var row in _allMutationRows)
        {
            if (MatchesAuditFilter(row))
            {
                FilteredMutationRows.Add(row);
                if (FilteredMutationRows.Count >= 500)
                    break;
            }
        }
        foreach (var grp in AuditWorkerGroups)
        {
            grp.FilteredRows.Clear();
            foreach (var row in grp.AllRows)
            {
                if (MatchesAuditFilter(row))
                {
                    grp.FilteredRows.Add(row);
                    if (grp.FilteredRows.Count >= 120)
                        break;
                }
            }
            grp.FilteredCount = grp.FilteredRows.Count;
        }
    }

    private void StartAuditJobGroup(int workerId, ForgeWorkerVm worker, string entryId, string cellKey, string title)
    {
        if (_activeJobGroupByWorker.TryGetValue(workerId, out var prev) && prev.IsActive)
        {
            prev.MarkCompleted(prev.CompletedTitle, Loc.Instance["ForgeAuditStatusCompleted"], worker.ElapsedText, worker.LossText, improved: false, failed: false);
            _lastJobGroupByWorker[workerId] = prev;
        }
        var created = new ForgeAuditWorkerGroupVm(++_jobGroupSeq, workerId, worker, entryId, cellKey, title);
        _activeJobGroupByWorker[workerId] = created;
        _lastJobGroupByWorker[workerId] = created;
        AuditWorkerGroups.Insert(0, created);
        TrimCompletedAuditGroups();
    }

    private void CompleteAuditJobGroup(
        int workerId,
        string title,
        SidFontClusterState state,
        float? baselineLoss,
        float? bestLoss,
        string? aliasReason,
        string elapsed,
        bool wasImproved)
    {
        if (!_activeJobGroupByWorker.Remove(workerId, out var grp))
            return;

        var culture = Loc.Instance.CurrentCulture;
        bool improved = wasImproved || state is SidFontClusterState.Improved or SidFontClusterState.TierImproved;
        bool failed = state == SidFontClusterState.Failed;
        string lossStr = bestLoss is { } bl ? bl.ToString("F3", culture) : "—";
        string status;
        if (failed)
        {
            status = Loc.Instance["ForgeAuditStatusFailed"];
        }
        else if (state == SidFontClusterState.Skipped)
        {
            status = aliasReason switch
            {
                "mv_not_needed" => Loc.Instance["ForgeAuditStatusMvNotNeeded"],
                SidFontCellAlias.SilentProbeReason => Loc.Instance["ForgeAuditStatusSilentProbe"],
                _ => Loc.Instance["ForgeAuditStatusSkipped"],
            };
        }
        else if (state == SidFontClusterState.Aliased)
        {
            status = aliasReason switch
            {
                "percussive_decay" => Loc.Format("ForgeAuditStatusAliasDecay", lossStr),
                "velocity_invariant" => Loc.Format("ForgeAuditStatusAliasVel", lossStr),
                "cross_cell_invariant" => Loc.Format("ForgeAuditStatusAliasCross", lossStr),
                _ => Loc.Format("ForgeAuditStatusAliasKept", lossStr),
            };
        }
        else if (improved)
        {
            if (state == SidFontClusterState.TierImproved && !wasImproved)
                status = bestLoss is { } ta
                    ? Loc.Format("ForgeAuditStatusTierGainBest", ta.ToString("F3", culture))
                    : Loc.Instance["ForgeAuditStatusTierGain"];
            else if (baselineLoss is { } b && bestLoss is { } a)
                status = Loc.Format("ForgeAuditStatusImprovedDelta", b.ToString("F3", culture), a.ToString("F3", culture), (a - b).ToString("+0.000;-0.000", culture));
            else
                status = Loc.Format("ForgeAuditStatusImproved", lossStr);
        }
        else
        {
            status = Loc.Format("ForgeAuditStatusUnchanged", lossStr);
        }

        grp.MarkCompleted(title, status, elapsed, lossStr, improved, failed);
        _lastJobGroupByWorker[workerId] = grp;
        SortAuditWorkerGroups();
    }

    private void TrimCompletedAuditGroups()
    {
        const int maxGroups = 80;
        while (AuditWorkerGroups.Count > maxGroups)
        {
            int idx = -1;
            for (int i = AuditWorkerGroups.Count - 1; i >= 0; i--)
            {
                if (!AuditWorkerGroups[i].IsActive && AuditWorkerGroups[i].WorkerId >= 0)
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) break;
            AuditWorkerGroups.RemoveAt(idx);
        }
    }

    private ForgeAuditWorkerGroupVm GetOrCreateAuditWorkerGroup(int workerId)
    {
        if (workerId >= 0)
        {
            if (_activeJobGroupByWorker.TryGetValue(workerId, out var active))
                return active;
            if (_lastJobGroupByWorker.TryGetValue(workerId, out var recent))
                return recent;
        }

        var global = AuditWorkerGroups.FirstOrDefault(g => g.WorkerId < 0);
        if (global is not null)
            return global;

        var created = new ForgeAuditWorkerGroupVm(++_jobGroupSeq, -1, null, null, null, Loc.Instance["ForgeAuditPostPassTitle"]);
        AuditWorkerGroups.Add(created);
        SortAuditWorkerGroups();
        return created;
    }

    private void SyncAuditWorkerGroups()
    {
        foreach (var kv in _activeJobGroupByWorker)
            kv.Value.IsActive = kv.Value.Worker?.IsActive ?? false;
        SortAuditWorkerGroups();
    }

    private void SortAuditWorkerGroups()
    {
        var sorted = AuditWorkerGroups
            .OrderByDescending(g => g.IsActive)
            .ThenBy(g => g.IsActive ? g.WorkerId : 0)
            .ThenBy(g => g.WorkerId < 0 ? 1 : 0)
            .ThenByDescending(g => g.Sequence)
            .ToList();

        for (int targetIdx = 0; targetIdx < sorted.Count; targetIdx++)
        {
            int curIdx = AuditWorkerGroups.IndexOf(sorted[targetIdx]);
            if (curIdx >= 0 && curIdx != targetIdx)
                AuditWorkerGroups.Move(curIdx, targetIdx);
        }
    }

    [RelayCommand]
    private void DismissAuditGroup(ForgeAuditWorkerGroupVm? group)
    {
        if (group is null || group.IsActive) return;
        AuditWorkerGroups.Remove(group);
        if (_lastJobGroupByWorker.TryGetValue(group.WorkerId, out var last) && ReferenceEquals(last, group))
            _lastJobGroupByWorker.Remove(group.WorkerId);
        if (SelectedMutationRow is not null && group.AllRows.Contains(SelectedMutationRow))
            SelectedMutationRow = AuditWorkerGroups.SelectMany(g => g.FilteredRows).FirstOrDefault();
    }

    [RelayCommand]
    private void PlayMutationSid(ForgeMutationRowVm? row)
    {
        if (row is null) return;
        PlayCellAudioAsync(row.EntryId, row.CellKey, abCompare: false).FireAndForget();
    }

    [RelayCommand]
    private void PlayMutationAb(ForgeMutationRowVm? row)
    {
        if (row is null) return;
        PlayCellAudioAsync(row.EntryId, row.CellKey, abCompare: true).FireAndForget();
    }

    [RelayCommand]
    private void PlayWorkerSid(ForgeAuditWorkerGroupVm? group)
    {
        if (group is null) return;
        string? entryId = group.EntryId ?? group.Worker?.CurrentEntryId;
        string? cellKey = group.CellKey ?? group.Worker?.CurrentCellKey;
        if (!string.IsNullOrWhiteSpace(entryId) && !string.IsNullOrWhiteSpace(cellKey))
            PlayCellAudioAsync(entryId, cellKey, abCompare: false).FireAndForget();
    }

    [RelayCommand]
    private void PlayWorkerAb(ForgeAuditWorkerGroupVm? group)
    {
        if (group is null) return;
        string? entryId = group.EntryId ?? group.Worker?.CurrentEntryId;
        string? cellKey = group.CellKey ?? group.Worker?.CurrentCellKey;
        if (!string.IsNullOrWhiteSpace(entryId) && !string.IsNullOrWhiteSpace(cellKey))
            PlayCellAudioAsync(entryId, cellKey, abCompare: true).FireAndForget();
    }

    [RelayCommand]
    private void PlaySummaryCellSid(ForgeSummaryCellItem? item)
    {
        if (item is null) return;
        PlayCellAudioAsync(item.EntryId, item.CellKey, abCompare: false).FireAndForget();
    }

    [RelayCommand]
    private void PlaySummaryCellAb(ForgeSummaryCellItem? item)
    {
        if (item is null) return;
        PlayCellAudioAsync(item.EntryId, item.CellKey, abCompare: true).FireAndForget();
    }

    private async Task PlayCellAudioAsync(string entryId, string cellKey, bool abCompare)
    {
        if (string.IsNullOrWhiteSpace(entryId) || string.IsNullOrWhiteSpace(cellKey))
            return;

        string outPath = OutputPath;
        string sf2 = Sf2Path;
        int ms = IndexToMultispeed(MultispeedIndex);
        int stereoMode = _session.ViceStereoModeIndex;

        _entryCache.TryGetValue(entryId, out SidFontEntry? cachedEntry);

        float[]? stereo = await Task.Run(() =>
        {
            SidFontEntry? entry = cachedEntry;
            if (entry is null && !string.IsNullOrWhiteSpace(outPath) && File.Exists(outPath))
            {
                try
                {
                    var pack = SidFontArchive.Load(outPath);
                    ms = pack.Manifest.Multispeed;
                    entry = pack.Bank.Entries.FirstOrDefault(e => string.Equals(e.Id, entryId, StringComparison.OrdinalIgnoreCase));
                }
                catch
                {
                    return null;
                }
            }
            if (entry is null)
                return null;

            string reg = "mid", dur = "short", vel = "mid", art = "retrigger";
            if (!SidFontCellKey.TryParse(cellKey, out reg, out dur, out vel, out art))
            {
                var firstCell = entry.Cells.FirstOrDefault(c => c.Tiers.Count > 0);
                if (firstCell is not null)
                {
                    reg = firstCell.Register;
                    dur = firstCell.Duration;
                    vel = firstCell.VelocityBand;
                    art = firstCell.Articulation;
                }
            }

            var resolved = SidFontStack.ResolveCell(entry, reg, dur, vel, art);
            var tier = resolved?.Cell.Tiers.OrderBy(t => t.Loss).FirstOrDefault()
                ?? entry.Cells.SelectMany(c => c.Tiers).OrderBy(t => t.Loss).FirstOrDefault();
            if (tier is null)
                return null;

            bool isPerc = entry.GmPercNote is not null;
            int pitch = isPerc
                ? (entry.GmPercNote ?? 36)
                : (reg.ToLowerInvariant() switch { "low" => 48, "high" => 72, _ => 60 });
            float gate = isPerc
                ? 0.14f
                : (dur.ToLowerInvariant() switch { "long" => 0.55f, "sustained" => 1.05f, _ => 0.22f });
            float velDyn = vel.ToLowerInvariant() switch { "soft" => 0.48f, "hard" => 0.98f, _ => 0.78f };
            byte midiVel = (byte)(vel.ToLowerInvariant() switch { "soft" => 52, "hard" => 122, _ => 96 });
            bool isLegato = string.Equals(art, "legato", StringComparison.OrdinalIgnoreCase);

            float[] sidStereo = SidFontAuditionService.RenderStereoNote(tier, pitch, gate, velDyn, ms);
            if (!abCompare || string.IsNullOrWhiteSpace(sf2) || !File.Exists(sf2))
                return sidStereo;

            float[] sf2Mono;
            if (entry.ComboLayers is { Count: >= 2 } comboLayers)
            {
                sf2Mono = SidFontRenderer.RenderSf2ComboReferenceMono(
                    sf2, comboLayers, pitch, gate,
                    MathF.Max(0.35f, gate + 0.55f),
                    SidFontAuditionService.SampleRate,
                    midiVel);
            }
            else
            {
                int progOrPerc = entry.GmPercNote ?? entry.GmProgram ?? 0;
                sf2Mono = SidFontRenderer.RenderSf2ReferenceMono(
                    sf2, progOrPerc, isPerc, pitch, gate, midiVelocity: midiVel, legato: isLegato);
            }
            if (sf2Mono.Length == 0)
                return sidStereo;
            var sf2Stereo = SidFontRenderer.MonoToStereo(sf2Mono);
            return SidFontRenderer.ConcatStereoWithGap(sf2Stereo, sidStereo, gapSec: 0.22f);
        });

        if (!_disposed && stereo is { Length: >= 2 })
            PreviewAudioService.LoadStereoPcmAndPlay(stereo, SidFontAuditionService.SampleRate, stereoMode);
    }

#if DEBUG
    private static string? TryAutoUnpackDevSidFont(string outPath, SidFontFile file)
    {
        try
        {
            if (file.IsPartialLoad || string.IsNullOrWhiteSpace(outPath))
                return null;
            string fullOut = Path.GetFullPath(outPath);
            string? packDir = Path.GetDirectoryName(fullOut);
            if (string.IsNullOrEmpty(packDir) || !string.Equals(Path.GetFileName(packDir), "sidfonts", StringComparison.OrdinalIgnoreCase))
                return null;
            string? repoRoot = Path.GetDirectoryName(packDir);
            if (string.IsNullOrEmpty(repoRoot))
                return null;
            string packName = Path.GetFileNameWithoutExtension(fullOut);
            string srcDir = Path.Combine(repoRoot, "sidfonts-src", packName);
            if (!File.Exists(Path.Combine(srcDir, SidFontArchive.ManifestEntryName)))
                return null;

            string releaseTag = "sidfont-assets-v1";
            string? bundleFile = null;
            string? bundleSha256 = null;
            if (File.Exists(Path.Combine(srcDir, SidFontArchive.VisualsLockFileName)))
            {
                var prev = SidFontArchive.ReadVisualLock(srcDir);
                if (!string.IsNullOrWhiteSpace(prev.ReleaseTag))
                    releaseTag = prev.ReleaseTag;
                var (_, _, nextHashes) = SidFontArchive.CompactVisualsMultiProfile(file.GetAllProfileBanksSnapshot(), file.Visuals);
                if (prev.VisualHashes.SequenceEqual(nextHashes, StringComparer.Ordinal))
                {
                    bundleFile = prev.BundleFile;
                    bundleSha256 = prev.BundleSha256;
                }
            }
            string visualStore = Path.Combine(repoRoot, ".cache", "sidfont-visuals");
            SidFontArchive.SaveDirectory(srcDir, file, visualStore, releaseTag, bundleFile, bundleSha256);
            return bundleSha256 is null
                ? $"[DEBUG] Unpacked '{packName}' -> sidfonts-src (new visuals require publish-sidfont-assets.ps1)."
                : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AutoUnpackDevSidFont] Failed for '{outPath}': {ex.Message}");
            return $"[DEBUG] Auto-unpack skipped for '{Path.GetFileName(outPath)}': {ex.Message}";
        }
    }
#endif

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _preview.PropertyChanged -= OnPreviewPropertyChanged;
        _sidFont.StackChanged -= OnSidFontStackChanged;
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        _pollTimer.Stop();
        Cancel();
        _telemetry.Dispose();
    }
}
