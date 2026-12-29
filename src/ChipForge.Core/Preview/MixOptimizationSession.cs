using System.Globalization;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;

namespace ChipForge.Core.Preview;

/// <summary>
/// Manages per-session post-import Mix Optimization overlay state, song-local combo building,
/// live edit synchronization, and pre-mix rollback snapshots.
/// </summary>
public sealed class MixOptimizationSession
{
    private sealed record PreMixSnapshot(
        SongTables? Tables,
        List<InstrumentDef>? Instruments,
        Dictionary<int, InstrumentDef> Customized,
        Dictionary<int, List<(byte Wave, byte Note)>> CustomWavetables,
        Dictionary<int, HashSet<int>> CustomWavetableExternalSteps,
        Dictionary<int, NativeSidGenome> CustomGenomes,
        Dictionary<int, NativeFilterSpec> CustomFilters,
        Dictionary<int, string> CustomRegressionInfo,
        Dictionary<int, InstrumentVariantRule> VariantRules,
        HashSet<int> ManualAllowedIds,
        bool ManualInstrumentMode,
        bool SuppressAutoAllocation,
        bool Is6581);

    private readonly ProjectAudioSession _session;
    private ProjectMixOptimizationLayer? _activeMixOptimizationLayer;
    private AutotuneResult? _mixOptimizedAutotuneOverlay;
    private SongTables? _mixOptimizedTables;
    private List<InstrumentDef>? _mixOptimizedInstruments;
    private readonly HashSet<int> _mixOptimizedInstIds = [];
    private readonly HashSet<int> _mixCreatedInstIds = [];
    private readonly Dictionary<int, Dictionary<int, int>> _comboPreviousEventInstMap = [];
    private PreMixSnapshot? _preMixSnapshot;

    internal MixOptimizationSession(ProjectAudioSession session)
    {
        _session = session;
    }

    internal string GetStructuralKeyLocked()
    {
        if (_mixOptimizedAutotuneOverlay is not null)
            return $"MIX1:{_activeMixOptimizationLayer?.AppliedUtc ?? "1"}:{_activeMixOptimizationLayer?.Effort ?? ""}";
        if (_activeMixOptimizationLayer is { IsActive: true } al)
            return $"MIXL:{al.AppliedUtc ?? "1"}:{al.Effort}";
        return "MIX0";
    }

    internal (
        AutotuneResult? Overlay,
        SongTables? OverlayTables,
        List<InstrumentDef>? OverlayInstruments,
        ProjectMixOptimizationLayer? ActiveLayer) GetAllocOverlayStateLocked(bool ignoreMixOverlay, bool suppressAuto)
    {
        if (ignoreMixOverlay || suppressAuto)
            return (null, null, null, null);
        return (
            _mixOptimizedAutotuneOverlay,
            _mixOptimizedAutotuneOverlay is not null ? _mixOptimizedTables : null,
            _mixOptimizedAutotuneOverlay is not null ? _mixOptimizedInstruments : null,
            _activeMixOptimizationLayer);
    }

    internal void ClearAllLocked()
    {
        _activeMixOptimizationLayer = null;
        _mixOptimizedAutotuneOverlay = null;
        _mixOptimizedTables = null;
        _mixOptimizedInstruments = null;
        _mixOptimizedInstIds.Clear();
        _mixCreatedInstIds.Clear();
        _comboPreviousEventInstMap.Clear();
        _preMixSnapshot = null;
    }

    internal void RemoveInstrumentFlagsLocked(int id)
    {
        _mixOptimizedInstIds.Remove(id);
        _mixCreatedInstIds.Remove(id);
    }

    internal void OnInstrumentCustomizedLocked(int instId)
    {
        _mixOptimizedInstIds.Remove(instId);
        _mixCreatedInstIds.Remove(instId);
        SyncInstrumentEditToMixOverlayLocked(instId);
    }

    public ProjectMixOptimizationLayer? GetActiveMixOptimizationLayer()
    {
        lock (_session.StateLock)
            return _activeMixOptimizationLayer;
    }

    /// <summary>
    /// Returns an <see cref="IAutotuneHook"/> backed by the active post-import mix optimization overlay
    /// (instruments, tables, filter/volume timelines, dry twins) so <see cref="ConversionPipeline"/> export
    /// matches preview 1:1 instead of re-running raw SidFont resolution.
    /// </summary>
    public IAutotuneHook? TryCreateActiveMixOverlayHook()
    {
        lock (_session.StateLock)
        {
            if (_mixOptimizedAutotuneOverlay is null)
                return null;
            return MixOptimizationRunner.CreateOverlayHook(
                _mixOptimizedAutotuneOverlay,
                _mixOptimizedTables,
                _mixOptimizedInstruments);
        }
    }

