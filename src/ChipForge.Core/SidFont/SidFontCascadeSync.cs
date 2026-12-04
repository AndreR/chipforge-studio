using System.Globalization;

namespace ChipForge.Core.SidFont;

public sealed record SidFontCascadeSyncStats(
    int SourceMultispeed,
    int TargetMultispeed,
    int ImportedNewTiers,
    int UpdatedInheritedTiers,
    int ReplacedNativeWithBetterTiers,
    int SkippedUnchangedTiers,
    int KeptBetterExistingTiers,
    int SkippedLockedEntries);

public sealed record SidFontCascadeSyncResult(
    SidFontFile File,
    SidFontCascadeSyncStats Stats);

/// <summary>
/// Tick-rescales and incrementally synchronizes <c>.sidfont</c> tiers from a lower multispeed
/// base pack (e.g. <c>1x</c>) into a higher multispeed target pack (e.g. <c>2x</c> or <c>4x</c>),
/// tracking per-tier provenance (<see cref="SidFontTier.Origin"/>, <see cref="SidFontTier.SourceMultispeed"/>,
/// <see cref="SidFontTier.SourceUpdatedUtc"/>) and enforcing monotonic Better-Wins quality rules.
/// </summary>
public static class SidFontCascadeSync
{
    public static (byte Hr, byte NoHr) ComputePhysicalGateTimers(int multispeed)
    {
        int ms = Math.Max(0, multispeed);
        double fps = 50.0 * (ms == 0 ? 0.5 : Math.Max(1, ms));
        byte gtHr = (byte)Math.Clamp((int)Math.Ceiling(0.034 * fps), 2, 0x3F);
        byte gtNoHr = (byte)(0x80 | Math.Min(gtHr, (byte)0x0F));
        return (gtHr, gtNoHr);
    }

    public static SidFontGenomeData ScaleGenomeForMultispeed(
        SidFontGenomeData genome,
        int sourceMultispeed,
        int targetMultispeed)
    {
        ArgumentNullException.ThrowIfNull(genome);
        int ratio = ValidateRatio(sourceMultispeed, targetMultispeed);
        if (ratio == 1)
            return genome;

        var (srcHr, srcNoHr) = ComputePhysicalGateTimers(sourceMultispeed);
        var (dstHr, dstNoHr) = ComputePhysicalGateTimers(targetMultispeed);
        byte scaledGateTimer = genome.GateTimer switch
        {
            var gt when gt == srcHr => dstHr,
            var gt when gt == srcNoHr => dstNoHr,
            var gt when (gt & 0x80) != 0 => (byte)(0x80 | Math.Clamp((gt & 0x7F) * ratio, 2, 0x0F)),
            var gt => (byte)Math.Clamp(gt * ratio, 2, 0x3F),
        };

        var (scaledWt, scaledWtLoop) = ScaleWavetable(genome.WtRows, genome.WtLoop, ratio);

        byte scaledVibDelay = genome.VibDelay > 0
            ? (byte)Math.Clamp(genome.VibDelay * ratio, 1, 255)
            : (byte)0;
        byte scaledVibCmp = (genome.HasVib != 0 || genome.VibDelay > 0)
            ? (byte)Math.Clamp((genome.VibCmp & 0x7F) * ratio, 1, 127)
            : genome.VibCmp;
        int shiftBoost = ratio >= 4 ? 2 : 1;
        byte scaledVibShift = (genome.HasVib != 0 || genome.VibDelay > 0)
            ? (byte)Math.Clamp(genome.VibShift + shiftBoost, 0, 7)
            : genome.VibShift;

        byte scaledPtAttTicks = genome.PtAttTicks > 0
            ? (byte)Math.Clamp(genome.PtAttTicks * ratio, 1, 127)
            : (byte)0;
        sbyte scaledPtAttDelta = ScaleSignedStep(genome.PtAttDelta, ratio);

        byte scaledPtLfoTicks = genome.PtLfoTicks > 0
            ? (byte)Math.Clamp(genome.PtLfoTicks * ratio, 1, 127)
            : (byte)0;
        byte scaledPtLfoSpeed = genome.PtLfoSpeed > 0
            ? (byte)Math.Max(1, genome.PtLfoSpeed / ratio)
            : (byte)0;

        int scaledDurRows = genome.DurRows > 0
            ? genome.DurRows * ratio
            : genome.DurRows;

        return genome with
        {
            GateTimer = scaledGateTimer,
            WtRows = scaledWt,
            WtLoop = scaledWtLoop,
            VibDelay = scaledVibDelay,
            VibCmp = scaledVibCmp,
            VibShift = scaledVibShift,
            PtAttTicks = scaledPtAttTicks,
            PtAttDelta = scaledPtAttDelta,
            PtLfoTicks = scaledPtLfoTicks,
            PtLfoSpeed = scaledPtLfoSpeed,
            DurRows = scaledDurRows,
        };
    }

