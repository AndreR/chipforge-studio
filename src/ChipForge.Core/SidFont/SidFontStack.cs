using System.Globalization;

namespace ChipForge.Core.SidFont;

public sealed record SidFontResolvedCell(
    SidFontEntry Entry,
    SidFontCell Cell,
    SidFontFile SourcePack,
    bool IsExactMatch = false,
    SidFontCellAlias? ResolvedAlias = null);

public sealed record SidFontTierSelection(
    SidFontTier Tier,
    SidFontTier BaselineTier,
    float DeltaLoss);

/// <summary>
/// Multi-pack <c>.sidfont</c> stack supporting parallel loading, overlay precedence,
/// <c>user_locked</c> protection, Mix &amp; Match assembly, and resource-aware Pareto tier selection.
/// </summary>
public sealed class SidFontStack
{
    private readonly List<SidFontFile> _packs = [];
    private readonly bool _respectUserLock;
    private readonly Dictionary<string, (SidFontEntry Entry, SidFontFile Pack)> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (SidFontEntry Entry, SidFontFile Pack)> _byGmProgram = [];
    private readonly Dictionary<int, (SidFontEntry Entry, SidFontFile Pack)> _byGmPercNote = [];
    private readonly Dictionary<string, List<(SidFontEntry Entry, SidFontFile Pack)>> _byComboKey = new(StringComparer.Ordinal);

    public IReadOnlyList<SidFontFile> Packs => _packs;

    public SidFontStack(IEnumerable<SidFontFile>? packs = null, bool respectUserLock = true)
    {
        _respectUserLock = respectUserLock;
        if (packs is not null)
        {
            foreach (var p in packs)
                _packs.Add(p);
            RebuildIndexes();
        }
    }

