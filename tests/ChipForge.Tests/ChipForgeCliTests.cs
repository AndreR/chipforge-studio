using ChipForge.Core;
using ChipForge.Core.SidFont;
using CliProgram = ChipForge.Cli.Program;

namespace ChipForge.Tests;

public sealed class ChipForgeCliTests : IDisposable
{
    private readonly string _tempDir;

    public ChipForgeCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_CliTests_{Guid.NewGuid():N}");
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

    private static byte[] BuildSyntheticPianoMidi()
    {
        var t0 = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08, // 4/4
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,       // 120 BPM
            0x00, 0xC0, 0x00,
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
    public void Main_HelpEmptyAndErrorPaths_ReturnExpectedExitCodes()
    {
        Assert.Equal(1, CliProgram.Main([]));
        Assert.Equal(0, CliProgram.Main(["--help"]));
        Assert.Equal(0, CliProgram.Main(["-h"]));

        // Parse errors
        Assert.Equal(1, CliProgram.Main(["--unknown-flag"]));
        Assert.Equal(1, CliProgram.Main(["--output"]));
        Assert.Equal(1, CliProgram.Main(["--tempo", "not_an_int"]));

        // Missing MIDI path / non-existent MIDI / non-existent batch directory
        Assert.Equal(1, CliProgram.Main(["--sid-model", "8580"]));
        Assert.Equal(1, CliProgram.Main([Path.Combine(_tempDir, "missing.mid")]));
        Assert.Equal(1, CliProgram.Main(["--dir", Path.Combine(_tempDir, "missing_dir")]));
    }

    [Fact]
    public void Main_SingleFileConversion_ProducesValidSngWithOptionsAndFidelity()
    {
        string midiPath = Path.Combine(_tempDir, "single.mid");
        string sngPath = Path.Combine(_tempDir, "single_out.sng");
        File.WriteAllBytes(midiPath, BuildSyntheticPianoMidi());
        using var sf2 = TestSf2Fixture.ResolveOrCreate([0]);

        int rc = CliProgram.Main([
            midiPath,
            "-o", sngPath,
            "--title", "CLI Test",
            "--author", "UnitTest",
            "--copyright", "2026",
            "--sid-model", "8580",
            "--multispeed", "1",
            "--strophes", "1",
            "--video-standard", "pal",
            "--no-accompany",
            "--no-layering",
            "--no-master-vol",
            "--sf2", sf2.Path,
            "--fidelity",
        ]);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(sngPath));

        ParsedSngSong parsed = SngReader.ReadFile(sngPath);
        Assert.Equal("CLI Test", parsed.Title);
        Assert.Equal("UnitTest", parsed.Author);
        Assert.Equal("2026", parsed.Copyright);
        Assert.Equal(1, parsed.NumSids);
        Assert.False(parsed.IsNtsc);
    }

    [Fact]
    public void Main_BatchDirectoryConversion_ConvertsTopLevelAndRecursiveMidis()
    {
        string batchRoot = Path.Combine(_tempDir, "batch");
        string nestedDir = Path.Combine(batchRoot, "nested");
        Directory.CreateDirectory(nestedDir);

        string m1 = Path.Combine(batchRoot, "one.mid");
        string m2 = Path.Combine(nestedDir, "two.midi");
        File.WriteAllBytes(m1, BuildSyntheticPianoMidi());
        File.WriteAllBytes(m2, BuildSyntheticPianoMidi());

        // Non-recursive converts only m1
        int rcTop = CliProgram.Main(["-d", batchRoot, "--no-accompany", "--strophes", "1"]);
        Assert.Equal(0, rcTop);
        Assert.True(File.Exists(Path.ChangeExtension(m1, ".sng")));
        Assert.False(File.Exists(Path.ChangeExtension(m2, ".sng")));

        // Recursive converts both m1 and m2
        int rcRec = CliProgram.Main(["--dir", batchRoot, "-r", "--no-accompany", "--strophes", "1"]);
        Assert.Equal(0, rcRec);
        Assert.True(File.Exists(Path.ChangeExtension(m1, ".sng")));
        Assert.True(File.Exists(Path.ChangeExtension(m2, ".sng")));
    }

    [Fact]
    public async Task Main_SidFontBackport_ValidatesArgsAndBackportsHighMultispeedTier()
    {
        // Missing required args / unknown option -> exit 1
        Assert.Equal(1, CliProgram.Main(["sidfont-backport"]));
        Assert.Equal(1, CliProgram.Main(["sidfont-backport", "--bogus"]));

        string srcPath = Path.Combine(_tempDir, "src_2x.sidfont");
        string tgtPath = Path.Combine(_tempDir, "tgt_1x.sidfont");
        string outPath = Path.Combine(_tempDir, "out_1x.sidfont");
        using var sf2 = TestSf2Fixture.ResolveOrCreate([0]);

        var buildSummary = await new SidFontBuilderService().RunAsync(new SidFontBuildOptions
        {
            Sf2Path = sf2.Path,
            OutputPath = srcPath,
            Chip = "8580",
            Multispeed = 2,
            Programs = [0],
            IncludeMelodic = true,
            IncludeDrums = false,
            IncludeCombos = false,
            Registers = ["mid"],
            Durations = ["long"],
            Velocities = ["mid"],
            Effort = AutotuneEffort.Draft,
            IterationsOverride = 32,
            Restarts = 1,
            CrossSid = false,
            Workers = 1,
            IncludeVisuals = false,
            NoCrossEval = true,
            PackId = "src_2x",
            PackName = "Source 2x",
        }, TestContext.Current.CancellationToken);
        Assert.False(buildSummary.Cancelled);
        Assert.True(File.Exists(srcPath));

        var target1x = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "tgt_1x",
                Name = "Target 1x",
                PrimaryChip = "8580",
                Multispeed = 1,
                DefaultProfile = "8580_1x",
                Profiles = ["8580_1x"],
            },
            Bank = new SidFontBank { Entries = [] },
        };
        SidFontArchive.Save(tgtPath, target1x);

        int rc = CliProgram.Main([
            "sidfont-backport",
            "--source", srcPath,
            "--target", tgtPath,
            "--sf2", sf2.Path,
            "--out", outPath,
            "--workers", "1",
        ]);

        Assert.Equal(0, rc);
        Assert.True(File.Exists(outPath));
        SidFontFile backported = SidFontArchive.Load(outPath);
        Assert.Contains(backported.Bank.Entries, e => e.Id == "gm:000" && e.Cells.Count > 0);
    }
}
