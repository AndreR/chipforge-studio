using Midi2Sid.Core.Accompaniment;

namespace Midi2Sid.Core;

public sealed record MidiTrackSummary(
    int TrackIndex,
    int NoteCount,
    int MinPitch,
    int MaxPitch,
    int DefaultProgram,
    bool IsPercussion);

public sealed record PreviewNoteEvent(
    double StartSec,
    double EndSec,
    int VoiceIdx,
    int Pitch,
    byte WaveMask,
    int Prog);

public sealed record AudioPlayerStatus(
    ulong CurrentFrame,
    ulong TotalFrames,
    uint SampleRate,
    bool IsPlaying)
{
    public double CurrentSec => SampleRate > 0 ? CurrentFrame / (double)SampleRate : 0.0;
    public double TotalSec => SampleRate > 0 ? TotalFrames / (double)SampleRate : 0.0;
}

public static unsafe class PreviewAudioService
{
    public const uint DefaultSampleRate = 44100;
    public static IReadOnlyList<PreviewNoteEvent> LastPreviewTimeline { get; private set; } = [];
    public static List<InstrumentDef> LastSidInstruments { get; private set; } = [];
    private static SongTables? _lastTables;
    private static readonly Dictionary<int, List<(byte Wave, byte Note)>> _customWavetables = [];

