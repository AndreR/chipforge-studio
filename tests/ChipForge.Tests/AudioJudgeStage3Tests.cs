using System.Runtime.InteropServices;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;
using Xunit;

namespace ChipForge.Tests;

public sealed class AudioJudgeStage3Tests
{
    private static AudioJudgeReport MakeReport(
        string name,
        float highErbShare,
        float activeVoiceSec,
        float transientCrest,
        params DefectCluster[] clusters) => new()
    {
        Mode = "AB_MID_SF2_SID",
        SourceName = name,
        SampleRate = 48_000,
        DurationSec = 10.0,
        ActiveStartSec = 0.0,
        ActiveEndSec = 10.0,
        LufsRaw = -16.0f,
        TruePeakDbtp = -1.2f,
        DcOffset = 0.0f,
        SubRumbleDb = -80.0f,
        ClippedSamples = 0,
        AbMetrics = new AbVitalityMetrics
        {
            BrightnessRetention = 1.0f,
            SidHighErbShare = highErbShare,
            RefHighErbShare = 0.30f,
            VoicedDutyCycle = 1.0f,
            SidActiveVoiceSec = activeVoiceSec,
            RefActiveVoiceSec = 12.0f,
            TransientCrestRatio = 1.0f,
            SidTransientCrest = transientCrest,
            RefTransientCrest = 2.0f,
            WindowedChromaCosineMean = 0.91f,
            SalienceNoteRecall = 0.95f,
            MacroDynamicsCorr = 0.88f,
            CeilingConstrainedFrames = 14,
            TotalEvaluatedFrames = 200,
        },
        Clusters = clusters,
    };

