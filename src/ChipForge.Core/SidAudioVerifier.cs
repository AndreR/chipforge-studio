using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ChipForge.Core;

public sealed record SidAudioAuditReport
{
    public bool Passed { get; init; }
    public double DurationSec { get; init; }
    public double PeakAbs { get; init; }
    public int ClippedSamples { get; init; }
    public double DcOffset { get; init; }
    public int SilenceDropCount { get; init; }
    public double MedianRmsDb { get; init; }
    public double MaxSectionDeviationDb { get; init; }
    public double? SpectralDrift { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = [];
}

/// <summary>
/// Full-song audio quality audit comparing rendered SID audio (via internal reSID-fp
/// StatefulSidChip engine) for clipping, DC offset, silence drops, section-wise
/// loudness balance, and spectral drift (optionally against MIDI+SF2 reference audio).
/// </summary>
public static class SidAudioVerifier
{
    /// <summary>
    /// Audio agreement of a finished conversion with the SoundFont rendering of its source MIDI.
    /// Returns <c>null</c> when the source MIDI, a SoundFont or the native renderer is unavailable.
    /// Uses (and resets) the global preview audio engine, so it must not run while a preview is playing.
    /// </summary>
    public static SidAudioAuditReport? VerifyConversionResult(ConversionOptions opts, ConversionResult result)
    {
        if (string.IsNullOrWhiteSpace(opts.MidiPath) || !File.Exists(opts.MidiPath)
            || string.IsNullOrWhiteSpace(opts.SoundFontPath) || !File.Exists(opts.SoundFontPath)
            || !File.Exists(result.SngPath) || !NativeDsp.IsAvailable())
            return null;

        string[]? chipModels = opts.SidModels is { Length: > 0 }
            ? opts.SidModels.Select(m => m == SidChipModel.Mos6581 ? "6581" : "8580").ToArray()
            : null;
        return VerifySngFile(
            result.SngPath,
            opts.MidiPath,
            opts.SoundFontPath,
            opts.SidModel == SidChipModel.Mos6581 ? "6581" : "8580",
            multispeedOverride: opts.Multispeed,
            sidModels: chipModels,
            trackOverrides: opts.TrackOverrides,
            isNtscOverride: opts.VideoStandard == VideoStandard.Ntsc);
    }

    /// <summary>One-line, culture-invariant summary of an audio audit.</summary>
    public static string FormatSummary(SidAudioAuditReport r)
    {
        string drift = r.SpectralDrift is { } sd ? sd.ToString("F4", System.Globalization.CultureInfo.InvariantCulture) : "n/a";
        return FormattableString.Invariant(
            $"{(r.Passed ? "PASS" : "FAIL")} | spectral drift {drift} | section loudness deviation {r.MaxSectionDeviationDb:F1} dB | median RMS {r.MedianRmsDb:F1} dB | clipped samples {r.ClippedSamples} | silence drops {r.SilenceDropCount}");
    }