    public static List<MidiTrackSummary> InspectTracks(string midiPath)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath);
        var list = new List<MidiTrackSummary>();
        for (int i = 0; i < parsed.Tracks.Count; i++)
        {
            var trk = parsed.Tracks[i];
            if (trk.Count == 0)
                continue;
            int minP = trk.Min(n => n.Pitch);
            int maxP = trk.Max(n => n.Pitch);
            int prog = trk[0].Program;
            bool isPerc = trk.Any(n => n.RawDrumNote.HasValue) || GmPrograms.AllPercProgs.Contains(prog);
            list.Add(new MidiTrackSummary(i, trk.Count, minP, maxP, prog, isPerc));
        }
        return list;
    }

    public static List<StrophePlanEntry> BuildDefaultStrophePlan(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        var tracks = ApplyTrackFilter(parsed.Tracks, opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 4000);
        var (baseEvents, _, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: opts.NumSids);

        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        var qEvs = baseEvents;
        int totRows = origTotalRows;
        if (opts.Accompany != AccompanimentMode.Off)
        {
            var registry = AccompanimentStyleRegistry.CreateDefault();
            var ctx = new AccompanimentContext
            {
                Events = qEvs,
                TotalRows = totRows,
                Division = parsed.Division,
                Grid = (int)Math.Round(grid),
                MidiPath = opts.MidiPath,
                Metadata = parsed.Metadata,
                NumSids = opts.NumSids,
                Force = opts.Accompany == AccompanimentMode.On,
                BarRows = meter.BarRows,
                BeatRows = meter.BeatRows,
                TsNum = meter.TsNum,
                TsDen = meter.TsDen,
                IsCompoundTriple = meter.IsCompoundDuple,
            };
            var style = registry.Resolve(opts.AccompanyStyle, ctx);
            var accRes = style.Generate(ctx);
            qEvs = accRes.Events;
            if (accRes.TotalRows > 0) totRows = accRes.TotalRows;
        }

        return MedievalTheory.BuildDefaultStrophePlan(qEvs, totRows, opts.Strophes);
    }

    public static ulong LoadMidiPreview(
        string midiPath,
        string? sf2Path,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        IReadOnlySet<int>? activeTracks = null)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath);
        var byTrack = trackOverrides?.ToDictionary(o => o.TrackIndex);
        var tempos = parsed.Tempos.OrderBy(t => t.Tick).ToList();
        int div = Math.Max(1, parsed.Division);

        double TickToSec(int tick)
        {
            if (tempos.Count == 0)
            {
                double bpm = parsed.MainBpm > 0 ? parsed.MainBpm : 120.0;
                return (tick / (double)div) * (60.0 / bpm);
            }
            double sec = 0.0;
            int prevTick = 0;
            int curTempoUs = tempos[0].TempoUs;
            foreach (var (tTick, tUs) in tempos)
            {
                if (tick <= tTick)
                    break;
                if (tTick > prevTick)
                {
                    sec += ((tTick - prevTick) / (double)div) * (curTempoUs / 1_000_000.0);
                    prevTick = tTick;
                }
                curTempoUs = tUs;
            }
            if (tick > prevTick)
                sec += ((tick - prevTick) / (double)div) * (curTempoUs / 1_000_000.0);
            return sec;
        }

        var notes = new List<NativeMidiPreviewNote>(1024);
        var timeline = new List<PreviewNoteEvent>(1024);
        int melodicChCounter = 0;
        for (int ti = 0; ti < parsed.Tracks.Count; ti++)
        {
            if (activeTracks is not null && !activeTracks.Contains(ti))
                continue;
            TrackOverride? ov = null;
            if (byTrack is not null && byTrack.TryGetValue(ti, out ov) && !ov.Enabled)
                continue;

            var trk = parsed.Tracks[ti];
            if (trk.Count == 0)
                continue;

            bool isPerc = ov?.Role == TrackRoleOverride.Percussion || trk.Any(n => n.RawDrumNote.HasValue);
            int ch = isPerc ? 9 : melodicChCounter++;
            if (!isPerc && ch >= 9) ch++;
            ch = Math.Min(15, ch);

            foreach (var n in trk)
            {
                double startSec = TickToSec(n.StartTick);
                double endSec = TickToSec(n.StartTick + Math.Max(1, n.DurTick));
                double durSec = Math.Max(0.03, endSec - startSec);
                int prog = ov?.ProgramOverride ?? n.Program;
                int clampedPitch = Math.Clamp(n.Pitch, 0, 127);
                int clampedProg = Math.Clamp(prog, 0, 127);
                notes.Add(new NativeMidiPreviewNote
                {
                    StartSec = (float)startSec,
                    DurSec = (float)durSec,
                    Channel = ch,
                    Pitch = clampedPitch,
                    Vel = Math.Clamp(n.Velocity, 1, 127),
                    Prog = clampedProg,
                });
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ti % 9, clampedPitch, isPerc ? (byte)0x81 : (byte)0x21, clampedProg));
            }
        }

        LastPreviewTimeline = timeline;
        if (notes.Count == 0)
        {
            NativeDsp.midi2sid_audio_stop();
            return 0;
        }

        var arr = notes.ToArray();
        fixed (NativeMidiPreviewNote* pNotes = arr)
        {
            return (ulong)NativeDsp.midi2sid_audio_load_midi_preview(
                string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
                pNotes,
                (nuint)arr.Length,
                DefaultSampleRate);
        }
    }

    public static (ulong TotalFrames, int VoiceCount) LoadSidPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        var tracks = ApplyTrackFilter(parsed.Tracks, opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        int numSids = Math.Clamp(opts.NumSids, 1, 3);
        int totalVoices = numSids * 3;

        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 6000);
        var (baseEvents, _, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: numSids);

        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        double domUs = parsed.MainBpm > 10.0 ? (60_000_000.0 / parsed.MainBpm) : 500_000.0;
        double secPerRow = Math.Clamp((grid / Math.Max(1, parsed.Division)) * (domUs / 1_000_000.0), 0.04, 0.40);

        var qEvs = baseEvents;
        int totRows = origTotalRows;
        string resolvedStyle = "none";

        if (opts.Accompany != AccompanimentMode.Off)
        {
            var registry = AccompanimentStyleRegistry.CreateDefault();
            var ctx = new AccompanimentContext
            {
                Events = qEvs,
                TotalRows = totRows,
                Division = parsed.Division,
                Grid = (int)Math.Round(grid),
                MidiPath = opts.MidiPath,
                Metadata = parsed.Metadata,
                NumSids = numSids,
                Force = opts.Accompany == AccompanimentMode.On,
                BarRows = meter.BarRows,
                BeatRows = meter.BeatRows,
                TsNum = meter.TsNum,
                TsDen = meter.TsDen,
                IsCompoundTriple = meter.IsCompoundDuple,
            };
            var style = registry.Resolve(opts.AccompanyStyle, ctx);
            var accRes = style.Generate(ctx);
            qEvs = accRes.Events;
            resolvedStyle = accRes.ResolvedStyleId;
            if (accRes.TotalRows > 0) totRows = accRes.TotalRows;
        }

        if (opts.Strophes != 1 && (opts.Accompany != AccompanimentMode.Off || opts.Strophes is >= 2 || opts.StrophePlan is { Count: > 0 }))
        {
            var stropheRes = MedievalTheory.ExpandShortPieceStrophes(
                qEvs, origTotalRows, parsed.Division, (int)Math.Round(grid), opts.MidiPath, parsed.Metadata, resolvedStyle, numSids,
                forcedStrophes: opts.Strophes, strophePlan: opts.StrophePlan);
            qEvs = stropheRes.Events;
            totRows = stropheRes.NewTotalRows;
        }

        string sidModelStr = opts.SidModel == SidChipModel.Mos6581 ? "6581" : "8580";
        IAutotuneHook? autotuneHook = opts.Autotune ? new RustAutotuneHook(opts.SoundFontPath) : null;
        var alloc = ChannelAllocator.AllocateThreeChannels(
            qEvs, totRows,
            autotune: opts.Autotune,
            secPerRow: secPerRow,
            sidModel: sidModelStr,
            barRows: meter.BarRows,
            autotuneHook: autotuneHook,
            multispeed: ms,
            reverb: opts.Reverb,
            maxRamBytes: opts.MaxRamBytes,
            voiceAlloc: opts.VoiceAlloc.ToCliString(),
            brightness: opts.Brightness,
            filterRouting: opts.FilterRouting.ToCliString(),
            audibilityMode: opts.AudibilityMode.ToCliString(),
            layering: opts.Layering,
            numSids: numSids);

        LastSidInstruments = alloc.Instruments;
        _lastTables = alloc.Tables;

        var sounding = alloc.SoundingEvents ?? [];
        var previewNotes = new List<NativeSidPreviewNote>(sounding.Count);
        var timeline = new List<PreviewNoteEvent>(sounding.Count);
        foreach (var ev in sounding)
        {
            if (ev.Ch < 0 || ev.Ch >= totalVoices)
                continue;
            if (activeVoices is not null && !activeVoices.Contains(ev.Ch))
                continue;

            int instId = (ev.Ch < alloc.ChRows.Length && ev.R0 >= 0 && ev.R0 < alloc.ChRows[ev.Ch].Length && alloc.ChRows[ev.Ch][ev.R0].Inst > 0)
                ? alloc.ChRows[ev.Ch][ev.R0].Inst
                : 1;
            var ins = alloc.Instruments.FirstOrDefault(x => x.Id == instId) ?? alloc.Instruments.FirstOrDefault();
            if (ins is null)
                continue;

            int durRows = Math.Max(1, ev.R1 - ev.R0);
            var genome = BuildGenomeFromInstrument(ins, alloc.Tables, durRows);
            double startSec = ev.R0 * secPerRow;
            double durSec = Math.Max(0.03, durRows * secPerRow);
            int clampedPitch = Math.Clamp(ev.Pitch, 12, 108);
            byte waveMask = genome.WtWave[0];
            previewNotes.Add(new NativeSidPreviewNote
            {
                StartSec = (float)startSec,
                DurSec = (float)durSec,
                Pitch = clampedPitch,
                DynVal = (float)Math.Clamp(ev.Dyn, 0.1, 1.0),
                Genome = genome,
                Filter = default,
                HasFilter = 0,
            });
            timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ev.Ch, clampedPitch, waveMask, ev.Prog));
        }

        LastPreviewTimeline = timeline;
        if (previewNotes.Count == 0)
        {
            NativeDsp.midi2sid_audio_stop();
            return (0, totalVoices);
        }

        var arr = previewNotes.ToArray();
        byte is6581 = opts.SidModel == SidChipModel.Mos6581 ? (byte)1 : (byte)0;
        fixed (NativeSidPreviewNote* pNotes = arr)
        {
            ulong frames = (ulong)NativeDsp.midi2sid_audio_load_sid_preview(
                pNotes, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
            return (frames, totalVoices);
        }
    }

    public static bool Play() => NativeDsp.midi2sid_audio_play() != 0;
    public static void Pause() => NativeDsp.midi2sid_audio_pause();
    public static void Stop() => NativeDsp.midi2sid_audio_stop();
    public static void Seek(ulong frame) => NativeDsp.midi2sid_audio_seek((nuint)frame);
    public static void SetLoop(ulong startFrame, ulong endFrame) => NativeDsp.midi2sid_audio_set_loop((nuint)startFrame, (nuint)endFrame);
    public static void SetSpeed(uint speedPct) => NativeDsp.midi2sid_audio_set_speed(speedPct);

    public static AudioPlayerStatus GetStatus()
    {
        NativeDsp.midi2sid_audio_status(out var frame, out var total, out var sr, out var playing);
        return new AudioPlayerStatus(frame, total, sr, playing != 0);
    }

    public static void GetScopeAndSpectrum(float[] scopeBuf, float[] spectrumBins)
    {
        fixed (float* pScope = scopeBuf)
        fixed (float* pBins = spectrumBins)
        {
            NativeDsp.midi2sid_audio_get_scope(
                pScope, (nuint)scopeBuf.Length,
                pBins, (nuint)spectrumBins.Length);
        }
    }

    public static void GetScopeAndSpectrumAt(ulong framePos, float[] scopeBuf, float[] spectrumBins)
    {
        fixed (float* pScope = scopeBuf)
        fixed (float* pBins = spectrumBins)
        {
            NativeDsp.midi2sid_audio_get_scope_at(
                (nuint)framePos,
                pScope, (nuint)scopeBuf.Length,
                pBins, (nuint)spectrumBins.Length);
        }
    }

    public static void AuditionSidInstrument(InstrumentDef ins, int pitch = 60, bool is6581 = false, int multispeed = 1)
    {
        var tables = _lastTables ?? new SongTables();
        var genome = BuildGenomeFromInstrument(ins, tables, 12);
        var note = new NativeSidPreviewNote
        {
            StartSec = 0.0f,
            DurSec = 0.45f,
            Pitch = Math.Clamp(pitch, 24, 96),
            DynVal = 0.95f,
            Genome = genome,
            Filter = default,
            HasFilter = 0,
        };
        LastPreviewTimeline = [new PreviewNoteEvent(0.0, 0.45, 0, note.Pitch, genome.WtWave[0], 0)];
        NativeDsp.midi2sid_audio_load_sid_preview(&note, 1, DefaultSampleRate, is6581 ? (byte)1 : (byte)0, multispeed);
        NativeDsp.midi2sid_audio_play();
    }

    public static void EnsureDefaultSidInstrumentsLoaded(bool is6581 = false, int multispeed = 1)
    {
        if (LastSidInstruments.Count > 0 && _lastTables is not null)
            return;
        var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), is6581 ? "6581" : "8580", multispeed);
        LastSidInstruments = built.Instruments;
        _lastTables = built.Tables;
    }

    public static void SetInstrumentWavetableSteps(InstrumentDef ins, IReadOnlyList<(byte Wave, byte Note)> steps)
    {
        _customWavetables[ins.Id] = [.. steps];
    }

    public static List<(int Step, byte Wave, byte Note)> GetInstrumentWavetableSteps(InstrumentDef ins)
    {
        if (_customWavetables.TryGetValue(ins.Id, out var custom))
        {
            return custom.Select((s, i) => (i + 1, s.Wave, s.Note)).ToList();
        }
        var steps = new List<(int, byte, byte)>();
        var tables = _lastTables;
        if (tables is null || ins.WtPtr <= 0)
            return steps;
        int idx = ins.WtPtr - 1;
        int step = 1;
        while (idx < tables.WtL.Count && step <= 32)
        {
            byte w = tables.WtL[idx];
            byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
            steps.Add((step, w, n));
            if (w == 0xFF)
                break;
            idx++;
            step++;
        }
        return steps;
    }

    public static InstrumentDef CreateCustomInstrument(string name = "Custom SID")
    {
        int nextId = LastSidInstruments.Count > 0 ? LastSidInstruments.Max(i => i.Id) + 1 : 1;
        var ins = new InstrumentDef
        {
            Id = nextId,
            Name = name,
            Ad = 0x1A,
            Sr = 0xA6,
            FirstWave = 0x09,
            GateTimer = 0x02,
            VibDelay = 0x14,
            WtPtr = 1
        };
        _customWavetables[ins.Id] = [(0x41, 0x00), (0xFF, 0x01)];
        var list = LastSidInstruments.ToList();
        list.Add(ins);
        LastSidInstruments = list;
        return ins;
    }

    public static InstrumentDef BuildInstrumentFromSf2Progs(
        string? sf2Path,
        int[] gmProgs,
        string name,
        bool is6581,
        int multispeed = 1,
        double brightness = 0.0)
    {
        int[] progs = gmProgs.Length > 0 ? gmProgs : [73];
        const uint sr = 44100;
        const int pitch = 60;
        const float gateSec = 0.45f;
        const float totalSec = 0.65f;

        nuint needed;
        fixed (int* pProgs = progs)
        {
            needed = NativeDsp.midi2sid_render_sf2_probe(
                string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
                pProgs, (nuint)progs.Length, pitch, gateSec, totalSec, sr, 0, null, 0);
        }
        float[] refWav = new float[Math.Max(1, (int)needed)];
        fixed (int* pProgs = progs)
        fixed (float* pWav = refWav)
        {
            NativeDsp.midi2sid_render_sf2_probe(
                string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
                pProgs, (nuint)progs.Length, pitch, gateSec, totalSec, sr, 0, pWav, (nuint)refWav.Length);
        }

        var seed = new NativeSidGenome
        {
            Ad = 0x19,
            Sr = 0xA6,
            GateTimer = 0x02,
            FirstWave = 0x09,
            WtLen = 2,
            WtLoop = 1,
            DurRows = 12,
            MaxGateSec = 2.0f
        };
        seed.WtWave[0] = 0x41; seed.WtNote[0] = 0x00;
        seed.WtWave[1] = 0x21; seed.WtNote[1] = 0x00;

        var sample = new NativeNoteSample { MidiPitch = pitch, GateSec = gateSec, VelocityDyn = 0.95f };
        NativeSidGenome best = seed;
        fixed (float* pWav = refWav)
        {
            float* ptr = pWav;
            nuint len = (nuint)refWav.Length;
            NativeDsp.midi2sid_optimize_instrument(
                &ptr, &len, &sample, 1,
                in seed, default,
                120, 1364, 1, sr,
                is6581 ? (byte)1 : (byte)0, multispeed, (float)brightness,
                out best, out _, out _);
        }

        int nextId = LastSidInstruments.Count > 0 ? LastSidInstruments.Max(i => i.Id) + 1 : 1;
        var ins = new InstrumentDef
        {
            Id = nextId,
            Name = name,
            Ad = best.Ad,
            Sr = best.Sr,
            GateTimer = best.GateTimer,
            FirstWave = best.FirstWave,
            VibDelay = best.VibDelay,
            WtPtr = 1
        };

        var wt = new List<(byte Wave, byte Note)>();
        int wtLen = Math.Clamp((int)best.WtLen, 1, 16);
        for (int i = 0; i < wtLen; i++)
            wt.Add((best.WtWave[i], best.WtNote[i]));
        byte loopTarget = best.WtLoop >= 0 && best.WtLoop < wtLen ? (byte)(best.WtLoop + 1) : (byte)0;
        wt.Add((0xFF, loopTarget));
        _customWavetables[ins.Id] = wt;

        var list = LastSidInstruments.ToList();
        list.Add(ins);
        LastSidInstruments = list;
        return ins;
    }

    public static bool ExportWav(string path) =>
        !string.IsNullOrWhiteSpace(path) && NativeDsp.midi2sid_audio_export_wav(path) != 0;

    public static void AuditionGmNote(int gmProg, int pitch = 60, string? sf2Path = null, bool isPerc = false)
    {
        var note = new NativeMidiPreviewNote
        {
            StartSec = 0.0f,
            DurSec = 0.45f,
            Channel = isPerc ? 9 : 0,
            Pitch = Math.Clamp(pitch, 24, 108),
            Vel = 105,
            Prog = Math.Clamp(gmProg, 0, 127),
        };
        LastPreviewTimeline = [new PreviewNoteEvent(0.0, 0.45, 0, note.Pitch, isPerc ? (byte)0x81 : (byte)0x21, note.Prog)];
        NativeDsp.midi2sid_audio_load_midi_preview(
            string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
            &note, 1, DefaultSampleRate);
        NativeDsp.midi2sid_audio_play();
    }

    private static NativeSidGenome BuildGenomeFromInstrument(InstrumentDef ins, SongTables tables, int durRows)
    {
        var g = new NativeSidGenome
        {
            Ad = ins.Ad,
            Sr = ins.Sr,
            GateTimer = ins.GateTimer,
            FirstWave = ins.FirstWave,
            DurRows = durRows,
            MaxGateSec = 4.0f,
        };

        int wtCount = 0;
        if (_customWavetables.TryGetValue(ins.Id, out var customWt))
        {
            for (int i = 0; i < customWt.Count && wtCount < 16; i++)
            {
                var (w, n) = customWt[i];
                if (w == 0xFF)
                {
                    g.WtLoop = (sbyte)(n > 0 ? Math.Min(wtCount - 1, n - 1) : -1);
                    break;
                }
                g.WtWave[wtCount] = w;
                g.WtNote[wtCount] = n;
                wtCount++;
            }
        }
        else if (ins.WtPtr > 0)
        {
            int idx = ins.WtPtr - 1;
            while (idx < tables.WtL.Count && wtCount < 16)
            {
                byte w = tables.WtL[idx];
                byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
                if (w == 0xFF)
                {
                    g.WtLoop = (sbyte)(n > 0 ? Math.Min(wtCount - 1, Math.Max(0, n - ins.WtPtr)) : -1);
                    break;
                }
                g.WtWave[wtCount] = w;
                g.WtNote[wtCount] = n;
                wtCount++;
                idx++;
            }
        }
        g.WtLen = (byte)Math.Max(1, wtCount);
        if (wtCount == 0)
        {
            g.WtWave[0] = 0x21;
            g.WtNote[0] = 0x00;
            g.WtLoop = -1;
        }
        return g;
    }

    private static List<List<MidiNoteRaw>> ApplyTrackFilter(
        List<List<MidiNoteRaw>> rawTracks,
        IReadOnlyList<TrackOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return rawTracks;
        var byIdx = overrides.ToDictionary(o => o.TrackIndex);
        var res = new List<List<MidiNoteRaw>>(rawTracks.Count);
        for (int i = 0; i < rawTracks.Count; i++)
        {
            if (!byIdx.TryGetValue(i, out var ov)) { res.Add(rawTracks[i]); continue; }
            if (!ov.Enabled) { res.Add([]); continue; }
            res.Add(ov.ProgramOverride is { } p
                ? rawTracks[i].Select(n => n with { Program = Math.Clamp(p, 0, 127) }).ToList()
                : rawTracks[i]);
        }
        return res;
    }
}
