namespace ChipForge.Core;

public static partial class ChannelAllocator
{
    private sealed record AutotunePrepContext(
        AutotuneResult? AutotuneRes,
        HashSet<int> CantabileSlurInsts,
        Dictionary<int, int> InstMaxWtRel,
        List<(int R0, int R1)> AutotuneSecs,
        Dictionary<(int SecId, string ProgKey), int>? ChipAffinityMap,
        int PercReservedCh,
        bool[]? Ch7DrumDemand,
        Dictionary<int, int> SecMaskById,
        Dictionary<int, Dictionary<int, int>> SecMaskByChipId
    );

    private static AutotunePrepContext PrepareAutotuneContext(
        List<QuantizedEvent> activeCleanEvents,
        List<InstrumentDef> instruments,
        SongTables tables,
        IReadOnlyDictionary<string, int> fxPtrs,
        Dictionary<string, LoudnessProfileEntry> songLufsProfile,
        double secPerRow,
        string sidModel,
        int barRows,
        int multispeed,
        double brightness,
        string filterRouting,
        IReadOnlyList<QuantizedEvent> percEvents,
        int numSids,
        string[] chipModels,
        string stereoStage,
        bool layering,
        int? maxRamBytes,
        bool autotune,
        int? autotuneMaxClusters,
        IAutotuneHook? autotuneHook,
        AutotuneResult? autotuneCache,
        bool noMasterVol = false,
        bool allowClassicFallback = true)
    {
        AutotuneResult? autotuneRes = null;
        if (allowClassicFallback && autotuneHook is ChipForge.Core.SidFont.SidFontAutotuneHook sfHook)
        {
            bool allowFilt = !string.Equals(filterRouting, "off", StringComparison.OrdinalIgnoreCase);
            sfHook.ApplyComboOverrides(instruments, tables, chipModels, allowFilt, multispeed);
        }
        if (autotune && autotuneHook is not null)
        {
            var autoMelEvents = activeCleanEvents.Where(e => e.ForcedInst is not >= 1).ToList();
            var autoPercEvents = percEvents.Where(e => e.ForcedInst is not >= 1).ToList();
            if (autoMelEvents.Count > 0 || autoPercEvents.Count > 0)
            {
                var extraRmProgs = autoPercEvents.Select(ev => ev.Prog).ToHashSet();
                var req = new AutotuneRequest(
                    autoMelEvents,
                    instruments,
                    tables,
                    fxPtrs,
                    songLufsProfile,
                    secPerRow,
                    sidModel,
                    barRows,
                    multispeed,
                    brightness,
                    filterRouting,
                    extraRmProgs,
                    autoPercEvents,
                    numSids,
                    chipModels,
                    stereoStage,
                    layering && maxRamBytes is null,
                    autotuneMaxClusters,
                    autotuneCache?.State,
                    autotuneCache is not null && autotuneCache.State is null,
                    noMasterVol
                );
                autotuneRes = autotuneHook.AutotuneSongInstruments(req);
                if (autotuneCache is not null && autotuneRes.State is not null)
                    autotuneCache.State = autotuneRes.State;
                if (autotuneRes.LufsProfiles is { Count: > 0 } lufsProfiles)
                {
                    foreach (var (instKey, lpEntry) in lufsProfiles)
                    {
                        songLufsProfile[instKey] = lpEntry;
                        if (int.TryParse(instKey, out int instId) && instId >= 1 && instId <= instruments.Count)
                            instruments[instId - 1].LufsProfile = lpEntry;
                    }
                }
            }
        }

        var cantabileSlurInsts = allowClassicFallback
            ? new HashSet<int> { 1, 2, 3, 4, 5, 10, 11, 12, 13, 18, 19, 20, 29, 30, 31, 32, 40, 41, 43, 44, 50, 51 }
            : new HashSet<int>();
        if (autotune || !allowClassicFallback)
        {
            for (int iIdx = 1; iIdx <= instruments.Count; iIdx++)
            {
                var insDef = instruments[iIdx - 1];
                if (insDef.IsAutotunedMelodic)
                {
                    if (insDef.BaseS >= 8 && ((insDef.GateTimer & (Gt2Constants.GateTimerNoHardRestart | Gt2Constants.GateTimerNoGateOff)) != 0 || insDef.BaseS >= 9))
                        cantabileSlurInsts.Add(iIdx);
                    else
                        cantabileSlurInsts.Remove(iIdx);
                }
            }
        }

        var instMaxWtRel = new Dictionary<int, int>();
        for (int insI = 1; insI <= instruments.Count; insI++)
        {
            int wPtr = instruments[insI - 1].WtPtr;
            int maxRel = 0;
            int idxW = wPtr;
            var visW = new HashSet<int>();
            while (idxW >= 1 && idxW <= tables.WtL.Count && visW.Add(idxW))
            {
                byte lw = tables.WtL[idxW - 1];
                byte rw = tables.WtR[idxW - 1];
                if (lw == Gt2Constants.TableEndJump)
                    break;
                if (lw is >= 0x10 and < 0xF0 && rw < Gt2Constants.NoteMin && rw > maxRel)
                    maxRel = rw;
                idxW++;
            }
            instMaxWtRel[insI] = maxRel;
        }

        var autotuneSecs = autotuneRes?.Sections ?? [];
        var chipAffinityMap = (autotune && numSids >= 2) ? autotuneRes?.ChipAffinityMap : null;
        int percReservedCh = (numSids >= 3 && percEvents.Count >= 8) ? 8 : -1;
        bool[]? ch7DrumDemand = null;
        if (numSids >= 3 && percEvents.Count >= 8)
        {
            static int GetDrumSpanRows(int pr) =>
                (GmPrograms.Timpani.Contains(pr) || pr == 118 || pr == GmPrograms.PercSnare
                    || pr == GmPrograms.PercCymbal || GmPrograms.HighBells.Contains(pr)) ? 2 : 1;

            int maxPercRow = 0;
            foreach (var pev in percEvents)
            {
                if (pev.R0 < 0)
                    continue;
                int endR = pev.R0 + GetDrumSpanRows(pev.Prog);
                if (endR > maxPercRow)
                    maxPercRow = endR;
            }
            if (maxPercRow > 0)
            {
                var streamsByRow = new Dictionary<int, HashSet<int>>();
                foreach (var pev in percEvents)
                {
                    if (pev.R0 < 0)
                        continue;
                    int streamKey = pev.RawDrumNote is { } dn ? (dn << 8) | (pev.DrumKit & 0xFF) : -(pev.Prog + 1);
                    int endR = Math.Min(maxPercRow, pev.R0 + GetDrumSpanRows(pev.Prog));
                    for (int rr = pev.R0; rr < endR; rr++)
                    {
                        if (!streamsByRow.TryGetValue(rr, out var set))
                        {
                            set = [];
                            streamsByRow[rr] = set;
                        }
                        set.Add(streamKey);
                    }
                }
                ch7DrumDemand = new bool[maxPercRow];
                foreach (var (rr, set) in streamsByRow)
                {
                    if (set.Count >= 2)
                        ch7DrumDemand[rr] = true;
                }
            }
        }
        var secFtMapInit = autotune ? autotuneRes?.SectionFtPtrs : null;
        var secFtMapByChipInit = autotune ? autotuneRes?.SectionFtPtrsByChip : null;
        var secMaskById = new Dictionary<int, int>();
        var secMaskByChipId = new Dictionary<int, Dictionary<int, int>>();
        for (int ci = 0; ci < numSids; ci++)
            secMaskByChipId[ci] = new Dictionary<int, int>();

        if (secFtMapInit is not null)
        {
            foreach (var (sIdF, fpF) in secFtMapInit)
            {
                secMaskById[sIdF] = (fpF >= 1 && fpF <= tables.FtR.Count && tables.FtL[fpF - 1] >= 0x80 && tables.FtL[fpF - 1] != Gt2Constants.TableEndJump)
                    ? (tables.FtR[fpF - 1] & 0x07)
                    : 0x07;
            }
        }
        if (secFtMapByChipInit is not null)
        {
            foreach (var (ci, fmC) in secFtMapByChipInit)
            {
                if (!secMaskByChipId.TryGetValue(ci, out var d))
                {
                    d = new Dictionary<int, int>();
                    secMaskByChipId[ci] = d;
                }
                foreach (var (sIdF, fpF) in fmC)
                {
                    d[sIdF] = (fpF >= 1 && fpF <= tables.FtR.Count && tables.FtL[fpF - 1] >= 0x80 && tables.FtL[fpF - 1] != Gt2Constants.TableEndJump)
                        ? (tables.FtR[fpF - 1] & 0x07)
                        : 0x07;
                }
            }
        }
        else
        {
            secMaskByChipId[0] = new Dictionary<int, int>(secMaskById);
        }

        return new AutotunePrepContext(
            autotuneRes,
            cantabileSlurInsts,
            instMaxWtRel,
            autotuneSecs,
            chipAffinityMap,
            percReservedCh,
            ch7DrumDemand,
            secMaskById,
            secMaskByChipId);
    }

