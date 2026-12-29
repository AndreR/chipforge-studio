using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.Preview;

/// <summary>
/// Manages per-session SID instrument definitions, custom wavetables/genomes/filters,
/// speed/filter tables, variant routing rules, patch/.ins I/O, and SidFont tier imports.
/// </summary>
public sealed unsafe class CustomInstrumentStore
{
    private readonly ProjectAudioSession _session;

    internal readonly Dictionary<int, List<(byte Wave, byte Note)>> CustomWavetables = [];
    internal readonly Dictionary<int, HashSet<int>> CustomWavetableExternalSteps = [];
    internal readonly Dictionary<int, NativeSidGenome> CustomGenomes = [];
    internal readonly Dictionary<int, NativeFilterSpec> CustomFilters = [];
    internal readonly Dictionary<int, string> CustomRegressionInfo = [];
    internal readonly Dictionary<int, InstrumentVariantRule> VariantRules = [];
    internal readonly Dictionary<int, InstrumentDef> CustomizedInstruments = [];
    internal readonly HashSet<int> ManualAllowedIds = [];
    internal readonly List<(byte L, byte R)> CustomSpeedTable = [];
    internal readonly List<(byte L, byte R)> CustomFilterTable = [];

    internal bool HasCustomSpeedTable { get; set; }
    internal bool HasCustomFilterTable { get; set; }
    internal bool ManualInstrumentMode { get; set; }
    internal bool SuppressAutoAllocation { get; set; }
    internal SongTables? LastTables { get; set; }
    internal bool LastIs6581 { get; set; }

    public List<InstrumentDef> LastSidInstruments { get; internal set; } = [];

    public bool IsAutoAllocationSuppressed
    {
        get { lock (_session.StateLock) return SuppressAutoAllocation; }
    }

    public bool IsManualInstrumentMode
    {
        get { lock (_session.StateLock) return ManualInstrumentMode; }
    }

    public bool HasExportableCustomInstruments
    {
        get
        {
            lock (_session.StateLock)
                return ManualInstrumentMode || CustomizedInstruments.Count > 0 || LastSidInstruments.Count > 0;
        }
    }

    internal CustomInstrumentStore(ProjectAudioSession session)
    {
        _session = session;
    }

    internal List<(byte Wave, byte Note)> CacheCustomWavetableFromTablesLocked(
        int instId,
        SongTables tables,
        InstrumentDef ins)
    {
        var ext = new HashSet<int>();
        var wt = ProjectInstrumentApplier.ReadWavetableStepsFromTables(tables, ins.WtPtr, ins.PtPtr, ins.FtPtr, ext);
        if (wt.Count > 0)
        {
            CustomWavetables[instId] = wt;
            if (ext.Count > 0)
                CustomWavetableExternalSteps[instId] = ext;
            else
                CustomWavetableExternalSteps.Remove(instId);
        }
        else
        {
            CustomWavetables.Remove(instId);
            CustomWavetableExternalSteps.Remove(instId);
        }
        return wt;
    }

    internal void EnterManualModeLocked()
    {
        if (ManualInstrumentMode) return;
        ManualInstrumentMode = true;
        ManualAllowedIds.Clear();
        var tables = LastTables;
        foreach (var ins in LastSidInstruments)
        {
            ManualAllowedIds.Add(ins.Id);
            if (!CustomizedInstruments.ContainsKey(ins.Id))
                CustomizedInstruments[ins.Id] = ins.Clone();
            if (tables is not null)
            {
                if (!CustomWavetables.ContainsKey(ins.Id) && ins.WtPtr > 0)
                    CacheCustomWavetableFromTablesLocked(ins.Id, tables, ins);
                if (!CustomGenomes.ContainsKey(ins.Id))
                {
                    var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
                    if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;
                    CustomGenomes[ins.Id] = g;
                    if (ins.IsPerNoteFilter && ins.FtPtr > 0 && f.FiltEnabled != 0 && !CustomFilters.ContainsKey(ins.Id))
                        CustomFilters[ins.Id] = f;
                }
            }
            if (!_session.InstrumentArchive.HasBaselineLocked(ins.Id))
                _session.InstrumentArchive.RecordBaselineLocked(ins, "autotune", CustomRegressionInfo.GetValueOrDefault(ins.Id), overwrite: false);
        }
    }

    /// <summary>Clears all manual instrument edits, replacements, and deletions so the next render rebuilds auto instruments.</summary>
    public void ResetInstrumentCustomizations()
    {
        lock (_session.StateLock)
        {
            CustomizedInstruments.Clear();
            _session.InstrumentArchive.ClearLocked();
            ManualAllowedIds.Clear();
            ManualInstrumentMode = false;
            SuppressAutoAllocation = false;
            CustomWavetables.Clear();
            CustomWavetableExternalSteps.Clear();
            CustomGenomes.Clear();
            CustomFilters.Clear();
            CustomSpeedTable.Clear();
            HasCustomSpeedTable = false;
            CustomFilterTable.Clear();
            HasCustomFilterTable = false;
            CustomRegressionInfo.Clear();
            VariantRules.Clear();
            _session.MixOptimization.ClearAllLocked();
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsReset();
        _session.RaiseInstrumentsCustomized();
    }

    /// <summary>Marks an instrument as user-customized so subsequent preview renders preserve it instead of overwriting it.</summary>
    public void MarkInstrumentCustomized(InstrumentDef ins)
    {
        ArgumentNullException.ThrowIfNull(ins);
        lock (_session.StateLock)
        {
            EnterManualModeLocked();
            ManualAllowedIds.Add(ins.Id);
            CustomizedInstruments[ins.Id] = ins.Clone();
            int idx = LastSidInstruments.FindIndex(i => i.Id == ins.Id);
            if (idx >= 0)
            {
                var updated = LastSidInstruments.ToList();
                updated[idx] = ins.Clone();
                LastSidInstruments = updated;
            }
            _session.MixOptimization.OnInstrumentCustomizedLocked(ins.Id);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
    }

    /// <summary>
    /// Removes an instrument (and any unshared extra-layer sub-instruments) from the active list and
    /// customization state.
    /// </summary>
    public bool DeleteInstrument(int instId)
    {
        lock (_session.StateLock)
        {
            var target = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (target is null)
                return false;
            EnterManualModeLocked();
            SuppressAutoAllocation = true;

            var idsToRemove = new HashSet<int> { instId };
            if (target.DualLayerInstId > 0)
                idsToRemove.Add(target.DualLayerInstId);
            if (target.ExtraLayers is { Count: > 0 })
            {
                foreach (var ex in target.ExtraLayers)
                    if (ex.InstId > 0) idsToRemove.Add(ex.InstId);
            }

            // Never delete a sub-layer ID if another surviving instrument still references it,
            // unless the user explicitly asked to delete instId itself.
            foreach (var other in LastSidInstruments)
            {
                if (other.Id == instId) continue;
                if (other.DualLayerInstId > 0 && other.DualLayerInstId != instId)
                    idsToRemove.Remove(other.DualLayerInstId);
                if (other.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in other.ExtraLayers)
                        if (ex.InstId != instId) idsToRemove.Remove(ex.InstId);
                }
            }
            foreach (var ins in LastSidInstruments)
            {
                if (ins.BakedFromInstId > 0 && idsToRemove.Contains(ins.BakedFromInstId))
                    idsToRemove.Add(ins.Id);
            }

            var remaining = LastSidInstruments.Where(i => !idsToRemove.Contains(i.Id)).ToList();
            foreach (var rem in remaining)
                ClearRemovedLayerRefs(rem, idsToRemove);

            LastSidInstruments = remaining;
            SuppressAutoAllocation = true;
            foreach (int id in idsToRemove)
                RemoveInstrumentStateLocked(id);
            foreach (var cust in CustomizedInstruments.Values)
                ClearRemovedLayerRefs(cust, idsToRemove);
            _session.MixOptimization.CleanupMixOverlayAfterDeleteLocked(idsToRemove);
            _session.InvalidateAllocCacheAndBumpEpochLocked();

            // Re-home any variant group whose header (GroupId) was deleted so remaining members aren't orphaned.
            var remainingIds = remaining.Select(r => r.Id).ToHashSet();
            var orphanedGroups = VariantRules
                .Where(kv => remainingIds.Contains(kv.Key) && kv.Value.GroupId > 0 && !remainingIds.Contains(kv.Value.GroupId))
                .GroupBy(kv => kv.Value.GroupId)
                .ToList();
            foreach (var grp in orphanedGroups)
            {
                var members = remaining.Where(r => VariantRules.TryGetValue(r.Id, out var vr) && vr.GroupId == grp.Key)
                    .OrderBy(r => r.Id)
                    .ToList();
                if (members.Count == 0)
                    continue;
                int newGid = members[0].Id;
                string newGname = string.IsNullOrWhiteSpace(members[0].Name) ? grp.First().Value.GroupName : members[0].Name;
                foreach (var m in members)
                {
                    if (VariantRules.TryGetValue(m.Id, out var vr))
                    {
                        var updatedRule = vr with { GroupId = newGid, GroupName = newGname };
                        VariantRules[m.Id] = updatedRule;
                        m.AutoVariantRule = updatedRule;
                        if (CustomizedInstruments.TryGetValue(m.Id, out var custM))
                            custM.AutoVariantRule = updatedRule;
                    }
                }
            }
        }
        _session.RaiseInstrumentsCustomized();
        return true;
    }

    /// <summary>
    /// Removes all instruments belonging to <paramref name="groupId"/> (plus any unshared extra-layer
    /// sub-instruments) from the active list, provided at least one instrument outside the group remains.
    /// </summary>
    public bool DeleteInstrumentGroup(int groupId)
    {
        if (groupId <= 0)
            return false;
        lock (_session.StateLock)
        {
            var groupMembers = LastSidInstruments
                .Where(i => VariantRules.TryGetValue(i.Id, out var vr) && vr.GroupId == groupId)
                .ToList();
            if (groupMembers.Count == 0)
                return false;
            EnterManualModeLocked();

            var idsToRemove = new HashSet<int>(groupMembers.Select(m => m.Id));
            foreach (var m in groupMembers)
            {
                if (m.DualLayerInstId > 0) idsToRemove.Add(m.DualLayerInstId);
                if (m.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in m.ExtraLayers)
                        if (ex.InstId > 0) idsToRemove.Add(ex.InstId);
                }
            }

            foreach (var other in LastSidInstruments)
            {
                if (idsToRemove.Contains(other.Id)) continue;
                if (other.DualLayerInstId > 0) idsToRemove.Remove(other.DualLayerInstId);
                if (other.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in other.ExtraLayers)
                        idsToRemove.Remove(ex.InstId);
                }
            }
            foreach (var ins in LastSidInstruments)
            {
                if (ins.BakedFromInstId > 0 && idsToRemove.Contains(ins.BakedFromInstId))
                    idsToRemove.Add(ins.Id);
            }

            var remaining = LastSidInstruments.Where(i => !idsToRemove.Contains(i.Id)).ToList();

            foreach (var rem in remaining)
                ClearRemovedLayerRefs(rem, idsToRemove);

            LastSidInstruments = remaining;
            SuppressAutoAllocation = true;
            foreach (int id in idsToRemove)
                RemoveInstrumentStateLocked(id);
            foreach (var cust in CustomizedInstruments.Values)
                ClearRemovedLayerRefs(cust, idsToRemove);
            _session.MixOptimization.CleanupMixOverlayAfterDeleteLocked(idsToRemove);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
        return true;
    }

