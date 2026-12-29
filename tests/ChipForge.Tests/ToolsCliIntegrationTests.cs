using System.Runtime.InteropServices;
using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class ToolsCliIntegrationTests : IDisposable
{
    private readonly string _tempDir;

    public ToolsCliIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_ToolsCli_{Guid.NewGuid():N}");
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

    private static SidFontFile BuildMinimalSidFont(string id, int multispeed, float loss)
    {
        var g = new NativeSidGenome
        {
            Ad = 0x14,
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
        var rms = new byte[SidFontVisualRecord.RmsLength];
        var erb = new byte[SidFontVisualRecord.ErbLength];
        Array.Fill(rms, (byte)64);
        Array.Fill(erb, (byte)32);

        return new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = id,
                Name = $"Pack {id}",
                PrimaryChip = "8580",
                Multispeed = multispeed,
                DefaultProfile = $"8580_{multispeed}x",
                Profiles = [$"8580_{multispeed}x"],
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Acoustic Grand Piano",
                        Category = "Piano",
                        GmProgram = 0,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "short",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                VisualId = 0,
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = loss,
                                        Layers = [SidFontLayer.FromNative(in g, default, "8580")],
                                    }
                                ],
                            }
                        ],
                    }
                ],
            },
            Visuals = [new SidFontVisualRecord(rms, erb)],
        };
    }

    [Fact]
    public void ToolsCli_HelpEmptyAndUnknownCommands_ReturnExpectedExitCodes()
    {
        var (rcEmpty, _, _) = TestToolsRunner.RunTools();
        Assert.Equal(1, rcEmpty);

        var (rcHelp, outHelp, _) = TestToolsRunner.RunTools("--help");
        Assert.Equal(0, rcHelp);
        Assert.Contains("ChipForge.Tools", outHelp, StringComparison.Ordinal);

        var (rcUnknown, _, errUnknown) = TestToolsRunner.RunTools("nonexistent-command");
        Assert.Equal(1, rcUnknown);
        Assert.Contains("Unknown command", errUnknown, StringComparison.Ordinal);

        var (rcConvHelp, _, _) = TestToolsRunner.RunTools("convert", "--help");
        Assert.Equal(0, rcConvHelp);

        var (rcConvBadOpt, _, _) = TestToolsRunner.RunTools("convert", "--definitely-unknown-flag");
        Assert.Equal(1, rcConvBadOpt);

        var (rcVerifyHelp, _, _) = TestToolsRunner.RunTools("verify-audio", "--help");
        Assert.Equal(0, rcVerifyHelp);

        var (rcVerifyMissing, _, _) = TestToolsRunner.RunTools("verify-audio", Path.Combine(_tempDir, "missing.sng"));
        Assert.Equal(1, rcVerifyMissing);

        var (rcBuildNoOut, _, _) = TestToolsRunner.RunTools("sidfont-build");
        Assert.Equal(1, rcBuildNoOut);

        var (rcRoundtripNoBank, _, _) = TestToolsRunner.RunTools("roundtrip");
        Assert.Equal(1, rcRoundtripNoBank);

        var (rcRoundtripMissing, _, _) = TestToolsRunner.RunTools("roundtrip", "--bank", Path.Combine(_tempDir, "missing_bank.json"));
        Assert.Equal(1, rcRoundtripMissing);
    }

    [Fact]
    public void ToolsCli_SelfCheck_RunsAll71BaseInstruments()
    {
        var (rc, stdout, stderr) = TestToolsRunner.RunTools("selfcheck", "--model", "8580", "--rate", "22050");
        Assert.True(rc == 0, $"selfcheck failed (rc={rc}): {stderr}\n{stdout}");
        Assert.Contains("Converted 71 instruments", stdout, StringComparison.Ordinal);
        Assert.Contains("Max diagonal self-loss", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolsCli_ConvertAndVerifyAudio_RoundtripSyntheticMidi()
    {
        string midiPath = Path.Combine(_tempDir, "synth.mid");
        string sngPath = Path.Combine(_tempDir, "synth.sng");
        string sidWavPath = Path.Combine(_tempDir, "synth_sid.wav");
        File.WriteAllBytes(midiPath, BuildSyntheticPianoMidi());
        using var sf2 = TestSf2Fixture.ResolveOrCreate([0]);

        var (rcConv, outConv, errConv) = TestToolsRunner.RunTools(
            "convert", midiPath, "-o", sngPath, "--model", "8580", "--no-accompany");
        Assert.True(rcConv == 0, $"convert failed (rc={rcConv}): {errConv}\n{outConv}");
        Assert.True(File.Exists(sngPath));

        ParsedSngSong parsed = SngReader.ReadFile(sngPath);
        Assert.Equal(1, parsed.NumSids);

        var (rcVerify, outVerify, errVerify) = TestToolsRunner.RunTools(
            "verify-audio", sngPath, "--midi", midiPath, "--sf2", sf2.Path, "--sid-wav", sidWavPath);
        Assert.True(rcVerify is 0 or 2, $"verify-audio unexpected exit code {rcVerify}: {errVerify}\n{outVerify}");
        Assert.Contains("# CCF-1", outVerify, StringComparison.Ordinal);
        Assert.True(File.Exists(sidWavPath));
    }

    [Fact]
    public void ToolsCli_SidFontUnpackPackInfoAndSync_RoundtripAndValidateErrors()
    {
        // Negative argument checks
        Assert.Equal(1, TestToolsRunner.RunTools("sidfont-unpack").ExitCode);
        Assert.Equal(1, TestToolsRunner.RunTools("sidfont-pack").ExitCode);
        Assert.Equal(1, TestToolsRunner.RunTools("sidfont-info", Path.Combine(_tempDir, "missing.sidfont")).ExitCode);
        Assert.Equal(1, TestToolsRunner.RunTools("sidfont-sync").ExitCode);

        string pack1xPath = Path.Combine(_tempDir, "pack_1x.sidfont");
        string pack2xPath = Path.Combine(_tempDir, "pack_2x.sidfont");
        string unpackDir = Path.Combine(_tempDir, "unpacked");
        string visualStore = Path.Combine(_tempDir, "visual_store");
        string repackedPath = Path.Combine(_tempDir, "repacked.sidfont");

        SidFontArchive.Save(pack1xPath, BuildMinimalSidFont("test_1x", 1, 0.35f));
        SidFontArchive.Save(pack2xPath, BuildMinimalSidFont("test_2x", 2, 0.85f));

        // sidfont-info --json
        var (rcInfo, outInfo, errInfo) = TestToolsRunner.RunTools("sidfont-info", pack1xPath, "--json");
        Assert.True(rcInfo == 0, $"sidfont-info failed: {errInfo}\n{outInfo}");
        using (var doc = JsonDocument.Parse(outInfo))
        {
            Assert.Equal("8580_1x", doc.RootElement.GetProperty("activeProfile").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("entries").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("visuals").GetInt32());
        }

        // sidfont-unpack -> sidfont-pack
        var (rcUnpack, outUnpack, errUnpack) = TestToolsRunner.RunTools(
            "sidfont-unpack", "--in", pack1xPath, "--out", unpackDir, "--visual-store", visualStore);
        Assert.True(rcUnpack == 0, $"sidfont-unpack failed: {errUnpack}\n{outUnpack}");
        Assert.True(File.Exists(Path.Combine(unpackDir, "manifest.json")));

        var (rcPack, outPack, errPack) = TestToolsRunner.RunTools(
            "sidfont-pack", "--src", unpackDir, "--out", repackedPath, "--visual-store", visualStore, "--no-sync");
        Assert.True(rcPack == 0, $"sidfont-pack failed: {errPack}\n{outPack}");
        Assert.True(File.Exists(repackedPath));

        SidFontFile reloaded = SidFontArchive.Load(repackedPath);
        Assert.Single(reloaded.Bank.Entries);
        Assert.Equal("gm:000", reloaded.Bank.Entries[0].Id);
        Assert.Single(reloaded.Visuals);

        // sidfont-sync: 1x -> 2x with --no-eval succeeds; 2x -> 1x with --no-eval fails cleanly
        string syncedOut = Path.Combine(_tempDir, "synced_2x.sidfont");
        var (rcSyncUp, outSyncUp, errSyncUp) = TestToolsRunner.RunTools(
            "sidfont-sync", "--base", pack1xPath, "--target", pack2xPath, "--out", syncedOut, "--no-eval");
        Assert.True(rcSyncUp == 0, $"sidfont-sync 1x->2x failed: {errSyncUp}\n{outSyncUp}");
        Assert.True(File.Exists(syncedOut));

        var (rcSyncDownErr, _, errSyncDown) = TestToolsRunner.RunTools(
            "sidfont-sync", "--base", pack2xPath, "--target", pack1xPath, "--no-eval");
        Assert.Equal(1, rcSyncDownErr);
        Assert.Contains("requires SF2 re-evaluation", errSyncDown, StringComparison.Ordinal);
    }

    [Fact]
    public unsafe void ToolsCli_RoundtripCommand_VerifiesSyntheticGmBankJson()
    {
        string bankPath = Path.Combine(_tempDir, "gm_bank_test.json");
        string reportPath = Path.Combine(_tempDir, "roundtrip_report.json");

        var g = new NativeSidGenome
        {
            Ad = 0x04,
            Sr = 0x84,
            GateTimer = 2,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0400,
            MaxGateSec = 0.25f,
            DurRows = 3,
            PtLen = 0,
            PtLoop = -1,
        };
        g.WtWave[0] = 0x41;
        g.WtNote[0] = 0x00;
        var gBytes = new byte[sizeof(NativeSidGenome)];
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref g, 1)).CopyTo(gBytes);
        string hex = Convert.ToHexString(gBytes).ToLowerInvariant();

        var bank = new
        {
            Metadata = new
            {
                Sf2FileName = "synthetic.sf2",
                Sf2SizeBytes = 1024L,
                Sf2Sha256First1MbPlusSize = "0",
                SampleRate = 22050u,
                Model = "8580",
                Iterations = 10,
                Restarts = 1,
                Workers = 1,
                SeedMode = "best",
                NativeDspVersion = 1u,
                ToolVersion = "test",
                UtcTimestamp = "2026-01-01T00:00:00Z",
                Effort = "Fast",
            },
            Cells = new[]
            {
                new
                {
                    Program = 0,
                    ProgramName = "Acoustic Grand Piano",
                    Reg = "mid",
                    Dur = "short",
                    Pitches = new[] { 60 },
                    SeedInstrumentId = 1,
                    InitLoss = 0.5f,
                    BestLoss = 0.2f,
                    Seconds = 0.1,
                    Genome = new
                    {
                        Ad = "0x04",
                        Sr = "0x84",
                        GateTimer = "0x02",
                        FirstWave = $"0x{Gt2Constants.FirstWaveTestGate:X2}",
                        RoleCh = (byte)0,
                        HasVib = (byte)0,
                        VibDelay = (byte)0,
                        VibCmp = (byte)0,
                        VibShift = (byte)0,
                        WtLen = (byte)1,
                        WtLoop = (sbyte)-1,
                        WtRows = new[] { new { Wave = "0x41", Note = "0x00" } },
                        PtInit = "0x0400",
                        PtAttTicks = (byte)0,
                        PtAttDelta = (sbyte)0,
                        PtLfoTicks = (byte)0,
                        PtLfoSpeed = (byte)0,
                        RingModRatio = 0f,
                        MaxGateSec = 0.25f,
                        DurRows = 3,
                        Hex = hex,
                    },
                }
            },
        };

        var jsonOpts = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };
        File.WriteAllText(bankPath, JsonSerializer.Serialize(bank, jsonOpts));
        var (rc, stdout, stderr) = TestToolsRunner.RunTools("roundtrip", "--bank", bankPath, "--out", reportPath, "--gates", "0.18");
        Assert.True(rc == 0, $"roundtrip failed (rc={rc}): {stderr}\n{stdout}");
        Assert.True(File.Exists(reportPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.Equal(1, doc.RootElement.GetProperty("cell_count").GetInt32());
        Assert.Equal(0, doc.RootElement.GetProperty("fail_count").GetInt32());
    }
}
