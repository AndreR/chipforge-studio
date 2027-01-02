using System.Globalization;
using System.Runtime.InteropServices;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;

namespace ChipForge.Core.Preview;

/// <summary>
/// Manages per-session preview playback, progressive tracker chip loading,
/// timeline/snapshot publishing, live SID/GM auditioning, scope/register telemetry, and WAV/stem export.
/// </summary>
public sealed unsafe class PlaybackEngine
{
    public const uint DefaultSampleRate = 44100;

    private readonly ProjectAudioSession _session;

    public IReadOnlyList<PreviewNoteEvent> LastPreviewTimeline { get; internal set; } = [];
    public int LastSidPreviewChipCount { get; internal set; }
    public PreviewTimelineMeta? LastTimelineMeta { get; internal set; }
    public PreviewTrackerSnapshot? LastTrackerSnapshot { get; internal set; }

    internal PlaybackEngine(ProjectAudioSession session)
    {
        _session = session;
    }

    internal void ClearStateLocked()
    {
        LastPreviewTimeline = [];
        LastSidPreviewChipCount = 0;
        LastTimelineMeta = null;
        LastTrackerSnapshot = null;
    }

    public PreviewTimelineMeta EstimateTimelineMeta(ConversionOptions opts)
    {
        var meta = SidAllocationPreparer.EstimateTimelineMeta(opts);
        LastTimelineMeta = meta;
        return meta;
    }

