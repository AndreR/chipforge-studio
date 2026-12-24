using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Core.Diagnostics;

public sealed class DefectExemplar
{
    public required double StartSec { get; init; }
    public required double EndSec { get; init; }
    public required double PeakSec { get; init; }
    public required float Value { get; init; }
    public required float FreqLoHz { get; init; }
    public required float FreqHiHz { get; init; }
    public int StartRow { get; init; } = -1;
    public int EndRow { get; init; } = -1;
    public string? LocationLabel { get; init; }
    public string? RegisterLabel { get; init; }
}

public sealed class DefectCluster
{
    public required string StableKey { get; init; }
    public required DiagFactorCode FactorCode { get; init; }
    public required DiagSeverity Severity { get; init; }
    public required DiagFaultDomain FaultDomain { get; init; }
    public required int TargetVoice { get; init; }
    public required int AntagonistVoice { get; init; }
    public required int ChipIdx { get; init; }
    public required ushort TargetPresetId { get; init; }
    public required ushort AntagonistPresetId { get; init; }
    public required string CulpritLabel { get; init; }
    public string? TargetLabel { get; init; }
    public required int OccurrenceCount { get; init; }
    public required double TotalSpanSec { get; init; }
    public required double AffectedActivePct { get; init; }
    public required float PeakValue { get; init; }
    public required float MedianValue { get; init; }
    public required float ThresholdValue { get; init; }
    public required float FreqLoHz { get; init; }
    public required float FreqHiHz { get; init; }
    public required IReadOnlyList<DefectExemplar> TopExemplars { get; init; }
    public required string TextGradHint { get; init; }
}

public sealed class AbVitalityMetrics
{
    public float BrightnessRetention { get; init; } = 1.0f;
    public float SidHighErbShare { get; init; }
    public float RefHighErbShare { get; init; }
    public float VoicedDutyCycle { get; init; } = 1.0f;
    public float SidActiveVoiceSec { get; init; }
    public float RefActiveVoiceSec { get; init; }
    public float TransientCrestRatio { get; init; } = 1.0f;
    public float SidTransientCrest { get; init; }
    public float RefTransientCrest { get; init; }
    public float WindowedChromaCosineMean { get; init; } = 1.0f;
    public float SalienceNoteRecall { get; init; } = 1.0f;
    public float MacroDynamicsCorr { get; init; } = 1.0f;
    public uint CeilingConstrainedFrames { get; init; }
    public uint TotalEvaluatedFrames { get; init; }
    public uint VitalityFlags { get; init; }

    public bool BrightnessOk => (VitalityFlags & DiagVitalityFlags.BrightnessCollapsed) == 0;
    public bool DutyOk => (VitalityFlags & DiagVitalityFlags.DutyThinned) == 0;
    public bool CrestLost => (VitalityFlags & DiagVitalityFlags.TransientCrestLost) != 0;
    public bool CrestChopped => (VitalityFlags & DiagVitalityFlags.TransientCrestChopped) != 0;
    public bool CrestOk => !CrestLost && !CrestChopped;
}

public sealed class AudioJudgeReport
{
    public required string Mode { get; init; }
    public required string SourceName { get; init; }
    public required uint SampleRate { get; init; }
    public required double DurationSec { get; init; }
    public required double ActiveStartSec { get; init; }
    public required double ActiveEndSec { get; init; }
    public required float LufsRaw { get; init; }
    public required float TruePeakDbtp { get; init; }
    public required float DcOffset { get; init; }
    public required float SubRumbleDb { get; init; }
    public required uint ClippedSamples { get; init; }
    public int NumSids { get; init; }
    public string HardwareLabel { get; init; } = "";
    public long LoopSeamFrame { get; init; } = -1;
    public float LoopSeamMaxStep { get; init; }
    public AbVitalityMetrics? AbMetrics { get; init; }
    public int ApprovedStyleCount { get; init; }
    public required IReadOnlyList<DefectCluster> Clusters { get; init; }

    public bool HasHighSeverity => Clusters.Any(c => c.Severity == DiagSeverity.High);

    public int ExitCode => HasHighSeverity ? 2 : 0;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOpts);
}

