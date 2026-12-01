using System.Runtime.InteropServices;

namespace Midi2Sid.Core;

public sealed class RustAutotuneHook : IAutotuneHook
{
    private readonly string? _soundFontPath;
    private readonly int _iterations;
    private readonly ulong _seed;
    private readonly uint _sampleRate;

    public RustAutotuneHook(
        string? soundFontPath = null,
        int iterations = 140,
        ulong seed = 1364,
        uint sampleRate = 22050)
    {
        _soundFontPath = soundFontPath;
        _iterations = Math.Max(20, iterations);
        _seed = seed;
        _sampleRate = Math.Max(8000u, sampleRate);
    }

    private readonly record struct ProbeCacheKey(
        string ProgKey,
        int MidiPitch,
        int GateMs,
        int TotalMs,
        bool IsPerc
    );

    public unsafe AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
    {
        if (!NativeDsp.IsAvailable() || request.ActiveCleanEvents.Count == 0)
            return new AutotuneResult();

        var instruments = request.Instruments;
        var tables = request.Tables;
        int numSids = Math.Clamp(request.NumSids, 1, 3);
        var chipModels = DualSid.ResolveSidModels(request.SidModel, numSids, request.SidModels);

        int maxRow = request.ActiveCleanEvents.Max(e => e.R1);
        if (request.PercEvents.Count > 0)
            maxRow = Math.Max(maxRow, request.PercEvents.Max(e => e.R1));
        maxRow = Math.Max(1, maxRow);

        int secSpan = Math.Max(request.BarRows * 4, 32);
        var sections = new List<(int R0, int R1)>();
        for (int r0 = 0; r0 < maxRow; r0 += secSpan)
        {
            int r1 = Math.Min(maxRow, r0 + secSpan);
            sections.Add((r0, r1));
            if (sections.Count >= 8 && r1 < maxRow)
            {
                sections[^1] = (sections[^1].R0, maxRow);
                break;
            }
        }
        if (sections.Count == 0)
            sections.Add((0, maxRow));

        var probeCache = new Dictionary<ProbeCacheKey, float[]>();

        float[] RenderProbeCached(int[] progs, int midiPitch, float gateSec, float totalSec, bool isPerc)
        {
            string pk = string.Join(",", progs.OrderBy(p => p));
            int gMs = Math.Max(10, (int)Math.Round(gateSec * 1000.0f));
            int tMs = Math.Max(gMs + 40, (int)Math.Round(totalSec * 1000.0f));
            var key = new ProbeCacheKey(pk, midiPitch, gMs, tMs, isPerc);
            if (probeCache.TryGetValue(key, out var cached))
                return cached;

            int cap = Math.Max(256, (int)Math.Ceiling((tMs / 1000.0) * _sampleRate) + 64);
            var buf = new float[cap];
            fixed (int* pProgs = progs.Length > 0 ? progs : [0])
            fixed (float* pBuf = buf)
            {
                nuint n = NativeDsp.midi2sid_render_sf2_probe(
                    _soundFontPath,
                    pProgs,
                    (nuint)(progs.Length > 0 ? progs.Length : 0),
                    midiPitch,
                    gMs / 1000.0f,
                    tMs / 1000.0f,
                    _sampleRate,
                    isPerc ? (byte)1 : (byte)0,
                    pBuf,
                    (nuint)buf.Length);
                int actual = Math.Clamp((int)n, 1, buf.Length);
                if (actual < buf.Length)
                    buf = buf[..actual];
            }
            probeCache[key] = buf;
            return buf;
        }

        // 1. Filter 1: Evaluate section filters via native parallel filter grid (kept in-memory until Filter 2 & Joint-Mix 2d)
        var sectionFiltersByChip = new Dictionary<int, Dictionary<int, NativeFilterSpec>>();
        var sectionInitialFiltersByChip = new Dictionary<int, Dictionary<int, NativeFilterSpec>>();
        for (int ci = 0; ci < numSids; ci++)
        {
            sectionFiltersByChip[ci] = new Dictionary<int, NativeFilterSpec>();
            sectionInitialFiltersByChip[ci] = new Dictionary<int, NativeFilterSpec>();
        }

        var filterGrid = BuildFilterGrid();
        bool allowFilter = !string.Equals(request.FilterRouting, "off", StringComparison.OrdinalIgnoreCase);

        if (allowFilter && filterGrid.Length > 0)
        {
            for (int secId = 0; secId < sections.Count; secId++)
            {
                var (r0, r1) = sections[secId];
                var secEvs = request.ActiveCleanEvents
                    .Where(e => e.R0 >= r0 && e.R0 < r1)
                    .ToList();
                if (secEvs.Count == 0)
                    secEvs = request.ActiveCleanEvents.ToList();

                var repEvs = PickRepresentativeEvents(secEvs, 3);
                if (repEvs.Count == 0)
                    continue;

                var refWavs = new List<float[]>(repEvs.Count);
                var samples = new NativeNoteSample[repEvs.Count];
                var seedGenomes = new NativeSidGenome[repEvs.Count];

                for (int i = 0; i < repEvs.Count; i++)
                {
                    var ev = repEvs[i];
                    int[] progs = ev.Progs.Count > 0 ? [.. ev.Progs.OrderBy(p => p)] : [ev.Prog];
                    float gateSec = (float)Math.Clamp((ev.R1 - ev.R0) * request.SecPerRow, 0.06, 1.20);
                    float totalSec = gateSec + 0.25f;
                    refWavs.Add(RenderProbeCached(progs, ev.Pitch, gateSec, totalSec, isPerc: false));
                    samples[i] = new NativeNoteSample
                    {
                        MidiPitch = ev.Pitch,
                        GateSec = gateSec,
                        VelocityDyn = (float)Math.Clamp(ev.Dyn, 0.2, 1.0),
                    };
                    int baseId = SidTables.MapProgsAndRoleToInst(ev.Progs, 1, false, false, false, ev.Vel);
                    seedGenomes[i] = BuildSeedGenome(instruments, tables, baseId, gateSec, ev.R1 - ev.R0);
                }

                for (int ci = 0; ci < numSids; ci++)
                {
                    byte is6581 = chipModels[ci].Contains("6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;
                    var bestFilt = EvalBestFilter(
                        refWavs, samples, seedGenomes, filterGrid,
                        _sampleRate, is6581, request.Multispeed, (float)request.Brightness);

                    sectionFiltersByChip[ci][secId] = bestFilt;
                    sectionInitialFiltersByChip[ci][secId] = bestFilt;
                }
            }
        }

        // 2. Optimize melodic instrument groups (pooled by (ProgKey, ShortOrLong, FilterSig) under Filter 1)
        var instMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>();
        int clusterBudget = request.MaxClustersOverride ?? 14;
        byte primaryIs6581 = chipModels[0].Contains("6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;

        int ResolveSectionId(int row)
        {
            for (int si = 0; si < sections.Count; si++)
            {
                if (row >= sections[si].R0 && row < sections[si].R1)
                    return si;
            }
            return Math.Max(0, sections.Count - 1);
        }

        static string FilterSig(NativeFilterSpec f) =>
            f.FiltEnabled == 0 ? "off" : $"{f.FiltMode:X2}:{f.FiltCutoff:X2}:{f.FiltRes:X1}:{f.FiltVoiceMask:X1}";

        var defaultFilter = new NativeFilterSpec
        {
            FiltEnabled = 0,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x60,
            FiltRes = 2,
            FiltVoiceMask = 0x03,
        };

        var melodicGroups = request.ActiveCleanEvents
            .GroupBy(ev =>
            {
                int secId = ResolveSectionId(ev.R0);
                string pk = string.Join(",", ev.Progs.OrderBy(p => p));
                int durBin = MidiParser.QuantizeDurationToMusicalBin(Math.Max(1, ev.R1 - ev.R0), request.SecPerRow);
                string shortOrLong = durBin <= 3 ? "short" : "long";
                var fSpec = sectionFiltersByChip[0].TryGetValue(secId, out var sf) ? sf : defaultFilter;
                return (ProgKey: pk, ShortOrLong: shortOrLong, FiltSig: FilterSig(fSpec));
            })
            .OrderByDescending(g => g.Count())
            .Take(Math.Max(clusterBudget, 48))
            .ToList();

        var optimizedEntries = new List<OptimizedGroupEntry>();
        int groupIdx = 0;

        foreach (var grp in melodicGroups)
        {
            var evList = grp.ToList();
            var repEvs = PickRepresentativeEvents(evList, 3);
            if (repEvs.Count == 0)
                continue;

            int[] progs = repEvs[0].Progs.Count > 0 ? [.. repEvs[0].Progs.OrderBy(p => p)] : [repEvs[0].Prog];
            var refWavs = new List<float[]>(repEvs.Count);
            var samples = new NativeNoteSample[repEvs.Count];
            float maxGate = 0.0f;
            int avgDurRows = 0;

            for (int i = 0; i < repEvs.Count; i++)
            {
                var ev = repEvs[i];
                float gateSec = (float)Math.Clamp((ev.R1 - ev.R0) * request.SecPerRow, 0.06, 1.20);
                float totalSec = gateSec + 0.25f;
                maxGate = Math.Max(maxGate, gateSec);
                avgDurRows += Math.Max(1, ev.R1 - ev.R0);
                refWavs.Add(RenderProbeCached(progs, ev.Pitch, gateSec, totalSec, isPerc: false));
                samples[i] = new NativeNoteSample
                {
                    MidiPitch = ev.Pitch,
                    GateSec = gateSec,
                    VelocityDyn = (float)Math.Clamp(ev.Dyn, 0.2, 1.0),
                };
            }
            avgDurRows = Math.Max(1, avgDurRows / repEvs.Count);

            int repSecId = ResolveSectionId(repEvs[0].R0);
            var usedFilter = sectionFiltersByChip[0].TryGetValue(repSecId, out var sf1) ? sf1 : defaultFilter;
            int baseId = SidTables.MapProgsAndRoleToInst(repEvs[0].Progs, 1, false, false, false, repEvs[0].Vel);
            var seedG = BuildSeedGenome(instruments, tables, baseId, maxGate, avgDurRows);

            if (OptimizeSingleGenome(
                refWavs, samples, seedG, usedFilter,
                (uint)_iterations, _seed + (ulong)(groupIdx++ * 7919),
                1, _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                out var bestG))
            {
                if (grp.Key.ShortOrLong == "long" && refWavs.Count > 0)
                {
                    bestG = RefineLegatoRetrigger(
                        refWavs[0], samples[0], bestG, usedFilter,
                        _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness);
                }

                var secIds = evList.Select(e => ResolveSectionId(e.R0)).Distinct().ToList();
                optimizedEntries.Add(new OptimizedGroupEntry
                {
                    ProgKey = grp.Key.ProgKey,
                    Progs = progs,
                    ShortOrLong = grp.Key.ShortOrLong,
                    BaseProg = progs.Length > 0 ? (int?)progs[0] : null,
                    RefWavs = refWavs,
                    Samples = samples,
                    SectionIds = secIds,
                    FilterUsed = usedFilter,
                    Genome = bestG,
                });
            }
        }

        // 2b/2c. Filter 2: Re-evaluate section filters using the newly optimized instruments + fine local neighborhood
        if (allowFilter && filterGrid.Length > 0 && optimizedEntries.Count > 0)
        {
            for (int secId = 0; secId < sections.Count; secId++)
            {
                var secEntries = optimizedEntries.Where(e => e.SectionIds.Contains(secId)).ToList();
                if (secEntries.Count == 0)
                    continue;

                var f2RefWavs = new List<float[]>();
                var f2Samples = new List<NativeNoteSample>();
                var f2Genomes = new List<NativeSidGenome>();
                foreach (var entry in secEntries.Take(4))
                {
                    f2RefWavs.Add(entry.RefWavs[0]);
                    f2Samples.Add(entry.Samples[0]);
                    f2Genomes.Add(entry.Genome);
                }

                for (int ci = 0; ci < numSids; ci++)
                {
                    byte is6581 = chipModels[ci].Contains("6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;
                    var curF1 = sectionFiltersByChip[ci].TryGetValue(secId, out var f1) ? f1 : defaultFilter;
                    NativeFilterSpec? prevF = secId > 0 && sectionFiltersByChip[ci].TryGetValue(secId - 1, out var pf) ? pf : null;
                    var fineGrid = BuildFineFilterGrid(filterGrid, curF1);
                    var bestF2 = EvalBestFilter(
                        f2RefWavs, [.. f2Samples], [.. f2Genomes], fineGrid,
                        _sampleRate, is6581, request.Multispeed, (float)request.Brightness, prevF);
                    sectionFiltersByChip[ci][secId] = bestF2;
                }
            }

            // Polish 2b: Re-optimize any group whose primary section filter changed between Filter 1 and Filter 2
            foreach (var entry in optimizedEntries)
            {
                int primarySec = entry.SectionIds[0];
                if (!sectionFiltersByChip[0].TryGetValue(primarySec, out var newFilt))
                    continue;
                if (FilterSig(newFilt) == FilterSig(entry.FilterUsed))
                    continue;

                if (OptimizeSingleGenome(
                    entry.RefWavs, entry.Samples, entry.Genome, newFilt,
                    36, _seed + (ulong)(groupIdx++ * 104729),
                    1, _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                    out var polishedG))
                {
                    entry.Genome = polishedG;
                    entry.FilterUsed = newFilt;
                }
            }
        }

        // 2d. Joint-Mix 2d: 3-voice ensemble mix refinement per section (cutoff/resonance fine-tuning against summed polyphonic SF2 mix)
        if (allowFilter && optimizedEntries.Count > 0)
        {
            for (int secId = 0; secId < sections.Count; secId++)
            {
                var secEntries = optimizedEntries.Where(e => e.SectionIds.Contains(secId)).Take(3).ToList();
                if (secEntries.Count < 2)
                    continue;

                int maxLen = secEntries.Max(e => e.RefWavs[0].Length);
                var polyRefMix = new float[maxLen];
                foreach (var e in secEntries)
                {
                    var w = e.RefWavs[0];
                    for (int i = 0; i < w.Length; i++)
                        polyRefMix[i] += w[i] / secEntries.Count;
                }

                for (int ci = 0; ci < numSids; ci++)
                {
                    if (!sectionFiltersByChip[ci].TryGetValue(secId, out var curF) || curF.FiltEnabled == 0)
                        continue;

                    byte is6581 = chipModels[ci].Contains("6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;
                    var jointCands = BuildJointMixFilterNeighborhood(curF);
                    float bestMixErr = float.MaxValue;
                    var bestJointF = curF;

                    foreach (var candF in jointCands)
                    {
                        float err = EvaluateJointMixRmsError(
                            secEntries, candF, polyRefMix, _sampleRate, is6581, request.Multispeed);
                        if (err < bestMixErr)
                        {
                            bestMixErr = err;
                            bestJointF = candF;
                        }
                    }
                    sectionFiltersByChip[ci][secId] = bestJointF;
                }
            }
        }

        // Commit final section filters (after Filter 2 + Joint-Mix 2d) to SongTables.FTBL
        var sectionFtPtrs = new Dictionary<int, int>();
        var sectionFtPtrsByChip = new Dictionary<int, Dictionary<int, int>>();
        for (int ci = 0; ci < numSids; ci++)
        {
            sectionFtPtrsByChip[ci] = new Dictionary<int, int>();
            foreach (var (secId, fSpec) in sectionFiltersByChip[ci])
            {
                if (fSpec.FiltEnabled != 0)
                {
                    int ftPtr = AppendFilterSpec(tables, fSpec);
                    sectionFtPtrsByChip[ci][secId] = ftPtr;
                    if (ci == 0)
                        sectionFtPtrs[secId] = ftPtr;
                }
            }
        }

        // Agglomerative clustering by acoustic GenomeDistance when groups exceed clusterBudget
        if (optimizedEntries.Count > clusterBudget)
            optimizedEntries = ClusterEntriesAgglomerative(optimizedEntries, clusterBudget);

        // Post-optimization cross-section genome deduplication, per-note filter envelopes, RingMod & Dual-Voice layering
        var committedGenomes = new List<(NativeSidGenome Genome, int InstId)>();
        foreach (var entry in optimizedEntries)
        {
            int? mergedInstId = null;
            foreach (var (existingG, existingId) in committedGenomes)
            {
                if (AreGenomesAcousticallyClose(entry.Genome, existingG))
                {
                    mergedInstId = existingId;
                    break;
                }
            }

            int? finalId = mergedInstId ?? AppendGenomeAsInstrument(
                instruments, tables, entry.Genome,
                $"AT {entry.ProgKey} {entry.ShortOrLong[0]}",
                baseProg: entry.BaseProg,
                isPerc: false);

            if (finalId is { } idVal)
            {
                if (mergedInstId is null)
                {
                    committedGenomes.Add((entry.Genome, idVal));
                    var instDef = instruments[idVal - 1];

                    // Per-note filter envelope refinement when section filter is bypassed
                    if (allowFilter && entry.FilterUsed.FiltEnabled == 0)
                    {
                        var perNoteFilt = RefinePerNoteFilterEnvelope(
                            entry.RefWavs, entry.Samples, entry.Genome,
                            _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness);
                        if (perNoteFilt is { } pnf)
                        {
                            int ftPtr = AppendFilterSpec(tables, pnf);
                            if (ftPtr > 0)
                            {
                                instDef.FtPtr = ftPtr;
                                instDef.IsPerNoteFilter = true;
                            }
                        }
                    }

                    // RingMod Bell Variant evaluation
                    bool isRmProg = entry.Progs.Any(p => GmPrograms.RingModBellProgs.Contains(p) || request.ExtraRingmodProgs.Contains(p));
                    if (isRmProg)
                    {
                        instDef.AutotuneRmVariant = EvaluateRingmodVariant(
                            entry.RefWavs, entry.Samples, entry.Genome, entry.FilterUsed,
                            _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness);
                    }

                    // Dual-Voice Layer evaluation
                    if (request.Layering && instruments.Count < Gt2Constants.MaxInstruments - 4)
                    {
                        float loss1v = EvalGenomeLoss(
                            entry.RefWavs, entry.Samples, entry.Genome, entry.FilterUsed,
                            _sampleRate, primaryIs6581, request.Multispeed, 1, (float)request.Brightness);
                        float loss2v = EvalGenomeLoss(
                            entry.RefWavs, entry.Samples, entry.Genome, entry.FilterUsed,
                            _sampleRate, primaryIs6581, request.Multispeed, 2, (float)request.Brightness);
                        if (loss2v < loss1v - 0.025f)
                        {
                            var layerG = entry.Genome;
                            layerG.PtInit = (ushort)((entry.Genome.PtInit + 0x0280) & 0x0FFF);
                            int? layerId = AppendGenomeAsInstrument(
                                instruments, tables, layerG,
                                $"ATL {entry.ProgKey}",
                                baseProg: entry.BaseProg,
                                isPerc: false);
                            if (layerId is { } lId)
                                instDef.DualLayerInstId = lId;
                        }
                    }
                }

                foreach (int secId in entry.SectionIds)
                    instMap[(secId, entry.ProgKey, null, null, entry.ShortOrLong)] = idVal;

                instMap.TryAdd((null, entry.ProgKey, null, null, entry.ShortOrLong), idVal);
                instMap.TryAdd((null, entry.ProgKey, null, null, null), idVal);
            }
        }

        // 3. Specialized Drum Autotuner (midi2sid_optimize_drum + optional 2-voice DrumLayerInstId)
        var percInstMap = new Dictionary<int, int>();
        var percGroups = request.PercEvents
            .Where(e => e.RawDrumNote.HasValue)
            .GroupBy(e => e.RawDrumNote!.Value)
            .OrderByDescending(g => g.Count())
            .Take(6)
            .ToList();

        foreach (var pGrp in percGroups)
        {
            int drumNote = pGrp.Key;
            var wav = RenderProbeCached([0], drumNote, 0.14f, 0.32f, isPerc: true);
            var sample = new NativeNoteSample { MidiPitch = drumNote, GateSec = 0.14f, VelocityDyn = 1.0f };
            var seedP = new NativeSidGenome
            {
                Ad = 0x06,
                Sr = 0x42,
                GateTimer = Gt2Constants.DefaultGateTimer,
                FirstWave = Gt2Constants.FirstWaveTestGate,
                WtLen = 2,
                WtLoop = -1,
                PtInit = 0x0400,
                RingModRatio = 1.498f,
                MaxGateSec = 0.14f,
                DurRows = 2,
            };
            seedP.WtWave[0] = 0x81;
            seedP.WtNote[0] = 0xD0;
            seedP.WtWave[1] = 0x11;
            seedP.WtNote[1] = 0x00;

            if (OptimizeDrumPatch(
                wav, sample, seedP,
                (uint)Math.Min(120, _iterations), _seed + (ulong)(10000 + drumNote * 131),
                _sampleRate, primaryIs6581, request.Multispeed,
                out var bestP))
            {
                int? newPercId = AppendGenomeAsInstrument(
                    instruments, tables, bestP,
                    $"AT Drum {drumNote}",
                    baseProg: null,
                    isPerc: true);
                if (newPercId is { } pid)
                {
                    percInstMap[drumNote] = pid;
                    if (request.Layering && instruments.Count < Gt2Constants.MaxInstruments - 2)
                    {
                        var layerDrumG = bestP;
                        layerDrumG.Ad = 0x04;
                        layerDrumG.Sr = 0x26;
                        layerDrumG.WtWave[0] = 0x11;
                        layerDrumG.WtNote[0] = 0x9C;
                        int? drumLayerId = AppendGenomeAsInstrument(
                            instruments, tables, layerDrumG,
                            $"AT DrL {drumNote}",
                            baseProg: null,
                            isPerc: true);
                        if (drumLayerId is { } dlId)
                            instruments[pid - 1].DrumLayerInstId = dlId;
                    }
                }
            }
        }

        return new AutotuneResult
        {
            InstMap = instMap,
            Sections = sections,
            SectionFtPtrs = sectionFtPtrs.Count > 0 ? sectionFtPtrs : null,
            SectionFtPtrsByChip = sectionFtPtrs.Count > 0 ? sectionFtPtrsByChip : null,
            PercInstMap = percInstMap.Count > 0 ? percInstMap : null,
        };
    }

    private static NativeFilterSpec[] BuildFilterGrid()
    {
        var list = new List<NativeFilterSpec>
        {
            new() { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = 0x07 }
        };
        byte[] modes = [Gt2Constants.FilterLp, Gt2Constants.FilterBp, Gt2Constants.FilterHp];
        byte[] cutoffs = [0x28, 0x48, 0x68, 0x90, 0xB8];
        byte[] resonances = [1, 3];
        foreach (byte m in modes)
        {
            foreach (byte c in cutoffs)
            {
                foreach (byte r in resonances)
                {
                    list.Add(new NativeFilterSpec
                    {
                        FiltEnabled = 1,
                        FiltMode = m,
                        FiltCutoff = c,
                        FiltRes = r,
                        FiltVoiceMask = 0x07,
                    });
                }
            }
        }
        return [.. list];
    }

    private static List<QuantizedEvent> PickRepresentativeEvents(List<QuantizedEvent> events, int count)
    {
        if (events.Count <= count)
            return events;
        var ordered = events.OrderBy(e => e.Pitch).ThenBy(e => e.R0).ToList();
        var picked = new List<QuantizedEvent>(count);
        for (int i = 0; i < count; i++)
        {
            int idx = (int)Math.Round(i * (ordered.Count - 1) / (double)Math.Max(1, count - 1));
            picked.Add(ordered[idx]);
        }
        return picked;
    }

    private static unsafe NativeFilterSpec EvalBestFilter(
        List<float[]> refWavs,
        NativeNoteSample[] samples,
        NativeSidGenome[] genomes,
        NativeFilterSpec[] grid,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        NativeFilterSpec? prevSectionFilter = null)
    {
        int n = refWavs.Count;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refWavs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refWavs[i].Length;
            }

            var losses = new float[grid.Length];
            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            fixed (NativeSidGenome* pGenomes = genomes)
            fixed (NativeFilterSpec* pGrid = grid)
            fixed (float* pLosses = losses)
            {
                int rc = NativeDsp.midi2sid_eval_filter_grid(
                    ppWavs, pLens, pSamples, (nuint)n,
                    pGenomes, (nuint)genomes.Length,
                    pGrid, (nuint)grid.Length,
                    sampleRate, is6581, multispeed, 1, brightness, pLosses);
                if (rc != 0)
                    return grid[0];
            }

            int bestIdx = 0;
            float bestLoss = float.MaxValue;
            for (int i = 0; i < losses.Length; i++)
            {
                float shockPenalty = prevSectionFilter is { } pf
                    ? ComputeRoutingShockPenalty(pf, grid[i])
                    : 0.0f;
                float total = losses[i] + shockPenalty;
                if (total < bestLoss)
                {
                    bestLoss = total;
                    bestIdx = i;
                }
            }
            return grid[bestIdx];
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static unsafe bool OptimizeSingleGenome(
        List<float[]> refWavs,
        NativeNoteSample[] samples,
        NativeSidGenome seed,
        NativeFilterSpec filter,
        uint iterations,
        ulong seedVal,
        int voicesMode,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        out NativeSidGenome bestGenome)
    {
        int n = refWavs.Count;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refWavs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refWavs[i].Length;
            }

            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                int rc = NativeDsp.midi2sid_optimize_instrument(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in seed, in filter, iterations, seedVal,
                    voicesMode, sampleRate, is6581, multispeed, brightness,
                    out bestGenome, out _, out _);
                return rc == 0;
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
            {
                if (handles[i].IsAllocated)
                    handles[i].Free();
            }
        }
    }

    private static unsafe NativeSidGenome BuildSeedGenome(
        List<InstrumentDef> instruments,
        SongTables tables,
        int baseInstId,
        float maxGateSec,
        int durRows)
    {
        var g = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0xA8,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0600,
            PtLfoTicks = 28,
            PtLfoSpeed = 8,
            VibCmp = 4,
            VibShift = 4,
            RingModRatio = 1.498f,
            MaxGateSec = maxGateSec,
            DurRows = durRows,
        };
        g.WtWave[0] = 0x41;
        g.WtNote[0] = 0x00;

        if (baseInstId < 1 || baseInstId > instruments.Count)
            return g;

        var ins = instruments[baseInstId - 1];
        g.Ad = ins.Ad;
        g.Sr = ins.Sr;
        g.GateTimer = ins.GateTimer;
        g.FirstWave = ins.FirstWave;
        g.VibDelay = ins.VibDelay;
        g.HasVib = ins.VibDelay > 0 ? (byte)1 : (byte)0;

        if (ins.WtPtr >= 1 && ins.WtPtr <= tables.WtL.Count)
        {
            int idx = ins.WtPtr;
            int cnt = 0;
            while (idx >= 1 && idx <= tables.WtL.Count && cnt < 16)
            {
                byte lw = tables.WtL[idx - 1];
                byte rw = tables.WtR[idx - 1];
                if (lw == Gt2Constants.TableEndJump)
                {
                    if (rw >= ins.WtPtr && rw < ins.WtPtr + cnt)
                        g.WtLoop = (sbyte)(rw - ins.WtPtr);
                    break;
                }
                g.WtWave[cnt] = lw;
                g.WtNote[cnt] = rw;
                cnt++;
                idx++;
            }
            if (cnt > 0)
                g.WtLen = (byte)cnt;
        }

        if (ins.PtPtr >= 1 && ins.PtPtr <= tables.PtL.Count)
        {
            int idx = ins.PtPtr;
            int step = 0;
            while (idx >= 1 && idx <= tables.PtL.Count && step < 8)
            {
                byte lp = tables.PtL[idx - 1];
                byte rp = tables.PtR[idx - 1];
                if (lp == Gt2Constants.TableEndJump)
                    break;
                if (lp >= 0x80)
                {
                    g.PtInit = (ushort)(((lp & 0x0F) << 8) | rp);
                }
                else if (g.PtAttTicks == 0 && step == 1)
                {
                    g.PtAttTicks = lp;
                    g.PtAttDelta = unchecked((sbyte)rp);
                }
                else if (g.PtLfoTicks == 0)
                {
                    g.PtLfoTicks = lp;
                    g.PtLfoSpeed = rp;
                }
                step++;
                idx++;
            }
        }

        return g;
    }

    private static int AppendFilterSpec(SongTables tables, NativeFilterSpec f)
    {
        int startPtr = tables.FtL.Count + 1;
        byte mode = f.FiltMode is >= 0x90 and <= 0xF0 ? f.FiltMode : Gt2Constants.FilterLp;
        byte resMask = (byte)(((f.FiltRes & 0x0F) << 4) | (f.FiltVoiceMask & 0x07));
        tables.FtL.Add(mode);
        tables.FtR.Add(resMask);
        tables.FtL.Add(0x00);
        tables.FtR.Add(f.FiltCutoff);
        tables.FtL.Add(Gt2Constants.TableEndJump);
        tables.FtR.Add(0x00);
        return startPtr;
    }

    private static NativeFilterSpec ReadFilterSpec(SongTables tables, int ftPtr)
    {
        var spec = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x60,
            FiltRes = 2,
            FiltVoiceMask = 0x07,
        };
        if (ftPtr >= 1 && ftPtr <= tables.FtL.Count)
        {
            byte l0 = tables.FtL[ftPtr - 1];
            byte r0 = tables.FtR[ftPtr - 1];
            if (l0 >= 0x80 && l0 != Gt2Constants.TableEndJump)
            {
                spec.FiltMode = (byte)(l0 & 0xF0);
                spec.FiltRes = (byte)((r0 >> 4) & 0x0F);
                spec.FiltVoiceMask = (byte)(r0 & 0x07);
            }
            if (ftPtr + 1 <= tables.FtL.Count && tables.FtL[ftPtr] == 0x00)
                spec.FiltCutoff = tables.FtR[ftPtr];
        }
        return spec;
    }

