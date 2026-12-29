using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

public sealed partial class SidFontBuilderService
{
    private void RunAutoTrainerLoop(BuildRunContext ctx, List<MelodicWorkItem> melodicWork, List<DrumWorkItem> drumWork)
    {
            var schedLock = new object();
            long trainerSeq = 0;
            int statsTotalRuns = 0;
            int statsImprovedRuns = 0;
            float statsTotalGain = 0f;
            string? statsBestLabel = null;
            float statsBestGain = 0f;
            int statsAliasBreaks = 0;
            int statsRipples = 0;
            int statsMvEscalations = 0;
            var recentGains = new List<SidFontAutoTrainerHit>(8);
            var bestGainByCell = new Dictionary<(string EntryId, string CellKey), SidFontAutoTrainerHit>();
            var jobs = new List<AutoTrainerJob>(melodicWork.Count + drumWork.Count);

            lock (ctx.Sync)
            {
                foreach (var m in melodicWork)
                {
                    ctx.EntryMap.TryGetValue(m.EntryId, out var e);
                    string trackedCellKey = m.LegatoRepairOnly
                        ? SidFontCellKey.Format(m.Reg, m.Dur, m.Vel, "legato")
                        : m.CellKey;
                    SidFontCell? trackedCell = e?.Cells.FirstOrDefault(c =>
                        string.Equals(
                            SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation),
                            trackedCellKey,
                            StringComparison.OrdinalIgnoreCase)
                        && c.Tiers.Count > 0);
                    SidFontCellAlias? trackedAlias = null;
                    e?.Aliases?.TryGetValue(trackedCellKey, out trackedAlias);
                    float? med = e is not null ? SidFontDeviationHelper.ComputeEntryMedianLoss(e) : null;
                    float dev = e is not null
                        ? SidFontDeviationHelper.ComputeCellDeviation(e, trackedCell, trackedAlias, ctx.Options.DeviationMetric, med, trackedCellKey)
                        : m.DeviationDelta;
                    SidFontTier? bt = trackedCell?.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                    float? crossEstimate = (bt is null && trackedAlias is null && e is not null)
                        ? SidFontDeviationHelper.ComputeCrossMatrixForTarget(e, trackedCellKey, med).BestCrossLoss
                        : null;
                    float bestLoss = bt?.Loss ?? trackedAlias?.EvalLoss ?? crossEstimate ?? 4.0f;
                    jobs.Add(new AutoTrainerJob
                    {
                        Melodic = m,
                        EntryId = m.EntryId,
                        EntryName = m.EntryName,
                        CellKey = trackedCellKey,
                        SlotIndex = m.SlotIndex,
                        BestLoss = float.IsFinite(bestLoss) ? bestLoss : 4.0f,
                        SpecCorr2D = bt?.SpecCorr2D ?? 0.7f,
                        SpecDeltaDb = bt?.SpecDeltaDb ?? 6.0f,
                        DeviationDelta = dev,
                        HasMultiVoice = trackedCell?.Tiers.Any(t => t.Voices >= 2) ?? false,
                        IsAlias = trackedCell is null && trackedAlias is not null,
                        HistoricalRestarts = trackedCell?.TotalRestarts ?? trackedAlias?.TotalRestarts ?? 0,
                    });
                }
                foreach (var d in drumWork)
                {
                    SidFontTier? bt = d.ExistingCell?.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                    float bestLoss = bt?.Loss ?? 4.0f;
                    jobs.Add(new AutoTrainerJob
                    {
                        Drum = d,
                        EntryId = d.EntryId,
                        EntryName = d.EntryName,
                        CellKey = d.CellKey,
                        SlotIndex = d.SlotIndex,
                        BestLoss = float.IsFinite(bestLoss) ? bestLoss : 4.0f,
                        SpecCorr2D = bt?.SpecCorr2D ?? 0.7f,
                        SpecDeltaDb = bt?.SpecDeltaDb ?? 6.0f,
                        DeviationDelta = d.DeviationDelta,
                        HasMultiVoice = d.ExistingCell?.Tiers.Any(t => t.Voices >= 2) ?? false,
                        IsAlias = false,
                        HistoricalRestarts = d.ExistingCell?.TotalRestarts ?? 0,
                    });
                }
            }

            static (float Mean, float Median) ComputePoolStats(List<AutoTrainerJob> pool)
            {
                if (pool.Count == 0) return (0f, 0f);
                var vals = new List<float>(pool.Count);
                double sum = 0.0;
                foreach (var j in pool)
                {
                    if (float.IsFinite(j.BestLoss))
                    {
                        vals.Add(j.BestLoss);
                        sum += j.BestLoss;
                    }
                }
                if (vals.Count == 0) return (0f, 0f);
                vals.Sort();
                int m = vals.Count / 2;
                float median = (vals.Count & 1) == 1 ? vals[m] : 0.5f * (vals[m - 1] + vals[m]);
                return ((float)(sum / vals.Count), median);
            }

            var (initialPoolMean, initialPoolMedian) = ComputePoolStats(jobs);
            OnAutoTrainerStats?.Invoke(new SidFontAutoTrainerStats(
                0, 0, jobs.Count, initialPoolMedian, initialPoolMedian, initialPoolMean, initialPoolMean, 0f, 0, null, 0f, 0, 0, 0, [], []));