    public static SidAudioAuditReport VerifySngFile(
        string sngPath,
        string? midiPath = null,
        string? sf2Path = null,
        string sidModel = "8580",
        string? sidWavExportPath = null,
        string? refWavExportPath = null,
        int? multispeedOverride = null,
        IReadOnlyList<string>? sidModels = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        bool? isNtscOverride = null)
    {
        if (string.IsNullOrWhiteSpace(sngPath) || !File.Exists(sngPath))
            throw new FileNotFoundException($"SNG file not found: '{sngPath}'", sngPath);

        if (!NativeDsp.IsAvailable())
            throw new InvalidOperationException("Native chipforge_dsp library is not available for SID audio rendering.");

        var sng = SngReader.ReadFile(sngPath, multispeedOverride);
        int effectiveMultispeed = multispeedOverride ?? sng.DetectedMultispeed;
        bool isNtsc = isNtscOverride ?? sng.IsNtsc;
        double[] rowTimes = BuildRowTimesFromSng(sng, multispeedOverride, isNtscOverride);
        float[] sidMono = RenderSngToMonoPcm(sng, rowTimes, sidModel, sidModels, effectiveMultispeed, isNtsc, sidWavExportPath, out uint sampleRate, out bool sidTimedOut);

        float[] refMono = [];
        bool refTimedOut = false;
        if (!string.IsNullOrWhiteSpace(midiPath) && File.Exists(midiPath)
            && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            refMono = RenderMidiSf2ToMonoPcm(midiPath, sf2Path, trackOverrides, refWavExportPath, out refTimedOut);
        }

        var report = VerifyPcm(sidMono, sampleRate, sng, rowTimes, refMono);
        if (sidTimedOut || refTimedOut)
        {
            var issues = new List<string>(report.Issues);
            if (sidTimedOut)
                issues.Add("SID audio preview render timed out before completion; buffer may be truncated.");
            if (refTimedOut)
                issues.Add("MIDI+SF2 reference render timed out before completion; buffer may be truncated.");
            return new SidAudioAuditReport
            {
                Passed = false,
                DurationSec = report.DurationSec,
                PeakAbs = report.PeakAbs,
                ClippedSamples = report.ClippedSamples,
                DcOffset = report.DcOffset,
                SilenceDropCount = report.SilenceDropCount,
                MedianRmsDb = report.MedianRmsDb,
                MaxSectionDeviationDb = report.MaxSectionDeviationDb,
                SpectralDrift = report.SpectralDrift,
                Issues = issues,
            };
        }
        return report;
    }

