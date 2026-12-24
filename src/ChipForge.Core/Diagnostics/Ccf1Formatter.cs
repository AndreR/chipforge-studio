using System.Globalization;
using System.Text;

namespace ChipForge.Core.Diagnostics;

/// <summary>
/// Formats <see cref="AudioJudgeReport"/> into the token-dense ChipForge Compact Format (<c>CCF-1</c>).
/// Caps stdout output to the top 10 clusters by default unless <paramref name="includeAll"/> is true.
/// </summary>
public static class Ccf1Formatter
{
    public const int DefaultMaxClusters = 10;

    public static string Format(
        AudioJudgeReport report,
        bool includeAll = false,
        IReadOnlyList<string>? momentumLines = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(1024);

        string hwPart = string.IsNullOrEmpty(report.HardwareLabel) ? "" : $" | {report.HardwareLabel}";
        sb.AppendLine($"# CCF-1 | MODE={report.Mode} | DUR={report.DurationSec.ToString("0.00", inv)}s (active {report.ActiveStartSec.ToString("0.00", inv)}..{report.ActiveEndSec.ToString("0.00", inv)}s){hwPart}");

        string seam = report.LoopSeamFrame >= 0
            ? $" | LoopSeam@{((report.LoopSeamFrame / (double)Math.Max(1u, report.SampleRate)).ToString("0.0", inv))}s={(report.LoopSeamMaxStep > 0.15f ? $"STEP({report.LoopSeamMaxStep.ToString("0.00", inv)})" : "CLEAN")}"
            : "";
        sb.AppendLine($"# HYGIENE: LUFS={report.LufsRaw.ToString("0.0", inv)} | Peak={report.TruePeakDbtp.ToString("0.0", inv)}dBTP | DC={report.DcOffset.ToString("0.0000", inv)} | Clip={report.ClippedSamples}{seam}");
        if (report.AbMetrics is { } ab)
        {
            string bTag = ab.BrightnessOk ? "OK" : "FAIL";
            string dTag = ab.DutyOk ? "OK" : "FAIL";
            string cTag = ab.CrestOk ? "OK" : (ab.CrestChopped ? "FAIL:CHOP" : "FAIL");
            sb.AppendLine($"# VITALITY: BRIGHT={ab.BrightnessRetention.ToString("0.00", inv)} [{bTag}] | DUTY={ab.VoicedDutyCycle.ToString("0.00", inv)} [{dTag}] | CREST={ab.TransientCrestRatio.ToString("0.00", inv)} [{cTag}] | Chroma={ab.WindowedChromaCosineMean.ToString("0.00", inv)} | SalienceRecall={ab.SalienceNoteRecall.ToString("0.00", inv)} | MacroDyn={ab.MacroDynamicsCorr.ToString("0.00", inv)}");
            if (ab.CeilingConstrainedFrames > 0)
                sb.AppendLine($"# CEILING_INFO: {ab.CeilingConstrainedFrames} frames >3V salient (top-salience retained -> HARDWARE_POLYPHONY_CEILING [DO_NOT_FIX])");
        }
        if (report.ApprovedStyleCount > 0)
            sb.AppendLine($"# APPROVED_STYLE: {report.ApprovedStyleCount} span(s) marked intentional");
        if (momentumLines is { Count: > 0 })
        {
            foreach (string ml in momentumLines)
                sb.AppendLine(ml);
        }
        sb.AppendLine("# ANCHORS: Sharpness(acum): 1.3=8580-Flute, 2.05=Hubbard-Lead[OK], >2.40=EarCanal-Icepick[DEFECT]");

        if (report.Clusters.Count == 0)
        {
            sb.AppendLine("# STATUS: CLEAN (0 defect clusters)");
            return sb.ToString();
        }

        int shown = includeAll ? report.Clusters.Count : Math.Min(DefaultMaxClusters, report.Clusters.Count);
        for (int i = 0; i < shown; i++)
        {
            var c = report.Clusters[i];
            sb.AppendLine();
            sb.AppendLine($"[CLU-{i + 1}] {FormatCode(c.FactorCode)} | SEV={c.Severity.ToString().ToUpperInvariant()} | DOM={FormatDomain(c.FaultDomain)} | n={c.OccurrenceCount} | span={c.TotalSpanSec.ToString("0.00", inv)}s ({c.AffectedActivePct.ToString("0.0", inv)}% active)");
            string targetPart = c.TargetLabel is not null ? $" vs target: {c.TargetLabel}" : "";
            sb.AppendLine($"  culprit: {c.CulpritLabel}{targetPart}");

            string bandPart = c.FreqHiHz > 0
                ? $" @ band {c.FreqLoHz.ToString("0", inv)}..{c.FreqHiHz.ToString("0", inv)}Hz"
                : "";
            sb.AppendLine($"  metric : peak={c.PeakValue.ToString("0.00", inv)} (med={c.MedianValue.ToString("0.00", inv)}, lim={c.ThresholdValue.ToString("0.00", inv)}){bandPart}");

            for (int e = 0; e < Math.Min(2, c.TopExemplars.Count); e++)
            {
                var ex = c.TopExemplars[e];
                string loc = ex.LocationLabel is not null ? $" | {ex.LocationLabel}" : "";
                string regs = ex.RegisterLabel is not null ? $" {ex.RegisterLabel}" : "";
                sb.AppendLine($"  ex[{e + 1}]  : {ex.StartSec.ToString("0.00", inv)}..{ex.EndSec.ToString("0.00", inv)}s (pk {ex.PeakSec.ToString("0.00", inv)}s{loc}){regs}");
            }
            sb.AppendLine($"  \u2207_text : {c.TextGradHint}");
        }

        int omitted = report.Clusters.Count - shown;
        if (omitted > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"# +{omitted} lower-priority clusters omitted (use --all)");
        }

