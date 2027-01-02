namespace ChipForge.Core;

public static partial class ChannelAllocator
{
    private static readonly string[] BowedOrWindKeywords =
    [
        "fiedel", "viol", "cello", "gamba", "streicher", "floete", "flute",
        "blockfl", "schalmei", "chalumeau", "dulzian", "pommer", "bordun",
        "oboe", "krummhorn", "zink", "pfeife", "orgel", "organ"
    ];

    private static readonly HashSet<int> PortaCapableBaseInsts =
        [3, 5, 8, 10, 19, 20, 32, 40, 41, 44, 50, 51, 62, 65];

    private static readonly HashSet<int> PortaCapableProgs =
        [40, 41, 42, 43, 44, 48, 49, 50, 51, 52, 53, 54, 57];

    private static readonly string[] NonPortaKeywords =
    [
        "orgel", "organ", "floete", "flute", "blockfl", "schalmei",
        "oboe", "krummhorn", "gemshorn", "portativ", "zink", "cembalo", "laute", "harfe"
    ];

    private static (List<QuantizedEvent> CleanEvents, List<QuantizedEvent> PercEvents) DeduplicateQuantizedEvents(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int numSids)
    {
        static bool IsPerc(QuantizedEvent ev) => GmPrograms.AllPercProgs.Contains(ev.Prog);

        int maxVoices = Math.Max(1, numSids) * 3;
        var dedupDiff = new Dictionary<int, int>();
        foreach (var evD in quantizedEvents)
        {
            if (!IsPerc(evD) && evD.R1 > evD.R0)
            {
                int r0 = evD.R0;
                dedupDiff[r0] = dedupDiff.GetValueOrDefault(r0, 0) + 1;
                dedupDiff[evD.R1] = dedupDiff.GetValueOrDefault(evD.R1, 0) - 1;
            }
        }
        var sortedBounds = dedupDiff.Keys.OrderBy(x => x).ToList();
        var boundCounts = new int[sortedBounds.Count];
        int curActive = 0;
        for (int i = 0; i < sortedBounds.Count; i++)
        {
            curActive += dedupDiff[sortedBounds[i]];
            boundCounts[i] = curActive;
        }
        bool SpanOverCap(int r0, int r1)
        {
            if (sortedBounds.Count == 0 || r1 <= r0)
                return false;
            int idx = sortedBounds.BinarySearch(r0);
            if (idx < 0)
                idx = Math.Max(0, (~idx) - 1);
            for (int i = idx; i < sortedBounds.Count && sortedBounds[i] < r1; i++)
            {
                if (boundCounts[i] > maxVoices)
                    return true;
            }
            return false;
        }

        // Precompute per-track mean pitch
        var rawTrkPSum = new Dictionary<int, double>();
        var rawTrkPCnt = new Dictionary<int, int>();
        foreach (var evP in quantizedEvents)
        {
            if (!IsPerc(evP))
            {
                rawTrkPSum[evP.Trk] = rawTrkPSum.GetValueOrDefault(evP.Trk) + evP.Pitch;
                rawTrkPCnt[evP.Trk] = rawTrkPCnt.GetValueOrDefault(evP.Trk) + 1;
            }
        }
        var rawTrkAvgP = new Dictionary<int, double>();
        foreach (var kv in rawTrkPSum)
            rawTrkAvgP[kv.Key] = kv.Value / rawTrkPCnt[kv.Key];

        static void MergeProgVelsDyns(QuantizedEvent dst, QuantizedEvent src)
        {
            if (src.ProgVels.Count > 0)
            {
                foreach (var (pk, vk) in src.ProgVels)
                    dst.ProgVels[pk] = Math.Max(dst.ProgVels.GetValueOrDefault(pk), vk);
            }
            else
            {
                dst.ProgVels[src.Prog] = Math.Max(dst.ProgVels.GetValueOrDefault(src.Prog), src.Vel);
            }
            if (src.ProgDyns.Count > 0)
            {
                foreach (var (pk, dk) in src.ProgDyns)
                    dst.ProgDyns[pk] = Math.Max(dst.ProgDyns.GetValueOrDefault(pk), dk);
            }
            else
            {
                dst.ProgDyns[src.Prog] = Math.Max(dst.ProgDyns.GetValueOrDefault(src.Prog), src.Dyn);
            }
        }

        // Merge unison notes starting at the same (r0, pitch, is_perc, chScope, forcedInst, subRowDelay)
        var dedupMap = new Dictionary<(int Tier, int R0, int Pitch, int Trk, int Prog, bool IsP, int? ChScope, int ForcedInst, int DelayF), QuantizedEvent>();
        foreach (var ev in quantizedEvents)
        {
            bool isP = IsPerc(ev);
            bool isSynthAcc = ev.IsAccompaniment || ev.IsSynthAccompany;
            int? chScope = (ev.LockCh is not null || isSynthAcc) ? ev.PrefCh : null;
            int forcedKey = ev.ForcedInst ?? 0;
            bool rowOverCap = !isP && SpanOverCap(ev.R0, ev.R1);
            int progK = (isP || !rowOverCap) ? ev.Prog : 0;
            int delayK = isP ? ev.SubRowDelayFrames : 0;
            var key = (0, ev.R0, ev.Pitch, 0, progK, isP, chScope, forcedKey, delayK);
            if (!dedupMap.TryGetValue(key, out var existing))
            {
                var copyEv = ev.Clone();
                if (copyEv.Progs.Count == 0)
                    copyEv.Progs.Add(copyEv.Prog);
                if (copyEv.ProgVels.Count == 0)
                    copyEv.ProgVels[copyEv.Prog] = copyEv.Vel;
                if (copyEv.ProgDyns.Count == 0)
                    copyEv.ProgDyns[copyEv.Prog] = copyEv.Dyn;
                dedupMap[key] = copyEv;
            }
            else
            {
                bool evTrem = ev.IsTremPad;
                bool exTrem = existing.IsTremPad;
                bool durMatch = Math.Abs(ev.R1 - existing.R1) <= 1 ||
                                ev.Trk == existing.Trk ||
                                (Math.Min(ev.R1 - ev.R0, existing.R1 - existing.R0) >= 16 &&
                                 Math.Abs(ev.Vel - existing.Vel) < 15);
                bool tremMismatch = evTrem != exTrem && Math.Abs(ev.Vel - existing.Vel) >= 12;

                if (durMatch && !tremMismatch)
                {
                    existing.Progs.UnionWith(ev.Progs);
                    if (exTrem && !evTrem)
                    {
                        existing.Trk = ev.Trk;
                        existing.IsTremPad = false;
                    }
                    existing.R1 = Math.Max(existing.R1, ev.R1);
                    bool evHigherVoice = !isP && !evTrem && ev.Trk != existing.Trk &&
                                         rawTrkAvgP.GetValueOrDefault(ev.Trk) > rawTrkAvgP.GetValueOrDefault(existing.Trk) + 1.0;
                    bool evWinsPrio = ev.Prio > existing.Prio ||
                                      (ev.Prio == existing.Prio &&
                                       (evHigherVoice ||
                                        (ev.Dyn > existing.Dyn &&
                                         !(!isP && rawTrkAvgP.GetValueOrDefault(existing.Trk) > rawTrkAvgP.GetValueOrDefault(ev.Trk) + 1.0))));
                    if (evWinsPrio)
                    {
                        bool strictlyHigherPrio = ev.Prio > existing.Prio;
                        existing.Prio = ev.Prio;
                        existing.Prog = ev.Prog;
                        if (evHigherVoice || strictlyHigherPrio)
                            existing.Trk = ev.Trk;
                        if (existing.LockCh is null && ev.PrefCh is { } evPc)
                        {
                            if (existing.PrefCh is not { } exPc || evPc <= exPc || strictlyHigherPrio)
                                existing.PrefCh = evPc;
                        }
                    }
                    if (ev.LockCh is not null && existing.LockCh is null)
                        existing.LockCh = ev.LockCh;
                    existing.Vel = Math.Max(existing.Vel, ev.Vel);
                    existing.Dyn = Math.Max(existing.Dyn, ev.Dyn);
                    MergeProgVelsDyns(existing, ev);
                }
                else
                {
                    var altKey = (1, ev.R0, ev.Pitch, ev.Trk, ev.Prog, isP, chScope, forcedKey, delayK);
                    if (dedupMap.TryGetValue(altKey, out var exAlt))
                    {
                        exAlt.R1 = Math.Max(exAlt.R1, ev.R1);
                        exAlt.Prio = Math.Max(exAlt.Prio, ev.Prio);
                        exAlt.Vel = Math.Max(exAlt.Vel, ev.Vel);
                        exAlt.Dyn = Math.Max(exAlt.Dyn, ev.Dyn);
                        exAlt.Progs.UnionWith(ev.Progs);
                        MergeProgVelsDyns(exAlt, ev);
                    }
                    else
                    {
                        var copyEv = ev.Clone();
                        if (copyEv.Progs.Count == 0)
                            copyEv.Progs.Add(copyEv.Prog);
                        if (copyEv.ProgVels.Count == 0)
                            copyEv.ProgVels[copyEv.Prog] = copyEv.Vel;
                        if (copyEv.ProgDyns.Count == 0)
                            copyEv.ProgDyns[copyEv.Prog] = copyEv.Dyn;
                        dedupMap[altKey] = copyEv;
                    }
                }
            }
        }

        var allCleanEvents = dedupMap.Values
            .OrderBy(x => x.R0)
            .ThenByDescending(x => x.Prio)
            .ThenByDescending(x => x.Pitch)
            .ToList();

        var percEvents = allCleanEvents.Where(IsPerc).ToList();
        var cleanEvents = allCleanEvents.Where(ev => !IsPerc(ev)).ToList();
        if (cleanEvents.Count == 0)
        {
            cleanEvents = allCleanEvents;
            percEvents = [];
        }

        return (cleanEvents, percEvents);
    }

