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

        // 1. Evaluate section filters via native parallel filter grid
        var sectionFtPtrs = new Dictionary<int, int>();
        var sectionFtPtrsByChip = new Dictionary<int, Dictionary<int, int>>();
        for (int ci = 0; ci < numSids; ci++)
            sectionFtPtrsByChip[ci] = new Dictionary<int, int>();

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
                    var wav = RenderProbeCached(progs, ev.Pitch, gateSec, totalSec, isPerc: false);
                    refWavs.Add(wav);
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

                    if (bestFilt.FiltEnabled != 0)
                    {
                        int ftPtr = AppendFilterSpec(tables, bestFilt);
                        sectionFtPtrsByChip[ci][secId] = ftPtr;
                        if (ci == 0)
                            sectionFtPtrs[secId] = ftPtr;
                    }
                }
            }
        }

        // 2. Optimize melodic instrument groups
        var instMap = new Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int>();
        int clusterBudget = request.MaxClustersOverride ?? 14;

        var melodicGroups = request.ActiveCleanEvents
            .GroupBy(ev =>
            {
                string pk = string.Join(",", ev.Progs.OrderBy(p => p));
                int durBin = MidiParser.QuantizeDurationToMusicalBin(Math.Max(1, ev.R1 - ev.R0), request.SecPerRow);
                string shortOrLong = durBin <= 3 ? "short" : "long";
                return (ProgKey: pk, ShortOrLong: shortOrLong);
            })
            .OrderByDescending(g => g.Count())
            .Take(clusterBudget)
            .ToList();

        byte primaryIs6581 = chipModels[0].Contains("6581", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)0;
        var defaultFilter = new NativeFilterSpec
        {
            FiltEnabled = 0,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x60,
            FiltRes = 2,
            FiltVoiceMask = 0x03,
        };
        if (sectionFtPtrs.TryGetValue(0, out int sec0FtPtr))
            defaultFilter = ReadFilterSpec(tables, sec0FtPtr);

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

            int baseId = SidTables.MapProgsAndRoleToInst(repEvs[0].Progs, 1, false, false, false, repEvs[0].Vel);
            var seedG = BuildSeedGenome(instruments, tables, baseId, maxGate, avgDurRows);

            if (OptimizeSingleGenome(
                refWavs, samples, seedG, defaultFilter,
                (uint)_iterations, _seed + (ulong)(groupIdx++ * 7919),
                1, _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                out var bestG))
            {
                int? newInstId = AppendGenomeAsInstrument(
                    instruments, tables, bestG,
                    $"AT {grp.Key.ProgKey} {grp.Key.ShortOrLong[0]}",
                    baseProg: progs.Length > 0 ? progs[0] : null,
                    isPerc: false);

                if (newInstId is { } idVal)
                {
                    instMap[(null, grp.Key.ProgKey, null, null, grp.Key.ShortOrLong)] = idVal;
                    instMap.TryAdd((null, grp.Key.ProgKey, null, null, null), idVal);
                }
            }
        }

        // 3. Optimize percussion instruments if slots/table space remain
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

            var noFilt = new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x60, FiltRes = 1, FiltVoiceMask = 0x03 };
            if (OptimizeSingleGenome(
                [wav], [sample], seedP, noFilt,
                (uint)Math.Min(80, _iterations), _seed + (ulong)(10000 + drumNote * 131),
                1, _sampleRate, primaryIs6581, request.Multispeed, (float)request.Brightness,
                out var bestP))
            {
                int? newPercId = AppendGenomeAsInstrument(
                    instruments, tables, bestP,
                    $"AT Drum {drumNote}",
                    baseProg: null,
                    isPerc: true);
                if (newPercId is { } pid)
                    percInstMap[drumNote] = pid;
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
            float bestLoss = losses[0];
            for (int i = 1; i < losses.Length; i++)
            {
                if (losses[i] < bestLoss)
                {
                    bestLoss = losses[i];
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
}
