using System.Globalization;

namespace ChipForge.Core.SidFont;

public readonly record struct SidFontCellLookup(
    SidFontCell? Cell,
    bool IsExactMatch,
    SidFontCellAlias? ResolvedAlias,
    bool IsSilentProbe);

public readonly record struct SidFontResolvedCellLookup(
    SidFontResolvedCell? Resolved,
    bool IsSilentProbe);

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
    private sealed record IndexSnapshot(
        SidFontFile[] Packs,
        Dictionary<string, (SidFontEntry Entry, SidFontFile Pack)> ById,
        Dictionary<int, (SidFontEntry Entry, SidFontFile Pack)> ByGmProgram,
        Dictionary<(int DrumKit, int Note), (SidFontEntry Entry, SidFontFile Pack)> ByGmPercKey,
        Dictionary<string, List<(SidFontEntry Entry, SidFontFile Pack)>> ByComboKey);

    private readonly Lock _writeLock = new();
    private readonly List<SidFontFile> _packs = [];
    private readonly bool _respectUserLock;
    private volatile IndexSnapshot _snapshot = new(
        [],
        new Dictionary<string, (SidFontEntry Entry, SidFontFile Pack)>(StringComparer.Ordinal),
        new Dictionary<int, (SidFontEntry Entry, SidFontFile Pack)>(),
        new Dictionary<(int DrumKit, int Note), (SidFontEntry Entry, SidFontFile Pack)>(),
        new Dictionary<string, List<(SidFontEntry Entry, SidFontFile Pack)>>(StringComparer.Ordinal));

    public IReadOnlyList<SidFontFile> Packs => _snapshot.Packs;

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
        lock (_writeLock)
        {
            _packs.Add(pack);
            RebuildIndexesLocked();
        }
    }

    public bool ReplacePackEntry(int packIndex, SidFontEntry updatedEntry, IReadOnlyList<SidFontVisualRecord>? updatedVisuals = null)
    {
        ArgumentNullException.ThrowIfNull(updatedEntry);
        lock (_writeLock)
        {
            if ((uint)packIndex >= (uint)_packs.Count)
                return false;

            var pack = _packs[packIndex];
            var entries = new List<SidFontEntry>(pack.Bank.Entries.Count + 1);
            bool replaced = false;
            foreach (var e in pack.Bank.Entries)
            {
                if (!replaced && string.Equals(e.Id, updatedEntry.Id, StringComparison.Ordinal))
                {
                    entries.Add(updatedEntry);
                    replaced = true;
                }
                else
                {
                    entries.Add(e);
                }
            }
            if (!replaced)
                entries.Add(updatedEntry);

            string activeProfile = pack.ResolveActiveProfile();
            var updatedBank = new SidFontBank { Entries = entries };
            var updatedProfileBanks = new Dictionary<string, SidFontBank>(pack.ProfileBanks, StringComparer.OrdinalIgnoreCase)
            {
                [activeProfile] = updatedBank,
            };
            _packs[packIndex] = new SidFontFile
            {
                Manifest = pack.Manifest,
                Bank = updatedBank,
                Visuals = updatedVisuals is not null ? [.. updatedVisuals] : pack.Visuals,
                ActiveProfile = activeProfile,
                ProfileBanks = updatedProfileBanks,
            };
            RebuildIndexesLocked();
            return true;
        }
    }

    public void RebuildIndexes()
    {
        lock (_writeLock)
        {
            RebuildIndexesLocked();
        }
    }

    private void RebuildIndexesLocked()
    {
        var packsCopy = _packs.ToArray();
        var byId = new Dictionary<string, (SidFontEntry Entry, SidFontFile Pack)>(StringComparer.Ordinal);
        var byGmProgram = new Dictionary<int, (SidFontEntry Entry, SidFontFile Pack)>();
        var byGmPercKey = new Dictionary<(int DrumKit, int Note), (SidFontEntry Entry, SidFontFile Pack)>();
        var byComboKey = new Dictionary<string, List<(SidFontEntry Entry, SidFontFile Pack)>>(StringComparer.Ordinal);

        foreach (var pack in packsCopy)
        {
            foreach (var entry in pack.Bank.Entries)
            {
                if (byId.TryGetValue(entry.Id, out var existingById) && _respectUserLock && existingById.Entry.UserLocked && !entry.UserLocked)
                    continue;
                byId[entry.Id] = (entry, pack);

                if (entry.GmProgram is { } prog)
                {
                    if (!(byGmProgram.TryGetValue(prog, out var existingProg) && _respectUserLock && existingProg.Entry.UserLocked && !entry.UserLocked))
                        byGmProgram[prog] = (entry, pack);
                }

                if (entry.GmPercNote is { } perc)
                {
                    var percKey = (entry.GmDrumKit ?? 0, perc);
                    if (!(byGmPercKey.TryGetValue(percKey, out var existingPerc) && _respectUserLock && existingPerc.Entry.UserLocked && !entry.UserLocked))
                        byGmPercKey[percKey] = (entry, pack);
                }

                if (entry.ComboLayers is { Count: >= 2 } comboLayers)
                {
                    string comboKey = SidFontEntry.BuildComboProgramKey(comboLayers.Select(l => l.Program));
                    if (!string.IsNullOrEmpty(comboKey))
                    {
                        if (!byComboKey.TryGetValue(comboKey, out var comboList))
                        {
                            comboList = [];
                            byComboKey[comboKey] = comboList;
                        }
                        comboList.Add((entry, pack));
                    }
                }
            }
        }

        _snapshot = new IndexSnapshot(packsCopy, byId, byGmProgram, byGmPercKey, byComboKey);
    }

    private (SidFontEntry Entry, SidFontFile Pack)? SelectWinnerWithMultispeed(
        IEnumerable<(SidFontEntry Entry, SidFontFile Pack, int Multispeed)> candidates,
        int? targetMultispeed)
    {
        if (targetMultispeed is not { } target || target <= 0)
        {
            (SidFontEntry Entry, SidFontFile Pack)? winner = null;
            foreach (var c in candidates)
            {
                if (winner is { } w && _respectUserLock && w.Entry.UserLocked && !c.Entry.UserLocked)
                    continue;
                winner = (c.Entry, c.Pack);
            }
            return winner;
        }

        // Group candidates by profile Multispeed, preserving stack order + UserLocked within each speed.
        var bySpeed = new Dictionary<int, (SidFontEntry Entry, SidFontFile Pack)>();
        foreach (var c in candidates)
        {
            int ms = Math.Max(1, c.Multispeed);
            if (bySpeed.TryGetValue(ms, out var existing) && _respectUserLock && existing.Entry.UserLocked && !c.Entry.UserLocked)
                continue;
            bySpeed[ms] = (c.Entry, c.Pack);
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

    private static IEnumerable<(SidFontEntry Entry, SidFontFile Pack, int Multispeed)> EnumerateAllProfileEntries(
        SidFontFile[] packs,
        Func<SidFontEntry, bool> predicate)
    {
        foreach (var pack in packs)
        {
            if (pack.ProfileBanks.Count > 1)
            {
                foreach (var (profileKey, bank) in pack.ProfileBanks)
                {
                    int ms = SidFontManifest.ParseProfileKey(profileKey).Multispeed;
                    foreach (var entry in bank.Entries)
                    {
                        if (predicate(entry))
                            yield return (entry, pack, ms);
                    }
                }
            }
            else
            {
                int ms = pack.GetActiveMultispeed();
                foreach (var entry in pack.Bank.Entries)
                {
                    if (predicate(entry))
                        yield return (entry, pack, ms);
                }
            }
        }
    }

    public (SidFontEntry Entry, SidFontFile Pack)? ResolveById(string id, int? targetMultispeed = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var snap = _snapshot;
        if (targetMultispeed is null)
            return snap.ById.TryGetValue(id, out var hit) ? hit : null;

        return SelectWinnerWithMultispeed(
            EnumerateAllProfileEntries(snap.Packs, e => string.Equals(e.Id, id, StringComparison.Ordinal)),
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

        var snap = _snapshot;
        var bySpeed = new SortedDictionary<int, (SidFontEntry Entry, SidFontFile Pack)>();
        foreach (var (entry, pack, ms) in EnumerateAllProfileEntries(snap.Packs, e => string.Equals(e.Id, id, StringComparison.Ordinal)))
        {
            if (bySpeed.TryGetValue(ms, out var existing) && _respectUserLock && existing.Entry.UserLocked && !entry.UserLocked)
                continue;
            bySpeed[ms] = (entry, pack);
        }

        return bySpeed.Select(kv => (kv.Key, kv.Value.Entry, kv.Value.Pack)).ToList();
    }

    public SidFontEntry? ResolveComboPrograms(IEnumerable<int> progs, int? targetMultispeed = null)
    {
        ArgumentNullException.ThrowIfNull(progs);
        string key = SidFontEntry.BuildComboProgramKey(progs);
        if (string.IsNullOrEmpty(key))
            return null;

        var snap = _snapshot;
        if (targetMultispeed is null)
        {
            if (!snap.ByComboKey.TryGetValue(key, out var indexed) || indexed.Count == 0)
                return null;
            return SelectWinnerWithMultispeed(indexed.Select(c => (c.Entry, c.Pack, c.Pack.GetActiveMultispeed())), null)?.Entry;
        }

        return SelectWinnerWithMultispeed(
            EnumerateAllProfileEntries(snap.Packs, e =>
                e.ComboLayers is { Count: >= 2 } cl
                && string.Equals(SidFontEntry.BuildComboProgramKey(cl.Select(l => l.Program)), key, StringComparison.Ordinal)),
            targetMultispeed)?.Entry;
    }

    /// <summary>
    /// Resolves a Bass+Drum combo slot (e.g. 36, 38, 48, 49) from the cascading stack.
    /// Matches <c>combo:{slotId}_*</c> or <c>combo:{slotId}</c> (later packs win unless user_locked).
    /// </summary>
    public SidFontResolvedCellLookup LookupComboSlot(int slotId, int? targetMultispeed = null)
    {
        string comboPrefix = $"combo:{slotId}_";
        string comboExact = $"combo:{slotId}";
        var snap = _snapshot;
        var matches = EnumerateAllProfileEntries(
            snap.Packs,
            entry => entry.Id.StartsWith(comboPrefix, StringComparison.OrdinalIgnoreCase)
                || entry.Id.Equals(comboExact, StringComparison.OrdinalIgnoreCase));

        if (SelectWinnerWithMultispeed(matches, targetMultispeed) is not var (winEntry, winPack))
            return default;
        var res = LookupCellStatic(winEntry, "mid", "any", "mid", "retrigger");
        if (res.IsSilentProbe)
            return new SidFontResolvedCellLookup(null, true);
        return res.Cell is not null
            ? new SidFontResolvedCellLookup(new SidFontResolvedCell(winEntry, res.Cell, winPack, res.IsExactMatch, res.ResolvedAlias), false)
            : default;
    }

    public SidFontResolvedCell? ResolveComboSlot(int slotId, int? targetMultispeed = null)
        => LookupComboSlot(slotId, targetMultispeed).Resolved;

    public SidFontCellLookup LookupCell(
        SidFontEntry entry,
        string targetReg,
        string targetDur,
        string targetVel = "mid",
        string targetArt = "retrigger")
        => LookupCellStatic(entry, targetReg, targetDur, targetVel, targetArt);

    public SidFontResolvedCellLookup LookupEntryCell(
        string entryId,
        string register,
        string duration,
        string velocityBand,
        string articulation,
        int? targetMultispeed = null)
    {
        if (string.IsNullOrWhiteSpace(entryId))
            return default;
        if (ResolveById(entryId, targetMultispeed) is not var (entry, pack))
            return default;

        var res = LookupCellStatic(entry, register, duration, velocityBand, articulation);
        if (res.IsSilentProbe)
            return new SidFontResolvedCellLookup(null, true);
        return res.Cell is not null
            ? new SidFontResolvedCellLookup(new SidFontResolvedCell(entry, res.Cell, pack, res.IsExactMatch, res.ResolvedAlias), false)
            : default;
    }

    public SidFontResolvedCell? ResolveEntryCell(
        string entryId,
        string register,
        string duration,
        string velocityBand,
        string articulation,
        int? targetMultispeed = null)
        => LookupEntryCell(entryId, register, duration, velocityBand, articulation, targetMultispeed).Resolved;

    public SidFontResolvedCellLookup LookupGmProgram(
        int prog,
        string reg,
        string dur,
        string vel = "mid",
        string art = "retrigger",
        int? targetMultispeed = null)
    {
        var snap = _snapshot;
        (SidFontEntry Entry, SidFontFile Pack)? hit;
        if (targetMultispeed is null)
        {
            hit = snap.ByGmProgram.TryGetValue(prog, out var h) ? h : null;
        }
        else
        {
            hit = SelectWinnerWithMultispeed(
                EnumerateAllProfileEntries(snap.Packs, e => e.GmProgram == prog),
                targetMultispeed);
        }

        if (hit is not var (entry, pack))
            return default;

        var res = LookupCellStatic(entry, reg, dur, vel, art);
        if (res.IsSilentProbe)
            return new SidFontResolvedCellLookup(null, true);
        return res.Cell is not null
            ? new SidFontResolvedCellLookup(new SidFontResolvedCell(entry, res.Cell, pack, res.IsExactMatch, res.ResolvedAlias), false)
            : default;
    }

    public SidFontResolvedCell? ResolveGmProgram(
        int prog,
        string reg,
        string dur,
        string vel = "mid",
        string art = "retrigger",
        int? targetMultispeed = null)
        => LookupGmProgram(prog, reg, dur, vel, art, targetMultispeed).Resolved;

    public SidFontResolvedCellLookup LookupGmPercussion(
        int note,
        string vel = "mid",
        string art = "retrigger",
        int? targetMultispeed = null,
        int drumKit = 0)
    {
        var snap = _snapshot;
        int kit = Math.Clamp(drumKit, 0, 127);
        (SidFontEntry Entry, SidFontFile Pack)? TryLookup(int k)
        {
            if (targetMultispeed is null)
                return snap.ByGmPercKey.TryGetValue((k, note), out var h) ? h : null;
            return SelectWinnerWithMultispeed(
                EnumerateAllProfileEntries(snap.Packs, e => e.GmPercNote == note && (e.GmDrumKit ?? 0) == k),
                targetMultispeed);
        }

        var hit = TryLookup(kit);
        if (hit is null && kit > 0)
            hit = TryLookup(0);

        if (hit is not var (entry, pack))
            return default;

        var res = LookupCellStatic(entry, "any", "short", vel, art);
        if (res.IsSilentProbe)
            return new SidFontResolvedCellLookup(null, true);
        return res.Cell is not null
            ? new SidFontResolvedCellLookup(new SidFontResolvedCell(entry, res.Cell, pack, res.IsExactMatch, res.ResolvedAlias), false)
            : default;
    }

    public SidFontResolvedCell? ResolveGmPercussion(
        int note,
        string vel = "mid",
        string art = "retrigger",
        int? targetMultispeed = null,
        int drumKit = 0)
        => LookupGmPercussion(note, vel, art, targetMultispeed, drumKit).Resolved;

    public static SidFontCellLookup LookupCellStatic(
        SidFontEntry entry,
        string targetReg,
        string targetDur,
        string targetVel = "mid",
        string targetArt = "retrigger")
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Cells.Count == 0)
            return default;

        string reg = string.IsNullOrWhiteSpace(targetReg) ? "mid" : targetReg.Trim().ToLowerInvariant();
        string dur = string.IsNullOrWhiteSpace(targetDur) ? "any" : targetDur.Trim().ToLowerInvariant();
        string vel = string.IsNullOrWhiteSpace(targetVel) ? "mid" : targetVel.Trim().ToLowerInvariant();
        string art = string.IsNullOrWhiteSpace(targetArt) ? "retrigger" : targetArt.Trim().ToLowerInvariant();

        // 1. Exact cell match
        SidFontCell? exact = FindExactCell(entry.Cells, reg, dur, vel, art);
        if (exact is not null)
            return new SidFontCellLookup(exact, true, null, false);

        // 2. Explicit alias lookup (up to 5 hops with cycle detection)
        var chain = ResolveAliasChain(entry, reg, dur, vel, art);
        if (chain.IsSilentProbe)
            return new SidFontCellLookup(null, false, chain.FirstAlias, true);
        if (chain.Target is not null)
            return new SidFontCellLookup(chain.Target, false, chain.FirstAlias, false);

        // 3. Heuristic fallback
        SidFontCell? fallback = SelectBestCell(entry.Cells, reg, dur, vel, art);
        return fallback is null ? default : new SidFontCellLookup(fallback, false, null, false);
    }

    public static (SidFontCell Cell, bool IsExactMatch, SidFontCellAlias? ResolvedAlias)? ResolveCell(
        SidFontEntry entry,
        string targetReg,
        string targetDur,
        string targetVel = "mid",
        string targetArt = "retrigger")
    {
        var r = LookupCellStatic(entry, targetReg, targetDur, targetVel, targetArt);
        return r.Cell is null ? null : (r.Cell, r.IsExactMatch, r.ResolvedAlias);
    }

    private static (SidFontCell? Target, SidFontCellAlias? FirstAlias, bool IsSilentProbe) ResolveAliasChain(
        SidFontEntry entry,
        string reg,
        string dur,
        string vel,
        string art)
    {
        if (entry.Aliases is not { Count: > 0 })
            return (null, null, false);

        string currentKey = SidFontCellKey.Format(reg, dur, vel, art);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentKey };
        SidFontCellAlias? firstAlias = null;

        for (int hop = 0; hop < 5; hop++)
        {
            if (!TryGetAliasIgnoreCase(entry.Aliases, currentKey, out var alias) || alias is null)
                break;

            if (alias.IsSilentProbe)
                return (null, firstAlias ?? alias, true);

            firstAlias ??= alias;
            if (!SidFontCellKey.TryParse(alias.Target, out string tReg, out string tDur, out string tVel, out string tArt))
                break;

            SidFontCell? targetCell = FindExactCell(entry.Cells, tReg, tDur, tVel, tArt);
            if (targetCell is not null)
                return (targetCell, firstAlias, false);

            string nextKey = SidFontCellKey.Format(tReg, tDur, tVel, tArt);
            if (!visited.Add(nextKey))
                break; // Cycle guard

            currentKey = nextKey;
        }
        return (null, firstAlias, false);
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
            if (c.Tiers.Count == 0)
                continue;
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

    public static bool IsSilentProbeAlias(
        SidFontEntry entry,
        string targetReg,
        string targetDur,
        string targetVel = "mid",
        string targetArt = "retrigger")
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Cells.Count == 0 || entry.Aliases is not { Count: > 0 })
            return false;

        string reg = string.IsNullOrWhiteSpace(targetReg) ? "mid" : targetReg.Trim().ToLowerInvariant();
        string dur = string.IsNullOrWhiteSpace(targetDur) ? "any" : targetDur.Trim().ToLowerInvariant();
        string vel = string.IsNullOrWhiteSpace(targetVel) ? "mid" : targetVel.Trim().ToLowerInvariant();
        string art = string.IsNullOrWhiteSpace(targetArt) ? "retrigger" : targetArt.Trim().ToLowerInvariant();
        if (FindExactCell(entry.Cells, reg, dur, vel, art) is not null)
            return false;

        return ResolveAliasChain(entry, reg, dur, vel, art).IsSilentProbe;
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
        _snapshot.ById.Values.Select(v => v.Entry).ToList();

    public IReadOnlyDictionary<string, IReadOnlyList<SidFontEntry>> GetEntriesByCategory(int? targetMultispeed = null)
    {
        var snap = _snapshot;
        var grouped = new Dictionary<string, List<SidFontEntry>>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<SidFontEntry> resolvedEntries = targetMultispeed is null
            ? snap.ById.Values.Select(v => v.Entry)
            : snap.ById.Keys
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
        string? preferredTierKind = null,
        int? maxVoicesPerChip = null)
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
            if (maxVoicesPerChip is { } maxVpc && maxVpc > 0)
            {
                int tierChips = tier.Chips is { Count: > 0 } ? tier.Chips.Count : 1;
                if (SidFontTierKinds.ComputeMaxVoicesPerChip(voices, tierChips) > maxVpc)
                    continue;
            }
            if (tier.NeedsFilter && !filterAllowed)
                continue;
            int wtRows = tier.TableCost?.WtRows ?? EstimateWtRows(tier);
            if (wtRows > maxWtRows)
                continue;
            if (!AreChipsAvailable(tier.Chips, availableChips))
                continue;

            if (!float.IsFinite(tier.Loss) || tier.Loss <= 0f || SidFontArchive.TierHasNoWaveform(tier))
                continue;
            feasible.Add(tier);
        }

        if (feasible.Count == 0)
            return null;

        // Baseline: cheapest feasible tier (fewest chips, fewest voices, no filter, fewest WT rows, lowest composite score).
        SidFontTier baseline = feasible
            .OrderBy(t => Math.Max(1, t.Chips.Count))
            .ThenBy(t => Math.Max(1, t.Voices))
            .ThenBy(t => t.NeedsFilter ? 1 : 0)
            .ThenBy(t => t.TableCost?.WtRows ?? EstimateWtRows(t))
            .ThenBy(t => SidFontTierKinds.GetOrderRank(t.Kind))
            .ThenBy(SidFontQualityGate.ComputeCompositeScore)
            .ThenBy(t => t.Loss)
            .First();

        // Best quality: lowest unified composite quality score among feasible tiers (tie-break by lower cost).
        SidFontTier best = feasible
            .OrderBy(SidFontQualityGate.ComputeCompositeScore)
            .ThenBy(t => t.Loss)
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

        var snap = _snapshot;
        var picks = new List<(SidFontFile SourcePack, SidFontEntry Entry)>();
        foreach (string id in entryIds)
        {
            if (snap.ById.TryGetValue(id, out var hit))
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
        string profileKey = SidFontManifest.BuildProfileKey(manifest.PrimaryChip, manifest.Multispeed);
        var bank = new SidFontBank { Entries = entries };
        return new SidFontFile
        {
            Manifest = manifest with
            {
                FormatVersion = SidFontArchive.FormatVersion,
                CreatedUtc = string.IsNullOrWhiteSpace(manifest.CreatedUtc) ? nowUtc : manifest.CreatedUtc,
                UpdatedUtc = nowUtc,
                DefaultProfile = profileKey,
                Profiles = [profileKey],
                Coverage = SidFontArchive.ComputeCoverage(entries),
            },
            Bank = bank,
            Visuals = visuals,
            ActiveProfile = profileKey,
            ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase) { [profileKey] = bank },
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
            if (c.Tiers.Count == 0)
                continue;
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
