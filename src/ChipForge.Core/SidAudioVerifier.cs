using ChipForge.Core.Diagnostics;

namespace ChipForge.Core;

public sealed record SidAudioAuditReport
{
    public bool Passed { get; init; }
    public bool VitalityPassed { get; init; } = true;
    public double DurationSec { get; init; }
    public double PeakAbs { get; init; }
    public int ClippedSamples { get; init; }
    public double DcOffset { get; init; }
    public int SilenceDropCount { get; init; }
    public double MedianRmsDb { get; init; }
    public double MaxSectionDeviationDb { get; init; }
    public double? SpectralDrift { get; init; }
    public IReadOnlyList<string> Issues { get; init; } = [];
    public AudioJudgeReport? JudgeReport { get; init; }
}

/// <summary>
/// Full-song stateless audio quality audit powered by <see cref="AudioJudgeAnalyzer"/>
/// (multi-tap reSID-fp + dry parallel <c>rustysynth</c>, zero global preview player state, zero temp WAVs).
/// </summary>
public static class SidAudioVerifier
{
    /// <summary>
    /// Stateless A/B audio agreement of a finished conversion against the dry SoundFont rendering
    /// of its source MIDI. Returns <c>null</c> when the source MIDI, SoundFont, or native library is unavailable.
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
            isNtscOverride: opts.VideoStandard == VideoStandard.Ntsc,
            stereoMode: (byte)Math.Clamp(opts.ViceStereoPreviewMode, 0, 2));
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
        bool? isNtscOverride = null,
        byte stereoMode = 0)
    {
        if (string.IsNullOrWhiteSpace(sngPath) || !File.Exists(sngPath))
            throw new FileNotFoundException($"SNG file not found: '{sngPath}'", sngPath);

        if (!NativeDsp.IsAvailable())
            throw new InvalidOperationException("Native chipforge_dsp library is not available for SID audio rendering.");

        var sng = SngReader.ReadFile(sngPath, multispeedOverride);
        int numSids = Math.Clamp(sng.NumSids, 1, 3);
        bool defaultIs6581 = sidModel.Contains("6581", StringComparison.OrdinalIgnoreCase);
        var models = new SidChipModel[numSids];
        for (int c = 0; c < numSids; c++)
        {
            bool is6581 = sidModels is not null && c < sidModels.Count
                ? sidModels[c].Contains("6581", StringComparison.OrdinalIgnoreCase)
                : defaultIs6581;
            models[c] = is6581 ? SidChipModel.Mos6581 : SidChipModel.Mos8580;
        }

        var diagOpts = new DiagnosticCaptureOptions
        {
            SampleRate = 48_000,
            StereoMode = stereoMode,
            ChipModels = models,
            MultispeedOverride = multispeedOverride,
            IsNtscOverride = isNtscOverride,
            LoopWrapMs = 0,
        };

        if (!string.IsNullOrWhiteSpace(sidWavExportPath) || !string.IsNullOrWhiteSpace(refWavExportPath))
            AudioJudgeAnalyzer.RenderAbWavs(sng, diagOpts, sidWavExportPath, refWavExportPath, midiPath, sf2Path, trackOverrides);

        bool hasAbRef = !string.IsNullOrWhiteSpace(midiPath) && File.Exists(midiPath)
            && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path);

        AudioJudgeReport judgeReport = hasAbRef
            ? AudioJudgeAnalyzer.AnalyzeAb(sngPath, midiPath!, sf2Path!, diagOpts, trackOverrides)
            : AudioJudgeAnalyzer.AnalyzeSng(sng, diagOpts, Path.GetFileName(sngPath));

        bool vitalityPassed = judgeReport.AbMetrics is null
            || (judgeReport.AbMetrics.BrightnessOk && judgeReport.AbMetrics.DutyOk && judgeReport.AbMetrics.CrestOk);

        var issues = new List<string>();
        foreach (var c in judgeReport.Clusters.Where(c => c.Severity is DiagSeverity.High or DiagSeverity.Med))
            issues.Add($"[{c.Severity}] {c.FactorCode} ({c.CulpritLabel}, n={c.OccurrenceCount}, {c.TotalSpanSec:F2}s): {c.TextGradHint}");
        if (!vitalityPassed && judgeReport.AbMetrics is { } ab)
        {
            if (!ab.BrightnessOk) issues.Add($"[VITALITY] BrightnessRetention below threshold ({ab.BrightnessRetention:F2} < 0.78).");
            if (!ab.DutyOk) issues.Add($"[VITALITY] VoicedDutyCycle below threshold ({ab.VoicedDutyCycle:F2} < 0.90).");
            if (ab.CrestLost) issues.Add($"[VITALITY] TransientCrestRatio below threshold ({ab.TransientCrestRatio:F2} < 0.85).");
            if (ab.CrestChopped) issues.Add($"[VITALITY] TransientCrestRatio over-spiky/chopped ({ab.TransientCrestRatio:F3} > {1.0 / 0.85:F3}).");
        }

        double? spectralDrift = judgeReport.AbMetrics is { } m
            ? Math.Clamp(1.0 - m.WindowedChromaCosineMean, 0.0, 1.0)
            : null;
        double peakLinear = judgeReport.TruePeakDbtp > -119.0f
            ? Math.Pow(10.0, judgeReport.TruePeakDbtp / 20.0)
            : 0.0;

        return new SidAudioAuditReport
        {
            Passed = !judgeReport.HasHighSeverity && vitalityPassed,
            VitalityPassed = vitalityPassed,
            DurationSec = judgeReport.DurationSec,
            PeakAbs = peakLinear,
            ClippedSamples = (int)Math.Min(int.MaxValue, judgeReport.ClippedSamples),
            DcOffset = Math.Abs(judgeReport.DcOffset),
            SilenceDropCount = judgeReport.Clusters.Count(c => c.FactorCode is DiagFactorCode.Filter6581Collapse or DiagFactorCode.AdsrMissedAttack),
            MedianRmsDb = judgeReport.LufsRaw,
            MaxSectionDeviationDb = 0.0,
            SpectralDrift = spectralDrift,
            Issues = issues,
            JudgeReport = judgeReport,
        };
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

        // Section-wise 2.0s RMS balance, silence drop detection & spectral consistency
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
}
