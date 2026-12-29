using System.Globalization;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

public static partial class SongMixPostOptimizer
{
    private sealed record MaterializedTrellisState(
        List<(int R0, int R1)> Sections,
        Dictionary<int, int> EventInstMap,
        Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> InstMap,
        Dictionary<(int SecId, string ProgKey), int> ChipAffinityMap,
        Dictionary<int, int> SectionFtPtrs,
        Dictionary<int, Dictionary<int, int>> SectionFtPtrsByChip,
        Dictionary<int, Stage3Fx.DryTwinFallback> DryTwinMap,
        Dictionary<(int ChipIdx, int Row), byte> ChipMasterVolTimeline,
        Dictionary<int, int> InstToTrack,
        Dictionary<int, int> InstToChip,
        Dictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)> CompromiseFilterByInst,
        Dictionary<int, CompromiseFlags> CompromisedReasons,
        Dictionary<(int ChipIdx, int SecId), HashSet<int>> PhraseDryTwinTracksByChip);

    private static unsafe int EstimateWtRows(in NativeSidGenome g) =>
        Math.Clamp((int)g.WtLen, 1, 16) + 1;

    private static unsafe int EstimatePtRows(in NativeSidGenome g) =>
        GenomeTables.GenomeUsesPulse(in g)
            ? (g.PtLen > 0 ? Math.Clamp((int)g.PtLen, 1, 16) + 1 : 4)
            : 0;

    private static int EstimateFtRows(in NativeFilterSpec f) =>
        f.FiltEnabled == 0
            ? 0
            : (f.FtLen > 0 ? Math.Clamp((int)f.FtLen, 1, 16) + 1 : (f.FiltStage2Delay > 0 ? 6 : 5));

    private static bool CanFitFilterRows(SongTables tables, in NativeFilterSpec f) =>
        f.FiltEnabled == 0 || tables.FtL.Count + EstimateFtRows(in f) <= Gt2Constants.MaxTableRows;

    private static bool CanFitGenomeAndFilter(SongTables tables, in NativeSidGenome g, in NativeFilterSpec f) =>
        tables.WtL.Count + EstimateWtRows(in g) <= Gt2Constants.MaxTableRows
        && tables.PtL.Count + EstimatePtRows(in g) <= Gt2Constants.MaxTableRows
        && CanFitFilterRows(tables, in f)
        && tables.StL.Count + ((g.VibDelay > 0 || g.HasVib != 0) ? 1 : 0) <= Gt2Constants.MaxTableRows;

    private static MaterializedTrellisState MaterializeTrellisDecisions(
        MixOptimizationRequest request,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        bool filterAllowed,
        int multispeed) =>
        new TrellisMaterializerContext(
            request,
            phrases,
            trellis,
            analysisByTrack,
            instruments,
            tables,
            emitter,
            chipModels,
            filterAllowed,
            multispeed).Materialize();

    private sealed class TrellisMaterializerContext
    {
        private readonly MixOptimizationRequest _request;
        private readonly IReadOnlyList<MusicalPhrase> _phrases;
        private readonly ArrangementTrellisResult _trellis;
        private readonly IReadOnlyDictionary<int, TrackAmbitusAnalysis> _analysisByTrack;
        private readonly List<InstrumentDef> _instruments;
        private readonly SongTables _tables;
        private readonly TableEmitter _emitter;
        private readonly string[] _chipModels;
        private readonly int _numSids;
        private readonly bool _filterAllowed;
        private readonly int _multispeed;

        private readonly List<(int R0, int R1)> _sections;
        private readonly Dictionary<int, int> _eventInstMap;
        private readonly Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> _instMap;
        private readonly Dictionary<(int SecId, string ProgKey), int> _chipAffinityMap = [];
        private readonly Dictionary<int, int> _sectionFtPtrs = [];
        private readonly Dictionary<int, Dictionary<int, int>> _sectionFtPtrsByChip = [];
        private readonly Dictionary<int, Stage3Fx.DryTwinFallback> _dryTwinMap;
        private readonly Dictionary<(int ChipIdx, int Row), byte> _chipMasterVolTimeline = [];
        private readonly Dictionary<int, int> _instToTrack = [];
        private readonly Dictionary<int, int> _instToChip = [];
        private readonly Dictionary<int, (int ChipIdx, NativeFilterSpec CompromiseFilter)> _compromiseFilterByInst = [];
        private readonly Dictionary<int, CompromiseFlags> _compromised = [];
        private readonly Dictionary<(int ChipIdx, int SecId), HashSet<int>> _phraseDryTwinTracksByChip = [];

        private readonly HashSet<string> _sharedBaseProgs;
        private readonly Dictionary<int, bool> _baselinePerNoteFilter;
        private readonly Dictionary<TrackInstCacheKey, int> _trackTierInstCache = [];
        private readonly Dictionary<int, TrackInstCacheKey> _instClaimedKey = [];
        private readonly HashSet<int> _protectedBaselineIds;
        private readonly Dictionary<int, List<QuantizedEvent>> _trackEventsLookup;
        private readonly Dictionary<int, byte> _prevMasterVolByChip = [];
        private readonly HashSet<(string ProgKey, string ShortOrLong)> _writtenGlobalInstMapKeys = [];

        public TrellisMaterializerContext(
            MixOptimizationRequest request,
            IReadOnlyList<MusicalPhrase> phrases,
            ArrangementTrellisResult trellis,
            IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
            List<InstrumentDef> instruments,
            SongTables tables,
            TableEmitter emitter,
            string[] chipModels,
            bool filterAllowed,
            int multispeed)
        {
            _request = request;
            _phrases = phrases;
            _trellis = trellis;
            _analysisByTrack = analysisByTrack;
            _instruments = instruments;
            _tables = tables;
            _emitter = emitter;
            _chipModels = chipModels;
            _numSids = chipModels.Length;
            _filterAllowed = filterAllowed;
            _multispeed = multispeed;

            _sections = phrases.Select(p => (p.StartRow, p.EndRow)).ToList();
            if (_sections.Count == 0)
                _sections.Add((0, Math.Max(1, request.TotalRows)));

            _eventInstMap = request.BaselineAutotuneResult?.EventInstMap is not null
                ? new Dictionary<int, int>(request.BaselineAutotuneResult.EventInstMap)
                : new Dictionary<int, int>();
            _instMap = request.BaselineAutotuneResult?.InstMap is not null
                ? new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>(request.BaselineAutotuneResult.InstMap)
                : new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>();
            for (int c = 0; c < _numSids; c++)
            {
                _sectionFtPtrsByChip[c] = [];
                _prevMasterVolByChip[c] = 15;
            }
            _dryTwinMap = request.BaselineAutotuneResult?.DryTwinMap is not null
                ? new Dictionary<int, Stage3Fx.DryTwinFallback>(request.BaselineAutotuneResult.DryTwinMap)
                : new Dictionary<int, Stage3Fx.DryTwinFallback>();

            var tracksPerBaseProg = GroupTracksByBaseProg(request.ActiveCleanEvents);
            _sharedBaseProgs = tracksPerBaseProg
                .Where(kv => kv.Value.Count > 1)
                .Select(kv => kv.Key)
                .ToHashSet(StringComparer.Ordinal);
            PurgeStaleBaselineInstMapEntries(_instMap, tracksPerBaseProg.Keys);

            _baselinePerNoteFilter = new Dictionary<int, bool>(instruments.Count);
            for (int i = 0; i < instruments.Count; i++)
                _baselinePerNoteFilter[instruments[i].Id] = instruments[i].IsPerNoteFilter;

            _protectedBaselineIds = new HashSet<int>(request.BaselineAutotuneResult?.PercInstMap?.Values ?? Enumerable.Empty<int>());
            _trackEventsLookup = request.ActiveCleanEvents.GroupBy(e => e.Trk).ToDictionary(g => g.Key, g => g.ToList());
        }

        public MaterializedTrellisState Materialize()
        {
            for (int pIdx = 0; pIdx < _phrases.Count && pIdx < _trellis.PhraseDecisions.Count; pIdx++)
            {
                var phrase = _phrases[pIdx];
                var dec = _trellis.PhraseDecisions[pIdx];

                ApplyPhraseMasterVolumeTimeline(pIdx, phrase, dec);
                EmitSharedCompromiseSectionFilters(pIdx, dec);

                var leadTrackForBaseProg = ResolvePhraseLeadTracksByProg(phrase);

                // H5: Assign each event ONLY to the phrase containing its R0 (note-on) so boundary-spanning notes are never overwritten.
                foreach (var ev in phrase.Events)
                {
                    if (ev.R0 < phrase.StartRow || ev.R0 >= phrase.EndRow)
                        continue;
                    string bpk = BuildBaseProgKey(ev);
                    bool isLead = !_sharedBaseProgs.Contains(bpk) || leadTrackForBaseProg.GetValueOrDefault(bpk, ev.Trk) == ev.Trk;
                    MaterializePhraseEvent(ev, pIdx, dec, isLead);
                }
            }

            MaterializeTrailingEvents();
            EmitSectionFilterBypasses();

            return new MaterializedTrellisState(
                _sections,
                _eventInstMap,
                _instMap,
                _chipAffinityMap,
                _sectionFtPtrs,
                _sectionFtPtrsByChip,
                _dryTwinMap,
                _chipMasterVolTimeline,
                _instToTrack,
                _instToChip,
                _compromiseFilterByInst,
                _compromised,
                _phraseDryTwinTracksByChip);
        }

        private static Dictionary<string, HashSet<int>> GroupTracksByBaseProg(IReadOnlyList<QuantizedEvent> events)
        {
            // H5: Identify Progs shared by multiple tracks so track-disambiguated keys never collide and canonical keys pick lead.
            var tracksPerBaseProg = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            foreach (var ev in events)
            {
                string bpk = BuildBaseProgKey(ev);
                if (!tracksPerBaseProg.TryGetValue(bpk, out var trkSet))
                {
                    trkSet = [];
                    tracksPerBaseProg[bpk] = trkSet;
                }
                trkSet.Add(ev.Trk);
            }
            return tracksPerBaseProg;
        }

        private static void PurgeStaleBaselineInstMapEntries(
            Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> instMap,
            IEnumerable<string> activeBaseProgKeys)
        {
            var activeBaseKeys = activeBaseProgKeys.ToHashSet(StringComparer.Ordinal);
            if (instMap.Count == 0 || activeBaseKeys.Count == 0)
                return;

            var staleKeys = instMap.Keys.Where(k => activeBaseKeys.Contains(k.ProgKey)).ToList();
            foreach (var sk in staleKeys)
                instMap.Remove(sk);
        }

        private void FlagCompromise(int instId, CompromiseFlags flag)
        {
            if (instId <= 0)
                return;
            _compromised[instId] = _compromised.GetValueOrDefault(instId) | flag;
        }

        private HashSet<int> CollectActiveInstIds()
        {
            var active = new HashSet<int>(_protectedBaselineIds);
            foreach (int k in _instClaimedKey.Keys) active.Add(k);
            foreach (int k in _instToTrack.Keys) active.Add(k);
            foreach (int v in _eventInstMap.Values) active.Add(v);
            foreach (var kv in _dryTwinMap)
            {
                active.Add(kv.Key);
                active.Add(kv.Value.DryInstId);
            }
            ExpandReferencedSubLayerInstIds(active, _instruments);
            return active;
        }

        private int CountActiveInstSlots() => CollectActiveInstIds().Count;

        private double ResolveTrueDryDepCost(int trk, string cellKey, string tierKind, double fallbackCost)
        {
            if (_request.SidFontStack is not null
                && _analysisByTrack.TryGetValue(trk, out var trkAna)
                && SidFontCellKey.TryParse(cellKey, out string r, out string d, out string v, out string a))
            {
                SidFontEntry? entry = !string.IsNullOrWhiteSpace(trkAna.SidFontEntryId)
                    ? _request.SidFontStack.ResolveById(trkAna.SidFontEntryId, _multispeed)?.Entry
                    : null;
                entry ??= _request.SidFontStack.ResolveGmProgram(trkAna.DominantProgram, "mid", "long", "mid", "retrigger", _multispeed)?.Entry;
                var cell = entry is not null ? SidFontStack.ResolveCell(entry, r, d, v, a)?.Cell : null;
                if (cell is not null)
                {
                    var dryTier = cell.Tiers.FirstOrDefault(t => string.Equals(t.Kind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase));
                    var filtTier = cell.Tiers.FirstOrDefault(t => string.Equals(t.Kind, tierKind, StringComparison.OrdinalIgnoreCase))
                        ?? cell.Tiers.FirstOrDefault(t => string.Equals(t.Kind, SidFontTierKinds.Filtered1v, StringComparison.OrdinalIgnoreCase));
                    if (dryTier is not null && filtTier is not null)
                        return Math.Clamp((double)(dryTier.Loss - filtTier.Loss), 0.0, 4.0);
                }
            }
            return Math.Clamp(fallbackCost, 0.0, 4.0);
        }

        private int? ExportWithReclaim(
            in NativeSidGenome genome,
            string name,
            int baseProg,
            NativeFilterSpec? perNoteFilter,
            bool is6581,
            int midiPitch)
        {
            // Count actually active post-pruner instrument slots (ignoring unused 1..71 classic slots).
            // Allow >63 up to byte.MaxValue here; TablePruner compacts >63 at .sng export.
            if (CountActiveInstSlots() < byte.MaxValue && _instruments.Count < byte.MaxValue)
            {
                return GenomeTables.ExportGenomeAsInstrument(
                    _instruments, _tables, _emitter, in genome, name, baseProg,
                    isPerc: false, perNoteFilter: perNoteFilter, is6581: is6581, midiPitch: midiPitch);
            }

            if (CountActiveInstSlots() >= byte.MaxValue)
                return null;

            // Reclaim an unreferenced baseline instrument slot when instruments.Count is near byte.MaxValue.
            var inUse = CollectActiveInstIds();

            int freeIdx = -1;
            for (int i = 0; i < _instruments.Count; i++)
            {
                if (!inUse.Contains(_instruments[i].Id))
                {
                    freeIdx = i;
                    break;
                }
            }
            if (freeIdx < 0)
                return null;

            var tmp = new List<InstrumentDef>(1);
            int? tmpId = GenomeTables.ExportGenomeAsInstrument(
                tmp, _tables, _emitter, in genome, name, baseProg,
                isPerc: false, perNoteFilter: perNoteFilter, is6581: is6581, midiPitch: midiPitch);
            if (tmpId is null || tmp.Count == 0)
                return null;

            var exported = tmp[0];
            exported.Id = freeIdx + 1;
            _instruments[freeIdx] = exported;
            return exported.Id;
        }

        private static string BuildFilterPolicyKey(int trk, int[] layerChips, ArrangementPhraseDecision dec, bool forceDry)
        {
            if (forceDry)
                return "DRY";
            var parts = new string[layerChips.Length];
            for (int li = 0; li < layerChips.Length; li++)
            {
                int lc = layerChips[li];
                if (dec.ChipFilters.TryGetValue(lc, out var lcf))
                {
                    if (lcf.Policy == ChipFilterPolicy.SharedCompromise)
                        parts[li] = $"S:{lcf.FilterSpec.FiltMode:X2}:{lcf.FilterSpec.FiltCutoff:X2}:{lcf.FilterSpec.FiltRes:X2}";
                    else if (lcf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins && lcf.DryTwinTrackIndices.Contains(trk))
                        parts[li] = "D";
                    else
                        parts[li] = "P";
                }
                else
                {
                    parts[li] = "P";
                }
            }
            return string.Join("|", parts);
        }

        private int ResolveOrExportTrackTierInstrument(
            int trk,
            string tierKind,
            string cellKey,
            int[] layerChips,
            ArrangementPhraseDecision dec,
            bool forceDry)
        {
            if (_request.UseLoadedInstrumentsOnly
                && cellKey.StartsWith("loaded:", StringComparison.Ordinal)
                && int.TryParse(cellKey.AsSpan(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int loadedInstId)
                && loadedInstId >= 1 && loadedInstId <= _instruments.Count)
            {
                _instToTrack.TryAdd(loadedInstId, trk);
                _instToChip.TryAdd(loadedInstId, layerChips[0]);
                return loadedInstId;
            }

            string layoutKey = forceDry ? layerChips[0].ToString(CultureInfo.InvariantCulture) : string.Join(",", layerChips);
            string filterPolicyKey = BuildFilterPolicyKey(trk, layerChips, dec, forceDry);
            var ck = new TrackInstCacheKey(trk, tierKind, cellKey, forceDry, layoutKey, filterPolicyKey);
            if (_trackTierInstCache.TryGetValue(ck, out int cached))
                return cached;

            bool layer0SharedCompromise = !forceDry
                && dec.ChipFilters.TryGetValue(layerChips[0], out var cf0)
                && cf0.Policy == ChipFilterPolicy.SharedCompromise;

            if (TryReuseBaselineTrackTierInstrument(trk, tierKind, cellKey, layerChips, forceDry, layer0SharedCompromise, ck, out int reusedId))
                return reusedId;

            if (CountActiveInstSlots() >= byte.MaxValue || _instruments.Count >= byte.MaxValue)
                return ReuseFallbackTrackInstrumentOnSlotExhaustion(trk, layerChips[0]);

            if (TryExportSidFontTrackTierInstrument(trk, tierKind, cellKey, layerChips, dec, forceDry, layer0SharedCompromise, ck, out int exportedId))
                return exportedId;

            return TryCloneOrReuseBaselineFallbackInstrument(trk, tierKind, cellKey, layerChips, forceDry, layer0SharedCompromise, ck);
        }

        private bool TryReuseBaselineTrackTierInstrument(
            int trk,
            string tierKind,
            string cellKey,
            int[] layerChips,
            bool forceDry,
            bool layer0SharedCompromise,
            TrackInstCacheKey ck,
            out int reusedId)
        {
            reusedId = 0;
            if (!_trackEventsLookup.TryGetValue(trk, out var trkEvs))
                return false;

            foreach (var ev in trkEvs)
            {
                if (!_eventInstMap.TryGetValue(ev.Id, out int existingId)
                    || existingId < 1 || existingId > _instruments.Count)
                {
                    continue;
                }

                var existing = _instruments[existingId - 1];
                bool isLayered = (existing.ExtraLayers is { Count: > 0 }) || existing.DualLayerInstId > 0;
                bool origPerNoteFilt = _baselinePerNoteFilter.GetValueOrDefault(existingId, existing.IsPerNoteFilter);

                if (_instClaimedKey.TryGetValue(existingId, out var claimedCk) && claimedCk != ck)
                    continue;

                if (!forceDry
                    && !layer0SharedCompromise
                    && layerChips.Length <= 1
                    && string.Equals(existing.SidFontTierKind, tierKind, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(existing.SidFontCellKey) || string.Equals(existing.SidFontCellKey, cellKey, StringComparison.OrdinalIgnoreCase)))
                {
                    _trackTierInstCache[ck] = existingId;
                    _instClaimedKey[existingId] = ck;
                    _instToTrack.TryAdd(existingId, trk);
                    _instToChip.TryAdd(existingId, layerChips[0]);
                    reusedId = existingId;
                    return true;
                }

                // C3: Never return a 2V/3V layered instrument as a Dry1v fallback twin.
                if (forceDry && !origPerNoteFilt && !existing.IsPerNoteFilter && !isLayered)
                {
                    _trackTierInstCache[ck] = existingId;
                    _instClaimedKey[existingId] = ck;
                    _instToTrack.TryAdd(existingId, trk);
                    _instToChip.TryAdd(existingId, layerChips[0]);
                    reusedId = existingId;
                    return true;
                }
            }

            return false;
        }

        private int ReuseFallbackTrackInstrumentOnSlotExhaustion(int trk, int primaryChip)
        {
            if (!_trackEventsLookup.TryGetValue(trk, out var fallbackEvs))
                return 0;

            foreach (var ev in fallbackEvs)
            {
                if (_eventInstMap.TryGetValue(ev.Id, out int fbId) && fbId >= 1)
                {
                    _instToTrack.TryAdd(fbId, trk);
                    _instToChip.TryAdd(fbId, primaryChip);
                    return fbId;
                }
            }
            return 0;
        }

        private bool TryExportSidFontTrackTierInstrument(
            int trk,
            string tierKind,
            string cellKey,
            int[] layerChips,
            ArrangementPhraseDecision dec,
            bool forceDry,
            bool layer0SharedCompromise,
            TrackInstCacheKey ck,
            out int exportedId)
        {
            exportedId = 0;
            if (!_analysisByTrack.TryGetValue(trk, out var analysis) || _request.SidFontStack is null)
                return false;

            SidFontEntry? entry = !string.IsNullOrWhiteSpace(analysis.SidFontEntryId)
                ? _request.SidFontStack.ResolveById(analysis.SidFontEntryId, _multispeed)?.Entry
                : null;
            entry ??= _request.SidFontStack.ResolveGmProgram(analysis.DominantProgram, "mid", "long", "mid", "retrigger", _multispeed)?.Entry;

            if (entry is null || !SidFontCellKey.TryParse(cellKey, out string r, out string d, out string v, out string a))
                return false;

            var cell = SidFontStack.ResolveCell(entry, r, d, v, a)?.Cell;
            if (cell is null)
                return false;

            string targetKind = forceDry ? SidFontTierKinds.Dry1v : tierKind;
            string[] targetChipModels = forceDry
                ? [_chipModels[Math.Clamp(layerChips[0], 0, _numSids - 1)]]
                : layerChips.Select(ci => _chipModels[Math.Clamp(ci, 0, _numSids - 1)]).ToArray();
            if (targetChipModels.Length == 0)
                targetChipModels = _chipModels;

            bool IsCompatibleHealthyTier(SidFontTier t) =>
                t.Layers.Count > 0
                && !SidFontArchive.TierHasNoWaveform(t)
                && !SidFontAutotuneHook.IsUnexportableRingSyncTier(t)
                && ArrangementTrellisOptimizer.IsTierCompatibleWithChipModels(t, targetChipModels);

            bool IsEligibleFallback(SidFontTier t)
            {
                if (!IsCompatibleHealthyTier(t))
                    return false;
                if (!_filterAllowed && t.NeedsFilter)
                    return false;
                if (!_request.Layering && t.Voices > 1)
                    return false;
                bool isCross = t.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v || t.Chips.Count > 1;
                return !isCross || t.Layers.Count <= Math.Max(1, layerChips.Length);
            }

            var tier = cell.Tiers.Where(t => IsCompatibleHealthyTier(t) && string.Equals(t.Kind, targetKind, StringComparison.OrdinalIgnoreCase)).OrderBy(t => t.Loss).FirstOrDefault()
                ?? (forceDry
                    ? cell.Tiers.Where(t => IsCompatibleHealthyTier(t) && !t.NeedsFilter && t.Voices == 1).OrderBy(t => t.Loss).FirstOrDefault()
                        ?? cell.Tiers.Where(t => IsCompatibleHealthyTier(t) && !t.NeedsFilter).OrderBy(t => t.Voices).ThenBy(t => t.Loss).FirstOrDefault()
                    : cell.Tiers.Where(IsEligibleFallback).OrderBy(t => t.Loss).FirstOrDefault());

            if (tier is not { Layers.Count: > 0 })
                return false;

            var layer0 = tier.Layers[0];
            var g0 = layer0.ResolveGenome();
            var f0 = (!forceDry && !layer0SharedCompromise && _filterAllowed && tier.NeedsFilter)
                ? layer0.ResolveFilter()
                : default;
            if (f0.FiltEnabled != 0 && (f0.FiltVoiceMask & 0x07) == 0)
                f0 = f0 with { FiltVoiceMask = 0x01 };
            bool is6581 = layer0.Chip.Contains("6581", StringComparison.OrdinalIgnoreCase);

            if (!CanFitGenomeAndFilter(_tables, in g0, in f0))
                return false;

            int? newIdOpt = ExportWithReclaim(
                in g0,
                $"{(forceDry ? "Dry" : "SF")} {entry.Name}",
                entry.GmProgram ?? 0,
                f0.FiltEnabled != 0 ? f0 : null,
                is6581,
                analysis.MedianPitch);

            if (newIdOpt is not { } newId)
                return false;

            var newInst = _instruments[newId - 1];
            newInst.PrimaryLayerVol = layer0.LayerVol;
            newInst.SidFontEntryId = entry.Id;
            newInst.SidFontCellKey = cellKey;
            newInst.SidFontTierKind = forceDry ? SidFontTierKinds.Dry1v : tier.Kind;
            if (f0.FiltEnabled != 0 && f0.FiltEnvTicks == 0)
                newInst.IsPerNoteFilter = false;

            if (layer0SharedCompromise)
            {
                newInst.IsPerNoteFilter = false;
                newInst.FtPtr = 0;
            }

            _instToChip[newId] = layerChips[0];

            if (!forceDry && tier.Layers.Count > 1 && _request.Layering)
                ExportExtraVoiceLayers(newInst, entry, tier, tierKind, cellKey, trk, layerChips, dec, analysis);

            _trackTierInstCache[ck] = newId;
            _instClaimedKey[newId] = ck;
            _instToTrack[newId] = trk;
            exportedId = newId;
            return true;
        }

        private void ExportExtraVoiceLayers(
            InstrumentDef newInst,
            SidFontEntry entry,
            SidFontTier tier,
            string tierKind,
            string cellKey,
            int trk,
            int[] layerChips,
            ArrangementPhraseDecision dec,
            TrackAmbitusAnalysis analysis)
        {
            bool isCross = tier.Kind is SidFontTierKinds.CrossSid2v or SidFontTierKinds.CrossSid3v || tier.Chips.Count > 1;
            int ownChip = layerChips[0];
            var extra = new List<ExtraVoiceLayerSpec>(tier.Layers.Count - 1);
            List<(int SubId, int LayerChip)>? subFilteredLayers = null;

            for (int li = 1; li < tier.Layers.Count; li++)
            {
                if (CountActiveInstSlots() >= byte.MaxValue || _instruments.Count >= byte.MaxValue)
                    break;

                var sl = tier.Layers[li];
                var sg = sl.ResolveGenome();
                int layerChip = li < layerChips.Length
                    ? layerChips[li]
                    : (isCross ? (ownChip + li) % _numSids : ownChip);
                bool hasSubCf = dec.ChipFilters.TryGetValue(layerChip, out var scf);
                bool subSharedCompromise = hasSubCf && scf!.Policy == ChipFilterPolicy.SharedCompromise;
                bool subDryTwin = hasSubCf
                    && scf!.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                    && scf.DryTwinTrackIndices.Contains(trk);

                var sf = (_filterAllowed && tier.NeedsFilter && !subSharedCompromise && !subDryTwin)
                    ? sl.ResolveFilter()
                    : default;
                if (sf.FiltEnabled != 0 && (sf.FiltVoiceMask & 0x07) == 0)
                    sf = sf with { FiltVoiceMask = 0x01 };
                bool s6581 = sl.Chip.Contains("6581", StringComparison.OrdinalIgnoreCase);

                if (!CanFitGenomeAndFilter(_tables, in sg, in sf))
                    continue;

                int? subIdOpt = ExportWithReclaim(
                    in sg,
                    $"SL{li} {entry.Name}",
                    entry.GmProgram ?? 0,
                    sf.FiltEnabled != 0 ? sf : null,
                    s6581,
                    analysis.MedianPitch);
                if (subIdOpt is not { } subId)
                    continue;

                var subInst = _instruments[subId - 1];
                subInst.PrimaryLayerVol = sl.LayerVol;
                subInst.SidFontEntryId = entry.Id;
                subInst.SidFontCellKey = cellKey;
                subInst.SidFontTierKind = tier.Kind;
                if (sf.FiltEnabled != 0 && sf.FiltEnvTicks == 0)
                    subInst.IsPerNoteFilter = false;
                if (subSharedCompromise)
                {
                    subInst.IsPerNoteFilter = false;
                    subInst.FtPtr = 0;
                    FlagCompromise(subId, CompromiseFlags.FilterCompromise);
                    _compromiseFilterByInst[subId] = (layerChip, scf!.FilterSpec);
                }
                if (dec.ChipVolMismatchLoss.GetValueOrDefault(layerChip, 0.0) > 1e-4)
                    FlagCompromise(subId, CompromiseFlags.ChipVolMismatch);

                _instToTrack[subId] = trk;
                _instToChip[subId] = layerChip;

                if (subInst.IsPerNoteFilter)
                {
                    subFilteredLayers ??= [];
                    subFilteredLayers.Add((subId, layerChip));
                }

                int chipOffset = isCross
                    ? (layerChip - ownChip + _numSids) % _numSids
                    : 0;
                extra.Add(new ExtraVoiceLayerSpec(subId, isCross, chipOffset, sl.DetuneCents, sl.LayerVol));
            }

            if (extra.Count > 0)
            {
                newInst.ExtraLayers = extra;
                newInst.DualLayerInstId = extra[0].InstId;
            }
            if (subFilteredLayers is not null)
            {
                foreach (var (subId, subChip) in subFilteredLayers)
                {
                    if (_dryTwinMap.ContainsKey(subId))
                        continue;
                    int subDryId = ResolveOrExportTrackTierInstrument(trk, SidFontTierKinds.Dry1v, cellKey, [subChip], dec, forceDry: true);
                    if (subDryId > 0 && subDryId != subId && subDryId <= _instruments.Count
                        && !_instruments[subDryId - 1].IsPerNoteFilter && _instruments[subDryId - 1].FtPtr == 0)
                    {
                        double subDepCost = ResolveTrueDryDepCost(trk, cellKey, tierKind, fallbackCost: 0.10);
                        _dryTwinMap[subId] = new Stage3Fx.DryTwinFallback(subDryId, subDepCost);
                    }
                }
            }
        }

        private int TryCloneOrReuseBaselineFallbackInstrument(
            int trk,
            string tierKind,
            string cellKey,
            int[] layerChips,
            bool forceDry,
            bool layer0SharedCompromise,
            TrackInstCacheKey ck)
        {
            if (!_trackEventsLookup.TryGetValue(trk, out var evList))
                return 0;

            _analysisByTrack.TryGetValue(trk, out var analysis);
            foreach (var ev in evList)
            {
                if (!_eventInstMap.TryGetValue(ev.Id, out int baseIid) || baseIid < 1 || baseIid > _instruments.Count)
                    continue;

                var baseDef = _instruments[baseIid - 1];
                bool baseInUseElsewhere = _instClaimedKey.TryGetValue(baseIid, out var existingClaim) && existingClaim != ck;
                if (!forceDry && !layer0SharedCompromise && !baseInUseElsewhere)
                {
                    if (string.Equals(tierKind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase)
                        && string.IsNullOrWhiteSpace(baseDef.SidFontTierKind)
                        && !baseDef.IsPerNoteFilter
                        && baseDef.FtPtr == 0)
                    {
                        baseDef.SidFontTierKind = SidFontTierKinds.Dry1v;
                    }
                    _trackTierInstCache[ck] = baseIid;
                    _instClaimedKey[baseIid] = ck;
                    _instToTrack.TryAdd(baseIid, trk);
                    _instToChip.TryAdd(baseIid, layerChips[0]);
                    return baseIid;
                }

                var (bg, bf, _, _) = GenomeTables.ReadGenomeDetailed(baseDef, _tables, _multispeed);
                var cloneFilter = (forceDry || layer0SharedCompromise) ? default : bf;
                if (cloneFilter.FiltEnabled != 0 && (cloneFilter.FiltVoiceMask & 0x07) == 0)
                    cloneFilter = cloneFilter with { FiltVoiceMask = 0x01 };
                bool c6581 = _chipModels[Math.Clamp(layerChips[0], 0, _numSids - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);

                if (CanFitGenomeAndFilter(_tables, in bg, in cloneFilter))
                {
                    string prefix = forceDry ? "Dry" : (layer0SharedCompromise ? "Cmp" : "Var");
                    string cloneName = $"{prefix} {baseDef.Name}" is { Length: > 15 } s ? s[..15] : $"{prefix} {baseDef.Name}";
                    int? cloneIdOpt = ExportWithReclaim(
                        in bg,
                        cloneName,
                        baseDef.BaseProg ?? 0,
                        perNoteFilter: cloneFilter.FiltEnabled != 0 ? cloneFilter : null,
                        is6581: c6581,
                        midiPitch: analysis?.MedianPitch ?? 60);
                    if (cloneIdOpt is { } cloneId)
                    {
                        var cloneDef = _instruments[cloneId - 1];
                        cloneDef.PrimaryLayerVol = baseDef.PrimaryLayerVol;
                        cloneDef.SidFontEntryId = baseDef.SidFontEntryId;
                        cloneDef.SidFontCellKey = cellKey;
                        cloneDef.SidFontTierKind = forceDry ? SidFontTierKinds.Dry1v : tierKind;
                        _trackTierInstCache[ck] = cloneId;
                        _instClaimedKey[cloneId] = ck;
                        _instToTrack[cloneId] = trk;
                        _instToChip[cloneId] = layerChips[0];
                        return cloneId;
                    }
                }

                if (!forceDry && !baseInUseElsewhere)
                {
                    _trackTierInstCache[ck] = baseIid;
                    _instClaimedKey[baseIid] = ck;
                    _instToTrack.TryAdd(baseIid, trk);
                    _instToChip.TryAdd(baseIid, layerChips[0]);
                    return baseIid;
                }
            }

            return 0;
        }

        private void ApplyPhraseMasterVolumeTimeline(int pIdx, MusicalPhrase phrase, ArrangementPhraseDecision dec)
        {
            if (_request.NoMasterVol)
                return;

            foreach (var (chipIdx, vol) in dec.ChipMasterVols)
            {
                byte clampedVol = Math.Clamp(vol, (byte)1, (byte)15);
                if (_prevMasterVolByChip[chipIdx] != clampedVol || (pIdx == 0 && clampedVol < 15))
                {
                    _chipMasterVolTimeline[(chipIdx, phrase.StartRow)] = clampedVol;
                    _prevMasterVolByChip[chipIdx] = clampedVol;
                }
            }
        }

        private void EmitSharedCompromiseSectionFilters(int pIdx, ArrangementPhraseDecision dec)
        {
            // Section Filters per chip (only for SharedCompromise; ExclusiveOwner/DryTwin chips keep $D417 per-owner without routing dry voices)
            foreach (var (chipIdx, cf) in dec.ChipFilters)
            {
                if (cf.Policy != ChipFilterPolicy.SharedCompromise || cf.FilterSpec.FiltEnabled == 0)
                    continue;

                bool is6581 = _chipModels[Math.Clamp(chipIdx, 0, _numSids - 1)].Contains("6581", StringComparison.OrdinalIgnoreCase);
                var fSpec = cf.FilterSpec;
                if ((fSpec.FiltVoiceMask & 0x07) == 0)
                    fSpec = fSpec with { FiltVoiceMask = 0x07 };
                if (CanFitFilterRows(_tables, in fSpec))
                {
                    int ftPtr = _emitter.AppendFilterProgram(_tables, in fSpec, is6581);
                    if (ftPtr > 0)
                    {
                        _sectionFtPtrsByChip[chipIdx][pIdx] = ftPtr;
                        if (chipIdx == 0)
                            _sectionFtPtrs[pIdx] = ftPtr;
                    }
                }
            }
        }

        private static Dictionary<string, int> ResolvePhraseLeadTracksByProg(MusicalPhrase phrase)
        {
            var leadTrackForBaseProg = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (int trk in phrase.ActiveTrackIndices.OrderByDescending(t => phrase.TrackProminence.GetValueOrDefault(t, 0.0)).ThenBy(t => t))
            {
                if (!phrase.TrackAmbitus.TryGetValue(trk, out _))
                    continue;

                foreach (var ev in phrase.Events)
                {
                    if (ev.Trk == trk && ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow)
                    {
                        leadTrackForBaseProg.TryAdd(BuildBaseProgKey(ev), trk);
                        break;
                    }
                }
            }
            return leadTrackForBaseProg;
        }

        private void MaterializePhraseEvent(QuantizedEvent ev, int pIdx, ArrangementPhraseDecision dec, bool isLeadForSharedProg)
        {
            if (!dec.TrackTiers.TryGetValue(ev.Trk, out string? tierKind))
                return;

            int primaryChip = dec.TrackPrimaryChips.GetValueOrDefault(ev.Trk, 0);
            int[] layerChips = dec.TrackLayerChips.TryGetValue(ev.Trk, out var lc) && lc.Length > 0
                ? lc
                : [primaryChip];
            string cellKey = dec.TrackCellKeys.GetValueOrDefault(
                ev.Trk,
                _analysisByTrack.TryGetValue(ev.Trk, out var an) ? an.UnifiedCellKey : "mid/long/mid/retrigger");

            string baseKey = BuildBaseProgKey(ev);
            bool isSharedProg = _sharedBaseProgs.Contains(baseKey);
            string disambigKey = BuildDisambiguatedProgKey(ev, isSharedProg);

            _chipAffinityMap[(pIdx, disambigKey)] = primaryChip;
            if (!isSharedProg || isLeadForSharedProg)
                _chipAffinityMap[(pIdx, baseKey)] = primaryChip;

            int instId = ResolveOrExportTrackTierInstrument(ev.Trk, tierKind, cellKey, layerChips, dec, forceDry: false);
            if (instId <= 0)
                return;

            _eventInstMap[ev.Id] = instId;
            string shortOrLong = (Math.Max(1, ev.R1 - ev.R0) * _request.SecPerRow) < 0.45 ? "short" : "long";

            _instMap[(pIdx, disambigKey, null, null, shortOrLong)] = instId;
            if (_writtenGlobalInstMapKeys.Add((disambigKey, shortOrLong)))
                _instMap[(null, disambigKey, null, null, shortOrLong)] = instId;

            if (!isSharedProg || isLeadForSharedProg)
            {
                _instMap[(pIdx, baseKey, null, null, shortOrLong)] = instId;
                if (_writtenGlobalInstMapKeys.Add((baseKey, shortOrLong)))
                    _instMap[(null, baseKey, null, null, shortOrLong)] = instId;
            }

            if (dec.ChipVolMismatchLoss.GetValueOrDefault(primaryChip, 0.0) > 1e-4)
                FlagCompromise(instId, CompromiseFlags.ChipVolMismatch);

            if (_analysisByTrack.TryGetValue(ev.Trk, out var trkAn))
            {
                if (trkAn.NeedsSeamPolish) FlagCompromise(instId, CompromiseFlags.SeamPolish);
                if (trkAn.NeedsLongGateCheck) FlagCompromise(instId, CompromiseFlags.LongGateOverrun);
            }

            if (!dec.ChipFilters.TryGetValue(primaryChip, out var chipFilter))
                return;

            if (chipFilter.Policy == ChipFilterPolicy.SharedCompromise)
            {
                if (instId >= 1 && instId <= _instruments.Count && _instruments[instId - 1].IsPerNoteFilter)
                {
                    var sharedIns = _instruments[instId - 1];
                    sharedIns.IsPerNoteFilter = false;
                    sharedIns.FtPtr = 0;
                }
                FlagCompromise(instId, CompromiseFlags.FilterCompromise);
                _compromiseFilterByInst[instId] = (primaryChip, chipFilter.FilterSpec);
            }
            else if (chipFilter.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                && chipFilter.DryTwinTrackIndices.Contains(ev.Trk))
            {
                if (!_phraseDryTwinTracksByChip.TryGetValue((primaryChip, pIdx), out var dryTrkSet))
                {
                    dryTrkSet = [];
                    _phraseDryTwinTracksByChip[(primaryChip, pIdx)] = dryTrkSet;
                }
                dryTrkSet.Add(ev.Trk);

                int dryId = ResolveOrExportTrackTierInstrument(ev.Trk, SidFontTierKinds.Dry1v, cellKey, [primaryChip], dec, forceDry: true);
                if (dryId > 0 && dryId != instId)
                {
                    double trueDep = ResolveTrueDryDepCost(ev.Trk, cellKey, tierKind, fallbackCost: 0.08);
                    _dryTwinMap[instId] = new Stage3Fx.DryTwinFallback(dryId, trueDep);
                    FlagCompromise(dryId, CompromiseFlags.DryTwin);
                }
            }
            else if (instId >= 1 && instId <= _instruments.Count && _instruments[instId - 1].IsPerNoteFilter && !_dryTwinMap.ContainsKey(instId))
            {
                int dryId = ResolveOrExportTrackTierInstrument(ev.Trk, SidFontTierKinds.Dry1v, cellKey, [primaryChip], dec, forceDry: true);
                if (dryId > 0 && dryId != instId)
                {
                    double trueDep = ResolveTrueDryDepCost(ev.Trk, cellKey, tierKind, fallbackCost: 0.08);
                    _dryTwinMap[instId] = new Stage3Fx.DryTwinFallback(dryId, trueDep);
                }
            }
        }

        private void MaterializeTrailingEvents()
        {
            if (_phrases.Count == 0 || _trellis.PhraseDecisions.Count == 0)
                return;

            int lastPIdx = Math.Min(_phrases.Count, _trellis.PhraseDecisions.Count) - 1;
            var lastDec = _trellis.PhraseDecisions[lastPIdx];
            foreach (var ev in _request.ActiveCleanEvents)
            {
                if (!_eventInstMap.ContainsKey(ev.Id))
                    MaterializePhraseEvent(ev, lastPIdx, lastDec, isLeadForSharedProg: false);
            }
        }

        private void EmitSectionFilterBypasses()
        {
            // Emit explicit 0x90 0x00 FTBL bypass for any chip that uses filters in some phrases and bypasses in others.
            for (int c = 0; c < _numSids; c++)
            {
                if (_sectionFtPtrsByChip[c].Count == 0)
                    continue;
                int bypassPtr = _emitter.AppendFilterBypass(_tables);
                if (bypassPtr <= 0)
                    continue;
                for (int pIdx = 0; pIdx < _phrases.Count; pIdx++)
                {
                    if (_sectionFtPtrsByChip[c].ContainsKey(pIdx))
                        continue;

                    // Emit bypass only for Bypass (or unmapped) phrases; ExclusiveOwner / ExclusiveOwnerPlusDryTwins
                    // phrases manage their own per-owner $D417 filter via origInstFp in Stage3Fx.
                    bool shouldBypass = pIdx >= _trellis.PhraseDecisions.Count
                        || !_trellis.PhraseDecisions[pIdx].ChipFilters.TryGetValue(c, out var cf)
                        || cf.Policy == ChipFilterPolicy.Bypass;
                    if (!shouldBypass)
                        continue;
                    _sectionFtPtrsByChip[c][pIdx] = bypassPtr;
                    if (c == 0)
                        _sectionFtPtrs[pIdx] = bypassPtr;
                }
            }
        }
    }
}