    public static SidFontFilterData ScaleFilterForMultispeed(
        SidFontFilterData filter,
        int sourceMultispeed,
        int targetMultispeed)
    {
        ArgumentNullException.ThrowIfNull(filter);
        int ratio = ValidateRatio(sourceMultispeed, targetMultispeed);
        if (ratio == 1 || filter.Enabled == 0)
            return filter;

        return filter with
        {
            EnvTicks = filter.EnvTicks > 0 ? (byte)Math.Clamp(filter.EnvTicks * ratio, 1, 127) : (byte)0,
            EnvStep = ScaleSignedStep(filter.EnvStep, ratio),
            EnvDelta = ScaleSignedStep(filter.EnvDelta, ratio),
            LfoTicks = filter.LfoTicks > 0 ? (byte)Math.Clamp(filter.LfoTicks * ratio, 1, 127) : (byte)0,
            LfoSpeed = filter.LfoSpeed > 0 ? (byte)Math.Max(1, filter.LfoSpeed / ratio) : (byte)0,
            Stage2Delay = filter.Stage2Delay > 0 ? (byte)Math.Clamp(filter.Stage2Delay * ratio, 1, 32) : (byte)0,
        };
    }

    public static SidFontLayer ScaleLayerForMultispeed(
        SidFontLayer layer,
        int sourceMultispeed,
        int targetMultispeed)
    {
        ArgumentNullException.ThrowIfNull(layer);
        int ratio = ValidateRatio(sourceMultispeed, targetMultispeed);
        if (ratio == 1)
            return layer;

        var nativeG = layer.ResolveGenome();
        var structuredG = layer.Genome ?? SidFontGenomeData.FromNative(in nativeG);
        var scaledG = ScaleGenomeForMultispeed(structuredG, sourceMultispeed, targetMultispeed);

        var nativeF = layer.ResolveFilter();
        SidFontFilterData? scaledF = layer.Filter is { Enabled: > 0 } sf
            ? ScaleFilterForMultispeed(sf, sourceMultispeed, targetMultispeed)
            : (nativeF.FiltEnabled != 0
                ? ScaleFilterForMultispeed(SidFontFilterData.FromNative(in nativeF), sourceMultispeed, targetMultispeed)
                : null);

        var rescaledNativeG = scaledG.ToNative();
        var rescaledNativeF = scaledF is not null ? scaledF.ToNative() : default;
        return SidFontLayer.FromNative(in rescaledNativeG, in rescaledNativeF, layer.Chip, layer.DetuneCents, layer.LayerVol);
    }

    public static SidFontCascadeSyncResult SyncFromLowerMultispeed(
        SidFontFile sourceFont,
        SidFontFile targetFont,
        Func<SidFontEntry, SidFontCell, SidFontTier, (float Loss, SidFontLossBreakdown? Breakdown)?>? reevaluator = null,
        bool forceReimport = false,
        Action<int, int, string>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFont);
        ArgumentNullException.ThrowIfNull(targetFont);