    private static List<QuantizedEvent> StripOctaveDoublings(List<QuantizedEvent> cleanEvents, int totalRows, int numSids)
    {
        if (cleanEvents.Count < 2)
            return cleanEvents;

        var byTrkR0 = new Dictionary<(int Trk, int R0), List<QuantizedEvent>>();
        var octRowBuckets = new List<QuantizedEvent>[totalRows];
        for (int r = 0; r < totalRows; r++)
            octRowBuckets[r] = [];

        foreach (var ev in cleanEvents)
        {
            var k = (ev.Trk, ev.R0);
            if (!byTrkR0.TryGetValue(k, out var list))
            {
                list = [];
                byTrkR0[k] = list;
            }
            list.Add(ev);
            int rEnd = Math.Min(totalRows, ev.R1);
            for (int rx = Math.Max(0, ev.R0); rx < rEnd; rx++)
                octRowBuckets[rx].Add(ev);
        }

        var soloHighR0sByTrk = new Dictionary<int, List<int>>();
        foreach (var (tk, grpK) in byTrkR0)
        {
            bool hasSoloHigh = grpK.Any(o =>
                o.Pitch >= 80 &&
                !grpK.Any(o2 => !ReferenceEquals(o2, o) && Math.Abs(o2.R1 - o.R1) <= 2 && (o.Pitch - o2.Pitch) is 12 or 24));
            if (hasSoloHigh)
            {
                if (!soloHighR0sByTrk.TryGetValue(tk.Trk, out var r0List))
                {
                    r0List = [];
                    soloHighR0sByTrk[tk.Trk] = r0List;
                }
                r0List.Add(tk.R0);
            }
        }
        foreach (var r0List in soloHighR0sByTrk.Values)
            r0List.Sort();

        var octFiltered = new List<QuantizedEvent>(cleanEvents.Count);
        foreach (var ev in cleanEvents)
        {
            var grpTr = byTrkR0[(ev.Trk, ev.R0)];
            var octPairs = new List<(QuantizedEvent Lo, QuantizedEvent Hi)>();
            foreach (var eLo in grpTr)
            {
                foreach (var eHi in grpTr)
                {
                    if (eHi.Pitch > eLo.Pitch &&
                        Math.Abs(eHi.R1 - eLo.R1) <= 2 &&
                        (eHi.Pitch - eLo.Pitch) is 12 or 24)
                    {
                        octPairs.Add((eLo, eHi));
                    }
                }
            }

            if (octPairs.Count > 0)
            {
                var octNotes = new HashSet<int>();
                foreach (var (lo, hi) in octPairs)
                {
                    octNotes.Add(lo.Pitch);
                    octNotes.Add(hi.Pitch);
                }
                int minP = octNotes.Min();
                int maxP = octNotes.Max();
                int evTrk = ev.Trk;
                int evR0 = ev.R0;
                int evR1 = Math.Min(totalRows, ev.R1);
                int evVel = ev.Vel;
                bool otherActive = false;
                bool hasLowerOrEqOther = false;
                bool hasLouderOther = false;

                for (int rx = Math.Max(0, evR0); rx < evR1; rx++)
                {
                    foreach (var o in octRowBuckets[rx])
                    {
                        if (o.Trk != evTrk || o.R0 != evR0)
                        {
                            otherActive = true;
                            if (o.Trk != evTrk)
                            {
                                if (o.Pitch <= minP + 4)
                                    hasLowerOrEqOther = true;
                                if (o.Vel >= evVel + 15)
                                    hasLouderOther = true;
                            }
                        }
                    }
                    if (otherActive && hasLowerOrEqOther && hasLouderOther)
                        break;
                }

                if (otherActive)
                {
                    bool isBassOctave = minP < 48 ||
                                        (minP < 55 && !hasLowerOrEqOther) ||
                                        (grpTr.Count >= 3 && evVel <= 55 && hasLouderOther);
                    if (isBassOctave)
                    {
                        if (numSids == 1 && octNotes.Contains(ev.Pitch) && ev.Pitch > minP)
                            continue;
                    }
                    else
                    {
                        bool hasHighSoloContext = false;
                        if (soloHighR0sByTrk.TryGetValue(evTrk, out var hsList))
                        {
                            int idxHs = hsList.BinarySearch(evR0 - 24);
                            if (idxHs < 0) idxHs = ~idxHs;
                            if (idxHs < hsList.Count && hsList[idxHs] <= evR0 + 24)
                                hasHighSoloContext = true;
                        }

                        if (maxP > 91 && !hasHighSoloContext)
                        {
                            if (octNotes.Contains(ev.Pitch) && ev.Pitch > minP)
                                continue;
                            if (minP < ev.Pitch && ev.Pitch < maxP &&
                                Math.Abs(ev.R1 - octPairs.Max(p => p.Lo.R1)) <= 2)
                            {
                                ev.Pitch -= 12;
                            }
                            else if (ev.Pitch == minP)
                            {
                                foreach (var (_, eHi) in octPairs)
                                {
                                    if (eHi.Prio >= ev.Prio)
                                    {
                                        ev.Progs = [.. eHi.Progs];
                                        ev.Prog = eHi.Prog;
                                        ev.Prio = eHi.Prio;
                                    }
                                }
                            }
                        }
                        else
                        {
                            bool isRolledChord = ev.RollStepFrames is not null && grpTr.Count >= 3;
                            if (numSids == 1 && octNotes.Contains(ev.Pitch) && ev.Pitch != maxP && !isRolledChord)
                                continue;
                        }
                    }
                }
            }
            octFiltered.Add(ev);
        }

        return octFiltered;
    }