    public void SetActiveMixOptimizationLayer(ProjectMixOptimizationLayer? layer)
    {
        var store = _session.Instruments;
        lock (_session.StateLock)
        {
            _activeMixOptimizationLayer = layer;
            _mixOptimizedInstIds.Clear();
            _mixCreatedInstIds.Clear();
            _preMixSnapshot = null;
            _comboPreviousEventInstMap.Clear();

            if (layer is null || !layer.IsActive)
            {
                _mixOptimizedAutotuneOverlay = null;
                _mixOptimizedTables = null;
                _mixOptimizedInstruments = null;
            }
            else
            {
                if (layer.MixOptimizedInstIds is { Count: > 0 })
                {
                    foreach (int id in layer.MixOptimizedInstIds)
                        _mixOptimizedInstIds.Add(id);
                }
                if (layer.MixCreatedInstIds is { Count: > 0 })
                {
                    foreach (int id in layer.MixCreatedInstIds)
                        _mixCreatedInstIds.Add(id);
                }

                if (layer.OverlayTables is { } ot)
                {
                    _mixOptimizedTables = ot.ToSongTables();
                    store.LastTables ??= _mixOptimizedTables.Clone();
                }
                else
                {
                    _mixOptimizedTables = store.LastTables?.Clone();
                }

                _mixOptimizedInstruments = store.LastSidInstruments.Count > 0
                    ? store.LastSidInstruments.Select(i => i.Clone()).ToList()
                    : null;

                bool hasRichOverlayData = layer.EventInstMap is not null
                    || layer.OverlayTables is not null
                    || layer.DryTwinMap is not null
                    || layer.SectionFtPtrsByChip is not null
                    || layer.ChipMasterVolTimeline is not null
                    || layer.PercInstMap is not null
                    || layer.ChipAffinityMap is not null
                    || store.LastSidInstruments.Count > 0;

                _mixOptimizedAutotuneOverlay = hasRichOverlayData
                    ? MixOptimizationRunner.ReconstructAutotuneOverlayFromLayer(layer)
                    : null;
            }
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
    }

    public MixOptimizationResult RunPostImportMixOptimization(
        ConversionOptions opts,
        MixOptimizationEffort effort = MixOptimizationEffort.Fast,
        IProgress<MixOptimizationProgress>? progress = null,
        CancellationToken ct = default,
        bool preferTrackOverrides = true,
        bool useLoadedInstrumentsOnly = false)
    {
        ArgumentNullException.ThrowIfNull(opts);
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            throw new InvalidOperationException("Post-import Mix Optimization requires an active MIDI song.");

        ct.ThrowIfCancellationRequested();

        var store = _session.Instruments;
        var archive = _session.InstrumentArchive;
        var playback = _session.Playback;

        lock (_session.StateLock)
        {
            if (_activeMixOptimizationLayer is not null
                || _mixOptimizedAutotuneOverlay is not null
                || _mixOptimizedTables is not null
                || _mixOptimizedInstruments is not null
                || _mixOptimizedInstIds.Count > 0
                || _mixCreatedInstIds.Count > 0)
            {
                ClearMixOptimizationOverlayInternalLocked();
            }
            CapturePreMixSnapshotLocked(opts);
            store.SuppressAutoAllocation = false;
        }

        var arr = SidAllocationPreparer.ArrangeMidiForAllocation(opts, suppressAuto: useLoadedInstrumentsOnly);
        IAutotuneHook? baseHook = useLoadedInstrumentsOnly
            ? null
            : ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        CapturingAutotuneHook? captureHook = (!useLoadedInstrumentsOnly && arr.UseAutotunePipeline && baseHook is not null)
            ? new CapturingAutotuneHook(baseHook)
            : null;

        List<InstrumentDef> baselineInstruments;
        SongTables baselineTables;
        if (useLoadedInstrumentsOnly)
        {
            lock (_session.StateLock)
            {
                if (store.LastSidInstruments.Count == 0)
                    throw new InvalidOperationException("No loaded instruments available in the Synth list.");
                baselineInstruments = store.LastSidInstruments.Select(i => i.Clone()).ToList();
                baselineTables = store.LastTables is not null ? store.LastTables.Clone() : new SongTables();
            }
            bool is6581 = arr.ChipModels.Length > 0 && arr.ChipModels[0].Contains("6581", StringComparison.OrdinalIgnoreCase);
            store.ApplyCustomizedInstruments(baselineInstruments, baselineTables, is6581);
        }
        else
        {
            var baselinePrep = playback.PrepareSidAllocationCore(opts, ignoreMixOverlay: true, hookOverride: captureHook);
            baselineInstruments = baselinePrep.Alloc.Instruments;
            baselineTables = baselinePrep.Alloc.Tables;
        }

        var (cleanEvents, percEvents) = MixOptimizationRunner.ExtractCleanAndPercEvents(arr, captureHook);

        lock (_session.StateLock)
        {
            if (_preMixSnapshot is { } snap)
            {
                _preMixSnapshot = snap with
                {
                    Tables = snap.Tables ?? baselineTables.Clone(),
                    Instruments = snap.Instruments is { Count: > 0 }
                        ? snap.Instruments
                        : baselineInstruments.Select(i => i.Clone()).ToList(),
                };
            }
            store.LastTables ??= baselineTables.Clone();
            foreach (var ins in baselineInstruments)
                archive.RecordBaselineLocked(ins, "autotune", store.CustomRegressionInfo.GetValueOrDefault(ins.Id), overwrite: false);
        }

        int safeMs = Math.Max(1, arr.Ms);
        var request = MixOptimizationRunner.BuildRequest(
            opts, arr, cleanEvents, percEvents, baselineInstruments, baselineTables,
            captureHook?.CapturedResult, effort, preferTrackOverrides, useLoadedInstrumentsOnly);

        var result = SongMixPostOptimizer.Optimize(request, progress, ct);

        lock (_session.StateLock)
        {
            _mixOptimizedAutotuneOverlay = MixOptimizationRunner.CloneAutotuneResult(result.AutotuneResult);
            _mixOptimizedTables = result.Tables.Clone();
            _mixOptimizedInstruments = result.Instruments.Select(i => i.Clone()).ToList();
            store.LastTables = result.Tables.Clone();
            store.LastSidInstruments = result.Instruments.Select(i => i.Clone()).ToList();

            _mixOptimizedInstIds.Clear();
            _mixCreatedInstIds.Clear();
            _comboPreviousEventInstMap.Clear();

            foreach (var ins in result.Instruments)
            {
                var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(ins, result.Tables, safeMs);
                if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;

                var custIns = ins.Clone();
                if (!custIns.IsPerNoteFilter)
                    custIns.FtPtr = 0;
                store.CustomizedInstruments[ins.Id] = custIns;
                store.CustomGenomes[ins.Id] = g;
                if (ins.IsPerNoteFilter && ins.FtPtr > 0 && f.FiltEnabled != 0)
                    store.CustomFilters[ins.Id] = f;
                else
                    store.CustomFilters.Remove(ins.Id);

                store.CacheCustomWavetableFromTablesLocked(ins.Id, result.Tables, ins);

                if (store.ManualInstrumentMode)
                    store.ManualAllowedIds.Add(ins.Id);

                _mixOptimizedInstIds.Add(ins.Id);
                if (!archive.HasBaselineLocked(ins.Id))
                {
                    _mixCreatedInstIds.Add(ins.Id);
                    archive.SetProvenanceLocked(ins.Id, new ProjectInstrumentProvenance
                    {
                        SourceKind = "mix_opt",
                        Info = "Mix & Filter Optimization",
                        ImportedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    });
                }
            }

            _activeMixOptimizationLayer = BuildPersistedLayerLocked(result.Layer, _mixOptimizedAutotuneOverlay, _mixOptimizedTables);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }

        _session.RaiseInstrumentsCustomized();
        return result;
    }

    public void ClearMixOptimizationOverlay()
    {
        bool cleared;
        lock (_session.StateLock)
            cleared = ClearMixOptimizationOverlayInternalLocked();
        if (cleared)
            _session.RaiseInstrumentsCustomized();
    }

    public BuiltComboInstrument? BuildSongLocalCombo(
        ConversionOptions opts,
        ComboInstrumentSuggestion suggestion,
        MixOptimizationEffort effort = MixOptimizationEffort.Fast,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(suggestion);
        ct.ThrowIfCancellationRequested();

        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return null;

        var store = _session.Instruments;
        var archive = _session.InstrumentArchive;
        var playback = _session.Playback;

        var arr = SidAllocationPreparer.ArrangeMidiForAllocation(opts, suppressAuto: false);

        IAutotuneHook? activeHook = TryCreateActiveMixOverlayHook()
            ?? ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        var captureHook = new CapturingAutotuneHook(activeHook);
        var allocPrep = playback.PrepareSidAllocationCore(opts, ignoreMixOverlay: false, hookOverride: captureHook);

        IReadOnlyList<QuantizedEvent> cleanEvents = captureHook.CapturedCleanEvents.Count > 0
            ? captureHook.CapturedCleanEvents
            : arr.QEvs;

        List<InstrumentDef> workingInstruments;
        SongTables workingTables;
        lock (_session.StateLock)
        {
            if (store.LastSidInstruments.Count > 0 && store.LastTables is not null)
            {
                workingInstruments = store.LastSidInstruments.Select(i => i.Clone()).ToList();
                workingTables = store.LastTables.Clone();
            }
            else
            {
                workingInstruments = [];
                workingTables = new SongTables();
            }
        }

        if (workingInstruments.Count == 0)
        {
            playback.PublishSidSnapshotState(opts, allocPrep);
            workingInstruments = allocPrep.Alloc.Instruments.Select(i => i.Clone()).ToList();
            workingTables = allocPrep.Alloc.Tables.Clone();
        }

        var placeholderIds = new HashSet<int>();
        int maxId = workingInstruments.Count > 0 ? workingInstruments.Max(i => i.Id) : 0;
        var byId = workingInstruments.ToDictionary(i => i.Id);
        var denseInstruments = new List<InstrumentDef>(maxId);
        for (int id = 1; id <= maxId; id++)
        {
            if (byId.TryGetValue(id, out var existing))
            {
                denseInstruments.Add(existing);
            }
            else
            {
                denseInstruments.Add(new InstrumentDef { Id = id, Name = $"Slot #{id:D2}" });
                placeholderIds.Add(id);
            }
        }

        AutotuneEffort atEffort = effort switch
        {
            MixOptimizationEffort.Fast => AutotuneEffort.Fast,
            MixOptimizationEffort.Thorough => AutotuneEffort.Thorough,
            _ => AutotuneEffort.Normal,
        };

        var built = ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(
            suggestion,
            arr.QEvs,
            arr.SecPerRow,
            denseInstruments,
            workingTables,
            new TableEmitter(workingTables),
            opts.SoundFontPath,
            arr.ChipModels[0],
            Math.Max(1, arr.Ms),
            atEffort,
            arr.SidFontStack,
            opts.Brightness);

        if (built is null)
            return null;

        denseInstruments.RemoveAll(i => placeholderIds.Contains(i.Id));
        built.Instrument.IsSongLocalCombo = true;

        var subLayerIds = new HashSet<int>();
        if (built.Instrument.DualLayerInstId > 0)
            subLayerIds.Add(built.Instrument.DualLayerInstId);
        if (built.Instrument.ExtraLayers is { Count: > 0 })
        {
            foreach (var ex in built.Instrument.ExtraLayers)
                if (ex.InstId > 0) subLayerIds.Add(ex.InstId);
        }

        var addedInstruments = new List<InstrumentDef> { built.Instrument };
        foreach (var cand in denseInstruments)
        {
            if (cand.Id != built.InstrumentId && subLayerIds.Contains(cand.Id))
                addedInstruments.Add(cand);
        }

        int safeMs = Math.Max(1, arr.Ms);
        var trackSet = suggestion.TrackIndices.ToHashSet();

        lock (_session.StateLock)
        {
            if (store.LastSidInstruments.Count == 0)
            {
                var addedIds = addedInstruments.Select(a => a.Id).ToHashSet();
                store.LastSidInstruments = denseInstruments.Where(i => !addedIds.Contains(i.Id)).Select(i => i.Clone()).ToList();
                store.LastTables = workingTables.Clone();
            }

            store.EnterManualModeLocked();
            var addedIdSet = addedInstruments.Select(a => a.Id).ToHashSet();
            var list = store.LastSidInstruments.Where(i => !addedIdSet.Contains(i.Id)).ToList();
            foreach (var addIns in addedInstruments)
                list.Add(addIns.Clone());
            list.Sort((a, b) => a.Id.CompareTo(b.Id));
            store.LastSidInstruments = list;
            store.LastTables = workingTables.Clone();

            string regInfo = $"Song-Local Combo · Loss {built.InitLoss:F3} -> {built.BestLoss:F3}";
            foreach (var addIns in addedInstruments)
            {
                store.CacheCustomWavetableFromTablesLocked(addIns.Id, workingTables, addIns);

                if (addIns.Id == built.InstrumentId)
                {
                    store.CustomGenomes[addIns.Id] = built.Genome;
                    if (built.Filter.FiltEnabled != 0)
                        store.CustomFilters[addIns.Id] = built.Filter;
                    else
                        store.CustomFilters.Remove(addIns.Id);
                    store.CustomRegressionInfo[addIns.Id] = regInfo;
                }
                else
                {
                    var (sg, sf, _, _) = GenomeTables.ReadGenomeDetailed(addIns, workingTables, safeMs);
                    if (sg.MaxGateSec <= 0.0f) sg.MaxGateSec = 4.0f;
                    store.CustomGenomes[addIns.Id] = sg;
                    if (addIns.IsPerNoteFilter && addIns.FtPtr > 0 && sf.FiltEnabled != 0)
                        store.CustomFilters[addIns.Id] = sf;
                    else
                        store.CustomFilters.Remove(addIns.Id);
                    store.CustomRegressionInfo[addIns.Id] = $"Sub-Layer · {regInfo}";
                }

                store.ManualAllowedIds.Add(addIns.Id);
                var custAddIns = addIns.Clone();
                if (!custAddIns.IsPerNoteFilter)
                    custAddIns.FtPtr = 0;
                store.CustomizedInstruments[addIns.Id] = custAddIns;
                _mixCreatedInstIds.Add(addIns.Id);
                _mixOptimizedInstIds.Add(addIns.Id);
                archive.RecordBaselineLocked(addIns, "combo", store.CustomRegressionInfo[addIns.Id], overwrite: true);
            }

            _mixOptimizedTables = workingTables.Clone();
            _mixOptimizedInstruments = store.LastSidInstruments.Select(i => i.Clone()).ToList();

            var baseOverlay = _mixOptimizedAutotuneOverlay
                ?? (captureHook.CapturedResult is { } capRes ? MixOptimizationRunner.CloneAutotuneResult(capRes) : new AutotuneResult());
            var eventInstMap = baseOverlay.EventInstMap is not null
                ? new Dictionary<int, int>(baseOverlay.EventInstMap)
                : new Dictionary<int, int>();

            var prevComboMap = new Dictionary<int, int>();
            foreach (var ev in cleanEvents)
            {
                if (!trackSet.Contains(ev.Trk))
                    continue;
                if (eventInstMap.TryGetValue(ev.Id, out int prevId))
                    prevComboMap[ev.Id] = prevId;
                eventInstMap[ev.Id] = built.InstrumentId;
            }
            if (prevComboMap.Count > 0)
                _comboPreviousEventInstMap[built.InstrumentId] = prevComboMap;

            _mixOptimizedAutotuneOverlay = MixOptimizationRunner.WithEventInstMap(baseOverlay, eventInstMap);

            if (_activeMixOptimizationLayer is not null)
            {
                if (_activeMixOptimizationLayer.Report?.ComboSuggestions is { } suggList)
                {
                    int sIdx = suggList.FindIndex(s => string.Equals(s.SuggestionId, suggestion.SuggestionId, StringComparison.Ordinal));
                    if (sIdx >= 0)
                        suggList[sIdx] = suggList[sIdx] with { IsApplied = true, BuiltInstrumentId = built.InstrumentId };
                }
                _activeMixOptimizationLayer = BuildPersistedLayerLocked(
                    _activeMixOptimizationLayer,
                    _mixOptimizedAutotuneOverlay,
                    _mixOptimizedTables);
            }

            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }

        _session.RaiseInstrumentsCustomized();
        return built;
    }

    private void CapturePreMixSnapshotLocked(ConversionOptions opts)
    {
        var store = _session.Instruments;
        bool is6581 = opts.SidModels is { Length: > 0 }
            ? opts.SidModels[0] == SidChipModel.Mos6581
            : opts.SidModel == SidChipModel.Mos6581;
        store.LastIs6581 = is6581;

        _preMixSnapshot = new PreMixSnapshot(
            Tables: store.LastTables?.Clone(),
            Instruments: store.LastSidInstruments.Select(i => i.Clone()).ToList(),
            Customized: store.CustomizedInstruments.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()),
            CustomWavetables: store.CustomWavetables.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
            CustomWavetableExternalSteps: store.CustomWavetableExternalSteps.ToDictionary(kv => kv.Key, kv => new HashSet<int>(kv.Value)),
            CustomGenomes: new Dictionary<int, NativeSidGenome>(store.CustomGenomes),
            CustomFilters: new Dictionary<int, NativeFilterSpec>(store.CustomFilters),
            CustomRegressionInfo: new Dictionary<int, string>(store.CustomRegressionInfo),
            VariantRules: new Dictionary<int, InstrumentVariantRule>(store.VariantRules),
            ManualAllowedIds: [.. store.ManualAllowedIds],
            ManualInstrumentMode: store.ManualInstrumentMode,
            SuppressAutoAllocation: store.SuppressAutoAllocation,
            Is6581: is6581);
    }