    public static SidAudioAuditReport VerifyPcm(
        ReadOnlySpan<float> sidMono,
        uint sampleRate,
        ParsedSngSong? sng = null,
        ReadOnlySpan<double> rowTimes = default,
        ReadOnlySpan<float> refMono = default)
    {
        if (sidMono.IsEmpty || sampleRate == 0)
        {
            return new SidAudioAuditReport
            {
                Passed = false,
                Issues = ["Rendered SID audio buffer is empty."],
            };
        }

        double durationSec = sidMono.Length / (double)sampleRate;
        double peakAbs = 0.0;
        int clipped = 0;
        double sum = 0.0;
        for (int i = 0; i < sidMono.Length; i++)
        {
            float s = sidMono[i];
            sum += s;
            double a = Math.Abs(s);
            if (a > peakAbs) peakAbs = a;
            if (a >= 0.999) clipped++;
        }
        double dcOffset = Math.Abs(sum / sidMono.Length);

        var issues = new List<string>();
        if (clipped > Math.Max(8, sidMono.Length / 10000))
            issues.Add($"Clipping detected: {clipped} sample(s) >= 0.999 (peak={peakAbs:F4}).");
        if (dcOffset > 0.05)
            issues.Add($"Elevated DC offset: {dcOffset:F4}.");

        // Section-wise 2.0s RMS balance & silence drop detection
        int winSamples = Math.Max(1, (int)(sampleRate * 2));
        var activeSectionDbs = new List<double>();
        var sectionSpectra = new List<double[]>();
        int silenceDrops = 0;

        for (int start = 0; start < sidMono.Length; start += winSamples)
        {
            int count = Math.Min(winSamples, sidMono.Length - start);
            if (count < (int)(sampleRate / 4))
                continue;

            var slice = sidMono.Slice(start, count);
            double rms = MixOptimization.SongMixPostOptimizer.ComputeRms(slice);
            double rmsDb = 20.0 * Math.Log10(Math.Max(1e-6, rms));

            bool windowHasActiveNotes = sng is null || HasActiveMelodicNotesInTimeWindow(
                sng, rowTimes, start / (double)sampleRate, (start + count) / (double)sampleRate);

            if (windowHasActiveNotes)
            {
                if (rmsDb < -55.0)
                    silenceDrops++;
                else
                    activeSectionDbs.Add(rmsDb);
            }

            if (rmsDb > -45.0 && count >= 1024)
            {
                sectionSpectra.Add(MixOptimization.SongMixPostOptimizer.ComputeLogBandSpectrum(
                    slice[..Math.Min(1024, count)], Math.Max(1e-5, rms), sampleRate));
            }
        }

        if (silenceDrops > 0)
            issues.Add($"Unexpected silence drop(s) in {silenceDrops} active 2s window(s) (RMS < -55 dB).");

        double medianDb = -60.0;
        double maxDevDb = 0.0;
        if (activeSectionDbs.Count > 0)
        {
            var sorted = activeSectionDbs.OrderBy(x => x).ToList();
            medianDb = sorted[sorted.Count / 2];
            foreach (double db in activeSectionDbs)
            {
                double dev = Math.Abs(db - medianDb);
                if (dev > maxDevDb) maxDevDb = dev;
            }
            if (maxDevDb > 10.0)
                issues.Add($"Section loudness imbalance: max deviation {maxDevDb:F1} dB from median ({medianDb:F1} dB).");
        }

        double? spectralDrift = null;
        if (!refMono.IsEmpty && refMono.Length >= 1024 && sidMono.Length >= 1024)
        {
            int cmpLen = Math.Min(sidMono.Length, refMono.Length);
            int step = Math.Max(winSamples, cmpLen / 6);
            double errSum = 0.0;
            int cnt = 0;
            for (int pos = 0; pos + 1024 <= cmpLen; pos += step)
            {
                var sidWin = sidMono.Slice(pos, 1024);
                var refWin = refMono.Slice(pos, 1024);
                double sidRms = MixOptimization.SongMixPostOptimizer.ComputeRms(sidWin);
                double refRms = MixOptimization.SongMixPostOptimizer.ComputeRms(refWin);
                if (refRms < 1e-4)
                    continue;
                double[] sb = MixOptimization.SongMixPostOptimizer.ComputeLogBandSpectrum(sidWin, Math.Max(1e-5, sidRms), sampleRate);
                double[] rb = MixOptimization.SongMixPostOptimizer.ComputeLogBandSpectrum(refWin, Math.Max(1e-5, refRms), sampleRate);
                double mae = 0.0;
                for (int b = 0; b < sb.Length; b++)
                    mae += Math.Abs(sb[b] - rb[b]);
                errSum += mae / sb.Length;
                cnt++;
            }
            if (cnt > 0)
                spectralDrift = errSum / cnt;
        }
        else if (sectionSpectra.Count >= 2)
        {
            // Self-consistency spectral drift across sections
            int bands = sectionSpectra[0].Length;
            var meanSpec = new double[bands];
            foreach (var sp in sectionSpectra)
                for (int b = 0; b < bands; b++)
                    meanSpec[b] += sp[b] / sectionSpectra.Count;

            double maxSpecDev = 0.0;
            foreach (var sp in sectionSpectra)
            {
                double mae = 0.0;
                for (int b = 0; b < bands; b++)
                    mae += Math.Abs(sp[b] - meanSpec[b]);
                mae /= bands;
                if (mae > maxSpecDev) maxSpecDev = mae;
            }
            spectralDrift = maxSpecDev;
        }

        if (spectralDrift is > 0.45)
            issues.Add($"High spectral drift ({spectralDrift.Value:F3}).");

        return new SidAudioAuditReport
        {
            Passed = issues.Count == 0,
            DurationSec = durationSec,
            PeakAbs = peakAbs,
            ClippedSamples = clipped,
            DcOffset = dcOffset,
            SilenceDropCount = silenceDrops,
            MedianRmsDb = medianDb,
            MaxSectionDeviationDb = maxDevDb,
            SpectralDrift = spectralDrift,
            Issues = issues,
        };
    }

