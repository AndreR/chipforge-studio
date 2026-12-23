namespace ChipForge.Core;

public static partial class MidiParser
{
    public static (List<QuantizedEvent> Events, int MinTick, int MaxRow) NormalizeAndQuantizeTracks(
        IReadOnlyList<IReadOnlyList<MidiNoteRaw>> tracks,
        double grid = 30.0,
        int division = 480,
        IReadOnlyList<(int Tick, int TempoUs)>? tempos = null,
        int multispeed = 1,
        IReadOnlyList<(List<(int Tick, int Pan)> Events, bool HasPan)>? trackPan = null,
        int numSids = 1,
        bool? isFloatGrid = null)
    {
        bool floatGrid = isFloatGrid ?? (Math.Abs(grid - Math.Truncate(grid)) > 1e-9);
        int intGrid = Math.Max(1, MusicMath.RoundToInt(grid));

        double msQ = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        double effFps = GmPrograms.PalFps * msQ;

        var allRaw = tracks
            .SelectMany(tr => tr)
            .Where(n => n.Program <= 119 || GmPrograms.AllPercProgs.Contains(n.Program))
            .ToList();
        if (allRaw.Count == 0)
            allRaw = tracks.SelectMany(tr => tr).ToList();
        if (allRaw.Count == 0)
            return ([], 0, 64);

        var tempoTicks = tempos is { Count: > 0 } ? tempos.Select(t => t.Tick).ToList() : [];

        int GetTempoUsAt(double tick)
        {
            if (tempos is null || tempos.Count == 0)
                return 500000;
            int idxT = BisectRight(tempoTicks, tick) - 1;
            return tempos[Math.Max(0, idxT)].TempoUs;
        }

        var trackModes = new List<(int Ti, int ModeRem, double Ratio, int MinStk)>();
        for (int ti = 0; ti < tracks.Count; ti++)
        {
            var tr = tracks[ti];
            if (tr.Count == 0)
                continue;

            var counts = new Dictionary<int, int>();
            var insertionOrder = new List<int>();
            int minStk = int.MaxValue;
            foreach (var n in tr)
            {
                if (n.StartTick < minStk) minStk = n.StartTick;
                int rem = floatGrid
                    ? MusicMath.RoundToInt(ModDouble(n.StartTick, grid))
                    : MusicMath.Mod(n.StartTick, intGrid);
                if (!counts.TryGetValue(rem, out int c))
                    insertionOrder.Add(rem);
                counts[rem] = c + 1;
            }
            int modeRem = insertionOrder[0];
            int bestCnt = -1;
            foreach (int k in insertionOrder)
            {
                if (counts[k] > bestCnt)
                {
                    bestCnt = counts[k];
                    modeRem = k;
                }
            }
            trackModes.Add((ti, modeRem, bestCnt / (double)tr.Count, minStk));
        }

        int baseRem = 0;
        if (trackModes.Count > 0)
        {
            var bestBase = trackModes
                .OrderByDescending(x => MusicMath.Round(x.Ratio, 1))
                .ThenBy(x => x.Ti)
                .First();
            baseRem = bestBase.ModeRem;
        }

        int rawMin = allRaw.Min(n => n.StartTick);
        int minT;
        if (floatGrid)
        {
            double minTd = rawMin - ModDouble(rawMin - baseRem, grid);
            if (minTd > rawMin)
                minTd -= grid;
            minT = (int)minTd;
        }
        else
        {
            minT = rawMin - MusicMath.Mod(rawMin - baseRem, intGrid);
            if (minT > rawMin)
                minT -= intGrid;
        }

        var quantizedEvents = new List<QuantizedEvent>();

        static double ComputeRawExpr(MidiNoteRaw n)
        {
            double v = (Math.Max(1.0, n.Velocity) / 127.0) * (Math.Max(1.0, n.Cc7) / 127.0) * (Math.Max(1.0, n.Cc11) / 127.0);
            return Math.Max(1e-4, Math.Pow(v, 1.5));
        }

        static double ComputeP98(List<double> sorted, double fallback = 1.0) =>
            sorted.Count > 0
                ? Math.Clamp(sorted[Math.Min(sorted.Count - 1, (int)(0.98 * sorted.Count))], 0.12, 1.0)
                : fallback;

        var melExprs = allRaw
            .Where(n => !GmPrograms.AllPercProgs.Contains(n.Program))
            .Select(ComputeRawExpr)
            .OrderBy(x => x)
            .ToList();
        var percExprs = allRaw
            .Where(n => GmPrograms.AllPercProgs.Contains(n.Program))
            .Select(ComputeRawExpr)
            .OrderBy(x => x)
            .ToList();
        var allExprs = allRaw.Select(ComputeRawExpr).OrderBy(x => x).ToList();
        double p98All = ComputeP98(allExprs);
        // Normalize melodic voices against melodic peaks only so loud drum kits (ch=9)
        // never attenuate every melodic track globally.
        double p98Mel = melExprs.Count > 0 ? ComputeP98(melExprs, p98All) : p98All;
        double p98Perc = percExprs.Count > 0 ? ComputeP98(percExprs, p98All) : p98All;

        const double twoPi = 2.0 * Math.PI;
        for (int ti = 0; ti < tracks.Count; ti++)
        {
            var tr = tracks[ti];
            if (tr.Count == 0)
                continue;

            double sumCos = 0.0;
            double sumSin = 0.0;
            foreach (var n in tr)
            {
                double modVal = floatGrid
                    ? ModDouble(n.StartTick - baseRem, grid)
                    : MusicMath.Mod(n.StartTick - baseRem, intGrid);
                double ang = twoPi * (modVal / grid);
                sumCos += Math.Cos(ang);
                sumSin += Math.Sin(ang);
            }
            double rLen = Math.Sqrt(sumCos * sumCos + sumSin * sumSin) / tr.Count;
            double trackOffset = rLen >= 0.75
                ? (Math.Atan2(sumSin, sumCos) / twoPi) * grid
                : 0.0;

            int prog0 = tr[0].Program;
            if (prog0 > 119 && !GmPrograms.AllPercProgs.Contains(prog0))
                continue;

            var byPRaw = new Dictionary<int, List<MidiNoteRaw>>();
            foreach (var n in tr)
            {
                if (!byPRaw.TryGetValue(n.Pitch, out var list))
                {
                    list = [];
                    byPRaw[n.Pitch] = list;
                }
                list.Add(n);
            }

            var coalescedTr = new List<MidiNoteRaw>();
            bool isBowedStr = GmPrograms.Violins.Contains(prog0) ||
                              GmPrograms.Gambas.Contains(prog0) ||
                              GmPrograms.Cellos.Contains(prog0) ||
                              prog0 is 48 or 49 or 50 or 51;
            bool isTimpTrk = prog0 == 47;

            int maxMicroDur = Math.Max(1, (int)(grid * 0.45));
            int maxMicroGap = Math.Max(2, (int)(grid * 0.25));
            int maxTremStep = Math.Min((int)(grid * 1.15), Math.Max(24, division / 6));

            foreach (var pNotesRaw in byPRaw.Values)
            {
                var pNotes = pNotesRaw.OrderBy(x => x.StartTick).ToList();
                var mergedP = new List<MidiNoteRaw>();
                int idxP = 0;
                while (idxP < pNotes.Count)
                {
                    var curN = pNotes[idxP];
                    if (idxP + 1 < pNotes.Count &&
                        curN.DurTick <= maxMicroDur &&
                        (pNotes[idxP + 1].StartTick - (curN.StartTick + curN.DurTick)) is >= 0 and var g && g <= maxMicroGap &&
                        pNotes[idxP + 1].DurTick >= Math.Max((int)(grid * 2.0), curN.DurTick * 3))
                    {
                        var nxtN = pNotes[idxP + 1];
                        int newDur = (nxtN.StartTick + nxtN.DurTick) - curN.StartTick;
                        int? gmDnM = curN.RawDrumNote ?? nxtN.RawDrumNote;
                        IReadOnlyList<PitchBendPoint>? mergedPbCurve = curN.PitchBendCurve;
                        if (nxtN.PitchBendCurve is { Count: > 0 } nxtCurve)
                        {
                            int dtShift = nxtN.StartTick - curN.StartTick;
                            var combined = curN.PitchBendCurve is { Count: > 0 } curCurve
                                ? new List<PitchBendPoint>(curCurve)
                                : new List<PitchBendPoint> { new(0, 0.0) };
                            foreach (var pt in nxtCurve)
                            {
                                var shifted = new PitchBendPoint(pt.DeltaTick + dtShift, pt.Semitones);
                                if (combined[^1].DeltaTick == shifted.DeltaTick)
                                    combined[^1] = shifted;
                                else
                                    combined.Add(shifted);
                            }
                            mergedPbCurve = combined;
                        }
                        pNotes[idxP + 1] = new MidiNoteRaw(
                            curN.StartTick,
                            newDur,
                            curN.Pitch,
                            Math.Max(curN.Velocity, nxtN.Velocity),
                            curN.Program,
                            Math.Max(curN.Cc7, nxtN.Cc7),
                            Math.Max(curN.Cc11, nxtN.Cc11),
                            Math.Max(curN.Cc1, nxtN.Cc1),
                            curN.PitchBend != 0 ? curN.PitchBend : nxtN.PitchBend,
                            gmDnM,
                            mergedPbCurve,
                            Math.Max(curN.PortamentoTime, nxtN.PortamentoTime),
                            curN.PortamentoSourceNote ?? nxtN.PortamentoSourceNote,
                            curN.DrumKit);
                        idxP++;
                        continue;
                    }
                    mergedP.Add(curN);
                    idxP++;
                }

                bool isTimpPitch = isTimpTrk && pNotesRaw.All(n => n.Program == 47);
                if (isBowedStr || isTimpPitch)
                {
                    var finalP = new List<MidiNoteRaw>();
                    idxP = 0;
                    while (idxP < mergedP.Count)
                    {
                        var run = new List<MidiNoteRaw> { mergedP[idxP] };
                        int kP = idxP + 1;
                        while (kP < mergedP.Count)
                        {
                            var prv = run[^1];
                            var nxt = mergedP[kP];
                            int stepTk = nxt.StartTick - prv.StartTick;
                            int gapTk = nxt.StartTick - (prv.StartTick + prv.DurTick);
                            if (prv.DurTick <= maxTremStep &&
                                nxt.DurTick <= maxTremStep &&
                                stepTk > 0 && stepTk <= maxTremStep + Math.Max(2, (int)(grid * 0.35)) &&
                                gapTk >= -5 && gapTk <= Math.Max(2, (int)(grid * 0.5)))
                            {
                                run.Add(nxt);
                                kP++;
                            }
                            else
                            {
                                break;
                            }
                        }

                        if (run.Count >= 4)
                        {
                            if (isBowedStr)
                            {
                                var segStart = run[0];
                                int segMaxV = segStart.Velocity;
                                int segCc7 = segStart.Cc7;
                                int segCc11 = segStart.Cc11;
                                int segPb = segStart.PitchBend;
                                IReadOnlyList<PitchBendPoint>? segPbCurve = segStart.PitchBendCurve;
                                int segPortaTime = segStart.PortamentoTime;
                                int? segPortaSrc = segStart.PortamentoSourceNote;
                                for (int idxRn = 1; idxRn < run.Count; idxRn++)
                                {
                                    var rN = run[idxRn];
                                    var prevRn = run[idxRn - 1];
                                    int spanTk = (prevRn.StartTick + prevRn.DurTick) - segStart.StartTick;
                                    if (spanTk >= (int)(grid * 127.6) ||
                                        (spanTk >= (int)(grid * 8) && Math.Abs(rN.Velocity - segStart.Velocity) >= 15))
                                    {
                                        finalP.Add(new MidiNoteRaw(
                                            segStart.StartTick,
                                            Math.Max((int)grid, spanTk),
                                            segStart.Pitch,
                                            segMaxV,
                                            segStart.Program,
                                            segCc7,
                                            segCc11,
                                            segStart.Cc1,
                                            segPb,
                                            null,
                                            segPbCurve,
                                            segPortaTime,
                                            segPortaSrc));
                                        segStart = rN;
                                        segMaxV = rN.Velocity;
                                        segCc7 = rN.Cc7;
                                        segCc11 = rN.Cc11;
                                        segPb = rN.PitchBend;
                                        segPbCurve = rN.PitchBendCurve;
                                        segPortaTime = rN.PortamentoTime;
                                        segPortaSrc = rN.PortamentoSourceNote;
                                    }
                                    else
                                    {
                                        segMaxV = Math.Max(segMaxV, rN.Velocity);
                                        segCc7 = Math.Max(segCc7, rN.Cc7);
                                        segCc11 = Math.Max(segCc11, rN.Cc11);
                                        if (segPb == 0 && rN.PitchBend != 0)
                                            segPb = rN.PitchBend;
                                        segPbCurve ??= rN.PitchBendCurve;
                                        if (rN.PortamentoTime > segPortaTime)
                                            segPortaTime = rN.PortamentoTime;
                                        segPortaSrc ??= rN.PortamentoSourceNote;
                                    }
                                }
                                var lastN = run[^1];
                                finalP.Add(new MidiNoteRaw(
                                    segStart.StartTick,
                                    Math.Max((int)grid, (lastN.StartTick + lastN.DurTick) - segStart.StartTick),
                                    segStart.Pitch,
                                    segMaxV,
                                    segStart.Program,
                                    segCc7,
                                    segCc11,
                                    segStart.Cc1,
                                    segPb,
                                    null,
                                    segPbCurve,
                                    segPortaTime,
                                    segPortaSrc));
                            }
                            else
                            {
                                int lastStrikeTk = -999999;
                                int lastStrikeV = -100;
                                foreach (var rN in run)
                                {
                                    if ((rN.StartTick - lastStrikeTk) >= (int)(grid * 15.6) || (rN.Velocity - lastStrikeV) >= 18)
                                    {
                                        finalP.Add(rN);
                                        lastStrikeTk = rN.StartTick;
                                        lastStrikeV = rN.Velocity;
                                    }
                                }
                            }
                            idxP = kP;
                        }
                        else
                        {
                            finalP.AddRange(run);
                            idxP = kP;
                        }
                    }
                    mergedP = finalP;
                }

                coalescedTr.AddRange(mergedP);
            }

            coalescedTr = coalescedTr
                .OrderBy(x => x.StartTick)
                .ThenByDescending(x => x.Pitch)
                .ToList();
            bool isTremPadTrk = isBowedStr && tr.Count >= 200 && coalescedTr.Count <= 0.30 * tr.Count;
            var curTr = coalescedTr;

            var nextDistinctStk = new int?[curTr.Count];
            int? nxtDStk = null;
            for (int idxB = curTr.Count - 2; idxB >= 0; idxB--)
            {
                if (curTr[idxB + 1].StartTick > curTr[idxB].StartTick)
                    nxtDStk = curTr[idxB + 1].StartTick;
                nextDistinctStk[idxB] = nxtDStk;
            }

            List<(int Tick, int Pan)>? panEvList = null;
            List<int>? panEvTicks = null;
            bool trkHasPan = false;
            if (trackPan is not null && ti < trackPan.Count)
            {
                panEvList = trackPan[ti].Events;
                trkHasPan = trackPan[ti].HasPan;
                if (panEvList.Count > 0)
                    panEvTicks = panEvList.Select(p => p.Tick).ToList();
            }

            var alignedNotes = new List<QuantizedEvent>();
            for (int idxN = 0; idxN < curTr.Count; idxN++)
            {
                var n = curTr[idxN];
                int notePan = 64;
                if (panEvTicks is not null && panEvList is not null)
                {
                    int idxPan = BisectRight(panEvTicks, n.StartTick) - 1;
                    notePan = panEvList[Math.Max(0, idxPan)].Pan;
                }
                if (n.Program > 119 && !GmPrograms.AllPercProgs.Contains(n.Program))
                    continue;

                int prio = GetProgramPriority(n.Program);
                double adjStk = n.StartTick - trackOffset;
                double rem = floatGrid
                    ? ModDouble(adjStk - minT, grid)
                    : ModDouble(adjStk - minT, intGrid);

                double snappedStk;
                if (floatGrid)
                    snappedStk = adjStk;
                else if (rem <= intGrid / 3)
                    snappedStk = adjStk - rem;
                else if (rem >= intGrid - (intGrid / 3))
                    snappedStk = adjStk + (intGrid - rem);
                else
                    snappedStk = adjStk;

                int r0 = (int)(((snappedStk - minT) / grid) + 0.5);
                int durR = Math.Max(1, (int)((n.DurTick / grid) + 0.5));

                if (nextDistinctStk[idxN] is { } nextRawStk)
                {
                    double nextStk = nextRawStk - trackOffset;
                    double stepTicks = nextStk - adjStk;
                    double gapTicks = nextStk - (adjStk + n.DurTick);
                    if (gapTicks >= 0 && gapTicks <= grid && stepTicks > 0)
                    {
                        double gateRatio = n.DurTick / stepTicks;
                        if (gateRatio >= 0.72 || gapTicks <= Math.Max(2, (int)(grid * 0.33)))
                        {
                            int nextR0 = (int)(((nextStk - minT) / grid) + 0.5);
                            if (nextR0 > r0 && (nextR0 - r0) - durR == 1)
                                durR = nextR0 - r0;
                        }
                    }
                }

                double rawExpr = ComputeRawExpr(n);
                double p98Norm = GmPrograms.AllPercProgs.Contains(n.Program) ? p98Perc : p98Mel;
                double dyn = Math.Max(0.08, Math.Min(1.00, rawExpr / p98Norm));

                int clampedR0 = Math.Max(0, r0);
                var ev = new QuantizedEvent
                {
                    RawStk = adjStk,
                    RawEnd = adjStk + n.DurTick,
                    R0 = clampedR0,
                    R1 = clampedR0 + durR,
                    Pitch = n.Pitch,
                    Vel = n.Velocity,
                    Prog = n.Program,
                    Progs = [n.Program],
                    ProgVels = new Dictionary<int, int> { [n.Program] = n.Velocity },
                    ProgDyns = new Dictionary<int, double> { [n.Program] = dyn },
                    Trk = ti,
                    Prio = prio,
                    Dyn = dyn,
                    Cc1 = n.Cc1,
                    Cc7 = n.Cc7,
                    Cc11 = n.Cc11,
                    Pb = n.PitchBend,
                    PbCurve = n.PitchBendCurve is { Count: > 0 } pbc
                        ? pbc.Select(pt => new PitchBendRowPoint(pt.DeltaTick / grid, pt.Semitones)).ToList()
                        : null,
                    PortaTime = n.PortamentoTime,
                    PortaSourceNote = n.PortamentoSourceNote,
                    Pan = notePan,
                    RawDrumNote = n.RawDrumNote,
                    DrumKit = n.DrumKit,
                    OrigVel = n.Velocity,
                    OrigDyn = dyn,
                    HasExplicitPan = trkHasPan,
                    IsTremPad = isTremPadTrk,
                };
                alignedNotes.Add(ev);
            }

            alignedNotes = alignedNotes
                .OrderBy(x => x.RawStk)
                .ThenByDescending(x => x.Pitch)
                .ToList();

            int maxRollStep = Math.Max(8, (int)(grid * 0.90));
            int idxR = 0;
            while (idxR < alignedNotes.Count)
            {
                var rollGrp = new List<QuantizedEvent> { alignedNotes[idxR] };
                int k = idxR + 1;
                while (k < alignedNotes.Count && rollGrp.Count < 6)
                {
                    var prevE = rollGrp[^1];
                    var curE = alignedNotes[k];
                    double dt = curE.RawStk - prevE.RawStk;
                    int tusStep = GetTempoUsAt(prevE.RawStk);
                    double dtFrames = (dt / Math.Max(1, division)) * (tusStep / 1000000.0) * GmPrograms.PalFps;
                    if (dt >= 1 && dt <= maxRollStep &&
                        dtFrames >= 0.45 && dtFrames <= 5.5 &&
                        curE.Pitch >= prevE.Pitch + 2 &&
                        (Math.Abs(curE.RawEnd - rollGrp[0].RawEnd) <= Math.Max(35, (int)grid / 2) ||
                         prevE.RawEnd >= curE.RawStk + (int)(grid * 1.5)))
                    {
                        rollGrp.Add(curE);
                        k++;
                    }
                    else
                    {
                        break;
                    }
                }

                var topEv = rollGrp[^1];
                int beatR0 = rollGrp[0].R0;
                double beatStk = rollGrp[0].RawStk;
                if (rollGrp.Count >= 3 &&
                    (topEv.Pitch - rollGrp[0].Pitch) >= 5 &&
                    (topEv.R1 - beatR0) >= 4 &&
                    rollGrp.Take(rollGrp.Count - 1).All(e => e.RawEnd >= topEv.RawStk + Math.Max(2, (int)(grid * 0.5))))
                {
                    int tusRoll = GetTempoUsAt(beatStk);
                    double avgDtTicks = (topEv.RawStk - beatStk) / (rollGrp.Count - 1);
                    double avgStepFrames = (avgDtTicks / Math.Max(1, division)) * (tusRoll / 1000000.0) * effFps;
                    int maxRollF = Math.Max(2, Math.Min(16, MusicMath.RoundToInt(0.030 * effFps)));
                    int rollStepF = Math.Max(1, Math.Min(maxRollF, MusicMath.RoundToInt(avgStepFrames)));
                    double halfGrid = floatGrid ? grid / 2.0 : intGrid / 2;
                    bool sharedEnd = rollGrp.Take(rollGrp.Count - 1).All(e => Math.Abs(e.RawEnd - topEv.RawEnd) <= Math.Max(35.0, halfGrid));
                    int maxR1 = rollGrp.Max(e => e.R1);
                    foreach (var e in rollGrp)
                    {
                        e.RawStk = beatStk;
                        e.R0 = beatR0;
                        e.RollStepFrames = rollStepF;
                        e.R1 = sharedEnd ? maxR1 : Math.Max(beatR0 + 2, e.R1);
                    }
                    idxR = k;
                }
                else
                {
                    idxR++;
                }
            }

            alignedNotes = alignedNotes
                .OrderBy(x => x.RawStk)
                .ThenByDescending(x => x.Pitch)
                .ToList();

            int i = 1;
            while (i < alignedNotes.Count)
            {
                var prevEv = alignedNotes[i - 1];
                var curEv = alignedNotes[i];
                double dtTicks = curEv.RawStk - prevEv.RawStk;

                int j = i + 1;
                while (j < alignedNotes.Count && alignedNotes[j].RawStk == curEv.RawStk)
                    j++;

                double pStk = prevEv.RawStk;
                int prevGroupStart = i - 1;
                while (prevGroupStart > 0 && alignedNotes[prevGroupStart - 1].RawStk == pStk)
                    prevGroupStart--;
                int prevPrevIdx = prevGroupStart - 1;

                if (dtTicks >= Math.Max(10.0, grid * 0.45))
                {
                    if (curEv.R0 <= prevEv.R0)
                    {
                        double prevRem = ModDouble(prevEv.RawStk - minT, grid);
                        bool canShiftPrev = prevRem >= grid * 0.5 &&
                                            prevEv.R0 >= 1 &&
                                            (prevPrevIdx < 0 || alignedNotes[prevPrevIdx].R0 < prevEv.R0 - 1);
                        if (canShiftPrev)
                        {
                            for (int kP = prevGroupStart; kP < i; kP++)
                                alignedNotes[kP].R0 -= 1;
                        }
                        else
                        {
                            int newR0 = prevEv.R0 + 1;
                            int curOrigR0 = MusicMath.RoundToInt((curEv.RawStk - minT) / grid);
                            int nextOrigR0 = j < alignedNotes.Count
                                ? MusicMath.RoundToInt((alignedNotes[j].RawStk - minT) / grid)
                                : (newR0 + 1);
                            if (newR0 <= curOrigR0 + 1 && nextOrigR0 > newR0)
                            {
                                for (int kC = i; kC < j; kC++)
                                {
                                    alignedNotes[kC].R0 = newR0;
                                    alignedNotes[kC].R1 = Math.Max(newR0 + 1, alignedNotes[kC].R1);
                                }
                            }
                        }
                    }
                    else if (prevPrevIdx >= 0 &&
                             dtTicks >= 1.35 * grid && dtTicks <= 1.65 * grid &&
                             (prevEv.RawStk - alignedNotes[prevPrevIdx].RawStk) >= 1.35 * grid &&
                             (prevEv.RawStk - alignedNotes[prevPrevIdx].RawStk) <= 1.65 * grid &&
                             (prevEv.R0 - alignedNotes[prevPrevIdx].R0) == 1 &&
                             (curEv.R0 - prevEv.R0) == 1)
                    {
                        int newR0 = alignedNotes[prevPrevIdx].R0 + 3;
                        for (int kC = i; kC < j; kC++)
                        {
                            alignedNotes[kC].R0 = newR0;
                            alignedNotes[kC].R1 = Math.Max(newR0 + 1, alignedNotes[kC].R1);
                        }
                    }
                }
                i = j;
            }

            int simTol = Math.Max(2, Math.Min(20, (int)(grid * 0.42)));
            var byStart = new Dictionary<int, List<QuantizedEvent>>();
            foreach (var ev in alignedNotes)
            {
                if (!byStart.TryGetValue(ev.R0, out var list))
                {
                    list = [];
                    byStart[ev.R0] = list;
                }
                list.Add(ev);
            }

            var dedupAligned = new List<QuantizedEvent>();
            foreach (int sRow in byStart.Keys.OrderBy(x => x))
            {
                var grpR = byStart[sRow];
                if (grpR.Count <= 1)
                {
                    dedupAligned.AddRange(grpR);
                    continue;
                }

                grpR = grpR
                    .OrderBy(x => x.RawStk)
                    .ThenByDescending(x => x.Vel)
                    .ThenByDescending(x => x.Pitch)
                    .ToList();
                var clusters = new List<List<QuantizedEvent>> { new() { grpR[0] } };
                for (int cIdx = 1; cIdx < grpR.Count; cIdx++)
                {
                    var evC = grpR[cIdx];
                    if (evC.RawStk - clusters[^1][0].RawStk < simTol)
                        clusters[^1].Add(evC);
                    else
                        clusters.Add([evC]);
                }

                if (clusters.Count == 1)
                {
                    dedupAligned.AddRange(clusters[0]);
                }
                else
                {
                    var bestCl = clusters[0];
                    var bestKey = (bestCl.Max(x => x.Vel), bestCl.Max(x => x.Pitch), bestCl[0].RawStk);
                    for (int clIdx = 1; clIdx < clusters.Count; clIdx++)
                    {
                        var cl = clusters[clIdx];
                        var key = (cl.Max(x => x.Vel), cl.Max(x => x.Pitch), cl[0].RawStk);
                        if (key.CompareTo(bestKey) > 0)
                        {
                            bestKey = key;
                            bestCl = cl;
                        }
                    }
                    dedupAligned.AddRange(bestCl);
                }
            }
            alignedNotes = dedupAligned;

            byStart.Clear();
            foreach (var ev in alignedNotes)
            {
                if (!byStart.TryGetValue(ev.R0, out var list))
                {
                    list = [];
                    byStart[ev.R0] = list;
                }
                list.Add(ev);
            }

            var sortedStarts = byStart.Keys.OrderBy(x => x).ToList();
            for (int idxS = 0; idxS < sortedStarts.Count; idxS++)
            {
                int sRow = sortedStarts[idxS];
                var grp = byStart[sRow];
                if (idxS + 1 < sortedStarts.Count)
                {
                    int nextS = sortedStarts[idxS + 1];
                    var nextGrp = byStart[nextS];
                    if (grp.Count == 1 && grp[0].R1 > nextS)
                    {
                        int maxNextR1 = nextGrp.Max(ne => ne.R1);
                        bool isPolySustain =
                            (grp[0].R1 >= nextS + 2 && nextGrp.All(ne => Math.Abs(grp[0].Pitch - ne.Pitch) >= 2)) ||
                            (grp[0].R1 >= maxNextR1 + 2);
                        if (!isPolySustain)
                            grp[0].R1 = nextS;
                    }
                }
                quantizedEvents.AddRange(grp);
            }
        }

        if (quantizedEvents.Count == 0)
            return ([], minT, 64);

        // 0. Consolidate Stereo / Echo / Chorus Shadow-Track Clones
        var byTrkInit = GroupMelodicByTrack(quantizedEvents);
        if (byTrkInit.Count >= 3)
        {
            var shadowTrks = new HashSet<int>();
            var trkKeys = byTrkInit.Keys.OrderBy(x => x).ToList();
            var shadowBuckets = new Dictionary<int, Dictionary<(int Pitch, int R0), List<QuantizedEvent>>>();
            foreach (int tK in trkKeys)
            {
                var bMap = new Dictionary<(int, int), List<QuantizedEvent>>();
                foreach (var ed in byTrkInit[tK])
                {
                    var key = (ed.Pitch, ed.R0);
                    if (!bMap.TryGetValue(key, out var list))
                    {
                        list = [];
                        bMap[key] = list;
                    }
                    list.Add(ed);
                }
                shadowBuckets[tK] = bMap;
            }

            foreach (int tSub in trkKeys)
            {
                if (shadowTrks.Contains(tSub))
                    continue;
                var evsSub = byTrkInit[tSub];
                double avgDynSub = evsSub.Average(e => e.Dyn);
                foreach (int tDom in trkKeys)
                {
                    if (tDom == tSub || shadowTrks.Contains(tDom))
                        continue;
                    var evsDom = byTrkInit[tDom];
                    if (evsSub[0].Prog != evsDom[0].Prog)
                        continue;
                    if (evsSub.Count < 0.70 * evsDom.Count || evsSub.Count > 1.15 * evsDom.Count)
                        continue;
                    double avgDynDom = evsDom.Average(e => e.Dyn);
                    if (avgDynDom < avgDynSub || (avgDynDom == avgDynSub && -tDom < -tSub))
                        continue;

                    var domB = shadowBuckets[tDom];
                    int matchedU = 0;
                    foreach (var es in evsSub)
                    {
                        if (domB.ContainsKey((es.Pitch, es.R0)) ||
                            domB.ContainsKey((es.Pitch, es.R0 - 1)) ||
                            domB.ContainsKey((es.Pitch, es.R0 + 1)))
                        {
                            matchedU++;
                        }
                    }

                    if (matchedU >= 0.80 * evsSub.Count)
                    {
                        shadowTrks.Add(tSub);
                        bool addedToDom = false;
                        foreach (var es in evsSub)
                        {
                            QuantizedEvent? matchedEd = null;
                            foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                            {
                                if (domB.TryGetValue((es.Pitch, es.R0 + rOff), out var candsEd) && candsEd.Count > 0)
                                {
                                    matchedEd = candsEd[0];
                                    break;
                                }
                            }
                            if (matchedEd is not null)
                            {
                                bool sameProgShadow = matchedEd.Prog == es.Prog && matchedEd.R0 == es.R0;
                                double edOrigDyn = matchedEd.OrigDyn ?? matchedEd.Dyn;
                                double esOrigDyn = es.OrigDyn ?? es.Dyn;
                                matchedEd.Dyn = sameProgShadow
                                    ? CombineUnisonEnergy(matchedEd.Dyn, es.Dyn)
                                    : Math.Max(matchedEd.Dyn, es.Dyn);
                                matchedEd.OrigDyn = sameProgShadow
                                    ? CombineUnisonEnergy(edOrigDyn, esOrigDyn)
                                    : Math.Max(edOrigDyn, esOrigDyn);
                                if (sameProgShadow)
                                    matchedEd.UnisonLayerCount += Math.Max(1, es.UnisonLayerCount);
                                foreach (var (pK, vK) in es.ProgVels)
                                    matchedEd.ProgVels[pK] = Math.Max(matchedEd.ProgVels.GetValueOrDefault(pK, 0), vK);
                                foreach (var (pK, dK) in es.ProgDyns)
                                {
                                    matchedEd.ProgDyns[pK] = sameProgShadow && matchedEd.ProgDyns.TryGetValue(pK, out double exD)
                                        ? CombineUnisonEnergy(exD, dK)
                                        : Math.Max(matchedEd.ProgDyns.GetValueOrDefault(pK, 0.0), dK);
                                }
                            }
                            else
                            {
                                var esCopy = es.Clone();
                                esCopy.Trk = tDom;
                                esCopy.FromShadow = true;
                                evsDom.Add(esCopy);
                                quantizedEvents.Add(esCopy);
                                addedToDom = true;
                            }
                        }
                        evsDom.Sort((a, b) =>
                        {
                            int c = a.R0.CompareTo(b.R0);
                            return c != 0 ? c : b.Pitch.CompareTo(a.Pitch);
                        });
                        if (addedToDom)
                        {
                            for (int idxD = 0; idxD < evsDom.Count - 1; idxD++)
                            {
                                if (evsDom[idxD].FromShadow &&
                                    evsDom[idxD].R1 > evsDom[idxD + 1].R0 && evsDom[idxD + 1].R0 > evsDom[idxD].R0)
                                {
                                    evsDom[idxD].R1 = evsDom[idxD + 1].R0;
                                }
                            }
                            foreach (var ed in evsDom)
                                ed.FromShadow = false;
                            var newB = new Dictionary<(int, int), List<QuantizedEvent>>();
                            foreach (var ed in evsDom)
                            {
                                var key = (ed.Pitch, ed.R0);
                                if (!newB.TryGetValue(key, out var list))
                                {
                                    list = [];
                                    newB[key] = list;
                                }
                                list.Add(ed);
                            }
                            shadowBuckets[tDom] = newB;
                        }
                        break;
                    }
                }
            }

            if (shadowTrks.Count > 0)
                quantizedEvents = quantizedEvents.Where(ev => !shadowTrks.Contains(ev.Trk)).ToList();
        }

        // Consolidate homorhythmic unison/octave orchestral section pairs
        var byTrkSec = GroupMelodicByTrack(quantizedEvents);
        if (byTrkSec.Count >= 5)
        {
            var mergedSecShadows = new HashSet<int>();
            var secKeys = byTrkSec.Keys.OrderBy(x => x).ToList();
            var secBuckets = new Dictionary<int, Dictionary<(int Pitch, int R0), List<(int Idx, QuantizedEvent Ev)>>>();
            foreach (int tK in secKeys)
            {
                var bMap = new Dictionary<(int, int), List<(int, QuantizedEvent)>>();
                var listK = byTrkSec[tK];
                for (int idxE = 0; idxE < listK.Count; idxE++)
                {
                    var eS = listK[idxE];
                    var key = (eS.Pitch, eS.R0);
                    if (!bMap.TryGetValue(key, out var list))
                    {
                        list = [];
                        bMap[key] = list;
                    }
                    list.Add((idxE, eS));
                }
                secBuckets[tK] = bMap;
            }

            foreach (int tA in secKeys)
            {
                if (mergedSecShadows.Contains(tA))
                    continue;
                var evsA = byTrkSec[tA];
                double avgA = evsA.Average(e => e.Pitch);
                foreach (int tB in secKeys)
                {
                    if (tB == tA || mergedSecShadows.Contains(tB))
                        continue;
                    var evsB = byTrkSec[tB];
                    if (evsA[0].Prog != evsB[0].Prog)
                        continue;
                    if (evsB.Count < 0.70 * evsA.Count || evsB.Count > 1.35 * evsA.Count)
                        continue;
                    double avgB = evsB.Average(e => e.Pitch);
                    if (avgA < avgB)
                        continue;

                    var bMapB = secBuckets[tB];
                    int matchedAb = 0;
                    int octAb = 0;
                    foreach (var ea in evsA)
                    {
                        int durA = ea.DurRows;
                        QuantizedEvent? foundEb = null;
                        foreach (int sh in (ReadOnlySpan<int>)[0, 12, 24])
                        {
                            foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                            {
                                if (bMapB.TryGetValue((ea.Pitch - sh, ea.R0 + rOff), out var list))
                                {
                                    foreach (var (_, eb) in list)
                                    {
                                        if (Math.Abs(durA - eb.DurRows) <= 2)
                                        {
                                            foundEb = eb;
                                            break;
                                        }
                                    }
                                }
                                if (foundEb is not null) break;
                            }
                            if (foundEb is not null) break;
                        }
                        if (foundEb is not null)
                        {
                            matchedAb++;
                            if ((ea.Pitch - foundEb.Pitch) is 12 or 24)
                                octAb++;
                        }
                    }

                    int minCount = Math.Min(evsA.Count, evsB.Count);
                    if (matchedAb >= 0.78 * minCount && octAb >= 0.20 * minCount)
                    {
                        if ((avgB < 45.0 && avgA <= 56.0) || (avgB >= 58.0 && avgA <= 82.0))
                        {
                            mergedSecShadows.Add(tB);
                            var aMapA = secBuckets[tA];
                            var matchedEaIdxs = new HashSet<int>();
                            foreach (var eb in evsB)
                            {
                                int? matchedIdx = null;
                                QuantizedEvent? matchedEa = null;
                                foreach (int sh in (ReadOnlySpan<int>)[0, 12, 24])
                                {
                                    foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                                    {
                                        if (aMapA.TryGetValue((eb.Pitch + sh, eb.R0 + rOff), out var list))
                                        {
                                            foreach (var (idxEa, ea) in list)
                                            {
                                                if (!matchedEaIdxs.Contains(idxEa))
                                                {
                                                    matchedIdx = idxEa;
                                                    matchedEa = ea;
                                                    break;
                                                }
                                            }
                                        }
                                        if (matchedEa is not null) break;
                                    }
                                    if (matchedEa is not null) break;
                                }
                                if (matchedEa is not null && matchedIdx is { } mIdx)
                                {
                                    matchedEaIdxs.Add(mIdx);
                                    bool sameProgShadow = matchedEa.Prog == eb.Prog;
                                    double eaOrigDyn = matchedEa.OrigDyn ?? matchedEa.Dyn;
                                    double ebOrigDyn = eb.OrigDyn ?? eb.Dyn;
                                    matchedEa.Dyn = sameProgShadow
                                        ? CombineUnisonEnergy(matchedEa.Dyn, eb.Dyn)
                                        : Math.Max(matchedEa.Dyn, eb.Dyn);
                                    matchedEa.OrigDyn = sameProgShadow
                                        ? CombineUnisonEnergy(eaOrigDyn, ebOrigDyn)
                                        : Math.Max(eaOrigDyn, ebOrigDyn);
                                    if (sameProgShadow && matchedEa.R0 == eb.R0)
                                        matchedEa.UnisonLayerCount += Math.Max(1, eb.UnisonLayerCount);
                                    matchedEa.Vel = Math.Max(matchedEa.Vel, eb.Vel);
                                    matchedEa.Progs.UnionWith(eb.Progs);
                                    foreach (var (pK, vK) in eb.ProgVels)
                                        matchedEa.ProgVels[pK] = Math.Max(matchedEa.ProgVels.GetValueOrDefault(pK, 0), vK);
                                    foreach (var (pK, dK) in eb.ProgDyns)
                                    {
                                        matchedEa.ProgDyns[pK] = sameProgShadow && matchedEa.ProgDyns.TryGetValue(pK, out double exD)
                                            ? CombineUnisonEnergy(exD, dK)
                                            : Math.Max(matchedEa.ProgDyns.GetValueOrDefault(pK, 0.0), dK);
                                    }
                                    if (avgB < 45.0)
                                        matchedEa.Pitch = eb.Pitch;
                                }
                            }
                            foreach (var ea in evsA)
                            {
                                if (ea.Pitch > 89)
                                    ea.Pitch -= 12;
                            }
                            var newAMap = new Dictionary<(int, int), List<(int, QuantizedEvent)>>();
                            for (int idxE = 0; idxE < evsA.Count; idxE++)
                            {
                                var eS = evsA[idxE];
                                var key = (eS.Pitch, eS.R0);
                                if (!newAMap.TryGetValue(key, out var list))
                                {
                                    list = [];
                                    newAMap[key] = list;
                                }
                                list.Add((idxE, eS));
                            }
                            secBuckets[tA] = newAMap;
                            break;
                        }
                    }
                }
            }

            if (mergedSecShadows.Count > 0)
                quantizedEvents = quantizedEvents.Where(ev => !mergedSecShadows.Contains(ev.Trk)).ToList();
        }

        // Consolidate parallel octave-registration doublings
        var byTrkEvs = GroupMelodicByTrack(quantizedEvents);
        var octaveDoubleTrks = new Dictionary<int, int>();
        var octaveDoubleShifts = new Dictionary<int, int>();
        var partialDoubleTrks = new Dictionary<int, (int Partner, int Shift)>();
        var octBuckets = new Dictionary<int, Dictionary<(int Pitch, int R0), List<QuantizedEvent>>>();
        foreach (var (tK, evsK) in byTrkEvs)
        {
            var bMap = new Dictionary<(int, int), List<QuantizedEvent>>();
            foreach (var eK in evsK)
            {
                var key = (eK.Pitch, eK.R0);
                if (!bMap.TryGetValue(key, out var list))
                {
                    list = [];
                    bMap[key] = list;
                }
                list.Add(eK);
            }
            octBuckets[tK] = bMap;
        }

        int maxVoices = Math.Max(3, numSids * 3);
        var polyDiff = new Dictionary<int, int>();
        foreach (var ev in quantizedEvents)
        {
            if (!GmPrograms.AllPercProgs.Contains(ev.Prog))
            {
                int r0 = ev.R0;
                int r1 = Math.Max(r0 + 1, ev.R1);
                polyDiff[r0] = polyDiff.GetValueOrDefault(r0, 0) + 1;
                polyDiff[r1] = polyDiff.GetValueOrDefault(r1, 0) - 1;
            }
        }
        int curP = 0;
        var polyVals = new List<int>();
        foreach (int rk in polyDiff.Keys.OrderBy(x => x))
        {
            curP += polyDiff[rk];
            if (curP > 0)
                polyVals.Add(curP);
        }
        polyVals.Sort();
        int p90Poly = polyVals.Count > 0 ? polyVals[(int)(0.90 * (polyVals.Count - 1))] : 0;
        bool needCrossInstOctFold = p90Poly > maxVoices;

        if (byTrkEvs.Count >= 2)
        {
            var avgPitchByTrk = byTrkEvs.ToDictionary(kv => kv.Key, kv => kv.Value.Average(e => e.Pitch));
            var avgPolyByTrk = byTrkEvs.ToDictionary(
                kv => kv.Key,
                kv =>
                {
                    int distinctOnsets = kv.Value.Select(e => e.R0).Distinct().Count();
                    return distinctOnsets > 0 ? kv.Value.Count / (double)distinctOnsets : 1.0;
                });
            foreach (var (tHi, evsHi) in byTrkEvs)
            {
                double avgHi = avgPitchByTrk[tHi];
                if (avgHi < 74)
                    continue;
                int? bestLo = null;
                int bestCnt = 0;
                int bestShift = 12;
                foreach (int tLo in byTrkEvs.Keys)
                {
                    if (tLo == tHi || avgPitchByTrk[tLo] < 56.0)
                        continue;
                    bool sameProg = evsHi[0].Prog == byTrkEvs[tLo][0].Prog;
                    if (!needCrossInstOctFold && !sameProg)
                        continue;
                    // Do not absorb a distinct melodic line into a polyphonic chord-strum accompaniment
                    // track (triad+ density per onset) purely because chord tones fall 1-2 octaves below.
                    if (!sameProg && avgPolyByTrk[tLo] >= 3.0)
                        continue;

                    var loB = octBuckets[tLo];
                    int cntLo = 0;
                    var shiftsLo = new List<int>();
                    foreach (var eh in evsHi)
                    {
                        int durHi = eh.DurRows;
                        int? matchedSh = null;
                        foreach (int sh in (ReadOnlySpan<int>)[12, 24])
                        {
                            foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                            {
                                if (loB.TryGetValue((eh.Pitch - sh, eh.R0 + rOff), out var list))
                                {
                                    foreach (var el in list)
                                    {
                                        if (Math.Abs(durHi - el.DurRows) <= 2)
                                        {
                                            matchedSh = sh;
                                            break;
                                        }
                                    }
                                }
                                if (matchedSh is not null) break;
                            }
                            if (matchedSh is not null) break;
                        }
                        if (matchedSh is { } mSh)
                        {
                            cntLo++;
                            shiftsLo.Add(mSh);
                        }
                    }

                    if (cntLo > bestCnt && shiftsLo.Count > 0)
                    {
                        bestCnt = cntLo;
                        bestLo = tLo;
                        bestShift = MostCommon(shiftsLo);
                    }
                }

                if (bestLo is { } bLo && bestCnt >= 0.70 * evsHi.Count)
                {
                    octaveDoubleTrks[tHi] = bLo;
                    octaveDoubleShifts[tHi] = bestShift;
                }
                else if (bestLo is { } bLo2 && avgHi >= 80.0 && bestCnt >= 0.45 * evsHi.Count)
                {
                    partialDoubleTrks[tHi] = (bLo2, bestShift);
                }
            }
        }

        if (octaveDoubleTrks.Count > 0)
        {
            var resolvedOctTrks = new Dictionary<int, int>();
            var resolvedOctShifts = new Dictionary<int, int>();
            foreach (int tHi in octaveDoubleTrks.Keys.ToList())
            {
                int cur = octaveDoubleTrks[tHi];
                int accShift = octaveDoubleShifts.GetValueOrDefault(tHi, 12);
                var seen = new HashSet<int> { tHi };
                while (octaveDoubleTrks.TryGetValue(cur, out int nextCur) && !seen.Contains(cur))
                {
                    seen.Add(cur);
                    accShift += octaveDoubleShifts.GetValueOrDefault(cur, 12);
                    cur = nextCur;
                }
                if (!seen.Contains(cur))
                {
                    resolvedOctTrks[tHi] = cur;
                    resolvedOctShifts[tHi] = accShift;
                }
            }
            octaveDoubleTrks = resolvedOctTrks;
            foreach (int tHi in partialDoubleTrks.Keys.ToList())
            {
                var (partnerLo, shiftSemi) = partialDoubleTrks[tHi];
                if (octaveDoubleTrks.TryGetValue(partnerLo, out int finalPartner))
                {
                    partialDoubleTrks[tHi] = (
                        finalPartner,
                        shiftSemi + resolvedOctShifts.GetValueOrDefault(partnerLo, 12));
                }
            }
        }

        if (octaveDoubleTrks.Count > 0 || partialDoubleTrks.Count > 0)
        {
            var nonOctLongByR0 = new HashSet<int>();
            foreach (var cand in quantizedEvents)
            {
                if (!octaveDoubleTrks.ContainsKey(cand.Trk) &&
                    !GmPrograms.AllPercProgs.Contains(cand.Prog) &&
                    cand.DurRows >= 8 &&
                    cand.Pitch >= 60)
                {
                    nonOctLongByR0.Add(cand.R0);
                }
            }

            var foldedEvents = new List<QuantizedEvent>();
            var targetTrkProgs = new Dictionary<int, HashSet<int>>();
            foreach (var evItem in quantizedEvents)
            {
                var ev = evItem;
                if (octaveDoubleTrks.TryGetValue(ev.Trk, out int partnerLo))
                {
                    var loB = octBuckets.GetValueOrDefault(partnerLo);
                    QuantizedEvent? matchedLo = FindOctaveMatch(loB, ev);
                    if (matchedLo is not null)
                    {
                        MergeMatchedOctave(matchedLo, ev, byTrkEvs, targetTrkProgs);
                        continue;
                    }
                    if (ev.DurRows >= 12 && !HasNearbyR0(nonOctLongByR0, ev.R0))
                    {
                        ev = ev.Clone();
                        ev.Pitch -= 12;
                    }
                    else
                    {
                        continue;
                    }
                }
                else if (partialDoubleTrks.TryGetValue(ev.Trk, out var partInfo))
                {
                    var loB = octBuckets.GetValueOrDefault(partInfo.Partner);
                    QuantizedEvent? matchedLo = FindOctaveMatch(loB, ev);
                    if (matchedLo is not null)
                    {
                        MergeMatchedOctave(matchedLo, ev, byTrkEvs, targetTrkProgs);
                        continue;
                    }
                    ev = ev.Clone();
                    ev.Pitch -= partInfo.Shift;
                }
                foldedEvents.Add(ev);
            }

            if (targetTrkProgs.Count > 0)
            {
                foreach (var ev in foldedEvents)
                {
                    if (targetTrkProgs.TryGetValue(ev.Trk, out var progs) && !GmPrograms.AllPercProgs.Contains(ev.Prog))
                        ev.Progs.UnionWith(progs);
                }
            }
            quantizedEvents = foldedEvents;
        }

        // Re-voice bass-program tracks exported in soprano register
        var byTrkPost = GroupMelodicByTrack(quantizedEvents);
        if (byTrkPost.Count >= 2)
        {
            foreach (var (tB, evsB) in byTrkPost)
            {
                if (evsB.All(e => GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.BassLute.Contains(e.Prog) || GmPrograms.Dulzian.Contains(e.Prog)))
                {
                    double avgB = evsB.Average(e => e.Pitch);
                    if (avgB >= 66.0 && byTrkPost.Any(kv => kv.Key != tB && Math.Abs(kv.Value.Average(e => e.Pitch) - avgB) <= 5.0))
                    {
                        foreach (var e in evsB)
                            e.Pitch -= 12;
                    }
                }
            }
        }

        foreach (var ev in quantizedEvents)
        {
            if (!GmPrograms.AllPercProgs.Contains(ev.Prog) && ev.Pitch < 36)
                ev.Pitch += 12;
        }

        var byTrkAvgP = byTrkPost
            .Where(kv => kv.Value.Count > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Average(e => (double)e.Pitch));

        void MergeDedupEv(QuantizedEvent ex, QuantizedEvent ev, bool isP)
        {
            bool crossTrackDiff = !isP && ex.Trk != ev.Trk;
            bool sameProgUnison = crossTrackDiff && ex.Prog == ev.Prog;
            ex.R1 = Math.Max(ex.R1, ev.R1);
            bool evTremPad = ev.IsTremPad;
            bool exTremPad = ex.IsTremPad;
            bool evHigherVoice = crossTrackDiff && !evTremPad &&
                                 byTrkAvgP.GetValueOrDefault(ev.Trk, 0.0) > byTrkAvgP.GetValueOrDefault(ex.Trk, 0.0) + 1.0;
            bool exHigherVoice = crossTrackDiff && !exTremPad &&
                                 byTrkAvgP.GetValueOrDefault(ex.Trk, 0.0) > byTrkAvgP.GetValueOrDefault(ev.Trk, 0.0) + 1.0;
            bool strictlyHigherPrio = ev.Prio > ex.Prio;
            bool evWins = strictlyHigherPrio ||
                          (ev.Prio == ex.Prio && (evHigherVoice || (ev.Dyn > ex.Dyn && !exHigherVoice)));

            if (evWins)
            {
                ex.Prio = ev.Prio;
                ex.Prog = ev.Prog;
                ex.Trk = ev.Trk;
                ex.Cc7 = ev.Cc7;
                ex.Cc11 = ev.Cc11;
            }
            if (!isP)
                ex.Progs.UnionWith(ev.Progs);
            int evOrigVel = ev.OrigVel ?? ev.Vel;
            int exOrigVel = ex.OrigVel ?? ex.Vel;
            ex.Vel = Math.Max(ex.Vel, ev.Vel);
            ex.OrigVel = Math.Max(exOrigVel, evOrigVel);

            double evOrigDyn = ev.OrigDyn ?? ev.Dyn;
            double exOrigDyn = ex.OrigDyn ?? ex.Dyn;
            ex.Dyn = sameProgUnison
                ? CombineUnisonEnergy(ex.Dyn, ev.Dyn)
                : Math.Max(ex.Dyn, ev.Dyn);
            ex.OrigDyn = sameProgUnison
                ? CombineUnisonEnergy(exOrigDyn, evOrigDyn)
                : Math.Max(exOrigDyn, evOrigDyn);
            if (sameProgUnison && ex.R0 == ev.R0)
                ex.UnisonLayerCount += Math.Max(1, ev.UnisonLayerCount);

            ex.Cc1 = Math.Max(ex.Cc1, ev.Cc1);
            if (ex.Pb == 0 && ev.Pb != 0)
                ex.Pb = ev.Pb;
            ex.PbCurve ??= ev.PbCurve;
            ex.PortaTime = Math.Max(ex.PortaTime, ev.PortaTime);
            ex.PortaSourceNote ??= ev.PortaSourceNote;
            if (!evTremPad)
                ex.IsTremPad = false;

            if (ev.PrefCh is not null && (ex.PrefCh is null || evWins))
                ex.PrefCh = ev.PrefCh;
            if (ev.LockCh is not null && (ex.LockCh is null || evWins))
                ex.LockCh = ev.LockCh;
            if (ev.PadChordIvs is not null && (ex.PadChordIvs is null || evWins))
                ex.PadChordIvs = [.. ev.PadChordIvs];

            if (ev.RollStepFrames is not null && (ex.RollStepFrames is null || evWins))
                ex.RollStepFrames = ev.RollStepFrames;
            if (ev.IsSynthAccompany)
                ex.IsSynthAccompany = true;
            if (ev.IsCodaSynth)
                ex.IsCodaSynth = true;
            if (ev.IsDrum)
                ex.IsDrum = true;
            foreach (var (pK, vK) in ev.ProgVels)
                ex.ProgVels[pK] = Math.Max(ex.ProgVels.GetValueOrDefault(pK, 0), vK);
            foreach (var (pK, dK) in ev.ProgDyns)
            {
                ex.ProgDyns[pK] = sameProgUnison && ex.ProgDyns.TryGetValue(pK, out double exD)
                    ? CombineUnisonEnergy(exD, dK)
                    : Math.Max(ex.ProgDyns.GetValueOrDefault(pK, 0.0), dK);
            }
        }

        var dedupDiff = new Dictionary<int, int>();
        foreach (var ev in quantizedEvents)
        {
            if (!GmPrograms.AllPercProgs.Contains(ev.Prog))
            {
                int r0 = ev.R0;
                int r1 = Math.Max(r0 + 1, ev.R1);
                dedupDiff[r0] = dedupDiff.GetValueOrDefault(r0, 0) + 1;
                dedupDiff[r1] = dedupDiff.GetValueOrDefault(r1, 0) - 1;
            }
        }
        var activeMelAtR0 = new Dictionary<int, int>();
        int curDp = 0;
        foreach (int rk in dedupDiff.Keys.OrderBy(x => x))
        {
            curDp += dedupDiff[rk];
            activeMelAtR0[rk] = curDp;
        }

        var earlyDedup = new Dictionary<(int Tier, int R0, int Pitch, int Trk, int Prog, bool IsP), QuantizedEvent>();
        var insertionValues = new List<QuantizedEvent>();
        foreach (var ev in quantizedEvents.OrderBy(x => x.R0).ThenByDescending(x => x.Prio).ThenByDescending(x => x.Pitch))
        {
            bool isP = GmPrograms.AllPercProgs.Contains(ev.Prog);
            bool rowOverCap = !isP && activeMelAtR0.GetValueOrDefault(ev.R0, 0) > maxVoices;
            int progK = (isP || !rowOverCap) ? ev.Prog : 0;
            var k = (0, ev.R0, ev.Pitch, 0, progK, isP);
            var kPrev = (0, ev.R0 - 1, ev.Pitch, 0, progK, isP);

            bool hasK = earlyDedup.TryGetValue(k, out var exK);
            bool hasKPrev = !hasK && !isP && earlyDedup.TryGetValue(kPrev, out var exKPrev);
            bool usePrev = hasKPrev &&
                           ev.DurRows >= 3 &&
                           Math.Abs(ev.R1 - earlyDedup[kPrev].R1) <= 2 &&
                           Math.Abs(ev.RawStk - earlyDedup[kPrev].RawStk) <= grid * 0.6;

            if (!hasK && !usePrev)
            {
                var clone = ev.Clone();
                earlyDedup[k] = clone;
                insertionValues.Add(clone);
            }
            else
            {
                var ex = hasK ? exK! : earlyDedup[kPrev];
                if (Math.Abs(ev.R1 - ex.R1) <= 2 || ev.Trk == ex.Trk)
                {
                    bool keepPure = !isP && numSids >= 2 && !needCrossInstOctFold && ev.Prog != ex.Prog;
                    MergeDedupEv(ex, ev, isP);
                    if (keepPure)
                        ex.Progs = [ex.Prog];
                }
                else
                {
                    var altK = (1, ev.R0, ev.Pitch, 0, progK, isP);
                    if (!earlyDedup.TryGetValue(altK, out var exAlt))
                    {
                        var clone = ev.Clone();
                        earlyDedup[altK] = clone;
                        insertionValues.Add(clone);
                    }
                    else if (Math.Abs(ev.R1 - exAlt.R1) <= 2 || ev.Trk == exAlt.Trk)
                    {
                        bool keepPure = !isP && numSids >= 2 && !needCrossInstOctFold && ev.Prog != exAlt.Prog;
                        MergeDedupEv(exAlt, ev, isP);
                        if (keepPure)
                            exAlt.Progs = [exAlt.Prog];
                    }
                    else
                    {
                        var altTrkK = (2, ev.R0, ev.Pitch, ev.Trk, progK, isP);
                        if (!earlyDedup.ContainsKey(altTrkK))
                        {
                            var clone = ev.Clone();
                            earlyDedup[altTrkK] = clone;
                            insertionValues.Add(clone);
                        }
                        else
                        {
                            var clone = ev.Clone();
                            earlyDedup[altTrkK] = clone;
                            insertionValues.Add(clone);
                        }
                    }
                }
            }
        }

        quantizedEvents = insertionValues
            .OrderBy(x => x.R0)
            .ThenByDescending(x => x.Prio)
            .ThenByDescending(x => x.Pitch)
            .ToList();

        foreach (var ev in quantizedEvents)
        {
            if (GmPrograms.AllPercProgs.Contains(ev.Prog))
            {
                int maxLen = (GmPrograms.Timpani.Contains(ev.Prog) ||
                              GmPrograms.HighBells.Contains(ev.Prog) ||
                              ev.Prog == GmPrograms.PercCymbal) ? 2 : 1;
                ev.R1 = Math.Min(ev.R1, ev.R0 + maxLen);
            }
        }

        int maxRow = quantizedEvents.Max(ev => ev.R1) + 2;
        return (quantizedEvents, minT, maxRow);
    }