            int trainerWorkers = Math.Min(ctx.Workers, jobs.Count);
            var trainerTasks = new Task[trainerWorkers];
            for (int tw = 0; tw < trainerWorkers; tw++)
            {
                int workerId = tw;
                trainerTasks[tw] = Task.Run(() =>
                {
                    while (!ctx.Ct.IsCancellationRequested && Volatile.Read(ref ctx.StoppedByTimeLimit) == 0)
                    {
                        if (ctx.Options.DynamicWorkers)
                            WaitForDynamicWorkerGate(workerId, ctx.Ct, () => !ctx.Ct.IsCancellationRequested);
                        if (ctx.Ct.IsCancellationRequested || Volatile.Read(ref ctx.StoppedByTimeLimit) != 0)
                            break;

                        try { _pauseGate.Wait(ctx.Ct); } catch (OperationCanceledException) { break; }
                        if (ctx.Ct.IsCancellationRequested) break;

                        if (ctx.Options.LimitMinutes > 0.0 && ctx.SwTotal.Elapsed.TotalMinutes >= ctx.Options.LimitMinutes)
                        {
                            Interlocked.Exchange(ref ctx.StoppedByTimeLimit, 1);
                            break;
                        }

                        AutoTrainerJob? chosen = null;
                        AutoTrainerJob? chosenIdle = null;
                        float chosenScore = float.NegativeInfinity;
                        float chosenIdleScore = float.NegativeInfinity;
                        long seqSnap;
                        bool drainExhausted = false;
                        lock (schedLock)
                        {
                            seqSnap = ++trainerSeq;
                            HashSet<string>? inFlightEntries = null;
                            foreach (var j in jobs)
                            {
                                if (j.InFlight)
                                    (inFlightEntries ??= new HashSet<string>(StringComparer.Ordinal)).Add(j.EntryId);
                            }

                            foreach (var job in jobs)
                            {
                                if (job.InFlight) continue;
                                if (ctx.TargetLoss > 0f && job.BestLoss <= ctx.TargetLoss)
                                    continue;
                                if (ctx.Options.BucketDrainOnly && (job.Melodic is { LegatoRepairOnly: true }
                                    ? job.SessionAttempts >= 1
                                    : ctx.BucketStore is { } bs && bs.GetBestUnconsumedScore($"{job.EntryId}|{job.CellKey}", includeMulti: ctx.Options.CrossSid) is null))
                                    continue;
                                bool isDrum = job.Drum is not null;
                                var (veryCloseMax, goodMax, compromiseMax) = SidFontLossScale.GetThresholds(isDrum);
                                float excessLoss = Math.Max(0f, job.BestLoss - veryCloseMax);
                                float baseScore = job.BestLoss
                                    + excessLoss * excessLoss * 0.5f
                                    + (1f - Math.Clamp(job.SpecCorr2D, 0f, 1f)) * 1.5f
                                    + Math.Max(0f, job.SpecDeltaDb - 3f) * 0.05f
                                    + job.DeviationDelta * 1.2f;
                                float mvBonus = (ctx.Options.SameChipMultiVoice || ctx.Options.CrossSid) && !job.HasMultiVoice ? 0.35f : 0f;
                                float aliasBonus = job.IsAlias && job.DeviationDelta > 0.15f ? 0.50f : 0f;
                                float greenSuppression = !job.IsAlias && job.BestLoss <= veryCloseMax
                                    ? 0.06f
                                    : (!job.IsAlias && job.BestLoss <= goodMax ? 0.14f : 1f);
                                float redPriority = job.BestLoss > compromiseMax
                                    ? 1.6f
                                    : (job.BestLoss > goodMax ? 1.15f : 1.0f);
                                float damping = 1f + 0.35f * job.SessionAttempts + 0.06f * Math.Min(job.HistoricalRestarts, 30)
                                    + (job.ConsecutiveNoGain >= 2 ? 1.5f * (job.ConsecutiveNoGain - 1) : 0f);
                                float cooldownPenalty = job.CooldownUntilSeq > seqSnap ? 0.50f : 1f;
                                float score = ((baseScore + mvBonus + aliasBonus) * greenSuppression * redPriority + job.RippleBoost) * cooldownPenalty / damping;
                                bool entryBusy = inFlightEntries is not null && inFlightEntries.Contains(job.EntryId);
                                if (!entryBusy && score > chosenIdleScore)
                                {
                                    chosenIdleScore = score;
                                    chosenIdle = job;
                                }
                                if (score > chosenScore)
                                {
                                    chosenScore = score;
                                    chosen = job;
                                }
                            }
                            if (chosenIdle is not null)
                            {
                                chosen = chosenIdle;
                                chosenScore = chosenIdleScore;
                            }
                            if (chosen is not null)
                            {
                                chosen.InFlight = true;
                            }
                            else if (inFlightEntries is null)
                            {
                                if (ctx.TargetLoss > 0f && jobs.All(j => j.BestLoss <= ctx.TargetLoss))
                                {
                                    drainExhausted = true;
                                }
                                else if (ctx.Options.BucketDrainOnly && ctx.BucketStore is { } drainBs)
                                {
                                    bool allNull = true;
                                    foreach (var j in jobs)
                                    {
                                        if (ctx.TargetLoss > 0f && j.BestLoss <= ctx.TargetLoss)
                                            continue;
                                        if (j.Melodic is { LegatoRepairOnly: true } && j.SessionAttempts == 0)
                                        {
                                            allNull = false;
                                            break;
                                        }
                                        if (drainBs.GetBestUnconsumedScore($"{j.EntryId}|{j.CellKey}", includeMulti: ctx.Options.CrossSid) is not null)
                                        {
                                            allNull = false;
                                            break;
                                        }
                                    }
                                    drainExhausted = allNull;
                                }
                            }
                        }

                        if (chosen is null)
                        {
                            if (drainExhausted)
                                break;
                            Thread.Sleep(100);
                            continue;
                        }

                        bool coldStart = chosen.Melodic is not null && chosen.EscalationStage == 1 && !chosen.IsAlias;
                        string reason = chosen.IsAlias
                            ? "Alias-Break"
                            : (chosen.RippleBoost > 0.1f
                                ? "Ripple"
                                : (coldStart
                                    ? "Kaltstart"
                                    : (chosen.EscalationStage >= 2 && !chosen.HasMultiVoice && (ctx.Options.SameChipMultiVoice || ctx.Options.CrossSid)
                                        ? "2V-Eskal."
                                        : (chosen.DeviationDelta >= 0.20f ? $"Δ+{chosen.DeviationDelta:F2}" : "Schwachstelle"))));
                        OnAutoTrainerWorkerAssigned?.Invoke(workerId, reason);
                        OnLog?.Invoke(string.Create(CultureInfo.InvariantCulture,
                            $"[AutoTrainer] W{workerId + 1} -> {chosen.EntryName} [{chosen.CellKey}] ({reason}, score={chosenScore:F2})"));

                        float oldLoss = chosen.BestLoss;
                        SidFontCell? prevCellSnap = chosen.Melodic?.ExistingCell ?? chosen.Drum?.ExistingCell;
                        try
                        {
                            if (chosen.Melodic is { } m)
                            {
                                bool mvOnly = chosen.EscalationStage >= 2
                                    && !chosen.IsAlias
                                    && !chosen.HasMultiVoice
                                    && !m.LegatoRepairOnly
                                    && m.ExistingCell is not null
                                    && (ctx.Options.SameChipMultiVoice || ctx.Options.CrossSid);
                                var updatedM = m with
                                {
                                    BaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(m.BaseSeed, chosen.SessionAttempts),
                                    ForceNative = chosen.IsAlias || coldStart || m.ForceNative,
                                };
                                ProcessMelodicItem(
                                    ctx,
                                    updatedM,
                                    workerId,
                                    forceNativeOverride: chosen.IsAlias || coldStart,
                                    mvOnlyOverride: mvOnly,
                                    ignoreWarmSeedOverride: coldStart);
                                FinalizeEntryAliases(ctx, chosen.EntryId, workerId);
                            }
                            else if (chosen.Drum is { } d)
                            {
                                var updatedD = d with
                                {
                                    BaseSeed = SidFontSeedHelper.ComputeSeedForRestartPass(d.BaseSeed, chosen.SessionAttempts),
                                };
                                ProcessDrumItem(ctx, updatedD, workerId);
                            }
                        }
                        finally
                        {
                            lock (schedLock)
                            {
                                float newLoss = oldLoss;
                                lock (ctx.Sync)
                                {
                                    if (ctx.EntryMap.TryGetValue(chosen.EntryId, out var curE))
                                    {
                                        SidFontCell? curC = curE.Cells.FirstOrDefault(c =>
                                            string.Equals(
                                                SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation),
                                                chosen.CellKey,
                                                StringComparison.OrdinalIgnoreCase)
                                            && c.Tiers.Count > 0);
                                        SidFontCellAlias? curA = null;
                                        curE.Aliases?.TryGetValue(chosen.CellKey, out curA);

                                            SidFontCell? curBaseRetrigC = chosen.Melodic is { LegatoRepairOnly: true }
                                                ? curE.Cells.FirstOrDefault(c =>
                                                    string.Equals(
                                                        SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation),
                                                        chosen.Melodic.CellKey,
                                                        StringComparison.OrdinalIgnoreCase)
                                                    && c.Tiers.Count > 0)
                                                : curC;
                                            SidFontCellAlias? curBaseRetrigA = null;
                                            if (chosen.Melodic is { LegatoRepairOnly: true } && curBaseRetrigC is null)
                                                curE.Aliases?.TryGetValue(chosen.Melodic.CellKey, out curBaseRetrigA);

                                            if (curC is not null)
                                            {
                                                SidFontTier? bt = curC.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                                                newLoss = bt?.Loss ?? oldLoss;
                                                chosen.BestLoss = newLoss;
                                                chosen.SpecCorr2D = bt?.SpecCorr2D ?? chosen.SpecCorr2D;
                                                chosen.SpecDeltaDb = bt?.SpecDeltaDb ?? chosen.SpecDeltaDb;
                                                chosen.HasMultiVoice = curC.Tiers.Any(t => t.Voices >= 2);
                                                chosen.IsAlias = false;
                                                chosen.HistoricalRestarts = curC.TotalRestarts;
                                                if (chosen.Melodic is not null)
                                                {
                                                    chosen.Melodic = chosen.Melodic with
                                                    {
                                                        ExistingCell = curBaseRetrigC,
                                                        ExistingAlias = curBaseRetrigC is null ? curBaseRetrigA : null
                                                    };
                                                }
                                                else if (chosen.Drum is not null)
                                                {
                                                    chosen.Drum = chosen.Drum with { ExistingCell = curC };
                                                }
                                            }
                                            else if (curA is not null)
                                            {
                                                newLoss = curA.EvalLoss ?? oldLoss;
                                                chosen.BestLoss = newLoss;
                                                chosen.IsAlias = true;
                                                if (chosen.Melodic is not null)
                                                {
                                                    chosen.Melodic = chosen.Melodic with
                                                    {
                                                        ExistingCell = curBaseRetrigC,
                                                        ExistingAlias = curBaseRetrigC is null ? curBaseRetrigA : null
                                                    };
                                                }
                                            }

                                        // Sync sibling jobs of the same EntryId after FinalizeEntryAliases
                                        foreach (var sib in jobs)
                                        {
                                            if (!string.Equals(sib.EntryId, chosen.EntryId, StringComparison.Ordinal) || ReferenceEquals(sib, chosen))
                                                continue;
                                            SidFontCell? sibC = curE.Cells.FirstOrDefault(c =>
                                                string.Equals(
                                                    SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation),
                                                    sib.CellKey,
                                                    StringComparison.OrdinalIgnoreCase)
                                                && c.Tiers.Count > 0);
                                            SidFontCellAlias? sibA = null;
                                            curE.Aliases?.TryGetValue(sib.CellKey, out sibA);
                                            SidFontCell? sibBaseC = sib.Melodic is { LegatoRepairOnly: true }
                                                ? curE.Cells.FirstOrDefault(c =>
                                                    string.Equals(
                                                        SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation),
                                                        sib.Melodic.CellKey,
                                                        StringComparison.OrdinalIgnoreCase)
                                                    && c.Tiers.Count > 0)
                                                : sibC;
                                            SidFontCellAlias? sibBaseA = null;
                                            if (sib.Melodic is { LegatoRepairOnly: true } && sibBaseC is null)
                                                curE.Aliases?.TryGetValue(sib.Melodic.CellKey, out sibBaseA);
                                            if (sibC is not null)
                                            {
                                                SidFontTier? sibBt = sibC.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
                                                sib.IsAlias = false;
                                                sib.BestLoss = sibBt?.Loss ?? sib.BestLoss;
                                                sib.HasMultiVoice = sibC.Tiers.Any(t => t.Voices >= 2);
                                                sib.HistoricalRestarts = sibC.TotalRestarts;
                                                if (sib.Melodic is not null)
                                                    sib.Melodic = sib.Melodic with { ExistingCell = sibBaseC, ExistingAlias = sibBaseC is null ? sibBaseA : null };
                                            }
                                            else if (sibA is not null)
                                            {
                                                sib.IsAlias = true;
                                                sib.BestLoss = sibA.EvalLoss ?? sib.BestLoss;
                                                if (sib.Melodic is not null)
                                                    sib.Melodic = sib.Melodic with { ExistingCell = sibBaseC, ExistingAlias = sibBaseC is null ? sibBaseA : null };
                                            }
                                        }
                                        float? med = SidFontDeviationHelper.ComputeEntryMedianLoss(curE);
                                        chosen.DeviationDelta = SidFontDeviationHelper.ComputeCellDeviation(
                                            curE, curC, curA, ctx.Options.DeviationMetric, med, chosen.CellKey);
                                    }
                                }

                                float gain = oldLoss - newLoss;
                                bool anyTierImproved = false;
                                float bestTierGain = 0f;
                                if (gain < 0.0005f && prevCellSnap is not null)
                                {
                                    SidFontCell? updatedCellSnap = chosen.Melodic?.ExistingCell ?? chosen.Drum?.ExistingCell;
                                    if (updatedCellSnap is not null && AnyTierImproved(prevCellSnap.Tiers, updatedCellSnap.Tiers))
                                    {
                                        anyTierImproved = true;
                                        var prevByKind = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
                                        foreach (var pt in prevCellSnap.Tiers)
                                            prevByKind[pt.Kind] = prevByKind.TryGetValue(pt.Kind, out float cur) ? Math.Min(cur, pt.Loss) : pt.Loss;
                                        foreach (var nt in updatedCellSnap.Tiers)
                                        {
                                            if (prevByKind.TryGetValue(nt.Kind, out float oldTl) && nt.Loss < oldTl - 1e-4f)
                                                bestTierGain = Math.Max(bestTierGain, oldTl - nt.Loss);
                                        }
                                    }
                                }

                                chosen.SessionAttempts++;
                                chosen.LastGain = Math.Max(gain, bestTierGain);
                                chosen.RippleBoost = 0f;
                                chosen.InFlight = false;

                                statsTotalRuns++;
                                if (reason == "Alias-Break") statsAliasBreaks++;
                                else if (reason == "Ripple") statsRipples++;
                                else if (reason == "2V-Eskal.") statsMvEscalations++;

                                if (gain >= 0.0005f || anyTierImproved)
                                {
                                    float effectiveGain = gain >= 0.0005f ? gain : bestTierGain;
                                    string hitReason = gain >= 0.0005f ? reason : $"{reason}·Tier";
                                    statsImprovedRuns++;
                                    if (gain >= 0.0005f)
                                    {
                                        statsTotalGain += gain;
                                        if (gain > statsBestGain)
                                        {
                                            statsBestGain = gain;
                                            statsBestLabel = chosen.EntryName;
                                        }
                                    }
                                    var hit = new SidFontAutoTrainerHit(
                                        chosen.EntryId,
                                        chosen.EntryName,
                                        chosen.CellKey,
                                        oldLoss,
                                        newLoss,
                                        effectiveGain,
                                        hitReason);
                                    recentGains.Insert(0, hit);
                                    if (recentGains.Count > 30)
                                        recentGains.RemoveAt(recentGains.Count - 1);
                                    if (gain >= 0.0005f)
                                    {
                                        var cellTuple = (chosen.EntryId, chosen.CellKey);
                                        if (bestGainByCell.TryGetValue(cellTuple, out var prevBestHit))
                                        {
                                            bestGainByCell[cellTuple] = prevBestHit with
                                            {
                                                NewLoss = newLoss,
                                                Gain = prevBestHit.Gain + gain,
                                                Reason = reason,
                                            };
                                        }
                                        else
                                        {
                                            bestGainByCell[cellTuple] = hit;
                                        }
                                    }
                                    chosen.ConsecutiveNoGain = 0;
                                    chosen.CooldownUntilSeq = 0;
                                    if (gain >= 0.005f)
                                    {
                                        foreach (var sib in jobs)
                                        {
                                            if (!ReferenceEquals(sib, chosen) && string.Equals(sib.EntryId, chosen.EntryId, StringComparison.Ordinal))
                                            {
                                                sib.RippleBoost = Math.Min(2.0f, sib.RippleBoost + 0.8f);
                                                sib.CooldownUntilSeq = 0;
                                            }
                                        }
                                    }
                                    ctx.CheckpointWriter.RequestSave();
                                }
                                else
                                {
                                    chosen.ConsecutiveNoGain++;
                                    if (chosen.ConsecutiveNoGain >= 2)
                                        chosen.CooldownUntilSeq = trainerSeq + Math.Max(2, trainerWorkers * 2);
                                    chosen.EscalationStage = Math.Min(2, chosen.EscalationStage + 1);
                                }

                                int cooldownCount = 0;
                                foreach (var j in jobs)
                                    if (j.CooldownUntilSeq > trainerSeq)
                                        cooldownCount++;
                                var (curPoolMean, curPoolMedian) = ComputePoolStats(jobs);
                                var topGainsSnap = bestGainByCell.Values
                                    .OrderByDescending(x => x.Gain)
                                    .ToList();
                                var recentGainsSnap = recentGains.ToList();
                                OnAutoTrainerStats?.Invoke(new SidFontAutoTrainerStats(
                                    statsTotalRuns,
                                    statsImprovedRuns,
                                    jobs.Count,
                                    initialPoolMedian,
                                    curPoolMedian,
                                    initialPoolMean,
                                    curPoolMean,
                                    statsTotalGain,
                                    cooldownCount,
                                    statsBestLabel,
                                    statsBestGain,
                                    statsAliasBreaks,
                                    statsRipples,
                                    statsMvEscalations,
                                    topGainsSnap,
                                    recentGainsSnap));
                            }
                        }
                    }
                }, ctx.Ct);
            }
            Task.WaitAll(trainerTasks);
    }

    private SidFontBuildSummary RunReevaluateCore(SidFontBuildOptions options, CancellationToken ct)
    {
        s_sf2ProbeCache.Clear();
        try
        {
            return RunReevaluateCoreImpl(options, ct);
        }
        finally
        {
            NativeDsp.chipforge_set_active_workers_hint(0);
            s_sf2ProbeCache.Clear();
        }
    }

    private SidFontBuildSummary RunReevaluateCoreImpl(SidFontBuildOptions options, CancellationToken ct)
    {
        string outPath = options.OutputPath;
        if (!File.Exists(outPath))
            throw new FileNotFoundException($"SidFont archive not found for re-evaluation: '{outPath}'", outPath);

        string sf2Path = options.Sf2Path;
        var swTotal = Stopwatch.StartNew();
        string? resolvedProfile = !string.IsNullOrWhiteSpace(options.Profile)
            ? options.Profile.Trim().ToLowerInvariant()
            : null;
        if (resolvedProfile is null && (options.HasExplicitChip || options.HasExplicitMultispeed))
        {
            var manifestMeta = SidFontArchive.ReadManifestOnly(outPath);
            string defProfile = manifestMeta.ResolveDefaultProfile();
            var (defChip, defMs) = SidFontManifest.ParseProfileKey(defProfile);
            string targetChip = options.HasExplicitChip
                ? (string.Equals(options.Chip, "6581", StringComparison.OrdinalIgnoreCase) ? "6581" : "8580")
                : (string.IsNullOrWhiteSpace(manifestMeta.PrimaryChip) ? defChip : manifestMeta.PrimaryChip);
            int targetMs = options.HasExplicitMultispeed
                ? (options.Multispeed is 1 or 2 or 4 ? options.Multispeed : throw new ArgumentException($"Invalid Multispeed '{options.Multispeed}'. Expected 1|2|4.", nameof(options)))
                : (manifestMeta.Multispeed is 1 or 2 or 4 ? manifestMeta.Multispeed : defMs);
            resolvedProfile = SidFontManifest.BuildProfileKey(targetChip, targetMs);
        }

        SidFontFile existing = SidFontArchive.Load(outPath, profile: resolvedProfile, loadAllProfiles: true);
        var (migrated, reclass4v, reclass6v, stripped1v) = SidFontArchive.MigrateIllegalRingModTiers(existing);
        if (reclass4v > 0 || reclass6v > 0 || stripped1v > 0)
        {
            existing = migrated;
            OnLog?.Invoke(
                $"[sidfont-reeval] Migrated illegal RingMod/Sync tiers: stripped1v={stripped1v}, reclassified4v={reclass4v}, reclassified6v={reclass6v}.");
        }

        if (existing.Manifest.SourceSf2 is { FileName: { Length: > 0 } expectedSf2 }
            && !string.Equals(Path.GetFileName(sf2Path), expectedSf2, StringComparison.OrdinalIgnoreCase))
        {
            OnLog?.Invoke($"[sidfont-reeval] Warning: archive was built from '{expectedSf2}', re-evaluating with '{Path.GetFileName(sf2Path)}'.");
        }

        bool is6581 = string.Equals(existing.Manifest.PrimaryChip, "6581", StringComparison.OrdinalIgnoreCase);
        string modelNorm = is6581 ? "6581" : "8580";
        int multispeed = existing.Manifest.Multispeed is 1 or 2 or 4
            ? existing.Manifest.Multispeed
            : (options.Multispeed is 1 or 2 or 4 ? options.Multispeed : 1);
        uint sampleRate = options.SampleRateOverride is { } srOv
            ? Math.Max(8000u, srOv)
            : (existing.Manifest.Engine?.SampleRate is > 0 ? existing.Manifest.Engine.SampleRate : SearchOptionsPresets.Get(options.Effort).SampleRateHint);
        int initialWorkers = Math.Max(1, options.Workers);
        int workers = options.DynamicWorkers
            ? Math.Max(initialWorkers, options.MaxDynamicWorkers)
            : initialWorkers;
        SetTargetWorkerLimit(initialWorkers);
        NativeDsp.chipforge_set_active_workers_hint((nuint)initialWorkers);
        uint dspVersion = NativeDsp.chipforge_dsp_version();
        string oldLossVer = existing.Manifest.Engine?.LossVersion ?? "unknown";
        SidFontCoverageInfo oldCov = existing.Manifest.Coverage ?? SidFontArchive.ComputeCoverage(existing.Bank.Entries);

        var entryMap = new Dictionary<string, SidFontEntry>(StringComparer.Ordinal);
        foreach (var entry in existing.Bank.Entries)
            entryMap[entry.Id] = entry;
        var visuals = existing.Visuals.Select(v => v.Clone()).ToList();

        HashSet<int>? progFilter = options.Programs is not null
            ? [.. options.Programs.Where(p => p is >= 0 and <= 127)]
            : null;
        HashSet<int>? drumFilter = options.Drums is not null
            ? [.. options.Drums.Where(n => n >= SidFontGmCatalog.MinPercNote && n <= SidFontGmCatalog.MaxPercNote)]
            : null;

        HashSet<string>? comboIdFilter = options.ComboIds is not null
            ? new HashSet<string>(options.ComboIds, StringComparer.OrdinalIgnoreCase)
            : null;

        bool includeMelodic = progFilter is not null ? progFilter.Count > 0 : options.IncludeMelodic;
        bool includeCombos = comboIdFilter is not null ? comboIdFilter.Count > 0 : options.IncludeCombos;
        bool includeDrums = drumFilter is not null
            ? drumFilter.Count > 0
            : (options.IncludeDrums || (options.Programs is null && options.Drums is null && options.IncludeMelodic));

        HashSet<string>? regFilter = !ReferenceEquals(options.Registers, SidFontBuildOptions.DefaultRegisters) && options.Registers is { Count: > 0 }
            ? new HashSet<string>(NormalizeList(options.Registers, SidFontRegisterSpecs.Order.Keys, "Registers", SidFontBuildOptions.DefaultRegisters), StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? durFilter = !ReferenceEquals(options.Durations, SidFontBuildOptions.DefaultDurations) && options.Durations is { Count: > 0 }
            ? new HashSet<string>(SidFontDurationSpecs.Parse(string.Join(",", options.Durations)), StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? velFilter = !ReferenceEquals(options.Velocities, SidFontBuildOptions.DefaultVelocities) && options.Velocities is { Count: > 0 }
            ? new HashSet<string>(NormalizeVelocities(options.Velocities), StringComparer.OrdinalIgnoreCase)
            : null;

        var planSlots = new List<SidFontClusterSlot>();
        var reevalWork = new List<ReevalWorkItem>();
        var pendingPerEntry = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var neighborCache = new ConcurrentDictionary<string, List<(string EntryId, float[] Sig, NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)>>(StringComparer.Ordinal);
        var programRegSpecCache = new ConcurrentDictionary<int, (int[] Anchors, Dictionary<string, int[]> Pitches, int[]? KeyRange)>();

        foreach (var entry in existing.Bank.Entries)
        {
            if (entry.GmProgram is int prog)
            {
                if (!includeMelodic || (progFilter is not null && !progFilter.Contains(prog)))
                    continue;

                var (entryAnchors, entryPitches, entryKeyRange) = ResolveEntryRegisterSpec(entry, prog, null, sf2Path, programRegSpecCache);
                foreach (var cell in entry.Cells)
                {
                    if (cell.Tiers.Count == 0)
                        continue;
                    if (!entryPitches.TryGetValue(cell.Register, out int[]? cellPitches) || !SidFontDurationSpecs.Specs.ContainsKey(cell.Duration))
                        continue;
                    if (regFilter is not null && !regFilter.Contains(cell.Register))
                        continue;
                    if (durFilter is not null && !durFilter.Contains(cell.Duration))
                        continue;
                    if (velFilter is not null && !velFilter.Contains(cell.VelocityBand))
                        continue;

                    string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
                    float oldBest = cell.Tiers.Min(t => t.Loss);
                    int slotIdx = planSlots.Count;
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entry.Id, entry.Name, false, entry.Category, cellKey,
                        SidFontClusterState.Queued, oldBest, null, cell.TotalRestarts));
                    reevalWork.Add(new ReevalWorkItem(
                        slotIdx, entry.Id, entry.Name, IsDrum: false, prog, cellKey, cell,
                        Pitches: cellPitches, RegisterAnchors: entryAnchors, KeyRange: entryKeyRange));
                    pendingPerEntry.AddOrUpdate(entry.Id, 1, (_, cur) => cur + 1);
                }
            }
            else if (entry.ComboLayers is { Count: >= 2 } comboLayers)
            {
                if (!includeCombos || (comboIdFilter is not null && !comboIdFilter.Contains(entry.Id)))
                    continue;

                int primaryProg = Math.Clamp(comboLayers[0].Program, 0, 127);
                var (entryAnchors, entryPitches, entryKeyRange) = ResolveEntryRegisterSpec(entry, primaryProg, comboLayers, sf2Path, programRegSpecCache);
                foreach (var cell in entry.Cells)
                {
                    if (cell.Tiers.Count == 0)
                        continue;
                    if (!entryPitches.TryGetValue(cell.Register, out int[]? cellPitches) || !SidFontDurationSpecs.Specs.ContainsKey(cell.Duration))
                        continue;
                    if (regFilter is not null && !regFilter.Contains(cell.Register))
                        continue;
                    if (durFilter is not null && !durFilter.Contains(cell.Duration))
                        continue;
                    if (velFilter is not null && !velFilter.Contains(cell.VelocityBand))
                        continue;

                    string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
                    float oldBest = cell.Tiers.Min(t => t.Loss);
                    int slotIdx = planSlots.Count;
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entry.Id, entry.Name, false, entry.Category, cellKey,
                        SidFontClusterState.Queued, oldBest, null, cell.TotalRestarts));
                    reevalWork.Add(new ReevalWorkItem(
                        slotIdx, entry.Id, entry.Name, IsDrum: false, primaryProg, cellKey, cell, comboLayers,
                        Pitches: cellPitches, RegisterAnchors: entryAnchors, KeyRange: entryKeyRange));
                    pendingPerEntry.AddOrUpdate(entry.Id, 1, (_, cur) => cur + 1);
                }
            }
            else if (entry.GmPercNote is int percNote)
            {
                if (!includeDrums || (drumFilter is not null && !drumFilter.Contains(percNote)))
                    continue;

                foreach (var cell in entry.Cells)
                {
                    if (cell.Tiers.Count == 0)
                        continue;

                    string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
                    float oldBest = cell.Tiers.Min(t => t.Loss);
                    int slotIdx = planSlots.Count;
                    planSlots.Add(new SidFontClusterSlot(
                        slotIdx, entry.Id, entry.Name, true, SidFontCategories.Drums, cellKey,
                        SidFontClusterState.Queued, oldBest, null, cell.TotalRestarts));
                    reevalWork.Add(new ReevalWorkItem(slotIdx, entry.Id, entry.Name, IsDrum: true, percNote, cellKey, cell, DrumKit: entry.GmDrumKit ?? 0));
                    pendingPerEntry.AddOrUpdate(entry.Id, 1, (_, cur) => cur + 1);
                }
            }
        }

        // Longest-Processing-Time-first (LPT) scheduling: run heavy multi-voice/sustained cells first
        // so they execute in parallel instead of stalling at the end of a block.
        reevalWork.Sort((a, b) =>
        {
            static int Cost(ReevalWorkItem w)
            {
                int durW = w.Cell.Duration switch
                {
                    "sustained" => 4,
                    "long" => 2,
                    _ => 1,
                };
                int voicesSum = 0;
                foreach (var t in w.Cell.Tiers)
                    voicesSum += Math.Max(1, t.Voices);
                return durW * voicesSum;
            }
            return Cost(b).CompareTo(Cost(a));
        });

        SidFontEngineInfo updatedEngine = existing.Manifest.Engine is { } exEng
            ? exEng with
            {
                DspVersion = (int)dspVersion,
                LossVersion = CurrentLossVersion,
                SampleRate = sampleRate,
                AaDecimation = true,
            }
            : new SidFontEngineInfo
            {
                DspVersion = (int)dspVersion,
                LossVersion = CurrentLossVersion,
                Effort = options.Effort.ToString().ToLowerInvariant(),
                SampleRate = sampleRate,
                AaDecimation = true,
            };

        string activeProfileKey = existing.ResolveActiveProfile();

        SidFontFile BuildReevalSnapshot()
        {
            var sortedEntries = entryMap.Values
                .OrderBy(e => e.GmProgram ?? (e.GmPercNote.HasValue ? 1000 + e.GmPercNote.Value : 2000))
                .ThenBy(e => e.Id, StringComparer.Ordinal)
                .ToList();

            var activeCov = SidFontArchive.ComputeCoverage(sortedEntries);
            var updatedProfileCovs = existing.Manifest.ProfileCoverages is { } existingCovs
                ? new Dictionary<string, SidFontCoverageInfo>(existingCovs, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SidFontCoverageInfo>(StringComparer.OrdinalIgnoreCase);
            updatedProfileCovs[activeProfileKey] = activeCov;

            var updatedProfileEngines = existing.Manifest.ProfileEngines is { } existingEngines
                ? new Dictionary<string, SidFontEngineInfo>(existingEngines, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, SidFontEngineInfo>(StringComparer.OrdinalIgnoreCase);
            updatedProfileEngines[activeProfileKey] = updatedEngine;

            var manifest = existing.Manifest with
            {
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Multispeed = multispeed,
                PrimaryChip = modelNorm,
                Engine = updatedEngine,
                Coverage = activeCov,
                ProfileCoverages = updatedProfileCovs,
                ProfileEngines = updatedProfileEngines,
            };
            return new SidFontFile
            {
                Manifest = manifest,
                Bank = new SidFontBank { Entries = sortedEntries },
                Visuals = visuals.Select(v => v.Clone()).ToList(),
                ActiveProfile = activeProfileKey,
                ProfileBanks = existing.ProfileBanks,
                IsPartialLoad = existing.IsPartialLoad,
            };
        }

        OnPlanReady?.Invoke(planSlots);
        OnLog?.Invoke($"[sidfont-reeval] Out={outPath} | Chip={modelNorm} {multispeed}x | Rate={sampleRate}Hz | Loss={oldLossVer}->{CurrentLossVersion} | Cells={reevalWork.Count} | Workers={workers}");

        if (reevalWork.Count > 0)
        {
            var first = reevalWork[0];
            if (first.IsDrum)
                _ = RenderDynamicDrumProbe(sf2Path, first.ProgramOrNote, sampleRate, gateSec: 0.14f, drumKit: first.DrumKit);
            else if (first.Pitches is { Length: > 0 }
                     && SidFontDurationSpecs.Specs.TryGetValue(first.Cell.Duration, out var dSpec))
                _ = RenderSf2Probe(sf2Path, [first.ProgramOrNote], first.Pitches[0], dSpec.GateSec, dSpec.GateSec + 0.25f, sampleRate, isPerc: false);
        }

        var tracker = new SidFontProgressTracker(reevalWork.Count, workers);

        var progressFileSync = new Lock();
        void EmitProgress(SidFontProgressSnapshot snap)
        {
            if (!string.IsNullOrWhiteSpace(options.ProgressJsonPath))
            {
                lock (progressFileSync)
                    WriteJsonAtomic(options.ProgressJsonPath, snap);
            }
            OnProgress?.Invoke(snap);
        }

        EmitProgress(tracker.GetSnapshot());

        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task monitorTask = Task.Run(async () =>
        {
            var jsonInterval = TimeSpan.FromSeconds(2);
            var swJson = Stopwatch.StartNew();

            while (!monitorCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(500, monitorCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (swJson.Elapsed >= jsonInterval)
                {
                    EmitProgress(tracker.GetSnapshot());
                    swJson.Restart();
                }
            }
        }, monitorCts.Token);

        var sync = new object();
        using var reevalCheckpointWriter = new AsyncCheckpointWriter(outPath, () =>
        {
            lock (sync)
                return BuildReevalSnapshot();
        });
        int evaluatedCount = 0;
        int stoppedByTimeLimit = 0;
        bool cancelled = false;

        try
        {
            if (reevalWork.Count > 0)
            {
                var reevalQueue = new ConcurrentQueue<ReevalWorkItem>(reevalWork);
                int reevalWorkerCount = Math.Min(workers, reevalWork.Count);
                var reevalTasks = new Task[reevalWorkerCount];
                for (int rw = 0; rw < reevalWorkerCount; rw++)
                {
                    int workerId = rw;
                    reevalTasks[rw] = Task.Run(() =>
                    {
                        while (!ct.IsCancellationRequested && Volatile.Read(ref stoppedByTimeLimit) == 0)
                        {
                            if (reevalQueue.IsEmpty)
                            {
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }
                            if (options.DynamicWorkers)
                                WaitForDynamicWorkerGate(workerId, ct, () => !reevalQueue.IsEmpty);
                            if (ct.IsCancellationRequested || Volatile.Read(ref stoppedByTimeLimit) != 0)
                                return;

                            _pauseGate.Wait(ct);
                            ct.ThrowIfCancellationRequested();

                            if (options.LimitMinutes > 0.0 && swTotal.Elapsed.TotalMinutes >= options.LimitMinutes)
                            {
                                Interlocked.Exchange(ref stoppedByTimeLimit, 1);
                                return;
                            }

                            if (!reevalQueue.TryDequeue(out var item))
                            {
                                lock (_dynamicWorkerLock) Monitor.PulseAll(_dynamicWorkerLock);
                                return;
                            }

                            string label = item.IsDrum
                                ? (item.DrumKit > 0 ? $"PERC_K{item.DrumKit}_{item.ProgramOrNote:D2}" : $"PERC{item.ProgramOrNote:D2}")
                                : item.ComboLayers is { Count: >= 2 }
                                    ? $"{item.EntryId}[{item.Cell.Register}/{item.Cell.Duration}/{item.Cell.VelocityBand}/{item.Cell.Articulation}]"
                                    : $"GM{item.ProgramOrNote:D3}[{item.Cell.Register}/{item.Cell.Duration}/{item.Cell.VelocityBand}/{item.Cell.Articulation}]";
                            try
                            {
                        NativeDsp.chipforge_set_worker_slot(workerId);
                        OnCellStarted?.Invoke(item.SlotIndex, workerId, item.EntryId, item.CellKey);
                        tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);

                        float oldBestLoss = item.Cell.Tiers.Min(t => t.Loss);
                        var updatedTiers = new List<SidFontTier>(item.Cell.Tiers.Count);
                        SidFontVisualRecord? cellRefVisual = null;

                        if (item.IsDrum)
                        {
                            float[] wav = RenderDynamicDrumProbe(sf2Path, item.ProgramOrNote, sampleRate, gateSec: 0.14f, drumKit: item.DrumKit);
                            var sample = new NativeNoteSample { MidiPitch = item.ProgramOrNote, GateSec = 0.14f, VelocityDyn = 1.0f };
                            cellRefVisual = SidFontVisuals.ComputeVisualRecord(wav, (int)sampleRate);
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize, oldBestLoss);

                            int nDrumTiers = item.Cell.Tiers.Count;
                            for (int ti = 0; ti < nDrumTiers; ti++)
                            {
                                var tier = item.Cell.Tiers[ti];
                                if (tier.Layers.Count == 0)
                                {
                                    updatedTiers.Add(tier);
                                    continue;
                                }

                                s_managedSubProgress[workerId] = new SidFontWorkerSubProgress(
                                    tier.Kind,
                                    (byte)Math.Clamp((ti + 1) * 100 / Math.Max(1, nDrumTiers), 0, 100),
                                    ti + 1,
                                    nDrumTiers,
                                    oldBestLoss);
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.DrumOptimize, oldBestLoss);
                                EmitProgress(tracker.GetSnapshot());
                                float evalLoss = EvalDrumTierLossEx(
                                    wav, in sample, tier, sampleRate, is6581, multispeed, enableAaDecimation: 1);
                                if (!float.IsFinite(evalLoss) || evalLoss <= 0f)
                                {
                                    updatedTiers.Add(tier);
                                    continue;
                                }
                                float[] tierMonoWav = RenderTierMonoForLoudness(
                                    tier, item.ProgramOrNote, 0.14f, 1.0f, multispeed, sampleRate, is6581, aaDecimation: true,
                                    totalSecOverride: wav.Length / (float)sampleRate);
                                float gainDb = SidFontVisuals.ComputeGainDb(wav, tierMonoWav);
                                var sidVis = SidFontVisuals.ComputeVisualRecord(tierMonoWav, (int)sampleRate);
                                var metrics = SidFontVisuals.ComputeSpectrogramMetrics(cellRefVisual, sidVis);
                                var qp = SidFontQualityGate.EvaluateProfile(tierMonoWav, wav, sampleRate, 0.14f, tier);
                                var upd = tier with
                                {
                                    Loss = evalLoss,
                                    LoudnessDb = gainDb,
                                    SpecDeltaDb = (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                                    SpecCorr2D = (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                                    QualityProfile = qp,
                                };
                                updatedTiers.Add(SidFontQualityGate.AttachCompatibleCrossEvalStats(upd, item.Cell));
                            }
                        }
                        else
                        {
                            int[] pitches = item.Pitches
                                ?? (item.KeyRange is { Length: 2 } kr && kr[0] >= 0 && kr[1] <= 127 && kr[0] <= kr[1]
                                    ? SidFontRegisterSpecs.ComputeFromKeyrange(kr[0], kr[1]).Pitches[item.Cell.Register]
                                    : SidFontRegisterSpecs.ComputeFromAnchors(item.RegisterAnchors).Pitches[item.Cell.Register]);
                            float gateSec = SidFontDurationSpecs.Specs[item.Cell.Duration].GateSec;
                            float totalSec = gateSec + 0.25f;
                            var (midiVel, velDyn) = ParseVelocityBandOrDefault(item.Cell.VelocityBand);

                            var samples = new NativeNoteSample[pitches.Length];
                            var refs = new float[pitches.Length][];
                            for (int k = 0; k < pitches.Length; k++)
                            {
                                samples[k] = new NativeNoteSample
                                {
                                    MidiPitch = pitches[k],
                                    GateSec = gateSec,
                                    VelocityDyn = velDyn,
                                };
                                refs[k] = item.ComboLayers is { Count: >= 2 } comboLayers
                                    ? RenderSf2ComboProbe(sf2Path, comboLayers, pitches[k], gateSec, totalSec, sampleRate, midiVel)
                                    : RenderSf2Probe(sf2Path, [item.ProgramOrNote], pitches[k], gateSec, totalSec, sampleRate, isPerc: false, midiVel);
                            }

                            int centerIdx = pitches.Length / 2;
                            cellRefVisual = SidFontVisuals.ComputeVisualRecord(refs[centerIdx], (int)sampleRate);
                            tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, oldBestLoss);

                            int nMelTiers = item.Cell.Tiers.Count;
                            for (int ti = 0; ti < nMelTiers; ti++)
                            {
                                var tier = item.Cell.Tiers[ti];
                                if (tier.Layers.Count == 0)
                                {
                                    updatedTiers.Add(tier);
                                    continue;
                                }

                                s_managedSubProgress[workerId] = new SidFontWorkerSubProgress(
                                    tier.Kind,
                                    (byte)Math.Clamp((ti + 1) * 100 / Math.Max(1, nMelTiers), 0, 100),
                                    ti + 1,
                                    nMelTiers,
                                    oldBestLoss);
                                tracker.UpdateWorker(workerId, label, SidFontBuildStage.FilterGrid, oldBestLoss);
                                EmitProgress(tracker.GetSnapshot());
                                int voicesMode = ResolveTierVoicesMode(tier.Kind);
                                float evalLoss = EvalMelodicTierLossEx(
                                    refs, samples, tier, sampleRate, is6581, multispeed, voicesMode,
                                    enableAaDecimation: 1, enableOnsetAlign: 1);
                                if (!float.IsFinite(evalLoss) || evalLoss <= 0f)
                                {
                                    updatedTiers.Add(tier);
                                    continue;
                                }
                                var anchorWavs = new List<float[]>(pitches.Length);
                                for (int ai = 0; ai < pitches.Length; ai++)
                                {
                                    anchorWavs.Add(RenderTierMonoForLoudness(
                                        tier, pitches[ai], gateSec, velDyn, multispeed, sampleRate, is6581, aaDecimation: true));
                                }
                                float[] tierMonoWav = anchorWavs[centerIdx];
                                float gainDb = SidFontVisuals.ComputeGainDb(refs[centerIdx], tierMonoWav);
                                var sidVis = SidFontVisuals.ComputeVisualRecord(tierMonoWav, (int)sampleRate);
                                var metrics = SidFontVisuals.ComputeSpectrogramMetrics(cellRefVisual, sidVis);
                                var qp = SidFontQualityGate.EvaluateProfileForAnchors(anchorWavs, refs, sampleRate, gateSec, tier);
                                var upd = tier with
                                {
                                    Loss = evalLoss,
                                    LoudnessDb = gainDb,
                                    SpecDeltaDb = (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero),
                                    SpecCorr2D = (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero),
                                    QualityProfile = qp,
                                };
                                updatedTiers.Add(SidFontQualityGate.AttachCompatibleCrossEvalStats(upd, item.Cell));
                            }
                        }

                        s_managedSubProgress.TryRemove(workerId, out _);
                        List<SidFontTier> prunedTiers = SidFontArchive.ParetoPruneTiers(updatedTiers);
                        if (prunedTiers.Count == 0)
                            prunedTiers = item.Cell.Tiers.ToList();
                        if (prunedTiers.Count == 0)
                            continue;
                        SidFontTier bestTier = prunedTiers
                            .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                            .ThenBy(t => t.Loss)
                            .First();
                        float newBestLoss = bestTier.Loss;
                        float cellLoudnessDb = bestTier.LoudnessDb ?? item.Cell.LoudnessDb;
                        bool lossWorsened = newBestLoss > oldBestLoss + 0.01f;
                        SidFontCell updatedCell = item.Cell with
                        {
                            LoudnessDb = cellLoudnessDb,
                            TotalRestarts = lossWorsened ? 0 : item.Cell.TotalRestarts,
                            Tiers = prunedTiers,
                        };

                        string entryNameSnap;
                        float entryBestLossSnap = newBestLoss;
                        int entryCellsCountSnap;
                        bool entryDone;
                        SidFontEntry entrySnap;
                        IReadOnlyList<SidFontVisualRecord>? visualsSnap;

                        lock (sync)
                        {
                            if (cellRefVisual is not null && item.Cell.VisualId is int vi && vi >= 0 && vi < visuals.Count)
                                visuals[vi] = cellRefVisual;

                            SidFontEntry entry = entryMap[item.EntryId];
                            var updatedCells = new List<SidFontCell>(entry.Cells.Count);
                            bool replaced = false;
                            foreach (var c in entry.Cells)
                            {
                                if (!replaced && (ReferenceEquals(c, item.Cell)
                                    || (string.Equals(c.Register, item.Cell.Register, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(c.Duration, item.Cell.Duration, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(c.VelocityBand, item.Cell.VelocityBand, StringComparison.OrdinalIgnoreCase)
                                        && string.Equals(c.Articulation, item.Cell.Articulation, StringComparison.OrdinalIgnoreCase))))
                                {
                                    updatedCells.Add(updatedCell);
                                    replaced = true;
                                }
                                else
                                {
                                    updatedCells.Add(c);
                                }
                            }
                            if (!replaced)
                                updatedCells.Add(updatedCell);

                            entry = entry with
                            {
                                Cells = updatedCells,
                                RegisterAnchors = entry.RegisterAnchors ?? item.RegisterAnchors,
                                KeyRange = entry.KeyRange ?? item.KeyRange,
                                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                            };
                            entryMap[item.EntryId] = entry;
                            entrySnap = entry;
                            visualsSnap = visuals.Count > 0 ? visuals.ToArray() : null;
                            evaluatedCount++;
                            entryNameSnap = entry.Name;
                            entryCellsCountSnap = entry.Cells.Count;
                            entryBestLossSnap = entry.Cells
                                .Where(c => c.Tiers.Count > 0)
                                .Select(c => c.Tiers.Min(t => t.Loss))
                                .DefaultIfEmpty(newBestLoss)
                                .Min();
                            entryDone = pendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                        }
                        OnEntryUpdated?.Invoke(outPath, entrySnap, visualsSnap);

                        if (entryDone)
                        {
                            if (!item.IsDrum && !options.NoCrossEval)
                            {
                                SidFontEntry? snapEntry;
                                lock (sync)
                                {
                                    entryMap.TryGetValue(item.EntryId, out snapEntry);
                                }
                                if (snapEntry is not null)
                                {
                                    SidFontEntry? aliasUpdated = FinalizeEntryAliasesCore(
                                        snapEntry, sf2Path, sampleRate, is6581, multispeed,
                                        ensureCompanionLegato: options.Legato,
                                        forceReevalAliases: true,
                                        useExtendedEval: true);
                                    if (aliasUpdated is not null)
                                    {
                                        IReadOnlyList<SidFontVisualRecord>? aliasVisualsSnap;
                                        lock (sync)
                                        {
                                            entryMap[item.EntryId] = aliasUpdated;
                                            aliasVisualsSnap = visuals.Count > 0 ? visuals.ToArray() : null;
                                        }
                                        OnEntryUpdated?.Invoke(outPath, aliasUpdated, aliasVisualsSnap);
                                    }
                                }
                            }

                            lock (sync)
                            {
                                if (entryMap.TryGetValue(item.EntryId, out var finalEntry))
                                {
                                    entryNameSnap = finalEntry.Name;
                                    entryCellsCountSnap = finalEntry.Cells.Count;
                                    if (finalEntry.Cells.Count > 0)
                                    {
                                        entryBestLossSnap = finalEntry.Cells
                                            .Where(c => c.Tiers.Count > 0)
                                            .Select(c => c.Tiers.Min(t => t.Loss))
                                            .DefaultIfEmpty(entryBestLossSnap)
                                            .Min();
                                    }
                                }
                                reevalCheckpointWriter.RequestSave();
                            }
                        }

                        var snap = tracker.MarkCompleted(workerId, label, newBestLoss);
                        EmitProgress(snap);
                        string tierKinds = string.Join(",", prunedTiers.Select(t => t.Kind));
                        string deltaStr = string.Create(CultureInfo.InvariantCulture, $"{newBestLoss - oldBestLoss:+0.0000;-0.0000;0.0000}");
                        OnLog?.Invoke(FormatCompletedLine(snap, $"{label} ({item.EntryName}) [old={oldBestLoss:F4}, d={deltaStr}]", newBestLoss, tierKinds));

                        SidFontClusterState reevalState = newBestLoss < oldBestLoss - 0.01f
                            ? SidFontClusterState.Improved
                            : (newBestLoss > oldBestLoss + 0.01f ? SidFontClusterState.Worsened : SidFontClusterState.Done);
                        OnCellCompleted?.Invoke(
                            item.SlotIndex, workerId, item.EntryId, item.CellKey,
                            reevalState, newBestLoss, null, reevalState == SidFontClusterState.Improved, item.Cell.TotalRestarts);
                        if (entryDone)
                            OnInstrumentCompleted?.Invoke(item.EntryId, entryNameSnap, entryBestLossSnap, entryCellsCountSnap, outPath);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        OnLog?.Invoke($"[sidfont-reeval] Error on {label}: {ex.Message}");
                        OnCellCompleted?.Invoke(
                            item.SlotIndex, workerId, item.EntryId, item.CellKey,
                            SidFontClusterState.Failed, null, ex.Message, false, item.Cell.TotalRestarts);
                        throw;
                    }
                            finally
                            {
                                NativeDsp.chipforge_set_worker_slot(-1);
                            }
                        }
                    }, ct);
                }
                Task.WaitAll(reevalTasks, ct);
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            OnLog?.Invoke("[sidfont-reeval] Re-evaluation cancelled cleanly; latest checkpoint preserved.");
        }
        finally
        {
            monitorCts.Cancel();
            try
            {
                monitorTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
            reevalCheckpointWriter.FlushAndStop();
        }
        EmitProgress(tracker.GetSnapshot());

        SidFontFile finalFile = BuildReevalSnapshot();
        if (!cancelled || evaluatedCount > 0)
            SidFontArchive.Save(outPath, finalFile);

        SidFontCoverageInfo? newCov = finalFile.Manifest.Coverage;
        swTotal.Stop();
        OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
            "[sidfont-reeval] Done in {0:F2}s: cells={1}, entries={2}, median1v={3}->{4}, medianBest={5}->{6} -> {7}",
            swTotal.Elapsed.TotalSeconds,
            evaluatedCount,
            entryMap.Count,
            oldCov.MedianLoss1v?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            newCov?.MedianLoss1v?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            oldCov.MedianLossBest?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            newCov?.MedianLossBest?.ToString("F4", CultureInfo.InvariantCulture) ?? "n/a",
            outPath));

        return new SidFontBuildSummary(
            OutputPath: outPath,
            ComputedCells: evaluatedCount,
            SkippedCells: 0,
            TotalEntries: entryMap.Count,
            VisualCount: visuals.Count,
            ElapsedSec: swTotal.Elapsed.TotalSeconds,
            StoppedByTimeLimit: stoppedByTimeLimit != 0,
            Cancelled: cancelled);
    }

    /// <summary>
    /// Creates a cached target-multispeed loss evaluator for <see cref="SidFontCascadeSync.SyncFromLowerMultispeed"/>
    /// using an SF2 reference bank so imported/rescaled tiers are scored accurately at <paramref name="targetMultispeed"/>.
    /// </summary>
    public static Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?> CreateCascadeReevaluator(
        string sf2Path,
        string chip,
        int targetMultispeed,
        uint sampleRate = 48000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sf2Path);
        if (!File.Exists(sf2Path))
            throw new FileNotFoundException($"SoundFont not found: '{sf2Path}'", sf2Path);

        bool is6581 = string.Equals(chip, "6581", StringComparison.OrdinalIgnoreCase);
        var drumCache = new ConcurrentDictionary<string, Lazy<(float[] Wav, NativeNoteSample Sample)>>(StringComparer.Ordinal);
        var melodicCache = new ConcurrentDictionary<string, Lazy<(float[][] Refs, NativeNoteSample[] Samples)>>(StringComparer.Ordinal);

        var progRegCache = new ConcurrentDictionary<int, (int[] Anchors, Dictionary<string, int[]> Pitches, int[]? KeyRange)>();
        return (entry, cell, tier) =>
        {
            if (tier.Layers.Count == 0)
                return null;

            string cacheKey = $"{entry.Id}|{SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation)}";

            if (entry.GmPercNote is int percNote)
            {
                int drumKit = entry.GmDrumKit ?? 0;
                var cached = drumCache.GetOrAdd(
                    cacheKey,
                    _ => new Lazy<(float[] Wav, NativeNoteSample Sample)>(
                        () =>
                        {
                            float[] wav = RenderDynamicDrumProbe(sf2Path, percNote, sampleRate, gateSec: 0.14f, drumKit: drumKit);
                            var sample = new NativeNoteSample { MidiPitch = percNote, GateSec = 0.14f, VelocityDyn = 1.0f };
                            return (wav, sample);
                        },
                        LazyThreadSafetyMode.ExecutionAndPublication)).Value;

                float loss = EvalDrumTierLossEx(
                    cached.Wav, in cached.Sample, tier, sampleRate, is6581, targetMultispeed, enableAaDecimation: 1);
                if (!float.IsFinite(loss) || loss <= 0f)
                    return null;
                float[] tierMonoWav = RenderTierMonoForLoudness(
                    tier, percNote, 0.14f, 1.0f, targetMultispeed, sampleRate, is6581, aaDecimation: true,
                    totalSecOverride: cached.Wav.Length / (float)sampleRate);
                var qp = SidFontQualityGate.EvaluateProfile(tierMonoWav, cached.Wav, sampleRate, 0.14f, tier);
                return qp is null ? null : new SidFontCascadeEvalResult(loss, null, qp);
            }

            if (entry.GmProgram is int || entry.ComboLayers is { Count: >= 2 })
            {
                int fallbackProg = entry.GmProgram ?? Math.Clamp(entry.ComboLayers![0].Program, 0, 127);
                var (_, entryPitches, _) = ResolveEntryRegisterSpec(entry, fallbackProg, entry.ComboLayers, sf2Path, progRegCache);
                if (!entryPitches.TryGetValue(cell.Register, out int[]? pitches)
                    || !SidFontDurationSpecs.Specs.TryGetValue(cell.Duration, out var durSpec))
                    return null;

                var cached = melodicCache.GetOrAdd(
                    cacheKey,
                    _ => new Lazy<(float[][] Refs, NativeNoteSample[] Samples)>(
                        () =>
                        {
                            float gateSec = durSpec.GateSec;
                            float totalSec = gateSec + 0.25f;
                            var (midiVel, velDyn) = ParseVelocityBandOrDefault(cell.VelocityBand);

                            var samples = new NativeNoteSample[pitches.Length];
                            var refs = new float[pitches.Length][];
                            for (int k = 0; k < pitches.Length; k++)
                            {
                                samples[k] = new NativeNoteSample
                                {
                                    MidiPitch = pitches[k],
                                    GateSec = gateSec,
                                    VelocityDyn = velDyn,
                                };
                                refs[k] = entry.ComboLayers is { Count: >= 2 } comboLayers
                                    ? RenderSf2ComboProbe(sf2Path, comboLayers, pitches[k], gateSec, totalSec, sampleRate, midiVel)
                                    : RenderSf2Probe(sf2Path, [entry.GmProgram!.Value], pitches[k], gateSec, totalSec, sampleRate, isPerc: false, midiVel);
                            }
                            return (refs, samples);
                        },
                        LazyThreadSafetyMode.ExecutionAndPublication)).Value;

                int voicesMode = ResolveTierVoicesMode(tier.Kind);
                float loss = EvalMelodicTierLossEx(
                    cached.Refs, cached.Samples, tier, sampleRate, is6581, targetMultispeed, voicesMode,
                    enableAaDecimation: 1, enableOnsetAlign: 1);
                if (!float.IsFinite(loss) || loss <= 0f)
                    return null;
                var anchorWavs = new List<float[]>(cached.Refs.Length);
                for (int k = 0; k < cached.Refs.Length; k++)
                {
                    var s = cached.Samples[k];
                    anchorWavs.Add(RenderTierMonoForLoudness(
                        tier, s.MidiPitch, s.GateSec, s.VelocityDyn, targetMultispeed, sampleRate, is6581, aaDecimation: true));
                }
                var qp = SidFontQualityGate.EvaluateProfileForAnchors(
                    anchorWavs, cached.Refs, sampleRate, durSpec.GateSec, tier);
                return qp is null ? null : new SidFontCascadeEvalResult(loss, null, qp);
            }

            return null;
        };
    }
}
