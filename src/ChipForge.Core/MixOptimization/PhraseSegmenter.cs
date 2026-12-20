using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core.MixOptimization;

/// <summary>
/// Played pitch, velocity, gate duration, and role summary for one track inside a <see cref="MusicalPhrase"/>.
/// </summary>
public sealed record TrackAmbitusStats
{
    public int MinPitch { get; init; }
    public int MedianPitch { get; init; }
    public int MaxPitch { get; init; }
    public int MinVel { get; init; }
    public int MedianVel { get; init; }
    public int MaxVel { get; init; }
    public int MedianCc7 { get; init; } = 100;
    public int MedianCc11 { get; init; } = 127;
    public double? RawSf2LufsDb { get; set; }
    public double MinGateSec { get; init; }
    public double MedianGateSec { get; init; }
    public double MaxGateSec { get; init; }
    public int NoteCount { get; init; }
    public int ActiveRows { get; init; }
    public int P90PolyVoices { get; init; } = 1;
    public double MedianDyn { get; init; } = 1.0;
    public int DominantProgram { get; init; }
    public IReadOnlyList<int> Progs { get; init; } = [];
    public bool IsMelodyRole { get; init; }
    public bool IsBassRole { get; init; }
    public bool IsAccompaniment { get; init; }
    public bool IsLegatoDominant { get; init; }
    public double MeanPan { get; init; } = 64.0;
    public bool HasExplicitPan { get; init; }
}

/// <summary>
/// Bar-aligned musical phrase with per-track ambitus statistics and loudness-weighted prominence weights.
/// </summary>
public sealed record MusicalPhrase
{
    public int Index { get; init; }
    public int StartRow { get; init; }
    public int EndRow { get; init; }
    public bool PrecededByRest { get; init; }
    public IReadOnlyList<int> ActiveTrackIndices { get; init; } = [];
    public Dictionary<int, TrackAmbitusStats> TrackAmbitus { get; init; } = [];
    public Dictionary<int, double> TrackProminence { get; init; } = [];
    public bool HasPercussion { get; init; }
    public int PercEventCount { get; init; }
    public int PercAudibleRows { get; init; }
    public double PercDensity { get; init; }
    public IReadOnlyList<QuantizedEvent> Events { get; init; } = [];
}

/// <summary>
/// Stage A: Segments a song's quantized events into bar-aligned musical phrases (&gt;= 2 bars unless
/// separated by a full rest &gt;= 1 bar) and computes loudness-weighted perceptual prominence per track.
/// </summary>
public static class PhraseSegmenter
{
    private readonly record struct ProbeCacheKey(int Program, int Pitch, int GateMs, int Vel, int Cc7, int Cc11, bool Legato);

    /// <summary>
    /// Segments <paramref name="events"/> into bar-aligned <see cref="MusicalPhrase"/> regions.
    /// </summary>
    public static List<MusicalPhrase> SegmentPhrases(
        IReadOnlyList<QuantizedEvent> events,
        int totalRows,
        int barRows,
        double secPerRow) =>
        SegmentPhrases(events, totalRows, barRows, secPerRow, sf2Path: null, percEvents: null);

    /// <summary>
    /// Segments <paramref name="events"/> into bar-aligned <see cref="MusicalPhrase"/> regions, optionally
    /// rendering representative SF2 probes when <paramref name="sf2Path"/> and native DSP are available,
    /// and accounting for optional <paramref name="percEvents"/> so drum-only bars are not treated as rests.
    /// </summary>
    public static List<MusicalPhrase> SegmentPhrases(
        IReadOnlyList<QuantizedEvent> events,
        int totalRows,
        int barRows,
        double secPerRow,
        string? sf2Path,
        IReadOnlyList<QuantizedEvent>? percEvents = null)
    {
        ArgumentNullException.ThrowIfNull(events);

        const int drumTrackSentinel = int.MinValue;
        int safeBarRows = Math.Max(1, barRows);
        double safeSecPerRow = Math.Clamp(secPerRow, 0.002, 1.0);

        var melodicEvents = new List<QuantizedEvent>(events.Count);
        var combinedPercEvents = new List<QuantizedEvent>(percEvents?.Count ?? 0);
        int maxEvRow = 0;

        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            if (ev.R1 > maxEvRow)
                maxEvRow = ev.R1;
            if (ev.IsDrum || ev.RawDrumNote.HasValue)
                combinedPercEvents.Add(ev);
            else
                melodicEvents.Add(ev);
        }