    private bool ClearMixOptimizationOverlayInternalLocked()
    {
        if (_activeMixOptimizationLayer is null
            && _mixOptimizedAutotuneOverlay is null
            && _mixOptimizedTables is null
            && _mixOptimizedInstruments is null
            && _mixOptimizedInstIds.Count == 0
            && _mixCreatedInstIds.Count == 0)
        {
            return false;
        }

        var store = _session.Instruments;
        var archive = _session.InstrumentArchive;

        _activeMixOptimizationLayer = null;
        _mixOptimizedAutotuneOverlay = null;
        _mixOptimizedTables = null;
        _mixOptimizedInstruments = null;
        _comboPreviousEventInstMap.Clear();

        var snap = _preMixSnapshot;
        bool hasPreMixSnapshot = snap is not null && (snap.Tables is not null || snap.Instruments is not null);
        bool hasPostMixManualEdits = store.CustomizedInstruments.Keys
            .Any(k => !_mixOptimizedInstIds.Contains(k) && !_mixCreatedInstIds.Contains(k));
        bool keepManualForRestored = hasPreMixSnapshot
            ? (snap!.ManualInstrumentMode || hasPostMixManualEdits)
            : store.ManualInstrumentMode;

        var list = store.LastSidInstruments.ToList();
        foreach (int id in _mixOptimizedInstIds.ToList())
        {
            if (_mixCreatedInstIds.Contains(id))
            {
                list.RemoveAll(i => i.Id == id);
                store.RemoveInstrumentStateLocked(id);
            }
            else if (snap is not null && snap.Customized.TryGetValue(id, out var preCust))
            {
                var restored = preCust.Clone();
                int idx = list.FindIndex(i => i.Id == id);
                if (idx >= 0)
                    list[idx] = restored;
                else
                    list.Add(restored);

                if (snap.ManualAllowedIds.Contains(id) || keepManualForRestored)
                    store.ManualAllowedIds.Add(id);
                else
                    store.ManualAllowedIds.Remove(id);

                store.CustomizedInstruments[id] = restored.Clone();
                if (snap.CustomWavetables.TryGetValue(id, out var preWt) && preWt.Count > 0)
                {
                    store.CustomWavetables[id] = [.. preWt];
                    if (snap.CustomWavetableExternalSteps.TryGetValue(id, out var preExt) && preExt.Count > 0)
                        store.CustomWavetableExternalSteps[id] = [.. preExt];
                    else
                        store.CustomWavetableExternalSteps.Remove(id);
                }
                else
                {
                    store.CustomWavetables.Remove(id);
                    store.CustomWavetableExternalSteps.Remove(id);
                }

                if (snap.CustomGenomes.TryGetValue(id, out var preG))
                    store.CustomGenomes[id] = preG;
                else
                    store.CustomGenomes.Remove(id);

                if (snap.CustomFilters.TryGetValue(id, out var preF) && preF.FiltEnabled != 0)
                    store.CustomFilters[id] = preF;
                else
                    store.CustomFilters.Remove(id);

                if (snap.CustomRegressionInfo.TryGetValue(id, out var preInfo))
                    store.CustomRegressionInfo[id] = preInfo;
                else
                    store.CustomRegressionInfo.Remove(id);

                if (snap.VariantRules.TryGetValue(id, out var preRule))
                {
                    store.VariantRules[id] = preRule;
                    restored.AutoVariantRule = preRule;
                }
                else
                {
                    store.VariantRules.Remove(id);
                    restored.AutoVariantRule = null;
                }
            }
            else if (archive.TryGetBaselineLocked(id, out var baseline))
            {
                var restored = baseline.Def.Clone();
                int idx = list.FindIndex(i => i.Id == id);
                if (idx >= 0)
                    list[idx] = restored;

                if (keepManualForRestored)
                {
                    store.ManualAllowedIds.Add(id);
                    store.CustomizedInstruments[id] = restored.Clone();
                    if (baseline.Wavetable.Count > 0)
                        store.CustomWavetables[id] = baseline.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
                    else
                        store.CustomWavetables.Remove(id);
                    var restoredExt = ProjectInstrumentApplier.ExtractExternalWavetableSteps(baseline);
                    if (restoredExt is { Count: > 0 })
                        store.CustomWavetableExternalSteps[id] = restoredExt;
                    else
                        store.CustomWavetableExternalSteps.Remove(id);
                    store.CustomGenomes[id] = baseline.Genome.ToNative();
                    if (baseline.Filter.Enabled != 0)
                        store.CustomFilters[id] = baseline.Filter.ToNative();
                    else
                        store.CustomFilters.Remove(id);
                }
                else
                {
                    store.ManualAllowedIds.Remove(id);
                    store.CustomizedInstruments.Remove(id);
                    store.CustomWavetables.Remove(id);
                    store.CustomWavetableExternalSteps.Remove(id);
                    store.CustomGenomes.Remove(id);
                    store.CustomFilters.Remove(id);
                    store.CustomRegressionInfo.Remove(id);
                }

                if (restored.AutoVariantRule is { } avr)
                    store.VariantRules[id] = avr;
                else
                    store.VariantRules.Remove(id);
            }
        }

        list.Sort((a, b) => a.Id.CompareTo(b.Id));
        store.LastSidInstruments = list;

        if (hasPreMixSnapshot)
        {
            store.ManualInstrumentMode = snap!.ManualInstrumentMode || hasPostMixManualEdits;
            store.SuppressAutoAllocation = snap.SuppressAutoAllocation;
            if (snap.Tables is not null)
            {
                store.LastTables = snap.Tables.Clone();
                if (hasPostMixManualEdits)
                    store.ApplyCustomizedInstrumentsLocked(list, store.LastTables, snap.Is6581);
            }
        }
        else if (list.Count > 0)
        {
            var rebuiltTables = new SongTables();
            store.ApplyCustomizedInstrumentsLocked(list, rebuiltTables, store.LastIs6581);
            store.LastTables = rebuiltTables;
        }

        _mixOptimizedInstIds.Clear();
        _mixCreatedInstIds.Clear();
        _preMixSnapshot = null;
        _session.InvalidateAllocCacheAndBumpEpochLocked();
        return true;
    }