    internal static double[] BuildRowTimesFromSng(ParsedSngSong sng, int? multispeedOverride = null, bool? isNtscOverride = null)
    {
        int multispeed = multispeedOverride ?? sng.DetectedMultispeed;
        double msScale = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        double frameHz = (isNtscOverride ?? sng.IsNtsc) ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double tickHz = frameHz * msScale;
        return SngReader.ComputeRowTimestamps(
            sng.ExpandedRows,
            sng.Tables,
            Math.Max(1, sng.TotalRows),
            tickHz,
            Math.Clamp(sng.InitialTempoTicks, 2, 127));
    }

    private static bool HasActiveMelodicNotesInTimeWindow(
        ParsedSngSong sng,
        ReadOnlySpan<double> rowTimes,
        double t0,
        double t1)
    {
        if (rowTimes.Length < sng.TotalRows + 1)
            return true;
        for (int r = 0; r < sng.TotalRows; r++)
        {
            if (rowTimes[r + 1] < t0 || rowTimes[r] > t1)
                continue;
            for (int c = 0; c < sng.ExpandedRows.Length; c++)
            {
                byte n = sng.ExpandedRows[c][r].Note;
                if (n is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    return true;
            }
        }
        return false;
    }

    private static unsafe float[] RenderSngToMonoPcm(
        ParsedSngSong sng,
        double[] rowTimes,
        string sidModel,
        IReadOnlyList<string>? sidModels,
        int multispeed,
        bool isNtsc,
        string? wavExportPath,
        out uint sampleRate,
        out bool timedOut)
    {
        timedOut = false;
        sampleRate = 44100;
        int numSids = Math.Clamp(sng.NumSids, 1, 3);
        int numCh = numSids * 3;
        var flatRows = new NativeTrackerPreviewRow[numCh * sng.TotalRows];
        for (int c = 0; c < numCh && c < sng.ExpandedRows.Length; c++)
        {
            for (int r = 0; r < sng.TotalRows; r++)
            {
                var cell = sng.ExpandedRows[c][r];
                flatRows[c * sng.TotalRows + r] = new NativeTrackerPreviewRow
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
                WtPtr = (ushort)Math.Clamp(ins.WtPtr, 0, ushort.MaxValue),
                PtPtr = (ushort)Math.Clamp(ins.PtPtr, 0, ushort.MaxValue),
                FtPtr = (ushort)Math.Clamp(ins.FtPtr, 0, ushort.MaxValue),
                StPtr = (ushort)Math.Clamp(ins.StPtr, 0, ushort.MaxValue),
            };
        }

        byte[] chipIs6581 = new byte[numSids];
        bool defaultIs6581 = sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);
        for (int c = 0; c < numSids; c++)
        {
            bool is6581 = sidModels is not null && c < sidModels.Count
                ? sidModels[c].Contains("6581", StringComparison.OrdinalIgnoreCase)
                : defaultIs6581;
            chipIs6581[c] = is6581 ? (byte)1 : (byte)0;
        }

        NativeDsp.chipforge_audio_stop();
        NativeDsp.chipforge_audio_set_vice_stereo(0);
        ulong totalFrames = NativeDsp.LoadSidPreviewChipsProgressive(
            (uint)numSids,
            Math.Max(0, multispeed),
            sampleRate,
            0,
            chipIs6581,
            sng.TotalRows,
            rowTimes,
            flatRows,
            insts,
            CollectionsMarshal.AsSpan(sng.Tables.WtL),
            CollectionsMarshal.AsSpan(sng.Tables.WtR),
            CollectionsMarshal.AsSpan(sng.Tables.PtL),
            CollectionsMarshal.AsSpan(sng.Tables.PtR),
            CollectionsMarshal.AsSpan(sng.Tables.FtL),
            CollectionsMarshal.AsSpan(sng.Tables.FtR),
            CollectionsMarshal.AsSpan(sng.Tables.StL),
            CollectionsMarshal.AsSpan(sng.Tables.StR),
            isNtsc: isNtsc);

        if (totalFrames == 0)
            return [];

        timedOut = !WaitForAudioRenderDone();
        string tmpWav = Path.Combine(Path.GetTempPath(), $"chipforge_verify_{Guid.NewGuid():N}.wav");
        try
        {
            if (NativeDsp.chipforge_audio_export_wav(tmpWav) == 0 || !File.Exists(tmpWav))
                return [];
            if (!string.IsNullOrWhiteSpace(wavExportPath))
                CopyWavWithDirectory(tmpWav, wavExportPath);
            return ReadWavMono(tmpWav);
        }
        finally
        {
            NativeDsp.chipforge_audio_stop();
            try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
        }
    }

