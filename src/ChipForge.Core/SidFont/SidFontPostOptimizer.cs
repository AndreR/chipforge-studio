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
        IReadOnlyDictionary<int, int>? percInstMap = null)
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
                        if (inst.IsPerNoteFilter && IsActiveFilterPtr(tables, ftPtr))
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
                                bestFt = CloneMaskedFilterProgram(tables, bestFt, 0x03, maskedFpCache);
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
                    if (IsActiveFilterPtr(tables, fp) && fp == fn && fm != fp)
                    {
                        bool canBridge = fm > 0
                            ? IsActiveFilterPtr(tables, fm) && AreFilterPtrsCompatible(tables, fp, fm)
                            : secFilteredPtrs.TryGetValue(sMid, out var midPtrs) && midPtrs.Any(p => AreFilterPtrsCompatible(tables, fp, p));
                        if (canBridge)
                        {
                            chipFt[sMid] = fp;
                        }
                    }
                }

                // Emit explicit 0x90 0x00 FTBL bypass for any active section on this chip that has no filter
                // while at least one other section on this chip uses a filter.
                bool anyFilteredOnChip = chipFt.Values.Any(ptr => IsActiveFilterPtr(tables, ptr));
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

    internal static string BuildProgKey(QuantizedEvent ev) =>
        ev.Progs.Count > 0 ? string.Join(",", ev.Progs.OrderBy(p => p)) : $"p{ev.Prog}:t{ev.Trk}";

    private static int CloneMaskedFilterProgram(
        SongTables tables,
        int baseFp,
        byte targetMask,
        Dictionary<(int BaseFp, byte Mask), int> cache)
    {
        if (baseFp < 1 || baseFp > tables.FtL.Count)
            return baseFp;
        byte headerL = tables.FtL[baseFp - 1];
        if (headerL < 0x80 || headerL == Gt2Constants.TableEndJump)
            return baseFp;
        byte cleanMask = (byte)(targetMask & 0x07);
        byte curResMask = tables.FtR[baseFp - 1];
        if ((curResMask & 0x07) == cleanMask)
            return baseFp;

        var cacheKey = (baseFp, cleanMask);
        if (cache.TryGetValue(cacheKey, out int cachedFp))
            return cachedFp;

        int origCount = tables.FtL.Count;
        int endIdx = baseFp;
        bool foundEndJump = false;
        while (endIdx < origCount)
        {
            if (tables.FtL[endIdx] == Gt2Constants.TableEndJump)
            {
                foundEndJump = true;
                break;
            }
            endIdx++;
        }

        int newFp = origCount + 1;
        int bodyCount = foundEndJump ? (endIdx - baseFp + 1) : (origCount - baseFp);
        int end1Based = baseFp + bodyCount;
        tables.FtL.Add(headerL);
        tables.FtR.Add((byte)((curResMask & 0xF8) | cleanMask));

        int copyEnd = foundEndJump ? endIdx : (origCount - 1);
        for (int nxtI = baseFp; nxtI <= copyEnd; nxtI++)
        {
            byte flC = tables.FtL[nxtI];
            byte frC = tables.FtR[nxtI];
            if (flC == Gt2Constants.TableEndJump)
            {
                int symTarget = tables.GetFtJumpTarget(nxtI + 1);
                if (symTarget >= baseFp && symTarget <= end1Based)
                    symTarget = newFp + (symTarget - baseFp);
                tables.AppendFtJump(symTarget);
                continue;
            }
            if (flC >= 0x80)
                frC = (byte)((frC & 0xF8) | cleanMask);
            tables.FtL.Add(flC);
            tables.FtR.Add(frC);
        }
        if (!foundEndJump)
            tables.AppendFtJump(0);
        cache[cacheKey] = newFp;
        return newFp;
    }

    private static bool IsActiveFilterPtr(SongTables tables, int ftPtr)
    {
        if (ftPtr < 1 || ftPtr > tables.FtL.Count)
            return false;
        byte cmd = tables.FtL[ftPtr - 1];
        if (cmd < 0x80 || cmd == Gt2Constants.TableEndJump)
            return false;
        return (tables.FtR[ftPtr - 1] & 0x07) != 0;
    }

    private static bool AreFilterPtrsCompatible(SongTables tables, int ptrA, int ptrB)
    {
        if (!IsActiveFilterPtr(tables, ptrA) || !IsActiveFilterPtr(tables, ptrB))
            return false;
        byte modeA = (byte)(tables.FtL[ptrA - 1] & 0x70);
        byte modeB = (byte)(tables.FtL[ptrB - 1] & 0x70);
        if (modeA != modeB)
            return false;
        byte maskA = (byte)(tables.FtR[ptrA - 1] & 0x07);
        byte maskB = (byte)(tables.FtR[ptrB - 1] & 0x07);
        if (maskA != maskB)
            return false;
        if (ptrA < tables.FtL.Count && tables.FtL[ptrA] < 0x80
            && ptrB < tables.FtL.Count && tables.FtL[ptrB] < 0x80)
        {
            if (Math.Abs(tables.FtR[ptrA] - tables.FtR[ptrB]) > 0x20)
                return false;
        }
        return true;
    }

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