        if (percEvents is not null)
        {
            for (int i = 0; i < percEvents.Count; i++)
            {
                var pev = percEvents[i];
                if (pev.R1 > maxEvRow)
                    maxEvRow = pev.R1;
                combinedPercEvents.Add(pev);
            }
        }

        if (melodicEvents.Count == 0)
            return [];

        int effectiveTotalRows = Math.Max(Math.Max(totalRows, maxEvRow), safeBarRows);
        int numBars = Math.Max(1, (effectiveTotalRows + safeBarRows - 1) / safeBarRows);

        var barTracks = new HashSet<int>[numBars];
        var barAttackCount = new int[numBars];
        var barPitchSum = new double[numBars];
        var barPitchCount = new int[numBars];
        var barHasPerc = new bool[numBars];
        for (int b = 0; b < numBars; b++)
            barTracks[b] = [];

        foreach (var ev in melodicEvents)
        {
            int b0 = Math.Clamp(ev.R0 / safeBarRows, 0, numBars - 1);
            int b1 = Math.Clamp(Math.Max(ev.R0, ev.R1 - 1) / safeBarRows, b0, numBars - 1);
            barAttackCount[b0]++;
            barPitchSum[b0] += ev.Pitch;
            barPitchCount[b0]++;
            for (int b = b0; b <= b1; b++)
                barTracks[b].Add(ev.Trk);
        }

        foreach (var pev in combinedPercEvents)
        {
            int b0 = Math.Clamp(pev.R0 / safeBarRows, 0, numBars - 1);
            int b1 = Math.Clamp(Math.Max(pev.R0, pev.R1 - 1) / safeBarRows, b0, numBars - 1);
            for (int b = b0; b <= b1; b++)
            {
                barHasPerc[b] = true;
                barTracks[b].Add(drumTrackSentinel);
            }
        }

        // Precompute distance to the next rest bar so active splits never leave a < 2 bar tail before a rest.
        var activeRunRemaining = new int[numBars];
        for (int b = numBars - 1; b >= 0; b--)
        {
            if (barTracks[b].Count == 0)
                activeRunRemaining[b] = 0;
            else
                activeRunRemaining[b] = 1 + (b + 1 < numBars ? activeRunRemaining[b + 1] : 0);
        }

        var rawRanges = new List<(int BarStart, int BarEnd, bool PrecededByRest)>();
        int curStartBar = -1;
        int restStreak = 0;
        bool nextPrecededByRest = false;

