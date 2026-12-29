using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ChipForge.Core.SidFont;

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