    private static int GetSectionId(List<(int R0, int R1)> autotuneSecs, int rIdx)
    {
        if (autotuneSecs.Count == 0)
            return 0;
        if (rIdx >= autotuneSecs[^1].R1)
            return autotuneSecs.Count - 1;
        for (int si = 0; si < autotuneSecs.Count; si++)
        {
            if (autotuneSecs[si].R0 <= rIdx && rIdx < autotuneSecs[si].R1)
                return si;
        }
        return 0;
    }

    private static int ResolveVariantFromInstruments(
        IReadOnlyList<InstrumentDef>? instruments,
        int primaryOrAnyInstId,
        int pitch,
        int velocity,
        float durationSec,
        bool isLegato)
    {
        if (instruments is null || instruments.Count == 0)
            return primaryOrAnyInstId;

        var subLayerIds = new HashSet<int>();
        InstrumentVariantRule? baseRule = null;
        foreach (var ins in instruments)
        {
            if (ins.Id == primaryOrAnyInstId)
                baseRule = ins.AutoVariantRule;
            if (ins.DrumLayerInstId > 0) subLayerIds.Add(ins.DrumLayerInstId);
            if (ins.DualLayerInstId > 0) subLayerIds.Add(ins.DualLayerInstId);
            if (ins.ExtraLayers is { Count: > 0 })
            {
                foreach (var ex in ins.ExtraLayers)
                    if (ex.InstId > 0) subLayerIds.Add(ex.InstId);
            }
        }

        // If the caller explicitly targeted a sub-layer instrument, honor it directly.
        if (subLayerIds.Contains(primaryOrAnyInstId))
            return primaryOrAnyInstId;

        if (baseRule is not { GroupId: > 0 })
            return primaryOrAnyInstId;

        int gid = baseRule.GroupId;
        int bestId = primaryOrAnyInstId;
        double bestScore = double.MaxValue;
        foreach (var cand in instruments)
        {
            if (cand.Id < 1 || cand.Id > instruments.Count) continue;
            if (cand.AutoVariantRule is not { } rule || rule.GroupId != gid) continue;
            if (subLayerIds.Contains(cand.Id)) continue;
            if (!rule.Matches(pitch, velocity, durationSec, isLegato)) continue;
            double sc = rule.SpecificityScore();
            if (sc < bestScore || (sc == bestScore && cand.Id == primaryOrAnyInstId))
            {
                bestScore = sc;
                bestId = cand.Id;
            }
        }

        return (bestId >= 1 && bestId <= instruments.Count) ? bestId : primaryOrAnyInstId;
    }

