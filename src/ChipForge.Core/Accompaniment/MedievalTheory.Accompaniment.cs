namespace ChipForge.Core.Accompaniment;

public static partial class MedievalTheory
{
    private sealed class AccompanimentGenContext
    {
        public required string EffStyle { get; init; }
        public required int BarRows { get; init; }
        public required int BeatRows { get; init; }
        public required int NumBeats { get; init; }
        public required bool IsTriple { get; init; }
        public required bool IsCompoundDuple { get; init; }
        public required int Finalis { get; init; }
        public required int[] ScalePcs { get; init; }
        public required HashSet<int> ScaleSet { get; init; }
        public required FictaProfile Ficta { get; init; }
        public required int ContraProg { get; init; }
        public required int BassProg { get; init; }
        public required int AltContraProg { get; init; }
        public required int FirstBarR0 { get; init; }
        public required int MinMelP { get; init; }
        public required int BassHi { get; init; }
        public required int DronePitch { get; init; }
        public required int SubtoniumPc { get; init; }
        public required bool OtherIsTenorGlobal { get; init; }
        public required List<QuantizedEvent> LeadEvs { get; init; }
        public required List<QuantizedEvent> NewEvents { get; init; }
        public required List<BarInfo> BarInfo { get; init; }

        public int? PrevBassP { get; set; }
        public int? PrevContraP { get; set; }
        public int? PrevMelP { get; set; }
        public int? PrevBeatBp { get; set; }
        public int? PrevCaLoP { get; set; }
        public int? PrevCaSynthP { get; set; }
        public bool PrevCantusHadB6 { get; set; }
        public int? PendingResolveP { get; set; }

        public void ResetVoiceLeadingState()
        {
            PendingResolveP = null;
            PrevContraP = null;
            PrevMelP = null;
            PrevBassP = null;
            PrevBeatBp = null;
            PrevCaLoP = null;
            PrevCaSynthP = null;
            PrevCantusHadB6 = false;
        }

        public int StepScalePitch(int pFrom, int direction = 1)
        {
            for (int delta = 1; delta <= 4; delta++)
            {
                int cand = pFrom + direction * delta;
                if (ScaleSet.Contains(MusicMath.Mod(cand, 12)))
                    return cand;
            }
            return pFrom + 2 * direction;
        }

        public int PlaceInRange(int pc, int lo, int hi, int? refP = null)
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
            return refP is null ? cands[0] : cands.MinBy(x => Math.Abs(x - refP.Value));
        }

