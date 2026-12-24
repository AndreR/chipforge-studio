using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace ChipForge.Core.Diagnostics;

public sealed record SliceProbeResult(
    string CcfSliceText,
    string? ProbePngPath,
    string? ProbeWavPath,
    int FrameCount,
    int EmittedLines);

/// <summary>
/// Safe managed Zoom-2 microscopic time-slice inspector (<c>slice --at t0..t1</c>) with
/// delta-compressed <c>CCF-1 SLICE</c> output and Zoom-3 multimodal probe generation
/// (<c>768x384</c> Set-of-Mark PNG + anti-aliased 127-tap Kaiser-Sinc <c>24 kHz</c> micro-WAV).
/// </summary>
public static class AudioJudgeSliceService
{
    private const int DefaultNumCols = 180;
    private const int ErbBins = 32;
    private const int LinBins = 96;
    private const uint ProbeSampleRate = 24_000;

    public static (float[] SharpPcts, float[] PromPcts, float[] RoughPcts) ComputeRegFramesCalibrationStats(
        ReadOnlySpan<byte> regFrames,
        int numFrames,
        double frameHz,
        bool is6581)
    {
        if (numFrames <= 0 || regFrames.Length < numFrames * 25)
            throw new ArgumentException("regFrames must contain at least numFrames * 25 bytes.");
        var sharp = new float[4];
        var prom = new float[4];
        var rough = new float[4];
        unsafe
        {
            fixed (byte* pRegs = regFrames)
            fixed (float* pS = sharp)
            fixed (float* pP = prom)
            fixed (float* pR = rough)
            {
                int rc = NativeDsp.chipforge_diag_render_reg_frames_stats(pRegs, (nuint)numFrames, frameHz, (byte)(is6581 ? 1 : 0), pS, pP, pR);
                if (rc != 0)
                    throw new InvalidOperationException($"chipforge_diag_render_reg_frames_stats failed with {rc}.");
            }
        }
        return (sharp, prom, rough);
    }

    public static float[] DownsampleTo24kKaiser127(ReadOnlySpan<float> src, uint srcSampleRate)
    {
        if (src.IsEmpty)
            return [];
        int cap = Math.Max(1, (int)Math.Ceiling(src.Length * (24_000.0 / Math.Max(1u, srcSampleRate))) + 16);
        var dst = new float[cap];
        unsafe
        {
            fixed (float* pSrc = src)
            fixed (float* pDst = dst)
            {
                int written = NativeDsp.chipforge_diag_downsample_24k_kaiser127(pSrc, (nuint)src.Length, srcSampleRate, pDst, (nuint)cap);
                if (written < 0)
                    throw new InvalidOperationException($"chipforge_diag_downsample_24k_kaiser127 failed with {written}.");
                return dst.Take(written).ToArray();
            }
        }
    }

    public static SliceProbeResult SliceWav(
        string wavPath,
        double startSec,
        double endSec,
        string? probeOutDir = null,
        string? tag = null,
        bool linearHarmonics = false,
        IReadOnlyList<string>? momentumLines = null,
        IReadOnlyList<SomProbeMarker>? markers = null)
    {
        var (left, right, sr) = AudioJudgeAnalyzer.ReadWavStereoFloat(wavPath);
        int maxFrames = Math.Max(16, (int)Math.Ceiling((endSec - startSec) * 60.0) + 16);
        var frames = new NativeTimeSliceFrame[maxFrames];
        var topErb = new float[DefaultNumCols * ErbBins];
        var midErb = new float[DefaultNumCols * ErbBins];
        var midLin = new float[DefaultNumCols * LinBins];
        int maxWav = Math.Max(256, (int)(ProbeSampleRate * 4));
        var wav24 = new float[maxWav];
        nuint wavLen = 0;

        int nFrames = InvokeSliceWav(left, right, sr, (float)startSec, (float)endSec, frames, topErb, midErb, midLin, wav24, ref wavLen);
        var sliceFrames = frames.Take(nFrames).ToArray();
        var probeAudio = wav24.Take((int)Math.Min(wavLen, (nuint)maxWav)).ToArray();

        return FinalizeSlice(
            mode: "WAV",
            sourceName: Path.GetFileName(wavPath),
            startSec: startSec,
            endSec: endSec,
            targetVoice: -1,
            frames: sliceFrames,
            topErb: topErb,
            midErb: midErb,
            midLin: midLin,
            probeWav24k: probeAudio,
            probeOutDir: probeOutDir,
            tag: tag ?? Path.GetFileNameWithoutExtension(wavPath),
            forceLinearHarmonics: linearHarmonics,
            momentumLines: momentumLines,
            markers: markers ?? []);
    }