    private static (int InstId, int? TunedInst) ResolveInstForEvent(
        QuantizedEvent evCand,
        int chCand,
        int secIdVal,
        int fluteCntVal,
        bool isTuttiVal,
        AutotuneResult? autotuneRes,
        double secPerRow,
        bool homogeneousEnsemble,
        bool allowClassicFallback = true,
        IReadOnlyList<InstrumentDef>? instruments = null)
    {
        if (evCand.ForcedInst is { } forcedId && forcedId >= 1)
        {
            float durSec = (float)(Math.Max(1, evCand.R1 - evCand.R0) * secPerRow);
            int resolved = ResolveVariantFromInstruments(instruments, forcedId, evCand.Pitch, evCand.Vel, durSec, evCand.Legato);
            int finalId = (resolved >= 1 && (instruments is null || resolved <= instruments.Count)) ? resolved : forcedId;
            return (finalId, finalId);
        }

        if (autotuneRes is { EventInstMap: { Count: > 0 } evMap } && evMap.TryGetValue(evCand.Id, out int evInst))
            return (evInst, evInst);

        string pkC = SidFont.SidFontPostOptimizer.BuildProgKey(evCand);
        int dbC = MidiParser.QuantizeDurationToMusicalBin(Math.Max(1, evCand.R1 - evCand.R0), secPerRow);
        string stC = dbC <= 3 ? "short" : "long";
        int localCh = MusicMath.Mod(chCand, 3);

        if (autotuneRes is { InstMap: { Count: > 0 } imap })
        {
            if (imap.TryGetValue((secIdVal, pkC, chCand, dbC, null), out int ti) ||
                imap.TryGetValue((secIdVal, pkC, localCh, dbC, null), out ti) ||
                imap.TryGetValue((secIdVal, pkC, null, dbC, null), out ti) ||
                imap.TryGetValue((secIdVal, pkC, null, null, stC), out ti) ||
                imap.TryGetValue((secIdVal, pkC, null, null, null), out ti) ||
                imap.TryGetValue((null, pkC, chCand, dbC, null), out ti) ||
                imap.TryGetValue((null, pkC, localCh, dbC, null), out ti) ||
                imap.TryGetValue((null, pkC, null, dbC, null), out ti) ||
                imap.TryGetValue((null, pkC, null, null, stC), out ti) ||
                imap.TryGetValue((null, pkC, null, null, null), out ti))
            {
                return (ti, ti);
            }
        }

        if (!allowClassicFallback)
            return (0, null);

        bool d2fl = fluteCntVal >= 2 && localCh > 0 && evCand.Progs.Overlaps(GmPrograms.Flutes);
        return (SidTables.MapProgsAndRoleToInst(
            evCand.Progs, localCh, d2fl, homogeneousEnsemble, isTuttiVal, evCand.Vel), null);
    }

