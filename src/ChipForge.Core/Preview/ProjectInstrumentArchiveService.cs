using System.Globalization;

namespace ChipForge.Core.Preview;

/// <summary>
/// Manages per-session instrument baselines, provenance metadata, dirty-state checks,
/// baseline reset, and <see cref="ProjectInstrumentsData"/> archive export/restore.
/// </summary>
public sealed class ProjectInstrumentArchiveService
{
    private readonly ProjectAudioSession _session;
    private readonly Dictionary<int, ProjectInstrumentSnapshot> _instrumentBaselines = [];
    private readonly Dictionary<int, ProjectInstrumentProvenance> _instrumentProvenance = [];

    internal ProjectInstrumentArchiveService(ProjectAudioSession session)
    {
        _session = session;
    }

    internal bool HasBaselineLocked(int instId) => _instrumentBaselines.ContainsKey(instId);

    internal bool TryGetBaselineLocked(int instId, out ProjectInstrumentSnapshot baseline) =>
        _instrumentBaselines.TryGetValue(instId, out baseline!);

    internal bool TryGetProvenanceLocked(int instId, out ProjectInstrumentProvenance provenance) =>
        _instrumentProvenance.TryGetValue(instId, out provenance!);

    internal void SetProvenanceLocked(int instId, ProjectInstrumentProvenance provenance) =>
        _instrumentProvenance[instId] = provenance;

    internal void RemoveInstrumentLocked(int id)
    {
        _instrumentBaselines.Remove(id);
        _instrumentProvenance.Remove(id);
    }

    internal void ClearLocked()
    {
        _instrumentBaselines.Clear();
        _instrumentProvenance.Clear();
    }

    internal void RecordBaselineLocked(InstrumentDef ins, string sourceKind, string? info = null, bool overwrite = false)
    {
        if (!overwrite && _instrumentBaselines.ContainsKey(ins.Id))
            return;
        _instrumentBaselines[ins.Id] = _session.Instruments.CaptureSnapshotLocked(ins);
        _instrumentProvenance[ins.Id] = new ProjectInstrumentProvenance
        {
            SourceKind = sourceKind,
            Info = info ?? (_session.Instruments.CustomRegressionInfo.TryGetValue(ins.Id, out var ri) ? ri : null),
            ImportedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };
    }

    public bool IsInstrumentModifiedFromBaseline(int instId)
    {
        lock (_session.StateLock)
        {
            if (!_instrumentBaselines.TryGetValue(instId, out var baseline))
                return false;
            var ins = _session.Instruments.LastSidInstruments.FirstOrDefault(i => i.Id == instId);
            if (ins is null)
                return false;
            return !_session.Instruments.CaptureSnapshotLocked(ins).ValueEquals(baseline);
        }
    }

