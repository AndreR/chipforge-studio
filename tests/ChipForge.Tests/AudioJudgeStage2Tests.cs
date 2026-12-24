using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;
using Xunit;

namespace ChipForge.Tests;

public sealed class AudioJudgeStage2Tests
{
    private static void WriteFloatWav(string path, float[] samples, uint sr)
    {
        int dataBytes = samples.Length * 4;
        var buf = new byte[44 + dataBytes];
        buf[0] = (byte)'R'; buf[1] = (byte)'I'; buf[2] = (byte)'F'; buf[3] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 36 + dataBytes);
        buf[8] = (byte)'W'; buf[9] = (byte)'A'; buf[10] = (byte)'V'; buf[11] = (byte)'E';
        buf[12] = (byte)'f'; buf[13] = (byte)'m'; buf[14] = (byte)'t'; buf[15] = (byte)' ';
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20, 2), 3); // IEEE float
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22, 2), 1); // mono
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), sr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), sr * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(34, 2), 32);
        buf[36] = (byte)'d'; buf[37] = (byte)'a'; buf[38] = (byte)'t'; buf[39] = (byte)'a';
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(40, 4), dataBytes);
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(44 + i * 4, 4), samples[i]);
        File.WriteAllBytes(path, buf);
    }

    private static string FindToolsExe()
    {
        string baseDir = AppContext.BaseDirectory;
        string exeName = OperatingSystem.IsWindows() ? "ChipForge.Tools.exe" : "ChipForge.Tools";
        string? dir = baseDir;
        for (int i = 0; i < 8 && dir is not null; i++)
        {
            string candidate = Path.Combine(dir, "tools", "ChipForge.Tools", "bin", "Release", "net10.0", exeName);
            if (File.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new FileNotFoundException($"Could not locate Release {exeName} from {baseDir}");
    }

    private static (int ExitCode, string Stdout, string Stderr) RunTools(params string[] args)
    {
        var psi = new ProcessStartInfo(FindToolsExe())
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ChipForge.Tools");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }

    [Fact]
    public void Stage2FfiStructs_MatchRustLayoutSizesAndOffsets()
    {
        Assert.Equal(56, Marshal.SizeOf<NativeWavHygieneReport>());
        Assert.Equal(80, Marshal.SizeOf<NativeDefectSpan>());
        Assert.Equal(0, Marshal.OffsetOf<NativeDefectSpan>(nameof(NativeDefectSpan.FactorCode)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<NativeDefectSpan>(nameof(NativeDefectSpan.StartFrame)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<NativeDefectSpan>(nameof(NativeDefectSpan.StartRow)).ToInt32());
        Assert.Equal(44, Marshal.OffsetOf<NativeDefectSpan>(nameof(NativeDefectSpan.PeakValue)).ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<NativeDefectSpan>(nameof(NativeDefectSpan.TargetRegs)).ToInt32());
        Assert.Equal(71, Marshal.OffsetOf<NativeDefectSpan>(nameof(NativeDefectSpan.ChipFilterRegs)).ToInt32());
    }

    [Fact]
    public void AnalyzeWav_DeduplicatesRepeatedDetuneNotesIntoSingleClusterAndFormatsCompactCcf1()
    {
        const uint sr = 48_000;
        // 16 repeated 0.25s detuned notes separated by 0.10s silence -> must collapse into 1 PITCH_DETUNE cluster (n >= 12)!
        int noteLen = (int)(0.25 * sr);
        int gapLen = (int)(0.10 * sr);
        int reps = 16;
        var samples = new float[reps * (noteLen + gapLen)];
        double phase = 0.0;
        double fDetuned = 440.0 * Math.Pow(2.0, 28.0 / 1200.0);
        for (int r = 0; r < reps; r++)
        {
            int baseIdx = r * (noteLen + gapLen);
            for (int i = 0; i < noteLen; i++)
            {
                phase += Math.Tau * fDetuned / sr;
                samples[baseIdx + i] = (float)(0.45 * Math.Sin(phase));
            }
        }

        var report = AudioJudgeAnalyzer.AnalyzeWavSamples(samples, samples, sr, "repeated_detune.wav");
        var detuneClusters = report.Clusters.Where(c => c.FactorCode == DiagFactorCode.PitchDetune).ToList();
        Assert.Single(detuneClusters);
        Assert.True(detuneClusters[0].OccurrenceCount >= 12,
            $"Expected 16 repeated detune bursts to collapse into 1 cluster with n >= 12, got n={detuneClusters[0].OccurrenceCount}");

        string ccf = Ccf1Formatter.Format(report);
        Assert.Contains("# CCF-1 | MODE=WAV", ccf);
        Assert.Contains("PITCH_DETUNE", ccf);
        Assert.Contains("\u2207_text", ccf);
        Assert.True(ccf.Length < 1800, $"Expected compact CCF-1 output (< 1800 chars), got {ccf.Length}");
    }

    [Fact]
    public void AudioJudgeCli_WavMode_CleanReturns0AndHarshPulseReturns2WithJson()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"cf_aj_s2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            const uint sr = 48_000;
            int len = (int)(sr * 2);

            // Clean 6 Hz symmetric vibrato WAV -> exit code 0
            var clean = new float[len];
            double p1 = 0.0;
            for (int i = 0; i < len; i++)
            {
                double t = i / (double)sr;
                double ct = 28.0 * Math.Sin(Math.Tau * 6.0 * t);
                double f = 440.0 * Math.Pow(2.0, ct / 1200.0);
                p1 += Math.Tau * f / sr;
                clean[i] = (float)(0.45 * Math.Sin(p1));
            }
            string cleanWav = Path.Combine(tmpDir, "clean_vib.wav");
            WriteFloatWav(cleanWav, clean, sr);

            var (rcClean, outClean, errClean) = RunTools("audio-judge", "wav", cleanWav);
            Assert.True(rcClean == 0, $"Expected exit code 0 for clean vibrato WAV, got {rcClean}. stderr={errClean}\nstdout={outClean}");
            Assert.Contains("# CCF-1 | MODE=WAV", outClean);
            Assert.Contains("STATUS: CLEAN", outClean);

            // Harsh unfiltered 8% narrow pulse at A5 -> HIGH severity HARSH_SHARPNESS -> exit code 2
            var harsh = new float[len];
            double p2 = 0.0;
            for (int i = 0; i < len; i++)
            {
                p2 += 880.0 / sr;
                p2 -= Math.Floor(p2);
                harsh[i] = p2 < 0.08 ? 0.45f : -0.04f;
            }
            string harshWav = Path.Combine(tmpDir, "harsh_pulse.wav");
            string harshJson = Path.Combine(tmpDir, "harsh_report.json");
            WriteFloatWav(harshWav, harsh, sr);

            var (rcHarsh, outHarsh, errHarsh) = RunTools("audio-judge", "wav", harshWav, "--json", harshJson);
            Assert.True(rcHarsh == 2, $"Expected exit code 2 for harsh pulse WAV, got {rcHarsh}. stderr={errHarsh}\nstdout={outHarsh}");
            Assert.Contains("HARSH_SHARPNESS", outHarsh);
            Assert.True(File.Exists(harshJson));
            string json = File.ReadAllText(harshJson);
            Assert.Contains("HarshSharpness", json);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Ccf1Formatter_CapsTop10ClustersByDefaultAndShowsAllWithFlag()
    {
        var clusters = Enumerable.Range(1, 14).Select(i => new DefectCluster
        {
            StableKey = $"k{i}",
            FactorCode = DiagFactorCode.PitchDetune,
            Severity = i <= 2 ? DiagSeverity.High : DiagSeverity.Med,
            FaultDomain = DiagFaultDomain.SidFontPatchDesign,
            TargetVoice = i % 3,
            AntagonistVoice = -1,
            ChipIdx = 0,
            TargetPresetId = (ushort)i,
            AntagonistPresetId = 0,
            CulpritLabel = $"SID0.V{i % 3} [Inst{i}]",
            OccurrenceCount = 1,
            TotalSpanSec = 0.5,
            AffectedActivePct = 5.0,
            PeakValue = 25.0f,
            MedianValue = 25.0f,
            ThresholdValue = 18.0f,
            FreqLoHz = 440.0f,
            FreqHiHz = 440.0f,
            TopExemplars =
            [
                new DefectExemplar { StartSec = i, EndSec = i + 0.5, PeakSec = i + 0.25, Value = 25.0f, FreqLoHz = 440, FreqHiHz = 440 }
            ],
            TextGradHint = "Adjust pitch.",
        }).ToList();

        var report = new AudioJudgeReport
        {
            Mode = "SNG",
            SourceName = "cap_test.sng",
            SampleRate = 48_000,
            DurationSec = 10.0,
            ActiveStartSec = 0.0,
            ActiveEndSec = 10.0,
            LufsRaw = -16.0f,
            TruePeakDbtp = -1.5f,
            DcOffset = 0.0f,
            SubRumbleDb = -80.0f,
            ClippedSamples = 0,
            Clusters = clusters,
        };

        string capped = Ccf1Formatter.Format(report, includeAll: false);
        Assert.Contains("[CLU-10]", capped);
        Assert.DoesNotContain("[CLU-11]", capped);
        Assert.Contains("+4 lower-priority clusters omitted (use --all)", capped);

        string full = Ccf1Formatter.Format(report, includeAll: true);
        Assert.Contains("[CLU-14]", full);
        Assert.DoesNotContain("omitted", full);
    }

    [Fact]
    public void AnalyzeSng_DetectsInterVoiceMinorSecondClash()
    {
        int totalRows = 25;
        var tables = new SongTables();
        tables.WtL.Add(0x21); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);

        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "Saw", Ad = 0x08, Sr = 0xF0, GateTimer = 0x02, FirstWave = 0x09, WtPtr = 1 },
        };

        var expanded = new TrackerRow[3][];
        var orders = new List<byte[]>(3);
        for (int ch = 0; ch < 3; ch++)
        {
            expanded[ch] = Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToArray();
            orders.Add([0x00, 0xFF, 0x00]);
        }
        expanded[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 }; // C4
        expanded[1][12] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 49), Inst = 1 }; // C#4
        expanded[1][17] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var sng = new ParsedSngSong
        {
            Title = "ClashTest",
            Author = "Test",
            Copyright = "2026",
            NumSids = 1,
            DetectedMultispeed = 1,
            IsNtsc = false,
            InitialTempoTicks = 6,
            Instruments = insts,
            Tables = tables,
            Patterns = [Enumerable.Range(0, totalRows).Select(_ => TrackerRow.Empty).ToList()],
            ChannelOrders = orders,
            ChannelLoopOrderIndices = [-1, -1, -1],
            ExpandedRows = expanded,
            TotalRows = totalRows,
            SecPerRow = 6.0 / 50.0,
            EstimatedBpm = 125.0,
            BarRows = 16,
        };

        var report = AudioJudgeAnalyzer.AnalyzeSng(sng, new DiagnosticCaptureOptions
        {
            SampleRate = 48_000,
            ChipModels = [SidChipModel.Mos8580],
            LoopWrapMs = 0,
        });

        Assert.Contains(report.Clusters, c => c.FactorCode == DiagFactorCode.DissonantClashInter);
        string ccf = Ccf1Formatter.Format(report);
        Assert.Contains("DISSONANT_CLASH_INTER", ccf);
    }
}
