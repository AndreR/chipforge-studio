using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using ChipForge.Gui.Services;

namespace ChipForge.Gui.ViewModels;

public sealed partial class ForgeViewModel
{
    public ObservableCollection<ForgeAuditWorkerGroupVm> AuditWorkerGroups { get; } = [];
    private readonly Dictionary<int, ForgeAuditWorkerGroupVm> _activeJobGroupByWorker = [];
    private readonly Dictionary<int, ForgeAuditWorkerGroupVm> _lastJobGroupByWorker = [];
    private long _jobGroupSeq;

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

    private static readonly IImmutableSolidColorBrush MutImprovedBrush = new ImmutableSolidColorBrush(Color.Parse("#10B981"));
    private static readonly IImmutableSolidColorBrush MutTierImprovedBrush = new ImmutableSolidColorBrush(Color.Parse("#84CC16"));
    private static readonly IImmutableSolidColorBrush MutSkyBrush = new ImmutableSolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IImmutableSolidColorBrush MutVioletBrush = new ImmutableSolidColorBrush(Color.Parse("#A78BFA"));
    private static readonly IImmutableSolidColorBrush MutBlueBrush = new ImmutableSolidColorBrush(Color.Parse("#60A5FA"));
    private static readonly IImmutableSolidColorBrush MutAmberBrush = new ImmutableSolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IImmutableSolidColorBrush MutInheritedBrush = new ImmutableSolidColorBrush(Color.Parse("#2DD4BF"));
    private static readonly IImmutableSolidColorBrush MutMutedBrush = new ImmutableSolidColorBrush(Color.Parse("#64748B"));
    private static readonly IImmutableSolidColorBrush MutKeptBrush = new ImmutableSolidColorBrush(Color.Parse("#94A3B8"));

    internal void HandleMutation(SidFontMutationEvent ev)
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

        var (kindLabel, kindBrush) = ev.Kind switch
        {
            SidFontMutationKind.CellImproved => ("Best+", MutImprovedBrush),
            SidFontMutationKind.TierImproved => ("Tier+", MutTierImprovedBrush),
            SidFontMutationKind.AliasBreak => ("Alias-Break", MutSkyBrush),
            SidFontMutationKind.CrossEvalTierSplit => ("Tier-Split", MutVioletBrush),
            SidFontMutationKind.CrossEvalAlias => ("Cross-Alias", MutBlueBrush),
            SidFontMutationKind.CrossEvalRelocation => ("Relocation", MutAmberBrush),
            SidFontMutationKind.CrossEntryInherited => ("Cross-Entry", MutInheritedBrush),
            SidFontMutationKind.SilentSkipped => ("n/a", MutMutedBrush),
            _ => ("No-Gain", MutMutedBrush),
        };