        for (int b = 0; b < numBars; b++)
        {
            bool isRestBar = barTracks[b].Count == 0;
            if (isRestBar)
            {
                if (curStartBar >= 0)
                {
                    rawRanges.Add((curStartBar, b, nextPrecededByRest));
                    curStartBar = -1;
                    nextPrecededByRest = false;
                }
                restStreak++;
                continue;
            }

            if (curStartBar < 0)
            {
                curStartBar = b;
                nextPrecededByRest = restStreak >= 1;
                restStreak = 0;
                continue;
            }

            restStreak = 0;
            int curLenBars = b - curStartBar;
            int remActiveBars = activeRunRemaining[b];

            // Enforce minimum phrase length >= 2 bars unless separated by a >= 1 bar rest.
            if (curLenBars >= 2 && remActiveBars >= 2)
            {
                bool trackSetChanged = !barTracks[b].SetEquals(barTracks[b - 1]);
                double prevDensity = Math.Max(1, barAttackCount[b - 1]);
                double curDensity = barAttackCount[b];
                bool densityShift = (curDensity >= prevDensity * 1.65 || prevDensity >= curDensity * 1.65)
                    && Math.Abs(curDensity - prevDensity) >= 3;
                bool registerShift = barPitchCount[b] > 0 && barPitchCount[b - 1] > 0
                    && Math.Abs((barPitchSum[b] / barPitchCount[b]) - (barPitchSum[b - 1] / barPitchCount[b - 1])) >= 4.0;
                bool hypermeterBoundary = (curLenBars >= 8) && (curLenBars % 4 == 0)
                    && (trackSetChanged || densityShift || registerShift || curLenBars >= 16);

                if (trackSetChanged || hypermeterBoundary)
                {
                    rawRanges.Add((curStartBar, b, nextPrecededByRest));
                    curStartBar = b;
                    nextPrecededByRest = false;
                }
            }
        }

        if (curStartBar >= 0)
            rawRanges.Add((curStartBar, numBars, nextPrecededByRest));

        if (rawRanges.Count == 0)
            rawRanges.Add((0, numBars, false));

