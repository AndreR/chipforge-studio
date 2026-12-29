using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;

namespace ChipForge.Tests;

public sealed class AudioJudgeDiagnosticsUnitTests
{
    private static AudioJudgeReport MakeSampleReport(params DefectCluster[] clusters) => new()
    {
        Mode = "wav",
        SourceName = "unit_test.wav",
        SampleRate = 24_000,
        DurationSec = 4.0,
        ActiveStartSec = 0.0,
        ActiveEndSec = 4.0,
        LufsRaw = -16.0f,
        TruePeakDbtp = -1.5f,
        DcOffset = 0.0f,
        SubRumbleDb = -60.0f,
        ClippedSamples = 0,
        NumSids = 1,
        HardwareLabel = "MOS 8580",
        Clusters = clusters,
    };

    private static DefectCluster MakeCluster(
        DiagFactorCode factor,
        int targetVoice,
        double startSec,
        double endSec,
        DiagSeverity severity = DiagSeverity.Med) => new()
    {
        StableKey = $"{factor}|V{targetVoice}|{startSec:0.00}",
        FactorCode = factor,
        Severity = severity,
        FaultDomain = DiagFaultDomain.SidFontPatchDesign,
        TargetVoice = targetVoice,
        AntagonistVoice = -1,
        ChipIdx = targetVoice >= 0 ? targetVoice / 3 : -1,
        TargetPresetId = 1,
        AntagonistPresetId = 0,
        CulpritLabel = targetVoice >= 0 ? $"SID0.V{targetVoice}" : "MIX",
        OccurrenceCount = 1,
        TotalSpanSec = endSec - startSec,
        AffectedActivePct = 10.0,
        PeakValue = 0.5f,
        MedianValue = 0.5f,
        ThresholdValue = 0.2f,
        FreqLoHz = 200f,
        FreqHiHz = 2000f,
        TopExemplars =
        [
            new DefectExemplar
            {
                StartSec = startSec,
                EndSec = endSec,
                PeakSec = 0.5 * (startSec + endSec),
                Value = 0.5f,
                FreqLoHz = 200f,
                FreqHiHz = 2000f,
            },
        ],
        TextGradHint = "test hint",
    };

    [Fact]
    public void AudioJudgeAnnotationsFile_TryLoad_HandlesMissingAndMalformedJson()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_ann_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string inputWav = Path.Combine(tmpDir, "missing.wav");
            Assert.Null(AudioJudgeAnnotationsFile.TryLoad(null, inputWav));
            Assert.Null(AudioJudgeAnnotationsFile.TryLoad(Path.Combine(tmpDir, "nope.json"), inputWav));

            string badJsonPath = Path.Combine(tmpDir, "bad.annotations.json");
            File.WriteAllText(badJsonPath, "{ not valid json !!!");
            Assert.Throws<JsonException>(() => AudioJudgeAnnotationsFile.TryLoad(badJsonPath, inputWav));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void AudioJudgeAnnotationsFile_SaveLoadAndApplyTo_ScopesByVoiceAndTimeSpan()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_ann_apply_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sidecar = Path.Combine(tmpDir, "song.sng.annotations.json");
            var annotations = new AudioJudgeAnnotationsFile
            {
                Annotations =
                [
                    new AudioJudgeAnnotation
                    {
                        Kind = AnnotationKind.ApprovedStyle,
                        StartSec = 0.5,
                        EndSec = 1.5,
                        FactorCode = "click_glitch",
                        Voice = 0,
                        Note = "intentional gate step on V0",
                    },
                    new AudioJudgeAnnotation
                    {
                        Kind = AnnotationKind.UserReportedDefect,
                        StartSec = 2.0,
                        EndSec = 2.8,
                        Voice = 4,
                        Note = "harsh buzz on SID1.V1",
                    },
                ],
            };
            annotations.Save(sidecar);
            AudioJudgeAnnotationsFile? reloaded = AudioJudgeAnnotationsFile.TryLoad(sidecar, Path.Combine(tmpDir, "song.sng"));
            Assert.NotNull(reloaded);
            Assert.Equal(2, reloaded!.Annotations.Count);

