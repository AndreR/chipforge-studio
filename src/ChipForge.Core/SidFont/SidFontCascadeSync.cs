using System.Globalization;

namespace ChipForge.Core.SidFont;

public readonly record struct SidFontCascadeEvalResult(
    float Loss,
    SidFontLossBreakdown? Breakdown = null,
    SidFontQualityProfile? QualityProfile = null);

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
        Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?>? reevaluator = null,
        bool forceReimport = false,
        Action<int, int, string>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFont);
        ArgumentNullException.ThrowIfNull(targetFont);

        int sourceMs = sourceFont.GetActiveMultispeed();
        int targetMs = targetFont.GetActiveMultispeed();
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
                        if (candidate is not null && IsPlausibleNewBackport(srcTier, candidate))
                        {
                            importedTiers.Add(candidate);
                            importedNew++;
                        }
                    }

                    if (importedTiers.Count > 0)
                    {
                        newCells.Add(srcCell with
                        {
                            TotalRestarts = 0,
                            Tiers = SidFontArchive.ParetoPruneTiers(importedTiers),
                        });
                    }
                }

                if (newCells.Count > 0)
                {
                    var validKeys = new HashSet<string>(
                        newCells.Select(c => SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation)),
                        StringComparer.OrdinalIgnoreCase);
                    Dictionary<string, SidFontCellAlias>? keptAliases = srcEntry.Aliases is { Count: > 0 }
                        ? srcEntry.Aliases
                            .Where(kv => kv.Value.IsSilentProbe || validKeys.Contains(kv.Value.Target))
                            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                        : null;
                    var newEntry = srcEntry with
                    {
                        Cells = newCells,
                        Aliases = keptAliases is { Count: > 0 } ? keptAliases : null,
                        UpdatedUtc = nowUtc,
                    };
                    entryOrder.Add(newEntry.Id);
                    workingEntries[newEntry.Id] = (newEntry, sourceFont);
                }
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
                        if (candidate is not null && IsPlausibleNewBackport(srcTier, candidate))
                        {
                            importedTiers.Add(candidate);
                            importedNew++;
                        }
                    }

                    if (importedTiers.Count > 0)
                    {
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
                    }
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
                    bool existingBroken = existingTier is not null
                        && (SidFontArchive.TierHasNoWaveform(existingTier)
                            || !float.IsFinite(existingTier.Loss)
                            || existingTier.Loss <= 0f);

                    if (!forceReimport
                        && existingTier is not null
                        && !existingBroken
                        && existingTier.SourceMultispeed == sourceMs
                        && IsSourceNotNewer(srcUpdatedUtc, existingTier.SourceUpdatedUtc))
                    {
                        skippedUnchanged++;
                        continue;
                    }

                    var candidate = BuildScaledInheritedTier(
                        srcEntry, srcCell, srcTier, sourceMs, targetMs, srcUpdatedUtc, reevaluator);
                    if (candidate is null)
                    {
                        if (existingTier is not null)
                            keptBetter++;
                        continue;
                    }

                    if (existingTier is null)
                    {
                        if (IsPlausibleNewBackport(srcTier, candidate))
                        {
                            tierByKind[candidate.Kind] = candidate;
                            importedNew++;
                            cellChanged = true;
                        }
                    }
                    else if (existingBroken)
                    {
                        if (IsPlausibleNewBackport(srcTier, candidate))
                        {
                            tierByKind[candidate.Kind] = candidate;
                            if (existingTier.IsInherited)
                                updatedInherited++;
                            else
                                replacedNative++;
                            cellChanged = true;
                        }
                    }
                    else if (existingTier.IsInherited)
                    {
                        if (IsPlausibleNewBackport(srcTier, candidate) && SidFontQualityGate.ShouldReplaceTier(existingTier, candidate))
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
                        if (IsPlausibleNewBackport(srcTier, candidate) && SidFontQualityGate.ShouldReplaceTier(existingTier, candidate))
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

            var metaFilled = BackfillOptionalMetadata(dstEntry, srcEntry, out bool metaChanged);
            if (entryChanged || metaChanged)
            {
                IReadOnlyDictionary<string, SidFontCellAlias>? cleanedAliases = metaFilled.Aliases;
                if (entryChanged && cleanedAliases is { Count: > 0 })
                {
                    var dstRealKeys = new HashSet<string>(
                        dstCells.Select(c => SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation)),
                        StringComparer.OrdinalIgnoreCase);
                    if (cleanedAliases.Keys.Any(k => dstRealKeys.Contains(k)))
                    {
                        var filtered = cleanedAliases
                            .Where(kv => !dstRealKeys.Contains(kv.Key))
                            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                        cleanedAliases = filtered.Count > 0 ? filtered : null;
                    }
                }
                workingEntries[dstEntry.Id] = (
                    metaFilled with
                    {
                        Cells = entryChanged ? dstCells : metaFilled.Cells,
                        Aliases = cleanedAliases,
                        UpdatedUtc = entryChanged ? nowUtc : metaFilled.UpdatedUtc,
                    },
                    targetPair.VisualSource);
            }
        }

        var finalEntries = new List<SidFontEntry>(entryOrder.Count);
        var finalVisuals = new List<SidFontVisualRecord>();
        var hashToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string id in entryOrder)
        {
            var (entry, visualSource) = workingEntries[id];
            finalEntries.Add(SidFontArchive.CloneEntryWithRemappedVisuals(entry, visualSource.Visuals, finalVisuals, hashToIndex));
        }

        string activeProfile = targetFont.ResolveActiveProfile();
        var syncedBank = new SidFontBank { Entries = finalEntries };
        var syncedProfileBanks = PreserveSiblingProfileBanks(targetFont, activeProfile, syncedBank, finalVisuals, hashToIndex);
        var activeCov = SidFontArchive.ComputeCoverage(finalEntries);
        var updatedProfileCovs = targetFont.Manifest.ProfileCoverages is { } existingCovs
            ? new Dictionary<string, SidFontCoverageInfo>(existingCovs, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SidFontCoverageInfo>(StringComparer.OrdinalIgnoreCase);
        updatedProfileCovs[activeProfile] = activeCov;

        var syncedFile = new SidFontFile
        {
            Manifest = targetFont.Manifest with
            {
                FormatVersion = SidFontArchive.FormatVersion,
                UpdatedUtc = nowUtc,
                Coverage = activeCov,
                ProfileCoverages = updatedProfileCovs,
            },
            Bank = syncedBank,
            Visuals = finalVisuals,
            ActiveProfile = activeProfile,
            ProfileBanks = syncedProfileBanks,
            IsPartialLoad = targetFont.IsPartialLoad,
            SourcePath = targetFont.SourcePath,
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

    private static SidFontTier? BuildScaledInheritedTier(
        SidFontEntry srcEntry,
        SidFontCell srcCell,
        SidFontTier srcTier,
        int sourceMs,
        int targetMs,
        string? srcUpdatedUtc,
        Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?>? reevaluator)
    {
        var scaledLayers = srcTier.Layers
            .Select(l => ScaleLayerForMultispeed(l, sourceMs, targetMs))
            .ToList();

        if (scaledLayers.Count == 0 || scaledLayers.Any(l => !SidFontArchive.LayerHasExplicitWaveform(l)))
            return null;

        SidFontTableCost? tableCost = SumTableCost(scaledLayers);

        var candidate = srcTier with
        {
            Layers = scaledLayers,
            TableCost = tableCost,
            Origin = SidFontTierOrigins.Inherited,
            SourceMultispeed = sourceMs,
            SourceUpdatedUtc = srcUpdatedUtc,
            LoudnessDb = null,
            SpecDeltaDb = null,
            SpecCorr2D = null,
            CrossEvalMatrix = null,
            QualityProfile = null,
        };

        if (reevaluator is not null)
        {
            if (reevaluator(srcEntry, srcCell, candidate) is { } eval)
            {
                if (!float.IsFinite(eval.Loss) || eval.Loss <= 0f)
                    return null;
                if (eval.QualityProfile is not { } evalQp || SidFontQualityGate.HasCriticalDefect(evalQp))
                    return null;

                candidate = candidate with
                {
                    Loss = eval.Loss,
                    LossBreakdown = eval.Breakdown,
                    QualityProfile = eval.QualityProfile,
                };
            }
            else if (srcEntry.GmProgram.HasValue || srcEntry.GmPercNote.HasValue || srcEntry.ComboLayers is { Count: >= 2 })
            {
                return null;
            }
        }

        if (!float.IsFinite(candidate.Loss) || candidate.Loss <= 0f || SidFontArchive.TierHasNoWaveform(candidate))
            return null;

        return candidate;
    }

    public static SidFontGenomeData DownscaleGenomeForMultispeed(
        SidFontGenomeData genome,
        int sourceMultispeed,
        int targetMultispeed)
    {
        ArgumentNullException.ThrowIfNull(genome);
        int ratio = ValidateDownscaleRatio(sourceMultispeed, targetMultispeed);
        if (ratio == 1)
            return genome;

        var (srcHr, srcNoHr) = ComputePhysicalGateTimers(sourceMultispeed);
        var (dstHr, dstNoHr) = ComputePhysicalGateTimers(targetMultispeed);
        byte scaledGateTimer = genome.GateTimer switch
        {
            var gt when gt == srcHr => dstHr,
            var gt when gt == srcNoHr => dstNoHr,
            var gt when (gt & 0x80) != 0 => (byte)(0x80 | Math.Clamp((int)Math.Round((gt & 0x7F) / (double)ratio), 2, 0x0F)),
            var gt => (byte)Math.Clamp((int)Math.Round(gt / (double)ratio), 2, 0x3F),
        };

        var (scaledWt, scaledWtLoop) = DownscaleWavetable(genome.WtRows, genome.WtLoop, ratio);

        byte scaledVibDelay = genome.VibDelay > 0
            ? (byte)Math.Clamp((int)Math.Round(genome.VibDelay / (double)ratio), 1, 255)
            : (byte)0;
        byte scaledVibCmp = (genome.HasVib != 0 || genome.VibDelay > 0)
            ? (byte)Math.Clamp((int)Math.Round((genome.VibCmp & 0x7F) / (double)ratio), 1, 127)
            : genome.VibCmp;
        int shiftDrop = ratio >= 4 ? 2 : 1;
        byte scaledVibShift = (genome.HasVib != 0 || genome.VibDelay > 0)
            ? (byte)Math.Clamp(genome.VibShift - shiftDrop, 0, 7)
            : genome.VibShift;

        byte scaledPtAttTicks = genome.PtAttTicks > 0
            ? (byte)Math.Clamp((int)Math.Round(genome.PtAttTicks / (double)ratio), 1, 127)
            : (byte)0;
        sbyte scaledPtAttDelta = ScaleSignedStepUp(genome.PtAttDelta, ratio);

        byte scaledPtLfoTicks = genome.PtLfoTicks > 0
            ? (byte)Math.Clamp((int)Math.Round(genome.PtLfoTicks / (double)ratio), 1, 127)
            : (byte)0;
        byte scaledPtLfoSpeed = genome.PtLfoSpeed > 0
            ? (byte)Math.Clamp(genome.PtLfoSpeed * ratio, 1, 255)
            : (byte)0;

        int scaledDurRows = genome.DurRows > 0
            ? Math.Max(1, (int)Math.Round(genome.DurRows / (double)ratio))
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

    public static SidFontFilterData DownscaleFilterForMultispeed(
        SidFontFilterData filter,
        int sourceMultispeed,
        int targetMultispeed)
    {
        ArgumentNullException.ThrowIfNull(filter);
        int ratio = ValidateDownscaleRatio(sourceMultispeed, targetMultispeed);
        if (ratio == 1 || filter.Enabled == 0)
            return filter;

        return filter with
        {
            EnvTicks = filter.EnvTicks > 0 ? (byte)Math.Clamp((int)Math.Round(filter.EnvTicks / (double)ratio), 1, 127) : (byte)0,
            EnvStep = ScaleSignedStepUp(filter.EnvStep, ratio),
            EnvDelta = ScaleSignedStepUp(filter.EnvDelta, ratio),
            LfoTicks = filter.LfoTicks > 0 ? (byte)Math.Clamp((int)Math.Round(filter.LfoTicks / (double)ratio), 1, 127) : (byte)0,
            LfoSpeed = filter.LfoSpeed > 0 ? (byte)Math.Clamp(filter.LfoSpeed * ratio, 1, 255) : (byte)0,
            Stage2Delay = filter.Stage2Delay > 0 ? (byte)Math.Clamp((int)Math.Round(filter.Stage2Delay / (double)ratio), 1, 32) : (byte)0,
        };
    }

    public static SidFontLayer DownscaleLayerForMultispeed(
        SidFontLayer layer,
        int sourceMultispeed,
        int targetMultispeed)
    {
        ArgumentNullException.ThrowIfNull(layer);
        int ratio = ValidateDownscaleRatio(sourceMultispeed, targetMultispeed);
        if (ratio == 1)
            return layer;

        var nativeG = layer.ResolveGenome();
        var structuredG = layer.Genome ?? SidFontGenomeData.FromNative(in nativeG);
        var scaledG = DownscaleGenomeForMultispeed(structuredG, sourceMultispeed, targetMultispeed);

        var nativeF = layer.ResolveFilter();
        SidFontFilterData? scaledF = layer.Filter is { Enabled: > 0 } sf
            ? DownscaleFilterForMultispeed(sf, sourceMultispeed, targetMultispeed)
            : (nativeF.FiltEnabled != 0
                ? DownscaleFilterForMultispeed(SidFontFilterData.FromNative(in nativeF), sourceMultispeed, targetMultispeed)
                : null);

        var rescaledNativeG = scaledG.ToNative();
        var rescaledNativeF = scaledF is not null ? scaledF.ToNative() : default;
        return SidFontLayer.FromNative(in rescaledNativeG, in rescaledNativeF, layer.Chip, layer.DetuneCents, layer.LayerVol);
    }

    /// <summary>
    /// Backports tiers from a higher-multispeed <c>.sidfont</c> (e.g. <c>4x</c> or <c>2x</c>) into a lower-multispeed
    /// target pack (e.g. <c>2x</c> or <c>1x</c>). Re-evaluation at <paramref name="targetFont"/>'s multispeed is mandatory,
    /// and strict Better-Wins protection ensures existing lower-speed tiers are only replaced when the downscaled
    /// candidate scores strictly better.
    /// </summary>
    public static SidFontCascadeSyncResult SyncFromHigherMultispeed(
        SidFontFile sourceFont,
        SidFontFile targetFont,
        Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?> reevaluator,
        bool forceReimport = false,
        Action<int, int, string>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(sourceFont);
        ArgumentNullException.ThrowIfNull(targetFont);
        ArgumentNullException.ThrowIfNull(reevaluator);

        int sourceMs = sourceFont.GetActiveMultispeed();
        int targetMs = targetFont.GetActiveMultispeed();
        int ratio = ValidateDownscaleRatio(sourceMs, targetMs);
        if (ratio <= 1)
            throw new ArgumentException(
                $"Source multispeed ({sourceMs}x) must be strictly greater than target multispeed ({targetMs}x).");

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
        int processed = 0;

        foreach (var srcEntry in sourceFont.Bank.Entries)
        {
            processed++;
            onProgress?.Invoke(processed, totalEntries, srcEntry.Name);

            string? srcUpdatedUtc = string.IsNullOrWhiteSpace(srcEntry.UpdatedUtc)
                ? sourceFont.Manifest.UpdatedUtc
                : srcEntry.UpdatedUtc;

            if (!workingEntries.TryGetValue(srcEntry.Id, out var targetPair))
            {
                var newCells = new List<SidFontCell>(srcEntry.Cells.Count);
                foreach (var srcCell in srcEntry.Cells)
                {
                    var evaluatedTiers = new List<SidFontTier>(srcCell.Tiers.Count);
                    foreach (var srcTier in srcCell.Tiers)
                    {
                        var candidate = BuildDownscaledBackportTier(
                            srcEntry, srcCell, srcTier, sourceMs, targetMs, srcUpdatedUtc, reevaluator);
                        if (candidate is not null && IsPlausibleNewBackport(srcTier, candidate))
                        {
                            evaluatedTiers.Add(candidate);
                            importedNew++;
                        }
                    }

                    if (evaluatedTiers.Count > 0)
                    {
                        newCells.Add(srcCell with
                        {
                            TotalRestarts = 0,
                            Tiers = SidFontArchive.ParetoPruneTiers(evaluatedTiers),
                        });
                    }
                }

                if (newCells.Count > 0)
                {
                    var injected = srcEntry with
                    {
                        Cells = newCells,
                        UserLocked = false,
                        UpdatedUtc = nowUtc,
                    };
                    entryOrder.Add(injected.Id);
                    workingEntries[injected.Id] = (injected, sourceFont);
                }
                continue;
            }

            var dstEntry = targetPair.Entry;
            if (dstEntry.UserLocked)
            {
                skippedLocked++;
                continue;
            }

            var dstCells = dstEntry.Cells.ToList();
            bool entryChanged = false;

            foreach (var srcCell in srcEntry.Cells)
            {
                int dstCellIdx = dstCells.FindIndex(c => CellMatches(c, srcCell));
                if (dstCellIdx < 0)
                {
                    var evaluatedTiers = new List<SidFontTier>(srcCell.Tiers.Count);
                    foreach (var srcTier in srcCell.Tiers)
                    {
                        var candidate = BuildDownscaledBackportTier(
                            srcEntry, srcCell, srcTier, sourceMs, targetMs, srcUpdatedUtc, reevaluator);
                        if (candidate is not null && IsPlausibleNewBackport(srcTier, candidate))
                        {
                            evaluatedTiers.Add(candidate);
                            importedNew++;
                        }
                    }

                    if (evaluatedTiers.Count > 0)
                    {
                        var cellToAdd = targetPair.VisualSource == sourceFont
                            ? srcCell
                            : srcCell with { VisualId = null };
                        dstCells.Add(cellToAdd with
                        {
                            TotalRestarts = 0,
                            Tiers = SidFontArchive.ParetoPruneTiers(evaluatedTiers),
                        });
                        entryChanged = true;
                    }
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
                    bool existingBroken = existingTier is not null
                        && (SidFontArchive.TierHasNoWaveform(existingTier)
                            || !float.IsFinite(existingTier.Loss)
                            || existingTier.Loss <= 0f);

                    if (!forceReimport
                        && existingTier is not null
                        && !existingBroken
                        && existingTier.SourceMultispeed == sourceMs
                        && IsSourceNotNewer(srcUpdatedUtc, existingTier.SourceUpdatedUtc))
                    {
                        skippedUnchanged++;
                        continue;
                    }

                    var candidate = BuildDownscaledBackportTier(
                        srcEntry, srcCell, srcTier, sourceMs, targetMs, srcUpdatedUtc, reevaluator);
                    if (candidate is null)
                    {
                        if (existingTier is not null)
                            keptBetter++;
                        continue;
                    }

                    if (existingTier is null)
                    {
                        if (IsPlausibleNewBackport(srcTier, candidate))
                        {
                            tierByKind[candidate.Kind] = candidate;
                            importedNew++;
                            cellChanged = true;
                        }
                    }
                    else if (IsPlausibleNewBackport(srcTier, candidate) && (existingBroken || SidFontQualityGate.ShouldReplaceTier(existingTier, candidate)))
                    {
                        tierByKind[candidate.Kind] = candidate;
                        if (existingTier.IsInherited)
                            updatedInherited++;
                        else
                            replacedNative++;
                        cellChanged = true;
                    }
                    else
                    {
                        keptBetter++;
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

            var metaFilled = BackfillOptionalMetadata(dstEntry, srcEntry, out bool metaChanged);
            if (entryChanged || metaChanged)
            {
                IReadOnlyDictionary<string, SidFontCellAlias>? cleanedAliases = metaFilled.Aliases;
                if (entryChanged && cleanedAliases is { Count: > 0 })
                {
                    var dstRealKeys = new HashSet<string>(
                        dstCells.Select(c => SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation)),
                        StringComparer.OrdinalIgnoreCase);
                    if (cleanedAliases.Keys.Any(k => dstRealKeys.Contains(k)))
                    {
                        var filtered = cleanedAliases
                            .Where(kv => !dstRealKeys.Contains(kv.Key))
                            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                        cleanedAliases = filtered.Count > 0 ? filtered : null;
                    }
                }
                workingEntries[dstEntry.Id] = (
                    metaFilled with
                    {
                        Cells = entryChanged ? dstCells : metaFilled.Cells,
                        Aliases = cleanedAliases,
                        UpdatedUtc = entryChanged ? nowUtc : metaFilled.UpdatedUtc,
                    },
                    targetPair.VisualSource);
            }
        }

        var finalEntries = new List<SidFontEntry>(entryOrder.Count);
        var finalVisuals = new List<SidFontVisualRecord>();
        var hashToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string id in entryOrder)
        {
            var (entry, visualSource) = workingEntries[id];
            finalEntries.Add(SidFontArchive.CloneEntryWithRemappedVisuals(entry, visualSource.Visuals, finalVisuals, hashToIndex));
        }

        string activeProfile = targetFont.ResolveActiveProfile();
        var syncedBank = new SidFontBank { Entries = finalEntries };
        var syncedProfileBanks = PreserveSiblingProfileBanks(targetFont, activeProfile, syncedBank, finalVisuals, hashToIndex);
        var activeCov = SidFontArchive.ComputeCoverage(finalEntries);
        var updatedProfileCovs = targetFont.Manifest.ProfileCoverages is { } existingCovs
            ? new Dictionary<string, SidFontCoverageInfo>(existingCovs, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SidFontCoverageInfo>(StringComparer.OrdinalIgnoreCase);
        updatedProfileCovs[activeProfile] = activeCov;

        var syncedFile = new SidFontFile
        {
            Manifest = targetFont.Manifest with
            {
                FormatVersion = SidFontArchive.FormatVersion,
                UpdatedUtc = nowUtc,
                Coverage = activeCov,
                ProfileCoverages = updatedProfileCovs,
            },
            Bank = syncedBank,
            Visuals = finalVisuals,
            ActiveProfile = activeProfile,
            ProfileBanks = syncedProfileBanks,
            IsPartialLoad = targetFont.IsPartialLoad,
            SourcePath = targetFont.SourcePath,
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

    private static SidFontTier? BuildDownscaledBackportTier(
        SidFontEntry srcEntry,
        SidFontCell srcCell,
        SidFontTier srcTier,
        int sourceMs,
        int targetMs,
        string? srcUpdatedUtc,
        Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?> reevaluator)
    {
        var downscaledLayers = srcTier.Layers
            .Select(l => DownscaleLayerForMultispeed(l, sourceMs, targetMs))
            .ToList();

        if (downscaledLayers.Count == 0 || downscaledLayers.Any(l => !SidFontArchive.LayerHasExplicitWaveform(l)))
            return null;

        SidFontTableCost? tableCost = SumTableCost(downscaledLayers);

        var candidate = srcTier with
        {
            Layers = downscaledLayers,
            TableCost = tableCost,
            Origin = SidFontTierOrigins.Inherited,
            SourceMultispeed = sourceMs,
            SourceUpdatedUtc = srcUpdatedUtc,
            LoudnessDb = null,
            SpecDeltaDb = null,
            SpecCorr2D = null,
            CrossEvalMatrix = null,
            QualityProfile = null,
        };

        if (reevaluator(srcEntry, srcCell, candidate) is not { } eval)
            return null;

        if (!float.IsFinite(eval.Loss) || eval.Loss <= 0f)
            return null;
        if (eval.QualityProfile is not { } evalQp || SidFontQualityGate.HasCriticalDefect(evalQp))
            return null;

        return candidate with
        {
            Loss = eval.Loss,
            LossBreakdown = eval.Breakdown,
            QualityProfile = eval.QualityProfile,
        };
    }

    internal static bool IsPlausibleNewBackport(SidFontTier srcTier, SidFontTier candidate)
    {
        if (!float.IsFinite(candidate.Loss) || candidate.Loss <= 0f)
            return false;

        if (SidFontArchive.TierHasNoWaveform(candidate))
            return false;

        if (!float.IsFinite(srcTier.Loss) || srcTier.Loss <= 0f)
            return false;

        float maxAllowed = srcTier.Loss * 2.5f + 1.0f;
        if (candidate.Loss > maxAllowed)
            return false;

        return true;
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

    internal static (List<SidFontWtRow> Rows, sbyte Loop) DownscaleWavetable(
        IReadOnlyList<SidFontWtRow> srcRows,
        sbyte srcLoop,
        int ratio)
    {
        int n = srcRows.Count;
        if (n == 0 || ratio <= 1)
            return (srcRows.ToList(), srcLoop);

        static bool IsHoldWaitRow(SidFontWtRow r) => r.Wave is >= 0x01 and <= 0x0F;
        static bool IsCriticalWtCommand(SidFontWtRow r) => r.Wave is 0xF5 or 0xF6 or 0xF7;
        static bool IsConcreteWaveform(SidFontWtRow r) => r.Wave is >= 0x10 and <= 0xDF;
        static bool IsNoiseOnlyWaveform(SidFontWtRow r) => r.Wave is >= 0x80 and <= 0x8F;
        static bool IsTonalWaveform(SidFontWtRow r) => (r.Wave is >= 0x10 and <= 0x7F) || (r.Wave is >= 0x90 and <= 0xDF);
        static bool IsExplicitWaveformRow(SidFontWtRow r) =>
            r.Wave is >= 0x10 and <= 0xDF || (r.Wave == 0xF7 && r.Note is >= 0x10 and <= 0xDF);

        var emitted = new List<(SidFontWtRow Row, bool IsOptionalTransient, int SrcIndex)>(Math.Min(16, n));
        int i = 0;
        while (i < n)
        {
            if (IsHoldWaitRow(srcRows[i]))
            {
                int scaledWait = Math.Max(0, srcRows[i].Wave / ratio);
                if (scaledWait >= 1)
                    emitted.Add((new SidFontWtRow((byte)scaledWait, srcRows[i].Note), false, i));
                i++;
                continue;
            }

            int frames = 0;
            int end = i;
            while (end < n && !IsHoldWaitRow(srcRows[end]))
            {
                if (frames >= ratio)
                    break;
                if (!IsCriticalWtCommand(srcRows[end]))
                    frames++;
                end++;
            }
            if (end == i)
                end = i + 1;

            int firstNoiseIdx = -1;
            int lastTonalIdx = -1;
            int lastConcreteIdx = -1;
            int firstNonCriticalFrameIdx = -1;
            bool hasCriticalCmd = false;

            for (int k = i; k < end; k++)
            {
                var r = srcRows[k];
                if (IsCriticalWtCommand(r))
                    hasCriticalCmd = true;
                else if (firstNonCriticalFrameIdx < 0)
                    firstNonCriticalFrameIdx = k;

                if (IsConcreteWaveform(r))
                {
                    lastConcreteIdx = k;
                    if (IsNoiseOnlyWaveform(r) && firstNoiseIdx < 0)
                        firstNoiseIdx = k;
                    if (IsTonalWaveform(r))
                        lastTonalIdx = k;
                }
            }

            bool hasNoiseToTonal = firstNoiseIdx >= 0 && lastTonalIdx > firstNoiseIdx;
            if (lastConcreteIdx >= 0 || hasCriticalCmd)
            {
                for (int k = i; k < end; k++)
                {
                    var r = srcRows[k];
                    if (IsCriticalWtCommand(r))
                    {
                        emitted.Add((r, false, k));
                    }
                    else if (hasNoiseToTonal && k == firstNoiseIdx)
                    {
                        emitted.Add((r, true, k));
                    }
                    else if (k == lastConcreteIdx || (hasNoiseToTonal && k == lastTonalIdx))
                    {
                        emitted.Add((r, false, k));
                    }
                    else if (lastConcreteIdx < 0 && hasCriticalCmd && k == firstNonCriticalFrameIdx)
                    {
                        emitted.Add((r, false, k));
                    }
                }
            }
            else
            {
                emitted.Add((srcRows[i], false, i));
            }

            i = end;
        }

        // Enforce GT2 16-row hardware budget: drop optional attack transients first, then non-waveform rows,
        // preserving explicit waveform rows (and final sustain waveform) as highest priority.
        while (emitted.Count > 16)
        {
            int dropIdx = emitted.FindLastIndex(e => e.IsOptionalTransient);
            if (dropIdx < 0)
                dropIdx = emitted.FindLastIndex(e => !IsExplicitWaveformRow(e.Row) && !IsCriticalWtCommand(e.Row));
            if (dropIdx < 0)
                dropIdx = emitted.FindLastIndex(e => !IsExplicitWaveformRow(e.Row));
            if (dropIdx < 0)
                dropIdx = emitted.Count >= 2 ? emitted.Count - 2 : emitted.Count - 1;
            emitted.RemoveAt(dropIdx);
        }

        // Guarantee at least one explicit waveform byte whenever the source wavetable had one.
        if (srcRows.Any(IsExplicitWaveformRow) && !emitted.Any(e => IsExplicitWaveformRow(e.Row)))
        {
            for (int k = n - 1; k >= 0; k--)
            {
                if (IsExplicitWaveformRow(srcRows[k]))
                {
                    if (emitted.Count < 16)
                        emitted.Add((srcRows[k], false, k));
                    else
                        emitted[^1] = (srcRows[k], false, k);
                    break;
                }
            }
        }

        var dst = new List<SidFontWtRow>(emitted.Count);
        foreach (var item in emitted)
            dst.Add(item.Row);

        sbyte dstLoop = -1;
        if (srcLoop >= 0 && srcLoop < n && dst.Count > 0)
        {
            int mapped = emitted.FindIndex(e => e.SrcIndex >= srcLoop);
            if (mapped < 0)
                mapped = dst.Count - 1;
            dstLoop = (sbyte)Math.Clamp(mapped, 0, dst.Count - 1);
        }

        return (dst, dstLoop);
    }

    private static sbyte ScaleSignedStep(sbyte value, int ratio)
    {
        if (value == 0)
            return 0;
        int mag = Math.Max(1, Math.Abs((int)value) / ratio);
        int signed = value < 0 ? -mag : mag;
        return (sbyte)Math.Clamp(signed, sbyte.MinValue, sbyte.MaxValue);
    }

    private static sbyte ScaleSignedStepUp(sbyte value, int ratio)
    {
        if (value == 0)
            return 0;
        int signed = value * ratio;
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

    private static int ValidateDownscaleRatio(int sourceMultispeed, int targetMultispeed)
    {
        if (sourceMultispeed <= 0 || targetMultispeed <= 0)
            throw new ArgumentOutOfRangeException(nameof(targetMultispeed), "Multispeed must be positive.");
        if (sourceMultispeed < targetMultispeed || sourceMultispeed % targetMultispeed != 0)
            throw new ArgumentException(
                $"Source multispeed ({sourceMultispeed}x) must be an integer multiple >= target multispeed ({targetMultispeed}x).");
        return sourceMultispeed / targetMultispeed;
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

    private static SidFontEntry BackfillOptionalMetadata(SidFontEntry dst, SidFontEntry src, out bool changed)
    {
        var tags = dst.Tags is { Count: > 0 } ? dst.Tags : src.Tags;
        var gmProg = dst.GmProgram ?? src.GmProgram;
        var gmPerc = dst.GmPercNote ?? src.GmPercNote;
        var gmKit = dst.GmPercNote is not null
            ? dst.GmDrumKit
            : (src.GmDrumKit is > 0 ? src.GmDrumKit : null);
        var combos = dst.ComboLayers is { Count: > 0 } ? dst.ComboLayers : src.ComboLayers;
        var preview = !string.IsNullOrWhiteSpace(dst.PreviewPattern) ? dst.PreviewPattern : src.PreviewPattern;
        var similar = dst.SimilarIds is { Count: > 0 } ? dst.SimilarIds : src.SimilarIds;
        var anchors = dst.RegisterAnchors is { Length: > 0 } ? dst.RegisterAnchors : src.RegisterAnchors;
        var keyRange = dst.KeyRange is { Length: > 0 } ? dst.KeyRange : src.KeyRange;

        changed = !ReferenceEquals(tags, dst.Tags)
            || gmProg != dst.GmProgram
            || gmPerc != dst.GmPercNote
            || gmKit != dst.GmDrumKit
            || !ReferenceEquals(combos, dst.ComboLayers)
            || !string.Equals(preview, dst.PreviewPattern, StringComparison.Ordinal)
            || !ReferenceEquals(similar, dst.SimilarIds)
            || !ReferenceEquals(anchors, dst.RegisterAnchors)
            || !ReferenceEquals(keyRange, dst.KeyRange);

        if (!changed)
            return dst;

        return dst with
        {
            Tags = tags,
            GmProgram = gmProg,
            GmPercNote = gmPerc,
            GmDrumKit = gmKit,
            ComboLayers = combos,
            PreviewPattern = preview,
            SimilarIds = similar,
            RegisterAnchors = anchors,
            KeyRange = keyRange,
        };
    }

    private static Dictionary<string, SidFontBank> PreserveSiblingProfileBanks(
        SidFontFile targetFont,
        string activeProfile,
        SidFontBank activeBank,
        List<SidFontVisualRecord> finalVisuals,
        Dictionary<string, int> hashToIndex)
    {
        var result = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pk, pBank) in targetFont.ProfileBanks)
        {
            if (string.Equals(pk, activeProfile, StringComparison.OrdinalIgnoreCase))
                continue;
            var remapped = pBank.Entries
                .Select(e => SidFontArchive.CloneEntryWithRemappedVisuals(e, targetFont.Visuals, finalVisuals, hashToIndex))
                .ToList();
            result[pk] = new SidFontBank { Entries = remapped };
        }
        result[activeProfile] = activeBank;
        return result;
    }
}
