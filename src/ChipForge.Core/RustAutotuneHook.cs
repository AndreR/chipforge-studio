using System.Runtime.InteropServices;
using ChipForge.Core.Audio2Sid;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

public sealed class RustAutotuneHook : IAutotuneHook
{
    internal const double DefaultMaxMergeLossIncrease = 0.05;
    internal static double MaxMergeLossIncrease { get; set; } = DefaultMaxMergeLossIncrease;

    private readonly string? _soundFontPath;
    private readonly SidFontStack? _sidFontStack;
    private readonly AudioRefMap? _audioRefMap;
    private readonly bool _autotuneAlways;
    private readonly int _iterations;
    private readonly ulong _seed;
    private readonly uint _sampleRate;
    private readonly NativeSearchOptions? _searchOptions;

    public RustAutotuneHook(
        string? soundFontPath = null,
        int iterations = 140,
        ulong seed = 1364,
        uint sampleRate = 22050,
        AutotuneEffort? effort = null,
        SidFontStack? sidFontStack = null,
        AudioRefMap? audioRefMap = null,
        bool autotuneAlways = false)
    {
        _soundFontPath = soundFontPath;
        _sidFontStack = sidFontStack;
        _audioRefMap = audioRefMap;
        _autotuneAlways = autotuneAlways;
        _seed = seed;
        if (effort is { } eff)
        {
            var preset = SearchOptionsPresets.Get(eff);
            _searchOptions = preset.Options;
            _iterations = iterations != 140 ? Math.Max(20, iterations) : (int)preset.Iterations;
            _sampleRate = sampleRate != 22050 ? Math.Max(8000u, sampleRate) : preset.SampleRateHint;
        }
        else
        {
            _searchOptions = null;
            _iterations = Math.Max(20, iterations);
            _sampleRate = Math.Max(8000u, sampleRate);
        }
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
        if (request.ActiveCleanEvents.Count == 0 && request.PercEvents.Count == 0)
            return new AutotuneResult();

        var instMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>();
        var eventInstMap = new Dictionary<int, int>();
        var percInstMap = new Dictionary<int, int>();
        var lufsProfiles = new Dictionary<string, LoudnessProfileEntry>(StringComparer.Ordinal);

        IReadOnlyList<QuantizedEvent> melodicEvents = request.ActiveCleanEvents;
        IReadOnlyList<QuantizedEvent> percEvents = request.PercEvents;

        // When AudioRefMap is paired with a SidFontStack (and not AutotuneAlways),
        // resolve programs/drums absent from AudioRefMap via SidFontStack first, then fall back to SF2 for anything remaining.
        if (_audioRefMap is not null && _sidFontStack is not null && !_autotuneAlways)
        {
            var coveredMelodic = new List<QuantizedEvent>();
            var uncoveredMelodic = new List<QuantizedEvent>();
            foreach (var ev in request.ActiveCleanEvents)
            {
                if (_audioRefMap.TryGetMelodicSnippets(ev.Prog, ev.Progs, out _))
                    coveredMelodic.Add(ev);
                else
                    uncoveredMelodic.Add(ev);
            }

            var coveredPerc = new List<QuantizedEvent>();
            var uncoveredPerc = new List<QuantizedEvent>();
            foreach (var ev in request.PercEvents)
            {
                if (ev.RawDrumNote is int dn && _audioRefMap.TryGetDrumSnippet(dn, out _))
                    coveredPerc.Add(ev);
                else
                    uncoveredPerc.Add(ev);
            }

            if (uncoveredMelodic.Count > 0 || uncoveredPerc.Count > 0)
            {
                var sidFontHook = new SidFontAutotuneHook(_sidFontStack, fallbackHook: null);
                var sfRes = sidFontHook.AutotuneSongInstruments(request with
                {
                    ActiveCleanEvents = uncoveredMelodic,
                    PercEvents = uncoveredPerc,
                });

                foreach (var kv in sfRes.InstMap)
                    instMap.TryAdd(kv.Key, kv.Value);
                if (sfRes.EventInstMap is not null)
                {
                    foreach (var kv in sfRes.EventInstMap)
                        eventInstMap.TryAdd(kv.Key, kv.Value);
                }
                if (sfRes.PercInstMap is not null)
                {
                    foreach (var kv in sfRes.PercInstMap)
                        percInstMap.TryAdd(kv.Key, kv.Value);
                }
                if (sfRes.LufsProfiles is not null)
                {
                    foreach (var kv in sfRes.LufsProfiles)
                        lufsProfiles.TryAdd(kv.Key, kv.Value);
                }

                var missingMelodic = uncoveredMelodic
                    .Where(e => sfRes.EventInstMap is null || !sfRes.EventInstMap.ContainsKey(e.Id))
                    .ToList();
                var missingPerc = uncoveredPerc
                    .Where(e => e.RawDrumNote is not int dn || sfRes.PercInstMap is null || !sfRes.PercInstMap.ContainsKey(dn))
                    .ToList();

                coveredMelodic.AddRange(missingMelodic);
                coveredPerc.AddRange(missingPerc);

                if (coveredMelodic.Count == 0 && coveredPerc.Count == 0)
                {
                    return new AutotuneResult
                    {
                        InstMap = instMap,
                        EventInstMap = eventInstMap.Count > 0 ? eventInstMap : null,
                        Sections = sfRes.Sections,
                        PercInstMap = percInstMap.Count > 0 ? percInstMap : null,
                        LufsProfiles = lufsProfiles.Count > 0 ? lufsProfiles : null,
                    };
                }
            }

            melodicEvents = coveredMelodic;
            percEvents = coveredPerc;
        }

        if (!NativeDsp.IsAvailable())
            return new AutotuneResult
            {
                InstMap = instMap,
                EventInstMap = eventInstMap.Count > 0 ? eventInstMap : null,
                PercInstMap = percInstMap.Count > 0 ? percInstMap : null,
                LufsProfiles = lufsProfiles.Count > 0 ? lufsProfiles : null,
            };

        var instruments = request.Instruments;
        var tables = request.Tables;
        int numSids = Math.Clamp(request.NumSids, 1, 3);
        var chipModels = DualSid.ResolveSidModels(request.SidModel, numSids, request.SidModels);

        int maxRow = request.ActiveCleanEvents.Count > 0 ? request.ActiveCleanEvents.Max(e => e.R1) : 1;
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
                nuint n = NativeDsp.chipforge_render_sf2_probe(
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

        if (allowFilter && filterGrid.Length > 0 && melodicEvents.Count > 0)
        {
            for (int secId = 0; secId < sections.Count; secId++)
            {
                var (r0, r1) = sections[secId];
                var secEvs = melodicEvents
                    .Where(e => e.R0 >= r0 && e.R0 < r1)
                    .ToList();
                if (secEvs.Count == 0)
                    secEvs = melodicEvents.ToList();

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

                    if (TryPickAudioRefSample(ev.Prog, progs, ev.Pitch, gateSec, out var refWav, out var refSample))
                    {
                        refWavs.Add(refWav);
                        samples[i] = refSample;
                    }
                    else
                    {
                        refWavs.Add(RenderProbeCached(progs, ev.Pitch, gateSec, totalSec, isPerc: false));
                        samples[i] = new NativeNoteSample
                        {
                            MidiPitch = ev.Pitch,
                            GateSec = gateSec,
                            VelocityDyn = (float)Math.Clamp(ev.Dyn, 0.2, 1.0),
                        };
                    }
                    int baseId = SidTables.MapProgsAndRoleToInst(ev.Progs, 1, false, false, false, ev.Vel);
                    seedGenomes[i] = BuildSeedGenome(instruments, tables, baseId, samples[i].GateSec, ev.R1 - ev.R0, request.Multispeed);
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

        var melodicGroups = melodicEvents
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
            List<float[]> refWavs;
            NativeNoteSample[] samples;
            float maxGate = 0.0f;
            int avgDurRows = 0;
            bool fromAudioRef = false;

            if (TrySelectGroupAudioRefSamples(
                repEvs[0].Prog, progs, repEvs, grp.Key.ShortOrLong, request.SecPerRow,
                out var audioRefWavs, out var audioRefSamples))
            {
                refWavs = audioRefWavs;
                samples = audioRefSamples;
                fromAudioRef = true;
                for (int i = 0; i < samples.Length; i++)
                    maxGate = Math.Max(maxGate, samples[i].GateSec);
                for (int i = 0; i < repEvs.Count; i++)
                    avgDurRows += Math.Max(1, repEvs[i].R1 - repEvs[i].R0);
                avgDurRows = Math.Max(1, avgDurRows / repEvs.Count);
            }
            else
            {
                refWavs = new List<float[]>(repEvs.Count);
                samples = new NativeNoteSample[repEvs.Count];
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
            }

            int repSecId = ResolveSectionId(repEvs[0].R0);
            var usedFilter = sectionFiltersByChip[0].TryGetValue(repSecId, out var sf1) ? sf1 : defaultFilter;
            int baseId = SidTables.MapProgsAndRoleToInst(repEvs[0].Progs, 1, false, false, false, repEvs[0].Vel);
            var seedG = BuildSeedGenome(instruments, tables, baseId, maxGate, avgDurRows, request.Multispeed);
            if (_sidFontStack is not null && progs.Length > 0)
            {
                string regHint = SidFontAutotuneHook.ClassifyRegister(repEvs[0].Pitch);
                string durHint = SidFontAutotuneHook.ClassifyDuration(maxGate);
                string velHint = SidFontAutotuneHook.ClassifyVelocity(repEvs[0].Vel, repEvs[0].Dyn);
                var sfWarm = SidFontAutotuneHook.ResolveWarmStartSeed(
                    _sidFontStack, progs[0], regHint, durHint, velHint, "retrigger", chipModels, allowFilter);
                if (sfWarm is { } warm)
                {
                    seedG = warm.Genome;
                    seedG.MaxGateSec = maxGate;
                    seedG.DurRows = avgDurRows;
                    if (allowFilter && warm.Filter.FiltEnabled != 0 && usedFilter.FiltEnabled == 0)
                        usedFilter = warm.Filter;
                }
            }

            if (OptimizeSingleGenome(
                refWavs, samples, seedG, usedFilter,
                (uint)_iterations, _seed + (ulong)(groupIdx++ * 7919),
                1, _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                _searchOptions,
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
                    FromAudioRef = fromAudioRef,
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

                uint polishIters = _searchOptions.HasValue ? Math.Min(36u, (uint)_iterations) : 36u;
                if (OptimizeSingleGenome(
                    entry.RefWavs, entry.Samples, entry.Genome, newFilt,
                    polishIters, _seed + (ulong)(groupIdx++ * 104729),
                    1, _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                    _searchOptions,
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

        var emitter = new TableEmitter(tables);

        // Commit final section filters (after Filter 2 + Joint-Mix 2d) to SongTables.FTBL
        var sectionFtPtrs = new Dictionary<int, int>();
        var sectionFtPtrsByChip = new Dictionary<int, Dictionary<int, int>>();
        for (int ci = 0; ci < numSids; ci++)
        {
            bool chipIs6581 = chipModels[ci].Contains("6581", StringComparison.OrdinalIgnoreCase);
            sectionFtPtrsByChip[ci] = new Dictionary<int, int>();
            foreach (var (secId, fSpec) in sectionFiltersByChip[ci])
            {
                if (fSpec.FiltEnabled != 0)
                {
                    int ftPtr = emitter.AppendFilterProgram(tables, in fSpec, chipIs6581);
                    if (ftPtr > 0)
                    {
                        sectionFtPtrsByChip[ci][secId] = ftPtr;
                        if (ci == 0)
                            sectionFtPtrs[secId] = ftPtr;
                    }
                }
            }
        }

        // Agglomerative clustering by loss increase on sample union when groups exceed clusterBudget
        if (optimizedEntries.Count > clusterBudget)
        {
            optimizedEntries = ClusterEntriesAgglomerative(
                optimizedEntries, clusterBudget,
                _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness);
        }

        // Post-optimization cross-section genome deduplication, per-note filter envelopes, RingMod & Dual-Voice/Cross-SID layering
        var committedGenomes = new List<(NativeSidGenome Genome, int InstId)>();
        bool primaryIs6581Chip = primaryIs6581 != 0;

        foreach (var entry in optimizedEntries)
        {
            var entryGenome = entry.Genome;
            var effectiveFilter = entry.FilterUsed;
            NativeFilterSpec? perNoteFiltToExport = null;

            // Per-note filter refinement when section filter is bypassed
            if (allowFilter && entry.FilterUsed.FiltEnabled == 0)
            {
                if (_searchOptions is { } varOpts && entry.FromAudioRef
                    && TryRefineInstrumentVariants(
                        entry.RefWavs, entry.Samples, entryGenome,
                        _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                        in varOpts, out var varRes)
                    && varRes.HasFiltered1v != 0
                    && varRes.Filtered1vLoss < varRes.Dry1vLoss - 0.015f)
                {
                    entryGenome = varRes.Filtered1vGenome;
                    effectiveFilter = varRes.Filtered1vFilter;
                    perNoteFiltToExport = varRes.Filtered1vFilter;
                }
                else
                {
                    var perNoteFilt = RefinePerNoteFilterEnvelope(
                        entry.RefWavs, entry.Samples, entryGenome,
                        _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness);
                    if (perNoteFilt is { } pnf)
                    {
                        effectiveFilter = pnf;
                        perNoteFiltToExport = pnf;
                    }
                }
            }

            int? mergedInstId = null;
            if (perNoteFiltToExport is null)
            {
                foreach (var (existingG, existingId) in committedGenomes)
                {
                    if (AreGenomesAcousticallyClose(entryGenome, existingG))
                    {
                        mergedInstId = existingId;
                        break;
                    }
                }
            }

            int? finalId = mergedInstId ?? GenomeTables.ExportGenomeAsInstrument(
                instruments, tables, emitter, in entryGenome,
                $"AT {entry.ProgKey} {entry.ShortOrLong[0]}",
                baseProg: entry.BaseProg,
                isPerc: false,
                perNoteFilter: perNoteFiltToExport,
                is6581: primaryIs6581Chip);

            if (finalId is { } idVal)
            {
                if (mergedInstId is null)
                {
                    committedGenomes.Add((entryGenome, idVal));
                    var instDef = instruments[idVal - 1];

                    var melProfile = LoudnessProfiler.MeasureGenomeProfile(
                        in entryGenome, in effectiveFilter, primaryIs6581Chip, request.Multispeed);
                    instDef.LufsProfile = melProfile;
                    lufsProfiles[idVal.ToString()] = melProfile;

                    // RingMod Bell Variant evaluation
                    bool isRmProg = entry.Progs.Any(p => GmPrograms.RingModBellProgs.Contains(p) || request.ExtraRingmodProgs.Contains(p));
                    if (isRmProg)
                    {
                        instDef.AutotuneRmVariant = EvaluateRingmodVariant(
                            entry.RefWavs, entry.Samples, entryGenome, effectiveFilter,
                            _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness);
                    }

                    // Dual-Voice / Cross-SID Layer evaluation
                    if (request.Layering && committedGenomes.Count < Gt2Constants.MaxInstruments - 10)
                    {
                        bool crossHandled = false;
                        if (numSids >= 2 && _searchOptions is { } crossOpts && (entry.FromAudioRef || _iterations >= 400)
                            && TryRefineCrossSidVariants(
                                entryGenome, effectiveFilter, entry.RefWavs, entry.Samples,
                                _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                                in crossOpts, out var crossRes))
                        {
                            float base1vLoss = EvalGenomeLoss(
                                entry.RefWavs, entry.Samples, entryGenome, effectiveFilter,
                                _sampleRate, primaryIs6581, request.Multispeed, 1, (float)request.Brightness);

                            bool use3v = numSids >= 3 && crossRes.HasCross3v != 0 && crossRes.Cross3vLoss < base1vLoss - 0.015f
                                && (crossRes.HasCross2v == 0 || crossRes.Cross3vLoss < crossRes.Cross2vLoss - 0.010f);
                            bool use2v = !use3v && crossRes.HasCross2v != 0 && crossRes.Cross2vLoss < base1vLoss - 0.015f;

                            if (use3v || use2v)
                            {
                                var layerSpecs = new List<ExtraVoiceLayerSpec>();
                                (NativeSidGenome G, NativeFilterSpec F, float Detune, byte Vol)[] extraArr = use3v
                                    ? [
                                        (crossRes.Cross3vGenome1, crossRes.Cross3vFilter1, crossRes.Cross3vDetuneCents1, Math.Clamp(crossRes.Cross3vLayerVol1, (byte)1, (byte)15)),
                                        (crossRes.Cross3vGenome2, crossRes.Cross3vFilter2, crossRes.Cross3vDetuneCents2, Math.Clamp(crossRes.Cross3vLayerVol2, (byte)1, (byte)15)),
                                      ]
                                    : [
                                        (crossRes.Cross2vGenome1, crossRes.Cross2vFilter1, crossRes.Cross2vDetuneCents1, Math.Clamp(crossRes.Cross2vLayerVol1, (byte)1, (byte)15)),
                                      ];

                                for (int li = 0; li < extraArr.Length; li++)
                                {
                                    var (lg, lf, lDet, lVol) = extraArr[li];
                                    int? lid = GenomeTables.ExportGenomeAsInstrument(
                                        instruments, tables, emitter, in lg,
                                        $"ATC{li + 2} {entry.ProgKey}",
                                        baseProg: entry.BaseProg,
                                        isPerc: false,
                                        perNoteFilter: lf.FiltEnabled != 0 ? lf : null,
                                        is6581: primaryIs6581Chip);
                                    if (lid is { } lIdVal)
                                    {
                                        var layerProf = LoudnessProfiler.MeasureGenomeProfile(
                                            in lg, in lf, primaryIs6581Chip, request.Multispeed);
                                        instruments[lIdVal - 1].LufsProfile = layerProf;
                                        lufsProfiles[lIdVal.ToString()] = layerProf;
                                        layerSpecs.Add(new ExtraVoiceLayerSpec(
                                            InstId: lIdVal,
                                            CrossChip: true,
                                            TargetChipOffset: li + 1,
                                            DetuneCents: lDet,
                                            LayerVol: lVol));
                                    }
                                }

                                if (layerSpecs.Count > 0)
                                {
                                    instDef.ExtraLayers = layerSpecs;
                                    instDef.DualLayerInstId = layerSpecs[0].InstId;
                                    crossHandled = true;
                                }
                            }
                        }

                        if (!crossHandled)
                        {
                            float loss1v = EvalGenomeLoss(
                                entry.RefWavs, entry.Samples, entryGenome, effectiveFilter,
                                _sampleRate, primaryIs6581, request.Multispeed, 1, (float)request.Brightness);
                            float loss2v = EvalGenomeLoss(
                                entry.RefWavs, entry.Samples, entryGenome, effectiveFilter,
                                _sampleRate, primaryIs6581, request.Multispeed, 2, (float)request.Brightness);
                            if (loss2v < loss1v - 0.025f)
                            {
                                var layerG = entryGenome;
                                layerG.PtInit = (ushort)((entryGenome.PtInit + 0x0280) & 0x0FFF);
                                int? layerId = AppendGenomeAsInstrument(
                                    instruments, tables, emitter, layerG,
                                    $"ATL {entry.ProgKey}",
                                    baseProg: entry.BaseProg,
                                    isPerc: false);
                                if (layerId is { } lId)
                                {
                                    instDef.DualLayerInstId = lId;
                                    var layerProfile = LoudnessProfiler.MeasureGenomeProfile(
                                        in layerG, in effectiveFilter, primaryIs6581Chip, request.Multispeed);
                                    instruments[lId - 1].LufsProfile = layerProfile;
                                    lufsProfiles[lId.ToString()] = layerProfile;
                                }
                            }
                        }
                    }
                }

                foreach (int secId in entry.SectionIds)
                    instMap[(secId, entry.ProgKey, null, null, entry.ShortOrLong)] = idVal;

                instMap.TryAdd((null, entry.ProgKey, null, null, entry.ShortOrLong), idVal);
                instMap.TryAdd((null, entry.ProgKey, null, null, null), idVal);

                if (entry.MemberAliases is { Count: > 0 } aliases)
                {
                    foreach (var (mProgKey, mShortOrLong, mSecs) in aliases)
                    {
                        foreach (int secId in mSecs)
                            instMap.TryAdd((secId, mProgKey, null, null, mShortOrLong), idVal);
                        instMap.TryAdd((null, mProgKey, null, null, mShortOrLong), idVal);
                        instMap.TryAdd((null, mProgKey, null, null, null), idVal);
                    }
                }
            }
        }

        // 3. Specialized Drum Autotuner (chipforge_optimize_drum_ex / 2sid_ex + optional 2-voice DrumLayerInstId)
        var percGroups = percEvents
            .Where(e => e.RawDrumNote.HasValue)
            .GroupBy(e => e.RawDrumNote!.Value)
            .OrderByDescending(g => g.Count())
            .Take(6)
            .ToList();
        var emptyDrumFilter = new NativeFilterSpec();

        foreach (var pGrp in percGroups)
        {
            int drumNote = pGrp.Key;
            float[] wav;
            NativeNoteSample sample;
            bool drumFromAudioRef = false;
            if (_audioRefMap is not null
                && _audioRefMap.TryGetDrumSnippet(drumNote, out var drumSnip)
                && drumSnip.GetSamplesAtRate((int)_sampleRate) is { Length: > 0 } drumRefWav)
            {
                wav = drumRefWav;
                sample = new NativeNoteSample
                {
                    MidiPitch = drumSnip.MidiPitch > 0 ? drumSnip.MidiPitch : drumNote,
                    GateSec = drumSnip.GateSec > 0f ? Math.Clamp(drumSnip.GateSec, 0.04f, 1.50f) : 0.14f,
                    VelocityDyn = Math.Clamp(drumSnip.VelocityDyn, 0.2f, 1.0f),
                };
                drumFromAudioRef = true;
            }
            else
            {
                wav = RenderProbeCached([0], drumNote, 0.14f, 0.32f, isPerc: true);
                sample = new NativeNoteSample { MidiPitch = drumNote, GateSec = 0.14f, VelocityDyn = 1.0f };
            }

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
                MaxGateSec = sample.GateSec,
                DurRows = 2,
            };
            seedP.WtWave[0] = 0x81;
            seedP.WtNote[0] = 0xD0;
            seedP.WtWave[1] = 0x11;
            seedP.WtNote[1] = 0x00;

            if (_sidFontStack?.ResolveGmPercussion(drumNote) is { } percWarm)
            {
                var pTier = SidFontStack.SelectBestTier(percWarm.Cell, 1, chipModels, allowFilter, 16);
                if (pTier is not null && pTier.Tier.Layers.Count > 0)
                    seedP = pTier.Tier.Layers[0].ResolveGenome();
            }

            uint drumIters = (uint)Math.Min(120, _iterations);
            ulong drumSeed = _seed + (ulong)(10000 + drumNote * 131);

            if (numSids >= 2 && request.Layering && (drumFromAudioRef || _searchOptions.HasValue)
                && OptimizeDrum2Sid(wav, sample, seedP, drumIters, drumSeed, _sampleRate, primaryIs6581, request.Multispeed, out var drum2Res))
            {
                NativeFilterSpec? f1Opt = drum2Res.F1.FiltEnabled != 0 ? drum2Res.F1 : null;
                int? newPercId = GenomeTables.ExportGenomeAsInstrument(
                    instruments, tables, emitter, in drum2Res.G1,
                    $"AT Drum {drumNote}",
                    baseProg: null,
                    isPerc: true,
                    perNoteFilter: f1Opt,
                    is6581: primaryIs6581Chip);
                if (newPercId is { } pid)
                {
                    percInstMap[drumNote] = pid;
                    var drumProfile = LoudnessProfiler.MeasureGenomeProfile(
                        in drum2Res.G1, in drum2Res.F1, primaryIs6581Chip, request.Multispeed);
                    instruments[pid - 1].LufsProfile = drumProfile;
                    lufsProfiles[pid.ToString()] = drumProfile;

                    if (drum2Res.Has2sid != 0 && percInstMap.Count < 12)
                    {
                        NativeFilterSpec? f2Opt = drum2Res.F2.FiltEnabled != 0 ? drum2Res.F2 : null;
                        int? drumLayerId = GenomeTables.ExportGenomeAsInstrument(
                            instruments, tables, emitter, in drum2Res.G2,
                            $"AT DrL {drumNote}",
                            baseProg: null,
                            isPerc: true,
                            perNoteFilter: f2Opt,
                            is6581: primaryIs6581Chip);
                        if (drumLayerId is { } dlId)
                        {
                            instruments[pid - 1].DrumLayerInstId = dlId;
                            var drumLayerProfile = LoudnessProfiler.MeasureGenomeProfile(
                                in drum2Res.G2, in drum2Res.F2, primaryIs6581Chip, request.Multispeed);
                            instruments[dlId - 1].LufsProfile = drumLayerProfile;
                            lufsProfiles[dlId.ToString()] = drumLayerProfile;
                        }
                    }
                }
            }
            else if (OptimizeDrumPatch(
                wav, sample, seedP,
                drumIters, drumSeed,
                _sampleRate, primaryIs6581, request.Multispeed,
                out var bestP))
            {
                int? newPercId = AppendGenomeAsInstrument(
                    instruments, tables, emitter, bestP,
                    $"AT Drum {drumNote}",
                    baseProg: null,
                    isPerc: true);
                if (newPercId is { } pid)
                {
                    percInstMap[drumNote] = pid;
                    var drumProfile = LoudnessProfiler.MeasureGenomeProfile(
                        in bestP, in emptyDrumFilter, primaryIs6581Chip, request.Multispeed);
                    instruments[pid - 1].LufsProfile = drumProfile;
                    lufsProfiles[pid.ToString()] = drumProfile;

                    if (request.Layering && percInstMap.Count < 12)
                    {
                        var layerDrumG = bestP;
                        layerDrumG.Ad = 0x04;
                        layerDrumG.Sr = 0x26;
                        layerDrumG.WtWave[0] = 0x11;
                        layerDrumG.WtNote[0] = 0x9C;
                        int? drumLayerId = AppendGenomeAsInstrument(
                            instruments, tables, emitter, layerDrumG,
                            $"AT DrL {drumNote}",
                            baseProg: null,
                            isPerc: true);
                        if (drumLayerId is { } dlId)
                        {
                            instruments[pid - 1].DrumLayerInstId = dlId;
                            var drumLayerProfile = LoudnessProfiler.MeasureGenomeProfile(
                                in layerDrumG, in emptyDrumFilter, primaryIs6581Chip, request.Multispeed);
                            instruments[dlId - 1].LufsProfile = drumLayerProfile;
                            lufsProfiles[dlId.ToString()] = drumLayerProfile;
                        }
                    }
                }
            }
        }

        return new AutotuneResult
        {
            InstMap = instMap,
            EventInstMap = eventInstMap.Count > 0 ? eventInstMap : null,
            Sections = sections,
            SectionFtPtrs = sectionFtPtrs.Count > 0 ? sectionFtPtrs : null,
            SectionFtPtrsByChip = sectionFtPtrs.Count > 0 ? sectionFtPtrsByChip : null,
            PercInstMap = percInstMap.Count > 0 ? percInstMap : null,
            LufsProfiles = lufsProfiles.Count > 0 ? lufsProfiles : null,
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
                int rc = NativeDsp.chipforge_eval_filter_grid(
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
        NativeSearchOptions? searchOptions,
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
                int rc;
                if (searchOptions is { } opts)
                {
                    rc = NativeDsp.chipforge_optimize_instrument_ex(
                        ppWavs, pLens, pSamples, (nuint)n,
                        in seed, in filter, iterations, seedVal,
                        voicesMode, sampleRate, is6581, multispeed, brightness,
                        out bestGenome, out _, out _, in opts);
                }
                else
                {
                    rc = NativeDsp.chipforge_optimize_instrument(
                        ppWavs, pLens, pSamples, (nuint)n,
                        in seed, in filter, iterations, seedVal,
                        voicesMode, sampleRate, is6581, multispeed, brightness,
                        out bestGenome, out _, out _);
                }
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
        int durRows,
        int multispeed = 1)
    {
        if (baseInstId < 1 || baseInstId > instruments.Count)
        {
            var def = new NativeSidGenome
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
            def.WtWave[0] = 0x41;
            def.WtNote[0] = 0x00;
            return def;
        }

        var ins = instruments[baseInstId - 1];
        var (g, _, _) = GenomeTables.ReadGenome(ins, tables, multispeed);
        if (g.WtLen == 0)
        {
            g.WtLen = 1;
            g.WtLoop = -1;
            g.WtWave[0] = 0x41;
            g.WtNote[0] = 0x00;
        }
        g.MaxGateSec = maxGateSec;
        g.DurRows = durRows;
        return g;
    }

    private static int? AppendGenomeAsInstrument(
        List<InstrumentDef> instruments,
        SongTables tables,
        TableEmitter emitter,
        NativeSidGenome g,
        string name,
        int? baseProg,
        bool isPerc) =>
        GenomeTables.ExportGenomeAsInstrument(
            instruments, tables, emitter, in g, name, baseProg: baseProg, isPerc: isPerc);

    internal sealed class OptimizedGroupEntry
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
        public bool FromAudioRef { get; init; }
        public List<(string ProgKey, string ShortOrLong, List<int> SectionIds)>? MemberAliases { get; init; }
    }

    private bool TryPickAudioRefSample(
        int primaryProg,
        int[] candidateProgs,
        int targetPitch,
        float targetGateSec,
        out float[] wav,
        out NativeNoteSample sample)
    {
        wav = [];
        sample = default;
        if (_audioRefMap is null || !_audioRefMap.TryGetMelodicSnippets(primaryProg, candidateProgs, out var snips))
            return false;

        AudioRefSnippet? best = null;
        float bestScore = float.MaxValue;
        foreach (var s in snips)
        {
            float score = Math.Abs(s.MidiPitch - targetPitch) + Math.Abs(s.GateSec - targetGateSec) * 6.0f;
            if (score < bestScore)
            {
                bestScore = score;
                best = s;
            }
        }

        if (best?.GetSamplesAtRate((int)_sampleRate) is not { Length: > 0 } loaded)
            return false;

        wav = loaded;
        sample = new NativeNoteSample
        {
            MidiPitch = Math.Clamp(best.MidiPitch, 12, 108),
            GateSec = Math.Clamp(best.GateSec > 0f ? best.GateSec : targetGateSec, 0.05f, 3.0f),
            VelocityDyn = Math.Clamp(best.VelocityDyn, 0.2f, 1.0f),
        };
        return true;
    }

    private bool TrySelectGroupAudioRefSamples(
        int primaryProg,
        int[] candidateProgs,
        List<QuantizedEvent> repEvs,
        string shortOrLong,
        double secPerRow,
        out List<float[]> refWavs,
        out NativeNoteSample[] samples)
    {
        refWavs = [];
        samples = [];
        if (_audioRefMap is null || !_audioRefMap.TryGetMelodicSnippets(primaryProg, candidateProgs, out var snips))
            return false;

        List<AudioRefSnippet> chosen;
        if (snips.Count <= 3)
        {
            chosen = snips.OrderBy(s => s.MidiPitch).ThenBy(s => s.GateSec).ToList();
        }
        else
        {
            var picked = new List<AudioRefSnippet>(3);
            var used = new HashSet<AudioRefSnippet>();
            bool wantShort = string.Equals(shortOrLong, "short", StringComparison.OrdinalIgnoreCase);

            foreach (var ev in repEvs)
            {
                float evGate = (float)Math.Clamp((ev.R1 - ev.R0) * secPerRow, 0.06, 1.20);
                AudioRefSnippet? best = null;
                float bestScore = float.MaxValue;
                foreach (var s in snips)
                {
                    if (used.Contains(s))
                        continue;
                    bool snipShort = s.GateSec < 0.45f;
                    float durPenalty = snipShort == wantShort ? 0.0f : 6.0f;
                    float score = Math.Abs(s.MidiPitch - ev.Pitch) + Math.Abs(s.GateSec - evGate) * 4.0f + durPenalty;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = s;
                    }
                }
                if (best is not null)
                {
                    used.Add(best);
                    picked.Add(best);
                }
            }
            chosen = picked.Count > 0 ? picked : snips.Take(3).ToList();
        }

        var wavList = new List<float[]>(chosen.Count);
        var sampleList = new List<NativeNoteSample>(chosen.Count);
        foreach (var s in chosen)
        {
            var loaded = s.GetSamplesAtRate((int)_sampleRate);
            if (loaded is null || loaded.Length == 0)
                continue;
            wavList.Add(loaded);
            sampleList.Add(new NativeNoteSample
            {
                MidiPitch = Math.Clamp(s.MidiPitch, 12, 108),
                GateSec = Math.Clamp(s.GateSec > 0f ? s.GateSec : 0.35f, 0.05f, 3.0f),
                VelocityDyn = Math.Clamp(s.VelocityDyn, 0.2f, 1.0f),
            });
        }

        if (wavList.Count == 0)
            return false;

        refWavs = wavList;
        samples = [.. sampleList];
        return true;
    }

    private static unsafe bool TryRefineInstrumentVariants(
        List<float[]> refWavs,
        NativeNoteSample[] samples,
        NativeSidGenome dryWinner,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions searchOptions,
        out NativeInstrumentVariantsResult result)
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
                int rc = NativeDsp.chipforge_refine_instrument_variants_ex(
                    ppWavs, pLens, pSamples, (nuint)n,
                    in dryWinner, sampleRate, is6581, multispeed, brightness,
                    in searchOptions, out result);
                return rc == 0;
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
                if (handles[i].IsAllocated) handles[i].Free();
        }
    }

    private static unsafe bool TryRefineCrossSidVariants(
        NativeSidGenome baseG1,
        NativeFilterSpec baseF1,
        List<float[]> refWavs,
        NativeNoteSample[] samples,
        uint sampleRate,
        byte is6581,
        int multispeed,
        float brightness,
        in NativeSearchOptions searchOptions,
        out NativeCrossSidVariantsResult result)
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
                int rc = NativeDsp.chipforge_refine_cross_sid_variants_ex(
                    in baseG1, in baseF1, ppWavs, pLens, pSamples, (nuint)n,
                    sampleRate, is6581, multispeed, brightness,
                    in searchOptions, out result);
                return rc == 0;
            }
        }
        finally
        {
            for (int i = 0; i < n; i++)
                if (handles[i].IsAllocated) handles[i].Free();
        }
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
            int rc = NativeDsp.chipforge_refine_legato_retrigger(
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
            int rc = NativeDsp.chipforge_optimize_drum_ex(
                pRef, (nuint)refWav.Length, in sample, in seed,
                iterations, seedVal, sampleRate, is6581, multispeed, 0,
                out bestDrum, out _, out _, out _);
            return rc == 0;
        }
    }

    private static unsafe bool OptimizeDrum2Sid(
        float[] refWav,
        NativeNoteSample sample,
        NativeSidGenome seed,
        uint iterations,
        ulong seedVal,
        uint sampleRate,
        byte is6581,
        int multispeed,
        out NativeDrum2SidResult result)
    {
        fixed (float* pRef = refWav)
        {
            int rc = NativeDsp.chipforge_optimize_drum_2sid_ex(
                pRef, (nuint)refWav.Length, in sample, in seed,
                iterations, seedVal, sampleRate, is6581, multispeed,
                out result);
            return rc == 0;
        }
    }

    internal static unsafe float EvalGenomeLoss(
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
                return NativeDsp.chipforge_eval_loss(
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

    private sealed class ClusterState
    {
        public required int Id { get; init; }
        public required List<OptimizedGroupEntry> Members { get; init; }
        public required List<float[]> UnionRefWavs { get; init; }
        public required NativeNoteSample[] UnionSamples { get; init; }
        public required List<int> UnionSectionIds { get; init; }
        public required OptimizedGroupEntry Rep { get; init; }
        public required float RepLoss { get; init; }
    }

    private static (List<float[]> Wavs, NativeNoteSample[] Samples) BuildUnionSamples(IEnumerable<OptimizedGroupEntry> members)
    {
        var wavs = new List<float[]>();
        var samples = new List<NativeNoteSample>();
        foreach (var m in members)
        {
            int count = Math.Min(m.RefWavs.Count, m.Samples.Length);
            for (int i = 0; i < count; i++)
            {
                var w = m.RefWavs[i];
                var s = m.Samples[i];
                bool duplicate = false;
                for (int k = 0; k < wavs.Count; k++)
                {
                    if (ReferenceEquals(wavs[k], w)
                        && samples[k].MidiPitch == s.MidiPitch
                        && Math.Abs(samples[k].GateSec - s.GateSec) < 1e-6f
                        && Math.Abs(samples[k].VelocityDyn - s.VelocityDyn) < 1e-6f)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate)
                {
                    wavs.Add(w);
                    samples.Add(s);
                }
            }
        }
        return (wavs, [.. samples]);
    }

    internal static List<OptimizedGroupEntry> ClusterEntriesAgglomerative(
        List<OptimizedGroupEntry> entries,
        int maxClusters,
        uint sampleRate = 22050,
        byte is6581 = 0,
        int multispeed = 1,
        float brightness = 0.0f,
        double? maxMergeLossIncrease = null)
    {
        if (entries.Count <= 1 || entries.Count <= maxClusters)
            return entries;

        double threshold = maxMergeLossIncrease ?? MaxMergeLossIncrease;
        int nextClusterId = 0;
        var clusters = new List<ClusterState>(entries.Count);

        foreach (var e in entries)
        {
            var (uWavs, uSamples) = BuildUnionSamples([e]);
            float ownLoss = uSamples.Length > 0
                ? EvalGenomeLoss(uWavs, uSamples, e.Genome, e.FilterUsed, sampleRate, is6581, multispeed, 1, brightness)
                : 0.0f;
            clusters.Add(new ClusterState
            {
                Id = nextClusterId++,
                Members = [e],
                UnionRefWavs = uWavs,
                UnionSamples = uSamples,
                UnionSectionIds = e.SectionIds.Distinct().OrderBy(x => x).ToList(),
                Rep = e,
                RepLoss = ownLoss,
            });
        }

        var pairCache = new Dictionary<(int IdA, int IdB), (double Cost, float LossWithA, float LossWithB)>();

        (double Cost, float LossWithA, float LossWithB) GetPairCost(ClusterState a, ClusterState b)
        {
            var key = a.Id < b.Id ? (a.Id, b.Id) : (b.Id, a.Id);
            if (pairCache.TryGetValue(key, out var cached))
                return a.Id < b.Id ? cached : (cached.Cost, cached.LossWithB, cached.LossWithA);

            var (unionWavs, unionSamples) = BuildUnionSamples([.. a.Members, .. b.Members]);
            float lossA = EvalGenomeLoss(unionWavs, unionSamples, a.Rep.Genome, a.Rep.FilterUsed, sampleRate, is6581, multispeed, 1, brightness);
            float lossB = EvalGenomeLoss(unionWavs, unionSamples, b.Rep.Genome, b.Rep.FilterUsed, sampleRate, is6581, multispeed, 1, brightness);
            double betterLoss = Math.Min(lossA, lossB);

            int nA = a.UnionSamples.Length;
            int nB = b.UnionSamples.Length;
            double baseline = (a.RepLoss * (double)nA + b.RepLoss * (double)nB) / Math.Max(1, nA + nB);
            double cost = betterLoss - baseline;

            if (a.Id < b.Id)
                pairCache[key] = (cost, lossA, lossB);
            else
                pairCache[key] = (cost, lossB, lossA);

            return (cost, lossA, lossB);
        }

        while (clusters.Count > maxClusters)
        {
            int bestI = 0;
            int bestJ = 1;
            double bestCost = double.MaxValue;
            float bestLossA = 0.0f;
            float bestLossB = 0.0f;

            for (int i = 0; i < clusters.Count; i++)
            {
                for (int j = i + 1; j < clusters.Count; j++)
                {
                    var (cost, lA, lB) = GetPairCost(clusters[i], clusters[j]);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestI = i;
                        bestJ = j;
                        bestLossA = lA;
                        bestLossB = lB;
                    }
                }
            }

            if (bestCost > threshold)
                break;

            var cI = clusters[bestI];
            var cJ = clusters[bestJ];
            var mergedMembers = new List<OptimizedGroupEntry>(cI.Members.Count + cJ.Members.Count);
            mergedMembers.AddRange(cI.Members);
            mergedMembers.AddRange(cJ.Members);

            var (mergedWavs, mergedSamples) = BuildUnionSamples(mergedMembers);
            var mergedSections = mergedMembers.SelectMany(x => x.SectionIds).Distinct().OrderBy(x => x).ToList();

            OptimizedGroupEntry bestRep;
            float bestRepLoss;
            if (mergedMembers.Count == 2)
            {
                if (bestLossA <= bestLossB)
                {
                    bestRep = cI.Rep;
                    bestRepLoss = bestLossA;
                }
                else
                {
                    bestRep = cJ.Rep;
                    bestRepLoss = bestLossB;
                }
            }
            else
            {
                bestRep = mergedMembers[0];
                bestRepLoss = float.MaxValue;
                foreach (var m in mergedMembers)
                {
                    float mLoss = EvalGenomeLoss(
                        mergedWavs, mergedSamples, m.Genome, m.FilterUsed,
                        sampleRate, is6581, multispeed, 1, brightness);
                    if (mLoss < bestRepLoss)
                    {
                        bestRepLoss = mLoss;
                        bestRep = m;
                    }
                }
            }

            // Prune stale cache entries referencing merged cluster IDs
            var staleKeys = pairCache.Keys.Where(k => k.IdA == cI.Id || k.IdB == cI.Id || k.IdA == cJ.Id || k.IdB == cJ.Id).ToList();
            foreach (var sk in staleKeys)
                pairCache.Remove(sk);

            clusters[bestI] = new ClusterState
            {
                Id = nextClusterId++,
                Members = mergedMembers,
                UnionRefWavs = mergedWavs,
                UnionSamples = mergedSamples,
                UnionSectionIds = mergedSections,
                Rep = bestRep,
                RepLoss = bestRepLoss,
            };
            clusters.RemoveAt(bestJ);
        }

        var merged = new List<OptimizedGroupEntry>(clusters.Count);
        foreach (var cl in clusters)
        {
            var rep = cl.Rep;
            var aliases = cl.Members
                .Select(m => (m.ProgKey, m.ShortOrLong, m.SectionIds.Distinct().OrderBy(x => x).ToList()))
                .ToList();
            merged.Add(new OptimizedGroupEntry
            {
                ProgKey = rep.ProgKey,
                Progs = rep.Progs,
                ShortOrLong = rep.ShortOrLong,
                BaseProg = rep.BaseProg,
                RefWavs = cl.UnionRefWavs,
                Samples = cl.UnionSamples,
                SectionIds = cl.UnionSectionIds,
                FilterUsed = rep.FilterUsed,
                Genome = rep.Genome,
                MemberAliases = aliases,
            });
        }
        return merged;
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
                nuint n = NativeDsp.chipforge_synth_genome(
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
        if (a.Ad != b.Ad || a.Sr != b.Sr || a.GateTimer != b.GateTimer || a.FirstWave != b.FirstWave
            || a.WtLen != b.WtLen || a.WtLoop != b.WtLoop)
            return false;
        for (int i = 0; i < a.WtLen && i < 16; i++)
        {
            if (a.WtWave[i] != b.WtWave[i] || a.WtNote[i] != b.WtNote[i])
                return false;
        }
        bool aVib = a.VibDelay > 0 || a.HasVib != 0;
        bool bVib = b.VibDelay > 0 || b.HasVib != 0;
        if (aVib != bVib)
            return false;
        if (aVib && (a.VibDelay != b.VibDelay || a.VibCmp != b.VibCmp || a.VibShift != b.VibShift))
            return false;
        if (a.PtAttTicks != b.PtAttTicks || a.PtAttDelta != b.PtAttDelta
            || a.PtLfoTicks != b.PtLfoTicks || a.PtLfoSpeed != b.PtLfoSpeed)
            return false;
        return Math.Abs(a.PtInit - b.PtInit) <= 0x40;
    }
}
