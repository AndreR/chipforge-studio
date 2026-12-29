namespace ChipForge.Core.Accompaniment;

public static partial class MedievalTheory
{
    private static List<QuantizedEvent> SynthesizeMultisidConsortVoices(
        List<QuantizedEvent> newEvents,
        List<QuantizedEvent> leadEvs,
        List<BarInfo> barInfo,
        HashSet<int> scaleSet,
        int finalis,
        string effStyle,
        int barRows,
        int beatRows,
        int numBeats,
        HashSet<int> allProgs,
        int contraProg,
        int bassProg,
        bool isBrass,
        bool isShawm,
        bool isKrummOrig,
        int numSids)
    {
        if (barInfo.Count == 0 || newEvents.Count == 0)
            return [];

        var usedProgs = new HashSet<int>(allProgs) { contraProg, bassProg };
        int PickDistinct(int[] candidates, int fallback)
        {
            foreach (int p in candidates)
            {
                if (usedProgs.Add(p))
                    return p;
            }
            return fallback;
        }

        bool isHaut = isBrass || isShawm || isKrummOrig;
        int triplumProg, drone5Prog, coriProg, subbassProg;
        if (effStyle == "organum")
        {
            triplumProg = PickDistinct([52, 41, 16, 74], 41);
            drone5Prog = PickDistinct([19, 16, 42, 70], 19);
            coriProg = PickDistinct([16, 52, 74, 41], 16);
            subbassProg = PickDistinct([19, 70, 52, 42], 19);
        }
        else if (effStyle == "estampie" && isHaut)
        {
            triplumProg = PickDistinct([68, 56, 74, 20], 68);
            drone5Prog = PickDistinct([20, 57, 70, 42], 20);
            coriProg = PickDistinct([56, 68, 74, 57], 56);
            subbassProg = PickDistinct([70, 20, 57, 42], 70);
        }
        else if (effStyle == "bordun")
        {
            triplumProg = PickDistinct([46, 74, 41, 105], 46);
            drone5Prog = PickDistinct([70, 20, 42, 32], 70);
            coriProg = PickDistinct([74, 40, 46, 41], 74);
            subbassProg = PickDistinct([20, 70, 42, 32], 20);
        }
        else
        {
            triplumProg = PickDistinct([46, 74, 41, 40, 105], 46);
            drone5Prog = PickDistinct([42, 32, 46, 70], 42);
            coriProg = PickDistinct([74, 40, 46, 105], 74);
            subbassProg = PickDistinct([32, 42, 70, 20], 32);
        }

        var coreEvs = newEvents.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        var tenorEvs = coreEvs.Where(e => e.PrefCh == 2 || e.Trk == 99).ToList();
        var contraEvs = coreEvs.Where(e => e.PrefCh == 1 || e.Trk == 98).ToList();

        static List<QuantizedEvent> SoundingAt(List<QuantizedEvent> evList, int sR, int eR) =>
            evList.Where(e => e.R0 < eR && e.R1 > sR).ToList();

        int StepScale(int pFrom, int direction = 1)
        {
            for (int d = 1; d <= 4; d++)
            {
                int cand = pFrom + direction * d;
                if (scaleSet.Contains(MusicMath.Mod(cand, 12)))
                    return cand;
            }
            return pFrom + 2 * direction;
        }

        static QuantizedEvent MakeMsEv(int r0, int r1, int pitch, int vel, int prog, double dyn, int prio, int trk, int prefCh, int pan)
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
                LockCh = 1,
                Pan = pan,
                IsAccompaniment = true,
                IsSynthAccompany = true,
                HasExplicitPan = true,
            };
            return ev;
        }

        var msEvents = new List<QuantizedEvent>();
        int? prevTripP = null;
        int? prevCantP = null;
        int? prevTenP = null;
        int? prevConP = null;

        foreach (var bi in barInfo)
        {
            int mStart = bi.MStart;
            int mEnd = bi.MEnd;
            bool isCadence = bi.IsCadence;
            bool isOuvertBar = bi.IsOuvert;
            int pIdx = bi.PhraseIdx;
            int curBarInPhrase = bi.BarInPhrase;

            var mCore = SoundingAt(coreEvs, mStart, mEnd);
            if (mCore.Count == 0)
            {
                prevTripP = null;
                prevCantP = null;
                prevTenP = null;
                prevConP = null;
                continue;
            }

            int barNumBeats = numBeats;
            int barBeatRows = beatRows;
            if (effStyle == "estampie" && barRows >= 12 && barRows % 4 == 0 && numBeats == 2)
            {
                barNumBeats = 4;
                barBeatRows = barRows / 4;
            }

            var beatSpans = new List<(int SR, int ER)>();
            if (isCadence)
            {
                beatSpans.Add((mStart, mEnd));
            }
            else
            {
                for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
                {
                    int sR = mStart + bIdx * barBeatRows;
                    int eR = Math.Min(mEnd, sR + barBeatRows);
                    if (sR < mEnd)
                        beatSpans.Add((sR, eR));
                }
            }

            // Voice 4 (Ch 3, trk 96): Triplum / Descant (SID 2 Right)
            for (int bIdx = 0; bIdx < beatSpans.Count; bIdx++)
            {
                var (sR, eR) = beatSpans[bIdx];
                var bLead = SoundingAt(leadEvs, sR, eR);
                var bTen = SoundingAt(tenorEvs, sR, eR);
                var bCon = SoundingAt(contraEvs, sR, eR);
                var bAll = SoundingAt(coreEvs, sR, eR);
                if (bAll.Count == 0) continue;

                int mp = bLead.Count > 0 ? bLead[0].Pitch : bAll.Max(e => e.Pitch);
                int tp = bTen.Count > 0 ? bTen.Min(e => e.Pitch) : bAll.Min(e => e.Pitch);
                int? cp = bCon.Count > 0 ? bCon[0].Pitch : null;
                bool isStrong = bIdx == 0;

                int loT = Math.Max(50, tp + 7);
                int hiT = Math.Min(81, mp + (effStyle is "discantus" or "estampie" ? 4 : 0));
                if (hiT < loT)
                    loT = Math.Max(48, hiT - 7);

                int? bestP = null;
                double bestSc = -999.0;
                for (int cand = loT; cand <= hiT; cand++)
                {
                    if (!scaleSet.Contains(MusicMath.Mod(cand, 12))) continue;
                    if (cand == mp || cand == tp || (cp is int cpv && cand == cpv)) continue;

                    int ivM = MusicMath.Mod(Math.Abs(mp - cand), 12);
                    int ivT = MusicMath.Mod(Math.Abs(cand - tp), 12);
                    int? ivC = cp is int cpv2 ? MusicMath.Mod(Math.Abs(cand - cpv2), 12) : null;

                    if (ivT is 1 or 2 or 5 or 6 or 10 or 11) continue;
                    if (ivM is 1 or 2 or 6 or 10 or 11) continue;
                    if (ivC is int ivCv && ivCv is 1 or 2 or 6 or 10 or 11) continue;

                    double sc = 0.0;
                    if (isCadence && !isOuvertBar)
                    {
                        sc += (ivT is 0 or 7 && ivM is 0 or 7) ? 14.0 : -12.0;
                    }
                    else
                    {
                        if (ivT is 0 or 7) sc += isStrong ? 4.5 : 3.0;
                        else if (ivT is 3 or 4 or 8 or 9) sc += isStrong ? 3.5 : 4.5;

                        if (cp is not null && ivC is int ivCv2)
                        {
                            if (ivCv2 is 3 or 4 or 5 or 7 or 8 or 9) sc += 3.2;
                            else if (ivCv2 == 0) sc -= 2.5;
                        }

                        if (cp is int cpv3 && cand >= cpv3 + 2 && cand <= mp - 2) sc += 3.5;
                        else if (cand <= mp - 3) sc += 2.0;

                        if (ivM is 3 or 4 or 8 or 9) sc += 2.6;
                        else if (ivM is 0 or 7) sc += isStrong ? 1.5 : 0.5;
                    }

                    if (prevTripP is int prevTp)
                    {
                        int dt = cand - prevTp;
                        int dist = Math.Abs(dt);
                        if (dist is 6 or 10 or 11) sc -= 9.5;
                        else if (dist is >= 1 and <= 3) sc += 3.5;
                        else if (dist == 0) sc += effStyle == "organum" ? 0.6 : -0.4;
                        else if (dist > 7) sc -= 4.0;

                        if (prevCantP is int prevMp)
                        {
                            int dm = mp - prevMp;
                            int prevIvM = MusicMath.Mod(Math.Abs(prevMp - prevTp), 12);
                            if (ivM is 0 or 7 && prevIvM == ivM && dm != 0 && dt != 0 && (dm > 0) == (dt > 0))
                                sc -= 14.0;
                            else if (dm != 0 && dt != 0 && (dm > 0) != (dt > 0))
                                sc += 3.2;
                        }
                        if (prevTenP is int prevTen)
                        {
                            int db = tp - prevTen;
                            int prevIvT = MusicMath.Mod(Math.Abs(prevTp - prevTen), 12);
                            if (ivT is 0 or 7 && prevIvT == ivT && db != 0 && dt != 0 && (db > 0) == (dt > 0))
                                sc -= 14.0;
                        }
                        if (prevConP is int prevCon && cp is int cpv4 && ivC is int ivCv3)
                        {
                            int dc = cpv4 - prevCon;
                            int prevIvC = MusicMath.Mod(Math.Abs(prevTp - prevCon), 12);
                            if (ivCv3 is 0 or 7 && prevIvC == ivCv3 && dc != 0 && dt != 0 && (dc > 0) == (dt > 0))
                                sc -= 12.0;
                        }
                    }

                    if (sc > bestSc)
                    {
                        bestSc = sc;
                        bestP = cand;
                    }
                }

                if (bestP is int bpVal && bestSc > -20.0)
                {
                    int halfB = (eR - sR) / 2;
                    bool cantusHeld = bLead.Count == 1 && bLead[0].R0 <= sR && bLead[0].R1 >= eR;
                    bool didDim = false;
                    int barPos = barInfo.IndexOf(bi);
                    if (cantusHeld && !isCadence && halfB >= 2 && effStyle is "discantus" or "estampie" && (barPos + bIdx) % 2 == 1)
                    {
                        int stepDir = bpVal > mp - 4 ? -1 : 1;
                        int pt2 = StepScale(bpVal, stepDir);
                        if (pt2 >= loT && pt2 <= hiT && pt2 != mp && pt2 != tp && (cp is null || pt2 != cp)
                            && MusicMath.Mod(Math.Abs(pt2 - tp), 12) is not (1 or 2 or 5 or 6 or 10 or 11)
                            && MusicMath.Mod(Math.Abs(pt2 - mp), 12) is not (1 or 2 or 6 or 10 or 11))
                        {
                            msEvents.Add(MakeMsEv(sR, sR + halfB, bpVal, 70, triplumProg, 0.68, 6, 96, 3, 96));
                            msEvents.Add(MakeMsEv(sR + halfB, eR, pt2, 66, triplumProg, 0.64, 6, 96, 3, 96));
                            prevTripP = pt2;
                            didDim = true;
                        }
                    }
                    if (!didDim)
                    {
                        msEvents.Add(MakeMsEv(sR, eR, bpVal, 70, triplumProg, 0.68, 6, 96, 3, 96));
                        prevTripP = bpVal;
                    }
                    prevCantP = mp;
                    prevTenP = tp;
                    prevConP = cp;
                }
            }

            // Voice 5 (Ch 4, trk 95): Sub-Bordun / Resonant Fifth-Pedal (SID 2 Right)
            var barTen = SoundingAt(tenorEvs, mStart, mEnd);
            int barRootP;
            if (effStyle == "bordun")
            {
                barRootP = 36 + finalis;
                while (barRootP < 40) barRootP += 12;
                int fifthP = barRootP + 7;
                if (!scaleSet.Contains(MusicMath.Mod(fifthP, 12)))
                    fifthP = barRootP + 12;
                msEvents.Add(MakeMsEv(mStart, mEnd, MusicMath.Clamp(fifthP, 33, 64), 66, drone5Prog, 0.64, 5, 95, 4, 92));
            }
            else if (effStyle == "organum")
            {
                barRootP = barTen.Count > 0 ? barTen.Min(e => e.Pitch) : (36 + finalis);
                int fifthP = barRootP + 7;
                if (!scaleSet.Contains(MusicMath.Mod(fifthP, 12)))
                    fifthP = barRootP >= 48 ? barRootP - 12 : barRootP + 12;
                if (fifthP > 60 && barRootP >= 48)
                    fifthP = barRootP - 12;
                msEvents.Add(MakeMsEv(mStart, mEnd, MusicMath.Clamp(fifthP, 33, 64), 66, drone5Prog, 0.64, 5, 95, 4, 92));
            }
            else if (effStyle == "estampie" && !isCadence && beatSpans.Count >= 2)
            {
                barRootP = barTen.Count > 0 ? barTen.Min(e => e.Pitch) : (36 + finalis);
                int[] offBeats = beatSpans.Count >= 4 ? [1, 3] : [1];
                foreach (int obI in offBeats)
                {
                    var (sR, eR) = beatSpans[obI];
                    var btHere = SoundingAt(tenorEvs, sR, eR);
                    int rp = btHere.Count > 0 ? btHere.Min(e => e.Pitch) : barRootP;
                    int p5 = rp + 7;
                    if (!scaleSet.Contains(MusicMath.Mod(p5, 12)))
                        p5 = rp < 46 ? rp + 12 : rp - 12;
                    int artEnd = (eR - sR >= 3) ? Math.Max(sR + 1, eR - 1) : eR;
                    msEvents.Add(MakeMsEv(sR, artEnd, MusicMath.Clamp(p5, 34, 62), 70, drone5Prog, 0.68, 5, 95, 4, 92));
                }
            }
            else
            {
                barRootP = barTen.Count > 0 ? barTen.Min(e => e.Pitch) : (36 + finalis);
                int[] pulseBeats = (isCadence || beatSpans.Count <= 2) ? [0] : [0, beatSpans.Count / 2];
                foreach (int pbI in pulseBeats)
                {
                    var (sR, eR) = beatSpans[pbI];
                    int spanEnd = (isCadence || pulseBeats.Length == 1)
                        ? mEnd
                        : (pbI == 0 ? beatSpans[pulseBeats[1]].SR : mEnd);
                    var btHere = SoundingAt(tenorEvs, sR, eR);
                    int rp = btHere.Count > 0 ? btHere.Min(e => e.Pitch) : barRootP;
                    int p5 = rp + 7;
                    if (!scaleSet.Contains(MusicMath.Mod(p5, 12)))
                        p5 = rp < 46 ? rp + 12 : rp - 12;
                    msEvents.Add(MakeMsEv(sR, spanEnd, MusicMath.Clamp(p5, 34, 62), pbI == 0 ? 68 : 62, drone5Prog, pbI == 0 ? 0.66 : 0.60, 5, 95, 4, 92));
                }
            }

            // Triple-SID Only (SID 3 Center Ch 6 & Ch 7)
            if (numSids >= 3)
            {
                if (isCadence || (pIdx % 2 == 1 && curBarInPhrase >= 1))
                {
                    foreach (var le in SoundingAt(leadEvs, mStart, mEnd))
                    {
                        int r0C = Math.Max(mStart, le.R0);
                        int r1C = Math.Min(mEnd, le.R1);
                        if (r1C <= r0C) continue;
                        int cP = (effStyle == "organum" && le.Pitch >= 64) ? le.Pitch - 12 : le.Pitch;
                        msEvents.Add(MakeMsEv(r0C, r1C, MusicMath.Clamp(cP, 45, 84), isCadence ? 68 : 64, coriProg, isCadence ? 0.66 : 0.62, 5, 94, 6, 64));
                    }
                }

                int subP = barRootP >= 45 ? barRootP - 12 : barRootP;
                if (isCadence || effStyle is "bordun" or "organum" || curBarInPhrase % 2 == 0)
                {
                    msEvents.Add(MakeMsEv(mStart, mEnd, MusicMath.Clamp(subP, 31, 52), isCadence ? 72 : 66, subbassProg, isCadence ? 0.70 : 0.64, 5, 93, 7, 64));
                }
            }
        }

        if (effStyle is "bordun" or "organum" && msEvents.Count > 0)
        {
            var cadenceEnds = barInfo.Where(bi => bi.IsCadence).Select(bi => bi.MEnd).ToHashSet();
            var mergedAll = new List<QuantizedEvent>();
            foreach (int mergeTrk in new[] { 95, 93 })
            {
                var tEvs = msEvents.Where(e => e.Trk == mergeTrk).OrderBy(x => x.R0).ToList();
                var mergedT = new List<QuantizedEvent>();
                foreach (var e in tEvs)
                {
                    bool canMerge =
                        mergedT.Count > 0
                        && e.R0 <= mergedT[^1].R1
                        && e.Pitch == mergedT[^1].Pitch
                        && e.Prog == mergedT[^1].Prog
                        && (
                            effStyle == "bordun"
                            || (e.R1 - mergedT[^1].R0 <= barRows * 4 && !cadenceEnds.Contains(mergedT[^1].R1))
                        );
                    if (canMerge)
                    {
                        mergedT[^1].R1 = Math.Max(mergedT[^1].R1, e.R1);
                        mergedT[^1].Vel = Math.Max(mergedT[^1].Vel, e.Vel);
                        mergedT[^1].Dyn = Math.Max(mergedT[^1].Dyn, e.Dyn);
                    }
                    else
                    {
                        mergedT.Add(e);
                    }
                }
                mergedAll.AddRange(mergedT);
            }
            var otherMs = msEvents.Where(e => e.Trk is not (95 or 93)).ToList();
            msEvents = [.. otherMs, .. mergedAll];
        }

        return msEvents;
    }

    /// <summary>
    /// Returns true when <paramref name="plan"/> is an untouched 1-strophe neutral GUI plan
    /// (generated solely to populate the Arrangement UI on MIDI load without user edits, overrides,
    /// synthetic accompaniment slots, or audition mutes). Such neutral plans must not force
    /// <see cref="ExpandShortPieceStrophes"/> or override <see cref="ChannelAllocator"/> voice scoring.
    /// </summary>
    public static bool IsNeutralUnmodifiedStrophePlan(IReadOnlyList<StrophePlanEntry>? plan)
    {
        if (plan is null || plan.Count != 1)
            return false;

        StrophePlanEntry sp = plan[0];
        if (sp.LeadProgramOverride.HasValue
            || sp.LeadSidInstrumentId.HasValue
            || sp.LeadOctaveShift != 0
            || Math.Abs(sp.LeadDynamicsScale - 1.0) > 1e-6
            || sp.LeadMuted
            || sp.LeadOrnamentLevel != 0
            || sp.LeadStereoPan != 0
            || sp.LeadBarOverrides is { Count: > 0 })
        {
            return false;
        }

        foreach (StropheAccompanimentSlot sl in sp.AccompanimentSlots)
        {
            bool isNeutralRole = string.Equals(sl.RoleId, "discantus", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sl.RoleId, "percussion", StringComparison.OrdinalIgnoreCase);
            if (!isNeutralRole
                || !sl.SourceTrackIndex.HasValue
                || sl.ProgramOverride.HasValue
                || sl.SidInstrumentId.HasValue
                || sl.OctaveShift != 0
                || Math.Abs(sl.DynamicsScale - 1.0) > 1e-6
                || Math.Abs(sl.ActivityScale - 1.0) > 1e-6
                || sl.OrnamentLevel != 0
                || sl.StereoPan != 0
                || sl.Muted
                || sl.BarOverrides is { Count: > 0 })
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Shared gating for accompaniment generation and strophe expansion used by both
    /// <see cref="ConversionPipeline"/> and <see cref="PreviewAudioService"/> so export and live preview
    /// stay 1:1 identical.
    /// </summary>
    public static (bool IsNeutralPlan, bool HasActiveSynthSlotInPlan, bool ShouldRunAccompaniment, bool ShouldExpandStrophes)
        EvaluateAccompanimentAndStropheGating(
            IReadOnlyList<StrophePlanEntry>? strophePlan,
            AccompanimentMode accompany,
            int? strophes)
    {
        bool isNeutralPlan = IsNeutralUnmodifiedStrophePlan(strophePlan);
        bool isUnconfigured = isNeutralPlan || strophePlan is null or { Count: 0 };
        bool hasActiveSynthSlotInPlan = strophePlan?.Any(sp =>
            sp.AccompanimentSlots.Any(sl =>
                !sl.Muted &&
                sl.SourceTrackIndex is null &&
                !string.Equals(sl.RoleId, "percussion", StringComparison.OrdinalIgnoreCase))) ?? false;

        bool shouldRunAccompaniment = accompany == AccompanimentMode.On
            || hasActiveSynthSlotInPlan
            || (accompany == AccompanimentMode.Auto && !isUnconfigured);

        // When no explicit StrophePlan is configured (null/empty, as in CLI/headless calls) or only a
        // neutral unmodified GUI plan is present, expand strophes only when explicitly requested
        // (strophes >= 2) or when accompaniment is forced On (with strophes != 1).
        bool shouldExpandStrophes = isUnconfigured
            ? (strophes is >= 2 || (accompany == AccompanimentMode.On && strophes != 1))
            : (strophes != 1 || strophePlan is { Count: > 0 })
              && (accompany != AccompanimentMode.Off || strophes is >= 2 || strophePlan is { Count: > 0 });

        return (isNeutralPlan, hasActiveSynthSlotInPlan, shouldRunAccompaniment, shouldExpandStrophes);
    }

    private sealed class StropheExpansionContext
    {
        public required List<QuantizedEvent> MelEvs { get; init; }
        public required List<QuantizedEvent> PercEvs { get; init; }
        public required Dictionary<int, List<QuantizedEvent>> ByTrk { get; init; }
        public required Dictionary<int, double> TrkAvgP { get; init; }
        public required int LeadTrk { get; init; }
        public required int? BassTrk { get; init; }
        public required List<QuantizedEvent> LeadSorted { get; init; }
        public required int FirstR0 { get; init; }
        public required int PickupRows { get; init; }
        public required int MaxMelR1 { get; init; }
        public required int StropheStride { get; init; }
        public required MeterAndKeyInfo Meter { get; init; }
        public required int FinalisPc { get; init; }
        public required string ModeName { get; init; }
        public required HashSet<int> ScaleSet { get; init; }
        public required int TaborPitch { get; init; }
        public required bool IsHomogeneousMel { get; init; }
        public required HashSet<int> AllProgs { get; init; }
        public required double PieceBpm { get; init; }
        public required string AccompanyStyle { get; init; }
        public required int NumSids { get; init; }
        public required bool IsCourtlyPoly { get; init; }
        public required bool IsSacred { get; init; }
        public required bool IsSerenePiece { get; init; }
        public required bool IsHautEnsemble { get; init; }
        public required bool HasSynthContra { get; init; }
        public required bool HasAnyBass { get; init; }
        public required HashSet<int> OuvertBars { get; init; }
        public required Dictionary<(int Trk, int R0, int Pitch), QuantizedEvent> NextLeadEv { get; init; }
        public bool HasOrigPerc => PercEvs.Count > 0;
        public bool IsDanceEligible =>
            !IsSerenePiece
            && !IsCourtlyPoly
            && (AccompanyStyle is "estampie" or "bordun" || PieceBpm >= 105.0 || Meter.IsCompoundDuple);

        public int Strophe1ConsortProg(int prog, bool isLead, bool isBass)
        {
            if (!IsHomogeneousMel || isLead) return prog;
            if (IsSacred) return isBass ? 52 : 16;
            if (IsHautEnsemble)
            {
                if (isBass) return GmPrograms.Krummhorn.Contains(prog) ? 20 : 70;
                return 57;
            }
            if (isBass)
            {
                if (GmPrograms.Cornetts.Contains(prog) || GmPrograms.Sackbuts.Contains(prog)) return 57;
                if (GmPrograms.Organs.Contains(prog) || GmPrograms.Krummhorn.Contains(prog) || GmPrograms.Choirs.Contains(prog) || GmPrograms.Shawms.Contains(prog)) return 70;
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog)) return 42;
                return 32;
            }
            if (GmPrograms.Cornetts.Contains(prog) || GmPrograms.Sackbuts.Contains(prog)) return 68;
            if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog)) return 41;
            if ((GmPrograms.Choirs.Contains(prog) || GmPrograms.Organs.Contains(prog) || GmPrograms.Krummhorn.Contains(prog)) && ByTrk.Count >= 3) return 41;
            if (GmPrograms.Flutes.Contains(prog) || GmPrograms.Choirs.Contains(prog)) return 24;
            if (GmPrograms.Lutes.Contains(prog)) return 105;
            return 24;
        }

        public int SwapStrophe2Prog(int prog, bool isLead, bool isBass)
        {
            if (IsSacred)
            {
                if (isBass) return prog == 52 ? 70 : 52;
                if (isLead) return !GmPrograms.Choirs.Contains(prog) ? 52 : 16;
                return prog != 41 ? 41 : 16;
            }
            if (AccompanyStyle == "bordun" || AllProgs.Overlaps(GmPrograms.Bagpipes) || AllProgs.Overlaps(GmPrograms.HurdyGurdy))
            {
                if (isBass) return prog != 20 ? 20 : 70;
                if (isLead)
                {
                    if (GmPrograms.Bagpipes.Contains(prog) || GmPrograms.HurdyGurdy.Contains(prog) || GmPrograms.Shawms.Contains(prog)) return 79;
                    return !GmPrograms.Violins.Contains(prog) ? 40 : 73;
                }
                return GmPrograms.Lutes.Contains(prog) ? 105 : 24;
            }
            if (IsHautEnsemble)
            {
                if (isBass) return prog != 20 ? 20 : 70;
                if (isLead) return !GmPrograms.Cornetts.Contains(prog) ? 59 : 68;
                return prog != 57 ? 57 : 20;
            }
            if (isBass)
            {
                if (GmPrograms.Cellos.Contains(prog) || GmPrograms.Gambas.Contains(prog)) return 70;
                if (GmPrograms.Dulzian.Contains(prog)) return 32;
                return 42;
            }
            if (isLead)
            {
                if (GmPrograms.Flutes.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog)) return 40;
                if (GmPrograms.Shawms.Contains(prog) || GmPrograms.Bagpipes.Contains(prog) || GmPrograms.Chalumeau.Contains(prog)) return 79;
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.HurdyGurdy.Contains(prog))
                    return GmPrograms.Gambas.Contains(prog) ? 73 : (GmPrograms.HurdyGurdy.Contains(prog) ? 79 : 74);
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) || GmPrograms.Psaltery.Contains(prog) || GmPrograms.Dulcimer.Contains(prog))
                    return 40;
                return 73;
            }
            if (GmPrograms.Lutes.Contains(prog)) return 105;
            if (GmPrograms.Psaltery.Contains(prog)) return 46;
            if (GmPrograms.Harps.Contains(prog)) return 41;
            if (GmPrograms.Flutes.Contains(prog) || GmPrograms.Chalumeau.Contains(prog)) return 79;
            if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog)) return 24;
            return 46;
        }

        public HashSet<int> TuttiStrophe3Progs(int prog, bool isLead, bool isBass)
        {
            if (IsSacred)
            {
                if (isBass) return [52];
                if (isLead)
                {
                    if (GmPrograms.Choirs.Contains(prog)) return [52, 41];
                    if (GmPrograms.Organs.Contains(prog)) return [19, 16];
                    return [19, 56];
                }
                return [19, 16];
            }
            if (AccompanyStyle == "bordun" || AllProgs.Overlaps(GmPrograms.Bagpipes) || AllProgs.Overlaps(GmPrograms.HurdyGurdy))
            {
                if (isBass) return [20];
                if (isLead) return [110, 40];
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog) || GmPrograms.Flutes.Contains(prog))
                    return [24, 32];
                return [Strophe1ConsortProg(prog, false, false)];
            }
            if (IsHautEnsemble)
            {
                if (isBass) return prog == 70 ? [20] : [70];
                if (isLead) return (GmPrograms.Cornetts.Contains(prog) || GmPrograms.Sackbuts.Contains(prog) || GmPrograms.Shawms.Contains(prog)) ? [56, 57] : [74, 47];
                return [57];
            }
            if (isBass)
            {
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) || GmPrograms.Virginal.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Flutes.Contains(prog))
                    return [32];
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog))
                    return [42];
                return [70];
            }
            if (isLead)
            {
                if (AccompanyStyle == "bordun" || GmPrograms.HurdyGurdy.Contains(prog) || GmPrograms.Bagpipes.Contains(prog))
                    return [110, 40];
                if (GmPrograms.Violins.Contains(prog) || GmPrograms.Gambas.Contains(prog))
                    return GmPrograms.Violins.Contains(prog) ? [40, 46] : [74, 41];
                if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) || GmPrograms.Psaltery.Contains(prog)
                    || GmPrograms.Dulcimer.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog))
                    return [24, 74];
                if (GmPrograms.Shawms.Contains(prog) || GmPrograms.Chalumeau.Contains(prog) || GmPrograms.Dulzian.Contains(prog))
                    return [74, 71];
                return [74, 41];
            }
            if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Pianos.Contains(prog) || GmPrograms.Virginal.Contains(prog) || GmPrograms.Flutes.Contains(prog))
                return [24, 32];
            return [Strophe1ConsortProg(prog, false, false)];
        }
    }

    private static int PrimaryNonPercProg(HashSet<int> progs)
    {
        foreach (int p in progs.OrderBy(x => x))
        {
            if (!GmPrograms.AllPercProgs.Contains(p))
                return p;
        }
        return progs.Min();
    }

    private static QuantizedEvent MakeStrophePercEv(int r0, int r1, int pitch, int vel, int prog, double dyn, int prio) => new()
    {
        R0 = r0,
        R1 = r1,
        Pitch = pitch,
        Vel = vel,
        Prog = prog,
        Progs = [prog],
        Dyn = dyn,
        Prio = prio,
        Trk = 97,
    };

    public static (List<QuantizedEvent> Events, int NewTotalRows, int? StropheStride) ExpandShortPieceStrophes(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        int division = 480,
        int grid = 120,
        string? midiPath = null,
        MidiMetadata? midiMeta = null,
        string accompanyStyle = "auto",
        int numSids = 1,
        int? forcedStrophes = null,
        IReadOnlyList<StrophePlanEntry>? strophePlan = null)
    {
        if (quantizedEvents.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], totalRows, null);

        bool hasCustomPlan = strophePlan is { Count: > 0 };
        if (forcedStrophes == 1 && !hasCustomPlan)
            return ([.. quantizedEvents.Select(e => e.Clone())], totalRows, null);

        var melEvs = quantizedEvents.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        var percEvs = quantizedEvents.Where(e => GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        if (melEvs.Count == 0)
            return ([.. quantizedEvents.Select(e => e.Clone())], totalRows, null);

        var ctx = BuildStropheContext(
            quantizedEvents, melEvs, percEvs, division, grid, midiPath, midiMeta, accompanyStyle, numSids);

        if (totalRows > 520 && !forcedStrophes.HasValue && !hasCustomPlan)
            return ExpandLongPieceTimbreArc(ctx, quantizedEvents, totalRows);

        int numStrophes = hasCustomPlan
            ? (forcedStrophes == 1 ? 1 : Math.Clamp(strophePlan!.Count, 1, 8))
            : forcedStrophes is >= 2
                ? Math.Clamp(forcedStrophes.Value, 2, 8)
                : (totalRows <= 330 ? 3 : 2);

        var expanded = new List<QuantizedEvent>(melEvs.Count * numStrophes + 32);
        for (int sIdx = 0; sIdx < numStrophes; sIdx++)
        {
            var planEntry = (hasCustomPlan && sIdx < strophePlan!.Count) ? strophePlan[sIdx] : null;
            ExpandSingleStrophe(ctx, expanded, sIdx, numStrophes, planEntry);
        }

        int newTotalRows = expanded.Count > 0 ? expanded.Max(e => e.R1) + 2 : totalRows;
        return (expanded, newTotalRows, ctx.StropheStride);
    }

    private static StropheExpansionContext BuildStropheContext(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        List<QuantizedEvent> melEvs,
        List<QuantizedEvent> percEvs,
        int division,
        int grid,
        string? midiPath,
        MidiMetadata? midiMeta,
        string accompanyStyle,
        int numSids)
    {
        var meter = ExtractMeterAndKey(midiMeta, midiPath, quantizedEvents, division, grid);
        int barRows = meter.BarRows;
        int firstR0 = melEvs.Min(e => e.R0);
        int pickupRows = DetectPickupRows(melEvs, midiMeta, division, grid, barRows, meter.TsNum, meter.TsDen, firstR0);
        int maxMelR1 = melEvs.Max(e => e.R1);
        int stropheStride = (maxMelR1 > barRows && MusicMath.Mod(maxMelR1, barRows) is > 0 and <= 2)
            ? (maxMelR1 / barRows) * barRows
            : Math.Max(barRows, ((maxMelR1 + barRows - 1) / barRows) * barRows);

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
        int maxTLen = byTrk.Values.Max(v => v.Count);
        int leadTrk = byTrk.Keys.MaxBy(t =>
            (byTrk[t].Any(x => x.PrefCh == 0) ? 100.0 : 0.0)
            + byTrk[t].Average(x => x.Pitch)
            + (byTrk[t].Count >= 0.4 * maxTLen ? 12.0 : -24.0));
        int? bassTrk = byTrk.Count >= 2
            ? byTrk.Keys.Where(t => t != leadTrk).MinBy(t => byTrk[t].Average(x => x.Pitch))
            : null;
        var trkAvgP = byTrk.ToDictionary(kv => kv.Key, kv => kv.Value.Average(x => x.Pitch));

        var leadByR0 = new Dictionary<int, QuantizedEvent>();
        foreach (var x in byTrk[leadTrk])
        {
            if (!leadByR0.TryGetValue(x.R0, out var cur) || x.Pitch > cur.Pitch)
                leadByR0[x.R0] = x;
        }
        var leadSorted = leadByR0.Keys.OrderBy(k => k).Select(k => leadByR0[k]).ToList();

        var modeInfo = DetectMedievalMode(melEvs, leadSorted, meter.KsSf, meter.KsMi, meter.BeatRows);
        var allProgs = melEvs.SelectMany(e => EffectiveProgs(e)).ToHashSet();
        string baseName = Path.GetFileName(midiPath ?? string.Empty).ToLowerInvariant();
        double pieceBpm = (midiMeta is not null && midiMeta.Bpm > 0) ? midiMeta.Bpm : 100.0;
        var origTrks = melEvs.Where(e => !IsSynthAccompany(e) && e.Trk != 97).Select(e => e.Trk).ToHashSet();
        bool hasAnySynth = melEvs.Any(IsSynthAccompany);

        bool isSacred =
            accompanyStyle == "organum"
            || SacredKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal))
            || (
                (allProgs.Overlaps(GmPrograms.Organs) || allProgs.Overlaps(GmPrograms.Choirs))
                && accompanyStyle != "estampie"
                && !(meter.IsCompoundDuple && pieceBpm >= 115.0)
                && !DanceKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal))
            );
        bool isSerenePiece = isSacred || pieceBpm <= 84.0 || SereneKeywords.Any(k => baseName.Contains(k, StringComparison.Ordinal));
        bool isHautEnsemble = (allProgs.Overlaps(GmPrograms.Cornetts) || allProgs.Overlaps(GmPrograms.Sackbuts) || allProgs.Overlaps(GmPrograms.Shawms)) && !isSacred;

        var nextLeadEv = new Dictionary<(int Trk, int R0, int Pitch), QuantizedEvent>();
        for (int li = 0; li < leadSorted.Count - 1; li++)
        {
            var curLe = leadSorted[li];
            var nxtLe = leadSorted[li + 1];
            if (nxtLe.R0 <= curLe.R1 + 1)
                nextLeadEv[(curLe.Trk, curLe.R0, curLe.Pitch)] = nxtLe;
        }

        return new StropheExpansionContext
        {
            MelEvs = melEvs,
            PercEvs = percEvs,
            ByTrk = byTrk,
            TrkAvgP = trkAvgP,
            LeadTrk = leadTrk,
            BassTrk = bassTrk,
            LeadSorted = leadSorted,
            FirstR0 = firstR0,
            PickupRows = pickupRows,
            MaxMelR1 = maxMelR1,
            StropheStride = stropheStride,
            Meter = meter,
            FinalisPc = modeInfo.Finalis,
            ModeName = modeInfo.ModeName,
            ScaleSet = modeInfo.ScalePcs.ToHashSet(),
            TaborPitch = 36 + modeInfo.Finalis,
            IsHomogeneousMel = melEvs.Select(e => e.Prog).Distinct().Count() == 1,
            AllProgs = allProgs,
            PieceBpm = pieceBpm,
            AccompanyStyle = accompanyStyle,
            NumSids = numSids,
            IsCourtlyPoly = origTrks.Count >= 3 && !hasAnySynth,
            IsSacred = isSacred,
            IsSerenePiece = isSerenePiece,
            IsHautEnsemble = isHautEnsemble,
            HasSynthContra = melEvs.Any(e => IsSynthAccompany(e) && e.Trk == 98),
            HasAnyBass = melEvs.Any(e => e.PrefCh == 2 || e.Trk == 99),
            OuvertBars = melEvs.Where(e => e.IsOuvert).Select(e => e.R0).ToHashSet(),
            NextLeadEv = nextLeadEv,
        };
    }

    private static (List<QuantizedEvent> Events, int NewTotalRows, int? StropheStride) ExpandLongPieceTimbreArc(
        StropheExpansionContext ctx,
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows)
    {
        if (!ctx.IsHomogeneousMel || ctx.ByTrk.Count != 2)
            return ([.. quantizedEvents.Select(e => e.Clone())], totalRows, null);

        int barRows = ctx.Meter.BarRows;
        int beatRows = ctx.Meter.BeatRows;
        int phrUnit = Math.Max(16, barRows * 4);
        int secUnit = Math.Max(phrUnit * 3, ((totalRows / 3) / phrUnit) * phrUnit);
        int sec1End = secUnit;
        int sec2End = secUnit * 2;

        var leadEvsAll = ctx.ByTrk[ctx.LeadTrk]
            .Where(e => !ctx.ByTrk[ctx.LeadTrk].Any(o => o.Trk == ctx.LeadTrk && o.R0 <= e.R0 && e.R0 < o.R1 && o.Pitch > e.Pitch))
            .ToList();
        if (leadEvsAll.Count == 0) leadEvsAll = ctx.ByTrk[ctx.LeadTrk];

        var phrDurs = new Dictionary<int, List<int>>();
        foreach (var e in leadEvsAll)
        {
            int key = e.R0 / phrUnit;
            if (!phrDurs.TryGetValue(key, out var list))
            {
                list = [];
                phrDurs[key] = list;
            }
            list.Add(e.R1 - e.R0);
        }
        var phrAvgDur = phrDurs.ToDictionary(kv => kv.Key, kv => kv.Value.Average());

        double overallAvgDur = leadEvsAll.Average(e => e.R1 - e.R0);
        double overallDensity = leadEvsAll.Count / (double)Math.Max(1, totalRows);
        double avgLeadPitch = leadEvsAll.Average(e => e.Pitch);
        bool isMinorMode = ctx.ModeName is "dorian" or "phrygian" or "aeolian";
        bool isLyricalSlow = ctx.PieceBpm <= 92.0 || (overallAvgDur >= Math.Max(5.5, beatRows * 0.75) && ctx.PieceBpm < 110.0);
        bool isEnergeticMarch = !ctx.IsSacred && !isLyricalSlow
            && (ctx.PieceBpm >= 108.0 || (ctx.Meter.IsCompoundDuple && ctx.PieceBpm >= 96.0) || overallDensity >= 0.28);

        var updated = new List<QuantizedEvent>(ctx.MelEvs.Count + 32);
        foreach (var ev in ctx.MelEvs)
        {
            var ne = ev.Clone();
            bool isLead = ev.Trk == ctx.LeadTrk && !ctx.MelEvs.Any(o =>
                o.Trk == ctx.LeadTrk && o.R0 <= ev.R0 && o.R1 > ev.R0 && o.Pitch >= ev.Pitch + 3
                && !(o.R0 == ev.R0 && Math.Abs(o.R1 - ev.R1) <= 2 && (o.Pitch - ev.Pitch) is 12 or 24));
            bool isBass = ev.Trk != ctx.LeadTrk && !ctx.MelEvs.Any(o =>
                o.Trk == ev.Trk && o.R0 <= ev.R0 && o.R1 > ev.R0 && o.Pitch < ev.Pitch);
            double locDur = phrAvgDur.GetValueOrDefault(ev.R0 / phrUnit, 5.0);

            if (isLead && locDur <= 2.2 && ev.R0 < sec1End)
            {
                int arpP = (isLyricalSlow || avgLeadPitch >= 67.0) ? 46 : 6;
                ne.Prog = arpP;
                ne.Progs = [arpP];
            }
            else if (ev.R0 < sec1End)
            {
                int p1 = (isLead && isLyricalSlow && (GmPrograms.Pianos.Contains(ev.Prog) || GmPrograms.Virginal.Contains(ev.Prog)))
                    ? (avgLeadPitch >= 66.0 ? 74 : 41)
                    : ctx.Strophe1ConsortProg(ev.Prog, isLead, isBass);
                ne.Prog = p1;
                ne.Progs = [p1];
            }
            else if (ev.R0 < sec2End)
            {
                int p2;
                if (isLead && isEnergeticMarch) p2 = ctx.Meter.IsCompoundDuple ? 40 : 68;
                else if (isLead && isLyricalSlow) p2 = (isMinorMode && avgLeadPitch < 66.0) ? 52 : 73;
                else p2 = ctx.SwapStrophe2Prog(ev.Prog, isLead, isBass);
                ne.Prog = p2;
                ne.Progs = [p2];
            }
            else
            {
                HashSet<int> tProgs;
                if (isLead && isEnergeticMarch) tProgs = ctx.Meter.IsCompoundDuple ? [40, 46] : [56, 57];
                else if (isLead && isLyricalSlow) tProgs = !isMinorMode ? [74, 41] : [74, 71];
                else tProgs = ctx.TuttiStrophe3Progs(ev.Prog, isLead, isBass);
                ne.Progs = tProgs;
                ne.Prog = PrimaryNonPercProg(tProgs);
            }
            updated.Add(ne);
        }

        if (ctx.PercEvs.Count == 0 && !ctx.IsSerenePiece && isEnergeticMarch)
        {
            int percStart = Math.Max(ctx.FirstR0 + ctx.PickupRows, (ctx.PieceBpm >= 115.0 || ctx.Meter.IsCompoundDuple) ? sec1End : sec2End);
            for (int bStart = percStart; bStart < ctx.MaxMelR1 - beatRows; bStart += barRows)
            {
                if (!ctx.MelEvs.Any(e => e.R0 < bStart + barRows && e.R1 > bStart)) continue;
                updated.Add(MakeStrophePercEv(bStart, bStart + 2, ctx.TaborPitch, 82, 47, 0.78, 7));
                if (bStart >= sec2End && (ctx.PieceBpm >= 112.0 || ctx.Meter.IsCompoundDuple))
                {
                    int tRow = bStart + (ctx.Meter.IsTriple ? 2 * beatRows : beatRows);
                    if (tRow < ctx.MaxMelR1 - 2)
                        updated.Add(MakeStrophePercEv(tRow, tRow + 1, 62, 76, GmPrograms.PercTambourine, 0.74, 5));
                }
            }
        }
        updated.AddRange(ctx.PercEvs.Select(e => e.Clone()));
        return (updated, totalRows, null);
    }

    private static void ExpandSingleStrophe(
        StropheExpansionContext ctx,
        List<QuantizedEvent> expanded,
        int sIdx,
        int numStrophes,
        StrophePlanEntry? planEntry)
    {
        int rOff = sIdx * ctx.StropheStride;
        bool isFinalStrophe = sIdx == numStrophes - 1;
        var fedSlots = new HashSet<StropheAccompanimentSlot>();

        foreach (var ev in ctx.MelEvs)
        {
            ExpandSingleStropheMelodicEvent(
                ctx, expanded, ev, sIdx, numStrophes, rOff, isFinalStrophe, planEntry, fedSlots);
        }

        if (planEntry is not null)
        {
            var unfedRoleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var slot in planEntry.AccompanimentSlots)
            {
                if (!SlotCanBeActive(slot) || slot.SourceTrackIndex.HasValue || fedSlots.Contains(slot))
                    continue;
                string role = (slot.RoleId ?? string.Empty).ToLowerInvariant();
                if (role == "percussion")
                    continue;
                int roleLayerIdx = unfedRoleCounts.GetValueOrDefault(role, 0);
                unfedRoleCounts[role] = roleLayerIdx + 1;
                SynthesizeUnfedSlot(
                    expanded, slot, role, roleLayerIdx,
                    ctx.FirstR0, ctx.PickupRows, ctx.MaxMelR1, ctx.Meter.BarRows, ctx.Meter.BeatRows,
                    rOff, ctx.StropheStride, isFinalStrophe,
                    ctx.FinalisPc, ctx.ScaleSet, ctx.MelEvs, ctx.LeadSorted, ctx.NumSids);
            }
        }

        ExpandStrophePercussion(ctx, expanded, sIdx, numStrophes, rOff, isFinalStrophe, planEntry);
    }

    private static void ExpandSingleStropheMelodicEvent(
        StropheExpansionContext ctx,
        List<QuantizedEvent> expanded,
        QuantizedEvent ev,
        int sIdx,
        int numStrophes,
        int rOff,
        bool isFinalStrophe,
        StrophePlanEntry? planEntry,
        HashSet<StropheAccompanimentSlot> fedSlots)
    {
        if (!isFinalStrophe && ev.R0 >= ctx.StropheStride) return;
        if (planEntry is null)
        {
            if (numStrophes == 3 && sIdx == 0 && ctx.HasSynthContra && ctx.HasAnyBass && IsSynthAccompany(ev) && ev.Trk is 98 or 96 or 94)
                return;
            if (numStrophes == 3 && sIdx == 1 && IsSynthAccompany(ev) && ev.Trk == 94)
                return;
        }

        bool hasHigherOnTrk = ctx.MelEvs.Any(o => o.Trk == ev.Trk && o.R0 <= ev.R0 && ev.R0 < o.R1 && o.Pitch > ev.Pitch);
        bool isLead = (ev.Trk == ctx.LeadTrk || ev.PrefCh == 0) && !hasHigherOnTrk;
        bool isBass = ev.PrefCh == 2 || (ctx.BassTrk is int bt && ev.Trk == bt && (ctx.ByTrk.Count >= 3 || ctx.TrkAvgP.GetValueOrDefault(ev.Trk, 60.0) < 57.0));
        int barRows = ctx.Meter.BarRows;
        int beatRows = ctx.Meter.BeatRows;
        int bar1Based = barRows > 0 ? Math.Max(1, (Math.Max(0, ev.R0) / barRows) + 1) : 1;

        BarOverride? leadBarOv = (planEntry is not null && isLead)
            ? BarOverride.ResolveForBar(planEntry.LeadBarOverrides, bar1Based)
            : null;
        bool effLeadMuted = leadBarOv?.Muted ?? (planEntry?.LeadMuted ?? false);
        if (planEntry is not null && isLead && effLeadMuted)
            return;

        List<StropheAccompanimentSlot>? matchedSlots = null;
        if (planEntry is not null && !isLead)
        {
            matchedSlots = FindMatchingAccompanimentSlots(planEntry, ev, isBass);
            if (matchedSlots.Count == 0 || matchedSlots.All(s => !SlotCanBeActive(s)))
                return;
        }

        var ne = ev.Clone();
        ne.R0 = ev.R0 + rOff;
        ne.R1 = ev.R1 + rOff;
        if (!isFinalStrophe && ne.R1 >= rOff + ctx.StropheStride)
            ne.R1 = Math.Max(ne.R0 + 1, rOff + ctx.StropheStride - 1);

        bool leadHandledByPlan = false;
        int effLeadOrnLevel = planEntry?.LeadOrnamentLevel ?? 0;
        if (planEntry is not null)
        {
            if (isLead)
            {
                int effLeadPan = leadBarOv?.StereoPan ?? planEntry.LeadStereoPan;
                int? effLeadSid = leadBarOv?.SidInstrumentId ?? planEntry.LeadSidInstrumentId;
                int effLeadOct = leadBarOv?.OctaveShift ?? planEntry.LeadOctaveShift;
                double effLeadDyn = leadBarOv?.DynamicsScale ?? planEntry.LeadDynamicsScale;
                effLeadOrnLevel = leadBarOv?.OrnamentLevel ?? planEntry.LeadOrnamentLevel;

                if (ResolvePanChannel(effLeadPan, 0, ctx.NumSids) is int lPanCh)
                {
                    ne.PrefCh = lPanCh;
                    ne.LockCh = lPanCh;
                }
                else
                {
                    ne.PrefCh = 0;
                }
                if (effLeadSid is { } lSid)
                    ne.ForcedInst = lSid;
                if (planEntry.LeadProgramOverride is { } lProg)
                {
                    ne.Prog = lProg;
                    ne.Progs = [lProg];
                }
                else
                {
                    ne.Progs = new HashSet<int>(EffectiveProgs(ev));
                }
                if (effLeadOct != 0)
                    ne.Pitch = Math.Clamp(ne.Pitch + effLeadOct * 12, 24, 108);
                ne.Dyn = MusicMath.Clamp(ev.Dyn * effLeadDyn, 0.20, 1.0);
                leadHandledByPlan = true;
            }
            else if (matchedSlots is { Count: > 0 })
            {
                int activeMatchIdx = 0;
                foreach (var rawSlot in matchedSlots)
                {
                    if (SlotCanBeActive(rawSlot))
                        fedSlots.Add(rawSlot);
                    var slot = ResolveSlotForBar(rawSlot, bar1Based);
                    if (slot.Muted) continue;
                    var slotEv = ne.Clone();
                    int localV = string.Equals(slot.RoleId, "bass", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                    if (ResolvePanChannel(slot.StereoPan, localV, ctx.NumSids) is int sPanCh)
                    {
                        slotEv.PrefCh = sPanCh;
                        slotEv.LockCh = sPanCh;
                    }
                    else if (activeMatchIdx > 0 && ctx.NumSids >= 2)
                    {
                        int layerCh = (activeMatchIdx % ctx.NumSids) * 3 + localV;
                        slotEv.PrefCh = layerCh;
                        slotEv.LockCh = layerCh;
                    }
                    else
                    {
                        slotEv.PrefCh = localV;
                    }
                    activeMatchIdx++;
                    if (slot.SidInstrumentId is { } aSid)
                        slotEv.ForcedInst = aSid;
                    if (slot.ProgramOverride is { } aProg)
                    {
                        slotEv.Prog = aProg;
                        slotEv.Progs = [aProg];
                    }
                    else
                    {
                        slotEv.Progs = new HashSet<int>(EffectiveProgs(ev));
                    }
                    if (slot.OctaveShift != 0)
                        slotEv.Pitch = Math.Clamp(slotEv.Pitch + slot.OctaveShift * 12, 24, 108);
                    slotEv.Dyn = MusicMath.Clamp(ev.Dyn * slot.DynamicsScale, 0.20, 1.0);
                    EmitAccompanimentWithActivity(
                        expanded, slotEv, ev, slot,
                        ctx.FirstR0, barRows, beatRows, rOff, ctx.StropheStride, isFinalStrophe,
                        ctx.ScaleSet, ctx.MelEvs);
                }
                return;
            }
        }

        if (!leadHandledByPlan && IsSynthAccompany(ev) && ev.Trk is 93 or 94 or 95 or 96)
        {
            ne.Progs = new HashSet<int>(EffectiveProgs(ev));
            double dynScale = sIdx == 0 ? 0.86 : (!isFinalStrophe ? 0.96 : 1.05);
            ne.Dyn = MusicMath.Clamp(ev.Dyn * dynScale, 0.45, 1.0);
            expanded.Add(ne);
            return;
        }

        if (!leadHandledByPlan)
            ApplyDefaultStropheTimbre(ctx, ev, ne, sIdx, numStrophes, isFinalStrophe, isLead, isBass);

        if (ev.IsStrumOvertone && SidTables.GetInstrumentFamily(ne.Progs) != InstrumentFamily.Pluck)
            return;

        if (TryEmitStropheOrnament(ctx, expanded, ne, ev, sIdx, numStrophes, rOff, isLead, effLeadOrnLevel, planEntry))
            return;

        expanded.Add(ne);
    }

    private static void ApplyDefaultStropheTimbre(
        StropheExpansionContext ctx,
        QuantizedEvent ev,
        QuantizedEvent ne,
        int sIdx,
        int numStrophes,
        bool isFinalStrophe,
        bool isLead,
        bool isBass)
    {
        int effProg = (!isLead && !isBass && ev.Trk == ctx.LeadTrk) ? 24 : ev.Prog;
        if (sIdx == 0)
        {
            int p1 = ctx.Strophe1ConsortProg(effProg, isLead, isBass);
            ne.Prog = p1;
            ne.Progs = ctx.IsHomogeneousMel ? [p1] : new HashSet<int>(EffectiveProgs(ev));
            ne.Dyn = Math.Min(1.0, ev.Dyn * 0.94);
        }
        else if (sIdx == 1 && !isFinalStrophe)
        {
            int newP = ctx.SwapStrophe2Prog(effProg, isLead, isBass);
            ne.Prog = newP;
            ne.Progs = [newP];
            ne.Dyn = Math.Min(1.0, Math.Max(0.75, ev.Dyn * 1.00));
        }
        else
        {
            if (numStrophes == 2)
            {
                if (isLead)
                {
                    var tProgs = ctx.TuttiStrophe3Progs(effProg, true, false);
                    ne.Progs = tProgs;
                    ne.Prog = PrimaryNonPercProg(tProgs);
                }
                else
                {
                    int newP = ctx.SwapStrophe2Prog(effProg, false, isBass);
                    ne.Prog = newP;
                    ne.Progs = [newP];
                }
            }
            else
            {
                var tProgs = ctx.TuttiStrophe3Progs(effProg, isLead, isBass);
                ne.Progs = tProgs;
                ne.Prog = PrimaryNonPercProg(tProgs);
            }
            ne.Dyn = Math.Min(1.0, Math.Max(0.85, ev.Dyn * 1.06));
        }
    }

    private static bool TryEmitStropheOrnament(
        StropheExpansionContext ctx,
        List<QuantizedEvent> expanded,
        QuantizedEvent ne,
        QuantizedEvent ev,
        int sIdx,
        int numStrophes,
        int rOff,
        bool isLead,
        int effLeadOrnLevel,
        StrophePlanEntry? planEntry)
    {
        int barRows = ctx.Meter.BarRows;
        int beatRows = ctx.Meter.BeatRows;
        int durR = ne.R1 - ne.R0;
        ctx.NextLeadEv.TryGetValue((ev.Trk, ev.R0, ev.Pitch), out var nxtLe);
        int? nxtP = nxtLe?.Pitch;
        bool isPenultLandini =
            nxtP is int npL && (npL - ev.Pitch) is 1 or 2
            && durR >= Math.Max(4, beatRows);

        bool canOrnS2;
        bool canOrnS3;
        if (planEntry is not null)
        {
            canOrnS2 = false;
            canOrnS3 =
                planEntry.EnableOrnament && isLead
                && nxtP is int npP
                && ev.R1 <= ctx.MaxMelR1 - barRows
                && (durR >= barRows || isPenultLandini || (durR >= Math.Max(4, beatRows) && Math.Abs(npP - ev.Pitch) is 3 or 4));
        }
        else
        {
            canOrnS2 =
                sIdx == 1 && isLead && !ctx.IsSacred
                && durR >= Math.Max(4, beatRows)
                && ev.R1 < ctx.MaxMelR1 - barRows
                && nxtP is int np2 && Math.Abs(np2 - ev.Pitch) is 3 or 4;
            canOrnS3 =
                sIdx == 2 && numStrophes == 3 && isLead && !ctx.IsSacred
                && nxtP is int np3
                && ev.R1 <= ctx.MaxMelR1 - barRows
                && (durR >= barRows || isPenultLandini || (durR >= Math.Max(4, beatRows) && Math.Abs(np3 - ev.Pitch) is 3 or 4));
        }

        if (planEntry is not null && isLead && effLeadOrnLevel >= 1 && durR >= 4)
        {
            int? shiftedNextP = nxtP is int npVal ? Math.Clamp(npVal + (ne.Pitch - ev.Pitch), 24, 108) : null;
            if (EmitOrnamentedNote(expanded, ne, ev, effLeadOrnLevel, shiftedNextP, rOff, ctx.ScaleSet, ctx.MelEvs))
                return true;
        }

        if (!(canOrnS2 || canOrnS3) || nxtLe is null || nxtP is not int nxtPVal)
            return false;

        int ornLen = Math.Max(1, Math.Min(2, durR / (canOrnS2 ? 3 : 4)));
        int splitRow = ne.R1 - ornLen;
        if (splitRow <= ne.R0 + 1)
            return false;

        int origSplit = splitRow - rOff;
        int origEnd = ne.R1 - rOff;
        int nxtR0 = nxtLe.R0;
        var simEvs = ctx.MelEvs.Where(o => !ReferenceEquals(o, ev) && (o.Trk != ev.Trk || o.Pitch != ev.Pitch) && o.R0 < origEnd && o.R1 > origSplit).ToList();
        var nxtSimEvs = ctx.MelEvs.Where(o => !ReferenceEquals(o, ev) && (o.Trk != ev.Trk || o.Pitch != ev.Pitch) && o.R0 <= nxtR0 && nxtR0 < o.R1).ToList();

        var ornAttempts = new List<(int Dir, int[] Steps)>();
        if (canOrnS2)
        {
            ornAttempts.Add((nxtPVal > ev.Pitch ? 1 : -1, [1, 2]));
        }
        else
        {
            ornAttempts.Add((nxtPVal > ev.Pitch ? -1 : 1, [1, 2, -1, -2]));
            if (Math.Abs(nxtPVal - ev.Pitch) is 3 or 4)
                ornAttempts.Add((nxtPVal > ev.Pitch ? 1 : -1, [1, 2]));
        }

        int? passP = null;
        foreach (var (passDir, stepTries) in ornAttempts)
        {
            foreach (int dStep in stepTries)
            {
                int candPt = ev.Pitch + passDir * dStep;
                if (!ctx.ScaleSet.Contains(MusicMath.Mod(candPt, 12)) || candPt == nxtPVal || candPt == ev.Pitch)
                    continue;
                if (simEvs.Any(o => MusicMath.Mod(Math.Abs(candPt - o.Pitch), 12) is 1 or 6 or 11))
                    continue;

                bool createsParallel = false;
                int dm = nxtPVal - candPt;
                foreach (var o in simEvs)
                {
                    int ivPass = MusicMath.Mod(Math.Abs(candPt - o.Pitch), 12);
                    if (ivPass is not (0 or 7)) continue;
                    foreach (var no in nxtSimEvs)
                    {
                        if (no.Trk == o.Trk || no.PrefCh == o.PrefCh)
                        {
                            int @do = no.Pitch - o.Pitch;
                            int ivNxt = MusicMath.Mod(Math.Abs(nxtPVal - no.Pitch), 12);
                            if (ivNxt == ivPass && dm != 0 && @do != 0 && (dm > 0) == (@do > 0))
                            {
                                createsParallel = true;
                                break;
                            }
                        }
                    }
                    if (createsParallel) break;
                }
                if (!createsParallel)
                {
                    passP = candPt;
                    break;
                }
            }
            if (passP is not null) break;
        }

        if (passP is not int pp)
            return false;

        int octDelta = ne.Pitch - ev.Pitch;
        var ornEv = ne.Clone();
        ne.R1 = splitRow;
        ornEv.R0 = splitRow;
        ornEv.Pitch = Math.Clamp(pp + octDelta, 24, 108);
        ornEv.Progs = new HashSet<int>(ne.Progs);
        ornEv.Dyn = Math.Max(0.65, ne.Dyn * 0.92);
        expanded.Add(ne);
        expanded.Add(ornEv);
        return true;
    }

    private static void ExpandStrophePercussion(
        StropheExpansionContext ctx,
        List<QuantizedEvent> expanded,
        int sIdx,
        int numStrophes,
        int rOff,
        bool isFinalStrophe,
        StrophePlanEntry? planEntry)
    {
        List<StropheAccompanimentSlot?> percSlotsToRun;
        if (planEntry is not null)
        {
            var allPercSlots = planEntry.AccompanimentSlots
                .Where(s => string.Equals(s.RoleId, "percussion", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (allPercSlots.Count > 0)
            {
                var activePercSlots = allPercSlots.Where(SlotCanBeActive).ToList();
                if (activePercSlots.Count == 0)
                    return;
                percSlotsToRun = [.. activePercSlots];
            }
            else
            {
                percSlotsToRun = ctx.HasOrigPerc ? [null] : [];
            }
        }
        else
        {
            percSlotsToRun = [null];
        }

        for (int pSlotIdx = 0; pSlotIdx < percSlotsToRun.Count; pSlotIdx++)
        {
            var basePercSlot = percSlotsToRun[pSlotIdx];
            if (ctx.HasOrigPerc)
                ExpandExistingPercussionForSlot(ctx, expanded, rOff, isFinalStrophe, basePercSlot, pSlotIdx);
            else
                SynthesizeStrophePercussionForSlot(ctx, expanded, sIdx, numStrophes, rOff, isFinalStrophe, basePercSlot, pSlotIdx);
        }
    }

    private static QuantizedEvent ApplyPercSlotSettings(
        QuantizedEvent pev,
        StropheAccompanimentSlot? effSlot,
        int pSlotIdx,
        int numSids)
    {
        if (effSlot is null)
            return pev;
        pev.Dyn = MusicMath.Clamp(pev.Dyn * effSlot.DynamicsScale, 0.20, 1.0);
        if (effSlot.OctaveShift != 0)
            pev.Pitch = Math.Clamp(pev.Pitch + effSlot.OctaveShift * 12, 24, 108);
        if (effSlot.SidInstrumentId is { } pSid)
            pev.ForcedInst = pSid;
        if (ResolvePanChannel(effSlot.StereoPan, 2, numSids) is int pCh)
        {
            pev.PrefCh = pCh;
            pev.LockCh = pCh;
        }
        else if (pSlotIdx > 0 && numSids >= 2)
        {
            int layerCh = (pSlotIdx % numSids) * 3 + 2;
            pev.PrefCh = layerCh;
            pev.LockCh = layerCh;
        }
        return pev;
    }

    private static void ExpandExistingPercussionForSlot(
        StropheExpansionContext ctx,
        List<QuantizedEvent> expanded,
        int rOff,
        bool isFinalStrophe,
        StropheAccompanimentSlot? basePercSlot,
        int pSlotIdx)
    {
        int barRows = ctx.Meter.BarRows;
        int beatRows = ctx.Meter.BeatRows;

        foreach (var pev in ctx.PercEvs)
        {
            if (!isFinalStrophe && pev.R0 >= ctx.StropheStride) continue;
            int pBar1 = barRows > 0 ? Math.Max(1, ((pev.R0 - ctx.FirstR0) / barRows) + 1) : 1;
            var effSlot = basePercSlot is not null ? ResolveSlotForBar(basePercSlot, pBar1) : null;
            if (effSlot is { Muted: true }) continue;
            double percAct = effSlot?.ActivityScale ?? 1.0;
            int percOrnLevel = Math.Clamp(effSlot?.OrnamentLevel ?? 0, 0, 3);
            bool percSparse = percAct < 0.55;

            if (percSparse && barRows > 0 && MusicMath.Mod(pev.R0 - ctx.FirstR0, barRows) >= Math.Max(2, beatRows / 2))
                continue;
            var npEv = pev.Clone();
            npEv.R0 = pev.R0 + rOff;
            npEv.R1 = pev.R1 + rOff;
            if (!isFinalStrophe && npEv.R1 >= rOff + ctx.StropheStride)
                npEv.R1 = Math.Max(npEv.R0 + 1, rOff + ctx.StropheStride - 1);
            npEv.Progs = new HashSet<int>(EffectiveProgs(pev));
            expanded.Add(ApplyPercSlotSettings(npEv, effSlot, pSlotIdx, ctx.NumSids));

            if (percOrnLevel >= 3 && pev.R0 > ctx.FirstR0 + 1 && barRows > 0 && MusicMath.Mod(pev.R0 - ctx.FirstR0, barRows) < Math.Max(2, beatRows / 2))
                expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(npEv.R0 - 1, npEv.R0, Math.Clamp(pev.Pitch + 2, 24, 108), 68, 47, 0.65, 6), effSlot, pSlotIdx, ctx.NumSids));
        }

        for (int bStart = ctx.FirstR0 + ctx.PickupRows; bStart < ctx.MaxMelR1; bStart += barRows)
        {
            if (!ctx.MelEvs.Any(e => e.R0 < bStart + barRows && e.R1 > bStart)) continue;
            int pBar1 = barRows > 0 ? Math.Max(1, ((bStart - ctx.FirstR0) / barRows) + 1) : 1;
            var effSlot = basePercSlot is not null ? ResolveSlotForBar(basePercSlot, pBar1) : null;
            if (effSlot is { Muted: true }) continue;
            double percAct = effSlot?.ActivityScale ?? 1.0;
            int percOrnLevel = Math.Clamp(effSlot?.OrnamentLevel ?? 0, 0, 3);
            bool percOrnament = percOrnLevel > 0;
            bool percCalm = percAct < 0.85;
            bool percLively = percAct > 1.15;

            if (percOrnLevel >= 2 && beatRows >= 2)
            {
                int eighth = Math.Max(1, beatRows / 2);
                for (int off = eighth; off < barRows; off += beatRows)
                {
                    if (bStart + off < ctx.MaxMelR1 - 1)
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + off, rOff + bStart + off + 1, 62, 70, GmPrograms.PercShaker, 0.66, 5), effSlot, pSlotIdx, ctx.NumSids));
                }
            }
            if ((percOrnament || ((isFinalStrophe || percLively) && !percCalm && ctx.IsDanceEligible)) && !ctx.PercEvs.Any(p => GmPrograms.Tambourine.Contains(p.Prog) || GmPrograms.Shaker.Contains(p.Prog)))
            {
                int tRow = rOff + bStart + (ctx.Meter.IsTriple ? 2 * beatRows : beatRows);
                if (tRow < rOff + ctx.MaxMelR1 - 2 && ctx.MelEvs.Any(e => e.R0 <= bStart && bStart < e.R1))
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(tRow, tRow + 1, 62, 80, GmPrograms.PercTambourine, 0.78, 5), effSlot, pSlotIdx, ctx.NumSids));
            }
        }
    }

    private static void SynthesizeStrophePercussionForSlot(
        StropheExpansionContext ctx,
        List<QuantizedEvent> expanded,
        int sIdx,
        int numStrophes,
        int rOff,
        bool isFinalStrophe,
        StropheAccompanimentSlot? basePercSlot,
        int pSlotIdx)
    {
        int barRows = ctx.Meter.BarRows;
        int beatRows = ctx.Meter.BeatRows;
        int qStep = (!ctx.Meter.IsTriple && !ctx.Meter.IsCompoundDuple && barRows >= 12 && barRows % 4 == 0)
            ? barRows / 4
            : Math.Max(2, beatRows / 2);

        for (int bStart = ctx.FirstR0 + ctx.PickupRows; bStart < ctx.MaxMelR1; bStart += barRows)
        {
            if (!ctx.MelEvs.Any(e => e.R0 < bStart + barRows && e.R1 > bStart)) continue;
            int barIdx = (bStart - (ctx.FirstR0 + ctx.PickupRows)) / Math.Max(1, barRows);
            int pBar1 = barIdx + 1;
            var effSlot = basePercSlot is not null ? ResolveSlotForBar(basePercSlot, pBar1) : null;
            if (effSlot is { Muted: true }) continue;

            bool percExplicitlyEnabled = effSlot is { Muted: false };
            double percAct = effSlot?.ActivityScale ?? 1.0;
            int percOrnLevel = Math.Clamp(effSlot?.OrnamentLevel ?? 0, 0, 3);
            bool percOrnament = percOrnLevel > 0;
            bool percSparse = percAct < 0.55;
            bool percCalm = percAct < 0.85;
            bool percLively = percAct > 1.15;
            bool percBusy = percAct >= 1.35;

            if (!((sIdx >= 1 || ctx.AccompanyStyle == "estampie" || percLively || percExplicitlyEnabled)
                && (ctx.IsDanceEligible || percLively || percExplicitlyEnabled)))
            {
                continue;
            }

            bool isEst = ctx.AccompanyStyle == "estampie" || percLively;
            bool isLastBar = bStart + barRows >= ctx.MaxMelR1 - 2;
            bool isOuvertCadBar = ctx.OuvertBars.Any(or0 => bStart <= or0 && or0 < bStart + barRows);

            if (percSparse)
            {
                if (barIdx % 2 == 0)
                {
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart, rOff + bStart + 2, ctx.TaborPitch, 78, 47, 0.72, 7), effSlot, pSlotIdx, ctx.NumSids));
                    if (percOrnLevel >= 3 && bStart > ctx.FirstR0 + ctx.PickupRows + 1)
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart - 1, rOff + bStart, ctx.TaborPitch + 2, 68, 47, 0.65, 6), effSlot, pSlotIdx, ctx.NumSids));
                }
                if (percOrnLevel >= 2 && beatRows >= 2)
                {
                    int eighth = Math.Max(1, beatRows / 2);
                    for (int off = eighth; off < barRows; off += beatRows)
                    {
                        if (bStart + off < ctx.MaxMelR1 - 1)
                            expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + off, rOff + bStart + off + 1, 62, 70, GmPrograms.PercShaker, 0.66, 5), effSlot, pSlotIdx, ctx.NumSids));
                    }
                }
                else if (percOrnament && !isLastBar && beatRows >= 4)
                {
                    int pickupR = rOff + bStart + barRows - (beatRows / 2);
                    if (pickupR < rOff + ctx.MaxMelR1 - 2)
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(pickupR, pickupR + 2, ctx.TaborPitch, 70, 47, 0.68, 6), effSlot, pSlotIdx, ctx.NumSids));
                }
                continue;
            }

            if (isEst || isFinalStrophe || numStrophes == 2 || percExplicitlyEnabled || barIdx % 2 == 0)
                expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart, rOff + bStart + 2, ctx.TaborPitch, isEst ? 84 : 82, 47, isEst ? 0.80 : 0.78, 7), effSlot, pSlotIdx, ctx.NumSids));

            if (percOrnLevel >= 3 && bStart > ctx.FirstR0 + ctx.PickupRows + 1)
                expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart - 1, rOff + bStart, ctx.TaborPitch + 2, 68, 47, 0.65, 6), effSlot, pSlotIdx, ctx.NumSids));

            if (((percBusy && !percCalm) || percOrnLevel >= 2) && beatRows >= 2)
            {
                int eighth = Math.Max(1, beatRows / 2);
                for (int off = eighth; off < barRows; off += beatRows)
                {
                    if (bStart + off < ctx.MaxMelR1 - 1)
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + off, rOff + bStart + off + 1, 62, 70, GmPrograms.PercShaker, 0.66, 5), effSlot, pSlotIdx, ctx.NumSids));
                }
            }

            if (isLastBar && !isOuvertCadBar)
                continue;

            if (ctx.Meter.IsCompoundDuple)
            {
                int sub = Math.Max(1, beatRows / 3);
                int[] cdBeats = ctx.Meter.NumBeats == 4 ? [1, 2, 3] : [1];
                foreach (int cdB in cdBeats)
                {
                    int bOff = cdB * beatRows;
                    if ((isEst || isFinalStrophe || barIdx % 2 == 0) && bStart + bOff < ctx.MaxMelR1 - 2)
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + bOff, rOff + bStart + bOff + 2, ctx.TaborPitch, 72, 47, 0.70, 6), effSlot, pSlotIdx, ctx.NumSids));
                }
                if ((percOrnament || (!percCalm && (isFinalStrophe || (isEst && (sIdx >= 1 || percLively))))) && bStart + beatRows + 2 * sub < ctx.MaxMelR1 - 2)
                {
                    int pId = barIdx % 2 == 0 ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + beatRows + 2 * sub, rOff + bStart + beatRows + 2 * sub + 1, 62, 76, pId, 0.73, 5), effSlot, pSlotIdx, ctx.NumSids));
                }
            }
            else if (ctx.Meter.IsTriple)
            {
                if ((isEst || isFinalStrophe || barIdx % 2 == 1) && bStart + 2 * beatRows < ctx.MaxMelR1 - 2)
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + 2 * beatRows, rOff + bStart + 2 * beatRows + 2, ctx.TaborPitch, 72, 47, 0.70, 6), effSlot, pSlotIdx, ctx.NumSids));
                if ((percOrnament || (!percCalm && (isFinalStrophe || (isEst && (sIdx >= 1 || percLively))))) && (isEst || percOrnament || barIdx % 2 == 1) && bStart + beatRows < ctx.MaxMelR1 - 2)
                {
                    int pId = barIdx % 2 == 0 ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + beatRows, rOff + bStart + beatRows + 1, 62, 74, pId, 0.72, 5), effSlot, pSlotIdx, ctx.NumSids));
                }
            }
            else if (isEst)
            {
                if (bStart + 2 * qStep < ctx.MaxMelR1 - 2)
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + 2 * qStep, rOff + bStart + 2 * qStep + 2, ctx.TaborPitch, 74, 47, 0.72, 6), effSlot, pSlotIdx, ctx.NumSids));
                if (percOrnament || (!percCalm && (sIdx >= 1 || percLively)))
                {
                    int pB2 = (barIdx % 2 == 0 || !isFinalStrophe) ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                    if (bStart + qStep < ctx.MaxMelR1 - 1)
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + qStep, rOff + bStart + qStep + 1, 62, 76, pB2, 0.73, 5), effSlot, pSlotIdx, ctx.NumSids));
                    if ((isFinalStrophe || barIdx % 2 == 1 || percAct >= 1.35 || percOrnament) && bStart + 3 * qStep < ctx.MaxMelR1 - 1)
                    {
                        int pB4 = isFinalStrophe ? GmPrograms.PercShaker : GmPrograms.PercTambourine;
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + 3 * qStep, rOff + bStart + 3 * qStep + 1, 62, 74, pB4, 0.71, 5), effSlot, pSlotIdx, ctx.NumSids));
                    }
                }
                if ((barIdx % 2 == 1 || percAct >= 1.35 || percOrnament) && qStep >= 4 && bStart + barRows - (qStep / 2) < ctx.MaxMelR1 - 1)
                {
                    int pickupR = rOff + bStart + barRows - (qStep / 2);
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(pickupR, pickupR + 1, ctx.TaborPitch, 70, 47, 0.68, 6), effSlot, pSlotIdx, ctx.NumSids));
                }
            }
            else
            {
                if ((barIdx % 2 == 1 || percOrnament) && beatRows >= 4)
                {
                    int pickupR = rOff + bStart + barRows - (beatRows / 2);
                    if (pickupR < rOff + ctx.MaxMelR1 - 2)
                        expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(pickupR, pickupR + 2, ctx.TaborPitch, 70, 47, 0.68, 6), effSlot, pSlotIdx, ctx.NumSids));
                }
                if ((percOrnament || (!percCalm && isFinalStrophe)) && (percOrnament || barIdx % 4 == 2) && bStart + beatRows < ctx.MaxMelR1 - 1)
                {
                    int pId = barIdx % 8 == 2 ? GmPrograms.PercTambourine : GmPrograms.PercShaker;
                    expanded.Add(ApplyPercSlotSettings(MakeStrophePercEv(rOff + bStart + beatRows, rOff + bStart + beatRows + 1, 62, 72, pId, 0.70, 5), effSlot, pSlotIdx, ctx.NumSids));
                }
            }
        }
    }

    private static void EmitAccompanimentWithActivity(
        List<QuantizedEvent> expanded,
        QuantizedEvent ne,
        QuantizedEvent origEv,
        StropheAccompanimentSlot slot,
        int firstR0,
        int barRows,
        int beatRows,
        int rOff,
        int stropheStride,
        bool isFinalStrophe,
        HashSet<int> scaleSet,
        List<QuantizedEvent> melEvs)
    {
        double act = Math.Clamp(slot.ActivityScale, 0.25, 1.50);
        int relRow = Math.Max(0, origEv.R0 - firstR0);
        int barPos = barRows > 0 ? relRow % barRows : 0;
        int durR = ne.R1 - ne.R0;
        int maxEnd = isFinalStrophe ? ne.R1 : Math.Max(ne.R0 + 1, rOff + stropheStride - 1);

        // Low activity: thin off-beat accompaniment notes and sustain downbeat anchors gently
        // (then fall through to Ornamentation so ornaments work at all 5 activity levels!).
        if (act < 0.85 && barRows >= 4)
        {
            int tol = Math.Max(1, beatRows / 2);
            if (act < 0.55)
            {
                if (barPos >= tol)
                    return;
                ne.R1 = Math.Min(maxEnd, Math.Max(ne.R1, ne.R0 + barRows));
                durR = ne.R1 - ne.R0;
            }
            else
            {
                int halfBar = Math.Max(beatRows, barRows / 2);
                bool onDownbeat = barPos < tol;
                bool onHalfBar = Math.Abs(barPos - halfBar) < tol;
                if (!onDownbeat && !onHalfBar)
                    return;
            }
        }

        // High activity: animate accompaniment notes musically across all roles (Bewegt = beats, Lebendig = eighths).
        string role = (slot.RoleId ?? string.Empty).ToLowerInvariant();
        int ornLevel = Math.Clamp(slot.OrnamentLevel, 0, 3);
        List<QuantizedEvent>? generated = null;

        if (act > 1.15 && durR >= 4)
        {
            bool isBusy = act >= 1.35;
            int step = isBusy ? Math.Max(2, beatRows / 2) : Math.Max(2, beatRows);
            if (durR >= step * 2)
            {
                if (role == "bordun")
                {
                    generated = [];
                    int fifth = ne.Pitch + 7;
                    bool fifthOk = fifth <= 84 && scaleSet.Contains(MusicMath.Mod(fifth, 12));
                    int oct = ne.Pitch + 12 <= 84 ? ne.Pitch + 12 : (fifthOk ? fifth : ne.Pitch);
                    int idx = 0;
                    for (int r = ne.R0; r < ne.R1; r += step, idx++)
                    {
                        var seg = ne.Clone();
                        seg.R0 = r;
                        seg.R1 = Math.Min(ne.R1, r + step);
                        seg.Progs = new HashSet<int>(ne.Progs);
                        seg.Pitch = (isBusy ? (idx % 4) : (idx % 2)) switch
                        {
                            1 => fifthOk ? fifth : ne.Pitch,
                            2 => oct,
                            3 => fifthOk ? fifth : ne.Pitch,
                            _ => ne.Pitch
                        };
                        seg.Dyn = idx == 0 ? ne.Dyn : Math.Max(0.35, ne.Dyn * (idx % 2 == 0 ? 0.94 : 0.86));
                        generated.Add(seg);
                    }
                }
                else if (role == "arpeggio")
                {
                    generated = [];
                    int third = ScaleStep(ne.Pitch, 2, scaleSet) ?? ne.Pitch;
                    int fifth = ScaleStep(ne.Pitch, 4, scaleSet) ?? (ne.Pitch + 7);
                    int oct = Math.Min(96, ne.Pitch + 12);
                    int[] pat = isBusy
                        ? [ne.Pitch, third, fifth, oct, fifth, third]
                        : [ne.Pitch, third, fifth, oct];
                    int idx = 0;
                    for (int r = ne.R0; r < ne.R1; r += step, idx++)
                    {
                        var seg = ne.Clone();
                        seg.R0 = r;
                        seg.R1 = Math.Min(ne.R1, r + step);
                        seg.Progs = new HashSet<int>(ne.Progs);
                        seg.Pitch = Math.Clamp(pat[idx % pat.Length], 24, 96);
                        seg.Dyn = idx == 0 ? ne.Dyn : Math.Max(0.38, ne.Dyn * 0.90);
                        generated.Add(seg);
                    }
                }
                else if (role == "bass")
                {
                    generated = [];
                    int fifth = ne.Pitch + 7;
                    if (!scaleSet.Contains(MusicMath.Mod(fifth, 12)) || fifth > 68)
                        fifth = ne.Pitch + 12 <= 68 ? ne.Pitch + 12 : ne.Pitch;
                    int oct = ne.Pitch + 12 <= 68 ? ne.Pitch + 12 : fifth;
                    int pass = ScaleStep(ne.Pitch, 1, scaleSet) ?? fifth;
                    if (pass > 68) pass = fifth;
                    int idx = 0;
                    for (int r = ne.R0; r < ne.R1; r += step, idx++)
                    {
                        var seg = ne.Clone();
                        seg.R0 = r;
                        seg.R1 = Math.Min(ne.R1, r + step);
                        seg.Progs = new HashSet<int>(ne.Progs);
                        seg.Pitch = (isBusy ? (idx % 4) : (idx % 2)) switch
                        {
                            1 => fifth,
                            2 => oct,
                            3 => pass,
                            _ => ne.Pitch
                        };
                        seg.Dyn = idx == 0 ? ne.Dyn : Math.Max(0.40, ne.Dyn * (idx % 2 == 0 ? 0.94 : 0.86));
                        generated.Add(seg);
                    }
                }
                else if (role is "discantus" or "organum")
                {
                    generated = [];
                    int up1 = ScaleStep(ne.Pitch, 1, scaleSet) ?? ne.Pitch;
                    int up2 = ScaleStep(ne.Pitch, 2, scaleSet) ?? up1;
                    int dn1 = ScaleStep(ne.Pitch, -1, scaleSet) ?? ne.Pitch;
                    int[] pat = isBusy
                        ? [ne.Pitch, up1, up2, up1, ne.Pitch, dn1]
                        : [ne.Pitch, up1, ne.Pitch, dn1];
                    int idx = 0;
                    for (int r = ne.R0; r < ne.R1; r += step, idx++)
                    {
                        var seg = ne.Clone();
                        seg.R0 = r;
                        seg.R1 = Math.Min(ne.R1, r + step);
                        seg.Progs = new HashSet<int>(ne.Progs);
                        int cand = pat[idx % pat.Length];
                        int oR0 = r - rOff;
                        int oR1 = seg.R1 - rOff;
                        bool diss = cand != ne.Pitch && melEvs.Any(o =>
                            !ReferenceEquals(o, origEv) && o.R0 < oR1 && o.R1 > oR0 &&
                            MusicMath.Mod(Math.Abs(cand - o.Pitch), 12) is 1 or 6 or 11);
                        seg.Pitch = Math.Clamp(diss ? ne.Pitch : cand, 24, 108);
                        seg.Dyn = idx == 0 ? ne.Dyn : Math.Max(0.42, ne.Dyn * 0.90);
                        generated.Add(seg);
                    }
                }
            }
        }

        if (generated is not null)
        {
            if (ornLevel <= 0)
            {
                expanded.AddRange(generated);
                return;
            }
            for (int i = 0; i < generated.Count; i++)
            {
                var seg = generated[i];
                int? nxtSegP = i + 1 < generated.Count ? generated[i + 1].Pitch : null;
                bool applyToSeg = ornLevel >= 3 || (ornLevel == 2 && i % 2 == 0) || (ornLevel == 1 && i == generated.Count - 1);
                if (!applyToSeg || !EmitOrnamentedNote(expanded, seg, origEv, ornLevel, nxtSegP, rOff, scaleSet, melEvs))
                    expanded.Add(seg);
            }
            return;
        }

        if (ornLevel > 0 && durR >= 2)
        {
            if (EmitOrnamentedNote(expanded, ne, origEv, ornLevel, nextPitch: null, rOff, scaleSet, melEvs))
                return;
        }

        expanded.Add(ne);
    }

    private static int? ScaleStep(int pitch, int steps, HashSet<int> scaleSet)
    {
        if (steps == 0) return pitch;
        int dir = steps > 0 ? 1 : -1;
        int rem = Math.Abs(steps);
        int cur = pitch;
        for (int i = 0; i < 24 && rem > 0; i++)
        {
            cur += dir;
            if (cur is < 24 or > 108) return null;
            if (scaleSet.Contains(MusicMath.Mod(cur, 12)))
                rem--;
        }
        return rem == 0 ? cur : null;
    }

    /// <summary>
    /// Emits multi-level scale-faithful ornaments:
    /// Level 1 (Subtle): single passing/neighbor note at the end.
    /// Level 2 (Medium): 3-note mordent / turn (main -> neighbor -> main, or 2-note run).
    /// Level 3 (Rich): 4-5 note trill/gruppetto or stepwise run toward the next note.
    /// </summary>
    private static bool EmitOrnamentedNote(
        List<QuantizedEvent> expanded,
        QuantizedEvent ne,
        QuantizedEvent origEv,
        int ornLevel,
        int? nextPitch,
        int rOff,
        HashSet<int> scaleSet,
        List<QuantizedEvent> melEvs)
    {
        int durR = ne.R1 - ne.R0;
        if (durR < 2 || ornLevel <= 0)
            return false;

        int? up1 = ScaleStep(ne.Pitch, 1, scaleSet);
        int? dn1 = ScaleStep(ne.Pitch, -1, scaleSet);
        int? up2 = ScaleStep(ne.Pitch, 2, scaleSet);
        int? dn2 = ScaleStep(ne.Pitch, -2, scaleSet);

        bool IsDissonant(int cand, int r0, int r1)
        {
            int o0 = r0 - rOff;
            int o1 = r1 - rOff;
            return melEvs.Any(o =>
                !ReferenceEquals(o, origEv) && o.R0 < o1 && o.R1 > o0 &&
                MusicMath.Mod(Math.Abs(cand - o.Pitch), 12) is 1 or 6 or 11);
        }

        void AddSeg(int r0, int r1, int pitch, double dynFactor)
        {
            if (r1 <= r0) return;
            var seg = ne.Clone();
            seg.R0 = r0;
            seg.R1 = r1;
            seg.Pitch = Math.Clamp(pitch, 24, 108);
            seg.Progs = new HashSet<int>(ne.Progs);
            seg.Dyn = Math.Max(0.45, ne.Dyn * dynFactor);
            expanded.Add(seg);
        }

        // Level 3 (Rich): 4-5 note gruppetto / trill or stepwise run on longer notes
        if (ornLevel >= 3 && durR >= 6)
        {
            int n1 = (up1 is int u && !IsDissonant(u, ne.R0 + 1, ne.R0 + 2)) ? u
                   : (dn1 is int d && !IsDissonant(d, ne.R0 + 1, ne.R0 + 2)) ? d : ne.Pitch;
            int n2 = (dn1 is int d2 && !IsDissonant(d2, ne.R0 + 3, ne.R0 + 4)) ? d2
                   : (up2 is int u2 && !IsDissonant(u2, ne.R0 + 3, ne.R0 + 4)) ? u2 : n1;
            if (n1 != ne.Pitch)
            {
                int tailStart = ne.R0 + 4;
                AddSeg(ne.R0, ne.R0 + 1, ne.Pitch, 1.0);
                AddSeg(ne.R0 + 1, ne.R0 + 2, n1, 0.90);
                AddSeg(ne.R0 + 2, ne.R0 + 3, ne.Pitch, 0.96);
                AddSeg(ne.R0 + 3, ne.R0 + 4, n2, 0.88);

                // Optional closing passing note toward nextPitch if enough room remains
                if (durR >= 8 && nextPitch is int np && np != ne.Pitch)
                {
                    int dir = np > ne.Pitch ? 1 : -1;
                    int? leadIn = ScaleStep(ne.Pitch, dir, scaleSet);
                    if (leadIn is int li && li != np && !IsDissonant(li, ne.R1 - 1, ne.R1))
                    {
                        AddSeg(tailStart, ne.R1 - 1, ne.Pitch, 0.94);
                        AddSeg(ne.R1 - 1, ne.R1, li, 0.90);
                        return true;
                    }
                }
                AddSeg(tailStart, ne.R1, ne.Pitch, 0.95);
                return true;
            }
        }

        // Level 2 (Medium) or Level 3 on shorter notes (4-5 rows): 3-note mordent / turn
        if (ornLevel >= 2 && durR >= 4)
        {
            int? neigh = null;
            foreach (int? cand in new[] { up1, dn1, up2, dn2 })
            {
                if (cand is int c && c != ne.Pitch && !IsDissonant(c, ne.R0 + 1, ne.R0 + 2))
                {
                    neigh = c;
                    break;
                }
            }
            if (neigh is int nb)
            {
                AddSeg(ne.R0, ne.R0 + 1, ne.Pitch, 1.0);
                AddSeg(ne.R0 + 1, ne.R0 + 2, nb, 0.90);
                AddSeg(ne.R0 + 2, ne.R1, ne.Pitch, 0.96);
                return true;
            }
        }

        // Level 1 (Subtle) or short 2-3 row segment: single passing / neighbor note at the end
        int ornLen = durR <= 3 ? 1 : Math.Max(1, Math.Min(2, durR / 3));
        int split = ne.R1 - ornLen;
        if (split >= ne.R0 + 1)
        {
            int?[] candidates = nextPitch is int np && np != ne.Pitch
                ? (np > ne.Pitch ? [up1, up2, dn1, dn2] : [dn1, dn2, up1, up2])
                : [up1, dn1, up2, dn2];
            foreach (int? cand in candidates)
            {
                if (cand is int pp && pp != ne.Pitch && pp != nextPitch && !IsDissonant(pp, split, ne.R1))
                {
                    AddSeg(ne.R0, split, ne.Pitch, 1.0);
                    AddSeg(split, ne.R1, pp, 0.92);
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Maps StereoPan (0=Auto, 1=L/SID1, 2=C/SID3, 3=R/SID2) to a physical SID channel index.</summary>
    private static int? ResolvePanChannel(int stereoPan, int localVoice, int numSids)
    {
        if (stereoPan <= 0 || numSids < 2) return null;
        int lv = Math.Clamp(localVoice, 0, 2);
        return stereoPan switch
        {
            1 => lv,                                // SID 1 ($D400) = Left
            3 => 3 + lv,                            // SID 2 ($D420) = Right
            2 => numSids >= 3 ? 6 + lv : null,      // SID 3 ($D440) = Center (3x SID)
            _ => null
        };
    }

    private static bool SlotCanBeActive(StropheAccompanimentSlot slot) =>
        !slot.Muted || (slot.BarOverrides is { Count: > 0 } && slot.BarOverrides.Any(o => o.Muted == false));

    private static StropheAccompanimentSlot ResolveSlotForBar(StropheAccompanimentSlot slot, int bar1Based)
    {
        var ov = BarOverride.ResolveForBar(slot.BarOverrides, bar1Based);
        if (ov is null)
            return slot;
        return new StropheAccompanimentSlot
        {
            RoleId = slot.RoleId,
            SourceTrackIndex = slot.SourceTrackIndex,
            ProgramOverride = slot.ProgramOverride,
            SidInstrumentId = ov.SidInstrumentId ?? slot.SidInstrumentId,
            OctaveShift = ov.OctaveShift ?? slot.OctaveShift,
            DynamicsScale = ov.DynamicsScale ?? slot.DynamicsScale,
            ActivityScale = ov.ActivityScale ?? slot.ActivityScale,
            OrnamentLevel = ov.OrnamentLevel ?? slot.OrnamentLevel,
            StereoPan = ov.StereoPan ?? slot.StereoPan,
            Muted = ov.Muted ?? slot.Muted
        };
    }

    private static void SynthesizeUnfedSlot(
        List<QuantizedEvent> expanded,
        StropheAccompanimentSlot slot,
        string role,
        int roleLayerIdx,
        int firstR0,
        int pickupRows,
        int maxMelR1,
        int barRows,
        int beatRows,
        int rOff,
        int stropheStride,
        bool isFinalStrophe,
        int finalisPc,
        HashSet<int> scaleSet,
        List<QuantizedEvent> melEvs,
        List<QuantizedEvent> leadSorted,
        int numSids)
    {
        int prog = slot.ProgramOverride ?? role switch
        {
            "bordun" => 46,
            "arpeggio" => 24,
            "bass" => 42,
            "discantus" => 73,
            "organum" => 19,
            _ => 46
        };
        int trkId = role switch
        {
            "arpeggio" => 93,
            "discantus" => 94,
            "bordun" => 95,
            "organum" => 98,
            "bass" => 99,
            _ => 95
        };
        int localV = role == "bass" ? 2 : 1;
        int? panCh = ResolvePanChannel(slot.StereoPan, localV, numSids);
        int prefCh;
        int? lockCh;
        if (panCh is int pCh)
        {
            prefCh = pCh;
            lockCh = pCh;
        }
        else if (roleLayerIdx > 0 && numSids >= 2)
        {
            int layerCh = (roleLayerIdx % numSids) * 3 + localV;
            prefCh = layerCh;
            lockCh = layerCh;
        }
        else
        {
            prefCh = localV;
            lockCh = null;
        }
        int basePitch = role switch
        {
            "bass" => 36 + finalisPc,
            "bordun" or "arpeggio" => 48 + finalisPc,
            _ => 60 + finalisPc
        };
        int stepBars = Math.Max(4, barRows);
        int maxEnd = isFinalStrophe ? rOff + maxMelR1 : rOff + stropheStride - 1;

        for (int bStart = firstR0 + pickupRows, bIdx = 0; bStart < maxMelR1; bStart += stepBars, bIdx++)
        {
            int bEnd = Math.Min(maxMelR1, bStart + stepBars);
            if (!melEvs.Any(e => e.R0 < bEnd && e.R1 > bStart))
                continue;
            var effSlot = ResolveSlotForBar(slot, bIdx + 1);
            if (effSlot.Muted)
                continue;
            int r0 = rOff + bStart;
            int r1 = Math.Min(maxEnd, rOff + bEnd);
            if (r1 <= r0) continue;

            int? effPanCh = ResolvePanChannel(effSlot.StereoPan, localV, numSids);
            int effPrefCh = effPanCh ?? prefCh;
            int? effLockCh = effPanCh ?? lockCh;

            int pitch = basePitch;
            if (role is "discantus" or "organum")
            {
                var refLead = leadSorted.FirstOrDefault(e => e.R0 < bEnd && e.R1 > bStart);
                if (refLead is not null)
                {
                    int target = role == "discantus" ? refLead.Pitch - 5 : refLead.Pitch - 7;
                    foreach (int d in new[] { 0, 1, -1, 2, -2, 3, -3 })
                    {
                        int c = target + d;
                        if (scaleSet.Contains(MusicMath.Mod(c, 12)))
                        {
                            pitch = c;
                            break;
                        }
                    }
                }
            }
            pitch = Math.Clamp(pitch + effSlot.OctaveShift * 12, 24, 108);

            var synthEv = new QuantizedEvent
            {
                R0 = r0,
                R1 = r1,
                Pitch = pitch,
                Vel = 82,
                Dyn = MusicMath.Clamp(0.76 * effSlot.DynamicsScale, 0.20, 1.0),
                Prog = prog,
                Progs = [prog],
                ForcedInst = effSlot.SidInstrumentId,
                Trk = trkId,
                Prio = role == "bass" ? 6 : 5,
                PrefCh = effPrefCh,
                LockCh = effLockCh,
                IsAccompaniment = true
            };
            var origRef = synthEv.Clone();
            origRef.R0 = bStart;
            origRef.R1 = bEnd;

            EmitAccompanimentWithActivity(
                expanded, synthEv, origRef, effSlot,
                firstR0, barRows, beatRows, rOff, stropheStride, isFinalStrophe,
                scaleSet, melEvs);
        }
    }

    private static List<StropheAccompanimentSlot> FindMatchingAccompanimentSlots(
        StrophePlanEntry planEntry,
        QuantizedEvent ev,
        bool isBass)
    {
        // Explicit SourceTrackIndex slots always take priority and support multi-slot layering.
        var byTrack = planEntry.AccompanimentSlots.Where(s => s.SourceTrackIndex == ev.Trk).ToList();
        if (byTrack.Count > 0)
            return byTrack;

        // Only consider auto-source slots (SourceTrackIndex == null) from here on.
        var autoSlots = planEntry.AccompanimentSlots.Where(s => s.SourceTrackIndex is null).ToList();
        if (autoSlots.Count == 0)
            return [];

        if (GmPrograms.AllPercProgs.Contains(ev.Prog))
        {
            return autoSlots.Where(s =>
                string.Equals(s.RoleId, "percussion", StringComparison.OrdinalIgnoreCase)).ToList();
        }

        string role = ev.Trk switch
        {
            93 => "arpeggio",
            94 or 98 => "discantus",
            95 or 96 => "bordun",
            99 => "bass",
            _ => isBass ? "bass" : "organum"
        };
        var exact = autoSlots.Where(s =>
            string.Equals(s.RoleId, role, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count > 0)
            return exact;

        if (role == "arpeggio")
        {
            var fb = autoSlots.Where(s => string.Equals(s.RoleId, "bordun", StringComparison.OrdinalIgnoreCase)).ToList();
            if (fb.Count > 0) return fb;
            return autoSlots.Where(s => string.Equals(s.RoleId, "discantus", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (role == "organum")
        {
            var fb = autoSlots.Where(s => string.Equals(s.RoleId, "discantus", StringComparison.OrdinalIgnoreCase)).ToList();
            if (fb.Count > 0) return fb;
            return autoSlots.Where(s => string.Equals(s.RoleId, "bordun", StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return [];
    }

    public static List<StrophePlanEntry> BuildDefaultStrophePlan(
        IReadOnlyList<QuantizedEvent> quantizedEvents,
        int totalRows,
        int? forcedStrophes = null)
    {
        int count = forcedStrophes is >= 1
            ? Math.Clamp(forcedStrophes.Value, 1, 8)
            : (totalRows <= 330 ? 3 : 2);

        var origMel = quantizedEvents
            .Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog) && e.Trk < 90)
            .ToList();
        var byOrigTrk = origMel.GroupBy(e => e.Trk).ToDictionary(g => g.Key, g => g.ToList());
        int? leadTrk = null;
        if (byOrigTrk.Count > 0)
        {
            int maxLen = byOrigTrk.Values.Max(v => v.Count);
            leadTrk = byOrigTrk.Keys.MaxBy(t =>
                (byOrigTrk[t].Any(x => x.PrefCh == 0) ? 100.0 : 0.0)
                + byOrigTrk[t].Average(x => x.Pitch)
                + (byOrigTrk[t].Count >= 0.4 * maxLen ? 12.0 : -24.0));
        }

        int defaultLeadProg = (leadTrk is { } lt && byOrigTrk.TryGetValue(lt, out var ltEvs) && ltEvs.Count > 0)
            ? ltEvs[0].Prog
            : origMel.Select(e => (int?)e.Prog).FirstOrDefault() ?? 73;

        var extraOrigTracks = byOrigTrk.Keys
            .Where(t => t != leadTrk)
            .OrderBy(t => t)
            .ToList();

        var plan = new List<StrophePlanEntry>(count);
        for (int sIdx = 0; sIdx < count; sIdx++)
        {
            bool isFinal = sIdx == count - 1;
            var slots = new List<StropheAccompanimentSlot>();

            // Dedicated explicit slots for additional original MIDI tracks so they stay
            // clearly separated from synthetic accompaniment roles (e.g., Track 1 Recorder).
            foreach (int oTrk in extraOrigTracks)
            {
                var oEvs = byOrigTrk[oTrk];
                bool isOrigBass = oEvs.Any(e => e.PrefCh == 2) || oEvs.Average(e => e.Pitch) < 57.0;
                slots.Add(new StropheAccompanimentSlot
                {
                    RoleId = isOrigBass ? "bass" : "discantus",
                    SourceTrackIndex = oTrk,
                    ProgramOverride = oEvs[0].Prog,
                    DynamicsScale = 1.0,
                    ActivityScale = 1.0,
                    Muted = false
                });
            }

            slots.AddRange(
            [
                new()
                {
                    RoleId = "bordun",
                    ProgramOverride = sIdx == 0 ? 46 : 24,
                    DynamicsScale = sIdx == 0 ? 0.85 : 1.0,
                    Muted = count == 3 && sIdx == 0
                },
                new()
                {
                    RoleId = "discantus",
                    ProgramOverride = isFinal ? 74 : 73,
                    DynamicsScale = isFinal ? 1.05 : 0.92,
                    Muted = sIdx == 0
                },
                new()
                {
                    RoleId = "bass",
                    ProgramOverride = 42,
                    DynamicsScale = 0.95,
                    Muted = false
                },
                new()
                {
                    RoleId = "percussion",
                    ProgramOverride = 47,
                    DynamicsScale = isFinal ? 1.0 : 0.85,
                    Muted = sIdx == 0
                }
            ]);

            plan.Add(new StrophePlanEntry
            {
                StropheIndex = sIdx + 1,
                LeadProgramOverride = defaultLeadProg,
                LeadOctaveShift = 0,
                LeadDynamicsScale = sIdx == 0 ? 0.94 : (isFinal ? 1.05 : 1.0),
                EnableOrnament = isFinal,
                AccompanimentSlots = slots
            });
        }
        return plan;
    }
}