        return sb.ToString();
    }

    private static string FormatCode(DiagFactorCode code) => code switch
    {
        DiagFactorCode.PitchDetune => "PITCH_DETUNE",
        DiagFactorCode.VibratoDrift => "VIBRATO_DRIFT",
        DiagFactorCode.RoughModulation => "ROUGH_MODULATION",
        DiagFactorCode.DissonantClashIntra => "DISSONANT_CLASH_INTRA",
        DiagFactorCode.DissonantClashInter => "DISSONANT_CLASH_INTER",
        DiagFactorCode.HarshSharpness => "HARSH_SHARPNESS",
        DiagFactorCode.ResonanceSpike => "RESONANCE_SPIKE",
        DiagFactorCode.IntrusiveDominance => "INTRUSIVE_DOMINANCE",
        DiagFactorCode.ClickGlitch => "CLICK_GLITCH",
        DiagFactorCode.SustainChop => "SUSTAIN_CHOP",
        DiagFactorCode.Filter6581Collapse => "FILTER_6581_COLLAPSE",
        DiagFactorCode.Filter6581Imd => "FILTER_6581_IMD",
        DiagFactorCode.Filter6581CornerRisk => "FILTER_6581_CORNER_RISK",
        DiagFactorCode.AdsrMissedAttack => "ADSR_MISSED_ATTACK",
        DiagFactorCode.OctaveOrArpError => "OCTAVE_OR_ARP_ERROR",
        DiagFactorCode.EnvelopeMismatch => "ENVELOPE_MISMATCH",
        DiagFactorCode.TimbreClash => "TIMBRE_CLASH",
        DiagFactorCode.MaskedInMix => "MASKED_IN_MIX",
        DiagFactorCode.OverpoweringInMix => "OVERPOWERING_IN_MIX",
        DiagFactorCode.SalienceNoteDrop => "SALIENCE_NOTE_DROP",
        DiagFactorCode.StereoPhaseCancel => "STEREO_PHASE_CANCEL",
        DiagFactorCode.UserReportedDefect => "USER_REPORTED_DEFECT",
        DiagFactorCode.FilterLeakOrJump => "FILTER_LEAK_OR_JUMP",
        DiagFactorCode.IllegalModulation => "ILLEGAL_MODULATION",
        DiagFactorCode.HardCutRelease => "HARD_CUT_RELEASE",
        _ => "UNKNOWN",
    };

    private static string FormatDomain(DiagFaultDomain domain) => domain switch
    {
        DiagFaultDomain.SidFontPatchDesign => "SIDFONT_PATCH_DESIGN",
        DiagFaultDomain.AccompanimentVoiceLeading => "ACCOMPANIMENT_VOICE_LEADING",
        DiagFaultDomain.EngineTimingOrFilter => "ENGINE_TIMING_OR_FILTER",
        DiagFaultDomain.VoiceAllocatorPriority => "VOICE_ALLOCATOR_PRIORITY",
        DiagFaultDomain.HardwarePolyphonyCeiling => "HARDWARE_POLYPHONY_CEILING",
        _ => "UNKNOWN_EXTERNAL_WAV",
    };
}