    private static unsafe int? AppendGenomeAsInstrument(
        List<InstrumentDef> instruments,
        SongTables tables,
        NativeSidGenome g,
        string name,
        int? baseProg,
        bool isPerc)
    {
        int wtLen = Math.Clamp((int)g.WtLen, 1, 16);

        int wtPtr = tables.WtL.Count + 1;
        for (int i = 0; i < wtLen; i++)
        {
            tables.WtL.Add(g.WtWave[i]);
            tables.WtR.Add(g.WtNote[i]);
        }
        tables.WtL.Add(Gt2Constants.TableEndJump);
        byte wtJump = (g.WtLoop >= 0 && g.WtLoop < wtLen) ? (byte)((wtPtr + g.WtLoop) & 0xFF) : (byte)0x00;
        tables.WtR.Add(wtJump);

        bool usesPulse = false;
        for (int i = 0; i < wtLen; i++)
        {
            byte w = g.WtWave[i];
            if (w is >= 0x40 and < 0xE0 && (w & 0x40) != 0)
                usesPulse = true;
        }
        if (g.FirstWave is >= 0x40 and < 0xE0 && (g.FirstWave & 0x40) != 0)
            usesPulse = true;

        int ptPtr = 0;
        if (usesPulse)
        {
            ptPtr = tables.PtL.Count + 1;
            ushort pwInit = (ushort)(g.PtInit & 0x0FFF);
            tables.PtL.Add((byte)(0x80 | ((pwInit >> 8) & 0x0F)));
            tables.PtR.Add((byte)(pwInit & 0xFF));
            if (g.PtAttTicks > 0 && g.PtAttDelta != 0)
            {
                tables.PtL.Add(Math.Min((byte)0x7F, g.PtAttTicks));
                tables.PtR.Add(unchecked((byte)g.PtAttDelta));
            }
            if (g.PtLfoTicks > 0 && g.PtLfoSpeed > 0)
            {
                int lfoStart = tables.PtL.Count + 1;
                byte halfTicks = (byte)Math.Clamp(g.PtLfoTicks / 2, 1, 0x7F);
                byte spd = Math.Clamp(g.PtLfoSpeed, (byte)1, (byte)0x7F);
                tables.PtL.Add(halfTicks);
                tables.PtR.Add(spd);
                tables.PtL.Add(halfTicks);
                tables.PtR.Add(unchecked((byte)(-(sbyte)spd)));
                tables.PtL.Add(Gt2Constants.TableEndJump);
                tables.PtR.Add((byte)(lfoStart & 0xFF));
            }
            else
            {
                tables.PtL.Add(Gt2Constants.TableEndJump);
                tables.PtR.Add(0x00);
            }
        }

        int newId = instruments.Count + 1;
        instruments.Add(new InstrumentDef
        {
            Id = newId,
            Name = name.Length > 15 ? name[..15] : name,
            Ad = g.Ad,
            Sr = g.Sr,
            WtPtr = wtPtr,
            PtPtr = ptPtr,
            FtPtr = 0,
            StPtr = 0,
            VibDelay = g.HasVib != 0 ? g.VibDelay : (byte)0,
            GateTimer = g.GateTimer,
            FirstWave = g.FirstWave,
            IsAutotunedMelodic = !isPerc,
            IsAutotunedPerc = isPerc,
            BaseProg = baseProg,
        });
        return newId;
    }

