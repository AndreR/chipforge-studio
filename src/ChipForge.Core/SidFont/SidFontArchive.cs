using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace ChipForge.Core.SidFont;

/// <summary>
/// ZIP archive persistence, manifest inspection, Pareto tier pruning, and merge helpers for <c>.sidfont</c> v1 files.
/// </summary>
public static class SidFontArchive
{
    public const string ManifestEntryName = "manifest.json";
    public const string BankEntryName = "bank.json";
    public const string VisualsEntryName = "visuals.bin";

    public static void Save(string path, SidFontFile file, CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(file);

        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmpPath = $"{fullPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var manifest = file.Manifest with
                {
                    FormatVersion = 1,
                    CreatedUtc = string.IsNullOrWhiteSpace(file.Manifest.CreatedUtc) ? nowUtc : file.Manifest.CreatedUtc,
                    UpdatedUtc = string.IsNullOrWhiteSpace(file.Manifest.UpdatedUtc) ? nowUtc : file.Manifest.UpdatedUtc,
                    Coverage = file.Manifest.Coverage ?? ComputeCoverage(file.Bank.Entries),
                };

                WriteJsonEntry(zip, ManifestEntryName, manifest, SidFontJson.Options, compressionLevel);
                WriteJsonEntry(zip, BankEntryName, file.Bank, SidFontJson.Options, compressionLevel);

                var visualsEntry = zip.CreateEntry(VisualsEntryName, compressionLevel);
                using var vs = visualsEntry.Open();
                SidFontVisuals.WriteTo(vs, file.Visuals);
            }