    private void SyncInstrumentEditToMixOverlayLocked(int instId)
    {
        if (_mixOptimizedAutotuneOverlay is null
            && _mixOptimizedInstruments is null
            && _mixOptimizedTables is null
            && _activeMixOptimizationLayer is not { IsActive: true })
        {
            return;
        }

        var store = _session.Instruments;
        var source = store.CustomizedInstruments.TryGetValue(instId, out var cust)
            ? cust
            : store.LastSidInstruments.FirstOrDefault(i => i.Id == instId);
        if (source is null)
            return;

        _mixOptimizedTables ??= store.LastTables is not null ? store.LastTables.Clone() : new SongTables();
        _mixOptimizedInstruments ??= store.LastSidInstruments.Select(i => i.Clone()).ToList();

        var clone = source.Clone();
        store.CustomWavetables.TryGetValue(instId, out var customWt);
        store.CustomWavetableExternalSteps.TryGetValue(instId, out var extWt);
        NativeSidGenome? customG = store.CustomGenomes.TryGetValue(instId, out var cg) ? cg : null;
        NativeFilterSpec? customF = store.CustomFilters.TryGetValue(instId, out var cf) ? cf : null;

        ProjectInstrumentApplier.ApplyCustomInstrumentToTables(
            clone,
            _mixOptimizedTables,
            new TableEmitter(_mixOptimizedTables),
            store.LastIs6581,
            customWt,
            customG,
            customF,
            extWt);

        int idx = _mixOptimizedInstruments.FindIndex(i => i.Id == instId);
        if (idx >= 0)
            _mixOptimizedInstruments[idx] = clone;
        else
        {
            _mixOptimizedInstruments.Add(clone);
            _mixOptimizedInstruments.Sort((a, b) => a.Id.CompareTo(b.Id));
        }

        if (_activeMixOptimizationLayer is { IsActive: true })
        {
            _activeMixOptimizationLayer = _activeMixOptimizationLayer with
            {
                MixOptimizedInstIds = _mixOptimizedInstIds.OrderBy(x => x).ToList(),
                MixCreatedInstIds = _mixCreatedInstIds.OrderBy(x => x).ToList(),
                OverlayTables = ProjectSongTablesSnapshot.FromSongTables(_mixOptimizedTables),
            };
        }
    }