    private sealed class OptimizedGroupEntry
    {
        public required string ProgKey { get; init; }
        public required int[] Progs { get; init; }
        public required string ShortOrLong { get; init; }
        public int? BaseProg { get; init; }
        public required List<float[]> RefWavs { get; init; }
        public required NativeNoteSample[] Samples { get; init; }
        public required List<int> SectionIds { get; init; }
        public NativeFilterSpec FilterUsed { get; set; }
        public NativeSidGenome Genome { get; set; }
    }

    private static float ComputeRoutingShockPenalty(NativeFilterSpec prevF, NativeFilterSpec candF)
    {
        if (prevF.FiltEnabled == 0 && candF.FiltEnabled == 0)
            return 0.0f;
        if (prevF.FiltEnabled != candF.FiltEnabled)
            return 0.020f;
        float cutDiff = Math.Abs(prevF.FiltCutoff - candF.FiltCutoff) / 255.0f;
        float modePenalty = prevF.FiltMode != candF.FiltMode ? 0.015f : 0.0f;
        return cutDiff > 0.25f ? 0.020f + modePenalty : modePenalty;
    }

    private static unsafe NativeSidGenome RefineLegatoRetrigger(
        float[] refWav,
        NativeNoteSample sample,
        NativeSidGenome genome,
        NativeFilterSpec filter,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness)
    {
        fixed (float* pRef = refWav)
        {
            int rc = NativeDsp.midi2sid_refine_legato_retrigger(
                pRef, (nuint)refWav.Length, in sample, in genome, in filter,
                sampleRate, is6581, multispeed, brightness, out var refined);
            return rc == 0 ? refined : genome;
        }
    }