            DefectCluster cMatch = MakeCluster(DiagFactorCode.ClickGlitch, targetVoice: 0, startSec: 0.8, endSec: 1.2);
            DefectCluster cOtherVoice = MakeCluster(DiagFactorCode.ClickGlitch, targetVoice: 1, startSec: 0.8, endSec: 1.2);
            DefectCluster cOtherTime = MakeCluster(DiagFactorCode.ClickGlitch, targetVoice: 0, startSec: 2.5, endSec: 3.0);

            AudioJudgeReport updated = reloaded.ApplyTo(MakeSampleReport(cMatch, cOtherVoice, cOtherTime));

            Assert.Equal(1, updated.ApprovedStyleCount);
            Assert.DoesNotContain(updated.Clusters, c => c.StableKey == cMatch.StableKey);
            Assert.Contains(updated.Clusters, c => c.StableKey == cOtherVoice.StableKey);
            Assert.Contains(updated.Clusters, c => c.StableKey == cOtherTime.StableKey);

            DefectCluster userDefect = Assert.Single(updated.Clusters, c => c.FactorCode == DiagFactorCode.UserReportedDefect);
            Assert.Equal(DiagSeverity.High, userDefect.Severity);
            Assert.Equal(4, userDefect.TargetVoice);
            Assert.Equal(1, userDefect.ChipIdx);
            Assert.Equal("SID1.V1", userDefect.CulpritLabel);
            Assert.Contains("harsh buzz on SID1.V1", userDefect.TextGradHint, StringComparison.Ordinal);
            Assert.Equal(20.0, userDefect.AffectedActivePct, precision: 3);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AudioJudgePngProbe_WriteStripPng_ProducesValid768x384RgbPng(bool isLinearMidFreq)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_png_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            string outPng = Path.Combine(tmpDir, "nested", "probe.png");
            const int numCols = 32;
            const int topBins = 24;
            const int midBins = 16;

            float[] topMat = new float[numCols * topBins];
            float[] midMat = new float[numCols * midBins];
            for (int i = 0; i < topMat.Length; i++)
                topMat[i] = (i % topBins) / (float)topBins;
            for (int i = 0; i < midMat.Length; i++)
                midMat[i] = (i % midBins) / (float)midBins;

            float[] timeline = Enumerable.Range(0, numCols).Select(i => -30.0f + i * 0.8f).ToArray();
            SomProbeMarker[] markers =
            [
                new(1, 0.4, 1.1, "SPIKE"),
                new(2, 1.8, 2.4, "CHIRP"),
            ];

            AudioJudgePngProbe.WriteStripPng(
                outPath: outPng,
                topTitle: "TOP ERB",
                midTitle: isLinearMidFreq ? "MID LINEAR" : "MID ERB",
                botTitle: "TIMELINE LUFS",
                topMatrix: topMat,
                topBins: topBins,
                midMatrix: midMat,
                midBins: midBins,
                numCols: numCols,
                startSec: 0.0,
                endSec: 3.2,
                timelineValues: timeline,
                timelineMin: -35.0f,
                timelineMax: 0.0f,
                timelineRefLine: -14.0f,
                isLinearMidFreq: isLinearMidFreq,
                markers: markers);

            Assert.True(File.Exists(outPng));
            byte[] png = File.ReadAllBytes(outPng);
            Assert.True(png.Length > 64);

            // Standard PNG signature: 89 50 4E 47 0D 0A 1A 0A
            byte[] expectedSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            Assert.Equal(expectedSig, png[..8]);

            // IHDR chunk immediately follows signature at offset 8
            Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
            int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
            int height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
            Assert.Equal(AudioJudgePngProbe.Width, width);
            Assert.Equal(AudioJudgePngProbe.Height, height);
            Assert.Equal(8, png[24]); // 8-bit depth
            Assert.Equal(2, png[25]); // RGB color type

            // Must contain IDAT and end with IEND chunk
            Assert.True(png.AsSpan().IndexOf("IDAT"u8) > 25);
            Assert.Equal("IEND", Encoding.ASCII.GetString(png, png.Length - 8, 4));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }
}
