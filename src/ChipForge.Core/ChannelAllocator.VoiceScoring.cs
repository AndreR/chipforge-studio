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
        IReadOnlyList<QuantizedEvent> quantizedEvents)
    {
        static bool IsPerc(QuantizedEvent ev) => GmPrograms.AllPercProgs.Contains(ev.Prog);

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

        // Merge unison notes starting at the same (r0, pitch, is_perc, chScope, forcedInst)
        var dedupMap = new Dictionary<(int Tier, int R0, int Pitch, int Trk, int Prog, bool IsP, int? ChScope, int ForcedInst), QuantizedEvent>();
        foreach (var ev in quantizedEvents)
        {
            bool isP = IsPerc(ev);
            bool isSynthAcc = ev.IsAccompaniment || ev.IsSynthAccompany;
            int? chScope = (ev.LockCh is not null || isSynthAcc) ? ev.PrefCh : null;
            int forcedKey = ev.ForcedInst ?? 0;
            var key = (0, ev.R0, ev.Pitch, 0, isP ? ev.Prog : 0, isP, chScope, forcedKey);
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
                    if (ev.ProgVels.Count > 0)
                    {
                        foreach (var (pk, vk) in ev.ProgVels)
                            existing.ProgVels[pk] = Math.Max(existing.ProgVels.GetValueOrDefault(pk), vk);
                    }
                    else
                    {
                        existing.ProgVels[ev.Prog] = Math.Max(existing.ProgVels.GetValueOrDefault(ev.Prog), ev.Vel);
                    }
                    if (ev.ProgDyns.Count > 0)
                    {
                        foreach (var (pk, dk) in ev.ProgDyns)
                            existing.ProgDyns[pk] = Math.Max(existing.ProgDyns.GetValueOrDefault(pk), dk);
                    }
                    else
                    {
                        existing.ProgDyns[ev.Prog] = Math.Max(existing.ProgDyns.GetValueOrDefault(ev.Prog), ev.Dyn);
                    }
                }
                else
                {
                    var altKey = (1, ev.R0, ev.Pitch, ev.Trk, isP ? ev.Prog : 0, isP, chScope, forcedKey);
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

    private static List<QuantizedEvent> ClassifyTrackRolesAndPinChannels(
        List<QuantizedEvent> cleanEvents,
        int totalRows,
        int barRows,
        double secPerRow)
    {
        if (cleanEvents.Count == 0 || cleanEvents.Count(ev => ev.PrefCh is not null) >= cleanEvents.Count / 2)
            return cleanEvents;

        var byT = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var ev in cleanEvents)
        {
            if (!byT.TryGetValue(ev.Trk, out var list))
            {
                list = [];
                byT[ev.Trk] = list;
            }
            list.Add(ev);
        }

        if (byT.Count == 2)
        {
            var tKeys = byT.Keys.OrderByDescending(t => byT[t].Average(e => e.Pitch)).ToList();
            int tHi = tKeys[0];
            int tLo = tKeys[1];
            double avgHi = byT[tHi].Average(e => e.Pitch);
            double avgLo = byT[tLo].Average(e => e.Pitch);
            if (avgHi - avgLo >= 4.0)
            {
                var hiEvs = byT[tHi];
                var loEvs = byT[tLo];
                foreach (var e in hiEvs)
                {
                    bool overlappedBySoprano = hiEvs.Any(o =>
                        !ReferenceEquals(o, e) && o.Pitch >= e.Pitch + 3 && o.R0 <= e.R0 && o.R1 >= e.R0 + 2);
                    if (overlappedBySoprano)
                    {
                        e.PrefCh = 1;
                        e.Prio = 5;
                    }
                    else
                    {
                        e.PrefCh = 0;
                        e.Prio = Math.Max(e.Prio, 12);
                    }
                }

                int loSpan = loEvs.Count > 0 ? (loEvs.Max(e => e.Pitch) - loEvs.Min(e => e.Pitch)) : 0;
                var loByBar = new Dictionary<int, List<QuantizedEvent>>();
                foreach (var e in loEvs)
                {
                    int b = MusicMath.FloorDiv(e.R0, barRows);
                    if (!loByBar.TryGetValue(b, out var list))
                    {
                        list = [];
                        loByBar[b] = list;
                    }
                    list.Add(e);
                }
                foreach (var e in loEvs)
                {
                    var barEvs = loByBar.GetValueOrDefault(MusicMath.FloorDiv(e.R0, barRows), loEvs);
                    int barMinP = barEvs.Min(o => o.Pitch);
                    int barMaxP = barEvs.Max(o => o.Pitch);
                    bool underlappedByBass = loEvs.Any(o =>
                        !ReferenceEquals(o, e) && o.Pitch < e.Pitch && o.R0 <= e.R0 && o.R1 > e.R0);
                    bool isUpperBrokenChord = underlappedByBass ||
                                              ((barMaxP - barMinP) >= 8 && e.Pitch >= barMinP + 6 && e.Pitch >= 53) ||
                                              (loSpan >= 14 && e.Pitch >= 58);
                    if (!isUpperBrokenChord)
                    {
                        e.PrefCh = 2;
                        e.Prio = 8;
                    }
                    else
                    {
                        e.PrefCh = 1;
                        e.Prio = 5;
                    }
                }
            }
        }
        else if (byT.Count >= 3)
        {
            var trkStats = new Dictionary<int, (int N, int UniqR0, double Poly, double AvgDur, double AvgPitch)>();
            foreach (var (t, evs) in byT)
            {
                var r0Cnts = new Dictionary<int, int>();
                foreach (var e in evs)
                    r0Cnts[e.R0] = r0Cnts.GetValueOrDefault(e.R0) + 1;
                int uniqR0 = Math.Max(1, r0Cnts.Count);
                double polyRatio = r0Cnts.Values.Count(c => c >= 2) / (double)uniqR0;
                double avgDur = evs.Average(e => (double)(e.R1 - e.R0));
                double avgPitch = evs.Average(e => (double)e.Pitch);
                trkStats[t] = (evs.Count, uniqR0, polyRatio, avgDur, avgPitch);
            }

            var droneTrks = new HashSet<int>();
            foreach (var (t, st) in trkStats)
            {
                if (st.UniqR0 <= 16 &&
                    st.AvgDur >= 36.0 &&
                    (st.AvgPitch < 58.0 || byT[t].Select(e => e.Pitch).Distinct().Count() <= 2) &&
                    byT[t].Min(e => e.R0) < totalRows * 0.50)
                {
                    droneTrks.Add(t);
                    foreach (var e in byT[t])
                    {
                        e.PrefCh = 2;
                        e.Prio = 2;
                    }
                }
            }

            var nonDrone = byT.Keys.Where(t => !droneTrks.Contains(t)).ToList();
            var padTrks = new HashSet<int>();
            if (byT.Count <= 6)
            {
                foreach (int t in nonDrone)
                {
                    var st = trkStats[t];
                    if (st.Poly >= 0.50 && st.AvgDur >= 6.0)
                    {
                        if (nonDrone.Any(t2 => t2 != t &&
                            trkStats[t2].AvgDur <= st.AvgDur * 0.65 &&
                            trkStats[t2].Poly < 0.50))
                        {
                            padTrks.Add(t);
                        }
                    }
                }
            }

            var melTrksActive = nonDrone.Where(t => !padTrks.Contains(t)).ToList();
            if (padTrks.Count > 0 && melTrksActive.Count > 0)
            {
                var rebuiltEvents = new List<QuantizedEvent>();
                foreach (var (t, evs) in byT)
                {
                    if (!padTrks.Contains(t))
                    {
                        rebuiltEvents.AddRange(evs);
                        continue;
                    }
                    var byR0 = new Dictionary<int, List<QuantizedEvent>>();
                    foreach (var e in evs)
                    {
                        if (!byR0.TryGetValue(e.R0, out var gList))
                        {
                            gList = [];
                            byR0[e.R0] = gList;
                        }
                        gList.Add(e);
                    }
                    foreach (var (r0K, grp) in byR0.OrderBy(kv => kv.Key))
                    {
                        int r1Max = grp.Max(e => e.R1);
                        bool melOverlapping = melTrksActive.Any(mt =>
                            byT[mt].Any(me => me.R0 < r1Max && me.R1 > r0K));
                        if (!melOverlapping || grp.Count < 2)
                        {
                            rebuiltEvents.AddRange(grp);
                            continue;
                        }
                        var lowGrp = grp.Where(e => e.Pitch < 55).OrderBy(x => x.Pitch).ToList();
                        var hiGrp = grp.Where(e => e.Pitch >= 55).OrderBy(x => x.Pitch).ToList();
                        if (lowGrp.Count > 0)
                        {
                            var bEv = lowGrp[0].Clone();
                            bEv.PrefCh = 2;
                            bEv.Prio = 5;
                            rebuiltEvents.Add(bEv);
                        }
                        if (hiGrp.Count > 0)
                        {
                            var baseEv = hiGrp[0].Clone();
                            baseEv.PrefCh = 1;
                            baseEv.Prio = 4;
                            if (hiGrp.Count >= 2)
                            {
                                var ivs = new List<int> { 0 };
                                foreach (var mv in hiGrp.Skip(1))
                                {
                                    int? folded = FoldChordInterval(mv.Pitch - baseEv.Pitch);
                                    if (folded is { } fVal && !ivs.Contains(fVal))
                                        ivs.Add(fVal);
                                    if (ivs.Count == 3)
                                        break;
                                }
                                if (ivs.Count >= 2)
                                {
                                    var sortedRest = ivs.Skip(1).OrderBy(x => x).ToList();
                                    baseEv.PadChordIvs = [0, .. sortedRest];
                                }
                            }
                            rebuiltEvents.Add(baseEv);
                        }
                    }
                }

                cleanEvents = rebuiltEvents
                    .OrderBy(x => x.R0)
                    .ThenByDescending(x => x.Prio)
                    .ThenByDescending(x => x.Pitch)
                    .ToList();
                byT.Clear();
                foreach (var ev in cleanEvents)
                {
                    if (!byT.TryGetValue(ev.Trk, out var list))
                    {
                        list = [];
                        byT[ev.Trk] = list;
                    }
                    list.Add(ev);
                }
            }

            var candTrks = byT.Keys.Where(t => !droneTrks.Contains(t) && !padTrks.Contains(t)).ToList();
            // Count distinct onset rows rather than raw polyphonic note count so 6-note chord strums do not
            // inflate the threshold and filter out legitimate monophonic solos/counter-melodies.
            var onsetCountByTrk = candTrks.ToDictionary(t => t, t => byT[t].Select(e => e.R0).Distinct().Count());
            int maxOnsets = onsetCountByTrk.Count > 0 ? onsetCountByTrk.Values.Max() : 0;
            var substTrks = candTrks.Where(t =>
                onsetCountByTrk[t] >= Math.Max(8, (int)(0.12 * maxOnsets))
                || (trkStats[t].Poly <= 0.35 && onsetCountByTrk[t] >= 12)).ToList();
            if (substTrks.Count >= 3)
            {
                foreach (int t in substTrks.ToList())
                {
                    var evsT = byT[t];
                    if (evsT.All(e => GmPrograms.Choirs.Contains(e.Prog)))
                    {
                        foreach (int t2 in substTrks)
                        {
                            if (t2 == t) continue;
                            var evsT2 = byT[t2];
                            if (!evsT2.All(e => GmPrograms.Choirs.Contains(e.Prog)) || evsT.Count != evsT2.Count)
                                continue;
                            if (trkStats[t].AvgPitch > trkStats[t2].AvgPitch &&
                                evsT.Zip(evsT2).All(pair =>
                                    Math.Abs(pair.First.R0 - pair.Second.R0) <= 1 &&
                                    (pair.First.Pitch - pair.Second.Pitch) is 3 or 4 or 5 or 7 or 8 or 9 or 12))
                            {
                                substTrks.Remove(t);
                                foreach (var e1 in evsT)
                                    e1.R1 = e1.R0;
                                break;
                            }
                        }
                    }
                }
            }

            bool IsMotoricStringOstinato(int tId)
            {
                var evsO = byT[tId];
                if (evsO.Count < 80 || trkStats[tId].AvgDur > 2.5 || trkStats[tId].AvgPitch < 52.0)
                    return false;
                if (!evsO.Any(e => GmPrograms.Violins.Contains(e.Prog) || GmPrograms.Gambas.Contains(e.Prog) || e.Prog is 48 or 49 or 50 or 51))
                    return false;
                var sO = evsO.OrderBy(x => x.R0).ToList();
                var chunks = new List<int>();
                for (int k = 0; k <= sO.Count - 16; k += 16)
                    chunks.Add(sO.Skip(k).Take(16).Select(x => x.Pitch).Distinct().Count());
                if (chunks.Count == 0)
                    return false;
                chunks.Sort();
                return chunks[chunks.Count / 2] <= 4;
            }

            bool IsKeyboardOrHarpOst(int tId) =>
                byT[tId].Any(e => GmPrograms.Pianos.Contains(e.Prog) || GmPrograms.Virginal.Contains(e.Prog) || GmPrograms.Harps.Contains(e.Prog)) &&
                trkStats[tId].AvgDur <= 5.0 &&
                trkStats[tId].AvgPitch >= 60.0;

            bool hasLongOstinato = candTrks.Any(t => (IsKeyboardOrHarpOst(t) && byT[t].Count >= 80) || IsMotoricStringOstinato(t));
            var ostinatoTrks = hasLongOstinato
                ? candTrks.Where(t => IsKeyboardOrHarpOst(t) || IsMotoricStringOstinato(t)).ToList()
                : new List<int>();
            bool hasOrchSolos = candTrks.Any(t =>
                !ostinatoTrks.Contains(t) &&
                byT[t].Any(e => GmPrograms.Flutes.Contains(e.Prog) ||
                                GmPrograms.Cornetts.Contains(e.Prog) ||
                                GmPrograms.Shawms.Contains(e.Prog) ||
                                GmPrograms.Choirs.Contains(e.Prog) ||
                                GmPrograms.Violins.Contains(e.Prog) ||
                                GmPrograms.Gambas.Contains(e.Prog)));

            if (ostinatoTrks.Count > 0 && hasOrchSolos && candTrks.Count >= 5)
            {
                var bassTrks = candTrks.Where(t =>
                    !ostinatoTrks.Contains(t) &&
                    (trkStats[t].AvgPitch <= 54.0 ||
                     byT[t].Any(e => GmPrograms.BassLute.Contains(e.Prog) || GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.Dulzian.Contains(e.Prog)) ||
                     (byT[t].Any(e => GmPrograms.Pizzicato.Contains(e.Prog)) && trkStats[t].AvgPitch < 56.0))).ToList();

                var rawStrTrks = candTrks.Where(t =>
                    !ostinatoTrks.Contains(t) && !bassTrks.Contains(t) &&
                    byT[t].Any(e => e.Prog is 48 or 49 or 50 or 51)).ToList();

                bool hasNonStrHighSolo = candTrks.Any(t =>
                    !ostinatoTrks.Contains(t) && !bassTrks.Contains(t) && !rawStrTrks.Contains(t) &&
                    trkStats[t].AvgPitch >= 64.0);

                List<int> strPadTrks;
                if (!hasNonStrHighSolo && rawStrTrks.Count > 0)
                {
                    var movingStrs = rawStrTrks.Where(t => trkStats[t].AvgDur <= 15.0 && trkStats[t].AvgPitch >= 65.0).ToList();
                    int? topMovStr = movingStrs.Count > 0 ? movingStrs.MaxBy(t => trkStats[t].AvgPitch) : null;
                    strPadTrks = rawStrTrks.Where(t => t != topMovStr).ToList();
                }
                else
                {
                    strPadTrks = rawStrTrks.Where(t =>
                        trkStats[t].AvgDur >= 8.0 || (trkStats[t].AvgDur * secPerRow) >= 0.60).ToList();
                }

                var soloTrks = candTrks.Where(t =>
                    !ostinatoTrks.Contains(t) && !strPadTrks.Contains(t) && !bassTrks.Contains(t)).ToList();

                // 3a. Normalize High-Register Ostinato
                foreach (int t in ostinatoTrks)
                {
                    var validPitches = byT[t].Where(e => e.Pitch >= 48).Select(e => e.Pitch).ToList();
                    double effAvgP = validPitches.Count > 0 ? validPitches.Average() : trkStats[t].AvgPitch;
                    int shiftOct = effAvgP >= 94.0 ? -24 : (effAvgP >= 80.0 ? -12 : 0);
                    var evsOst = byT[t].OrderBy(x => x.R0).ToList();
                    for (int idxOe = 0; idxOe < evsOst.Count; idxOe++)
                    {
                        var e = evsOst[idxOe];
                        if (e.Pitch < 48 && effAvgP >= 68.0)
                        {
                            e.R1 = e.R0;
                            continue;
                        }
                        if (idxOe + 1 < evsOst.Count && (e.R1 - e.R0) <= 2 && (evsOst[idxOe + 1].R0 - e.R1) == 1)
                            e.R1 = evsOst[idxOe + 1].R0;
                        if (shiftOct != 0)
                            e.Pitch += shiftOct;
                        while (e.Pitch > 91)
                            e.Pitch -= 12;
                        if (GmPrograms.Pianos.Contains(e.Prog))
                        {
                            e.Prog = 46;
                            e.Progs = [46];
                        }
                        e.PrefCh = 1;
                        e.Prio = 7;
                        e.Dyn = Math.Min(0.76, Math.Max(0.22, e.Dyn * 0.85));
                    }
                }

                // 3b. Pin Bass tracks to Ch 2
                int? primaryBassT = bassTrks.Count > 0
                    ? bassTrks.OrderBy(t => MusicMath.Round(trkStats[t].AvgPitch, 1)).ThenByDescending(t => byT[t].Count).First()
                    : null;
                foreach (int t in bassTrks)
                {
                    bool isPrimB = t == primaryBassT;
                    bool isMonoPedal = byT[t].Select(e => e.Pitch).Distinct().Count() <= 2 && bassTrks.Count >= 2 && !isPrimB;
                    bool isPadBass = byT[t].Any(e => e.Prog is 48 or 49 or 50 or 51) && trkStats[t].AvgDur >= 20.0 && bassTrks.Count >= 2 && !isPrimB;
                    foreach (var e in byT[t])
                    {
                        if (isMonoPedal)
                        {
                            e.R1 = e.R0;
                            continue;
                        }
                        if (e.Prog == 0 && trkStats[t].AvgPitch <= 48.0)
                        {
                            e.Prog = 33;
                            e.Progs = [33];
                        }
                        e.PrefCh = 2;
                        e.Prio = isPrimB ? 10 : (isPadBass ? 3 : 8);
                        e.Dyn = Math.Max(0.80, Math.Min(0.96, e.Dyn * 1.15));
                    }
                }

                // 3c. Route multi-track String Pads
                if (strPadTrks.Count > 0)
                {
                    int lowStrT = strPadTrks.MinBy(t => trkStats[t].AvgPitch);
                    int topStrT = strPadTrks.MaxBy(t => trkStats[t].AvgPitch);
                    foreach (int t in strPadTrks)
                    {
                        bool isLowS = t == lowStrT && trkStats[t].AvgPitch < 66.0;
                        foreach (var e in byT[t])
                        {
                            e.PrefCh = isLowS ? 2 : 1;
                            e.Prio = 4;
                            e.Dyn = Math.Max(0.68, Math.Min(0.85, e.Dyn));
                        }
                    }

                    var topStrEvs = byT[topStrT].OrderBy(x => x.R0).ToList();
                    for (int idxSe = 0; idxSe < topStrEvs.Count; idxSe++)
                    {
                        var e = topStrEvs[idxSe];
                        int durSe = e.R1 - e.R0;
                        bool hasNeighborShort =
                            (idxSe > 0 && (topStrEvs[idxSe - 1].R1 - topStrEvs[idxSe - 1].R0) <= 4 && (e.R0 - topStrEvs[idxSe - 1].R0) <= 4) ||
                            (idxSe + 1 < topStrEvs.Count && (topStrEvs[idxSe + 1].R1 - topStrEvs[idxSe + 1].R0) <= 4 && (topStrEvs[idxSe + 1].R0 - e.R0) <= 4);
                        bool noSoloOverlapping = !soloTrks.Any(stT => byT[stT].Any(so => so.R0 < e.R1 && so.R1 > e.R0));
                        if ((durSe <= 4 && hasNeighborShort) || (noSoloOverlapping && trkStats[topStrT].AvgDur <= 12.0))
                        {
                            bool activeSoloNew = soloTrks.Any(stT => byT[stT].Any(so => so.R0 < e.R1 && so.R1 > e.R0 && (e.R0 - so.R0) < 12));
                            if (!activeSoloNew)
                            {
                                e.PrefCh = 0;
                                e.Prio = 12;
                                e.Dyn = Math.Max(0.88, Math.Min(1.00, e.Dyn * 1.20));
                                foreach (int stT in soloTrks)
                                {
                                    foreach (var so in byT[stT])
                                    {
                                        if (so.R0 <= e.R0 - 12 && so.R1 > e.R0)
                                            so.R1 = e.R0;
                                    }
                                }
                            }
                        }
                    }

                    foreach (int stT in soloTrks)
                    {
                        foreach (var so in byT[stT])
                        {
                            if (so.Progs.Overlaps(GmPrograms.Choirs))
                            {
                                bool matchedStr = false;
                                foreach (int strT in strPadTrks)
                                {
                                    foreach (var es in byT[strT])
                                    {
                                        if (es.R0 < so.R1 && es.R1 > so.R0)
                                        {
                                            so.Progs.UnionWith(es.Progs);
                                            matchedStr = true;
                                            break;
                                        }
                                    }
                                    if (matchedStr)
                                        break;
                                }
                            }
                        }
                    }
                }

                // 3d. Sectional Solo Lead & Duet Voice Sovereignty
                (double Sal, double AvgP) SoloSalienceInWindow(int trkId, int w0, int w1)
                {
                    var wEvs = byT[trkId].Where(x => x.R0 < w1 && x.R1 > w0).ToList();
                    if (wEvs.Count == 0)
                        return (-1e9, 0.0);
                    double spanBars = Math.Max(1.0, (w1 - w0) / (double)Math.Max(4, barRows));
                    int uniqP = wEvs.Select(x => x.Pitch).Distinct().Count();
                    double rawAct = Math.Min(2.2, wEvs.Count / (spanBars * 1.5));
                    double varietyScale = wEvs.Count >= 12 ? Math.Min(1.0, uniqP / 5.0) : 1.0;
                    double activity = rawAct * (0.35 + 0.65 * varietyScale);
                    double contour = Math.Min(1.5, uniqP / 4.0);
                    double avgP = wEvs.Average(x => x.Pitch);
                    double avgD = wEvs.Average(x => x.Dyn);
                    double regScore = Math.Max(-0.5, Math.Min(1.2, (avgP - 58.0) / 18.0));
                    return (1.15 * activity + 0.70 * contour + 0.60 * avgD + 0.55 * regScore, avgP);
                }

                foreach (int t in soloTrks)
                {
                    var evsT = byT[t];
                    if (evsT.Count == 0)
                        continue;
                    int r0T = evsT.Min(e => e.R0);
                    int r1T = evsT.Max(e => e.R1);
                    int superiorOvlCnt = 0;
                    var supFlags = new List<bool>(evsT.Count);
                    var salCache = new Dictionary<int, bool>();

                    foreach (var e in evsT)
                    {
                        bool isSup = false;
                        foreach (int tO in soloTrks)
                        {
                            if (tO == t) continue;
                            var ovlEos = byT[tO].Where(eo => eo.R0 < e.R1 && eo.R1 > e.R0).ToList();
                            if (ovlEos.Count > 0)
                            {
                                if (!salCache.TryGetValue(tO, out bool otWins))
                                {
                                    int r0O = byT[tO].Min(x => x.R0);
                                    int r1O = byT[tO].Max(x => x.R1);
                                    int w0 = Math.Max(r0T, r0O);
                                    int w1 = Math.Min(r1T, r1O);
                                    var (sMe, pMe) = SoloSalienceInWindow(t, w0, w1);
                                    var (sOt, pOt) = SoloSalienceInWindow(tO, w0, w1);
                                    otWins = (sOt > sMe + 0.25) || (Math.Abs(sOt - sMe) <= 0.25 && pOt >= pMe + 3.0);
                                    salCache[tO] = otWins;
                                }
                                if (otWins)
                                {
                                    if (ovlEos.All(eo => eo.Pitch <= e.Pitch - 2 && (eo.R1 - eo.R0) >= 24))
                                        continue;
                                    isSup = true;
                                    break;
                                }
                            }
                        }
                        supFlags.Add(isSup);
                        if (isSup)
                            superiorOvlCnt++;
                    }

                    bool hasSuperiorLead = superiorOvlCnt >= 0.50 * evsT.Count;
                    if (!hasSuperiorLead)
                    {
                        foreach (var e in evsT)
                        {
                            e.PrefCh = 0;
                            e.Prio = 12;
                            e.Dyn = Math.Max(0.88, Math.Min(1.00, e.Dyn * 1.25));
                        }
                    }
                    else
                    {
                        bool ostActiveHere = ostinatoTrks.Any(ot => byT[ot].Any(oe => oe.R0 < r1T && oe.R1 > r0T));
                        if (ostActiveHere && evsT.Any(e => e.Prog is 48 or 49 or 50 or 51) && trkStats[t].AvgDur >= 6.0)
                        {
                            foreach (var e in evsT)
                            {
                                bool hasHigherNow = soloTrks.Any(tO => tO != t &&
                                    byT[tO].Any(eo => eo.R0 < e.R1 && eo.R1 > e.R0 && eo.Pitch >= e.Pitch + 2));
                                if (!hasHigherNow)
                                {
                                    e.PrefCh = 0;
                                    e.Prio = 11;
                                    e.Dyn = Math.Max(0.85, Math.Min(0.98, e.Dyn * 1.20));
                                }
                                else
                                {
                                    e.R1 = e.R0;
                                }
                            }
                        }
                        else
                        {
                            int duetPrio = ostActiveHere ? 5 : 8;
                            for (int idxE = 0; idxE < evsT.Count; idxE++)
                            {
                                var e = evsT[idxE];
                                if (!supFlags[idxE])
                                {
                                    e.PrefCh = 0;
                                    e.Prio = 11;
                                    e.Dyn = Math.Max(0.86, Math.Min(1.00, e.Dyn * 1.20));
                                }
                                else
                                {
                                    e.PrefCh = 1;
                                    e.Prio = duetPrio;
                                    e.Dyn = Math.Max(0.78, Math.Min(0.92, e.Dyn * 1.15));
                                }
                            }
                        }
                    }
                }
            }
            else if (padTrks.Count > 0 && candTrks.Count > 0)
            {
                // Windowed/section-local melodic salience: evaluate active melodic candidates per musical window
                // so a late-entering high solo (e.g. a high solo instrument entering late in the piece) never demotes the active Lead
                // in earlier sections (bars 1..16).
                int winRows = Math.Max(barRows * 4, 32);
                int numWins = Math.Max(1, (totalRows + winRows - 1) / winRows);
                var melCapable = candTrks.Where(t => trkStats[t].Poly <= 0.50).ToList();
                var winTopTrk = new int?[numWins];
                var winTopAvg = new double[numWins];
                for (int w = 0; w < numWins; w++)
                {
                    int w0 = w * winRows;
                    int w1 = w0 + winRows;
                    var activeInWin = melCapable
                        .Where(t => byT[t].Any(e => e.R0 < w1 && e.R1 > w0))
                        .OrderByDescending(t => MusicMath.Round(trkStats[t].AvgPitch, 1))
                        .ThenByDescending(t => onsetCountByTrk.GetValueOrDefault(t, byT[t].Count))
                        .ThenBy(t => t)
                        .ToList();
                    if (activeInWin.Count > 0)
                    {
                        winTopTrk[w] = activeInWin[0];
                        winTopAvg[w] = trkStats[activeInWin[0]].AvgPitch;
                    }
                }

                foreach (int t in candTrks)
                {
                    bool isMelCapable = trkStats[t].Poly <= 0.50;
                    bool isLowBass = trkStats[t].AvgPitch <= 48.0 && candTrks.Count >= 2;
                    foreach (var e in byT[t])
                    {
                        int w = Math.Clamp(e.R0 / winRows, 0, numWins - 1);
                        if (isMelCapable && winTopTrk[w] is { } topT && trkStats[t].AvgPitch >= winTopAvg[w] - 3.0)
                        {
                            int melPrio = t == topT ? 12 : 11;
                            e.PrefCh = 0;
                            e.Prio = Math.Max(e.Prio, melPrio);
                        }
                        else if (isLowBass)
                        {
                            e.PrefCh = 1;
                            e.Prio = Math.Max(e.Prio, 7);
                        }
                        else
                        {
                            e.PrefCh = 1;
                            e.Prio = Math.Max(e.Prio, 6);
                        }
                    }
                }
            }
            else if (substTrks.Count >= 3)
            {
                var monoTrks = substTrks.Where(t => trkStats[t].Poly <= 0.20).ToList();
                if (monoTrks.Count == substTrks.Count)
                {
                    var rankedT = substTrks
                        .OrderByDescending(t => MusicMath.Round(trkStats[t].AvgPitch, 1))
                        .ThenBy(t => t)
                        .ToList();
                    int topT = rankedT[0];
                    double topAvg = trkStats[topT].AvgPitch;
                    if (topAvg >= 84.0 && rankedT.Count >= 2 && (topAvg - trkStats[rankedT[1]].AvgPitch) >= 14.0)
                    {
                        foreach (var e in byT[topT])
                            e.Pitch -= 12;
                        var st = trkStats[topT];
                        trkStats[topT] = st with { AvgPitch = st.AvgPitch - 12.0 };
                    }
                    int lowestT = rankedT[^1];
                    double lowestAvg = trkStats[lowestT].AvgPitch;
                    var trkRole = new Dictionary<int, int> { [topT] = 0, [lowestT] = 2 };
                    for (int i = 1; i < rankedT.Count - 1; i++)
                    {
                        int t = rankedT[i];
                        trkRole[t] = (trkStats[t].AvgPitch - lowestAvg <= 3.0 && trkStats[t].AvgPitch < 60.5) ? 2 : 1;
                    }
                    var lowTrks = rankedT.Where(t => trkRole.GetValueOrDefault(t) == 2).ToList();
                    if (lowTrks.Count >= 2)
                    {
                        var lowProgs = lowTrks.Select(t => byT[t][0].Prog).ToList();
                        if (lowProgs.Distinct().Count() > 1)
                        {
                            int canonBassProg = lowProgs.Contains(70) ? 70 : lowProgs[^1];
                            foreach (int t in lowTrks)
                            {
                                foreach (var e in byT[t])
                                {
                                    e.Prog = canonBassProg;
                                    e.Progs = [canonBassProg];
                                }
                            }
                        }
                    }
                    foreach (var ev in cleanEvents)
                    {
                        if (trkRole.TryGetValue(ev.Trk, out int role))
                        {
                            ev.PrefCh = role;
                            if (role == 0)
                            {
                                ev.Prio = Math.Max(ev.Prio, 12);
                                ev.Dyn = Math.Max(0.85, Math.Min(1.00, ev.Dyn * 1.25));
                            }
                            else if (role == 1 && ev.Trk == rankedT[1] && rankedT.Count >= 4)
                            {
                                ev.Prio = Math.Max(ev.Prio, 8);
                            }
                            else if (role == 2 && lowestAvg >= 58.0)
                            {
                                ev.Pitch -= 12;
                                ev.Prio = Math.Max(ev.Prio, 9);
                            }
                        }
                    }
                }
                else if (monoTrks.Count >= 2 && substTrks.Count == 3)
                {
                    var rankedMono = monoTrks
                        .OrderByDescending(t => MusicMath.Round(trkStats[t].AvgPitch, 1))
                        .ThenBy(t => t)
                        .ToList();
                    var trkRole = new Dictionary<int, int>
                    {
                        [rankedMono[0]] = 0,
                        [rankedMono[1]] = 1,
                    };
                    foreach (int ct in substTrks.Where(t => !monoTrks.Contains(t)))
                        trkRole[ct] = 2;
                    foreach (var ev in cleanEvents)
                    {
                        if (trkRole.TryGetValue(ev.Trk, out int role))
                            ev.PrefCh = role;
                    }
                }
                else if (substTrks.Count >= 4 || candTrks.Count >= 5)
                {
                    bool hasPianoArp = substTrks.Any(t =>
                        byT[t].Any(e => GmPrograms.Pianos.Contains(e.Prog)) && trkStats[t].AvgDur <= 4.0);
                    if (hasPianoArp)
                    {
                        foreach (int t in candTrks)
                        {
                            var st = trkStats[t];
                            var tProgs = byT[t].Select(e => e.Prog).ToHashSet();
                            if (st.AvgPitch <= 52.0)
                            {
                                foreach (var e in byT[t])
                                    e.PrefCh = 2;
                            }
                            else if (tProgs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p) || GmPrograms.Shawms.Contains(p) || GmPrograms.Flutes.Contains(p) || GmPrograms.Violins.Contains(p)) &&
                                     !tProgs.Overlaps(GmPrograms.Pianos) &&
                                     st.Poly <= 0.15 && st.AvgDur >= 4.0 && st.AvgPitch >= 60.0)
                            {
                                if (st.AvgDur <= 8.5 || st.AvgPitch >= 68.0 || tProgs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p) || GmPrograms.Shawms.Contains(p) || GmPrograms.Flutes.Contains(p)))
                                {
                                    foreach (var e in byT[t])
                                    {
                                        e.PrefCh = 0;
                                        e.Prio = Math.Max(e.Prio, 12);
                                    }
                                }
                                else
                                {
                                    foreach (var e in byT[t])
                                    {
                                        e.PrefCh = 1;
                                        e.Prio = Math.Min(e.Prio, 6);
                                    }
                                }
                            }
                            else if (tProgs.Overlaps(GmPrograms.Pianos) &&
                                     substTrks.Any(t2 => t2 != t && trkStats[t2].AvgPitch >= 66.0 && !byT[t2].Any(e => GmPrograms.Pianos.Contains(e.Prog))))
                            {
                                foreach (var e in byT[t])
                                {
                                    e.PrefCh = 1;
                                    e.Prio = Math.Min(e.Prio, 5);
                                }
                            }
                        }
                    }
                    else
                    {
                        // Full Symphonic / Large Orchestral Score
                        var non80Buckets = new List<(int Idx, QuantizedEvent Ev)>[totalRows];
                        for (int r = 0; r < totalRows; r++)
                            non80Buckets[r] = [];
                        for (int oIdx = 0; oIdx < cleanEvents.Count; oIdx++)
                        {
                            var o = cleanEvents[oIdx];
                            if (o.Vel != 80)
                            {
                                int rEnd = Math.Min(totalRows, o.R1);
                                for (int rx = Math.Max(0, o.R0); rx < rEnd; rx++)
                                    non80Buckets[rx].Add((oIdx, o));
                            }
                        }
                        foreach (var e in cleanEvents)
                        {
                            if (e.Vel == 80)
                            {
                                var seenOids = new HashSet<int>();
                                int maxOvlV = -1;
                                bool tooLoud = false;
                                int rEnd = Math.Min(totalRows, e.R1);
                                for (int rx = Math.Max(0, e.R0); rx < rEnd; rx++)
                                {
                                    foreach (var (oIdx, o) in non80Buckets[rx])
                                    {
                                        if (o.Trk != e.Trk && seenOids.Add(oIdx))
                                        {
                                            if (o.Vel > 55)
                                            {
                                                tooLoud = true;
                                                break;
                                            }
                                            if (o.Vel > maxOvlV)
                                                maxOvlV = o.Vel;
                                        }
                                    }
                                    if (tooLoud)
                                        break;
                                }
                                if (!tooLoud && seenOids.Count >= 3 && maxOvlV <= 55)
                                {
                                    int newV = maxOvlV + 6;
                                    e.Dyn *= newV / 80.0;
                                    e.Vel = newV;
                                }
                            }
                        }

                        var symBassTrks = candTrks.Where(t =>
                            trkStats[t].AvgPitch <= 48.0 ||
                            (trkStats[t].AvgPitch <= 53.0 && !byT[t].Any(e => GmPrograms.Cornetts.Contains(e.Prog) || GmPrograms.Flutes.Contains(e.Prog) || GmPrograms.Shawms.Contains(e.Prog) || GmPrograms.Chalumeau.Contains(e.Prog))) ||
                            (byT[t].Any(e => GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.BassLute.Contains(e.Prog) || GmPrograms.Dulzian.Contains(e.Prog)) && trkStats[t].AvgPitch < 56.0)).ToList();

                        int? primSymBass = symBassTrks.Count > 0
                            ? symBassTrks.OrderBy(t => byT[t].Any(e => GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.BassLute.Contains(e.Prog) || e.Prog is 48 or 49) ? 0 : 1)
                                         .ThenBy(t => MusicMath.Round(trkStats[t].AvgPitch, 1))
                                         .ThenByDescending(t => byT[t].Count)
                                         .First()
                            : null;

                        foreach (int t in symBassTrks)
                        {
                            bool isPb = t == primSymBass;
                            var evsSb = byT[t].OrderBy(x => x.R0).ToList();
                            for (int idxSb = 0; idxSb < evsSb.Count; idxSb++)
                            {
                                var e = evsSb[idxSb];
                                if (e.IsCodaSynth)
                                    continue;
                                if (e.Pitch >= 55 && cleanEvents.Any(o => !ReferenceEquals(o, e) && o.Pitch < 55 && o.R0 <= e.R0 && e.R0 < o.R1))
                                {
                                    e.PrefCh = 1;
                                    e.Prio = e.Vel >= 60 ? 8 : 5;
                                    continue;
                                }
                                e.PrefCh = 2;
                                e.Prio = (!isPb && (e.R1 - e.R0) <= 32) ? 11 : (isPb ? 10 : 8);
                                if (isPb && (e.R1 - e.R0) >= 32 && idxSb + 1 < evsSb.Count)
                                {
                                    int gapSb = evsSb[idxSb + 1].R0 - e.R1;
                                    if (gapSb > 0 && gapSb <= 16 &&
                                        cleanEvents.Any(o => !symBassTrks.Contains(o.Trk) && o.R0 <= e.R1 && o.R1 >= evsSb[idxSb + 1].R0))
                                    {
                                        e.R1 = evsSb[idxSb + 1].R0;
                                    }
                                }
                            }
                        }

                        var symPadTrks = candTrks.Where(t =>
                            !symBassTrks.Contains(t) &&
                            !byT[t].Any(e => GmPrograms.Cornetts.Contains(e.Prog) || GmPrograms.Shawms.Contains(e.Prog) || GmPrograms.Flutes.Contains(e.Prog)) &&
                            ((trkStats[t].Poly >= 0.45 && trkStats[t].AvgPitch < 66.0) || byT[t].Any(e => e.IsTremPad))).ToList();

                        foreach (int t in symPadTrks)
                        {
                            foreach (var e in byT[t])
                            {
                                if (e.IsCodaSynth)
                                    continue;
                                e.PrefCh = symBassTrks.Count > 0 ? 1 : (e.Pitch < 50 ? 2 : 1);
                                e.Prio = e.Pitch < 50 ? 3 : 4;
                            }
                        }

                        var symMelTrks = candTrks.Where(t => !symBassTrks.Contains(t) && !symPadTrks.Contains(t)).ToList();
                        var topMelNotes = new List<QuantizedEvent>();
                        foreach (int t in symMelTrks)
                        {
                            var byR0M = new Dictionary<int, List<QuantizedEvent>>();
                            foreach (var e in byT[t])
                            {
                                if (!byR0M.TryGetValue(e.R0, out var gList))
                                {
                                    gList = [];
                                    byR0M[e.R0] = gList;
                                }
                                gList.Add(e);
                            }
                            foreach (var grpM in byR0M.Values)
                            {
                                grpM.Sort((a, b) => b.Pitch.CompareTo(a.Pitch));
                                topMelNotes.Add(grpM[0]);
                                foreach (var lowE in grpM.Skip(1))
                                {
                                    lowE.PrefCh = symBassTrks.Count > 0 ? 1 : (lowE.Pitch <= 50 ? 2 : 1);
                                    lowE.Prio = 3;
                                }
                            }
                        }

                        var movingMelNotes = topMelNotes.Where(e => (e.R1 - e.R0) is >= 2 and <= 24).ToList();
                        var movingByTrk = new Dictionary<int, List<QuantizedEvent>>();
                        foreach (var mo in topMelNotes)
                        {
                            if (mo.R1 - mo.R0 <= 16)
                            {
                                if (!movingByTrk.TryGetValue(mo.Trk, out var mList))
                                {
                                    mList = [];
                                    movingByTrk[mo.Trk] = mList;
                                }
                                mList.Add(mo);
                            }
                        }

                        foreach (var e in topMelNotes)
                        {
                            if (e.IsCodaSynth)
                                continue;
                            int durE = e.R1 - e.R0;
                            var ovlMoving = movingMelNotes.Where(o => !ReferenceEquals(o, e) && o.Trk != e.Trk && o.R0 < e.R1 && o.R1 > e.R0).ToList();
                            int ovlSpan = ovlMoving.Sum(o => Math.Min(e.R1, o.R1) - Math.Max(e.R0, o.R0));
                            bool isPhraseResolution = movingByTrk.TryGetValue(e.Trk, out var mTrkList) &&
                                mTrkList.Any(prevM => !ReferenceEquals(prevM, e) && prevM.R0 < e.R0 && (e.R0 - prevM.R1) is >= 0 and <= 4);

                            if (durE >= 32 && !isPhraseResolution && ovlMoving.Count >= 3 && ovlSpan >= durE * 0.50)
                            {
                                bool isLouderSoloHold = ovlMoving.All(o => e.Vel >= o.Vel + 12);
                                e.PrefCh = 1;
                                e.Prio = isLouderSoloHold ? 11 : 4;
                                continue;
                            }

                            bool hasHigherMoving = ovlMoving.Any(o => o.Trk != e.Trk && o.Pitch >= e.Pitch + 4 && o.R0 <= e.R0 && e.R0 < o.R1);
                            if (!hasHigherMoving)
                            {
                                e.PrefCh = 0;
                                e.Prio = (e.Vel >= 95 && e.Progs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p))) ? 13 : 12;
                            }
                            else
                            {
                                bool isHeroicCounter = e.Vel >= 52 || e.Progs.Any(p => GmPrograms.Cornetts.Contains(p) || GmPrograms.Sackbuts.Contains(p) || GmPrograms.Shawms.Contains(p));
                                e.PrefCh = 1;
                                e.Prio = isHeroicCounter ? 11 : 7;
                            }
                        }
                    }
                }
            }
            else if (candTrks.Count >= 2)
            {
                // Generic windowed fallback when byT.Count >= 3 has neither pad/ostinato nor substTrks >= 3:
                // pin highest active melodic voice per window to Ch0, lowest bass (<= 50) to Ch2, others to Ch1.
                int winRows = Math.Max(barRows * 4, 32);
                int numWins = Math.Max(1, (totalRows + winRows - 1) / winRows);
                var melCapable = candTrks.Where(t => trkStats[t].Poly <= 0.50).ToList();
                var pool = melCapable.Count > 0 ? melCapable : candTrks;
                int lowestT = candTrks.MinBy(t => trkStats[t].AvgPitch);
                bool hasTrueBass = trkStats[lowestT].AvgPitch <= 50.0;

                for (int w = 0; w < numWins; w++)
                {
                    int w0 = w * winRows;
                    int w1 = w0 + winRows;
                    var activeInWin = pool
                        .Where(t => byT[t].Any(e => e.R0 < w1 && e.R1 > w0))
                        .OrderByDescending(t => MusicMath.Round(trkStats[t].AvgPitch, 1))
                        .ThenByDescending(t => onsetCountByTrk.GetValueOrDefault(t, byT[t].Count))
                        .ThenBy(t => t)
                        .ToList();
                    int? topT = activeInWin.Count > 0 ? activeInWin[0] : null;
                    double topAvg = topT is { } tt ? trkStats[tt].AvgPitch : 0.0;

                    foreach (int t in candTrks)
                    {
                        foreach (var e in byT[t])
                        {
                            if (e.R0 < w0 || e.R0 >= w1)
                                continue;
                            if (topT is { } leadId
                                && trkStats[t].AvgPitch >= topAvg - 3.0
                                && (trkStats[t].Poly <= 0.50 || (melCapable.Count == 0 && t == leadId)))
                            {
                                e.PrefCh = 0;
                                e.Prio = Math.Max(e.Prio, t == leadId ? 11 : 10);
                            }
                            else if (hasTrueBass && t == lowestT)
                            {
                                e.PrefCh = 2;
                                e.Prio = Math.Max(e.Prio, 8);
                            }
                            else
                            {
                                e.PrefCh = 1;
                                e.Prio = Math.Max(e.Prio, 6);
                            }
                        }
                    }
                }
            }
        }

        return cleanEvents;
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

    private static int ComputeDuckedSustainForNewNote(
        QuantizedEvent ev,
        int eid,
        int inst,
        InstrumentDef insDef,
        int scaledS,
        double curLufs,
        bool isLeadVoice,
        bool isBassVoice,
        bool isSectionTutti,
        List<QuantizedEvent> distinct,
        List<double> activeVoicesLufs,
        double? ch0Lufs,
        bool allowClassicFallback = true)
    {
        int effBaseS = EffectiveBaseS(insDef);
        double curActLufs = curLufs;
        if (effBaseS > 0 && scaledS > 0 && scaledS < effBaseS)
            curActLufs += 20.0 * Math.Log10(scaledS / (double)effBaseS);
        double minVoiceLufs = activeVoicesLufs.Count > 0 ? activeVoicesLufs.Min() : curActLufs;
        double softThresh = isBassVoice ? -26.0 : -28.0;

        if (curLufs <= softThresh && ev.Dyn >= 0.45 && !insDef.IsUnpitchedPerc)
        {
            scaledS = Math.Max(effBaseS - 1, scaledS);
        }
        else if (isLeadVoice)
        {
            double maxAccDyn = ev.Vel >= 60
                ? distinct.Where(e => e.Id != eid).Select(e => e.Dyn).DefaultIfEmpty(0.0).Max()
                : ev.Dyn;
            var accLufsList = activeVoicesLufs.Skip(1).ToList();
            double maxAccLufs = accLufsList.Count > 0 ? accLufsList.Max() : curActLufs;
            bool isPadOverDelicateSolo = minVoiceLufs < -30.0 &&
                                         curActLufs > minVoiceLufs + 3.5 &&
                                         ((ev.R1 - ev.R0) >= 8 || ev.PrefCh != 0);
            bool isLoudLeadOverSoftAcc = accLufsList.Count > 0 &&
                                         effBaseS >= 11 &&
                                         curActLufs > maxAccLufs + 4.5;
            if (isPadOverDelicateSolo)
            {
                int duckAmount = (int)(Math.Min(3.0, Math.Max(0.0, (curActLufs - minVoiceLufs) / 3.0) * ev.Dyn) + 0.5);
                scaledS = Math.Max(Math.Min(8, scaledS), scaledS - duckAmount);
            }
            else if (isLoudLeadOverSoftAcc)
            {
                double excessDb = curActLufs - (maxAccLufs + 3.5);
                int targetS = MusicMath.RoundToInt(scaledS * Math.Pow(10.0, -excessDb / 20.0));
                scaledS = Math.Max(Math.Min(8, scaledS), Math.Min(scaledS - 1, targetS));
            }
            else if (!insDef.IsAutotunedMelodic)
            {
                if (ev.Dyn >= 0.65 || maxAccDyn >= 0.70)
                    scaledS = Math.Max(effBaseS - 1, scaledS);
                else
                {
                    double leadDyn = Math.Min(1.0, Math.Max(ev.Dyn, maxAccDyn) * 1.15);
                    scaledS = Math.Max(scaledS, (int)(effBaseS * leadDyn + 0.5));
                }
            }
        }
        else
        {
            bool isTuttiBass = allowClassicFallback
                && isBassVoice
                && inst is (35 or 38 or 71)
                && !insDef.IsAutotunedMelodic
                && !insDef.IsAutotunedPerc
                && string.IsNullOrEmpty(insDef.SidFontEntryId)
                && isSectionTutti;
            if (!isBassVoice && minVoiceLufs < -30.0 && curActLufs > minVoiceLufs + 2.5)
            {
                int duckAmount = (int)(Math.Min(4.0, Math.Max(0.0, (curActLufs - minVoiceLufs) / 2.5) * ev.Dyn) + 0.5);
                scaledS = Math.Max(Math.Min(6, scaledS), scaledS - duckAmount);
            }
            else if (!isTuttiBass && ch0Lufs is { } c0L && curActLufs > c0L + 1.2)
            {
                int duckAmount = (int)(Math.Min(3.0, Math.Max(0.0, (curActLufs - c0L) / 2.5) * ev.Dyn) + 0.5);
                scaledS = Math.Max(Math.Min(6, scaledS), scaledS - duckAmount);
            }
            if (isTuttiBass && minVoiceLufs >= -29.0)
                scaledS = Math.Max(effBaseS - 1, scaledS);
        }

        int minSFloor = effBaseS >= 2 ? 1 : 0;
        return Math.Max(minSFloor, Math.Min(effBaseS, scaledS));
    }

    private static int ComputeDuckedSustainForResume(
        QuantizedEvent sEv,
        int instS,
        InstrumentDef insDefS,
        int scaledSCont,
        double curLufsS,
        bool isLeadS,
        bool isBassS,
        bool isTuttiS,
        List<double> otherLufsS,
        double? ch0LufsS,
        Dictionary<string, LoudnessProfileEntry> songLufsProfile,
        bool allowClassicFallback = true)
    {
        int effBaseSS = EffectiveBaseS(insDefS);
        double curActLufsS = curLufsS;
        if (effBaseSS > 0 && scaledSCont > 0 && scaledSCont < effBaseSS)
            curActLufsS += 20.0 * Math.Log10(scaledSCont / (double)effBaseSS);
        double selfDuckLufs = MidiParser.GetInstLufs(instS, sEv.Pitch, forDucking: true, profileDict: songLufsProfile, isPercussion: insDefS.IsPercussion);
        if (effBaseSS > 0 && scaledSCont > 0 && scaledSCont < effBaseSS)
            selfDuckLufs += 20.0 * Math.Log10(scaledSCont / (double)effBaseSS);
        double minLufsS = otherLufsS.Count > 0 ? Math.Min(selfDuckLufs, otherLufsS.Min()) : selfDuckLufs;
        double softThreshS = isBassS ? -26.0 : -28.0;

        if (curLufsS <= softThreshS && sEv.Dyn >= 0.45 && !insDefS.IsUnpitchedPerc)
        {
            scaledSCont = Math.Max(effBaseSS - 1, scaledSCont);
        }
        else if (isLeadS)
        {
            double maxAccLufsS = otherLufsS.Count > 0 ? otherLufsS.Max() : curActLufsS;
            if (minLufsS < -30.0 && curActLufsS > minLufsS + 3.5 && ((sEv.R1 - sEv.R0) >= 8 || sEv.PrefCh != 0))
            {
                int duckS = (int)(Math.Min(3.0, Math.Max(0.0, (curActLufsS - minLufsS) / 3.0) * sEv.Dyn) + 0.5);
                scaledSCont = Math.Max(Math.Min(8, scaledSCont), scaledSCont - duckS);
            }
            else if (otherLufsS.Count > 0 && effBaseSS >= 11 && curActLufsS > maxAccLufsS + 4.5)
            {
                double excessS = curActLufsS - (maxAccLufsS + 3.5);
                int duckS = (int)(Math.Min(5.0, Math.Max(1.0, excessS / 2.0)) + 0.5);
                scaledSCont = Math.Max(Math.Min(8, scaledSCont), scaledSCont - duckS);
            }
        }
        else
        {
            bool isTbS = allowClassicFallback
                && isBassS
                && instS is (35 or 38 or 71)
                && !insDefS.IsAutotunedMelodic
                && !insDefS.IsAutotunedPerc
                && string.IsNullOrEmpty(insDefS.SidFontEntryId)
                && isTuttiS;
            if (!isBassS && minLufsS < -30.0 && curActLufsS > minLufsS + 2.5)
            {
                int duckS = (int)(Math.Min(4.0, Math.Max(0.0, (curActLufsS - minLufsS) / 2.5) * sEv.Dyn) + 0.5);
                scaledSCont = Math.Max(Math.Min(6, scaledSCont), scaledSCont - duckS);
            }
            else if (!isTbS && ch0LufsS is { } c0Ls && curActLufsS > c0Ls + 1.2)
            {
                int duckS = (int)(Math.Min(3.0, Math.Max(0.0, (curActLufsS - c0Ls) / 2.5) * sEv.Dyn) + 0.5);
                scaledSCont = Math.Max(Math.Min(6, scaledSCont), scaledSCont - duckS);
            }
        }

        int minSSr = effBaseSS >= 2 ? 1 : 0;
        return Math.Max(minSSr, Math.Min(effBaseSS, scaledSCont));
    }
}