    [Fact]
    public void Stage3FfiStruct_NativeAbMetrics_MatchesRustLayout()
    {
        Assert.Equal(64, Marshal.SizeOf<NativeAbMetrics>());
        Assert.Equal(0, Marshal.OffsetOf<NativeAbMetrics>(nameof(NativeAbMetrics.BrightnessRetention)).ToInt32());
        Assert.Equal(24, Marshal.OffsetOf<NativeAbMetrics>(nameof(NativeAbMetrics.WindowedChromaCosineMean)).ToInt32());
        Assert.Equal(36, Marshal.OffsetOf<NativeAbMetrics>(nameof(NativeAbMetrics.CeilingConstrainedFrames)).ToInt32());
        Assert.Equal(44, Marshal.OffsetOf<NativeAbMetrics>(nameof(NativeAbMetrics.VitalityFlags)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<NativeAbMetrics>(nameof(NativeAbMetrics.RefHighErbShare)).ToInt32());
    }

    [Fact]
    public void VitalityGuardrails_RejectWoolBlanketAndNoteThinningInDiffAndCli()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_aj_s3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Baseline song with NO harshness defect (just a masking cluster that disappears in hacked run).
            var maskingCluster = new DefectCluster
            {
                StableKey = "MaskedInMix|AccompanimentVoiceLeading|V0:P1|A2:P3",
                FactorCode = DiagFactorCode.MaskedInMix,
                Severity = DiagSeverity.High,
                FaultDomain = DiagFaultDomain.AccompanimentVoiceLeading,
                TargetVoice = 0,
                AntagonistVoice = 2,
                ChipIdx = 0,
                TargetPresetId = 1,
                AntagonistPresetId = 3,
                CulpritLabel = "SID0.V0",
                TargetLabel = "SID0.V2",
                OccurrenceCount = 2,
                TotalSpanSec = 2.0,
                AffectedActivePct = 20.0,
                PeakValue = -9.5f,
                MedianValue = -8.5f,
                ThresholdValue = -6.0f,
                FreqLoHz = 800,
                FreqHiHz = 2200,
                TopExemplars = [],
                TextGradHint = "Fix masking.",
            };

            var baseline = AudioJudgeSnapshot.FromSingle(MakeReport("song_a.mid", 0.30f, 12.0f, 2.0f, maskingCluster));

            // "Hacked" wool-blanket run: masking cluster gone, BUT >1.5kHz share dropped by -45% and duty by -35%!
            var hacked = AudioJudgeSnapshot.FromSingle(MakeReport("song_a.mid", 0.165f, 7.8f, 1.4f));

            var diff = AudioJudgeDiffer.Compare(baseline, hacked);
            Assert.False(diff.VitalityPassed);
            Assert.Equal(3, diff.ExitCode);
            Assert.Contains(diff.VitalityBreaches, b => b.Guardrail.Contains("Brightness"));
            Assert.Contains(diff.VitalityBreaches, b => b.Guardrail.Contains("VoicedDutyCycle"));
            Assert.Contains(diff.VitalityBreaches, b => b.Guardrail.Contains("TransientCrest"));

            string beforePath = Path.Combine(tmpDir, "before.cfj");
            string afterPath = Path.Combine(tmpDir, "after.cfj");
            baseline.Save(beforePath);
            hacked.Save(afterPath);

            var (rc, stdout, stderr) = TestToolsRunner.RunTools("audio-judge", "diff", beforePath, afterPath);
            Assert.True(rc == 3, $"Expected exit code 3 on vitality breach, got {rc}. stderr={stderr}\nstdout={stdout}");
            Assert.Contains("VITALITY_GUARDRAIL_BREACH", stdout);

            // Clean genuine improvement preserving vitality -> exit code 0!
            var genuineFix = AudioJudgeSnapshot.FromSingle(MakeReport("song_a.mid", 0.29f, 11.8f, 1.98f));
            var okDiff = AudioJudgeDiffer.Compare(baseline, genuineFix);
            Assert.True(okDiff.VitalityPassed);
            Assert.Equal(1, okDiff.ResolvedCount);
            Assert.Equal(0, okDiff.ExitCode);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Ccf1Formatter_PrintsVitalityAndCeilingInfoHeaders()
    {
        var rep = MakeReport("poly.mid", 0.28f, 11.5f, 1.95f);
        string ccf = Ccf1Formatter.Format(rep);
        Assert.Contains("# VITALITY: BRIGHT=1.00 [OK] | DUTY=1.00 [OK] | CREST=1.00 [OK]", ccf);
        Assert.Contains("# CEILING_INFO: 14 frames >3V salient (top-salience retained -> HARDWARE_POLYPHONY_CEILING [DO_NOT_FIX])", ccf);
    }

    [Fact]
    public void VitalityGuardrails_ExemptOverBrightAndOverSustainedBaselinesMovingTowardSf2Parity()
    {
        static AudioJudgeSnapshot MakeParitySnap(
            float sidHighErb, float refHighErb, float brightnessRetention,
            float sidDutySec, float refDutySec, float voicedDutyCycle) => AudioJudgeSnapshot.FromSingle(new AudioJudgeReport
            {
                Mode = "AB_MID_SF2_SID",
                SourceName = "gm004_ep1.mid",
                SampleRate = 48_000,
                DurationSec = 10.0,
                ActiveStartSec = 0.0,
                ActiveEndSec = 10.0,
                LufsRaw = -16.0f,
                TruePeakDbtp = -1.2f,
                DcOffset = 0.0f,
                SubRumbleDb = -80.0f,
                ClippedSamples = 0,
                AbMetrics = new AbVitalityMetrics
                {
                    BrightnessRetention = brightnessRetention,
                    SidHighErbShare = sidHighErb,
                    RefHighErbShare = refHighErb,
                    VoicedDutyCycle = voicedDutyCycle,
                    SidActiveVoiceSec = sidDutySec,
                    RefActiveVoiceSec = refDutySec,
                    TransientCrestRatio = 1.0f,
                    SidTransientCrest = 2.0f,
                    RefTransientCrest = 2.0f,
                },
                Clusters = [],
            });

        // Baseline: ~2.7x brighter than SF2 (BRIGHT=2.00 clamped) and 1.18x duty vs SF2.
        var baseline = MakeParitySnap(0.155f, 0.057f, 2.00f, 3.480f, 2.950f, 1.18f);

        // Updated patch moves closer to SF2 parity on both axes (BRIGHT=1.85 >= 1.0, DUTY=0.98 >= 0.90),
        // even though relative drops vs over-bright/over-sustained baseline are -32.3% and -17.0%.
        var parityImproved = MakeParitySnap(0.105f, 0.057f, 1.85f, 2.890f, 2.950f, 0.98f);
        var okDiff = AudioJudgeDiffer.Compare(baseline, parityImproved);
        Assert.True(okDiff.VitalityPassed);
        Assert.Equal(0, okDiff.ExitCode);

        // Regression collapsing BELOW SF2 parity (brightness 0.85x < 1.0, duty 0.82x < 0.90) must STILL fail!
        var collapsed = MakeParitySnap(0.0485f, 0.057f, 0.85f, 2.420f, 2.950f, 0.82f);
        var failDiff = AudioJudgeDiffer.Compare(baseline, collapsed);
        Assert.False(failDiff.VitalityPassed);
        Assert.Equal(3, failDiff.ExitCode);
        Assert.Contains(failDiff.VitalityBreaches, b => b.Guardrail.Contains("Brightness"));
        Assert.Contains(failDiff.VitalityBreaches, b => b.Guardrail.Contains("VoicedDutyCycle"));

        // Baseline slightly over-sustained (1.05x) dropping to 0.91x moves FURTHER from 1.0 -> must fail!
        var baselineSlightlyOver = MakeParitySnap(0.100f, 0.100f, 1.00f, 3.100f, 2.950f, 1.05f);
        var driftedAway = MakeParitySnap(0.100f, 0.100f, 1.00f, 2.685f, 2.950f, 0.91f);
        var awayDiff = AudioJudgeDiffer.Compare(baselineSlightlyOver, driftedAway);
        Assert.False(awayDiff.VitalityPassed);
        Assert.Contains(awayDiff.VitalityBreaches, b => b.Guardrail.Contains("VoicedDutyCycle"));
    }

    [Fact]
    public void VitalityDiff_AllowsTransientCrestDropWhenConvergingToSf2Parity()
    {
        static AudioJudgeSnapshot MakeCrestSnap(float sidCrest, float refCrest, float crestRatio) =>
            AudioJudgeSnapshot.FromSingle(new AudioJudgeReport
            {
                Mode = "ab",
                SourceName = "smb_medley.mid",
                SampleRate = 48000,
                DurationSec = 10.0,
                ActiveStartSec = 0.0,
                ActiveEndSec = 10.0,
                LufsRaw = -16.0f,
                TruePeakDbtp = -1.2f,
                DcOffset = 0.0f,
                SubRumbleDb = -80.0f,
                ClippedSamples = 0,
                AbMetrics = new AbVitalityMetrics
                {
                    BrightnessRetention = 1.0f,
                    SidHighErbShare = 0.10f,
                    RefHighErbShare = 0.10f,
                    VoicedDutyCycle = 1.0f,
                    SidActiveVoiceSec = 3.0f,
                    RefActiveVoiceSec = 3.0f,
                    TransientCrestRatio = crestRatio,
                    SidTransientCrest = sidCrest,
                    RefTransientCrest = refCrest,
                },
                Clusters = [],
            });

        // Real SMB Medley scenario: Ref=1.404, W6=2.175 (1.55x, CrestChopped) -> W8=1.482 (1.06x, CrestOk).
        var baseline = MakeCrestSnap(2.175f, 1.404f, 1.550f);
        var healed = MakeCrestSnap(1.482f, 1.404f, 1.056f);
        var okDiff = AudioJudgeDiffer.Compare(baseline, healed);
        Assert.True(okDiff.VitalityPassed);
        Assert.Equal(0, okDiff.ExitCode);

        // Collapsing below 0.85x SF2 crest parity must still fail.
        var collapsed = MakeCrestSnap(1.15f, 1.404f, 0.819f);
        var failDiff = AudioJudgeDiffer.Compare(baseline, collapsed);
        Assert.False(failDiff.VitalityPassed);
        Assert.Equal(3, failDiff.ExitCode);
        Assert.Contains(failDiff.VitalityBreaches, b => b.Guardrail.Contains("TransientCrest"));

        // Drifting further away from 1.0x SF2 parity (1.10x -> 0.86x, -21.8%) must still fail.
        var slightlyOver = MakeCrestSnap(1.544f, 1.404f, 1.100f);
        var driftedAway = MakeCrestSnap(1.207f, 1.404f, 0.860f);
        var awayDiff = AudioJudgeDiffer.Compare(slightlyOver, driftedAway);
        Assert.False(awayDiff.VitalityPassed);
        Assert.Contains(awayDiff.VitalityBreaches, b => b.Guardrail.Contains("TransientCrest"));
    }

    [Fact]
    public void CorpusSummary_IsUltraCompactFor20Songs()
    {
        var songs = Enumerable.Range(1, 20)
            .Select(i => MakeReport($"song_{i:D2}.mid", 0.28f, 10.0f, 1.9f))
            .ToList();
        string text = AudioJudgeDiffer.FormatCorpusSummary(AudioJudgeSnapshot.FromCorpus(songs));
        Assert.Contains("# CCF-1-CORPUS | SONGS=20", text);
        Assert.True(text.Length < 1100, $"Expected compact corpus summary (< 1100 chars), got {text.Length}");
    }
}