    private static double ComputeEventProminence(
        QuantizedEvent ev,
        int rNow,
        int rkIdx,
        int nActive,
        Dictionary<int, int> barPrimaryBassTrk,
        int barRows)
    {
        int age = Math.Max(0, rNow - ev.R0);
        InstrumentFamily fam = SidTables.GetInstrumentFamily(ev.Progs);
        double decayF = fam == InstrumentFamily.Pluck
            ? Math.Max(0.28, Math.Pow(0.84, age))
            : Math.Max(0.68, Math.Pow(0.97, age));
        double attackBoost = age == 0 ? 6.0 : (age == 1 ? 2.0 : 0.0);
        int? prefC = ev.PrefCh;
        double roleW;
        if (prefC == 0 || (prefC is null && rkIdx == 0))
            roleW = 5.5;
        else if (prefC == 2 && (barPrimaryBassTrk.TryGetValue(MusicMath.FloorDiv(rNow, barRows), out int pbTrk) && ev.Trk == pbTrk || rkIdx == nActive - 1))
            roleW = 4.5;
        else
            roleW = 2.0;
        int dur = Math.Max(1, ev.R1 - ev.R0);
        double motionBonus = dur <= 6 ? 1.8 : (dur <= 16 ? 0.0 : -1.2 * Math.Min(1.0, age / 8.0));
        return (ev.Prio * 1.2 + roleW + motionBonus) * decayF * (0.6 + 0.4 * ev.Dyn) + attackBoost;
    }