    internal void ApplyCustomizedInstruments(List<InstrumentDef> instruments, SongTables tables, bool is6581 = false)
    {
        lock (_session.StateLock)
            ApplyCustomizedInstrumentsLocked(instruments, tables, is6581);
    }

    internal void ApplyCustomizedInstrumentsLocked(List<InstrumentDef> instruments, SongTables tables, bool is6581 = false)
    {
        if (CustomizedInstruments.Count == 0 && !HasCustomSpeedTable && !HasCustomFilterTable)
            return;
        if (HasCustomSpeedTable)
        {
            tables.StL.Clear();
            tables.StR.Clear();
            foreach (var (l, r) in CustomSpeedTable)
            {
                tables.StL.Add(l);
                tables.StR.Add(r);
            }
        }
        if (HasCustomFilterTable)
        {
            tables.FtL.Clear();
            tables.FtR.Clear();
            tables.FtJumpTargets.Clear();
            foreach (var (l, r) in CustomFilterTable)
            {
                tables.FtL.Add(l);
                tables.FtR.Add(r);
            }
        }
        var emitter = new TableEmitter(tables);
        foreach (var (id, cust) in CustomizedInstruments.OrderBy(kv => kv.Key))
        {
            var clone = cust.Clone();
            int idx = instruments.FindIndex(i => i.Id == id);
            if (idx >= 0 && clone.WtPtr <= 0 && instruments[idx].WtPtr > 0)
                clone.WtPtr = instruments[idx].WtPtr;

            CustomWavetables.TryGetValue(id, out var customWt);
            CustomWavetableExternalSteps.TryGetValue(id, out var extWt);
            NativeSidGenome? customG = CustomGenomes.TryGetValue(id, out var cg) ? cg : null;
            NativeFilterSpec? customF = CustomFilters.TryGetValue(id, out var cf) ? cf : null;

            ProjectInstrumentApplier.ApplyCustomInstrumentToTables(clone, tables, emitter, is6581, customWt, customG, customF, extWt);

            if (idx >= 0)
                instruments[idx] = clone;
            else
                instruments.Add(clone);
        }
        instruments.Sort((a, b) => a.Id.CompareTo(b.Id));
    }