        public int TenorPenultPc(int tCadPc)
        {
            if (ScaleSet.Contains(MusicMath.Mod(tCadPc + 1, 12)) && !ScaleSet.Contains(MusicMath.Mod(tCadPc + 2, 12)))
                return MusicMath.Mod(tCadPc + 1, 12);
            int cand2 = MusicMath.Mod(tCadPc + 2, 12);
            if (ScaleSet.Contains(cand2))
                return cand2;
            int candB2 = MusicMath.Mod(tCadPc + 1, 12);
            if (ScaleSet.Contains(candB2))
                return candB2;
            return MusicMath.Mod(tCadPc + 7, 12);
        }
    }

    private static QuantizedEvent MakeSynthEv(int r0, int r1, int pitch, int vel, int prog, double dyn, int prio, int trk, int prefCh, bool lockCh = true) => new()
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
        IsSynthAccompany = true,
    };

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

        var (maxPoly, avgPoly, monoRatio) = ComputePolyphonyStats(melEvs, totalRows);
        var meter = ExtractMeterAndKey(midiMeta, midiPath, melEvs, division, grid);

        var byTrk = GroupEventsByTrack(melEvs);
        int maxTrkLen = byTrk.Values.Max(v => v.Count);
        int leadTrk = byTrk.Keys.MaxBy(t =>
            byTrk[t].Average(e => e.Pitch) + (byTrk[t].Count >= 0.4 * maxTrkLen ? 12.0 : -24.0));
        var leadEvsInit = byTrk[leadTrk].OrderBy(x => x.R0).ToList();

        var modeInfo = DetectMedievalMode(melEvs, leadEvsInit, meter.KsSf, meter.KsMi, meter.BeatRows);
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

        string effStyle = ResolveAccompanimentStyle(
            style, isDrone, isSacredName, isOrgan, isDanceName, isBowed, meter.IsCompoundDuple, pieceBpm, monoRatio);

        int numOrigTrks = melEvs.Select(e => e.Trk).Distinct().Count();
        if (!force && ShouldSkipForAlreadyPolyphonic(numOrigTrks, maxPoly, avgPoly, monoRatio))
            return ([.. melEvs.Select(e => e.Clone()), .. percEvs], effStyle);

        var (contraProg, bassProg, altContraProg) = ResolveAccompanimentPrograms(
            effStyle, allProgs, isSacredName, isBrass, isShawm, isKrummOrig, isBowed, isDrone);

        var (newEvents, leadEvs) = SplitLeadAndOtherMelodic(melEvs, byTrk, leadTrk, bassProg);

        int firstR0 = melEvs.Min(e => e.R0);
        int lastR1 = melEvs.Max(e => e.R1);
        int pickupRows = DetectPickupRows(melEvs, midiMeta, division, grid, meter.BarRows, meter.TsNum, meter.TsDen, firstR0);
        int firstBarR0 = firstR0 + pickupRows;

        var barInfo = BuildAccompanimentBarInfos(
            firstR0, firstBarR0, lastR1, meter.BarRows, meter.BeatRows, modeInfo.Finalis, leadTrk, leadEvs, newEvents);

        var ctx = BuildAccompanimentContext(
            effStyle, meter, modeInfo, contraProg, bassProg, altContraProg,
            firstBarR0, leadEvs, newEvents, barInfo);

        GenerateAccompanimentBars(ctx);

        if (effStyle is "bordun" or "organum")
            newEvents = MergeAdjacentTenorDroneEvents(newEvents, barInfo, effStyle, meter.BarRows);

        int clampedSids = MusicMath.Clamp(numSids, 1, 3);
        if (clampedSids >= 2)
        {
            var msEvents = SynthesizeMultisidConsortVoices(
                newEvents,
                leadEvs,
                barInfo,
                ctx.ScaleSet,
                ctx.Finalis,
                effStyle,
                meter.BarRows,
                meter.BeatRows,
                meter.NumBeats,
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

    private static (int MaxPoly, double AvgPoly, double MonoRatio) ComputePolyphonyStats(
        List<QuantizedEvent> melEvs,
        int totalRows)
    {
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
        return (maxPoly, avgPoly, monoRatio);
    }

    private static Dictionary<int, List<QuantizedEvent>> GroupEventsByTrack(List<QuantizedEvent> melEvs)
    {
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
        return byTrk;
    }

    private static string ResolveAccompanimentStyle(
        string style,
        bool isDrone,
        bool isSacredName,
        bool isOrgan,
        bool isDanceName,
        bool isBowed,
        bool isCompoundDuple,
        double pieceBpm,
        double monoRatio)
    {
        string effStyle = string.IsNullOrWhiteSpace(style) ? "auto" : style.ToLowerInvariant();
        if (effStyle != "auto")
            return effStyle;
        if (isDrone)
            return "bordun";
        if (isSacredName || (isOrgan && !isDanceName && !(isCompoundDuple && pieceBpm >= 115.0)))
            return "organum";
        if (isDanceName || isCompoundDuple)
            return "estampie";
        if (isBowed && monoRatio >= 0.85)
            return "bordun";
        return "discantus";
    }

    private static bool ShouldSkipForAlreadyPolyphonic(int numOrigTrks, int maxPoly, double avgPoly, double monoRatio) =>
        (numOrigTrks >= 3 && maxPoly >= 3 && avgPoly >= 2.0 && monoRatio < 0.20)
        || (maxPoly > 2 && avgPoly >= 1.85 && monoRatio < 0.25);

    private static (int ContraProg, int BassProg, int AltContraProg) ResolveAccompanimentPrograms(
        string effStyle,
        HashSet<int> allProgs,
        bool isSacredName,
        bool isBrass,
        bool isShawm,
        bool isKrummOrig,
        bool isBowed,
        bool isDrone)
    {
        if (effStyle == "organum")
        {
            int contra = (!allProgs.Contains(16) && !allProgs.Contains(19)) ? 16 : 41;
            int bass = (allProgs.Overlaps(GmPrograms.Choirs) || isSacredName) ? 52 : 70;
            return (contra, bass, contra == 16 ? 41 : 16);
        }
        if (effStyle == "estampie")
        {
            if (isBrass || isShawm || isKrummOrig)
                return (57, allProgs.Contains(70) ? 20 : 70, 20);
            int contra = !allProgs.Contains(105) ? 105 : 24;
            return (contra, 70, contra == 105 ? 24 : 46);
        }
        if (effStyle == "bordun")
        {
            int contra = !allProgs.Contains(24) ? 24 : 105;
            return (contra, isDrone ? 20 : 70, contra == 24 ? 105 : 46);
        }
        if (isBrass)
            return (57, allProgs.Contains(70) ? 20 : 70, 20);
        if (isBowed)
            return (24, 70, 105);
        int dContra = !allProgs.Contains(24) ? 24 : 46;
        int dBass = !allProgs.Contains(32) ? 32 : 70;
        return (dContra, dBass, dContra == 24 ? 46 : 105);
    }

    private static (List<QuantizedEvent> NewEvents, List<QuantizedEvent> LeadEvs) SplitLeadAndOtherMelodic(
        List<QuantizedEvent> melEvs,
        Dictionary<int, List<QuantizedEvent>> byTrk,
        int leadTrk,
        int bassProg)
    {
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
        return (newEvents, leadEvs);
    }

    private static List<BarInfo> BuildAccompanimentBarInfos(
        int firstR0,
        int firstBarR0,
        int lastR1,
        int barRows,
        int beatRows,
        int finalis,
        int leadTrk,
        List<QuantizedEvent> leadEvs,
        List<QuantizedEvent> newEvents)
    {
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

        return barInfo;
    }

    private static AccompanimentGenContext BuildAccompanimentContext(
        string effStyle,
        MeterAndKeyInfo meter,
        MedievalModeInfo modeInfo,
        int contraProg,
        int bassProg,
        int altContraProg,
        int firstBarR0,
        List<QuantizedEvent> leadEvs,
        List<QuantizedEvent> newEvents,
        List<BarInfo> barInfo)
    {
        var scaleSet = modeInfo.ScalePcs.ToHashSet();
        int minMelP = leadEvs.Count > 0 ? leadEvs.Min(e => e.Pitch) : 60;
        int bassHi = Math.Max(40, Math.Min(52, minMelP - 3));
        var ctx = new AccompanimentGenContext
        {
            EffStyle = effStyle,
            BarRows = meter.BarRows,
            BeatRows = meter.BeatRows,
            NumBeats = meter.NumBeats,
            IsTriple = meter.IsTriple,
            IsCompoundDuple = meter.IsCompoundDuple,
            Finalis = modeInfo.Finalis,
            ScalePcs = modeInfo.ScalePcs,
            ScaleSet = scaleSet,
            Ficta = modeInfo.Ficta,
            ContraProg = contraProg,
            BassProg = bassProg,
            AltContraProg = altContraProg,
            FirstBarR0 = firstBarR0,
            MinMelP = minMelP,
            BassHi = bassHi,
            DronePitch = 48,
            SubtoniumPc = MusicMath.Mod(modeInfo.Finalis + 10, 12),
            OtherIsTenorGlobal = barInfo.SelectMany(bi => bi.MOther).ToList() is { Count: > 0 } allO && allO.Average(e => e.Pitch) < 56.0,
            LeadEvs = leadEvs,
            NewEvents = newEvents,
            BarInfo = barInfo,
        };
        int dronePitch = ctx.PlaceInRange(modeInfo.Finalis, 40, Math.Min(51, bassHi));
        return new AccompanimentGenContext
        {
            EffStyle = ctx.EffStyle,
            BarRows = ctx.BarRows,
            BeatRows = ctx.BeatRows,
            NumBeats = ctx.NumBeats,
            IsTriple = ctx.IsTriple,
            IsCompoundDuple = ctx.IsCompoundDuple,
            Finalis = ctx.Finalis,
            ScalePcs = ctx.ScalePcs,
            ScaleSet = ctx.ScaleSet,
            Ficta = ctx.Ficta,
            ContraProg = ctx.ContraProg,
            BassProg = ctx.BassProg,
            AltContraProg = ctx.AltContraProg,
            FirstBarR0 = ctx.FirstBarR0,
            MinMelP = ctx.MinMelP,
            BassHi = ctx.BassHi,
            DronePitch = dronePitch,
            SubtoniumPc = ctx.SubtoniumPc,
            OtherIsTenorGlobal = ctx.OtherIsTenorGlobal,
            LeadEvs = ctx.LeadEvs,
            NewEvents = ctx.NewEvents,
            BarInfo = ctx.BarInfo,
        };
    }

    private static void GenerateAccompanimentBars(AccompanimentGenContext ctx)
    {
        int totalBars = ctx.BarInfo.Count;
        int b6Pc = ctx.Ficta.B6Pc;

        for (int bI = 0; bI < totalBars; bI++)
        {
            var bi = ctx.BarInfo[bI];
            if (bi.MLead.Count == 0 && bi.MOther.Count == 0)
            {
                ctx.ResetVoiceLeadingState();
                continue;
            }

            int barNumBeats = ctx.NumBeats;
            int barBeatRows = ctx.BeatRows;
            if (ctx.EffStyle == "estampie" && !ctx.IsTriple && !ctx.IsCompoundDuple && ctx.BarRows >= 12 && ctx.BarRows % 4 == 0)
            {
                barNumBeats = 4;
                barBeatRows = ctx.BarRows / 4;
            }
            else if (ctx.IsCompoundDuple && ctx.BarRows % 3 == 0 && ctx.BarRows >= 9 && !bi.IsCadence && bi.MLead.Count > 0)
            {
                int hStep = ctx.BarRows / 3;
                var leadR0s = bi.MLead.Select(e => e.R0).ToHashSet();
                if (leadR0s.Contains(bi.MStart) && leadR0s.Contains(bi.MStart + hStep) && leadR0s.Contains(bi.MStart + 2 * hStep))
                {
                    barNumBeats = 3;
                    barBeatRows = hStep;
                }
            }

            BarInfo? nextBi = (bI + 1 < totalBars) ? ctx.BarInfo[bI + 1] : null;
            bool isPenultimateBar =
                !bi.IsCadence
                && nextBi is not null
                && nextBi.IsCadence
                && nextBi.CadSpanStart < nextBi.MStart + barBeatRows;
            int nextCadPc = nextBi is not null ? nextBi.CadPc : ctx.Finalis;
            bool nextIsOuvert = nextBi is not null && nextBi.IsOuvert;
            bool strophicActive = (totalBars < 8) || (bi.PhraseIdx >= 1) || (bi.BarInPhrase >= 2);
            int curContraProg = (totalBars >= 12 && bi.PhraseIdx % 3 == 1) ? ctx.AltContraProg : ctx.ContraProg;

            if (bi.MOther.Count > 0 && (bi.MOther.Count >= 2 || !bi.MOther.Any(e => e.PrefCh == 2)))
            {
                GenerateBiciniumBar(
                    ctx, bi, barNumBeats, barBeatRows, isPenultimateBar, nextCadPc, nextIsOuvert, curContraProg, b6Pc);
                continue;
            }

            ctx.PrevCaLoP = null;
            ctx.PrevCaSynthP = null;

            var (barBassSpans, bPitch, cadResolvesMidbar) = GenerateTenorBassForBar(
                ctx, bi, barNumBeats, barBeatRows, isPenultimateBar, nextCadPc, strophicActive);

            GenerateContratenorForBar(
                ctx, bi, barNumBeats, barBeatRows, isPenultimateBar, nextCadPc, nextIsOuvert,
                strophicActive, curContraProg, barBassSpans, bPitch, cadResolvesMidbar);
        }
    }

    private static void GenerateBiciniumBar(
        AccompanimentGenContext ctx,
        BarInfo bi,
        int barNumBeats,
        int barBeatRows,
        bool isPenultimateBar,
        int nextCadPc,
        bool nextIsOuvert,
        int curContraProg,
        int b6Pc)
    {
        ctx.PendingResolveP = null;
        bool otherIsTenor = ctx.OtherIsTenorGlobal;
        if (otherIsTenor)
        {
            foreach (var oe in bi.MOther)
                oe.PrefCh = 2;
        }
        int synthTrk = otherIsTenor ? 98 : 99;
        int synthPrefCh = otherIsTenor ? 1 : 2;

        if (ctx.EffStyle == "bordun" && synthTrk == 99)
        {
            ctx.NewEvents.Add(MakeSynthEv(bi.MStart, bi.MEnd, ctx.DronePitch, 76, ctx.BassProg, 0.74, 4, 99, 2));
            ctx.PrevBassP = ctx.DronePitch;
            ctx.PrevBeatBp = ctx.DronePitch;
            ctx.PrevCaSynthP = ctx.DronePitch;
            ctx.PrevCantusHadB6 = bi.MLead.Any(e => MusicMath.Mod(e.Pitch, 12) == b6Pc);
            return;
        }

        for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
        {
            int sR = bi.MStart + bIdx * barBeatRows;
            int eR = Math.Min(bi.MEnd, sR + barBeatRows);
            if (sR >= bi.MEnd) break;
            if (bi.IsCadence && bIdx > 0) continue;
            if (bi.IsCadence) eR = bi.MEnd;

            var bEvs = bi.MLead.Concat(bi.MOther).Where(e => e.R0 < eR && e.R1 > sR).ToList();
            if (bEvs.Count == 0) continue;

            var startEvs = bEvs.Where(e => e.R0 <= sR && sR < e.R1).ToList();
            if (startEvs.Count == 0) startEvs = bEvs;
            int pHi = startEvs.Max(e => e.Pitch);
            int pLo = startEvs.Min(e => e.Pitch);
            bool isStrong = bIdx == 0;
            bool isPenultBeat = isPenultimateBar && bIdx == barNumBeats - 1;

            int penultTenPc = ctx.TenorPenultPc(nextCadPc);
            bool loIsTenClaus = MusicMath.Mod(pLo, 12) == penultTenPc;
            int sharp7PcCa = MusicMath.Mod(nextCadPc - 1, 12);
            int nat7PcCa = MusicMath.Mod(nextCadPc - 2, 12);
            int sharp4PcCa = MusicMath.Mod(nextCadPc + 6, 12);
            int nat4PcCa = MusicMath.Mod(nextCadPc + 5, 12);
            bool isCaPhryg = ctx.ScaleSet.Contains(MusicMath.Mod(nextCadPc + 1, 12)) && !ctx.ScaleSet.Contains(MusicMath.Mod(nextCadPc + 2, 12));

            int candLo = otherIsTenor ? Math.Max(45, pLo - 2) : 41;
            int candHi = Math.Min(otherIsTenor ? 65 : 63, pHi - 2);
            if (candHi < candLo)
            {
                candLo = Math.Max(36, candHi - 7);
                candHi = Math.Max(candLo, candHi);
            }

            int bestP = ctx.PlaceInRange(ctx.Finalis, Math.Max(40, candLo), Math.Max(52, candHi), ctx.PrevCaSynthP ?? ctx.PrevBassP);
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
                if ((!ctx.ScaleSet.Contains(cPc) && !allowPenultFicta) || cand == pLo || cand == pHi)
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
                        if (bi.IsCadence && !bi.IsOuvert)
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

                if (ctx.PrevCaSynthP is int prevCs)
                {
                    int dc = cand - prevCs;
                    if (ctx.PrevMelP is int prevM)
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
                    if (ctx.PrevCaLoP is int prevCl)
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
                    if (cPc == ctx.Finalis)
                        sc += 7.5;
                    else if (cPc == MusicMath.Mod(ctx.Finalis + 10, 12) || cPc == MusicMath.Mod(ctx.Finalis + 7, 12) || cPc == MusicMath.Mod(ctx.Finalis + 5, 12))
                        sc += 4.5;
                }
                else if (cand < 43)
                {
                    sc -= 6.0;
                }

                if (bi.MStart == ctx.FirstBarR0 && bIdx == 0 && cPc == ctx.Finalis && cand < pLo)
                    sc += 12.0;

                if (ctx.PrevCaSynthP is int prevCs2)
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

            ctx.PrevCaSynthP = bestP;
            ctx.PrevCaLoP = pLo;
            ctx.PrevMelP = pHi;
            int useProg;
            if (otherIsTenor)
            {
                ctx.PrevContraP = bestP;
                ctx.PrevBassP = pLo;
                ctx.PrevBeatBp = pLo;
                useProg = curContraProg;
            }
            else
            {
                ctx.PrevBassP = bestP;
                ctx.PrevContraP = null;
                ctx.PrevBeatBp = bestP;
                useProg = bestP < pLo ? ctx.BassProg : curContraProg;
            }

            var evCa = MakeSynthEv(sR, eR, bestP, 75, useProg, 0.74, 5, synthTrk, synthPrefCh);
            if (bi.IsOuvert)
                evCa.IsOuvert = true;
            ctx.NewEvents.Add(evCa);
        }

        ctx.PrevCantusHadB6 = bi.MLead.Any(e => MusicMath.Mod(e.Pitch, 12) == b6Pc);
    }

    private static (List<(int R0, int R1, int Pitch)> BarBassSpans, int BPitch, bool CadResolvesMidbar) GenerateTenorBassForBar(
        AccompanimentGenContext ctx,
        BarInfo bi,
        int barNumBeats,
        int barBeatRows,
        bool isPenultimateBar,
        int nextCadPc,
        bool strophicActive)
    {
        var barBassSpans = new List<(int R0, int R1, int Pitch)>();
        int cadSpanStart = bi.CadSpanStart;
        bool cadResolvesMidbar = bi.IsCadence && bi.LastM is not null && cadSpanStart >= bi.MStart + barBeatRows;
        int bPitch;

        if (bi.MOther.Count > 0)
        {
            var lowEv = bi.MOther.MinBy(x => x.Pitch)!;
            bPitch = lowEv.Pitch;
            foreach (var oe in bi.MOther)
                barBassSpans.Add((Math.Max(bi.MStart, oe.R0), Math.Min(bi.MEnd, oe.R1), oe.Pitch));
            ctx.PrevBassP = bPitch;
            return (barBassSpans, bPitch, cadResolvesMidbar);
        }

        int rootPc = SelectTenorRootPitchClass(ctx, bi);
        bPitch = (ctx.EffStyle == "bordun" && rootPc == ctx.Finalis)
            ? ctx.DronePitch
            : ctx.PlaceInRange(rootPc, 40, ctx.BassHi, ctx.PrevBassP);

        void EmitTenor(int r0T, int r1T, int pT, int velT = 76, double dynT = 0.74, bool tagOuvert = false)
        {
            if (r1T <= r0T) return;
            barBassSpans.Add((r0T, r1T, pT));
            var evT = MakeSynthEv(r0T, r1T, pT, velT, ctx.BassProg, dynT, 4, 99, 2);
            if (tagOuvert)
                evT.IsOuvert = true;
            ctx.NewEvents.Add(evT);
        }

        if (ctx.EffStyle == "bordun")
        {
            EmitTenor(bi.MStart, bi.MEnd, ctx.DronePitch, 76, 0.74, bi.IsOuvert);
            ctx.PrevBassP = ctx.DronePitch;
        }
        else if (bi.IsCadence && !cadResolvesMidbar)
        {
            EmitTenor(bi.MStart, bi.MEnd, bPitch, 78, 0.76, bi.IsOuvert);
            ctx.PrevBassP = bPitch;
        }
        else if (cadResolvesMidbar)
        {
            int prepEnd = Math.Min(bi.MEnd, cadSpanStart);
            int tkPc = ctx.TenorPenultPc(bi.CadPc);
            int tkPitch = ctx.PlaceInRange(tkPc, 40, 53, bPitch);
            if (prepEnd - bi.MStart > barBeatRows)
            {
                EmitTenor(bi.MStart, prepEnd - barBeatRows, bPitch, 76, 0.74);
                EmitTenor(prepEnd - barBeatRows, prepEnd, tkPitch, 75, 0.73);
            }
            else
            {
                EmitTenor(bi.MStart, prepEnd, tkPitch, 75, 0.73);
            }
            EmitTenor(prepEnd, bi.MEnd, bPitch, 80, 0.78, bi.IsOuvert);
            ctx.PrevBassP = bPitch;
        }
        else if (ctx.EffStyle == "organum" && !isPenultimateBar)
        {
            EmitTenor(bi.MStart, bi.MEnd, bPitch, 76, 0.74);
            ctx.PrevBassP = bPitch;
        }
        else if (ctx.EffStyle == "estampie" && barNumBeats >= 3 && !bi.IsCadence)
        {
            int fifthBp = (bPitch + 7 <= Math.Min(56, ctx.MinMelP - 2) && ctx.ScaleSet.Contains(MusicMath.Mod(bPitch + 7, 12)))
                ? bPitch + 7
                : bPitch;
            if (fifthBp == bPitch && bPitch - 5 >= 38 && ctx.ScaleSet.Contains(MusicMath.Mod(bPitch - 5, 12)))
                fifthBp = bPitch - 5;

            for (int ebI = 0; ebI < barNumBeats; ebI++)
            {
                int ebS = bi.MStart + ebI * barBeatRows;
                int ebE = Math.Min(bi.MEnd, ebS + barBeatRows);
                if (ebS >= bi.MEnd) break;

                int bpCur, bvCur;
                double bdCur;
                if (ebI == 0)
                {
                    bpCur = bPitch; bvCur = 82; bdCur = 0.78;
                }
                else if (ebI == barNumBeats - 1 && isPenultimateBar)
                {
                    int tkPc = ctx.TenorPenultPc(nextCadPc);
                    bpCur = ctx.PlaceInRange(tkPc, 40, 54, bPitch);
                    bvCur = 76; bdCur = 0.74;
                }
                else if (ebI % 2 == 1)
                {
                    var melEb = bi.MLead.Where(e => e.R0 < ebE && e.R1 > ebS).Select(e => e.Pitch);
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
                ctx.PrevBassP = bpCur;
            }
        }
        else if (!strophicActive && !isPenultimateBar)
        {
            EmitTenor(bi.MStart, bi.MEnd, bPitch, 76, 0.74);
            ctx.PrevBassP = bPitch;
        }
        else
        {
            int splitR = bi.MStart + ((barNumBeats - 1) * barBeatRows);
            EmitTenor(bi.MStart, Math.Min(bi.MEnd, splitR), bPitch, 77, 0.75);
            if (splitR < bi.MEnd)
            {
                int bestB2P = SelectSplitBarBassPitch(ctx, bi, splitR, rootPc, bPitch, isPenultimateBar, nextCadPc);
                EmitTenor(splitR, bi.MEnd, bestB2P, 72, 0.70);
                ctx.PrevBassP = bestB2P;
            }
        }

        return (barBassSpans, bPitch, cadResolvesMidbar);
    }

    private static int SelectTenorRootPitchClass(AccompanimentGenContext ctx, BarInfo bi)
    {
        if (ctx.EffStyle == "bordun")
            return ctx.Finalis;
        if (bi.IsCadence && bi.LastM is not null)
        {
            if (bi.IsOuvert)
                return ctx.ScaleSet.Contains(bi.CadPc) ? bi.CadPc : MusicMath.Mod(ctx.Finalis + 7, 12);
            return ctx.ScaleSet.Contains(bi.CadPc) ? bi.CadPc : ctx.Finalis;
        }

        double bestScore = -999.0;
        int rootPc = ctx.Finalis;
        int firstMelP = bi.MLead.Count > 0 ? bi.MLead[0].Pitch : 62;
        foreach (int cand in ctx.ScalePcs)
        {
            double score = 0.0;
            foreach (var e in bi.MLead)
            {
                int ov = Math.Min(bi.MEnd, e.R1) - Math.Max(bi.MStart, e.R0);
                if (ov <= 0) continue;
                double w = ov * (e.R0 <= bi.MStart ? 1.8 : 1.0);
                int iv = MusicMath.Mod(e.Pitch - cand, 12);
                if (iv is 0 or 7)
                    score += (ctx.EffStyle == "organum" ? 4.5 : 3.4) * w;
                else if (iv is 3 or 4 or 8 or 9)
                    score += (ctx.EffStyle == "organum" ? 1.8 : 2.5) * w;
                else if (iv == 5)
                    score -= 5.0 * w;
                else if (iv is 1 or 6 or 11)
                    score -= 8.0 * w;
                else
                    score -= 4.0 * w;
            }

            if (bi.MStart == ctx.FirstBarR0 && cand == ctx.Finalis)
                score += 14.0;
            else if (cand == ctx.Finalis)
                score += ctx.EffStyle == "organum" ? 5.0 : 2.8;
            else if (cand == MusicMath.Mod(ctx.Finalis + 7, 12) || cand == ctx.SubtoniumPc)
                score += 1.4;

            if (ctx.PrevBassP is int prevBp)
            {
                int candBp = ctx.PlaceInRange(cand, 40, ctx.BassHi, prevBp);
                int stepD = Math.Abs(candBp - prevBp);
                if (stepD is 6 or 10 or 11) score -= 9.0;
                else if (stepD is >= 1 and <= 3) score += 3.0;
                else if (stepD == 0 && ctx.EffStyle != "organum") score -= 1.2;
                else if (stepD > 7) score -= 2.5;

                if (ctx.PrevMelP is int prevMp)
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
        return rootPc;
    }

    private static int SelectSplitBarBassPitch(
        AccompanimentGenContext ctx,
        BarInfo bi,
        int splitR,
        int rootPc,
        int bPitch,
        bool isPenultimateBar,
        int nextCadPc)
    {
        var melAtSplit = bi.MLead.Where(e => e.R0 < bi.MEnd && e.R1 > splitR).Select(e => e.Pitch).ToList();
        var melBeforeSplit = bi.MLead.Where(e => e.R0 < splitR && e.R1 > bi.MStart).Select(e => e.Pitch).ToList();
        int? prevMSplit = melBeforeSplit.Count > 0 ? melBeforeSplit[^1] : (bi.MLead.Count > 0 ? bi.MLead[0].Pitch : null);

        int tkPc = ctx.TenorPenultPc(nextCadPc);
        int[] candB = isPenultimateBar
            ? [tkPc, MusicMath.Mod(nextCadPc + 7, 12), rootPc]
            : [MusicMath.Mod(rootPc + 2, 12), MusicMath.Mod(rootPc + 10, 12), MusicMath.Mod(rootPc + 7, 12), MusicMath.Mod(rootPc + 5, 12), rootPc];

        int bestB2P = bPitch;
        double bestB2Sc = -999.0;
        foreach (int cb in candB)
        {
            if (!ctx.ScaleSet.Contains(cb)) continue;
            int cbP = ctx.PlaceInRange(cb, 40, 53, bPitch);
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
        return bestB2P;
    }

    private static int GetBassPitchAt(List<(int R0, int R1, int Pitch)> barBassSpans, int defaultBp, int sR, int eR)
    {
        int bestBp = defaultBp;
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

    private static void GenerateContratenorForBar(
        AccompanimentGenContext ctx,
        BarInfo bi,
        int barNumBeats,
        int barBeatRows,
        bool isPenultimateBar,
        int nextCadPc,
        bool nextIsOuvert,
        bool strophicActive,
        int curContraProg,
        List<(int R0, int R1, int Pitch)> barBassSpans,
        int bPitch,
        bool cadResolvesMidbar)
    {
        int b6Pc = ctx.Ficta.B6Pc;
        for (int bIdx = 0; bIdx < barNumBeats; bIdx++)
        {
            int sR = bi.MStart + bIdx * barBeatRows;
            int eR = Math.Min(bi.MEnd, sR + barBeatRows);
            if (sR >= bi.MEnd) break;

            if (bi.IsCadence && !cadResolvesMidbar)
            {
                if (bIdx > 0) continue;
                eR = bi.MEnd;
            }

            var melInBeat = bi.MLead.Where(e => e.R0 < eR && e.R1 > sR).ToList();
            int curBp = GetBassPitchAt(barBassSpans, bPitch, sR, eR);
            bool isStrong = bIdx == 0;

            if (melInBeat.Count == 0)
            {
                GenerateEmptyBeatBridge(ctx, bi, sR, eR, curBp, barBeatRows, curContraProg);
                ctx.PrevCantusHadB6 = false;
                continue;
            }

            int mp = melInBeat[0].Pitch;
            bool cantusHasB6Now = melInBeat.Any(me => MusicMath.Mod(me.Pitch, 12) == b6Pc);
            bool isThisBeatCadenceRes = bi.IsCadence && (!cadResolvesMidbar || sR >= bi.CadSpanStart);
            bool isThisBeatPenult =
                (isPenultimateBar && bIdx == barNumBeats - 1)
                || (cadResolvesMidbar && sR < bi.CadSpanStart && bi.CadSpanStart <= eR);
            int targetCadPc = cadResolvesMidbar ? bi.CadPc : nextCadPc;

            if (isThisBeatCadenceRes)
            {
                EmitUltimaContra(ctx, sR, bi.MEnd, mp, curBp, curContraProg, bi.IsOuvert);
                ctx.PrevCantusHadB6 = false;
                break;
            }

            if (isThisBeatPenult)
            {
                bool hitBreak = EmitPenultCadenceBeat(
                    ctx, bi, barBassSpans, bPitch, sR, eR, cadResolvesMidbar, targetCadPc, nextIsOuvert, curContraProg, cantusHasB6Now);
                if (hitBreak)
                    break;
                continue;
            }

            ctx.PendingResolveP = null;
            int loCand = ctx.EffStyle is "discantus" or "organum" ? Math.Max(43, curBp - 7) : 50;
            int minMelBeatP = melInBeat.Min(e => e.Pitch);
            int hiCand = Math.Min(66, minMelBeatP - 2);
            if (hiCand < loCand)
            {
                loCand = Math.Max(36, hiCand - 7);
                hiCand = Math.Max(loCand, hiCand);
            }

            int cp = ScoreNormalBeatContratenor(ctx, melInBeat, sR, eR, curBp, loCand, hiCand, isStrong, cantusHasB6Now);

            bool isOpeningStrum = bi.MStart >= ctx.FirstBarR0 && bi.BarInPhrase == 0 && bIdx == 0
                && ctx.EffStyle is "discantus" or "bordun" or "estampie"
                && curContraProg is 24 or 46 or 105;

            if (TryEmitComplementarySubdivision(
                ctx, melInBeat, sR, eR, barBeatRows, bIdx, curBp, loCand, mp, cp,
                isOpeningStrum, strophicActive, curContraProg, cantusHasB6Now))
            {
                continue;
            }

            if (isOpeningStrum && cp >= curBp && cp < 55 && cp + 12 <= mp - 5)
                cp += 12;

            ctx.PrevContraP = cp;
            ctx.PrevMelP = mp;
            ctx.PrevBeatBp = curBp;
            ctx.PrevCantusHadB6 = cantusHasB6Now;
            ctx.NewEvents.Add(MakeSynthEv(sR, eR, cp, 74, curContraProg, 0.72, 6, 98, 1));

            if (isOpeningStrum && cp >= 55)
            {
                int[] strumTries = ctx.EffStyle == "bordun" ? [7] : [7, 4, 3];
                foreach (int ivTry in strumTries)
                {
                    int cpHi = cp + ivTry;
                    int basIv = MusicMath.Mod(Math.Abs(cpHi - curBp), 12);
                    bool basOk = ctx.EffStyle == "bordun" ? (basIv is 0 or 7) : (basIv is 0 or 3 or 4 or 7 or 8 or 9);
                    if (ctx.ScaleSet.Contains(MusicMath.Mod(cpHi, 12))
                        && cpHi <= mp - 2
                        && MusicMath.Mod(Math.Abs(mp - cpHi), 12) is not (1 or 2 or 6 or 10 or 11)
                        && basOk)
                    {
                        var evOver = MakeSynthEv(sR, eR, cpHi, 73, curContraProg, 0.71, 6, 98, 1);
                        evOver.IsStrumOvertone = true;
                        ctx.NewEvents.Add(evOver);
                        break;
                    }
                }
            }
        }
    }

    private static void GenerateEmptyBeatBridge(
        AccompanimentGenContext ctx,
        BarInfo bi,
        int sR,
        int eR,
        int curBp,
        int barBeatRows,
        int curContraProg)
    {
        if (ctx.PrevContraP is not int prevCp)
            return;

        int targetP = bi.NextM.Count > 0 ? bi.NextM[0].Pitch - 7 : curBp + 7;
        int stepDir = targetP >= prevCp ? 1 : -1;

        int? PickConsBridge(int startP, int prefDir)
        {
            int? bestBr = null;
            double bestBrSc = -999.0;
            for (int cpRaw = 48; cpRaw <= 65; cpRaw++)
            {
                if (!ctx.ScaleSet.Contains(MusicMath.Mod(cpRaw, 12))) continue;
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
                if (ctx.PrevBeatBp is int prevBbp)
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
            int? p2 = (halfB >= Math.Max(2, barBeatRows / 2) && ctx.EffStyle != "organum")
                ? PickConsBridge(p1Val, stepDir)
                : null;
            if (p2 is int p2Val && p2Val != p1Val)
            {
                ctx.NewEvents.Add(MakeSynthEv(sR, sR + halfB, p1Val, 71, curContraProg, 0.69, 6, 98, 1));
                ctx.NewEvents.Add(MakeSynthEv(sR + halfB, eR, p2Val, 69, curContraProg, 0.67, 6, 98, 1));
                ctx.PrevContraP = p2Val;
            }
            else
            {
                ctx.NewEvents.Add(MakeSynthEv(sR, eR, p1Val, 71, curContraProg, 0.69, 6, 98, 1));
                ctx.PrevContraP = p1Val;
            }
            ctx.PrevBeatBp = curBp;
        }
    }

    private static void EmitUltimaContra(
        AccompanimentGenContext ctx,
        int resSR,
        int resER,
        int mpRes,
        int curBpRes,
        int curContraProg,
        bool isOuvUlt)
    {
        int cpU;
        if (ctx.PendingResolveP is int pendP && pendP >= 48 && pendP <= mpRes
            && MusicMath.Mod(Math.Abs(pendP - curBpRes), 12) is 0 or 7)
        {
            cpU = pendP;
        }
        else if (!isOuvUlt && ctx.EffStyle is "discantus" or "bordun" or "estampie"
            && curContraProg is 24 or 46 or 105
            && (curBpRes + 12) >= 55 && (curBpRes + 19) <= mpRes - 2)
        {
            cpU = curBpRes + 12;
        }
        else
        {
            cpU = curBpRes + 7;
            if (!ctx.ScaleSet.Contains(MusicMath.Mod(cpU, 12)))
                cpU = curBpRes + 12;
            while (cpU < 50) cpU += 12;
            while (cpU >= mpRes - 2 && cpU - 12 >= 46) cpU -= 12;
        }

        ctx.PendingResolveP = null;
        ctx.PrevContraP = cpU;
        ctx.PrevMelP = mpRes;
        ctx.PrevBeatBp = curBpRes;
        var evU = MakeSynthEv(resSR, resER, cpU, 78, curContraProg, 0.76, 6, 98, 1);
        if (isOuvUlt)
            evU.IsOuvert = true;
        ctx.NewEvents.Add(evU);

        if (!isOuvUlt
            && ctx.EffStyle is "discantus" or "bordun" or "estampie"
            && curContraProg is 24 or 46 or 105
            && cpU >= 55
            && MusicMath.Mod(cpU - curBpRes, 12) == 0
            && ctx.ScaleSet.Contains(MusicMath.Mod(cpU + 7, 12))
            && cpU + 7 <= mpRes - 2)
        {
            var evOver = MakeSynthEv(resSR, resER, cpU + 7, 75, curContraProg, 0.73, 6, 98, 1);
            evOver.IsStrumOvertone = true;
            ctx.NewEvents.Add(evOver);
        }
    }

    private static bool EmitPenultCadenceBeat(
        AccompanimentGenContext ctx,
        BarInfo bi,
        List<(int R0, int R1, int Pitch)> barBassSpans,
        int bPitch,
        int sR,
        int eR,
        bool cadResolvesMidbar,
        int targetCadPc,
        bool nextIsOuvert,
        int curContraProg,
        bool cantusHasB6Now)
    {
        bool splitMidCad = cadResolvesMidbar && sR < bi.CadSpanStart && bi.CadSpanStart < eR;
        int penER = splitMidCad ? bi.CadSpanStart : eR;
        var melInPen = bi.MLead.Where(e => e.R0 < penER && e.R1 > sR).ToList();
        if (melInPen.Count == 0)
            melInPen = bi.MLead.Where(e => e.R0 < eR && e.R1 > sR).ToList();
        int mpPen = melInPen[0].Pitch;
        int curBpPen = GetBassPitchAt(barBassSpans, bPitch, sR, penER);
        bool curIsOuvert = cadResolvesMidbar ? bi.IsOuvert : nextIsOuvert;

        int penultMelP = melInPen[^1].Pitch;
        int melPc = MusicMath.Mod(penultMelP, 12);
        var melPcsBeat = melInPen.Select(e => MusicMath.Mod(e.Pitch, 12)).ToHashSet();
        int sharp7Pc = MusicMath.Mod(targetCadPc - 1, 12);
        int nat7Pc = MusicMath.Mod(targetCadPc - 2, 12);
        bool isPhrygianCad = ctx.ScaleSet.Contains(MusicMath.Mod(targetCadPc + 1, 12))
            && !ctx.ScaleSet.Contains(MusicMath.Mod(targetCadPc + 2, 12));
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
                leadPc = ctx.ScaleSet.Contains(nat7Pc) ? nat7Pc : MusicMath.Mod(targetCadPc + 5, 12);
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
            useLandini = ctx.EffStyle != "organum";
        }

        int penLo = 50;
        int penHi = Math.Min(65, mpPen - 2);
        if (penHi < penLo)
        {
            penLo = Math.Max(36, penHi - 7);
            penHi = Math.Max(penLo, penHi);
        }
        int cpPen = ctx.PlaceInRange(leadPc, penLo, penHi, ctx.PrevContraP);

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
            foreach (int fpc in fallbackPcs.Concat(ctx.ScalePcs.Where(pc => !fallbackPcs.Contains(pc))))
            {
                if (ctx.ScaleSet.Contains(fpc))
                {
                    int fbC = ctx.PlaceInRange(fpc, Math.Max(46, penLo - 2), penHi, ctx.PrevContraP);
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

        ctx.PendingResolveP = MusicMath.Mod(resPc - MusicMath.Mod(cpPen, 12), 12) <= 3
            ? ctx.PlaceInRange(resPc, cpPen + 1, cpPen + 3)
            : null;

        int halfB = (penER - sR) / 2;
        int diat6Pc = ctx.ScaleSet.Contains(MusicMath.Mod(targetCadPc + 9, 12))
            ? MusicMath.Mod(targetCadPc + 9, 12)
            : MusicMath.Mod(targetCadPc + 8, 12);
        int landiniP = ctx.PlaceInRange(diat6Pc, Math.Max(48, cpPen - 3), cpPen - 1);

        if (useLandini
            && halfB >= 2
            && landiniP >= cpPen - 3 && landiniP <= cpPen - 1
            && melInPen.All(meP => MusicMath.Mod(Math.Abs(meP.Pitch - landiniP), 12) is not (1 or 2 or 6 or 10 or 11))
            && MusicMath.Mod(Math.Abs(landiniP - curBpPen), 12) is not (1 or 2 or 5 or 6 or 10 or 11))
        {
            ctx.NewEvents.Add(MakeSynthEv(sR, sR + halfB, cpPen, 75, curContraProg, 0.74, 6, 98, 1));
            ctx.NewEvents.Add(MakeSynthEv(sR + halfB, penER, landiniP, 73, curContraProg, 0.72, 6, 98, 1));
            ctx.PrevContraP = landiniP;
        }
        else
        {
            ctx.NewEvents.Add(MakeSynthEv(sR, penER, cpPen, 75, curContraProg, 0.74, 6, 98, 1));
            ctx.PrevContraP = cpPen;
        }

        ctx.PrevMelP = mpPen;
        ctx.PrevBeatBp = curBpPen;
        if (splitMidCad)
        {
            int mpRes = bi.LastM?.Pitch ?? mpPen;
            int curBpRes = GetBassPitchAt(barBassSpans, bPitch, bi.CadSpanStart, bi.MEnd);
            EmitUltimaContra(ctx, bi.CadSpanStart, bi.MEnd, mpRes, curBpRes, curContraProg, bi.IsOuvert);
            ctx.PrevCantusHadB6 = false;
            return true;
        }

        ctx.PrevCantusHadB6 = cantusHasB6Now;
        return false;
    }

    private static int ScoreNormalBeatContratenor(
        AccompanimentGenContext ctx,
        List<QuantizedEvent> melInBeat,
        int sR,
        int eR,
        int curBp,
        int loCand,
        int hiCand,
        bool isStrong,
        bool cantusHasB6Now)
    {
        int b6Pc = ctx.Ficta.B6Pc;
        int nat6Pc = ctx.Ficta.Nat6Pc;
        int mp = melInBeat[0].Pitch;
        int cp = ctx.PlaceInRange(MusicMath.Mod(curBp + 7, 12), loCand, hiCand, ctx.PrevContraP);
        double bestCScore = -999.0;

        for (int candP = loCand; candP <= hiCand; candP++)
        {
            int candPc = MusicMath.Mod(candP, 12);
            bool allowBMolleFicta = ctx.Ficta.HasBMolle && cantusHasB6Now && candPc == b6Pc;
            if (!ctx.ScaleSet.Contains(candPc) && !allowBMolleFicta)
                continue;
            if (MusicMath.Mod(Math.Abs(mp - candP), 12) is 1 or 11)
                continue;

            int ivBas = MusicMath.Mod(Math.Abs(candP - curBp), 12);
            double cSc = 0.0;

            if (ctx.PrevCantusHadB6 && candPc == nat6Pc) cSc -= 5.0;
            if (cantusHasB6Now && candPc == nat6Pc) cSc -= 6.0;

            foreach (var me in melInBeat)
            {
                int mIv = MusicMath.Mod(Math.Abs(me.Pitch - candP), 12);
                int ov = Math.Min(eR, me.R1) - Math.Max(sR, me.R0);
                double w = ov / (double)Math.Max(1, eR - sR);
                if (mIv is 0 or 7)
                    cSc += ((isStrong || ctx.EffStyle == "organum") ? 4.5 : 2.8) * w;
                else if (mIv is 3 or 4 or 8 or 9)
                    cSc += (ctx.EffStyle == "organum" ? 2.8 : (isStrong ? 3.4 : 4.6)) * w;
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

            if (ivBas is 7 or 0) cSc += (isStrong || ctx.EffStyle == "organum") ? 4.8 : 3.6;
            else if (ivBas is 3 or 4) cSc += ctx.EffStyle == "organum" ? 2.2 : 3.4;
            else if (ivBas == 9) cSc += candP > curBp ? 1.8 : -1.5;
            else if (ivBas == 8) cSc += candP > curBp ? 0.4 : -2.5;
            else if (ivBas == 5) cSc -= 7.0;
            else cSc -= 5.5;

            if (candP > curBp) cSc += 0.8;
            else if (candP == curBp) cSc -= 1.2;

            if (ctx.PrevContraP is int prevCp2)
            {
                int dC = candP - prevCp2;
                int dist = Math.Abs(dC);
                if (dist is 6 or 10 or 11) cSc -= 9.0;
                else if (dist is >= 1 and <= 3) cSc += 3.2;
                else if (dist == 4) cSc += 1.8;
                else if (dist == 0) cSc += 0.4;
                else if (dist > 7) cSc -= 3.2;

                if (ctx.PrevMelP is int prevMp2)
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

                if (ctx.PrevBeatBp is int prevBbp2)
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
        return cp;
    }

    private static bool TryEmitComplementarySubdivision(
        AccompanimentGenContext ctx,
        List<QuantizedEvent> melInBeat,
        int sR,
        int eR,
        int barBeatRows,
        int bIdx,
        int curBp,
        int loCand,
        int mp,
        int cp,
        bool isOpeningStrum,
        bool strophicActive,
        int curContraProg,
        bool cantusHasB6Now)
    {
        if (isOpeningStrum || ctx.EffStyle == "organum")
            return false;

        int halfBeat = (eR - sR) / 2;
        int hoketusMin = Math.Max(2, barBeatRows / 2);
        bool cantusInH1 = melInBeat.Any(e => e.R0 < sR + halfBeat && e.R1 > sR);
        bool cantusInH2 = melInBeat.Any(e => e.R0 < eR && e.R1 > sR + halfBeat);
        bool halfBarRestHoketus = (halfBeat >= hoketusMin) && (cantusInH1 != cantusInH2);
        bool cantusHeldBeat = melInBeat.Count == 1
            && (melInBeat[0].R1 - melInBeat[0].R0) >= barBeatRows
            && melInBeat[0].R0 <= sR && melInBeat[0].R1 >= eR;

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
            return scD + ((dStep is >= 1 and <= 3) ? 3.0 : -2.0);
        }

        if (halfBarRestHoketus)
        {
            int hDir = cp < mp - 5 ? 1 : -1;
            int? PickHoketus(int dir1, int dir2)
            {
                int[] hCands = [ctx.StepScalePitch(cp, dir1), ctx.StepScalePitch(cp, dir2)];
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

            if (cantusInH1 && !cantusInH2 && PickHoketus(hDir, -hDir) is int hb1)
            {
                ctx.NewEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 73, curContraProg, 0.71, 6, 98, 1));
                ctx.NewEvents.Add(MakeSynthEv(sR + halfBeat, eR, hb1, 76, curContraProg, 0.74, 6, 98, 1));
                ctx.PrevContraP = hb1;
                ctx.PrevMelP = mp;
                ctx.PrevBeatBp = curBp;
                ctx.PrevCantusHadB6 = cantusHasB6Now;
                return true;
            }
            if (cantusInH2 && !cantusInH1 && PickHoketus(-hDir, hDir) is int hb2)
            {
                ctx.NewEvents.Add(MakeSynthEv(sR, sR + halfBeat, hb2, 73, curContraProg, 0.71, 6, 98, 1));
                ctx.NewEvents.Add(MakeSynthEv(sR + halfBeat, eR, cp, 76, curContraProg, 0.74, 6, 98, 1));
                ctx.PrevContraP = cp;
                ctx.PrevMelP = mp;
                ctx.PrevBeatBp = curBp;
                ctx.PrevCantusHadB6 = cantusHasB6Now;
                return true;
            }
            return false;
        }

        if (cantusHeldBeat && strophicActive && halfBeat >= 2)
        {
            int dimDir = cp < mp - 5 ? 1 : -1;
            int[] dimCands =
            [
                ctx.StepScalePitch(cp, dimDir),
                ctx.StepScalePitch(cp, -dimDir),
                ctx.StepScalePitch(ctx.StepScalePitch(cp, dimDir), dimDir),
            ];
            int bestCp2 = dimCands.MaxBy(c2 => ScoreDimCp2(c2, mp, cp));
            if (ScoreDimCp2(bestCp2, mp, cp) > -100.0)
            {
                ctx.NewEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 74, curContraProg, 0.72, 6, 98, 1));
                ctx.NewEvents.Add(MakeSynthEv(sR + halfBeat, eR, bestCp2, 71, curContraProg, 0.69, 6, 98, 1));
                ctx.PrevContraP = bestCp2;
                ctx.PrevMelP = mp;
                ctx.PrevBeatBp = curBp;
                ctx.PrevCantusHadB6 = cantusHasB6Now;
                return true;
            }
            return false;
        }

        if (melInBeat.Count >= 2 && halfBeat >= 2)
        {
            int mp2 = melInBeat[^1].Pitch;
            bool clashesHalf2 = MusicMath.Mod(Math.Abs(mp2 - cp), 12) is 1 or 2 or 6 or 10 or 11 || cp >= mp2 - 1;
            if (clashesHalf2 || (strophicActive && mp2 != mp && bIdx % 2 == 1))
            {
                int cDir = mp2 > mp ? -1 : 1;
                int[] dimCands2 =
                [
                    ctx.StepScalePitch(cp, cDir),
                    ctx.StepScalePitch(cp, -cDir),
                    ctx.StepScalePitch(ctx.StepScalePitch(cp, cDir), cDir),
                ];
                int bestCp2 = dimCands2.MaxBy(c2 => ScoreDimCp2(c2, mp2, cp));
                if (ScoreDimCp2(bestCp2, mp2, cp) > -100.0)
                {
                    ctx.NewEvents.Add(MakeSynthEv(sR, sR + halfBeat, cp, 74, curContraProg, 0.72, 6, 98, 1));
                    ctx.NewEvents.Add(MakeSynthEv(sR + halfBeat, eR, bestCp2, 72, curContraProg, 0.70, 6, 98, 1));
                    ctx.PrevContraP = bestCp2;
                    ctx.PrevMelP = mp2;
                    ctx.PrevBeatBp = curBp;
                    ctx.PrevCantusHadB6 = cantusHasB6Now;
                    return true;
                }
            }
        }

        return false;
    }

    private static List<QuantizedEvent> MergeAdjacentTenorDroneEvents(
        List<QuantizedEvent> newEvents,
        List<BarInfo> barInfo,
        string effStyle,
        int barRows)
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
                if (e.IsOuvert)
                    merged99[^1].IsOuvert = true;
            }
            else
            {
                merged99.Add(e);
            }
        }
        return [.. otherEvs, .. merged99];
    }
}
