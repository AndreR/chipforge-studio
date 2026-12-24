using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ChipForge.Core;
using ChipForge.Core.Diagnostics;
using Xunit;

namespace ChipForge.Tests;

public sealed class AudioJudgeStage4Tests
{
    private static void WriteFloatWav(string path, float[] samples, uint sr)
    {
        int dataBytes = samples.Length * 4;
        var buf = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(buf.AsSpan(8, 4));
        "fmt "u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20, 2), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), sr);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), sr * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(34, 2), 32);
        "data"u8.CopyTo(buf.AsSpan(36, 4));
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

    private static byte[] BuildMinimalPsidV2(ushort freqWord, byte ctrl, byte ad, byte sr, byte vol)
    {
        // Load at $1000:
        // init ($1000): LDA #lo; STA $D400; LDA #hi; STA $D401; LDA #ad; STA $D405; LDA #sr; STA $D406;
        //               LDA #vol; STA $D418; LDA #ctrl; STA $D404; RTS
        // play ($101F): RTS
        var code = new byte[]
        {
            0xA9, (byte)(freqWord & 0xFF), 0x8D, 0x00, 0xD4,
            0xA9, (byte)(freqWord >> 8),   0x8D, 0x01, 0xD4,
            0xA9, ad,                      0x8D, 0x05, 0xD4,
            0xA9, sr,                      0x8D, 0x06, 0xD4,
            0xA9, vol,                     0x8D, 0x18, 0xD4,
            0xA9, ctrl,                    0x8D, 0x04, 0xD4,
            0x60, // RTS (init end, offset 30 -> $101E)
            0x60, // RTS (play entry, offset 31 -> $101F)
        };
        var psid = new byte[0x7C + code.Length];
        "PSID"u8.CopyTo(psid.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(4, 2), 2);       // version 2
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(6, 2), 0x7C);    // dataOffset
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(8, 2), 0x1000);  // loadAddr
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(10, 2), 0x1000); // initAddr
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(12, 2), 0x101F); // playAddr
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(14, 2), 1);      // songs
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(16, 2), 1);      // startSong
        BinaryPrimitives.WriteUInt16BigEndian(psid.AsSpan(0x76, 2), 0x0024); // PAL + MOS8580
        Buffer.BlockCopy(code, 0, psid, 0x7C, code.Length);
        return psid;
    }

    private static string BuildMinimalDetunedSng(string path)
    {
        var tables = new SongTables();
        tables.WtL.Add(0x11); tables.WtR.Add(0x00);
        tables.WtL.Add(0xFF); tables.WtR.Add(0x00);

        var inst = new InstrumentDef
        {
            Id = 1,
            Name = "Tri",
            Ad = 0x09,
            Sr = 0xA9,
            FirstWave = 0x09,
            GateTimer = 0x02,
            WtPtr = 1,
        };

        var pat = Enumerable.Range(0, 16).Select(_ => TrackerRow.Empty).ToList();
        pat[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 45), Inst = 1 };
        byte[][] orders = [[0, 0xFF, 0], [0xFF, 0], [0xFF, 0]];
        byte[] bytes = DualSid.SerializeMultiSubtuneSng(
            "Stage4Cal", "Test", "2026",
            [inst], [pat], [orders], tables,
            numSids: 1, sidModel: "8580", multispeed: 1, isNtsc: false);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Stage4FfiStruct_NativeTimeSliceFrameMatches256Bytes()
    {
        Assert.Equal(256, Marshal.SizeOf<NativeTimeSliceFrame>());
    }

    [Fact]
    public void Kaiser127Fir_Attenuates15kHzOver70dB_AndPreserves1kHzPassband()
    {
        const uint sr = 48_000;
        const int n = 48_000;
        var pass = new float[n];
        var stop = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)sr;
            pass[i] = 0.5f * (float)Math.Sin(2.0 * Math.PI * 1000.0 * t);
            stop[i] = 0.5f * (float)Math.Sin(2.0 * Math.PI * 15000.0 * t);
        }

        float[] pass24 = AudioJudgeSliceService.DownsampleTo24kKaiser127(pass, sr);
        float[] stop24 = AudioJudgeSliceService.DownsampleTo24kKaiser127(stop, sr);

        static double Rms(float[] buf, int start, int end)
        {
            double sum = 0;
            for (int i = start; i < end; i++) sum += buf[i] * (double)buf[i];
            return Math.Sqrt(sum / Math.Max(1, end - start));
        }

        double inRms = 0.5 / Math.Sqrt(2.0);
        double passDb = 20.0 * Math.Log10(Rms(pass24, 2000, pass24.Length - 2000) / inRms);
        double stopDb = 20.0 * Math.Log10(Math.Max(1e-9, Rms(stop24, 2000, stop24.Length - 2000)) / inRms);

        Assert.InRange(passDb, -0.05, 0.05);
        Assert.True(stopDb < -70.0, $"Expected 15 kHz stopband attenuation < -70 dB, got {stopDb:F2} dB");
    }

    [Fact]
    public void SliceProbe_WritesValid768x384PngAnd24kWav_WithDeltaCompression()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_aj4_slc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string wavPath = Path.Combine(tmp, "tone.wav");
            string probeDir = Path.Combine(tmp, "probe");
            const uint sr = 48_000;
            var samples = new float[sr * 3];
            double phase = 0.0;
            for (int i = 0; i < samples.Length; i++)
            {
                double t = i / (double)sr;
                double f = (t >= 1.0 && t < 2.0) ? 440.0 * Math.Pow(2.0, 26.0 / 1200.0) : 440.0;
                phase = (phase + f / sr) % 1.0;
                samples[i] = 0.4f * (float)Math.Sin(2.0 * Math.PI * phase);
            }
            WriteFloatWav(wavPath, samples, sr);

            var (ec, stdout, stderr) = RunTools(
                "audio-judge", "slice", wavPath,
                "--at", "0.5..2.5",
                "--probe", probeDir,
                "--tag", "detune_test");

            Assert.Equal(0, ec);
            Assert.True(string.IsNullOrEmpty(stderr), stderr);
            Assert.Contains("# CCF-1 SLICE", stdout);
            Assert.Contains("steady frames", stdout);
            Assert.Contains("# PROBE_PNG:", stdout);
            Assert.Contains("# PROBE_WAV:", stdout);
            Assert.True(stdout.Length < 1400, $"Expected compact delta-compressed slice (<350 tokens / <1400 chars), got {stdout.Length} chars:\n{stdout}");

            string pngPath = Path.Combine(probeDir, "strip_detune_test.png");
            string outWav = Path.Combine(probeDir, "ab_detune_test.wav");
            Assert.True(File.Exists(pngPath));
            Assert.True(File.Exists(outWav));

            byte[] png = File.ReadAllBytes(pngPath);
            Assert.True(png.Length > 2000, $"PNG suspiciously small: {png.Length} bytes");
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
            int w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
            int h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
            Assert.Equal(768, w);
            Assert.Equal(384, h);

            byte[] wav = File.ReadAllBytes(outWav);
            Assert.Equal(24_000u, BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24, 4)));
            Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
            Assert.Equal((ushort)16, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34, 2)));
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void MomentumStore_MatchesCanonicalKey_AcrossRankShifts()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_aj4_mom_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            string jsonl = Path.Combine(tmp, "judge_momentum.jsonl");
            DefectCluster MakeClu(DiagFactorCode code, int voice, double spanSec) => new()
            {
                StableKey = $"{code}|SidFontPatchDesign|V{voice}:P1|A-1:P0",
                FactorCode = code,
                Severity = DiagSeverity.High,
                FaultDomain = DiagFaultDomain.SidFontPatchDesign,
                TargetVoice = voice,
                AntagonistVoice = -1,
                ChipIdx = 0,
                TargetPresetId = 1,
                AntagonistPresetId = 0,
                CulpritLabel = $"SID0.V{voice}",
                OccurrenceCount = 1,
                TotalSpanSec = spanSec,
                AffectedActivePct = 20.0,
                PeakValue = 2.6f,
                MedianValue = 2.5f,
                ThresholdValue = 2.4f,
                FreqLoHz = 2500f,
                FreqHiHz = 4000f,
                TopExemplars = [],
                TextGradHint = "hint",
            };

            AudioJudgeReport MakeRep(params DefectCluster[] clusters) => new()
            {
                Mode = "SNG",
                SourceName = "song.sng",
                SampleRate = 48_000,
                DurationSec = 4.0,
                ActiveStartSec = 0.0,
                ActiveEndSec = 4.0,
                LufsRaw = -16.0f,
                TruePeakDbtp = -3.0f,
                DcOffset = 0.0f,
                SubRumbleDb = -80.0f,
                ClippedSamples = 0,
                Clusters = clusters,
            };

            var c1 = MakeClu(DiagFactorCode.PitchDetune, 0, 2.0);
            var c2 = MakeClu(DiagFactorCode.HarshSharpness, 1, 1.0);
            var before = AudioJudgeSnapshot.FromSingle(MakeRep(c1, c2)); // c2 is rank [CLU-2]
            var after = AudioJudgeSnapshot.FromSingle(MakeRep(MakeClu(DiagFactorCode.HarshSharpness, 1, 0.7))); // c1 resolved; c2 shifts to rank [CLU-1]

            var diff = AudioJudgeDiffer.Compare(before, after);
            AudioJudgeMomentumStore.AppendFromDiff(jsonl, diff, before, after, "widened PW to 0x0600");

            string c2Key = AudioJudgeMomentumStore.BuildCanonicalKey("song.sng", c2);
            var lines = AudioJudgeMomentumStore.FormatMomentumLines(jsonl, "song.sng", [c2Key]);
            Assert.Single(lines);
            Assert.Contains(c2Key, lines[0]);
            Assert.Contains("widened PW to 0x0600", lines[0]);
            Assert.Contains("Improved", lines[0]);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Annotations_ApprovedStyleExits0_AndUserReportedDefectExits2()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_aj4_ann_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            // Clean +42 ct detuned A4 sine -> triggers ONLY PITCH_DETUNE SEV=HIGH (exit 2)
            string wavPath = Path.Combine(tmp, "detuned_lead.wav");
            const uint sr = 48_000;
            var samples = new float[sr * 2];
            double freq = 440.0 * Math.Pow(2.0, 42.0 / 1200.0);
            int fade = (int)(sr * 0.02);
            for (int i = 0; i < samples.Length; i++)
            {
                float env = 1.0f;
                if (i < fade) env = i / (float)fade;
                else if (i >= samples.Length - fade) env = (samples.Length - 1 - i) / (float)fade;
                samples[i] = env * 0.4f * (float)Math.Sin(2.0 * Math.PI * freq * i / sr);
            }
            WriteFloatWav(wavPath, samples, sr);

            var (ecBase, outBase, _) = RunTools("audio-judge", "wav", wavPath);
            Assert.Equal(2, ecBase);
            Assert.Contains("PITCH_DETUNE", outBase);

            // Sidecar APPROVED_STYLE suppresses intentional detuned texture -> exit 0
            string sidecar = AudioJudgeAnnotationsFile.DefaultSidecarPath(wavPath);
            new AudioJudgeAnnotationsFile
            {
                Annotations =
                [
                    new AudioJudgeAnnotation
                    {
                        Kind = AnnotationKind.ApprovedStyle,
                        StartSec = 0.0,
                        EndSec = 2.0,
                        FactorCode = "PITCH_DETUNE",
                        Note = "Intentional sharp tape detune",
                    },
                ]
            }.Save(sidecar);

            var (ecApp, outApp, _) = RunTools("audio-judge", "wav", wavPath);
            Assert.Equal(0, ecApp);
            Assert.Contains("# APPROVED_STYLE: 1 span(s) marked intentional", outApp);
            Assert.DoesNotContain("PITCH_DETUNE", outApp);

            // Clean sine with USER_REPORTED_DEFECT -> exit 2
            string cleanWav = Path.Combine(tmp, "clean.wav");
            var sine = new float[sr * 2];
            for (int i = 0; i < sine.Length; i++)
                sine[i] = 0.4f * (float)Math.Sin(2.0 * Math.PI * 440.0 * i / sr);
            WriteFloatWav(cleanWav, sine, sr);
            new AudioJudgeAnnotationsFile
            {
                Annotations =
                [
                    new AudioJudgeAnnotation
                    {
                        Kind = AnnotationKind.UserReportedDefect,
                        StartSec = 0.5,
                        EndSec = 1.0,
                        Note = "Subtle buzz heard on monitors",
                    }
                ]
            }.Save(AudioJudgeAnnotationsFile.DefaultSidecarPath(cleanWav));

            var (ecUsr, outUsr, _) = RunTools("audio-judge", "wav", cleanWav);
            Assert.Equal(2, ecUsr);
            Assert.Contains("USER_REPORTED_DEFECT", outUsr);
            Assert.Contains("Subtle buzz heard on monitors", outUsr);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CalibrateHvsc_RunsOnSyntheticSidAndSngDirectory()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_aj4_cal_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            // PAL A4 (440 Hz) freq word ≈ 7382 ($1CD6), triangle gate on (0x11)
            File.WriteAllBytes(Path.Combine(tmp, "clean_tri.sid"), BuildMinimalPsidV2(0x1CD6, 0x11, 0x09, 0xA9, 0x0F));
            BuildMinimalDetunedSng(Path.Combine(tmp, "clean_tri.sng"));
            string outJson = Path.Combine(tmp, "cal.json");

            var (ec, stdout, stderr) = RunTools(
                "audio-judge", "calibrate-hvsc",
                "--dir", tmp,
                "--max-files", "5",
                "--seconds", "2",
                "--model", "8580",
                "--out", outJson);

            Assert.Equal(0, ec);
            Assert.True(string.IsNullOrEmpty(stderr), stderr);
            Assert.Contains("# CCF-1-CALIBRATE", stdout);
            Assert.Contains("FILES=2/2", stdout);
            Assert.True(File.Exists(outJson));
            string json = File.ReadAllText(outJson);
            Assert.Contains("sharpness_acum", json);
            Assert.Contains("poisoned_anchors", json);
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
    }
}
