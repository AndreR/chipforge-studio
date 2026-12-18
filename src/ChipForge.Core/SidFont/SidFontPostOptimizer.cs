using ChipForge.Core.Autotune;

namespace ChipForge.Core.SidFont;

public sealed record SidFontPostOptimizeOutput(
    Dictionary<(int SecId, string ProgKey), int>? ChipAffinityMap,
    Dictionary<int, int>? SectionFtPtrs,
    Dictionary<int, Dictionary<int, int>>? SectionFtPtrsByChip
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
        Dictionary<(int SecId, string ProgKey), int>? chipAffinity = existingChipAffinity;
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
                    int? domProg = evs[0].Progs.Count > 0 ? evs[0].Progs.OrderBy(p => p).First() : evs[0].Prog;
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
                    });
                }
                tasksBySec[secGrp.Key] = list;
            }
            var part = ChipPartitioner.PartitionSectionTasksByChip(tasksBySec, numSids, request.StereoStage);
            chipAffinity = part.ChipAffinity;
        }

        // 2. Coherent per-section / per-chip filter alignment
        var sectionFtPtrsByChip = new Dictionary<int, Dictionary<int, int>>();
        for (int ci = 0; ci < numSids; ci++)
        {
            sectionFtPtrsByChip[ci] = existingSectionFtPtrsByChip is not null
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
                        .Where(e => numSids <= 1 || chipAffinity is null || chipAffinity.GetValueOrDefault((secId, BuildProgKey(e)), 0) == ci)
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

                        // Pre-allocation section mask narrowing: only narrow 0x07 -> 0x03 when this chip genuinely
                        // expects a dry/percussion channel in this section so FilterRoutingOk protects dry voices
                        // without stripping chips whose 3 voices all carry filtered melody.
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
                                    int pInstId = (pe.RawDrumNote is { } dn && percInstMap is not null && percInstMap.TryGetValue(dn, out int mappedP))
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

                // 3-point bridge smoothing on short interior sections (<= 64 rows)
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
                        {
                            chipFt[sMid] = fp;
                        }
                    }
                }

                // Emit explicit 0x90 0x00 FTBL bypass for any active section on this chip that has no filter
                // while at least one other section on this chip uses a filter.
                bool anyFilteredOnChip = chipFt.Values.Any(ptr => FilterMaskAndCoherencePrimitives.IsActiveFilterPtr(tables, ptr));
                if (anyFilteredOnChip)
                {
                    int bypassPtr = emitter.AppendFilterBypass(tables);
                    foreach (int secId in activeChipSecs)
                    {
                        if (!chipFt.TryGetValue(secId, out int ptr) || ptr <= 0)
                        {
                            chipFt[secId] = bypassPtr;
                        }
                    }
                }
            }
        }

        Dictionary<int, int>? sectionFtPtrs = existingSectionFtPtrs is not null
            ? new Dictionary<int, int>(existingSectionFtPtrs)
            : null;
        if (sectionFtPtrsByChip.TryGetValue(0, out var chip0Ft) && chip0Ft.Count > 0)
        {
            sectionFtPtrs ??= [];
            foreach (var kv in chip0Ft)
                sectionFtPtrs[kv.Key] = kv.Value;
        }

        // 2.5 Unnormalized SF2-to-SID track loudness calibration (AD/SR hardware shaping for quiet tracks
        // including slow-decay pads like AD=9E and BaseS==0 plucks — never smearing pluck Attack).
        if (canMeasureNativeLufs && eventInstMap.Count > 0 && request.ActiveCleanEvents.Count > 0
            && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            CalibrateTrackLoudnessAgainstSf2(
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
                BuildProgKey);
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
                bool is6581 = effectiveChipModels[cIdx].Contains("6581", StringComparison.OrdinalIgnoreCase);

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
                catch
                {
                    // Keep existing LUFS profile if native measurement fails.
                }
            }
        }

        bool hasAnyFt = sectionFtPtrsByChip.Values.Any(d => d.Count > 0);
        return new SidFontPostOptimizeOutput(
            ChipAffinityMap: chipAffinity is { Count: > 0 } ? chipAffinity : null,
            SectionFtPtrs: sectionFtPtrs is { Count: > 0 } ? sectionFtPtrs : null,
            SectionFtPtrsByChip: hasAnyFt ? sectionFtPtrsByChip : null);
    }

    /// <summary>
    /// Calibrates exported melodic SID instruments against true UNNORMALIZED SoundFont track loudness
    /// (preserving intrinsic SF2 preset gain + MIDI Velocity, CC7, and CC11).
    /// Applies hardware-accurate attenuation when a track's SID output exceeds its SF2 balance by &gt; 2.5 dB:
    /// scales 4-bit Sustain (<c>S</c>), shortens slow Decay (<c>D &gt;= 6</c>) so pads actually leave the
    /// <c>0xFF</c> Attack peak, and shortens <c>D</c> on <c>BaseS == 0</c> plucks without smearing Attack.
    /// </summary>
    internal static void CalibrateTrackLoudnessAgainstSf2(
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
        IReadOnlyDictionary<(int ChipIdx, int Row), byte>? chipMasterVolTimeline = null)
    {
        if (string.IsNullOrWhiteSpace(sf2Path) || !File.Exists(sf2Path) || melodicEvents.Count == 0)
            return;

        const uint ProbeSr = 22050;
        var trackSf2Lufs = new Dictionary<int, double>();
        var trackSidLufs = new Dictionary<int, double>();
        var trackProbeCtx = new Dictionary<int, (int Pitch, float Gate, float Dyn, bool Is6581)>();
        var instOwnerTracks = new Dictionary<int, HashSet<int>>();
        var trackDominantInst = new Dictionary<int, int>();

        // Pre-index $D418 master volume changes per chip so tracks already attenuated on low-$D418 chips
        // are not double-attenuated via Sustain/Decay.
        Dictionary<int, List<(int Row, byte Vol)>>? masterVolByChip = null;
        if (chipMasterVolTimeline is { Count: > 0 })
        {
            masterVolByChip = new Dictionary<int, List<(int Row, byte Vol)>>();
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
        }

        byte ResolveMasterVolAtRow(int chipIdx, int row)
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
            }
            if (instCounts.Count == 0)
                continue;

            int domInstId = instCounts.OrderByDescending(kv => kv.Value).First().Key;
            trackDominantInst[trk] = domInstId;

            float[] rawSf2 = NativeDsp.RenderSf2ProbeRaw(
                sf2Path, [prog], medPitch, medGate, medGate + 0.25f, ProbeSr, isPerc: false, medVel, medCc7, medCc11);
            if (rawSf2.Length == 0)
                continue;
            double sf2Db = LoudnessProfiler.MeasureNoteEffectiveLufs(rawSf2, ProbeSr);
            if (!double.IsFinite(sf2Db) || sf2Db <= -59.0)
                continue;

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
            bool is6581 = chipModels[chipIdx].Contains("6581", StringComparison.OrdinalIgnoreCase);

            try
            {
                var (genome, filter, _, _) = GenomeTables.ReadGenomeDetailed(instDef, tables, multispeed);
                if (instDef.PrimaryLayerVol is >= 1 and < 15)
                {
                    int bS = (genome.Sr >> 4) & 0x0F;
                    int bR = genome.Sr & 0x0F;
                    if (bS > 0)
                    {
                        int scS = Math.Max(1, Math.Min(bS, (int)(bS * (instDef.PrimaryLayerVol / 15.0) + 0.5)));
                        genome.Sr = (byte)((scS << 4) | bR);
                    }
                }
                // Measure unnormalized SID output at the track's real playback medDyn (>= 0.08) so
                // MIDI Vel/CC7/CC11 scaling already applied by ChannelAllocator is NEVER double-attenuated.
                double sidDb = LoudnessProfiler.MeasureGenomeEffectiveLufs(
                    in genome, in filter, medPitch, medGate, is6581, multispeed, ProbeSr, velocityDyn: medDyn);
                if (double.IsFinite(sidDb) && sidDb > -59.0)
                {
                    if (masterVolByChip is not null)
                    {
                        var vols = evs.Select(e => ResolveMasterVolAtRow(chipIdx, e.R0)).OrderBy(v => v).ToList();
                        byte medMasterVol = vols[vols.Count / 2];
                        if (medMasterVol < 15)
                            sidDb += 20.0 * Math.Log10(medMasterVol / 15.0);
                    }
                    trackSf2Lufs[trk] = sf2Db;
                    trackSidLufs[trk] = sidDb;
                    trackProbeCtx[trk] = (medPitch, medGate, medDyn, is6581);
                }
            }
            catch
            {
                // Skip track if native measurement fails.
            }
        }

        if (trackSf2Lufs.Count < 2)
            return;

        double maxSf2 = trackSf2Lufs.Values.Max();
        // Also sample foreground percussion SF2 level if present so quiet melodic tracks calibrate against
        // drums too when drums are the loudest foreground element in the MIDI.
        if (percEvents is { Count: > 0 })
        {
            var topDrums = percEvents
                .Where(e => (e.RawDrumNote ?? e.Pitch) is >= 35 and <= 81)
                .GroupBy(e => e.RawDrumNote ?? e.Pitch)
                .OrderByDescending(g => g.Count())
                .Take(3);
            foreach (var dg in topDrums)
            {
                var dEvs = dg.ToList();
                int dVel = Math.Clamp(dEvs.Select(e => e.Vel).OrderBy(v => v).ElementAt(dEvs.Count / 2), 1, 127);
                int dCc7 = Math.Clamp(dEvs.Select(e => e.Cc7).OrderBy(v => v).ElementAt(dEvs.Count / 2), 0, 127);
                int dCc11 = Math.Clamp(dEvs.Select(e => e.Cc11).OrderBy(v => v).ElementAt(dEvs.Count / 2), 0, 127);
                float[] rawDrum = NativeDsp.RenderSf2ProbeRaw(
                    sf2Path, [], dg.Key, 0.22f, 0.45f, ProbeSr, isPerc: true, dVel, dCc7, dCc11);
                if (rawDrum.Length > 0)
                {
                    double drumDb = LoudnessProfiler.MeasureNoteEffectiveLufs(rawDrum, ProbeSr);
                    if (double.IsFinite(drumDb) && drumDb > maxSf2)
                        maxSf2 = drumDb;
                }
            }
        }

        // Compute foreground reference (sidDb - sf2Db) across active foreground melodic tracks
        // (within 8 dB of loudest track in SF2). Because SID cannot boost above BaseS=15, anchor to
        // the quietest foreground melodic offset (bounded to 6 dB below the hottest foreground track
        // so one ultra-quiet outlier cannot over-attenuate the entire mix).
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
            return;

        double anchorOffset = Math.Max(fgOffsets.Min(), fgOffsets.Max() - 10.0);
        var trackExcessDb = new Dictionary<int, double>();
        foreach (var (trk, sf2Db) in trackSf2Lufs)
        {
            if (!trackSidLufs.TryGetValue(trk, out double sidDb))
                continue;
            double excess = (sidDb - sf2Db) - anchorOffset;
            trackExcessDb[trk] = Math.Clamp(excess, 0.0, 18.0);
        }

        // Pass 1 (order-independent): aggregate the MINIMUM required attenuation across all owners
        // of every primary instrument, its DryTwin, and its sub-layers (DualLayerInstId / ExtraLayers),
        // along with the governing owner track's probe context for closed-loop verification.
        var minExcessByInstId = new Dictionary<int, double>();
        var probeCtxByInstId = new Dictionary<int, (int Pitch, float Gate, float Dyn, bool Is6581)>();
        void ConstrainInstExcess(int id, double excess, (int Pitch, float Gate, float Dyn, bool Is6581)? ctx)
        {
            if (id < 1 || id > instruments.Count)
                return;
            if (minExcessByInstId.TryGetValue(id, out double cur))
            {
                if (excess < cur)
                {
                    minExcessByInstId[id] = excess;
                    if (ctx is { } c) probeCtxByInstId[id] = c;
                }
            }
            else
            {
                minExcessByInstId[id] = excess;
                if (ctx is { } c) probeCtxByInstId[id] = c;
            }
        }

        foreach (var (instId, owners) in instOwnerTracks)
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

            (int Pitch, float Gate, float Dyn, bool Is6581)? ownerCtx =
                governingTrk >= 0 && trackProbeCtx.TryGetValue(governingTrk, out var foundCtx)
                    ? foundCtx
                    : null;

            ConstrainInstExcess(instId, minExcess, ownerCtx);

            // Propagate constraint deterministically to DryTwin and sub-layers so shared targets
            // take the minimum across all referencing primaries regardless of dictionary iteration order.
            if (dryTwinMap is not null && dryTwinMap.TryGetValue(instId, out var dryFb))
                ConstrainInstExcess(dryFb.DryInstId, minExcess, ownerCtx);

            var primaryIns = instruments[instId - 1];
            if (primaryIns.DualLayerInstId is int dlId && dlId >= 1 && dlId <= instruments.Count)
                ConstrainInstExcess(dlId, minExcess, ownerCtx);
            if (primaryIns.ExtraLayers is { Count: > 0 } extras)
            {
                foreach (var exLayer in extras)
                    ConstrainInstExcess(exLayer.InstId, minExcess, ownerCtx);
            }
        }

        // Pass 2: apply closed-loop hardware-accurate attenuation once per instrument in deterministic ID order.
        foreach (var (instId, attenDb) in minExcessByInstId.OrderBy(kv => kv.Key))
        {
            if (attenDb <= 2.5)
                continue;

            var ins = instruments[instId - 1];
            if (ins.IsAutotunedPerc || ins.IsRingmodModulator)
                continue;

            int baseA = (ins.Ad >> 4) & 0x0F;
            int baseD = ins.Ad & 0x0F;
            int baseS = (ins.Sr >> 4) & 0x0F;
            int baseR = ins.Sr & 0x0F;

            // Measure baseline unnormalized LUFS for closed-loop verification (prevents open-loop over-crushing).
            bool hasClosedLoop = false;
            double baseInstDb = 0.0;
            NativeSidGenome baseGenome = default;
            NativeFilterSpec baseFilter = default;
            (int Pitch, float Gate, float Dyn, bool Is6581) ctx = default;

            double MeasureCandidateDb(int candD, int candS)
            {
                var cg = baseGenome;
                cg.Ad = (byte)((baseA << 4) | candD);
                int effS = (ins.PrimaryLayerVol is >= 1 and < 15 && candS > 0)
                    ? Math.Max(1, Math.Min(candS, (int)(candS * (ins.PrimaryLayerVol / 15.0) + 0.5)))
                    : candS;
                cg.Sr = (byte)((effS << 4) | baseR);
                return LoudnessProfiler.MeasureGenomeEffectiveLufs(
                    in cg, in baseFilter, ctx.Pitch, ctx.Gate, ctx.Is6581, multispeed, ProbeSr, velocityDyn: ctx.Dyn);
            }

            if (probeCtxByInstId.TryGetValue(instId, out ctx))
            {
                try
                {
                    var (g0, f0, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables, multispeed);
                    baseGenome = g0;
                    baseFilter = f0;
                    baseInstDb = MeasureCandidateDb(baseD, baseS);
                    hasClosedLoop = double.IsFinite(baseInstDb) && baseInstDb > -59.0;
                }
                catch
                {
                    hasClosedLoop = false;
                }
            }

            double MeasureCandidateDropDb(int candD, int candS)
            {
                double cDb = MeasureCandidateDb(candD, candS);
                return double.IsFinite(cDb) ? baseInstDb - cDb : 0.0;
            }

            if (baseS >= 2)
            {
                double gain = Math.Pow(10.0, -attenDb / 20.0);
                int targetS = Math.Clamp((int)Math.Round(baseS * gain), 1, baseS);
                // Protect fast-attack sustained melodies (A==0, BaseS>=4) against turning into 0xFF-peak clicks
                // unless closed-loop measurement confirms the full drop is still required.
                if (baseA == 0 && baseS >= 4)
                    targetS = Math.Max(targetS, Math.Max(2, (int)Math.Ceiling(baseS * 0.35)));
                int targetD = baseD;
                if (targetS < baseS && baseD >= 6)
                {
                    int dDrop = Math.Clamp((int)Math.Round(attenDb / 1.8), 1, Math.Max(1, baseD - 3));
                    targetD = Math.Max(3, baseD - dDrop);
                }

                if (hasClosedLoop && (targetS < baseS || targetD < baseD))
                {
                    double dropDb = MeasureCandidateDropDb(targetD, targetS);
                    // Relax if open-loop S+D drop overshot target attenDb by > 1.5 dB.
                    while (dropDb > attenDb + 1.5 && (targetS < baseS || targetD < baseD))
                    {
                        int nextS = targetS < baseS ? targetS + 1 : targetS;
                        int nextD = (nextS == targetS && targetD < baseD) ? targetD + 1 : targetD;
                        double nextDrop = MeasureCandidateDropDb(nextD, nextS);
                        if (Math.Abs(nextDrop - attenDb) <= Math.Abs(dropDb - attenDb))
                        {
                            targetS = nextS;
                            targetD = nextD;
                            dropDb = nextDrop;
                        }
                        else
                        {
                            break;
                        }
                    }
                    // If fast-attack floor left significant uncalibrated excess (> 3 dB), step S down gently.
                    while (dropDb < attenDb - 3.0 && targetS > 1)
                    {
                        int nextS = targetS - 1;
                        double nextDrop = MeasureCandidateDropDb(targetD, nextS);
                        if (nextDrop <= attenDb + 1.5)
                        {
                            targetS = nextS;
                            dropDb = nextDrop;
                        }
                        else
                        {
                            break;
                        }
                    }
                }

                if (targetS < baseS)
                    ins.Sr = (byte)((targetS << 4) | baseR);
                if (targetD < baseD)
                    ins.Ad = (byte)((baseA << 4) | targetD);
            }
            else if (baseD >= 5)
            {
                // BaseS == 0 (AD pluck) or BaseS == 1 (already minimum non-zero sustain):
                // shorten Decay proportionally while NEVER raising Attack (preserves transient).
                int dDrop = Math.Clamp((int)Math.Round(attenDb / 3.5), 1, Math.Max(1, baseD - 3));
                int targetD = Math.Max(3, baseD - dDrop);
                if (hasClosedLoop && targetD < baseD)
                {
                    double dropDb = MeasureCandidateDropDb(targetD, baseS);
                    while (dropDb > attenDb + 1.5 && targetD < baseD)
                    {
                        int nextD = targetD + 1;
                        double nextDrop = MeasureCandidateDropDb(nextD, baseS);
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
                }
                if (targetD < baseD)
                    ins.Ad = (byte)((baseA << 4) | targetD);
            }
        }
    }

    internal static string BuildProgKey(QuantizedEvent ev) =>
        ev.Progs.Count > 0 ? string.Join(",", ev.Progs.OrderBy(p => p)) : $"p{ev.Prog}:t{ev.Trk}";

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