    internal void CleanupMixOverlayAfterDeleteLocked(HashSet<int> idsToRemove)
    {
        if (idsToRemove.Count == 0)
            return;

        var store = _session.Instruments;
        if (_mixOptimizedInstruments is not null)
        {
            _mixOptimizedInstruments.RemoveAll(i => idsToRemove.Contains(i.Id));
            foreach (var rem in _mixOptimizedInstruments)
                CustomInstrumentStore.ClearRemovedLayerRefs(rem, idsToRemove);
        }

        if (_mixOptimizedAutotuneOverlay is not null)
        {
            var survivingIds = store.LastSidInstruments.Select(i => i.Id).ToHashSet();
            var newEventInstMap = _mixOptimizedAutotuneOverlay.EventInstMap is not null
                ? new Dictionary<int, int>(_mixOptimizedAutotuneOverlay.EventInstMap)
                : new Dictionary<int, int>();

            foreach (int removedId in idsToRemove)
            {
                if (_comboPreviousEventInstMap.TryGetValue(removedId, out var prevMap))
                {
                    foreach (var (evId, prevInstId) in prevMap)
                    {
                        if (!idsToRemove.Contains(prevInstId) && survivingIds.Contains(prevInstId))
                            newEventInstMap[evId] = prevInstId;
                        else
                            newEventInstMap.Remove(evId);
                    }
                    _comboPreviousEventInstMap.Remove(removedId);
                }
            }

            var staleKeys = newEventInstMap
                .Where(kv => idsToRemove.Contains(kv.Value))
                .Select(kv => kv.Key)
                .ToList();
            foreach (int sk in staleKeys)
                newEventInstMap.Remove(sk);

            _mixOptimizedAutotuneOverlay = MixOptimizationRunner.WithEventInstMap(
                _mixOptimizedAutotuneOverlay,
                newEventInstMap.Count > 0 ? newEventInstMap : null);
        }

        if (_activeMixOptimizationLayer is not null)
        {
            if (_activeMixOptimizationLayer.Report?.ComboSuggestions is { } suggList)
            {
                for (int i = 0; i < suggList.Count; i++)
                {
                    if (suggList[i].BuiltInstrumentId is { } bid && idsToRemove.Contains(bid))
                        suggList[i] = suggList[i] with { IsApplied = false, BuiltInstrumentId = null };
                }
            }

            if (_activeMixOptimizationLayer.IsActive)
            {
                _activeMixOptimizationLayer = _activeMixOptimizationLayer with
                {
                    EventInstMap = _mixOptimizedAutotuneOverlay?.EventInstMap is { Count: > 0 } eim
                        ? new Dictionary<int, int>(eim)
                        : null,
                    MixOptimizedInstIds = _mixOptimizedInstIds.OrderBy(x => x).ToList(),
                    MixCreatedInstIds = _mixCreatedInstIds.OrderBy(x => x).ToList(),
                    OverlayTables = _mixOptimizedTables is not null
                        ? ProjectSongTablesSnapshot.FromSongTables(_mixOptimizedTables)
                        : _activeMixOptimizationLayer.OverlayTables,
                };
            }
        }
    }