/// <summary>
/// Safe managed analyzer for standalone WAV files and multi-tap GoatTracker 2 <c>.sng</c> songs.
/// Hydrates raw blittable <see cref="NativeDefectSpan"/> records into deduplicated <see cref="DefectCluster"/>s
/// with bar/beat/pattern/row coordinates, <c>$D4xx</c> register snapshots, and deterministic <c>∇_text</c> hints.
/// </summary>
public static class AudioJudgeAnalyzer
{
    public static AudioJudgeReport AnalyzeWavFile(string wavPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);
        if (!File.Exists(wavPath))
            throw new FileNotFoundException($"WAV file not found: {wavPath}", wavPath);
        var (left, right, sr) = ReadWavStereoFloat(wavPath);
        return AnalyzeWavSamples(left, right, sr, Path.GetFileName(wavPath));
    }

    public static AudioJudgeReport AnalyzeWavSamples(
        ReadOnlySpan<float> left,
        ReadOnlySpan<float> right,
        uint sampleRate,
        string sourceName = "input.wav")
    {
        var (hygiene, spans) = InvokeAnalyzeWav(left, right, sampleRate);
        double sr = Math.Max(1u, hygiene.SampleRate);
        double durSec = hygiene.TotalFrames / sr;
        double activeStart = hygiene.FirstActiveFrame / sr;
        double activeEnd = hygiene.LastActiveFrame / sr;
        double activeDur = Math.Max(0.01, activeEnd > activeStart ? activeEnd - activeStart : durSec);

        var clusters = BuildClusters(spans, hygiene.SampleRate, activeDur, attr: null);
        return new AudioJudgeReport
        {
            Mode = "WAV",
            SourceName = sourceName,
            SampleRate = hygiene.SampleRate,
            DurationSec = durSec,
            ActiveStartSec = activeStart,
            ActiveEndSec = activeEnd,
            LufsRaw = hygiene.IntegratedLufs,
            TruePeakDbtp = hygiene.TruePeakDbtp,
            DcOffset = hygiene.DcOffset,
            SubRumbleDb = hygiene.SubRumbleDb,
            ClippedSamples = hygiene.ClippedSamples,
            Clusters = clusters,
        };
    }

    public static AudioJudgeReport AnalyzeSngFile(
        string sngPath,
        DiagnosticCaptureOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sngPath);
        if (!File.Exists(sngPath))
            throw new FileNotFoundException($"SNG file not found: {sngPath}", sngPath);
        var opts = options ?? new DiagnosticCaptureOptions();
        var sng = SngReader.ReadFile(sngPath, multispeedOverride: opts.MultispeedOverride);
        return AnalyzeSng(sng, opts, Path.GetFileName(sngPath));
    }

    public static AudioJudgeReport AnalyzeSng(
        ParsedSngSong sng,
        DiagnosticCaptureOptions? options = null,
        string? sourceName = null,
        TickAttributionMap? attribution = null)
    {
        ArgumentNullException.ThrowIfNull(sng);
        var opts = options ?? new DiagnosticCaptureOptions();
        var attr = attribution ?? TickAttributionMap.FromParsedSng(sng);
        var (rep, spans) = InvokeAnalyzeSng(sng, opts, attr);

        double sr = Math.Max(1u, rep.SampleRate);
        double durSec = rep.TotalFrames / sr;
        double activeStart = rep.FirstActiveFrame / sr;
        double activeEnd = rep.LastActiveFrame / sr;
        double activeDur = Math.Max(0.01, activeEnd > activeStart ? activeEnd - activeStart : durSec);

        var clusters = BuildClusters(spans, rep.SampleRate, activeDur, attr);
        int ms = opts.MultispeedOverride ?? sng.DetectedMultispeed;
        bool isNtsc = opts.IsNtscOverride ?? sng.IsNtsc;
        string hw = FormatHardwareLabel(sng.NumSids, opts.ChipModels, isNtsc, ms);

        return new AudioJudgeReport
        {
            Mode = "SNG",
            SourceName = sourceName ?? sng.Title,
            SampleRate = rep.SampleRate,
            DurationSec = durSec,
            ActiveStartSec = activeStart,
            ActiveEndSec = activeEnd,
            LufsRaw = rep.SidLufsRaw,
            TruePeakDbtp = rep.SidTruePeakDbtp,
            DcOffset = rep.SidDcOffset,
            SubRumbleDb = rep.SidSubRumbleDb,
            ClippedSamples = rep.SidClippedSamples,
            NumSids = (int)rep.NumSids,
            HardwareLabel = hw,
            LoopSeamFrame = rep.LoopSeamFrame,
            LoopSeamMaxStep = rep.LoopSeamMaxStep,
            Clusters = clusters,
        };
    }

    public static AudioJudgeReport AnalyzeAb(
        string sngPath,
        string midiPath,
        string sf2Path,
        DiagnosticCaptureOptions? options = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        TickAttributionMap? attribution = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sngPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(midiPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sf2Path);
        var opts = options ?? new DiagnosticCaptureOptions();
        var sng = SngReader.ReadFile(sngPath, multispeedOverride: opts.MultispeedOverride);
        var convOpts = new ConversionOptions
        {
            MidiPath = midiPath,
            SngPath = sngPath,
            SoundFontPath = sf2Path,
            NumSids = sng.NumSids,
            Multispeed = opts.MultispeedOverride ?? sng.DetectedMultispeed,
            TrackOverrides = trackOverrides,
        };
        var convRes = new ConversionResult { SngPath = sngPath };
        var attr = attribution ?? TickAttributionMap.FromConversion(convOpts, convRes, sng);
        return AnalyzeAb(sng, midiPath, sf2Path, opts, trackOverrides, attr, Path.GetFileName(midiPath));
    }

    public static AudioJudgeReport AnalyzeAb(
        ParsedSngSong sng,
        string midiPath,
        string sf2Path,
        DiagnosticCaptureOptions? options = null,
        IReadOnlyList<TrackOverride>? trackOverrides = null,
        TickAttributionMap? attribution = null,
        string? sourceName = null)
    {
        ArgumentNullException.ThrowIfNull(sng);
        ArgumentException.ThrowIfNullOrWhiteSpace(midiPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sf2Path);
        var opts = options ?? new DiagnosticCaptureOptions();
        var attr = attribution ?? TickAttributionMap.FromParsedSng(sng);
        var (notes, ctrls) = AudioJudgeCaptureService.ExtractDryMidiEvents(midiPath, trackOverrides);
        var (rep, ab, spans) = InvokeAnalyzeAb(sng, opts, attr, sf2Path, notes, ctrls);

        double sr = Math.Max(1u, rep.SampleRate);
        double durSec = rep.TotalFrames / sr;
        double activeStart = rep.FirstActiveFrame / sr;
        double activeEnd = rep.LastActiveFrame / sr;
        double activeDur = Math.Max(0.01, activeEnd > activeStart ? activeEnd - activeStart : durSec);

        var clusters = BuildClusters(spans, rep.SampleRate, activeDur, attr);
        int ms = opts.MultispeedOverride ?? sng.DetectedMultispeed;
        bool isNtsc = opts.IsNtscOverride ?? sng.IsNtsc;
        string hw = FormatHardwareLabel(sng.NumSids, opts.ChipModels, isNtsc, ms);

        return new AudioJudgeReport
        {
            Mode = "AB_MID_SF2_SID",
            SourceName = sourceName ?? sng.Title,
            SampleRate = rep.SampleRate,
            DurationSec = durSec,
            ActiveStartSec = activeStart,
            ActiveEndSec = activeEnd,
            LufsRaw = rep.SidLufsRaw,
            TruePeakDbtp = rep.SidTruePeakDbtp,
            DcOffset = rep.SidDcOffset,
            SubRumbleDb = rep.SidSubRumbleDb,
            ClippedSamples = rep.SidClippedSamples,
            NumSids = (int)rep.NumSids,
            HardwareLabel = hw,
            LoopSeamFrame = rep.LoopSeamFrame,
            LoopSeamMaxStep = rep.LoopSeamMaxStep,
            AbMetrics = new AbVitalityMetrics
            {
                BrightnessRetention = ab.BrightnessRetention,
                SidHighErbShare = ab.SidHighErbShare,
                RefHighErbShare = ab.RefHighErbShare,
                VoicedDutyCycle = ab.VoicedDutyCycle,
                SidActiveVoiceSec = ab.SidActiveVoiceSec,
                RefActiveVoiceSec = ab.RefActiveVoiceSec,
                TransientCrestRatio = ab.TransientCrestRatio,
                SidTransientCrest = ab.SidTransientCrest,
                RefTransientCrest = ab.RefTransientCrest,
                WindowedChromaCosineMean = ab.WindowedChromaCosineMean,
                SalienceNoteRecall = ab.SalienceNoteRecall,
                MacroDynamicsCorr = ab.MacroDynamicsCorr,
                CeilingConstrainedFrames = ab.CeilingConstrainedFrames,
                TotalEvaluatedFrames = ab.TotalEvaluatedFrames,
                VitalityFlags = ab.VitalityFlags,
            },
            Clusters = clusters,
        };
    }

    /// <summary>
    /// Statelessly exports dry 48 kHz WAV file(s) without mutating global <see cref="PreviewAudioService"/> state.
    /// </summary>
    public static void RenderAbWavs(
        ParsedSngSong sng,
        DiagnosticCaptureOptions opts,
        string? sidWavPath,
        string? refWavPath,
        string? midiPath,
        string? sf2Path,
        IReadOnlyList<TrackOverride>? trackOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(sng);
        NativeMidiPreviewNote[] notes = [];
        NativeMidiPreviewCtrl[] ctrls = [];
        if (!string.IsNullOrWhiteSpace(midiPath) && File.Exists(midiPath)
            && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            (notes, ctrls) = AudioJudgeCaptureService.ExtractDryMidiEvents(midiPath, trackOverrides);
        }
        InvokeRenderAbWavs(sng, opts, sidWavPath, refWavPath, sf2Path, notes, ctrls);
    }

    private static string FormatHardwareLabel(int numSids, SidChipModel[]? models, bool isNtsc, int ms)
    {
        string modelStr = models is { Length: > 0 }
            ? (models[0] == SidChipModel.Mos6581 ? "MOS6581" : "MOS8580")
            : "MOS8580";
        string std = isNtsc ? "NTSC" : "PAL";
        return $"{numSids}x{modelStr} {std} {Math.Max(1, ms)}x";
    }

    private sealed class ManagedSpan
    {
        public required DiagFactorCode Code;
        public required DiagSeverity Severity;
        public required DiagFaultDomain Domain;
        public required int TargetVoice;
        public required int AntagonistVoice;
        public required int ChipIdx;
        public required ushort TargetPresetId;
        public required ushort AntagonistPresetId;
        public required double StartSec;
        public required double EndSec;
        public required double PeakSec;
        public required int StartRow;
        public required int EndRow;
        public required int PeakRow;
        public required float PeakValue;
        public required float MeanValue;
        public required float ThresholdValue;
        public required float FreqLoHz;
        public required float FreqHiHz;
        public required byte[] TargetRegs;
        public required byte[] FilterRegs;
    }

    private static List<DefectCluster> BuildClusters(
        IReadOnlyList<NativeDefectSpan> rawSpans,
        uint sampleRate,
        double activeDurSec,
        TickAttributionMap? attr)
    {
        if (rawSpans.Count == 0)
            return [];

        double sr = Math.Max(1u, sampleRate);
        var managed = new List<ManagedSpan>(rawSpans.Count);
        for (int i = 0; i < rawSpans.Count; i++)
        {
            var s = rawSpans[i];
            var (tRegs, fRegs) = CopyRegs(s);
            int tv = s.TargetVoice;
            int av = s.AntagonistVoice;
            ushort tPreset = 0;
            ushort aPreset = 0;
            if (attr is not null && s.PeakRow >= 0)
            {
                if (tv >= 0) tPreset = attr.GetCell(tv, s.PeakRow).PresetId;
                if (av >= 0) aPreset = attr.GetCell(av, s.PeakRow).PresetId;
            }
            managed.Add(new ManagedSpan
            {
                Code = (DiagFactorCode)s.FactorCode,
                Severity = (DiagSeverity)Math.Clamp((int)s.Severity, 1, 3),
                Domain = (DiagFaultDomain)s.FaultDomain,
                TargetVoice = tv,
                AntagonistVoice = av,
                ChipIdx = s.ChipIdx,
                TargetPresetId = tPreset,
                AntagonistPresetId = aPreset,
                StartSec = s.StartFrame / sr,
                EndSec = s.EndFrame / sr,
                PeakSec = s.PeakFrame / sr,
                StartRow = s.StartRow,
                EndRow = s.EndRow,
                PeakRow = s.PeakRow,
                PeakValue = s.PeakValue,
                MeanValue = s.MeanValue,
                ThresholdValue = s.ThresholdValue,
                FreqLoHz = s.FreqLoHz,
                FreqHiHz = s.FreqHiHz,
                TargetRegs = tRegs,
                FilterRegs = fRegs,
            });
        }

        var groups = managed.GroupBy(m => (
            m.Code,
            m.Domain,
            m.TargetVoice,
            m.TargetPresetId,
            m.AntagonistVoice,
            m.AntagonistPresetId));

        var clusters = new List<DefectCluster>();
        foreach (var g in groups)
        {
            var items = g.OrderByDescending(x => Math.Abs(x.PeakValue)).ToList();
            var first = items[0];
            var maxSev = items.Max(x => x.Severity);
            double totalSpanSec = items.Sum(x => Math.Max(0.0, x.EndSec - x.StartSec));
            double pct = Math.Clamp((totalSpanSec / activeDurSec) * 100.0, 0.0, 100.0);

            var sortedVals = items.Select(x => x.PeakValue).OrderBy(v => v).ToArray();
            float medVal = sortedVals[sortedVals.Length / 2];
            float fLo = items.Where(x => x.FreqLoHz > 0).Select(x => x.FreqLoHz).DefaultIfEmpty(0).Min();
            float fHi = items.Where(x => x.FreqHiHz > 0).Select(x => x.FreqHiHz).DefaultIfEmpty(0).Max();

            string culprit = FormatVoiceLabel(first.TargetVoice, first.TargetPresetId, first.ChipIdx, attr);
            string? target = first.AntagonistVoice >= 0
                ? FormatVoiceLabel(first.AntagonistVoice, first.AntagonistPresetId, first.ChipIdx, attr)
                : null;

            var exemplars = items.Take(3).Select(x => new DefectExemplar
            {
                StartSec = x.StartSec,
                EndSec = x.EndSec,
                PeakSec = x.PeakSec,
                Value = x.PeakValue,
                FreqLoHz = x.FreqLoHz,
                FreqHiHz = x.FreqHiHz,
                StartRow = x.StartRow,
                EndRow = x.EndRow,
                LocationLabel = FormatLocation(attr, x.TargetVoice, x.StartRow, x.EndRow),
                RegisterLabel = FormatRegisters(x.TargetVoice, x.TargetRegs, x.FilterRegs),
            }).ToList();

            string stableKey = $"{first.Code}|{first.Domain}|V{first.TargetVoice}:P{first.TargetPresetId}|A{first.AntagonistVoice}:P{first.AntagonistPresetId}";
            clusters.Add(new DefectCluster
            {
                StableKey = stableKey,
                FactorCode = first.Code,
                Severity = maxSev,
                FaultDomain = first.Domain,
                TargetVoice = first.TargetVoice,
                AntagonistVoice = first.AntagonistVoice,
                ChipIdx = first.ChipIdx,
                TargetPresetId = first.TargetPresetId,
                AntagonistPresetId = first.AntagonistPresetId,
                CulpritLabel = culprit,
                TargetLabel = target,
                OccurrenceCount = items.Count,
                TotalSpanSec = totalSpanSec,
                AffectedActivePct = pct,
                PeakValue = first.PeakValue,
                MedianValue = medVal,
                ThresholdValue = first.ThresholdValue,
                FreqLoHz = fLo,
                FreqHiHz = fHi,
                TopExemplars = exemplars,
                TextGradHint = BuildTextGradHint(first.Code, culprit, target, fLo, fHi, first.PeakValue, first.ThresholdValue, first.FilterRegs),
            });
        }

        return clusters
            .OrderByDescending(c => (int)c.Severity * Math.Max(0.05, c.TotalSpanSec))
            .ThenByDescending(c => c.OccurrenceCount)
            .ToList();
    }

    private static unsafe (byte[] TargetRegs, byte[] FilterRegs) CopyRegs(in NativeDefectSpan span)
    {
        var tr = new byte[7];
        var fr = new byte[4];
        for (int i = 0; i < 7; i++) tr[i] = span.TargetRegs[i];
        for (int i = 0; i < 4; i++) fr[i] = span.ChipFilterRegs[i];
        return (tr, fr);
    }

    private static string FormatVoiceLabel(int voice, ushort presetId, int chipIdx, TickAttributionMap? attr)
    {
        if (voice < 0)
            return chipIdx >= 0 ? $"SID{chipIdx}" : "MASTER";
        int chip = voice / 3;
        int lv = voice % 3;
        string pName = attr is not null && presetId > 0 && presetId < attr.PresetNames.Count
            ? $" [{attr.PresetNames[presetId]}]"
            : "";
        return $"SID{chip}.V{lv}{pName}";
    }

    private static string? FormatLocation(TickAttributionMap? attr, int voice, int startRow, int endRow)
    {
        if (attr is null || startRow < 0)
            return null;
        int v = Math.Max(0, voice);
        var c0 = attr.GetCell(v, startRow);
        string beat0 = (c0.BeatX100 / 100.0).ToString("0.0", CultureInfo.InvariantCulture);
        string pat0 = c0.PatternIndex >= 0 ? $"Pat{c0.PatternIndex:D2}" : "Pat--";
        if (endRow > startRow)
            return $"Bar{c0.Bar}.{beat0} | {pat0}:R{startRow:D2}..{endRow:D2}";
        return $"Bar{c0.Bar}.{beat0} | {pat0}:R{startRow:D2}";
    }

    private static string? FormatRegisters(int voice, byte[] tr, byte[] fr)
    {
        if (tr.All(b => b == 0) && fr.All(b => b == 0))
            return null;
        var sb = new StringBuilder();
        if (voice >= 0 && tr.Any(b => b != 0))
            sb.Append($"ctrl=0x{tr[4]:X2} AD=0x{tr[5]:X2} SR=0x{tr[6]:X2}");
        if (fr.Any(b => b != 0))
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append($"D416=0x{fr[1]:X2} D417=0x{fr[2]:X2} D418=0x{fr[3]:X2}");
        }
        return sb.ToString();
    }

    private static string BuildTextGradHint(
        DiagFactorCode code,
        string culprit,
        string? target,
        float fLo,
        float fHi,
        float peakVal,
        float thrVal,
        byte[] filterRegs) => code switch
    {
        DiagFactorCode.PitchDetune =>
            $"Check {culprit} frequency table/PT/WT pitch offset ({peakVal:+0.0;-0.0} ct vs reference); align steady pitch within ±18 ct.",
        DiagFactorCode.VibratoDrift =>
            $"Center {culprit} vibrato around 0 ct and balance up/down speed-table half-cycles (symmetry ratio <=0.45).",
        DiagFactorCode.RoughModulation =>
            $"Reduce beating/AM rate on {culprit} in 15..150 Hz band (detune or narrowband filter, or confirm intentional arpeggio).",
        DiagFactorCode.DissonantClashIntra =>
            $"Adjust {culprit} RingMod/Sync ratio or detune partials colliding in {fLo:0}..{fHi:0} Hz critical band.",
        DiagFactorCode.DissonantClashInter =>
            $"Resolve cross-voice friction between {culprit} and {target ?? "neighbor voice"} around {fLo:0}..{fHi:0} Hz (transpose/voice-lead or band-limit).",
        DiagFactorCode.HarshSharpness =>
            $"Tame ear-canal energy on {culprit} in {fLo:0}..{fHi:0} Hz (widen pulse width toward 0x0500..0x0800 or engage LP cutoff <=1.8 kHz); keep sharpness <=2.40 acum.",
        DiagFactorCode.ResonanceSpike =>
            filterRegs.Any(b => b != 0)
                ? $"Lower filter resonance ($D417=0x{filterRegs[2]:X2}) or broaden spectral peak on {culprit} at {fLo:0}..{fHi:0} Hz."
                : $"Reduce narrowband resonance peak on {culprit} at {fLo:0}..{fHi:0} Hz.",
        DiagFactorCode.IntrusiveDominance =>
            $"Attenuate dominant carrier {culprit} or redistribute sone energy so competing voices stay audible.",
        DiagFactorCode.ClickGlitch =>
            $"Smooth abrupt sample/$D418 transition on {culprit} (avoid mid-note $D418 jumps or unsmoothed gate toggles).",
        DiagFactorCode.SustainChop =>
            $"Prevent abrupt mid-gate level collapse ({peakVal:0.0} dB) on {culprit}; check premature hard-restart or sustain drop.",
        DiagFactorCode.Filter6581Collapse =>
            $"Voice {culprit} loses {peakVal:0.0} dB across filter ($D416=0x{filterRegs[1]:X2} D417=0x{filterRegs[2]:X2} D418=0x{filterRegs[3]:X2}); widen cutoff or bypass filter on 6581.",
        DiagFactorCode.Filter6581Imd =>
            $"Multiple voices saturate shared 6581 filter ({peakVal:0.0} dB residual); reduce resonance/filter mask count or move one voice dry.",
        DiagFactorCode.Filter6581CornerRisk =>
            $"6581 filter cutoff lies close to bias-corner collapse; give extra cutoff margin for dark/bright 6581 chips.",
        DiagFactorCode.AdsrMissedAttack =>
            $"Ensure {culprit} has audible attack & physical hard-restart gap before retrigger (avoid stalled AD=0xF0/SR=0x00).",
        DiagFactorCode.OctaveOrArpError =>
            $"Check {culprit} octave transpose / arpeggio chord intervals against dry SF2 reference (delta={peakVal:0.00}).",
        DiagFactorCode.EnvelopeMismatch =>
            $"Match {culprit} ADSR decay/sustain envelope to SF2 note contour (sone delta={peakVal:0.00}).",
        DiagFactorCode.TimbreClash =>
            $"Bring {culprit} harmonic brightness/waveform closer to its SF2 timbral role (centroid/f0={peakVal:0.0}).",
        DiagFactorCode.MaskedInMix =>
            $"Lower {target ?? "masker"} energy in {fLo:0}..{fHi:0} Hz (LP cutoff or quieter waveform) OR raise {culprit} presence (dSMR={peakVal:0.0} dB).",
        DiagFactorCode.OverpoweringInMix =>
            $"Attenuate {culprit} mix presence ({peakVal:+0.0;-0.0} dB dSMR) so competing channels remain balanced.",
        DiagFactorCode.SalienceNoteDrop =>
            $"Preserve top-salience melody/bass voice around {fLo:0} Hz in voice allocator (idle/lower-salience voice available).",
        DiagFactorCode.StereoPhaseCancel =>
            $"Check multi-SID stereo panning/detune polarity to avoid mono cancellation ({peakVal:0.0} dB in {fLo:0}..{fHi:0} Hz).",
        DiagFactorCode.UserReportedDefect =>
            $"User-reported defect on {culprit}; inspect with slice --probe.",
        DiagFactorCode.FilterLeakOrJump =>
            thrVal == 0.0f
                ? (peakVal >= 1.5f
                    ? $"Mid-note filter muted on {culprit} ($D416=0x{filterRegs[1]:X2} D417=0x{filterRegs[2]:X2} D418=0x{filterRegs[3]:X2}); keep filter mode nonzero while voice is routed through $D417."
                    : $"Abrupt filter mode flip on {culprit} ($D416=0x{filterRegs[1]:X2} D417=0x{filterRegs[2]:X2} D418=0x{filterRegs[3]:X2}); isolate $D417 voice mask or avoid mid-note mode change.")
                : $"Abrupt filter cutoff jump ({peakVal.ToString("0.00", CultureInfo.InvariantCulture)} oct) on {culprit} ($D416=0x{filterRegs[1]:X2} D417=0x{filterRegs[2]:X2} D418=0x{filterRegs[3]:X2}); isolate $D417 voice mask or smooth sweep.",
        DiagFactorCode.IllegalModulation =>
            peakVal < 1.5f
                ? $"RingMod/HardSync active on {culprit} with dead or frozen modulator (freq=0 or testbit stuck); strip 0x02/0x04 in 1V/cross-SID tiers or clock a dedicated modulator."
                : $"RingMod/HardSync active on {culprit} while neighbor {target ?? "modulator voice"} is audibly playing; strip 0x02/0x04 in 1V/cross-SID tiers or mute the modulator (AD=0/SR=0 or 3-OFF).",
        DiagFactorCode.HardCutRelease =>
            $"Sustained note on {culprit} released with R=0 (6 ms hard cut, +{peakVal.ToString("0.0", CultureInfo.InvariantCulture)} dB above cut floor); raise release nibble to >=1.",
        _ => $"Inspect {culprit} around {fLo:0}..{fHi:0} Hz.",
    };

    /// <summary>
    /// Reads 16-bit PCM, 24-bit PCM, or 32-bit IEEE float WAV files (mono or stereo) into separate float buffers.
    /// </summary>
    public static (float[] Left, float[] Right, uint SampleRate) ReadWavStereoFloat(string wavPath)
    {
        byte[] data = File.ReadAllBytes(wavPath);
        if (data.Length < 44
            || data[0] != (byte)'R' || data[1] != (byte)'I' || data[2] != (byte)'F' || data[3] != (byte)'F'
            || data[8] != (byte)'W' || data[9] != (byte)'A' || data[10] != (byte)'V' || data[11] != (byte)'E')
        {
            throw new InvalidDataException($"Unsupported or truncated WAV file: {wavPath}");
        }

        ushort audioFormat = 0;
        ushort channels = 0;
        uint sampleRate = 0;
        ushort bitsPerSample = 0;
        int dataOff = -1;
        int dataLen = 0;

        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4, 4));
            if (chunkSize < 0 || pos + 8 + chunkSize > data.Length)
                break;

            // "fmt "
            if (chunkId == 0x20746D66 && chunkSize >= 16)
            {
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 8, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 10, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 12, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 22, 2));
            }
            // "data"
            else if (chunkId == 0x61746164)
            {
                dataOff = pos + 8;
                dataLen = chunkSize;
            }
            pos += 8 + chunkSize + (chunkSize & 1);
        }

        if (dataOff < 0 || channels == 0 || sampleRate == 0 || bitsPerSample == 0)
            throw new InvalidDataException($"WAV missing valid fmt/data chunks: {wavPath}");

        int bytesPerSample = bitsPerSample / 8;
        int frameBytes = bytesPerSample * channels;
        if (frameBytes <= 0)
            throw new InvalidDataException($"Invalid WAV frame size in: {wavPath}");

        int frames = dataLen / frameBytes;
        var left = new float[frames];
        var right = new float[frames];

        static float DecodeSample(ReadOnlySpan<byte> buf, ushort fmt, ushort bps)
        {
            if (fmt == 3 && bps == 32)
                return BinaryPrimitives.ReadSingleLittleEndian(buf);
            if (fmt == 1 && bps == 16)
                return BinaryPrimitives.ReadInt16LittleEndian(buf) / 32768.0f;
            if (fmt == 1 && bps == 24)
            {
                int val = buf[0] | (buf[1] << 8) | ((sbyte)buf[2] << 16);
                return val / 8_388_608.0f;
            }
            if (fmt == 1 && bps == 32)
                return BinaryPrimitives.ReadInt32LittleEndian(buf) / 2_147_483_648.0f;
            throw new NotSupportedException($"Unsupported WAV format={fmt}, bitsPerSample={bps}.");
        }

        for (int f = 0; f < frames; f++)
        {
            int fBase = dataOff + f * frameBytes;
            float l = DecodeSample(data.AsSpan(fBase, bytesPerSample), audioFormat, bitsPerSample);
            float r = channels >= 2
                ? DecodeSample(data.AsSpan(fBase + bytesPerSample, bytesPerSample), audioFormat, bitsPerSample)
                : l;
            left[f] = l;
            right[f] = r;
        }

        return (left, right, sampleRate);
    }

    private static unsafe (NativeWavHygieneReport Hygiene, NativeDefectSpan[] Spans) InvokeAnalyzeWav(
        ReadOnlySpan<float> left,
        ReadOnlySpan<float> right,
        uint sampleRate)
    {
        int n = Math.Min(left.Length, right.Length);
        if (n == 0)
            return (new NativeWavHygieneReport { SampleRate = sampleRate, IntegratedLufs = -120, TruePeakDbtp = -120, SubRumbleDb = -120 }, []);

        fixed (float* pL = left)
        fixed (float* pR = right)
        {
            NativeWavHygieneReport hygiene = default;
            int cap = 512;
            var buf = new NativeDefectSpan[cap];
            fixed (NativeDefectSpan* pOut = buf)
            {
                int total = NativeDsp.chipforge_diag_analyze_wav(pL, pR, (nuint)n, sampleRate, &hygiene, pOut, (nuint)cap);
                if (total < 0)
                    throw new InvalidOperationException($"chipforge_diag_analyze_wav failed with error code {total}.");
                if (total > cap)
                {
                    buf = new NativeDefectSpan[total];
                    fixed (NativeDefectSpan* pOut2 = buf)
                    {
                        total = NativeDsp.chipforge_diag_analyze_wav(pL, pR, (nuint)n, sampleRate, &hygiene, pOut2, (nuint)total);
                        if (total < 0)
                            throw new InvalidOperationException($"chipforge_diag_analyze_wav failed with error code {total}.");
                    }
                }
                return (hygiene, buf.Take(total).ToArray());
            }
        }
    }

    private static unsafe (NativeDiagCaptureReport Report, NativeDefectSpan[] Spans) InvokeAnalyzeSng(
        ParsedSngSong sng,
        DiagnosticCaptureOptions opts,
        TickAttributionMap attr)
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

        int loopRow = opts.LoopRowOverride ?? attr.LoopRow;
        uint wrapMs = loopRow >= 0 && loopRow < totalRows ? opts.LoopWrapMs : 0u;
        var cfg = NativeDiagCaptureConfig.CreateDefault(
            opts.SampleRate,
            opts.StereoMode,
            opts.NormalizeLufs,
            opts.TargetLufs,
            opts.PrerollMs,
            opts.LfsrSeed,
            loopRow,
            wrapMs);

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

            NativeDiagCaptureReport report = default;
            int cap = 1024;
            var buf = new NativeDefectSpan[cap];
            fixed (NativeDefectSpan* pOut = buf)
            {
                int total = NativeDsp.chipforge_diag_analyze_sng(&song, &cfg, attr.Cells.Length > 0 ? pAttrs : null, (nuint)attr.Cells.Length, &report, pOut, (nuint)cap);
                if (total < 0)
                    throw new InvalidOperationException($"chipforge_diag_analyze_sng failed with error code {total}.");
                if (total > cap)
                {
                    buf = new NativeDefectSpan[total];
                    fixed (NativeDefectSpan* pOut2 = buf)
                    {
                        total = NativeDsp.chipforge_diag_analyze_sng(&song, &cfg, attr.Cells.Length > 0 ? pAttrs : null, (nuint)attr.Cells.Length, &report, pOut2, (nuint)total);
                        if (total < 0)
                            throw new InvalidOperationException($"chipforge_diag_analyze_sng failed with error code {total}.");
                    }
                }
                return (report, buf.Take(total).ToArray());
            }
        }
    }

    private static unsafe (NativeDiagCaptureReport Report, NativeAbMetrics Ab, NativeDefectSpan[] Spans) InvokeAnalyzeAb(
        ParsedSngSong sng,
        DiagnosticCaptureOptions opts,
        TickAttributionMap attr,
        string sf2Path,
        ReadOnlySpan<NativeMidiPreviewNote> notes,
        ReadOnlySpan<NativeMidiPreviewCtrl> ctrls)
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

        int loopRow = opts.LoopRowOverride ?? attr.LoopRow;
        uint wrapMs = loopRow >= 0 && loopRow < totalRows ? opts.LoopWrapMs : 0u;
        var cfg = NativeDiagCaptureConfig.CreateDefault(
            opts.SampleRate,
            opts.StereoMode,
            opts.NormalizeLufs,
            opts.TargetLufs,
            opts.PrerollMs,
            opts.LfsrSeed,
            loopRow,
            wrapMs);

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

            NativeDiagCaptureReport report = default;
            NativeAbMetrics ab = default;
            int cap = 1024;
            var buf = new NativeDefectSpan[cap];
            fixed (NativeDefectSpan* pOut = buf)
            {
                int total = NativeDsp.chipforge_diag_analyze_ab(
                    &song,
                    &cfg,
                    attr.Cells.Length > 0 ? pAttrs : null,
                    (nuint)attr.Cells.Length,
                    sf2Path,
                    notes.IsEmpty ? null : pNotes,
                    (nuint)notes.Length,
                    ctrls.IsEmpty ? null : pCtrls,
                    (nuint)ctrls.Length,
                    &report,
                    &ab,
                    pOut,
                    (nuint)cap);
                if (total < 0)
                    throw new InvalidOperationException($"chipforge_diag_analyze_ab failed with error code {total}.");
                if (total > cap)
                {
                    buf = new NativeDefectSpan[total];
                    fixed (NativeDefectSpan* pOut2 = buf)
                    {
                        total = NativeDsp.chipforge_diag_analyze_ab(
                            &song,
                            &cfg,
                            attr.Cells.Length > 0 ? pAttrs : null,
                            (nuint)attr.Cells.Length,
                            sf2Path,
                            notes.IsEmpty ? null : pNotes,
                            (nuint)notes.Length,
                            ctrls.IsEmpty ? null : pCtrls,
                            (nuint)ctrls.Length,
                            &report,
                            &ab,
                            pOut2,
                            (nuint)total);
                        if (total < 0)
                            throw new InvalidOperationException($"chipforge_diag_analyze_ab failed with error code {total}.");
                    }
                }
                return (report, ab, buf.Take(total).ToArray());
            }
        }
    }

    private static unsafe void InvokeRenderAbWavs(
        ParsedSngSong sng,
        DiagnosticCaptureOptions opts,
        string? sidWavPath,
        string? refWavPath,
        string? sf2Path,
        ReadOnlySpan<NativeMidiPreviewNote> notes,
        ReadOnlySpan<NativeMidiPreviewCtrl> ctrls)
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
            opts.SampleRate,
            opts.StereoMode,
            opts.NormalizeLufs,
            opts.TargetLufs,
            opts.PrerollMs,
            opts.LfsrSeed,
            loopRow: -1,
            loopWrapMs: 0);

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
        fixed (NativeMidiPreviewNote* pNotes = notes)
        fixed (NativeMidiPreviewCtrl* pCtrls = ctrls)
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

            if (!string.IsNullOrWhiteSpace(sidWavPath))
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(sidWavPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            if (!string.IsNullOrWhiteSpace(refWavPath))
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(refWavPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }

            int rc = NativeDsp.chipforge_diag_render_ab_wavs(
                &song,
                &cfg,
                sidWavPath,
                refWavPath,
                sf2Path,
                notes.IsEmpty ? null : pNotes,
                (nuint)notes.Length,
                ctrls.IsEmpty ? null : pCtrls,
                (nuint)ctrls.Length);
            if (rc != 0)
                throw new InvalidOperationException($"chipforge_diag_render_ab_wavs failed with error code {rc}.");
        }
    }
}