    private static int EffectiveBaseS(InstrumentDef insDef) =>
        insDef.BaseS > 0 && insDef.PrimaryLayerVol is >= 1 and < 15
            ? Math.Max(1, Math.Min(insDef.BaseS, (int)(insDef.BaseS * (insDef.PrimaryLayerVol / 15.0) + 0.5)))
            : insDef.BaseS;

    /// <summary>
    /// Computes a relative, continuous, feedback-free SID Sustain adjustment between competing pitched voices.
    /// Uses pure linear Sustain-to-dB amplitude ratios (20*log10(S/S_base)) against un-ducked competing voice
    /// levels (never self-attenuated levels, never previously ducked Sustain values, and zero absolute dB cliffs).
    /// </summary>
    internal static int ComputeBalancedSustain(
        int effBaseS,
        int scaledS,
        double curNomLufs,
        bool isLeadVoice,
        bool isBassVoice,
        bool isPercussion,
        IReadOnlyList<double> otherMelodicLufs,
        double? leadRefLufs)
    {
        if (effBaseS <= 0 || scaledS <= 0)
            return 0;
        int minSFloor = 1;
        int clampedS = Math.Clamp(scaledS, minSFloor, effBaseS);
        if (isPercussion || isBassVoice || !double.IsFinite(curNomLufs))
            return clampedS;

        // Current note's velocity-scaled level using exact linear SID Sustain amplitude scaling.
        double curActLufs = curNomLufs + 20.0 * Math.Log10(clampedS / (double)effBaseS);
        double excessDb = 0.0;

        if (isLeadVoice)
        {
            // Keep a solo lead untouched; if competing melodic voices are active and the lead sits far
            // above their combined acoustic energy (+3 dB natural prominence), apply gentle 2:1 pocket attenuation.
            double otherPowerSum = 0.0;
            for (int i = 0; i < otherMelodicLufs.Count; i++)
            {
                double v = otherMelodicLufs[i];
                if (double.IsFinite(v))
                    otherPowerSum += Math.Pow(10.0, v / 10.0);
            }
            if (otherPowerSum <= 0.0)
                return clampedS;
            double otherTotalLufs = 10.0 * Math.Log10(otherPowerSum);
            const double leadHeadroomDb = 3.0;
            excessDb = curActLufs - (otherTotalLufs + leadHeadroomDb);
        }
        else if (leadRefLufs is { } leadL && double.IsFinite(leadL))
        {
            // Gently pocket non-bass accompaniment only when it exceeds the active/adjacent lead's level.
            excessDb = curActLufs - leadL;
        }

        if (!double.IsFinite(excessDb) || excessDb <= 0.0)
            return clampedS;

        // Continuous 2:1 dynamic ratio (every +6 dB excess -> -3 dB reduction), no step cliffs.
        double gain = Math.Pow(10.0, -(0.5 * excessDb) / 20.0);
        int balancedS = MusicMath.RoundToInt(clampedS * gain);
        return Math.Clamp(balancedS, minSFloor, clampedS);
    }
}