    public void ClearSidInstruments()
    {
        lock (_session.StateLock)
        {
            LastSidInstruments = [];
            _session.Playback.ClearStateLocked();
            LastTables = null;
            CustomWavetables.Clear();
            CustomWavetableExternalSteps.Clear();
            CustomGenomes.Clear();
            CustomFilters.Clear();
            CustomSpeedTable.Clear();
            HasCustomSpeedTable = false;
            CustomFilterTable.Clear();
            HasCustomFilterTable = false;
            CustomRegressionInfo.Clear();
            VariantRules.Clear();
            CustomizedInstruments.Clear();
            _session.InstrumentArchive.ClearLocked();
            ManualAllowedIds.Clear();
            ManualInstrumentMode = false;
            SuppressAutoAllocation = false;
            _session.MixOptimization.ClearAllLocked();
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
    }

    public void EnsureDefaultSidInstrumentsLoaded(bool is6581 = false, int multispeed = 1)
    {
        lock (_session.StateLock)
        {
            if (LastSidInstruments.Count > 0 && LastTables is not null)
                return;
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), is6581 ? "6581" : "8580", multispeed);
            LastSidInstruments = built.Instruments;
            LastTables = built.Tables;
            foreach (var ins in built.Instruments)
                _session.InstrumentArchive.RecordBaselineLocked(ins, "default", null, overwrite: false);
            _session.IncrementEpochLocked();
        }
    }

    public void SetInstrumentWavetableSteps(InstrumentDef ins, IReadOnlyList<(byte Wave, byte Note)> steps)
    {
        lock (_session.StateLock)
        {
            EnterManualModeLocked();
            ManualAllowedIds.Add(ins.Id);
            HashSet<int>? newExt = null;
            if (CustomWavetables.TryGetValue(ins.Id, out var prevWt)
                && CustomWavetableExternalSteps.TryGetValue(ins.Id, out var prevExt)
                && prevExt.Count > 0)
            {
                var prevExtPairs = new HashSet<(byte Wave, byte Note)>();
                foreach (int extIdx in prevExt)
                {
                    if (extIdx >= 0 && extIdx < prevWt.Count)
                        prevExtPairs.Add(prevWt[extIdx]);
                }
                for (int si = 0; si < steps.Count; si++)
                {
                    if (prevExtPairs.Contains(steps[si]))
                    {
                        newExt ??= [];
                        newExt.Add(si);
                    }
                }
            }
            CustomWavetables[ins.Id] = [.. steps];
            if (newExt is { Count: > 0 })
                CustomWavetableExternalSteps[ins.Id] = newExt;
            else
                CustomWavetableExternalSteps.Remove(ins.Id);
            CustomizedInstruments[ins.Id] = ins.Clone();
            _session.MixOptimization.OnInstrumentCustomizedLocked(ins.Id);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
    }

    public List<(int Step, byte Wave, byte Note)> GetInstrumentWavetableSteps(InstrumentDef ins)
    {
        lock (_session.StateLock)
        {
            if (CustomWavetables.TryGetValue(ins.Id, out var custom))
            {
                return custom.Select((s, i) => (i + 1, s.Wave, s.Note)).ToList();
            }
            if (LastTables is null || ins.WtPtr <= 0)
                return [];
            return ProjectInstrumentApplier.ReadWavetableStepsFromTables(LastTables, ins.WtPtr, ins.PtPtr, ins.FtPtr)
                .Select((s, i) => (i + 1, s.Wave, s.Note))
                .ToList();
        }
    }

    public InstrumentDef? CreateCustomInstrument(string name = "Custom SID")
    {
        InstrumentDef ins;
        lock (_session.StateLock)
        {
            if (LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
                return null;
            var usedIds = LastSidInstruments.Select(i => i.Id).ToHashSet();
            int nextId = AllocateInstrumentIdLocked(usedIds);
            if (nextId <= 0)
                return null;

            EnterManualModeLocked();
            ins = new InstrumentDef
            {
                Id = nextId,
                Name = name,
                Ad = 0x1A,
                Sr = 0xA6,
                FirstWave = 0x09,
                GateTimer = 0x02,
                VibDelay = 0x14,
                WtPtr = 1
            };
            CustomWavetables[ins.Id] = [(0x41, 0x00), (0xFF, 0x01)];
            CustomWavetableExternalSteps.Remove(ins.Id);
            var list = LastSidInstruments.ToList();
            list.Add(ins);
            LastSidInstruments = list;
            ManualAllowedIds.Add(ins.Id);
            CustomizedInstruments[ins.Id] = ins.Clone();
            _session.InstrumentArchive.RecordBaselineLocked(ins, "custom", overwrite: true);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
        return ins;
    }

    public string? GetInstrumentRegressionInfo(int instId)
    {
        lock (_session.StateLock)
            return CustomRegressionInfo.TryGetValue(instId, out var info) ? info : null;
    }

    public NativeSidGenome GetInstrumentGenome(int instId, InstrumentDef? ins = null)
    {
        lock (_session.StateLock)
        {
            if (CustomGenomes.TryGetValue(instId, out var g))
                return g;
            if (ins is not null && LastTables is not null)
                return BuildGenomeFromInstrumentLocked(ins, LastTables, 12);
        }
        return new NativeSidGenome
        {
            Ad = ins?.Ad ?? 0x19,
            Sr = ins?.Sr ?? 0xA6,
            GateTimer = ins?.GateTimer ?? 0x02,
            FirstWave = ins?.FirstWave ?? 0x09,
            VibDelay = ins?.VibDelay ?? 0,
            HasVib = (ins?.VibDelay ?? 0) > 0 ? (byte)1 : (byte)0,
            VibCmp = 4,
            VibShift = 5,
            PtInit = (ins?.PtPtr ?? 0) > 0 ? (ushort)0x800 : (ushort)0,
            MaxGateSec = 4.0f,
        };
    }

    public void SetInstrumentGenome(int instId, NativeSidGenome genome)
    {
        lock (_session.StateLock)
        {
            EnterManualModeLocked();
            ManualAllowedIds.Add(instId);
            CustomGenomes[instId] = genome;
            var existing = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (existing is not null)
                CustomizedInstruments[instId] = existing.Clone();
            _session.MixOptimization.OnInstrumentCustomizedLocked(instId);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
    }

    public NativeFilterSpec GetInstrumentFilter(int instId)
    {
        lock (_session.StateLock)
        {
            if (CustomFilters.TryGetValue(instId, out var f))
                return f;
            if (LastTables is not null && LastSidInstruments.FirstOrDefault(i => i.Id == instId) is { FtPtr: > 0 } ins)
            {
                var (_, rf, _, _) = GenomeTables.ReadGenomeDetailed(ins, LastTables);
                if (rf.FiltEnabled != 0)
                    return rf;
            }
            return new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = 0x07 };
        }
    }

    public void SetInstrumentFilter(int instId, NativeFilterSpec filter)
    {
        lock (_session.StateLock)
        {
            EnterManualModeLocked();
            ManualAllowedIds.Add(instId);
            CustomFilters[instId] = filter;
            var existing = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (existing is not null)
                CustomizedInstruments[instId] = existing.Clone();
            _session.MixOptimization.OnInstrumentCustomizedLocked(instId);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
    }

    public SidFontGenomeData GetInstrumentGenomeData(int instId, InstrumentDef? ins = null)
    {
        var g = GetInstrumentGenome(instId, ins);
        return SidFontGenomeData.FromNative(in g);
    }

    public void SetInstrumentGenomeData(int instId, SidFontGenomeData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        SetInstrumentGenome(instId, data.ToNative());
    }

    public SidFontFilterData GetInstrumentFilterData(int instId)
    {
        var f = GetInstrumentFilter(instId);
        return SidFontFilterData.FromNative(in f);
    }

    public void SetInstrumentFilterData(int instId, SidFontFilterData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        SetInstrumentFilter(instId, data.ToNative());
    }

    public static bool GenomeUsesPulse(SidFontGenomeData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var g = data.ToNative();
        return GenomeTables.GenomeUsesPulse(in g);
    }

    public List<(byte L, byte R)> GetCustomSpeedTable()
    {
        lock (_session.StateLock)
        {
            if (HasCustomSpeedTable)
                return [.. CustomSpeedTable];
            if (LastTables is { } t && t.StL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.StL.Count, t.StR.Count));
                var res = new List<(byte L, byte R)>(n);
                for (int i = 0; i < n; i++)
                    res.Add((t.StL[i], t.StR[i]));
                return res;
            }
            return [];
        }
    }

    public void SetCustomSpeedTable(IReadOnlyList<(byte L, byte R)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        lock (_session.StateLock)
        {
            EnterManualModeLocked();
            HasCustomSpeedTable = true;
            CustomSpeedTable.Clear();
            int n = Math.Min(Gt2Constants.MaxTableRows, rows.Count);
            for (int i = 0; i < n; i++)
                CustomSpeedTable.Add(rows[i]);
            if (LastTables is not null)
            {
                LastTables.StL.Clear();
                LastTables.StR.Clear();
                foreach (var (l, r) in CustomSpeedTable)
                {
                    LastTables.StL.Add(l);
                    LastTables.StR.Add(r);
                }
            }
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
    }

    public int EnsureSpeedTableRow(byte l, byte r)
    {
        int ptr = 0;
        bool added = false;
        lock (_session.StateLock)
        {
            if (!HasCustomSpeedTable && LastTables is { } t && t.StL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.StL.Count, t.StR.Count));
                for (int i = 0; i < n; i++)
                {
                    if (t.StL[i] == l && t.StR[i] == r)
                        return i + 1;
                }
            }
            for (int i = 0; i < CustomSpeedTable.Count; i++)
            {
                if (CustomSpeedTable[i].L == l && CustomSpeedTable[i].R == r)
                    return i + 1;
            }
            if (!HasCustomSpeedTable && LastTables is { } lt && lt.StL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(lt.StL.Count, lt.StR.Count));
                if (n >= Gt2Constants.MaxTableRows)
                    return 0;
                EnterManualModeLocked();
                for (int i = 0; i < n; i++)
                    CustomSpeedTable.Add((lt.StL[i], lt.StR[i]));
                HasCustomSpeedTable = true;
            }
            else if (CustomSpeedTable.Count >= Gt2Constants.MaxTableRows)
            {
                return 0;
            }
            else
            {
                EnterManualModeLocked();
                HasCustomSpeedTable = true;
            }
            CustomSpeedTable.Add((l, r));
            ptr = CustomSpeedTable.Count;
            if (LastTables is not null)
            {
                while (LastTables.StL.Count < ptr - 1)
                {
                    LastTables.StL.Add(0);
                    LastTables.StR.Add(0);
                }
                if (LastTables.StL.Count == ptr - 1)
                {
                    LastTables.StL.Add(l);
                    LastTables.StR.Add(r);
                }
                else
                {
                    LastTables.StL[ptr - 1] = l;
                    LastTables.StR[ptr - 1] = r;
                }
            }
            _session.InvalidateAllocCacheAndBumpEpochLocked();
            added = true;
        }
        if (added)
            _session.RaiseInstrumentsCustomized();
        return ptr;
    }

    public List<(byte L, byte R)> GetCustomFilterTable()
    {
        lock (_session.StateLock)
        {
            if (HasCustomFilterTable)
                return [.. CustomFilterTable];
            if (LastTables is { } t && t.FtL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.FtL.Count, t.FtR.Count));
                var res = new List<(byte L, byte R)>(n);
                for (int i = 0; i < n; i++)
                    res.Add((t.FtL[i], t.FtR[i]));
                return res;
            }
            return [];
        }
    }

    public int EnsureFilterTableEntry(
        bool is6581,
        byte mode = Gt2Constants.FilterLp,
        byte cutoff = 0x68,
        byte res = 0x05,
        byte voiceMask = 0x07)
    {
        _ = is6581;
        byte row0L = (byte)(0x80 | (mode & 0x70));
        if ((row0L & 0x70) == 0)
            row0L = Gt2Constants.FilterLp;
        byte row0R = (byte)(((res & 0x0F) << 4) | (voiceMask & 0x0F));
        int ptr = 0;
        bool added = false;

        lock (_session.StateLock)
        {
            if (!HasCustomFilterTable && LastTables is { } t && t.FtL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(t.FtL.Count, t.FtR.Count));
                for (int i = 0; i + 2 < n; i++)
                {
                    if (t.FtL[i] == row0L
                        && t.FtR[i] == row0R
                        && t.FtL[i + 1] == 0x00
                        && t.FtR[i + 1] == cutoff
                        && t.FtL[i + 2] == Gt2Constants.TableEndJump
                        && t.FtR[i + 2] == 0x00)
                    {
                        return i + 1;
                    }
                }
            }

            for (int i = 0; i + 2 < CustomFilterTable.Count; i++)
            {
                if (CustomFilterTable[i].L == row0L
                    && CustomFilterTable[i].R == row0R
                    && CustomFilterTable[i + 1].L == 0x00
                    && CustomFilterTable[i + 1].R == cutoff
                    && CustomFilterTable[i + 2].L == Gt2Constants.TableEndJump
                    && CustomFilterTable[i + 2].R == 0x00)
                {
                    return i + 1;
                }
            }

            if (!HasCustomFilterTable && LastTables is { } lt && lt.FtL.Count > 0)
            {
                int n = Math.Min(Gt2Constants.MaxTableRows, Math.Min(lt.FtL.Count, lt.FtR.Count));
                if (n + 3 > Gt2Constants.MaxTableRows)
                    return 0;
                EnterManualModeLocked();
                for (int i = 0; i < n; i++)
                    CustomFilterTable.Add((lt.FtL[i], lt.FtR[i]));
                HasCustomFilterTable = true;
            }
            else if (CustomFilterTable.Count + 3 > Gt2Constants.MaxTableRows)
            {
                return 0;
            }
            else
            {
                EnterManualModeLocked();
                HasCustomFilterTable = true;
            }
            ptr = CustomFilterTable.Count + 1;
            CustomFilterTable.Add((row0L, row0R));
            CustomFilterTable.Add((0x00, cutoff));
            CustomFilterTable.Add((Gt2Constants.TableEndJump, 0x00));

            if (LastTables is not null)
            {
                LastTables.FtL.Clear();
                LastTables.FtR.Clear();
                LastTables.FtJumpTargets.Clear();
                foreach (var (fl, fr) in CustomFilterTable)
                {
                    LastTables.FtL.Add(fl);
                    LastTables.FtR.Add(fr);
                }
            }
            _session.InvalidateAllocCacheAndBumpEpochLocked();
            added = true;
        }
        if (added)
            _session.RaiseInstrumentsCustomized();
        return ptr;
    }

    public InstrumentDef? BuildInstrumentFromSf2Progs(
        string? sf2Path,
        int[] gmProgs,
        string name,
        bool is6581,
        int multispeed = 1,
        double brightness = 0.0)
    {
        int[] progs = gmProgs.Length > 0 ? gmProgs : [73];
        const uint sr = 44100;
        byte is6581Byte = is6581 ? (byte)1 : (byte)0;
        string? cleanSf2 = string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path;

        (int Pitch, float GateSec, float TotalSec)[] probeSpecs =
        [
            (48, 0.45f, 0.65f),
            (60, 0.20f, 0.38f),
            (60, 0.60f, 0.80f),
            (72, 0.40f, 0.60f),
        ];

        var refWavs = new List<float[]>(probeSpecs.Length);
        var samples = new NativeNoteSample[probeSpecs.Length];
        fixed (int* pProgs = progs)
        {
            for (int i = 0; i < probeSpecs.Length; i++)
            {
                var (p, gSec, tSec) = probeSpecs[i];
                nuint needed = NativeDsp.chipforge_render_sf2_probe(
                    cleanSf2, pProgs, (nuint)progs.Length, p, gSec, tSec, sr, 0, null, 0);
                if (needed == 0)
                    throw new InvalidOperationException($"SF2 probe returned 0 samples for pitch {p}.");
                float[] wav = new float[(int)needed];
                fixed (float* pWav = wav)
                {
                    NativeDsp.chipforge_render_sf2_probe(
                        cleanSf2, pProgs, (nuint)progs.Length, p, gSec, tSec, sr, 0, pWav, (nuint)wav.Length);
                }
                refWavs.Add(wav);
                samples[i] = new NativeNoteSample { MidiPitch = p, GateSec = gSec, VelocityDyn = 0.95f };
            }
        }

        bool isNoiseSfx = progs.Any(p => p is 121 or 122 or 125 or 126 or 127);
        var seed = new NativeSidGenome
        {
            Ad = isNoiseSfx ? (byte)0x58 : (byte)0x19,
            Sr = isNoiseSfx ? (byte)0xC4 : (byte)0xA6,
            GateTimer = 0x02,
            FirstWave = 0x09,
            HasVib = isNoiseSfx ? (byte)0 : (byte)1,
            VibDelay = 0x12,
            VibCmp = 0x04,
            VibShift = 0x20,
            PtInit = isNoiseSfx ? (ushort)0 : (ushort)0x400,
            PtAttTicks = 8,
            PtAttDelta = 16,
            PtLfoTicks = 24,
            PtLfoSpeed = 12,
            WtLen = isNoiseSfx ? (byte)1 : (byte)2,
            WtLoop = isNoiseSfx ? (sbyte)0 : (sbyte)1,
            DurRows = 12,
            MaxGateSec = 2.0f
        };
        if (isNoiseSfx)
        {
            seed.WtWave[0] = 0x81; seed.WtNote[0] = 0xD0;
        }
        else
        {
            seed.WtWave[0] = 0x41; seed.WtNote[0] = 0x00;
            seed.WtWave[1] = 0x21; seed.WtNote[1] = 0x00;
        }

        var gridArr = RustAutotuneHook.BuildFilterGrid(
            cutoffs: [0x20, 0x38, 0x50, 0x68, 0x80, 0xA0, 0xC0],
            resonances: [1, 4, 8]);

        NativeSidGenome best = seed;
        NativeFilterSpec bestFilt = default;
        float initLoss = 0f;
        float bestLoss = 0f;

        using (var waveBatch = new NativeDsp.PinnedWaveBatch(refWavs))
        {
            fixed (float** ppWav = waveBatch.Ptrs)
            fixed (nuint* pLens = waveBatch.Lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                var seedGenomes = Enumerable.Repeat(seed, refWavs.Count).ToArray();
                float[] gridLosses = new float[gridArr.Length];
                fixed (NativeSidGenome* pSeedG = seedGenomes)
                fixed (NativeFilterSpec* pGrid = gridArr)
                fixed (float* pLosses = gridLosses)
                {
                    NativeDsp.chipforge_eval_filter_grid(
                        ppWav, pLens, pSamples, (nuint)samples.Length,
                        pSeedG, (nuint)seedGenomes.Length,
                        pGrid, (nuint)gridArr.Length,
                        sr, is6581Byte, multispeed, 1, (float)brightness, pLosses);
                }
                int bestGridIdx = 0;
                for (int gi = 1; gi < gridLosses.Length; gi++)
                {
                    if (gridLosses[gi] >= 0f && (gridLosses[bestGridIdx] < 0f || gridLosses[gi] < gridLosses[bestGridIdx]))
                        bestGridIdx = gi;
                }
                bestFilt = gridArr[bestGridIdx];

                NativeDsp.chipforge_optimize_instrument(
                    ppWav, pLens, pSamples, (nuint)samples.Length,
                    in seed, in bestFilt,
                    240, 1364, 1, sr,
                    is6581Byte, multispeed, (float)brightness,
                    out best, out initLoss, out bestLoss);

                var bestGenomes = Enumerable.Repeat(best, refWavs.Count).ToArray();
                fixed (NativeSidGenome* pBestG = bestGenomes)
                fixed (NativeFilterSpec* pGrid = gridArr)
                fixed (float* pLosses = gridLosses)
                {
                    NativeDsp.chipforge_eval_filter_grid(
                        ppWav, pLens, pSamples, (nuint)samples.Length,
                        pBestG, (nuint)bestGenomes.Length,
                        pGrid, (nuint)gridArr.Length,
                        sr, is6581Byte, multispeed, 1, (float)brightness, pLosses);
                }
                int fineIdx = 0;
                for (int gi = 1; gi < gridLosses.Length; gi++)
                {
                    if (gridLosses[gi] >= 0f && (gridLosses[fineIdx] < 0f || gridLosses[gi] < gridLosses[fineIdx]))
                        fineIdx = gi;
                }
                if (gridLosses[fineIdx] >= 0f && gridLosses[fineIdx] < bestLoss)
                {
                    bestFilt = gridArr[fineIdx];
                    bestLoss = gridLosses[fineIdx];
                }
            }
        }

        InstrumentDef ins;
        lock (_session.StateLock)
        {
            if (LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
                return null;
            var usedIds = LastSidInstruments.Select(i => i.Id).ToHashSet();
            int nextId = AllocateInstrumentIdLocked(usedIds);
            if (nextId <= 0)
                return null;
            EnterManualModeLocked();
            ins = new InstrumentDef
            {
                Id = nextId,
                Name = name,
                Ad = best.Ad,
                Sr = best.Sr,
                GateTimer = best.GateTimer,
                FirstWave = best.FirstWave,
                VibDelay = best.VibDelay,
                WtPtr = 1,
                PtPtr = best.PtInit > 0 ? 1 : 0,
                FtPtr = bestFilt.FiltEnabled != 0 ? 1 : 0,
            };

            var wt = new List<(byte Wave, byte Note)>();
            int wtLen = Math.Clamp((int)best.WtLen, 1, 16);
            for (int i = 0; i < wtLen; i++)
                wt.Add((best.WtWave[i], best.WtNote[i]));
            byte loopTarget = best.WtLoop >= 0 && best.WtLoop < wtLen ? (byte)(best.WtLoop + 1) : (byte)0;
            wt.Add((0xFF, loopTarget));
            CustomWavetables[ins.Id] = wt;
            CustomWavetableExternalSteps.Remove(ins.Id);
            CustomGenomes[ins.Id] = best;
            CustomFilters[ins.Id] = bestFilt;

            string filtTxt = bestFilt.FiltEnabled != 0
                ? $"Filt ${(bestFilt.FiltMode):X2} Cut ${bestFilt.FiltCutoff:X2} Res {bestFilt.FiltRes}"
                : "Filt Bypass";
            CustomRegressionInfo[ins.Id] = $"Loss {initLoss:F3} -> {bestLoss:F3} | {filtTxt} | Pt ${best.PtInit:X3}";

            var list = LastSidInstruments.ToList();
            list.Add(ins);
            LastSidInstruments = list;
            ManualAllowedIds.Add(ins.Id);
            CustomizedInstruments[ins.Id] = ins.Clone();
            _session.InstrumentArchive.RecordBaselineLocked(ins, "sf2", CustomRegressionInfo.GetValueOrDefault(ins.Id), overwrite: true);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
        return ins;
    }

    public InstrumentVariantRule? GetVariantRule(int instId)
    {
        lock (_session.StateLock)
            return VariantRules.TryGetValue(instId, out var r) ? r : null;
    }

    public bool TryGetPulseInfo(int instId, out ushort pulseInit, out byte pwmTicks, out byte pwmSpeed, out sbyte attDelta)
    {
        pulseInit = 0;
        pwmTicks = 0;
        pwmSpeed = 0;
        attDelta = 0;
        if (instId <= 0) return false;

        static bool IsOppositePair(byte a, byte b, out byte speed)
        {
            int sa = unchecked((sbyte)a);
            int sb = unchecked((sbyte)b);
            if (sa != 0 && sa == -sb && sa != -128)
            {
                speed = (byte)Math.Abs(sa);
                return true;
            }
            speed = 0;
            return false;
        }

        static bool ExtractFromPtRows(ReadOnlySpan<(byte L, byte R)> rows, int jumpOffset0Based,
            out ushort init, out byte ticks, out byte speed, out sbyte att)
        {
            init = 0;
            ticks = 0;
            speed = 0;
            att = 0;
            if (rows.Length == 0 || rows[0].L < 0x80 || rows[0].L == 0xFF)
                return false;

            init = (ushort)(((rows[0].L & 0x0F) << 8) | rows[0].R);
            if (rows.Length == 2 && jumpOffset0Based < 0 && rows[1].L is >= 1 and < 0x80 && rows[1].R != 0)
            {
                att = unchecked((sbyte)rows[1].R);
            }
            else if (rows.Length == 3 && jumpOffset0Based == 1
                     && rows[1].L is >= 1 and < 0x80 && rows[2].L == rows[1].L
                     && IsOppositePair(rows[1].R, rows[2].R, out byte sp3))
            {
                ticks = rows[1].L;
                speed = sp3;
            }
            else if (rows.Length == 4 && jumpOffset0Based == 2
                     && rows[1].L is >= 1 and < 0x80
                     && rows[2].L is >= 1 and < 0x80 && rows[3].L == rows[2].L
                     && IsOppositePair(rows[2].R, rows[3].R, out byte sp4))
            {
                att = unchecked((sbyte)rows[1].R);
                ticks = rows[2].L;
                speed = sp4;
            }
            else if (rows.Length >= 2)
            {
                int start = jumpOffset0Based >= 1 && jumpOffset0Based < rows.Length ? jumpOffset0Based : 1;
                for (int i = start; i < rows.Length; i++)
                {
                    if (rows[i].L is >= 1 and < 0x80 && rows[i].R != 0)
                    {
                        if (i + 1 < rows.Length && rows[i + 1].L == rows[i].L
                            && IsOppositePair(rows[i].R, rows[i + 1].R, out byte spPair))
                        {
                            ticks = rows[i].L;
                            speed = spPair;
                        }
                        else
                        {
                            att = unchecked((sbyte)rows[i].R);
                        }
                        break;
                    }
                }
            }
            return init > 0 || speed > 0 || att != 0;
        }

        lock (_session.StateLock)
        {
            if (CustomGenomes.TryGetValue(instId, out var g))
            {
                if (g.PtLen > 0)
                {
                    int len = Math.Clamp((int)g.PtLen, 1, 16);
                    Span<(byte L, byte R)> raw = stackalloc (byte, byte)[16];
                    for (int i = 0; i < len; i++)
                        raw[i] = (g.PtL[i], g.PtR[i]);
                    return ExtractFromPtRows(raw[..len], g.PtLoop, out pulseInit, out pwmTicks, out pwmSpeed, out attDelta);
                }
                pulseInit = g.PtInit;
                pwmTicks = g.PtLfoTicks;
                pwmSpeed = g.PtLfoSpeed;
                attDelta = g.PtAttDelta;
                return pulseInit > 0 || pwmSpeed > 0 || attDelta != 0;
            }
            if (LastTables is { } tables)
            {
                var ins = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
                if (ins is not null && ins.PtPtr >= 1 && ins.PtPtr <= tables.PtL.Count && ins.PtPtr <= tables.PtR.Count)
                {
                    Span<(byte L, byte R)> rows = stackalloc (byte, byte)[16];
                    int count = 0;
                    int jumpOffset = -1;
                    for (int idx0 = ins.PtPtr - 1; idx0 < tables.PtL.Count && idx0 < tables.PtR.Count; idx0++)
                    {
                        byte l = tables.PtL[idx0];
                        byte r = tables.PtR[idx0];
                        if (l == 0xFF)
                        {
                            int jumpTgt = tables.GetPtJumpTarget(idx0 + 1);
                            if (jumpTgt >= ins.PtPtr && jumpTgt < ins.PtPtr + count)
                                jumpOffset = jumpTgt - ins.PtPtr;
                            break;
                        }
                        if (count >= 16) break;
                        rows[count++] = (l, r);
                    }
                    return ExtractFromPtRows(rows[..count], jumpOffset, out pulseInit, out pwmTicks, out pwmSpeed, out attDelta);
                }
            }
        }
        return false;
    }

    public bool TryGetSubInstrumentParent(int instId, out int parentInstId, out string kind)
    {
        if (instId > 0)
        {
            lock (_session.StateLock)
            {
                foreach (var ins in LastSidInstruments)
                {
                    if (ins.Id == instId)
                        continue;
                    if (ins.DualLayerInstId == instId
                        || (ins.ExtraLayers is { Count: > 0 } && ins.ExtraLayers.Any(ex => ex.InstId == instId)))
                    {
                        parentInstId = ins.Id;
                        kind = "layer";
                        return true;
                    }
                }
                if (VariantRules.TryGetValue(instId, out var vr) && vr.GroupId > 0 && vr.GroupId != instId)
                {
                    parentInstId = vr.GroupId;
                    kind = "variant";
                    return true;
                }
            }
        }
        parentInstId = 0;
        kind = "";
        return false;
    }

    public void SetVariantRule(int instId, InstrumentVariantRule? rule)
    {
        lock (_session.StateLock)
        {
            if (rule is null)
                VariantRules.Remove(instId);
            else
                VariantRules[instId] = rule;
            var existing = LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (existing is not null)
                existing.AutoVariantRule = rule;
            if (CustomizedInstruments.TryGetValue(instId, out var cust))
                cust.AutoVariantRule = rule;
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
    }

    public IReadOnlyDictionary<int, InstrumentVariantRule> GetAllVariantRules()
    {
        lock (_session.StateLock)
            return new Dictionary<int, InstrumentVariantRule>(VariantRules);
    }

    public void RestoreVariantRules(IReadOnlyDictionary<int, InstrumentVariantRule>? rules)
    {
        lock (_session.StateLock)
        {
            VariantRules.Clear();
            if (rules is not null)
            {
                foreach (var (id, r) in rules)
                {
                    if (id > 0 && r is not null)
                        VariantRules[id] = r;
                }
            }
            foreach (var ins in LastSidInstruments)
                ins.AutoVariantRule = VariantRules.TryGetValue(ins.Id, out var vr) ? vr : null;
            foreach (var cust in CustomizedInstruments.Values)
                cust.AutoVariantRule = VariantRules.TryGetValue(cust.Id, out var vr) ? vr : null;
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
    }

    public int ResolveVariantInstrumentId(
        int primaryOrAnyInstId,
        int pitch,
        int velocity,
        float durationSec,
        bool isLegato)
    {
        lock (_session.StateLock)
        {
            var subLayerIds = new HashSet<int>();
            foreach (var ins in LastSidInstruments)
            {
                if (ins.DualLayerInstId > 0) subLayerIds.Add(ins.DualLayerInstId);
                if (ins.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in ins.ExtraLayers)
                        if (ex.InstId > 0) subLayerIds.Add(ex.InstId);
                }
            }

            if (subLayerIds.Contains(primaryOrAnyInstId))
                return primaryOrAnyInstId;

            if (!VariantRules.TryGetValue(primaryOrAnyInstId, out var baseRule) || baseRule.GroupId <= 0)
                return primaryOrAnyInstId;

            int gid = baseRule.GroupId;
            int bestId = primaryOrAnyInstId;
            double bestScore = double.MaxValue;
            foreach (var (id, rule) in VariantRules)
            {
                if (rule.GroupId != gid) continue;
                if (subLayerIds.Contains(id)) continue;
                if (!rule.Matches(pitch, velocity, durationSec, isLegato)) continue;
                double sc = rule.SpecificityScore();
                if (sc < bestScore || (sc == bestScore && id == primaryOrAnyInstId))
                {
                    bestScore = sc;
                    bestId = id;
                }
            }
            return bestId;
        }
    }

    public InstrumentDef? CloneAsVariant(int sourceInstId, InstrumentVariantRule? rule = null)
    {
        InstrumentDef clone;
        lock (_session.StateLock)
        {
            var list = LastSidInstruments.ToList();
            var src = list.FirstOrDefault(i => i.Id == sourceInstId);
            if (src is null) return null;
            if (list.Count >= Gt2Constants.MaxInstruments) return null;
            var usedIds = list.Select(i => i.Id).ToHashSet();
            int newId = AllocateInstrumentIdLocked(usedIds);
            if (newId <= 0) return null;
            EnterManualModeLocked();

            if (!VariantRules.TryGetValue(src.Id, out var srcRule) || srcRule.GroupId <= 0)
            {
                srcRule = new InstrumentVariantRule { GroupId = src.Id, GroupName = src.Name };
                VariantRules[src.Id] = srcRule;
                src.AutoVariantRule = srcRule;
                if (CustomizedInstruments.TryGetValue(src.Id, out var custSrc))
                    custSrc.AutoVariantRule = srcRule;
            }

            clone = new InstrumentDef
            {
                Id = newId,
                Name = src.Name,
                Ad = src.Ad,
                Sr = src.Sr,
                GateTimer = src.GateTimer,
                FirstWave = src.FirstWave,
                VibDelay = src.VibDelay,
                WtPtr = src.WtPtr,
                PtPtr = src.PtPtr,
                FtPtr = src.FtPtr,
                StPtr = src.StPtr,
            };

            if (CustomWavetables.TryGetValue(src.Id, out var wt))
                CustomWavetables[newId] = [.. wt];
            if (CustomWavetableExternalSteps.TryGetValue(src.Id, out var ext))
                CustomWavetableExternalSteps[newId] = [.. ext];
            else
                CustomWavetableExternalSteps.Remove(newId);
            if (CustomGenomes.TryGetValue(src.Id, out var g))
                CustomGenomes[newId] = g;
            if (CustomFilters.TryGetValue(src.Id, out var f))
                CustomFilters[newId] = f;
            if (CustomRegressionInfo.TryGetValue(src.Id, out var info))
                CustomRegressionInfo[newId] = info;

            var cloneRule = (rule ?? new InstrumentVariantRule()) with
            {
                GroupId = srcRule.GroupId,
                GroupName = srcRule.GroupName,
            };
            VariantRules[newId] = cloneRule;
            clone.AutoVariantRule = cloneRule;

            list.Add(clone);
            LastSidInstruments = list;
            ManualAllowedIds.Add(clone.Id);
            CustomizedInstruments[clone.Id] = clone.Clone();
            _session.InstrumentArchive.RecordBaselineLocked(clone, "variant", CustomRegressionInfo.GetValueOrDefault(clone.Id), overwrite: true);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
        return clone;
    }

    internal static int AllocateInstrumentIdLocked(HashSet<int> usedIds)
    {
        int next = usedIds.Count > 0 ? usedIds.Max() + 1 : 1;
        if (next <= Gt2Constants.MaxInstruments)
        {
            usedIds.Add(next);
            return next;
        }
        for (int candidate = 1; candidate <= Gt2Constants.MaxInstruments; candidate++)
        {
            if (usedIds.Add(candidate))
                return candidate;
        }
        return 0;
    }

    private InstrumentDef CloneSingleInstrumentLocked(InstrumentDef src, int newId, string newName)
    {
        var snap = CaptureSnapshotLocked(src);
        var copy = snap.Def.Clone();
        copy.Id = newId;
        copy.Name = newName;
        copy.AutoVariantRule = null;

        if (snap.Wavetable.Count > 0)
            CustomWavetables[newId] = snap.Wavetable.Select(s => (s.Wave, s.Note)).ToList();
        else if (CustomWavetables.TryGetValue(src.Id, out var wt))
            CustomWavetables[newId] = [.. wt];
        if (CustomWavetableExternalSteps.TryGetValue(src.Id, out var ext))
            CustomWavetableExternalSteps[newId] = [.. ext];
        else
            CustomWavetableExternalSteps.Remove(newId);

        CustomGenomes[newId] = CustomGenomes.TryGetValue(src.Id, out var cg) ? cg : snap.Genome.ToNative();
        if (CustomFilters.TryGetValue(src.Id, out var cf))
            CustomFilters[newId] = cf;
        else if (ProjectInstrumentApplier.HasNonZeroFilterData(snap.Filter))
            CustomFilters[newId] = snap.Filter.ToNative();
        if (CustomRegressionInfo.TryGetValue(src.Id, out var info))
            CustomRegressionInfo[newId] = info;

        VariantRules.Remove(newId);
        return copy;
    }

    public int DuplicateInstrument(int sourceInstId)
    {
        int newId;
        lock (_session.StateLock)
        {
            var list = LastSidInstruments.ToList();
            var src = list.FirstOrDefault(i => i.Id == sourceInstId);
            if (src is null)
                return 0;

            var byId = list.ToDictionary(i => i.Id);
            var subIds = new List<int>();
            var subSet = new HashSet<int> { src.Id };
            if (src.ExtraLayers is { Count: > 0 } extra)
            {
                foreach (var ex in extra)
                {
                    if (ex.InstId > 0 && byId.ContainsKey(ex.InstId) && subSet.Add(ex.InstId))
                        subIds.Add(ex.InstId);
                }
            }
            if (src.DualLayerInstId > 0 && byId.ContainsKey(src.DualLayerInstId) && subSet.Add(src.DualLayerInstId))
                subIds.Add(src.DualLayerInstId);

            if (list.Count + 1 + subIds.Count > Gt2Constants.MaxInstruments)
                return 0;

            var usedIds = list.Select(i => i.Id).ToHashSet();
            newId = AllocateInstrumentIdLocked(usedIds);
            if (newId <= 0)
                return 0;

            var subIdMap = new Dictionary<int, int>(subIds.Count);
            foreach (int oldSubId in subIds)
            {
                int newSubId = AllocateInstrumentIdLocked(usedIds);
                if (newSubId <= 0)
                    return 0;
                subIdMap[oldSubId] = newSubId;
            }

            EnterManualModeLocked();

            static string CopyName(InstrumentDef d) =>
                $"{(string.IsNullOrWhiteSpace(d.Name) ? $"Inst #{d.Id:D2}" : d.Name.Trim())} (Copy)";

            var copy = CloneSingleInstrumentLocked(src, newId, CopyName(src));
            if (src.DualLayerInstId > 0)
                copy.DualLayerInstId = subIdMap.GetValueOrDefault(src.DualLayerInstId, 0);
            if (src.ExtraLayers is { Count: > 0 } srcExtra)
            {
                var mappedExtra = srcExtra
                    .Select(ex => ex with { InstId = subIdMap.GetValueOrDefault(ex.InstId, 0) })
                    .Where(ex => ex.InstId > 0)
                    .ToList();
                copy.ExtraLayers = mappedExtra.Count > 0 ? mappedExtra : null;
            }

            list.Add(copy);
            ManualAllowedIds.Add(newId);
            CustomizedInstruments[newId] = copy.Clone();
            _session.InstrumentArchive.RecordBaselineLocked(copy, "manual", CustomRegressionInfo.GetValueOrDefault(newId), overwrite: true);

            foreach (int oldSubId in subIds)
            {
                var subSrc = byId[oldSubId];
                int newSubId = subIdMap[oldSubId];
                var subCopy = CloneSingleInstrumentLocked(subSrc, newSubId, CopyName(subSrc));
                subCopy.DualLayerInstId = 0;
                subCopy.ExtraLayers = null;
                list.Add(subCopy);
                ManualAllowedIds.Add(newSubId);
                CustomizedInstruments[newSubId] = subCopy.Clone();
                _session.InstrumentArchive.RecordBaselineLocked(subCopy, "manual", CustomRegressionInfo.GetValueOrDefault(newSubId), overwrite: true);
            }

            LastSidInstruments = list;
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
        return newId;
    }

    public InstrumentDef? ImportOrReplaceFromSidFontTier(
        SidFontTier tier,
        string name,
        int? replaceInstrumentId = null,
        InstrumentVariantRule? variantRule = null,
        int? attachToGroupId = null)
    {
        ArgumentNullException.ThrowIfNull(tier);
        if (tier.Layers.Count == 0)
            return null;

        InstrumentDef BuildCustomFromLayer(SidFontLayer layer, int id, string instName, string regInfo)
        {
            var g = layer.ResolveGenome();
            var f = layer.ResolveFilter();
            var def = new InstrumentDef
            {
                Id = id,
                Name = instName,
                Ad = g.Ad,
                Sr = g.Sr,
                GateTimer = g.GateTimer,
                FirstWave = g.FirstWave,
                VibDelay = g.VibDelay,
                WtPtr = 1,
                PtPtr = (GenomeTables.GenomeUsesPulse(in g) || g.PtLen > 0) ? 1 : 0,
                FtPtr = f.FiltEnabled != 0 ? 1 : 0,
                StPtr = (g.HasVib != 0 && g.VibShift > 0) ? 1 : 0,
                IsPerNoteFilter = f.FiltEnabled != 0,
            };

            var wt = new List<(byte Wave, byte Note)>();
            int wtLen = Math.Clamp((int)g.WtLen, 1, 16);
            for (int i = 0; i < wtLen; i++)
                wt.Add((g.WtWave[i], g.WtNote[i]));
            byte loopTarget = g.WtLoop >= 0 && g.WtLoop < wtLen ? (byte)(g.WtLoop + 1) : (byte)0;
            wt.Add((0xFF, loopTarget));

            CustomWavetables[def.Id] = wt;
            CustomWavetableExternalSteps.Remove(def.Id);
            CustomGenomes[def.Id] = g;
            CustomFilters[def.Id] = f;
            CustomRegressionInfo[def.Id] = regInfo;
            return def;
        }

        InstrumentDef ins;
        lock (_session.StateLock)
        {
            var list = LastSidInstruments.ToList();
            int existingIdx = replaceInstrumentId is { } rid
                ? list.FindIndex(i => i.Id == rid)
                : -1;
            var oldSubLayerIds = new HashSet<int>();
            if (existingIdx >= 0)
            {
                var oldIns = list[existingIdx];
                if (oldIns.DualLayerInstId > 0) oldSubLayerIds.Add(oldIns.DualLayerInstId);
                if (oldIns.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in oldIns.ExtraLayers)
                        if (ex.InstId > 0) oldSubLayerIds.Add(ex.InstId);
                }
                foreach (var other in list)
                {
                    if (other.Id == oldIns.Id) continue;
                    if (other.DualLayerInstId > 0) oldSubLayerIds.Remove(other.DualLayerInstId);
                    if (other.ExtraLayers is { Count: > 0 })
                    {
                        foreach (var ex in other.ExtraLayers)
                            oldSubLayerIds.Remove(ex.InstId);
                    }
                }
            }
            int resultingCount = list.Count - oldSubLayerIds.Count + (existingIdx >= 0 ? 0 : 1) + Math.Max(0, tier.Layers.Count - 1);
            if (resultingCount > Gt2Constants.MaxInstruments)
                return null;

            var usedIds = list.Where(i => !oldSubLayerIds.Contains(i.Id)).Select(i => i.Id).ToHashSet();
            int id;
            if (existingIdx >= 0)
            {
                id = list[existingIdx].Id;
            }
            else
            {
                id = AllocateInstrumentIdLocked(usedIds);
                if (id <= 0)
                    return null;
                usedIds.Add(id);
            }
            EnterManualModeLocked();

            string cleanName = string.IsNullOrWhiteSpace(name) ? $"SidFont #{id:D2}" : name.Trim();
            string regInfo = $"SidFont · {tier.Kind} · Loss {tier.Loss:F3}";
            ins = BuildCustomFromLayer(tier.Layers[0], id, cleanName, regInfo);

            if (existingIdx >= 0)
                list[existingIdx] = ins;
            else
                list.Add(ins);

            if (oldSubLayerIds.Count > 0)
            {
                list.RemoveAll(i => oldSubLayerIds.Contains(i.Id));
                foreach (int oldSubId in oldSubLayerIds)
                    RemoveInstrumentStateLocked(oldSubId);
            }

            if (tier.Layers.Count > 1)
            {
                bool isCrossSid = string.Equals(tier.Kind, SidFontTierKinds.CrossSid2v, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tier.Kind, SidFontTierKinds.CrossSid3v, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tier.Kind, SidFontTierKinds.CrossSid4v, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tier.Kind, SidFontTierKinds.CrossSid6v, StringComparison.OrdinalIgnoreCase)
                    || tier.Chips.Count > 1;
                var extraSpecs = new List<ExtraVoiceLayerSpec>(tier.Layers.Count - 1);

                for (int li = 1; li < tier.Layers.Count; li++)
                {
                    var subLayer = tier.Layers[li];
                    int subId = AllocateInstrumentIdLocked(usedIds);
                    if (subId <= 0)
                        return null;
                    usedIds.Add(subId);
                    var subDef = BuildCustomFromLayer(subLayer, subId, $"SL{li} {cleanName}", regInfo);
                    list.Add(subDef);
                    ManualAllowedIds.Add(subDef.Id);
                    CustomizedInstruments[subDef.Id] = subDef.Clone();
                    _session.InstrumentArchive.RecordBaselineLocked(subDef, "sidfont", regInfo, overwrite: true);
                    extraSpecs.Add(new ExtraVoiceLayerSpec(
                        InstId: subId,
                        CrossChip: isCrossSid,
                        TargetChipOffset: li,
                        DetuneCents: subLayer.DetuneCents,
                        LayerVol: subLayer.LayerVol));
                }

                if (extraSpecs.Count > 0)
                {
                    ins.ExtraLayers = extraSpecs;
                    ins.DualLayerInstId = extraSpecs[0].InstId;
                }
            }

            if (attachToGroupId is { } gid && gid > 0)
            {
                var grpPrimary = list.FirstOrDefault(i => i.Id == gid);
                string grpName = grpPrimary?.Name ?? ins.Name;
                if (!VariantRules.TryGetValue(gid, out var pRule) || pRule.GroupId <= 0)
                {
                    pRule = new InstrumentVariantRule { GroupId = gid, GroupName = grpName };
                    VariantRules[gid] = pRule;
                    if (grpPrimary is not null)
                        grpPrimary.AutoVariantRule = pRule;
                    if (CustomizedInstruments.TryGetValue(gid, out var custGrp))
                        custGrp.AutoVariantRule = pRule;
                }
                var insRule = (variantRule ?? new InstrumentVariantRule()) with
                {
                    GroupId = gid,
                    GroupName = grpName,
                };
                VariantRules[ins.Id] = insRule;
                ins.AutoVariantRule = insRule;
            }
            else if (variantRule is not null)
            {
                var insRule = variantRule with
                {
                    GroupId = variantRule.GroupId > 0 ? variantRule.GroupId : ins.Id,
                    GroupName = string.IsNullOrWhiteSpace(variantRule.GroupName) ? ins.Name : variantRule.GroupName,
                };
                VariantRules[ins.Id] = insRule;
                ins.AutoVariantRule = insRule;
            }

            LastSidInstruments = list;
            ManualAllowedIds.Add(ins.Id);
            CustomizedInstruments[ins.Id] = ins.Clone();
            _session.InstrumentArchive.RecordBaselineLocked(ins, "sidfont", regInfo, overwrite: true);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
        return ins;
    }

    internal void RemoveInstrumentStateLocked(int id)
    {
        ManualAllowedIds.Remove(id);
        CustomizedInstruments.Remove(id);
        _session.InstrumentArchive.RemoveInstrumentLocked(id);
        CustomWavetables.Remove(id);
        CustomWavetableExternalSteps.Remove(id);
        CustomGenomes.Remove(id);
        CustomFilters.Remove(id);
        CustomRegressionInfo.Remove(id);
        VariantRules.Remove(id);
        _session.MixOptimization.RemoveInstrumentFlagsLocked(id);
    }

    internal NativeFilterSpec ResolveInstrumentFilterLocked(InstrumentDef ins, SongTables tables)
    {
        if (CustomFilters.TryGetValue(ins.Id, out var cf))
            return cf;
        if (ins.FtPtr > 0 && ins.FtPtr <= tables.FtL.Count)
        {
            var (_, rf, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
            if (rf.FiltEnabled != 0)
                return rf;
        }
        return default;
    }

    internal ProjectInstrumentSnapshot CaptureSnapshotLocked(InstrumentDef ins)
    {
        var tables = LastTables ?? new SongTables();
        HashSet<int>? capturedExtSteps = CustomWavetableExternalSteps.TryGetValue(ins.Id, out var storedExt) && storedExt.Count > 0
            ? [.. storedExt]
            : null;
        List<SidFontWtRow> wtRows;
        if (CustomWavetables.TryGetValue(ins.Id, out var cwt))
        {
            wtRows = cwt.Select(s => new SidFontWtRow(s.Wave, s.Note)).ToList();
        }
        else
        {
            var extFromWt = new HashSet<int>();
            wtRows = ProjectInstrumentApplier.ReadWavetableStepsFromTables(tables, ins.WtPtr, ins.PtPtr, ins.FtPtr, extFromWt)
                .Select(s => new SidFontWtRow(s.Wave, s.Note))
                .ToList();
            if (extFromWt.Count > 0)
                capturedExtSteps ??= extFromWt;
        }

        NativeSidGenome g;
        if (CustomGenomes.TryGetValue(ins.Id, out var storedGenome))
        {
            g = BuildGenomeFromInstrumentLocked(ins, tables, storedGenome.DurRows, sanitizeExternalJumps: true);
        }
        else
        {
            var (rg, _, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
            if (rg.MaxGateSec <= 0.0f) rg.MaxGateSec = 4.0f;
            if (CustomWavetables.TryGetValue(ins.Id, out var customWt))
                ProjectInstrumentApplier.ApplyCustomWavetableToGenome(
                    ref rg, customWt, CustomWavetableExternalSteps.GetValueOrDefault(ins.Id), sanitizeExternalJumps: true);
            else if (ins.WtPtr > 0)
            {
                var extFromTables = new HashSet<int>();
                var wtFromTables = ProjectInstrumentApplier.ReadWavetableStepsFromTables(tables, ins.WtPtr, ins.PtPtr, ins.FtPtr, extFromTables);
                if (wtFromTables.Count > 0)
                {
                    ProjectInstrumentApplier.ApplyCustomWavetableToGenome(ref rg, wtFromTables, extFromTables, sanitizeExternalJumps: true);
                    if (extFromTables.Count > 0)
                        capturedExtSteps ??= extFromTables;
                }
            }
            g = rg;
        }
        NativeFilterSpec f = ResolveInstrumentFilterLocked(ins, tables);

        return new ProjectInstrumentSnapshot
        {
            Def = ins.Clone(),
            Wavetable = wtRows,
            Genome = SidFontGenomeData.FromNative(in g),
            Filter = SidFontFilterData.FromNative(in f),
            ExternalWtSteps = capturedExtSteps is { Count: > 0 } ? [.. capturedExtSteps.OrderBy(x => x)] : null,
        };
    }

    public ProjectInstrumentSnapshot ExportInstrumentPatch(InstrumentDef ins)
    {
        ArgumentNullException.ThrowIfNull(ins);
        lock (_session.StateLock)
            return CaptureSnapshotLocked(ins);
    }

    public InstrumentDef? ImportInstrumentPatch(
        string name,
        byte ad,
        byte sr,
        byte gateTimer,
        byte firstWave,
        byte vibDelay,
        IReadOnlyList<SidFontWtRow>? wtSteps,
        SidFontGenomeData? genome,
        SidFontFilterData? filter)
    {
        NativeSidGenome g = genome is not null
            ? genome.ToNative()
            : new NativeSidGenome
            {
                Ad = ad,
                Sr = sr,
                GateTimer = gateTimer,
                FirstWave = firstWave,
                VibDelay = vibDelay,
                HasVib = vibDelay > 0 ? (byte)1 : (byte)0,
                VibCmp = 4,
                VibShift = 5,
                PtInit = 0x0800,
                MaxGateSec = 4.0f,
            };

        g.Ad = ad;
        g.Sr = sr;
        g.GateTimer = gateTimer;
        g.FirstWave = firstWave;
        if (g.HasVib != 0)
            g.VibDelay = vibDelay;

        NativeFilterSpec f = filter is not null ? filter.ToNative() : default;
        var wt = new List<(byte Wave, byte Note)>();
        if (wtSteps is { Count: > 0 })
        {
            foreach (var row in wtSteps)
                wt.Add((row.Wave, row.Note));
        }
        else if (g.WtLen > 0)
        {
            int wtLen = Math.Clamp((int)g.WtLen, 1, 16);
            for (int i = 0; i < wtLen; i++)
                wt.Add((g.WtWave[i], g.WtNote[i]));
            byte loopTarget = g.WtLoop >= 0 && g.WtLoop < wtLen ? (byte)(g.WtLoop + 1) : (byte)0;
            wt.Add((Gt2Constants.TableEndJump, loopTarget));
        }

        InstrumentDef? ins;
        lock (_session.StateLock)
        {
            ins = AddCustomInstrumentFromNativeLocked(name, in g, in f, wt, vibDelay, "bank", null);
        }
        if (ins is not null)
            _session.RaiseInstrumentsCustomized();
        return ins;
    }

    public void ExportInstrumentToIns(string path, int instId, string sidModel = "8580", int multispeed = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SidFontLayer layer;
        string instName;
        lock (_session.StateLock)
        {
            var ins = LastSidInstruments.FirstOrDefault(i => i.Id == instId)
                ?? (CustomizedInstruments.TryGetValue(instId, out var cust) ? cust : null);
            if (ins is null)
                throw new KeyNotFoundException($"Instrument #{instId} not found in active song.");

            var snap = CaptureSnapshotLocked(ins);
            var g = snap.Genome.ToNative();
            var f = snap.Filter.ToNative();
            string chip = (!string.IsNullOrWhiteSpace(sidModel) && sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase))
                ? "6581"
                : "8580";
            layer = SidFontLayer.FromNative(in g, in f, chip);
            instName = ins.Name;
        }
        SidFontInsCodec.ExportToInsFile(path, layer, instName, Math.Max(1, multispeed));
    }

    public InstrumentDef? ImportInstrumentFromIns(string path, string sidModel = "8580", int multispeed = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string chip = (!string.IsNullOrWhiteSpace(sidModel) && sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase))
            ? "6581"
            : "8580";
        int safeMs = Math.Max(1, multispeed);
        var entry = SidFontInsCodec.ImportFromInsFile(path, chip: chip, multispeed: safeMs);
        var layer = entry.Cells[0].Tiers[0].Layers[0];
        var g = layer.ResolveGenome();
        var f = layer.ResolveFilter();

        var wt = new List<(byte Wave, byte Note)>();
        int wtLen = Math.Clamp((int)g.WtLen, 0, 16);
        for (int i = 0; i < wtLen; i++)
            wt.Add((g.WtWave[i], g.WtNote[i]));
        if (wt.Count > 0)
        {
            byte loopTarget = g.WtLoop >= 0 && g.WtLoop < wtLen ? (byte)(g.WtLoop + 1) : (byte)0;
            wt.Add((Gt2Constants.TableEndJump, loopTarget));
        }

        string info = $"GT2 .ins · {Path.GetFileName(path)}";
        InstrumentDef? ins;
        lock (_session.StateLock)
        {
            ins = AddCustomInstrumentFromNativeLocked(entry.Name, in g, in f, wt, g.VibDelay, "ins", info);
        }
        if (ins is not null)
            _session.RaiseInstrumentsCustomized();
        return ins;
    }

    private InstrumentDef? AddCustomInstrumentFromNativeLocked(
        string name,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        IReadOnlyList<(byte Wave, byte Note)> wtSteps,
        byte vibDelay,
        string sourceKind,
        string? regressionInfo)
    {
        if (LastSidInstruments.Count >= Gt2Constants.MaxInstruments)
            return null;
        var usedIds = LastSidInstruments.Select(i => i.Id).ToHashSet();
        int nextId = AllocateInstrumentIdLocked(usedIds);
        if (nextId <= 0)
            return null;

        EnterManualModeLocked();
        string cleanName = string.IsNullOrWhiteSpace(name) ? $"Custom #{nextId:D2}" : name.Trim();

        var g = genome;
        if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;

        List<(byte Wave, byte Note)> wt;
        if (wtSteps.Count > 0)
        {
            wt = [.. wtSteps];
            if (!wt.Any(s => s.Wave == Gt2Constants.TableEndJump))
            {
                byte loop = g.WtLoop >= 0 && g.WtLoop < wt.Count ? (byte)(g.WtLoop + 1) : (byte)0;
                wt.Add((Gt2Constants.TableEndJump, loop));
            }
            ProjectInstrumentApplier.ApplyCustomWavetableToGenome(ref g, wt);
        }
        else
        {
            wt = [];
            g.WtLen = 0;
            g.WtLoop = -1;
        }

        bool usesPulse = GenomeTables.GenomeUsesPulse(in g) || g.PtLen > 0 || g.PtAttDelta != 0 || g.PtLfoSpeed > 0;
        bool hasVib = g.HasVib != 0 && g.VibShift > 0;
        bool hasFilter = filter.FiltEnabled != 0;

        var ins = new InstrumentDef
        {
            Id = nextId,
            Name = cleanName,
            Ad = g.Ad,
            Sr = g.Sr,
            GateTimer = g.GateTimer,
            FirstWave = g.FirstWave,
            VibDelay = vibDelay,
            WtPtr = wt.Count > 0 ? 1 : 0,
            PtPtr = usesPulse ? 1 : 0,
            FtPtr = hasFilter ? 1 : 0,
            StPtr = hasVib ? 1 : 0,
            IsPerNoteFilter = hasFilter,
        };

        var list = LastSidInstruments.ToList();
        list.Add(ins);
        LastSidInstruments = list;
        ManualAllowedIds.Add(ins.Id);
        CustomizedInstruments[ins.Id] = ins.Clone();
        if (wt.Count > 0)
            CustomWavetables[ins.Id] = wt;
        else
            CustomWavetables.Remove(ins.Id);
        CustomWavetableExternalSteps.Remove(ins.Id);
        CustomGenomes[ins.Id] = g;
        if (hasFilter)
            CustomFilters[ins.Id] = filter;
        else
            CustomFilters.Remove(ins.Id);
        if (!string.IsNullOrWhiteSpace(regressionInfo))
            CustomRegressionInfo[ins.Id] = regressionInfo;
        _session.InstrumentArchive.RecordBaselineLocked(ins, sourceKind, regressionInfo, overwrite: true);
        _session.InvalidateAllocCacheAndBumpEpochLocked();
        return ins;
    }

    internal NativeSidGenome BuildGenomeFromInstrument(
        InstrumentDef ins,
        SongTables tables,
        int durRows = 12,
        bool sanitizeExternalJumps = false)
    {
        lock (_session.StateLock)
            return BuildGenomeFromInstrumentLocked(ins, tables, durRows, sanitizeExternalJumps);
    }

    internal NativeSidGenome BuildGenomeFromInstrumentLocked(
        InstrumentDef ins,
        SongTables tables,
        int durRows,
        bool sanitizeExternalJumps = false)
    {
        bool hasCustom = CustomGenomes.TryGetValue(ins.Id, out var baseG);
        var g = hasCustom
            ? baseG
            : new NativeSidGenome { MaxGateSec = 4.0f };

        g.Ad = ins.Ad;
        g.Sr = ins.Sr;
        g.GateTimer = ins.GateTimer;
        g.FirstWave = ins.FirstWave;
        g.VibDelay = ins.VibDelay;
        g.DurRows = durRows;
        if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;

        if (!hasCustom)
        {
            if (ins.PtPtr > 0 && ins.PtPtr <= tables.PtL.Count && ins.PtPtr <= tables.PtR.Count)
            {
                var (ptG, _, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables);
                g.PtInit = ptG.PtInit;
                g.PtAttTicks = ptG.PtAttTicks;
                g.PtAttDelta = ptG.PtAttDelta;
                g.PtLfoTicks = ptG.PtLfoTicks;
                g.PtLfoSpeed = ptG.PtLfoSpeed;
                g.PtLen = ptG.PtLen;
                g.PtLoop = ptG.PtLoop;
                for (int i = 0; i < Math.Min(16, (int)ptG.PtLen); i++)
                {
                    g.PtL[i] = ptG.PtL[i];
                    g.PtR[i] = ptG.PtR[i];
                }
            }
            if (ins.StPtr > 0
                && ins.StPtr <= tables.StL.Count
                && ins.StPtr <= tables.StR.Count
                && (tables.StL[ins.StPtr - 1] & 0x80) != 0)
            {
                g.HasVib = 1;
                // Bit 7 in GT2 speedtable marks calculated vibrato; mask to 0x7E for even compare value!
                g.VibCmp = (byte)Math.Max(2, tables.StL[ins.StPtr - 1] & 0x7E);
                g.VibShift = (byte)Math.Clamp(tables.StR[ins.StPtr - 1] & 0x07, 2, 7);
            }
            else
            {
                g.HasVib = 0;
                g.VibDelay = 0;
            }
        }
        else if (g.HasVib == 0 || g.VibShift == 0)
        {
            g.HasVib = 0;
            g.VibDelay = 0;
        }

        if (CustomWavetables.TryGetValue(ins.Id, out var customWt))
        {
            ProjectInstrumentApplier.ApplyCustomWavetableToGenome(
                ref g, customWt, CustomWavetableExternalSteps.GetValueOrDefault(ins.Id), sanitizeExternalJumps);
            return g;
        }
        int wtCount = 0;
        if (ins.WtPtr > 0)
        {
            int idx = ins.WtPtr - 1;
            while (idx < tables.WtL.Count && wtCount < 16)
            {
                byte w = tables.WtL[idx];
                byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
                if (w == Gt2Constants.TableEndJump)
                {
                    int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                    g.WtLoop = (sbyte)(jumpTgt > 0 && jumpTgt >= ins.WtPtr ? Math.Min(wtCount - 1, jumpTgt - ins.WtPtr) : -1);
                    break;
                }
                if (w == 0xF8)
                {
                    int jumpTgt = tables.GetWtJumpTarget(idx + 1);
                    bool isExternalF8 = jumpTgt > 0 && jumpTgt < ins.WtPtr;
                    byte relF8 = jumpTgt <= 0
                        ? (byte)0
                        : (isExternalF8
                            ? (byte)Math.Clamp(jumpTgt, 1, 255)
                            : (byte)Math.Clamp(jumpTgt - ins.WtPtr + 1, 1, 255));
                    g.WtWave[wtCount] = w;
                    g.WtNote[wtCount] = sanitizeExternalJumps && isExternalF8 ? (byte)0 : relF8;
                    wtCount++;
                    idx++;
                    continue;
                }
                byte rel = ProjectInstrumentApplier.RelativizeWtOperand(w, n, ins.WtPtr, ins.PtPtr, ins.FtPtr, out bool isExternal);
                g.WtWave[wtCount] = w;
                g.WtNote[wtCount] = sanitizeExternalJumps && isExternal ? (byte)0 : rel;
                wtCount++;
                idx++;
            }
        }
        g.WtLen = (byte)Math.Max(1, wtCount);
        if (wtCount == 0)
        {
            g.WtWave[0] = ins.FirstWave is >= 0x10 and <= 0xDF
                ? (byte)(ins.FirstWave | Gt2Constants.WaveGate)
                : (byte)0x21;
            g.WtNote[0] = 0x00;
            g.WtLoop = -1;
        }
        return g;
    }

    public void ExportInstrumentToCustomSidFont(
        string targetSidFontPath,
        int instId,
        string sidModel,
        int multispeed,
        IReadOnlyList<int>? comboProgs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSidFontPath);

        InstrumentDef insCopy;
        SongTables tablesCopy;
        List<InstrumentDef> denseInstruments;
        bool is6581 = !string.IsNullOrWhiteSpace(sidModel) && sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);

        lock (_session.StateLock)
        {
            var found = LastSidInstruments.FirstOrDefault(i => i.Id == instId)
                ?? (CustomizedInstruments.TryGetValue(instId, out var cust) ? cust : null);
            if (found is null)
                throw new KeyNotFoundException($"Instrument #{instId} not found in active song.");

            insCopy = found.Clone();
            tablesCopy = LastTables is not null ? LastTables.Clone() : new SongTables();
            var emitter = new TableEmitter(tablesCopy);

            void ApplyInstrumentState(InstrumentDef target)
            {
                CustomWavetables.TryGetValue(target.Id, out var customWt);
                CustomWavetableExternalSteps.TryGetValue(target.Id, out var extWt);
                NativeSidGenome? customG = CustomGenomes.TryGetValue(target.Id, out var cg) ? cg : null;
                NativeFilterSpec? customF = CustomFilters.TryGetValue(target.Id, out var cf) ? cf : null;
                ProjectInstrumentApplier.ApplyCustomInstrumentToTables(target, tablesCopy, emitter, is6581, customWt, customG, customF, extWt);
            }

            ApplyInstrumentState(insCopy);

            int maxId = LastSidInstruments.Count > 0
                ? Math.Max(insCopy.Id, LastSidInstruments.Max(i => i.Id))
                : insCopy.Id;
            denseInstruments = new List<InstrumentDef>(maxId);
            for (int id = 1; id <= maxId; id++)
                denseInstruments.Add(new InstrumentDef { Id = id, Name = $"Slot #{id:D2}" });
            foreach (var ins in LastSidInstruments)
            {
                if (ins.Id < 1 || ins.Id > maxId)
                    continue;
                var clone = ins.Id == insCopy.Id ? insCopy : ins.Clone();
                if (ins.Id != insCopy.Id)
                    ApplyInstrumentState(clone);
                denseInstruments[ins.Id - 1] = clone;
            }
            if (insCopy.Id >= 1 && insCopy.Id <= maxId)
                denseInstruments[insCopy.Id - 1] = insCopy;
        }

        CustomSidFontExporter.ExportInstrumentToCustomSidFont(
            targetSidFontPath,
            insCopy,
            tablesCopy,
            sidModel,
            multispeed,
            comboProgs,
            allInstruments: denseInstruments);
    }

    internal static void ClearRemovedLayerRefs(InstrumentDef ins, HashSet<int> removedIds)
    {
        if (removedIds.Contains(ins.DualLayerInstId))
            ins.DualLayerInstId = 0;
        if (ins.ExtraLayers is { Count: > 0 })
        {
            ins.ExtraLayers = ins.ExtraLayers.Where(e => !removedIds.Contains(e.InstId)).ToList();
            if (ins.ExtraLayers.Count == 0)
                ins.ExtraLayers = null;
        }
    }
}
