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
    public static int VelocityBandToMidi(string velBand) => velBand.Trim().ToLowerInvariant() switch
    {
        "soft" => 48,
        "mid" => 96,
        "hard" => 127,
        _ => throw new ArgumentException($"Invalid velocity band '{velBand}'. Expected soft|mid|hard.", nameof(velBand)),
    };

    public static float VelocityBandToDyn(string velBand) => velBand.Trim().ToLowerInvariant() switch
    {
        "soft" => 0.40f,
        "mid" => 0.80f,
        "hard" => 1.00f,
        _ => throw new ArgumentException($"Invalid velocity band '{velBand}'. Expected soft|mid|hard.", nameof(velBand)),
    };

    /// <summary>
    /// Compares two normalized SF2 reference waveforms (<c>vel</c> vs <c>mid</c>) across 24 ERB bands (in dB)
    /// and 64-point RMS envelope correlation to detect loudness-independent velocity invariance
    /// (e.g. single-layer organs/harpsichords).
    /// </summary>
    public static bool AreVelocityTimbresEquivalent(
        ReadOnlySpan<float> probeVelWav,
        ReadOnlySpan<float> probeMidWav,
        int sampleRate,
        out float meanErbDbDiff,
        out float envCorrelation)
    {
        meanErbDbDiff = float.PositiveInfinity;
        envCorrelation = 0f;

        if (probeVelWav.IsEmpty || probeMidWav.IsEmpty || sampleRate <= 0)
            return false;

        SidFontVisualRecord visVel = SidFontVisuals.ComputeVisualRecord(probeVelWav, sampleRate);
        SidFontVisualRecord visMid = SidFontVisuals.ComputeVisualRecord(probeMidWav, sampleRate);

        float[] erbVel = SidFontVisuals.Compute24BandErbAverage(visVel);
        float[] erbMid = SidFontVisuals.Compute24BandErbAverage(visMid);

        double sumDbDiff = 0.0;
        for (int b = 0; b < 24; b++)
            sumDbDiff += Math.Abs(erbVel[b] - erbMid[b]) * 60.0;
        meanErbDbDiff = (float)(sumDbDiff / 24.0);

        envCorrelation = ComputeRmsCorrelation(visVel.RefRmsCurve, visMid.RefRmsCurve);
        return meanErbDbDiff < 1.0f && envCorrelation >= 0.96f;
    }

    /// <summary>
    /// Selects a warm-start 1-voice <c>(genome, filter)</c> seed from already completed cells for the same
    /// <c>(entry, register)</c>. Priority:
    /// 1) own existing cell <c>(reg, dur, vel, "retrigger")</c> (in <c>--improve</c> mode),
    /// 2) mid-velocity cell for the same duration <c>(reg, dur, "mid", "retrigger")</c>,
    /// 3) canonical base cell <c>(reg, "long", "mid", "retrigger")</c>,
    /// 4) <c>null</c> if no matching completed cell has a valid tier.
    /// </summary>
    public static (NativeSidGenome Genome, NativeFilterSpec Filter)? SelectCrossCellSeed(
        IReadOnlyList<SidFontCell> existingCells,
        string reg,
        string dur,
        string vel)
        => SelectCrossCellSeedWithLoss(existingCells, reg, dur, vel) is { } res
            ? (res.Genome, res.Filter)
            : null;

    private static (NativeSidGenome Genome, NativeFilterSpec Filter, float Loss)? SelectCrossCellSeedWithLoss(
        IReadOnlyList<SidFontCell> existingCells,
        string reg,
        string dur,
        string vel)
    {
        if (existingCells is null || existingCells.Count == 0)
            return null;

        SidFontCell? FindCell(string targetDur, string targetVel) =>
            existingCells.FirstOrDefault(c =>
                string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Duration, targetDur, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.VelocityBand, targetVel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Articulation, "retrigger", StringComparison.OrdinalIgnoreCase)
                && c.Tiers.Count > 0);

        SidFontCell? chosen = FindCell(dur, vel);
        if (chosen is null && !string.Equals(vel, "mid", StringComparison.OrdinalIgnoreCase))
            chosen = FindCell(dur, "mid");
        if (chosen is null
            && (!string.Equals(dur, "long", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(vel, "mid", StringComparison.OrdinalIgnoreCase)))
        {
            chosen = FindCell("long", "mid");
        }

        if (chosen is null)
            return null;

        SidFontTier? best1v = chosen.Tiers
            .Where(t => t.Voices == 1 && t.Layers.Count > 0)
            .OrderBy(t => t.Loss)
            .FirstOrDefault()
            ?? chosen.Tiers
                .Where(t => t.Layers.Count > 0)
                .OrderBy(t => t.Loss)
                .FirstOrDefault();

        if (best1v is null)
            return null;

        SidFontLayer layer = best1v.Layers[0];
        return (layer.ResolveGenome(), layer.ResolveFilter(), best1v.Loss);
    }

    private static float ComputeRmsCorrelation(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n == 0)
            return 0f;

        double sumA = 0.0, sumB = 0.0;
        for (int i = 0; i < n; i++)
        {
            sumA += a[i];
            sumB += b[i];
        }
        double meanA = sumA / n;
        double meanB = sumB / n;

        double cov = 0.0, varA = 0.0, varB = 0.0;
        for (int i = 0; i < n; i++)
        {
            double da = a[i] - meanA;
            double db = b[i] - meanB;
            cov += da * db;
            varA += da * da;
            varB += db * db;
        }

        if (varA <= 1e-6 && varB <= 1e-6)
            return Math.Abs(meanA - meanB) <= 5.0 ? 1.0f : 0f;
        if (varA <= 1e-6 || varB <= 1e-6)
            return 0f;

        return (float)Math.Clamp(cov / Math.Sqrt(varA * varB), -1.0, 1.0);
    }

    /// <summary>
    /// Resolves an alias target key (following up to <paramref name="maxHops"/> chained aliases
    /// with cycle detection) to its concrete <see cref="SidFontCell"/> in <paramref name="entry"/>.
    /// </summary>
    public static SidFontCell? ResolveAliasTargetCell(SidFontEntry entry, string targetKey, int maxHops = 4)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(targetKey) || entry.Cells.Count == 0)
            return null;

        static SidFontCell? FindCell(IReadOnlyList<SidFontCell> cells, string reg, string dur, string vel, string art)
        {
            for (int i = 0; i < cells.Count; i++)
            {
                SidFontCell c = cells[i];
                if (c.Tiers.Count > 0
                    && string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Articulation, art, StringComparison.OrdinalIgnoreCase))
                {
                    return c;
                }
            }
            return null;
        }

        string currentKey = targetKey;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int hop = 0; hop <= Math.Max(0, maxHops); hop++)
        {
            if (!SidFontCellKey.TryParse(currentKey, out string tReg, out string tDur, out string tVel, out string tArt))
                return null;

            SidFontCell? cell = FindCell(entry.Cells, tReg, tDur, tVel, tArt);
            if (cell is not null)
                return cell;

            if (hop == maxHops || entry.Aliases is null || entry.Aliases.Count == 0)
                return null;

            string normKey = SidFontCellKey.Format(tReg, tDur, tVel, tArt);
            if (!visited.Add(normKey))
                return null;

            SidFontCellAlias? nextAlias = null;
            if (!entry.Aliases.TryGetValue(normKey, out nextAlias))
            {
                foreach (var kv in entry.Aliases)
                {
                    if (string.Equals(kv.Key, normKey, StringComparison.OrdinalIgnoreCase))
                    {
                        nextAlias = kv.Value;
                        break;
                    }
                }
            }

            if (nextAlias is null || nextAlias.IsSilentProbe || string.IsNullOrWhiteSpace(nextAlias.Target))
                return null;

            currentKey = nextAlias.Target;
        }

        return null;
    }

    /// <summary>
    /// Ensures every <c>percussive_decay</c> alias on <c>(reg, "sustained", vel, "retrigger")</c>
    /// has a companion <c>(reg, "sustained", vel, "legato") -&gt; (reg, "long", vel, "legato")</c> alias
    /// when legato builds are enabled (unless a real cell already exists for that key).
    /// </summary>
    public static SidFontEntry EnsureCompanionPercussiveLegatoAliases(SidFontEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Aliases is not { Count: > 0 })
            return entry;

        Dictionary<string, SidFontCellAlias>? aliasMap = null;
        foreach (var (key, alias) in entry.Aliases)
        {
            if (!string.Equals(alias.Reason, "percussive_decay", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!SidFontCellKey.TryParse(key, out string reg, out string dur, out string vel, out string art))
                continue;
            if (!string.Equals(dur, "sustained", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(art, "retrigger", StringComparison.OrdinalIgnoreCase))
                continue;

            bool realCellExists = entry.Cells.Any(c =>
                c.Tiers.Count > 0
                && string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Duration, "sustained", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Articulation, "legato", StringComparison.OrdinalIgnoreCase));
            if (realCellExists)
                continue;

            string sustLegatoKey = SidFontCellKey.Format(reg, "sustained", vel, "legato");
            var currentAliases = aliasMap ?? entry.Aliases;
            if (currentAliases.ContainsKey(sustLegatoKey)
                || currentAliases.Keys.Any(k => string.Equals(k, sustLegatoKey, StringComparison.OrdinalIgnoreCase)))
                continue;

            aliasMap ??= new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase);
            aliasMap[sustLegatoKey] = new SidFontCellAlias
            {
                Target = SidFontCellKey.Format(reg, "long", vel, "legato"),
                Reason = "percussive_decay",
            };
        }

        if (aliasMap is null)
            return entry;

        return entry with { Aliases = aliasMap };
    }

    internal static bool IsSkipAliasReason(string? reason) =>
        string.Equals(reason, "percussive_decay", StringComparison.OrdinalIgnoreCase)
        || string.Equals(reason, "velocity_invariant", StringComparison.OrdinalIgnoreCase)
        || string.Equals(reason, "cross_cell_invariant", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Removes stale zombie cells when a cell key already has a silent probe or skip/invariant alias
    /// (<c>percussive_decay</c>, <c>velocity_invariant</c>, <c>cross_cell_invariant</c>) whose target
    /// resolves to an existing non-pruned cell (including chained aliases).
    /// </summary>
    internal static SidFontEntry PruneAliasZombieCells(SidFontEntry entry, out bool changed)
    {
        changed = false;
        if (entry.Cells.Count == 0 || entry.Aliases is not { Count: > 0 })
            return entry;

        var workingCells = new List<SidFontCell>(entry.Cells);
        bool passChanged;
        do
        {
            passChanged = false;
            for (int i = workingCells.Count - 1; i >= 0; i--)
            {
                var c = workingCells[i];
                string ck = SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation);
                if (!entry.Aliases.TryGetValue(ck, out var alias))
                {
                    foreach (var kv in entry.Aliases)
                    {
                        if (string.Equals(kv.Key, ck, StringComparison.OrdinalIgnoreCase))
                        {
                            alias = kv.Value;
                            break;
                        }
                    }
                }
                if (alias is null)
                    continue;
                if (!alias.IsSilentProbe && !IsSkipAliasReason(alias.Reason))
                    continue;

                if (alias.IsSilentProbe)
                {
                    workingCells.RemoveAt(i);
                    passChanged = true;
                    changed = true;
                    continue;
                }

                // Resolve against the remaining cells (excluding this candidate zombie cell itself)
                // so chained aliases (e.g. sustained/soft -> long/soft -> long/mid) resolve reliably.
                var cellsWithoutCurrent = new List<SidFontCell>(workingCells.Count - 1);
                for (int j = 0; j < workingCells.Count; j++)
                {
                    if (j != i)
                        cellsWithoutCurrent.Add(workingCells[j]);
                }
                var probeEntry = entry with { Cells = cellsWithoutCurrent };
                if (ResolveAliasTargetCell(probeEntry, alias.Target, maxHops: 6) is not null)
                {
                    workingCells.RemoveAt(i);
                    passChanged = true;
                    changed = true;
                }
            }
        }
        while (passChanged && workingCells.Count > 0);

        return changed ? entry with { Cells = workingCells } : entry;
    }

    internal static SidFontEntry ApplyAliasAndPruneZombieCell(
        SidFontEntry entry,
        string aliasKey,
        SidFontCellAlias alias,
        bool pruneExistingCell,
        int[]? registerAnchors,
        int[]? keyRange,
        string updatedUtc)
    {
        var aliasMap = entry.Aliases is not null
            ? new Dictionary<string, SidFontCellAlias>(entry.Aliases, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);
        aliasMap[aliasKey] = alias;

        IReadOnlyList<SidFontCell> cells = entry.Cells;
        if (pruneExistingCell
            && entry.Cells.Count > 0
            && SidFontCellKey.TryParse(aliasKey, out string reg, out string dur, out string vel, out string art))
        {
            var filtered = entry.Cells
                .Where(c => !(string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Articulation, art, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (filtered.Count != entry.Cells.Count)
                cells = filtered;
        }

        return entry with
        {
            Cells = cells,
            Aliases = aliasMap,
            RegisterAnchors = entry.RegisterAnchors ?? registerAnchors,
            KeyRange = entry.KeyRange ?? keyRange,
            UpdatedUtc = updatedUtc,
        };
    }

    private static float[] ComputeFastSpectrumSig(float[] wav)
    {
        const int nBands = 12;
        var sig = new float[nBands];
        if (wav.Length < 64)
            return sig;
        int start = wav.Length / 4;
        int len = Math.Min(1024, wav.Length - start);
        if (len < 64)
        {
            start = 0;
            len = wav.Length;
        }
        // Simple octave-spaced Goertzel energy signature (no FFT dependency)
        for (int b = 0; b < nBands; b++)
        {
            double fNorm = 0.002 * Math.Pow(1.65, b);
            if (fNorm >= 0.45) break;
            double omega = 2.0 * Math.PI * fNorm;
            double coeff = 2.0 * Math.Cos(omega);
            double s0 = 0.0, s1 = 0.0, s2 = 0.0;
            for (int i = 0; i < len; i++)
            {
                s0 = wav[start + i] + coeff * s1 - s2;
                s2 = s1;
                s1 = s0;
            }
            double pwr = Math.Max(0.0, s1 * s1 + s2 * s2 - coeff * s1 * s2);
            sig[b] = (float)Math.Log(1.0 + Math.Sqrt(pwr));
        }
        return sig;
    }

    private static float CosineSim(float[] a, float[] b)
    {
        double dot = 0.0, na = 0.0, nb = 0.0;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        double denom = Math.Sqrt(na * nb);
        return denom > 1e-9 ? (float)(dot / denom) : 0f;
    }

    private static bool EvaluateAndCheckSkipAliasTarget(
        SidFontCell? targetCell,
        Func<float[]> getTargetProbe,
        in NativeNoteSample targetSample,
        uint sampleRate,
        bool is6581,
        int multispeed,
        out float? evalLoss,
        out float? deltaLoss,
        out float targetBestLoss)
    {
        evalLoss = null;
        deltaLoss = null;
        targetBestLoss = float.PositiveInfinity;
        if (targetCell is null)
            return true;

        SidFontTier? targetTier = targetCell.Tiers
            .Where(t => t.Voices == 1 && t.Layers.Count > 0 && float.IsFinite(t.Loss) && t.Loss > 0f)
            .OrderBy(t => t.Loss)
            .FirstOrDefault()
            ?? targetCell.Tiers
                .Where(t => t.Layers.Count > 0 && float.IsFinite(t.Loss) && t.Loss > 0f)
                .OrderBy(t => t.Loss)
                .FirstOrDefault()
            ?? targetCell.Tiers.Where(t => t.Layers.Count > 0).OrderBy(t => t.Loss).FirstOrDefault();

        if (targetTier is null)
            return true;

        float[] targetProbe = getTargetProbe();
        float rawEval;
        if (targetTier.Layers.Count > 1 || targetTier.Chips.Count > 1 || targetTier.Voices > 1)
        {
            rawEval = EvalMelodicTierLossEx(
                [targetProbe], [targetSample], targetTier,
                sampleRate, is6581, multispeed, ResolveTierVoicesMode(targetTier.Kind),
                enableAaDecimation: 1, enableOnsetAlign: 1);
        }
        else
        {
            NativeSidGenome targetG = targetTier.Layers[0].ResolveGenome();
            NativeFilterSpec targetF = targetTier.Layers[0].ResolveFilter();
            rawEval = EvalGenomeLoss(
                [targetProbe], [targetSample], in targetG, in targetF,
                sampleRate, is6581, multispeed, Math.Max(1, targetTier.Voices));
        }

        targetBestLoss = targetCell.Tiers
            .Where(t => float.IsFinite(t.Loss) && t.Loss > 0f)
            .Select(t => t.Loss)
            .DefaultIfEmpty(float.PositiveInfinity)
            .Min();
        if (!float.IsFinite(rawEval) || rawEval <= 0f || !float.IsFinite(targetBestLoss) || targetBestLoss <= 0f)
            return false;

        evalLoss = rawEval;
        deltaLoss = rawEval - targetBestLoss;
        return IsAliasEvalAcceptable(rawEval, targetBestLoss);
    }

    private bool TryHandleSustainedAlias(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        string label,
        byte midiVel,
        float velDyn,
        int[] progsArr,
        bool forceNative)
    {
        if (!forceNative && string.Equals(item.Dur, "sustained", StringComparison.OrdinalIgnoreCase))
        {
            int sustainedProbePitch = item.Pitches[item.Pitches.Length / 2];
            float[] probe1s = RenderMelodicItemProbe(ctx, item, progsArr, sustainedProbePitch, 1.00f, 1.25f, midiVel);
            float sustainRatio = SidFontDurationSpecs.ComputeSustainRatio(probe1s, (int)ctx.SampleRate);
            if (sustainRatio < SidFontDurationSpecs.SustainedMinRatio)
            {
                string sustKey = item.CellKey;
                string longKey = SidFontCellKey.Format(item.Reg, "long", item.Vel, "retrigger");

                SidFontCell? longCell = null;
                int prevAliasRestarts = 0;
                lock (ctx.Sync)
                {
                    if (ctx.EntryMap.TryGetValue(item.EntryId, out var curEntry))
                    {
                        longCell = ResolveAliasTargetCell(curEntry, longKey, maxHops: 6);
                        if (curEntry.Aliases is not null && curEntry.Aliases.TryGetValue(sustKey, out var curAlias))
                            prevAliasRestarts = curAlias.TotalRestarts;
                    }
                }

                if (!EvaluateAndCheckSkipAliasTarget(
                    longCell,
                    () => RenderMelodicItemProbe(ctx, item, progsArr, sustainedProbePitch, item.GateSec, item.GateSec + 0.25f, midiVel),
                    new NativeNoteSample { MidiPitch = sustainedProbePitch, GateSec = item.GateSec, VelocityDyn = velDyn },
                    ctx.SampleRate,
                    ctx.Is6581,
                    ctx.Multispeed,
                    out float? sustEvalLoss,
                    out float? sustDeltaLoss,
                    out float longBestLoss))
                {
                    OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
                        "  [skip-sustained] {0} ({1}) rejected alias -> {2} (eval={3} > limit for target={4:F4}); optimizing natively",
                        label, item.EntryName, longKey,
                        sustEvalLoss.HasValue ? sustEvalLoss.Value.ToString("F4", CultureInfo.InvariantCulture) : "n/a",
                        longBestLoss));
                    return false;
                }

                var decayAlias = new SidFontCellAlias
                {
                    Target = longKey,
                    Reason = "percussive_decay",
                    EvalLoss = sustEvalLoss,
                    DeltaLoss = sustDeltaLoss,
                    TotalRestarts = prevAliasRestarts,
                };

                string sustEntryNameSnap;
                float sustEntryBestLossSnap = float.PositiveInfinity;
                int sustEntryCellsCountSnap;
                bool sustEntryDone = false;

                lock (ctx.Sync)
                {
                    string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    if (!ctx.EntryMap.TryGetValue(item.EntryId, out var existingEntry))
                    {
                        existingEntry = CreateNewMelodicEntry(
                            item,
                            [],
                            new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                            {
                                [sustKey] = decayAlias,
                            },
                            null,
                            entryUpdatedUtc) with
                        {
                            RegisterAnchors = item.RegisterAnchors,
                            KeyRange = item.KeyRange,
                        };
                    }
                    else
                    {
                        bool canPruneZombie = ResolveAliasTargetCell(existingEntry, longKey, maxHops: 6) is not null;
                        existingEntry = ApplyAliasAndPruneZombieCell(
                            existingEntry, sustKey, decayAlias,
                            pruneExistingCell: canPruneZombie,
                            item.RegisterAnchors, item.KeyRange, entryUpdatedUtc);
                    }

                    if (ctx.Options.Legato)
                        existingEntry = EnsureCompanionPercussiveLegatoAliases(existingEntry);

                    ctx.EntryMap[item.EntryId] = existingEntry;
                    ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
                    sustEntryNameSnap = existingEntry.Name;
                    sustEntryCellsCountSnap = existingEntry.Cells.Count;
                    if (existingEntry.Cells.Count > 0)
                        sustEntryBestLossSnap = existingEntry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(float.PositiveInfinity).Min();

                    Interlocked.Increment(ref ctx.Skipped);
                    sustEntryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                    if (!sustEntryDone)
                        ctx.CheckpointWriter.RequestSave();
                }

                FinalizeAndSaveEntryIfDone(ctx, 
                    item.EntryId,
                    ref sustEntryNameSnap,
                    ref sustEntryBestLossSnap,
                    ref sustEntryCellsCountSnap,
                    sustEntryDone);

                string lossDesc = sustEvalLoss.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $" eval={sustEvalLoss.Value:F4} d={sustDeltaLoss!.Value:+0.0000;-0.0000;0.0000}")
                    : "";
                OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
                    "  [skip-sustained] {0} ({1}) sustain_ratio={2:F3} < {3:F2} -> alias {4}{5}",
                    label, item.EntryName, sustainRatio, SidFontDurationSpecs.SustainedMinRatio, longKey, lossDesc));

                ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                ctx.Tracker.MarkSkipped(1);
                ctx.EmitProgress(ctx.Tracker.GetSnapshot());
                OnCellCompleted?.Invoke(
                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                    SidFontClusterState.Aliased, sustEvalLoss, "percussive_decay", false, prevAliasRestarts);
                OnMutation?.Invoke(new SidFontMutationEvent(
                    DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
                    SidFontMutationKind.CrossEvalAlias, longKey,
                    item.ExistingAlias?.EvalLoss, sustEvalLoss,
                    $"Sustained-Alias → {longKey} (sustain={sustainRatio:F2})", [], workerId));
                if (sustEntryDone)
                    OnInstrumentCompleted?.Invoke(item.EntryId, sustEntryNameSnap, float.IsFinite(sustEntryBestLossSnap) ? sustEntryBestLossSnap : 0f, sustEntryCellsCountSnap, ctx.OutPath);
                return true;
            }
        }
        return false;
    }

    private bool TryHandleVelocityInvariantAlias(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        string label,
        byte midiVel,
        float velDyn,
        int[] progsArr,
        float totalSec,
        int centerPitch,
        bool forceNative,
        out float[]? precomputedCenterRef)
    {
        precomputedCenterRef = null;
        if (!forceNative && !string.Equals(item.Vel, "mid", StringComparison.OrdinalIgnoreCase))
        {
            float[] probeVel = RenderMelodicItemProbe(ctx, item, progsArr, centerPitch, item.GateSec, totalSec, midiVel);
            float[] probeMid = RenderMelodicItemProbe(ctx, item, progsArr, centerPitch, item.GateSec, totalSec, 96);
            precomputedCenterRef = probeVel;

            if (AreVelocityTimbresEquivalent(probeVel, probeMid, (int)ctx.SampleRate, out float meanErbDbDiff, out float envCorr))
            {
                string velKey = item.CellKey;
                string midKey = SidFontCellKey.Format(item.Reg, item.Dur, "mid", "retrigger");

                SidFontCell? midCell = null;
                int prevVelAliasRestarts = 0;
                lock (ctx.Sync)
                {
                    if (ctx.EntryMap.TryGetValue(item.EntryId, out var curEntry))
                    {
                        midCell = ResolveAliasTargetCell(curEntry, midKey, maxHops: 6);
                        if (curEntry.Aliases is not null && curEntry.Aliases.TryGetValue(velKey, out var curAlias))
                            prevVelAliasRestarts = curAlias.TotalRestarts;
                    }
                }

                if (!EvaluateAndCheckSkipAliasTarget(
                    midCell,
                    () => probeVel,
                    new NativeNoteSample { MidiPitch = centerPitch, GateSec = item.GateSec, VelocityDyn = velDyn },
                    ctx.SampleRate,
                    ctx.Is6581,
                    ctx.Multispeed,
                    out float? velEvalLoss,
                    out float? velDeltaLoss,
                    out float midBestLoss))
                {
                    OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
                        "  [skip-vel] {0} ({1}) rejected alias -> {2} (eval={3} > limit for target={4:F4}); optimizing natively",
                        label, item.EntryName, midKey,
                        velEvalLoss.HasValue ? velEvalLoss.Value.ToString("F4", CultureInfo.InvariantCulture) : "n/a",
                        midBestLoss));
                    return false;
                }

                var velAlias = new SidFontCellAlias
                {
                    Target = midKey,
                    Reason = "velocity_invariant",
                    EvalLoss = velEvalLoss,
                    DeltaLoss = velDeltaLoss,
                    TotalRestarts = prevVelAliasRestarts,
                };

                string velEntryNameSnap;
                float velEntryBestLossSnap = float.PositiveInfinity;
                int velEntryCellsCountSnap;
                bool velEntryDone = false;

                lock (ctx.Sync)
                {
                    string entryUpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                    if (!ctx.EntryMap.TryGetValue(item.EntryId, out var existingEntry))
                    {
                        existingEntry = CreateNewMelodicEntry(
                            item,
                            [],
                            new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                            {
                                [velKey] = velAlias,
                            },
                            null,
                            entryUpdatedUtc) with
                        {
                            RegisterAnchors = item.RegisterAnchors,
                            KeyRange = item.KeyRange,
                        };
                    }
                    else
                    {
                        bool canPruneZombie = ResolveAliasTargetCell(existingEntry, midKey, maxHops: 6) is not null;
                        existingEntry = ApplyAliasAndPruneZombieCell(
                            existingEntry, velKey, velAlias,
                            pruneExistingCell: canPruneZombie,
                            item.RegisterAnchors, item.KeyRange, entryUpdatedUtc);
                    }

                    ctx.EntryMap[item.EntryId] = existingEntry;
                    ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
                    velEntryNameSnap = existingEntry.Name;
                    velEntryCellsCountSnap = existingEntry.Cells.Count;
                    if (existingEntry.Cells.Count > 0)
                        velEntryBestLossSnap = existingEntry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(float.PositiveInfinity).Min();

                    Interlocked.Increment(ref ctx.Skipped);
                    velEntryDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                    if (!velEntryDone)
                        ctx.CheckpointWriter.RequestSave();
                }

                FinalizeAndSaveEntryIfDone(ctx, 
                    item.EntryId,
                    ref velEntryNameSnap,
                    ref velEntryBestLossSnap,
                    ref velEntryCellsCountSnap,
                    velEntryDone);

                string velLossDesc = velEvalLoss.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $" eval={velEvalLoss.Value:F4} d={velDeltaLoss!.Value:+0.0000;-0.0000;0.0000}")
                    : "";
                OnLog?.Invoke(string.Format(CultureInfo.InvariantCulture,
                    "  [skip-vel] {0} ({1}) dERB={2:F2}dB corr={3:F3} -> alias {4}{5}",
                    label, item.EntryName, meanErbDbDiff, envCorr, midKey, velLossDesc));

                ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                ctx.Tracker.MarkSkipped(1);
                ctx.EmitProgress(ctx.Tracker.GetSnapshot());
                OnCellCompleted?.Invoke(
                    item.SlotIndex, workerId, item.EntryId, item.CellKey,
                    SidFontClusterState.Aliased, velEvalLoss, "velocity_invariant", false, prevVelAliasRestarts);
                OnMutation?.Invoke(new SidFontMutationEvent(
                    DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
                    SidFontMutationKind.CrossEvalAlias, midKey,
                    item.ExistingAlias?.EvalLoss, velEvalLoss,
                    $"Velocity-Alias → {midKey} (ΔERB={meanErbDbDiff:F1} dB, corr={envCorr:F3})", [], workerId));
                if (velEntryDone)
                    OnInstrumentCompleted?.Invoke(item.EntryId, velEntryNameSnap, float.IsFinite(velEntryBestLossSnap) ? velEntryBestLossSnap : 0f, velEntryCellsCountSnap, ctx.OutPath);
                return true;
            }
        }
        return false;
    }

    private static bool IsSustainingDuration(string? dur) =>
        string.Equals(dur, "long", StringComparison.OrdinalIgnoreCase)
        || string.Equals(dur, "sustained", StringComparison.OrdinalIgnoreCase);

    private static bool IsTierZeroSustain(SidFontTier tier) =>
        tier.Layers.Count > 0 && tier.Layers.All(l =>
        {
            var g = l.ResolveGenome();
            return ((FilterMaskAndCoherencePrimitives.ResolveEffectiveAdsr(in g).Sr >> 4) & 0x0F) == 0;
        });

    private static string NormalizeExactLossCellKey(string cellKey) =>
        SidFontCellKey.TryParse(cellKey, out string reg, out string dur, out string vel, out string art)
            ? SidFontCellKey.Format(reg, dur, vel, art)
            : cellKey;

    private static float EvalTierLossCached(
        string entryId,
        string targetCellKey,
        SidFontTier tier,
        float[][] refs,
        NativeNoteSample[] samples,
        uint sampleRate,
        bool is6581,
        int multispeed,
        System.Collections.Concurrent.ConcurrentDictionary<(string EntryId, ulong TierHash, string TargetKey), float>? exactLossCache)
    {
        if (exactLossCache is not null)
        {
            var cacheKey = (entryId, ComputeTierFingerprint(tier), NormalizeExactLossCellKey(targetCellKey));
            if (exactLossCache.TryGetValue(cacheKey, out float cached))
                return cached;

            float computed = EvalMelodicTierLossEx(
                refs, samples, tier,
                sampleRate, is6581, multispeed, ResolveTierVoicesMode(tier.Kind),
                enableAaDecimation: 1, enableOnsetAlign: 1);
            exactLossCache[cacheKey] = computed;
            return computed;
        }

        return EvalMelodicTierLossEx(
            refs, samples, tier,
            sampleRate, is6581, multispeed, ResolveTierVoicesMode(tier.Kind),
            enableAaDecimation: 1, enableOnsetAlign: 1);
    }

    private bool TryHandleCrossCellAnchorAlias(
        BuildRunContext ctx,
        MelodicWorkItem item,
        int workerId,
        string label,
        float[][] refs,
        NativeNoteSample[] samples,
        bool forceNative,
        bool onlyMv)
    {
        // Cross-cell anchor alias forwarding (Register/Duration/Velocity invariance):
        // if an already-solved anchor cell of the same instrument approximates this cell
        // within tight tolerance (delta <= 0.04 and loss <= 0.35), alias directly for
        // timbre consistency across registers/durations and zero optimization cost.
        if (!forceNative && !onlyMv && !ctx.Improve && item.ExistingCell is null)
        {
            SidFontCell? anchorCell = null;
            SidFontTier? anchorTier = null;
            bool targetSustains = SidFontCellKey.TryParse(item.CellKey, out _, out string targetDur, out _, out _)
                && IsSustainingDuration(targetDur);
            lock (ctx.Sync)
            {
                if (ctx.EntryMap.TryGetValue(item.EntryId, out var curE) && curE.Cells.Count > 0)
                {
                    anchorCell = curE.Cells
                        .Where(c =>
                        {
                            if (c.Tiers.Count == 0)
                                return false;
                            if (targetSustains && string.Equals(c.Duration, "short", StringComparison.OrdinalIgnoreCase))
                            {
                                var bt = c.Tiers.Where(t => t.Layers.Count > 0).OrderBy(t => t.Loss).FirstOrDefault();
                                if (bt is not null && IsTierZeroSustain(bt))
                                    return false;
                            }
                            return true;
                        })
                        .OrderByDescending(c => string.Equals(c.Register, "mid", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(c.Duration, "long", StringComparison.OrdinalIgnoreCase))
                        .ThenBy(c => c.Tiers.Min(t => t.Loss))
                        .FirstOrDefault();
                    anchorTier = anchorCell?.Tiers
                        .Where(t => t.Layers.Count > 0)
                        .OrderBy(t => t.Loss)
                        .FirstOrDefault();
                }
            }
            if (anchorCell is not null && anchorTier is not null)
            {
                float crossEval = EvalMelodicTierLossEx(
                    refs, samples, anchorTier, ctx.SampleRate, ctx.Is6581, ctx.Multispeed,
                    ResolveTierVoicesMode(anchorTier.Kind), enableAaDecimation: 1, enableOnsetAlign: 1);
                if (float.IsFinite(crossEval) && crossEval >= 0f
                    && crossEval <= anchorTier.Loss + 0.04f && crossEval <= 0.35f)
                {
                    string anchorKey = SidFontCellKey.Format(anchorCell.Register, anchorCell.Duration, anchorCell.VelocityBand, anchorCell.Articulation);
                    var crossAlias = new SidFontCellAlias
                    {
                        Target = anchorKey,
                        Reason = "cross_cell_invariant",
                        EvalLoss = crossEval,
                        DeltaLoss = crossEval - anchorTier.Loss,
                    };
                    string ccNameSnap = item.EntryName;
                    int ccCountSnap = 0;
                    float ccBestSnap = anchorTier.Loss;
                    bool ccDone;
                    lock (ctx.Sync)
                    {
                        var exEntry = ctx.EntryMap[item.EntryId];
                        bool canPruneZombie = ResolveAliasTargetCell(exEntry, anchorKey, maxHops: 6) is not null;
                        exEntry = ApplyAliasAndPruneZombieCell(
                            exEntry, item.CellKey, crossAlias,
                            pruneExistingCell: canPruneZombie,
                            item.RegisterAnchors, item.KeyRange,
                            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                        ctx.EntryMap[item.EntryId] = exEntry;
                        ctx.EntryVersions.AddOrUpdate(item.EntryId, 1, (_, v) => v + 1);
                        ccNameSnap = exEntry.Name;
                        ccCountSnap = exEntry.Cells.Count;
                        ccBestSnap = exEntry.Cells.Where(c => c.Tiers.Count > 0).Select(c => c.Tiers.Min(t => t.Loss)).DefaultIfEmpty(anchorTier.Loss).Min();
                        Interlocked.Increment(ref ctx.Skipped);
                        ccDone = ctx.PendingPerEntry.AddOrUpdate(item.EntryId, 0, (_, cur) => Math.Max(0, cur - 1)) == 0;
                        if (!ccDone)
                            ctx.CheckpointWriter.RequestSave();
                    }
                    FinalizeAndSaveEntryIfDone(ctx, item.EntryId, ref ccNameSnap, ref ccBestSnap, ref ccCountSnap, ccDone);
                    ctx.Tracker.UpdateWorker(workerId, label, SidFontBuildStage.Skipped);
                    ctx.Tracker.MarkSkipped(1);
                    ctx.EmitProgress(ctx.Tracker.GetSnapshot());
                    OnCellCompleted?.Invoke(
                        item.SlotIndex, workerId, item.EntryId, item.CellKey,
                        SidFontClusterState.Aliased, crossEval, "cross_cell_invariant", false, anchorCell.TotalRestarts);
                    OnMutation?.Invoke(new SidFontMutationEvent(
                        DateTime.UtcNow, item.EntryId, item.EntryName, item.CellKey,
                        SidFontMutationKind.CrossEvalAlias, anchorKey,
                        item.ExistingAlias?.EvalLoss, crossEval,
                        $"Cross-Cell-Alias → {anchorKey} (eval={crossEval:F3})", [], workerId));
                    if (ccDone)
                        OnInstrumentCompleted?.Invoke(item.EntryId, ccNameSnap, ccBestSnap, ccCountSnap, ctx.OutPath);
                    return true;
                }
            }
        }
        return false;
    }

    internal static SidFontEntry? FinalizeEntryAliasesCore(
        SidFontEntry snap,
        string sf2Path,
        uint sampleRate,
        bool is6581,
        int multispeed,
        bool ensureCompanionLegato,
        bool forceReevalAliases,
        bool useExtendedEval)
        => FinalizeEntryAliasesCoreCached(
            snap, sf2Path, sampleRate, is6581, multispeed,
            ensureCompanionLegato, forceReevalAliases, useExtendedEval,
            cachedTargets: null, exactLossCache: null);

    private static SidFontEntry? FinalizeEntryAliasesCoreCached(
        SidFontEntry snap,
        string sf2Path,
        uint sampleRate,
        bool is6581,
        int multispeed,
        bool ensureCompanionLegato,
        bool forceReevalAliases,
        bool useExtendedEval,
        List<CrossEvalTarget>? cachedTargets,
        ConcurrentDictionary<(string EntryId, ulong TierHash, string TargetKey), float>? exactLossCache,
        Action<SidFontMutationEvent>? onMutation = null)
    {
        bool isCombo = snap.ComboLayers is { Count: >= 2 };
        if (snap.GmProgram is not int && !isCombo)
            return null;
        int prog = snap.GmProgram ?? Math.Clamp(snap.ComboLayers![0].Program, 0, 127);

        SidFontEntry working = PruneAliasZombieCells(snap, out bool zombiePruned);
        if (ensureCompanionLegato)
            working = EnsureCompanionPercussiveLegatoAliases(working);
        bool changed = zombiePruned || !ReferenceEquals(working, snap);

        var probeCache = new Dictionary<(string Reg, string Dur, string Vel), float[]>();
        List<CrossEvalTarget>? activeTargets = cachedTargets;
        if (working.Aliases is { Count: > 0 })
        {
            var (_, entryPitches, _) = ResolveEntryRegisterSpec(working, prog, working.ComboLayers, sf2Path);
            if (forceReevalAliases && activeTargets is null)
            {
                activeTargets = BuildCrossEvalTargets(
                    prog, working.ComboLayers, sf2Path, sampleRate, probeCache, working.RegisterAnchors, working.KeyRange);
            }
            Dictionary<string, SidFontCellAlias>? updatedAliases = null;

            foreach (var (aliasKey, alias) in working.Aliases)
            {
                if (alias.IsSilentProbe || string.IsNullOrWhiteSpace(alias.Target))
                    continue;
                if (!forceReevalAliases && alias.EvalLoss.HasValue)
                    continue;
                if (!SidFontCellKey.TryParse(aliasKey, out string aReg, out string aDur, out string aVel, out _))
                    continue;
                if (!entryPitches.TryGetValue(aReg, out int[]? regPitches)
                    || !SidFontDurationSpecs.Specs.TryGetValue(aDur, out var durSpec))
                    continue;

                byte aliasMidiVel;
                float aliasVelDyn;
                try
                {
                    aliasMidiVel = (byte)VelocityBandToMidi(aVel);
                    aliasVelDyn = VelocityBandToDyn(aVel);
                }
                catch (ArgumentException)
                {
                    continue;
                }

                SidFontCell? targetCell = ResolveAliasTargetCell(working, alias.Target, maxHops: 4);
                if (targetCell is null)
                    continue;

                SidFontTier? targetTier = targetCell.Tiers
                    .Where(t => t.Layers.Count > 0 && float.IsFinite(t.Loss) && t.Loss > 0f)
                    .OrderBy(t => t.Loss)
                    .FirstOrDefault()
                    ?? targetCell.Tiers
                        .Where(t => t.Layers.Count > 0)
                        .OrderBy(t => t.Loss)
                        .FirstOrDefault();
                if (targetTier is null)
                    continue;

                int centerPitch = regPitches[regPitches.Length / 2];
                var cacheKey = (aReg.ToLowerInvariant(), aDur.ToLowerInvariant(), aVel.ToLowerInvariant());
                CrossEvalTarget? matchedTarget = null;
                float[]? probe = null;
                if (activeTargets is not null)
                {
                    string expectedTargetKey = SidFontCellKey.Format(aReg, aDur, aVel, "retrigger");
                    foreach (var ceTarget in activeTargets)
                    {
                        if (string.Equals(ceTarget.RetrigKey, expectedTargetKey, StringComparison.OrdinalIgnoreCase)
                            && ceTarget.Refs.Length > 0)
                        {
                            matchedTarget = ceTarget;
                            int targetCenterIdx = ceTarget.Refs.Length / 2;
                            if (ceTarget.Samples.Length == ceTarget.Refs.Length
                                && ceTarget.Samples[targetCenterIdx].MidiPitch == centerPitch
                                && Math.Abs(ceTarget.Samples[targetCenterIdx].GateSec - durSpec.GateSec) < 1e-6f)
                            {
                                probe = ceTarget.Refs[targetCenterIdx];
                                probeCache[cacheKey] = probe;
                            }
                            break;
                        }
                    }
                }

                float rawEval;
                if (forceReevalAliases && matchedTarget is { Refs.Length: > 0 } multiTarget
                    && multiTarget.Samples.Length == multiTarget.Refs.Length)
                {
                    rawEval = EvalTierLossCached(
                        working.Id,
                        SidFontCellKey.Format(aReg, aDur, aVel, "retrigger"),
                        targetTier,
                        multiTarget.Refs,
                        multiTarget.Samples,
                        sampleRate,
                        is6581,
                        multispeed,
                        exactLossCache);
                }
                else
                {
                    if (probe is null && !probeCache.TryGetValue(cacheKey, out probe))
                    {
                        probe = isCombo
                            ? RenderSf2ComboProbe(
                                sf2Path, working.ComboLayers!, centerPitch, durSpec.GateSec, durSpec.GateSec + 0.25f,
                                sampleRate, aliasMidiVel)
                            : RenderSf2Probe(
                                sf2Path, [prog], centerPitch, durSpec.GateSec, durSpec.GateSec + 0.25f,
                                sampleRate, isPerc: false, aliasMidiVel);
                        probeCache[cacheKey] = probe;
                    }

                    var aliasSample = new NativeNoteSample
                    {
                        MidiPitch = centerPitch,
                        GateSec = durSpec.GateSec,
                        VelocityDyn = aliasVelDyn,
                    };
                    if (useExtendedEval || targetTier.Layers.Count > 1 || targetTier.Chips.Count > 1 || targetTier.Voices > 1)
                    {
                        rawEval = EvalMelodicTierLossEx(
                            [probe], [aliasSample], targetTier,
                            sampleRate, is6581, multispeed, ResolveTierVoicesMode(targetTier.Kind),
                            enableAaDecimation: 1, enableOnsetAlign: 1);
                    }
                    else
                    {
                        NativeSidGenome targetG = targetTier.Layers[0].ResolveGenome();
                        NativeFilterSpec targetF = targetTier.Layers[0].ResolveFilter();
                        rawEval = EvalGenomeLoss(
                            [probe], [aliasSample], in targetG, in targetF,
                            sampleRate, is6581, multispeed, Math.Max(1, ResolveTierVoicesMode(targetTier.Kind)));
                    }
                }

                if (float.IsFinite(rawEval) && rawEval > 0f)
                {
                    float targetBestLoss = targetCell.Tiers
                        .Where(t => float.IsFinite(t.Loss) && t.Loss > 0f)
                        .Select(t => t.Loss)
                        .DefaultIfEmpty(float.PositiveInfinity)
                        .Min();
                    // Intentionally resets TotalRestarts even when moving from a legacy 1-pitch probe
                    // to full multi-pitch evaluation: if the alias sounds measurably worse across the
                    // full pitch span, `--reevaluate` must flag it for immediate retraining.
                    bool aliasLossWorsened = alias.EvalLoss.HasValue && rawEval > alias.EvalLoss.Value + 0.01f;
                    updatedAliases ??= new Dictionary<string, SidFontCellAlias>(working.Aliases, StringComparer.OrdinalIgnoreCase);
                    updatedAliases[aliasKey] = alias with
                    {
                        EvalLoss = rawEval,
                        DeltaLoss = rawEval - targetBestLoss,
                        TotalRestarts = aliasLossWorsened ? 0 : alias.TotalRestarts,
                    };
                }
            }

            if (updatedAliases is not null)
            {
                working = working with { Aliases = updatedAliases };
                changed = true;
            }
        }

        // Iterate matrix computation + consolidation to a fixed point (max 3 passes) so relocated
        // or tier-split cells whose CrossEvalMatrix was nulled are immediately re-indexed and settled.
        for (int pass = 0; pass < 3; pass++)
        {
            bool anyMatrixNull = working.Cells.Any(c => c.Tiers.Any(t => t.Layers.Count > 0 && t.CrossEvalMatrix is null));
            if (working.Cells.Count >= 1 && ((pass == 0 && forceReevalAliases) || anyMatrixNull))
            {
                var matrixUpdated = ComputeCrossEvalMatrixCore(working, prog, sf2Path, sampleRate, is6581, multispeed, probeCache, forceRecompute: pass == 0 && forceReevalAliases, cachedTargets: activeTargets);
                if (matrixUpdated is not null)
                {
                    working = matrixUpdated;
                    changed = true;
                }
            }

            if (working.Cells.Count < 1)
                break;

            var upgraded = ConsolidateCrossCellUpgradesCore(working, prog, sf2Path, sampleRate, is6581, multispeed, probeCache, cachedTargets: activeTargets, exactLossCache: exactLossCache, onMutation: onMutation);
            if (upgraded is null)
                break;

            working = upgraded;
            changed = true;
        }

        // Ensure no cell is left with a null CrossEvalMatrix after final relocation/tier-split.
        if (working.Cells.Count >= 1 && working.Cells.Any(c => c.Tiers.Any(t => t.Layers.Count > 0 && t.CrossEvalMatrix is null)))
        {
            var finalMat = ComputeCrossEvalMatrixCore(working, prog, sf2Path, sampleRate, is6581, multispeed, probeCache, forceRecompute: false, cachedTargets: activeTargets);
            if (finalMat is not null)
            {
                working = finalMat;
                changed = true;
            }
        }

        if (!changed)
            return null;

        return working with
        {
            UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };
    }

    private sealed record CrossEvalTarget(
        string RetrigKey,
        string LegatoKey,
        NativeNoteSample[] Samples,
        float[][] Refs);

    private static string BuildComboTargetCacheKey(IReadOnlyList<SidFontComboLayer> layers) =>
        "combo:" + string.Join('|', layers.Select(l =>
            $"{l.Bank}:{l.Program}:{l.Gain.ToString("G9", CultureInfo.InvariantCulture)}:{l.Transpose}"));

    private static List<CrossEvalTarget> BuildCrossEvalTargets(
        int prog,
        IReadOnlyList<SidFontComboLayer>? comboLayers,
        string sf2Path,
        uint sampleRate,
        Dictionary<(string Reg, string Dur, string Vel), float[]>? sharedProbeCache,
        int[]? registerAnchors = null,
        int[]? keyRange = null)
    {
        bool isCombo = comboLayers is { Count: >= 2 };
        var (_, entryPitches) = keyRange is { Length: 2 } && keyRange[0] >= 0 && keyRange[1] <= 127 && keyRange[0] <= keyRange[1]
            ? SidFontRegisterSpecs.ComputeFromKeyrange(keyRange[0], keyRange[1])
            : (registerAnchors is { Length: 3 }
                ? SidFontRegisterSpecs.ComputeFromAnchors(registerAnchors)
                : (isCombo
                    ? ResolveComboRegisterSpec(sf2Path, comboLayers!)
                    : ResolveProgramRegisterSpec(sf2Path, prog)));
        var baseTargets = new List<CrossEvalTarget>(27);
        foreach (string reg in new[] { "low", "mid", "high" })
        {
            if (!entryPitches.TryGetValue(reg, out int[]? regPitches))
                continue;
            foreach (string dur in new[] { "short", "long", "sustained" })
            {
                if (!SidFontDurationSpecs.Specs.TryGetValue(dur, out var durSpec))
                    continue;
                foreach (string vel in new[] { "soft", "mid", "hard" })
                {
                    byte midiVel = (byte)VelocityBandToMidi(vel);
                    float velDyn = VelocityBandToDyn(vel);
                    var samples = new NativeNoteSample[regPitches.Length];
                    var refs = new float[regPitches.Length][];
                    int centerIdx = regPitches.Length / 2;
                    for (int k = 0; k < regPitches.Length; k++)
                    {
                        samples[k] = new NativeNoteSample
                        {
                            MidiPitch = regPitches[k],
                            GateSec = durSpec.GateSec,
                            VelocityDyn = velDyn,
                        };
                        var pk = (reg, dur, vel);
                        if (k == centerIdx && sharedProbeCache is not null && sharedProbeCache.TryGetValue(pk, out float[]? cachedProbe))
                        {
                            refs[k] = cachedProbe;
                        }
                        else
                        {
                            refs[k] = isCombo
                                ? RenderSf2ComboProbe(
                                    sf2Path, comboLayers!, regPitches[k], durSpec.GateSec, durSpec.GateSec + 0.25f,
                                    sampleRate, midiVel)
                                : RenderSf2Probe(
                                    sf2Path, [prog], regPitches[k], durSpec.GateSec, durSpec.GateSec + 0.25f,
                                    sampleRate, isPerc: false, midiVel);
                            if (k == centerIdx && sharedProbeCache is not null)
                                sharedProbeCache[pk] = refs[k];
                        }
                    }
                    baseTargets.Add(new CrossEvalTarget(
                        SidFontCellKey.Format(reg, dur, vel, "retrigger"),
                        SidFontCellKey.Format(reg, dur, vel, "legato"),
                        samples,
                        refs));
                }
            }
        }
        return baseTargets;
    }

    private static Dictionary<string, float> ComputeTierCrossEvalMatrix(
        SidFontTier tier,
        string srcKey,
        IReadOnlyList<CrossEvalTarget> baseTargets,
        uint sampleRate,
        bool is6581,
        int multispeed)
    {
        var tierRow = new Dictionary<string, float>(54, StringComparer.OrdinalIgnoreCase);
        int vMode = ResolveTierVoicesMode(tier.Kind);
        foreach (var dst in baseTargets)
        {
            if (string.Equals(dst.RetrigKey, srcKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(dst.LegatoKey, srcKey, StringComparison.OrdinalIgnoreCase))
            {
                if (float.IsFinite(tier.Loss) && tier.Loss >= 0f)
                {
                    tierRow[dst.RetrigKey] = tier.Loss;
                    tierRow[dst.LegatoKey] = tier.Loss;
                }
                continue;
            }
            float crossLoss = EvalMelodicTierLossEx(
                dst.Refs, dst.Samples, tier, sampleRate, is6581, multispeed, vMode,
                enableAaDecimation: 1, enableOnsetAlign: 1);
            if (float.IsFinite(crossLoss) && crossLoss >= 0f)
            {
                tierRow[dst.RetrigKey] = crossLoss;
                tierRow[dst.LegatoKey] = crossLoss;
            }
        }
        tierRow[srcKey] = tier.Loss;
        return tierRow;
    }

    private static unsafe Dictionary<string, float>[] ComputeTiersCrossEvalMatrixBatched(
        IReadOnlyList<(SidFontTier Tier, string SrcKey)> items,
        IReadOnlyList<CrossEvalTarget> baseTargets,
        uint sampleRate,
        bool is6581,
        int multispeed)
    {
        int numTiers = items.Count;
        int numTargets = baseTargets.Count;
        var results = new Dictionary<string, float>[numTiers];
        if (numTiers == 0 || numTargets == 0)
        {
            for (int i = 0; i < numTiers; i++)
                results[i] = [];
            return results;
        }

        int totalTargetSamples = 0;
        for (int m = 0; m < numTargets; m++)
            totalTargetSamples += baseTargets[m].Samples.Length;
        if (totalTargetSamples == 0)
        {
            for (int i = 0; i < numTiers; i++)
                results[i] = [];
            return results;
        }

        var targetNumSamples = new nuint[numTargets];
        var targetBrightness = new float[numTargets];
        var targetSamples = new NativeNoteSample[totalTargetSamples];
        var allWavs = new List<float[]>(totalTargetSamples);
        int sOff = 0;
        for (int m = 0; m < numTargets; m++)
        {
            var dst = baseTargets[m];
            int cnt = dst.Samples.Length;
            targetNumSamples[m] = (nuint)cnt;
            targetBrightness[m] = 0f;
            for (int k = 0; k < cnt; k++)
            {
                targetSamples[sOff++] = dst.Samples[k];
                allWavs.Add(dst.Refs[k]);
            }
        }

        var tierLayerCounts = new byte[numTiers];
        var tierGenomes = new NativeSidGenome[numTiers * 3];
        var tierFilters = new NativeFilterSpec[numTiers * 3];
        var tierDetunes = new float[numTiers * 3];
        var tierLayerVols = new byte[numTiers * 3];
        var tierVoicesModes = new int[numTiers];

        for (int n = 0; n < numTiers; n++)
        {
            var tier = items[n].Tier;
            int lc = Math.Clamp(tier.Layers.Count, 0, 3);
            tierLayerCounts[n] = (byte)lc;
            tierVoicesModes[n] = ResolveTierVoicesMode(tier.Kind);
            for (int li = 0; li < lc; li++)
            {
                int slot = n * 3 + li;
                var layer = tier.Layers[li];
                tierGenomes[slot] = layer.ResolveGenome();
                tierFilters[slot] = layer.ResolveFilter();
                tierDetunes[slot] = layer.DetuneCents;
                tierLayerVols[slot] = Math.Clamp(layer.LayerVol, (byte)0, (byte)15);
            }
        }

        var outLosses = new float[numTiers * numTargets];
        int rc;
        using (var waveBatch = new NativeDsp.PinnedWaveBatch(allWavs))
        {
            fixed (float** ppWavs = waveBatch.Ptrs)
            fixed (nuint* pLens = waveBatch.Lens)
            fixed (NativeNoteSample* pSamples = targetSamples)
            fixed (nuint* pTargetCounts = targetNumSamples)
            fixed (float* pBrightness = targetBrightness)
            fixed (byte* pLayerCounts = tierLayerCounts)
            fixed (NativeSidGenome* pGenomes = tierGenomes)
            fixed (NativeFilterSpec* pFilters = tierFilters)
            fixed (float* pDetunes = tierDetunes)
            fixed (byte* pVols = tierLayerVols)
            fixed (int* pVoicesModes = tierVoicesModes)
            fixed (float* pOut = outLosses)
            {
                rc = NativeDsp.chipforge_eval_cross_matrix_batch_ex(
                    ppWavs,
                    pLens,
                    pSamples,
                    pTargetCounts,
                    pBrightness,
                    (nuint)numTargets,
                    pLayerCounts,
                    pGenomes,
                    pFilters,
                    pDetunes,
                    pVols,
                    pVoicesModes,
                    (nuint)numTiers,
                    sampleRate,
                    is6581 ? (byte)1 : (byte)0,
                    multispeed,
                    enableAaDecimation: 1,
                    enableOnsetAlign: 1,
                    pOut);
            }
        }

        if (rc != 0)
        {
            for (int n = 0; n < numTiers; n++)
                results[n] = ComputeTierCrossEvalMatrix(items[n].Tier, items[n].SrcKey, baseTargets, sampleRate, is6581, multispeed);
            return results;
        }

        for (int n = 0; n < numTiers; n++)
        {
            var (tier, srcKey) = items[n];
            var tierRow = new Dictionary<string, float>(numTargets * 2, StringComparer.OrdinalIgnoreCase);
            int rowBase = n * numTargets;
            for (int m = 0; m < numTargets; m++)
            {
                var dst = baseTargets[m];
                if (string.Equals(dst.RetrigKey, srcKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dst.LegatoKey, srcKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (float.IsFinite(tier.Loss) && tier.Loss >= 0f)
                    {
                        tierRow[dst.RetrigKey] = tier.Loss;
                        tierRow[dst.LegatoKey] = tier.Loss;
                    }
                    continue;
                }

                float crossLoss = outLosses[rowBase + m];
                if (float.IsFinite(crossLoss) && crossLoss >= 0f)
                {
                    tierRow[dst.RetrigKey] = crossLoss;
                    tierRow[dst.LegatoKey] = crossLoss;
                }
            }
            tierRow[srcKey] = tier.Loss;
            results[n] = tierRow;
        }

        return results;
    }

    private static SidFontEntry? ComputeCrossEvalMatrixCore(
        SidFontEntry entry,
        int prog,
        string sf2Path,
        uint sampleRate,
        bool is6581,
        int multispeed,
        Dictionary<(string Reg, string Dur, string Vel), float[]>? sharedProbeCache = null,
        bool forceRecompute = false,
        List<CrossEvalTarget>? cachedTargets = null)
    {
        if (entry.Cells.Count == 0)
            return null;

        // Render SF2 references for all 27 (register x duration x velocity) combinations
        // so every tier gets a complete 54-cell CrossEvalMatrix (retrigger + legato share the same SF2 reference).
        var baseTargets = cachedTargets is { Count: > 0 }
            ? cachedTargets
            : BuildCrossEvalTargets(prog, entry.ComboLayers, sf2Path, sampleRate, sharedProbeCache, entry.RegisterAnchors, entry.KeyRange);
        if (baseTargets.Count == 0)
            return null;

        var dirtyItems = new List<(SidFontTier Tier, string SrcKey)>();
        var dirtyCoords = new List<(int CellIdx, int TierIdx)>();
        for (int ci = 0; ci < entry.Cells.Count; ci++)
        {
            var cell = entry.Cells[ci];
            string srcKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
            for (int ti = 0; ti < cell.Tiers.Count; ti++)
            {
                var tier = cell.Tiers[ti];
                if (tier.Layers.Count == 0)
                    continue;
                if (!forceRecompute && tier.CrossEvalMatrix is { Count: >= 27 })
                    continue;
                dirtyCoords.Add((ci, ti));
                dirtyItems.Add((tier, srcKey));
            }
        }

        Dictionary<string, float>[]? batchedRows = dirtyItems.Count > 0
            ? ComputeTiersCrossEvalMatrixBatched(dirtyItems, baseTargets, sampleRate, is6581, multispeed)
            : null;
        var rowLookup = new Dictionary<(int CellIdx, int TierIdx), Dictionary<string, float>>(dirtyCoords.Count);
        if (batchedRows is not null)
        {
            for (int bi = 0; bi < dirtyCoords.Count; bi++)
                rowLookup[dirtyCoords[bi]] = batchedRows[bi];
        }

        var entryMatrix = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase);
        var updatedCells = new List<SidFontCell>(entry.Cells.Count);
        for (int ci = 0; ci < entry.Cells.Count; ci++)
        {
            var cell = entry.Cells[ci];
            string srcKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
            if (cell.Tiers.Count == 0)
            {
                updatedCells.Add(cell);
                continue;
            }

            var updatedTiers = new List<SidFontTier>(cell.Tiers.Count);
            Dictionary<string, float>? bestRow = null;
            float bestTierLoss = float.PositiveInfinity;

            for (int ti = 0; ti < cell.Tiers.Count; ti++)
            {
                var tier = cell.Tiers[ti];
                if (tier.Layers.Count == 0)
                {
                    updatedTiers.Add(tier);
                    continue;
                }
                if (!forceRecompute && tier.CrossEvalMatrix is { Count: >= 27 } existingRow)
                {
                    updatedTiers.Add(tier);
                    if (tier.Loss < bestTierLoss)
                    {
                        bestTierLoss = tier.Loss;
                        bestRow = existingRow;
                    }
                    continue;
                }

                if (rowLookup.TryGetValue((ci, ti), out var tierRow) && tierRow.Count > 0)
                {
                    var withMatrix = SidFontQualityGate.AttachCompatibleCrossEvalStats(
                        tier with { CrossEvalMatrix = tierRow },
                        cell);
                    updatedTiers.Add(withMatrix);
                    if (withMatrix.Loss < bestTierLoss)
                    {
                        bestTierLoss = withMatrix.Loss;
                        bestRow = tierRow;
                    }
                }
                else
                {
                    updatedTiers.Add(tier);
                }
            }

            if (bestRow is not null)
                entryMatrix[srcKey] = bestRow;

            updatedCells.Add(cell with { Tiers = updatedTiers });
        }

        if (entryMatrix.Count == 0)
            return null;

        return entry with
        {
            Cells = updatedCells,
            CrossEvalMatrix = null,
        };
    }

    private static ulong ComputeTierFingerprint(SidFontTier tier)
    {
        ulong h = 14695981039346656037UL;
        static void MixByte(ref ulong state, byte b)
        {
            state ^= b;
            state *= 1099511628211UL;
        }
        static void MixSpan(ref ulong state, ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
                MixByte(ref state, bytes[i]);
        }

        if (!string.IsNullOrEmpty(tier.Kind))
            MixSpan(ref h, MemoryMarshal.AsBytes(tier.Kind.AsSpan()));
        MixByte(ref h, (byte)tier.Voices);
        MixByte(ref h, (byte)tier.Layers.Count);
        foreach (var layer in tier.Layers)
        {
            if (!string.IsNullOrEmpty(layer.Chip))
                MixSpan(ref h, MemoryMarshal.AsBytes(layer.Chip.AsSpan()));
            float detune = layer.DetuneCents;
            byte vol = layer.LayerVol;
            MixSpan(ref h, MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref detune, 1)));
            MixByte(ref h, vol);
            var g = layer.ResolveGenome();
            var f = layer.ResolveFilter();
            MixSpan(ref h, MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref g, 1)));
            MixSpan(ref h, MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref f, 1)));
        }
        return h;
    }

    private static (float? LoudnessDb, float? SpecDeltaDb, float? SpecCorr2D, SidFontQualityProfile? QualityProfile) MeasureTierMetricsForTarget(
        SidFontTier tier,
        CrossEvalTarget target,
        uint sr,
        bool c6581,
        int ms)
    {
        if (tier.Layers.Count == 0 || target.Refs.Length == 0 || target.Samples.Length != target.Refs.Length)
            return (null, null, null, null);
        int centerIdx = target.Refs.Length / 2;
        var centerSample = target.Samples[centerIdx];
        float[] centerRef = target.Refs[centerIdx];
        if (centerRef.Length == 0)
            return (null, null, null, null);
        var anchorWavs = new float[target.Refs.Length][];
        anchorWavs[centerIdx] = RenderTierMonoForLoudness(
            tier, centerSample.MidiPitch, centerSample.GateSec, centerSample.VelocityDyn, ms, sr, c6581, aaDecimation: true);
        float[] mono = anchorWavs[centerIdx];
        if (mono.Length == 0)
            return (null, null, null, null);
        for (int ai = 0; ai < target.Refs.Length; ai++)
        {
            if (ai == centerIdx)
                continue;
            var sample = target.Samples[ai];
            anchorWavs[ai] = RenderTierMonoForLoudness(
                tier, sample.MidiPitch, sample.GateSec, sample.VelocityDyn, ms, sr, c6581, aaDecimation: true);
        }
        float gainDb = SidFontVisuals.ComputeGainDb(centerRef, mono);
        var refVis = SidFontVisuals.ComputeVisualRecord(centerRef, (int)sr);
        var sidVis = SidFontVisuals.ComputeVisualRecord(mono, (int)sr);
        var metrics = SidFontVisuals.ComputeSpectrogramMetrics(refVis, sidVis);
        var qp = SidFontQualityGate.EvaluateProfileForAnchors(anchorWavs, target.Refs, sr, centerSample.GateSec, tier);
        return (
            float.IsFinite(gainDb) ? gainDb : null,
            float.IsFinite(metrics.SpecDeltaDb) ? (float)Math.Round(metrics.SpecDeltaDb, 2, MidpointRounding.AwayFromZero) : null,
            float.IsFinite(metrics.SpecCorr2D) ? (float)Math.Round(metrics.SpecCorr2D, 4, MidpointRounding.AwayFromZero) : null,
            qp);
    }

    private static SidFontEntry? ConsolidateCrossCellUpgradesCore(
        SidFontEntry entry,
        int prog,
        string sf2Path,
        uint sampleRate,
        bool is6581,
        int multispeed,
        Dictionary<(string Reg, string Dur, string Vel), float[]>? sharedProbeCache,
        List<CrossEvalTarget>? cachedTargets = null,
        ConcurrentDictionary<(string EntryId, ulong TierHash, string TargetKey), float>? exactLossCache = null,
        Action<SidFontMutationEvent>? onMutation = null)
    {
        if (entry.Cells.Count == 0)
            return null;

        SidFontEntry cleanedEntry = PruneAliasZombieCells(entry, out bool anyChange);

        var realCells = new Dictionary<string, SidFontCell>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in cleanedEntry.Cells)
        {
            if (c.Tiers.Count == 0)
                continue;
            string ck = SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation);
            realCells[ck] = c;
        }
        if (realCells.Count == 0)
            return anyChange ? cleanedEntry : null;

        var aliasMap = cleanedEntry.Aliases is not null
            ? new Dictionary<string, SidFontCellAlias>(cleanedEntry.Aliases, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase);

        // Invariant: a key in realCells must never also have an alias entry (after zombie cells with valid skip-aliases were pruned)
        foreach (var rk in realCells.Keys)
        {
            if (aliasMap.Remove(rk))
                anyChange = true;
        }

        var orderedSources = realCells
            .Select(kv => (
                Key: kv.Key,
                Cell: kv.Value,
                BestTier: kv.Value.Tiers.Where(t => t.Layers.Count > 0).OrderBy(t => t.Loss).FirstOrDefault(),
                MatrixTiers: kv.Value.Tiers.Where(t => t.Layers.Count > 0 && t.CrossEvalMatrix is { Count: > 0 }).OrderBy(t => t.Loss).ToList()))
            .Where(x => x.BestTier is not null && x.MatrixTiers.Count > 0)
            .OrderBy(x => x.BestTier!.Loss)
            .ToList();

        if (orderedSources.Count == 0)
        {
            if (!anyChange)
                return null;
            return cleanedEntry with
            {
                Cells = realCells.Values.ToList(),
                Aliases = aliasMap.Count > 0 ? aliasMap : null,
            };
        }

        List<CrossEvalTarget>? baseTargets = null;
        Dictionary<string, CrossEvalTarget>? targetByKey = null;

        // Phase 1: For every target cell/alias, find the globally best candidate source across ALL cells
        // (independent of iteration order), verified with exact multi-pitch EvalMelodicTierLossEx.
        var candidateTargets = new Dictionary<string, (float CurrentLoss, bool IsReal, SidFontCell? RealCell, SidFontCellAlias? Alias)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ck, cell) in realCells)
            candidateTargets[ck] = (cell.Tiers.Min(t => t.Loss), true, cell, null);
        foreach (var (ak, al) in aliasMap)
        {
            if (al.IsSilentProbe)
                continue;
            if (!candidateTargets.ContainsKey(ak))
                candidateTargets[ak] = (al.EvalLoss ?? float.PositiveInfinity, false, null, al);
        }
        foreach (var src in orderedSources)
        {
            foreach (var mt in src.MatrixTiers)
            {
                foreach (var rawKey in mt.CrossEvalMatrix!.Keys)
                {
                    if (!SidFontCellKey.TryParse(rawKey, out string mReg, out string mDur, out string mVel, out string mArt))
                        continue;
                    string mk = SidFontCellKey.Format(mReg, mDur, mVel, mArt);
                    if (!candidateTargets.ContainsKey(mk))
                        candidateTargets[mk] = (float.PositiveInfinity, false, null, null);
                }
            }
        }

        var bestUpgradeForTarget = new Dictionary<string, (string SrcKey, SidFontTier SrcTier, float ExactLoss)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (targetKey, info) in candidateTargets)
        {
            if (!SidFontCellKey.TryParse(targetKey, out _, out string tDur, out _, out string tArt))
                continue;

            bool targetIsSustainingDur = IsSustainingDuration(tDur);
            SidFontCell? targetEffCell = info.RealCell;
            if (targetEffCell is null && info.Alias is not null)
            {
                string curAk = info.Alias.Target;
                var seenAk = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetKey };
                for (int hop = 0; hop < 5; hop++)
                {
                    if (realCells.TryGetValue(curAk, out var alCell) && alCell.Tiers.Count > 0)
                    {
                        targetEffCell = alCell;
                        break;
                    }
                    if (!seenAk.Add(curAk) || !aliasMap.TryGetValue(curAk, out var nextAl) || nextAl.IsSilentProbe)
                        break;
                    curAk = nextAl.Target;
                }
            }
            bool targetHasSustain = targetEffCell is not null
                && targetEffCell.Tiers.Any(t => t.Layers.Count > 0 && !IsTierZeroSustain(t));

            bool isMissingTarget = !info.IsReal && info.Alias is null;
            // Pure float tie-breaker (1e-4f) without artificial hysteresis; Phase 3 preserves any better per-kind tiers on real cells.
            float exactMargin = isMissingTarget ? 0f : 1e-4f;
            // 1-pitch matrix estimate is looser than the exact multi-pitch check so valid candidates aren't pre-filtered out.
            const float matrixPreFilterSlack = 0.015f;
            float bestMatrixLoss = float.IsInfinity(info.CurrentLoss)
                ? float.PositiveInfinity
                : info.CurrentLoss - exactMargin + matrixPreFilterSlack;
            var shortlist = new List<(string SrcKey, SidFontTier SrcTier, float MatrixLoss)>(4);

            // If an alias (e.g. legato -> cross_eval_fill retrigger) already points to a cell of another
            // articulation, allow comparing against that target's articulation too so retrained cells
            // never trap cross-articulation aliases at catastrophic eval losses.
            string targetArtForCompare = !info.IsReal && info.Alias is not null
                && SidFontCellKey.TryParse(info.Alias.Target, out _, out _, out _, out string alTargetArt)
                ? alTargetArt
                : tArt;

            foreach (var src in orderedSources)
            {
                if (string.Equals(targetKey, src.Key, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!SidFontCellKey.TryParse(src.Key, out _, out string srcDur, out _, out string srcArt))
                    continue;
                if (!isMissingTarget
                    && !string.Equals(tArt, srcArt, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(targetArtForCompare, srcArt, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Evaluate the source cell's best target-compatible tier rather than only BestTier
                // (e.g. low/long's filtered_1v may sustain far better than its cross_sid_3v BestTier).
                SidFontTier? bestSrcTier = null;
                float bestSrcMatLoss = bestMatrixLoss;
                foreach (var mt in src.MatrixTiers)
                {
                    if (targetIsSustainingDur
                        && string.Equals(srcDur, "short", StringComparison.OrdinalIgnoreCase)
                        && IsTierZeroSustain(mt)
                        && (targetHasSustain || isMissingTarget))
                    {
                        continue;
                    }

                    if (!mt.CrossEvalMatrix!.TryGetValue(targetKey, out float ml))
                        continue;
                    if (!float.IsFinite(ml) || ml < 0f || ml > bestSrcMatLoss)
                        continue;

                    bestSrcMatLoss = ml;
                    bestSrcTier = mt;
                }
                if (bestSrcTier is null)
                    continue;

                shortlist.Add((src.Key, bestSrcTier, bestSrcMatLoss));
            }

            if (shortlist.Count == 0)
                continue;

            shortlist.Sort((a, b) => a.MatrixLoss.CompareTo(b.MatrixLoss));
            if (baseTargets is null)
            {
                baseTargets = cachedTargets is { Count: > 0 }
                    ? cachedTargets
                    : BuildCrossEvalTargets(prog, entry.ComboLayers, sf2Path, sampleRate, sharedProbeCache, entry.RegisterAnchors, entry.KeyRange);
                targetByKey = new Dictionary<string, CrossEvalTarget>(StringComparer.OrdinalIgnoreCase);
                foreach (var bt in baseTargets)
                {
                    targetByKey[bt.RetrigKey] = bt;
                    targetByKey[bt.LegatoKey] = bt;
                }
            }
            if (targetByKey is null || !targetByKey.TryGetValue(targetKey, out var ceTarget))
                continue;

            float bestExact = float.IsInfinity(info.CurrentLoss) ? float.PositiveInfinity : info.CurrentLoss - exactMargin;
            (string SrcKey, SidFontTier SrcTier, float ExactLoss)? winner = null;
            for (int si = 0; si < shortlist.Count && si < 3; si++)
            {
                var cand = shortlist[si];
                float exactLoss = EvalTierLossCached(
                    entry.Id, targetKey, cand.SrcTier, ceTarget.Refs, ceTarget.Samples,
                    sampleRate, is6581, multispeed, exactLossCache);
                if (float.IsFinite(exactLoss) && exactLoss > 0f && exactLoss < bestExact)
                {
                    bestExact = exactLoss;
                    winner = (cand.SrcKey, cand.SrcTier, exactLoss);
                }
            }
            if (winner is { } w)
                bestUpgradeForTarget[targetKey] = w;
        }

        if (bestUpgradeForTarget.Count == 0 && !anyChange)
            return null;

        static string ResolveRelocatedKey(Dictionary<string, string> map, string key)
        {
            string cur = key;
            for (int hop = 0; hop < 8 && map.TryGetValue(cur, out var next); hop++)
                cur = next;
            return cur;
        }

        // Phase 2: If a cell B is needed as the best source for C1 (and optionally C2...),
        // AND B itself has a better upgrade A -> B, relocate B's original cell to C1 (and point C2... to C1)
        // so BOTH B gets A AND C1..Cn get B's original sound without cycles!
        var relocatedOriginalTo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (bKey, wB) in bestUpgradeForTarget.ToList())
        {
            if (!candidateTargets.TryGetValue(bKey, out var bInfo) || !bInfo.IsReal || bInfo.RealCell is null)
                continue;
            if (!realCells.ContainsKey(bKey))
                continue;

            // Guard against 1-SID / Dry1v regression: do not replace a 1-SID cell with a pure multi-SID source
            bool bHas1Sid = bInfo.RealCell.Tiers.Any(t => t.Chips.Count <= 1 && t.Layers.Count > 0);
            bool srcIs1Sid = wB.SrcTier.Chips.Count <= 1;
            if (bHas1Sid && !srcIs1Sid)
                continue;

            // Find all dependents whose winner/existing-alias points to bKey.
            // If none depend on bKey directly, also allow relocating B's sound to any target where B's best tier improves that target.
            var dependentKeys = new List<string>();
            foreach (var (dk, dw) in bestUpgradeForTarget)
            {
                if (!string.Equals(dk, bKey, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(dw.SrcKey, bKey, StringComparison.OrdinalIgnoreCase))
                    dependentKeys.Add(dk);
            }
            foreach (var (ak, al) in aliasMap)
            {
                if (!bestUpgradeForTarget.ContainsKey(ak) &&
                    string.Equals(al.Target, bKey, StringComparison.OrdinalIgnoreCase))
                    dependentKeys.Add(ak);
            }
            var relocationCandidates = new List<string>(dependentKeys);
            if (relocationCandidates.Count == 0)
            {
                var bBestMat = bInfo.RealCell.Tiers.Where(t => t.Layers.Count > 0 && t.CrossEvalMatrix is { Count: > 0 }).OrderBy(t => t.Loss).FirstOrDefault();
                if (bBestMat?.CrossEvalMatrix is { Count: > 0 } bMat
                    && SidFontCellKey.TryParse(bKey, out _, out _, out _, out string bArt))
                {
                    foreach (var (mk, ml) in bMat.OrderBy(kv => kv.Value))
                    {
                        if (string.Equals(mk, bKey, StringComparison.OrdinalIgnoreCase) || !float.IsFinite(ml) || ml <= 0f)
                            continue;
                        if (!SidFontCellKey.TryParse(mk, out _, out _, out _, out string mkArt)
                            || !string.Equals(mkArt, bArt, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!candidateTargets.TryGetValue(mk, out var mkInfo))
                            continue;
                        if (float.IsInfinity(mkInfo.CurrentLoss) || ml < mkInfo.CurrentLoss - 1e-4f)
                        {
                            relocationCandidates.Add(mk);
                            if (relocationCandidates.Count >= 4)
                                break;
                        }
                    }
                }
            }
            if (relocationCandidates.Count == 0)
                continue;

            string finalSrcForB = ResolveRelocatedKey(relocatedOriginalTo, wB.SrcKey);
            if (string.Equals(finalSrcForB, bKey, StringComparison.OrdinalIgnoreCase) || !realCells.ContainsKey(finalSrcForB))
                continue;

            var bCell = bInfo.RealCell;
            var bBestTier = bCell.Tiers.Where(t => t.Layers.Count > 0).OrderBy(t => t.Loss).FirstOrDefault();
            bool bIsShortZeroSustain = string.Equals(bCell.Duration, "short", StringComparison.OrdinalIgnoreCase)
                && bBestTier is not null
                && IsTierZeroSustain(bBestTier);

            // Pick a candidate target (that isn't wB.SrcKey, isn't a real cell protected as a source, and hasn't already been relocated)
            string? c1Key = relocationCandidates.FirstOrDefault(d =>
                !string.Equals(d, wB.SrcKey, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(d, finalSrcForB, StringComparison.OrdinalIgnoreCase) &&
                !relocatedOriginalTo.ContainsKey(d) &&
                !relocatedOriginalTo.ContainsValue(d) &&
                !aliasMap.Values.Any(a => string.Equals(a.Target, d, StringComparison.OrdinalIgnoreCase)) &&
                !bestUpgradeForTarget.Values.Any(u => string.Equals(u.SrcKey, d, StringComparison.OrdinalIgnoreCase)) &&
                (!bIsShortZeroSustain || !SidFontCellKey.TryParse(d, out _, out string dDur, out _, out _) || !IsSustainingDuration(dDur)
                    || (realCells.TryGetValue(d, out var dCellS) && !dCellS.Tiers.Any(t => t.Layers.Count > 0 && !IsTierZeroSustain(t)))) &&
                (bHas1Sid || !realCells.TryGetValue(d, out var dCell) || !dCell.Tiers.Any(t => t.Chips.Count <= 1 && t.Layers.Count > 0)));
            if (c1Key is null || !SidFontCellKey.TryParse(c1Key, out string cReg, out string cDur, out string cVel, out string cArt))
                continue;

            if (baseTargets is null)
            {
                baseTargets = cachedTargets is { Count: > 0 }
                    ? cachedTargets
                    : BuildCrossEvalTargets(prog, entry.ComboLayers, sf2Path, sampleRate, sharedProbeCache, entry.RegisterAnchors, entry.KeyRange);
                targetByKey = new Dictionary<string, CrossEvalTarget>(StringComparer.OrdinalIgnoreCase);
                foreach (var bt in baseTargets)
                {
                    targetByKey[bt.RetrigKey] = bt;
                    targetByKey[bt.LegatoKey] = bt;
                }
            }
            if (targetByKey is null || !targetByKey.TryGetValue(c1Key, out var c1Target))
                continue;

            float c1CurrentLoss = realCells.TryGetValue(c1Key, out var existingC1Cell) && existingC1Cell.Tiers.Count > 0
                ? existingC1Cell.Tiers.Min(t => t.Loss)
                : (aliasMap.TryGetValue(c1Key, out var c1Al) && c1Al.EvalLoss is { } alLoss ? alLoss : float.PositiveInfinity);

            var exC1ByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
            if (existingC1Cell is not null)
            {
                foreach (var et in existingC1Cell.Tiers)
                {
                    if (!exC1ByKind.TryGetValue(et.Kind, out var cur) || !float.IsFinite(cur.Loss) || cur.Loss <= 0f || (float.IsFinite(et.Loss) && et.Loss > 0f && et.Loss < cur.Loss))
                        exC1ByKind[et.Kind] = et;
                }
            }

            var evaluatedRelocatedTiers = new List<SidFontTier>();
            foreach (var t in bCell.Tiers)
            {
                if (t.Layers.Count == 0)
                    continue;
                float tierLoss = EvalTierLossCached(
                    entry.Id, c1Key, t, c1Target.Refs, c1Target.Samples,
                    sampleRate, is6581, multispeed, exactLossCache);
                if (float.IsFinite(tierLoss) && tierLoss > 0f)
                {
                    if (!SidFontCascadeSync.IsPlausibleNewBackport(t, t with { Loss = tierLoss }))
                        continue;
                    bool hasExC1 = exC1ByKind.TryGetValue(t.Kind, out var exC1Tier);
                    var (mLoud, mDelta, mCorr, mQp) = MeasureTierMetricsForTarget(t, c1Target, sampleRate, is6581, multispeed);
                    if (mQp is null || SidFontQualityGate.HasCriticalDefect(mQp))
                        continue;
                    var relocatedCand = t with
                    {
                        Loss = tierLoss,
                        Origin = SidFontTierOrigins.Inherited,
                        SourceMultispeed = t.SourceMultispeed,
                        LossBreakdown = null,
                        LoudnessDb = mLoud,
                        SpecDeltaDb = mDelta,
                        SpecCorr2D = mCorr,
                        CrossEvalMatrix = null,
                        QualityProfile = mQp,
                    };
                    if (hasExC1 && !SidFontQualityGate.ShouldReplaceTier(exC1Tier!, relocatedCand))
                        continue;
                    evaluatedRelocatedTiers.Add(relocatedCand);
                }
            }
            if (evaluatedRelocatedTiers.Count == 0)
                continue;
            float relocatedBestLoss = evaluatedRelocatedTiers.Min(t => t.Loss);
            if (!float.IsFinite(c1CurrentLoss) && !float.IsInfinity(c1CurrentLoss))
                c1CurrentLoss = float.PositiveInfinity;
            if (!float.IsInfinity(c1CurrentLoss) && relocatedBestLoss >= c1CurrentLoss - 1e-4f)
                continue;

            if (existingC1Cell is not null)
                evaluatedRelocatedTiers.AddRange(existingC1Cell.Tiers.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f));
            var relocatedTiers = SidFontArchive.ParetoPruneTiers(evaluatedRelocatedTiers);
            if (relocatedTiers.Count == 0)
                continue;

            var relocatedBestTier = relocatedTiers
                .OrderBy(SidFontQualityGate.ComputeCompositeScore)
                .ThenBy(t => t.Loss)
                .First();
            var relocatedCell = existingC1Cell is not null
                ? existingC1Cell with
                {
                    TotalRestarts = Math.Max(existingC1Cell.TotalRestarts, bCell.TotalRestarts),
                    LoudnessDb = relocatedBestTier.LoudnessDb ?? existingC1Cell.LoudnessDb,
                    Tiers = relocatedTiers,
                }
                : bCell with
                {
                    Register = cReg,
                    Duration = cDur,
                    VelocityBand = cVel,
                    Articulation = cArt,
                    VisualId = null,
                    LoudnessDb = relocatedBestTier.LoudnessDb ?? 0f,
                    Tiers = relocatedTiers,
                };

            realCells.Remove(bKey);
            realCells[c1Key] = relocatedCell;
            aliasMap.Remove(c1Key);
            relocatedOriginalTo[bKey] = c1Key;

            // Only redirect genuine dependents of bKey to c1Key (never independent matrix fallback candidates)
            foreach (var dk in dependentKeys)
            {
                if (string.Equals(dk, c1Key, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (bestUpgradeForTarget.TryGetValue(dk, out var dw))
                    bestUpgradeForTarget[dk] = dw with { SrcKey = c1Key };
                if (aliasMap.TryGetValue(dk, out var dAl))
                    aliasMap[dk] = dAl with { Target = c1Key };
            }

            aliasMap[bKey] = new SidFontCellAlias
            {
                Target = finalSrcForB,
                Reason = "cross_eval_upgrade",
                EvalLoss = wB.ExactLoss,
                DeltaLoss = wB.ExactLoss - wB.SrcTier.Loss,
                TotalRestarts = bCell.TotalRestarts,
            };
            onMutation?.Invoke(new SidFontMutationEvent(
                DateTime.UtcNow, entry.Id, entry.Name, bKey,
                SidFontMutationKind.CrossEvalRelocation, $"{finalSrcForB} (reloc->{c1Key})",
                bBestTier?.Loss, wB.ExactLoss,
                $"Relocation: {bKey} -> {finalSrcForB}, Original -> {c1Key}",
                BuildTierDiffs(bCell.Tiers, relocatedTiers)));
            anyChange = true;
        }

        var protectedAsSource = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in aliasMap)
            protectedAsSource.Add(ResolveRelocatedKey(relocatedOriginalTo, kv.Value.Target));
        foreach (var (_, w) in bestUpgradeForTarget)
            protectedAsSource.Add(ResolveRelocatedKey(relocatedOriginalTo, w.SrcKey));

        foreach (var (targetKey, w) in bestUpgradeForTarget)
        {
            if (relocatedOriginalTo.ContainsKey(targetKey) || relocatedOriginalTo.ContainsValue(targetKey))
                continue;
            if (!candidateTargets.TryGetValue(targetKey, out var info))
                continue;
            string srcKey = ResolveRelocatedKey(relocatedOriginalTo, w.SrcKey);
            if (!realCells.TryGetValue(srcKey, out var srcCell) || string.Equals(srcKey, targetKey, StringComparison.OrdinalIgnoreCase))
                continue;

            if (info.IsReal && realCells.TryGetValue(targetKey, out var rc))
            {
                bool rcHas1Sid = rc.Tiers.Any(t => t.Chips.Count <= 1 && t.Layers.Count > 0);
                bool srcHas1Sid = srcCell.Tiers.Any(t => t.Chips.Count <= 1 && t.Layers.Count > 0);
                bool canReplaceWithAlias = !protectedAsSource.Contains(targetKey) && (!rcHas1Sid || srcHas1Sid);

                CrossEvalTarget? ceTarget = null;
                targetByKey?.TryGetValue(targetKey, out ceTarget);

                // Compare per tier Kind so a better Cross-SID 2V/3V from srcCell never destroys a better 1V/Compact tier on rc.
                var existingByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
                foreach (var rt in rc.Tiers)
                {
                    if (!existingByKind.TryGetValue(rt.Kind, out var cur)
                        || !float.IsFinite(cur.Loss)
                        || cur.Loss <= 0f
                        || (float.IsFinite(rt.Loss) && rt.Loss > 0f && rt.Loss < cur.Loss))
                        existingByKind[rt.Kind] = rt;
                }

                var inheritedCandidates = new List<SidFontTier>();
                bool srcBeatsOrMatchesAllExisting = true;
                bool anyTierImproved = false;

                if (ceTarget is not null)
                {
                    bool p3Sustaining = SidFontCellKey.TryParse(targetKey, out _, out string p3Dur, out _, out _)
                        && IsSustainingDuration(p3Dur);
                    var srcBestByKind = new Dictionary<string, (SidFontTier Tier, float Loss)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var st in srcCell.Tiers)
                    {
                        if (st.Layers.Count == 0)
                            continue;
                        if (p3Sustaining
                            && string.Equals(srcCell.Duration, "short", StringComparison.OrdinalIgnoreCase)
                            && IsTierZeroSustain(st)
                            && (!existingByKind.TryGetValue(st.Kind, out var exTier) || !IsTierZeroSustain(exTier)))
                        {
                            continue;
                        }
                        float stLoss = EvalTierLossCached(
                            entry.Id, targetKey, st, ceTarget.Refs, ceTarget.Samples,
                            sampleRate, is6581, multispeed, exactLossCache);
                        if (!float.IsFinite(stLoss) || stLoss <= 0f)
                            continue;
                        if (!srcBestByKind.TryGetValue(st.Kind, out var prev) || stLoss < prev.Loss)
                            srcBestByKind[st.Kind] = (st, stLoss);
                    }

                    foreach (var (kind, curTier) in existingByKind)
                    {
                        if (!srcBestByKind.TryGetValue(kind, out var sBest) || sBest.Loss > curTier.Loss + 1e-4f)
                        {
                            srcBeatsOrMatchesAllExisting = false;
                            break;
                        }
                        if (!SidFontCascadeSync.IsPlausibleNewBackport(sBest.Tier, sBest.Tier with { Loss = sBest.Loss })
                            || (sBest.Tier.QualityProfile is { } sbQp && SidFontQualityGate.HasCriticalDefect(sbQp)))
                        {
                            srcBeatsOrMatchesAllExisting = false;
                            break;
                        }
                    }

                    foreach (var (kind, (st, stLoss)) in srcBestByKind)
                    {
                        bool hasCur = existingByKind.TryGetValue(kind, out var curTier);
                        bool curValid = hasCur && float.IsFinite(curTier!.Loss) && curTier.Loss > 0f;
                        bool inTieBand = curValid && stLoss >= curTier!.Loss - 1e-4f && stLoss <= curTier.Loss + 1e-4f;
                        if (curValid && stLoss > curTier!.Loss + 1e-4f)
                            continue;
                        if (!SidFontCascadeSync.IsPlausibleNewBackport(st, st with { Loss = stLoss }))
                        {
                            srcBeatsOrMatchesAllExisting = false;
                            continue;
                        }
                        var (mLoud, mDelta, mCorr, mQp) = MeasureTierMetricsForTarget(st, ceTarget, sampleRate, is6581, multispeed);
                        if (mQp is null || SidFontQualityGate.HasCriticalDefect(mQp))
                        {
                            srcBeatsOrMatchesAllExisting = false;
                            continue;
                        }
                        if (inTieBand)
                        {
                            var tieCand = st with { Loss = stLoss, QualityProfile = mQp };
                            if (!SidFontQualityGate.ShouldReplaceTier(curTier, tieCand))
                                srcBeatsOrMatchesAllExisting = false;
                            continue;
                        }
                        var candidate = st with
                        {
                            Loss = stLoss,
                            Origin = SidFontTierOrigins.Inherited,
                            SourceMultispeed = st.SourceMultispeed,
                            LossBreakdown = null,
                            LoudnessDb = mLoud,
                            SpecDeltaDb = mDelta,
                            SpecCorr2D = mCorr,
                            CrossEvalMatrix = null,
                            QualityProfile = mQp,
                        };
                        if (hasCur && !SidFontQualityGate.ShouldReplaceTier(curTier!, candidate))
                        {
                            srcBeatsOrMatchesAllExisting = false;
                            continue;
                        }
                        inheritedCandidates.Add(candidate);
                        anyTierImproved = true;
                    }
                }
                else
                {
                    srcBeatsOrMatchesAllExisting = false;
                }

                if (canReplaceWithAlias && srcBeatsOrMatchesAllExisting && anyTierImproved)
                {
                    aliasMap[targetKey] = new SidFontCellAlias
                    {
                        Target = srcKey,
                        Reason = "cross_eval_upgrade",
                        EvalLoss = w.ExactLoss,
                        DeltaLoss = w.ExactLoss - w.SrcTier.Loss,
                        TotalRestarts = rc.TotalRestarts,
                    };
                    realCells.Remove(targetKey);
                    onMutation?.Invoke(new SidFontMutationEvent(
                        DateTime.UtcNow, entry.Id, entry.Name, targetKey,
                        SidFontMutationKind.CrossEvalAlias, srcKey,
                        info.CurrentLoss, w.ExactLoss,
                        $"Voll-Alias -> {srcKey} ({info.CurrentLoss:F3} -> {w.ExactLoss:F3})",
                        []));
                    anyChange = true;
                }
                else if (anyTierImproved)
                {
                    var mergedByKind = new Dictionary<string, SidFontTier>(existingByKind, StringComparer.OrdinalIgnoreCase);
                    var inhKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var inh in inheritedCandidates)
                    {
                        mergedByKind[inh.Kind] = inh;
                        inhKinds.Add(inh.Kind);
                    }
                    var prunedMerged = SidFontArchive.ParetoPruneTiers(mergedByKind.Values.ToList());
                    if (prunedMerged.Count > 0)
                    {
                        realCells[targetKey] = rc with { Tiers = prunedMerged };
                        float afterBest = prunedMerged.Min(t => t.Loss);
                        onMutation?.Invoke(new SidFontMutationEvent(
                            DateTime.UtcNow, entry.Id, entry.Name, targetKey,
                            SidFontMutationKind.CrossEvalTierSplit, srcKey,
                            info.CurrentLoss, afterBest,
                            $"Tier-Split von {srcKey} ({string.Join(", ", inhKinds)})",
                            BuildTierDiffs(rc.Tiers, prunedMerged, inhKinds)));
                        anyChange = true;
                    }
                }
                continue;
            }

            if (info.IsReal)
                continue;

            bool isMissing = info.Alias is null;
            string reason = isMissing ? "cross_eval_fill" : "cross_eval_upgrade";
            aliasMap[targetKey] = info.Alias is not null
                ? info.Alias with
                {
                    Target = srcKey,
                    Reason = reason,
                    EvalLoss = w.ExactLoss,
                    DeltaLoss = w.ExactLoss - w.SrcTier.Loss,
                }
                : new SidFontCellAlias
                {
                    Target = srcKey,
                    Reason = reason,
                    EvalLoss = w.ExactLoss,
                    DeltaLoss = w.ExactLoss - w.SrcTier.Loss,
                    TotalRestarts = 0,
                };
            onMutation?.Invoke(new SidFontMutationEvent(
                DateTime.UtcNow, entry.Id, entry.Name, targetKey,
                SidFontMutationKind.CrossEvalAlias, srcKey,
                float.IsInfinity(info.CurrentLoss) ? null : info.CurrentLoss, w.ExactLoss,
                isMissing ? $"Alias gefüllt -> {srcKey} ({w.ExactLoss:F3})" : $"Alias umgebogen -> {srcKey} ({info.CurrentLoss:F3} -> {w.ExactLoss:F3})",
                []));
            anyChange = true;
        }

        if (!anyChange)
            return null;

        return entry with
        {
            Cells = realCells.Values.ToList(),
            Aliases = aliasMap.Count > 0 ? aliasMap : null,
        };
    }

    private static int GetCrossEntrySubfamilyId(int gmProg) => gmProg switch
    {
        >= 0 and <= 3 => 1,    // Acoustic / Honky-Tonk Pianos
        4 or 5 => 2,           // Electric Pianos
        6 or 7 => 3,           // Harpsichord / Clavinet
        >= 9 and <= 14 => 4,   // Mallet / Bell Chromatic Perc
        >= 16 and <= 20 => 5,  // Organs
        >= 21 and <= 23 => 6,  // Accordion / Harmonica
        24 or 25 => 7,         // Acoustic Guitars
        >= 26 and <= 28 => 8,  // Clean/Jazz/Muted Electric Guitars
        29 or 30 => 9,         // Overdrive / Distortion Guitars
        >= 32 and <= 34 => 10, // Acoustic / Finger / Pick Bass
        36 or 37 => 11,        // Slap Bass
        38 or 39 => 12,        // Synth Bass
        >= 40 and <= 43 => 13, // Bowed Solo Strings
        >= 48 and <= 51 => 14, // String Ensembles / Synth Strings
        >= 52 and <= 54 => 15, // Choir / Voice
        >= 56 and <= 61 => 16, // Brass Section
        62 or 63 => 17,        // Synth Brass
        >= 64 and <= 67 => 18, // Saxophones
        >= 68 and <= 71 => 19, // Reeds (Oboe/Bassoon/Clarinet)
        >= 72 and <= 75 => 20, // Flutes / Recorder / Pan Flute
        80 or 81 => 21,        // Synth Leads (Square / Saw)
        >= 88 and <= 95 => 22, // Synth Pads
        _ => -1,
    };

    private static bool AreEntriesRelatedForInheritance(SidFontEntry target, SidFontEntry candidate)
    {
        if (string.Equals(target.Id, candidate.Id, StringComparison.Ordinal))
            return false;
        if (target.SimilarIds is { Count: > 0 } sim && sim.Contains(candidate.Id, StringComparer.OrdinalIgnoreCase))
            return true;
        if (target.GmProgram is int tProg && candidate.GmProgram is int cProg)
        {
            int tFam = GetCrossEntrySubfamilyId(tProg);
            return tFam >= 0 && tFam == GetCrossEntrySubfamilyId(cProg);
        }
        if (target.ComboLayers is { Count: >= 2 } tLayers)
        {
            if (candidate.GmProgram is int cg)
                return tLayers.Any(l => Math.Clamp(l.Program, 0, 127) == cg);
            if (candidate.ComboLayers is { Count: >= 2 } cLayers)
                return tLayers.Any(tl => cLayers.Any(cl => Math.Clamp(cl.Program, 0, 127) == Math.Clamp(tl.Program, 0, 127)));
        }
        return false;
    }

    private List<string> ApplyCrossEntryTierInheritance(BuildRunContext ctx, IReadOnlySet<string>? dirtyEntryIds = null)
    {
        if (dirtyEntryIds is { Count: 0 })
            return [];

        Dictionary<string, SidFontEntry> snapshotMap;
        IReadOnlyList<SidFontVisualRecord>? visualsSnap;
        lock (ctx.Sync)
        {
            snapshotMap = new Dictionary<string, SidFontEntry>(ctx.EntryMap, StringComparer.Ordinal);
            visualsSnap = ctx.Visuals.Count > 0 ? ctx.Visuals.ToArray() : null;
        }
        if (snapshotMap.Count < 2)
            return [];

        var melodicEntries = snapshotMap.Values
            .Where(e => !e.UserLocked && (e.GmProgram is int || e.ComboLayers is { Count: >= 2 }))
            .ToList();
        if (melodicEntries.Count < 2)
            return [];

        var updatedIds = new ConcurrentBag<string>();
        Parallel.ForEach(
            melodicEntries,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount) },
            targetEntry =>
            {
                var related = new List<SidFontEntry>();
                foreach (var candEntry in snapshotMap.Values)
                {
                    if ((candEntry.GmProgram is int || candEntry.ComboLayers is { Count: >= 2 })
                        && AreEntriesRelatedForInheritance(targetEntry, candEntry))
                    {
                        related.Add(candEntry);
                    }
                }
                if (related.Count == 0)
                    return;

                if (dirtyEntryIds is not null
                    && !dirtyEntryIds.Contains(targetEntry.Id)
                    && !related.Any(r => dirtyEntryIds.Contains(r.Id)))
                {
                    return;
                }

                int tProg = targetEntry.GmProgram ?? Math.Clamp(targetEntry.ComboLayers![0].Program, 0, 127);
                int[]? tAnchors = targetEntry.RegisterAnchors;
                int[]? tKeyRange = targetEntry.KeyRange;
                List<CrossEvalTarget> ceTargets = ctx.CrossEvalTargetsCache.GetOrAdd(
                    targetEntry.Id,
                    _ => new Lazy<List<CrossEvalTarget>>(
                        () => BuildCrossEvalTargets(tProg, targetEntry.ComboLayers, ctx.Sf2Path, ctx.SampleRate, null, tAnchors, tKeyRange),
                        LazyThreadSafetyMode.ExecutionAndPublication)).Value;

                var ceByKey = new Dictionary<string, CrossEvalTarget>(StringComparer.OrdinalIgnoreCase);
                foreach (var ct in ceTargets)
                {
                    ceByKey[ct.RetrigKey] = ct;
                    ceByKey[ct.LegatoKey] = ct;
                }

                // Index related cells by normalized cellKey for O(1) lookup
                var relatedCellsByKey = new Dictionary<string, List<SidFontCell>>(StringComparer.OrdinalIgnoreCase);
                foreach (var rel in related)
                {
                    foreach (var rc in rel.Cells)
                    {
                        if (rc.Tiers.Count == 0)
                            continue;
                        string rKey = SidFontCellKey.Format(rc.Register, rc.Duration, rc.VelocityBand, rc.Articulation);
                        if (!relatedCellsByKey.TryGetValue(rKey, out var rList))
                        {
                            rList = [];
                            relatedCellsByKey[rKey] = rList;
                        }
                        rList.Add(rc);
                    }
                }
                if (relatedCellsByKey.Count == 0)
                    return;

                var updatedCells = new List<SidFontCell>(targetEntry.Cells);
                var updatedAliases = targetEntry.Aliases is not null
                    ? new Dictionary<string, SidFontCellAlias>(targetEntry.Aliases, StringComparer.OrdinalIgnoreCase)
                    : null;
                bool entryChanged = false;

                // 1. Check real cells in targetEntry
                for (int ci = 0; ci < updatedCells.Count; ci++)
                {
                    var cell = updatedCells[ci];
                    if (cell.Tiers.Count == 0)
                        continue;
                    string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
                    if (!relatedCellsByKey.TryGetValue(cellKey, out var relCells) || !ceByKey.TryGetValue(cellKey, out var ceTarget))
                        continue;

                    var existingByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
                    float currentBestLoss = float.PositiveInfinity;
                    foreach (var t in cell.Tiers)
                    {
                        if (t.Loss < currentBestLoss)
                            currentBestLoss = t.Loss;
                        if (!existingByKind.TryGetValue(t.Kind, out var cur) || !float.IsFinite(cur.Loss) || cur.Loss <= 0f || (float.IsFinite(t.Loss) && t.Loss > 0f && t.Loss < cur.Loss))
                            existingByKind[t.Kind] = t;
                    }

                    // 1-pitch center screen first, then exact 3-pitch eval for promising candidates
                    int midIdx = ceTarget.Refs.Length / 2;
                    float[][] midRef = [ceTarget.Refs[midIdx]];
                    NativeNoteSample[] midSample = [ceTarget.Samples[midIdx]];
                    var screenList = new List<(SidFontTier Tier, float ScreenLoss)>();
                    foreach (var rc in relCells)
                    {
                        foreach (var st in rc.Tiers)
                        {
                            if (st.Layers.Count == 0)
                                continue;
                            float threshold = existingByKind.TryGetValue(st.Kind, out var curKindTier)
                                ? curKindTier.Loss + 0.03f
                                : currentBestLoss + 0.03f;
                            float sl = EvalMelodicTierLossEx(
                                midRef, midSample, st,
                                ctx.SampleRate, ctx.Is6581, ctx.Multispeed, ResolveTierVoicesMode(st.Kind),
                                enableAaDecimation: 1, enableOnsetAlign: 1);
                            if (float.IsFinite(sl) && sl >= 0f && sl <= threshold)
                                screenList.Add((st, sl));
                        }
                    }
                    if (screenList.Count == 0)
                        continue;
                    screenList.Sort((a, b) => a.ScreenLoss.CompareTo(b.ScreenLoss));

                    var bestInheritedByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
                    int evalLimit = Math.Min(screenList.Count, 8);
                    for (int si = 0; si < evalLimit; si++)
                    {
                        var st = screenList[si].Tier;
                        float exactLoss = EvalTierLossCached(
                            targetEntry.Id, cellKey, st, ceTarget.Refs, ceTarget.Samples,
                            ctx.SampleRate, ctx.Is6581, ctx.Multispeed, ctx.CrossEvalExactLossCache);
                        if (!float.IsFinite(exactLoss) || exactLoss <= 0f)
                            continue;
                        bool hasCurKind = existingByKind.TryGetValue(st.Kind, out var curKindTier);
                        float compareLoss = hasCurKind ? curKindTier!.Loss : currentBestLoss;
                        if (exactLoss < compareLoss - 1e-4f)
                        {
                            if (!SidFontCascadeSync.IsPlausibleNewBackport(st, st with { Loss = exactLoss }))
                                continue;
                            var (mLoud, mDelta, mCorr, mQp) = MeasureTierMetricsForTarget(st, ceTarget, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                            if (mQp is null || SidFontQualityGate.HasCriticalDefect(mQp))
                                continue;
                            var candidate = st with
                            {
                                Loss = exactLoss,
                                Origin = SidFontTierOrigins.Inherited,
                                SourceMultispeed = st.SourceMultispeed,
                                LossBreakdown = null,
                                LoudnessDb = mLoud,
                                SpecDeltaDb = mDelta,
                                SpecCorr2D = mCorr,
                                CrossEvalMatrix = null,
                                QualityProfile = mQp,
                            };
                            if (hasCurKind && !SidFontQualityGate.ShouldReplaceTier(curKindTier!, candidate))
                                continue;
                            if (!bestInheritedByKind.TryGetValue(st.Kind, out var prevInh)
                                || SidFontQualityGate.ComputeCompositeScore(candidate) < SidFontQualityGate.ComputeCompositeScore(prevInh))
                            {
                                bestInheritedByKind[st.Kind] = candidate;
                            }
                        }
                    }

                    if (bestInheritedByKind.Count > 0)
                    {
                        var mergedByKind = new Dictionary<string, SidFontTier>(existingByKind, StringComparer.OrdinalIgnoreCase);
                        var inhKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var (kind, inhTier) in bestInheritedByKind)
                        {
                            mergedByKind[kind] = inhTier;
                            inhKinds.Add(kind);
                        }
                        var pruned = SidFontArchive.ParetoPruneTiers(mergedByKind.Values.ToList());
                        if (pruned.Count > 0)
                        {
                            updatedCells[ci] = cell with { Tiers = pruned };
                            float afterBest = pruned.Min(t => t.Loss);
                            OnMutation?.Invoke(new SidFontMutationEvent(
                                DateTime.UtcNow, targetEntry.Id, targetEntry.Name, cellKey,
                                SidFontMutationKind.CrossEntryInherited, "family",
                                currentBestLoss, afterBest,
                                $"Cross-Entry Erbe ({string.Join(", ", inhKinds)})",
                                BuildTierDiffs(cell.Tiers, pruned, inhKinds)));
                            entryChanged = true;
                        }
                    }
                }

                // 2. Check non-silent aliases in targetEntry: promote to real cell if a related entry beats alias EvalLoss
                if (updatedAliases is { Count: > 0 })
                {
                    foreach (var (aliasKey, alias) in updatedAliases.ToList())
                    {
                        if (alias.IsSilentProbe)
                            continue;
                        if (!SidFontCellKey.TryParse(aliasKey, out string aReg, out string aDur, out string aVel, out string aArt))
                            continue;
                        if (!relatedCellsByKey.TryGetValue(aliasKey, out var relCells) || !ceByKey.TryGetValue(aliasKey, out var ceTarget))
                            continue;

                        float curAliasLoss = alias.EvalLoss ?? float.PositiveInfinity;
                        int midIdx = ceTarget.Refs.Length / 2;
                        float[][] midRef = [ceTarget.Refs[midIdx]];
                        NativeNoteSample[] midSample = [ceTarget.Samples[midIdx]];
                        var screenList = new List<(SidFontTier Tier, float ScreenLoss)>();
                        foreach (var rc in relCells)
                        {
                            foreach (var st in rc.Tiers)
                            {
                                if (st.Layers.Count == 0)
                                    continue;
                                float sl = EvalMelodicTierLossEx(
                                    midRef, midSample, st,
                                    ctx.SampleRate, ctx.Is6581, ctx.Multispeed, ResolveTierVoicesMode(st.Kind),
                                    enableAaDecimation: 1, enableOnsetAlign: 1);
                                if (float.IsFinite(sl) && sl >= 0f && sl <= curAliasLoss + 0.03f)
                                    screenList.Add((st, sl));
                            }
                        }
                        if (screenList.Count == 0)
                            continue;
                        screenList.Sort((a, b) => a.ScreenLoss.CompareTo(b.ScreenLoss));

                        var bestByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
                        int evalLimit = Math.Min(screenList.Count, 6);
                        for (int si = 0; si < evalLimit; si++)
                        {
                            var st = screenList[si].Tier;
                            float exactLoss = EvalTierLossCached(
                                targetEntry.Id, aliasKey, st, ceTarget.Refs, ceTarget.Samples,
                                ctx.SampleRate, ctx.Is6581, ctx.Multispeed, ctx.CrossEvalExactLossCache);
                            if (float.IsFinite(exactLoss) && exactLoss > 0f && exactLoss < curAliasLoss - 1e-4f)
                            {
                                if (!SidFontCascadeSync.IsPlausibleNewBackport(st, st with { Loss = exactLoss }))
                                    continue;
                                var (mLoud, mDelta, mCorr, mQp) = MeasureTierMetricsForTarget(st, ceTarget, ctx.SampleRate, ctx.Is6581, ctx.Multispeed);
                                if (mQp is null || SidFontQualityGate.HasCriticalDefect(mQp))
                                    continue;
                                var candidate = st with
                                {
                                    Loss = exactLoss,
                                    Origin = SidFontTierOrigins.Inherited,
                                    SourceMultispeed = st.SourceMultispeed,
                                    LossBreakdown = null,
                                    LoudnessDb = mLoud,
                                    SpecDeltaDb = mDelta,
                                    SpecCorr2D = mCorr,
                                    CrossEvalMatrix = null,
                                    QualityProfile = mQp,
                                };
                                if (!bestByKind.TryGetValue(st.Kind, out var prev)
                                    || SidFontQualityGate.ComputeCompositeScore(candidate) < SidFontQualityGate.ComputeCompositeScore(prev))
                                {
                                    bestByKind[st.Kind] = candidate;
                                }
                            }
                        }

                        if (bestByKind.Count > 0)
                        {
                            var promotedTiers = SidFontArchive.ParetoPruneTiers(bestByKind.Values.ToList());
                            if (promotedTiers.Count > 0)
                            {
                                updatedCells.Add(new SidFontCell
                                {
                                    Register = aReg,
                                    Duration = aDur,
                                    VelocityBand = aVel,
                                    Articulation = aArt,
                                    Tiers = promotedTiers,
                                    TotalRestarts = alias.TotalRestarts,
                                });
                                updatedAliases.Remove(aliasKey);
                                float afterBest = promotedTiers.Min(t => t.Loss);
                                OnMutation?.Invoke(new SidFontMutationEvent(
                                    DateTime.UtcNow, targetEntry.Id, targetEntry.Name, aliasKey,
                                    SidFontMutationKind.CrossEntryInherited, alias.Target,
                                    alias.EvalLoss, afterBest,
                                    $"Alias -> Cross-Entry Zelle ({afterBest:F3})",
                                    BuildTierDiffs(null, promotedTiers, promotedTiers.Select(t => t.Kind).ToHashSet(StringComparer.OrdinalIgnoreCase))));
                                entryChanged = true;
                            }
                        }
                    }
                }

                if (!entryChanged)
                    return;

                var updatedEntry = targetEntry with
                {
                    Cells = updatedCells,
                    Aliases = updatedAliases is { Count: > 0 } ? updatedAliases : null,
                    UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                };
                lock (ctx.Sync)
                {
                    ctx.EntryMap[targetEntry.Id] = updatedEntry;
                    ctx.EntryVersions.AddOrUpdate(targetEntry.Id, 1, (_, v) => v + 1);
                }
                updatedIds.Add(targetEntry.Id);
                OnEntryUpdated?.Invoke(ctx.OutPath, updatedEntry, visualsSnap);
            });

        return updatedIds.Distinct(StringComparer.Ordinal).ToList();
    }
}
