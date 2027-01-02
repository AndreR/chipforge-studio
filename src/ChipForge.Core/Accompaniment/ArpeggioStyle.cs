namespace ChipForge.Core.Accompaniment;

/// <summary>
/// C64-style broken-chord arpeggio accompaniment generator.
/// Returns <c>0.0</c> from <see cref="ScoreSuitability"/> so <c>style="auto"</c>
/// preserves historical medieval selection unless <c>"arpeggio"</c> is explicitly chosen.
/// </summary>
public sealed class ArpeggioStyle : IAccompanimentStyle
{
    public string Id => "arpeggio";
    public string DisplayName => "C64 Broken-Chord Arpeggio";
    public string Description =>
        "Generates classic C64-style broken-chord arpeggio accompaniment from the detected church mode and melody.";

    public double ScoreSuitability(AccompanimentContext context) => 0.0;

    public AccompanimentResult Generate(AccompanimentContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Events.Count == 0)
        {
            return new AccompanimentResult
            {
                Events = [],
                ResolvedStyleId = Id,
                TotalRows = context.TotalRows,
            };
        }

        var melEvs = context.Events.Where(e => !GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        var percEvs = context.Events.Where(e => GmPrograms.AllPercProgs.Contains(e.Prog)).Select(e => e.Clone()).ToList();
        if (melEvs.Count == 0)
        {
            return new AccompanimentResult
            {
                Events = [.. context.Events.Select(e => e.Clone())],
                ResolvedStyleId = Id,
                TotalRows = context.TotalRows,
            };
        }

        var meter = MedievalTheory.ExtractMeterAndKey(
            context.Metadata,
            context.MidiPath,
            melEvs,
            context.Division,
            context.Grid);

        var byTrk = melEvs.GroupBy(e => e.Trk).ToDictionary(g => g.Key, g => g.ToList());
        int maxTrkLen = byTrk.Values.Max(v => v.Count);
        int leadTrk = byTrk.Keys.MaxBy(t =>
            byTrk[t].Average(e => e.Pitch) + (byTrk[t].Count >= 0.4 * maxTrkLen ? 12.0 : -24.0));
        var leadSorted = byTrk[leadTrk].OrderBy(e => e.R0).ToList();

        var modeInfo = MedievalTheory.DetectMedievalMode(melEvs, leadSorted, meter.KsSf, meter.KsMi, meter.BeatRows);
        int[] scalePcs = modeInfo.ScalePcs;
        int finalis = modeInfo.Finalis;

        var resultEvents = new List<QuantizedEvent>(melEvs.Count * 2);
        foreach (var e in melEvs)
        {
            var copy = e.Clone();
            if (copy.Trk == leadTrk)
            {
                copy.Prio = Math.Max(copy.Prio, 12);
                copy.PrefCh = 0;
            }
            resultEvents.Add(copy);
        }

        int firstR0 = melEvs.Min(e => e.R0);
        int lastR1 = melEvs.Max(e => e.R1);
        int pickupRows = MedievalTheory.DetectPickupRows(
            melEvs, context.Metadata, context.Division, context.Grid,
            meter.BarRows, meter.TsNum, meter.TsDen, firstR0);
        int startR0 = firstR0 + pickupRows;

        bool useNaturalPiano = context.ArpeggioPolicy == ArpeggioPolicy.PianoNatural
            || (context.ArpeggioPolicy == ArpeggioPolicy.Auto
                && meter.BeatRows >= 4
                && melEvs.Average(e => e.Dyn) <= 0.78
                && melEvs.Any(e => e.Prog is >= 0 and <= 7 or 24 or 25 or 46));
        bool useRollOnly = context.ArpeggioPolicy == ArpeggioPolicy.RollOnly;
        bool arpOff = context.ArpeggioPolicy == ArpeggioPolicy.Off;

        int arpStep = useNaturalPiano
            ? Math.Max(2, meter.BeatRows / 2)
            : Math.Max(1, Math.Min(2, meter.BeatRows / 2));
        int[] classicPattern = [0, 1, 2, 1];
        int[][] naturalPatterns = [[0, 2, 1, 2], [0, 1, 2, 1], [0, 1, 2], [2, 1, 0, 1]];
        const int arpProg = 24;  // Renaissance Lute / plucked C64 arpeggio
        const int bassProg = 32; // Theorbo / Bass

        int barIdx = 0;
        for (int barStart = startR0; barStart < lastR1; barStart += meter.BarRows)
        {
            int barEnd = Math.Min(lastR1, barStart + meter.BarRows);
            var barLead = leadSorted.Where(e => e.R0 < barEnd && e.R1 > barStart).ToList();
            if (barLead.Count == 0)
                continue;

            int minMelPitch = barLead.Min(e => e.Pitch);
            int leadOnsetPc = MusicMath.Mod(barLead[0].Pitch, 12);

            // Pick a modal triad root whose 1st, 3rd, or 5th matches the bar's lead onset
            int rootPc = finalis;
            foreach (int candPc in scalePcs)
            {
                int idx = Array.IndexOf(scalePcs, candPc);
                int thirdPc = scalePcs[(idx + 2) % scalePcs.Length];
                int fifthPc = scalePcs[(idx + 4) % scalePcs.Length];
                if (candPc == leadOnsetPc || thirdPc == leadOnsetPc || fifthPc == leadOnsetPc)
                {
                    if (candPc == finalis || candPc == MusicMath.Mod(finalis + 7, 12) || candPc == MusicMath.Mod(finalis + 5, 12))
                    {
                        rootPc = candPc;
                        break;
                    }
                    rootPc = candPc;
                }
            }

            int rootIdx = Array.IndexOf(scalePcs, rootPc);
            if (rootIdx < 0) rootIdx = 0;

            int bassPitch = 36 + scalePcs[rootIdx];
            while (bassPitch < 40) bassPitch += 12;
            while (bassPitch > Math.Max(40, minMelPitch - 12)) bassPitch -= 12;

            var bassEv = new QuantizedEvent
            {
                R0 = barStart,
                R1 = barEnd,
                Pitch = bassPitch,
                Vel = 74,
                Dyn = 0.72,
                Prog = bassProg,
                Progs = [bassProg],
                Prio = 4,
                Trk = 99,
                PrefCh = 2,
                LockCh = 1,
                IsAccompaniment = true,
                IsSynthAccompany = true,
            };
            resultEvents.Add(bassEv);

            if (!arpOff)
            {
                int p0 = 48 + scalePcs[rootIdx];
                int p1 = 48 + scalePcs[(rootIdx + 2) % scalePcs.Length];
                if (p1 <= p0) p1 += 12;
                int p2 = 48 + scalePcs[(rootIdx + 4) % scalePcs.Length];
                if (p2 <= p1) p2 += 12;

                int[] chord = [p0, p1, p2];
                for (int i = 0; i < chord.Length; i++)
                {
                    while (chord[i] >= minMelPitch - 1 && chord[i] - 12 >= 42)
                        chord[i] -= 12;
                }

                if (useRollOnly)
                {
                    double rowSec = context.SecPerRow > 0.0 ? context.SecPerRow : 0.125;
                    double ms = context.Multispeed == 0 ? 0.5 : Math.Max(1, context.Multispeed);
                    double effFps = GmPrograms.PalFps * ms;
                    int rollStep = Math.Clamp(MusicMath.RoundToInt(rowSec * 0.25 * effFps), 1, 12);
                    for (int i = 0; i < chord.Length; i++)
                    {
                        resultEvents.Add(new QuantizedEvent
                        {
                            R0 = barStart,
                            R1 = barEnd,
                            Pitch = chord[i],
                            Vel = i == 0 || i == chord.Length - 1 ? 74 : 62,
                            Dyn = i == 0 || i == chord.Length - 1 ? 0.72 : 0.60,
                            Prog = arpProg,
                            Progs = [arpProg],
                            Prio = 6,
                            Trk = 98,
                            PrefCh = 1,
                            LockCh = 1,
                            IsAccompaniment = true,
                            NoTie = true,
                            IsSynthAccompany = true,
                            RollStepFrames = rollStep,
                        });
                    }
                }
                else
                {
                    int[] patternIndices = useNaturalPiano
                        ? naturalPatterns[(barIdx + (meter.BarRows >= 16 ? 0 : 2)) % naturalPatterns.Length]
                        : classicPattern;
                    int stepIdx = 0;
                    for (int r = barStart; r < barEnd; r += arpStep)
                    {
                        int rEnd = Math.Min(barEnd, r + arpStep + (useNaturalPiano ? 1 : 0));
                        int toneIdx = patternIndices[stepIdx % patternIndices.Length];
                        int pitch = chord[toneIdx];
                        int vel = useNaturalPiano
                            ? (toneIdx == 0 ? 78 : toneIdx == 2 ? 72 : 58)
                            : (stepIdx % 4 == 0 ? 74 : 66);
                        double dyn = useNaturalPiano
                            ? (toneIdx == 0 ? 0.76 : toneIdx == 2 ? 0.70 : 0.56)
                            : (stepIdx % 4 == 0 ? 0.72 : 0.64);
                        resultEvents.Add(new QuantizedEvent
                        {
                            R0 = r,
                            R1 = Math.Max(r + 1, rEnd),
                            Pitch = pitch,
                            Vel = vel,
                            Dyn = dyn,
                            Prog = arpProg,
                            Progs = [arpProg],
                            Prio = 6,
                            Trk = 98,
                            PrefCh = 1,
                            LockCh = 1,
                            IsAccompaniment = true,
                            NoTie = true,
                            Legato = useNaturalPiano,
                            IsSynthAccompany = true,
                        });
                        stepIdx++;
                    }
                }
            }
            barIdx++;
        }

        resultEvents.AddRange(percEvs);
        int newTotalRows = resultEvents.Count > 0 ? Math.Max(context.TotalRows, resultEvents.Max(e => e.R1)) : context.TotalRows;

        return new AccompanimentResult
        {
            Events = resultEvents,
            ResolvedStyleId = Id,
            TotalRows = newTotalRows,
        };
    }
}