        int sourceMs = sourceFont.Manifest.Multispeed;
        int targetMs = targetFont.Manifest.Multispeed;
        int ratio = ValidateRatio(sourceMs, targetMs);
        if (ratio <= 1)
            throw new ArgumentException(
                $"Target multispeed ({targetMs}x) must be strictly greater than source multispeed ({sourceMs}x).");

        var workingEntries = new Dictionary<string, (SidFontEntry Entry, SidFontFile VisualSource)>(StringComparer.Ordinal);
        var entryOrder = new List<string>(targetFont.Bank.Entries.Count + sourceFont.Bank.Entries.Count);

        foreach (var entry in targetFont.Bank.Entries)
        {
            if (!workingEntries.ContainsKey(entry.Id))
                entryOrder.Add(entry.Id);
            workingEntries[entry.Id] = (entry, targetFont);
        }

        int importedNew = 0;
        int updatedInherited = 0;
        int replacedNative = 0;
        int skippedUnchanged = 0;
        int keptBetter = 0;
        int skippedLocked = 0;

        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        int totalEntries = sourceFont.Bank.Entries.Count;
        int doneEntries = 0;

        foreach (var srcEntry in sourceFont.Bank.Entries)
        {
            doneEntries++;
            onProgress?.Invoke(doneEntries, totalEntries, srcEntry.Name);
            string? srcUpdatedUtc = !string.IsNullOrWhiteSpace(srcEntry.UpdatedUtc)
                ? srcEntry.UpdatedUtc
                : (!string.IsNullOrWhiteSpace(sourceFont.Manifest.UpdatedUtc) ? sourceFont.Manifest.UpdatedUtc : null);

            if (!workingEntries.TryGetValue(srcEntry.Id, out var targetPair))
            {
                // Entirely new entry imported from lower-speed base font.
                var newCells = new List<SidFontCell>(srcEntry.Cells.Count);
                foreach (var srcCell in srcEntry.Cells)
                {
                    var importedTiers = new List<SidFontTier>(srcCell.Tiers.Count);
                    foreach (var srcTier in srcCell.Tiers)
                    {
                        var candidate = BuildScaledInheritedTier(
                            srcEntry, srcCell, srcTier, sourceMs, targetMs, srcUpdatedUtc, reevaluator);
                        importedTiers.Add(candidate);
                        importedNew++;
                    }

                    newCells.Add(srcCell with
                    {
                        TotalRestarts = 0,
                        Tiers = SidFontArchive.ParetoPruneTiers(importedTiers),
                    });
                }

                var newEntry = srcEntry with
                {
                    Cells = newCells,
                    UpdatedUtc = nowUtc,
                };
                entryOrder.Add(newEntry.Id);
                workingEntries[newEntry.Id] = (newEntry, sourceFont);
                continue;
            }

            var dstEntry = targetPair.Entry;
            if (dstEntry.UserLocked)
            {
                skippedLocked++;
                continue;
            }

            var dstCells = new List<SidFontCell>(dstEntry.Cells);
            bool entryChanged = false;

            foreach (var srcCell in srcEntry.Cells)
            {
                int dstCellIdx = dstCells.FindIndex(c => CellMatches(c, srcCell));
                if (dstCellIdx < 0)
                {
                    var importedTiers = new List<SidFontTier>(srcCell.Tiers.Count);
                    foreach (var srcTier in srcCell.Tiers)
                    {
                        var candidate = BuildScaledInheritedTier(
                            srcEntry, srcCell, srcTier, sourceMs, targetMs, srcUpdatedUtc, reevaluator);
                        importedTiers.Add(candidate);
                        importedNew++;
                    }

                    // Remap VisualId later from sourceFont if dstEntry came from targetFont:
                    // keep VisualId null on newly injected cells when target entry already owns visuals from targetFont
                    // to avoid mismatched visual indices across archives.
                    var cellToAdd = targetPair.VisualSource == sourceFont
                        ? srcCell
                        : srcCell with { VisualId = null };
                    dstCells.Add(cellToAdd with
                    {
                        TotalRestarts = 0,
                        Tiers = SidFontArchive.ParetoPruneTiers(importedTiers),
                    });
                    entryChanged = true;
                    continue;
                }

                var dstCell = dstCells[dstCellIdx];
                var tierByKind = new Dictionary<string, SidFontTier>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in dstCell.Tiers)
                    tierByKind[t.Kind] = t;

                bool cellChanged = false;
                foreach (var srcTier in srcCell.Tiers)
                {
                    tierByKind.TryGetValue(srcTier.Kind, out var existingTier);

                    if (!forceReimport
                        && existingTier is not null
                        && existingTier.SourceMultispeed == sourceMs
                        && IsSourceNotNewer(srcUpdatedUtc, existingTier.SourceUpdatedUtc))
                    {
                        skippedUnchanged++;
                        continue;
                    }

                    var candidate = BuildScaledInheritedTier(
                        srcEntry, srcCell, srcTier, sourceMs, targetMs, srcUpdatedUtc, reevaluator);

                    if (existingTier is null)
                    {
                        tierByKind[candidate.Kind] = candidate;
                        importedNew++;
                        cellChanged = true;
                    }
                    else if (existingTier.IsInherited)
                    {
                        if (candidate.Loss <= existingTier.Loss + 1e-4f || reevaluator is null)
                        {
                            tierByKind[candidate.Kind] = candidate;
                            updatedInherited++;
                            cellChanged = true;
                        }
                        else
                        {
                            keptBetter++;
                        }
                    }
                    else
                    {
                        // Native or inherited_polished: strict Better-Wins protection.
                        if (candidate.Loss < existingTier.Loss - 1e-4f)
                        {
                            tierByKind[candidate.Kind] = candidate;
                            replacedNative++;
                            cellChanged = true;
                        }
                        else
                        {
                            keptBetter++;
                        }
                    }
                }

                if (cellChanged)
                {
                    dstCells[dstCellIdx] = dstCell with
                    {
                        Tiers = SidFontArchive.ParetoPruneTiers(tierByKind.Values),
                    };
                    entryChanged = true;
                }
            }