    public static SliceProbeResult SliceSngOrAb(
        ParsedSngSong sng,
        DiagnosticCaptureOptions opts,
        double startSec,
        double endSec,
        string sourceName,
        string? midiPath = null,
        string? sf2Path = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        TickAttributionMap? attribution = null,
        int targetVoice = 0,
        int targetChannel = -1,
        string? probeOutDir = null,
        string? tag = null,
        bool linearHarmonics = false,
        IReadOnlyList<string>? momentumLines = null,
        IReadOnlyList<SomProbeMarker>? markers = null)
    {
        ArgumentNullException.ThrowIfNull(sng);
        var attr = attribution ?? TickAttributionMap.FromParsedSng(sng);
        NativeMidiPreviewNote[] notes = [];
        NativeMidiPreviewCtrl[] ctrls = [];
        bool isAb = !string.IsNullOrWhiteSpace(midiPath) && File.Exists(midiPath)
            && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path);
        if (isAb)
            (notes, ctrls) = AudioJudgeCaptureService.ExtractDryMidiEvents(midiPath!, trackOverrides);

        int maxFrames = Math.Max(16, (int)Math.Ceiling((endSec - startSec) * 60.0) + 16);
        var frames = new NativeTimeSliceFrame[maxFrames];
        var topErb = new float[DefaultNumCols * ErbBins];
        var midErb = new float[DefaultNumCols * ErbBins];
        var midLin = new float[DefaultNumCols * LinBins];
        int maxWav = Math.Max(256, (int)(ProbeSampleRate * 6));
        var wav24 = new float[maxWav];
        nuint wavLen = 0;

        int nFrames = InvokeSliceSng(
            sng, opts, attr, isAb ? sf2Path : null, notes, ctrls,
            (float)startSec, (float)endSec, (sbyte)targetVoice, (sbyte)targetChannel,
            frames, topErb, midErb, midLin, wav24, ref wavLen);

        var sliceFrames = frames.Take(nFrames).ToArray();
        var probeAudio = wav24.Take((int)Math.Min(wavLen, (nuint)maxWav)).ToArray();

