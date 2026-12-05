using System.Runtime.InteropServices;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.Audio2Sid;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

public sealed record MidiTrackSummary(
    int TrackIndex,
    int NoteCount,
    int MinPitch,
    int MaxPitch,
    int DefaultProgram,
    bool IsPercussion,
    double StartFrac = 0.0,
    double EndFrac = 1.0,
    double AvgPitch = 60.0);

public sealed record PreviewNoteEvent(
    double StartSec,
    double EndSec,
    int VoiceIdx,
    int Pitch,
    byte WaveMask,
    int Prog,
    int SidInstId = 0,
    string? SidInstName = null);

public sealed record AudioPlayerStatus(
    ulong CurrentFrame,
    ulong TotalFrames,
    uint SampleRate,
    bool IsPlaying)
{
    public double CurrentSec => SampleRate > 0 ? CurrentFrame / (double)SampleRate : 0.0;
    public double TotalSec => SampleRate > 0 ? TotalFrames / (double)SampleRate : 0.0;
}

public sealed record PreviewTimelineMeta(
    int BarsPerStrophe,
    int StropheCount,
    int TotalBars,
    double TotalSec,
    double BarDurationSec,
    int TsNum,
    int TsDen);

public static unsafe class PreviewAudioService
{
    public const uint DefaultSampleRate = 44100;
    public static IReadOnlyList<PreviewNoteEvent> LastPreviewTimeline { get; private set; } = [];
    public static int LastSidPreviewChipCount { get; private set; }
    public static PreviewTimelineMeta? LastTimelineMeta { get; private set; }
    public static PreviewTrackerSnapshot? LastTrackerSnapshot { get; private set; }
    public static List<InstrumentDef> LastSidInstruments { get; private set; } = [];
    private static readonly Lock _stateLock = new();
    private static SongTables? _lastTables;
    private static readonly Dictionary<int, List<(byte Wave, byte Note)>> _customWavetables = [];
    private static readonly Dictionary<int, NativeSidGenome> _customGenomes = [];
    private static readonly Dictionary<int, NativeFilterSpec> _customFilters = [];
    private static readonly Dictionary<int, string> _customRegressionInfo = [];
    private static readonly Dictionary<int, InstrumentVariantRule> _variantRules = [];