    private ProjectMixOptimizationLayer BuildPersistedLayerLocked(
        ProjectMixOptimizationLayer baseLayer,
        AutotuneResult overlay,
        SongTables tables)
    {
        return baseLayer with
        {
            EventInstMap = overlay.EventInstMap is { Count: > 0 } eim
                ? new Dictionary<int, int>(eim)
                : null,
            DryTwinMap = overlay.DryTwinMap is { Count: > 0 } dtm
                ? dtm.ToDictionary(kv => kv.Key, kv => new ProjectDryTwinEntry(kv.Value.DryInstId, kv.Value.FilterDeprivationCost))
                : null,
            ChipMasterVolTimeline = overlay.ChipMasterVolTimeline is { Count: > 0 } cmv
                ? cmv.OrderBy(kv => kv.Key.ChipIdx)
                    .ThenBy(kv => kv.Key.Row)
                    .Select(kv => new ProjectChipMasterVolEntry(kv.Key.ChipIdx, kv.Key.Row, kv.Value))
                    .ToList()
                : null,
            SectionFtPtrsByChip = overlay.SectionFtPtrsByChip is { Count: > 0 } sfc
                ? sfc.ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value))
                : null,
            MixOptimizedInstIds = _mixOptimizedInstIds.OrderBy(x => x).ToList(),
            MixCreatedInstIds = _mixCreatedInstIds.OrderBy(x => x).ToList(),
            OverlayTables = ProjectSongTablesSnapshot.FromSongTables(tables),
            PercInstMap = overlay.PercInstMap is { Count: > 0 } pim
                ? new Dictionary<int, int>(pim)
                : null,
            ChipAffinityMap = overlay.ChipAffinityMap is { Count: > 0 } cam
                ? cam.Select(kv => new ProjectChipAffinityEntry(kv.Key.SecId, kv.Key.ProgKey, kv.Value)).ToList()
                : null,
            LufsProfiles = overlay.LufsProfiles is { Count: > 0 } lp
                ? new Dictionary<string, LoudnessProfileEntry>(lp, StringComparer.Ordinal)
                : null,
        };
    }
}
