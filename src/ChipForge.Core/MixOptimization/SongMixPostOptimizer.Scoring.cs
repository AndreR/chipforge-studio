using System.Globalization;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

public static partial class SongMixPostOptimizer
{
    internal static Dictionary<int, HashSet<int>> BuildInstrumentPhraseMap(
        IReadOnlyList<MusicalPhrase> phrases,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        IReadOnlyDictionary<int, int>? percInstMap = null,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback>? baselineDryTwinMap = null)
    {
        var map = new Dictionary<int, HashSet<int>>();
        void Record(int iid, int pIdx)
        {
            if (iid < 1 || iid > instruments.Count)
                return;
            if (!map.TryGetValue(iid, out var set))
            {
                set = [];
                map[iid] = set;
            }
            if (pIdx >= 0)
                set.Add(pIdx);
        }

        foreach (var p in phrases)
        {
            foreach (var ev in p.Events)
            {
                if (ev.R0 < p.StartRow || ev.R0 >= p.EndRow)
                    continue;
                if (!eventInstMap.TryGetValue(ev.Id, out int iid) || iid < 1 || iid > instruments.Count)
                    continue;
                Record(iid, p.Index);
                var ins = instruments[iid - 1];
                if (ins.DualLayerInstId > 0)
                    Record(ins.DualLayerInstId, p.Index);
                if (ins.DrumLayerInstId > 0)
                    Record(ins.DrumLayerInstId, p.Index);
                if (ins.ExtraLayers is { Count: > 0 } extras)
                {
                    foreach (var sp in extras)
                        Record(sp.InstId, p.Index);
                }
                if (dryTwinMap.TryGetValue(iid, out var dt))
                    Record(dt.DryInstId, p.Index);
            }
        }

        // Reserve active percussion instrument IDs (plus any sub-layers & dry twins) in the 63-slot budget
        // so melodic per-phrase cloning cannot push total post-pruner instruments past Gt2Constants.MaxInstruments.
        if (percInstMap is not null)
        {
            foreach (int pid in percInstMap.Values)
            {
                if (pid < 1 || pid > instruments.Count)
                    continue;
                Record(pid, -1);
                var pIns = instruments[pid - 1];
                if (pIns.DualLayerInstId > 0)
                    Record(pIns.DualLayerInstId, -1);
                if (pIns.DrumLayerInstId > 0)
                    Record(pIns.DrumLayerInstId, -1);
                if (pIns.ExtraLayers is { Count: > 0 } pExtras)
                {
                    foreach (var sp in pExtras)
                        Record(sp.InstId, -1);
                }
                if (dryTwinMap.TryGetValue(pid, out var pDt))
                    Record(pDt.DryInstId, -1);
                if (baselineDryTwinMap is not null && baselineDryTwinMap.TryGetValue(pid, out var bpDt))
                    Record(bpDt.DryInstId, -1);
            }
        }

        return map;
    }

    internal static int CloneInstrumentForPhrase(
        int origId,
        int trackIndex,
        int chipIdx,
        MusicalPhrase phrase,
        List<InstrumentDef> instruments,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<int, HashSet<int>> instPhrases,
        int maxInstruments = byte.MaxValue)
    {
        if (origId < 1 || origId > instruments.Count
            || instPhrases.Count >= maxInstruments
            || instruments.Count >= byte.MaxValue)
        {
            return 0;
        }

        var origInst = instruments[origId - 1];
        var clone = origInst.Clone();
        clone.Id = instruments.Count + 1;
        clone.AutoVariantRule = null;
        clone.BakedFromInstId = origInst.BakedFromInstId > 0 ? origInst.BakedFromInstId : origInst.Id;
        instruments.Add(clone);
        instToTrack[clone.Id] = trackIndex;
        instToChip[clone.Id] = chipIdx;

        if (dryTwinMap.TryGetValue(origId, out var origDryFb))
            dryTwinMap[clone.Id] = origDryFb;

        bool origStillUsedInPhrase = false;
        foreach (var ev in phrase.Events)
        {
            if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
            {
                if (ev.Trk == trackIndex && curEvInst == origId)
                    eventInstMap[ev.Id] = clone.Id;
                else if (curEvInst == origId)
                    origStillUsedInPhrase = true;
            }
        }

        if (!origStillUsedInPhrase && instPhrases.TryGetValue(origId, out var usedSet))
            usedSet.Remove(phrase.Index);
        instPhrases[clone.Id] = [phrase.Index];
        return clone.Id;
    }