        var probeCache = new Dictionary<ProbeCacheKey, (double Lufs, bool IsRaw)>();
        bool canUseSf2 = !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path) && NativeDsp.IsAvailable();
        var phrases = new List<MusicalPhrase>(rawRanges.Count);

        for (int idx = 0; idx < rawRanges.Count; idx++)
        {
            var (bStart, bEnd, precededByRest) = rawRanges[idx];
            int startRow = bStart * safeBarRows;
            int endRow = Math.Min(effectiveTotalRows, bEnd * safeBarRows);
            if (endRow <= startRow)
                endRow = bEnd * safeBarRows;

            var phraseEvents = new List<QuantizedEvent>();
            for (int i = 0; i < melodicEvents.Count; i++)
            {
                var ev = melodicEvents[i];
                if (ev.R0 < endRow && ev.R1 > startRow)
                    phraseEvents.Add(ev);
            }

            if (phraseEvents.Count == 0)
                continue;

            int percEventCount = 0;
            int percAudibleRows = 0;
            for (int i = 0; i < combinedPercEvents.Count; i++)
            {
                var pe = combinedPercEvents[i];
                int peEnd = Math.Max(pe.R1, pe.R0 + 2);
                if (pe.R0 < endRow && peEnd > startRow)
                {
                    percEventCount++;
                    percAudibleRows += Math.Max(1, Math.Min(endRow, peEnd) - Math.Max(startRow, pe.R0));
                }
            }
            int phraseRowSpan = Math.Max(1, endRow - startRow);
            double percDensity = Math.Clamp(percAudibleRows / (double)phraseRowSpan, 0.0, 1.0);

            bool hasPerc = percEventCount > 0;
            if (!hasPerc)
            {
                for (int b = bStart; b < bEnd; b++)
                {
                    if (barHasPerc[b])
                    {
                        hasPerc = true;
                        break;
                    }
                }
            }

            var ambitus = BuildTrackAmbitus(phraseEvents, startRow, endRow, safeSecPerRow);
            var activeTracks = ambitus.Keys.OrderBy(t => t).ToList();
            var prominence = ComputeLoudnessWeightedProminenceInternal(
                phraseEvents,
                ambitus,
                safeSecPerRow,
                canUseSf2 ? sf2Path : null,
                probeCache);

            phrases.Add(new MusicalPhrase
            {
                Index = phrases.Count,
                StartRow = startRow,
                EndRow = endRow,
                PrecededByRest = precededByRest,
                ActiveTrackIndices = activeTracks,
                TrackAmbitus = ambitus,
                TrackProminence = prominence,
                HasPercussion = hasPerc,
                PercEventCount = percEventCount,
                PercAudibleRows = percAudibleRows,
                PercDensity = percDensity,
                Events = phraseEvents,
            });
        }

        return phrases;
    }

    /// <summary>
    /// Computes normalized loudness-weighted prominence weights per active track in a phrase.
    /// </summary>
    public static Dictionary<int, double> ComputeLoudnessWeightedProminence(
        IReadOnlyList<QuantizedEvent> phraseEvents,
        IReadOnlyDictionary<int, TrackAmbitusStats> trackAmbitus,
        double secPerRow,
        string? sf2Path = null)
    {
        ArgumentNullException.ThrowIfNull(phraseEvents);
        ArgumentNullException.ThrowIfNull(trackAmbitus);

        bool canUseSf2 = !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path) && NativeDsp.IsAvailable();
        var cache = new Dictionary<ProbeCacheKey, (double Lufs, bool IsRaw)>();
        return ComputeLoudnessWeightedProminenceInternal(
            phraseEvents,
            trackAmbitus,
            Math.Clamp(secPerRow, 0.002, 1.0),
            canUseSf2 ? sf2Path : null,
            cache);
    }

    private static Dictionary<int, TrackAmbitusStats> BuildTrackAmbitus(
        IReadOnlyList<QuantizedEvent> phraseEvents,
        int startRow,
        int endRow,
        double secPerRow)
    {
        var byTrack = new Dictionary<int, List<QuantizedEvent>>();
        for (int i = 0; i < phraseEvents.Count; i++)
        {
            var ev = phraseEvents[i];
            if (!byTrack.TryGetValue(ev.Trk, out var list))
            {
                list = [];
                byTrack[ev.Trk] = list;
            }
            list.Add(ev);
        }

        var result = new Dictionary<int, TrackAmbitusStats>(byTrack.Count);
        foreach (var (trk, evs) in byTrack)
        {
            var pitches = new int[evs.Count];
            var vels = new int[evs.Count];
            var cc7s = new int[evs.Count];
            var cc11s = new int[evs.Count];
            var dyns = new double[evs.Count];
            var gates = new double[evs.Count];
            var activeRowCounts = new Dictionary<int, int>();
            var progCounts = new Dictionary<int, int>();
            var allProgs = new HashSet<int>();
            int melodyVotes = 0;
            int bassVotes = 0;
            int accompVotes = 0;
            int legatoVotes = 0;
            double panSum = 0.0;
            bool hasExplicitPan = false;

            for (int i = 0; i < evs.Count; i++)
            {
                var ev = evs[i];
                pitches[i] = ev.Pitch;
                vels[i] = Math.Clamp(ev.Vel, 1, 127);
                cc7s[i] = Math.Clamp(ev.Cc7, 0, 127);
                cc11s[i] = Math.Clamp(ev.Cc11, 0, 127);
                dyns[i] = Math.Clamp(ev.Dyn, 0.05, 1.0);
                gates[i] = Math.Max(1, ev.R1 - ev.R0) * secPerRow;

                int r0 = Math.Max(startRow, ev.R0);
                int r1 = Math.Min(endRow, ev.R1);
                for (int r = r0; r < r1; r++)
                    activeRowCounts[r] = activeRowCounts.GetValueOrDefault(r) + 1;

                progCounts[ev.Prog] = progCounts.GetValueOrDefault(ev.Prog) + 1;
                if (ev.Progs.Count > 0)
                {
                    foreach (int p in ev.Progs)
                        allProgs.Add(p);
                }
                else
                {
                    allProgs.Add(ev.Prog);
                }

                if (ev.IsMelodyRole) melodyVotes++;
                if (ev.IsBassRole) bassVotes++;
                if (ev.IsAccompaniment || ev.IsChord) accompVotes++;
                if (ev.Legato) legatoVotes++;
                panSum += ev.Pan;
                if (ev.HasExplicitPan) hasExplicitPan = true;
            }

            Array.Sort(pitches);
            Array.Sort(vels);
            Array.Sort(cc7s);
            Array.Sort(cc11s);
            Array.Sort(dyns);
            Array.Sort(gates);

            int mid = evs.Count / 2;
            int domProg = progCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First().Key;

            int p90Poly = 1;
            if (activeRowCounts.Count > 0)
            {
                var polyVals = activeRowCounts.Values.OrderBy(v => v).ToArray();
                int idx90 = Math.Clamp((int)Math.Floor(0.90 * (polyVals.Length - 1)), 0, polyVals.Length - 1);
                p90Poly = Math.Clamp(polyVals[idx90], 1, 3);
            }

            result[trk] = new TrackAmbitusStats
            {
                MinPitch = pitches[0],
                MedianPitch = pitches[mid],
                MaxPitch = pitches[^1],
                MinVel = vels[0],
                MedianVel = vels[mid],
                MaxVel = vels[^1],
                MedianCc7 = cc7s[mid],
                MedianCc11 = cc11s[mid],
                MinGateSec = gates[0],
                MedianGateSec = gates[mid],
                MaxGateSec = gates[^1],
                NoteCount = evs.Count,
                ActiveRows = Math.Max(1, activeRowCounts.Count),
                P90PolyVoices = p90Poly,
                MedianDyn = dyns[mid],
                DominantProgram = domProg,
                Progs = [.. allProgs.OrderBy(p => p)],
                IsMelodyRole = melodyVotes * 2 >= evs.Count,
                IsBassRole = bassVotes * 2 >= evs.Count,
                IsAccompaniment = accompVotes * 2 >= evs.Count,
                IsLegatoDominant = legatoVotes * 2 >= evs.Count,
                MeanPan = panSum / evs.Count,
                HasExplicitPan = hasExplicitPan,
            };
        }

        return result;
    }

    private static Dictionary<int, double> ComputeLoudnessWeightedProminenceInternal(
        IReadOnlyList<QuantizedEvent> phraseEvents,
        IReadOnlyDictionary<int, TrackAmbitusStats> trackAmbitus,
        double secPerRow,
        string? sf2Path,
        Dictionary<ProbeCacheKey, (double Lufs, bool IsRaw)> probeCache)
    {
        var rawWeights = new Dictionary<int, double>(trackAmbitus.Count);
        if (trackAmbitus.Count == 0)
            return rawWeights;

        int maxActiveRows = 1;
        foreach (var stats in trackAmbitus.Values)
            maxActiveRows = Math.Max(maxActiveRows, stats.ActiveRows);

        foreach (var (trk, stats) in trackAmbitus)
        {
            double roleWeight = ResolveRoleWeight(stats);
            double exprGain = Math.Clamp(
                (stats.MedianVel / 127.0) * (stats.MedianCc7 / 127.0) * (stats.MedianCc11 / 127.0),
                0.05, 1.0);
            double activityFactor = 0.85 + 0.15 * Math.Clamp(stats.ActiveRows / (double)maxActiveRows, 0.0, 1.0);
            double perceptualLoudness = exprGain;

            if (!string.IsNullOrWhiteSpace(sf2Path))
            {
                double gateSec = Math.Clamp(stats.MedianGateSec, 0.08, 1.40);
                int gateMs = (int)Math.Round(gateSec * 1000.0);
                int vel = Math.Clamp(stats.MedianVel, 1, 127);
                int cc7 = Math.Clamp(stats.MedianCc7, 0, 127);
                int cc11 = Math.Clamp(stats.MedianCc11, 0, 127);
                var cacheKey = new ProbeCacheKey(stats.DominantProgram, stats.MedianPitch, gateMs, vel, cc7, cc11, stats.IsLegatoDominant);

                if (!probeCache.TryGetValue(cacheKey, out var cachedProbe))
                {
                    float[] rawWav = NativeDsp.RenderSf2ProbeRaw(
                        sf2Path,
                        [stats.DominantProgram],
                        stats.MedianPitch,
                        (float)gateSec,
                        (float)(gateSec + 0.25),
                        sampleRate: 22050,
                        isPerc: false,
                        velocity: vel,
                        cc7: cc7,
                        cc11: cc11);

                    double probeLufs;
                    bool isRaw = rawWav.Length > 0;
                    if (isRaw)
                    {
                        probeLufs = LoudnessProfiler.MeasureNoteEffectiveLufs(rawWav, sampleRate: 22050);
                    }
                    else
                    {
                        float[] wav = SidFontRenderer.RenderSf2ReferenceMono(
                            sf2Path,
                            stats.DominantProgram,
                            isPercussion: false,
                            stats.MedianPitch,
                            (float)gateSec,
                            sampleRate: 22050,
                            midiVelocity: vel,
                            legato: stats.IsLegatoDominant);

                        probeLufs = wav.Length > 0
                            ? MeasureProbeLufsForGate(wav, gateSec, sampleRate: 22050)
                                + 20.0 * Math.Log10(Math.Max(0.10, (cc7 / 127.0) * (cc11 / 127.0)))
                            : double.NaN;
                    }
                    cachedProbe = (probeLufs, isRaw);
                    probeCache[cacheKey] = cachedProbe;
                }

                if (double.IsFinite(cachedProbe.Lufs) && cachedProbe.Lufs > -59.0)
                {
                    if (cachedProbe.IsRaw)
                        stats.RawSf2LufsDb = cachedProbe.Lufs;
                    double soneLike = Math.Pow(10.0, Math.Clamp(cachedProbe.Lufs + 54.0, 0.0, 54.0) * 0.030103);
                    perceptualLoudness = Math.Max(0.08, soneLike);
                }
            }

            rawWeights[trk] = Math.Max(1e-4, perceptualLoudness * roleWeight * activityFactor);
        }

        double total = 0.0;
        foreach (double w in rawWeights.Values)
            total += w;

        if (total <= 0.0)
        {
            double eq = 1.0 / rawWeights.Count;
            foreach (int trk in rawWeights.Keys.ToList())
                rawWeights[trk] = eq;
            return rawWeights;
        }

        foreach (int trk in rawWeights.Keys.ToList())
            rawWeights[trk] /= total;

        return rawWeights;
    }

    private static double MeasureProbeLufsForGate(ReadOnlySpan<float> samples, double gateSec, uint sampleRate)
    {
        if (samples.Length == 0)
            return -35.0;

        if (gateSec >= 0.35)
            return LoudnessProfiler.MeasureSustainLufs(samples, baseS: 8, sampleRate: sampleRate);

        double[] clean = LoudnessProfiler.ApplyDcBlocker(samples, sampleRate);
        double[] kWeighted = LoudnessProfiler.ApplyKWeighting(clean, sampleRate);

        int susStart = Math.Min(kWeighted.Length, (int)(sampleRate * 0.015));
        int susEnd = Math.Min(kWeighted.Length, (int)(sampleRate * Math.Min(gateSec, 0.45)));
        if (susEnd <= susStart)
        {
            susStart = 0;
            susEnd = kWeighted.Length;
        }
        if (susEnd <= susStart)
            return -35.0;

        double sumSq = 0.0;
        for (int i = susStart; i < susEnd; i++)
        {
            double v = kWeighted[i];
            sumSq += v * v;
        }
        double meanSq = double.IsFinite(sumSq) ? sumSq / (susEnd - susStart) : 0.0;
        return -0.691 + 10.0 * Math.Log10(Math.Max(1e-9, meanSq));
    }

    private static double ResolveRoleWeight(TrackAmbitusStats stats)
    {
        if (stats.IsMelodyRole)
            return 1.35;
        if (stats.IsBassRole)
            return 1.05;
        if (stats.IsAccompaniment)
            return 0.85;
        return 1.00;
    }
}