    public bool ResetInstrumentToBaseline(int instId)
    {
        var store = _session.Instruments;
        lock (_session.StateLock)
        {
            if (!_instrumentBaselines.TryGetValue(instId, out var baseline))
                return false;
            int idx = store.LastSidInstruments.FindIndex(i => i.Id == instId);
            if (idx < 0)
                return false;

            var restored = baseline.Def.Clone();
            var list = store.LastSidInstruments.ToList();
            list[idx] = restored;
            store.LastSidInstruments = list;

            store.EnterManualModeLocked();
            store.ManualAllowedIds.Add(restored.Id);
            store.CustomizedInstruments[restored.Id] = restored.Clone();
            if (baseline.Wavetable.Count > 0)
            {
                store.CustomWavetables[restored.Id] = baseline.Wavetable.Select(r => (r.Wave, r.Note)).ToList();
                if (ProjectInstrumentApplier.ExtractExternalWavetableSteps(baseline) is { Count: > 0 } extBase)
                    store.CustomWavetableExternalSteps[restored.Id] = extBase;
                else
                    store.CustomWavetableExternalSteps.Remove(restored.Id);
            }
            else
            {
                store.CustomWavetables.Remove(restored.Id);
                store.CustomWavetableExternalSteps.Remove(restored.Id);
            }
            store.CustomGenomes[restored.Id] = baseline.Genome.ToNative();
            if (baseline.Filter.Enabled != 0)
                store.CustomFilters[restored.Id] = baseline.Filter.ToNative();
            else
                store.CustomFilters.Remove(restored.Id);
            if (restored.AutoVariantRule is { } avr)
                store.VariantRules[restored.Id] = avr;
            else
                store.VariantRules.Remove(restored.Id);
            if (_instrumentProvenance.TryGetValue(restored.Id, out var prov) && !string.IsNullOrWhiteSpace(prov.Info))
                store.CustomRegressionInfo[restored.Id] = prov.Info;

            _session.MixOptimization.RemoveInstrumentFlagsLocked(restored.Id);
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
        return true;
    }

    public ProjectInstrumentsData ExportProjectInstruments()
    {
        var store = _session.Instruments;
        lock (_session.StateLock)
        {
            var entries = new List<ProjectInstrumentEntry>(store.LastSidInstruments.Count);
            foreach (var ins in store.LastSidInstruments)
            {
                var curSnap = store.CaptureSnapshotLocked(ins);
                var baseSnap = _instrumentBaselines.TryGetValue(ins.Id, out var b)
                    ? b.DeepClone()
                    : curSnap.DeepClone();
                _instrumentProvenance.TryGetValue(ins.Id, out var prov);
                bool modified = !curSnap.ValueEquals(baseSnap);
                entries.Add(new ProjectInstrumentEntry
                {
                    Id = ins.Id,
                    Provenance = prov ?? new ProjectInstrumentProvenance
                    {
                        SourceKind = store.ManualInstrumentMode ? "manual" : "auto",
                        Info = store.CustomRegressionInfo.GetValueOrDefault(ins.Id),
                    },
                    Baseline = baseSnap,
                    Current = modified ? curSnap : null,
                });
            }

            return new ProjectInstrumentsData
            {
                ManualInstrumentMode = store.ManualInstrumentMode,
                SuppressAutoAllocation = store.SuppressAutoAllocation,
                ManualAllowedIds = [.. store.ManualAllowedIds.OrderBy(x => x)],
                VariantRules = new Dictionary<int, InstrumentVariantRule>(store.VariantRules),
                Entries = entries,
                SpeedTable = store.HasCustomSpeedTable
                    ? store.CustomSpeedTable.Select(r => new SidFont.SidFontWtRow(r.L, r.R)).ToList()
                    : null,
                FilterTable = store.HasCustomFilterTable
                    ? store.CustomFilterTable.Select(r => new SidFont.SidFontWtRow(r.L, r.R)).ToList()
                    : null,
            };
        }
    }

    public void RestoreProjectInstruments(ProjectInstrumentsData? data)
    {
        if (data is null)
            return;

        var store = _session.Instruments;
        var playback = _session.Playback;
        lock (_session.StateLock)
        {
            store.CustomizedInstruments.Clear();
            _instrumentBaselines.Clear();
            _instrumentProvenance.Clear();
            store.CustomWavetables.Clear();
            store.CustomWavetableExternalSteps.Clear();
            store.CustomGenomes.Clear();
            store.CustomFilters.Clear();
            store.CustomSpeedTable.Clear();
            store.HasCustomSpeedTable = false;
            store.CustomFilterTable.Clear();
            store.HasCustomFilterTable = false;
            store.CustomRegressionInfo.Clear();
            store.VariantRules.Clear();
            store.ManualAllowedIds.Clear();

            if (data.SpeedTable is { Count: > 0 } st)
            {
                store.HasCustomSpeedTable = true;
                foreach (var row in st.Take(Gt2Constants.MaxTableRows))
                    store.CustomSpeedTable.Add((row.Wave, row.Note));
            }
            if (data.FilterTable is { Count: > 0 } ft)
            {
                store.HasCustomFilterTable = true;
                foreach (var row in ft.Take(Gt2Constants.MaxTableRows))
                    store.CustomFilterTable.Add((row.Wave, row.Note));
            }

            store.ManualInstrumentMode = data.ManualInstrumentMode || data.Entries.Count > 0;
            store.SuppressAutoAllocation = data.SuppressAutoAllocation;
            foreach (int id in data.ManualAllowedIds)
                store.ManualAllowedIds.Add(id);

            foreach (var (id, rule) in data.VariantRules)
                store.VariantRules[id] = rule;

            var list = new List<InstrumentDef>(data.Entries.Count);
            foreach (var entry in data.Entries)
            {
                var baseline = entry.Baseline.DeepClone();
                var eff = entry.Effective.DeepClone();
                var def = eff.Def.Clone();
                if (store.VariantRules.TryGetValue(def.Id, out var vr))
                    def.AutoVariantRule = vr;

                list.Add(def);
                store.ManualAllowedIds.Add(def.Id);
                store.CustomizedInstruments[def.Id] = def.Clone();
                _instrumentBaselines[def.Id] = baseline;
                if (entry.Provenance is not null)
                    _instrumentProvenance[def.Id] = entry.Provenance;
                if (ProjectInstrumentApplier.ExtractWavetableSteps(eff) is { Count: > 0 } wtSteps)
                {
                    store.CustomWavetables[def.Id] = wtSteps;
                    if (ProjectInstrumentApplier.ExtractExternalWavetableSteps(eff) is { Count: > 0 } extEff)
                        store.CustomWavetableExternalSteps[def.Id] = extEff;
                }
                store.CustomGenomes[def.Id] = eff.Genome.ToNative();
                if (ProjectInstrumentApplier.HasNonZeroFilterData(eff.Filter))
                    store.CustomFilters[def.Id] = eff.Filter.ToNative();
                if (!string.IsNullOrWhiteSpace(entry.Provenance?.Info))
                    store.CustomRegressionInfo[def.Id] = entry.Provenance.Info;
            }

            if (playback.LastTrackerSnapshot is { } prevSnap)
            {
                var updatedTables = (store.LastTables ?? prevSnap.Tables).Clone();
                store.ApplyCustomizedInstrumentsLocked(list, updatedTables, store.LastIs6581);
                store.LastTables = updatedTables;
                playback.LastTrackerSnapshot = new PreviewTrackerSnapshot
                {
                    NumSids = prevSnap.NumSids,
                    ChipModels = prevSnap.ChipModels,
                    TotalRows = prevSnap.TotalRows,
                    SecPerRow = prevSnap.SecPerRow,
                    RowTimesSec = prevSnap.RowTimesSec,
                    BarRows = prevSnap.BarRows,
                    BeatRows = prevSnap.BeatRows,
                    StropheStrideRows = prevSnap.StropheStrideRows,
                    StropheCount = prevSnap.StropheCount,
                    TsNum = prevSnap.TsNum,
                    TsDen = prevSnap.TsDen,
                    ChannelRows = prevSnap.ChannelRows,
                    Patterns = prevSnap.Patterns,
                    ChannelOrders = prevSnap.ChannelOrders,
                    ChannelLoopOrderIndices = prevSnap.ChannelLoopOrderIndices,
                    BasePatternLen = prevSnap.BasePatternLen,
                    ReusePct = prevSnap.ReusePct,
                    Instruments = list.Select(i => i.Clone()).ToArray(),
                    Tables = updatedTables,
                };
            }
            else
            {
                playback.LastPreviewTimeline = [];
                playback.LastTimelineMeta = null;
                playback.LastTrackerSnapshot = null;
                store.LastTables = null;
            }
            store.LastSidInstruments = list;
            _session.InvalidateAllocCacheAndBumpEpochLocked();
        }
        _session.RaiseInstrumentsCustomized();
    }
}