    private static unsafe bool OptimizeDrumPatch(
        float[] refWav,
        NativeNoteSample sample,
        NativeSidGenome seed,
        uint iterations,
        ulong seedVal,
        uint sampleRate,
        byte is6581,
        int multispeed,
        out NativeSidGenome bestDrum)
    {
        fixed (float* pRef = refWav)
        {
            int rc = NativeDsp.midi2sid_optimize_drum(
                pRef, (nuint)refWav.Length, in sample, in seed,
                iterations, seedVal, sampleRate, is6581, multispeed,
                out bestDrum, out _, out _);
            return rc == 0;
        }
    }

    private static unsafe float EvalGenomeLoss(
        List<float[]> refWavs,
        NativeNoteSample[] samples,
        NativeSidGenome genome,
        NativeFilterSpec filter,
        uint sampleRate,
        byte is6581,
        int multispeed,
        int voicesMode,
        float brightness)
    {
        int n = refWavs.Count;
        var handles = new GCHandle[n];
        var ptrs = new float*[n];
        var lens = new nuint[n];
        try
        {
            for (int i = 0; i < n; i++)
            {
                handles[i] = GCHandle.Alloc(refWavs[i], GCHandleType.Pinned);
                ptrs[i] = (float*)handles[i].AddrOfPinnedObject();
                lens[i] = (nuint)refWavs[i].Length;
            }
            fixed (float** ppWavs = ptrs)
            fixed (nuint* pLens = lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                return NativeDsp.midi2sid_eval_loss(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in genome, in filter, sampleRate, is6581, multispeed, voicesMode, brightness);
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
                if (handles[i].IsAllocated) handles[i].Free();
        }
    }

    private static AutotuneRmVariant? EvaluateRingmodVariant(
        List<float[]> refWavs,
        NativeNoteSample[] samples,
        NativeSidGenome baseG,
        NativeFilterSpec filter,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness)
    {
        float baseLoss = EvalGenomeLoss(refWavs, samples, baseG, filter, sampleRate, is6581, multispeed, 1, brightness);
        float bestLoss = baseLoss;
        AutotuneRmVariant? bestVar = null;

        foreach (byte wave in new byte[] { 0x15, 0x55 })
        {
            foreach (int modSemi in new[] { 7, 12, 19 })
            {
                var candG = baseG;
                unsafe
                {
                    candG.WtWave[0] = wave;
                }
                candG.RingModRatio = (float)Math.Pow(2.0, modSemi / 12.0);
                float loss = EvalGenomeLoss(refWavs, samples, candG, filter, sampleRate, is6581, multispeed, 1, brightness);
                if (loss < bestLoss - 0.015f)
                {
                    bestLoss = loss;
                    bestVar = new AutotuneRmVariant(wave, modSemi, baseG.PtInit);
                }
            }
        }
        return bestVar;
    }

    private static NativeFilterSpec? RefinePerNoteFilterEnvelope(
        List<float[]> refWavs,
        NativeNoteSample[] samples,
        NativeSidGenome genome,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness)
    {
        var candidates = new List<NativeFilterSpec>
        {
            new() { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = 0x07 }
        };
        foreach (byte startCut in new byte[] { 0x90, 0xB8, 0xD8 })
        {
            foreach (sbyte step in new sbyte[] { -4, -8, -12 })
            {
                candidates.Add(new NativeFilterSpec
                {
                    FiltEnabled = 1,
                    FiltMode = Gt2Constants.FilterLp,
                    FiltCutoff = 0x30,
                    FiltRes = 2,
                    FiltVoiceMask = 0x07,
                    FiltEnvStart = startCut,
                    FiltEnvTicks = 12,
                    FiltEnvStep = step,
                });
            }
        }

        float baseLoss = EvalGenomeLoss(refWavs, samples, genome, candidates[0], sampleRate, is6581, multispeed, 1, brightness);
        var best = EvalBestFilter(refWavs, samples, Enumerable.Repeat(genome, refWavs.Count).ToArray(), [.. candidates], sampleRate, is6581, multispeed, brightness);
        if (best.FiltEnabled == 0)
            return null;
        float bestLoss = EvalGenomeLoss(refWavs, samples, genome, best, sampleRate, is6581, multispeed, 1, brightness);
        return bestLoss < baseLoss - 0.015f ? best : null;
    }

    private static List<OptimizedGroupEntry> ClusterEntriesAgglomerative(List<OptimizedGroupEntry> entries, int maxClusters)
    {
        var clusters = entries.Select(e => new List<OptimizedGroupEntry> { e }).ToList();
        while (clusters.Count > maxClusters)
        {
            int bestI = 0, bestJ = 1;
            double bestDist = double.MaxValue;
            for (int i = 0; i < clusters.Count; i++)
            {
                for (int j = i + 1; j < clusters.Count; j++)
                {
                    double d = GenomeDistance(clusters[i][0].Genome, clusters[j][0].Genome);
                    if (d < bestDist)
                    {
                        bestDist = d;
                        bestI = i;
                        bestJ = j;
                    }
                }
            }
            clusters[bestI].AddRange(clusters[bestJ]);
            clusters.RemoveAt(bestJ);
        }

        var merged = new List<OptimizedGroupEntry>(clusters.Count);
        foreach (var cl in clusters)
        {
            var rep = cl[0];
            var allSecs = cl.SelectMany(x => x.SectionIds).Distinct().ToList();
            merged.Add(new OptimizedGroupEntry
            {
                ProgKey = rep.ProgKey,
                Progs = rep.Progs,
                ShortOrLong = rep.ShortOrLong,
                BaseProg = rep.BaseProg,
                RefWavs = rep.RefWavs,
                Samples = rep.Samples,
                SectionIds = allSecs,
                FilterUsed = rep.FilterUsed,
                Genome = rep.Genome,
            });
        }
        return merged;
    }

    private static unsafe double GenomeDistance(NativeSidGenome a, NativeSidGenome b)
    {
        double dist = Math.Abs(((a.Ad >> 4) & 0xF) - ((b.Ad >> 4) & 0xF)) * 0.4
                    + Math.Abs((a.Ad & 0xF) - (b.Ad & 0xF)) * 0.25
                    + Math.Abs(((a.Sr >> 4) & 0xF) - ((b.Sr >> 4) & 0xF)) * 0.35
                    + Math.Abs((a.Sr & 0xF) - (b.Sr & 0xF)) * 0.25;
        if (a.WtLen == 0 || b.WtLen == 0 || a.WtWave[0] != b.WtWave[0])
            dist += 3.0;
        dist += Math.Abs(a.PtInit - b.PtInit) / 1024.0;
        return dist;
    }

    private static NativeFilterSpec[] BuildFineFilterGrid(NativeFilterSpec[] baseGrid, NativeFilterSpec center)
    {
        var list = new List<NativeFilterSpec>(baseGrid);
        if (center.FiltEnabled != 0)
        {
            foreach (int dc in new[] { -16, -8, 8, 16 })
            {
                byte cut = (byte)Math.Clamp(center.FiltCutoff + dc, 0x0C, 0xF4);
                foreach (byte mask in new byte[] { 0x03, 0x05, 0x06, 0x07 })
                {
                    list.Add(center with { FiltCutoff = cut, FiltVoiceMask = mask });
                }
            }
            foreach (int dr in new[] { -1, 1 })
            {
                byte res = (byte)Math.Clamp(center.FiltRes + dr, 0, 15);
                list.Add(center with { FiltRes = res });
            }
        }
        return [.. list.Distinct()];
    }

    private static NativeFilterSpec[] BuildJointMixFilterNeighborhood(NativeFilterSpec center)
    {
        var list = new List<NativeFilterSpec> { center };
        foreach (int dc in new[] { -12, -6, 6, 12 })
        {
            byte cut = (byte)Math.Clamp(center.FiltCutoff + dc, 0x0C, 0xF4);
            list.Add(center with { FiltCutoff = cut });
        }
        foreach (int dr in new[] { -1, 1 })
        {
            byte res = (byte)Math.Clamp(center.FiltRes + dr, 0, 15);
            list.Add(center with { FiltRes = res });
        }
        return [.. list.Distinct()];
    }

    private static unsafe float EvaluateJointMixRmsError(
        List<OptimizedGroupEntry> secEntries,
        NativeFilterSpec candFilter,
        float[] polyRefMix,
        uint sampleRate,
        byte is6581,
        int multispeed)
    {
        var sidMix = new float[polyRefMix.Length];
        var voiceBuf = new float[polyRefMix.Length];
        fixed (float* pVoice = voiceBuf)
        {
            foreach (var entry in secEntries)
            {
                var g = entry.Genome;
                var s = entry.Samples[0];
                nuint n = NativeDsp.midi2sid_synth_genome(
                    in g, in candFilter, s.MidiPitch, s.GateSec, s.VelocityDyn,
                    1, sampleRate, is6581, multispeed, 1, pVoice, (nuint)voiceBuf.Length, out _);
                int len = Math.Min((int)n, sidMix.Length);
                for (int i = 0; i < len; i++)
                    sidMix[i] += voiceBuf[i] / secEntries.Count;
            }
        }

        double sumSq = 0.0;
        for (int i = 0; i < polyRefMix.Length; i++)
        {
            double d = sidMix[i] - polyRefMix[i];
            sumSq += d * d;
        }
        return (float)Math.Sqrt(sumSq / Math.Max(1, polyRefMix.Length));
    }

    private static unsafe bool AreGenomesAcousticallyClose(NativeSidGenome a, NativeSidGenome b)
    {
        if (a.Ad != b.Ad || a.Sr != b.Sr || a.WtLen != b.WtLen || a.WtLoop != b.WtLoop)
            return false;
        for (int i = 0; i < a.WtLen && i < 16; i++)
        {
            if (a.WtWave[i] != b.WtWave[i] || a.WtNote[i] != b.WtNote[i])
                return false;
        }
        return Math.Abs(a.PtInit - b.PtInit) <= 0x40;
    }
}
