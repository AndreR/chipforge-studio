namespace ChipForge.Core.Diagnostics;

/// <summary>
/// Safe managed snapshot of <see cref="NativeDiagCaptureReport"/> returned by <see cref="AudioJudgeCaptureService"/>.
/// </summary>
public sealed class DiagnosticCaptureReport
{
    public required uint SampleRate { get; init; }
    public required int NumSids { get; init; }
    public required ulong TotalFrames { get; init; }
    public required ulong FirstActiveFrame { get; init; }
    public required ulong LastActiveFrame { get; init; }
    public required long LoopSeamFrame { get; init; }
    public required float SidLufsRaw { get; init; }
    public required float SidTruePeakDbtp { get; init; }
    public required float SidDcOffset { get; init; }
    public required float SidSubRumbleDb { get; init; }
    public required uint SidClippedSamples { get; init; }
    public required ushort ActiveRefChannelMask { get; init; }
    public required byte StereoMode { get; init; }
    public required float[] ChipPanL { get; init; }
    public required float[] ChipPanR { get; init; }
    public required float[] ChipMaxImdResidual { get; init; }
    public required float[] ChipRmsImdResidual { get; init; }
    public required float[] ChipMaxQuiescentPop { get; init; }
    public required float[] VoicePreRms { get; init; }
    public required float[] VoicePostRms { get; init; }
    public required float LoopSeamMaxStep { get; init; }
    public required float RefLufsRaw { get; init; }
    public required float RefTruePeakDbtp { get; init; }
    public required uint TickSnapshotCount { get; init; }
    public required TickAttributionMap Attribution { get; init; }

    public double DurationSec => SampleRate > 0 ? TotalFrames / (double)SampleRate : 0.0;
}

/// <summary>
/// Options controlling stateless lockstep diagnostic capture.
/// </summary>
public sealed record DiagnosticCaptureOptions
{
    public uint SampleRate { get; init; } = 48_000;
    public byte StereoMode { get; init; }
    public bool NormalizeLufs { get; init; } = true;
    public float TargetLufs { get; init; } = -16.0f;
    public uint PrerollMs { get; init; } = 250;
    public uint LfsrSeed { get; init; } = 0x5A7E_3C19;
    public SidChipModel[]? ChipModels { get; init; }
    public ushort MutedVoiceMask { get; init; }
    public int? MultispeedOverride { get; init; }
    public bool? IsNtscOverride { get; init; }
    public int? LoopRowOverride { get; init; }
    public uint LoopWrapMs { get; init; } = 2500;
}