    private static int GetProgramPriority(int prog)
    {
        if ((GmPrograms.Flutes.Contains(prog) || GmPrograms.Violins.Contains(prog) ||
             GmPrograms.Shawms.Contains(prog) || GmPrograms.Cornetts.Contains(prog) ||
             GmPrograms.Bagpipes.Contains(prog) || GmPrograms.Choirs.Contains(prog) ||
             GmPrograms.Organs.Contains(prog) || GmPrograms.Krummhorn.Contains(prog) ||
             GmPrograms.Bells.Contains(prog) || GmPrograms.Chalumeau.Contains(prog) ||
             GmPrograms.Accordion.Contains(prog) || GmPrograms.Ocarina.Contains(prog) ||
             GmPrograms.HurdyGurdy.Contains(prog)) &&
            prog is not (48 or 49 or 50 or 51))
            return 10;

        if (GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog) ||
            GmPrograms.Dulzian.Contains(prog) || GmPrograms.Sackbuts.Contains(prog) ||
            GmPrograms.Timpani.Contains(prog) || GmPrograms.BassLute.Contains(prog) ||
            prog is 48 or 49 or 50 or 51)
            return 7;

        if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) ||
            GmPrograms.Virginal.Contains(prog) || GmPrograms.Pianos.Contains(prog) ||
            GmPrograms.Honky.Contains(prog) || GmPrograms.Dulcimer.Contains(prog) ||
            GmPrograms.Psaltery.Contains(prog) || GmPrograms.Pizzicato.Contains(prog))
            return 6;

        if (GmPrograms.Tambourine.Contains(prog) || GmPrograms.Woodblock.Contains(prog) ||
            GmPrograms.Shaker.Contains(prog) || GmPrograms.HighBells.Contains(prog))
            return 5;

        return 4;
    }

    private static Dictionary<int, List<QuantizedEvent>> GroupMelodicByTrack(List<QuantizedEvent> events)
    {
        var dict = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var ev in events)
        {
            if (GmPrograms.AllPercProgs.Contains(ev.Prog))
                continue;
            if (!dict.TryGetValue(ev.Trk, out var list))
            {
                list = [];
                dict[ev.Trk] = list;
            }
            list.Add(ev);
        }
        return dict;
    }

    private static QuantizedEvent? FindOctaveMatch(
        Dictionary<(int Pitch, int R0), List<QuantizedEvent>>? loB,
        QuantizedEvent ev)
    {
        if (loB is null)
            return null;
        foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1, -2, 2])
        {
            foreach (int sh in (ReadOnlySpan<int>)[0, 12, 24, 36])
            {
                if (loB.TryGetValue((ev.Pitch - sh, ev.R0 + rOff), out var candsLo) && candsLo.Count > 0)
                    return candsLo[0];
            }
        }
        return null;
    }

    private static double CombineUnisonEnergy(double a, double b) =>
        Math.Min(1.0, Math.Sqrt((a * a) + (b * b)));

    private static void MergeMatchedOctave(
        QuantizedEvent matchedLo,
        QuantizedEvent ev,
        Dictionary<int, List<QuantizedEvent>> byTrkEvs,
        Dictionary<int, HashSet<int>> targetTrkProgs)
    {
        bool sameProgOct = matchedLo.Prog == ev.Prog;
        double loOrigDyn = matchedLo.OrigDyn ?? matchedLo.Dyn;
        double evOrigDyn = ev.OrigDyn ?? ev.Dyn;
        matchedLo.Progs.UnionWith(ev.Progs);
        matchedLo.Dyn = sameProgOct
            ? CombineUnisonEnergy(matchedLo.Dyn, ev.Dyn)
            : Math.Max(matchedLo.Dyn, ev.Dyn);
        matchedLo.OrigDyn = sameProgOct
            ? CombineUnisonEnergy(loOrigDyn, evOrigDyn)
            : Math.Max(loOrigDyn, evOrigDyn);
        if (sameProgOct && matchedLo.R0 == ev.R0)
            matchedLo.UnisonLayerCount += Math.Max(1, ev.UnisonLayerCount);
        foreach (var (pK, vK) in ev.ProgVels)
            matchedLo.ProgVels[pK] = Math.Max(matchedLo.ProgVels.GetValueOrDefault(pK, 0), vK);
        foreach (var (pK, dK) in ev.ProgDyns)
        {
            matchedLo.ProgDyns[pK] = sameProgOct && matchedLo.ProgDyns.TryGetValue(pK, out double exD)
                ? CombineUnisonEnergy(exD, dK)
                : Math.Max(matchedLo.ProgDyns.GetValueOrDefault(pK, 0.0), dK);
        }

        int evCount = byTrkEvs.TryGetValue(ev.Trk, out var evList) ? evList.Count : 0;
        int matchedCount = byTrkEvs.TryGetValue(matchedLo.Trk, out var mList) ? mList.Count : 0;
        if (evCount >= 0.65 * matchedCount)
        {
            if (!targetTrkProgs.TryGetValue(matchedLo.Trk, out var progs))
            {
                progs = [];
                targetTrkProgs[matchedLo.Trk] = progs;
            }
            progs.UnionWith(ev.Progs);
        }
    }

    private static bool HasNearbyR0(HashSet<int> set, int r0)
    {
        for (int rOff = -2; rOff <= 2; rOff++)
        {
            if (set.Contains(r0 + rOff))
                return true;
        }
        return false;
    }

    private static double ModDouble(double a, double m)
    {
        double r = a % m;
        return r < 0 ? r + m : r;
    }
}
