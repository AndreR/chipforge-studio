namespace ChipForge.Core;

public static partial class MidiParser
{
    public static double DetectOptimalGrid(
        IReadOnlyList<IReadOnlyList<MidiNoteRaw>> tracks,
        int division,
        double mainBpm,
        int multispeed = 1,
        int? maxRows = null) =>
        DetectOptimalGrid(tracks, division, mainBpm, multispeed, maxRows, out _);

    public static double DetectOptimalGrid(
        IReadOnlyList<IReadOnlyList<MidiNoteRaw>> tracks,
        int division,
        double mainBpm,
        int multispeed,
        int? maxRows,
        out bool isFloatGrid)
    {
        int effMaxRows = maxRows is not null ? Math.Max(2800, maxRows.Value) : 2800;
        int grid4th = Math.Max(1, division);
        int grid8th = Math.Max(1, division / 2);
        int gridTriplet = Math.Max(1, division / 6);
        int grid16th = Math.Max(1, division / 4);
        int grid32nd = Math.Max(1, division / 8);

        var allNotes = tracks
            .SelectMany(tr => tr)
            .Where(n => n.Program < 115 && n.DurTick >= 5)
            .ToList();
        var sortedDurs = allNotes.Select(n => n.DurTick).OrderBy(x => x).ToList();
        int p1Dur = sortedDurs.Count > 0 ? sortedDurs[Math.Max(0, (int)(0.01 * (sortedDurs.Count - 1)))] : 0;
        int p5Dur = sortedDurs.Count > 0 ? sortedDurs[Math.Max(0, (int)(0.05 * (sortedDurs.Count - 1)))] : 0;
        int durThresh8thP1 = (int)(grid8th * 0.75);
        int durThresh8thP5 = (int)(grid8th * 0.90);

        int cTriplet = 0;
        int c16th = 0;
        if (division >= 96 && division % 6 == 0)
        {
            int tTrip = division / 3;
            int t16th = division / 4;
            int tol = Math.Max(2, division / 96);
            foreach (var tr in tracks)
            {
                var stks = tr.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
                for (int i = 0; i < stks.Count - 1; i++)
                {
                    int dt = stks[i + 1] - stks[i];
                    if (Math.Abs(dt - tTrip) <= tol)
                        cTriplet++;
                    else if (Math.Abs(dt - t16th) <= tol)
                        c16th++;
                }
            }
        }

        int intCandGrid;
        if (sortedDurs.Count > 0 && mainBpm >= 300.0 && p5Dur >= durThresh8thP5 && p1Dur >= durThresh8thP1)
        {
            intCandGrid = grid4th;
        }
        else if (sortedDurs.Count > 0 && mainBpm >= 165.0 && p5Dur >= durThresh8thP5 && p1Dur >= durThresh8thP1)
        {
            intCandGrid = grid8th;
        }
        else if (cTriplet >= 8 && (c16th <= cTriplet / 4 || (cTriplet >= 24 && cTriplet >= (int)(0.45 * c16th))))
        {
            intCandGrid = gridTriplet;
        }
        else if (mainBpm <= 96.0)
        {
            int min32ndDt = Math.Max(4, division / 16);
            int max32ndDt = (int)(grid16th * 0.65);
            int shortIois = 0;
            foreach (var tr in tracks)
            {
                var stks32 = tr
                    .Where(n => n.Program < 115 && n.DurTick >= 5)
                    .Select(n => n.StartTick)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();
                for (int i = 0; i < stks32.Count - 1; i++)
                {
                    int dt = stks32[i + 1] - stks32[i];
                    if (dt >= min32ndDt && dt <= max32ndDt)
                        shortIois++;
                }
            }
            intCandGrid = shortIois >= 5 ? grid32nd : grid16th;
        }
        else
        {
            intCandGrid = grid16th;
        }

        double candGrid = intCandGrid;
        isFloatGrid = false;

        if (allNotes.Count > 0)
        {
            int spanTicks = allNotes.Max(n => n.StartTick + n.DurTick) - allNotes.Min(n => n.StartTick);
            if (intCandGrid == gridTriplet && spanTicks / Math.Max(1, intCandGrid) > effMaxRows)
                intCandGrid = grid16th;
            while (spanTicks / Math.Max(1, intCandGrid) > effMaxRows)
                intCandGrid *= 2;
            candGrid = intCandGrid;

            var iois = new List<int>();
            var secStarts = new List<int>();
            foreach (var tr in tracks)
            {
                if (tr.Count == 0 || tr[0].Program > 119 || GmPrograms.AllPercProgs.Contains(tr[0].Program))
                    continue;
                var stks = tr.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
                for (int i = 0; i < stks.Count - 1; i++)
                {
                    int dt = stks[i + 1] - stks[i];
                    if (dt >= Math.Max(12, division / 8))
                        iois.Add(dt);
                }
                if (stks.Count > 0 && stks[0] >= division * 4)
                    secStarts.Add(stks[0]);
            }

            if (iois.Count >= 20 && candGrid > 5)
            {
                double stdAligned = iois.Count(dt => Math.Abs((dt / candGrid) - Math.Round(dt / candGrid, MidpointRounding.ToEven)) <= 0.12) / (double)iois.Count;
                if (stdAligned < 0.45)
                {
                    var weightedSamples = new List<int>(iois.Count + secStarts.Count * 10);
                    weightedSamples.AddRange(iois);
                    for (int rep = 0; rep < 10; rep++)
                        weightedSamples.AddRange(secStarts);
                    double nWs = weightedSamples.Count;
                    int loG = Math.Max(800, (int)(candGrid * 65));
                    int hiG = (int)(candGrid * 150);
                    double bestG = candGrid;

                    if (loG <= hiG)
                    {
                        int bestGI = loG;
                        double bestSc = 999.0;
                        int stepCoarse = Math.Max(1, (hiG - loG) / 200);

                        double EvalGC(double gC)
                        {
                            double sumE = 0.0;
                            foreach (int dt in weightedSamples)
                                sumE += Math.Abs((dt / gC) - Math.Round(dt / gC, MidpointRounding.ToEven));
                            return (sumE / nWs) + 0.001 * (candGrid / gC);
                        }

                        for (int gI = loG; gI <= hiG; gI += stepCoarse)
                        {
                            double sc = EvalGC(gI / 100.0);
                            if (sc < bestSc)
                            {
                                bestSc = sc;
                                bestGI = gI;
                            }
                        }

                        int fineLo = Math.Max(loG, bestGI - stepCoarse);
                        int fineHi = Math.Min(hiG, bestGI + stepCoarse);
                        bestG = bestGI / 100.0;
                        for (int gI = fineLo; gI <= fineHi; gI++)
                        {
                            double gC = gI / 100.0;
                            double sc = EvalGC(gC);
                            if (sc < bestSc)
                            {
                                bestSc = sc;
                                bestG = gC;
                            }
                        }
                    }

                    var inliers = weightedSamples
                        .Where(dt =>
                        {
                            double r = Math.Round(dt / bestG, MidpointRounding.ToEven);
                            return Math.Abs((dt / bestG) - r) <= 0.18 && r > 0;
                        })
                        .ToList();
                    if (inliers.Count > 0)
                    {
                        double num = 0.0;
                        double den = 0.0;
                        foreach (int dt in inliers)
                        {
                            double r = Math.Round(dt / bestG, MidpointRounding.ToEven);
                            num += dt * r;
                            den += r * r;
                        }
                        if (den > 0)
                            bestG = num / den;
                    }

                    double empAligned = iois.Count(dt => Math.Abs((dt / bestG) - Math.Round(dt / bestG, MidpointRounding.ToEven)) <= 0.12) / (double)iois.Count;
                    if (empAligned >= 0.70 && spanTicks / bestG <= effMaxRows)
                    {
                        candGrid = MusicMath.Round(bestG, 5);
                        isFloatGrid = true;
                    }
                }
            }

            var absOnsets = allNotes.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
            if (absOnsets.Count >= 24 && candGrid >= 10)
            {
                const int blkSz = 64;
                var blkRels = new List<int>();
                for (int b0 = 0; b0 < absOnsets.Count; b0 += blkSz)
                {
                    int take = Math.Min(blkSz, absOnsets.Count - b0);
                    if (take >= 8)
                    {
                        int anc = absOnsets[b0];
                        for (int k = 1; k < take; k++)
                            blkRels.Add(absOnsets[b0 + k] - anc);
                    }
                }
                if (blkRels.Count < 16)
                {
                    int tAnchor = absOnsets[0];
                    blkRels = absOnsets.Skip(1).Select(t => t - tAnchor).ToList();
                }

                double nRel = blkRels.Count;
                double absAl0 = blkRels.Count(dt => Math.Abs((dt / candGrid) - Math.Round(dt / candGrid, MidpointRounding.ToEven)) <= 0.15) / nRel;
                if (absAl0 < 0.75)
                {
                    int loA = Math.Max(800, MusicMath.RoundToInt(candGrid * 85));
                    int hiA = MusicMath.RoundToInt(candGrid * 115);
                    double bestAg = candGrid;
                    double bestAal = absAl0;

                    for (int gi = loA; gi <= hiA; gi += 5)
                    {
                        double gc = gi / 100.0;
                        double al = blkRels.Count(dt => Math.Abs((dt / gc) - Math.Round(dt / gc, MidpointRounding.ToEven)) <= 0.15) / nRel;
                        if (al > bestAal + 1e-6)
                        {
                            bestAal = al;
                            bestAg = gc;
                        }
                    }

                    int fLo = Math.Max(loA, MusicMath.RoundToInt(bestAg * 100) - 10);
                    int fHi = Math.Min(hiA, MusicMath.RoundToInt(bestAg * 100) + 10);
                    for (int gi = fLo; gi <= fHi; gi++)
                    {
                        double gc = gi / 100.0;
                        double al = blkRels.Count(dt => Math.Abs((dt / gc) - Math.Round(dt / gc, MidpointRounding.ToEven)) <= 0.15) / nRel;
                        if (al > bestAal + 1e-6 ||
                            (Math.Abs(al - bestAal) <= 1e-6 &&
                             Math.Abs(gc - Math.Round(gc, MidpointRounding.ToEven)) < Math.Abs(bestAg - Math.Round(bestAg, MidpointRounding.ToEven))))
                        {
                            bestAal = al;
                            bestAg = gc;
                        }
                    }

                    if (bestAal >= 0.65 && bestAal >= absAl0 + 0.15 && (spanTicks / bestAg) <= effMaxRows)
                    {
                        candGrid = MusicMath.Round(bestAg, 5);
                        isFloatGrid = true;
                    }
                }
            }

            double msG = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
            double minSafeRowTicks = Math.Max(3.2, MusicMath.RoundToInt(2.0 * msG) + 1);
            int maxHalfSteps = msG >= 4.0 ? 2 : (msG >= 2.0 ? 1 : 0);
            for (int hs = 0; hs < maxHalfSteps; hs++)
            {
                if (candGrid < 8 || spanTicks / (candGrid / 2.0) > Math.Max(5200, effMaxRows))
                    break;
                double secPerHalf = ((candGrid / 2.0) / Math.Max(1, division)) * (60.0 / Math.Max(20.0, mainBpm));
                if ((secPerHalf * GmPrograms.PalFps * msG) < minSafeRowTicks)
                    break;

                bool hasHalfStepRun = false;
                foreach (var tr in tracks)
                {
                    if (tr.Count == 0 || tr[0].Program > 119 || GmPrograms.AllPercProgs.Contains(tr[0].Program))
                        continue;
                    var stks = tr.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
                    int consec = 0;
                    for (int i = 0; i < stks.Count - 1; i++)
                    {
                        double rDt = (stks[i + 1] - stks[i]) / candGrid;
                        if (Math.Abs(rDt - 1.5) <= 0.16 || Math.Abs(rDt - 0.5) <= 0.14)
                        {
                            consec++;
                            if (consec >= 6)
                            {
                                hasHalfStepRun = true;
                                break;
                            }
                        }
                        else
                        {
                            consec = 0;
                        }
                    }
                    if (hasHalfStepRun)
                        break;
                }

                if (hasHalfStepRun)
                {
                    candGrid = MusicMath.Round(candGrid / 2.0, 5);
                    isFloatGrid = true;
                }
                else
                {
                    break;
                }
            }
        }

        return candGrid;
    }
}