    public static List<MidiTrackSummary> InspectTracks(string midiPath)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath);
        int maxEndTick = parsed.Tracks
            .SelectMany(t => t)
            .Select(n => n.StartTick + Math.Max(1, n.DurTick))
            .DefaultIfEmpty(1)
            .Max();
        var list = new List<MidiTrackSummary>();
        for (int i = 0; i < parsed.Tracks.Count; i++)
        {
            var trk = parsed.Tracks[i];
            if (trk.Count == 0)
                continue;
            int minP = trk.Min(n => n.Pitch);
            int maxP = trk.Max(n => n.Pitch);
            double avgP = trk.Average(n => n.Pitch);
            int prog = trk[0].Program;
            bool isPerc = trk.Any(n => n.RawDrumNote.HasValue) || GmPrograms.AllPercProgs.Contains(prog);
            double startFrac = Math.Clamp(trk.Min(n => n.StartTick) / (double)maxEndTick, 0.0, 1.0);
            double endFrac = Math.Clamp(trk.Max(n => n.StartTick + Math.Max(1, n.DurTick)) / (double)maxEndTick, 0.0, 1.0);
            list.Add(new MidiTrackSummary(i, trk.Count, minP, maxP, prog, isPerc, startFrac, endFrac, avgP));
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
        ConversionPipeline.ApplyTrackRolesToQuantizedEvents(baseEvents, opts.TrackOverrides);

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

    public static PreviewTimelineMeta EstimateTimelineMeta(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        var tracks = ApplyTrackFilter(parsed.Tracks, opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 6000);
        var (baseEvents, _, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: Math.Clamp(opts.NumSids, 1, 3));
        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        double domUs = parsed.MainBpm > 10.0 ? (60_000_000.0 / parsed.MainBpm) : 500_000.0;
        double secPerRow = Math.Clamp((grid / Math.Max(1, parsed.Division)) * (domUs / 1_000_000.0), 0.04, 0.40);

        int barRowsEff = Math.Max(4, meter.BarRows);
        int stropheCount = Math.Max(1, opts.StrophePlan?.Count ?? (opts.Strophes is >= 1 ? opts.Strophes.Value : (origTotalRows <= 330 ? 3 : 2)));
        int barsPerStrophe = Math.Max(1, (int)Math.Ceiling(origTotalRows / (double)barRowsEff));
        int totalBars = barsPerStrophe * stropheCount;
        double barDurSec = barRowsEff * secPerRow;
        var meta = new PreviewTimelineMeta(
            barsPerStrophe,
            stropheCount,
            totalBars,
            totalBars * barDurSec,
            barDurSec,
            meter.TsNum,
            meter.TsDen);
        LastTimelineMeta = meta;
        return meta;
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

        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = timeline;
        if (notes.Count == 0)
        {
            NativeDsp.chipforge_audio_stop();
            return 0;
        }

        var arr = notes.ToArray();
        fixed (NativeMidiPreviewNote* pNotes = arr)
        {
            return (ulong)NativeDsp.chipforge_audio_load_midi_preview(
                string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
                pNotes,
                (nuint)arr.Length,
                DefaultSampleRate);
        }
    }

    private readonly record struct PreparedSidAllocation(
        AllocationResult Alloc,
        int TotRows,
        double SecPerRow,
        MeterAndKeyInfo Meter,
        int? StropheStrideRows,
        int OrigTotalRows,
        int NumSids,
        string[] ChipModels,
        int Ms);

    private static PreparedSidAllocation PrepareSidAllocation(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan);
        var tracks = ApplyTrackFilter(parsed.Tracks, opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        int numSids = Math.Clamp(opts.NumSids, 1, 3);

        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 6000);
        var (baseEvents, _, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: numSids);
        ConversionPipeline.ApplyTrackRolesToQuantizedEvents(baseEvents, opts.TrackOverrides);

        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        double domUs = parsed.MainBpm > 10.0 ? (60_000_000.0 / parsed.MainBpm) : 500_000.0;
        double secPerRow = Math.Clamp((grid / Math.Max(1, parsed.Division)) * (domUs / 1_000_000.0), 0.04, 0.40);

        var qEvs = baseEvents;
        int totRows = origTotalRows;
        string resolvedStyle = "none";

        bool hasActiveSynthSlotInPlan = opts.StrophePlan?.Any(sp =>
            sp.AccompanimentSlots.Any(sl =>
                !sl.Muted &&
                sl.SourceTrackIndex is null &&
                !string.Equals(sl.RoleId, "percussion", StringComparison.OrdinalIgnoreCase))) ?? false;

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
                Force = opts.Accompany == AccompanimentMode.On || hasActiveSynthSlotInPlan,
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

        int? stropheStrideRows = null;
        if ((opts.Strophes != 1 || opts.StrophePlan is { Count: > 0 })
            && (opts.Accompany != AccompanimentMode.Off || opts.Strophes is >= 2 || opts.StrophePlan is { Count: > 0 }))
        {
            var effectivePlan = ConversionPipeline.SanitizePlanForAccompanyMode(opts.StrophePlan, opts.Accompany);
            var stropheRes = MedievalTheory.ExpandShortPieceStrophes(
                qEvs, origTotalRows, parsed.Division, (int)Math.Round(grid), opts.MidiPath, parsed.Metadata, resolvedStyle, numSids,
                forcedStrophes: opts.Strophes, strophePlan: effectivePlan);
            qEvs = stropheRes.Events;
            totRows = stropheRes.NewTotalRows;
            stropheStrideRows = stropheRes.StropheStride;
        }

        var chipModels = DualSid.ResolveSidModels(
            opts.SidModel.ToCliString(),
            numSids,
            opts.SidModels?.Select(m => m.ToCliString()));
        string sidModelStr = chipModels[0];
        SidFontStack? sidFontStack = opts.SidFontStack ?? SidFontStack.LoadFromPathSpec(opts.SidFontPath);
        AudioRefMap? audioRefMap = opts.AudioRefMap
            ?? (string.IsNullOrWhiteSpace(opts.AudioRefMapPath) ? null : AudioRefMap.Load(opts.AudioRefMapPath));
        bool useAutotunePipeline = opts.Autotune || sidFontStack is not null || audioRefMap is not null;
        IAutotuneHook? autotuneHook = ConversionPipeline.CreateEffectiveAutotuneHook(opts, sidFontStack, audioRefMap);
        var alloc = ChannelAllocator.AllocateThreeChannels(
            qEvs, totRows,
            returnSounding: true,
            autotune: useAutotunePipeline,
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
            numSids: numSids,
            sidModels: chipModels,
            stereoStage: opts.StereoStage.ToCliString());

        CompactUsedInstruments(alloc.ChRows, alloc.Instruments);
        TrackerCellOverride.ApplyTo(alloc.ChRows, opts.TrackerOverrides);
        return new PreparedSidAllocation(alloc, totRows, secPerRow, meter, stropheStrideRows, origTotalRows, numSids, chipModels, ms);
    }

    private static void CompactUsedInstruments(TrackerRow[][] chRows, List<InstrumentDef> instruments)
    {
        var usedIds = new SortedSet<int>();
        for (int ch = 0; ch < chRows.Length; ch++)
            foreach (var row in chRows[ch])
                if (row.Inst > 0) usedIds.Add(row.Inst);
        if (usedIds.Count == 0)
            return;

        var idMap = new Dictionary<int, int>(usedIds.Count);
        int nextId = 1;
        foreach (int oldId in usedIds)
            idMap[oldId] = nextId++;

        for (int ch = 0; ch < chRows.Length; ch++)
        {
            var rows = chRows[ch];
            for (int r = 0; r < rows.Length; r++)
            {
                if (rows[r].Inst > 0 && idMap.TryGetValue(rows[r].Inst, out int mapped))
                    rows[r].Inst = (byte)mapped;
            }
        }

        var compacted = new List<InstrumentDef>(usedIds.Count);
        foreach (var ins in instruments)
        {
            if (!idMap.TryGetValue(ins.Id, out int newId))
                continue;
            ins.Id = newId;
            if (ins.AutoVariantRule is { GroupId: > 0 } ar && idMap.TryGetValue(ar.GroupId, out int newGid))
                ins.AutoVariantRule = ar with { GroupId = newGid };
            compacted.Add(ins);
        }
        instruments.Clear();
        instruments.AddRange(compacted);
    }

    private static void PublishSidSnapshotState(ConversionOptions opts, PreparedSidAllocation prep)
    {
        var alloc = prep.Alloc;
        var usedIds = new HashSet<int>();
        for (int ch = 0; ch < alloc.ChRows.Length; ch++)
            foreach (var row in alloc.ChRows[ch])
                if (row.Inst > 0) usedIds.Add(row.Inst);
        LastSidInstruments = usedIds.Count > 0
            ? alloc.Instruments.Where(ins => usedIds.Contains(ins.Id)).ToList()
            : alloc.Instruments;
        lock (_stateLock)
        {
            foreach (var ins in LastSidInstruments)
            {
                if (ins.AutoVariantRule is { } ar)
                    _variantRules.TryAdd(ins.Id, ar);
            }
        }
        _lastTables = alloc.Tables;

        int barRowsEff = Math.Max(4, prep.Meter.BarRows);
        int stropheCountEff = Math.Max(1, opts.StrophePlan?.Count ?? (opts.Strophes is >= 1 ? opts.Strophes.Value : (prep.OrigTotalRows <= 330 ? 3 : 2)));
        int strideEff = prep.StropheStrideRows is > 0 ? prep.StropheStrideRows.Value : prep.OrigTotalRows;
        int barsPerStrophe = Math.Max(1, (int)Math.Round(strideEff / (double)barRowsEff));
        int totalBarsEff = Math.Max(barsPerStrophe, barsPerStrophe * stropheCountEff);
        double barDurSec = (strideEff / (double)barsPerStrophe) * prep.SecPerRow;
        LastTimelineMeta = new PreviewTimelineMeta(
            barsPerStrophe,
            stropheCountEff,
            totalBarsEff,
            totalBarsEff * barDurSec,
            barDurSec,
            prep.Meter.TsNum,
            prep.Meter.TsDen);

        var chipModelEnums = prep.ChipModels
            .Select(m => string.Equals(m, "6581", StringComparison.OrdinalIgnoreCase) ? SidChipModel.Mos6581 : SidChipModel.Mos8580)
            .ToArray();
        LastTrackerSnapshot = PreviewTrackerSnapshot.Build(
            alloc.ChRows,
            prep.TotRows,
            prep.SecPerRow,
            barRowsEff,
            prep.Meter.BeatRows,
            strideEff,
            stropheCountEff,
            prep.Meter.TsNum,
            prep.Meter.TsDen,
            prep.NumSids,
            chipModelEnums,
            alloc.Instruments,
            alloc.Tables,
            opts.PatternLen);
    }

    /// <summary>
    /// Pre-computes <see cref="LastTrackerSnapshot"/>, <see cref="LastSidInstruments"/>, and
    /// <see cref="LastTimelineMeta"/> in the background without touching audio playback.
    /// </summary>
    public static void PrewarmSidSnapshot(ConversionOptions opts)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return;
        var prep = PrepareSidAllocation(opts);
        PublishSidSnapshotState(opts, prep);
        var (_, _, timeline) = BuildSidPreviewEvents(opts, prep, activeVoices: null);
        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = timeline;
    }

    private static (List<NativeSidPreviewNote> Notes, List<byte> Voices, List<PreviewNoteEvent> Timeline)
        BuildSidPreviewEvents(
            ConversionOptions opts,
            PreparedSidAllocation prep,
            IReadOnlySet<int>? activeVoices)
    {
        var alloc = prep.Alloc;
        double secPerRow = prep.SecPerRow;
        int totalVoices = prep.NumSids * 3;
        var sounding = alloc.SoundingEvents ?? [];
        var previewNotes = new List<NativeSidPreviewNote>(sounding.Count);
        var voiceIndices = new List<byte>(sounding.Count);
        var timeline = new List<PreviewNoteEvent>(sounding.Count);
        var emittedStarts = new HashSet<(int Ch, int R0)>(sounding.Count);
        static int ResolveActiveInstAt(TrackerRow[][] chRows, int ch, int r0)
        {
            if (ch < 0 || ch >= chRows.Length) return 1;
            var rows = chRows[ch];
            int start = Math.Min(r0, rows.Length - 1);
            for (int r = start; r >= 0; r--)
            {
                if (rows[r].Inst > 0)
                    return rows[r].Inst;
            }
            return 1;
        }

        var overriddenCells = new HashSet<(int Ch, int Row)>();
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            foreach (var ov in opts.TrackerOverrides)
                if (ov.HasAnyChange)
                    overriddenCells.Add((ov.Channel, ov.Row));
        }

        foreach (var ev in sounding)
        {
            if (ev.Ch < 0 || ev.Ch >= totalVoices)
                continue;
            if (activeVoices is not null && !activeVoices.Contains(ev.Ch))
                continue;
            if (overriddenCells.Contains((ev.Ch, ev.R0)))
                continue;

            int instId = ResolveActiveInstAt(alloc.ChRows, ev.Ch, ev.R0);
            var ins = alloc.Instruments.FirstOrDefault(x => x.Id == instId) ?? alloc.Instruments.FirstOrDefault();
            if (ins is null)
                continue;

            int endRowEff = ev.R1;
            if (overriddenCells.Count > 0 && ev.Ch < alloc.ChRows.Length)
            {
                var chCol = alloc.ChRows[ev.Ch];
                int lim = Math.Min(endRowEff, chCol.Length);
                for (int rCheck = ev.R0 + 1; rCheck < lim; rCheck++)
                {
                    if (overriddenCells.Contains((ev.Ch, rCheck)) && chCol[rCheck].Note != Gt2Constants.NoteRest)
                    {
                        endRowEff = rCheck;
                        break;
                    }
                }
            }
            int durRows = Math.Max(1, endRowEff - ev.R0);
            var genome = BuildGenomeFromInstrument(ins, alloc.Tables, durRows);
            var hasFilt = _customFilters.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
            double startSec = ev.R0 * secPerRow;
            double durSec = Math.Max(0.03, durRows * secPerRow);
            int clampedPitch = Math.Clamp(ev.Pitch, 12, 108);
            byte waveMask = genome.WtWave[0];
            emittedStarts.Add((ev.Ch, ev.R0));
            previewNotes.Add(new NativeSidPreviewNote
            {
                StartSec = (float)startSec,
                DurSec = (float)durSec,
                Pitch = clampedPitch,
                DynVal = (float)Math.Clamp(ev.Dyn, 0.1, 1.0),
                Genome = genome,
                Filter = hasFilt ? custFilt : default,
                HasFilter = hasFilt ? (byte)1 : (byte)0,
            });
            voiceIndices.Add((byte)ev.Ch);
            timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ev.Ch, clampedPitch, waveMask, ev.Prog, ins.Id, ins.Name));
        }

        int chLimit = Math.Min(totalVoices, alloc.ChRows.Length);
        for (int ch = 0; ch < chLimit; ch++)
        {
            if (activeVoices is not null && !activeVoices.Contains(ch))
                continue;
            var rows = alloc.ChRows[ch];
            for (int r = 0; r < rows.Length; r++)
            {
                var row = rows[r];
                if (row.Note < Gt2Constants.NoteMin || row.Note > Gt2Constants.NoteMax)
                    continue;
                int rowInstId = row.Inst > 0 ? row.Inst : (overriddenCells.Contains((ch, r)) ? ResolveActiveInstAt(alloc.ChRows, ch, r) : 0);
                if (rowInstId == 0)
                    continue;
                if (emittedStarts.Contains((ch, r)))
                    continue;

                var ins = alloc.Instruments.FirstOrDefault(x => x.Id == rowInstId);
                if (ins is null)
                    continue;

                bool isPercInst = ins.IsAutotunedPerc || GmPrograms.PercussionTransientInsts.Contains(ins.Id) || ins.BaseS == 0;
                int maxSpan = isPercInst ? 4 : 16;
                int endR = r + 1;
                while (endR < rows.Length && endR - r < maxSpan)
                {
                    byte nextN = rows[endR].Note;
                    if (nextN != Gt2Constants.NoteRest)
                        break;
                    endR++;
                }

                int durRows = Math.Max(1, endR - r);
                var genome = BuildGenomeFromInstrument(ins, alloc.Tables, durRows);
                var hasFilt = _customFilters.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
                double startSec = r * secPerRow;
                double durSec = Math.Max(0.03, durRows * secPerRow);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                double dyn = 0.85;
                if (row.Cmd == Gt2Constants.CmdSetSr && ins.BaseS > 0)
                    dyn = Math.Clamp(((row.Data >> 4) & 0x0F) / (double)ins.BaseS, 0.20, 1.0);
                byte waveMask = genome.WtWave[0];

                previewNotes.Add(new NativeSidPreviewNote
                {
                    StartSec = (float)startSec,
                    DurSec = (float)durSec,
                    Pitch = clampedPitch,
                    DynVal = (float)dyn,
                    Genome = genome,
                    Filter = hasFilt ? custFilt : default,
                    HasFilter = hasFilt ? (byte)1 : (byte)0,
                });
                voiceIndices.Add((byte)ch);
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ch, clampedPitch, waveMask, isPercInst ? 47 : 0, ins.Id, ins.Name));
            }
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return (previewNotes, voiceIndices, timeline);
    }

    public static (ulong TotalFrames, int VoiceCount) LoadSidPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null)
    {
        if (opts.StandaloneSong is { } standalone)
            return LoadStandaloneSidPreview(opts, standalone, activeVoices);

        var prep = PrepareSidAllocation(opts);
        PublishSidSnapshotState(opts, prep);
        int numSids = prep.NumSids;
        int totalVoices = numSids * 3;
        int ms = prep.Ms;
        var (previewNotes, voiceIndices, timeline) = BuildSidPreviewEvents(opts, prep, activeVoices);

        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = timeline;
        if (previewNotes.Count == 0)
        {
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        var arr = previewNotes.ToArray();
        var vArr = voiceIndices.ToArray();
        byte is6581 = opts.SidModel == SidChipModel.Mos6581 ? (byte)1 : (byte)0;
        byte stereoMode = numSids >= 2 ? (byte)Math.Clamp(opts.ViceStereoPreviewMode, 0, 2) : (byte)0;
        SetViceStereoMode(stereoMode);
        fixed (NativeSidPreviewNote* pNotes = arr)
        fixed (byte* pVoices = vArr)
        {
            try
            {
                ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices_progressive(
                    pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                return (frames, totalVoices);
            }
            catch (EntryPointNotFoundException)
            {
                try
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices(
                        pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
                catch (EntryPointNotFoundException)
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview(
                        pNotes, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
            }
        }
    }

    private static (ulong TotalFrames, int VoiceCount) LoadStandaloneSidPreview(
        ConversionOptions opts,
        StandaloneSongSpec spec,
        IReadOnlySet<int>? activeVoices)
    {
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        int numSids = Math.Clamp(opts.NumSids, 1, 3);
        int totalVoices = numSids * 3;
        var chipModels = DualSid.ResolveSidModels(
            opts.SidModel.ToCliString(),
            numSids,
            opts.SidModels?.Select(m => m.ToCliString()));
        string sidModelStr = chipModels[0];

        List<InstrumentDef> instruments;
        SongTables tables;
        int totalRows;
        double secPerRow;
        int barRows;
        int beatRows = Math.Clamp(spec.RowsPerBeat, 2, 8);
        TrackerRow[][] chRows;

        int initialTempoTicks = 6;
        bool isImportedSng = !string.IsNullOrWhiteSpace(spec.ImportedSngPath) && File.Exists(spec.ImportedSngPath);
        if (isImportedSng)
        {
            var sng = SngReader.ReadFile(spec.ImportedSngPath!, ms, spec.ImportedSngSubtuneIndex);
            numSids = Math.Clamp(sng.NumSids, 1, 3);
            totalVoices = numSids * 3;
            instruments = sng.Instruments;
            tables = sng.Tables;
            totalRows = Math.Max(sng.TotalRows, spec.TotalRows);
            secPerRow = sng.SecPerRow;
            barRows = sng.BarRows;
            initialTempoTicks = sng.InitialTempoTicks;
            chRows = new TrackerRow[totalVoices][];
            for (int ch = 0; ch < totalVoices; ch++)
            {
                var col = new TrackerRow[totalRows];
                var src = ch < sng.ExpandedRows.Length ? sng.ExpandedRows[ch] : [];
                for (int r = 0; r < totalRows; r++)
                    col[r] = r < src.Length ? src[r] : new TrackerRow { Note = Gt2Constants.NoteRest };
                chRows[ch] = col;
            }
        }
        else
        {
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), sidModelStr, ms);
            instruments = built.Instruments;
            tables = built.Tables;
            totalRows = spec.TotalRows;
            secPerRow = spec.SecPerRow;
            barRows = spec.BarRows;
            chRows = new TrackerRow[totalVoices][];
            for (int ch = 0; ch < totalVoices; ch++)
            {
                var col = new TrackerRow[totalRows];
                for (int r = 0; r < totalRows; r++)
                    col[r] = new TrackerRow { Note = Gt2Constants.NoteRest };
                chRows[ch] = col;
            }
        }
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);

        LastSidInstruments = instruments;
        _lastTables = tables;
        double frameHz = opts.VideoStandard == VideoStandard.Ntsc ? 60.0 : 50.0;
        double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));
        int fallbackTicks = isImportedSng
            ? initialTempoTicks
            : Math.Clamp((int)Math.Round(secPerRow * tickHz), 2, 127);
        double[] rowTimes = SngReader.ComputeRowTimestamps(chRows, tables, totalRows, tickHz, fallbackTicks);
        double totalDurSec = rowTimes.Length > totalRows ? rowTimes[totalRows] : totalRows * secPerRow;
        double avgSecPerRow = totalRows > 0 && totalDurSec > 0 ? totalDurSec / totalRows : secPerRow;
        double barDurSec = barRows * avgSecPerRow;
        LastTimelineMeta = new PreviewTimelineMeta(
            spec.Bars, 1, spec.Bars, totalDurSec, barDurSec, spec.TsNum, spec.TsDen);

        var chipModelEnums = chipModels
            .Select(m => string.Equals(m, "6581", StringComparison.OrdinalIgnoreCase) ? SidChipModel.Mos6581 : SidChipModel.Mos8580)
            .ToArray();
        LastTrackerSnapshot = PreviewTrackerSnapshot.Build(
            chRows, totalRows, avgSecPerRow, barRows, beatRows, totalRows, 1,
            spec.TsNum, spec.TsDen, numSids, chipModelEnums, instruments, tables, opts.PatternLen, rowTimes);

        var previewNotes = new List<NativeSidPreviewNote>();
        var voiceIndices = new List<byte>();
        var timeline = new List<PreviewNoteEvent>();

        // Precompute global Master Volume contour (CmdSetMasterVol = 0x0D, 0..15) per row
        var masterVolByRow = new byte[Math.Max(1, totalRows)];
        byte curMasterVol = 15;
        for (int r = 0; r < totalRows; r++)
        {
            for (int c = 0; c < totalVoices; c++)
            {
                if (r < chRows[c].Length && chRows[c][r].Cmd == Gt2Constants.CmdSetMasterVol)
                    curMasterVol = (byte)(chRows[c][r].Data & 0x0F);
            }
            masterVolByRow[r] = curMasterVol;
        }

        for (int ch = 0; ch < totalVoices; ch++)
        {
            if (activeVoices is not null && !activeVoices.Contains(ch))
                continue;
            var col = chRows[ch];
            int activeInst = 1;
            for (int r = 0; r < totalRows; r++)
            {
                var row = col[r];
                if (row.Inst > 0) activeInst = row.Inst;
                if (row.Note < Gt2Constants.NoteMin || row.Note > Gt2Constants.NoteMax)
                    continue;

                var ins = instruments.FirstOrDefault(x => x.Id == activeInst) ?? instruments.FirstOrDefault();
                if (ins is null) continue;

                int endR = r + 1;
                while (endR < totalRows && col[endR].Note == Gt2Constants.NoteRest)
                    endR++;
                int durRows = Math.Max(1, endR - r);
                var genome = BuildGenomeFromInstrument(ins, tables, durRows);
                // Honor per-note AD (0x05) and SR (0x06) dynamics commands from .sng
                if (row.Cmd == Gt2Constants.CmdSetAd)
                    genome.Ad = row.Data;
                else if (row.Cmd == Gt2Constants.CmdSetSr)
                    genome.Sr = row.Data;

                var hasFilt = _customFilters.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
                double startSec = rowTimes[r];
                double endSec = rowTimes[Math.Min(endR, totalRows)];
                double durSec = Math.Max(0.03, endSec - startSec);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                byte waveMask = genome.WtWave[0];
                float mVolScale = masterVolByRow[r] / 15.0f;

                previewNotes.Add(new NativeSidPreviewNote
                {
                    StartSec = (float)startSec,
                    DurSec = (float)durSec,
                    Pitch = clampedPitch,
                    DynVal = 0.85f * mVolScale,
                    Genome = genome,
                    Filter = hasFilt ? custFilt : default,
                    HasFilter = hasFilt ? (byte)1 : (byte)0,
                });
                voiceIndices.Add((byte)ch);
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ch, clampedPitch, waveMask, 0, ins.Id, ins.Name));
            }
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = timeline;
        if (previewNotes.Count == 0)
        {
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        var arr = previewNotes.ToArray();
        var vArr = voiceIndices.ToArray();
        byte is6581 = opts.SidModel == SidChipModel.Mos6581 ? (byte)1 : (byte)0;
        byte stereoMode = numSids >= 2 ? (byte)Math.Clamp(opts.ViceStereoPreviewMode, 0, 2) : (byte)0;
        SetViceStereoMode(stereoMode);
        fixed (NativeSidPreviewNote* pNotes = arr)
        fixed (byte* pVoices = vArr)
        {
            try
            {
                ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices_progressive(
                    pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                return (frames, totalVoices);
            }
            catch (EntryPointNotFoundException)
            {
                try
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview_voices(
                        pNotes, pVoices, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
                catch (EntryPointNotFoundException)
                {
                    ulong frames = (ulong)NativeDsp.chipforge_audio_load_sid_preview(
                        pNotes, (nuint)arr.Length, DefaultSampleRate, is6581, ms);
                    return (frames, totalVoices);
                }
            }
        }
    }

    public static void SetViceStereoMode(byte mode)
    {
        try
        {
            NativeDsp.chipforge_audio_set_vice_stereo(mode);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public static void ClearPreviewTimeline()
    {
        lock (_stateLock)
        {
            LastPreviewTimeline = [];
            LastSidPreviewChipCount = 0;
        }
    }

    public static void SetPreviewTimeline(IReadOnlyList<PreviewNoteEvent> events, int sidChipCount = 0)
    {
        lock (_stateLock)
        {
            LastPreviewTimeline = events ?? [];
            LastSidPreviewChipCount = Math.Clamp(sidChipCount, 0, 3);
        }
    }

    /// <summary>Loads an interleaved stereo float PCM buffer into the native audio player and starts playback (feeding scopes &amp; spectrum).</summary>
    public static unsafe void LoadStereoPcmAndPlay(float[] interleavedStereo, uint sampleRate, int viceStereoMode = 1)
    {
        if (interleavedStereo is null || interleavedStereo.Length < 2)
        {
            Stop();
            return;
        }
        lock (_stateLock)
        {
            LastPreviewTimeline = [];
            LastSidPreviewChipCount = 0;
        }
        SetViceStereoMode((byte)Math.Clamp(viceStereoMode, 0, 2));
        nuint frames = (nuint)(interleavedStereo.Length / 2);
        fixed (float* pPcm = interleavedStereo)
            _ = NativeDsp.chipforge_audio_load_stereo_pcm(pPcm, frames, Math.Max(8000u, sampleRate));
        Play();
    }

    public static bool TryGetVoiceScope(int voiceIdx, float[] outScope)
    {
        if (voiceIdx < 0 || outScope.Length == 0)
            return false;
        try
        {
            fixed (float* pScope = outScope)
            {
                return NativeDsp.chipforge_audio_get_voice_scope((uint)voiceIdx, pScope, (nuint)outScope.Length) != 0;
            }
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static bool TryGetChipScope(int chipIdx, float[] outScope)
    {
        if (chipIdx < 0 || outScope.Length == 0)
            return false;
        try
        {
            fixed (float* pScope = outScope)
            {
                return NativeDsp.chipforge_audio_get_chip_scope((uint)chipIdx, pScope, (nuint)outScope.Length) != 0;
            }
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static bool Play() => NativeDsp.chipforge_audio_play() != 0;
    public static void Pause() => NativeDsp.chipforge_audio_pause();
    public static void Stop() => NativeDsp.chipforge_audio_stop();
    public static void Seek(ulong frame) => NativeDsp.chipforge_audio_seek((nuint)frame);
    public static void SetLoop(ulong startFrame, ulong endFrame) => NativeDsp.chipforge_audio_set_loop((nuint)startFrame, (nuint)endFrame);
    public static void SetSpeed(uint speedPct) => NativeDsp.chipforge_audio_set_speed(speedPct);

    public static AudioPlayerStatus GetStatus()
    {
        NativeDsp.chipforge_audio_status(out var frame, out var total, out var sr, out var playing);
        return new AudioPlayerStatus(frame, total, sr, playing != 0);
    }

    public static ulong GetBufferedFrames()
    {
        try
        {
            return (ulong)NativeDsp.chipforge_audio_buffered_frames();
        }
        catch (EntryPointNotFoundException)
        {
            return GetStatus().TotalFrames;
        }
    }

    public static void GetScopeAndSpectrum(float[] scopeBuf, float[] spectrumBins)
    {
        if (scopeBuf is null || scopeBuf.Length == 0 || spectrumBins is null || spectrumBins.Length == 0)
            return;
        fixed (float* pScope = scopeBuf)
        fixed (float* pBins = spectrumBins)
        {
            NativeDsp.chipforge_audio_get_scope(
                pScope, (nuint)scopeBuf.Length,
                pBins, (nuint)spectrumBins.Length);
        }
    }

    public static void GetScopeAndSpectrumAt(ulong framePos, float[] scopeBuf, float[] spectrumBins)
    {
        if (scopeBuf is null || scopeBuf.Length == 0 || spectrumBins is null || spectrumBins.Length == 0)
            return;
        fixed (float* pScope = scopeBuf)
        fixed (float* pBins = spectrumBins)
        {
            NativeDsp.chipforge_audio_get_scope_at(
                (nuint)framePos,
                pScope, (nuint)scopeBuf.Length,
                pBins, (nuint)spectrumBins.Length);
        }
    }

    public static void AuditionSidInstrument(InstrumentDef ins, int pitch = 60, bool is6581 = false, int multispeed = 1, float gateSec = 0.0f)
    {
        SongTables tables;
        NativeSidGenome genome;
        bool hasFilt;
        NativeFilterSpec custFilt;
        lock (_stateLock)
        {
            tables = _lastTables ?? new SongTables();
            genome = BuildGenomeFromInstrument(ins, tables, 12);
            hasFilt = _customFilters.TryGetValue(ins.Id, out custFilt) && custFilt.FiltEnabled != 0;
        }
        var note = new NativeSidPreviewNote
        {
            StartSec = 0.0f,
            DurSec = gateSec > 0.0f ? gateSec : 1.0f,
            Pitch = Math.Clamp(pitch, 24, 96),
            DynVal = 0.95f,
            Genome = genome,
            Filter = hasFilt ? custFilt : default,
            HasFilter = hasFilt ? (byte)1 : (byte)0,
        };
        NativeDsp.chipforge_audio_live_note_on(in note, is6581 ? (byte)1 : (byte)0, multispeed, Math.Max(0.0f, gateSec));
    }

    public static void ReleaseAuditionNote(int pitch) => NativeDsp.chipforge_audio_live_note_off(pitch);

    public static void ReleaseAudition() => NativeDsp.chipforge_audio_live_all_notes_off();

    public static void StopAudition() => NativeDsp.chipforge_audio_live_all_notes_off();

    public static void ClearSidInstruments()
    {
        lock (_stateLock)
        {
            LastSidInstruments = [];
            LastPreviewTimeline = [];
            LastTimelineMeta = null;
            LastTrackerSnapshot = null;
            _lastTables = null;
            _customWavetables.Clear();
            _customGenomes.Clear();
            _customFilters.Clear();
            _customRegressionInfo.Clear();
            _variantRules.Clear();
        }
    }

    public static void EnsureDefaultSidInstrumentsLoaded(bool is6581 = false, int multispeed = 1)
    {
        lock (_stateLock)
        {
            if (LastSidInstruments.Count > 0 && _lastTables is not null)
                return;
            var built = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), is6581 ? "6581" : "8580", multispeed);
            LastSidInstruments = built.Instruments;
            _lastTables = built.Tables;
        }
    }

    public static void SetInstrumentWavetableSteps(InstrumentDef ins, IReadOnlyList<(byte Wave, byte Note)> steps)
    {
        lock (_stateLock)
            _customWavetables[ins.Id] = [.. steps];
    }

    public static List<(int Step, byte Wave, byte Note)> GetInstrumentWavetableSteps(InstrumentDef ins)
    {
        SongTables? tables;
        lock (_stateLock)
        {
            if (_customWavetables.TryGetValue(ins.Id, out var custom))
            {
                return custom.Select((s, i) => (i + 1, s.Wave, s.Note)).ToList();
            }
            tables = _lastTables;
        }
        lock (_stateLock)
        {
            var steps = new List<(int, byte, byte)>();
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
    }

    public static InstrumentDef CreateCustomInstrument(string name = "Custom SID")
    {
        lock (_stateLock)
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
    }

    public static string? GetInstrumentRegressionInfo(int instId)
    {
        lock (_stateLock)
            return _customRegressionInfo.TryGetValue(instId, out var info) ? info : null;
    }

    public static NativeSidGenome GetInstrumentGenome(int instId, InstrumentDef? ins = null)
    {
        lock (_stateLock)
        {
            if (_customGenomes.TryGetValue(instId, out var g))
                return g;
            if (ins is not null && _lastTables is not null)
                return BuildGenomeFromInstrument(ins, _lastTables, 12);
        }
        return new NativeSidGenome
        {
            Ad = ins?.Ad ?? 0x19,
            Sr = ins?.Sr ?? 0xA6,
            GateTimer = ins?.GateTimer ?? 0x02,
            FirstWave = ins?.FirstWave ?? 0x09,
            VibDelay = ins?.VibDelay ?? 0,
            HasVib = (ins?.VibDelay ?? 0) > 0 ? (byte)1 : (byte)0,
            VibCmp = 4,
            VibShift = 5,
            PtInit = (ins?.PtPtr ?? 0) > 0 ? (ushort)0x800 : (ushort)0,
            MaxGateSec = 4.0f,
        };
    }

    public static void SetInstrumentGenome(int instId, NativeSidGenome genome)
    {
        lock (_stateLock) _customGenomes[instId] = genome;
    }

    public static NativeFilterSpec GetInstrumentFilter(int instId)
    {
        lock (_stateLock)
            return _customFilters.TryGetValue(instId, out var f)
                ? f
                : new NativeFilterSpec { FiltEnabled = 0, FiltMode = Gt2Constants.FilterLp, FiltCutoff = 0x80, FiltRes = 0, FiltVoiceMask = 0x07 };
    }

    public static void SetInstrumentFilter(int instId, NativeFilterSpec filter)
    {
        lock (_stateLock) _customFilters[instId] = filter;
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
        byte is6581Byte = is6581 ? (byte)1 : (byte)0;
        string? cleanSf2 = string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path;

        // 1. Multi-pitch & multi-gate reference probes rendered in unison from SF2
        (int Pitch, float GateSec, float TotalSec)[] probeSpecs =
        [
            (48, 0.45f, 0.65f),
            (60, 0.20f, 0.38f),
            (60, 0.60f, 0.80f),
            (72, 0.40f, 0.60f),
        ];

        var refWavs = new List<float[]>(probeSpecs.Length);
        var samples = new NativeNoteSample[probeSpecs.Length];
        fixed (int* pProgs = progs)
        {
            for (int i = 0; i < probeSpecs.Length; i++)
            {
                var (p, gSec, tSec) = probeSpecs[i];
                nuint needed = NativeDsp.chipforge_render_sf2_probe(
                    cleanSf2, pProgs, (nuint)progs.Length, p, gSec, tSec, sr, 0, null, 0);
                if (needed == 0)
                    throw new InvalidOperationException($"SF2 probe returned 0 samples for pitch {p}.");
                float[] wav = new float[(int)needed];
                fixed (float* pWav = wav)
                {
                    NativeDsp.chipforge_render_sf2_probe(
                        cleanSf2, pProgs, (nuint)progs.Length, p, gSec, tSec, sr, 0, pWav, (nuint)wav.Length);
                }
                refWavs.Add(wav);
                samples[i] = new NativeNoteSample { MidiPitch = p, GateSec = gSec, VelocityDyn = 0.95f };
            }
        }

        // 2. Seed genome (with pulse & vibrato enabled so SA can explore full timbre space)
        bool isNoiseSfx = progs.Any(p => p is 121 or 122 or 125 or 126 or 127);
        var seed = new NativeSidGenome
        {
            Ad = isNoiseSfx ? (byte)0x58 : (byte)0x19,
            Sr = isNoiseSfx ? (byte)0xC4 : (byte)0xA6,
            GateTimer = 0x02,
            FirstWave = 0x09,
            HasVib = isNoiseSfx ? (byte)0 : (byte)1,
            VibDelay = 0x12,
            VibCmp = 0x04,
            VibShift = 0x20,
            PtInit = isNoiseSfx ? (ushort)0 : (ushort)0x400,
            PtAttTicks = 8,
            PtAttDelta = 16,
            PtLfoTicks = 24,
            PtLfoSpeed = 12,
            WtLen = isNoiseSfx ? (byte)1 : (byte)2,
            WtLoop = isNoiseSfx ? (sbyte)0 : (sbyte)1,
            DurRows = 12,
            MaxGateSec = 2.0f
        };
        if (isNoiseSfx)
        {
            seed.WtWave[0] = 0x81; seed.WtNote[0] = 0xD0;
        }
        else
        {
            seed.WtWave[0] = 0x41; seed.WtNote[0] = 0x00;
            seed.WtWave[1] = 0x21; seed.WtNote[1] = 0x00;
        }

        // 3. Build Filter Grid (Bypass + LP/BP/HP cutoffs & resonances + filter envelopes)
        var gridArr = RustAutotuneHook.BuildFilterGrid(
            cutoffs: [0x20, 0x38, 0x50, 0x68, 0x80, 0xA0, 0xC0],
            resonances: [1, 4, 8]);

        NativeSidGenome best = seed;
        NativeFilterSpec bestFilt = default;
        float initLoss = 0f;
        float bestLoss = 0f;

        using (var waveBatch = new NativeDsp.PinnedWaveBatch(refWavs))
        {
            fixed (float** ppWav = waveBatch.Ptrs)
            fixed (nuint* pLens = waveBatch.Lens)
            fixed (NativeNoteSample* pSamples = samples)
            {
                // Stage A: Initial filter grid evaluation
                var seedGenomes = Enumerable.Repeat(seed, refWavs.Count).ToArray();
                float[] gridLosses = new float[gridArr.Length];
                fixed (NativeSidGenome* pSeedG = seedGenomes)
                fixed (NativeFilterSpec* pGrid = gridArr)
                fixed (float* pLosses = gridLosses)
                {
                    NativeDsp.chipforge_eval_filter_grid(
                        ppWav, pLens, pSamples, (nuint)samples.Length,
                        pSeedG, (nuint)seedGenomes.Length,
                        pGrid, (nuint)gridArr.Length,
                        sr, is6581Byte, multispeed, 1, (float)brightness, pLosses);
                }
                int bestGridIdx = 0;
                for (int gi = 1; gi < gridLosses.Length; gi++)
                {
                    if (gridLosses[gi] >= 0f && (gridLosses[bestGridIdx] < 0f || gridLosses[gi] < gridLosses[bestGridIdx]))
                        bestGridIdx = gi;
                }
                bestFilt = gridArr[bestGridIdx];

                // Stage B: Full Simulated Annealing regression (240 iterations across all 4 samples)
                NativeDsp.chipforge_optimize_instrument(
                    ppWav, pLens, pSamples, (nuint)samples.Length,
                    in seed, in bestFilt,
                    240, 1364, 1, sr,
                    is6581Byte, multispeed, (float)brightness,
                    out best, out initLoss, out bestLoss);

                // Stage C: Fine filter polish on optimized genome
                var bestGenomes = Enumerable.Repeat(best, refWavs.Count).ToArray();
                fixed (NativeSidGenome* pBestG = bestGenomes)
                fixed (NativeFilterSpec* pGrid = gridArr)
                fixed (float* pLosses = gridLosses)
                {
                    NativeDsp.chipforge_eval_filter_grid(
                        ppWav, pLens, pSamples, (nuint)samples.Length,
                        pBestG, (nuint)bestGenomes.Length,
                        pGrid, (nuint)gridArr.Length,
                        sr, is6581Byte, multispeed, 1, (float)brightness, pLosses);
                }
                int fineIdx = 0;
                for (int gi = 1; gi < gridLosses.Length; gi++)
                {
                    if (gridLosses[gi] >= 0f && (gridLosses[fineIdx] < 0f || gridLosses[gi] < gridLosses[fineIdx]))
                        fineIdx = gi;
                }
                if (gridLosses[fineIdx] >= 0f && gridLosses[fineIdx] < bestLoss)
                {
                    bestFilt = gridArr[fineIdx];
                    bestLoss = gridLosses[fineIdx];
                }
            }
        }

        lock (_stateLock)
        {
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
                WtPtr = 1,
                PtPtr = best.PtInit > 0 ? 1 : 0,
                FtPtr = bestFilt.FiltEnabled != 0 ? 1 : 0,
            };

            var wt = new List<(byte Wave, byte Note)>();
            int wtLen = Math.Clamp((int)best.WtLen, 1, 16);
            for (int i = 0; i < wtLen; i++)
                wt.Add((best.WtWave[i], best.WtNote[i]));
            byte loopTarget = best.WtLoop >= 0 && best.WtLoop < wtLen ? (byte)(best.WtLoop + 1) : (byte)0;
            wt.Add((0xFF, loopTarget));
            _customWavetables[ins.Id] = wt;
            _customGenomes[ins.Id] = best;
            _customFilters[ins.Id] = bestFilt;

            string filtTxt = bestFilt.FiltEnabled != 0
                ? $"Filt ${(bestFilt.FiltMode):X2} Cut ${bestFilt.FiltCutoff:X2} Res {bestFilt.FiltRes}"
                : "Filt Bypass";
            _customRegressionInfo[ins.Id] = $"Loss {initLoss:F3} -> {bestLoss:F3} | {filtTxt} | Pt ${best.PtInit:X3}";

            var list = LastSidInstruments.ToList();
            list.Add(ins);
            LastSidInstruments = list;
            return ins;
        }
    }

    public static InstrumentVariantRule? GetVariantRule(int instId)
    {
        lock (_stateLock)
            return _variantRules.TryGetValue(instId, out var r) ? r : null;
    }

    public static void SetVariantRule(int instId, InstrumentVariantRule? rule)
    {
        lock (_stateLock)
        {
            if (rule is null)
                _variantRules.Remove(instId);
            else
                _variantRules[instId] = rule;
        }
    }

    public static IReadOnlyDictionary<int, InstrumentVariantRule> GetAllVariantRules()
    {
        lock (_stateLock)
            return new Dictionary<int, InstrumentVariantRule>(_variantRules);
    }

    public static void RestoreVariantRules(IReadOnlyDictionary<int, InstrumentVariantRule>? rules)
    {
        lock (_stateLock)
        {
            _variantRules.Clear();
            if (rules is null) return;
            foreach (var (id, r) in rules)
            {
                if (id > 0 && r is not null)
                    _variantRules[id] = r;
            }
        }
    }

    public static int ResolveVariantInstrumentId(
        int primaryOrAnyInstId,
        int pitch,
        int velocity,
        float durationSec,
        bool isLegato)
    {
        lock (_stateLock)
        {
            if (!_variantRules.TryGetValue(primaryOrAnyInstId, out var baseRule) || baseRule.GroupId <= 0)
                return primaryOrAnyInstId;

            int gid = baseRule.GroupId;
            int bestId = primaryOrAnyInstId;
            double bestScore = double.MaxValue;
            foreach (var (id, rule) in _variantRules)
            {
                if (rule.GroupId != gid) continue;
                if (!rule.Matches(pitch, velocity, durationSec, isLegato)) continue;
                double sc = rule.SpecificityScore();
                if (sc < bestScore)
                {
                    bestScore = sc;
                    bestId = id;
                }
            }
            return bestId;
        }
    }

    public static InstrumentDef? CloneAsVariant(int sourceInstId, InstrumentVariantRule? rule = null)
    {
        lock (_stateLock)
        {
            var list = LastSidInstruments.ToList();
            var src = list.FirstOrDefault(i => i.Id == sourceInstId);
            if (src is null) return null;
            int newId = list.Count > 0 ? list.Max(i => i.Id) + 1 : 1;

            // Ensure source has a group rule pointing to itself if not already grouped
            if (!_variantRules.TryGetValue(src.Id, out var srcRule) || srcRule.GroupId <= 0)
            {
                srcRule = new InstrumentVariantRule { GroupId = src.Id, GroupName = src.Name };
                _variantRules[src.Id] = srcRule;
            }

            var clone = new InstrumentDef
            {
                Id = newId,
                Name = src.Name,
                Ad = src.Ad,
                Sr = src.Sr,
                GateTimer = src.GateTimer,
                FirstWave = src.FirstWave,
                VibDelay = src.VibDelay,
                WtPtr = src.WtPtr,
                PtPtr = src.PtPtr,
                FtPtr = src.FtPtr,
                StPtr = src.StPtr,
            };

            if (_customWavetables.TryGetValue(src.Id, out var wt))
                _customWavetables[newId] = [.. wt];
            if (_customGenomes.TryGetValue(src.Id, out var g))
                _customGenomes[newId] = g;
            if (_customFilters.TryGetValue(src.Id, out var f))
                _customFilters[newId] = f;
            if (_customRegressionInfo.TryGetValue(src.Id, out var info))
                _customRegressionInfo[newId] = info;

            _variantRules[newId] = (rule ?? new InstrumentVariantRule()) with
            {
                GroupId = srcRule.GroupId,
                GroupName = srcRule.GroupName,
            };

            list.Add(clone);
            LastSidInstruments = list;
            return clone;
        }
    }

    public static InstrumentDef? ImportOrReplaceFromSidFontTier(
        SidFont.SidFontTier tier,
        string name,
        int? replaceInstrumentId = null,
        InstrumentVariantRule? variantRule = null,
        int? attachToGroupId = null)
    {
        ArgumentNullException.ThrowIfNull(tier);
        if (tier.Layers.Count == 0)
            return null;

        var layer = tier.Layers[0];
        var genome = layer.ResolveGenome();
        var filter = layer.ResolveFilter();

        lock (_stateLock)
        {
            var list = LastSidInstruments.ToList();
            int existingIdx = replaceInstrumentId is { } rid
                ? list.FindIndex(i => i.Id == rid)
                : -1;
            int id = existingIdx >= 0
                ? list[existingIdx].Id
                : (list.Count > 0 ? list.Max(i => i.Id) + 1 : 1);

            var ins = new InstrumentDef
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(name) ? $"SidFont #{id:D2}" : name.Trim(),
                Ad = genome.Ad,
                Sr = genome.Sr,
                GateTimer = genome.GateTimer,
                FirstWave = genome.FirstWave,
                VibDelay = genome.VibDelay,
                WtPtr = 1,
                PtPtr = genome.PtInit > 0 ? 1 : 0,
                FtPtr = filter.FiltEnabled != 0 ? 1 : 0,
            };

            var wt = new List<(byte Wave, byte Note)>();
            int wtLen = Math.Clamp((int)genome.WtLen, 1, 16);
            unsafe
            {
                for (int i = 0; i < wtLen; i++)
                    wt.Add((genome.WtWave[i], genome.WtNote[i]));
            }
            byte loopTarget = genome.WtLoop >= 0 && genome.WtLoop < wtLen ? (byte)(genome.WtLoop + 1) : (byte)0;
            wt.Add((0xFF, loopTarget));

            _customWavetables[ins.Id] = wt;
            _customGenomes[ins.Id] = genome;
            _customFilters[ins.Id] = filter;
            _customRegressionInfo[ins.Id] = $"SidFont · {tier.Kind} · Loss {tier.Loss:F3}";

            if (existingIdx >= 0)
                list[existingIdx] = ins;
            else
                list.Add(ins);

            if (attachToGroupId is { } gid && gid > 0)
            {
                var grpPrimary = list.FirstOrDefault(i => i.Id == gid);
                string grpName = grpPrimary?.Name ?? ins.Name;
                if (!_variantRules.TryGetValue(gid, out var pRule) || pRule.GroupId <= 0)
                    _variantRules[gid] = new InstrumentVariantRule { GroupId = gid, GroupName = grpName };
                _variantRules[ins.Id] = (variantRule ?? new InstrumentVariantRule()) with
                {
                    GroupId = gid,
                    GroupName = grpName,
                };
            }
            else if (variantRule is not null)
            {
                _variantRules[ins.Id] = variantRule with
                {
                    GroupId = variantRule.GroupId > 0 ? variantRule.GroupId : ins.Id,
                    GroupName = string.IsNullOrWhiteSpace(variantRule.GroupName) ? ins.Name : variantRule.GroupName,
                };
            }

            LastSidInstruments = list;
            return ins;
        }
    }

    public static bool ExportWav(string path) =>
        !string.IsNullOrWhiteSpace(path) && NativeDsp.chipforge_audio_export_wav(path) != 0;

    /// <summary>
    /// Exports isolated WAV stems for each active SID voice (SID1_V1.wav .. SID3_V3.wav)
    /// plus a full Master.wav mix into <paramref name="outputDir"/>.
    /// </summary>
    public static List<string> ExportSidStems(ConversionOptions opts, string outputDir, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);
        Directory.CreateDirectory(outputDir);

        int numSids = Math.Clamp(opts.NumSids, 1, 3);
        int totalVoices = numSids * 3;
        var exported = new List<string>();

        for (int v = 0; v < totalVoices; v++)
        {
            var (frames, _) = LoadSidPreview(opts, new HashSet<int> { v });
            if (frames == 0) continue;
            string stemName = $"SID{(v / 3) + 1}_V{(v % 3) + 1}.wav";
            string stemPath = Path.Combine(outputDir, stemName);
            if (ExportWav(stemPath))
            {
                exported.Add(stemPath);
                log?.Invoke($"  Stem exportiert: {stemName}");
            }
        }

        // Restore full master mix and export Master.wav
        var (masterFrames, _) = LoadSidPreview(opts, activeVoices: null);
        if (masterFrames > 0)
        {
            string masterPath = Path.Combine(outputDir, "Master.wav");
            if (ExportWav(masterPath))
            {
                exported.Add(masterPath);
                log?.Invoke("  Master exportiert: Master.wav");
            }
        }
        return exported;
    }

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
        LastSidPreviewChipCount = 0;
        LastPreviewTimeline = [new PreviewNoteEvent(0.0, 0.45, 0, note.Pitch, isPerc ? (byte)0x81 : (byte)0x21, note.Prog)];
        NativeDsp.chipforge_audio_load_midi_preview(
            string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
            &note, 1, DefaultSampleRate);
        NativeDsp.chipforge_audio_play();
    }

    private static NativeSidGenome BuildGenomeFromInstrument(InstrumentDef ins, SongTables tables, int durRows)
    {
        bool hasCustom = _customGenomes.TryGetValue(ins.Id, out var baseG);
        var g = hasCustom
            ? baseG
            : new NativeSidGenome { MaxGateSec = 4.0f };

        g.Ad = ins.Ad;
        g.Sr = ins.Sr;
        g.GateTimer = ins.GateTimer;
        g.FirstWave = ins.FirstWave;
        g.VibDelay = ins.VibDelay;
        g.DurRows = durRows;
        if (g.MaxGateSec <= 0.0f) g.MaxGateSec = 4.0f;

        if (!hasCustom)
        {
            if (ins.PtPtr > 0 && ins.PtPtr <= tables.PtL.Count && ins.PtPtr <= tables.PtR.Count)
            {
                int pIdx = ins.PtPtr - 1;
                byte pL = tables.PtL[pIdx];
                byte pR = tables.PtR[pIdx];
                if (pL >= 0x80 && pL != 0xFF)
                {
                    g.PtInit = (ushort)(((pL & 0x0F) << 8) | pR);
                    // Read following PWM LFO step if present (GT2 pulse table: (ticks < 0x80, signed speed))
                    if (pIdx + 1 < tables.PtL.Count && pIdx + 1 < tables.PtR.Count)
                    {
                        byte l1 = tables.PtL[pIdx + 1];
                        byte r1 = tables.PtR[pIdx + 1];
                        if (l1 > 0 && l1 < 0x80)
                        {
                            g.PtLfoTicks = l1;
                            g.PtLfoSpeed = r1 < 0x80 ? r1 : (byte)(256 - r1);
                        }
                    }
                }
            }
            if (ins.StPtr > 0 && ins.StPtr <= tables.StL.Count && ins.StPtr <= tables.StR.Count)
            {
                g.HasVib = 1;
                // Bit 7 in GT2 speedtable marks calculated vibrato; mask to 0x7E for even compare value!
                g.VibCmp = (byte)Math.Max(2, tables.StL[ins.StPtr - 1] & 0x7E);
                g.VibShift = (byte)Math.Clamp(tables.StR[ins.StPtr - 1] & 0x07, 2, 7);
            }
            else
            {
                g.HasVib = 0;
                g.VibDelay = 0;
            }
        }
        else if (g.HasVib == 0 || g.VibShift == 0)
        {
            g.HasVib = 0;
            g.VibDelay = 0;
        }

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