            if (entryChanged)
            {
                workingEntries[dstEntry.Id] = (
                    dstEntry with
                    {
                        Cells = dstCells,
                        UpdatedUtc = nowUtc,
                    },
                    targetPair.VisualSource);
            }
        }

        var finalEntries = new List<SidFontEntry>(entryOrder.Count);
        var finalVisuals = new List<SidFontVisualRecord>();
        foreach (string id in entryOrder)
        {
            var (entry, visualSource) = workingEntries[id];
            finalEntries.Add(SidFontArchive.CloneEntryWithRemappedVisuals(entry, visualSource.Visuals, finalVisuals));
        }

        var syncedFile = new SidFontFile
        {
            Manifest = targetFont.Manifest with
            {
                UpdatedUtc = nowUtc,
                Coverage = SidFontArchive.ComputeCoverage(finalEntries),
            },
            Bank = new SidFontBank { Entries = finalEntries },
            Visuals = finalVisuals,
        };

        return new SidFontCascadeSyncResult(
            syncedFile,
            new SidFontCascadeSyncStats(
                sourceMs,
                targetMs,
                importedNew,
                updatedInherited,
                replacedNative,
                skippedUnchanged,
                keptBetter,
                skippedLocked));
    }

    private static SidFontTier BuildScaledInheritedTier(
        SidFontEntry srcEntry,
        SidFontCell srcCell,
        SidFontTier srcTier,
        int sourceMs,
        int targetMs,
        string? srcUpdatedUtc,
        Func<SidFontEntry, SidFontCell, SidFontTier, (float Loss, SidFontLossBreakdown? Breakdown)?>? reevaluator)
    {
        var scaledLayers = srcTier.Layers
            .Select(l => ScaleLayerForMultispeed(l, sourceMs, targetMs))
            .ToList();

        SidFontTableCost? tableCost = scaledLayers.Count > 0
            ? SumTableCost(scaledLayers)
            : srcTier.TableCost;

        var candidate = srcTier with
        {
            Layers = scaledLayers,
            TableCost = tableCost,
            Origin = SidFontTierOrigins.Inherited,
            SourceMultispeed = sourceMs,
            SourceUpdatedUtc = srcUpdatedUtc,
        };

        if (reevaluator is not null && reevaluator(srcEntry, srcCell, candidate) is { } eval)
        {
            candidate = candidate with
            {
                Loss = eval.Loss,
                LossBreakdown = eval.Breakdown ?? candidate.LossBreakdown,
            };
        }

        return candidate;
    }

    private static SidFontTableCost SumTableCost(IReadOnlyList<SidFontLayer> layers)
    {
        int wt = 0;
        int pt = 0;
        int ft = 0;
        foreach (var layer in layers)
        {
            var c = layer.ComputeTableCost();
            wt += c.WtRows;
            pt += c.PtRows;
            ft += c.FtRows;
        }
        return new SidFontTableCost { WtRows = wt, PtRows = pt, FtRows = ft };
    }

    private static (List<SidFontWtRow> Rows, sbyte Loop) ScaleWavetable(
        IReadOnlyList<SidFontWtRow> srcRows,
        sbyte srcLoop,
        int ratio)
    {
        int n = srcRows.Count;
        if (n == 0)
            return ([], -1);

        if (n * ratio <= 16)
        {
            var dst = new List<SidFontWtRow>(n * ratio);
            for (int i = 0; i < n; i++)
            {
                for (int r = 0; r < ratio; r++)
                    dst.Add(srcRows[i]);
            }
            sbyte dstLoop = srcLoop >= 0 && srcLoop < n
                ? (sbyte)Math.Clamp(srcLoop * ratio, 0, dst.Count - 1)
                : (sbyte)-1;
            return (dst, dstLoop);
        }

        // Hardware wavetable limit is 16 rows: stretch proportionally across all 16 slots.
        var stretched = new List<SidFontWtRow>(16);
        for (int i = 0; i < 16; i++)
        {
            int srcIdx = Math.Clamp((i * n) / 16, 0, n - 1);
            stretched.Add(srcRows[srcIdx]);
        }
        sbyte mappedLoop = srcLoop >= 0 && srcLoop < n
            ? (sbyte)Math.Clamp((int)Math.Round(srcLoop * (16.0 / n)), 0, 15)
            : (sbyte)-1;
        return (stretched, mappedLoop);
    }

    private static sbyte ScaleSignedStep(sbyte value, int ratio)
    {
        if (value == 0)
            return 0;
        int mag = Math.Max(1, Math.Abs((int)value) / ratio);
        int signed = value < 0 ? -mag : mag;
        return (sbyte)Math.Clamp(signed, sbyte.MinValue, sbyte.MaxValue);
    }

    private static int ValidateRatio(int sourceMultispeed, int targetMultispeed)
    {
        if (sourceMultispeed <= 0 || targetMultispeed <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetMultispeed), "Multispeed must be positive.");
        if (targetMultispeed < sourceMultispeed || targetMultispeed % sourceMultispeed != 0)
            throw new ArgumentException(
                $"Target multispeed ({targetMultispeed}x) must be an integer multiple >= source multispeed ({sourceMultispeed}x).");
        return targetMultispeed / sourceMultispeed;
    }

    private static bool CellMatches(SidFontCell a, SidFontCell b) =>
        string.Equals(a.Register, b.Register, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Duration, b.Duration, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.VelocityBand, b.VelocityBand, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Articulation, b.Articulation, StringComparison.OrdinalIgnoreCase);

    private static bool IsSourceNotNewer(string? srcUpdatedUtc, string? recordedSourceUtc)
    {
        if (string.IsNullOrWhiteSpace(srcUpdatedUtc) || string.IsNullOrWhiteSpace(recordedSourceUtc))
            return false;

        if (DateTimeOffset.TryParse(srcUpdatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var srcDt)
            && DateTimeOffset.TryParse(recordedSourceUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var recDt))
        {
            return srcDt <= recDt;
        }

        return string.Equals(srcUpdatedUtc, recordedSourceUtc, StringComparison.Ordinal);
    }
}