    private static float[] RenderMidiSf2ToMonoPcm(
        string midiPath,
        string sf2Path,
        IReadOnlyList<TrackOverride>? trackOverrides,
        string? wavExportPath,
        out bool timedOut)
    {
        timedOut = false;
        NativeDsp.chipforge_audio_stop();
        ulong totalFrames = PreviewAudioService.LoadMidiPreview(midiPath, sf2Path, trackOverrides);
        if (totalFrames == 0)
            return [];

        timedOut = !WaitForAudioRenderDone();
        string tmpWav = Path.Combine(Path.GetTempPath(), $"chipforge_verify_ref_{Guid.NewGuid():N}.wav");
        try
        {
            if (NativeDsp.chipforge_audio_export_wav(tmpWav) == 0 || !File.Exists(tmpWav))
                return [];
            if (!string.IsNullOrWhiteSpace(wavExportPath))
                CopyWavWithDirectory(tmpWav, wavExportPath);
            return ReadWavMono(tmpWav);
        }
        finally
        {
            NativeDsp.chipforge_audio_stop();
            try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
        }
    }

    private static void CopyWavWithDirectory(string srcPath, string dstPath)
    {
        string fullDst = Path.GetFullPath(dstPath);
        string? dir = Path.GetDirectoryName(fullDst);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.Copy(srcPath, fullDst, overwrite: true);
    }

    private static bool WaitForAudioRenderDone()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 30000)
        {
            NativeDsp.chipforge_audio_status(out _, out nuint tot, out _, out _);
            nuint buffered = NativeDsp.chipforge_audio_buffered_frames();
            if (tot > 0 && buffered >= tot)
                return true;
            Thread.Sleep(25);
        }
        return false;
    }

    private static float[] ReadWavMono(string wavPath)
    {
        byte[] bytes = File.ReadAllBytes(wavPath);
        if (bytes.Length < 44)
            return [];

        ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22, 2));
        ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(34, 2));
        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4, 4));
            pos += 8;
            if (chunkId == 0x64617461) // "data"
            {
                int avail = Math.Min(chunkSize, bytes.Length - pos);
                int ch = Math.Max(1, (int)channels);
                if (bitsPerSample == 16)
                {
                    int frames = avail / (2 * ch);
                    var mono = new float[frames];
                    for (int f = 0; f < frames; f++)
                    {
                        double sum = 0.0;
                        for (int c = 0; c < ch; c++)
                        {
                            short s = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(pos + (f * ch + c) * 2, 2));
                            sum += s / 32768.0;
                        }
                        mono[f] = (float)(sum / ch);
                    }
                    return mono;
                }
                if (bitsPerSample == 32)
                {
                    int frames = avail / (4 * ch);
                    var mono = new float[frames];
                    for (int f = 0; f < frames; f++)
                    {
                        double sum = 0.0;
                        for (int c = 0; c < ch; c++)
                        {
                            float s = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(pos + (f * ch + c) * 4, 4));
                            sum += s;
                        }
                        mono[f] = (float)(sum / ch);
                    }
                    return mono;
                }
                break;
            }
            pos += Math.Max(0, chunkSize);
        }
        return [];
    }
}