        return FinalizeSlice(
            mode: isAb ? "AB" : "SNG",
            sourceName: sourceName,
            startSec: startSec,
            endSec: endSec,
            targetVoice: targetVoice,
            frames: sliceFrames,
            topErb: topErb,
            midErb: midErb,
            midLin: midLin,
            probeWav24k: probeAudio,
            probeOutDir: probeOutDir,
            tag: tag ?? Path.GetFileNameWithoutExtension(sourceName),
            forceLinearHarmonics: linearHarmonics,
            momentumLines: momentumLines,
            markers: markers ?? []);
    }

    private static SliceProbeResult FinalizeSlice(
        string mode,
        string sourceName,
        double startSec,
        double endSec,
        int targetVoice,
        NativeTimeSliceFrame[] frames,
        float[] topErb,
        float[] midErb,
        float[] midLin,
        float[] probeWav24k,
        string? probeOutDir,
        string tag,
        bool forceLinearHarmonics,
        IReadOnlyList<string>? momentumLines,
        IReadOnlyList<SomProbeMarker> markers)
    {
        string? pngPath = null;
        string? wavPath = null;
        string safeTag = SanitizeTag(tag);

        if (!string.IsNullOrWhiteSpace(probeOutDir))
        {
            Directory.CreateDirectory(probeOutDir);
            pngPath = Path.GetFullPath(Path.Combine(probeOutDir, $"strip_{safeTag}.png"));
            wavPath = Path.GetFullPath(Path.Combine(probeOutDir, $"ab_{safeTag}.wav"));

            bool useLinMid = forceLinearHarmonics || mode == "WAV";
            string topTitle = mode switch
            {
                "AB" => "SF2 DRY ERB (32 BAND)",
                "SNG" => "SID PRE-FILTER ERB (32 BAND)",
                _ => "WAV ERB (32 BAND)",
            };
            string midTitle = useLinMid
                ? "LINEAR HARMONIC SPECTRUM (0-6KHZ)"
                : "SID POST-FILTER ERB (32 BAND)";
            string botTitle = mode == "AB"
                ? "DELTA-SMR TIMELINE (DB)"
                : "SHARPNESS TIMELINE (ACUM)";

            var tl = new List<float>(frames.Length);
            foreach (var f in frames)
                tl.Add(mode == "AB" ? (f.SmrSidDb - f.SmrSf2Db) : f.SharpnessAcum);
            float tlMin = mode == "AB" ? -24f : 0f;
            float tlMax = mode == "AB" ? 12f : 4.0f;
            float tlRef = mode == "AB" ? -6f : 2.4f;

            AudioJudgePngProbe.WriteStripPng(
                pngPath,
                topTitle,
                midTitle,
                botTitle,
                topErb,
                ErbBins,
                useLinMid ? midLin : midErb,
                useLinMid ? LinBins : ErbBins,
                DefaultNumCols,
                startSec,
                endSec,
                tl,
                tlMin,
                tlMax,
                tlRef,
                isLinearMidFreq: useLinMid,
                markers: markers);

            WriteMonoPcm16Wav(wavPath, ProbeSampleRate, probeWav24k);
        }

        var (text, emitted) = FormatDeltaCompressed(mode, sourceName, startSec, endSec, targetVoice, frames, momentumLines, pngPath, wavPath);
        return new SliceProbeResult(text, pngPath, wavPath, frames.Length, emitted);
    }

    private static (string Text, int EmittedLines) FormatDeltaCompressed(
        string mode,
        string sourceName,
        double startSec,
        double endSec,
        int targetVoice,
        NativeTimeSliceFrame[] frames,
        IReadOnlyList<string>? momentumLines,
        string? pngPath,
        string? wavPath)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(1024);
        int tv = Math.Clamp(targetVoice >= 0 ? targetVoice : 0, 0, 8);

        sb.AppendLine($"# CCF-1 SLICE | MODE={mode} | SRC={sourceName} | WIN={startSec.ToString("0.00", inv)}..{endSec.ToString("0.00", inv)}s | FRAMES={frames.Length}");
        if (momentumLines is { Count: > 0 })
        {
            foreach (string ml in momentumLines)
                sb.AppendLine(ml);
        }
        if (pngPath is not null)
            sb.AppendLine($"# PROBE_PNG: {pngPath}");
        if (wavPath is not null)
            sb.AppendLine($"# PROBE_WAV: {wavPath}");

        int emitted = 0;
        int steadyRun = 0;
        bool hasPrev = false;
        NativeTimeSliceFrame prev = default;

        unsafe
        {
            for (int i = 0; i < frames.Length; i++)
            {
                var cur = frames[i];
                bool emit = !hasPrev || i == frames.Length - 1;
                if (!emit)
                {
                    bool structChanged = cur.RowIdx != prev.RowIdx
                        || cur.ActiveVoiceMask != prev.ActiveVoiceMask
                        || cur.VoiceRegs[tv * 7 + 4] != prev.VoiceRegs[tv * 7 + 4]
                        || cur.FilterRegs[(tv / 3) * 4 + 2] != prev.FilterRegs[(tv / 3) * 4 + 2]
                        || cur.FilterRegs[(tv / 3) * 4 + 3] != prev.FilterRegs[(tv / 3) * 4 + 3];
                    bool metricChanged = Math.Abs(cur.VoiceDetuneCents[tv] - prev.VoiceDetuneCents[tv]) >= 6.0f
                        || Math.Abs(cur.SharpnessAcum - prev.SharpnessAcum) >= 0.25f
                        || Math.Abs(cur.VoicePostDb[tv] - prev.VoicePostDb[tv]) >= 3.0f
                        || (cur.HasAb != 0 && Math.Abs((cur.SmrSidDb - cur.SmrSf2Db) - (prev.SmrSidDb - prev.SmrSf2Db)) >= 2.0f);
                    emit = structChanged || metricChanged;
                }

                if (!emit)
                {
                    steadyRun++;
                    continue;
                }

                if (steadyRun > 0)
                {
                    sb.AppendLine($"  .. (+{steadyRun} steady frames)");
                    steadyRun = 0;
                }

                string rowPart = cur.RowIdx >= 0 ? $" R{cur.RowIdx:D2}.{cur.TickInRow}" : "";
                string abPart = cur.HasAb != 0
                    ? $" dSMR={(cur.SmrSidDb - cur.SmrSf2Db).ToString("+0.0;-0.0", inv)}dB chr={cur.ChromaCos.ToString("0.00", inv)}"
                    : "";
                string voicePart = mode == "WAV"
                    ? $" f0={cur.VoiceF0Hz[0].ToString("0", inv)}Hz ct={cur.VoiceDetuneCents[0].ToString("+0;-0", inv)}"
                    : $" V{tv}:ctrl={cur.VoiceRegs[tv * 7 + 4]:X2} f0={cur.VoiceF0Hz[tv].ToString("0", inv)}Hz ct={cur.VoiceDetuneCents[tv].ToString("+0;-0", inv)} post={cur.VoicePostDb[tv].ToString("0", inv)}dB";
                sb.AppendLine($"  {cur.TimeSec.ToString("0.00", inv)}s{rowPart}{voicePart} shp={cur.SharpnessAcum.ToString("0.00", inv)} rgh={cur.RoughnessAsper.ToString("0.00", inv)}{abPart}");
                prev = cur;
                hasPrev = true;
                emitted++;
            }
        }

        return (sb.ToString(), emitted);
    }

    private static void WriteMonoPcm16Wav(string path, uint sampleRate, ReadOnlySpan<float> samples)
    {
        int dataBytes = samples.Length * 2;
        using var fs = File.Create(path);
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], 1); // mono
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[28..32], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], 2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], 16);
        "data"u8.CopyTo(hdr[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[40..44], dataBytes);
        fs.Write(hdr);

        byte[] buf = new byte[Math.Min(dataBytes, 16384)];
        int offset = 0;
        while (offset < samples.Length)
        {
            int count = Math.Min(samples.Length - offset, buf.Length / 2);
            for (int i = 0; i < count; i++)
            {
                float s = Math.Clamp(samples[offset + i], -1.0f, 1.0f);
                short pcm = (short)Math.Round(s * 32767.0f);
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), pcm);
            }
            fs.Write(buf, 0, count * 2);
            offset += count;
        }
    }

    private static string SanitizeTag(string tag)
    {
        var sb = new StringBuilder(tag.Length);
        foreach (char c in tag)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
            else sb.Append('_');
        }
        return sb.Length > 0 ? sb.ToString() : "probe";
    }

    private static unsafe int InvokeSliceWav(
        ReadOnlySpan<float> left,
        ReadOnlySpan<float> right,
        uint sr,
        float startSec,
        float endSec,
        NativeTimeSliceFrame[] outFrames,
        float[] topErb,
        float[] midErb,
        float[] midLin,
        float[] wav24,
        ref nuint wavLen)
    {
        fixed (float* pL = left)
        fixed (float* pR = right)
        fixed (NativeTimeSliceFrame* pFr = outFrames)
        fixed (float* pTop = topErb)
        fixed (float* pMid = midErb)
        fixed (float* pLin = midLin)
        fixed (float* pW = wav24)
        fixed (nuint* pWLen = &wavLen)
        {
            int rc = NativeDsp.chipforge_diag_slice_probe_wav(
                pL, pR, (nuint)Math.Min(left.Length, right.Length), sr,
                startSec, endSec, DefaultNumCols,
                pFr, (nuint)outFrames.Length,
                pTop, pMid, pLin, pW, (nuint)wav24.Length, pWLen);
            if (rc < 0)
                throw new InvalidOperationException($"chipforge_diag_slice_probe_wav failed with {rc}.");
            return rc;
        }
    }

    private static unsafe int InvokeSliceSng(
        ParsedSngSong sng,
        DiagnosticCaptureOptions opts,
        TickAttributionMap attr,
        string? sf2Path,
        ReadOnlySpan<NativeMidiPreviewNote> notes,
        ReadOnlySpan<NativeMidiPreviewCtrl> ctrls,
        float startSec,
        float endSec,
        sbyte targetVoice,
        sbyte targetChannel,
        NativeTimeSliceFrame[] outFrames,
        float[] topErb,
        float[] midErb,
        float[] midLin,
        float[] wav24,
        ref nuint wavLen)
    {
        int nSids = Math.Clamp(sng.NumSids, 1, 3);
        int nCh = nSids * 3;
        int totalRows = sng.TotalRows;
        int ms = opts.MultispeedOverride ?? sng.DetectedMultispeed;
        bool isNtsc = opts.IsNtscOverride ?? sng.IsNtsc;
        double frameHz = isNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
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

        byte[] wtL = sng.Tables.WtL.ToArray();
        byte[] wtR = sng.Tables.WtR.ToArray();
        byte[] ptL = sng.Tables.PtL.ToArray();
        byte[] ptR = sng.Tables.PtR.ToArray();
        byte[] ftL = sng.Tables.FtL.ToArray();
        byte[] ftR = sng.Tables.FtR.ToArray();
        byte[] stL = sng.Tables.StL.ToArray();
        byte[] stR = sng.Tables.StR.ToArray();
        nuint wtLen = (nuint)Math.Min(wtL.Length, wtR.Length);
        nuint ptLen = (nuint)Math.Min(ptL.Length, ptR.Length);
        nuint ftLen = (nuint)Math.Min(ftL.Length, ftR.Length);
        nuint stLen = (nuint)Math.Min(stL.Length, stR.Length);

        var cfg = NativeDiagCaptureConfig.CreateDefault(
            opts.SampleRate, opts.StereoMode, opts.NormalizeLufs, opts.TargetLufs,
            opts.PrerollMs, opts.LfsrSeed, loopRow: -1, loopWrapMs: 0);

        fixed (byte* pChip6581 = chip6581)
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
        fixed (NativeTickAttribution* pAttrs = attr.Cells)
        fixed (NativeMidiPreviewNote* pNotes = notes)
        fixed (NativeMidiPreviewCtrl* pCtrls = ctrls)
        fixed (NativeTimeSliceFrame* pFr = outFrames)
        fixed (float* pTop = topErb)
        fixed (float* pMid = midErb)
        fixed (float* pLin = midLin)
        fixed (float* pW = wav24)
        fixed (nuint* pWLen = &wavLen)
        {
            var song = new NativeTrackerPreviewSong
            {
                NumSids = (uint)nSids,
                Multispeed = ms,
                SampleRate = cfg.SampleRate,
                MutedVoiceMask = opts.MutedVoiceMask,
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

            int rc = NativeDsp.chipforge_diag_slice_probe_sng(
                &song, &cfg,
                attr.Cells.Length > 0 ? pAttrs : null, (nuint)attr.Cells.Length,
                sf2Path,
                notes.IsEmpty ? null : pNotes, (nuint)notes.Length,
                ctrls.IsEmpty ? null : pCtrls, (nuint)ctrls.Length,
                startSec, endSec, DefaultNumCols, targetVoice, targetChannel,
                pFr, (nuint)outFrames.Length,
                pTop, pMid, pLin, pW, (nuint)wav24.Length, pWLen);
            if (rc < 0)
                throw new InvalidOperationException($"chipforge_diag_slice_probe_sng failed with {rc}.");
            return rc;
        }
    }
}