/// <summary>
/// Safe managed bridge to the stateless Rust multi-tap SID and dry SF2 capture harness.
/// Never touches <see cref="PreviewAudioService"/> global UI playback state.
/// </summary>
public static class AudioJudgeCaptureService
{
    public static DiagnosticCaptureReport CaptureSng(
        string sngPath,
        DiagnosticCaptureOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sngPath);
        var opts = options ?? new DiagnosticCaptureOptions();
        var sng = SngReader.ReadFile(sngPath, multispeedOverride: opts.MultispeedOverride);
        return CaptureSng(sng, opts);
    }

    public static DiagnosticCaptureReport CaptureSng(
        ParsedSngSong sng,
        DiagnosticCaptureOptions? options = null,
        TickAttributionMap? attribution = null)
    {
        ArgumentNullException.ThrowIfNull(sng);
        var opts = options ?? new DiagnosticCaptureOptions();
        var attr = attribution ?? TickAttributionMap.FromParsedSng(sng);
        var (chip6581, rowTimes, rows, insts, wtL, wtR, ptL, ptR, ftL, ftR, stL, stR, ms) =
            PackSong(sng, opts);
        int loopRow = opts.LoopRowOverride ?? attr.LoopRow;
        uint wrapMs = loopRow >= 0 && loopRow < sng.TotalRows ? opts.LoopWrapMs : 0u;
        var cfg = NativeDiagCaptureConfig.CreateDefault(
            opts.SampleRate,
            opts.StereoMode,
            opts.NormalizeLufs,
            opts.TargetLufs,
            opts.PrerollMs,
            opts.LfsrSeed,
            loopRow,
            wrapMs);

        var nativeRep = InvokeCaptureSng(
            (uint)Math.Clamp(sng.NumSids, 1, 3),
            ms,
            opts.MutedVoiceMask,
            opts.IsNtscOverride ?? sng.IsNtsc,
            chip6581,
            sng.TotalRows,
            rowTimes,
            rows,
            insts,
            wtL,
            wtR,
            ptL,
            ptR,
            ftL,
            ftR,
            stL,
            stR,
            cfg,
            attr.Cells);

        return ToManagedReport(nativeRep, attr);
    }

    public static DiagnosticCaptureReport CaptureAb(
        string sngPath,
        string midiPath,
        string sf2Path,
        DiagnosticCaptureOptions? options = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sngPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(midiPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sf2Path);
        var opts = options ?? new DiagnosticCaptureOptions();
        var sng = SngReader.ReadFile(sngPath, multispeedOverride: opts.MultispeedOverride);
        return CaptureAb(sng, midiPath, sf2Path, opts, trackOverrides);
    }

    public static DiagnosticCaptureReport CaptureAb(
        ParsedSngSong sng,
        string midiPath,
        string sf2Path,
        DiagnosticCaptureOptions? options = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        TickAttributionMap? attribution = null)
    {
        ArgumentNullException.ThrowIfNull(sng);
        ArgumentException.ThrowIfNullOrWhiteSpace(midiPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sf2Path);
        var opts = options ?? new DiagnosticCaptureOptions();
        var attr = attribution ?? TickAttributionMap.FromParsedSng(sng);
        var (chip6581, rowTimes, rows, insts, wtL, wtR, ptL, ptR, ftL, ftR, stL, stR, ms) =
            PackSong(sng, opts);
        var (notes, ctrls) = ExtractDryMidiEvents(midiPath, trackOverrides);

        int loopRow = opts.LoopRowOverride ?? attr.LoopRow;
        uint wrapMs = loopRow >= 0 && loopRow < sng.TotalRows ? opts.LoopWrapMs : 0u;
        var cfg = NativeDiagCaptureConfig.CreateDefault(
            opts.SampleRate,
            opts.StereoMode,
            opts.NormalizeLufs,
            opts.TargetLufs,
            opts.PrerollMs,
            opts.LfsrSeed,
            loopRow,
            wrapMs);

        var nativeRep = InvokeCaptureAb(
            (uint)Math.Clamp(sng.NumSids, 1, 3),
            ms,
            opts.MutedVoiceMask,
            opts.IsNtscOverride ?? sng.IsNtsc,
            chip6581,
            sng.TotalRows,
            rowTimes,
            rows,
            insts,
            wtL,
            wtR,
            ptL,
            ptR,
            ftL,
            ftR,
            stL,
            stR,
            cfg,
            attr.Cells,
            sf2Path,
            notes,
            ctrls);

        return ToManagedReport(nativeRep, attr);
    }

    /// <summary>
    /// Extracts dry MIDI note/controller arrays for stateless <c>rustysynth</c> reference rendering,
    /// reusing <see cref="PreviewAudioService.ResolveMidiPreviewPitch"/> and
    /// <see cref="PreviewAudioService.BuildMidiPreviewControls"/> without mutating global player state.
    /// </summary>
    internal static (NativeMidiPreviewNote[] Notes, NativeMidiPreviewCtrl[] Ctrls) ExtractDryMidiEvents(
        string midiPath,
        IReadOnlyList<TrackOverride>? trackOverrides = null)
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

        // Align SF2 reference origin with the MIDI quantizer (which trims leading silence before the first note)
        // while keeping lead-in program/CC/pitch-bend events pinned to t = 0.0.
        int firstNoteTick = int.MaxValue;
        for (int ti = 0; ti < parsed.Tracks.Count; ti++)
        {
            if (byTrack is not null && byTrack.TryGetValue(ti, out var ovChk) && !ovChk.Enabled)
                continue;
            var trkChk = parsed.Tracks[ti];
            for (int ni = 0; ni < trkChk.Count; ni++)
            {
                if (trkChk[ni].StartTick < firstNoteTick)
                    firstNoteTick = trkChk[ni].StartTick;
            }
        }
        double originSec = (firstNoteTick > 0 && firstNoteTick < int.MaxValue) ? TickToSec(firstNoteTick) : 0.0;
        double AlignedTickToSec(int tick) => Math.Max(0.0, TickToSec(tick) - originSec);

        var notes = new List<NativeMidiPreviewNote>(1024);
        var ctrls = new List<NativeMidiPreviewCtrl>(1024);
        var emittedSynthChCtrls = new HashSet<int>();
        var emittedPercSourceCtrls = new HashSet<int>();
        int melodicChCounter = 0;

        for (int ti = 0; ti < parsed.Tracks.Count; ti++)
        {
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
                        ctrls.AddRange(PreviewAudioService.BuildMidiPreviewControls(parsed.TrackChannelEvents[ti], ch, AlignedTickToSec));
                }
                else if (!melodicOverflow && emittedSynthChCtrls.Add(ch))
                {
                    ctrls.AddRange(PreviewAudioService.BuildMidiPreviewControls(parsed.TrackChannelEvents[ti], ch, AlignedTickToSec));
                }
            }

            foreach (var n in trk)
            {
                double startSec = AlignedTickToSec(n.StartTick);
                double endSec = AlignedTickToSec(n.StartTick + Math.Max(1, n.DurTick));
                double durSec = Math.Max(0.03, endSec - startSec);
                int prog = ov?.ProgramOverride ?? n.Program;
                notes.Add(new NativeMidiPreviewNote
                {
                    StartSec = (float)startSec,
                    DurSec = (float)durSec,
                    Channel = ch,
                    Pitch = PreviewAudioService.ResolveMidiPreviewPitch(n, isPerc),
                    Vel = Math.Clamp(n.Velocity, 1, 127),
                    Prog = Math.Clamp(prog, 0, 127),
                });
            }
        }

        return (notes.ToArray(), ctrls.ToArray());
    }

    private static (
        byte[] Chip6581,
        double[] RowTimes,
        NativeTrackerPreviewRow[] Rows,
        NativeTrackerPreviewInst[] Insts,
        byte[] WtL,
        byte[] WtR,
        byte[] PtL,
        byte[] PtR,
        byte[] FtL,
        byte[] FtR,
        byte[] StL,
        byte[] StR,
        int Multispeed) PackSong(ParsedSngSong sng, DiagnosticCaptureOptions opts)
    {
        int nSids = Math.Clamp(sng.NumSids, 1, 3);
        int nCh = nSids * 3;
        int totalRows = sng.TotalRows;
        int ms = opts.MultispeedOverride ?? sng.DetectedMultispeed;
        double frameHz = (opts.IsNtscOverride ?? sng.IsNtsc) ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));

        var chip6581 = new byte[nSids];
        if (opts.ChipModels is { Length: > 0 })
        {
            for (int c = 0; c < nSids; c++)
            {
                var model = c < opts.ChipModels.Length ? opts.ChipModels[c] : opts.ChipModels[^1];
                chip6581[c] = (byte)(model == SidChipModel.Mos6581 ? 1 : 0);
            }
        }

        var rowTimes = SngReader.ComputeRowTimestamps(sng.ExpandedRows, sng.Tables, totalRows, tickHz, sng.InitialTempoTicks);
        var rows = new NativeTrackerPreviewRow[nCh * totalRows];
        for (int ch = 0; ch < nCh; ch++)
        {
            var col = ch < sng.ExpandedRows.Length ? sng.ExpandedRows[ch] : [];
            int dstBase = ch * totalRows;
            for (int r = 0; r < totalRows; r++)
            {
                var cell = r < col.Length ? col[r] : TrackerRow.Empty;
                rows[dstBase + r] = new NativeTrackerPreviewRow
                {
                    Note = cell.Note,
                    Inst = cell.Inst,
                    Cmd = cell.Cmd,
                    Data = cell.Data,
                };
            }
        }

        var insts = new NativeTrackerPreviewInst[sng.Instruments.Count];
        for (int i = 0; i < sng.Instruments.Count; i++)
        {
            var ins = sng.Instruments[i];
            insts[i] = new NativeTrackerPreviewInst
            {
                Ad = ins.Ad,
                Sr = ins.Sr,
                GateTimer = ins.GateTimer,
                FirstWave = ins.FirstWave,
                VibDelay = ins.VibDelay,
                IsPerNoteFilter = (byte)(ins.IsPerNoteFilter ? 1 : 0),
                Pad = 0,
                WtPtr = (ushort)Math.Clamp(ins.WtPtr, 0, ushort.MaxValue),
                PtPtr = (ushort)Math.Clamp(ins.PtPtr, 0, ushort.MaxValue),
                FtPtr = (ushort)Math.Clamp(ins.FtPtr, 0, ushort.MaxValue),
                StPtr = (ushort)Math.Clamp(ins.StPtr, 0, ushort.MaxValue),
            };
        }

        return (
            chip6581,
            rowTimes,
            rows,
            insts,
            sng.Tables.WtL.ToArray(),
            sng.Tables.WtR.ToArray(),
            sng.Tables.PtL.ToArray(),
            sng.Tables.PtR.ToArray(),
            sng.Tables.FtL.ToArray(),
            sng.Tables.FtR.ToArray(),
            sng.Tables.StL.ToArray(),
            sng.Tables.StR.ToArray(),
            ms);
    }

    private static unsafe NativeDiagCaptureReport InvokeCaptureSng(
        uint numSids,
        int multispeed,
        ushort mutedVoiceMask,
        bool isNtsc,
        ReadOnlySpan<byte> chipIs6581,
        int totalRows,
        ReadOnlySpan<double> rowTimes,
        ReadOnlySpan<NativeTrackerPreviewRow> rows,
        ReadOnlySpan<NativeTrackerPreviewInst> insts,
        ReadOnlySpan<byte> wtL,
        ReadOnlySpan<byte> wtR,
        ReadOnlySpan<byte> ptL,
        ReadOnlySpan<byte> ptR,
        ReadOnlySpan<byte> ftL,
        ReadOnlySpan<byte> ftR,
        ReadOnlySpan<byte> stL,
        ReadOnlySpan<byte> stR,
        NativeDiagCaptureConfig cfg,
        ReadOnlySpan<NativeTickAttribution> attrs)
    {
        nuint wtLen = (nuint)Math.Min(wtL.Length, wtR.Length);
        nuint ptLen = (nuint)Math.Min(ptL.Length, ptR.Length);
        nuint ftLen = (nuint)Math.Min(ftL.Length, ftR.Length);
        nuint stLen = (nuint)Math.Min(stL.Length, stR.Length);

        fixed (byte* pChip6581 = chipIs6581)
        fixed (double* pRowTimes = rowTimes)
        fixed (NativeTrackerPreviewRow* pRows = rows)
        fixed (NativeTrackerPreviewInst* pInsts = insts)
        fixed (byte* pWtL = wtL)
        fixed (byte* pWtR = wtR)
        fixed (byte* pPtL = ptL)
        fixed (byte* pPtR = ptR)
        fixed (byte* pFtL = ftL)
        fixed (byte* pFtR = ftR)
        fixed (byte* pStL = stL)
        fixed (byte* pStR = stR)
        fixed (NativeTickAttribution* pAttrs = attrs)
        {
            var song = new NativeTrackerPreviewSong
            {
                NumSids = numSids,
                Multispeed = multispeed,
                SampleRate = cfg.SampleRate,
                MutedVoiceMask = mutedVoiceMask,
                IsNtsc = (byte)(isNtsc ? 1 : 0),
                Pad0 = 0,
                ChipIs6581 = pChip6581,
                TotalRows = (nuint)totalRows,
                RowTimes = pRowTimes,
                Rows = pRows,
                Insts = pInsts,
                NumInsts = (nuint)insts.Length,
                WtL = wtLen > 0 ? pWtL : null,
                WtR = wtLen > 0 ? pWtR : null,
                WtLen = wtLen,
                PtL = ptLen > 0 ? pPtL : null,
                PtR = ptLen > 0 ? pPtR : null,
                PtLen = ptLen,
                FtL = ftLen > 0 ? pFtL : null,
                FtR = ftLen > 0 ? pFtR : null,
                FtLen = ftLen,
                StL = stLen > 0 ? pStL : null,
                StR = stLen > 0 ? pStR : null,
                StLen = stLen,
            };
            NativeDiagCaptureReport report = default;
            int rc = NativeDsp.chipforge_diag_capture_sng(
                &song,
                &cfg,
                attrs.IsEmpty ? null : pAttrs,
                (nuint)attrs.Length,
                &report);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_diag_capture_sng failed with error code {rc}.");
            return report;
        }
    }

    private static unsafe NativeDiagCaptureReport InvokeCaptureAb(
        uint numSids,
        int multispeed,
        ushort mutedVoiceMask,
        bool isNtsc,
        ReadOnlySpan<byte> chipIs6581,
        int totalRows,
        ReadOnlySpan<double> rowTimes,
        ReadOnlySpan<NativeTrackerPreviewRow> rows,
        ReadOnlySpan<NativeTrackerPreviewInst> insts,
        ReadOnlySpan<byte> wtL,
        ReadOnlySpan<byte> wtR,
        ReadOnlySpan<byte> ptL,
        ReadOnlySpan<byte> ptR,
        ReadOnlySpan<byte> ftL,
        ReadOnlySpan<byte> ftR,
        ReadOnlySpan<byte> stL,
        ReadOnlySpan<byte> stR,
        NativeDiagCaptureConfig cfg,
        ReadOnlySpan<NativeTickAttribution> attrs,
        string sf2Path,
        ReadOnlySpan<NativeMidiPreviewNote> notes,
        ReadOnlySpan<NativeMidiPreviewCtrl> ctrls)
    {
        nuint wtLen = (nuint)Math.Min(wtL.Length, wtR.Length);
        nuint ptLen = (nuint)Math.Min(ptL.Length, ptR.Length);
        nuint ftLen = (nuint)Math.Min(ftL.Length, ftR.Length);
        nuint stLen = (nuint)Math.Min(stL.Length, stR.Length);

        fixed (byte* pChip6581 = chipIs6581)
        fixed (double* pRowTimes = rowTimes)
        fixed (NativeTrackerPreviewRow* pRows = rows)
        fixed (NativeTrackerPreviewInst* pInsts = insts)
        fixed (byte* pWtL = wtL)
        fixed (byte* pWtR = wtR)
        fixed (byte* pPtL = ptL)
        fixed (byte* pPtR = ptR)
        fixed (byte* pFtL = ftL)
        fixed (byte* pFtR = ftR)
        fixed (byte* pStL = stL)
        fixed (byte* pStR = stR)
        fixed (NativeTickAttribution* pAttrs = attrs)
        fixed (NativeMidiPreviewNote* pNotes = notes)
        fixed (NativeMidiPreviewCtrl* pCtrls = ctrls)
        {
            var song = new NativeTrackerPreviewSong
            {
                NumSids = numSids,
                Multispeed = multispeed,
                SampleRate = cfg.SampleRate,
                MutedVoiceMask = mutedVoiceMask,
                IsNtsc = (byte)(isNtsc ? 1 : 0),
                Pad0 = 0,
                ChipIs6581 = pChip6581,
                TotalRows = (nuint)totalRows,
                RowTimes = pRowTimes,
                Rows = pRows,
                Insts = pInsts,
                NumInsts = (nuint)insts.Length,
                WtL = wtLen > 0 ? pWtL : null,
                WtR = wtLen > 0 ? pWtR : null,
                WtLen = wtLen,
                PtL = ptLen > 0 ? pPtL : null,
                PtR = ptLen > 0 ? pPtR : null,
                PtLen = ptLen,
                FtL = ftLen > 0 ? pFtL : null,
                FtR = ftLen > 0 ? pFtR : null,
                FtLen = ftLen,
                StL = stLen > 0 ? pStL : null,
                StR = stLen > 0 ? pStR : null,
                StLen = stLen,
            };
            NativeDiagCaptureReport report = default;
            int rc = NativeDsp.chipforge_diag_capture_ab(
                &song,
                &cfg,
                attrs.IsEmpty ? null : pAttrs,
                (nuint)attrs.Length,
                sf2Path,
                notes.IsEmpty ? null : pNotes,
                (nuint)notes.Length,
                ctrls.IsEmpty ? null : pCtrls,
                (nuint)ctrls.Length,
                &report);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_diag_capture_ab failed with error code {rc}.");
            return report;
        }
    }

    private static unsafe DiagnosticCaptureReport ToManagedReport(
        NativeDiagCaptureReport rep,
        TickAttributionMap attr)
    {
        var panL = new float[3];
        var panR = new float[3];
        var maxImd = new float[3];
        var rmsImd = new float[3];
        var maxPop = new float[3];
        var preRms = new float[9];
        var postRms = new float[9];
        for (int i = 0; i < 3; i++)
        {
            panL[i] = rep.ChipPanL[i];
            panR[i] = rep.ChipPanR[i];
            maxImd[i] = rep.ChipMaxImdResidual[i];
            rmsImd[i] = rep.ChipRmsImdResidual[i];
            maxPop[i] = rep.ChipMaxQuiescentPop[i];
        }
        for (int i = 0; i < 9; i++)
        {
            preRms[i] = rep.VoicePreRms[i];
            postRms[i] = rep.VoicePostRms[i];
        }

        return new DiagnosticCaptureReport
        {
            SampleRate = rep.SampleRate,
            NumSids = (int)rep.NumSids,
            TotalFrames = rep.TotalFrames,
            FirstActiveFrame = rep.FirstActiveFrame,
            LastActiveFrame = rep.LastActiveFrame,
            LoopSeamFrame = rep.LoopSeamFrame,
            SidLufsRaw = rep.SidLufsRaw,
            SidTruePeakDbtp = rep.SidTruePeakDbtp,
            SidDcOffset = rep.SidDcOffset,
            SidSubRumbleDb = rep.SidSubRumbleDb,
            SidClippedSamples = rep.SidClippedSamples,
            ActiveRefChannelMask = rep.ActiveRefChannelMask,
            StereoMode = rep.StereoMode,
            ChipPanL = panL,
            ChipPanR = panR,
            ChipMaxImdResidual = maxImd,
            ChipRmsImdResidual = rmsImd,
            ChipMaxQuiescentPop = maxPop,
            VoicePreRms = preRms,
            VoicePostRms = postRms,
            LoopSeamMaxStep = rep.LoopSeamMaxStep,
            RefLufsRaw = rep.RefLufsRaw,
            RefTruePeakDbtp = rep.RefTruePeakDbtp,
            TickSnapshotCount = rep.TickSnapshotCount,
            Attribution = attr,
        };
    }
}
