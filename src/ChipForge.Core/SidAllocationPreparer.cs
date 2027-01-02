using ChipForge.Core.Accompaniment;
using ChipForge.Core.Audio2Sid;
using ChipForge.Core.Autotune;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

internal readonly record struct PreparedSidAllocation(
    AllocationResult Alloc,
    int TotRows,
    double SecPerRow,
    MeterAndKeyInfo Meter,
    int? StropheStrideRows,
    int OrigTotalRows,
    int NumSids,
    string[] ChipModels,
    int Ms,
    double[]? RowTimesSec = null,
    long StateEpoch = 0);

internal sealed record ArrangedMidiData(
    ParsedMidi Parsed,
    double Grid,
    int MinT,
    int OrigTotalRows,
    MeterAndKeyInfo Meter,
    double SecPerRow,
    List<QuantizedEvent> QEvs,
    int TotRows,
    int? StropheStrideRows,
    int NumSids,
    string[] ChipModels,
    int Ms,
    SidFontStack? SidFontStack,
    AudioRefMap? AudioRefMap,
    bool UseAutotunePipeline);

/// <summary>
/// Stateless MIDI arrangement, strophe planning, timeline estimation, and SID allocation preparation.
/// </summary>
internal static class SidAllocationPreparer
{
    internal static List<MidiTrackSummary> InspectTracks(string midiPath)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath, includeInaudibleNotes: true);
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

    internal static List<StrophePlanEntry> BuildDefaultStrophePlan(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan, includeInaudibleNotes: true);
        var tracks = MidiPreviewBuilder.ApplyTrackFilter(MidiParser.FilterAudibleNotes(parsed.Tracks), opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 4000);
        var (baseEvents, _, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: opts.NumSids);
        ConversionPipeline.ApplyTrackRolesToQuantizedEvents(baseEvents, opts.TrackOverrides);

        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        double domUsPlan = parsed.MainBpm > 10.0 ? (60_000_000.0 / parsed.MainBpm) : 500_000.0;
        double secPerRowPlan = Math.Clamp((grid / Math.Max(1, parsed.Division)) * (domUsPlan / 1_000_000.0), 0.04, 0.40);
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
                ArpeggioPolicy = opts.ArpeggioPolicy,
                SecPerRow = secPerRowPlan,
                Multispeed = ms,
            };
            var style = registry.Resolve(opts.AccompanyStyle, ctx);
            var accRes = style.Generate(ctx);
            qEvs = accRes.Events;
            if (accRes.TotalRows > 0) totRows = accRes.TotalRows;
        }

        return MedievalTheory.BuildDefaultStrophePlan(qEvs, totRows, opts.Strophes);
    }

    internal static PreviewTimelineMeta EstimateTimelineMeta(ConversionOptions opts)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan, includeInaudibleNotes: true);
        var tracks = MidiPreviewBuilder.ApplyTrackFilter(MidiParser.FilterAudibleNotes(parsed.Tracks), opts.TrackOverrides);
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
        return new PreviewTimelineMeta(
            barsPerStrophe,
            stropheCount,
            totalBars,
            totalBars * barDurSec,
            barDurSec,
            meter.TsNum,
            meter.TsDen);
    }

    internal static double[] ComputeSidAllocationRowTimes(
        TrackerRow[][] chRows,
        SongTables tables,
        int totalRows,
        int ms,
        VideoStandard videoStandard,
        double fallbackSecPerRow)
    {
        double frameHz = videoStandard == VideoStandard.Ntsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));
        int fallbackTicks = Math.Clamp((int)Math.Round(fallbackSecPerRow * tickHz), 2, 127);
        return SngReader.ComputeRowTimestamps(chRows, tables, totalRows, tickHz, fallbackTicks);
    }

    internal static double RowTimeAt(double[]? rowTimes, int row, double fallbackSecPerRow)
    {
        if (rowTimes is { Length: > 0 })
        {
            if (row <= 0) return rowTimes[0];
            if (row < rowTimes.Length) return rowTimes[row];
            return rowTimes[^1] + (row - (rowTimes.Length - 1)) * fallbackSecPerRow;
        }
        return row * fallbackSecPerRow;
    }

    internal static ArrangedMidiData ArrangeMidiForAllocation(ConversionOptions opts, bool suppressAuto = false)
    {
        var parsed = MidiParser.ParseMidiFull(opts.MidiPath, out var trackPan, includeInaudibleNotes: true);
        var tracks = MidiPreviewBuilder.ApplyTrackFilter(MidiParser.FilterAudibleNotes(parsed.Tracks), opts.TrackOverrides);
        int ms = Math.Clamp(opts.Multispeed, 0, 16);
        int numSids = Math.Clamp(opts.NumSids, 1, 3);

        double grid = MidiParser.DetectOptimalGrid(tracks, parsed.Division, parsed.MainBpm, multispeed: ms, maxRows: 6000);
        var (baseEvents, minT, origTotalRows) = MidiParser.NormalizeAndQuantizeTracks(
            tracks, grid: grid, division: parsed.Division, tempos: parsed.Tempos, multispeed: ms, trackPan: trackPan, numSids: numSids);
        ConversionPipeline.ApplyTrackRolesToQuantizedEvents(baseEvents, opts.TrackOverrides);

        var meter = MedievalTheory.ExtractMeterAndKey(parsed.Metadata, opts.MidiPath, baseEvents, parsed.Division, (int)Math.Round(grid));
        double domUs = parsed.MainBpm > 10.0 ? (60_000_000.0 / parsed.MainBpm) : 500_000.0;
        double secPerRow = Math.Clamp((grid / Math.Max(1, parsed.Division)) * (domUs / 1_000_000.0), 0.04, 0.40);

        var qEvs = baseEvents;
        int totRows = origTotalRows;
        string resolvedStyle = "none";

        var (isNeutralPlan, hasActiveSynthSlotInPlan, shouldRunAccompaniment, shouldExpandStrophes) =
            MedievalTheory.EvaluateAccompanimentAndStropheGating(opts.StrophePlan, opts.Accompany, opts.Strophes);

        if (shouldRunAccompaniment)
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
                ArpeggioPolicy = opts.ArpeggioPolicy,
                SecPerRow = secPerRow,
                Multispeed = ms,
            };
            var style = registry.Resolve(opts.AccompanyStyle, ctx);
            var accRes = style.Generate(ctx);
            qEvs = accRes.Events;
            resolvedStyle = accRes.ResolvedStyleId;
            if (accRes.TotalRows > 0) totRows = accRes.TotalRows;
        }

        int? stropheStrideRows = null;
        if (shouldExpandStrophes)
        {
            var effectivePlan = isNeutralPlan
                ? null
                : ConversionPipeline.SanitizePlanForAccompanyMode(opts.StrophePlan, opts.Accompany);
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
        SidFontStack? sidFontStack = suppressAuto ? null : (opts.SidFontStack ?? SidFontStack.LoadFromPathSpec(opts.SidFontPath));
        AudioRefMap? audioRefMap = suppressAuto ? null : (opts.AudioRefMap
            ?? (string.IsNullOrWhiteSpace(opts.AudioRefMapPath) ? null : AudioRefMap.Load(opts.AudioRefMapPath)));
        bool useAutotunePipeline = opts.Autotune
            || opts.SidFontStack is not null
            || !string.IsNullOrWhiteSpace(opts.SidFontPath)
            || opts.AudioRefMap is not null
            || !string.IsNullOrWhiteSpace(opts.AudioRefMapPath);

        return new ArrangedMidiData(
            parsed, grid, minT, origTotalRows, meter, secPerRow, qEvs, totRows,
            stropheStrideRows, numSids, chipModels, ms, sidFontStack, audioRefMap, useAutotunePipeline);
    }

    internal static PreparedSidAllocation PrepareCore(
        ConversionOptions opts,
        ArrangedMidiData arr,
        IAutotuneHook? autotuneHook,
        bool useAutotunePipeline,
        IReadOnlyList<InstrumentDef>? preseeded = null,
        IReadOnlyDictionary<int, IReadOnlyList<(byte Wave, byte Note)>>? preseededWavetables = null)
    {
        string sidModelStr = arr.ChipModels[0];
        var alloc = ChannelAllocator.AllocateThreeChannels(
            arr.QEvs, arr.TotRows,
            returnSounding: true,
            autotune: useAutotunePipeline,
            secPerRow: arr.SecPerRow,
            sidModel: sidModelStr,
            barRows: arr.Meter.BarRows,
            autotuneHook: autotuneHook,
            multispeed: arr.Ms,
            reverb: opts.Reverb,
            maxRamBytes: opts.MaxRamBytes,
            voiceAlloc: opts.VoiceAlloc.ToCliString(),
            brightness: opts.Brightness,
            filterRouting: opts.FilterRouting.ToCliString(),
            audibilityMode: opts.AudibilityMode.ToCliString(),
            layering: opts.Layering,
            numSids: arr.NumSids,
            sidModels: arr.ChipModels,
            stereoStage: opts.StereoStage.ToCliString(),
            allowClassicFallback: false,
            preseededInstruments: preseeded,
            preseededWavetables: preseededWavetables,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc,
            noMasterVol: opts.NoMasterVol,
            arpeggioPolicy: opts.ArpeggioPolicy);

        ChannelAllocator.ApplyExpressiveMidiTempos(
            alloc.ChRows, arr.Parsed.Tempos, arr.MinT, arr.Grid, arr.Parsed.Division, arr.TotRows,
            overrideTempo: opts.TrackerTempo,
            origTotalRows: arr.OrigTotalRows,
            stropheStride: arr.StropheStrideRows,
            enableMicroEq: true,
            tables: alloc.Tables,
            multispeed: arr.Ms,
            instruments: alloc.Instruments,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        double[] rowTimes = ComputeSidAllocationRowTimes(alloc.ChRows, alloc.Tables, arr.TotRows, arr.Ms, opts.VideoStandard, arr.SecPerRow);
        return new PreparedSidAllocation(alloc, arr.TotRows, arr.SecPerRow, arr.Meter, arr.StropheStrideRows, arr.OrigTotalRows, arr.NumSids, arr.ChipModels, arr.Ms, rowTimes);
    }

    /// <summary>
    /// Statelessly prepares a SID allocation for a MIDI subtune without reading or mutating any global session state.
    /// </summary>
    internal static PreparedSidAllocation PrepareStateless(ConversionOptions opts, IAutotuneHook? hookOverride = null)
    {
        var arr = ArrangeMidiForAllocation(opts, suppressAuto: false);
        bool useAutotune = hookOverride is not null || arr.UseAutotunePipeline;
        IAutotuneHook? hook = hookOverride ?? ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        var prep = PrepareCore(opts, arr, hook, useAutotune);

        var chRows = prep.Alloc.ChRows;
        var instruments = prep.Alloc.Instruments.Select(i => i.Clone()).ToList();
        var tables = prep.Alloc.Tables.Clone();
        var sounding = prep.Alloc.SoundingEvents?.ToList();

        bool is6581 = prep.ChipModels.Length > 0
            && DualSid.Is6581(prep.ChipModels[0]);

        if (opts.CustomInstruments is { } customInstData)
        {
            ProjectInstrumentApplier.ApplyProjectInstrumentsToExport(
                instruments, tables, customInstData, is6581: is6581, standaloneMode: false);
        }

        int effTotRows = prep.TotRows;
        double[]? rowTimes = prep.RowTimesSec;
        bool hasMutArr = opts.MutableArrangement is { Patterns.Count: > 0 };
        bool hasOverrides = opts.TrackerOverrides is { Count: > 0 };
        if (hasMutArr)
            chRows = opts.MutableArrangement!.ExpandToChannelRows(prep.NumSids * 3, out effTotRows);
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);

        var preserved = CollectExportPreservedInstrumentIds(opts, instruments);
        ProjectInstrumentApplier.CompactUsedInstruments(chRows, instruments, preserved, keepStableIds: hasMutArr);
        Stage3Fx.EnforceAllChipsZeroFilterConflicts(chRows, instruments, tables, prep.NumSids, effTotRows);

        if (hasMutArr || hasOverrides)
            rowTimes = ComputeSidAllocationRowTimes(chRows, tables, effTotRows, prep.Ms, opts.VideoStandard, prep.SecPerRow);

        var finalAlloc = new AllocationResult(chRows, instruments, tables, sounding, prep.Alloc.ChipMasterVolTimeline);
        return prep with { Alloc = finalAlloc, TotRows = effTotRows, RowTimesSec = rowTimes };
    }

    internal static HashSet<int> CollectExportPreservedInstrumentIds(
        ConversionOptions opts,
        IReadOnlyList<InstrumentDef> instruments,
        IEnumerable<int>? extraPreservedIds = null)
    {
        var preserved = new HashSet<int>();
        if (extraPreservedIds is not null)
        {
            foreach (int id in extraPreservedIds)
                preserved.Add(id);
        }
        if (opts.CustomInstruments is { Entries.Count: > 0 } customData)
        {
            foreach (var entry in customData.Entries)
                if (entry.Id > 0) preserved.Add(entry.Id);
        }
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            foreach (var ov in opts.TrackerOverrides)
                if (ov.Inst is > 0) preserved.Add(ov.Inst.Value);
        }
        if (opts.StrophePlan is { Count: > 0 })
        {
            foreach (var sp in opts.StrophePlan)
            {
                if (sp.LeadSidInstrumentId is > 0) preserved.Add(sp.LeadSidInstrumentId.Value);
                if (sp.LeadBarOverrides is { Count: > 0 })
                {
                    foreach (var b in sp.LeadBarOverrides)
                        if (b.SidInstrumentId is > 0) preserved.Add(b.SidInstrumentId.Value);
                }
                foreach (var sl in sp.AccompanimentSlots)
                    if (sl.SidInstrumentId is > 0) preserved.Add(sl.SidInstrumentId.Value);
            }
        }
        if (preserved.Count > 0)
        {
            foreach (var ins in instruments)
            {
                if (!preserved.Contains(ins.Id)) continue;
                if (ins.DualLayerInstId > 0) preserved.Add(ins.DualLayerInstId);
                if (ins.ExtraLayers is { Count: > 0 })
                {
                    foreach (var ex in ins.ExtraLayers)
                        if (ex.InstId > 0) preserved.Add(ex.InstId);
                }
            }
        }
        return preserved;
    }
}