    private static int? GetAutotunedChordInst(
        int baseInstId,
        int[] ivsT,
        int stepF,
        double msAlloc,
        bool autotune,
        List<InstrumentDef> instruments,
        SongTables tables,
        Dictionary<int, int> instMaxWtRel,
        Dictionary<(int BaseInstId, string IvsKey, int StepF, bool IsOneShot), int> autotunedChordCache,
        int maxAutotunedChords,
        bool isOneShotRoll = false)
    {
        if (!autotune || baseInstId < 1 || baseInstId > instruments.Count)
            return null;
        var baseIns = instruments[baseInstId - 1];
        if (!baseIns.IsAutotunedMelodic)
            return null;
        int maxArpStepF = isOneShotRoll
            ? Math.Max(2, Math.Min(15, MusicMath.RoundToInt(Math.Max(msAlloc * 3.0, 4.0))))
            : Math.Max(1, MusicMath.RoundToInt(msAlloc));
        int sf = Math.Clamp(stepF, 1, Math.Min(15, maxArpStepF));
        string ivsKey = string.Join(",", ivsT);
        var key = (baseInstId, ivsKey, sf, isOneShotRoll);
        if (autotunedChordCache.TryGetValue(key, out int cached))
            return cached;
        if (autotunedChordCache.Count >= maxAutotunedChords)
            return null;

        byte sustW = (byte)(Gt2Constants.WavePulse | Gt2Constants.WaveGate);
        int idxWb = baseIns.WtPtr;
        var visWb = new HashSet<int>();
        while (idxWb >= 1 && idxWb <= tables.WtL.Count && visWb.Add(idxWb))
        {
            byte lwB = tables.WtL[idxWb - 1];
            if (lwB == Gt2Constants.TableEndJump)
                break;
            if (lwB is >= 0x10 and < 0xF0)
                sustW = lwB;
            idxWb++;
        }
        if (sustW is (byte)(Gt2Constants.WavePulse | Gt2Constants.WaveSaw | Gt2Constants.WaveGate)
            or (byte)(Gt2Constants.WavePulse | Gt2Constants.WaveSaw | Gt2Constants.WaveTri | Gt2Constants.WaveGate))
        {
            sustW = baseIns.PtPtr > 0
                ? (byte)(Gt2Constants.WavePulse | Gt2Constants.WaveGate)
                : (byte)(Gt2Constants.WaveSaw | Gt2Constants.WaveGate);
        }
        // Ensure a gate-off loop byte (e.g. 0x40) in the source wavetable never produces a silent arpeggio.
        sustW |= Gt2Constants.WaveGate;

        byte d0 = (byte)ivsT[0];
        byte d1 = (byte)ivsT[1];
        byte? d2 = ivsT.Length >= 3 ? (byte)ivsT[2] : null;
        var rowsC = new List<(byte W, byte R)>();
        void AppendChordTone(byte noteOff)
        {
            rowsC.Add((sustW, noteOff));
            // GT2 wavetable delay byte D (0x00..0x0F) consumes D + 1 frames, so sf - 2 yields sf total frames.
            if (sf >= 3)
                rowsC.Add(((byte)(sf - 2), 0x80));
            else if (sf == 2)
                rowsC.Add((sustW, 0x80));
        }

        AppendChordTone(d0);
        AppendChordTone(d1);
        if (d2 is { } d2Val)
            AppendChordTone(d2Val);

        if (instruments.Count >= byte.MaxValue || tables.WtL.Count + rowsC.Count + 1 > 245)
            return null;

        int newWp = tables.WtL.Count + 1;
        foreach (var (lwC, rwC) in rowsC)
        {
            tables.WtL.Add(lwC);
            tables.WtR.Add(rwC);
        }
        // Explicit MIDI rolls stop cleanly on the top note (one-shot); simultaneous saturated chords
        // loop over all chord tones (classic C64 50 Hz arpeggio) to preserve pitch-class harmony.
        tables.WtL.Add(Gt2Constants.TableEndJump);
        tables.WtR.Add(isOneShotRoll ? (byte)0x00 : (byte)newWp);

        string baseNm = string.IsNullOrEmpty(baseIns.Name) ? "Chord" : baseIns.Name.TrimEnd();
        string ivTag = $"+{d1}" + (d2 is { } d2v ? $"+{d2v}" : "");
        string fullNm = $"{baseNm} {ivTag}";
        int newId = instruments.Count + 1;
        instruments.Add(new InstrumentDef
        {
            Id = newId,
            Name = fullNm,
            Ad = baseIns.Ad,
            Sr = baseIns.Sr,
            WtPtr = newWp,
            PtPtr = baseIns.PtPtr,
            FtPtr = baseIns.FtPtr,
            StPtr = 0,
            VibDelay = 0,
            GateTimer = baseIns.GateTimer,
            FirstWave = baseIns.FirstWave,
            IsChord = true,
            PrimaryLayerVol = baseIns.PrimaryLayerVol,
        });
        instMaxWtRel[newId] = ivsT.Max();
        autotunedChordCache[key] = newId;
        return newId;
    }
}
