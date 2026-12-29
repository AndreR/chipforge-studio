using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.ViewModels;

public sealed partial class ForgeViewModel
{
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
}
