using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

public sealed record SidFontPostOptimizeOutput(
    Dictionary<(int SecId, string ProgKey), int>? ChipAffinityMap,
    Dictionary<int, int>? SectionFtPtrs,
    Dictionary<int, Dictionary<int, int>>? SectionFtPtrsByChip,
    Dictionary<(int ChipIdx, int Row), byte>? ChipMasterVolTimeline = null,
    HashSet<int>? ResidualAttenInstIds = null
);

/// <summary>
/// Post-resolution optimizer for <see cref="SidFontAutotuneHook"/>:
/// <list type="bullet">
///   <item><description>Computes coherent per-section / per-chip filter alignment (<c>SectionFtPtrsByChip</c>) with explicit <c>0x90 0x00</c> FTBL bypass when needed.</description></item>
///   <item><description>Re-profiles resolved instruments' LUFS curves using song-matched <c>(Pitch, GateSec)</c> note samples when native DSP is available.</description></item>
/// </list>
/// </summary>
public static class SidFontPostOptimizer
{
    public static SidFontPostOptimizeOutput Optimize(
        AutotuneRequest request,
        IReadOnlyList<(int R0, int R1)> sections,
        IReadOnlyDictionary<int, int> eventInstMap,
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        string[] chipModels,
        bool filterAllowed,
        bool canMeasureNativeLufs,
        Dictionary<string, LoudnessProfileEntry> lufsProfiles,
        Dictionary<(int SecId, string ProgKey), int>? existingChipAffinity = null,
        Dictionary<int, int>? existingSectionFtPtrs = null,
        Dictionary<int, Dictionary<int, int>>? existingSectionFtPtrsByChip = null,
        IReadOnlyDictionary<int, int>? percInstMap = null,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback>? dryTwinMap = null,
        string? sf2Path = null)
    {
        string[] effectiveChipModels = chipModels is { Length: > 0 }
            ? chipModels
            : [string.IsNullOrWhiteSpace(request.SidModel) ? "8580" : request.SidModel];
        int numSids = Math.Clamp(effectiveChipModels.Length, 1, 3);

        int ResolveSectionId(int row)
        {
            for (int si = 0; si < sections.Count; si++)
            {
                if (row >= sections[si].R0 && row < sections[si].R1)
                    return si;
            }
            return Math.Max(0, sections.Count - 1);
        }

        // 1. Chip affinity partitioning (for Multi-SID) if not already provided or incomplete
        Dictionary<(int SecId, string ProgKey), int>? chipAffinity = existingChipAffinity is not null
            ? new Dictionary<(int SecId, string ProgKey), int>(existingChipAffinity)
            : null;
        bool needChipPartition = numSids >= 2 && request.ActiveCleanEvents.Count > 0 && chipAffinity is null;
        if (!needChipPartition && numSids >= 2 && chipAffinity is not null && request.ActiveCleanEvents.Count > 0)
        {
            foreach (var ev in request.ActiveCleanEvents)
            {
                if (!chipAffinity.ContainsKey((ResolveSectionId(ev.R0), BuildProgKey(ev))))
                {
                    needChipPartition = true;
                    break;
                }
            }
        }
        if (needChipPartition)
        {
            var tasksBySec = new Dictionary<int, List<ChipPartitionTask>>();
            foreach (var secGrp in request.ActiveCleanEvents.GroupBy(e => ResolveSectionId(e.R0)))
            {
                var list = new List<ChipPartitionTask>();
                foreach (var pkGrp in secGrp.GroupBy(e => (
                    ProgKey: BuildProgKey(e),
                    RoleCh: ResolveRoleCh(e))))
                {
                    var evs = pkGrp.ToList();
                    double totalRows = evs.Sum(e => Math.Max(1, e.R1 - e.R0));
                    var orderedPitches = evs.Select(e => e.Pitch).OrderBy(p => p).ToList();
                    int medPitch = orderedPitches[orderedPitches.Count / 2];
                    double centHz = 440.0 * Math.Pow(2.0, (medPitch - 69.0) / 12.0);
                    int? domProg = evs[0].Prog;
                    var modeWeights = new Dictionary<byte, double>();
                    var cutWeights = new Dictionary<byte, double>();
                    double filtRows = 0.0;
                    foreach (var ev in evs)
                    {
                        if (!eventInstMap.TryGetValue(ev.Id, out int iid) || iid < 1 || iid > instruments.Count)
                            continue;
                        var ins = instruments[iid - 1];
                        if (!ins.IsPerNoteFilter || !FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, ins.FtPtr))
                            continue;
                        byte fm = (byte)(tables.FtL[ins.FtPtr - 1] & 0x70);
                        if (fm == 0)
                            continue;
                        double ew = Math.Max(1, ev.R1 - ev.R0);
                        filtRows += ew;
                        modeWeights[fm] = modeWeights.GetValueOrDefault(fm) + ew;
                        if (ins.FtPtr < tables.FtL.Count)
                        {
                            int maxStep = Math.Min(tables.FtL.Count, ins.FtPtr + 8);
                            for (int step = ins.FtPtr; step < maxStep; step++)
                            {
                                byte fl = tables.FtL[step];
                                if (fl == Gt2Constants.TableEndJump)
                                    break;
                                if (fl == 0x00 && tables.FtR[step] > 0)
                                {
                                    cutWeights[tables.FtR[step]] = cutWeights.GetValueOrDefault(tables.FtR[step]) + ew;
                                    break;
                                }
                            }
                        }
                    }
                    byte primaryFilterMode = 0;
                    byte primaryFilterCutoff = 0;
                    if (modeWeights.Count > 0 && filtRows >= (totalRows - filtRows))
                    {
                        primaryFilterMode = modeWeights.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                        if (cutWeights.Count > 0)
                            primaryFilterCutoff = cutWeights.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;
                    }
                    list.Add(new ChipPartitionTask
                    {
                        SecId = secGrp.Key,
                        ProgKey = pkGrp.Key.ProgKey,
                        DominantProg = domProg,
                        RoleCh = pkGrp.Key.RoleCh,
                        TotalActiveRows = totalRows,
                        CentroidHz = centHz,
                        MeanPan = evs.Average(e => (double)e.Pan),
                        HasExplicitPan = evs.Any(e => e.HasExplicitPan),
                        PrimaryFilterMode = primaryFilterMode,
                        PrimaryFilterCutoff = primaryFilterCutoff,
                    });
                }
                tasksBySec[secGrp.Key] = list;
            }
            var part = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids, request.StereoStage);
            chipAffinity = part.ChipAffinity;
        }

        // 2. Coherent per-section / per-chip filter alignment
        var sectionFtPtrsByChip = new Dictionary<int, Dictionary<int, int>>();
        Dictionary<int, int>? sectionFtPtrs = existingSectionFtPtrs is not null
            ? new Dictionary<int, int>(existingSectionFtPtrs)
            : null;

        void AlignSectionFiltersByChip(Dictionary<(int SecId, string ProgKey), int>? activeAffinity, bool ignoreExistingFilters = false)
        {
            sectionFtPtrsByChip.Clear();
            for (int ci = 0; ci < numSids; ci++)
            {
                sectionFtPtrsByChip[ci] = !ignoreExistingFilters
                    && existingSectionFtPtrsByChip is not null
                    && existingSectionFtPtrsByChip.TryGetValue(ci, out var existingMap)
                    ? new Dictionary<int, int>(existingMap)
                    : [];
            }

            if (filterAllowed && sections.Count > 0 && request.ActiveCleanEvents.Count > 0)
            {
                var maskedFpCache = new Dictionary<(int BaseFp, byte Mask), int>();
                for (int ci = 0; ci < numSids; ci++)
                {
                    var chipFt = sectionFtPtrsByChip[ci];
                    var activeChipSecs = new List<int>();
                    var secFilteredPtrs = new Dictionary<int, HashSet<int>>();

                    for (int secId = 0; secId < sections.Count; secId++)
                    {
                        var (r0, r1) = sections[secId];
                        var secEvs = request.ActiveCleanEvents
                            .Where(e => e.R0 >= r0 && e.R0 < r1)
                            .Where(e => numSids <= 1 || activeAffinity is null || activeAffinity.GetValueOrDefault((secId, BuildProgKey(e)), 0) == ci)
                            .ToList();

                        if (secEvs.Count == 0)
                            continue;

                        activeChipSecs.Add(secId);

                        if (chipFt.ContainsKey(secId))
                            continue;

                        var ftWeights = new Dictionary<int, double>();
                        double dryWeight = 0.0;
                        double filtWeight = 0.0;

                        foreach (var ev in secEvs)
                        {
                            if (!eventInstMap.TryGetValue(ev.Id, out int instId) || instId < 1 || instId > instruments.Count)
                                continue;
                            double w = Math.Max(1, ev.R1 - ev.R0);
                            var inst = instruments[instId - 1];
                            int ftPtr = inst.FtPtr;
                            if (inst.IsPerNoteFilter && FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, ftPtr))
                            {
                                filtWeight += w;
                                ftWeights[ftPtr] = ftWeights.GetValueOrDefault(ftPtr) + w;
                                if (!secFilteredPtrs.TryGetValue(secId, out var ptrSet))
                                {
                                    ptrSet = [];
                                    secFilteredPtrs[secId] = ptrSet;
                                }
                                ptrSet.Add(ftPtr);
                            }
                            else
                            {
                                dryWeight += w;
                            }
                        }

                        if (ftWeights.Count > 0 && filtWeight >= dryWeight)
                        {
                            int bestFt = ftWeights.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;

                            if (bestFt >= 1 && bestFt <= tables.FtR.Count && (tables.FtR[bestFt - 1] & 0x07) == 0x07)
                            {
                                int sR0 = sections[secId].R0;
                                int sR1 = sections[secId].R1;
                                int dryPercHits = 0;
                                int filtPercHits = 0;
                                bool percExpectedOnChip = numSids == 1 || ci == numSids - 1;
                                if (percExpectedOnChip && request.PercEvents.Count > 0)
                                {
                                    foreach (var pe in request.PercEvents)
                                    {
                                        if (pe.R0 < sR0 || pe.R0 >= sR1)
                                            continue;
                                        int pInstId = (pe.RawDrumNote is { } dn && percInstMap is not null &&
                                            percInstMap.TryGetValue(SidFontEntry.PackPercKey(dn, pe.DrumKit), out int mappedP))
                                            ? mappedP : 0;
                                        bool pIsFilt = pInstId >= 1 && pInstId <= instruments.Count
                                            && (instruments[pInstId - 1].IsPerNoteFilter || instruments[pInstId - 1].FtPtr > 0);
                                        if (pIsFilt) filtPercHits++;
                                        else dryPercHits++;
                                    }
                                }
                                bool hasDryPercVoice = dryPercHits >= 2 && dryPercHits >= filtPercHits;
                                bool hasDryMelVoice = dryWeight > 0.0 && (dryWeight >= 0.15 * (filtWeight + dryWeight));
                                if (hasDryPercVoice || hasDryMelVoice)
                                {
                                    bestFt = FilterMaskAndCoherencePrimitives.CloneMaskedFilterProgram(
                                        tables, bestFt, 0x03, maskedFpCache, Gt2Constants.MaxTableRows);
                                }
                            }

                            chipFt[secId] = bestFt;
                        }
                    }

                    for (int idx = 1; idx < activeChipSecs.Count - 1; idx++)
                    {
                        int sPrev = activeChipSecs[idx - 1];
                        int sMid = activeChipSecs[idx];
                        int sNext = activeChipSecs[idx + 1];
                        if (sections[sMid].R1 - sections[sMid].R0 > 64)
                            continue;

                        int fp = chipFt.GetValueOrDefault(sPrev, 0);
                        int fm = chipFt.GetValueOrDefault(sMid, 0);
                        int fn = chipFt.GetValueOrDefault(sNext, 0);
                        if (FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, fp) && fp == fn && fm != fp)
                        {
                            bool canBridge = fm > 0
                                ? FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, fm)
                                  && FilterMaskAndCoherencePrimitives.AreFilterPtrsCompatible(tables, fp, fm)
                                : secFilteredPtrs.TryGetValue(sMid, out var midPtrs)
                                  && midPtrs.Any(p => FilterMaskAndCoherencePrimitives.AreFilterPtrsCompatible(tables, fp, p));
                            if (canBridge)
                                chipFt[sMid] = fp;
                        }
                    }

                    bool anyFilteredOnChip = chipFt.Values.Any(ptr => FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, ptr));
                    if (anyFilteredOnChip)
                    {
                        int bypassPtr = emitter.AppendFilterBypass(tables);
                        foreach (int secId in activeChipSecs)
                        {
                            if (!chipFt.TryGetValue(secId, out int ptr) || ptr <= 0)
                                chipFt[secId] = bypassPtr;
                        }
                    }
                }
            }

            sectionFtPtrs = !ignoreExistingFilters && existingSectionFtPtrs is not null
                ? new Dictionary<int, int>(existingSectionFtPtrs)
                : null;
            if (sectionFtPtrsByChip.TryGetValue(0, out var chip0Ft) && chip0Ft.Count > 0)
            {
                sectionFtPtrs ??= [];
                foreach (var kv in chip0Ft)
                    sectionFtPtrs[kv.Key] = kv.Value;
            }
        }

        AlignSectionFiltersByChip(chipAffinity);

        // 2.5 Unnormalized SF2-to-SID track loudness calibration (AD/SR hardware shaping for quiet tracks
        // including slow-decay pads like AD=9E and BaseS==0 plucks — never smearing pluck Attack, plus
        // solo-chip 8580 $D418 fallback when ADSR hits BaseS<=1 / BaseD<=3 floor).
        Dictionary<(int ChipIdx, int Row), byte>? residualMvTimeline = null;
        HashSet<int>? residualAttenInstIds = null;
        if (canMeasureNativeLufs && eventInstMap.Count > 0 && request.ActiveCleanEvents.Count > 0
            && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            residualMvTimeline = request.NoMasterVol ? null : new Dictionary<(int ChipIdx, int Row), byte>();
            residualAttenInstIds = request.NoMasterVol ? null : new HashSet<int>();
            bool repartitionedQuietBuses = CalibrateTrackLoudnessAgainstSf2(
                sf2Path,
                request.ActiveCleanEvents,
                request.PercEvents,
                request.SecPerRow,
                request.Multispeed,
                effectiveChipModels,
                eventInstMap,
                instruments,
                tables,
                dryTwinMap,
                chipAffinity,
                ResolveSectionId,
                BuildProgKey,
                allowMasterVol: !request.NoMasterVol,
                residualMasterVolOut: residualMvTimeline,
                barRows: request.BarRows,
                residualAttenInstIdsOut: residualAttenInstIds);
            if (repartitionedQuietBuses)
                AlignSectionFiltersByChip(chipAffinity, ignoreExistingFilters: true);
        }

        // 3. Song-calibrated LUFS profiling on actually played notes
        if (canMeasureNativeLufs && eventInstMap.Count > 0 && request.ActiveCleanEvents.Count > 0)
        {
            var notesByInst = new Dictionary<int, List<(int Pitch, float GateSec)>>();
            var chipByInst = new Dictionary<int, int>();

            foreach (var ev in request.ActiveCleanEvents)
            {
                if (!eventInstMap.TryGetValue(ev.Id, out int instId) || instId < 1 || instId > instruments.Count)
                    continue;
                if (!notesByInst.TryGetValue(instId, out var list))
                {
                    list = [];
                    notesByInst[instId] = list;
                }
                float gateSec = (float)Math.Clamp(Math.Max(1, ev.R1 - ev.R0) * request.SecPerRow, 0.05, 3.0);
                list.Add((ev.Pitch, gateSec));

                if (!chipByInst.ContainsKey(instId))
                {
                    int secId = ResolveSectionId(ev.R0);
                    string pk = BuildProgKey(ev);
                    chipByInst[instId] = (numSids >= 2 && chipAffinity is not null)
                        ? chipAffinity.GetValueOrDefault((secId, pk), 0)
                        : 0;
                }
            }

            foreach (var (instId, rawNotes) in notesByInst)
            {
                var byUniquePitch = rawNotes
                    .GroupBy(n => n.Pitch)
                    .OrderBy(g => g.Key)
                    .Select(g =>
                    {
                        var gates = g.OrderBy(x => x.GateSec).ToList();
                        return gates[gates.Count / 2];
                    })
                    .ToList();
                List<(int Pitch, float GateSec)> sampled;
                if (byUniquePitch.Count <= 8)
                {
                    sampled = byUniquePitch;
                }
                else
                {
                    sampled = new List<(int Pitch, float GateSec)>(8);
                    for (int k = 0; k < 8; k++)
                    {
                        int idx = (int)Math.Round(k * (byUniquePitch.Count - 1) / 7.0);
                        sampled.Add(byUniquePitch[idx]);
                    }
                }
                if (sampled.Count == 0)
                    continue;

                var instDef = instruments[instId - 1];
                int cIdx = Math.Clamp(chipByInst.GetValueOrDefault(instId, 0), 0, effectiveChipModels.Length - 1);
                bool is6581 = DualSid.Is6581(effectiveChipModels[cIdx]);

                try
                {
                    var (genome, filter, _, _) = GenomeTables.ReadGenomeDetailed(instDef, tables, request.Multispeed);
                    if (instDef.PrimaryLayerVol is >= 1 and < 15)
                    {
                        int baseS = (genome.Sr >> 4) & 0x0F;
                        int baseR = genome.Sr & 0x0F;
                        if (baseS > 0)
                        {
                            int scS = Math.Max(1, Math.Min(baseS, (int)(baseS * (instDef.PrimaryLayerVol / 15.0) + 0.5)));
                            genome.Sr = (byte)((scS << 4) | baseR);
                        }
                    }
                    var prof = LoudnessProfiler.MeasureGenomeProfile(in genome, in filter, is6581, sampled, request.Multispeed);
                    instDef.LufsProfile = prof;
                    lufsProfiles[instId.ToString()] = prof;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
                {
                    System.Diagnostics.Trace.TraceWarning($"[SidFontPostOptimizer] LUFS re-profile skipped for inst {instId}: {ex.Message}");
                }
            }
        }

        bool hasAnyFt = sectionFtPtrsByChip.Values.Any(d => d.Count > 0);
        return new SidFontPostOptimizeOutput(
            ChipAffinityMap: chipAffinity is { Count: > 0 } ? chipAffinity : null,
            SectionFtPtrs: sectionFtPtrs is { Count: > 0 } ? sectionFtPtrs : null,
            SectionFtPtrsByChip: hasAnyFt ? sectionFtPtrsByChip : null,
            ChipMasterVolTimeline: residualMvTimeline is { Count: > 0 } ? residualMvTimeline : null,
            ResidualAttenInstIds: residualAttenInstIds is { Count: > 0 } ? residualAttenInstIds : null);
    }

    /// <summary>
    /// Calibrates exported melodic SID instruments against true UNNORMALIZED SoundFont track loudness
    /// (preserving intrinsic SF2 preset gain + MIDI Velocity, CC7, and CC11).
    /// Applies hardware-accurate attenuation when a track's SID output exceeds its SF2 balance by &gt; 2.5 dB:
    /// scales 4-bit Sustain (<c>S</c>), shortens slow Decay (<c>D &gt;= 6</c>) so pads actually leave the
    /// <c>0xFF</c> Attack peak, and shortens <c>D</c> on <c>BaseS == 0</c> plucks without smearing Attack.
    /// </summary>
    /// <summary>
    /// Computes a continuous, physically grounded MOS Decay floor (<c>D</c> nibble) for Pass 2
    /// loudness attenuation so low-sustain plucks retain audible note body proportional to
    /// <c>(1 - targetS / 15)</c> and note gate without arbitrary jumps between Sustain levels.
    /// </summary>
    internal static int ComputePass2MinTargetDecay(int baseD, int baseS, double gateSec)
    {
        double pluckWeight = 1.0 - Math.Clamp(baseS / 15.0, 0.0, 1.0);
        // Floor gate reference at the 0.18s short-bucket anchor and scale continuously with
        // the instrument's note gate up to 0.60s so long/sustained patches (D >= 11) can still
        // shorten slow decays while decaying long notes are never crushed to 0.18s stubs.
        double maxFloorSec = Math.Clamp(Math.Max(gateSec, 0.18), 0.18, 0.60);
        double minDecaySec = 0.072 + pluckWeight * (maxFloorSec - 0.072);
        var decayTable = SidFontBuilderService.MosDecaySec;
        int minD = 3;
        while (minD < 15 && decayTable[minD] < minDecaySec - 1e-6)
            minD++;
        return Math.Min(baseD, minD);
    }

    private sealed record TrackLoudnessProbeContext(int Pitch, float Gate, float Dyn, bool Is6581);

    private sealed record TrackLoudnessMeasurements(
        Dictionary<int, double> TrackSf2Lufs,
        Dictionary<int, double> TrackSf2DropDb,
        Dictionary<int, double> TrackSidLufs,
        Dictionary<int, double> TrackMasterVolDb,
        Dictionary<int, TrackLoudnessProbeContext> TrackProbeCtx,
        Dictionary<int, int> TrackChipByIdx,
        Dictionary<int, HashSet<int>> InstOwnerTracks,
        Dictionary<int, float> InstMedianGateById);

    private sealed record InstExcessConstraints(
        Dictionary<int, double> MinExcessByInstId,
        Dictionary<int, TrackLoudnessProbeContext> ProbeCtxByInstId,
        Dictionary<int, float> PropagatedGateByInstId,
        Dictionary<int, double> InstSf2DropDb);

    internal static bool CalibrateTrackLoudnessAgainstSf2(
        string sf2Path,
        IReadOnlyList<QuantizedEvent> melodicEvents,
        IReadOnlyList<QuantizedEvent>? percEvents,
        double secPerRow,
        int multispeed,
        string[] chipModels,
        IReadOnlyDictionary<int, int> eventInstMap,
        List<InstrumentDef> instruments,
        SongTables tables,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback>? dryTwinMap = null,
        Dictionary<(int SecId, string ProgKey), int>? chipAffinity = null,
        Func<int, int>? resolveSectionId = null,
        Func<QuantizedEvent, string>? buildProgKey = null,
        IReadOnlyDictionary<int, int>? instToChip = null,
        IReadOnlyDictionary<(int ChipIdx, int Row), byte>? chipMasterVolTimeline = null,
        bool allowMasterVol = true,
        Dictionary<(int ChipIdx, int Row), byte>? residualMasterVolOut = null,
        int barRows = 16,
        HashSet<int>? residualAttenInstIdsOut = null)
    {
        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path) || melodicEvents.Count == 0)
            return false;

        const uint ProbeSr = 22050;
        var masterVolByChip = BuildMasterVolTimelineByChip(chipMasterVolTimeline);
        byte ResolveMasterVolAtRow(int chipIdx, int row) => ResolveMasterVolFromIndex(masterVolByChip, chipIdx, row);

        var meas = MeasureTracksAgainstSf2(
            sf2Path, melodicEvents, secPerRow, multispeed, chipModels, eventInstMap, instruments, tables,
            chipAffinity, resolveSectionId, buildProgKey, instToChip, masterVolByChip is not null, ResolveMasterVolAtRow, ProbeSr);
        if (meas.TrackSf2Lufs.Count == 0 || (meas.TrackSf2Lufs.Count < 2 && (percEvents is null || percEvents.Count == 0)))
            return false;

        double maxSf2 = ComputeMaxForegroundSf2Lufs(sf2Path, meas.TrackSf2Lufs, percEvents, ProbeSr);
        if (!TryComputeTrackExcessDb(meas.TrackSf2Lufs, meas.TrackSidLufs, maxSf2, out double anchorOffset, out var trackExcessDb))
            return false;

        // Pass 1 (order-independent): aggregate minimum required attenuation across all owners/twins/sub-layers.
        var constraints = AggregateInstrumentExcessConstraints(
            meas: meas,
            trackExcessDb: trackExcessDb,
            anchorOffset: anchorOffset,
            multispeed: multispeed,
            instruments: instruments,
            tables: tables,
            dryTwinMap: dryTwinMap,
            probeSr: ProbeSr);

        // Pass 2: apply closed-loop hardware-accurate attenuation once per instrument in deterministic ID order.
        var achievedDropByInstId = ApplyClosedLoopAdsrAttenuation(
            constraints, meas.InstMedianGateById, instruments, tables, multispeed, ProbeSr);

        // Pass 2b: continuity-match DryTwinFallback loudness/sustain to its filtered sibling so
        // Stage3Fx shared-filter swaps never jump louder or hold 2-3x higher sustain mid-melody.
        if (dryTwinMap is { Count: > 0 })
        {
            static bool TryFindOwnerProbeCtx(
                int instId,
                TrackLoudnessMeasurements m,
                out TrackLoudnessProbeContext? found)
            {
                if (m.InstOwnerTracks.TryGetValue(instId, out var owners))
                {
                    foreach (int trk in owners.OrderBy(t => t))
                    {
                        if (m.TrackProbeCtx.TryGetValue(trk, out var ctx))
                        {
                            found = ctx;
                            return true;
                        }
                    }
                }
                found = null;
                return false;
            }

            var dryMatchConstraints = new InstExcessConstraints([], [], [], []);
            foreach (var (filtId, dryFb) in dryTwinMap.OrderBy(kv => kv.Key))
            {
                if (filtId < 1 || filtId > instruments.Count || dryFb.DryInstId < 1 || dryFb.DryInstId > instruments.Count)
                    continue;
                // Protect dry twins that are directly owned as standalone foreground instruments.
                if (meas.InstOwnerTracks.TryGetValue(dryFb.DryInstId, out var dryOwners) && dryOwners.Count > 0)
                    continue;
                if (!constraints.ProbeCtxByInstId.TryGetValue(filtId, out var pCtx)
                    && !constraints.ProbeCtxByInstId.TryGetValue(dryFb.DryInstId, out pCtx)
                    && !TryFindOwnerProbeCtx(filtId, meas, out pCtx)
                    && !TryFindOwnerProbeCtx(dryFb.DryInstId, meas, out pCtx))
                {
                    continue;
                }
                if (pCtx is null)
                    continue;
                try
                {
                    var filtDef = instruments[filtId - 1];
                    var dryDef = instruments[dryFb.DryInstId - 1];
                    if (dryDef.IsAutotunedPerc || dryDef.IsRingmodModulator)
                        continue;
                    var (fGen, fFilt, _, _) = GenomeTables.ReadGenomeDetailed(filtDef, tables, multispeed);
                    ScalePrimaryLayerSustain(ref fGen, filtDef.PrimaryLayerVol);
                    var (dGen, dFilt, _, _) = GenomeTables.ReadGenomeDetailed(dryDef, tables, multispeed);
                    ScalePrimaryLayerSustain(ref dGen, dryDef.PrimaryLayerVol);
                    double fDb = LoudnessProfiler.MeasureGenomeEffectiveLufs(
                        in fGen, in fFilt, pCtx.Pitch, pCtx.Gate, pCtx.Is6581, multispeed, ProbeSr, velocityDyn: pCtx.Dyn);
                    double dDb = LoudnessProfiler.MeasureGenomeEffectiveLufs(
                        in dGen, in dFilt, pCtx.Pitch, pCtx.Gate, pCtx.Is6581, multispeed, ProbeSr, velocityDyn: pCtx.Dyn);
                    double diffDb = dDb - fDb;
                    if (double.IsFinite(fDb) && double.IsFinite(dDb))
                    {
                        double clampedDiff = Math.Max(0.0, diffDb);
                        bool shouldUpdate = !dryMatchConstraints.MinExcessByInstId.TryGetValue(dryFb.DryInstId, out double existingDiff)
                            || clampedDiff < existingDiff - 1e-9;
                        if (shouldUpdate)
                        {
                            dryMatchConstraints.MinExcessByInstId[dryFb.DryInstId] = clampedDiff;
                            dryMatchConstraints.ProbeCtxByInstId[dryFb.DryInstId] = pCtx;
                            if (constraints.PropagatedGateByInstId.TryGetValue(filtId, out float pg))
                                dryMatchConstraints.PropagatedGateByInstId[dryFb.DryInstId] = pg;
                            else
                                dryMatchConstraints.PropagatedGateByInstId.Remove(dryFb.DryInstId);
                            if (constraints.InstSf2DropDb.TryGetValue(filtId, out double sd))
                                dryMatchConstraints.InstSf2DropDb[dryFb.DryInstId] = sd;
                            else
                                dryMatchConstraints.InstSf2DropDb.Remove(dryFb.DryInstId);
                        }
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
                {
                    System.Diagnostics.Trace.TraceWarning($"[SidFontPostOptimizer] Dry-twin continuity match skipped for {filtId}->{dryFb.DryInstId}: {ex.Message}");
                }
            }
            if (dryMatchConstraints.MinExcessByInstId.Count > 0)
            {
                var dryDrops = ApplyClosedLoopAdsrAttenuation(
                    dryMatchConstraints, meas.InstMedianGateById, instruments, tables, multispeed, ProbeSr, minAttenDb: 1.5);
                foreach (var (dryId, dropDb) in dryDrops)
                {
                    achievedDropByInstId[dryId] = achievedDropByInstId.TryGetValue(dryId, out double prevDrop)
                        ? prevDrop + dropDb
                        : dropDb;
                }
            }
        }

        // Pass 3: Quiet-chip 8580 $D418 fallback when ADSR calibration hit the BaseS<=1 / BaseD<=3 floor
        // and EVERY active track on a chip span (no louder track or drum present) still has > 2.5 dB excess.
        bool repartitioned = false;
        if (allowMasterVol && residualMasterVolOut is not null)
        {
            if (chipModels.Length >= 2 && instToChip is null && chipAffinity is not null && resolveSectionId is not null && buildProgKey is not null)
            {
                repartitioned = TryPartitionQuietBusesOnto8580Chips(
                    melodicEvents,
                    percEvents,
                    chipModels,
                    eventInstMap,
                    constraints.MinExcessByInstId,
                    achievedDropByInstId,
                    chipAffinity,
                    resolveSectionId,
                    buildProgKey);
            }

            ApplyQuietChipResidualMasterVol(
                melodicEvents,
                percEvents,
                chipModels,
                eventInstMap,
                instToChip,
                chipAffinity,
                resolveSectionId,
                buildProgKey,
                meas.TrackChipByIdx,
                constraints.MinExcessByInstId,
                achievedDropByInstId,
                ResolveMasterVolAtRow,
                Math.Max(4, barRows),
                residualMasterVolOut,
                residualAttenInstIdsOut);
        }
        return repartitioned;
    }

    private static Dictionary<int, List<(int Row, byte Vol)>>? BuildMasterVolTimelineByChip(
        IReadOnlyDictionary<(int ChipIdx, int Row), byte>? chipMasterVolTimeline)
    {
        if (chipMasterVolTimeline is not { Count: > 0 })
            return null;

        var masterVolByChip = new Dictionary<int, List<(int Row, byte Vol)>>();
        foreach (var ((cIdx, rRow), vol) in chipMasterVolTimeline)
        {
            if (!masterVolByChip.TryGetValue(cIdx, out var list))
            {
                list = [];
                masterVolByChip[cIdx] = list;
            }
            list.Add((rRow, vol));
        }
        foreach (var list in masterVolByChip.Values)
            list.Sort((a, b) => a.Row.CompareTo(b.Row));
        return masterVolByChip;
    }

    private static byte ResolveMasterVolFromIndex(
        Dictionary<int, List<(int Row, byte Vol)>>? masterVolByChip,
        int chipIdx,
        int row)
    {
        if (masterVolByChip is null || !masterVolByChip.TryGetValue(chipIdx, out var list) || list.Count == 0)
            return 15;
        byte cur = 15;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Row <= row)
                cur = list[i].Vol;
            else
                break;
        }
        return Math.Clamp(cur, (byte)1, (byte)15);
    }

    private static double MeasureSf2PeakToBodyDropDb(float[] rawSf2, uint probeSr, float medGate)
    {
        // Peak-to-body envelope drop (dB) matching EstimateSidDecayDropDb: take the loudest 15 ms
        // sub-window inside [0..0.06s] so fast attack+decay transients are never blurred with sustain.
        double sf2EarlyPeakDb = double.NegativeInfinity;
        double earlyLimit = Math.Min(0.06, medGate);
        if (earlyLimit > 0.015)
        {
            for (double ws = 0.0; ws < earlyLimit - 0.005; ws += 0.015)
            {
                double we = Math.Min(earlyLimit, ws + 0.015);
                double winDb = LoudnessProfiler.MeasureNoteEffectiveLufs(rawSf2, probeSr, ws, we);
                if (double.IsFinite(winDb) && winDb > sf2EarlyPeakDb)
                    sf2EarlyPeakDb = winDb;
            }
        }
        if (!double.IsFinite(sf2EarlyPeakDb))
            sf2EarlyPeakDb = LoudnessProfiler.MeasureNoteEffectiveLufs(rawSf2, probeSr, 0.0, earlyLimit);
        double sf2BodyDb = medGate > 0.08
            ? LoudnessProfiler.MeasureNoteEffectiveLufs(rawSf2, probeSr, 0.06, medGate)
            : sf2EarlyPeakDb;
        return (double.IsFinite(sf2EarlyPeakDb) && double.IsFinite(sf2BodyDb))
            ? Math.Max(0.0, sf2EarlyPeakDb - sf2BodyDb)
            : 0.0;
    }

    private static void ScalePrimaryLayerSustain(ref NativeSidGenome genome, int primaryLayerVol)
    {
        if (primaryLayerVol is >= 1 and < 15)
        {
            int bS = (genome.Sr >> 4) & 0x0F;
            int bR = genome.Sr & 0x0F;
            if (bS > 0)
            {
                int scS = Math.Max(1, Math.Min(bS, (int)(bS * (primaryLayerVol / 15.0) + 0.5)));
                genome.Sr = (byte)((scS << 4) | bR);
            }
        }
    }

    private static TrackLoudnessMeasurements MeasureTracksAgainstSf2(
        string sf2Path,
        IReadOnlyList<QuantizedEvent> melodicEvents,
        double secPerRow,
        int multispeed,
        string[] chipModels,
        IReadOnlyDictionary<int, int> eventInstMap,
        List<InstrumentDef> instruments,
        SongTables tables,
        Dictionary<(int SecId, string ProgKey), int>? chipAffinity,
        Func<int, int>? resolveSectionId,
        Func<QuantizedEvent, string>? buildProgKey,
        IReadOnlyDictionary<int, int>? instToChip,
        bool hasMasterVolTimeline,
        Func<int, int, byte> resolveMasterVolAtRow,
        uint probeSr)
    {
        var trackSf2Lufs = new Dictionary<int, double>();
        var trackSf2DropDb = new Dictionary<int, double>();
        var trackSidLufs = new Dictionary<int, double>();
        var trackMasterVolDb = new Dictionary<int, double>();
        var trackProbeCtx = new Dictionary<int, TrackLoudnessProbeContext>();
        var trackChipByIdx = new Dictionary<int, int>();
        var instOwnerTracks = new Dictionary<int, HashSet<int>>();
        var instGateSamples = new Dictionary<int, List<float>>();

        foreach (var grp in melodicEvents.GroupBy(e => e.Trk))
        {
            var evs = grp.ToList();
            if (evs.Count == 0)
                continue;

            int trk = grp.Key;
            int prog = evs.GroupBy(e => e.Prog).OrderByDescending(g => g.Count()).First().Key;
            var pitches = evs.Select(e => e.Pitch).OrderBy(p => p).ToList();
            var vels = evs.Select(e => e.Vel).OrderBy(v => v).ToList();
            var dyns = evs.Select(e => Math.Clamp(e.Dyn, 0.08, 1.0)).OrderBy(d => d).ToList();
            var cc7s = evs.Select(e => e.Cc7).OrderBy(v => v).ToList();
            var cc11s = evs.Select(e => e.Cc11).OrderBy(v => v).ToList();
            var gates = evs.Select(e => (float)Math.Clamp(Math.Max(1, e.R1 - e.R0) * secPerRow, 0.08, 1.5)).OrderBy(g => g).ToList();

            int medPitch = pitches[pitches.Count / 2];
            int medVel = Math.Clamp(vels[vels.Count / 2], 1, 127);
            float medDyn = (float)Math.Clamp(dyns[dyns.Count / 2], 0.08, 1.0);
            int medCc7 = Math.Clamp(cc7s[cc7s.Count / 2], 0, 127);
            int medCc11 = Math.Clamp(cc11s[cc11s.Count / 2], 0, 127);
            float medGate = gates[gates.Count / 2];

            // Map every instrument used by this track (prevent attenuating instruments shared with loud tracks).
            var instCounts = new Dictionary<int, int>();
            foreach (var ev in evs)
            {
                if (!eventInstMap.TryGetValue(ev.Id, out int iid) || iid < 1 || iid > instruments.Count)
                    continue;
                instCounts[iid] = instCounts.GetValueOrDefault(iid) + 1;
                if (!instOwnerTracks.TryGetValue(iid, out var owners))
                {
                    owners = [];
                    instOwnerTracks[iid] = owners;
                }
                owners.Add(trk);
                if (!instGateSamples.TryGetValue(iid, out var gateList))
                {
                    gateList = [];
                    instGateSamples[iid] = gateList;
                }
                gateList.Add((float)Math.Clamp(Math.Max(1, ev.R1 - ev.R0) * secPerRow, 0.08, 1.5));
            }
            if (instCounts.Count == 0)
                continue;

            int domInstId = instCounts.OrderByDescending(kv => kv.Value).First().Key;

            float[] rawSf2 = NativeDsp.RenderSf2ProbeRaw(
                sf2Path, [prog], medPitch, medGate, medGate + 0.25f, probeSr, isPerc: false, medVel, medCc7, medCc11);
            if (rawSf2.Length == 0)
                continue;
            double sf2Db = LoudnessProfiler.MeasureNoteEffectiveLufs(rawSf2, probeSr);
            if (!double.IsFinite(sf2Db) || sf2Db <= -59.0)
                continue;
            trackSf2DropDb[trk] = MeasureSf2PeakToBodyDropDb(rawSf2, probeSr, medGate);

            // Account for simultaneous same-program MIDI unison/shadow doubles collapsed into one event.
            int medUnisonCount = Math.Max(1, evs.Select(e => e.UnisonLayerCount).OrderBy(u => u).ElementAt(evs.Count / 2));
            if (medUnisonCount > 1)
                sf2Db += 10.0 * Math.Log10(medUnisonCount);

            var instDef = instruments[domInstId - 1];
            int chipIdx = 0;
            if (chipModels.Length > 1)
            {
                if (instToChip is not null && instToChip.TryGetValue(domInstId, out int mappedChip))
                {
                    chipIdx = Math.Clamp(mappedChip, 0, chipModels.Length - 1);
                }
                else if (chipAffinity is not null && resolveSectionId is not null && buildProgKey is not null)
                {
                    var repEv = evs[evs.Count / 2];
                    chipIdx = Math.Clamp(chipAffinity.GetValueOrDefault((resolveSectionId(repEv.R0), buildProgKey(repEv)), 0), 0, chipModels.Length - 1);
                }
            }
            trackChipByIdx[trk] = chipIdx;
            bool is6581 = DualSid.Is6581(chipModels[chipIdx]);

            try
            {
                var (genome, filter, _, _) = GenomeTables.ReadGenomeDetailed(instDef, tables, multispeed);
                ScalePrimaryLayerSustain(ref genome, instDef.PrimaryLayerVol);
                double sidDb = LoudnessProfiler.MeasureGenomeEffectiveLufs(
                    in genome, in filter, medPitch, medGate, is6581, multispeed, probeSr, velocityDyn: medDyn);
                if (double.IsFinite(sidDb) && sidDb > -59.0)
                {
                    if (hasMasterVolTimeline)
                    {
                        var vols = evs.Select(e => resolveMasterVolAtRow(chipIdx, e.R0)).OrderBy(v => v).ToList();
                        byte medMasterVol = vols[vols.Count / 2];
                        if (medMasterVol < 15)
                        {
                            double mvDb = 20.0 * Math.Log10(medMasterVol / 15.0);
                            sidDb += mvDb;
                            trackMasterVolDb[trk] = mvDb;
                        }
                    }
                    trackSf2Lufs[trk] = sf2Db;
                    trackSidLufs[trk] = sidDb;
                    trackProbeCtx[trk] = new TrackLoudnessProbeContext(medPitch, medGate, medDyn, is6581);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                System.Diagnostics.Trace.TraceWarning($"[SidFontPostOptimizer] Track {trk} LUFS measurement skipped: {ex.Message}");
            }
        }

        var instMedianGateById = new Dictionary<int, float>(instGateSamples.Count);
        foreach (var (iid, gList) in instGateSamples)
        {
            if (gList.Count == 0)
                continue;
            gList.Sort();
            instMedianGateById[iid] = gList[gList.Count / 2];
        }

        return new TrackLoudnessMeasurements(
            trackSf2Lufs, trackSf2DropDb, trackSidLufs, trackMasterVolDb,
            trackProbeCtx, trackChipByIdx, instOwnerTracks, instMedianGateById);
    }

    private static double ComputeMaxForegroundSf2Lufs(
        string sf2Path,
        IReadOnlyDictionary<int, double> trackSf2Lufs,
        IReadOnlyList<QuantizedEvent>? percEvents,
        uint probeSr)
    {
        double maxSf2 = trackSf2Lufs.Values.Max();
        // Sample foreground percussion SF2 so maxSf2 reflects loud drums without feeding
        // uncalibratable drum offsets into the melodic anchor.
        if (percEvents is { Count: > 0 })
        {
            var topDrums = percEvents
                .Where(e => (e.RawDrumNote ?? e.Pitch) is >= SidFontGmCatalog.MinPercNote and <= SidFontGmCatalog.MaxPercNote)
                .GroupBy(e => (Note: e.RawDrumNote ?? e.Pitch, e.DrumKit))
                .OrderByDescending(g => g.Count())
                .Take(3);
            foreach (var dg in topDrums)
            {
                var dEvs = dg.ToList();
                int dVel = Math.Clamp(dEvs.Select(e => e.Vel).OrderBy(v => v).ElementAt(dEvs.Count / 2), 1, 127);
                int dCc7 = Math.Clamp(dEvs.Select(e => e.Cc7).OrderBy(v => v).ElementAt(dEvs.Count / 2), 0, 127);
                int dCc11 = Math.Clamp(dEvs.Select(e => e.Cc11).OrderBy(v => v).ElementAt(dEvs.Count / 2), 0, 127);
                ReadOnlySpan<int> dKitProg = dg.Key.DrumKit > 0 ? [dg.Key.DrumKit] : [];
                float[] rawDrum = NativeDsp.RenderSf2ProbeRaw(
                    sf2Path, dKitProg, dg.Key.Note, 0.22f, 0.45f, probeSr, isPerc: true, dVel, dCc7, dCc11);
                if (rawDrum.Length > 0)
                {
                    double drumDb = LoudnessProfiler.MeasureNoteEffectiveLufs(rawDrum, probeSr);
                    if (double.IsFinite(drumDb) && drumDb > maxSf2)
                        maxSf2 = drumDb;
                }
            }
        }
        return maxSf2;
    }

    private static bool TryComputeTrackExcessDb(
        IReadOnlyDictionary<int, double> trackSf2Lufs,
        IReadOnlyDictionary<int, double> trackSidLufs,
        double maxSf2,
        out double anchorOffset,
        out Dictionary<int, double> trackExcessDb)
    {
        var fgOffsets = new List<double>();
        foreach (var (trk, sf2Db) in trackSf2Lufs)
        {
            if (sf2Db >= maxSf2 - 8.0 && trackSidLufs.TryGetValue(trk, out double sidDb))
                fgOffsets.Add(sidDb - sf2Db);
        }
        if (fgOffsets.Count == 0)
        {
            foreach (var (trk, sf2Db) in trackSf2Lufs)
            {
                if (trackSidLufs.TryGetValue(trk, out double sidDb))
                    fgOffsets.Add(sidDb - sf2Db);
            }
        }
        if (fgOffsets.Count == 0)
        {
            anchorOffset = 0.0;
            trackExcessDb = new Dictionary<int, double>();
            return false;
        }

        anchorOffset = Math.Max(fgOffsets.Min(), fgOffsets.Max() - 10.0);
        trackExcessDb = new Dictionary<int, double>();
        foreach (var (trk, sf2Db) in trackSf2Lufs)
        {
            if (!trackSidLufs.TryGetValue(trk, out double sidDb))
                continue;
            trackExcessDb[trk] = Math.Max(0.0, (sidDb - sf2Db) - anchorOffset);
        }
        return true;
    }

    private static InstExcessConstraints AggregateInstrumentExcessConstraints(
        TrackLoudnessMeasurements meas,
        IReadOnlyDictionary<int, double> trackExcessDb,
        double anchorOffset,
        int multispeed,
        List<InstrumentDef> instruments,
        SongTables tables,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback>? dryTwinMap,
        uint probeSr)
    {
        var minExcessByInstId = new Dictionary<int, double>();
        var probeCtxByInstId = new Dictionary<int, TrackLoudnessProbeContext>();
        var propagatedGateByInstId = new Dictionary<int, float>();
        var instSf2DropDb = new Dictionary<int, double>();

        void ConstrainInstExcess(int id, double excess, TrackLoudnessProbeContext? ctx, float? srcGate = null, double? sf2DropVal = null)
        {
            if (id < 1 || id > instruments.Count)
                return;
            if (minExcessByInstId.TryGetValue(id, out double cur))
            {
                if (excess < cur - 1e-9)
                {
                    minExcessByInstId[id] = excess;
                    if (ctx is { } c) probeCtxByInstId[id] = c;
                    else probeCtxByInstId.Remove(id);
                    if (srcGate is { } sg) propagatedGateByInstId[id] = sg;
                    else propagatedGateByInstId.Remove(id);
                    if (sf2DropVal is { } sd) instSf2DropDb[id] = sd;
                    else instSf2DropDb.Remove(id);
                }
                else if (Math.Abs(excess - cur) <= 1e-9 && srcGate is { } sgTie
                    && (!propagatedGateByInstId.TryGetValue(id, out float curGate) || sgTie > curGate))
                {
                    propagatedGateByInstId[id] = sgTie;
                    if (ctx is { } cTie) probeCtxByInstId[id] = cTie;
                    else probeCtxByInstId.Remove(id);
                    if (sf2DropVal is { } sdTie) instSf2DropDb[id] = sdTie;
                    else instSf2DropDb.Remove(id);
                }
            }
            else
            {
                minExcessByInstId[id] = excess;
                if (ctx is { } c) probeCtxByInstId[id] = c;
                if (srcGate is { } sg) propagatedGateByInstId[id] = sg;
                if (sf2DropVal is { } sd) instSf2DropDb[id] = sd;
            }
        }

        foreach (var (instId, owners) in meas.InstOwnerTracks.OrderBy(kv => kv.Key))
        {
            if (instId < 1 || instId > instruments.Count)
                continue;
            double minExcess = double.PositiveInfinity;
            int governingTrk = -1;
            foreach (int trk in owners.OrderBy(t => t))
            {
                double ex = trackExcessDb.TryGetValue(trk, out double foundEx) ? foundEx : 0.0;
                if (ex < minExcess)
                {
                    minExcess = ex;
                    governingTrk = trk;
                }
            }
            if (!double.IsFinite(minExcess))
                minExcess = 0.0;

            TrackLoudnessProbeContext? ownerCtx =
                governingTrk >= 0 && meas.TrackProbeCtx.TryGetValue(governingTrk, out var foundCtx)
                    ? foundCtx
                    : null;

            float? ownGate = meas.InstMedianGateById.TryGetValue(instId, out float foundOwnGate) ? foundOwnGate : null;
            double? ownerSf2Drop = governingTrk >= 0 && meas.TrackSf2DropDb.TryGetValue(governingTrk, out double foundDrop) ? foundDrop : null;
            ConstrainInstExcess(instId, minExcess, ownerCtx, ownGate, ownerSf2Drop);

            if (dryTwinMap is not null && dryTwinMap.TryGetValue(instId, out var dryFb)
                && dryFb.DryInstId >= 1 && dryFb.DryInstId <= instruments.Count)
            {
                double dryExcess = minExcess;
                if (ownerCtx is { } dCtx && governingTrk >= 0 && meas.TrackSf2Lufs.TryGetValue(governingTrk, out double gSf2Db))
                {
                    try
                    {
                        var dryDef = instruments[dryFb.DryInstId - 1];
                        var (dryGenome, dryFilter, _, _) = GenomeTables.ReadGenomeDetailed(dryDef, tables, multispeed);
                        ScalePrimaryLayerSustain(ref dryGenome, dryDef.PrimaryLayerVol);
                        double drySidDb = LoudnessProfiler.MeasureGenomeEffectiveLufs(
                            in dryGenome, in dryFilter, dCtx.Pitch, dCtx.Gate, dCtx.Is6581, multispeed, probeSr, velocityDyn: dCtx.Dyn);
                        if (double.IsFinite(drySidDb) && drySidDb > -59.0)
                        {
                            drySidDb += meas.TrackMasterVolDb.GetValueOrDefault(governingTrk, 0.0);
                            dryExcess = Math.Max(0.0, (drySidDb - gSf2Db) - anchorOffset);
                        }
                    }
                    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
                    {
                        System.Diagnostics.Trace.TraceWarning($"[SidFontPostOptimizer] Dry-twin LUFS measurement skipped for inst {dryFb.DryInstId}: {ex.Message}");
                    }
                }
                ConstrainInstExcess(dryFb.DryInstId, dryExcess, ownerCtx, ownGate, ownerSf2Drop);
            }

            var primaryIns = instruments[instId - 1];
            if (primaryIns.DualLayerInstId is int dlId && dlId >= 1 && dlId <= instruments.Count)
                ConstrainInstExcess(dlId, minExcess, ownerCtx, ownGate, ownerSf2Drop);
            if (primaryIns.ExtraLayers is { Count: > 0 } extras)
            {
                foreach (var exLayer in extras)
                    ConstrainInstExcess(exLayer.InstId, minExcess, ownerCtx, ownGate, ownerSf2Drop);
            }
        }

        return new InstExcessConstraints(minExcessByInstId, probeCtxByInstId, propagatedGateByInstId, instSf2DropDb);
    }

    private static Dictionary<int, double> ApplyClosedLoopAdsrAttenuation(
        InstExcessConstraints constraints,
        IReadOnlyDictionary<int, float> instMedianGateById,
        List<InstrumentDef> instruments,
        SongTables tables,
        int multispeed,
        uint probeSr,
        double minAttenDb = 2.5)
    {
        var achievedDropByInstId = new Dictionary<int, double>();
        foreach (var (instId, attenDb) in constraints.MinExcessByInstId.OrderBy(kv => kv.Key))
        {
            if (attenDb <= minAttenDb)
                continue;

            var ins = instruments[instId - 1];
            if (ins.IsAutotunedPerc || ins.IsRingmodModulator)
                continue;

            int baseA = (ins.Ad >> 4) & 0x0F;
            int baseD = ins.Ad & 0x0F;
            int baseS = (ins.Sr >> 4) & 0x0F;
            int baseR = ins.Sr & 0x0F;

            bool hasClosedLoop = false;
            double baseInstDb = 0.0;
            NativeSidGenome baseGenome = default;
            NativeFilterSpec baseFilter = default;
            TrackLoudnessProbeContext ctx = new(0, 0f, 0f, false);

            int EffectiveS(int candS) =>
                (ins.PrimaryLayerVol is >= 1 and < 15 && candS > 0)
                    ? Math.Max(1, Math.Min(candS, (int)(candS * (ins.PrimaryLayerVol / 15.0) + 0.5)))
                    : candS;

            int CanonicalRawSForEffS(int targetEffS)
            {
                if (targetEffS <= 0)
                    return 0;
                for (int s = baseS; s >= 1; s--)
                {
                    if (EffectiveS(s) == targetEffS)
                        return s;
                }
                return Math.Clamp(targetEffS, 1, baseS);
            }

            double MeasureCandidateDb(int candD, int candEffS, double winStartSec = 0.0, double? winEndSec = null)
            {
                var cg = baseGenome;
                cg.Ad = (byte)((baseA << 4) | candD);
                cg.Sr = (byte)((candEffS << 4) | baseR);
                return LoudnessProfiler.MeasureGenomeEffectiveLufs(
                    in cg, in baseFilter, ctx.Pitch, ctx.Gate, ctx.Is6581, multispeed, probeSr,
                    velocityDyn: ctx.Dyn, windowStartSec: winStartSec, windowEndSec: winEndSec);
            }

            int baseEffS = EffectiveS(baseS);
            double fixedBodyStartSec = -1.0;
            double baseBodyDb = double.NaN;
            if (constraints.ProbeCtxByInstId.TryGetValue(instId, out var foundCtx))
            {
                ctx = foundCtx;
                try
                {
                    var (g0, f0, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables, multispeed);
                    baseGenome = g0;
                    baseFilter = f0;
                    baseInstDb = MeasureCandidateDb(baseD, baseEffS);
                    hasClosedLoop = double.IsFinite(baseInstDb) && baseInstDb > -59.0;
                    if (hasClosedLoop && baseEffS >= 2)
                    {
                        double attS = FilterMaskAndCoherencePrimitives.SidAttackSecTable[Math.Clamp(baseA, 0, 15)];
                        int baseRunS = Math.Clamp((int)(baseEffS * ctx.Dyn + 0.5), 1, baseEffS);
                        double baseBodyStart = attS + FilterMaskAndCoherencePrimitives.EstimateSidDecayToSustainSec(baseD, baseRunS);
                        if (baseBodyStart < ctx.Gate - 0.04)
                        {
                            double measuredBody = MeasureCandidateDb(baseD, baseEffS, baseBodyStart, ctx.Gate);
                            if (double.IsFinite(measuredBody) && measuredBody > -59.0)
                            {
                                fixedBodyStartSec = baseBodyStart;
                                baseBodyDb = measuredBody;
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
                {
                    System.Diagnostics.Trace.TraceWarning($"[SidFontPostOptimizer] Closed-loop LUFS baseline skipped for inst {instId}: {ex.Message}");
                    hasClosedLoop = false;
                }
            }

            double MeasureCandidateDropDb(int candD, int candEffS)
            {
                if (fixedBodyStartSec >= 0.0)
                {
                    double cBody = MeasureCandidateDb(candD, candEffS, fixedBodyStartSec, ctx.Gate);
                    return double.IsFinite(cBody) ? baseBodyDb - cBody : 0.0;
                }
                double cDb = MeasureCandidateDb(candD, candEffS);
                return double.IsFinite(cDb) ? baseInstDb - cDb : 0.0;
            }

            double gateRefSec = (instMedianGateById.TryGetValue(instId, out float instGate), constraints.PropagatedGateByInstId.TryGetValue(instId, out float propGate)) switch
            {
                (true, true) => Math.Max(instGate, propGate),
                (true, false) => instGate,
                (false, true) => propGate,
                _ => hasClosedLoop ? ctx.Gate : 0.18,
            };

            double achievedDropDb = 0.0;
            if (baseEffS >= 2)
            {
                double gain = Math.Pow(10.0, -attenDb / 20.0);
                double attSec = FilterMaskAndCoherencePrimitives.SidAttackSecTable[Math.Clamp(baseA, 0, 15)];
                double fastClickWeight = Math.Clamp(1.0 - attSec / 0.050, 0.0, 1.0);
                int minEffS = Math.Max(1, Math.Min(baseEffS, (int)Math.Ceiling(Math.Max(1.0, baseEffS * (0.35 * fastClickWeight)))));
                int targetEffS = Math.Clamp((int)Math.Round(baseEffS * gain), minEffS, baseEffS);
                int targetD = baseD;
                int minTargetD = ComputePass2MinTargetDecay(baseD, targetEffS, gateRefSec);
                if (targetEffS < baseEffS && baseD > minTargetD)
                {
                    int dDrop = Math.Clamp((int)Math.Round(attenDb / 1.8), 1, baseD - minTargetD);
                    targetD = Math.Max(minTargetD, baseD - dDrop);
                }

                if (hasClosedLoop && (targetEffS < baseEffS || targetD < baseD))
                {
                    double dropDb = MeasureCandidateDropDb(targetD, targetEffS);
                    while (dropDb > attenDb + 1.5 && (targetEffS < baseEffS || targetD < baseD))
                    {
                        double curErr = Math.Abs(dropDb - attenDb);
                        bool improved = false;
                        if (targetD < baseD)
                        {
                            int nextD = targetD + 1;
                            double nextDrop = MeasureCandidateDropDb(nextD, targetEffS);
                            if (Math.Abs(nextDrop - attenDb) <= curErr)
                            {
                                targetD = nextD;
                                dropDb = nextDrop;
                                improved = true;
                            }
                        }
                        if (!improved && targetEffS < baseEffS)
                        {
                            int nextEffS = targetEffS + 1;
                            double nextDrop = MeasureCandidateDropDb(targetD, nextEffS);
                            if (Math.Abs(nextDrop - attenDb) <= curErr)
                            {
                                targetEffS = nextEffS;
                                dropDb = nextDrop;
                                improved = true;
                            }
                        }
                        if (!improved)
                            break;
                    }
                    while (dropDb < attenDb - 3.0 && targetEffS > minEffS)
                    {
                        int nextEffS = targetEffS - 1;
                        int nextD = Math.Max(targetD, ComputePass2MinTargetDecay(baseD, nextEffS, gateRefSec));
                        double nextDrop = MeasureCandidateDropDb(nextD, nextEffS);
                        if (nextDrop <= attenDb + 1.5 && nextDrop - dropDb >= 0.5)
                        {
                            targetEffS = nextEffS;
                            targetD = nextD;
                            dropDb = nextDrop;
                        }
                        else
                        {
                            break;
                        }
                    }
                    if (constraints.InstSf2DropDb.TryGetValue(instId, out double refSf2DropDb))
                    {
                        double JointL2Cost(int candD, int candEffS, double candDropDb)
                        {
                            double loudErr = Math.Max(0.0, candDropDb) - attenDb;
                            int runS = Math.Clamp((int)(candEffS * ctx.Dyn + 0.5), 1, candEffS);
                            double sidDropDb = FilterMaskAndCoherencePrimitives.EstimateSidPeak15MsToBodyDropDb(baseA, candD, runS, ctx.Gate);
                            double envErr = sidDropDb - refSf2DropDb;
                            return (loudErr * loudErr) + (envErr * envErr);
                        }

                        double bestCost = JointL2Cost(targetD, targetEffS, dropDb);
                        int bestEffS = targetEffS;
                        int bestD = targetD;
                        double bestDrop = dropDb;

                        for (int candD = targetD; candD <= baseD; candD++)
                        {
                            for (int candEffS = targetEffS; candEffS <= baseEffS; candEffS++)
                            {
                                if (candD == targetD && candEffS == targetEffS)
                                    continue;
                                double candDrop = candEffS == baseEffS && candD == baseD
                                    ? 0.0
                                    : MeasureCandidateDropDb(candD, candEffS);
                                double candCost = JointL2Cost(candD, candEffS, candDrop);
                                if (candCost < bestCost - 1e-6)
                                {
                                    bestCost = candCost;
                                    bestEffS = candEffS;
                                    bestD = candD;
                                    bestDrop = candDrop;
                                }
                            }
                        }

                        targetEffS = bestEffS;
                        targetD = bestD;
                        dropDb = bestDrop;
                    }
                    achievedDropDb = Math.Max(0.0, dropDb);
                }
                else if (targetEffS < baseEffS)
                {
                    achievedDropDb = Math.Max(0.0, 20.0 * Math.Log10(baseEffS / Math.Max(1.0, targetEffS)));
                }

                int targetRawS = targetEffS < baseEffS ? CanonicalRawSForEffS(targetEffS) : baseS;
                bool commitShape = !hasClosedLoop || achievedDropDb >= 0.75;
                if (commitShape)
                {
                    if (targetRawS < baseS)
                        ins.Sr = (byte)((targetRawS << 4) | baseR);
                    if (targetD < baseD)
                        ins.Ad = (byte)((baseA << 4) | targetD);
                }
                else
                {
                    achievedDropDb = 0.0;
                }
            }
            else if (baseD >= 5)
            {
                int minTargetD = ComputePass2MinTargetDecay(baseD, baseEffS, gateRefSec);
                if (baseD > minTargetD)
                {
                    int dDrop = Math.Clamp((int)Math.Round(attenDb / 3.5), 1, baseD - minTargetD);
                    int targetD = Math.Max(minTargetD, baseD - dDrop);
                    if (hasClosedLoop && targetD < baseD)
                    {
                        double dropDb = MeasureCandidateDropDb(targetD, baseEffS);
                        while (dropDb > attenDb + 1.5 && targetD < baseD)
                        {
                            int nextD = targetD + 1;
                            double nextDrop = MeasureCandidateDropDb(nextD, baseEffS);
                            if (Math.Abs(nextDrop - attenDb) <= Math.Abs(dropDb - attenDb))
                            {
                                targetD = nextD;
                                dropDb = nextDrop;
                            }
                            else
                            {
                                break;
                            }
                        }
                        achievedDropDb = Math.Max(0.0, dropDb);
                    }
                    else if (targetD < baseD)
                    {
                        achievedDropDb = Math.Max(0.0, (baseD - targetD) * 3.5);
                    }
                    if (targetD < baseD)
                        ins.Ad = (byte)((baseA << 4) | targetD);
                }
            }
            achievedDropByInstId[instId] = achievedDropDb;
        }
        return achievedDropByInstId;
    }

    /// <summary>
    /// On Multi-SID MOS 8580 songs, packs quiet residual-excess programs (&gt; 2.5 dB above SF2 after
    /// ADSR floor calibration) onto dedicated quiet 8580 chip bus(es) whenever foreground programs
    /// (and drums on <c>numSids - 1</c>) fit within the remaining chips' physical 3-voice limits.
    /// Allows hardware <c>$D418</c> to attenuate Attack+Decay+Sustain cleanly without ducking Bass/Lead/Drums.
    /// </summary>
    private static bool TryPartitionQuietBusesOnto8580Chips(
        IReadOnlyList<QuantizedEvent> melodicEvents,
        IReadOnlyList<QuantizedEvent>? percEvents,
        string[] chipModels,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<int, double> minExcessByInstId,
        IReadOnlyDictionary<int, double> achievedDropByInstId,
        Dictionary<(int SecId, string ProgKey), int> chipAffinity,
        Func<int, int> resolveSectionId,
        Func<QuantizedEvent, string> buildProgKey)
    {
        int numSids = chipModels.Length;
        if (numSids < 2 || melodicEvents.Count == 0)
            return false;

        var quietBusCandidates = new List<int>();
        for (int ci = 0; ci < numSids - 1; ci++)
        {
            if (!DualSid.Is6581(chipModels[ci]))
                quietBusCandidates.Add(ci);
        }
        if (quietBusCandidates.Count == 0)
            return false;

        var progMinRes = new Dictionary<string, double>(StringComparer.Ordinal);
        var progEvents = new Dictionary<string, List<(int R0, int R1)>>(StringComparer.Ordinal);
        var progSecIds = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var ev in melodicEvents)
        {
            // Skip unmapped events (never assigned an instrument in eventInstMap) so missing
            // SidFont cells never masquerade as foreground (res = 0.0) or inflate concurrency.
            if (!eventInstMap.TryGetValue(ev.Id, out int iid))
                continue;

            string pk = buildProgKey(ev);
            int r0 = Math.Max(0, ev.R0);
            int r1 = Math.Max(r0 + 1, ev.R1);
            if (!progEvents.TryGetValue(pk, out var list))
            {
                list = [];
                progEvents[pk] = list;
                progSecIds[pk] = [];
            }
            list.Add((r0, r1));
            progSecIds[pk].Add(resolveSectionId(r0));

            double res = 0.0;
            if (minExcessByInstId.TryGetValue(iid, out double ex) && ex > 2.5)
                res = Math.Max(0.0, ex - achievedDropByInstId.GetValueOrDefault(iid, 0.0));
            if (!progMinRes.TryGetValue(pk, out double prevRes) || res < prevRes)
                progMinRes[pk] = res;
        }

        static (int Peak, double FitFrac) MeasureConcurrencyStats(IEnumerable<List<(int R0, int R1)>> groups, int cap)
        {
            var diff = new SortedDictionary<int, int>();
            foreach (var g in groups)
            {
                foreach (var (r0, r1) in g)
                {
                    diff[r0] = diff.GetValueOrDefault(r0) + 1;
                    diff[r1] = diff.GetValueOrDefault(r1) - 1;
                }
            }
            int cur = 0, peak = 0, prevR = 0, activeRows = 0, fitRows = 0;
            foreach (var kv in diff)
            {
                if (kv.Key > prevR && cur > 0)
                {
                    int span = kv.Key - prevR;
                    activeRows += span;
                    if (cur <= cap)
                        fitRows += span;
                }
                cur += kv.Value;
                if (cur > peak)
                    peak = cur;
                prevR = kv.Key;
            }
            double fitFrac = activeRows > 0 ? fitRows / (double)activeRows : 1.0;
            return (peak, fitFrac);
        }

        static int MeasurePeakConcurrency(IEnumerable<List<(int R0, int R1)>> groups) =>
            MeasureConcurrencyStats(groups, 3).Peak;

        var quietKeys = progMinRes
            .Where(kv => kv.Value > 2.5)
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => MeasurePeakConcurrency([progEvents[kv.Key]]))
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key)
            .ToList();
        if (quietKeys.Count == 0)
            return false;

        var fgKeys = progMinRes
            .Where(kv => kv.Value <= 2.5)
            .OrderByDescending(kv => MeasurePeakConcurrency([progEvents[kv.Key]]))
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key)
            .ToList();

        bool hasPerc = percEvents is { Count: > 0 };
        int percChip = numSids - 1;
        int percPeak = 0;
        if (hasPerc)
        {
            var pDiff = new SortedDictionary<int, int>();
            foreach (var pe in percEvents!)
            {
                int pr0 = Math.Max(0, pe.R0);
                pDiff[pr0] = pDiff.GetValueOrDefault(pr0) + 1;
                pDiff[pr0 + 1] = pDiff.GetValueOrDefault(pr0 + 1) - 1;
            }
            int pCur = 0;
            foreach (var kv in pDiff)
            {
                pCur += kv.Value;
                if (pCur > percPeak)
                    percPeak = pCur;
            }
        }
        int fgCapOnPerc = !hasPerc ? 3 : (percPeak >= 2 ? 1 : 2);

        List<string>[]? chosenChipProgs = null;

        // Strategy A: Pack quiet programs across quiet 8580 buses (0..numSids-2) respecting strict
        // 3-voice limits (a solo program with >3 MIDI voices such as a 6-string guitar strum occupies
        // one dedicated quiet chip on its own instead of aborting the song).
        {
            var chipProgs = new List<string>[numSids];
            for (int ci = 0; ci < numSids; ci++)
                chipProgs[ci] = [];

            bool qOk = true;
            foreach (string qk in quietKeys)
            {
                int soloPeak = MeasurePeakConcurrency([progEvents[qk]]);
                int bestChip = -1;
                double bestSpread = double.PositiveInfinity;
                foreach (int ci in quietBusCandidates)
                {
                    if (soloPeak > 3 && chipProgs[ci].Count > 0)
                        continue;
                    if (chipProgs[ci].Count > 0)
                    {
                        var trial = chipProgs[ci].Select(k => progEvents[k]).Append(progEvents[qk]);
                        if (MeasurePeakConcurrency(trial) > 3)
                            continue;
                    }
                    double spread = chipProgs[ci].Count == 0
                        ? 100.0
                        : chipProgs[ci].Average(k => Math.Abs(progMinRes[k] - progMinRes[qk]));
                    if (spread < bestSpread)
                    {
                        bestSpread = spread;
                        bestChip = ci;
                    }
                }
                if (bestChip < 0)
                {
                    qOk = false;
                    break;
                }
                chipProgs[bestChip].Add(qk);
            }

            if (qOk)
            {
                var fgChipOrder = new List<int>();
                for (int ci = numSids - 2; ci >= 0; ci--)
                {
                    if (chipProgs[ci].Count == 0)
                        fgChipOrder.Add(ci);
                }
                fgChipOrder.Add(percChip);

                bool fgOk = true;
                foreach (string fk in fgKeys)
                {
                    int placedChip = -1;
                    foreach (int ci in fgChipOrder)
                    {
                        int cap = ci == percChip ? fgCapOnPerc : 3;
                        var trial = chipProgs[ci].Select(k => progEvents[k]).Append(progEvents[fk]);
                        var (pk, fit) = MeasureConcurrencyStats(trial, cap);
                        if (pk <= cap || fit >= 0.98)
                        {
                            placedChip = ci;
                            break;
                        }
                    }
                    if (placedChip < 0)
                    {
                        fgOk = false;
                        break;
                    }
                    chipProgs[placedChip].Add(fk);
                }

                if (fgOk && quietBusCandidates.Any(ci => chipProgs[ci].Count > 0 && chipProgs[ci].All(k => progMinRes[k] > 2.5)))
                    chosenChipProgs = chipProgs;
            }
        }

        // Strategy B: Consolidate all quiet programs onto ONE dedicated quiet 8580 bus chip so all
        // remaining chips are preserved exclusively for foreground voices and percussion. Only accept
        // when all foreground programs fit with >= 95% row coverage on the non-quiet chip(s).
        if (chosenChipProgs is null)
        {
            int qChip = quietBusCandidates[0];
            var fgPool = new List<int>();
            for (int ci = 0; ci < numSids - 1; ci++)
            {
                if (ci != qChip)
                    fgPool.Add(ci);
            }
            if (!hasPerc || percPeak <= 1)
                fgPool.Add(percChip);

            if (fgPool.Count > 0)
            {
                var chipProgs = new List<string>[numSids];
                for (int ci = 0; ci < numSids; ci++)
                    chipProgs[ci] = [];

                chipProgs[qChip].AddRange(quietKeys);

                bool fgOk = true;
                if (fgKeys.Count > 0 && fgPool.Count == 1)
                {
                    int targetCi = fgPool[0];
                    int cap = targetCi == percChip ? fgCapOnPerc : 3;
                    var (_, fit) = MeasureConcurrencyStats(fgKeys.Select(k => progEvents[k]), cap);
                    if (fit >= 0.95)
                        chipProgs[targetCi].AddRange(fgKeys);
                    else
                        fgOk = false;
                }
                else
                {
                    foreach (string fk in fgKeys)
                    {
                        int placedChip = -1;
                        double bestFit = 0.0;
                        foreach (int ci in fgPool)
                        {
                            int cap = ci == percChip ? fgCapOnPerc : 3;
                            var trial = chipProgs[ci].Select(k => progEvents[k]).Append(progEvents[fk]);
                            var (pk, fit) = MeasureConcurrencyStats(trial, cap);
                            if (pk <= cap)
                            {
                                placedChip = ci;
                                break;
                            }
                            if (fit >= 0.95 && fit > bestFit)
                            {
                                bestFit = fit;
                                placedChip = ci;
                            }
                        }
                        if (placedChip < 0)
                        {
                            fgOk = false;
                            break;
                        }
                        chipProgs[placedChip].Add(fk);
                    }
                }

                if (fgOk && chipProgs[qChip].Count > 0)
                    chosenChipProgs = chipProgs;
            }
        }

        if (chosenChipProgs is null)
            return false;

        bool changed = false;
        for (int ci = 0; ci < numSids; ci++)
        {
            foreach (string pk in chosenChipProgs[ci])
            {
                foreach (int secId in progSecIds[pk])
                {
                    var key = (secId, pk);
                    if (!chipAffinity.TryGetValue(key, out int prev) || prev != ci)
                    {
                        chipAffinity[key] = ci;
                        changed = true;
                    }
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Onset-anchored <c>$D418</c> residual attenuation matrix:
    /// <list type="bullet">
    ///   <item><description><c>8580</c> + Autotune + SF2 reference: active on quiet chip spans (&gt; 2.5 dB residual excess).</description></item>
    ///   <item><description><c>6581</c>: disabled to avoid hardware DC-offset clicking on master volume steps.</description></item>
    ///   <item><description>Without SF2 reference: disabled (no unnormalized target loudness available).</description></item>
    ///   <item><description>Classic mode (<c>Autotune=false</c>): disabled (hand-balanced classic instruments; legacy <c>0x0D</c> block removed in <c>7764625</c>).</description></item>
    /// </list>
    /// </summary>
    internal static void ApplyQuietChipResidualMasterVol(
        IReadOnlyList<QuantizedEvent> melodicEvents,
        IReadOnlyList<QuantizedEvent>? percEvents,
        string[] chipModels,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<int, int>? instToChip,
        Dictionary<(int SecId, string ProgKey), int>? chipAffinity,
        Func<int, int>? resolveSectionId,
        Func<QuantizedEvent, string>? buildProgKey,
        IReadOnlyDictionary<int, int> trackChipByIdx,
        IReadOnlyDictionary<int, double> minExcessByInstId,
        IReadOnlyDictionary<int, double> achievedDropByInstId,
        Func<int, int, byte> resolveBaseMasterVolAtRow,
        int barRows,
        Dictionary<(int ChipIdx, int Row), byte> residualMasterVolOut,
        HashSet<int>? residualAttenInstIdsOut = null)
    {
        var instResidualDb = new Dictionary<int, double>();
        foreach (var (instId, instMinExcess) in minExcessByInstId)
        {
            if (instMinExcess <= 2.5)
                continue;
            double achieved = achievedDropByInstId.GetValueOrDefault(instId, 0.0);
            double residual = instMinExcess - achieved;
            if (residual > 2.5)
                instResidualDb[instId] = residual;
        }
        if (instResidualDb.Count == 0)
            return;
        if (residualAttenInstIdsOut is not null)
        {
            foreach (int id in instResidualDb.Keys)
                residualAttenInstIdsOut.Add(id);
        }

        int numSids = chipModels.Length;
        int maxSongRow = 0;
        var chipIntervals = new List<(int R0, int R1, int InstId)>[numSids];
        var chipOnsets = new Dictionary<int, HashSet<int>>();
        for (int c = 0; c < numSids; c++)
        {
            chipIntervals[c] = [];
            chipOnsets[c] = [];
        }

        foreach (var ev in melodicEvents)
        {
            int r0 = Math.Max(0, ev.R0);
            int r1 = Math.Max(r0 + 1, ev.R1);
            if (r1 > maxSongRow)
                maxSongRow = r1;

            bool hasEvInst = eventInstMap.TryGetValue(ev.Id, out int evInstId);
            int chipIdx = 0;
            if (numSids > 1)
            {
                if (instToChip is not null && hasEvInst && instToChip.TryGetValue(evInstId, out int mappedChip))
                    chipIdx = Math.Clamp(mappedChip, 0, numSids - 1);
                else if (chipAffinity is not null && resolveSectionId is not null && buildProgKey is not null)
                    chipIdx = Math.Clamp(chipAffinity.GetValueOrDefault((resolveSectionId(r0), buildProgKey(ev)), trackChipByIdx.GetValueOrDefault(ev.Trk, 0)), 0, numSids - 1);
                else
                    chipIdx = Math.Clamp(trackChipByIdx.GetValueOrDefault(ev.Trk, 0), 0, numSids - 1);
            }

            // Key intervals by actual event instrument so mixed loud/shared instruments on a quiet track
            // block $D418 drops while same-track quiet register/articulation variants stay cohesive.
            // Unmapped events (e.g., loud notes omitted from eventInstMap) remain InstId = -1 blockers.
            int intervalInstId = hasEvInst && instResidualDb.ContainsKey(evInstId) ? evInstId : -1;
            chipIntervals[chipIdx].Add((r0, r1, intervalInstId));
            chipOnsets[chipIdx].Add(r0);
        }

        if (percEvents is { Count: > 0 })
        {
            int percChip = numSids - 1;
            foreach (var pv in percEvents)
            {
                int r0 = Math.Max(0, pv.R0);
                int r1 = Math.Max(r0 + 1, pv.R1);
                if (r1 > maxSongRow)
                    maxSongRow = r1;
                chipIntervals[percChip].Add((r0, r1, -1));
            }
        }

        // Sweep-line per 8580 chip: compute the minimum residual excess across ALL simultaneously active tracks.
        // Emit ONE clean phrase-level $D418 drop & restore per span of at least 1 full bar (barRows) so
        // inter-note overhangs never trigger rapid $D418 Digi-clicks.
        for (int chipIdx = 0; chipIdx < numSids; chipIdx++)
        {
            if (DualSid.Is6581(chipModels[chipIdx]))
                continue; // 6581 clicks audibly on $D418 changes.

            var ivs = chipIntervals[chipIdx];
            if (ivs.Count == 0)
                continue;

            var boundsSet = new SortedSet<int>();
            foreach (var (r0, r1, _) in ivs)
            {
                boundsSet.Add(r0);
                boundsSet.Add(r1);
            }
            var bounds = boundsSet.ToList();
            if (bounds.Count < 2)
                continue;

            // Compute atomic segments (start, end, isSilence, targetMv):
            // targetMv > 0 means EVERY active instrument has residualDb > 2.5;
            // isSilence means no active event on this chip (never spike $D418 back to 15 across
            // brief breaths/rests between two quiet spans of the same phrase).
            var atomicSegs = new List<(int S0, int S1, bool IsSilence, byte TargetMv)>(bounds.Count - 1);
            for (int bi = 0; bi < bounds.Count - 1; bi++)
            {
                int s0 = bounds[bi];
                int s1 = bounds[bi + 1];
                if (s1 <= s0)
                    continue;

                bool hasActive = false;
                double minResidual = double.PositiveInfinity;
                for (int k = 0; k < ivs.Count; k++)
                {
                    var iv = ivs[k];
                    if (iv.R0 >= s1 || iv.R1 <= s0)
                        continue;
                    hasActive = true;
                    if (iv.InstId < 0 || !instResidualDb.TryGetValue(iv.InstId, out double iRes))
                    {
                        minResidual = 0.0;
                        break;
                    }
                    if (iRes < minResidual)
                        minResidual = iRes;
                }

                if (!hasActive)
                {
                    atomicSegs.Add((s0, s1, true, 0));
                    continue;
                }
                if (!double.IsFinite(minResidual) || minResidual <= 2.5)
                {
                    atomicSegs.Add((s0, s1, false, 0));
                    continue;
                }

                byte baseMv = resolveBaseMasterVolAtRow(chipIdx, s0);
                byte targetMv = (byte)Math.Clamp((int)Math.Round(baseMv * Math.Pow(10.0, -minResidual / 20.0)), 1, baseMv);
                atomicSegs.Add((s0, s1, false, targetMv >= baseMv ? (byte)0 : targetMv));
            }

            // Bridge pure-silence gaps between adjacent quiet spans so rests never snap $D418 back to 15
            // (and never split a continuous quiet phrase into sub-bar stubs).
            var mergedDrops = new List<(int R0, int R1, byte TargetMv)>();
            int pendingSilenceStart = -1;
            int pendingSilenceEnd = -1;
            for (int si = 0; si < atomicSegs.Count; si++)
            {
                var (s0, s1, isSilence, targetMv) = atomicSegs[si];
                if (isSilence)
                {
                    if (mergedDrops.Count > 0)
                    {
                        if (pendingSilenceStart < 0)
                            pendingSilenceStart = s0;
                        pendingSilenceEnd = s1;
                    }
                    continue;
                }
                if (targetMv == 0)
                {
                    pendingSilenceStart = -1;
                    pendingSilenceEnd = -1;
                    continue;
                }

                bool bridged = pendingSilenceStart >= 0 && mergedDrops.Count > 0 && pendingSilenceEnd == s0;
                if (mergedDrops.Count > 0 && mergedDrops[^1].TargetMv == targetMv && (mergedDrops[^1].R1 == s0 || bridged))
                    mergedDrops[^1] = (mergedDrops[^1].R0, s1, targetMv);
                else if (bridged && mergedDrops.Count > 0)
                {
                    // Adjacent different-level drop separated only by silence: extend prior span to s0
                    // so $D418 transitions smoothly without spiking back to 15 across the rest.
                    mergedDrops[^1] = (mergedDrops[^1].R0, s0, mergedDrops[^1].TargetMv);
                    mergedDrops.Add((s0, s1, targetMv));
                }
                else
                {
                    mergedDrops.Add((s0, s1, targetMv));
                }
                pendingSilenceStart = -1;
                pendingSilenceEnd = -1;
            }

            // Absorb short (< barRows) *quieter* spans adjacent to a slightly louder quiet span instead
            // of dropping them: dropping a short quieter span leaves a hole that snaps $D418 back up to
            // baseMv (15/15, +8 dB loud spike!) in the middle of an all-quiet phrase.
            bool absorbedAny = true;
            while (absorbedAny && mergedDrops.Count >= 2)
            {
                absorbedAny = false;
                for (int mi = 0; mi < mergedDrops.Count; mi++)
                {
                    var cur = mergedDrops[mi];
                    if (cur.R1 - cur.R0 >= barRows)
                        continue;

                    bool adjPrev = mi > 0 && mergedDrops[mi - 1].R1 == cur.R0;
                    bool adjNext = mi + 1 < mergedDrops.Count && cur.R1 == mergedDrops[mi + 1].R0;
                    byte? absorbMv = null;
                    if (adjPrev && mergedDrops[mi - 1].TargetMv >= cur.TargetMv)
                        absorbMv = mergedDrops[mi - 1].TargetMv;
                    if (adjNext && mergedDrops[mi + 1].TargetMv >= cur.TargetMv)
                        absorbMv = absorbMv is { } am ? Math.Min(am, mergedDrops[mi + 1].TargetMv) : mergedDrops[mi + 1].TargetMv;
                    if (absorbMv is not { } newMv)
                        continue;

                    mergedDrops[mi] = (cur.R0, cur.R1, newMv);
                    absorbedAny = true;
                    break;
                }

                if (absorbedAny)
                {
                    for (int mi = mergedDrops.Count - 1; mi > 0; mi--)
                    {
                        var prev = mergedDrops[mi - 1];
                        var cur = mergedDrops[mi];
                        if (prev.R1 == cur.R0 && prev.TargetMv == cur.TargetMv)
                        {
                            mergedDrops[mi - 1] = (prev.R0, cur.R1, prev.TargetMv);
                            mergedDrops.RemoveAt(mi);
                        }
                    }
                }
            }

            var placedDrops = new List<(int SpanR0, int DropRow, int SpanR1, byte TargetMv)>();
            foreach (var (spanR0, spanR1, targetMv) in mergedDrops)
            {
                if (spanR1 - spanR0 < barRows)
                    continue; // Beat-grid bar floor prevents rapid inter-note $D418 stepping clicks.

                int dropRow = int.MaxValue;
                foreach (int o in chipOnsets[chipIdx])
                {
                    if (o >= spanR0 && o < spanR1 && o < dropRow)
                        dropRow = o;
                }
                if (dropRow == int.MaxValue)
                    continue;

                placedDrops.Add((spanR0, dropRow, spanR1, targetMv));
            }

            for (int pi = 0; pi < placedDrops.Count; pi++)
            {
                var (_, dropRow, spanR1, targetMv) = placedDrops[pi];
                bool adjacentNext = pi + 1 < placedDrops.Count && placedDrops[pi + 1].SpanR0 <= spanR1;

                if (residualMasterVolOut.Count > 0)
                {
                    var midKeysToRemove = residualMasterVolOut
                        .Where(kv => kv.Key.ChipIdx == chipIdx && kv.Key.Row > dropRow && kv.Key.Row < spanR1 && kv.Value >= targetMv)
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var mk in midKeysToRemove)
                        residualMasterVolOut.Remove(mk);
                }

                // Anchor the $D418 drop at the first quiet note onset (not at the preceding loud note's
                // key-off row) so MOS 6581/8580 release tails finish cleanly without a mid-decay step click.
                if (residualMasterVolOut.TryGetValue((chipIdx, dropRow), out byte prevMv))
                    residualMasterVolOut[(chipIdx, dropRow)] = Math.Min(prevMv, targetMv);
                else
                    residualMasterVolOut[(chipIdx, dropRow)] = targetMv;

                // Do not spike back to baseMv between directly adjacent quiet spans — let the next span's
                // dropRow transition smoothly from targetMv to next.TargetMv instead.
                if (!adjacentNext && spanR1 < maxSongRow && !residualMasterVolOut.ContainsKey((chipIdx, spanR1)))
                    residualMasterVolOut[(chipIdx, spanR1)] = resolveBaseMasterVolAtRow(chipIdx, spanR1);
            }
        }
    }

    /// <summary>
    /// Canonical instrument key for chip-affinity partitioning and <c>InstMap</c> lookup.
    /// Uses the event's winning primary program (<see cref="QuantizedEvent.Prog"/>) consistently
    /// so pitch-unison merges (which union secondary tracks' programs into <see cref="QuantizedEvent.Progs"/>)
    /// and empty <c>Progs</c> clones cannot split a single instrument onto another SID chip or miss lookups.
    /// </summary>
    internal static string BuildProgKey(QuantizedEvent ev) =>
        ev.Prog.ToString();

    private static int ResolveRoleCh(QuantizedEvent ev)
    {
        if (ev.IsBassRole)
            return 2;
        if (ev.IsMelodyRole)
            return 0;
        if (ev.IsAccompaniment || ev.IsChord)
            return 1;
        return ev.PrefCh is int pc ? Math.Abs(pc) % 3 : 1;
    }
}