            MoveWithRetry(tmpPath, fullPath);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }
    }

    private static void MoveWithRetry(string sourcePath, string destPath)
    {
        const int maxAttempts = 12;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Min(150, 25 * attempt));
            }
        }
    }

    private static MemoryStream OpenReadSnapshot(string path)
    {
        const int maxAttempts = 8;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var ms = new MemoryStream(fs.CanSeek && fs.Length <= int.MaxValue ? (int)fs.Length : 0);
                try
                {
                    fs.CopyTo(ms);
                    ms.Position = 0;
                    return ms;
                }
                catch
                {
                    ms.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Min(100, 20 * attempt));
            }
        }
    }

    public static SidFontFile Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"SidFont archive not found: '{path}'", path);

        using var archiveStream = OpenReadSnapshot(path);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

        var manifest = ReadJsonEntry<SidFontManifest>(zip, ManifestEntryName)
            ?? throw new InvalidDataException($"Archive '{path}' does not contain a valid '{ManifestEntryName}'.");
        if (manifest.FormatVersion != 1)
            throw new InvalidDataException($"Unsupported .sidfont format_version {manifest.FormatVersion} (expected 1).");

        var bank = ReadJsonEntry<SidFontBank>(zip, BankEntryName)
            ?? throw new InvalidDataException($"Archive '{path}' does not contain a valid '{BankEntryName}'.");

        var visualsZipEntry = zip.GetEntry(VisualsEntryName);
        List<SidFontVisualRecord> visuals;
        if (visualsZipEntry is not null)
        {
            using var vs = visualsZipEntry.Open();
            using var ms = new MemoryStream();
            vs.CopyTo(ms);
            ms.Position = 0;
            visuals = SidFontVisuals.ReadFrom(ms);
        }
        else
        {
            visuals = [];
        }

        return new SidFontFile
        {
            Manifest = manifest,
            Bank = bank,
            Visuals = visuals,
        };
    }

    /// <summary>
    /// Reads only <c>manifest.json</c> from a <c>.sidfont</c> archive without decompressing <c>bank.json</c> or <c>visuals.bin</c>.
    /// </summary>
    public static SidFontManifest ReadManifestOnly(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"SidFont archive not found: '{path}'", path);

        using var archiveStream = OpenReadSnapshot(path);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

        var manifest = ReadJsonEntry<SidFontManifest>(zip, ManifestEntryName)
            ?? throw new InvalidDataException($"Archive '{path}' does not contain a valid '{ManifestEntryName}'.");
        if (manifest.FormatVersion != 1)
            throw new InvalidDataException($"Unsupported .sidfont format_version {manifest.FormatVersion} (expected 1).");

        return manifest;
    }

    /// <summary>
    /// Returns true when <paramref name="layer"/> contains at least one explicit SID waveform byte
    /// (<c>FirstWave</c> in <c>0x10..0xDF</c>, a wavetable row with <c>Wave</c> in <c>0x10..0xDF</c>,
    /// or a <c>0xF7</c> row whose <c>Note</c> byte is in <c>0x10..0xDF</c>).
    /// </summary>
    public static bool LayerHasExplicitWaveform(SidFontLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.Genome is null && string.IsNullOrWhiteSpace(layer.GenomeHex))
            return false;

        var g = layer.ResolveGenome();
        if (g.FirstWave is >= 0x10 and <= 0xDF)
            return true;

        int wtCount = Math.Clamp((int)g.WtLen, 0, 16);
        unsafe
        {
            for (int i = 0; i < wtCount; i++)
            {
                byte w = g.WtWave[i];
                if (w is >= 0x10 and <= 0xDF || (w == 0xF7 && g.WtNote[i] is >= 0x10 and <= 0xDF))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Counts entries and individual layers in <paramref name="bank"/> that lack an explicit SID waveform
    /// (<c>NO_WF</c>), which stay silent under strict GT2 hardware parity.
    /// </summary>
    public static (int AffectedEntries, int AffectedLayers) CountNoWaveformLayers(SidFontBank bank)
    {
        ArgumentNullException.ThrowIfNull(bank);
        int affectedEntries = 0;
        int affectedLayers = 0;
        foreach (var entry in bank.Entries)
        {
            bool entryAffected = false;
            foreach (var cell in entry.Cells)
            {
                foreach (var tier in cell.Tiers)
                {
                    foreach (var layer in tier.Layers)
                    {
                        if (!LayerHasExplicitWaveform(layer))
                        {
                            affectedLayers++;
                            entryAffected = true;
                        }
                    }
                }
            }

            if (entryAffected)
                affectedEntries++;
        }

        return (affectedEntries, affectedLayers);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="tier"/> has zero layers or any layer lacks an explicit SID waveform.
    /// </summary>
    public static bool TierHasNoWaveform(SidFontTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        return tier.Layers.Count == 0 || tier.Layers.Any(l => !LayerHasExplicitWaveform(l));
    }

    /// <summary>
    /// Removes duplicate <c>(genome, filter)</c> tiers and Pareto-dominated tiers so cost -&gt; loss
    /// strictly improves by at least a loss-proportional threshold (capped at <paramref name="minGain"/>,
    /// floored at <c>0.002</c> when <paramref name="minGain"/> &gt; 0) over cheaper-or-equal alternatives.
    /// Invalid (<c>!float.IsFinite(Loss)</c>) tiers are always discarded, and <c>NO_WF</c> tiers never
    /// survive or dominate when at least one valid waveform tier exists in <paramref name="candidates"/>.
    /// </summary>
    public static List<SidFontTier> ParetoPruneTiers(IEnumerable<SidFontTier> candidates, float minGain = 0.010f)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var finiteCandidates = candidates.Where(t => float.IsFinite(t.Loss)).ToList();
        if (finiteCandidates.Count == 0)
            return [];

        bool hasHealthyWaveformTier = finiteCandidates.Any(t => !TierHasNoWaveform(t));
        IEnumerable<SidFontTier> validCandidates = hasHealthyWaveformTier
            ? finiteCandidates.Where(t => !TierHasNoWaveform(t))
            : finiteCandidates;

        // 1. Keep at most one tier per Kind: lowest composite quality score first, tie-breaking by lower WtRows/Voices.
        var bestByKind = validCandidates
            .Select(c => new TierCandidate(c, GetCost(c), BuildLayerSignature(c)))
            .GroupBy(c => c.Tier.Kind ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderBy(c => SidFontQualityGate.ComputeCompositeScore(c.Tier))
                .ThenBy(c => c.Tier.Loss)
                .ThenBy(c => c.Cost.WtRows)
                .ThenBy(c => c.Cost.Voices)
                .First());

        var ordered = bestByKind
            .OrderBy(c => c.Cost.ChipCount)
            .ThenBy(c => c.Cost.Voices)
            .ThenBy(c => c.Cost.MaxVoicesPerChip)
            .ThenBy(c => c.Cost.NeedsFilter)
            .ThenBy(c => c.Cost.WtRows)
            .ThenBy(c => c.Cost.KindRank)
            .ThenBy(c => SidFontQualityGate.ComputeCompositeScore(c.Tier))
            .ToList();

        // 2. Deduplicate identical (genome, filter, detune, vol, chip) signatures across distinct kinds, keeping cheapest.
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<TierCandidate>(ordered.Count);
        foreach (var item in ordered)
        {
            if (seenSignatures.Add(item.Signature))
                unique.Add(item);
        }

        // 3. Keep only Pareto non-dominated tiers achieving meaningful composite quality gain over cheaper-or-equal tiers.
        var kept = new List<TierCandidate>(unique.Count);
        foreach (var cand in unique)
        {
            bool dominated = false;
            foreach (var prev in kept)
            {
                if (!IsCostLessOrEqual(prev.Cost, cand.Cost))
                    continue;

                if (SidFontQualityGate.DoesCheaperTierDominate(prev.Tier, cand.Tier, minGain))
                {
                    dominated = true;
                    break;
                }
            }

            if (!dominated)
                kept.Add(cand);
        }

        return kept.Select(k => k.Tier).ToList();
    }

    /// <summary>
    /// Merges <paramref name="overlayFont"/> into <paramref name="baseFont"/> by entry ID,
    /// protecting <c>user_locked</c> entries when <paramref name="respectUserLock"/> is true
    /// and compacting/remapping <c>visuals.bin</c> records cleanly.
    /// </summary>
    public static SidFontFile MergeEntries(
        SidFontFile baseFont,
        SidFontFile overlayFont,
        bool respectUserLock = true)
    {
        ArgumentNullException.ThrowIfNull(baseFont);
        ArgumentNullException.ThrowIfNull(overlayFont);

        var mergedMap = new Dictionary<string, (SidFontEntry Entry, SidFontFile Source)>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var entry in baseFont.Bank.Entries)
        {
            if (!mergedMap.ContainsKey(entry.Id))
                order.Add(entry.Id);
            mergedMap[entry.Id] = (entry, baseFont);
        }

        foreach (var entry in overlayFont.Bank.Entries)
        {
            if (mergedMap.TryGetValue(entry.Id, out var existing))
            {
                if (respectUserLock && existing.Entry.UserLocked)
                    continue;
                mergedMap[entry.Id] = (entry, overlayFont);
            }
            else
            {
                order.Add(entry.Id);
                mergedMap[entry.Id] = (entry, overlayFont);
            }
        }

        var mergedEntries = new List<SidFontEntry>(order.Count);
        var mergedVisuals = new List<SidFontVisualRecord>();

        foreach (string id in order)
        {
            var (entry, src) = mergedMap[id];
            mergedEntries.Add(CloneEntryWithRemappedVisuals(entry, src.Visuals, mergedVisuals));
        }

        var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return new SidFontFile
        {
            Manifest = baseFont.Manifest with
            {
                UpdatedUtc = nowUtc,
                Coverage = ComputeCoverage(mergedEntries),
            },
            Bank = new SidFontBank { Entries = mergedEntries },
            Visuals = mergedVisuals,
        };
    }

    public static SidFontEntry CloneEntryWithRemappedVisuals(
        SidFontEntry entry,
        IReadOnlyList<SidFontVisualRecord> sourceVisuals,
        List<SidFontVisualRecord> targetVisuals)
    {
        var remappedCells = new List<SidFontCell>(entry.Cells.Count);
        foreach (var cell in entry.Cells)
        {
            int? newVisualId = null;
            if (cell.VisualId is { } vid && vid >= 0 && vid < sourceVisuals.Count)
            {
                newVisualId = targetVisuals.Count;
                targetVisuals.Add(sourceVisuals[vid].Clone());
            }
            remappedCells.Add(cell with { VisualId = newVisualId });
        }

        return entry with { Cells = remappedCells };
    }

    public static SidFontCoverageInfo ComputeCoverage(IReadOnlyList<SidFontEntry> entries)
    {
        int melodic = 0;
        int perc = 0;
        int custom = 0;
        var losses1v = new List<float>();
        var lossesBest = new List<float>();

        foreach (var e in entries)
        {
            if (e.GmProgram.HasValue)
                melodic++;
            else if (e.GmPercNote.HasValue)
                perc++;
            else
                custom++;

            foreach (var cell in e.Cells)
            {
                if (cell.Tiers.Count == 0)
                    continue;

                float bestAny = float.PositiveInfinity;
                float best1v = float.PositiveInfinity;
                foreach (var tier in cell.Tiers)
                {
                    if (tier.Loss < bestAny)
                        bestAny = tier.Loss;
                    if (tier.Voices == 1 && tier.Loss < best1v)
                        best1v = tier.Loss;
                }

                if (float.IsFinite(bestAny))
                    lossesBest.Add(bestAny);
                if (float.IsFinite(best1v))
                    losses1v.Add(best1v);
            }
        }

        return new SidFontCoverageInfo
        {
            MelodicEntries = melodic,
            PercussionEntries = perc,
            CustomEntries = custom,
            MedianLoss1v = ComputeMedian(losses1v),
            MedianLossBest = ComputeMedian(lossesBest),
        };
    }

    /// <summary>
    /// Reclassifies <c>cross_sid_2v</c>/<c>cross_sid_3v</c> tiers that use Ring-Mod/Sync (<c>0x06</c>)
    /// into <c>cross_sid_4v</c>/<c>cross_sid_6v</c> so existing optimizations are preserved honestly,
    /// and strips no-op <c>0x06</c> bits from <c>1V</c> tiers.
    /// </summary>
    public static (SidFontFile File, int Reclassified4v, int Reclassified6v, int Stripped1v) MigrateIllegalRingModTiers(
        SidFontFile font)
    {
        ArgumentNullException.ThrowIfNull(font);

        int reclassified4v = 0;
        int reclassified6v = 0;
        int stripped1v = 0;
        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var updatedEntries = new List<SidFontEntry>(font.Bank.Entries.Count);
        foreach (var entry in font.Bank.Entries)
        {
            bool entryChanged = false;
            var updatedCells = new List<SidFontCell>(entry.Cells.Count);
            foreach (var cell in entry.Cells)
            {
                bool cellChanged = false;
                bool cellStripped = false;
                var updatedTiers = new List<SidFontTier>(cell.Tiers.Count);
                foreach (var tier in cell.Tiers)
                {
                    if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid2v, StringComparison.OrdinalIgnoreCase)
                        && tier.Layers.Any(l => l.HasModBits()))
                    {
                        updatedTiers.Add(tier with { Kind = SidFontTierKinds.CrossSid4v, Voices = 4 });
                        reclassified4v++;
                        cellChanged = true;
                    }
                    else if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid3v, StringComparison.OrdinalIgnoreCase)
                        && tier.Layers.Any(l => l.HasModBits()))
                    {
                        updatedTiers.Add(tier with { Kind = SidFontTierKinds.CrossSid6v, Voices = 6 });
                        reclassified6v++;
                        cellChanged = true;
                    }
                    else if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid4v, StringComparison.OrdinalIgnoreCase)
                        && !tier.Layers.Any(l => l.HasModBits()))
                    {
                        updatedTiers.Add(tier with
                        {
                            Kind = SidFontTierKinds.CrossSid2v,
                            Voices = 2,
                            Layers = [.. tier.Layers.Select(l => l.WithoutModBits())],
                        });
                        reclassified4v++;
                        cellChanged = true;
                    }
                    else if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid6v, StringComparison.OrdinalIgnoreCase)
                        && !tier.Layers.Any(l => l.HasModBits()))
                    {
                        updatedTiers.Add(tier with
                        {
                            Kind = SidFontTierKinds.CrossSid3v,
                            Voices = 3,
                            Layers = [.. tier.Layers.Select(l => l.WithoutModBits())],
                        });
                        reclassified6v++;
                        cellChanged = true;
                    }
                    else if (string.Equals(tier.Kind, SidFontTierKinds.SameChip3v, StringComparison.OrdinalIgnoreCase)
                        && tier.Layers.Count == 2
                        && tier.Layers[1].HasModBits())
                    {
                        updatedTiers.Add(tier with
                        {
                            Layers = [tier.Layers[0], tier.Layers[1].WithoutModBits()],
                            LossBreakdown = null,
                            LoudnessDb = null,
                            SpecDeltaDb = null,
                            SpecCorr2D = null,
                            CrossEvalMatrix = null,
                            QualityProfile = null,
                        });
                        stripped1v++;
                        cellChanged = true;
                        cellStripped = true;
                    }
                    else if ((string.Equals(tier.Kind, SidFontTierKinds.Minimal, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(tier.Kind, SidFontTierKinds.Compact, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(tier.Kind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(tier.Kind, SidFontTierKinds.Filtered1v, StringComparison.OrdinalIgnoreCase)
                        || (string.Equals(tier.Kind, SidFontTierKinds.SameChip2v, StringComparison.OrdinalIgnoreCase) && tier.Layers.Count >= 2)
                        || (string.Equals(tier.Kind, SidFontTierKinds.SameChip3v, StringComparison.OrdinalIgnoreCase) && tier.Layers.Count >= 3))
                        && tier.Layers.Any(l => l.HasModBits()))
                    {
                        updatedTiers.Add(tier with
                        {
                            Layers = [.. tier.Layers.Select(l => l.WithoutModBits())],
                            LossBreakdown = null,
                            LoudnessDb = null,
                            SpecDeltaDb = null,
                            SpecCorr2D = null,
                            CrossEvalMatrix = null,
                            QualityProfile = null,
                        });
                        stripped1v++;
                        cellChanged = true;
                        cellStripped = true;
                    }
                    else
                    {
                        updatedTiers.Add(tier);
                    }
                }

                if (cellChanged)
                {
                    // Skip Pareto pruning on cells whose tiers were stripped so stale pre-strip Loss values
                    // (with cleared QualityProfile) cannot dominate or evict honestly evaluated sibling tiers.
                    updatedCells.Add(cellStripped
                        ? cell with { Tiers = updatedTiers }
                        : cell with { Tiers = ParetoPruneTiers(updatedTiers) });
                    entryChanged = true;
                }
                else
                {
                    updatedCells.Add(cell);
                }
            }

            updatedEntries.Add(entryChanged
                ? entry with { Cells = updatedCells, UpdatedUtc = nowUtc }
                : entry);
        }

        var migrated = new SidFontFile
        {
            Manifest = font.Manifest with
            {
                UpdatedUtc = nowUtc,
                Coverage = ComputeCoverage(updatedEntries),
            },
            Bank = new SidFontBank { Entries = updatedEntries },
            Visuals = font.Visuals,
        };
        return (migrated, reclassified4v, reclassified6v, stripped1v);
    }

    private static float? ComputeMedian(List<float> values)
    {
        if (values.Count == 0)
            return null;
        values.Sort();
        int mid = values.Count / 2;
        return (values.Count & 1) == 1
            ? values[mid]
            : (values[mid - 1] + values[mid]) * 0.5f;
    }

    private static void WriteJsonEntry<T>(
        ZipArchive zip,
        string entryName,
        T value,
        JsonSerializerOptions options,
        CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(entryName, compressionLevel);
        using var stream = entry.Open();
        JsonSerializer.Serialize(stream, value, options);
    }

    private static T? ReadJsonEntry<T>(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        if (entry is null)
            return default;
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<T>(stream, SidFontJson.Options);
    }

    private readonly record struct TierCostKey(int ChipCount, int Voices, int MaxVoicesPerChip, int NeedsFilter, int WtRows, int KindRank);
    private sealed record TierCandidate(SidFontTier Tier, TierCostKey Cost, string Signature);

    private static TierCostKey GetCost(SidFontTier tier)
    {
        int chipCount = tier.Chips is { Count: > 0 } ? tier.Chips.Count : 1;
        int voices = Math.Max(1, tier.Voices);
        int maxVoicesPerChip = SidFontTierKinds.ComputeMaxVoicesPerChip(voices, chipCount);
        int needsFilter = tier.NeedsFilter ? 1 : 0;
        int wtRows = tier.TableCost?.WtRows ?? EstimateWtRows(tier);
        int kindRank = SidFontTierKinds.GetOrderRank(tier.Kind);
        return new TierCostKey(chipCount, voices, maxVoicesPerChip, needsFilter, wtRows, kindRank);
    }

    private static bool IsCostLessOrEqual(TierCostKey a, TierCostKey b) =>
        a.ChipCount <= b.ChipCount
        && a.Voices <= b.Voices
        && a.MaxVoicesPerChip <= b.MaxVoicesPerChip
        && a.NeedsFilter <= b.NeedsFilter
        && a.WtRows <= b.WtRows;

    private static int EstimateWtRows(SidFontTier tier)
    {
        if (tier.Layers.Count == 0)
            return 0;
        int max = 0;
        foreach (var layer in tier.Layers)
        {
            if (layer.Genome is { WtRows: { Count: > 0 } rows })
                max = Math.Max(max, rows.Count);
            else if (!string.IsNullOrWhiteSpace(layer.GenomeHex))
            {
                var g = layer.ResolveGenome();
                max = Math.Max(max, g.WtLen);
            }
        }
        return max;
    }

    private static string BuildLayerSignature(SidFontTier tier)
    {
        if (tier.Layers.Count == 0)
            return $"EMPTY:{tier.Voices}:{tier.Kind}";

        var sb = new StringBuilder(tier.Layers.Count * 96 + 8);
        sb.Append(tier.Voices);
        sb.Append('@');
        for (int i = 0; i < tier.Layers.Count; i++)
        {
            if (i > 0) sb.Append('|');
            var l = tier.Layers[i];
            var g = l.ResolveGenome();
            var f = l.ResolveFilter();
            sb.Append(l.Chip.ToLowerInvariant());
            sb.Append(':');
            AppendGenomeKey(sb, in g);
            sb.Append(':');
            AppendFilterKey(sb, in f);
            sb.Append(':');
            sb.Append(Math.Round(l.DetuneCents, 2).ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(l.LayerVol);
        }
        return sb.ToString();
    }

    private static unsafe void AppendGenomeKey(StringBuilder sb, in NativeSidGenome g)
    {
        NativeSidGenome copy = g;
        sb.Append($"{copy.Ad:X2}{copy.Sr:X2}{copy.GateTimer:X2}{copy.FirstWave:X2}");
        sb.Append($"{copy.HasVib:X2}{copy.VibDelay:X2}{copy.VibCmp:X2}{copy.VibShift:X2}");
        sb.Append($"{copy.WtLen:X2}{(byte)copy.WtLoop:X2}");
        int wtCount = Math.Clamp((int)copy.WtLen, 0, 16);
        for (int i = 0; i < wtCount; i++)
            sb.Append($"{copy.WtWave[i]:X2}{copy.WtNote[i]:X2}");
        sb.Append($"{copy.PtInit:X4}{copy.PtAttTicks:X2}{(byte)copy.PtAttDelta:X2}{copy.PtLfoTicks:X2}{copy.PtLfoSpeed:X2}");
        sb.Append(copy.RingModRatio.ToString("R", CultureInfo.InvariantCulture));
    }

    private static void AppendFilterKey(StringBuilder sb, in NativeFilterSpec f)
    {
        if (f.FiltEnabled == 0)
        {
            sb.Append("NOFLT");
            return;
        }
        sb.Append($"{f.FiltEnabled:X2}{f.FiltMode:X2}{f.FiltCutoff:X2}{f.FiltRes:X2}{f.FiltVoiceMask:X2}");
        sb.Append($"{f.FiltEnvStart:X2}{f.FiltEnvTicks:X2}{(byte)f.FiltEnvStep:X2}{(byte)f.FiltEnvDelta:X2}");
        sb.Append($"{f.FiltLfoTicks:X2}{f.FiltLfoSpeed:X2}");
        if (f.FiltStage2Delay > 0)
            sb.Append($"{f.FiltStage2Delay:X2}{f.FiltStage2Mode:X2}{f.FiltStage2Cutoff:X2}{f.FiltStage2ResMask:X2}");
    }
}
