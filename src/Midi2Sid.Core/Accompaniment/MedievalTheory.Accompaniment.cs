namespace Midi2Sid.Core.Accompaniment;

public static partial class MedievalTheory
{
    public static (List<QuantizedEvent> Events, string ResolvedStyle) GenerateMedievalAccompaniment(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        int division = 480,
        int grid = 120,
        string? midiPath = null,
        bool force = false,
        string style = "auto",
        MidiMetadata? midiMeta = null,
        int numSids = 1)
    {
        if (quantizedEvents.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], "discantus");

        var percEvs = quantizedEvents.Where(e => GmPrograms.AllPercProgs.Contains(e.Prog)).Select(e => e.Clone()).ToList();
        var melEvs = quantizedEvents.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        if (melEvs.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], "discantus");

        var rowCounts = new int[Math.Max(1, totalRows)];
        foreach (var ev in melEvs)
        {
            int end = Math.Min(totalRows, ev.R1);
            for (int r = Math.Max(0, ev.R0); r < end; r++)
                rowCounts[r]++;
        }

        int maxPoly = rowCounts.Length > 0 ? rowCounts.Max() : 0;
        int activeRows = rowCounts.Count(rc => rc > 0);
        double avgPoly = activeRows > 0 ? rowCounts.Sum() / (double)Math.Max(1, activeRows) : 0.0;
        double monoRatio = rowCounts.Count(rc => rc == 1) / (double)Math.Max(1, activeRows);

        var meter = ExtractMeterAndKey(midiMeta, midiPath, melEvs, division, grid);
        int barRows = meter.BarRows;
        int beatRows = meter.BeatRows;
        int numBeats = meter.NumBeats;
        bool isTriple = meter.IsTriple;
        bool isCompoundDuple = meter.IsCompoundDuple;

        var byTrk = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var e in melEvs)
        {
            if (!byTrk.TryGetValue(e.Trk, out var list))
            {
                list = [];
                byTrk[e.Trk] = list;
            }
            list.Add(e);
        }
        int maxTrkLen = byTrk.Values.Max(v => v.Count);
        int leadTrk = byTrk.Keys.MaxBy(t =>
            byTrk[t].Average(e => e.Pitch) + (byTrk[t].Count >= 0.4 * maxTrkLen ? 12.0 : -24.0));
        var leadEvsInit = byTrk[leadTrk].OrderBy(x => x.R0).ToList();

        var modeInfo = DetectMedievalMode(melEvs, leadEvsInit, meter.KsSf, meter.KsMi, beatRows);
        int finalis = modeInfo.Finalis;
        string modeName = modeInfo.ModeName;
        int[] scalePcs = modeInfo.ScalePcs;
        var scaleSet = scalePcs.ToHashSet();
        var fictaProfile = modeInfo.Ficta;

        var allProgs = new HashSet<int>();
        foreach (var e in melEvs)
            allProgs.UnionWith(EffectiveProgs(e));

        string baseName = Path.GetFileName(midiPath ?? string.Empty).ToLowerInvariant();
        bool isBrass = allProgs.Overlaps(GmPrograms.Cornetts) || allProgs.Overlaps(GmPrograms.Sackbuts);
        bool isShawm = allProgs.Overlaps(GmPrograms.Shawms);
        bool isKrummOrig = allProgs.Overlaps(GmPrograms.Krummhorn);
        bool isBowed = allProgs.Overlaps(GmPrograms.Violins) || allProgs.Overlaps(GmPrograms.Gambas) || allProgs.Overlaps(GmPrograms.Cellos);
        bool isOrgan = allProgs.Overlaps(GmPrograms.Organs) || allProgs.Overlaps(GmPrograms.Choirs);
        bool isDrone = allProgs.Overlaps(GmPrograms.Bagpipes) || allProgs.Overlaps(GmPrograms.HurdyGurdy);
        bool isSacredName = SacredKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));
        bool isDanceName = DanceKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));

        double pieceBpm = (midiMeta is not null && midiMeta.Bpm > 0) ? midiMeta.Bpm : 100.0;
        string effStyle = string.IsNullOrWhiteSpace(style) ? "auto" : style.ToLowerInvariant();
        if (effStyle == "auto")
        {
            if (isDrone)
                effStyle = "bordun";
            else if (isSacredName || (isOrgan && !isDanceName && !(isCompoundDuple && pieceBpm >= 115.0)))
                effStyle = "organum";
            else if (isDanceName || isCompoundDuple)
                effStyle = "estampie";
            else if (isBowed && monoRatio >= 0.85)
                effStyle = "bordun";
            else
                effStyle = "discantus";
        }

        int numOrigTrks = melEvs.Select(e => e.Trk).Distinct().Count();
        if (!force)
        {
            if (numOrigTrks >= 3 && maxPoly >= 3 && avgPoly >= 2.0 && monoRatio < 0.20)
                return ([.. melEvs.Select(e => e.Clone()), .. percEvs], effStyle);
            if (maxPoly > 2 && avgPoly >= 1.85 && monoRatio < 0.25)
                return ([.. melEvs.Select(e => e.Clone()), .. percEvs], effStyle);
        }

        int contraProg, bassProg, altContraProg;
        if (effStyle == "organum")
        {
            contraProg = (!allProgs.Contains(16) && !allProgs.Contains(19)) ? 16 : 41;
            bassProg = (allProgs.Overlaps(GmPrograms.Choirs) || isSacredName) ? 52 : 70;
            altContraProg = contraProg == 16 ? 41 : 16;
        }
        else if (effStyle == "estampie")
        {
            if (isBrass || isShawm || isKrummOrig)
            {
                contraProg = 57;
                bassProg = allProgs.Contains(70) ? 20 : 70;
                altContraProg = 20;
            }
            else
            {
                contraProg = !allProgs.Contains(105) ? 105 : 24;
                bassProg = 70;
                altContraProg = contraProg == 105 ? 24 : 46;
            }
        }
        else if (effStyle == "bordun")
        {
            contraProg = !allProgs.Contains(24) ? 24 : 105;
            bassProg = isDrone ? 20 : 70;
            altContraProg = contraProg == 24 ? 105 : 46;
        }
        else
        {
            if (isBrass)
            {
                contraProg = 57;
                bassProg = allProgs.Contains(70) ? 20 : 70;
                altContraProg = 20;
            }
            else if (isBowed)
            {
                contraProg = 24;
                bassProg = 70;
                altContraProg = 105;
            }
            else
            {
                contraProg = !allProgs.Contains(24) ? 24 : 46;
                bassProg = !allProgs.Contains(32) ? 32 : 70;
                altContraProg = contraProg == 24 ? 46 : 105;
            }
        }

        var newEvents = new List<QuantizedEvent>(melEvs.Count + 64);
        var leadEvs = new List<QuantizedEvent>();
        var leadTrkEvs = byTrk[leadTrk];
        foreach (var e in melEvs)
        {
            var evCopy = e.Clone();
            bool isTopOnLead = evCopy.Trk == leadTrk
                && !leadTrkEvs.Any(o => o.R0 <= evCopy.R0 && evCopy.R0 < o.R1 && o.Pitch > evCopy.Pitch);
            if (isTopOnLead)
            {
                evCopy.Prio = Math.Max(evCopy.Prio, 12);
                evCopy.PrefCh = 0;
                leadEvs.Add(evCopy);
            }
            else
            {
                evCopy.Prio = Math.Min(evCopy.Prio, 9);
                if (evCopy.Trk == leadTrk)
                    evCopy.Trk = 97;
                if (evCopy.Pitch <= 53 && byTrk.GetValueOrDefault(e.Trk)?.Count <= 0.35 * leadTrkEvs.Count)
                {
                    evCopy.Prog = bassProg;
                    evCopy.Progs = [bassProg];
                    evCopy.PrefCh = 2;
                }
                else
                {
                    evCopy.PrefCh = 1;
                }
            }
            newEvents.Add(evCopy);
        }
        leadEvs.Sort((a, b) => a.R0.CompareTo(b.R0));

        int firstR0 = melEvs.Min(e => e.R0);
        int lastR1 = melEvs.Max(e => e.R1);
        int pickupRows = DetectPickupRows(melEvs, midiMeta, division, grid, barRows, meter.TsNum, meter.TsDen, firstR0);
        int firstBarR0 = firstR0 + pickupRows;

        var barStarts = new List<int>();
        for (int r = firstBarR0; r < lastR1; r += barRows)
            barStarts.Add(r);
        if (barStarts.Count == 0)
            barStarts.Add(firstR0);

        int totalBars = barStarts.Count;
        var barInfo = new List<BarInfo>(totalBars);
        int phraseIdx = 0;
        int barInPhrase = 0;

        for (int bI = 0; bI < totalBars; bI++)
        {
            int mStart = barStarts[bI];
            int mEnd = Math.Min(lastR1, mStart + barRows);
            var mLead = leadEvs.Where(e => !(e.R1 <= mStart || e.R0 >= mEnd)).ToList();
            var mOther = newEvents.Where(e => e.Trk is not (98 or 99) && e.Trk != leadTrk && !(e.R1 <= mStart || e.R0 >= mEnd)).ToList();
            var lastM = mLead.Count > 0 ? mLead[^1] : null;
            var nextM = leadEvs.Where(e => e.R0 >= mEnd).ToList();
            int gapAfter = (lastM is not null && nextM.Count > 0) ? (nextM[0].R0 - lastM.R1) : 99;

            int cadSpanStart = lastM?.R0 ?? mEnd;
            QuantizedEvent? prevM = null;
            if (lastM is not null)
            {
                for (int idxE = mLead.Count - 2; idxE >= 0; idxE--)
                {
                    var prevE = mLead[idxE];
                    if (prevE.Pitch == lastM.Pitch && prevE.R1 >= cadSpanStart - 1)
                    {
                        cadSpanStart = prevE.R0;
                    }
                    else
                    {
                        prevM = prevE;
                        break;
                    }
                }
                if (prevM is null && barInfo.Count > 0)
                    prevM = barInfo[^1].LastM;
            }
            int cadHoldRows = lastM is not null ? (Math.Min(mEnd, lastM.R1) - Math.Max(mStart, cadSpanStart)) : 0;

            bool isInteriorCad =
                barInPhrase >= 1
                && lastM is not null
                && (
                    gapAfter >= Math.Max(2, barRows / 4)
                    || cadHoldRows >= (barRows * 2) / 3
                    || (
                        cadHoldRows >= beatRows
                        && prevM is not null
                        && Math.Abs(lastM.Pitch - prevM.Pitch) is 1 or 2
                        && MusicMath.Mod(lastM.Pitch - finalis, 12) is 0 or 7 or 5 or 4 or 3 or 2
                    )
                );
            bool isCadence = (mEnd >= lastR1) || isInteriorCad;
            int cadPc = lastM is not null ? MusicMath.Mod(lastM.Pitch, 12) : finalis;
            bool isOuvert =
                isCadence
                && (mEnd < lastR1)
                && (phraseIdx % 2 == 0)
                && MusicMath.Mod(cadPc - finalis, 12) is 2 or 7;

            barInfo.Add(new BarInfo
            {
                MStart = mStart,
                MEnd = mEnd,
                MLead = mLead,
                MOther = mOther,
                LastM = lastM,
                CadSpanStart = Math.Max(mStart, cadSpanStart),
                NextM = nextM,
                GapAfter = gapAfter,
                IsCadence = isCadence,
                IsOuvert = isOuvert,
                CadPc = cadPc,
                PhraseIdx = phraseIdx,
                BarInPhrase = barInPhrase,
            });

            if (isCadence)
            {
                phraseIdx++;
                barInPhrase = 0;
            }
            else
            {
                barInPhrase++;
            }
        }

        int? prevBassP = null;
        int? prevContraP = null;
        int? prevMelP = null;
        int? prevBeatBp = null;
        int? prevCaLoP = null;
        int? prevCaSynthP = null;
        bool prevCantusHadB6 = false;
        int? pendingResolveP = null;
        int b6Pc = fictaProfile.B6Pc;
        int nat6Pc = fictaProfile.Nat6Pc;

        int StepScalePitch(int pFrom, int direction = 1)
        {
            for (int delta = 1; delta <= 4; delta++)
            {
                int cand = pFrom + direction * delta;
                if (scaleSet.Contains(MusicMath.Mod(cand, 12)))
                    return cand;
            }
            return pFrom + 2 * direction;
        }

        int PlaceInRange(int pc, int lo, int hi, int? refP = null)
        {
            if (hi < lo)
                lo = Math.Max(24, hi - 11);
            var cands = new List<int>();
            for (int p = lo; p <= hi; p++)
            {
                if (MusicMath.Mod(p, 12) == pc)
                    cands.Add(p);
            }
            if (cands.Count == 0)
            {
                int p = lo + MusicMath.Mod(pc - lo, 12);
                if (p > hi)
                {
                    int d1 = Math.Min(Math.Abs(p - lo), Math.Abs(p - hi));
                    int d2 = Math.Min(Math.Abs((p - 12) - lo), Math.Abs((p - 12) - hi));
                    return d1 <= d2 ? p : p - 12;
                }
                return p;
            }
            if (refP is null)
                return cands[0];
            return cands.MinBy(x => Math.Abs(x - refP.Value));
        }

        int TenorPenultPc(int tCadPc)
        {
            if (scaleSet.Contains(MusicMath.Mod(tCadPc + 1, 12)) && !scaleSet.Contains(MusicMath.Mod(tCadPc + 2, 12)))
                return MusicMath.Mod(tCadPc + 1, 12);
            int cand2 = MusicMath.Mod(tCadPc + 2, 12);
            if (scaleSet.Contains(cand2))
                return cand2;
            int candB2 = MusicMath.Mod(tCadPc + 1, 12);
            if (scaleSet.Contains(candB2))
                return candB2;
            return MusicMath.Mod(tCadPc + 7, 12);
        }

        int minMelP = leadEvs.Count > 0 ? leadEvs.Min(e => e.Pitch) : 60;
        int bassHi = Math.Max(40, Math.Min(52, minMelP - 3));
        int dronePitch = PlaceInRange(finalis, 40, Math.Min(51, bassHi));
        int subtoniumPc = MusicMath.Mod(finalis + 10, 12);
        var allOtherEvs = barInfo.SelectMany(biX => biX.MOther).ToList();
        bool otherIsTenorGlobal = allOtherEvs.Count > 0 && allOtherEvs.Average(e => e.Pitch) < 56.0;

        static QuantizedEvent MakeSynthEv(int r0, int r1, int pitch, int vel, int prog, double dyn, int prio, int trk, int prefCh, bool lockCh = true)
        {
            var ev = new QuantizedEvent
            {
                R0 = r0,
                R1 = r1,
                Pitch = pitch,
                Vel = vel,
                Prog = prog,
                Progs = [prog],
                Dyn = dyn,
                Prio = prio,
                Trk = trk,
                PrefCh = prefCh,
                LockCh = lockCh ? 1 : null,
                IsAccompaniment = true,
            };
            ev.Extra["is_synth_accompany"] = true;
            return ev;
        }

        for (int bI = 0; bI < totalBars; bI++)
        {
            var bi = barInfo[bI];
            int mStart = bi.MStart;
            int mEnd = bi.MEnd;
            var mLead = bi.MLead;
            var mOther = bi.MOther;
            var lastM = bi.LastM;
            var nextM = bi.NextM;
            bool isCadence = bi.IsCadence;
            bool isOuvertBar = bi.IsOuvert;
            int cadPc = bi.CadPc;
            int pIdx = bi.PhraseIdx;
            int curBarInPhrase = bi.BarInPhrase;

            if (mLead.Count == 0 && mOther.Count == 0)
            {
                pendingResolveP = null;
                prevContraP = null;
                prevMelP = null;
                prevBassP = null;
                prevBeatBp = null;
                prevCaLoP = null;
                prevCaSynthP = null;
                prevCantusHadB6 = false;
                continue;
            }

            int barNumBeats = numBeats;
            int barBeatRows = beatRows;
            if (effStyle == "estampie" && !isTriple && !isCompoundDuple && barRows >= 12 && barRows % 4 == 0)
            {
                barNumBeats = 4;
                barBeatRows = barRows / 4;
            }
            else if (isCompoundDuple && barRows % 3 == 0 && barRows >= 9 && !isCadence && mLead.Count > 0)
            {
                int hStep = barRows / 3;
                var leadR0s = mLead.Select(e => e.R0).ToHashSet();
                if (leadR0s.Contains(mStart) && leadR0s.Contains(mStart + hStep) && leadR0s.Contains(mStart + 2 * hStep))
                {
                    barNumBeats = 3;
                    barBeatRows = hStep;
                }
            }

            BarInfo? nextBi = (bI + 1 < totalBars) ? barInfo[bI + 1] : null;
            bool isPenultimateBar =
                !isCadence
                && nextBi is not null
                && nextBi.IsCadence
                && nextBi.CadSpanStart < nextBi.MStart + barBeatRows;
            int nextCadPc = nextBi is not null ? nextBi.CadPc : finalis;
            bool nextIsOuvert = nextBi is not null && nextBi.IsOuvert;

            bool strophicActive = (totalBars < 8) || (pIdx >= 1) || (curBarInPhrase >= 2);
            int curContraProg = (totalBars >= 12 && pIdx % 3 == 1) ? altContraProg : contraProg;

            // CASE A: Bicinium bar
            if (mOther.Count > 0 && (mOther.Count >= 2 || !mOther.Any(e => e.PrefCh == 2)))
            {
                pendingResolveP = null;
                bool otherIsTenor = otherIsTenorGlobal;
                if (otherIsTenor)
                {
                    foreach (var oe in mOther)
                        oe.PrefCh = 2;
                }
                int synthTrk = otherIsTenor ? 98 : 99;
                int synthPrefCh = otherIsTenor ? 1 : 2;

                if (effStyle == "bordun" && synthTrk == 99)
                {
                    newEvents.Add(MakeSynthEv(mStart, mEnd, dronePitch, 76, bassProg, 0.74, 4, 99, 2));
                    prevBassP = dronePitch;
                    prevBeatBp = dronePitch;
                    prevCaSynthP = dronePitch;
                    prevCantusHadB6 = mLead.Any(e => MusicMath.Mod(e.Pitch, 12) == b6Pc);
                    continue;
                }

                for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
                {
                    int sR = mStart + bIdx * barBeatRows;
                    int eR = Math.Min(mEnd, sR + barBeatRows);
                    if (sR >= mEnd) break;
                    if (isCadence && bIdx > 0) continue;
                    if (isCadence) eR = mEnd;

                    var bEvs = mLead.Concat(mOther).Where(e => e.R0 < eR && e.R1 > sR).ToList();
                    if (bEvs.Count == 0) continue;

                    var startEvs = bEvs.Where(e => e.R0 <= sR && sR < e.R1).ToList();
                    if (startEvs.Count == 0) startEvs = bEvs;
                    int pHi = startEvs.Max(e => e.Pitch);
                    int pLo = startEvs.Min(e => e.Pitch);
                    bool isStrong = bIdx == 0;
                    bool isPenultBeat = isPenultimateBar && bIdx == barNumBeats - 1;

                    int penultTenPc = TenorPenultPc(nextCadPc);
                    bool loIsTenClaus = MusicMath.Mod(pLo, 12) == penultTenPc;
                    int sharp7PcCa = MusicMath.Mod(nextCadPc - 1, 12);
                    int nat7PcCa = MusicMath.Mod(nextCadPc - 2, 12);
                    int sharp4PcCa = MusicMath.Mod(nextCadPc + 6, 12);
                    int nat4PcCa = MusicMath.Mod(nextCadPc + 5, 12);
                    bool isCaPhryg = scaleSet.Contains(MusicMath.Mod(nextCadPc + 1, 12)) && !scaleSet.Contains(MusicMath.Mod(nextCadPc + 2, 12));

                    int candLo = otherIsTenor ? Math.Max(45, pLo - 2) : 41;
                    int candHi = Math.Min(otherIsTenor ? 65 : 63, pHi - 2);
                    if (candHi < candLo)
                    {
                        candLo = Math.Max(36, candHi - 7);
                        candHi = Math.Max(candLo, candHi);
                    }

                    int bestP = PlaceInRange(finalis, Math.Max(40, candLo), Math.Max(52, candHi), prevCaSynthP ?? prevBassP);
                    double bestSc = -999.0;
                    for (int cand = candLo; cand <= candHi; cand++)
                    {
                        int cPc = MusicMath.Mod(cand, 12);
                        bool allowPenultFicta =
                            isPenultBeat
                            && !isCaPhryg
                            && !nextIsOuvert
                            && (cPc == sharp4PcCa || cPc == sharp7PcCa)
                            && (MusicMath.Mod(pHi, 12) == sharp7PcCa || MusicMath.Mod(pHi, 12) == nat7PcCa || loIsTenClaus);
                        if ((!scaleSet.Contains(cPc) && !allowPenultFicta) || cand == pLo || cand == pHi)
                            continue;

                        double sc = 0.0;
                        for (int r = sR; r < eR; r++)
                        {
                            var rEvs = bEvs.Where(e => e.R0 <= r && r < e.R1).ToList();
                            if (rEvs.Count == 0) continue;
                            int rPLo = rEvs.Min(e => e.Pitch);
                            double w = r == sR ? 2.0 : 0.5;
                            foreach (var e in rEvs)
                            {
                                int lowV = Math.Min(cand, e.Pitch);
                                int hiV = Math.Max(cand, e.Pitch);
                                int d = MusicMath.Mod(hiV - lowV, 12);
                                if (isCadence && !isOuvertBar)
                                    sc += (d is 0 or 7 ? 6.0 : -7.0) * w;
                                else if (d is 0 or 7)
                                    sc += (isStrong ? 4.0 : 2.5) * w;
                                else if (d is 3 or 4 or 8 or 9)
                                    sc += (isStrong ? 2.8 : 3.8) * w;
                                else if (d == 5)
                                    sc += (lowV == Math.Min(cand, rPLo) ? -7.0 : 0.5) * w;
                                else
                                    sc -= 5.5 * w;
                            }
                        }

                        if (prevCaSynthP is int prevCs)
                        {
                            int dc = cand - prevCs;
                            if (prevMelP is int prevM)
                            {
                                int pIv = MusicMath.Mod(Math.Abs(prevM - prevCs), 12);
                                int cIv = MusicMath.Mod(Math.Abs(pHi - cand), 12);
                                int dm = pHi - prevM;
                                if (cIv is 0 or 7 && pIv == cIv && dm != 0 && dc != 0 && (dm > 0) == (dc > 0))
                                    sc -= 11.5;
                                else if (cIv is 0 or 7 && dm != 0 && dc != 0 && (dm > 0) == (dc > 0) && Math.Abs(dm) > 2)
                                    sc -= 6.5;
                                else if (dm != 0 && dc != 0 && (dm > 0) != (dc > 0))
                                    sc += 3.0;
                                else if ((dm == 0) != (dc == 0))
                                    sc += 1.2;
                            }
                            if (prevCaLoP is int prevCl)
                            {
                                int pIvL = MusicMath.Mod(Math.Abs(prevCl - prevCs), 12);
                                int cIvL = MusicMath.Mod(Math.Abs(pLo - cand), 12);
                                int dl = pLo - prevCl;
                                if (cIvL is 0 or 7 && pIvL == cIvL && dl != 0 && dc != 0 && (dl > 0) == (dc > 0))
                                    sc -= 11.5;
                                else if (cIvL is 0 or 7 && dl != 0 && dc != 0 && (dl > 0) == (dc > 0) && Math.Max(Math.Abs(dl), Math.Abs(dc)) > 2)
                                    sc -= 6.5;
                            }
                        }

                        if (isPenultBeat)
                        {
                            if (otherIsTenor && loIsTenClaus)
                            {
                                if (MusicMath.Mod(pHi, 12) == sharp7PcCa && cPc == sharp4PcCa)
                                    sc += 10.0;
                                else if (MusicMath.Mod(pHi, 12) == nat7PcCa && cPc == nat4PcCa)
                                    sc += 9.5;
                                else if (!isCaPhryg && !nextIsOuvert && cPc == sharp7PcCa)
                                    sc += 9.0;
                                else if (cPc == nat4PcCa)
                                    sc += 7.0;
                            }
                            else if (cPc == penultTenPc)
                            {
                                sc += 9.0;
                            }
                        }

                        if (cand >= pLo + 3 && cand <= pHi - 3)
                            sc += 6.0;
                        else if (!otherIsTenor && cand <= pLo - 3 && cand >= 43)
                        {
                            if (cPc == finalis)
                                sc += 7.5;
                            else if (cPc == MusicMath.Mod(finalis + 10, 12) || cPc == MusicMath.Mod(finalis + 7, 12) || cPc == MusicMath.Mod(finalis + 5, 12))
                                sc += 4.5;
                        }
                        else if (cand < 43)
                        {
                            sc -= 6.0;
                        }

                        if (mStart == firstBarR0 && bIdx == 0 && cPc == finalis && cand < pLo)
                            sc += 12.0;

                        if (prevCaSynthP is int prevCs2)
                        {
                            int dist = Math.Abs(cand - prevCs2);
                            if (dist is 6 or 10 or 11) sc -= 9.0;
                            else if (dist is >= 1 and <= 3) sc += 3.2;
                            else if (dist == 0) sc += 1.0;
                            else if (dist > 7) sc -= 3.5;
                        }

                        if (sc > bestSc)
                        {
                            bestSc = sc;
                            bestP = cand;
                        }
                    }

                    prevCaSynthP = bestP;
                    prevCaLoP = pLo;
                    prevMelP = pHi;
                    int useProg;
                    if (otherIsTenor)
                    {
                        prevContraP = bestP;
                        prevBassP = pLo;
                        prevBeatBp = pLo;
                        useProg = curContraProg;
                    }
                    else
                    {
                        prevBassP = bestP;
                        prevContraP = null;
                        prevBeatBp = bestP;
                        useProg = bestP < pLo ? bassProg : curContraProg;
                    }

                    var evCa = MakeSynthEv(sR, eR, bestP, 75, useProg, 0.74, 5, synthTrk, synthPrefCh);
                    if (isOuvertBar)
                        evCa.Extra["is_ouvert"] = true;
                    newEvents.Add(evCa);
                }

                prevCantusHadB6 = mLead.Any(e => MusicMath.Mod(e.Pitch, 12) == b6Pc);
                continue;
            }

            // Reset Case A state when in Case B
            prevCaLoP = null;
            prevCaSynthP = null;

            // CASE B: Monophonic bar (or bar with a single sustained pedal in m_other)
            bool hasOrigBass = mOther.Count > 0;
            var barBassSpans = new List<(int R0, int R1, int Pitch)>();
            int cadSpanStart = bi.CadSpanStart;
            bool cadResolvesMidbar = isCadence && lastM is not null && cadSpanStart >= mStart + barBeatRows;
            int bPitch;
            int rootPc;

            if (hasOrigBass)
            {
                var lowEv = mOther.MinBy(x => x.Pitch)!;
                rootPc = MusicMath.Mod(lowEv.Pitch, 12);
                bPitch = lowEv.Pitch;
                foreach (var oe in mOther)
                    barBassSpans.Add((Math.Max(mStart, oe.R0), Math.Min(mEnd, oe.R1), oe.Pitch));
                prevBassP = bPitch;
            }
            else
            {
                if (effStyle == "bordun")
                {
                    rootPc = finalis;
                }
                else if (isCadence && lastM is not null)
                {
                    if (isOuvertBar)
                        rootPc = scaleSet.Contains(cadPc) ? cadPc : MusicMath.Mod(finalis + 7, 12);
                    else
                        rootPc = scaleSet.Contains(cadPc) ? cadPc : finalis;
                }
                else
                {
                    double bestScore = -999.0;
                    rootPc = finalis;
                    int firstMelP = mLead.Count > 0 ? mLead[0].Pitch : 62;
                    foreach (int cand in scalePcs)
                    {
                        double score = 0.0;
                        foreach (var e in mLead)
                        {
                            int ov = Math.Min(mEnd, e.R1) - Math.Max(mStart, e.R0);
                            if (ov <= 0) continue;
                            double w = ov * (e.R0 <= mStart ? 1.8 : 1.0);
                            int iv = MusicMath.Mod(e.Pitch - cand, 12);
                            if (iv is 0 or 7)
                                score += (effStyle == "organum" ? 4.5 : 3.4) * w;
                            else if (iv is 3 or 4 or 8 or 9)
                                score += (effStyle == "organum" ? 1.8 : 2.5) * w;
                            else if (iv == 5)
                                score -= 5.0 * w;
                            else if (iv is 1 or 6 or 11)
                                score -= 8.0 * w;
                            else
                                score -= 4.0 * w;
                        }

                        if (mStart == firstBarR0 && cand == finalis)
                            score += 14.0;
                        else if (cand == finalis)
                            score += effStyle == "organum" ? 5.0 : 2.8;
                        else if (cand == MusicMath.Mod(finalis + 7, 12) || cand == subtoniumPc)
                            score += 1.4;

                        if (prevBassP is int prevBp)
                        {
                            int candBp = PlaceInRange(cand, 40, bassHi, prevBp);
                            int stepD = Math.Abs(candBp - prevBp);
                            if (stepD is 6 or 10 or 11) score -= 9.0;
                            else if (stepD is >= 1 and <= 3) score += 3.0;
                            else if (stepD == 0 && effStyle != "organum") score -= 1.2;
                            else if (stepD > 7) score -= 2.5;

                            if (prevMelP is int prevMp)
                            {
                                int pIv = MusicMath.Mod(Math.Abs(prevMp - prevBp), 12);
                                int cIv = MusicMath.Mod(Math.Abs(firstMelP - candBp), 12);
                                int dm = firstMelP - prevMp;
                                int db = candBp - prevBp;
                                if (cIv is 0 or 7 && pIv == cIv && dm != 0 && db != 0 && (dm > 0) == (db > 0))
                                    score -= 12.0;
                                else if (cIv is 0 or 7 && dm != 0 && db != 0 && (dm > 0) == (db > 0) && Math.Abs(dm) > 2)
                                    score -= 6.5;
                                else if (dm != 0 && db != 0 && (dm > 0) != (db > 0))
                                    score += 3.5;
                            }
                        }

                        if (score > bestScore)
                        {
                            bestScore = score;
                            rootPc = cand;
                        }
                    }
                }

                bPitch = (effStyle == "bordun" && rootPc == finalis)
                    ? dronePitch
                    : PlaceInRange(rootPc, 40, bassHi, prevBassP);

                void EmitTenor(int r0T, int r1T, int pT, int velT = 76, double dynT = 0.74, bool tagOuvert = false)
                {
                    if (r1T <= r0T) return;
                    barBassSpans.Add((r0T, r1T, pT));
                    var evT = MakeSynthEv(r0T, r1T, pT, velT, bassProg, dynT, 4, 99, 2);
                    if (tagOuvert)
                        evT.Extra["is_ouvert"] = true;
                    newEvents.Add(evT);
                }

                if (effStyle == "bordun")
                {
                    EmitTenor(mStart, mEnd, dronePitch, 76, 0.74, isOuvertBar);
                    prevBassP = dronePitch;
                }
                else if (isCadence && !cadResolvesMidbar)
                {
                    EmitTenor(mStart, mEnd, bPitch, 78, 0.76, isOuvertBar);
                    prevBassP = bPitch;
                }
                else if (cadResolvesMidbar)
                {
                    int prepEnd = Math.Min(mEnd, cadSpanStart);
                    int tkPc = TenorPenultPc(cadPc);
                    int tkPitch = PlaceInRange(tkPc, 40, 53, bPitch);
                    if (prepEnd - mStart > barBeatRows)
                    {
                        EmitTenor(mStart, prepEnd - barBeatRows, bPitch, 76, 0.74);
                        EmitTenor(prepEnd - barBeatRows, prepEnd, tkPitch, 75, 0.73);
                    }
                    else
                    {
                        EmitTenor(mStart, prepEnd, tkPitch, 75, 0.73);
                    }
                    EmitTenor(prepEnd, mEnd, bPitch, 80, 0.78, isOuvertBar);
                    prevBassP = bPitch;
                }
                else if (effStyle == "organum" && !isPenultimateBar)
                {
                    EmitTenor(mStart, mEnd, bPitch, 76, 0.74);
                    prevBassP = bPitch;
                }
                else if (effStyle == "estampie" && barNumBeats >= 3 && !isCadence)
                {
                    int fifthBp = (bPitch + 7 <= Math.Min(56, minMelP - 2) && scaleSet.Contains(MusicMath.Mod(bPitch + 7, 12)))
                        ? bPitch + 7
                        : bPitch;
                    if (fifthBp == bPitch && bPitch - 5 >= 38 && scaleSet.Contains(MusicMath.Mod(bPitch - 5, 12)))
                        fifthBp = bPitch - 5;

                    for (int ebI = 0; ebI < barNumBeats; ebI++)
                    {
                        int ebS = mStart + ebI * barBeatRows;
                        int ebE = Math.Min(mEnd, ebS + barBeatRows);
                        if (ebS >= mEnd) break;

                        int bpCur, bvCur;
                        double bdCur;
                        if (ebI == 0)
                        {
                            bpCur = bPitch; bvCur = 82; bdCur = 0.78;
                        }
                        else if (ebI == barNumBeats - 1 && isPenultimateBar)
                        {
                            int tkPc = TenorPenultPc(nextCadPc);
                            bpCur = PlaceInRange(tkPc, 40, 54, bPitch);
                            bvCur = 76; bdCur = 0.74;
                        }
                        else if (ebI % 2 == 1)
                        {
                            var melEb = mLead.Where(e => e.R0 < ebE && e.R1 > ebS).Select(e => e.Pitch);
                            bool clash5 = melEb.Any(mpE => MusicMath.Mod(Math.Abs(mpE - fifthBp), 12) is 1 or 2 or 5 or 6 or 10 or 11);
                            bpCur = clash5 ? bPitch : fifthBp;
                            bvCur = 68; bdCur = 0.65;
                        }
                        else
                        {
                            bpCur = bPitch; bvCur = 76; bdCur = 0.73;
                        }

                        int artE = (barBeatRows >= 4 && ebI % 2 == 1 && (ebE - ebS) >= 3) ? ebE - 1 : ebE;
                        EmitTenor(ebS, artE, bpCur, bvCur, bdCur);
                        prevBassP = bpCur;
                    }
                }
                else if (!strophicActive && !isPenultimateBar)
                {
                    EmitTenor(mStart, mEnd, bPitch, 76, 0.74);
                    prevBassP = bPitch;
                }
                else
                {
                    int splitR = mStart + ((barNumBeats - 1) * barBeatRows);
                    EmitTenor(mStart, Math.Min(mEnd, splitR), bPitch, 77, 0.75);
                    if (splitR < mEnd)
                    {
                        var melAtSplit = mLead.Where(e => e.R0 < mEnd && e.R1 > splitR).Select(e => e.Pitch).ToList();
                        var melBeforeSplit = mLead.Where(e => e.R0 < splitR && e.R1 > mStart).Select(e => e.Pitch).ToList();
                        int? prevMSplit = melBeforeSplit.Count > 0 ? melBeforeSplit[^1] : (mLead.Count > 0 ? mLead[0].Pitch : null);

                        int tkPc = TenorPenultPc(nextCadPc);
                        int[] candB = isPenultimateBar
                            ? [tkPc, MusicMath.Mod(nextCadPc + 7, 12), rootPc]
                            : [MusicMath.Mod(rootPc + 2, 12), MusicMath.Mod(rootPc + 10, 12), MusicMath.Mod(rootPc + 7, 12), MusicMath.Mod(rootPc + 5, 12), rootPc];

                        int bestB2P = bPitch;
                        double bestB2Sc = -999.0;
                        foreach (int cb in candB)
                        {
                            if (!scaleSet.Contains(cb)) continue;
                            int cbP = PlaceInRange(cb, 40, 53, bPitch);
                            double scB = 0.0;
                            foreach (int mpS in melAtSplit)
                            {
                                int ivS = MusicMath.Mod(Math.Abs(mpS - cbP), 12);
                                if (ivS is 0 or 7) scB += 3.5;
                                else if (ivS is 3 or 4 or 8 or 9) scB += 2.5;
                                else if (ivS == 5) scB -= 7.0;
                                else if (ivS is 1 or 6 or 11) scB -= 8.5;
                                else scB -= 4.0;
                            }
                            if (prevMSplit is int pms && melAtSplit.Count > 0)
                            {
                                int dmS = melAtSplit[0] - pms;
                                int dbS = cbP - bPitch;
                                int pIvS = MusicMath.Mod(Math.Abs(pms - bPitch), 12);
                                int cIvS = MusicMath.Mod(Math.Abs(melAtSplit[0] - cbP), 12);
                                if (cIvS is 0 or 7 && pIvS == cIvS && dmS != 0 && dbS != 0 && (dmS > 0) == (dbS > 0))
                                    scB -= 12.0;
                                else if (cIvS is 0 or 7 && dmS != 0 && dbS != 0 && (dmS > 0) == (dbS > 0) && Math.Abs(dmS) > 2)
                                    scB -= 6.5;
                                else if (dmS != 0 && dbS != 0 && (dmS > 0) != (dbS > 0))
                                    scB += 3.0;
                            }
                            int dStepB = Math.Abs(cbP - bPitch);
                            if (dStepB is 6 or 10 or 11) scB -= 9.0;
                            else if (dStepB is >= 1 and <= 3) scB += 2.5;
                            if (isPenultimateBar && cb == tkPc) scB += 8.0;
                            if (scB > bestB2Sc)
                            {
                                bestB2Sc = scB;
                                bestB2P = cbP;
                            }
                        }
                        EmitTenor(splitR, mEnd, bestB2P, 72, 0.70);
                        prevBassP = bestB2P;
                    }
                }
            }

            int GetBassPitchAt(int sR, int eR)
            {
                int bestBp = bPitch;
                int bestOv = -1;
                foreach (var (br0, br1, bp) in barBassSpans)
                {
                    int ov = Math.Min(eR, br1) - Math.Max(sR, br0);
                    if (ov > bestOv)
                    {
                        bestOv = ov;
                        bestBp = bp;
                    }
                }
                return bestBp;
            }

            // 2. Generate Contratenor / Discantus (Ch 1) beat-by-beat
            for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
            {
                int sR = mStart + bIdx * barBeatRows;
                int eR = Math.Min(mEnd, sR + barBeatRows);
                if (sR >= mEnd) break;

                if (isCadence && !cadResolvesMidbar)
                {
                    if (bIdx > 0) continue;
                    eR = mEnd;
                }

                var melInBeat = mLead.Where(e => e.R0 < eR && e.R1 > sR).ToList();
                int curBp = GetBassPitchAt(sR, eR);
                bool isStrong = bIdx == 0;

                if (melInBeat.Count == 0)
                {
                    if (prevContraP is int prevCp)
                    {
                        int targetP = nextM.Count > 0 ? nextM[0].Pitch - 7 : curBp + 7;
                        int stepDir = targetP >= prevCp ? 1 : -1;

                        int? PickConsBridge(int startP, int prefDir)
                        {
                            int? bestBr = null;
                            double bestBrSc = -999.0;
                            for (int cpRaw = 48; cpRaw <= 65; cpRaw++)
                            {
                                if (!scaleSet.Contains(MusicMath.Mod(cpRaw, 12))) continue;
                                int ivB = MusicMath.Mod(Math.Abs(cpRaw - curBp), 12);
                                if (ivB is 1 or 2 or 5 or 6 or 10 or 11) continue;
                                int dS = Math.Abs(cpRaw - startP);
                                if (dS is 6 or 10 or 11) continue;
                                double scBr = 0.0;
                                if (ivB is 0 or 7) scBr += 3.5;
                                else if (ivB is 3 or 4 or 8 or 9) scBr += 2.5;
                                if (dS is >= 1 and <= 3) scBr += 3.5;
                                else if (dS == 0) scBr += 0.5;
                                else if (dS > 7) scBr -= 4.0;
                                if ((cpRaw - startP) * prefDir > 0) scBr += 1.5;
                                if (prevBeatBp is int prevBbp)
                                {
                                    int prevIvB = MusicMath.Mod(Math.Abs(startP - prevBbp), 12);
                                    int dBp = curBp - prevBbp;
                                    int dCp = cpRaw - startP;
                                    if (ivB is 0 or 7 && prevIvB == ivB && dBp != 0 && dCp != 0 && (dBp > 0) == (dCp > 0))
                                        scBr -= 11.0;
                                }
                                if (scBr > bestBrSc)
                                {
                                    bestBrSc = scBr;
                                    bestBr = cpRaw;
                                }
                            }
                            return bestBr;
                        }

                        int? p1 = PickConsBridge(prevCp, stepDir);
                        if (p1 is int p1Val)
                        {
                            int halfB = (eR - sR) / 2;
                            int? p2 = (halfB >= Math.Max(2, barBeatRows / 2) && effStyle != "organum")
                                ? PickConsBridge(p1Val, stepDir)
                                : null;
                            if (p2 is int p2Val && p2Val != p1Val)
                            {
                                newEvents.Add(MakeSynthEv(sR, sR + halfB, p1Val, 71, curContraProg, 0.69, 6, 98, 1));
                                newEvents.Add(MakeSynthEv(sR + halfB, eR, p2Val, 69, curContraProg, 0.67, 6, 98, 1));
                                prevContraP = p2Val;
                            }
                            else
                            {
                                newEvents.Add(MakeSynthEv(sR, eR, p1Val, 71, curContraProg, 0.69, 6, 98, 1));
                                prevContraP = p1Val;
                            }
                            prevBeatBp = curBp;
                        }
                    }
                    prevCantusHadB6 = false;
                    continue;
                }

                int mp = melInBeat[0].Pitch;
                bool cantusHasB6Now = melInBeat.Any(me => MusicMath.Mod(me.Pitch, 12) == b6Pc);
                bool isThisBeatCadenceRes = isCadence && (!cadResolvesMidbar || sR >= cadSpanStart);
                bool isThisBeatPenult =
                    (isPenultimateBar && bIdx == barNumBeats - 1)
                    || (cadResolvesMidbar && sR < cadSpanStart && cadSpanStart <= eR);
                int targetCadPc = cadResolvesMidbar ? cadPc : nextCadPc;

                void EmitUltimaContra(int resSR, int resER, int mpRes, int curBpRes, bool isOuvUlt = false)
                {
                    int cpU;
                    if (pendingResolveP is int pendP && pendP >= 48 && pendP <= mpRes
                        && MusicMath.Mod(Math.Abs(pendP - curBpRes), 12) is 0 or 7)
                    {
                        cpU = pendP;
                    }
                    else if (!isOuvUlt && effStyle is "discantus" or "bordun" or "estampie"
                        && curContraProg is 24 or 46 or 105
                        && (curBpRes + 12) >= 55 && (curBpRes + 19) <= mpRes - 2)
                    {
                        cpU = curBpRes + 12;
                    }
                    else
                    {
                        cpU = curBpRes + 7;
                        if (!scaleSet.Contains(MusicMath.Mod(cpU, 12)))
                            cpU = curBpRes + 12;
                        while (cpU < 50) cpU += 12;
                        while (cpU >= mpRes - 2 && cpU - 12 >= 46) cpU -= 12;
                    }

                    pendingResolveP = null;
                    prevContraP = cpU;
                    prevMelP = mpRes;
                    prevBeatBp = curBpRes;
                    var evU = MakeSynthEv(resSR, resER, cpU, 78, curContraProg, 0.76, 6, 98, 1);
                    if (isOuvUlt)
                        evU.Extra["is_ouvert"] = true;
                    newEvents.Add(evU);

                    if (!isOuvUlt
                        && effStyle is "discantus" or "bordun" or "estampie"
                        && curContraProg is 24 or 46 or 105
                        && cpU >= 55
                        && MusicMath.Mod(cpU - curBpRes, 12) == 0)
                    {
                        if (scaleSet.Contains(MusicMath.Mod(cpU + 7, 12)) && cpU + 7 <= mpRes - 2)
                        {
                            var evOver = MakeSynthEv(resSR, resER, cpU + 7, 75, curContraProg, 0.73, 6, 98, 1);
                            evOver.Extra["is_strum_overtone"] = true;
                            newEvents.Add(evOver);
                        }
                    }
                }

                if (isThisBeatCadenceRes)
                {
                    EmitUltimaContra(sR, mEnd, mp, curBp, isOuvertBar);
                    prevCantusHadB6 = false;
                    break;
                }

                if (isThisBeatPenult)
                {
                    bool splitMidCad = cadResolvesMidbar && sR < cadSpanStart && cadSpanStart < eR;
                    int penER = splitMidCad ? cadSpanStart : eR;
                    var melInPen = mLead.Where(e => e.R0 < penER && e.R1 > sR).ToList();
                    if (melInPen.Count == 0) melInPen = melInBeat;
                    int mpPen = melInPen[0].Pitch;
                    int curBpPen = GetBassPitchAt(sR, penER);
                    bool curIsOuvert = cadResolvesMidbar ? isOuvertBar : nextIsOuvert;

                    int penultMelP = melInPen[^1].Pitch;
                    int melPc = MusicMath.Mod(penultMelP, 12);
                    var melPcsBeat = melInPen.Select(e => MusicMath.Mod(e.Pitch, 12)).ToHashSet();
                    int sharp7Pc = MusicMath.Mod(targetCadPc - 1, 12);
                    int nat7Pc = MusicMath.Mod(targetCadPc - 2, 12);
                    bool isPhrygianCad = scaleSet.Contains(MusicMath.Mod(targetCadPc + 1, 12))
                        && !scaleSet.Contains(MusicMath.Mod(targetCadPc + 2, 12));
                    bool cantusHasSharp7 = (melPc == sharp7Pc) || melPcsBeat.Contains(sharp7Pc);
                    bool cantusHasNat7 = (melPc == nat7Pc) || (!cantusHasSharp7 && melPcsBeat.Contains(nat7Pc));

                    bool useLandini = false;
                    int leadPc, resPc;
                    if (curIsOuvert)
                    {
                        if (cantusHasNat7)
                        {
                            leadPc = MusicMath.Mod(targetCadPc + 5, 12);
                            resPc = MusicMath.Mod(targetCadPc + 7, 12);
                        }
                        else
                        {
                            leadPc = scaleSet.Contains(nat7Pc) ? nat7Pc : MusicMath.Mod(targetCadPc + 5, 12);
                            resPc = targetCadPc;
                        }
                    }
                    else if (isPhrygianCad)
                    {
                        if (cantusHasNat7)
                        {
                            leadPc = MusicMath.Mod(targetCadPc + 5, 12);
                            resPc = MusicMath.Mod(targetCadPc + 7, 12);
                        }
                        else
                        {
                            leadPc = MusicMath.Mod(targetCadPc + 10, 12);
                            resPc = targetCadPc;
                        }
                    }
                    else if (cantusHasSharp7)
                    {
                        leadPc = MusicMath.Mod(targetCadPc + 6, 12);
                        resPc = MusicMath.Mod(targetCadPc + 7, 12);
                    }
                    else if (cantusHasNat7)
                    {
                        leadPc = MusicMath.Mod(targetCadPc + 5, 12);
                        resPc = MusicMath.Mod(targetCadPc + 7, 12);
                    }
                    else
                    {
                        leadPc = MusicMath.Mod(targetCadPc - 1, 12);
                        resPc = targetCadPc;
                        useLandini = effStyle != "organum";
                    }

                    int penLo = 50;
                    int penHi = Math.Min(65, mpPen - 2);
                    if (penHi < penLo)
                    {
                        penLo = Math.Max(36, penHi - 7);
                        penHi = Math.Max(penLo, penHi);
                    }
                    int cpPen = PlaceInRange(leadPc, penLo, penHi, prevContraP);

                    bool IsCadCpValid(int candCp)
                    {
                        if (MusicMath.Mod(Math.Abs(candCp - curBpPen), 12) is 1 or 2 or 5 or 6 or 10 or 11)
                            return false;
                        foreach (var meP in melInPen)
                        {
                            if (MusicMath.Mod(Math.Abs(meP.Pitch - candCp), 12) is 1 or 2 or 6 or 10 or 11)
                                return false;
                        }
                        return true;
                    }

                    if (!IsCadCpValid(cpPen))
                    {
                        useLandini = false;
                        int[] fallbackPcs =
                        [
                            MusicMath.Mod(targetCadPc + 5, 12), MusicMath.Mod(targetCadPc + 9, 12),
                            MusicMath.Mod(targetCadPc + 10, 12), MusicMath.Mod(targetCadPc + 4, 12),
                            MusicMath.Mod(targetCadPc + 3, 12), MusicMath.Mod(targetCadPc + 7, 12), targetCadPc,
                        ];
                        var fbCands = new List<int>();
                        foreach (int fpc in fallbackPcs.Concat(scalePcs.Where(pc => !fallbackPcs.Contains(pc))))
                        {
                            if (scaleSet.Contains(fpc))
                            {
                                int fbC = PlaceInRange(fpc, Math.Max(46, penLo - 2), penHi, prevContraP);
                                if (IsCadCpValid(fbC))
                                    fbCands.Add(fbC);
                            }
                        }
                        if (fbCands.Count > 0)
                            cpPen = fbCands[0];
                        resPc = MusicMath.Mod(targetCadPc - MusicMath.Mod(cpPen, 12), 12) <= 2
                            ? targetCadPc
                            : MusicMath.Mod(targetCadPc + 7, 12);
                    }

                    pendingResolveP = MusicMath.Mod(resPc - MusicMath.Mod(cpPen, 12), 12) <= 3
                        ? PlaceInRange(resPc, cpPen + 1, cpPen + 3)
                        : null;

                    int halfB = (penER - sR) / 2;
                    int diat6Pc = scaleSet.Contains(MusicMath.Mod(targetCadPc + 9, 12))
                        ? MusicMath.Mod(targetCadPc + 9, 12)
                        : MusicMath.Mod(targetCadPc + 8, 12);
                    int landiniP = PlaceInRange(diat6Pc, Math.Max(48, cpPen - 3), cpPen - 1);

                    if (useLandini
                        && halfB >= 2
                        && landiniP >= cpPen - 3 && landiniP <= cpPen - 1
                        && melInPen.All(meP => MusicMath.Mod(Math.Abs(meP.Pitch - landiniP), 12) is not (1 or 2 or 6 or 10 or 11))
                        && MusicMath.Mod(Math.Abs(landiniP - curBpPen), 12) is not (1 or 2 or 5 or 6 or 10 or 11))
                    {
                        newEvents.Add(MakeSynthEv(sR, sR + halfB, cpPen, 75, curContraProg, 0.74, 6, 98, 1));
                        newEvents.Add(MakeSynthEv(sR + halfB, penER, landiniP, 73, curContraProg, 0.72, 6, 98, 1));
                        prevContraP = landiniP;
                    }
                    else
                    {
                        newEvents.Add(MakeSynthEv(sR, penER, cpPen, 75, curContraProg, 0.74, 6, 98, 1));
                        prevContraP = cpPen;
                    }

                    prevMelP = mpPen;
                    prevBeatBp = curBpPen;
                    if (splitMidCad)
                    {
                        int mpRes = lastM?.Pitch ?? mpPen;
                        int curBpRes = GetBassPitchAt(cadSpanStart, mEnd);
                        EmitUltimaContra(cadSpanStart, mEnd, mpRes, curBpRes, isOuvertBar);
                        prevCantusHadB6 = false;
                        break;
                    }
                    prevCantusHadB6 = cantusHasB6Now;
                    continue;
                }

                // Normal beat Contratenor counterpoint scoring
                pendingResolveP = null;
                int loCand = effStyle is "discantus" or "organum" ? Math.Max(43, curBp - 7) : 50;
                int minMelBeatP = melInBeat.Min(e => e.Pitch);
                int hiCand = Math.Min(66, minMelBeatP - 2);
                if (hiCand < loCand)
                {
                    loCand = Math.Max(36, hiCand - 7);
                    hiCand = Math.Max(loCand, hiCand);
                }

                int cp = PlaceInRange(MusicMath.Mod(curBp + 7, 12), loCand, hiCand, prevContraP);
                double bestCScore = -999.0;
                for (int candP = loCand; candP <= hiCand; candP++)
                {
                    int candPc = MusicMath.Mod(candP, 12);
                    bool allowBMolleFicta = fictaProfile.HasBMolle && cantusHasB6Now && candPc == b6Pc;
                    if (!scaleSet.Contains(candPc) && !allowBMolleFicta)
                        continue;
                    if (MusicMath.Mod(Math.Abs(melInBeat[0].Pitch - candP), 12) is 1 or 11)
                        continue;

                    int ivBas = MusicMath.Mod(Math.Abs(candP - curBp), 12);
                    double cSc = 0.0;

                    if (prevCantusHadB6 && candPc == nat6Pc) cSc -= 5.0;
                    if (cantusHasB6Now && candPc == nat6Pc) cSc -= 6.0;

                    foreach (var me in melInBeat)
                    {
                        int mIv = MusicMath.Mod(Math.Abs(me.Pitch - candP), 12);
                        int ov = Math.Min(eR, me.R1) - Math.Max(sR, me.R0);
                        double w = ov / (double)Math.Max(1, eR - sR);
                        if (mIv is 0 or 7)
                            cSc += ((isStrong || effStyle == "organum") ? 4.5 : 2.8) * w;
                        else if (mIv is 3 or 4 or 8 or 9)
                            cSc += (effStyle == "organum" ? 2.8 : (isStrong ? 3.4 : 4.6)) * w;
                        else if (mIv == 5)
                        {
                            if (candP > curBp && MusicMath.Mod(candP - curBp, 12) == 7)
                                cSc += 1.4 * w;
                            else
                                cSc -= 5.0 * w;
                        }
                        else if (mIv is 1 or 11)
                            cSc -= 14.0 * w;
                        else
                            cSc -= 6.5 * w;

                        if (candP < curBp && MusicMath.Mod(Math.Abs(me.Pitch - candP), 12) == 5)
                            cSc -= 7.0 * w;
                    }

                    if (ivBas is 7 or 0) cSc += (isStrong || effStyle == "organum") ? 4.8 : 3.6;
                    else if (ivBas is 3 or 4) cSc += effStyle == "organum" ? 2.2 : 3.4;
                    else if (ivBas == 9) cSc += candP > curBp ? 1.8 : -1.5;
                    else if (ivBas == 8) cSc += candP > curBp ? 0.4 : -2.5;
                    else if (ivBas == 5) cSc -= 7.0;
                    else cSc -= 5.5;

                    if (candP > curBp) cSc += 0.8;
                    else if (candP == curBp) cSc -= 1.2;

                    if (prevContraP is int prevCp2)
                    {
                        int dC = candP - prevCp2;
                        int dist = Math.Abs(dC);
                        if (dist is 6 or 10 or 11) cSc -= 9.0;
                        else if (dist is >= 1 and <= 3) cSc += 3.2;
                        else if (dist == 4) cSc += 1.8;
                        else if (dist == 0) cSc += 0.4;
                        else if (dist > 7) cSc -= 3.2;

                        if (prevMelP is int prevMp2)
                        {
                            int dM = mp - prevMp2;
                            int prevIvM = MusicMath.Mod(Math.Abs(prevMp2 - prevCp2), 12);
                            int curIvM = MusicMath.Mod(Math.Abs(mp - candP), 12);
                            if (curIvM is 0 or 7 && prevIvM == curIvM && dM != 0 && dC != 0 && (dM > 0) == (dC > 0))
                                cSc -= 11.5;
                            else if (curIvM is 0 or 7 && dM != 0 && dC != 0 && (dM > 0) == (dC > 0) && Math.Abs(dM) > 2)
                                cSc -= 6.5;
                            else if (dM != 0 && dC != 0 && (dM > 0) != (dC > 0))
                                cSc += 3.5;
                            else if ((dM == 0) != (dC == 0))
                                cSc += 1.5;
                        }

                        if (prevBeatBp is int prevBbp2)
                        {
                            int dB = curBp - prevBbp2;
                            int prevIvB = MusicMath.Mod(Math.Abs(prevCp2 - prevBbp2), 12);
                            int curIvB = MusicMath.Mod(Math.Abs(candP - curBp), 12);
                            int upperLeap = candP >= curBp ? Math.Abs(dC) : Math.Abs(dB);
                            if (curIvB is 0 or 7 && prevIvB == curIvB && dB != 0 && dC != 0 && (dB > 0) == (dC > 0))
                                cSc -= 11.0;
                            else if (curIvB is 0 or 7 && dB != 0 && dC != 0 && (dB > 0) == (dC > 0) && upperLeap > 2)
                                cSc -= 6.5;
                        }
                    }

                    if (cSc > bestCScore)
                    {
                        bestCScore = cSc;
                        cp = candP;
                    }
                }

                // Complementary Rhythm Diminution / Half-Bar Hoketus / Contrary-Motion Subdivision
                bool cantusHeldBeat = melInBeat.Count == 1
                    && (melInBeat[0].R1 - melInBeat[0].R0) >= barBeatRows
                    && melInBeat[0].R0 <= sR && melInBeat[0].R1 >= eR;
                int halfBeat = (eR - sR) / 2;
                int hoketusMin = Math.Max(2, barBeatRows / 2);
                bool cantusInH1 = melInBeat.Any(e => e.R0 < sR + halfBeat && e.R1 > sR);
                bool cantusInH2 = melInBeat.Any(e => e.R0 < eR && e.R1 > sR + halfBeat);
                bool halfBarRestHoketus = (halfBeat >= hoketusMin) && (cantusInH1 != cantusInH2);
                bool isOpeningStrum = mStart >= firstBarR0 && curBarInPhrase == 0 && bIdx == 0
                    && effStyle is "discantus" or "bordun" or "estampie"
                    && curContraProg is 24 or 46 or 105;

                double ScoreDimCp2(int cand2, int refMelP, int refCp)
                {
                    if (cand2 < loCand || cand2 > refMelP - 2 || cand2 == refCp)
                        return -999.0;
                    if (Math.Abs(cand2 - refCp) is 6 or 10 or 11)
                        return -999.0;
                    int ivM2 = MusicMath.Mod(Math.Abs(refMelP - cand2), 12);
                    int ivB2 = MusicMath.Mod(Math.Abs(cand2 - curBp), 12);
                    if (ivM2 is 1 or 2 or 6 or 10 or 11 || ivB2 is 1 or 2 or 5 or 6 or 10 or 11)
                        return -999.0;
                    if (refMelP != mp)
                    {
                        int dmD = refMelP - mp;
                        int dcD = cand2 - refCp;
                        int ivM1 = MusicMath.Mod(Math.Abs(mp - refCp), 12);
                        if (ivM2 is 0 or 7 && ivM1 == ivM2 && dmD != 0 && dcD != 0 && (dmD > 0) == (dcD > 0))
                            return -999.0;
                    }
                    double scD = (ivM2 is 3 or 4 or 8 or 9 ? 4.0 : 2.5) + (ivB2 is 0 or 7 ? 3.5 : 2.0);
                    int dStep = Math.Abs(cand2 - refCp);
                    scD += (dStep is >= 1 and <= 3) ? 3.0 : -2.0;
                    return scD;
                }

                if (halfBarRestHoketus && !isOpeningStrum && effStyle != "organum")
                {
                    int hDir = cp < mp - 5 ? 1 : -1;
                    int? PickHoketus(int dir1, int dir2)
                    {
                        int[] hCands = [StepScalePitch(cp, dir1), StepScalePitch(cp, dir2)];
                        int? hBest = null;
                        double hBestSc = -999.0;
                        foreach (int hc in hCands)
                        {
                            if (hc < loCand || hc > 66 || hc == cp || Math.Abs(hc - cp) is 6 or 10 or 11)
                                continue;
                            int ivHb = MusicMath.Mod(Math.Abs(hc - curBp), 12);
                            if (ivHb is 1 or 2 or 5 or 6 or 10 or 11)
                                continue;
                            double scH = (ivHb is 0 or 7 ? 3.5 : 2.5) + (Math.Abs(hc - cp) is >= 1 and <= 3 ? 3.0 : 0.0);
                            if (scH > hBestSc)
                            {
                                hBestSc = scH;
                                hBest = hc;
                            }
                        }
                        return hBest;
                    }

                    if (cantusInH1 && !cantusInH2)
                    {
                        int? hBest = PickHoketus(hDir, -hDir);
                        if (hBest is int hb)
                        {
                            newEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 73, curContraProg, 0.71, 6, 98, 1));
                            newEvents.Add(MakeSynthEv(sR + halfBeat, eR, hb, 76, curContraProg, 0.74, 6, 98, 1));
                            prevContraP = hb;
                            prevMelP = mp;
                            prevBeatBp = curBp;
                            prevCantusHadB6 = cantusHasB6Now;
                            continue;
                        }
                    }
                    else if (cantusInH2 && !cantusInH1)
                    {
                        int? hBest = PickHoketus(-hDir, hDir);
                        if (hBest is int hb)
                        {
                            newEvents.Add(MakeSynthEv(sR, sR + halfBeat, hb, 73, curContraProg, 0.71, 6, 98, 1));
                            newEvents.Add(MakeSynthEv(sR + halfBeat, eR, cp, 76, curContraProg, 0.74, 6, 98, 1));
                            prevContraP = cp;
                            prevMelP = mp;
                            prevBeatBp = curBp;
                            prevCantusHadB6 = cantusHasB6Now;
                            continue;
                        }
                    }
                }
                else if (cantusHeldBeat && !isOpeningStrum && strophicActive && halfBeat >= 2 && effStyle != "organum")
                {
                    int dimDir = cp < mp - 5 ? 1 : -1;
                    int[] dimCands =
                    [
                        StepScalePitch(cp, dimDir),
                        StepScalePitch(cp, -dimDir),
                        StepScalePitch(StepScalePitch(cp, dimDir), dimDir),
                    ];
                    int bestCp2 = dimCands.MaxBy(c2 => ScoreDimCp2(c2, mp, cp));
                    if (ScoreDimCp2(bestCp2, mp, cp) > -100.0)
                    {
                        newEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 74, curContraProg, 0.72, 6, 98, 1));
                        newEvents.Add(MakeSynthEv(sR + halfBeat, eR, bestCp2, 71, curContraProg, 0.69, 6, 98, 1));
                        prevContraP = bestCp2;
                        prevMelP = mp;
                        prevBeatBp = curBp;
                        prevCantusHadB6 = cantusHasB6Now;
                        continue;
                    }
                }
                else if (melInBeat.Count >= 2 && !isOpeningStrum && halfBeat >= 2 && effStyle != "organum")
                {
                    int mp2 = melInBeat[^1].Pitch;
                    bool clashesHalf2 = MusicMath.Mod(Math.Abs(mp2 - cp), 12) is 1 or 2 or 6 or 10 or 11 || cp >= mp2 - 1;
                    if (clashesHalf2 || (strophicActive && mp2 != mp && bIdx % 2 == 1))
                    {
                        int cDir = mp2 > mp ? -1 : 1;
                        int[] dimCands2 =
                        [
                            StepScalePitch(cp, cDir),
                            StepScalePitch(cp, -cDir),
                            StepScalePitch(StepScalePitch(cp, cDir), cDir),
                        ];
                        int bestCp2 = dimCands2.MaxBy(c2 => ScoreDimCp2(c2, mp2, cp));
                        if (ScoreDimCp2(bestCp2, mp2, cp) > -100.0)
                        {
                            newEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 74, curContraProg, 0.72, 6, 98, 1));
                            newEvents.Add(MakeSynthEv(sR + halfBeat, eR, bestCp2, 72, curContraProg, 0.70, 6, 98, 1));
                            prevContraP = bestCp2;
                            prevMelP = mp2;
                            prevBeatBp = curBp;
                            prevCantusHadB6 = cantusHasB6Now;
                            continue;
                        }
                    }
                }

                if (isOpeningStrum && cp >= curBp && cp < 55 && cp + 12 <= mp - 5)
                    cp += 12;

                prevContraP = cp;
                prevMelP = mp;
                prevBeatBp = curBp;
                prevCantusHadB6 = cantusHasB6Now;
                newEvents.Add(MakeSynthEv(sR, eR, cp, 74, curContraProg, 0.72, 6, 98, 1));

                if (isOpeningStrum && cp >= 55)
                {
                    int[] strumTries = effStyle == "bordun" ? [7] : [7, 4, 3];
                    foreach (int ivTry in strumTries)
                    {
                        int cpHi = cp + ivTry;
                        int basIv = MusicMath.Mod(Math.Abs(cpHi - curBp), 12);
                        bool basOk = effStyle == "bordun" ? (basIv is 0 or 7) : (basIv is 0 or 3 or 4 or 7 or 8 or 9);
                        if (scaleSet.Contains(MusicMath.Mod(cpHi, 12))
                            && cpHi <= mp - 2
                            && MusicMath.Mod(Math.Abs(mp - cpHi), 12) is not (1 or 2 or 6 or 10 or 11)
                            && basOk)
                        {
                            var evOver = MakeSynthEv(sR, eR, cpHi, 73, curContraProg, 0.71, 6, 98, 1);
                            evOver.Extra["is_strum_overtone"] = true;
                            newEvents.Add(evOver);
                            break;
                        }
                    }
                }
            }
        }

        // Merge consecutive Tenor/Bordun (trk == 99) events in bordun/organum
        if (effStyle is "bordun" or "organum")
        {
            var cadenceEnds = barInfo.Where(bi => bi.IsCadence).Select(bi => bi.MEnd).ToHashSet();
            var tenor99 = newEvents.Where(e => IsSynthAccompany(e) && e.Trk == 99).OrderBy(x => x.R0).ToList();
            var otherEvs = newEvents.Where(e => !(IsSynthAccompany(e) && e.Trk == 99)).ToList();
            var merged99 = new List<QuantizedEvent>();
            foreach (var e in tenor99)
            {
                bool canMerge =
                    merged99.Count > 0
                    && e.R0 <= merged99[^1].R1
                    && e.Pitch == merged99[^1].Pitch
                    && e.Prog == merged99[^1].Prog
                    && (
                        effStyle == "bordun"
                        || (e.R1 - merged99[^1].R0 <= barRows * 4 && !cadenceEnds.Contains(merged99[^1].R1))
                    );
                if (canMerge)
                {
                    merged99[^1].R1 = Math.Max(merged99[^1].R1, e.R1);
                    merged99[^1].Vel = Math.Max(merged99[^1].Vel, e.Vel);
                    merged99[^1].Dyn = Math.Max(merged99[^1].Dyn, e.Dyn);
                    if (IsTruthyExtra(e, "is_ouvert"))
                        merged99[^1].Extra["is_ouvert"] = true;
                }
                else
                {
                    merged99.Add(e);
                }
            }
            newEvents = [.. otherEvs, .. merged99];
        }

        int clampedSids = MusicMath.Clamp(numSids, 1, 3);
        if (clampedSids >= 2)
        {
            var msEvents = SynthesizeMultisidConsortVoices(
                newEvents,
                leadEvs,
                barInfo,
                scaleSet,
                finalis,
                effStyle,
                barRows,
                beatRows,
                numBeats,
                allProgs,
                contraProg,
                bassProg,
                isBrass,
                isShawm,
                isKrummOrig,
                clampedSids);
            newEvents.AddRange(msEvents);
        }

        newEvents.AddRange(percEvs);
        return (newEvents, effStyle);
    }
}