    /// <summary>
    /// Loads multiple <c>.sidfont</c> archives in parallel while preserving the base-to-overlay priority order.
    /// </summary>
    public static SidFontStack LoadParallel(IEnumerable<string> paths, bool respectUserLock = true)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] pathArray = paths.ToArray();
        var loaded = new SidFontFile[pathArray.Length];

        Parallel.For(0, pathArray.Length, i =>
        {
            loaded[i] = SidFontArchive.Load(pathArray[i]);
        });

        return new SidFontStack(loaded, respectUserLock);
    }

    /// <summary>
    /// Asynchronously loads multiple <c>.sidfont</c> archives in parallel while preserving base-to-overlay priority order.
    /// </summary>
    public static async Task<SidFontStack> LoadParallelAsync(
        IEnumerable<string> paths,
        bool respectUserLock = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] pathArray = paths.ToArray();
        var tasks = new Task<SidFontFile>[pathArray.Length];
        for (int i = 0; i < pathArray.Length; i++)
        {
            string p = pathArray[i];
            tasks[i] = Task.Run(() => SidFontArchive.Load(p), cancellationToken);
        }

        SidFontFile[] loaded = await Task.WhenAll(tasks).ConfigureAwait(false);
        return new SidFontStack(loaded, respectUserLock);
    }

    /// <summary>
    /// Parses a single path or semicolon/comma-separated list of <c>.sidfont</c> pack paths
    /// into a <see cref="SidFontStack"/> (base-to-overlay priority order).
    /// </summary>
    public static SidFontStack? LoadFromPathSpec(string? pathSpec, bool respectUserLock = true)
    {
        if (string.IsNullOrWhiteSpace(pathSpec))
            return null;

        string trimmed = pathSpec.Trim();
        if (File.Exists(trimmed))
            return LoadParallel([trimmed], respectUserLock);

        string[] parts = trimmed.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length > 0 ? LoadParallel(parts, respectUserLock) : null;
    }

    public void AddPack(SidFontFile pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        _packs.Add(pack);
        RebuildIndexes();
    }

    public void RebuildIndexes()
    {
        _byId.Clear();
        _byGmProgram.Clear();
        _byGmPercNote.Clear();
        _byComboKey.Clear();

        foreach (var pack in _packs)
        {
            foreach (var entry in pack.Bank.Entries)
            {
                if (_byId.TryGetValue(entry.Id, out var existingById) && _respectUserLock && existingById.Entry.UserLocked && !entry.UserLocked)
                    continue;
                _byId[entry.Id] = (entry, pack);

                if (entry.GmProgram is { } prog)
                {
                    if (!(_byGmProgram.TryGetValue(prog, out var existingProg) && _respectUserLock && existingProg.Entry.UserLocked && !entry.UserLocked))
                        _byGmProgram[prog] = (entry, pack);
                }

                if (entry.GmPercNote is { } perc)
                {
                    if (!(_byGmPercNote.TryGetValue(perc, out var existingPerc) && _respectUserLock && existingPerc.Entry.UserLocked && !entry.UserLocked))
                        _byGmPercNote[perc] = (entry, pack);
                }

                if (entry.ComboLayers is { Count: >= 2 } comboLayers)
                {
                    string comboKey = SidFontEntry.BuildComboProgramKey(comboLayers.Select(l => l.Program));
                    if (!string.IsNullOrEmpty(comboKey))
                    {
                        if (!_byComboKey.TryGetValue(comboKey, out var comboList))
                        {
                            comboList = [];
                            _byComboKey[comboKey] = comboList;
                        }
                        comboList.Add((entry, pack));
                    }
                }
            }
        }
    }

    private (SidFontEntry Entry, SidFontFile Pack)? SelectWinnerWithMultispeed(
        IEnumerable<(SidFontEntry Entry, SidFontFile Pack)> candidates,
        int? targetMultispeed)
    {
        if (targetMultispeed is not { } target || target <= 0)
        {
            (SidFontEntry Entry, SidFontFile Pack)? winner = null;
            foreach (var c in candidates)
            {
                if (winner is { } w && _respectUserLock && w.Entry.UserLocked && !c.Entry.UserLocked)
                    continue;
                winner = c;
            }
            return winner;
        }

        // Group candidates by pack Multispeed, preserving stack order + UserLocked within each speed.
        var bySpeed = new Dictionary<int, (SidFontEntry Entry, SidFontFile Pack)>();
        foreach (var c in candidates)
        {
            int ms = Math.Max(1, c.Pack.Manifest.Multispeed);
            if (bySpeed.TryGetValue(ms, out var existing) && _respectUserLock && existing.Entry.UserLocked && !c.Entry.UserLocked)
                continue;
            bySpeed[ms] = c;
        }

        if (bySpeed.Count == 0)
            return null;

        if (bySpeed.TryGetValue(target, out var exact))
            return exact;

        int? bestLowerOrEqual = bySpeed.Keys.Where(ms => ms <= target).Cast<int?>().Max();
        if (bestLowerOrEqual is { } lowerMs)
            return bySpeed[lowerMs];

        int lowestHigher = bySpeed.Keys.Min();
        return bySpeed[lowestHigher];
    }

    public (SidFontEntry Entry, SidFontFile Pack)? ResolveById(string id, int? targetMultispeed = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (targetMultispeed is null)
            return _byId.TryGetValue(id, out var hit) ? hit : null;

        return SelectWinnerWithMultispeed(
            _packs.SelectMany(p => p.Bank.Entries
                .Where(e => string.Equals(e.Id, id, StringComparison.Ordinal))
                .Select(e => (e, p))),
            targetMultispeed);
    }

    /// <summary>
    /// Returns all available multispeed variants (1x, 2x, 4x, ...) for the given entry ID,
    /// ordered by multispeed ascending, with stack priority + user_locked applied per speed.
    /// </summary>
    public IReadOnlyList<(int Multispeed, SidFontEntry Entry, SidFontFile Pack)> GetSpeedVariantsById(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return [];

        var bySpeed = new SortedDictionary<int, (SidFontEntry Entry, SidFontFile Pack)>();
        foreach (var pack in _packs)
        {
            int ms = Math.Max(1, pack.Manifest.Multispeed);
            foreach (var entry in pack.Bank.Entries)
            {
                if (!string.Equals(entry.Id, id, StringComparison.Ordinal))
                    continue;
                if (bySpeed.TryGetValue(ms, out var existing) && _respectUserLock && existing.Entry.UserLocked && !entry.UserLocked)
                    continue;
                bySpeed[ms] = (entry, pack);
            }
        }

        return bySpeed.Select(kv => (kv.Key, kv.Value.Entry, kv.Value.Pack)).ToList();
    }

    public SidFontEntry? ResolveComboPrograms(IEnumerable<int> progs, int? targetMultispeed = null)
    {
        ArgumentNullException.ThrowIfNull(progs);
        string key = SidFontEntry.BuildComboProgramKey(progs);
        if (string.IsNullOrEmpty(key) || !_byComboKey.TryGetValue(key, out var indexed) || indexed.Count == 0)
            return null;

        return SelectWinnerWithMultispeed(indexed, targetMultispeed)?.Entry;
    }

    /// <summary>
    /// Resolves a Bass+Drum combo slot (e.g. 36, 38, 48, 49) from the cascading stack.
    /// Matches <c>combo:{slotId}_*</c> or <c>combo:{slotId}</c> (later packs win unless user_locked).
    /// </summary>
    public SidFontResolvedCell? ResolveComboSlot(int slotId, int? targetMultispeed = null)
    {
        string comboPrefix = $"combo:{slotId}_";
        string comboExact = $"combo:{slotId}";
        var matches = new List<(SidFontEntry Entry, SidFontFile Pack)>();

        foreach (var pack in _packs)
        {
            foreach (var entry in pack.Bank.Entries)
            {
                if (entry.Id.StartsWith(comboPrefix, StringComparison.OrdinalIgnoreCase)
                    || entry.Id.Equals(comboExact, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add((entry, pack));
                }
            }
        }

        if (SelectWinnerWithMultispeed(matches, targetMultispeed) is not var (winEntry, winPack))
            return null;
        var res = ResolveCell(winEntry, "mid", "any", "mid", "retrigger");
        return res is { } r
            ? new SidFontResolvedCell(winEntry, r.Cell, winPack, r.IsExactMatch, r.ResolvedAlias)
            : null;
    }

    public SidFontResolvedCell? ResolveEntryCell(
        string entryId,
        string register,
        string duration,
        string velocityBand,
        string articulation,
        int? targetMultispeed = null)
    {
        if (string.IsNullOrWhiteSpace(entryId))
            return null;
        if (ResolveById(entryId, targetMultispeed) is not var (entry, pack))
            return null;

        var res = ResolveCell(entry, register, duration, velocityBand, articulation);
        return res is { } r
            ? new SidFontResolvedCell(entry, r.Cell, pack, r.IsExactMatch, r.ResolvedAlias)
            : null;
    }

    public SidFontResolvedCell? ResolveGmProgram(
        int prog,
        string reg,
        string dur,
        string vel = "mid",
        string art = "retrigger",
        int? targetMultispeed = null)
    {
        (SidFontEntry Entry, SidFontFile Pack)? hit;
        if (targetMultispeed is null)
        {
            hit = _byGmProgram.TryGetValue(prog, out var h) ? h : null;
        }
        else
        {
            hit = SelectWinnerWithMultispeed(
                _packs.SelectMany(p => p.Bank.Entries
                    .Where(e => e.GmProgram == prog)
                    .Select(e => (e, p))),
                targetMultispeed);
        }

        if (hit is not var (entry, pack))
            return null;

        var resolved = ResolveCell(entry, reg, dur, vel, art);
        return resolved is null
            ? null
            : new SidFontResolvedCell(entry, resolved.Value.Cell, pack, resolved.Value.IsExactMatch, resolved.Value.ResolvedAlias);
    }

    public SidFontResolvedCell? ResolveGmPercussion(
        int note,
        string vel = "mid",
        string art = "retrigger",
        int? targetMultispeed = null)
    {
        (SidFontEntry Entry, SidFontFile Pack)? hit;
        if (targetMultispeed is null)
        {
            hit = _byGmPercNote.TryGetValue(note, out var h) ? h : null;
        }
        else
        {
            hit = SelectWinnerWithMultispeed(
                _packs.SelectMany(p => p.Bank.Entries
                    .Where(e => e.GmPercNote == note)
                    .Select(e => (e, p))),
                targetMultispeed);
        }

        if (hit is not var (entry, pack))
            return null;

        var resolved = ResolveCell(entry, "any", "short", vel, art);
        return resolved is null
            ? null
            : new SidFontResolvedCell(entry, resolved.Value.Cell, pack, resolved.Value.IsExactMatch, resolved.Value.ResolvedAlias);
    }

    public static (SidFontCell Cell, bool IsExactMatch, SidFontCellAlias? ResolvedAlias)? ResolveCell(
        SidFontEntry entry,
        string targetReg,
        string targetDur,
        string targetVel = "mid",
        string targetArt = "retrigger")
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Cells.Count == 0)
            return null;

        string reg = string.IsNullOrWhiteSpace(targetReg) ? "mid" : targetReg.Trim().ToLowerInvariant();
        string dur = string.IsNullOrWhiteSpace(targetDur) ? "any" : targetDur.Trim().ToLowerInvariant();
        string vel = string.IsNullOrWhiteSpace(targetVel) ? "mid" : targetVel.Trim().ToLowerInvariant();
        string art = string.IsNullOrWhiteSpace(targetArt) ? "retrigger" : targetArt.Trim().ToLowerInvariant();

        // 1. Exact cell match
        SidFontCell? exact = FindExactCell(entry.Cells, reg, dur, vel, art);
        if (exact is not null)
            return (exact, true, null);

        // 2. Explicit alias lookup (up to 4 hops with cycle detection)
        if (entry.Aliases is { Count: > 0 })
        {
            string currentKey = SidFontCellKey.Format(reg, dur, vel, art);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentKey };
            SidFontCellAlias? firstAlias = null;

            for (int hop = 0; hop < 4; hop++)
            {
                if (!TryGetAliasIgnoreCase(entry.Aliases, currentKey, out var alias) || alias is null)
                    break;

                firstAlias ??= alias;
                if (!SidFontCellKey.TryParse(alias.Target, out string tReg, out string tDur, out string tVel, out string tArt))
                    break;

                SidFontCell? targetCell = FindExactCell(entry.Cells, tReg, tDur, tVel, tArt);
                if (targetCell is not null)
                    return (targetCell, false, firstAlias);

                string nextKey = SidFontCellKey.Format(tReg, tDur, tVel, tArt);
                if (!visited.Add(nextKey))
                    break; // Cycle guard

                currentKey = nextKey;
            }
        }

        // 3. Heuristic fallback
        SidFontCell? fallback = SelectBestCell(entry.Cells, reg, dur, vel, art);
        return fallback is null ? null : (fallback, false, null);
    }

    private static SidFontCell? FindExactCell(
        IReadOnlyList<SidFontCell> cells,
        string reg,
        string dur,
        string vel,
        string art)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            if (string.Equals(c.Register, reg, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Duration, dur, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.VelocityBand, vel, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Articulation, art, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }
        return null;
    }

    private static bool TryGetAliasIgnoreCase(
        IReadOnlyDictionary<string, SidFontCellAlias> aliases,
        string key,
        out SidFontCellAlias? alias)
    {
        if (aliases.TryGetValue(key, out alias))
            return true;
        foreach (var kv in aliases)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                alias = kv.Value;
                return true;
            }
        }
        alias = null;
        return false;
    }

    public IReadOnlyList<SidFontEntry> GetAllEntries() =>
        _byId.Values.Select(v => v.Entry).ToList();

    public IReadOnlyDictionary<string, IReadOnlyList<SidFontEntry>> GetEntriesByCategory(int? targetMultispeed = null)
    {
        var grouped = new Dictionary<string, List<SidFontEntry>>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<SidFontEntry> resolvedEntries = targetMultispeed is null
            ? _byId.Values.Select(v => v.Entry)
            : _byId.Keys
                .Select(id => ResolveById(id, targetMultispeed)?.Entry)
                .OfType<SidFontEntry>();

        foreach (var entry in resolvedEntries)
        {
            string cat = string.IsNullOrWhiteSpace(entry.Category) ? SidFontCategories.User : entry.Category;
            if (!grouped.TryGetValue(cat, out var list))
            {
                list = [];
                grouped[cat] = list;
            }
            list.Add(entry);
        }

        var result = new Dictionary<string, IReadOnlyList<SidFontEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cat, list) in grouped)
        {
            list.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.Ordinal));
            result[cat] = list;
        }
        return result;
    }

    /// <summary>
    /// Selects the lowest-loss Pareto tier within <paramref name="cell"/> that satisfies the caller's
    /// voice, chip profile, filter availability, and wavetable row budget, and computes <see cref="SidFontTierSelection.DeltaLoss"/>
    /// relative to the cheapest feasible baseline tier.
    /// </summary>
    public static SidFontTierSelection? SelectBestTier(
        SidFontCell cell,
        int availableVoices,
        string[] availableChips,
        bool filterAllowed,
        int maxWtRows,
        string? preferredTierKind = null)
    {
        ArgumentNullException.ThrowIfNull(cell);
        ArgumentNullException.ThrowIfNull(availableChips);

        if (availableVoices <= 0 || availableChips.Length == 0 || cell.Tiers.Count == 0)
            return null;

        var feasible = new List<SidFontTier>();
        foreach (var tier in cell.Tiers)
        {
            int voices = Math.Max(1, tier.Voices);
            if (voices > availableVoices)
                continue;
            if (tier.NeedsFilter && !filterAllowed)
                continue;
            int wtRows = tier.TableCost?.WtRows ?? EstimateWtRows(tier);
            if (wtRows > maxWtRows)
                continue;
            if (!AreChipsAvailable(tier.Chips, availableChips))
                continue;

            feasible.Add(tier);
        }

        if (feasible.Count == 0)
            return null;

        // Baseline: cheapest feasible tier (fewest chips, fewest voices, no filter, fewest WT rows, lowest loss).
        SidFontTier baseline = feasible
            .OrderBy(t => Math.Max(1, t.Chips.Count))
            .ThenBy(t => Math.Max(1, t.Voices))
            .ThenBy(t => t.NeedsFilter ? 1 : 0)
            .ThenBy(t => t.TableCost?.WtRows ?? EstimateWtRows(t))
            .ThenBy(t => SidFontTierKinds.GetOrderRank(t.Kind))
            .ThenBy(t => t.Loss)
            .First();

        // Best quality: lowest loss among feasible tiers (tie-break by lower cost).
        SidFontTier best = feasible
            .OrderBy(t => t.Loss)
            .ThenBy(t => Math.Max(1, t.Voices))
            .ThenBy(t => Math.Max(1, t.Chips.Count))
            .ThenBy(t => t.NeedsFilter ? 1 : 0)
            .ThenBy(t => t.TableCost?.WtRows ?? EstimateWtRows(t))
            .First();

        if (!string.IsNullOrWhiteSpace(preferredTierKind))
        {
            var pref = feasible.FirstOrDefault(t => string.Equals(t.Kind, preferredTierKind, StringComparison.OrdinalIgnoreCase));
            if (pref is not null)
                best = pref;
        }

        float deltaLoss = Math.Max(0f, baseline.Loss - best.Loss);
        return new SidFontTierSelection(best, baseline, deltaLoss);
    }

    /// <summary>
    /// Combines arbitrary entries from loaded packs (by entry ID, taking active resolved pack or explicit source)
    /// into a standalone Mix &amp; Match <see cref="SidFontFile"/> with compacted <c>visuals.bin</c> indices.
    /// </summary>
    public SidFontFile BuildMixAndMatch(
        SidFontManifest manifest,
        IEnumerable<string> entryIds)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(entryIds);

        var picks = new List<(SidFontFile SourcePack, SidFontEntry Entry)>();
        foreach (string id in entryIds)
        {
            if (_byId.TryGetValue(id, out var hit))
                picks.Add((hit.Pack, hit.Entry));
        }
        return BuildMixAndMatch(manifest, picks);
    }

    public static SidFontFile BuildMixAndMatch(
        SidFontManifest manifest,
        IEnumerable<(SidFontFile SourcePack, SidFontEntry Entry)> selections)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(selections);

        var entries = new List<SidFontEntry>();
        var visuals = new List<SidFontVisualRecord>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (pack, entry) in selections)
        {
            if (!seenIds.Add(entry.Id))
                continue;
            entries.Add(SidFontArchive.CloneEntryWithRemappedVisuals(entry, pack.Visuals, visuals));
        }

        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return new SidFontFile
        {
            Manifest = manifest with
            {
                FormatVersion = 1,
                CreatedUtc = string.IsNullOrWhiteSpace(manifest.CreatedUtc) ? nowUtc : manifest.CreatedUtc,
                UpdatedUtc = nowUtc,
                Coverage = SidFontArchive.ComputeCoverage(entries),
            },
            Bank = new SidFontBank { Entries = entries },
            Visuals = visuals,
        };
    }

    private static SidFontCell? SelectBestCell(
        IReadOnlyList<SidFontCell> cells,
        string reg,
        string dur,
        string vel,
        string art)
    {
        if (cells.Count == 0)
            return null;

        string targetReg = string.IsNullOrWhiteSpace(reg) ? "mid" : reg.ToLowerInvariant();
        string targetDur = string.IsNullOrWhiteSpace(dur) ? "any" : dur.ToLowerInvariant();
        string targetVel = string.IsNullOrWhiteSpace(vel) ? "mid" : vel.ToLowerInvariant();
        string targetArt = string.IsNullOrWhiteSpace(art) ? "retrigger" : art.ToLowerInvariant();

        SidFontCell? best = null;
        int bestScore = int.MaxValue;

        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            int score = 0;

            string cReg = c.Register.ToLowerInvariant();
            if (cReg == targetReg) score += 0;
            else if (cReg == "mid") score += 20;
            else if (cReg == "any") score += 30;
            else score += 80;

            string cDur = c.Duration.ToLowerInvariant();
            if (cDur == targetDur) score += 0;
            else if (cDur == "any") score += 15;
            else if (cDur == "long") score += 40;
            else score += 50;

            string cVel = c.VelocityBand.ToLowerInvariant();
            if (cVel == targetVel) score += 0;
            else if (cVel == "mid") score += 10;
            else score += 40;

            string cArt = c.Articulation.ToLowerInvariant();
            if (cArt == targetArt) score += 0;
            else if (cArt == "retrigger") score += 5;
            else score += 30;

            if (score < bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        return best;
    }

    private static bool AreChipsAvailable(IReadOnlyList<string> requiredChips, string[] availableChips)
    {
        if (requiredChips.Count == 0)
            return availableChips.Length > 0;
        if (requiredChips.Count > availableChips.Length)
            return false;

        Span<bool> used = availableChips.Length <= 16
            ? stackalloc bool[availableChips.Length]
            : new bool[availableChips.Length];

        for (int i = 0; i < requiredChips.Count; i++)
        {
            string req = requiredChips[i];
            bool matched = false;
            for (int j = 0; j < availableChips.Length; j++)
            {
                if (!used[j] && string.Equals(availableChips[j], req, StringComparison.OrdinalIgnoreCase))
                {
                    used[j] = true;
                    matched = true;
                    break;
                }
            }
            if (!matched)
                return false;
        }
        return true;
    }

    private static int EstimateWtRows(SidFontTier tier)
    {
        int max = 0;
        foreach (var layer in tier.Layers)
        {
            if (layer.Genome is { WtRows: { Count: > 0 } rows })
                max = Math.Max(max, rows.Count);
            else if (!string.IsNullOrWhiteSpace(layer.GenomeHex))
                max = Math.Max(max, layer.ResolveGenome().WtLen);
        }
        return max;
    }
}