    private static bool TryPrepareMutableInstrumentForPhrase(
        PolyVoiceState v,
        int chipIdx,
        MusicalPhrase phrase,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyList<PolyVoiceState> voices,
        in NativeSidGenome origGenome,
        in NativeFilterSpec origFilter,
        in NativeSidGenome candGenome,
        in NativeFilterSpec candFilter,
        double curPhraseGain,
        MixOptimizationRequest request,
        List<InstrumentDef> instruments,
        Dictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        Dictionary<int, int> instToTrack,
        Dictionary<int, int> instToChip,
        Dictionary<int, int> eventInstMap,
        Dictionary<int, HashSet<int>> instPhrases,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache)
    {
        if (!instPhrases.TryGetValue(v.InstId, out var usedSet) || usedSet.Count <= 1)
            return true;

        // Case A: Within byte-indexed instrument budget (TablePruner compacts >63 at .sng export) -> clone instrument for this phrase so sibling phrases stay untouched.
        if (v.LayerIndex == 0)
        {
            int origId = v.InstId;
            bool directInPhrase = false;
            int dryParentId = 0;
            foreach (var ev in phrase.Events)
            {
                if (ev.Trk == v.TrackIndex
                    && ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                    && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                {
                    if (curEvInst == origId)
                    {
                        directInPhrase = true;
                        break;
                    }
                    if (dryTwinMap.TryGetValue(curEvInst, out var dt) && dt.DryInstId == origId)
                        dryParentId = curEvInst;
                }
            }

            // Allow phrase clones up to byte.MaxValue; TablePruner compacts >63 at .sng export.
            const int stageC2CloneCeiling = byte.MaxValue;
            if (directInPhrase
                && instPhrases.Count < stageC2CloneCeiling
                && instruments.Count < byte.MaxValue)
            {
                int cloneId = CloneInstrumentForPhrase(
                    origId, v.TrackIndex, chipIdx, phrase,
                    instruments, dryTwinMap, instToTrack, instToChip, eventInstMap, instPhrases,
                    maxInstruments: stageC2CloneCeiling);
                if (cloneId > 0)
                {
                    v.Inst = instruments[cloneId - 1];
                    v.InstId = cloneId;
                    return true;
                }
            }

            if (!directInPhrase && dryParentId >= 1 && dryParentId <= instruments.Count
                && dryTwinMap.TryGetValue(dryParentId, out var dryFb))
            {
                bool parentShared = instPhrases.TryGetValue(dryParentId, out var parentSet) && parentSet.Count > 1;
                int slotsNeeded = parentShared ? 2 : 1;
                if (instPhrases.Count + slotsNeeded <= stageC2CloneCeiling
                    && instruments.Count + slotsNeeded <= byte.MaxValue)
                {
                    int targetParentId = dryParentId;
                    if (parentShared)
                    {
                        var origParent = instruments[dryParentId - 1];
                        var pClone = origParent.Clone();
                        pClone.Id = instruments.Count + 1;
                        pClone.AutoVariantRule = null;
                        pClone.BakedFromInstId = origParent.BakedFromInstId > 0 ? origParent.BakedFromInstId : origParent.Id;
                        instruments.Add(pClone);
                        instToTrack[pClone.Id] = v.TrackIndex;
                        instToChip[pClone.Id] = instToChip.GetValueOrDefault(dryParentId, chipIdx);
                        bool parentStillUsedInPhrase = false;
                        foreach (var ev in phrase.Events)
                        {
                            if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                                && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                            {
                                if (ev.Trk == v.TrackIndex && curEvInst == dryParentId)
                                    eventInstMap[ev.Id] = pClone.Id;
                                else if (curEvInst == dryParentId)
                                    parentStillUsedInPhrase = true;
                            }
                        }
                        if (!parentStillUsedInPhrase)
                            parentSet!.Remove(phrase.Index);
                        instPhrases[pClone.Id] = [phrase.Index];
                        targetParentId = pClone.Id;
                        foreach (var ov in voices)
                        {
                            if (ov.TrackIndex == v.TrackIndex && ov.InstId == dryParentId)
                            {
                                ov.Inst = pClone;
                                ov.InstId = pClone.Id;
                            }
                        }
                    }

                    var origDry = v.Inst;
                    var dryClone = origDry.Clone();
                    dryClone.Id = instruments.Count + 1;
                    dryClone.AutoVariantRule = null;
                    dryClone.BakedFromInstId = origDry.BakedFromInstId > 0 ? origDry.BakedFromInstId : origDry.Id;
                    instruments.Add(dryClone);
                    instToTrack[dryClone.Id] = v.TrackIndex;
                    instToChip[dryClone.Id] = chipIdx;
                    dryTwinMap[targetParentId] = dryFb with { DryInstId = dryClone.Id };

                    bool origDryStillUsedInPhrase = false;
                    foreach (var ev in phrase.Events)
                    {
                        if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                            && eventInstMap.TryGetValue(ev.Id, out int curEvInst)
                            && (curEvInst == origId
                                || (curEvInst != targetParentId
                                    && dryTwinMap.TryGetValue(curEvInst, out var otherDt)
                                    && otherDt.DryInstId == origId)))
                        {
                            origDryStillUsedInPhrase = true;
                            break;
                        }
                    }
                    if (!origDryStillUsedInPhrase)
                        usedSet.Remove(phrase.Index);
                    instPhrases[dryClone.Id] = [phrase.Index];
                    v.Inst = dryClone;
                    v.InstId = dryClone.Id;
                    return true;
                }
            }
        }

        if (v.LayerIndex > 0)
        {
            var repEv = phrase.Events.FirstOrDefault(e => e.Trk == v.TrackIndex && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                ?? phrase.Events.FirstOrDefault(e => e.Trk == v.TrackIndex);
            if (repEv is not null
                && eventInstMap.TryGetValue(repEv.Id, out int parentId)
                && parentId >= 1 && parentId <= instruments.Count)
            {
                var parentInst = instruments[parentId - 1];
                int extraIdx = v.LayerIndex - 1;
                if (parentInst.ExtraLayers is { Count: > 0 } extras && extraIdx < extras.Count)
                {
                    bool parentShared = instPhrases.TryGetValue(parentId, out var parentSet) && parentSet.Count > 1;
                    int slotsNeeded = parentShared ? 2 : 1;
                    if (instPhrases.Count + slotsNeeded <= byte.MaxValue
                        && instruments.Count + slotsNeeded <= byte.MaxValue)
                    {
                        var targetParent = parentInst;
                        if (parentShared)
                        {
                            var pClone = parentInst.Clone();
                            pClone.Id = instruments.Count + 1;
                            pClone.AutoVariantRule = null;
                            pClone.BakedFromInstId = parentInst.BakedFromInstId > 0 ? parentInst.BakedFromInstId : parentInst.Id;
                            instruments.Add(pClone);
                            instToTrack[pClone.Id] = v.TrackIndex;
                            instToChip[pClone.Id] = instToChip.GetValueOrDefault(parentId, chipIdx);
                            if (dryTwinMap.TryGetValue(parentId, out var origParentDryFb))
                                dryTwinMap[pClone.Id] = origParentDryFb;
                            bool parentStillUsedInPhrase = false;
                            foreach (var ev in phrase.Events)
                            {
                                if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                                    && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                                {
                                    if (ev.Trk == v.TrackIndex && curEvInst == parentId)
                                        eventInstMap[ev.Id] = pClone.Id;
                                    else if (curEvInst == parentId)
                                        parentStillUsedInPhrase = true;
                                }
                            }
                            if (!parentStillUsedInPhrase)
                                parentSet!.Remove(phrase.Index);
                            instPhrases[pClone.Id] = [phrase.Index];
                            foreach (var pv in voices)
                            {
                                if (pv.TrackIndex == v.TrackIndex && pv.LayerIndex == 0 && pv.InstId == parentId)
                                {
                                    pv.Inst = pClone;
                                    pv.InstId = pClone.Id;
                                }
                            }
                            targetParent = pClone;
                        }

                        var origSub = v.Inst;
                        var subClone = origSub.Clone();
                        subClone.Id = instruments.Count + 1;
                        subClone.AutoVariantRule = null;
                        subClone.BakedFromInstId = origSub.BakedFromInstId > 0 ? origSub.BakedFromInstId : origSub.Id;
                        instruments.Add(subClone);
                        instToTrack[subClone.Id] = v.TrackIndex;
                        instToChip[subClone.Id] = chipIdx;

                        var newExtras = targetParent.ExtraLayers!;
                        newExtras[extraIdx] = newExtras[extraIdx] with { InstId = subClone.Id };
                        if (extraIdx == 0)
                            targetParent.DualLayerInstId = subClone.Id;

                        bool origSubStillUsedInPhrase = false;
                        foreach (var ev in phrase.Events)
                        {
                            if (ev.R0 >= phrase.StartRow && ev.R0 < phrase.EndRow
                                && eventInstMap.TryGetValue(ev.Id, out int curEvInst))
                            {
                                if (curEvInst == origSub.Id)
                                {
                                    origSubStillUsedInPhrase = true;
                                    break;
                                }
                                if (curEvInst >= 1 && curEvInst <= instruments.Count)
                                {
                                    var pDef = instruments[curEvInst - 1];
                                    if (pDef.DrumLayerInstId == origSub.Id
                                        || pDef.DualLayerInstId == origSub.Id
                                        || (pDef.ExtraLayers is { Count: > 0 } pExtras && pExtras.Any(ex => ex.InstId == origSub.Id)))
                                    {
                                        origSubStillUsedInPhrase = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (!origSubStillUsedInPhrase)
                            usedSet.Remove(phrase.Index);
                        instPhrases[subClone.Id] = [phrase.Index];
                        v.Inst = subClone;
                        v.InstId = subClone.Id;
                        return true;
                    }
                }
            }
        }

        // Case B: 63-instrument budget full -> accept global mutation ONLY if representative sibling sample shows positive net gain.
        return ShouldAcceptGlobalMutationAcrossPhrases(
            v.InstId,
            v.Prominence,
            phrase,
            phrases,
            trellis,
            usedSet,
            in origGenome,
            in origFilter,
            in candGenome,
            in candFilter,
            curPhraseGain,
            request,
            instruments,
            dryTwinMap,
            eventInstMap,
            chipModels,
            multispeed,
            secPerRow,
            sampleRate,
            probeCache);
    }

    private static bool ShouldAcceptGlobalMutationAcrossPhrases(
        int instId,
        double curProminence,
        MusicalPhrase curPhrase,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        HashSet<int> usedPhraseIndices,
        in NativeSidGenome origGenome,
        in NativeFilterSpec origFilter,
        in NativeSidGenome candGenome,
        in NativeFilterSpec candFilter,
        double curPhraseGain,
        MixOptimizationRequest request,
        IReadOnlyList<InstrumentDef> instruments,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        IReadOnlyDictionary<int, int> eventInstMap,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache)
    {
        var siblingIndices = usedPhraseIndices
            .Where(pIdx => pIdx != curPhrase.Index && pIdx >= 0 && pIdx < phrases.Count)
            .OrderBy(pIdx => pIdx)
            .ToList();
        if (siblingIndices.Count == 0)
            return curPhraseGain > 0.0;

        var sampledSibs = new List<int>(4);
        if (siblingIndices.Count <= 4)
        {
            sampledSibs.AddRange(siblingIndices);
        }
        else
        {
            for (int k = 0; k < 4; k++)
            {
                int idx = siblingIndices[(int)Math.Round(k * (siblingIndices.Count - 1) / 3.0)];
                if (sampledSibs.Count == 0 || sampledSibs[^1] != idx)
                    sampledSibs.Add(idx);
            }
        }

        double curDurSec = Math.Max(0.05, (curPhrase.EndRow - curPhrase.StartRow) * secPerRow);
        double netGain = curDurSec * curProminence * curPhraseGain;
        double sibScale = (double)siblingIndices.Count / Math.Max(1, sampledSibs.Count);

        foreach (int sibIdx in sampledSibs)
        {
            var sibPhrase = phrases[sibIdx];
            var sibDec = sibIdx < trellis.PhraseDecisions.Count ? trellis.PhraseDecisions[sibIdx] : null;

            foreach (int sTrk in sibPhrase.ActiveTrackIndices)
            {
                var repEv = sibPhrase.Events.FirstOrDefault(e => e.Trk == sTrk && e.R0 >= sibPhrase.StartRow && e.R0 < sibPhrase.EndRow)
                    ?? sibPhrase.Events.FirstOrDefault(e => e.Trk == sTrk);
                if (repEv is null || !eventInstMap.TryGetValue(repEv.Id, out int primaryId) || primaryId < 1 || primaryId > instruments.Count)
                    continue;

                bool matchedDryTwin = false;
                int matchedLayer = -1;
                if (primaryId == instId)
                {
                    matchedLayer = 0;
                }
                else if (dryTwinMap.TryGetValue(primaryId, out var dt) && dt.DryInstId == instId)
                {
                    matchedLayer = 0;
                    matchedDryTwin = true;
                }
                else if (instruments[primaryId - 1].ExtraLayers is { Count: > 0 } extras)
                {
                    for (int ei = 0; ei < extras.Count; ei++)
                    {
                        if (extras[ei].InstId == instId)
                        {
                            matchedLayer = ei + 1;
                            break;
                        }
                    }
                }
                if (matchedLayer < 0)
                    continue;

                if (!sibPhrase.TrackAmbitus.TryGetValue(sTrk, out var sStats))
                    continue;

                int sibChipIdx = 0;
                if (sibDec is not null)
                {
                    if (sibDec.TrackLayerChips.TryGetValue(sTrk, out var lc) && matchedLayer < lc.Length)
                        sibChipIdx = lc[matchedLayer];
                    else
                        sibChipIdx = sibDec.TrackPrimaryChips.GetValueOrDefault(sTrk, 0);
                }
                sibChipIdx = Math.Clamp(sibChipIdx, 0, chipModels.Length - 1);
                bool sibIs6581 = chipModels[sibChipIdx].Contains("6581", StringComparison.OrdinalIgnoreCase);

                var sibOrigF = origFilter;
                var sibNewF = candFilter;
                if (sibDec is not null && sibDec.ChipFilters.TryGetValue(sibChipIdx, out var sibCf))
                {
                    if (!matchedDryTwin && sibCf.Policy == ChipFilterPolicy.SharedCompromise)
                    {
                        var secF = sibCf.FilterSpec;
                        if (secF.FiltEnabled != 0)
                            secF = secF with { FiltVoiceMask = (byte)(secF.FiltVoiceMask | 0x01) };
                        sibOrigF = secF;
                        sibNewF = secF;
                    }
                    else if (!matchedDryTwin
                        && sibCf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                        && sibCf.DryTwinTrackIndices.Contains(sTrk))
                    {
                        continue;
                    }
                }

                if (sibOrigF.FiltEnabled != 0)
                    sibOrigF = sibOrigF with { FiltVoiceMask = (byte)(sibOrigF.FiltVoiceMask | 0x01) };
                if (sibNewF.FiltEnabled != 0)
                    sibNewF = sibNewF with { FiltVoiceMask = (byte)(sibNewF.FiltVoiceMask | 0x01) };

                float sGate = (float)Math.Clamp(sStats.MedianGateSec, 0.20, 0.85);
                int sVel = Math.Clamp(sStats.MedianVel, 1, 127);
                float sDyn = (float)Math.Clamp(sStats.MedianDyn, 0.20, 1.0);
                float[] sRefWav = RenderSf2Cached(
                    request.SoundFontPath!, sStats.DominantProgram, sStats.MedianPitch, sGate, sVel, sStats.IsLegatoDominant, sampleRate, probeCache);
                if (sRefWav.Length == 0)
                    continue;

                var sSample = new NativeNoteSample { MidiPitch = sStats.MedianPitch, GateSec = sGate, VelocityDyn = sDyn };
                float lossBefore = NativeDsp.EvalGenomeLoss(
                    [sRefWav], [sSample], in origGenome, in sibOrigF, sampleRate, sibIs6581, multispeed, 1, (float)request.Brightness);
                float lossAfter = NativeDsp.EvalGenomeLoss(
                    [sRefWav], [sSample], in candGenome, in sibNewF, sampleRate, sibIs6581, multispeed, 1, (float)request.Brightness);

                double sDurSec = Math.Max(0.05, (sibPhrase.EndRow - sibPhrase.StartRow) * secPerRow);
                double sProm = Math.Max(0.05, sibPhrase.TrackProminence.GetValueOrDefault(sTrk, 0.25));
                netGain += sibScale * (sDurSec * sProm) * (lossBefore - lossAfter);
            }
        }

        return netGain > 0.0;
    }

    internal static int ResolveBaselineSectionId(
        int row,
        int barRows,
        IReadOnlyList<(int R0, int R1)>? baselineSections,
        IReadOnlyDictionary<(int SecId, string ProgKey), int>? baseAffinity = null,
        IReadOnlyDictionary<int, Dictionary<int, int>>? baseSecFtByChip = null,
        IReadOnlyDictionary<int, int>? baseSecFt = null)
    {
        if (baselineSections is { Count: > 0 })
        {
            for (int si = 0; si < baselineSections.Count; si++)
            {
                if (row >= baselineSections[si].R0 && row < baselineSections[si].R1)
                    return si;
            }
            int bestIdx = 0;
            int bestDist = int.MaxValue;
            for (int si = 0; si < baselineSections.Count; si++)
            {
                var (r0, r1) = baselineSections[si];
                int dist = row < r0 ? (r0 - row) : (row >= r1 ? (row - r1 + 1) : 0);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = si;
                }
            }
            return bestIdx;
        }

        int baseSecSpan = Math.Max(barRows * 4, 32);
        int maxBaseSec = -1;
        if (baseAffinity is not null)
        {
            foreach (var k in baseAffinity.Keys)
                if (k.SecId > maxBaseSec) maxBaseSec = k.SecId;
        }
        if (baseSecFtByChip is not null)
        {
            foreach (var chipMap in baseSecFtByChip.Values)
                foreach (int secId in chipMap.Keys)
                    if (secId > maxBaseSec) maxBaseSec = secId;
        }
        if (baseSecFt is not null)
        {
            foreach (int secId in baseSecFt.Keys)
                if (secId > maxBaseSec) maxBaseSec = secId;
        }
        if (maxBaseSec < 0)
            maxBaseSec = 7;

        return Math.Clamp(row / baseSecSpan, 0, maxBaseSec);
    }

    private static List<MusicalPhrase> SelectRepresentativePhrases(IReadOnlyList<MusicalPhrase> phrases, int maxCount)
    {
        if (phrases.Count <= maxCount)
            return [.. phrases];

        var selected = new List<MusicalPhrase>(maxCount);
        int denom = Math.Max(1, maxCount - 1);
        for (int k = 0; k < maxCount; k++)
        {
            int idx = (int)Math.Round(k * (phrases.Count - 1.0) / denom);
            var ph = phrases[idx];
            if (selected.Count == 0 || selected[^1].Index != ph.Index)
                selected.Add(ph);
        }
        return selected;
    }

    private static MixScoreBreakdown ComputeNormalizedMixScore(
        MixOptimizationRequest request,
        IReadOnlyList<MusicalPhrase> phrases,
        ArrangementTrellisResult trellis,
        IReadOnlyDictionary<int, TrackAmbitusAnalysis> analysisByTrack,
        bool useBaselineArrangement,
        IReadOnlyList<InstrumentDef> optimizedInstruments,
        SongTables optimizedTables,
        IReadOnlyDictionary<int, int> optimizedEventInstMap,
        IReadOnlyDictionary<int, Stage3Fx.DryTwinFallback> dryTwinMap,
        IReadOnlyDictionary<int, Dictionary<int, int>> optimizedSectionFtPtrsByChip,
        string[] chipModels,
        int multispeed,
        double secPerRow,
        uint sampleRate,
        Dictionary<Sf2ProbeKey, float[]> probeCache,
        bool useBaselineInstruments = true,
        IReadOnlyDictionary<(int ChipIdx, int Row), byte>? overrideMasterVolTimeline = null)
    {
        if (phrases.Count == 0 || string.IsNullOrWhiteSpace(request.SoundFontPath))
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        var evalPhrases = SelectRepresentativePhrases(phrases, 8);
        bool hasMixedChipModels = chipModels.Any(m => m.Contains("6581", StringComparison.OrdinalIgnoreCase))
            && chipModels.Any(m => !m.Contains("6581", StringComparison.OrdinalIgnoreCase));
        float cal8580RelTo6581 = (float)Math.Pow(
            10.0,
            (LoudnessProfiler.CalibrationOffset8580Db - LoudnessProfiler.CalibrationOffset6581Db) / 20.0);

        double sumChroma = 0.0;
        double sumMultiBand = 0.0;
        double sumErb2d = 0.0;
        double sumLeadAccomp = 0.0;
        double sumDcPeak = 0.0;
        double weightSum = 0.0;

        for (int ei = 0; ei < evalPhrases.Count; ei++)
        {
            var phrase = evalPhrases[ei];
            if (phrase.ActiveTrackIndices.Count == 0)
                continue;

            int leadTrack = phrase.ActiveTrackIndices
                .OrderByDescending(t => phrase.TrackAmbitus.TryGetValue(t, out var st) && st.IsMelodyRole ? 1 : 0)
                .ThenByDescending(t => phrase.TrackProminence.GetValueOrDefault(t, 0.0))
                .ThenBy(t => t)
                .First();

            var refTrackWavs = new Dictionary<int, float[]>(phrase.ActiveTrackIndices.Count);
            foreach (int trk in phrase.ActiveTrackIndices)
            {
                if (!phrase.TrackAmbitus.TryGetValue(trk, out var stats))
                    continue;
                float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
                int vel = Math.Clamp(stats.MedianVel, 1, 127);
                int cc7 = Math.Clamp(stats.MedianCc7, 0, 127);
                int cc11 = Math.Clamp(stats.MedianCc11, 0, 127);
                float[] rawRef = NativeDsp.RenderSf2ProbeRaw(
                    request.SoundFontPath!, [stats.DominantProgram], stats.MedianPitch, gate, gate + 0.25f, sampleRate, isPerc: false, vel, cc7, cc11);
                if (rawRef.Length > 0)
                {
                    refTrackWavs[trk] = rawRef;
                }
                else
                {
                    float[] normRef = RenderSf2Cached(
                        request.SoundFontPath!, stats.DominantProgram, stats.MedianPitch, gate, vel, stats.IsLegatoDominant, sampleRate, probeCache);
                    if (normRef.Length == 0)
                        continue;
                    float scale = (float)Math.Clamp((cc7 / 127.0) * (cc11 / 127.0), 0.15, 1.0);
                    var scaled = new float[normRef.Length];
                    for (int i = 0; i < normRef.Length; i++)
                        scaled[i] = normRef[i] * scale;
                    refTrackWavs[trk] = scaled;
                }
            }

            if (refTrackWavs.Count == 0)
                continue;

            int maxLen = refTrackWavs.Values.Max(w => w.Length);
            var refMix = new float[maxLen];
            var refLead = new float[maxLen];
            foreach (var (trk, wav) in refTrackWavs)
            {
                AccumulateMono(refMix, wav, 1.0f);
                if (trk == leadTrack)
                    AccumulateMono(refLead, wav, 1.0f);
            }

            var sidMix = new float[maxLen];
            var sidLead = new float[maxLen];

            var dec = phrase.Index >= 0 && phrase.Index < trellis.PhraseDecisions.Count
                ? trellis.PhraseDecisions[phrase.Index]
                : null;

            if (useBaselineArrangement)
            {
                var baseInstruments = useBaselineInstruments ? request.Instruments : optimizedInstruments;
                var baseTables = useBaselineInstruments ? request.Tables : optimizedTables;
                var baseEvMap = request.BaselineAutotuneResult?.EventInstMap;
                var baseAffinity = request.BaselineAutotuneResult?.ChipAffinityMap;
                var baseVolTimeline = overrideMasterVolTimeline ?? request.BaselineAutotuneResult?.ChipMasterVolTimeline;
                var baseSecFtByChip = request.BaselineAutotuneResult?.SectionFtPtrsByChip;
                var baseSecFt = request.BaselineAutotuneResult?.SectionFtPtrs;
                var baseDryTwinIds = request.BaselineAutotuneResult?.DryTwinMap is { Count: > 0 } baseDtMap
                    ? new HashSet<int>(baseDtMap.Values.Select(v => v.DryInstId))
                    : null;

                int midRow = (phrase.StartRow + phrase.EndRow) / 2;
                int baseSecId = ResolveBaselineSectionId(
                    midRow,
                    request.BarRows,
                    request.BaselineAutotuneResult?.Sections,
                    baseAffinity,
                    baseSecFtByChip,
                    baseSecFt);

                foreach (int trk in phrase.ActiveTrackIndices)
                {
                    if (!phrase.TrackAmbitus.TryGetValue(trk, out var stats))
                        continue;

                    float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
                    float dyn = (float)Math.Clamp(stats.MedianDyn, 0.20, 1.0);

                    var repEv = phrase.Events.FirstOrDefault(e => e.Trk == trk && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                        ?? phrase.Events.FirstOrDefault(e => e.Trk == trk);

                    int baseInstId = 0;
                    if (repEv is not null && baseEvMap is not null && baseEvMap.TryGetValue(repEv.Id, out int mappedId))
                        baseInstId = mappedId;
                    else if (baseInstruments.Count > 0)
                        baseInstId = baseInstruments.FirstOrDefault(i => i.BaseProg == stats.DominantProgram)?.Id ?? 0;

                    if (baseInstId >= 1 && baseInstId <= baseInstruments.Count)
                    {
                        var inst = baseInstruments[baseInstId - 1];
                        int chip0 = 0;
                        if (repEv is not null && baseAffinity is not null)
                        {
                            string disambig = BuildDisambiguatedProgKey(repEv, shared: true);
                            string bKey = BuildBaseProgKey(repEv);
                            chip0 = baseAffinity.TryGetValue((baseSecId, disambig), out int dc)
                                ? dc
                                : baseAffinity.GetValueOrDefault((baseSecId, bKey), 0);
                        }
                        chip0 = Math.Clamp(chip0, 0, chipModels.Length - 1);

                        void RenderBaseLayer(int layerInstId, InstrumentDef layerInst, int layerChip, byte lVol)
                        {
                            bool c6581 = chipModels[layerChip].Contains("6581", StringComparison.OrdinalIgnoreCase);
                            byte chipFlag = c6581 ? (byte)1 : (byte)0;
                            byte masterVol = ResolveTimelineMasterVol(baseVolTimeline, layerChip, phrase.StartRow);
                            float masterGain = Math.Clamp(masterVol, (byte)1, (byte)15) / 15.0f;
                            float calGain = hasMixedChipModels && !c6581 ? cal8580RelTo6581 : 1.0f;
                            bool isExplicitDry = FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(
                                layerInstId, layerInst, origInstFp: null, dryTwinIds: baseDryTwinIds);

                            var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(layerInst, baseTables, multispeed);
                            if (baseSecFtByChip is not null && baseSecFtByChip.TryGetValue(layerChip, out var cSec)
                                && cSec.TryGetValue(baseSecId, out int secFp) && secFp > 0)
                            {
                                var secSpec = ReadFilterFromFtPtr(baseTables, secFp, multispeed);
                                if (secSpec.FiltEnabled != 0 && !isExplicitDry)
                                    f = secSpec;
                            }
                            else if (layerChip == 0 && baseSecFt is not null && baseSecFt.TryGetValue(baseSecId, out int secFp0) && secFp0 > 0)
                            {
                                var secSpec = ReadFilterFromFtPtr(baseTables, secFp0, multispeed);
                                if (secSpec.FiltEnabled != 0 && !isExplicitDry)
                                    f = secSpec;
                            }
                            if (f.FiltEnabled != 0 && !isExplicitDry)
                                f = f with { FiltVoiceMask = (byte)(f.FiltVoiceMask | 0x01) };

                            float[] wav = SynthesizeVoiceMono(in g, in f, stats.MedianPitch, gate, dyn, sampleRate, chipFlag, multispeed, lVol);
                            AccumulateMono(sidMix, wav, masterGain * calGain);
                            if (trk == leadTrack)
                                AccumulateMono(sidLead, wav, masterGain * calGain);
                        }

                        RenderBaseLayer(baseInstId, inst, chip0, Math.Clamp(inst.PrimaryLayerVol, (byte)1, (byte)15));
                        if (inst.ExtraLayers is { Count: > 0 } extras)
                        {
                            foreach (var sp in extras)
                            {
                                if (sp.InstId < 1 || sp.InstId > baseInstruments.Count)
                                    continue;
                                int targetChip = sp.CrossChip
                                    ? (chip0 + Math.Max(1, sp.TargetChipOffset)) % chipModels.Length
                                    : chip0;
                                byte sVol = Math.Clamp(sp.LayerVol > 0 ? sp.LayerVol : baseInstruments[sp.InstId - 1].PrimaryLayerVol, (byte)1, (byte)15);
                                RenderBaseLayer(sp.InstId, baseInstruments[sp.InstId - 1], targetChip, sVol);
                            }
                        }
                    }
                    else if (baseInstruments.Count == 0 && request.SidFontStack is not null)
                    {
                        string cellKey = analysisByTrack.TryGetValue(trk, out var an) ? an.UnifiedCellKey : "mid/long/mid/retrigger";
                        SidFontEntry? entry = analysisByTrack.TryGetValue(trk, out var anEntry) && !string.IsNullOrWhiteSpace(anEntry.SidFontEntryId)
                            ? request.SidFontStack.ResolveById(anEntry.SidFontEntryId, multispeed)?.Entry
                            : null;
                        if (entry is null && SidFontCellKey.TryParse(cellKey, out string r0, out string d0, out string v0, out string a0))
                            entry = request.SidFontStack.ResolveGmProgram(stats.DominantProgram, r0, d0, v0, a0, multispeed)?.Entry;
                        entry ??= request.SidFontStack.ResolveGmProgram(stats.DominantProgram, "mid", "long", "mid", "retrigger", multispeed)?.Entry;

                        if (entry is not null && SidFontCellKey.TryParse(cellKey, out string r, out string d, out string v, out string a))
                        {
                            var cell = SidFontStack.ResolveCell(entry, r, d, v, a)?.Cell;
                            var baseTier = cell?.Tiers.FirstOrDefault(t => string.Equals(t.Kind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase))
                                ?? cell?.Tiers.FirstOrDefault();
                            if (baseTier is { Layers.Count: > 0 })
                            {
                                var layer0 = baseTier.Layers[0];
                                var g = layer0.ResolveGenome();
                                var f = baseTier.NeedsFilter ? layer0.ResolveFilter() : default;
                                if (f.FiltEnabled != 0)
                                    f = f with { FiltVoiceMask = (byte)(f.FiltVoiceMask | 0x01) };
                                bool c6581 = layer0.Chip.Contains("6581", StringComparison.OrdinalIgnoreCase);
                                float calGain = hasMixedChipModels && !c6581 ? cal8580RelTo6581 : 1.0f;
                                float[] wav = SynthesizeVoiceMono(in g, in f, stats.MedianPitch, gate, dyn, sampleRate, c6581 ? (byte)1 : (byte)0, multispeed, layer0.LayerVol);
                                AccumulateMono(sidMix, wav, calGain);
                                if (trk == leadTrack)
                                    AccumulateMono(sidLead, wav, calGain);
                            }
                        }
                    }
                }
            }
            else
            {
                var dryTwinIdSet = new HashSet<int>(dryTwinMap.Values.Select(v => v.DryInstId));
                foreach (int trk in phrase.ActiveTrackIndices)
                {
                    if (!phrase.TrackAmbitus.TryGetValue(trk, out var stats))
                        continue;

                    var repEv = phrase.Events.FirstOrDefault(e => e.Trk == trk && e.R0 >= phrase.StartRow && e.R0 < phrase.EndRow)
                        ?? phrase.Events.FirstOrDefault(e => e.Trk == trk);
                    if (repEv is null || !optimizedEventInstMap.TryGetValue(repEv.Id, out int rawInstId)
                        || rawInstId < 1 || rawInstId > optimizedInstruments.Count)
                    {
                        continue;
                    }

                    int[] layerChips = dec is not null && dec.TrackLayerChips.TryGetValue(trk, out var lc) && lc.Length > 0
                        ? lc
                        : [dec?.TrackPrimaryChips.GetValueOrDefault(trk, 0) ?? 0];

                    float gate = (float)Math.Clamp(stats.MedianGateSec, 0.20, 0.85);
                    float dyn = (float)Math.Clamp(stats.MedianDyn, 0.20, 1.0);

                    int chip0 = Math.Clamp(layerChips[0], 0, chipModels.Length - 1);
                    var rawInst = optimizedInstruments[rawInstId - 1];

                    void RenderOptLayer(int layerInstId, int layerChip, byte lVol, int layerIdx)
                    {
                        var cf = dec is not null && dec.ChipFilters.TryGetValue(layerChip, out var cfDec)
                            ? cfDec
                            : new ChipFilterDecision(ChipFilterPolicy.Bypass, null, default, []);

                        int effId = layerInstId;
                        if (layerIdx == 0
                            && cf.Policy == ChipFilterPolicy.ExclusiveOwnerPlusDryTwins
                            && cf.DryTwinTrackIndices.Contains(trk)
                            && dryTwinMap.TryGetValue(layerInstId, out var dtFb)
                            && dtFb.DryInstId >= 1 && dtFb.DryInstId <= optimizedInstruments.Count)
                        {
                            effId = dtFb.DryInstId;
                        }

                        var layerInst = optimizedInstruments[effId - 1];
                        bool isExplicitDry = FilterMaskAndCoherencePrimitives.IsExplicitlyDryInstrument(
                            effId, layerInst, origInstFp: null, dryTwinIds: dryTwinIdSet);
                        bool c6581 = chipModels[layerChip].Contains("6581", StringComparison.OrdinalIgnoreCase);
                        byte chipFlag = c6581 ? (byte)1 : (byte)0;
                        byte masterVol = overrideMasterVolTimeline is { Count: > 0 }
                            ? ResolveTimelineMasterVol(overrideMasterVolTimeline, layerChip, phrase.StartRow)
                            : (dec?.ChipMasterVols.GetValueOrDefault(layerChip, (byte)15) ?? (byte)15);
                        float masterGain = Math.Clamp(masterVol, (byte)1, (byte)15) / 15.0f;
                        float calGain = hasMixedChipModels && !c6581 ? cal8580RelTo6581 : 1.0f;

                        var (g, f, _, _) = GenomeTables.ReadGenomeDetailed(layerInst, optimizedTables, multispeed);

                        NativeFilterSpec chipSecFilter = default;
                        if (optimizedSectionFtPtrsByChip.TryGetValue(layerChip, out var chipSecMap)
                            && chipSecMap.TryGetValue(phrase.Index, out int secFp) && secFp > 0)
                        {
                            chipSecFilter = ReadFilterFromFtPtr(optimizedTables, secFp, multispeed);
                        }
                        else if (cf.Policy != ChipFilterPolicy.Bypass)
                        {
                            chipSecFilter = cf.FilterSpec;
                        }

                        if (!isExplicitDry && chipSecFilter.FiltEnabled != 0
                            && (cf.Policy is ChipFilterPolicy.SharedCompromise or ChipFilterPolicy.Bypass))
                        {
                            f = chipSecFilter;
                        }
                        if (f.FiltEnabled != 0 && !isExplicitDry)
                            f = f with { FiltVoiceMask = (byte)(f.FiltVoiceMask | 0x01) };

                        float[] wav = SynthesizeVoiceMono(in g, in f, stats.MedianPitch, gate, dyn, sampleRate, chipFlag, multispeed, lVol);
                        AccumulateMono(sidMix, wav, masterGain * calGain);
                        if (trk == leadTrack)
                            AccumulateMono(sidLead, wav, masterGain * calGain);
                    }

                    RenderOptLayer(rawInstId, chip0, Math.Clamp(rawInst.PrimaryLayerVol, (byte)1, (byte)15), 0);
                    if (rawInst.ExtraLayers is { Count: > 0 } extras)
                    {
                        for (int exIdx = 0; exIdx < extras.Count; exIdx++)
                        {
                            var sp = extras[exIdx];
                            if (sp.InstId < 1 || sp.InstId > optimizedInstruments.Count)
                                continue;
                            int targetChip = (exIdx + 1) < layerChips.Length
                                ? Math.Clamp(layerChips[exIdx + 1], 0, chipModels.Length - 1)
                                : (sp.CrossChip ? (chip0 + Math.Max(1, sp.TargetChipOffset)) % chipModels.Length : chip0);
                            byte sVol = Math.Clamp(sp.LayerVol > 0 ? sp.LayerVol : optimizedInstruments[sp.InstId - 1].PrimaryLayerVol, (byte)1, (byte)15);
                            RenderOptLayer(sp.InstId, targetChip, sVol, exIdx + 1);
                        }
                    }
                }
            }

            var phScore = ComputeNormalizedMixScoreFromAudio(refMix, sidMix, refLead, sidLead, (int)sampleRate);
            double w = Math.Max(0.05, (phrase.EndRow - phrase.StartRow) * secPerRow);
            sumChroma += w * phScore.ChromaLoss;
            sumMultiBand += w * phScore.MultiBandSpectralBalanceLoss;
            sumErb2d += w * phScore.Erb2DContrastLoss;
            sumLeadAccomp += w * phScore.LeadAccompSeparationLoss;
            sumDcPeak += w * phScore.RefRelativeDcAndPeakPenalty;
            weightSum += w;
        }

        if (weightSum <= 0.0)
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        double chroma = Math.Clamp(sumChroma / weightSum, 0.0, 1.0);
        double multiBand = Math.Clamp(sumMultiBand / weightSum, 0.0, 1.0);
        double erb2d = Math.Clamp(sumErb2d / weightSum, 0.0, 1.0);
        double leadAccomp = Math.Clamp(sumLeadAccomp / weightSum, 0.0, 1.0);
        double dcPeak = Math.Clamp(sumDcPeak / weightSum, 0.0, 1.0);
        double total = 0.30 * chroma + 0.25 * multiBand + 0.25 * erb2d + 0.15 * leadAccomp + 0.05 * dcPeak;

        return new MixScoreBreakdown(chroma, multiBand, erb2d, leadAccomp, dcPeak, total);
    }

    internal static MixScoreBreakdown ComputeNormalizedMixScoreFromAudio(
        ReadOnlySpan<float> refMono,
        ReadOnlySpan<float> sidMono,
        ReadOnlySpan<float> refLeadMono,
        ReadOnlySpan<float> sidLeadMono,
        int sampleRate)
    {
        if (sampleRate <= 0 || (refMono.IsEmpty && sidMono.IsEmpty))
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        double refRms = CoreAudioMath.ComputeRms(refMono);
        double sidRms = CoreAudioMath.ComputeRms(sidMono);
        if (refRms < 1e-7 && sidRms < 1e-7)
            return new MixScoreBreakdown(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);

        var (refMean, refPeak) = MeasureMeanAndPeak(refMono);
        var (sidMean, sidPeak) = MeasureMeanAndPeak(sidMono);
        double refDcRatio = Math.Abs(refMean) / Math.Max(1e-6, refPeak);
        double sidDcRatio = Math.Abs(sidMean) / Math.Max(1e-6, sidPeak);
        double dcAndPeakPenalty = Math.Min(
            1.0,
            Math.Max(0.0, sidDcRatio - refDcRatio - 0.05) * 3.0
            + Math.Max(0.0, sidPeak - Math.Max(refPeak, 0.90)) * 5.0);

        if (refRms < 1e-7 || sidRms < 1e-7)
        {
            double missTotal = 0.30 + 0.25 + 0.25 + 0.15 + 0.05 * dcAndPeakPenalty;
            return new MixScoreBreakdown(1.0, 1.0, 1.0, 1.0, dcAndPeakPenalty, missTotal);
        }

        int len = Math.Max(refMono.Length, sidMono.Length);
        int fftSize = sampleRate >= 32000 ? 4096 : 2048;
        int halfFft = fftSize / 2;
        int hop = fftSize / 2;

        var frameStarts = new List<int>(64);
        if (len <= fftSize)
        {
            frameStarts.Add(0);
        }
        else
        {
            int rawFrames = (len - fftSize) / hop + 1;
            int step = rawFrames > 64 ? Math.Max(hop, (len - fftSize) / 63) : hop;
            for (int ws = 0; ws + fftSize <= len && frameStarts.Count < 64; ws += step)
                frameStarts.Add(ws);
            if (frameStarts.Count == 0)
                frameStarts.Add(0);
        }

        int numFrames = frameStarts.Count;
        double invRefRms = 1.0 / Math.Max(1e-6, refRms);
        double invSidRms = 1.0 / Math.Max(1e-6, sidRms);

        // Precompute 24 ERB band bin intervals across 50 Hz .. min(10 kHz, 0.45*sr)
        const int numErbBands = 24;
        double erbMin = 21.4 * Math.Log10(1.0 + 0.00437 * 50.0);
        double erbMax = 21.4 * Math.Log10(1.0 + 0.00437 * Math.Min(10000.0, sampleRate * 0.45));
        var erbK0 = new int[numErbBands];
        var erbK1 = new int[numErbBands];
        for (int b = 0; b < numErbBands; b++)
        {
            double eLo = erbMin + (erbMax - erbMin) * b / numErbBands;
            double eHi = erbMin + (erbMax - erbMin) * (b + 1) / numErbBands;
            double fLo = (Math.Pow(10.0, eLo / 21.4) - 1.0) / 0.00437;
            double fHi = (Math.Pow(10.0, eHi / 21.4) - 1.0) / 0.00437;
            erbK0[b] = Math.Clamp((int)Math.Floor(fLo * fftSize / sampleRate), 1, halfFft - 1);
            erbK1[b] = Math.Clamp((int)Math.Ceiling(fHi * fftSize / sampleRate), erbK0[b], halfFft - 1);
        }

        var refErb = new double[numFrames * numErbBands];
        var sidErb = new double[numFrames * numErbBands];
        var ref5 = new double[5];
        var sid5 = new double[5];
        double refMidHi = 0.0;
        double refLow = 0.0;
        double sidMidHi = 0.0;
        double sidLow = 0.0;

        double chromaSimSum = 0.0;
        int activeChromaFrames = 0;

        var reRef = new double[fftSize];
        var imRef = new double[fftSize];
        var reSid = new double[fftSize];
        var imSid = new double[fftSize];
        var powRef = new double[halfFft];
        var powSid = new double[halfFft];
        var refChroma = new double[12];
        var sidChroma = new double[12];

        for (int fi = 0; fi < numFrames; fi++)
        {
            int ws = frameStarts[fi];
            int winCount = Math.Min(fftSize, len - ws);
            Array.Clear(reRef);
            Array.Clear(imRef);
            Array.Clear(reSid);
            Array.Clear(imSid);

            double frameRefSq = 0.0;
            double frameSidSq = 0.0;
            for (int i = 0; i < winCount; i++)
            {
                double hann = CoreAudioMath.HannWindow(i, winCount);
                int idx = ws + i;
                double rVal = idx < refMono.Length && float.IsFinite(refMono[idx]) ? refMono[idx] : 0.0;
                double sVal = idx < sidMono.Length && float.IsFinite(sidMono[idx]) ? sidMono[idx] : 0.0;
                frameRefSq += rVal * rVal;
                frameSidSq += sVal * sVal;
                reRef[i] = rVal * invRefRms * hann;
                reSid[i] = sVal * invSidRms * hann;
            }

            CoreAudioMath.Radix2Fft(reRef, imRef);
            CoreAudioMath.Radix2Fft(reSid, imSid);

            for (int k = 1; k < halfFft; k++)
            {
                double pr = reRef[k] * reRef[k] + imRef[k] * imRef[k];
                double ps = reSid[k] * reSid[k] + imSid[k] * imSid[k];
                powRef[k] = pr;
                powSid[k] = ps;

                double freq = k * (double)sampleRate / fftSize;
                int band5 = freq < 30.0 ? 0
                    : freq < 200.0 ? 1
                    : freq < 800.0 ? 2
                    : freq < 2500.0 ? 3
                    : (freq <= 8000.0 ? 4 : -1);
                if (band5 >= 0)
                {
                    ref5[band5] += pr;
                    sid5[band5] += ps;
                }

                if (freq is >= 30.0 and < 800.0)
                {
                    refLow += pr;
                    sidLow += ps;
                }
                else if (freq is >= 800.0 and <= 8000.0)
                {
                    refMidHi += pr;
                    sidMidHi += ps;
                }
            }

            int erbOffset = fi * numErbBands;
            for (int b = 0; b < numErbBands; b++)
            {
                int k0 = erbK0[b];
                int k1 = erbK1[b];
                double eR = 0.0;
                double eS = 0.0;
                for (int k = k0; k <= k1; k++)
                {
                    eR += powRef[k];
                    eS += powSid[k];
                }
                int cnt = Math.Max(1, k1 - k0 + 1);
                refErb[erbOffset + b] = Math.Log10(1e-6 + eR / cnt);
                sidErb[erbOffset + b] = Math.Log10(1e-6 + eS / cnt);
            }

            double frameRefRms = Math.Sqrt(frameRefSq / Math.Max(1, winCount));
            double frameSidRms = Math.Sqrt(frameSidSq / Math.Max(1, winCount));
            if (frameRefRms >= 0.05 * refRms || frameSidRms >= 0.05 * sidRms)
            {
                Array.Clear(refChroma);
                Array.Clear(sidChroma);
                for (int k = 1; k < halfFft; k++)
                {
                    double freq = k * (double)sampleRate / fftSize;
                    if (freq < 65.0 || freq > 4200.0)
                        continue;
                    int midi = (int)Math.Round(69.0 + 12.0 * Math.Log2(freq / 440.0));
                    int pc = ((midi % 12) + 12) % 12;
                    refChroma[pc] += Math.Sqrt(powRef[k]);
                    sidChroma[pc] += Math.Sqrt(powSid[k]);
                }

                double dot = 0.0;
                double normR = 0.0;
                double normS = 0.0;
                for (int c = 0; c < 12; c++)
                {
                    dot += refChroma[c] * sidChroma[c];
                    normR += refChroma[c] * refChroma[c];
                    normS += sidChroma[c] * sidChroma[c];
                }
                double denom = Math.Sqrt(normR) * Math.Sqrt(normS);
                if (normR > 1e-12 || normS > 1e-12)
                {
                    double sim = denom > 1e-12 ? dot / denom : 0.0;
                    chromaSimSum += sim;
                    activeChromaFrames++;
                }
            }
        }

        double meanChromaSim = activeChromaFrames > 0 ? chromaSimSum / activeChromaFrames : 1.0;
        double chromaLoss = Math.Clamp(1.0 - Math.Max(0.0, meanChromaSim), 0.0, 1.0);

        double totRef5 = Math.Max(1e-12, ref5[0] + ref5[1] + ref5[2] + ref5[3] + ref5[4]);
        double totSid5 = Math.Max(1e-12, sid5[0] + sid5[1] + sid5[2] + sid5[3] + sid5[4]);
        double sumL1 = 0.0;
        for (int b = 0; b < 5; b++)
            sumL1 += Math.Abs(ref5[b] / totRef5 - sid5[b] / totSid5);
        double multiBandLoss = Math.Clamp((sumL1 / 5.0) * 2.5, 0.0, 1.0);

        double erbCorr = ComputePearsonCorrelation(refErb, sidErb);
        double erb2dLoss = Math.Clamp(0.5 * (1.0 - erbCorr), 0.0, 1.0);

        double leadAccompLoss;
        if (!refLeadMono.IsEmpty && !sidLeadMono.IsEmpty)
        {
            double refLeadRms = CoreAudioMath.ComputeRms(refLeadMono);
            double sidLeadRms = CoreAudioMath.ComputeRms(sidLeadMono);
            if (refLeadRms > 1e-7 || sidLeadRms > 1e-7)
            {
                double refProm = Math.Clamp(refLeadRms / Math.Max(1e-6, refRms), 0.0, 1.0);
                double sidProm = Math.Clamp(sidLeadRms / Math.Max(1e-6, sidRms), 0.0, 1.0);
                leadAccompLoss = Math.Clamp(Math.Abs(sidProm - refProm), 0.0, 1.0);
            }
            else
            {
                double refClarity = refMidHi / Math.Max(1e-12, refMidHi + refLow);
                double sidClarity = sidMidHi / Math.Max(1e-12, sidMidHi + sidLow);
                leadAccompLoss = Math.Clamp(Math.Abs(sidClarity - refClarity) * 2.0, 0.0, 1.0);
            }
        }
        else
        {
            double refClarity = refMidHi / Math.Max(1e-12, refMidHi + refLow);
            double sidClarity = sidMidHi / Math.Max(1e-12, sidMidHi + sidLow);
            leadAccompLoss = Math.Clamp(Math.Abs(sidClarity - refClarity) * 2.0, 0.0, 1.0);
        }

        double total = 0.30 * chromaLoss
            + 0.25 * multiBandLoss
            + 0.25 * erb2dLoss
            + 0.15 * leadAccompLoss
            + 0.05 * dcAndPeakPenalty;

        return new MixScoreBreakdown(chromaLoss, multiBandLoss, erb2dLoss, leadAccompLoss, dcAndPeakPenalty, total);
    }

    private static double ComputePearsonCorrelation(double[] a, double[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        if (n < 2)
            return 1.0;

        double meanA = 0.0;
        double meanB = 0.0;
        for (int i = 0; i < n; i++)
        {
            meanA += a[i];
            meanB += b[i];
        }
        meanA /= n;
        meanB /= n;

        double cov = 0.0;
        double varA = 0.0;
        double varB = 0.0;
        for (int i = 0; i < n; i++)
        {
            double da = a[i] - meanA;
            double db = b[i] - meanB;
            cov += da * db;
            varA += da * da;
            varB += db * db;
        }

        if (varA < 1e-12 && varB < 1e-12)
            return 1.0;
        double denom = Math.Sqrt(varA) * Math.Sqrt(varB);
        return denom > 1e-12 ? Math.Clamp(cov / denom, -1.0, 1.0) : 0.0;
    }

    private static void AccumulateMono(float[] dst, float[] src, float gain)
    {
        int n = Math.Min(dst.Length, src.Length);
        for (int i = 0; i < n; i++)
            dst[i] += src[i] * gain;
    }

    private static NativeFilterSpec ReadFilterFromFtPtr(SongTables tables, int ftPtr, int multispeed)
    {
        if (ftPtr < 1 || ftPtr > tables.FtL.Count)
            return default;
        var (_, f, _, _) = GenomeTables.ReadGenomeDetailed(new InstrumentDef { FtPtr = ftPtr }, tables, multispeed);
        return f;
    }

    private static byte ResolveTimelineMasterVol(
        IReadOnlyDictionary<(int ChipIdx, int Row), byte>? timeline,
        int chipIdx,
        int row)
    {
        if (timeline is null || timeline.Count == 0)
            return 15;
        int bestRow = -1;
        byte vol = 15;
        foreach (var (key, v) in timeline)
        {
            if (key.ChipIdx == chipIdx && key.Row <= row && key.Row >= bestRow)
            {
                bestRow = key.Row;
                vol = v;
            }
        }
        return Math.Clamp(vol, (byte)1, (byte)15);
    }

    private static int ResolveInstrumentChip(
        int instId,
        IReadOnlyList<QuantizedEvent> melodicEvents,
        IReadOnlyDictionary<int, int> eventInstMap,
        IReadOnlyDictionary<int, int> instToChip,
        IReadOnlyDictionary<(int SecId, string ProgKey), int> chipAffinityMap,
        IReadOnlyList<(int R0, int R1)> sections)
    {
        if (instToChip.TryGetValue(instId, out int directChip))
            return directChip;

        foreach (var ev in melodicEvents)
        {
            if (!eventInstMap.TryGetValue(ev.Id, out int mapped) || mapped != instId)
                continue;
            int secId = 0;
            for (int si = 0; si < sections.Count; si++)
            {
                if (ev.R0 >= sections[si].R0 && ev.R0 < sections[si].R1)
                {
                    secId = si;
                    break;
                }
            }
            string disambig = BuildDisambiguatedProgKey(ev, shared: true);
            if (chipAffinityMap.TryGetValue((secId, disambig), out int dc))
                return dc;
            return chipAffinityMap.GetValueOrDefault((secId, BuildBaseProgKey(ev)), 0);
        }
        return 0;
    }

    private static List<string> BuildSummaryLines(
        bool ranWithSf2,
        double elapsedSec,
        int phraseCount,
        ArrangementTrellisResult trellis,
        int unifiedSubVariants,
        int durationOverrunFlagged,
        int c1Polished,
        int c1LongGateFixed,
        int c2RefinedPhrases,
        int comboCount,
        double beforeLoss,
        double afterLoss)
    {
        var lines = new List<string>(8)
        {
            $"Analyzed {phraseCount} bar-aligned phrase(s) in {elapsedSec:F2}s ({(ranWithSf2 ? "SF2 + Trellis" : "Trellis-only")}).",
            $"Mix loss: {beforeLoss:F3} -> {afterLoss:F3} ({trellis.ResolvedFilterConflicts} filter conflict(s) resolved, {trellis.ChipVolumeAdjustments} $D418 volume shift(s), {trellis.TierChanges} tier transition(s)).",
        };

        if (unifiedSubVariants > 0)
            lines.Add($"Unified {unifiedSubVariants} redundant ambitus sub-variant(s) to preserve timbral coherence.");

        if (durationOverrunFlagged > 0 || c1LongGateFixed > 0)
            lines.Add($"Duration-overrun guard: flagged {durationOverrunFlagged} long-note tail(s), polished {c1LongGateFixed} via extended-gate SF2 probes.");

        if (ranWithSf2 && (c1Polished > 0 || c2RefinedPhrases > 0))
            lines.Add($"SF2 refinement: polished {c1Polished} compromised patch(es) and co-refined {c2RefinedPhrases} polyphonic phrase(s).");

        if (comboCount > 0)
            lines.Add($"Detected {comboCount} combo instrument consolidation suggestion(s).");

        return lines;
    }

    private static SongTables CloneTables(SongTables src) => src.Clone();

    private static string BuildBaseProgKey(QuantizedEvent ev) =>
        SidFont.SidFontPostOptimizer.BuildProgKey(ev);

    private static string BuildDisambiguatedProgKey(QuantizedEvent ev, bool shared)
    {
        string baseKey = BuildBaseProgKey(ev);
        if (!shared)
            return baseKey;
        return $"{baseKey}:t{ev.Trk}";
    }
}