    public ulong LoadMidiPreview(
        string midiPath,
        string? sf2Path,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        IReadOnlySet<int>? activeTracks = null)
    {
        var parsed = MidiParser.ParseMidiFull(midiPath, includeInaudibleNotes: true);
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
        var ctrls = new List<NativeMidiPreviewCtrl>(1024);
        var timeline = new List<PreviewNoteEvent>(1024);
        var emittedSynthChCtrls = new HashSet<int>();
        var emittedPercSourceCtrls = new HashSet<int>();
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

            int sourceCh = ti < parsed.TrackChannels.Count ? parsed.TrackChannels[ti] : -1;
            bool isSourcePerc = sourceCh == 9 || trk.Any(n => n.RawDrumNote.HasValue);
            bool isPerc = ov?.Role == TrackRoleOverride.Percussion || isSourcePerc;
            bool melodicOverflow = false;
            int ch;
            if (isPerc)
            {
                ch = 9;
            }
            else
            {
                ch = melodicChCounter++;
                if (ch >= 9) ch++;
                if (ch > 15)
                {
                    ch = 15;
                    melodicOverflow = true;
                }
            }

            if (ti < parsed.TrackChannelEvents.Count)
            {
                if (isPerc)
                {
                    if (isSourcePerc && sourceCh == 9 && emittedPercSourceCtrls.Add(sourceCh))
                        ctrls.AddRange(MidiPreviewBuilder.BuildMidiPreviewControls(parsed.TrackChannelEvents[ti], ch, TickToSec));
                }
                else if (!melodicOverflow && emittedSynthChCtrls.Add(ch))
                {
                    ctrls.AddRange(MidiPreviewBuilder.BuildMidiPreviewControls(parsed.TrackChannelEvents[ti], ch, TickToSec));
                }
            }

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
                    Pitch = MidiPreviewBuilder.ResolveMidiPreviewPitch(n, isPerc),
                    Vel = Math.Clamp(n.Velocity, 1, 127),
                    Prog = clampedProg,
                });
                PitchCurveSample[]? midiPitchCurve = null;
                if (!isPerc && n.PitchBendCurve is { Count: > 0 } pbCurve)
                    midiPitchCurve = MidiPreviewBuilder.BuildMidiNotePitchCurve(n.StartTick, n.StartTick + Math.Max(1, n.DurTick), startSec, endSec, clampedPitch, pbCurve, TickToSec);
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ti % 9, clampedPitch, isPerc ? (byte)0x81 : (byte)0x21, clampedProg, PitchCurve: midiPitchCurve));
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
        var ctrlArr = ctrls.ToArray();
        fixed (NativeMidiPreviewNote* pNotes = arr)
        fixed (NativeMidiPreviewCtrl* pCtrls = ctrlArr)
        {
            return (ulong)NativeDsp.chipforge_audio_load_midi_preview(
                string.IsNullOrWhiteSpace(sf2Path) ? null : sf2Path,
                pNotes,
                (nuint)arr.Length,
                pCtrls,
                (nuint)ctrlArr.Length,
                DefaultSampleRate);
        }
    }

    public void SetTrackerSnapshot(PreviewTrackerSnapshot? snapshot)
    {
        lock (_session.StateLock)
        {
            LastTrackerSnapshot = snapshot;
            _session.IncrementEpochLocked();
        }
    }

    internal PreparedSidAllocation PrepareSidAllocation(ConversionOptions opts)
    {
        var store = _session.Instruments;
        long capturedEpoch;
        string structKey = ComputeStructuralAllocKey(opts);
        bool hasCacheHit;
        PreparedSidAllocation cachedPrep;
        lock (_session.StateLock)
        {
            capturedEpoch = _session.StateEpoch;
            hasCacheHit = _session.TryGetCachedAllocLocked(structKey, out cachedPrep);
        }

        PreparedSidAllocation basePrep = hasCacheHit
            ? cachedPrep
            : PrepareSidAllocationCore(opts);

        if (!hasCacheHit)
        {
            lock (_session.StateLock)
                _session.StoreCachedAllocLocked(capturedEpoch, structKey, basePrep);
        }

        var chRows = CloneChRows(basePrep.Alloc.ChRows);
        var instruments = basePrep.Alloc.Instruments.Select(i => i.Clone()).ToList();
        var tables = basePrep.Alloc.Tables.Clone();
        var sounding = basePrep.Alloc.SoundingEvents?.ToList();

        bool manualMode;
        lock (_session.StateLock)
            manualMode = store.ManualInstrumentMode;

        bool is6581 = basePrep.ChipModels.Length > 0
            && DualSid.Is6581(basePrep.ChipModels[0]);
        store.ApplyCustomizedInstruments(instruments, tables, is6581);

        int effTotRows = basePrep.TotRows;
        double[]? rowTimes = basePrep.RowTimesSec;
        bool hasMutArr = opts.MutableArrangement is { Patterns.Count: > 0 };
        bool hasOverrides = opts.TrackerOverrides is { Count: > 0 };
        if (hasMutArr)
            chRows = opts.MutableArrangement!.ExpandToChannelRows(basePrep.NumSids * 3, out effTotRows);
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);

        var preservedIds = CollectPreservedInstrumentIds(opts, instruments);
        ProjectInstrumentApplier.CompactUsedInstruments(chRows, instruments, preservedIds, keepStableIds: manualMode || hasMutArr);
        Stage3Fx.EnforceAllChipsZeroFilterConflicts(chRows, instruments, tables, basePrep.NumSids, effTotRows);

        if (hasMutArr || hasOverrides)
            rowTimes = SidAllocationPreparer.ComputeSidAllocationRowTimes(chRows, tables, effTotRows, basePrep.Ms, opts.VideoStandard, basePrep.SecPerRow);

        var finalAlloc = new AllocationResult(chRows, instruments, tables, sounding, basePrep.Alloc.ChipMasterVolTimeline);
        return basePrep with { Alloc = finalAlloc, TotRows = effTotRows, RowTimesSec = rowTimes, StateEpoch = capturedEpoch };
    }

    internal PreparedSidAllocation PrepareSidAllocationCore(
        ConversionOptions opts,
        bool ignoreMixOverlay = false,
        IAutotuneHook? hookOverride = null)
    {
        var store = _session.Instruments;
        bool suppressAuto;
        List<InstrumentDef>? preseeded = null;
        Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>? preseededWavetables = null;
        AutotuneResult? activeMixOverlay;
        SongTables? activeMixTables;
        List<InstrumentDef>? activeMixInstruments;
        ProjectMixOptimizationLayer? activeMixLayer;

        lock (_session.StateLock)
        {
            suppressAuto = store.SuppressAutoAllocation;
            (activeMixOverlay, activeMixTables, activeMixInstruments, activeMixLayer) =
                _session.MixOptimization.GetAllocOverlayStateLocked(ignoreMixOverlay, suppressAuto);
            if (activeMixOverlay is null && store.CustomizedInstruments.Count > 0)
            {
                preseeded = store.CustomizedInstruments.Values.OrderBy(i => i.Id).Select(i => i.Clone()).ToList();
                if (store.CustomWavetables.Count > 0)
                {
                    preseededWavetables = new Dictionary<int, IReadOnlyList<(byte Wave, byte Note)>>(store.CustomWavetables.Count);
                    foreach (var (id, wt) in store.CustomWavetables)
                        preseededWavetables[id] = wt.ToArray();
                }
            }
        }

        var arr = SidAllocationPreparer.ArrangeMidiForAllocation(opts, suppressAuto);
        string sidModelStr = arr.ChipModels[0];
        bool arrIs6581 = DualSid.Is6581(sidModelStr);
        lock (_session.StateLock)
            store.LastIs6581 = arrIs6581;

        bool useAutotunePipeline = arr.UseAutotunePipeline;
        IAutotuneHook? autotuneHook;
        if (hookOverride is not null)
        {
            autotuneHook = hookOverride;
            useAutotunePipeline = true;
        }
        else if (activeMixOverlay is not null)
        {
            autotuneHook = MixOptimizationRunner.CreateOverlayHook(activeMixOverlay, activeMixTables, activeMixInstruments);
            useAutotunePipeline = true;
        }
        else if (activeMixLayer is { IsActive: true, PhraseDecisions.Count: > 0 } && !suppressAuto)
        {
            var baseHook = ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
            autotuneHook = MixOptimizationRunner.CreateRestoredLayerHook(baseHook, activeMixLayer);
            useAutotunePipeline = true;
        }
        else
        {
            autotuneHook = suppressAuto ? null : ConversionPipeline.CreateEffectiveAutotuneHook(opts, arr.SidFontStack, arr.AudioRefMap);
        }

        return SidAllocationPreparer.PrepareCore(opts, arr, autotuneHook, useAutotunePipeline, preseeded, preseededWavetables);
    }

    private string ComputeStructuralAllocKey(ConversionOptions opts)
    {
        static string FormatBarOverrides(IReadOnlyList<BarOverride>? bars)
        {
            if (bars is not { Count: > 0 }) return "";
            return string.Join(",", bars.Select(b =>
                $"{b.StartBar}-{b.EndBar}:{b.Muted?.ToString() ?? "-"}:{b.SidInstrumentId?.ToString() ?? "-"}:{b.OctaveShift?.ToString() ?? "-"}:{(b.DynamicsScale.HasValue ? Math.Round(b.DynamicsScale.Value, 2).ToString(CultureInfo.InvariantCulture) : "-")}:{(b.ActivityScale.HasValue ? Math.Round(b.ActivityScale.Value, 2).ToString(CultureInfo.InvariantCulture) : "-")}:{b.OrnamentLevel?.ToString() ?? "-"}:{b.StereoPan?.ToString() ?? "-"}"));
        }

        var trkParts = opts.TrackOverrides is { Count: > 0 }
            ? string.Join(";", opts.TrackOverrides.OrderBy(t => t.TrackIndex).Select(t =>
                $"{t.TrackIndex}:{(t.Enabled ? 1 : 0)}:{t.ProgramOverride?.ToString() ?? "-"}:{(int)t.Role}:{t.SidFontEntryId ?? "-"}:{t.SidFontTierKind ?? "-"}"))
            : "";
        var planParts = opts.StrophePlan is { Count: > 0 }
            ? string.Join("|", opts.StrophePlan.Select(s =>
                $"{s.LeadMuted}:{s.LeadProgramOverride}:{s.LeadSidInstrumentId}:{s.LeadStereoPan}:{s.LeadOctaveShift}:{Math.Round(s.LeadDynamicsScale, 2).ToString(CultureInfo.InvariantCulture)}:{s.LeadOrnamentLevel}:[{FormatBarOverrides(s.LeadBarOverrides)}]:{string.Join(",", s.AccompanimentSlots.Select(sl => $"{sl.RoleId}:{sl.SourceTrackIndex}:{sl.ProgramOverride}:{sl.SidInstrumentId}:{sl.OctaveShift}:{sl.StereoPan}:{Math.Round(sl.DynamicsScale, 2).ToString(CultureInfo.InvariantCulture)}:{Math.Round(sl.ActivityScale, 2).ToString(CultureInfo.InvariantCulture)}:{sl.OrnamentLevel}:{sl.Muted}:[{FormatBarOverrides(sl.BarOverrides)}]"))}"))
            : "";
        string sidModelsKey = opts.SidModels is { Length: > 0 } ? string.Join(",", opts.SidModels) : "";
        string sidFontStackKey = opts.SidFontStack is { } stack
            ? $"{stack.Packs.Count}:{string.Join(",", stack.Packs.Select(p => $"{p.Manifest.Id}:{p.Manifest.Name}:{p.Manifest.Version}:{p.Manifest.UpdatedUtc}:{p.Bank.Entries.Count}"))}"
            : "";
        string audioRefMapKey = opts.AudioRefMap is { } arm
            ? $"{arm.Melodic.Count}:{arm.Drums.Count}:{string.Join(",", arm.Melodic.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value.Count}"))}:{string.Join(",", arm.Drums.Keys.OrderBy(k => k))}"
            : "";

        var store = _session.Instruments;
        string manualKey;
        string variantKey;
        string mixKey;
        lock (_session.StateLock)
        {
            manualKey = (store.ManualInstrumentMode
                ? $"M:{string.Join(",", store.ManualAllowedIds.OrderBy(x => x))}"
                : "A") + (store.SuppressAutoAllocation ? "|S1" : "|S0");
            variantKey = store.VariantRules.Count == 0
                ? ""
                : string.Join(";", store.VariantRules.OrderBy(kv => kv.Key).Select(kv =>
                {
                    var r = kv.Value;
                    return $"{kv.Key}={r.GroupId}:{r.GroupName}:{r.MinPitch}-{r.MaxPitch}:{r.MinVelocity}-{r.MaxVelocity}:{r.MinDurationSec.ToString("R", CultureInfo.InvariantCulture)}-{r.MaxDurationSec.ToString("R", CultureInfo.InvariantCulture)}:{r.Articulation}";
                }));
            mixKey = _session.MixOptimization.GetStructuralKeyLocked();
        }
        return string.Join("||",
            opts.MidiPath, opts.NumSids, opts.SidModel, sidModelsKey, opts.Multispeed,
            opts.Accompany, opts.AccompanyStyle, opts.Strophes, opts.VoiceAlloc,
            opts.Reverb?.ToString() ?? "auto", opts.AudibilityMode,
            Math.Round(opts.Brightness, 3).ToString(CultureInfo.InvariantCulture), opts.FilterRouting, opts.Layering,
            opts.SidFontPath ?? "", sidFontStackKey, opts.SoundFontPath ?? "",
            opts.AudioRefMapPath ?? "", audioRefMapKey,
            opts.MaxRamBytes?.ToString(CultureInfo.InvariantCulture) ?? "",
            opts.Autotune, opts.AutotuneAlways,
            opts.AutotuneEffort?.ToString() ?? "",
            opts.AutotuneIterations.ToString(CultureInfo.InvariantCulture),
            opts.AutotuneSeed.ToString(CultureInfo.InvariantCulture),
            opts.StereoStage,
            opts.TrackerTempo?.ToString(CultureInfo.InvariantCulture) ?? "",
            opts.NoMasterVol,
            opts.VideoStandard,
            trkParts, planParts, manualKey, variantKey, mixKey);
    }

    private static TrackerRow[][] CloneChRows(TrackerRow[][] src)
    {
        var copy = new TrackerRow[src.Length][];
        for (int ch = 0; ch < src.Length; ch++)
        {
            copy[ch] = new TrackerRow[src[ch].Length];
            Array.Copy(src[ch], copy[ch], src[ch].Length);
        }
        return copy;
    }

    private HashSet<int> CollectPreservedInstrumentIds(ConversionOptions opts, List<InstrumentDef> instruments)
    {
        int[] customizedKeys;
        lock (_session.StateLock)
            customizedKeys = _session.Instruments.CustomizedInstruments.Keys.ToArray();
        return SidAllocationPreparer.CollectExportPreservedInstrumentIds(opts, instruments, customizedKeys);
    }

    internal void PublishSidSnapshotState(ConversionOptions opts, PreparedSidAllocation prep)
    {
        var alloc = prep.Alloc;
        var store = _session.Instruments;
        var archive = _session.InstrumentArchive;
        lock (_session.StateLock)
        {
            if (_session.StateEpoch != prep.StateEpoch)
                return;
            if (store.SuppressAutoAllocation)
            {
                store.LastSidInstruments = alloc.Instruments
                    .Where(ins => store.ManualAllowedIds.Contains(ins.Id)
                        || (ins.BakedFromInstId > 0 && store.ManualAllowedIds.Contains(ins.BakedFromInstId)))
                    .ToList();
            }
            else
            {
                store.LastSidInstruments = alloc.Instruments.ToList();
                if (store.ManualInstrumentMode)
                {
                    foreach (var ins in alloc.Instruments)
                        store.ManualAllowedIds.Add(ins.Id);
                }
            }
            foreach (var ins in store.LastSidInstruments)
            {
                if (ins.AutoVariantRule is { } ar)
                    store.VariantRules.TryAdd(ins.Id, ar);
            }
            store.LastTables = alloc.Tables;
            foreach (var ins in store.LastSidInstruments)
            {
                bool overwriteFromStandalone = !store.CustomizedInstruments.ContainsKey(ins.Id)
                    && archive.TryGetProvenanceLocked(ins.Id, out var prevProv)
                    && prevProv.SourceKind == "standalone";
                if (!archive.HasBaselineLocked(ins.Id) || overwriteFromStandalone)
                    archive.RecordBaselineLocked(ins, "autotune", store.CustomRegressionInfo.GetValueOrDefault(ins.Id), overwrite: overwriteFromStandalone);
            }
        }

        int barRowsEff = Math.Max(4, prep.Meter.BarRows);
        int stropheCountEff = Math.Max(1, opts.StrophePlan?.Count ?? (opts.Strophes is >= 1 ? opts.Strophes.Value : (prep.OrigTotalRows <= 330 ? 3 : 2)));
        int strideEff = prep.StropheStrideRows is > 0 ? prep.StropheStrideRows.Value : prep.OrigTotalRows;
        int barsPerStrophe = Math.Max(1, (int)Math.Round(strideEff / (double)barRowsEff));
        int totalBarsEff = Math.Max(barsPerStrophe, barsPerStrophe * stropheCountEff);
        double[]? rowTimes = prep.RowTimesSec;
        double totalDurSec = rowTimes is { Length: > 0 } && rowTimes.Length > prep.TotRows
            ? rowTimes[prep.TotRows]
            : totalBarsEff * ((strideEff / (double)barsPerStrophe) * prep.SecPerRow);
        double avgSecPerRow = prep.TotRows > 0 && totalDurSec > 0 ? totalDurSec / prep.TotRows : prep.SecPerRow;
        double barDurSec = totalBarsEff > 0 ? totalDurSec / totalBarsEff : barRowsEff * prep.SecPerRow;
        var timelineMeta = new PreviewTimelineMeta(
            barsPerStrophe,
            stropheCountEff,
            totalBarsEff,
            totalDurSec,
            barDurSec,
            prep.Meter.TsNum,
            prep.Meter.TsDen);

        var chipModelEnums = prep.ChipModels
            .Select(DualSid.ToSidChipModel)
            .ToArray();
        var trackerSnapshot = opts.MutableArrangement is { Patterns.Count: > 0 } mutArr
            ? PreviewTrackerSnapshot.BuildFromArrangement(
                mutArr,
                alloc.ChRows,
                prep.TotRows,
                avgSecPerRow,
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
                rowTimes)
            : PreviewTrackerSnapshot.Build(
                alloc.ChRows,
                prep.TotRows,
                avgSecPerRow,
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
                opts.PatternLen,
                rowTimes,
                opts.ChannelPatternLens);

        lock (_session.StateLock)
        {
            if (_session.StateEpoch == prep.StateEpoch)
            {
                LastTimelineMeta = timelineMeta;
                LastTrackerSnapshot = trackerSnapshot;
            }
        }
    }

    /// <summary>
    /// Returns true if a MIDI song has neither a SidFont/AudioRefMap/Autotune source nor any manually created instruments.
    /// </summary>
    public bool HasMissingSidFontOrInstruments(ConversionOptions opts)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return false;
        bool hasAutoSource = opts.SidFontStack is not null
            || !string.IsNullOrWhiteSpace(opts.SidFontPath)
            || opts.AudioRefMap is not null
            || !string.IsNullOrWhiteSpace(opts.AudioRefMapPath)
            || opts.Autotune
            || opts.AutotuneAlways;
        if (hasAutoSource)
            return false;
        lock (_session.StateLock)
            return _session.Instruments.CustomizedInstruments.Count == 0;
    }

    /// <summary>
    /// Pre-computes <see cref="LastTrackerSnapshot"/>, <see cref="CustomInstrumentStore.LastSidInstruments"/>, and
    /// <see cref="LastTimelineMeta"/> in the background without touching audio playback.
    /// </summary>
    public void PrewarmSidSnapshot(ConversionOptions opts)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return;
        if (HasMissingSidFontOrInstruments(opts))
        {
            lock (_session.StateLock)
            {
                _session.Instruments.LastSidInstruments = [];
                LastTrackerSnapshot = null;
                LastPreviewTimeline = [];
                LastTimelineMeta = null;
            }
            return;
        }
        var prep = PrepareSidAllocation(opts);
        PublishSidSnapshotState(opts, prep);
        var timeline = BuildPreviewTimeline(opts, prep, activeVoices: null);
        lock (_session.StateLock)
        {
            if (_session.StateEpoch == prep.StateEpoch)
            {
                LastSidPreviewChipCount = 0;
                LastPreviewTimeline = timeline;
            }
        }
    }

    private static byte ResolveInstrumentWaveMask(
        InstrumentDef ins,
        SongTables tables,
        IReadOnlyDictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap)
    {
        if (customWavetablesSnap.TryGetValue(ins.Id, out var cwt))
        {
            foreach (var (w, _) in cwt)
            {
                if (w is >= 0x10 and < 0xF0)
                    return w;
            }
        }
        if (ins.WtPtr >= 1 && ins.WtPtr <= tables.WtL.Count)
        {
            for (int idx = ins.WtPtr - 1; idx < tables.WtL.Count && idx < ins.WtPtr + 15; idx++)
            {
                byte w = tables.WtL[idx];
                if (w == Gt2Constants.TableEndJump)
                    break;
                if (w is >= 0x10 and < 0xF0)
                    return w;
            }
        }
        return (byte)(ins.FirstWave >= 0x10 ? ins.FirstWave : 0x41);
    }

    private static bool IsPhysicallyInaudibleModulator(InstrumentDef ins, byte waveMask) =>
        ins.IsRingmodModulator
        || (ins.Ad == 0 && ins.Sr == 0 && (waveMask & Gt2Constants.WaveGate) == 0 && (ins.FirstWave & Gt2Constants.WaveGate) == 0);

    private List<PreviewNoteEvent> BuildPreviewTimeline(
        ConversionOptions opts,
        PreparedSidAllocation prep,
        IReadOnlySet<int>? activeVoices)
    {
        var alloc = prep.Alloc;
        double secPerRow = prep.SecPerRow;
        int totalVoices = prep.NumSids * 3;
        Dictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap;
        lock (_session.StateLock)
            customWavetablesSnap = _session.Instruments.CustomWavetables.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());

        var sounding = alloc.SoundingEvents ?? [];
        var timeline = new List<PreviewNoteEvent>(sounding.Count);
        var emittedStarts = new HashSet<(int Ch, int R0)>(sounding.Count);

        static int ResolveActiveInstAt(TrackerRow[][] chRows, int ch, int r0)
        {
            if (ch < 0 || ch >= chRows.Length) return 0;
            var rows = chRows[ch];
            int start = Math.Min(r0, rows.Length - 1);
            for (int r = start; r >= 0; r--)
            {
                if (rows[r].Inst > 0)
                    return rows[r].Inst;
            }
            return 0;
        }

        var overriddenCells = new HashSet<(int Ch, int Row)>();
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            foreach (var ov in opts.TrackerOverrides)
                if (ov.HasAnyChange)
                    overriddenCells.Add((ov.Channel, ov.Row));
        }

        var pendingEntries = new List<(int Ch, int R0, int DurRows, int ClampedPitch, int Prog, InstrumentDef Ins, byte WaveMask, bool InaudibleMod)>(sounding.Count);
        foreach (var ev in sounding)
        {
            if (ev.Ch < 0 || ev.Ch >= totalVoices)
                continue;
            if (activeVoices is not null && !activeVoices.Contains(ev.Ch))
                continue;
            if (overriddenCells.Contains((ev.Ch, ev.R0)))
                continue;

            int instId = ResolveActiveInstAt(alloc.ChRows, ev.Ch, ev.R0);
            if (instId <= 0)
                continue;
            var ins = alloc.Instruments.FirstOrDefault(x => x.Id == instId);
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
            int effectivePitch = ev.Pitch;
            if (ev.Ch < alloc.ChRows.Length && ev.R0 < alloc.ChRows[ev.Ch].Length)
            {
                byte rowNote = alloc.ChRows[ev.Ch][ev.R0].Note;
                if (rowNote >= Gt2Constants.NoteMin && rowNote <= Gt2Constants.NoteMax)
                    effectivePitch = (rowNote - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset;
            }
            int clampedPitch = Math.Clamp(effectivePitch, 12, 108);
            byte waveMask = ResolveInstrumentWaveMask(ins, alloc.Tables, customWavetablesSnap);
            bool inaudibleMod = IsPhysicallyInaudibleModulator(ins, waveMask);
            emittedStarts.Add((ev.Ch, ev.R0));
            pendingEntries.Add((ev.Ch, ev.R0, durRows, clampedPitch, ev.Prog, ins, waveMask, inaudibleMod));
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
                if (rowInstId == 0 || emittedStarts.Contains((ch, r)))
                    continue;

                var ins = alloc.Instruments.FirstOrDefault(x => x.Id == rowInstId);
                if (ins is null)
                    continue;

                bool isPercInst = ins.IsPercussion || ins.BaseS == 0;
                int maxSpan = isPercInst ? 4 : 16;
                int endR = r + 1;
                while (endR < rows.Length && endR - r < maxSpan)
                {
                    if (rows[endR].Note != Gt2Constants.NoteRest)
                        break;
                    endR++;
                }

                int durRows = Math.Max(1, endR - r);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                byte waveMask = ResolveInstrumentWaveMask(ins, alloc.Tables, customWavetablesSnap);
                bool inaudibleMod = IsPhysicallyInaudibleModulator(ins, waveMask);
                pendingEntries.Add((ch, r, durRows, clampedPitch, isPercInst ? 47 : 0, ins, waveMask, inaudibleMod));
            }
        }

        pendingEntries.Sort(static (a, b) =>
        {
            int c = a.Ch.CompareTo(b.Ch);
            return c != 0 ? c : a.R0.CompareTo(b.R0);
        });

        var prevFreqByCh = new Dictionary<int, double>();
        foreach (var entry in pendingEntries)
        {
            double startSec = SidAllocationPreparer.RowTimeAt(prep.RowTimesSec, entry.R0, secPerRow);
            double endSec = SidAllocationPreparer.RowTimeAt(prep.RowTimesSec, entry.R0 + entry.DurRows, secPerRow);
            double durSec = Math.Max(0.03, endSec - startSec);
            PitchCurveSample[]? sidCurve = null;
            if (entry.Ch < alloc.ChRows.Length)
            {
                double prevFw = prevFreqByCh.GetValueOrDefault(entry.Ch, 0.0);
                sidCurve = MidiPreviewBuilder.SampleTrackerPitchCurve(
                    alloc.ChRows[entry.Ch], entry.R0, entry.R0 + entry.DurRows, entry.ClampedPitch, alloc.Tables,
                    prep.RowTimesSec, secPerRow, prevFw, out double endFw);
                prevFreqByCh[entry.Ch] = endFw;
            }
            timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, entry.Ch, entry.ClampedPitch, entry.WaveMask, entry.Prog, entry.Ins.Id, entry.Ins.Name, entry.InaudibleMod, sidCurve));
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return timeline;
    }

    private List<PreviewNoteEvent> BuildStandalonePreviewTimeline(
        TrackerRow[][] chRows,
        int totalRows,
        IReadOnlyList<InstrumentDef> instruments,
        SongTables tables,
        double[] rowTimes,
        IReadOnlySet<int>? activeVoices)
    {
        int totalVoices = chRows.Length;
        Dictionary<int, List<(byte Wave, byte Note)>> customWavetablesSnap;
        lock (_session.StateLock)
            customWavetablesSnap = _session.Instruments.CustomWavetables.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());

        var timeline = new List<PreviewNoteEvent>();
        for (int ch = 0; ch < totalVoices; ch++)
        {
            if (activeVoices is not null && !activeVoices.Contains(ch))
                continue;
            var col = chRows[ch];
            int activeInst = 1;
            double prevFwS = 0.0;
            for (int r = 0; r < totalRows && r < col.Length; r++)
            {
                var row = col[r];
                if (row.Inst > 0) activeInst = row.Inst;
                if (row.Note < Gt2Constants.NoteMin || row.Note > Gt2Constants.NoteMax)
                    continue;

                var ins = instruments.FirstOrDefault(x => x.Id == activeInst) ?? instruments.FirstOrDefault();
                if (ins is null) continue;

                int endR = r + 1;
                while (endR < totalRows && endR < col.Length && col[endR].Note == Gt2Constants.NoteRest)
                    endR++;
                double startSec = rowTimes[r];
                double endSec = rowTimes[Math.Min(endR, totalRows)];
                double durSec = Math.Max(0.03, endSec - startSec);
                int clampedPitch = Math.Clamp((row.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 108);
                byte waveMask = ResolveInstrumentWaveMask(ins, tables, customWavetablesSnap);
                bool inaudibleMod = IsPhysicallyInaudibleModulator(ins, waveMask);
                var sidCurveS = MidiPreviewBuilder.SampleTrackerPitchCurve(
                    col, r, endR, clampedPitch, tables,
                    rowTimes, Math.Max(0.02, durSec / Math.Max(1, endR - r)), prevFwS, out double endFwS);
                prevFwS = endFwS;
                timeline.Add(new PreviewNoteEvent(startSec, startSec + durSec, ch, clampedPitch, waveMask, 0, ins.Id, ins.Name, inaudibleMod, sidCurveS));
            }
        }

        timeline.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return timeline;
    }

    private ulong LoadTrackerChipsProgressive(
        TrackerRow[][] chRows,
        int totalRows,
        IReadOnlyList<InstrumentDef> instruments,
        SongTables tables,
        double[]? rowTimesSec,
        double secPerRow,
        int numSids,
        string[] chipModels,
        int ms,
        int viceStereoMode,
        IReadOnlySet<int>? activeVoices,
        bool isNtsc = false)
    {
        if (totalRows <= 0)
        {
            NativeDsp.chipforge_audio_stop();
            return 0;
        }

        int safeNumSids = Math.Clamp(numSids, 1, 3);
        int totalVoices = safeNumSids * 3;

        (instruments, chRows, tables) = TablePruner.CompactForPlaybackSnapshot(
            instruments, chRows, totalRows, tables, multispeed: ms, isNtsc: isNtsc);

        ushort mutedVoiceMask = 0;
        if (activeVoices is not null)
        {
            for (int v = 0; v < totalVoices; v++)
            {
                if (!activeVoices.Contains(v))
                    mutedVoiceMask |= (ushort)(1 << v);
            }
        }

        var chipIs6581 = new byte[safeNumSids];
        for (int c = 0; c < safeNumSids; c++)
        {
            string model = c < chipModels.Length ? chipModels[c] : (chipModels.Length > 0 ? chipModels[0] : "8580");
            chipIs6581[c] = DualSid.Is6581(model) ? (byte)1 : (byte)0;
        }

        var rowTimes = new double[totalRows + 1];
        for (int r = 0; r <= totalRows; r++)
        {
            double t = SidAllocationPreparer.RowTimeAt(rowTimesSec, r, secPerRow);
            rowTimes[r] = r > 0 && t < rowTimes[r - 1] ? rowTimes[r - 1] : t;
        }
        rowTimes[totalRows] += 0.50;

        var rows = new NativeTrackerPreviewRow[totalVoices * totalRows];
        for (int ch = 0; ch < totalVoices; ch++)
        {
            var col = ch < chRows.Length ? chRows[ch] : [];
            int baseIdx = ch * totalRows;
            for (int r = 0; r < totalRows; r++)
            {
                if (r < col.Length)
                {
                    var src = col[r];
                    rows[baseIdx + r] = new NativeTrackerPreviewRow
                    {
                        Note = src.Note,
                        Inst = src.Inst,
                        Cmd = src.Cmd,
                        Data = src.Data,
                    };
                }
                else
                {
                    rows[baseIdx + r] = new NativeTrackerPreviewRow
                    {
                        Note = Gt2Constants.NoteRest,
                        Inst = 0,
                        Cmd = 0,
                        Data = 0,
                    };
                }
            }
        }

        int maxInstId = 0;
        foreach (var ins in instruments)
        {
            if (ins.Id > maxInstId)
                maxInstId = ins.Id;
        }
        var insts = new NativeTrackerPreviewInst[Math.Max(1, maxInstId)];
        for (int i = 0; i < insts.Length; i++)
        {
            insts[i] = new NativeTrackerPreviewInst
            {
                Ad = 0x09,
                Sr = 0xA6,
                GateTimer = Gt2Constants.DefaultGateTimer,
                FirstWave = Gt2Constants.FirstWaveTestGate,
            };
        }
        foreach (var ins in instruments)
        {
            if (ins.Id < 1 || ins.Id > insts.Length)
                continue;
            insts[ins.Id - 1] = new NativeTrackerPreviewInst
            {
                Ad = ins.Ad,
                Sr = ins.Sr,
                GateTimer = ins.GateTimer,
                FirstWave = ins.FirstWave,
                VibDelay = ins.VibDelay,
                IsPerNoteFilter = ins.IsPerNoteFilter ? (byte)1 : (byte)0,
                Pad = 0,
                WtPtr = (ushort)Math.Clamp(ins.WtPtr, 0, ushort.MaxValue),
                PtPtr = (ushort)Math.Clamp(ins.PtPtr, 0, ushort.MaxValue),
                FtPtr = (ushort)Math.Clamp(ins.FtPtr, 0, ushort.MaxValue),
                StPtr = (ushort)Math.Clamp(ins.StPtr, 0, ushort.MaxValue),
            };
        }

        byte stereoMode = safeNumSids >= 2 ? (byte)Math.Clamp(viceStereoMode, 0, 2) : (byte)0;
        SetViceStereoMode(stereoMode);

        return NativeDsp.LoadSidPreviewChipsProgressive(
            (uint)safeNumSids,
            ms,
            DefaultSampleRate,
            mutedVoiceMask,
            chipIs6581,
            totalRows,
            rowTimes,
            rows,
            insts,
            CollectionsMarshal.AsSpan(tables.WtL),
            CollectionsMarshal.AsSpan(tables.WtR),
            CollectionsMarshal.AsSpan(tables.PtL),
            CollectionsMarshal.AsSpan(tables.PtR),
            CollectionsMarshal.AsSpan(tables.FtL),
            CollectionsMarshal.AsSpan(tables.FtR),
            CollectionsMarshal.AsSpan(tables.StL),
            CollectionsMarshal.AsSpan(tables.StR),
            isNtsc: isNtsc);
    }

    public IReadOnlyList<int> ValidateSidPreviewInstruments(ConversionOptions opts)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return [];

        var prep = PrepareSidAllocation(opts);
        var chRows = prep.Alloc.ChRows;
        var validIds = prep.Alloc.Instruments.Select(i => i.Id).ToHashSet();
        int chLimit = Math.Min(prep.NumSids * 3, chRows.Length);

        var missingChannels = new List<int>();
        for (int ch = 0; ch < chLimit; ch++)
        {
            var rows = chRows[ch];
            int activeInst = 0;
            bool chMissing = false;
            for (int r = 0; r < rows.Length; r++)
            {
                if (rows[r].Inst > 0)
                    activeInst = rows[r].Inst;
                if (rows[r].Note >= Gt2Constants.NoteMin && rows[r].Note <= Gt2Constants.NoteMax)
                {
                    if (activeInst <= 0 || !validIds.Contains(activeInst))
                    {
                        chMissing = true;
                        break;
                    }
                }
            }
            if (chMissing)
                missingChannels.Add(ch + 1);
        }
        return missingChannels;
    }

    public (ulong TotalFrames, int VoiceCount) LoadSidPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null)
    {
        if (opts.SidFile is { } sidFile)
            return LoadSidFilePreview(opts, sidFile);

        if (opts.StandaloneSong is { } standalone)
            return LoadStandaloneSidPreview(opts, standalone, activeVoices);

        var prep = PrepareSidAllocation(opts);
        PublishSidSnapshotState(opts, prep);
        int numSids = prep.NumSids;
        int totalVoices = numSids * 3;
        var timeline = opts.MutableArrangement is { Patterns.Count: > 0 } && prep.RowTimesSec is { } mutRowTimes
            ? BuildStandalonePreviewTimeline(prep.Alloc.ChRows, prep.TotRows, prep.Alloc.Instruments, prep.Alloc.Tables, mutRowTimes, activeVoices)
            : BuildPreviewTimeline(opts, prep, activeVoices);

        if (timeline.Count == 0)
        {
            LastSidPreviewChipCount = 0;
            lock (_session.StateLock)
            {
                if (_session.StateEpoch == prep.StateEpoch)
                    LastPreviewTimeline = timeline;
            }
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        ulong frames = LoadTrackerChipsProgressive(
            prep.Alloc.ChRows,
            prep.TotRows,
            prep.Alloc.Instruments,
            prep.Alloc.Tables,
            prep.RowTimesSec,
            prep.SecPerRow,
            numSids,
            prep.ChipModels,
            prep.Ms,
            opts.ViceStereoPreviewMode,
            activeVoices,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        LastSidPreviewChipCount = frames > 0 ? numSids : 0;
        lock (_session.StateLock)
        {
            if (_session.StateEpoch == prep.StateEpoch)
                LastPreviewTimeline = timeline;
        }
        return (frames, totalVoices);
    }

    public ulong LoadSidSlotAuditionPreview(
        ConversionOptions opts,
        IReadOnlySet<int>? activeVoices = null)
    {
        if (opts.StandaloneSong is not null || string.IsNullOrWhiteSpace(opts.MidiPath))
            return 0;

        long capturedEpoch;
        lock (_session.StateLock)
            capturedEpoch = _session.StateEpoch;
        var prep = PrepareSidAllocationCore(opts);
        bool is6581 = prep.ChipModels.Length > 0 && DualSid.Is6581(prep.ChipModels[0]);
        _session.Instruments.ApplyCustomizedInstruments(prep.Alloc.Instruments, prep.Alloc.Tables, is6581);
        Stage3Fx.EnforceAllChipsZeroFilterConflicts(prep.Alloc.ChRows, prep.Alloc.Instruments, prep.Alloc.Tables, prep.NumSids, prep.TotRows);
        TrackerCellOverride.ApplyTo(prep.Alloc.ChRows, opts.TrackerOverrides);
        if (opts.TrackerOverrides is { Count: > 0 })
        {
            prep = prep with
            {
                RowTimesSec = SidAllocationPreparer.ComputeSidAllocationRowTimes(prep.Alloc.ChRows, prep.Alloc.Tables, prep.TotRows, prep.Ms, opts.VideoStandard, prep.SecPerRow)
            };
        }
        var timeline = BuildPreviewTimeline(opts, prep, activeVoices);
        if (timeline.Count == 0)
        {
            LastSidPreviewChipCount = 0;
            lock (_session.StateLock)
            {
                if (_session.StateEpoch == capturedEpoch)
                    LastPreviewTimeline = timeline;
            }
            NativeDsp.chipforge_audio_stop();
            return 0;
        }

        ulong frames = LoadTrackerChipsProgressive(
            prep.Alloc.ChRows,
            prep.TotRows,
            prep.Alloc.Instruments,
            prep.Alloc.Tables,
            prep.RowTimesSec,
            prep.SecPerRow,
            prep.NumSids,
            prep.ChipModels,
            prep.Ms,
            opts.ViceStereoPreviewMode,
            activeVoices,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        LastSidPreviewChipCount = frames > 0 ? prep.NumSids : 0;
        lock (_session.StateLock)
        {
            if (_session.StateEpoch == capturedEpoch)
                LastPreviewTimeline = timeline;
        }
        return frames;
    }

    public (ulong TotalFrames, int VoiceCount) LoadSidFilePreview(
        ConversionOptions opts,
        SidFileSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.Path) || !File.Exists(spec.Path))
        {
            lock (_session.StateLock)
            {
                _session.IncrementEpochLocked();
                LastSidPreviewChipCount = 0;
                LastPreviewTimeline = [];
                LastTrackerSnapshot = null;
                LastTimelineMeta = null;
            }
            NativeDsp.chipforge_audio_stop();
            return (0, Math.Clamp(spec.NumSids, 1, 3) * 3);
        }

        byte[] bytes = File.ReadAllBytes(spec.Path);
        int numSids = Math.Clamp(spec.NumSids, 1, 3);
        int totalVoices = numSids * 3;
        var chipModels = DualSid.ResolveSidModels(
            opts.SidModel.ToCliString(),
            numSids,
            opts.SidModels?.Select(m => m.ToCliString()));
        int chipMask = 0;
        for (int c = 0; c < numSids; c++)
        {
            if (string.Equals(chipModels[c], "6581", StringComparison.OrdinalIgnoreCase))
                chipMask |= 1 << c;
        }
        int ntscOverride = opts.VideoStandard == VideoStandard.Ntsc ? 1 : 0;
        double dur = double.IsFinite(spec.DurationSec) && spec.DurationSec > 0.0 ? spec.DurationSec : 180.0;
        long capturedEpoch;
        lock (_session.StateLock)
        {
            _session.IncrementEpochLocked();
            capturedEpoch = _session.StateEpoch;
        }

        ulong frames = NativeDsp.LoadSidFileProgressive(
            bytes,
            spec.ActiveSubtune,
            chipMask,
            ntscOverride,
            (byte)Math.Clamp(opts.ViceStereoPreviewMode, 0, 2),
            dur,
            DefaultSampleRate);

        if (frames == 0)
            NativeDsp.chipforge_audio_stop();

        lock (_session.StateLock)
        {
            if (_session.StateEpoch == capturedEpoch)
            {
                LastSidPreviewChipCount = frames > 0 ? numSids : 0;
                LastPreviewTimeline = [];
                LastTrackerSnapshot = null;
                LastTimelineMeta = frames > 0
                    ? new PreviewTimelineMeta(
                        BarsPerStrophe: 1,
                        StropheCount: 1,
                        TotalBars: Math.Max(1, (int)Math.Ceiling(dur / 2.0)),
                        TotalSec: dur,
                        BarDurationSec: 2.0,
                        TsNum: 4,
                        TsDen: 4)
                    : null;
            }
        }
        return (frames, totalVoices);
    }

    private (ulong TotalFrames, int VoiceCount) LoadStandaloneSidPreview(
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

        List<InstrumentDef> instruments;
        SongTables tables;
        int totalRows;
        double secPerRow;
        int barRows;
        int beatRows = Math.Clamp(spec.RowsPerBeat, 2, 8);
        TrackerRow[][] chRows;

        int initialTempoTicks = 6;
        bool isImportedSng = !string.IsNullOrWhiteSpace(spec.ImportedSngPath) && File.Exists(spec.ImportedSngPath);
        MutableArrangementData? effectiveArrangement = spec.Arrangement is { Patterns.Count: > 0 } ? spec.Arrangement : null;
        if (isImportedSng)
        {
            var sng = SngReader.ReadFile(spec.ImportedSngPath!, ms, spec.ImportedSngSubtuneIndex);
            numSids = Math.Clamp(sng.NumSids, 1, 3);
            totalVoices = numSids * 3;
            chipModels = DualSid.ResolveSidModels(
                opts.SidModel.ToCliString(),
                numSids,
                opts.SidModels?.Select(m => m.ToCliString()));
            instruments = sng.Instruments;
            tables = sng.Tables;
            secPerRow = sng.SecPerRow;
            barRows = sng.BarRows;
            initialTempoTicks = sng.InitialTempoTicks;
            if (effectiveArrangement is not null)
            {
                chRows = effectiveArrangement.ExpandToChannelRows(totalVoices, out totalRows);
                totalRows = Math.Max(1, totalRows);
            }
            else
            {
                totalRows = Math.Max(sng.TotalRows, spec.TotalRows);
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
        }
        else
        {
            tables = new SongTables();
            tables.WtL.Add(0x41); tables.WtR.Add(0x00);
            tables.WtL.Add(0xFF); tables.WtR.Add(0x01);
            instruments =
            [
                new InstrumentDef
                {
                    Id = 1,
                    Name = "Init SID",
                    Ad = 0x1A,
                    Sr = 0xA6,
                    FirstWave = 0x09,
                    GateTimer = 0x02,
                    VibDelay = 0x14,
                    WtPtr = 1,
                }
            ];
            secPerRow = spec.SecPerRow;
            barRows = spec.BarRows;
            if (effectiveArrangement is not null)
            {
                chRows = effectiveArrangement.ExpandToChannelRows(totalVoices, out totalRows);
                totalRows = Math.Max(1, totalRows);
            }
            else
            {
                totalRows = spec.TotalRows;
                chRows = new TrackerRow[totalVoices][];
                for (int ch = 0; ch < totalVoices; ch++)
                {
                    var col = new TrackerRow[totalRows];
                    for (int r = 0; r < totalRows; r++)
                        col[r] = new TrackerRow { Note = Gt2Constants.NoteRest };
                    chRows[ch] = col;
                }
            }
        }
        TrackerCellOverride.ApplyTo(chRows, opts.TrackerOverrides);
        bool is6581 = chipModels.Length > 0 && DualSid.Is6581(chipModels[0]);
        var store = _session.Instruments;
        var archive = _session.InstrumentArchive;
        store.ApplyCustomizedInstruments(instruments, tables, is6581);

        lock (_session.StateLock)
        {
            if (store.ManualInstrumentMode)
            {
                instruments = instruments
                    .Where(ins => store.ManualAllowedIds.Contains(ins.Id)
                        || (ins.BakedFromInstId > 0 && store.ManualAllowedIds.Contains(ins.BakedFromInstId)))
                    .ToList();
                var presentIds = instruments.Select(i => i.Id).ToHashSet();
                foreach (int allowedId in store.ManualAllowedIds.OrderBy(x => x))
                {
                    if (!presentIds.Contains(allowedId) && store.CustomizedInstruments.TryGetValue(allowedId, out var cust))
                        instruments.Add(cust.Clone());
                }
            }
            store.LastSidInstruments = instruments;
            store.LastTables = tables;
            foreach (var ins in instruments)
            {
                bool overwriteFromMidi = !store.CustomizedInstruments.ContainsKey(ins.Id)
                    && !store.ManualInstrumentMode
                    && archive.TryGetProvenanceLocked(ins.Id, out var prevProv)
                    && prevProv.SourceKind == "autotune";
                archive.RecordBaselineLocked(ins, "standalone", null, overwrite: overwriteFromMidi);
            }
        }
        double frameHz = opts.VideoStandard == VideoStandard.Ntsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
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
            .Select(DualSid.ToSidChipModel)
            .ToArray();
        int? effectivePatternLen = opts.PatternLen ?? (!isImportedSng ? Math.Clamp(barRows, 4, 128) : null);
        LastTrackerSnapshot = effectiveArrangement is not null
            ? PreviewTrackerSnapshot.BuildFromArrangement(
                effectiveArrangement, chRows, totalRows, avgSecPerRow, barRows, beatRows, totalRows, 1,
                spec.TsNum, spec.TsDen, numSids, chipModelEnums, instruments, tables, rowTimes)
            : PreviewTrackerSnapshot.Build(
                chRows, totalRows, avgSecPerRow, barRows, beatRows, totalRows, 1,
                spec.TsNum, spec.TsDen, numSids, chipModelEnums, instruments, tables, effectivePatternLen, rowTimes, opts.ChannelPatternLens);

        var timeline = BuildStandalonePreviewTimeline(chRows, totalRows, instruments, tables, rowTimes, activeVoices);
        LastPreviewTimeline = timeline;
        if (totalRows <= 0 || rowTimes.Length <= totalRows)
        {
            LastSidPreviewChipCount = 0;
            NativeDsp.chipforge_audio_stop();
            return (0, totalVoices);
        }

        ulong frames = LoadTrackerChipsProgressive(
            chRows,
            totalRows,
            instruments,
            tables,
            rowTimes,
            avgSecPerRow,
            numSids,
            chipModels,
            ms,
            opts.ViceStereoPreviewMode,
            activeVoices,
            isNtsc: opts.VideoStandard == VideoStandard.Ntsc);

        LastSidPreviewChipCount = frames > 0 ? numSids : 0;
        return (frames, totalVoices);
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

    public static void SetLiveVoiceMuteMask(ushort mask)
    {
        try
        {
            NativeDsp.chipforge_audio_set_live_voice_mute_mask(mask);
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    public void ClearPreviewTimeline()
    {
        lock (_session.StateLock)
        {
            LastPreviewTimeline = [];
            LastSidPreviewChipCount = 0;
        }
    }

    public void SetPreviewTimeline(IReadOnlyList<PreviewNoteEvent> events, int sidChipCount = 0)
    {
        lock (_session.StateLock)
        {
            LastPreviewTimeline = events ?? [];
            LastSidPreviewChipCount = Math.Clamp(sidChipCount, 0, 3);
        }
    }

    public void RebuildPreviewTimelineFromSnapshot(PreviewTrackerSnapshot snap)
    {
        if (snap is null || snap.TotalRows <= 0)
            return;
        double[] rowTimes = snap.RowTimesSec is { Length: > 0 } rt && rt.Length > snap.TotalRows
            ? rt
            : Enumerable.Range(0, snap.TotalRows + 1).Select(r => r * Math.Max(0.001, snap.SecPerRow)).ToArray();
        var timeline = BuildStandalonePreviewTimeline(
            snap.ChannelRows,
            snap.TotalRows,
            snap.Instruments,
            snap.Tables,
            rowTimes,
            activeVoices: null);
        lock (_session.StateLock)
        {
            LastPreviewTimeline = timeline;
            LastSidPreviewChipCount = Math.Clamp(snap.NumSids, 0, 3);
        }
    }

    public void LoadStereoPcmAndPlay(float[] interleavedStereo, uint sampleRate, int viceStereoMode = 1)
    {
        if (interleavedStereo is null || interleavedStereo.Length < 2)
        {
            Stop();
            return;
        }
        lock (_session.StateLock)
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

    public static bool TryGetVoiceCtrl(int voiceIdx, out byte ctrl)
    {
        ctrl = 0;
        if (voiceIdx < 0)
            return false;
        try
        {
            int raw = NativeDsp.chipforge_audio_get_voice_ctrl((uint)voiceIdx);
            if (raw < 0) return false;
            ctrl = (byte)raw;
            return true;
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

    public static bool TryGetVoiceScopeAt(int voiceIdx, ulong framePos, float[] outScope)
    {
        if (voiceIdx < 0 || outScope is null || outScope.Length == 0)
            return false;
        fixed (float* pScope = outScope)
        {
            return NativeDsp.chipforge_audio_get_voice_scope_at((uint)voiceIdx, (nuint)framePos, pScope, (nuint)outScope.Length) != 0;
        }
    }

    public static bool TryGetVoiceCtrlAt(int voiceIdx, ulong framePos, out byte ctrl)
    {
        ctrl = 0;
        if (voiceIdx < 0)
            return false;
        int raw = NativeDsp.chipforge_audio_get_voice_ctrl_at((uint)voiceIdx, (nuint)framePos);
        if (raw < 0) return false;
        ctrl = (byte)raw;
        return true;
    }

    public static bool TryGetChipScopeAt(int chipIdx, ulong framePos, float[] outScope)
    {
        if (chipIdx < 0 || outScope is null || outScope.Length == 0)
            return false;
        fixed (float* pScope = outScope)
        {
            return NativeDsp.chipforge_audio_get_chip_scope_at((uint)chipIdx, (nuint)framePos, pScope, (nuint)outScope.Length) != 0;
        }
    }

    public static bool TryGetChipRegisters(int chipIndex, Span<byte> dest)
    {
        if (chipIndex < 0 || dest.Length < 25)
            return false;
        fixed (byte* pRegs = dest)
        {
            return NativeDsp.chipforge_audio_get_chip_regs((uint)chipIndex, pRegs, (uint)dest.Length) != 0;
        }
    }

    public static bool TryGetChipRegistersAt(long frameIdx, int chipIndex, Span<byte> dest)
    {
        if (frameIdx < 0 || chipIndex < 0 || dest.Length < 25)
            return false;
        fixed (byte* pRegs = dest)
        {
            return NativeDsp.chipforge_audio_get_chip_regs_at((nuint)frameIdx, (uint)chipIndex, pRegs, (uint)dest.Length) != 0;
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
        NativeDsp.chipforge_audio_status(
            out var frame,
            out var total,
            out var sr,
            out var playing,
            out var buffered,
            out var rendering);
        return new AudioPlayerStatus(frame, total, sr, playing != 0, buffered, rendering != 0);
    }

    public static ulong GetBufferedFrames() => (ulong)NativeDsp.chipforge_audio_buffered_frames();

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

    public void AuditionSidInstrument(
        InstrumentDef ins,
        int pitch = 60,
        bool is6581 = false,
        int multispeed = 1,
        float gateSec = 0.0f,
        float velocity = 1.0f) =>
        AuditionSidInstrumentLayers([(ins, 0.0f, (byte)15)], pitch, is6581, multispeed, gateSec, velocity);

    private (NativeSidGenome Genome, NativeFilterSpec Filter, bool HasFilter) BuildLiveGenomeAndFilterLocked(
        InstrumentDef ins,
        SongTables tables,
        int multispeed)
    {
        var store = _session.Instruments;
        var genome = store.BuildGenomeFromInstrumentLocked(ins, tables, 12, sanitizeExternalJumps: true);
        bool hasFilt = store.CustomFilters.TryGetValue(ins.Id, out var custFilt) && custFilt.FiltEnabled != 0;
        if (!hasFilt && ins.IsPerNoteFilter && ins.FtPtr > 0)
        {
            var (_, tableFilt, _, _) = GenomeTables.ReadGenomeDetailed(ins, tables, Math.Max(1, multispeed));
            if (tableFilt.FiltEnabled != 0)
            {
                custFilt = tableFilt;
                hasFilt = true;
            }
        }
        return (genome, hasFilt ? custFilt : default, hasFilt);
    }

    internal NativeSidPreviewNote[] BuildLiveAuditionNotes(
        IReadOnlyList<(InstrumentDef Inst, float DetuneCents, byte LayerVol)> layers,
        int pitch,
        int multispeed,
        float gateSec) =>
        BuildLiveAuditionNotesWithInstIds(layers, pitch, multispeed, gateSec).Notes;

    private (NativeSidPreviewNote[] Notes, ushort[] InstIds) BuildLiveAuditionNotesWithInstIds(
        IReadOnlyList<(InstrumentDef Inst, float DetuneCents, byte LayerVol)> layers,
        int pitch,
        int multispeed,
        float gateSec)
    {
        if (layers.Count == 0)
            return ([], []);

        int keyPitch = Math.Clamp(pitch, 24, 96);
        var builtNotes = new List<NativeSidPreviewNote>(layers.Count);
        var builtInstIds = new List<ushort>(layers.Count);
        lock (_session.StateLock)
        {
            var tables = _session.Instruments.LastTables ?? new SongTables();
            for (int i = 0; i < layers.Count; i++)
            {
                var (ins, detuneCents, layerVol) = layers[i];
                var (genome, filt, hasFilt) = BuildLiveGenomeAndFilterLocked(ins, tables, multispeed);
                int transposeSemis = (int)Math.Round(detuneCents / 100.0f);
                int rawLayerPitch = keyPitch + transposeSemis;
                if (i > 0 && (rawLayerPitch < Gt2Constants.MidiNoteOffset || rawLayerPitch > 107))
                    continue;
                int layerPitch = Math.Clamp(rawLayerPitch, Gt2Constants.MidiNoteOffset, 107);
                int maxWtRel = 0;
                int wtLen = Math.Clamp((int)genome.WtLen, 1, 16);
                for (int wi = 0; wi < wtLen; wi++)
                {
                    byte w = genome.WtWave[wi];
                    byte n = genome.WtNote[wi];
                    if (w is >= 0x10 and < 0xF0 && n < Gt2Constants.NoteMin && n > maxWtRel)
                        maxWtRel = n;
                }
                if (maxWtRel > 0 && (layerPitch - Gt2Constants.MidiNoteOffset) + maxWtRel > Gt2Constants.MaxFreqTableIndex)
                {
                    int gtNote = MidiParser.MidiPitchToGt(layerPitch, maxWtRel);
                    layerPitch = Math.Clamp((gtNote - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 12, 107);
                }

                float dynVal = Math.Clamp(0.95f * (Math.Clamp(layerVol, (byte)1, (byte)15) / 15.0f), 0.1f, 1.0f);
                builtNotes.Add(new NativeSidPreviewNote
                {
                    StartSec = 0.0f,
                    DurSec = gateSec > 0.0f ? gateSec : 1.0f,
                    Pitch = layerPitch,
                    DynVal = dynVal,
                    Genome = genome,
                    Filter = filt,
                    HasFilter = hasFilt ? (byte)1 : (byte)0,
                });
                builtInstIds.Add((ushort)Math.Clamp(ins.Id, 0, ushort.MaxValue));
            }
        }
        return (builtNotes.ToArray(), builtInstIds.ToArray());
    }

    public void AuditionSidInstrumentLayers(
        IReadOnlyList<(InstrumentDef Ins, float DetuneCents, byte LayerVol)> layers,
        int pitch = 60,
        bool is6581 = false,
        int multispeed = 1,
        float gateSec = 0.0f,
        float velocity = 1.0f)
    {
        if (layers.Count == 0)
            return;

        var (notes, instIds) = BuildLiveAuditionNotesWithInstIds(layers, pitch, multispeed, gateSec);
        if (notes.Length == 0)
            return;

        int keyPitch = Math.Clamp(pitch, 24, 96);
        SyncLiveSpeedTable();
        float clampedVel = Math.Clamp(velocity, 0.0f, 1.0f);
        fixed (NativeSidPreviewNote* pNotes = notes)
        fixed (ushort* pInstIds = instIds)
        {
            NativeDsp.chipforge_audio_live_notes_on(
                pNotes,
                pInstIds,
                (nuint)notes.Length,
                keyPitch,
                clampedVel,
                is6581 ? (byte)1 : (byte)0,
                multispeed,
                Math.Max(0.0f, gateSec));
        }
    }

    private void SyncLiveSpeedTable()
    {
        var st = _session.Instruments.GetCustomSpeedTable();
        if (st.Count == 0)
        {
            NativeDsp.chipforge_audio_live_set_speed_table(null, null, 0);
            return;
        }
        int len = Math.Min(st.Count, 256);
        var stL = new byte[len];
        var stR = new byte[len];
        for (int i = 0; i < len; i++)
        {
            stL[i] = st[i].L;
            stR[i] = st[i].R;
        }
        fixed (byte* pStL = stL)
        fixed (byte* pStR = stR)
        {
            NativeDsp.chipforge_audio_live_set_speed_table(pStL, pStR, (nuint)len);
        }
    }

    public void UpdateLiveAuditionParams(InstrumentDef ins, int multispeed = 1)
    {
        ArgumentNullException.ThrowIfNull(ins);
        SyncLiveSpeedTable();
        NativeSidSynthPatch patch;
        lock (_session.StateLock)
        {
            var tables = _session.Instruments.LastTables ?? new SongTables();
            var (genome, filt, hasFilt) = BuildLiveGenomeAndFilterLocked(ins, tables, multispeed);
            patch = new NativeSidSynthPatch
            {
                Genome = genome,
                Filter = filt,
                HasFilter = hasFilt ? (byte)1 : (byte)0,
            };
        }
        NativeDsp.chipforge_audio_live_update_params((ushort)Math.Clamp(ins.Id, 0, ushort.MaxValue), in patch);
    }

    public static void ReleaseAuditionNote(int pitch) =>
        NativeDsp.chipforge_audio_live_note_off(pitch >= 0 ? Math.Clamp(pitch, 24, 96) : pitch);

    public static void ReleaseAudition() => NativeDsp.chipforge_audio_live_all_notes_off();

    public static void StopAudition() => NativeDsp.chipforge_audio_live_all_notes_off();

    public static bool ExportWav(string path) =>
        !string.IsNullOrWhiteSpace(path) && NativeDsp.chipforge_audio_export_wav(path) != 0;

    public List<string> ExportSidStems(ConversionOptions opts, string outputDir, Action<string>? log = null)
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

    public void AuditionGmNote(int gmProg, int pitch = 60, string? sf2Path = null, bool isPerc = false)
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
            &note, 1, null, 0, DefaultSampleRate);
        NativeDsp.chipforge_audio_play();
    }
}
