using System.Buffers.Binary;
using System.Text;
using ChipForge.Core;
using ChipForge.Core.Audio2Sid;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class Audio2SidTests : IDisposable
{
    private readonly string _tempDir;

    public Audio2SidTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_Audio2SidTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup issues.
        }
    }

    [Fact]
    public void AudioRefMap_Load_DeserializesSnakeCase_ResolvesRelativePaths_AndNormalizesPeakTo085()
    {
        string refsDir = Path.Combine(_tempDir, "refs");
        Directory.CreateDirectory(refsDir);

        string pianoWavRel = Path.Combine("refs", "piano_c4.wav");
        string kickWavRel = Path.Combine("refs", "kick_36.wav");

        // Write quiet 16-bit PCM mono 48 kHz WAV (peak = 0.25) and hot 32-bit float mono 48 kHz WAV (peak = 1.20)
        WritePcm16MonoWav(Path.Combine(_tempDir, pianoWavRel), 48000, durationSec: 0.45f, freqHz: 261.63f, amplitude: 0.25f);
        WriteFloat32MonoWav(Path.Combine(_tempDir, kickWavRel), 48000, durationSec: 0.20f, freqHz: 75.0f, amplitude: 1.20f);

        string jsonPath = Path.Combine(_tempDir, "audio_refs.json");
        string json = """
            {
              "tempo_bpm": 124.5,
              "source_audio": "demo_song.mp3",
              "melodic": {
                "0": [
                  {
                    "wav_path": "refs/piano_c4.wav",
                    "midi_pitch": 60,
                    "gate_sec": 0.40,
                    "velocity_dyn": 0.88
                  }
                ]
              },
              "drums": {
                "36": {
                  "wav_path": "refs/kick_36.wav",
                  "midi_pitch": 36,
                  "gate_sec": 0.14,
                  "velocity_dyn": 0.95
                }
              }
            }
            """;
        File.WriteAllText(jsonPath, json);

        AudioRefMap map = AudioRefMap.Load(jsonPath);

        Assert.Equal(124.5f, map.TempoBpm);
        Assert.Equal("demo_song.mp3", map.SourceAudio);
        Assert.True(map.Melodic.TryGetValue(0, out var pianoList));
        Assert.Single(pianoList);

        AudioRefSnippet piano = pianoList[0];
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempDir, pianoWavRel)), piano.ResolvedWavPath);
        Assert.Equal(60, piano.MidiPitch);
        Assert.Equal(0.40f, piano.GateSec, 3);
        Assert.Equal(0.88f, piano.VelocityDyn, 3);
        Assert.Equal(48000, piano.SampleRate);
        Assert.NotNull(piano.Samples);
        Assert.Equal((int)(48000 * 0.45f), piano.Samples!.Length);

        float pianoPeak = piano.Samples.Max(Math.Abs);
        Assert.InRange(pianoPeak, 0.848f, 0.852f);

        float[]? resampled22k = piano.GetSamplesAtRate(22050);
        Assert.NotNull(resampled22k);
        Assert.InRange(resampled22k!.Length, 9800, 10050);
        Assert.InRange(resampled22k.Max(Math.Abs), 0.845f, 0.855f);

        Assert.True(map.Drums.TryGetValue(36, out var kick));
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempDir, kickWavRel)), kick.ResolvedWavPath);
        Assert.Equal(36, kick.MidiPitch);
        Assert.Equal(48000, kick.SampleRate);
        Assert.NotNull(kick.Samples);
        float kickPeak = kick.Samples!.Max(Math.Abs);
        Assert.InRange(kickPeak, 0.848f, 0.852f);
    }

    [Fact]
    public void ConversionPipeline_WithAudioRefMap_ConvertsSyntheticPianoMidiWithoutSf2_AndProducesAutotunedSng()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping end-to-end AudioRefMap autotune test.");

        string refsDir = Path.Combine(_tempDir, "stems");
        Directory.CreateDirectory(refsDir);
        string pianoWavPath = Path.Combine(refsDir, "piano_60.wav");
        WritePianoLikePcm16MonoWav(pianoWavPath, sampleRate: 48000, durationSec: 0.50f, freqHz: 261.63f);

        string refsJsonPath = Path.Combine(_tempDir, "audio_refs.json");
        File.WriteAllText(refsJsonPath, """
            {
              "tempo_bpm": 120.0,
              "source_audio": "synthetic_piano.wav",
              "melodic": {
                "0": [
                  {
                    "wav_path": "stems/piano_60.wav",
                    "midi_pitch": 60,
                    "gate_sec": 0.40,
                    "velocity_dyn": 0.85
                  }
                ]
              },
              "drums": {}
            }
            """);

        string midiPath = Path.Combine(_tempDir, "piano.mid");
        File.WriteAllBytes(midiPath, BuildSyntheticPianoMidi());

        string sngPath = Path.Combine(_tempDir, "piano_out.sng");
        var logs = new List<string>();
        var res = new ConversionPipeline().Convert(new ConversionOptions
        {
            MidiPath = midiPath,
            SngPath = sngPath,
            AudioRefMapPath = refsJsonPath,
            SoundFontPath = null,
            Autotune = false,
            AutotuneIterations = 35,
            Accompany = AccompanimentMode.Off,
            Strophes = 1,
            Layering = false,
        }, logs.Add, ct: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(res.SngPath));
        Assert.Contains(logs, l => l.Contains("AudioRefs=1m+0d", StringComparison.Ordinal));

        ParsedSngSong parsed = SngReader.ReadFile(res.SngPath);
        Assert.Contains(parsed.Instruments, ins => ins.Name.StartsWith("AT ", StringComparison.Ordinal));
        Assert.True(parsed.Patterns.Sum(p => p.Count(r => r.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)) >= 4);
    }

    [Fact]
    public void RustAutotuneHook_WithAudioRefMapAndSidFont_UsesAudioRefForCoveredAndSidFontFallbackForMissing()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping hybrid AudioRefMap + SidFont fallback test.");

        string pianoWavPath = Path.Combine(_tempDir, "piano_60.wav");
        WritePianoLikePcm16MonoWav(pianoWavPath, sampleRate: 48000, durationSec: 0.45f, freqHz: 261.63f);

        string refsJsonPath = Path.Combine(_tempDir, "audio_refs.json");
        File.WriteAllText(refsJsonPath, """
            {
              "melodic": {
                "0": [
                  {
                    "wav_path": "piano_60.wav",
                    "midi_pitch": 60,
                    "gate_sec": 0.35,
                    "velocity_dyn": 0.85
                  }
                ]
              },
              "drums": {}
            }
            """);
        var audioRefs = AudioRefMap.Load(refsJsonPath);

        // Build minimal SidFont pack containing only GM 48 (Strings), NOT GM 0 (Piano)
        var gStr = new NativeSidGenome
        {
            Ad = 0x49,
            Sr = 0xC6,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0500,
            RingModRatio = 1.498f,
            MaxGateSec = 0.8f,
            DurRows = 8,
        };
        unsafe
        {
            gStr.WtWave[0] = 0x21;
            gStr.WtNote[0] = 0x00;
        }
        var sfFile = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "test_strings", PrimaryChip = "8580", Multispeed = 1 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:048",
                        Name = "String Ensemble 1",
                        Category = SidFontCategories.ForGmProgram(48),
                        GmProgram = 48,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.25f,
                                        Layers = [SidFontLayer.FromNative(in gStr, default, "8580")],
                                    }
                                ],
                            }
                        ],
                    }
                ],
            },
        };
        var sfStack = new SidFontStack([sfFile]);

        var buildRes = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var evPiano = new QuantizedEvent { Id = 1, R0 = 0, R1 = 6, Pitch = 60, Prog = 0, Dyn = 0.85, Progs = [0] };
        var evStrings = new QuantizedEvent { Id = 2, R0 = 6, R1 = 14, Pitch = 64, Prog = 48, Dyn = 0.85, Progs = [48] };

        var req = new AutotuneRequest(
            [evPiano, evStrings],
            buildRes.Instruments,
            buildRes.Tables,
            buildRes.FxPtrs,
            new Dictionary<string, LoudnessProfileEntry>(),
            0.08,
            "8580",
            16,
            1,
            0.0,
            "auto",
            new HashSet<int>(),
            [],
            1,
            ["8580"],
            "orchestral",
            false,
            null,
            null,
            false);

        var hook = new RustAutotuneHook(
            soundFontPath: null,
            iterations: 30,
            seed: 1364,
            sidFontStack: sfStack,
            audioRefMap: audioRefs);
        AutotuneResult res = hook.AutotuneSongInstruments(req);

        Assert.True(res.InstMap.TryGetValue((null, "0", null, null, null), out int pianoInstId));
        Assert.StartsWith("AT ", buildRes.Instruments[pianoInstId - 1].Name, StringComparison.Ordinal);

        Assert.NotNull(res.EventInstMap);
        Assert.True(res.EventInstMap!.TryGetValue(evStrings.Id, out int strInstId));
        Assert.StartsWith("SF ", buildRes.Instruments[strInstId - 1].Name, StringComparison.Ordinal);
    }

    private static void WritePcm16MonoWav(string path, int sampleRate, float durationSec, float freqHz, float amplitude)
    {
        int n = Math.Max(1, (int)(sampleRate * durationSec));
        int dataBytes = n * 2;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: false);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        Span<byte> buf = stackalloc byte[2];
        for (int i = 0; i < n; i++)
        {
            double s = amplitude * Math.Sin(2.0 * Math.PI * freqHz * i / sampleRate);
            short pcm = (short)Math.Round(Math.Clamp(s, -1.0, 1.0) * 32767.0);
            BinaryPrimitives.WriteInt16LittleEndian(buf, pcm);
            fs.Write(buf);
        }
    }

    private static void WritePianoLikePcm16MonoWav(string path, int sampleRate, float durationSec, float freqHz)
    {
        int n = Math.Max(1, (int)(sampleRate * durationSec));
        int dataBytes = n * 2;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: false);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        Span<byte> buf = stackalloc byte[2];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)sampleRate;
            double env = Math.Min(1.0, t / 0.006) * Math.Exp(-t * 5.0);
            double sig = 0.65 * Math.Sin(2.0 * Math.PI * freqHz * t)
                       + 0.25 * Math.Sin(2.0 * Math.PI * 2.0 * freqHz * t)
                       + 0.10 * Math.Sin(2.0 * Math.PI * 3.0 * freqHz * t);
            short pcm = (short)Math.Round(Math.Clamp(0.8 * env * sig, -1.0, 1.0) * 32767.0);
            BinaryPrimitives.WriteInt16LittleEndian(buf, pcm);
            fs.Write(buf);
        }
    }

    private static void WriteFloat32MonoWav(string path, int sampleRate, float durationSec, float freqHz, float amplitude)
    {
        int n = Math.Max(1, (int)(sampleRate * durationSec));
        int dataBytes = n * 4;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: false);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)3); // IEEE Float
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 4);
        bw.Write((short)4);
        bw.Write((short)32);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        Span<byte> buf = stackalloc byte[4];
        for (int i = 0; i < n; i++)
        {
            double t = i / (double)sampleRate;
            float s = (float)(amplitude * Math.Exp(-t * 14.0) * Math.Sin(2.0 * Math.PI * freqHz * t));
            BinaryPrimitives.WriteSingleLittleEndian(buf, s);
            fs.Write(buf);
        }
    }

    private static byte[] BuildSyntheticPianoMidi()
    {
        var t0 = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08, // 4/4
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,       // 120 BPM
            0x00, 0xC0, 0x00,                                // Program 0 (Acoustic Grand Piano)
            // C4 (60)
            0x00, 0x90, 60, 100,
            0x83, 0x60, 0x80, 60, 64,
            // E4 (64)
            0x00, 0x90, 64, 96,
            0x83, 0x60, 0x80, 64, 64,
            // G4 (67)
            0x00, 0x90, 67, 102,
            0x83, 0x60, 0x80, 67, 64,
            // C5 (72)
            0x00, 0x90, 72, 108,
            0x83, 0x60, 0x80, 72, 64,
            0x00, 0xFF, 0x2F, 0x00,
        };

        var midi = new List<byte>();
        midi.AddRange("MThd"u8);
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x01, 0x01, 0xE0]);
        midi.AddRange("MTrk"u8);
        int len = t0.Count;
        midi.Add((byte)((len >> 24) & 0xFF));
        midi.Add((byte)((len >> 16) & 0xFF));
        midi.Add((byte)((len >> 8) & 0xFF));
        midi.Add((byte)(len & 0xFF));
        midi.AddRange(t0);
        return midi.ToArray();
    }
}