        var culture = Loc.Instance.CurrentCulture;
        string deltaTxt = "—";
        IBrush deltaBrush = MutMutedBrush;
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
                    ? MutImprovedBrush
                    : (d > 1e-4f ? MutAmberBrush : MutMutedBrush);
            }
        }
        else if (ev.AfterLoss is { } alOnly)
        {
            deltaTxt = alOnly.ToString("F3", culture);
            deltaBrush = MutSkyBrush;
        }

        var diffVms = new List<ForgeMutationTierDiffVm>(ev.TierDiffs.Count);
        List<string>? tierShortParts = null;
        foreach (var td in ev.TierDiffs)
        {
            IBrush aBrush = td.Action switch
            {
                "improved" => MutImprovedBrush,
                "inherited" => MutInheritedBrush,
                "new" => MutSkyBrush,
                "pruned" => MutAmberBrush,
                _ => MutKeptBrush,
            };
            diffVms.Add(new ForgeMutationTierDiffVm(
                td.Kind,
                td.BeforeLoss is { } tb ? tb.ToString("F3", culture) : "—",
                td.AfterLoss is { } ta ? ta.ToString("F3", culture) : "—",
                td.Action,
                aBrush));
            if (td.Action is not "kept")
                (tierShortParts ??= new List<string>(ev.TierDiffs.Count)).Add($"{td.Kind}:{td.Action}");
        }

        string localizedSummary = FormatMutationSummary(ev, culture);
        var row = new ForgeMutationRowVm(
            ev.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
            ev.EntryId,
            ev.EntryName,
            ev.CellKey,
            ev.Kind,
            kindLabel,
            kindBrush,
            ev.SourceKey ?? "—",
            deltaTxt,
            deltaBrush,
            localizedSummary,
            tierShortParts is { Count: > 0 } ? string.Join(" · ", tierShortParts) : localizedSummary,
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

    private static string FormatMutationSummary(SidFontMutationEvent ev, System.Globalization.CultureInfo culture)
    {
        string Fmt(float? v) => v is { } f ? f.ToString("F3", culture) : "—";
        string src = ev.SourceKey ?? "—";
        return ev.Reason switch
        {
            SidFontMutationReason.SilentSf2Probe => Loc.Instance["ForgeAuditMutSilentSf2Probe"],
            SidFontMutationReason.MvNotNeeded => Loc.Format("ForgeAuditMutMvNotNeeded", Fmt(ev.AfterLoss)),
            SidFontMutationReason.NoValidCandidate => Loc.Instance["ForgeAuditMutNoValidCandidate"],
            SidFontMutationReason.AliasKept => Loc.Format("ForgeAuditMutAliasKept", Fmt(ev.BeforeLoss), ev.Detail ?? "—"),
            SidFontMutationReason.AliasBrokenToOwnCell => Loc.Format("ForgeAuditMutAliasBroken", Fmt(ev.BeforeLoss), Fmt(ev.AfterLoss)),
            SidFontMutationReason.CellBuilt => Loc.Format("ForgeAuditMutCellBuilt", Fmt(ev.AfterLoss)),
            SidFontMutationReason.CellBestImproved => Loc.Format("ForgeAuditMutBestImproved", Fmt(ev.BeforeLoss), Fmt(ev.AfterLoss)),
            SidFontMutationReason.TierImproved => Loc.Format("ForgeAuditMutTierImproved", Fmt(ev.AfterLoss)),
            SidFontMutationReason.NoImprovement => Loc.Format("ForgeAuditMutNoImprovement", Fmt(ev.AfterLoss)),
            SidFontMutationReason.DrumNoValidCandidate => Loc.Instance["ForgeAuditMutDrumNoValidCandidate"],
            SidFontMutationReason.DrumBuilt => Loc.Format("ForgeAuditMutDrumBuilt", Fmt(ev.AfterLoss)),
            SidFontMutationReason.DrumBestImproved => Loc.Format("ForgeAuditMutDrumBestImproved", Fmt(ev.BeforeLoss), Fmt(ev.AfterLoss)),
            SidFontMutationReason.DrumTierImproved => Loc.Format("ForgeAuditMutDrumTierImproved", Fmt(ev.AfterLoss)),
            SidFontMutationReason.DrumUnchanged => Loc.Format("ForgeAuditMutDrumUnchanged", Fmt(ev.AfterLoss)),
            SidFontMutationReason.SustainedAlias => Loc.Format("ForgeAuditMutSustainedAlias", src, ev.Detail ?? "—"),
            SidFontMutationReason.VelocityAlias => FormatVelocityAliasSummary(src, ev.Detail),
            SidFontMutationReason.CrossCellAlias => Loc.Format("ForgeAuditMutCrossCellAlias", src, ev.Detail ?? Fmt(ev.AfterLoss)),
            SidFontMutationReason.CrossEvalRelocation => Loc.Format("ForgeAuditMutRelocation", ev.CellKey, src, ev.Detail ?? "—"),
            SidFontMutationReason.CrossEvalFullAlias => Loc.Format("ForgeAuditMutFullAlias", src, Fmt(ev.BeforeLoss), Fmt(ev.AfterLoss)),
            SidFontMutationReason.CrossEvalTierSplit => Loc.Format("ForgeAuditMutTierSplit", src, ev.Detail ?? ""),
            SidFontMutationReason.CrossEvalAliasFilled => Loc.Format("ForgeAuditMutAliasFilled", src, Fmt(ev.AfterLoss)),
            SidFontMutationReason.CrossEvalAliasRedirected => Loc.Format("ForgeAuditMutAliasRedirected", src, Fmt(ev.BeforeLoss), Fmt(ev.AfterLoss)),
            SidFontMutationReason.CrossEntryInherited => Loc.Format("ForgeAuditMutCrossEntryInherited", ev.Detail ?? ""),
            SidFontMutationReason.CrossEntryPromotedFromAlias => Loc.Format("ForgeAuditMutCrossEntryPromoted", Fmt(ev.AfterLoss)),
            _ => ev.Summary,
        };
    }

    private static string FormatVelocityAliasSummary(string src, string? detail)
    {
        if (!string.IsNullOrEmpty(detail))
        {
            int sep = detail.IndexOf('|');
            if (sep > 0 && sep + 1 < detail.Length)
                return Loc.Format("ForgeAuditMutVelocityAlias", src, detail[..sep], detail[(sep + 1)..]);
        }
        return Loc.Format("ForgeAuditMutVelocityAlias", src, "—", "—");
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
}
