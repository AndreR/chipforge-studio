using ChipForge.Core;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.Autotune;
using ChipForge.Core.MixOptimization;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class VerifierComboArpeggioTests : IDisposable
{
    private readonly string _tempDir;

    public VerifierComboArpeggioTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_VCA_{Guid.NewGuid():N}");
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

    private static byte[] BuildSyntheticPianoMidiBytes()
    {
        var t0 = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08, // 4/4
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,       // 120 BPM
            0x00, 0xC0, 0x00,                                // Program 0
            0x00, 0x90, 60, 100,
            0x83, 0x60, 0x80, 60, 64,
            0x00, 0x90, 64, 96,
            0x83, 0x60, 0x80, 64, 64,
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

    [Fact]
    public void SidAudioVerifier_FormatSummary_And_NullMissingGuards()
    {
        var passReport = new SidAudioAuditReport
        {
            Passed = true,
            SpectralDrift = 0.0425,
            MaxSectionDeviationDb = 1.7,
            MedianRmsDb = -16.4,
            ClippedSamples = 0,
            SilenceDropCount = 0,
        };
        string passSummary = SidAudioVerifier.FormatSummary(passReport);
        Assert.Equal("PASS | spectral drift 0.0425 | section loudness deviation 1.7 dB | median RMS -16.4 dB | clipped samples 0 | silence drops 0", passSummary);

        var failReport = new SidAudioAuditReport
        {
            Passed = false,
            SpectralDrift = null,
            MaxSectionDeviationDb = 6.5,
            MedianRmsDb = -21.0,
            ClippedSamples = 12,
            SilenceDropCount = 2,
        };
        string failSummary = SidAudioVerifier.FormatSummary(failReport);
        Assert.Equal("FAIL | spectral drift n/a | section loudness deviation 6.5 dB | median RMS -21.0 dB | clipped samples 12 | silence drops 2", failSummary);

        // Missing SNG throws FileNotFoundException
        Assert.Throws<FileNotFoundException>(() => SidAudioVerifier.VerifySngFile(""));
        Assert.Throws<FileNotFoundException>(() => SidAudioVerifier.VerifySngFile(Path.Combine(_tempDir, "missing.sng")));

        // VerifyConversionResult returns null when any required file is missing
        string existingFile = Path.Combine(_tempDir, "stub.mid");
        File.WriteAllBytes(existingFile, [1, 2, 3]);
        var dummyRes = new ConversionResult { SngPath = Path.Combine(_tempDir, "missing.sng") };

        Assert.Null(SidAudioVerifier.VerifyConversionResult(new ConversionOptions { MidiPath = "", SoundFontPath = existingFile }, dummyRes));
        Assert.Null(SidAudioVerifier.VerifyConversionResult(new ConversionOptions { MidiPath = existingFile, SoundFontPath = null }, dummyRes));
        Assert.Null(SidAudioVerifier.VerifyConversionResult(new ConversionOptions { MidiPath = existingFile, SoundFontPath = existingFile }, dummyRes));
    }

    [Fact]
    public void SidAudioVerifier_VerifySngFile_And_VerifyConversionResult_AuditRealConversion()
    {
        Assert.True(NativeDsp.IsAvailable(), "NativeDsp must be available for SidAudioVerifier tests.");

        using var sf2 = new TestSf2FixtureWrapper([0]);
        string midiPath = Path.Combine(_tempDir, "verify_piano.mid");
        string sngPath = Path.Combine(_tempDir, "verify_piano.sng");
        File.WriteAllBytes(midiPath, BuildSyntheticPianoMidiBytes());

        var opts = new ConversionOptions
        {
            MidiPath = midiPath,
            SngPath = sngPath,
            SoundFontPath = sf2.Path,
            Autotune = false,
            Accompany = AccompanimentMode.Off,
            Strophes = 1,
        };
        ConversionResult convRes = new ConversionPipeline().Convert(opts, ct: TestContext.Current.CancellationToken);

        SidAudioAuditReport? convAudit = SidAudioVerifier.VerifyConversionResult(opts, convRes);
        Assert.NotNull(convAudit);
        Assert.True(convAudit!.DurationSec > 0.2);
        Assert.NotNull(convAudit.SpectralDrift);
        Assert.NotNull(convAudit.JudgeReport);

        string sidWav = Path.Combine(_tempDir, "sid_out.wav");
        SidAudioAuditReport sngOnlyAudit = SidAudioVerifier.VerifySngFile(
            convRes.SngPath,
            sidModel: "8580",
            sidWavExportPath: sidWav);
        Assert.True(File.Exists(sidWav));
        Assert.Null(sngOnlyAudit.SpectralDrift);
        Assert.True(sngOnlyAudit.DurationSec > 0.2);
    }

    [Fact]
    public void BuildSongLocalComboInstrument_EnforcesGuards_AndSupportsDirectSidFontExportAndSecPerRowClamping()
    {
        var build = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var emitter = new TableEmitter(build.Tables);
        var validSuggestion = new ComboInstrumentSuggestion
        {
            SuggestionId = "combo:0+48",
            TrackIndices = [0, 1],
            GmPrograms = [0, 48],
            Label = "PianoStrings",
        };
        var melodicEvents = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 4, Pitch = 60, Vel = 100, Dyn = 0.9, Prog = 0 },
            new() { Id = 2, Trk = 1, R0 = 0, R1 = 4, Pitch = 67, Vel = 90, Dyn = 0.85, Prog = 48 },
        };

        // Null guards
        Assert.Throws<ArgumentNullException>(() =>
            ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(null!, melodicEvents, build.Instruments, build.Tables, emitter, null, "8580", 1));
        Assert.Throws<ArgumentNullException>(() =>
            ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(validSuggestion, null!, build.Instruments, build.Tables, emitter, null, "8580", 1));
        Assert.Throws<ArgumentNullException>(() =>
            ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(validSuggestion, melodicEvents, null!, build.Tables, emitter, null, "8580", 1));
        Assert.Throws<ArgumentNullException>(() =>
            ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(validSuggestion, melodicEvents, build.Instruments, null!, emitter, null, "8580", 1));
        Assert.Throws<ArgumentNullException>(() =>
            ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(validSuggestion, melodicEvents, build.Instruments, build.Tables, null!, null, "8580", 1));

        // Empty track indices -> null
        var emptyTrkSuggestion = validSuggestion with { TrackIndices = [] };
        Assert.Null(ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(
            emptyTrkSuggestion, melodicEvents, build.Instruments, build.Tables, emitter, null, "8580", 1));

        // Drum-only / non-matching tracks -> null
        var drumOnlyEvents = new List<QuantizedEvent>
        {
            new() { Id = 10, Trk = 0, R0 = 0, R1 = 2, Pitch = 36, Prog = 0, IsDrum = true },
            new() { Id = 11, Trk = 5, R0 = 0, R1 = 2, Pitch = 60, Prog = 0 },
        };
        Assert.Null(ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(
            validSuggestion, drumOnlyEvents, build.Instruments, build.Tables, emitter, null, "8580", 1));

        // Direct export from matched SidFontStack combo entry without requiring an SF2 file
        var g = new NativeSidGenome
        {
            Ad = 0x15,
            Sr = 0xA6,
            GateTimer = 2,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 1,
            WtLoop = -1,
            MaxGateSec = 0.5f,
            DurRows = 4,
        };
        unsafe
        {
            g.WtWave[0] = 0x41;
            g.WtNote[0] = 0x00;
        }
        var comboEntry = new SidFontEntry
        {
            Id = "combo:000+048",
            Name = "Piano+Strings",
            Category = "Combo",
            ComboLayers =
            [
                new SidFontComboLayer { Program = 0, Gain = 1.0f },
                new SidFontComboLayer { Program = 48, Gain = 0.9f },
            ],
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "short",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = SidFontTierKinds.Dry1v,
                            Voices = 1,
                            Chips = ["8580"],
                            Loss = 0.30f,
                            Layers = [SidFontLayer.FromNative(in g, default, "8580")],
                        }
                    ],
                }
            ],
        };
        var sfStack = new SidFontStack([
            new SidFontFile
            {
                Manifest = new SidFontManifest { Id = "combo_test", PrimaryChip = "8580", Multispeed = 1 },
                Bank = new SidFontBank { Entries = [comboEntry] },
            }
        ]);

        BuiltComboInstrument? directBuilt = ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(
            validSuggestion with { SuggestionId = "combo:0+48|sidfont:combo:000+048" },
            melodicEvents,
            secPerRow: 0.0, // tests clamping to 0.002 without NaN/div-by-zero
            build.Instruments,
            build.Tables,
            emitter,
            sf2Path: null,
            sidModel: "8580",
            multispeed: 1,
            effort: AutotuneEffort.Fast,
            sidFontStack: sfStack);

        Assert.NotNull(directBuilt);
        Assert.True(directBuilt!.Instrument.IsSongLocalCombo);
        Assert.Equal("PianoStrings", directBuilt.Instrument.Name);

        // SF2-backed optimization path with secPerRow clamped on high end
        Assert.True(NativeDsp.IsAvailable(), "NativeDsp must be available for SF2 combo synthesis.");
        using var sf2 = new TestSf2FixtureWrapper([0, 48]);
        BuiltComboInstrument? sf2Built = ComboSuggestionAnalyzer.BuildSongLocalComboInstrument(
            validSuggestion,
            melodicEvents,
            secPerRow: 5.0, // clamped to 1.0
            build.Instruments,
            build.Tables,
            emitter,
            sf2Path: sf2.Path,
            sidModel: "8580",
            multispeed: 1,
            effort: AutotuneEffort.Fast);

        Assert.NotNull(sf2Built);
        Assert.True(sf2Built!.Instrument.IsSongLocalCombo);
        Assert.True(float.IsFinite(sf2Built.BestLoss));
    }

    [Fact]
    public void ArpeggioStyle_HandlesSuitabilityEmptyDrumOnlyTriadPatternBassClampingAndPickups()
    {
        var style = new ArpeggioStyle();
        Assert.Equal("arpeggio", style.Id);
        Assert.Throws<ArgumentNullException>(() => style.Generate(null!));

        var emptyCtx = new AccompanimentContext
        {
            Events = [],
            TotalRows = 16,
            Division = 480,
            Grid = 120,
            MidiPath = "synthetic.mid",
            Metadata = new MidiMetadata(),
            NumSids = 1,
            Force = true,
        };
        Assert.Equal(0.0, style.ScoreSuitability(emptyCtx));
        AccompanimentResult emptyRes = style.Generate(emptyCtx);
        Assert.Equal("arpeggio", emptyRes.ResolvedStyleId);
        Assert.Empty(emptyRes.Events);

        // Drum-only input preserves drum events without adding bass or arpeggio
        int percProg = GmPrograms.AllPercProgs.First();
        var drumCtx = new AccompanimentContext
        {
            Events = [new QuantizedEvent { Id = 1, R0 = 0, R1 = 2, Pitch = 36, Prog = percProg, Trk = 9 }],
            TotalRows = 16,
            Division = 480,
            Grid = 120,
            MidiPath = "drums.mid",
            Metadata = new MidiMetadata(),
            NumSids = 1,
            Force = true,
        };
        AccompanimentResult drumRes = style.Generate(drumCtx);
        Assert.Single(drumRes.Events);
        Assert.False(drumRes.Events[0].IsAccompaniment);

        // 1-bar 4/4 C-major melody (C5..E5) -> verifies triad [0,1,2,1], accent velocities, and bass clamping
        var melEvents = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 4, RawStk = 0, RawEnd = 480, Pitch = 72, Prog = 0, Dyn = 0.9 },
            new() { Id = 2, Trk = 0, R0 = 4, R1 = 8, RawStk = 480, RawEnd = 960, Pitch = 74, Prog = 0, Dyn = 0.9 },
            new() { Id = 3, Trk = 0, R0 = 8, R1 = 12, RawStk = 960, RawEnd = 1440, Pitch = 76, Prog = 0, Dyn = 0.9 },
            new() { Id = 4, Trk = 0, R0 = 12, R1 = 16, RawStk = 1440, RawEnd = 1920, Pitch = 72, Prog = 0, Dyn = 0.9 },
        };
        var melCtx = new AccompanimentContext
        {
            Events = melEvents,
            TotalRows = 16,
            Division = 480,
            Grid = 120,
            MidiPath = "mel.mid",
            Metadata = new MidiMetadata { TimeSig = (4, 4), MinTick = 0 },
            NumSids = 1,
            Force = false,
        };
        Assert.Equal(0.0, style.ScoreSuitability(melCtx));

        AccompanimentResult melRes = style.Generate(melCtx);
        var bass = melRes.Events.Where(e => e.IsAccompaniment && e.Prog == 32).ToList();
        var arps = melRes.Events.Where(e => e.IsAccompaniment && e.Prog == 24).OrderBy(e => e.R0).ToList();

        Assert.Single(bass);
        Assert.InRange(bass[0].Pitch, 40, 60); // strictly below minMelPitch=72 (72 - 12 = 60)
        Assert.Equal(8, arps.Count); // 16 rows / arpStep(2) = 8 steps
        // Broken-chord pattern [0, 1, 2, 1]
        Assert.True(arps[0].Pitch < arps[1].Pitch && arps[1].Pitch < arps[2].Pitch);
        Assert.Equal(arps[1].Pitch, arps[3].Pitch);
        Assert.Equal(74, arps[0].Vel);
        Assert.Equal(66, arps[1].Vel);

        // Low-melody bass clamping (minMelPitch = 44 -> Math.Max(40, 44 - 12) = 40, so bass clamps down to <= 40)
        var lowMelCtx = new AccompanimentContext
        {
            Events = [new QuantizedEvent { Id = 1, Trk = 0, R0 = 0, R1 = 16, RawStk = 0, RawEnd = 1920, Pitch = 44, Prog = 0, Dyn = 0.9 }],
            TotalRows = 16,
            Division = 480,
            Grid = 120,
            MidiPath = "low.mid",
            Metadata = new MidiMetadata { TimeSig = (4, 4), MinTick = 0 },
            NumSids = 1,
            Force = false,
        };
        var lowBass = style.Generate(lowMelCtx).Events.Where(e => e.IsAccompaniment && e.Prog == 32).ToList();
        Assert.Single(lowBass);
        Assert.InRange(lowBass[0].Pitch, 28, 40);

        // Pickup-row skipping: 1-beat (4-row) pickup at tick 1440 (barTicks = 1920 -> cand = 4 rows), followed by bar downbeat at R0 = 4
        var pickupCtx = new AccompanimentContext
        {
            Events =
            [
                new QuantizedEvent { Id = 1, Trk = 0, R0 = 0, R1 = 4, RawStk = 1440, RawEnd = 1920, Pitch = 72, Prog = 0, Dyn = 0.9 },
                new QuantizedEvent { Id = 2, Trk = 0, R0 = 4, R1 = 20, RawStk = 1920, RawEnd = 3840, Pitch = 76, Prog = 0, Dyn = 0.9 },
            ],
            TotalRows = 20,
            Division = 480,
            Grid = 120,
            MidiPath = "pickup.mid",
            Metadata = new MidiMetadata { TimeSig = (4, 4), MinTick = 1440 },
            NumSids = 1,
            Force = false,
        };
        AccompanimentResult pickupRes = style.Generate(pickupCtx);
        var pickupAcc = pickupRes.Events.Where(e => e.IsAccompaniment).ToList();
        Assert.NotEmpty(pickupAcc);
        Assert.All(pickupAcc, e => Assert.True(e.R0 >= 4, $"Expected accompaniment to skip 4-row pickup, found R0={e.R0}"));
    }

    private sealed class TestSf2FixtureWrapper : IDisposable
    {
        private readonly TestSf2Fixture _inner;
        public string Path => _inner.Path;
        public TestSf2FixtureWrapper(int[] progs) => _inner = TestSf2Fixture.ResolveOrCreate(progs);
        public void Dispose() => _inner.Dispose();
    }
}
