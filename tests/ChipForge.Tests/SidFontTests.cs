using System.IO.Compression;
using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class SidFontTests : IDisposable
{
    private readonly string _tempDir;

    public SidFontTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Midi2Sid_SidFontTests_{Guid.NewGuid():N}");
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
            // Ignore transient test cleanup issues.
        }
    }

    [Fact]
    public unsafe void Archive_SaveLoadAndReadManifestOnly_RoundtripsAccurately()
    {
        var g = MakeSampleGenome(ad: 0x19, sr: 0xA4, ptInit: 0x0640, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x40, wtNote1: 0x0C);
        var f = MakeSampleFilter(mode: Gt2Constants.FilterLp, cutoff: 0x78, res: 6, mask: 0x01);
        var layer = SidFontLayer.FromNative(in g, in f, "8580");

        var visual = new SidFontVisualRecord(
            Enumerable.Range(0, SidFontVisualRecord.RmsLength).Select(i => (byte)((i * 3) & 0xFF)).ToArray(),
            Enumerable.Range(0, SidFontVisualRecord.ErbLength).Select(i => (byte)((i * 7) & 0xFF)).ToArray());

        var font = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "test_pack_8580",
                Name = "Test Pack 8580",
                Author = "UnitTest",
                Version = "1.2.3",
                Description = "Roundtrip archive test",
                License = "MIT",
                Multispeed = 2,
                PrimaryChip = "8580",
                SupportedChipProfiles = [["8580"], ["8580", "8580"]],
                Engine = new SidFontEngineInfo { DspVersion = 1, LossVersion = "v8.2", Effort = "thorough", SampleRate = 48000, AaDecimation = true },
                SourceSf2 = new SidFontSourceSf2Info { FileName = "Test.sf2", SizeBytes = 123456, Sha2561mb = "deadbeef" },
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Acoustic Grand Piano",
                        Category = SidFontCategories.ForGmProgram(0),
                        Tags = ["Warm", "Acoustic"],
                        GmProgram = 0,
                        VelocityMode = "cutoff_and_sustain",
                        PreviewPattern = "chord_arp",
                        SimilarIds = ["gm:001", "gm:002"],
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                LoudnessDb = -1.5f,
                                VisualId = 0,
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Filtered1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = true,
                                        Loss = 0.245f,
                                        LossBreakdown = new SidFontLossBreakdown { Erb = 0.12f, Env = 0.05f, Vib = 0.01f, Chroma = 0.05f, Click = 0.015f },
                                        TableCost = layer.ComputeTableCost(),
                                        Layers = [layer],
                                    }
                                ],
                            }
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "perc:38",
                        Name = "Acoustic Snare",
                        Category = SidFontCategories.Drums,
                        GmPercNote = 38,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "any",
                                Duration = "short",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = false,
                                        Loss = 0.310f,
                                        Layers = [SidFontLayer.FromNative(in g, default, "8580")],
                                    }
                                ],
                            }
                        ],
                    }
                ],
            },
            Visuals = [visual],
        };

        string path = Path.Combine(_tempDir, "roundtrip.sidfont");
        SidFontArchive.Save(path, font);

        Assert.True(File.Exists(path));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp.*"));

        // Verify ZIP contains v2 manifest, split entry meta/profile JSONs, and visuals.bin (no monolithic bank.json)
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.NotNull(zip.GetEntry("manifest.json"));
            Assert.NotNull(zip.GetEntry("entries/gm_000/meta.json"));
            Assert.NotNull(zip.GetEntry("entries/gm_000/8580_2x.json"));
            Assert.NotNull(zip.GetEntry("entries/perc_38/meta.json"));
            Assert.NotNull(zip.GetEntry("entries/perc_38/8580_2x.json"));
            Assert.NotNull(zip.GetEntry("visuals.bin"));
            Assert.Null(zip.GetEntry("bank.json"));
        }

        // Verify ReadManifestOnly matches
        SidFontManifest manifestOnly = SidFontArchive.ReadManifestOnly(path);
        Assert.Equal("test_pack_8580", manifestOnly.Id);
        Assert.Equal(2, manifestOnly.FormatVersion);
        Assert.Equal(2, manifestOnly.Multispeed);
        Assert.Contains("8580_2x", manifestOnly.Profiles);
        Assert.Equal("deadbeef", manifestOnly.SourceSf2?.Sha2561mb);
        Assert.NotNull(manifestOnly.Coverage);
        Assert.Equal(1, manifestOnly.Coverage!.MelodicEntries);
        Assert.Equal(1, manifestOnly.Coverage.PercussionEntries);
        Assert.Equal(0, manifestOnly.Coverage.CustomEntries);
        Assert.InRange(manifestOnly.Coverage.MedianLoss1v!.Value, 0.27f, 0.28f);

        // Verify full Load matches
        SidFontFile loaded = SidFontArchive.Load(path);
        Assert.Equal(2, loaded.Bank.Entries.Count);
        Assert.Single(loaded.Visuals);
        Assert.Equal(visual.RefRmsCurve, loaded.Visuals[0].RefRmsCurve);
        Assert.Equal(visual.RefErbThumb, loaded.Visuals[0].RefErbThumb);

        SidFontLayer loadedLayer = loaded.Bank.Entries[0].Cells[0].Tiers[0].Layers[0];
        NativeSidGenome loadedG = loadedLayer.ResolveGenome();
        NativeFilterSpec loadedF = loadedLayer.ResolveFilter();
        Assert.Equal(g.Ad, loadedG.Ad);
        Assert.Equal(g.Sr, loadedG.Sr);
        Assert.Equal(g.PtInit, loadedG.PtInit);
        Assert.Equal(f.FiltMode, loadedF.FiltMode);
        Assert.Equal(f.FiltCutoff, loadedF.FiltCutoff);
    }

    [Fact]
    public void Visuals_BinaryCodecAndComputeVisualRecord_Roundtrips36992Bytes()
    {
        Assert.Equal(128, SidFontVisualRecord.RmsLength);
        Assert.Equal(256, SidFontVisualRecord.ErbTimeFrames);
        Assert.Equal(144, SidFontVisualRecord.ErbBands);
        Assert.Equal(36_992, SidFontVisualRecord.RecordSize);

        const int sr = 48000;
        int len = sr / 2; // 0.5 s
        var wav = new float[len];
        for (int i = 0; i < len; i++)
        {
            double t = (double)i / sr;
            double env = Math.Exp(-t * 5.0);
            wav[i] = (float)(env * (0.7 * Math.Sin(2.0 * Math.PI * 440.0 * t) + 0.3 * Math.Sin(2.0 * Math.PI * 880.0 * t)));
        }

        SidFontVisualRecord rec1 = SidFontVisuals.ComputeVisualRecord(wav, sr);
        SidFontVisualRecord recSilent = SidFontVisuals.ComputeVisualRecord(new float[1024], sr);

        Assert.Equal(SidFontVisualRecord.RmsLength, rec1.RefRmsCurve.Length);
        Assert.Equal(SidFontVisualRecord.ErbLength, rec1.RefErbThumb.Length);
        Assert.Equal(255, rec1.RefRmsCurve.Max());
        Assert.True(rec1.RefRmsCurve[0] > rec1.RefRmsCurve[20]); // Decaying envelope
        Assert.Equal(0, rec1.RefRmsCurve[SidFontVisualRecord.RmsLength - 1]); // Beyond 0.5 s -> silent tail
        Assert.Equal(255, rec1.RefErbThumb.Max());
        Assert.All(recSilent.RefRmsCurve, b => Assert.Equal(0, b));
        Assert.All(recSilent.RefErbThumb, b => Assert.Equal(0, b));

        float[] avg24 = SidFontVisuals.Compute24BandErbAverage(rec1);
        Assert.Equal(24, avg24.Length);
        Assert.All(avg24, v => Assert.InRange(v, 0f, 1f));
        Assert.True(avg24.Max() > 0f);
        Assert.All(SidFontVisuals.Compute24BandErbAverage(recSilent), v => Assert.Equal(0f, v));

        var selfMetrics = SidFontVisuals.ComputeSpectrogramMetrics(rec1, rec1);
        Assert.Equal(0f, selfMetrics.SpecDeltaDb, 3);
        Assert.InRange(selfMetrics.SpecCorr2D, 0.999f, 1.001f);

        var diffMetrics = SidFontVisuals.ComputeSpectrogramMetrics(rec1, recSilent);
        Assert.True(diffMetrics.SpecDeltaDb > 10f);

        byte[] bin = SidFontVisuals.ToBytes([rec1, recSilent]);
        Assert.Equal(SidFontVisuals.HeaderSize + 2 * SidFontVisualRecord.RecordSize, bin.Length);
        Assert.Equal((byte)'S', bin[0]);
        Assert.Equal((byte)'D', bin[1]);
        Assert.Equal((byte)'F', bin[2]);
        Assert.Equal((byte)'V', bin[3]);

        List<SidFontVisualRecord> decoded = SidFontVisuals.FromBytes(bin);
        Assert.Equal(2, decoded.Count);
        Assert.Equal(rec1.RefRmsCurve, decoded[0].RefRmsCurve);
        Assert.Equal(rec1.RefErbThumb, decoded[0].RefErbThumb);
        Assert.Equal(recSilent.RefRmsCurve, decoded[1].RefRmsCurve);
        Assert.Equal(recSilent.RefErbThumb, decoded[1].RefErbThumb);

        // Legacy SDFV v1 (version 1) must be rejected cleanly under v3-only reader
        var v1 = new byte[SidFontVisuals.HeaderSize + 12352];
        v1[0] = (byte)'S'; v1[1] = (byte)'D'; v1[2] = (byte)'F'; v1[3] = (byte)'V';
        v1[4] = 1; v1[5] = 0; // legacy version 1
        v1[6] = unchecked((byte)(12352 & 0xFF));
        v1[7] = unchecked((byte)((12352 >> 8) & 0xFF));
        v1[8] = 1; // count = 1
        Assert.Throws<InvalidDataException>(() => SidFontVisuals.FromBytes(v1));

        // Content-addressed hash must be deterministic and equal after Paeth round-trip
        Assert.Equal(SidFontVisuals.ComputeRecordSha256(rec1), SidFontVisuals.ComputeRecordSha256(decoded[0]));

        // Corrupt magic must throw
        byte[] bad = (byte[])bin.Clone();
        bad[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => SidFontVisuals.FromBytes(bad));
    }

    [Fact]
    public void ParetoPruneTiers_DeduplicatesAndRemovesDominatedTiers()
    {
        var gDry = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var gAlt = MakeSampleGenome(ad: 0x08, sr: 0x84, ptInit: 0x0400, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x41, wtNote1: 0x0C);
        var fOn = MakeSampleFilter(mode: Gt2Constants.FilterLp, cutoff: 0x60, res: 4, mask: 0x01);

        var layerDry = SidFontLayer.FromNative(in gDry, default, "8580");
        var layerAltNoFlt = SidFontLayer.FromNative(in gAlt, default, "8580");
        var layerAltFilt = SidFontLayer.FromNative(in gAlt, in fOn, "8580");

        var candidates = new List<SidFontTier>
        {
            // Minimal (2 WT rows, loss 0.40)
            new()
            {
                Kind = SidFontTierKinds.Minimal,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.400f,
                TableCost = new SidFontTableCost { WtRows = 2 },
                Layers = [layerDry],
            },
            // Exact duplicate (genome, filter) as minimal but labeled dry_1v -> must be deduplicated!
            new()
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.400f,
                TableCost = new SidFontTableCost { WtRows = 2 },
                Layers = [layerDry],
            },
            // Dominated dry_1v (different genome, 4 WT rows, loss 0.394 -> gain 0.006 < 0.010) -> must be pruned!
            new()
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.394f,
                TableCost = new SidFontTableCost { WtRows = 4 },
                Layers = [layerAltNoFlt],
            },
            // Non-dominated filtered_1v (loss 0.250 -> gain 0.150 >= 0.010) -> kept!
            new()
            {
                Kind = SidFontTierKinds.Filtered1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = true,
                Loss = 0.250f,
                TableCost = new SidFontTableCost { WtRows = 4, FtRows = 2 },
                Layers = [layerAltFilt],
            },
            // Non-dominated same_chip_2v WITHOUT filter (incomparable with filtered_1v, improves over minimal by 0.120) -> kept!
            new()
            {
                Kind = SidFontTierKinds.SameChip2v,
                Voices = 2,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.280f,
                TableCost = new SidFontTableCost { WtRows = 4 },
                Layers = [layerAltNoFlt],
            },
            // Dominated cross_sid_2v WITH filter (loss 0.246 -> only 0.004 better than filtered_1v) -> pruned!
            new()
            {
                Kind = SidFontTierKinds.CrossSid2v,
                Voices = 2,
                Chips = ["8580", "8580"],
                NeedsFilter = true,
                Loss = 0.246f,
                TableCost = new SidFontTableCost { WtRows = 4, FtRows = 2 },
                Layers = [layerAltFilt, layerDry],
            },
        };

        List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates, minGain: 0.010f);
        Assert.Equal(3, pruned.Count);
        Assert.Equal([SidFontTierKinds.Minimal, SidFontTierKinds.Filtered1v, SidFontTierKinds.SameChip2v],
            pruned.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void ParetoPruneTiers_ScalesRequiredGainProportionallyAtLowLoss()
    {
        var gBase = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var gRm = MakeSampleGenome(ad: 0x08, sr: 0x84, ptInit: 0x0400, wtWave0: 0x15, wtNote0: 0x00, wtWave1: 0x15, wtNote1: 0x00);

        var layerBase = SidFontLayer.FromNative(in gBase, default, "8580");
        var layerRm = SidFontLayer.FromNative(in gRm, default, "8580");

        var candidates = new List<SidFontTier>
        {
            new()
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.080f,
                TableCost = new SidFontTableCost { WtRows = 2 },
                Layers = [layerBase],
            },
            // 0.006 improvement at 0.080 loss is 7.5% (> 2.5% proportional threshold = 0.002) -> kept!
            new()
            {
                Kind = SidFontTierKinds.SameChip2v,
                Voices = 2,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.074f,
                TableCost = new SidFontTableCost { WtRows = 2 },
                Layers = [layerRm],
            },
        };

        List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates);
        Assert.Equal(2, pruned.Count);
        Assert.Equal([SidFontTierKinds.Dry1v, SidFontTierKinds.SameChip2v],
            pruned.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void ParetoPruneTiers_DoesNotLetHigherPerChipVoicesDominateCrossSidTiers()
    {
        var g1 = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var g2 = MakeSampleGenome(ad: 0x08, sr: 0x84, ptInit: 0x0400, wtWave0: 0x15, wtNote0: 0x00, wtWave1: 0x15, wtNote1: 0x00);
        var g3 = MakeSampleGenome(ad: 0x0A, sr: 0x74, ptInit: 0x0600, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x41, wtNote1: 0x0C);
        var fOn = MakeSampleFilter(mode: Gt2Constants.FilterLp, cutoff: 0x60, res: 4, mask: 0x01);

        var l1 = SidFontLayer.FromNative(in g1, in fOn, "8580");
        var l2 = SidFontLayer.FromNative(in g2, in fOn, "8580");
        var l3 = SidFontLayer.FromNative(in g3, in fOn, "8580");

        var candidates = new List<SidFontTier>
        {
            // Filtered1v (1 chip, 1V, 1V/chip) — baseline
            new() { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], NeedsFilter = true, Loss = 0.500f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1] },
            // SameChip2v (1 chip, 2V, 2V/chip) — lower loss than CrossSid2v, must NOT prune CrossSid2v
            new() { Kind = SidFontTierKinds.SameChip2v, Voices = 2, Chips = ["8580"], NeedsFilter = true, Loss = 0.350f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l2] },
            // SameChip3v (1 chip, 3V, 3V/chip) — lower loss than CrossSid3v & CrossSid4v, must NOT prune them
            new() { Kind = SidFontTierKinds.SameChip3v, Voices = 3, Chips = ["8580"], NeedsFilter = true, Loss = 0.300f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1, l2, l3] },
            // CrossSid2v (2 chips, 2V, 1V/chip) — beats Filtered1v (0.420 vs 0.500) -> MUST survive!
            new() { Kind = SidFontTierKinds.CrossSid2v, Voices = 2, Chips = ["8580", "8580"], NeedsFilter = true, Loss = 0.420f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1, l3] },
            // CrossSid3v (3 chips, 3V, 1V/chip) — beats CrossSid2v (0.380 vs 0.420) -> MUST survive!
            new() { Kind = SidFontTierKinds.CrossSid3v, Voices = 3, Chips = ["8580", "8580", "8580"], NeedsFilter = true, Loss = 0.380f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1, l3, l2] },
            // CrossSid4v (2 chips, 4V, 2V/chip) — beats SameChip2v & CrossSid2v (0.330 vs 0.350) -> MUST survive despite SameChip3v (0.300)!
            new() { Kind = SidFontTierKinds.CrossSid4v, Voices = 4, Chips = ["8580", "8580"], NeedsFilter = true, Loss = 0.330f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l2, l3] },
        };

        List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates);
        string[] kinds = pruned.Select(t => t.Kind).ToArray();
        Assert.Contains(SidFontTierKinds.Filtered1v, kinds);
        Assert.Contains(SidFontTierKinds.SameChip2v, kinds);
        Assert.Contains(SidFontTierKinds.SameChip3v, kinds);
        Assert.Contains(SidFontTierKinds.CrossSid2v, kinds);
        Assert.Contains(SidFontTierKinds.CrossSid3v, kinds);
        Assert.Contains(SidFontTierKinds.CrossSid4v, kinds);

        // Conversely, if CrossSid2v does NOT beat Filtered1v, Filtered1v (1V/chip) MUST still prune it.
        var prunedVs1v = SidFontArchive.ParetoPruneTiers(
        [
            new() { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], NeedsFilter = true, Loss = 0.400f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1] },
            new() { Kind = SidFontTierKinds.CrossSid2v, Voices = 2, Chips = ["8580", "8580"], NeedsFilter = true, Loss = 0.405f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1, l3] },
        ]);
        Assert.Equal([SidFontTierKinds.Filtered1v], prunedVs1v.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void SelectBestTier_RespectsMaxVoicesPerChipForCrossSidFallbacks()
    {
        var g1 = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var g2 = MakeSampleGenome(ad: 0x08, sr: 0x84, ptInit: 0x0400, wtWave0: 0x15, wtNote0: 0x00, wtWave1: 0x15, wtNote1: 0x00);
        var fOn = MakeSampleFilter(mode: Gt2Constants.FilterLp, cutoff: 0x60, res: 4, mask: 0x01);
        var l1 = SidFontLayer.FromNative(in g1, in fOn, "8580");
        var l2 = SidFontLayer.FromNative(in g2, in fOn, "8580");

        var cell = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            Tiers =
            [
                new() { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], NeedsFilter = true, Loss = 0.450f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1] },
                new() { Kind = SidFontTierKinds.SameChip2v, Voices = 2, Chips = ["8580"], NeedsFilter = true, Loss = 0.350f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l2] },
                new() { Kind = SidFontTierKinds.SameChip3v, Voices = 3, Chips = ["8580"], NeedsFilter = true, Loss = 0.250f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [l1, l2, l1] },
            ],
        };

        // CrossSid2v / CrossSid3v budget (1V/chip): must fall back to Filtered1v, NOT SameChip2v / SameChip3v
        var fb2v = SidFontStack.SelectBestTier(cell, availableVoices: 2, availableChips: ["8580", "8580"], filterAllowed: true, maxWtRows: 16, maxVoicesPerChip: 1);
        Assert.NotNull(fb2v);
        Assert.Equal(SidFontTierKinds.Filtered1v, fb2v!.Tier.Kind);

        var fb3v = SidFontStack.SelectBestTier(cell, availableVoices: 3, availableChips: ["8580", "8580", "8580"], filterAllowed: true, maxWtRows: 16, maxVoicesPerChip: 1);
        Assert.NotNull(fb3v);
        Assert.Equal(SidFontTierKinds.Filtered1v, fb3v!.Tier.Kind);

        // CrossSid4v budget (2V/chip): may use SameChip2v, must NOT use SameChip3v (3V/chip)
        var fb4v = SidFontStack.SelectBestTier(cell, availableVoices: 4, availableChips: ["8580", "8580"], filterAllowed: true, maxWtRows: 16, maxVoicesPerChip: 2);
        Assert.NotNull(fb4v);
        Assert.Equal(SidFontTierKinds.SameChip2v, fb4v!.Tier.Kind);
    }

    [Fact]
    public void ParetoPruneTiers_CollapsesDuplicateKindsKeepingLowestLossTier()
    {
        var gCheap = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var gRich = MakeSampleGenome(ad: 0x08, sr: 0x84, ptInit: 0x0400, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x41, wtNote1: 0x0C);
        var fOn = MakeSampleFilter(mode: Gt2Constants.FilterLp, cutoff: 0x60, res: 4, mask: 0x01);

        var lCheap = SidFontLayer.FromNative(in gCheap, default, "8580");
        var lRich = SidFontLayer.FromNative(in gRich, default, "8580");
        var lRichFilt = SidFontLayer.FromNative(in gRich, in fOn, "8580");

        var candidates = new List<SidFontTier>
        {
            // Old dry_1v (2 WT rows, loss 0.480) vs improved dry_1v (6 WT rows, loss 0.420)
            // Neither Pareto-dominates the other cleanly; per-Kind dedup must keep ONLY the better 0.420 tier.
            new()
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.480f,
                TableCost = new SidFontTableCost { WtRows = 2 },
                Layers = [lCheap],
            },
            new()
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.420f,
                TableCost = new SidFontTableCost { WtRows = 6 },
                Layers = [lRich],
            },
            // Same for filtered_1v: duplicate kinds with distinct WtRows -> keep only lower loss (0.210)
            new()
            {
                Kind = SidFontTierKinds.Filtered1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = true,
                Loss = 0.250f,
                TableCost = new SidFontTableCost { WtRows = 4, FtRows = 2 },
                Layers = [SidFontLayer.FromNative(in gCheap, in fOn, "8580")],
            },
            new()
            {
                Kind = SidFontTierKinds.Filtered1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = true,
                Loss = 0.210f,
                TableCost = new SidFontTableCost { WtRows = 6, FtRows = 2 },
                Layers = [lRichFilt],
            },
        };

        List<SidFontTier> pruned = SidFontArchive.ParetoPruneTiers(candidates, minGain: 0.010f);
        Assert.Equal(2, pruned.Count);
        Assert.Equal([SidFontTierKinds.Dry1v, SidFontTierKinds.Filtered1v], pruned.Select(t => t.Kind).ToArray());
        Assert.Equal(0.420f, pruned[0].Loss, 3);
        Assert.Equal(0.210f, pruned[1].Loss, 3);
    }

    [Fact]
    public async Task SidFontStack_ParallelOverlayUserLockAndMixAndMatch_Works()
    {
        var gBase = MakeSampleGenome(ad: 0x08, sr: 0xA0, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var gOverlay = MakeSampleGenome(ad: 0x1A, sr: 0xC4, ptInit: 0x0400, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x40, wtNote1: 0x0C);

        var basePack = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "base", Name = "Base GM" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Base Piano",
                        Category = SidFontCategories.ForGmProgram(0),
                        GmProgram = 0,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                VisualId = 0,
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.35f, Layers = [SidFontLayer.FromNative(in gBase, default)] }],
                            }
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:038",
                        Name = "Locked User Bass",
                        Category = SidFontCategories.ForGmProgram(38),
                        GmProgram = 38,
                        UserLocked = true,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "low",
                                Duration = "short",
                                VisualId = 1,
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.19f, Layers = [SidFontLayer.FromNative(in gBase, default)] }],
                            }
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "perc:36",
                        Name = "Bass Drum 1",
                        Category = SidFontCategories.Drums,
                        GmPercNote = 36,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "any",
                                Duration = "short",
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.29f, Layers = [SidFontLayer.FromNative(in gBase, default)] }],
                            }
                        ],
                    }
                ],
            },
            Visuals =
            [
                new SidFontVisualRecord(Enumerable.Repeat((byte)11, SidFontVisualRecord.RmsLength).ToArray(), Enumerable.Repeat((byte)22, SidFontVisualRecord.ErbLength).ToArray()),
                new SidFontVisualRecord(Enumerable.Repeat((byte)33, SidFontVisualRecord.RmsLength).ToArray(), Enumerable.Repeat((byte)44, SidFontVisualRecord.ErbLength).ToArray()),
            ],
        };

        var overlayPack = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "overlay", Name = "Overlay Pack" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Overlay Piano",
                        Category = SidFontCategories.ForGmProgram(0),
                        GmProgram = 0,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                VisualId = 0,
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.21f, Layers = [SidFontLayer.FromNative(in gOverlay, default)] }],
                            }
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:038",
                        Name = "Attempted Overwrite Bass",
                        Category = SidFontCategories.ForGmProgram(38),
                        GmProgram = 38,
                        UserLocked = false,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "low",
                                Duration = "short",
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.45f, Layers = [SidFontLayer.FromNative(in gOverlay, default)] }],
                            }
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "c64:hubbard_lead",
                        Name = "Hubbard Lead",
                        Category = SidFontCategories.C64Classics,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "high",
                                Duration = "long",
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.15f, Layers = [SidFontLayer.FromNative(in gOverlay, default)] }],
                            }
                        ],
                    }
                ],
            },
            Visuals =
            [
                new SidFontVisualRecord(Enumerable.Repeat((byte)77, SidFontVisualRecord.RmsLength).ToArray(), Enumerable.Repeat((byte)88, SidFontVisualRecord.ErbLength).ToArray()),
            ],
        };

        string p1 = Path.Combine(_tempDir, "base.sidfont");
        string p2 = Path.Combine(_tempDir, "overlay.sidfont");
        SidFontArchive.Save(p1, basePack);
        SidFontArchive.Save(p2, overlayPack);

        SidFontStack stack = await SidFontStack.LoadParallelAsync([p1, p2], respectUserLock: true, TestContext.Current.CancellationToken);
        Assert.Equal(2, stack.Packs.Count);

        // Unlocked gm:000 is overridden by overlay; fallback high/short resolves to mid/long cell
        var piano = stack.ResolveGmProgram(0, "high", "short");
        Assert.NotNull(piano);
        Assert.Equal("Overlay Piano", piano!.Entry.Name);

        // Locked gm:038 is protected against unlocked overlay!
        var bass = stack.ResolveGmProgram(38, "mid", "long");
        Assert.NotNull(bass);
        Assert.Equal("Locked User Bass", bass!.Entry.Name);
        Assert.True(bass.Entry.UserLocked);

        // Percussion & C64 Classics lookup
        var kick = stack.ResolveGmPercussion(36);
        Assert.NotNull(kick);
        Assert.Equal("perc:36", kick!.Entry.Id);

        var byCat = stack.GetEntriesByCategory();
        Assert.True(byCat.ContainsKey(SidFontCategories.C64Classics));
        Assert.Equal("c64:hubbard_lead", byCat[SidFontCategories.C64Classics][0].Id);

        // MergeEntries respects user_locked & remaps visuals cleanly
        SidFontFile merged = SidFontArchive.MergeEntries(basePack, overlayPack, respectUserLock: true);
        var mergedPiano = merged.Bank.Entries.Single(e => e.Id == "gm:000");
        var mergedBass = merged.Bank.Entries.Single(e => e.Id == "gm:038");
        Assert.Equal("Overlay Piano", mergedPiano.Name);
        Assert.Equal("Locked User Bass", mergedBass.Name);
        Assert.Equal((byte)77, merged.Visuals[mergedPiano.Cells[0].VisualId!.Value].RefRmsCurve[0]);
        Assert.Equal((byte)33, merged.Visuals[mergedBass.Cells[0].VisualId!.Value].RefRmsCurve[0]);

        // Mix & Match
        SidFontFile mixed = stack.BuildMixAndMatch(
            new SidFontManifest { Id = "mix", Name = "Mix & Match" },
            ["gm:000", "c64:hubbard_lead"]);
        Assert.Equal(2, mixed.Bank.Entries.Count);
        Assert.Single(mixed.Visuals); // Only gm:000 has a visual
    }

    [Fact]
    public void SelectBestTier_RespectsBudgetConstraintsAndComputesDeltaLoss()
    {
        var gDummy = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var l8580 = SidFontLayer.FromNative(in gDummy, default, "8580");
        var l6581 = SidFontLayer.FromNative(in gDummy, default, "6581");
        var cell = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            Tiers =
            [
                new SidFontTier
                {
                    Kind = SidFontTierKinds.Minimal,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = false,
                    Loss = 0.45f,
                    TableCost = new SidFontTableCost { WtRows = 2 },
                    Layers = [l8580],
                },
                new SidFontTier
                {
                    Kind = SidFontTierKinds.Compact,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = false,
                    Loss = 0.35f,
                    TableCost = new SidFontTableCost { WtRows = 4 },
                    Layers = [l8580],
                },
                new SidFontTier
                {
                    Kind = SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = false,
                    Loss = 0.30f,
                    TableCost = new SidFontTableCost { WtRows = 8 },
                    Layers = [l8580],
                },
                new SidFontTier
                {
                    Kind = SidFontTierKinds.Filtered1v,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = true,
                    Loss = 0.22f,
                    TableCost = new SidFontTableCost { WtRows = 8, FtRows = 3 },
                    Layers = [l8580],
                },
                new SidFontTier
                {
                    Kind = SidFontTierKinds.CrossSid2v,
                    Voices = 2,
                    Chips = ["6581", "8580"],
                    NeedsFilter = true,
                    Loss = 0.14f,
                    TableCost = new SidFontTableCost { WtRows = 8, FtRows = 3 },
                    Layers = [l6581, l8580],
                },
            ],
        };

        // 1. No filter, 1 voice, 16 WT rows -> dry_1v (DeltaLoss = 0.45 - 0.30 = 0.15)
        var sel1 = SidFontStack.SelectBestTier(cell, availableVoices: 1, availableChips: ["8580"], filterAllowed: false, maxWtRows: 16);
        Assert.NotNull(sel1);
        Assert.Equal(SidFontTierKinds.Dry1v, sel1!.Tier.Kind);
        Assert.Equal(SidFontTierKinds.Minimal, sel1.BaselineTier.Kind);
        Assert.InRange(sel1.DeltaLoss, 0.149f, 0.151f);

        // 2. Budget capped to 4 WT rows -> compact
        var sel2 = SidFontStack.SelectBestTier(cell, availableVoices: 1, availableChips: ["8580"], filterAllowed: true, maxWtRows: 4);
        Assert.Equal(SidFontTierKinds.Compact, sel2!.Tier.Kind);

        // 3. Budget capped to 2 WT rows -> minimal (DeltaLoss = 0)
        var sel3 = SidFontStack.SelectBestTier(cell, availableVoices: 1, availableChips: ["8580"], filterAllowed: true, maxWtRows: 2);
        Assert.Equal(SidFontTierKinds.Minimal, sel3!.Tier.Kind);
        Assert.Equal(0f, sel3.DeltaLoss);

        // 4. 2 voices on ["8580","8580"] cannot pick ["6581","8580"] cross_sid_2v -> picks filtered_1v
        var sel4 = SidFontStack.SelectBestTier(cell, availableVoices: 2, availableChips: ["8580", "8580"], filterAllowed: true, maxWtRows: 16);
        Assert.Equal(SidFontTierKinds.Filtered1v, sel4!.Tier.Kind);

        // 5. Hybrid MixSID ["6581","8580"] with 2 voices & filter -> picks cross_sid_2v (DeltaLoss = 0.45 - 0.14 = 0.31)
        var sel5 = SidFontStack.SelectBestTier(cell, availableVoices: 2, availableChips: ["6581", "8580"], filterAllowed: true, maxWtRows: 16);
        Assert.Equal(SidFontTierKinds.CrossSid2v, sel5!.Tier.Kind);
        Assert.InRange(sel5.DeltaLoss, 0.309f, 0.311f);

        // 6. 0 voices -> null
        Assert.Null(SidFontStack.SelectBestTier(cell, availableVoices: 0, availableChips: ["8580"], filterAllowed: true, maxWtRows: 16));
    }

    [Fact]
    public unsafe void SidFontInsCodec_ExportAndImportRoundtrip_PreservesGenomeFilterAndSetsUserLocked()
    {
        var g = new NativeSidGenome
        {
            Ad = 0x2A,
            Sr = 0xB5,
            GateTimer = 0x02,
            FirstWave = 0x09,
            HasVib = 1,
            VibDelay = 0x06,
            VibCmp = 0x08,
            VibShift = 4,
            WtLen = 3,
            WtLoop = 1,
            PtInit = 0x0520,
            PtAttTicks = 4,
            PtAttDelta = 12,
            PtLfoTicks = 6,
            PtLfoSpeed = 8,
            RingModRatio = 1.498f,
            MaxGateSec = -1f,
            DurRows = -1,
        };
        g.WtWave[0] = 0x81; g.WtNote[0] = 0xC0;
        g.WtWave[1] = 0x41; g.WtNote[1] = 0x00;
        g.WtWave[2] = 0x41; g.WtNote[2] = 0x07;

        var f = new NativeFilterSpec
        {
            FiltEnabled = 1,
            FiltMode = Gt2Constants.FilterLp,
            FiltCutoff = 0x6C,
            FiltRes = 7,
            FiltVoiceMask = 0x01,
            FiltLfoTicks = 8,
            FiltLfoSpeed = 3,
        };

        SidFontLayer layer = SidFontLayer.FromNative(in g, in f, "8580");
        byte[] insBytes = SidFontInsCodec.ExportToInsBytes(layer, "My Custom Bass");

        Assert.True(insBytes.Length > SidFontInsCodec.HeaderSize);
        Assert.Equal((byte)'G', insBytes[0]);
        Assert.Equal((byte)'T', insBytes[1]);
        Assert.Equal((byte)'I', insBytes[2]);
        Assert.Equal((byte)'5', insBytes[3]);

        SidFontEntry imported = SidFontInsCodec.ImportFromInsBytes(insBytes, out bool approximate, out string notes, chip: "8580");
        Assert.False(approximate, $"Expected exact .ins roundtrip, got notes: {notes}");
        Assert.True(imported.UserLocked);
        Assert.Equal(SidFontCategories.User, imported.Category);
        Assert.Equal("My Custom Bass", imported.Name);

        SidFontLayer rtLayer = imported.Cells[0].Tiers[0].Layers[0];
        NativeSidGenome rtG = rtLayer.ResolveGenome();
        NativeFilterSpec rtF = rtLayer.ResolveFilter();

        Assert.Equal(g.Ad, rtG.Ad);
        Assert.Equal(g.Sr, rtG.Sr);
        Assert.Equal(g.GateTimer, rtG.GateTimer);
        Assert.Equal(g.FirstWave, rtG.FirstWave);
        Assert.Equal(g.HasVib, rtG.HasVib);
        Assert.Equal(g.VibDelay, rtG.VibDelay);
        Assert.Equal(g.VibCmp, rtG.VibCmp);
        Assert.Equal(g.VibShift, rtG.VibShift);
        Assert.Equal(g.WtLen, rtG.WtLen);
        Assert.Equal(g.WtLoop, rtG.WtLoop);
        for (int i = 0; i < g.WtLen; i++)
        {
            Assert.Equal(g.WtWave[i], rtG.WtWave[i]);
            Assert.Equal(g.WtNote[i], rtG.WtNote[i]);
        }
        Assert.Equal(g.PtInit, rtG.PtInit);
        Assert.Equal(g.PtAttTicks, rtG.PtAttTicks);
        Assert.Equal(g.PtAttDelta, rtG.PtAttDelta);
        Assert.Equal(g.PtLfoTicks, rtG.PtLfoTicks);
        Assert.Equal(g.PtLfoSpeed, rtG.PtLfoSpeed);

        Assert.Equal(f.FiltEnabled, rtF.FiltEnabled);
        Assert.Equal(f.FiltMode, rtF.FiltMode);
        Assert.Equal(f.FiltCutoff, rtF.FiltCutoff);
        Assert.Equal(f.FiltRes, rtF.FiltRes);
        Assert.Equal(f.FiltVoiceMask, rtF.FiltVoiceMask);
        Assert.Equal(f.FiltLfoTicks, rtF.FiltLfoTicks);
        Assert.Equal(f.FiltLfoSpeed, rtF.FiltLfoSpeed);
    }

    [Fact]
    public void SidFontCategories_CoversAll128GmProgramsAnd61PercussionNotes()
    {
        var seenCats = new HashSet<string>();
        for (int p = 0; p < 128; p++)
        {
            string cat = SidFontCategories.ForGmProgram(p);
            Assert.False(string.IsNullOrWhiteSpace(cat));
            seenCats.Add(cat);
            Assert.False(string.IsNullOrWhiteSpace(SidFontGmCatalog.GetMelodicName(p)));
        }
        Assert.Equal(16, seenCats.Count);

        for (int n = SidFontGmCatalog.MinPercNote; n <= SidFontGmCatalog.MaxPercNote; n++)
        {
            string name = SidFontGmCatalog.GetPercussionName(n);
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.DoesNotContain("Perc ", name);
        }
        Assert.Equal(61, SidFontGmCatalog.MaxPercNote - SidFontGmCatalog.MinPercNote + 1);
        Assert.Equal(61, SidFontGmCatalog.PercussionNames.Length);
    }

    [Fact]
    public void ProgressTracker_ThreadSafetyEtaRateAndJsonRoundtrip_Works()
    {
        var sinkSnapshots = new List<SidFontProgressSnapshot>();
        var sinkLock = new Lock();
        var sink = new SynchronousProgress(snap =>
        {
            lock (sinkLock)
                sinkSnapshots.Add(snap);
        });

        var clock = new ManualTimeProvider();
        var tracker = new SidFontProgressTracker(totalItems: 20, workerCount: 4, sink: sink, timeProvider: clock);
        tracker.MarkSkipped(4);

        var initialSnap = tracker.GetSnapshot();
        Assert.Equal(0, initialSnap.CompletedItems);
        Assert.Equal(4, initialSnap.SkippedItems);
        Assert.Equal(20, initialSnap.TotalItems);
        Assert.Null(initialSnap.EtaSec); // No completed items yet -> ETA unknown
        Assert.Empty(initialSnap.ActiveWorkers);

        // Simulate 4 concurrent workers updating stages and completing 8 items
        Parallel.For(0, 4, workerId =>
        {
            for (int k = 0; k < 2; k++)
            {
                string label = $"GM{workerId * 2 + k:D3}[mid/long]";
                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Sf2Probe);
                clock.Advance(TimeSpan.FromMilliseconds(10));
                tracker.UpdateWorker(workerId, label, SidFontBuildStage.Search1v, 0.32f);
                clock.Advance(TimeSpan.FromMilliseconds(10));
                tracker.UpdateWorker(workerId, label, SidFontBuildStage.CrossSid, 0.24f);
                tracker.MarkCompleted(workerId, label, 0.24f);
            }
        });

        SidFontProgressSnapshot midSnap = tracker.GetSnapshot();
        Assert.Equal(8, midSnap.CompletedItems);
        Assert.Equal(4, midSnap.SkippedItems);
        Assert.Equal(20, midSnap.TotalItems);
        Assert.True(midSnap.ItemsPerMin > 0.0);
        Assert.NotNull(midSnap.EtaSec);
        Assert.True(midSnap.EtaSec!.Value > 0.0); // 8 remaining items
        Assert.Equal(0.24f, midSnap.LastBestLoss);
        Assert.False(string.IsNullOrWhiteSpace(midSnap.LastCompletedLabel));
        Assert.Empty(midSnap.ActiveWorkers); // All workers marked Done

        // Verify ActiveWorkers lists in-flight worker and JSON serialization roundtrip
        tracker.UpdateWorker(2, "GM010[high/short]", SidFontBuildStage.FilterGrid, 0.19f);
        SidFontProgressSnapshot activeSnap = tracker.GetSnapshot();
        Assert.Single(activeSnap.ActiveWorkers);
        Assert.Equal(2, activeSnap.ActiveWorkers[0].WorkerId);
        Assert.Equal("GM010[high/short]", activeSnap.ActiveWorkers[0].ItemLabel);
        Assert.Equal(SidFontBuildStage.FilterGrid, activeSnap.ActiveWorkers[0].Stage);
        Assert.Equal(0.19f, activeSnap.ActiveWorkers[0].CurrentLoss);

        string json = JsonSerializer.Serialize(activeSnap, SidFontJson.Options);
        Assert.Contains("\"completed_items\": 8", json);
        Assert.Contains("\"stage\": \"FilterGrid\"", json);

        var roundtrip = JsonSerializer.Deserialize<SidFontProgressSnapshot>(json, SidFontJson.Options);
        Assert.NotNull(roundtrip);
        Assert.Equal(activeSnap.CompletedItems, roundtrip!.CompletedItems);
        Assert.Equal(activeSnap.TotalItems, roundtrip.TotalItems);
        Assert.Equal(activeSnap.SkippedItems, roundtrip.SkippedItems);
        Assert.Single(roundtrip.ActiveWorkers);
        Assert.Equal(SidFontBuildStage.FilterGrid, roundtrip.ActiveWorkers[0].Stage);

        // Complete remaining 8 items -> ETA becomes 0.0
        for (int i = 0; i < 8; i++)
            tracker.MarkCompleted(i % 4, $"PERC{35 + i:D2}", 0.50f);

        SidFontProgressSnapshot finalSnap = tracker.GetSnapshot();
        Assert.Equal(16, finalSnap.CompletedItems);
        Assert.Equal(0.0, finalSnap.EtaSec);
        Assert.True(sinkSnapshots.Count >= 16);
    }

    [Fact]
    public void TotalRestarts_ArchiveRoundtripAndSplitMix64SeedUniqueness_Works()
    {
        // 1. SplitMix64 seed offset uniqueness & determinism across 64 restart passes
        ulong baseSeed = 1364UL;
        var seen = new HashSet<ulong>();
        for (int prevRestarts = 0; prevRestarts < 64; prevRestarts++)
        {
            ulong s1 = SidFontSeedHelper.ComputeSeedForRestartPass(baseSeed, prevRestarts);
            ulong s2 = SidFontSeedHelper.ComputeSeedForRestartPass(baseSeed, prevRestarts);
            Assert.Equal(s1, s2);
            Assert.True(seen.Add(s1), $"Duplicate SplitMix64 seed at prevRestarts={prevRestarts}");
        }
        Assert.NotEqual(
            SidFontSeedHelper.ComputeSeedForRestartPass(baseSeed, 1),
            SidFontSeedHelper.ComputeSeedForRestartPass(baseSeed + 1, 1));

        // 2. TotalRestarts roundtrips through JSON + .sidfont archive
        var g = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var cell = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            TotalRestarts = 12,
            Tiers =
            [
                new SidFontTier
                {
                    Kind = SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = ["8580"],
                    Loss = 0.25f,
                    Layers = [SidFontLayer.FromNative(in g, default)],
                }
            ],
        };

        string json = JsonSerializer.Serialize(cell, SidFontJson.Options);
        Assert.Contains("\"total_restarts\": 12", json);

        var font = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "restarts_test", Name = "Restarts Test" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:040",
                        Name = "Violin",
                        Category = SidFontCategories.ForGmProgram(40),
                        GmProgram = 40,
                        Cells = [cell],
                    }
                ],
            },
        };

        string path = Path.Combine(_tempDir, "restarts.sidfont");
        SidFontArchive.Save(path, font);
        SidFontFile loaded = SidFontArchive.Load(path);
        Assert.Equal(12, loaded.Bank.Entries[0].Cells[0].TotalRestarts);

        // 3. Drum pass budget parity with Restarts & MaxRestarts
        Assert.Equal(1, SidFontBuilderService.ComputeDrumPassBudget(0, 0, 0));
        Assert.Equal(4, SidFontBuilderService.ComputeDrumPassBudget(4, 0, 10));
        Assert.Equal(4, SidFontBuilderService.ComputeDrumPassBudget(4, 10, 2));
        Assert.Equal(2, SidFontBuilderService.ComputeDrumPassBudget(4, 10, 8));
        Assert.Equal(0, SidFontBuilderService.ComputeDrumPassBudget(4, 10, 10));
        Assert.Equal(0, SidFontBuilderService.ComputeDrumPassBudget(4, 10, 15));
    }

    [Fact]
    public void SustainedDurationSpec_ParsingAndSustainRatio_Works()
    {
        string[] parsed = SidFontDurationSpecs.Parse("short,long,sustained");
        Assert.Equal(["short", "long", "sustained"], parsed);
        Assert.Equal((2, 2.40f), SidFontDurationSpecs.Specs["sustained"]);
        Assert.Throws<ArgumentException>(() => SidFontDurationSpecs.Parse("short,invalid"));

        const int sr = 22050;
        int len = (int)(1.25 * sr);

        // Decaying percussive probe -> sustainRatio < 0.25 -> auto-skip
        var decaying = new float[len];
        for (int i = 0; i < len; i++)
        {
            double t = (double)i / sr;
            decaying[i] = (float)(0.85 * Math.Exp(-t * 10.0) * Math.Sin(2.0 * Math.PI * 220.0 * t));
        }
        float decayRatio = SidFontDurationSpecs.ComputeSustainRatio(decaying, sr);
        Assert.True(decayRatio < SidFontDurationSpecs.SustainedMinRatio, $"Expected decaying ratio < 0.25, got {decayRatio}");

        // Sustained organ/string probe -> sustainRatio >= 0.25 -> keep
        var sustained = new float[len];
        for (int i = 0; i < len; i++)
        {
            double t = (double)i / sr;
            double gate = t <= 1.00 ? 1.0 : Math.Exp(-(t - 1.00) * 12.0);
            sustained[i] = (float)(0.85 * gate * Math.Sin(2.0 * Math.PI * 220.0 * t));
        }
        float sustainRatio = SidFontDurationSpecs.ComputeSustainRatio(sustained, sr);
        Assert.True(sustainRatio >= SidFontDurationSpecs.SustainedMinRatio, $"Expected sustained ratio >= 0.25, got {sustainRatio}");
    }

    [Fact]
    public void ComputeGainDb_MeasuresMakeupGainClampsAndHandlesSilence()
    {
        var sf2 = new float[2048];
        var sidEqual = new float[2048];
        var sidHalf = new float[2048];
        var sidDouble = new float[2048];
        var sidTiny = new float[2048];
        var sidHuge = new float[2048];

        for (int i = 0; i < sf2.Length; i++)
        {
            double s = Math.Sin(2.0 * Math.PI * 440.0 * i / 48000.0);
            sf2[i] = (float)(0.4 * s);
            sidEqual[i] = (float)(0.4 * s);
            sidHalf[i] = (float)(0.2 * s);
            sidDouble[i] = (float)(0.8 * s);
            sidTiny[i] = (float)(0.002 * s);
            sidHuge[i] = (float)(40.0 * s);
        }

        Assert.Equal(0f, SidFontVisuals.ComputeGainDb(sf2, sidEqual));
        Assert.InRange(SidFontVisuals.ComputeGainDb(sf2, sidHalf), 5.9f, 6.1f);   // +6.0 dB makeup
        Assert.InRange(SidFontVisuals.ComputeGainDb(sf2, sidDouble), -6.1f, -5.9f); // -6.0 dB makeup
        Assert.Equal(24.0f, SidFontVisuals.ComputeGainDb(sf2, sidTiny));            // Clamped +24
        Assert.Equal(-24.0f, SidFontVisuals.ComputeGainDb(sf2, sidHuge));           // Clamped -24
        Assert.Equal(0f, SidFontVisuals.ComputeGainDb(new float[256], sidEqual));   // Silent SF2 -> 0
        Assert.Equal(0f, SidFontVisuals.ComputeGainDb(sf2, new float[256]));        // Silent SID -> 0
    }

    [Fact]
    public void CellAliases_ZipRoundtripBackcompatResolveAndCycleSafety_Works()
    {
        var g = MakeSampleGenome(ad: 0x09, sr: 0xA2, ptInit: 0x0800, wtWave0: 0x21, wtNote0: 0x00, wtWave1: 0x20, wtNote1: 0x00);
        var tier = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            Loss = 0.28f,
            LoudnessDb = -3.4f,
            Layers = [SidFontLayer.FromNative(in g, default)],
        };
        var legacyTierNoLoudness = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            Loss = 0.30f,
            Layers = [SidFontLayer.FromNative(in g, default)],
        };

        var shortCell = new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Effort = "thorough", Tiers = [tier] };
        var longCell = new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Effort = "exhaustive", Tiers = [tier] };
        var legacyCellNoEffort = new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "retrigger", Tiers = [legacyTierNoLoudness] };

        // 1. Key formatting & parsing
        string sustKey = SidFontCellKey.Format("MID", "Sustained", "Mid", "Retrigger");
        string longKey = SidFontCellKey.Format("mid", "long", "mid", "retrigger");
        string legKey = SidFontCellKey.Format("mid", "long", "mid", "legato");
        Assert.Equal("mid/sustained/mid/retrigger", sustKey);
        Assert.True(SidFontCellKey.TryParse(sustKey, out var r, out var d, out var v, out var a));
        Assert.Equal(("mid", "sustained", "mid", "retrigger"), (r, d, v, a));

        // 2. Entry with explicit aliases (including 2-hop chain and a 2-node cycle) + entry without aliases (null backcompat)
        var entryWithAliases = new SidFontEntry
        {
            Id = "gm:012",
            Name = "Marimba",
            Category = SidFontCategories.ForGmProgram(12),
            GmProgram = 12,
            Cells = [shortCell, longCell],
            Aliases = new Dictionary<string, SidFontCellAlias>
            {
                [sustKey] = new() { Target = longKey, Reason = "percussive_decay", EvalLoss = 0.295f, DeltaLoss = 0.015f, TotalRestarts = 2 },
                [legKey] = new() { Target = longKey, Reason = "legato_identical", EvalLoss = 0.280f, DeltaLoss = 0f },
                ["mid/sustained/hard/retrigger"] = new() { Target = sustKey, Reason = "velocity_invariant" },
                ["high/sustained/mid/retrigger"] = new() { Target = "high/sustained/hard/retrigger", Reason = "cycle_a" },
                ["high/sustained/hard/retrigger"] = new() { Target = "high/sustained/mid/retrigger", Reason = "cycle_b" },
            },
        };
        var legacyEntryNoAliases = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Legacy Piano",
            Category = SidFontCategories.ForGmProgram(0),
            GmProgram = 0,
            Cells = [legacyCellNoEffort],
            Aliases = null,
        };

        // Backwards compatibility: legacy JSON without "aliases", "effort", or tier "loudness_db" deserializes cleanly
        string legacyJson = JsonSerializer.Serialize(legacyEntryNoAliases, SidFontJson.Options);
        Assert.DoesNotContain("\"aliases\"", legacyJson);
        Assert.DoesNotContain("\"effort\"", legacyJson);
        Assert.DoesNotContain("\"loudness_db\": -", legacyJson);
        var legacyRoundtrip = JsonSerializer.Deserialize<SidFontEntry>(legacyJson, SidFontJson.Options);
        Assert.NotNull(legacyRoundtrip);
        Assert.Null(legacyRoundtrip!.Aliases);
        Assert.Null(legacyRoundtrip.Cells[0].Effort);
        Assert.Null(legacyRoundtrip.Cells[0].Tiers[0].LoudnessDb);

        var legacyAlias = JsonSerializer.Deserialize<SidFontCellAlias>("""{"target":"mid/long/mid/retrigger","reason":"percussive_decay"}""", SidFontJson.Options);
        Assert.NotNull(legacyAlias);
        Assert.Null(legacyAlias!.EvalLoss);
        Assert.Null(legacyAlias.DeltaLoss);
        Assert.Equal(0, legacyAlias.TotalRestarts);

        // 3. ZIP Save/Load roundtrip preserves Aliases
        string path = Path.Combine(_tempDir, "aliases.sidfont");
        SidFontArchive.Save(path, new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "alias_test", Name = "Alias Test" },
            Bank = new SidFontBank { Entries = [entryWithAliases, legacyEntryNoAliases] },
        });
        SidFontFile loaded = SidFontArchive.Load(path);
        var stack = new SidFontStack([loaded]);

        // Exact match -> IsExactMatch = true, ResolvedAlias = null, Effort & per-tier LoudnessDb roundtrip
        var exactRes = stack.ResolveGmProgram(12, "mid", "short", "mid", "retrigger");
        Assert.NotNull(exactRes);
        Assert.True(exactRes!.IsExactMatch);
        Assert.Null(exactRes.ResolvedAlias);
        Assert.Equal("short", exactRes.Cell.Duration);
        Assert.Equal("thorough", exactRes.Cell.Effort);
        Assert.Equal(-3.4f, exactRes.Cell.Tiers[0].LoudnessDb);

        // Explicit alias: sustained -> long (percussive_decay) + EvalLoss/DeltaLoss/TotalRestarts roundtrip
        var aliasRes = stack.ResolveGmProgram(12, "mid", "sustained", "mid", "retrigger");
        Assert.NotNull(aliasRes);
        Assert.False(aliasRes!.IsExactMatch);
        Assert.NotNull(aliasRes.ResolvedAlias);
        Assert.Equal("percussive_decay", aliasRes.ResolvedAlias!.Reason);
        Assert.Equal(longKey, aliasRes.ResolvedAlias.Target);
        Assert.Equal(0.295f, aliasRes.ResolvedAlias.EvalLoss);
        Assert.Equal(0.015f, aliasRes.ResolvedAlias.DeltaLoss);
        Assert.Equal(2, aliasRes.ResolvedAlias.TotalRestarts);
        Assert.Equal("long", aliasRes.Cell.Duration);

        // Legato identical alias with omitted default TotalRestarts == 0
        var legAliasRes = stack.ResolveGmProgram(12, "mid", "long", "mid", "legato");
        Assert.NotNull(legAliasRes?.ResolvedAlias);
        Assert.Equal("legato_identical", legAliasRes!.ResolvedAlias!.Reason);
        Assert.Equal(0.280f, legAliasRes.ResolvedAlias.EvalLoss);
        Assert.Equal(0f, legAliasRes.ResolvedAlias.DeltaLoss);
        Assert.Equal(0, legAliasRes.ResolvedAlias.TotalRestarts);

        // Multi-hop alias: mid/sustained/hard/retrigger -> mid/sustained/mid/retrigger -> mid/long/mid/retrigger
        var multiHop = stack.ResolveGmProgram(12, "mid", "sustained", "hard", "retrigger");
        Assert.NotNull(multiHop);
        Assert.False(multiHop!.IsExactMatch);
        Assert.NotNull(multiHop.ResolvedAlias);
        Assert.Equal("velocity_invariant", multiHop.ResolvedAlias!.Reason);
        Assert.Equal("long", multiHop.Cell.Duration);

        // Cycle safety: cycle_a <-> cycle_b terminates immediately and falls back to heuristic without hanging
        var cycleRes = stack.ResolveGmProgram(12, "high", "sustained", "mid", "retrigger");
        Assert.NotNull(cycleRes);
        Assert.False(cycleRes!.IsExactMatch);
        Assert.Null(cycleRes.ResolvedAlias);

        // Heuristic fallback when neither exact cell nor alias exists
        var heuristicRes = stack.ResolveGmProgram(0, "low", "short", "mid", "retrigger");
        Assert.NotNull(heuristicRes);
        Assert.False(heuristicRes!.IsExactMatch);
        Assert.Null(heuristicRes.ResolvedAlias);
        Assert.Equal("long", heuristicRes.Cell.Duration);
    }

    [Fact]
    public async Task EntryUpdatedUtc_AndBuilderServicePauseResumeSubProgress_Work()
    {
        // 1. SidFontEntry.UpdatedUtc roundtrip & null backwards-compat
        var entryWithTs = new SidFontEntry
        {
            Id = "gm:001",
            Name = "Bright Acoustic Piano",
            Category = SidFontCategories.ForGmProgram(1),
            GmProgram = 1,
            UpdatedUtc = "2026-12-03T07:30:00.0000000Z",
        };
        var entryWithoutTs = new SidFontEntry
        {
            Id = "gm:002",
            Name = "Electric Grand Piano",
            Category = SidFontCategories.ForGmProgram(2),
            GmProgram = 2,
            UpdatedUtc = null,
        };

        string noTsJson = JsonSerializer.Serialize(entryWithoutTs, SidFontJson.Options);
        Assert.DoesNotContain("\"updated_utc\"", noTsJson);
        var noTsRt = JsonSerializer.Deserialize<SidFontEntry>(noTsJson, SidFontJson.Options);
        Assert.Null(noTsRt!.UpdatedUtc);

        string tsPath = Path.Combine(_tempDir, "entry_ts.sidfont");
        SidFontArchive.Save(tsPath, new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "ts_test", Name = "TS Test" },
            Bank = new SidFontBank { Entries = [entryWithTs, entryWithoutTs] },
        });
        SidFontFile tsLoaded = SidFontArchive.Load(tsPath);
        Assert.Equal("2026-12-03T07:30:00.0000000Z", tsLoaded.Bank.Entries[0].UpdatedUtc);
        Assert.Null(tsLoaded.Bank.Entries[1].UpdatedUtc);

        // 2. SidFontBuilderService Pause/Resume & CancellationToken
        var service = new SidFontBuilderService();
        Assert.False(service.IsPaused);
        service.Pause();
        Assert.True(service.IsPaused);
        service.Resume();
        Assert.False(service.IsPaused);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RunAsync(new SidFontBuildOptions { Sf2Path = "dummy.sf2", OutputPath = "out.sidfont" }, cts.Token));

        // 3. DecodeWorkerSubProgress bit-unpacking
        Assert.Null(SidFontBuilderService.DecodeWorkerSubProgress(0));
        uint lossBits = BitConverter.SingleToUInt32Bits(0.245f);
        ulong packed = (3UL << 56) | (16UL << 48) | (4UL << 40) | (75UL << 32) | lossBits;
        SidFontWorkerSubProgress? decoded = SidFontBuilderService.DecodeWorkerSubProgress(packed);
        Assert.NotNull(decoded);
        Assert.Equal("FunnelS2", decoded!.Value.SubStage);
        Assert.Equal(16, decoded.Value.FunnelTotal);
        Assert.Equal(4, decoded.Value.FunnelActive);
        Assert.Equal(75, decoded.Value.SubPercent);
        Assert.Equal(0.245f, decoded.Value.BestLoss);

        ulong packedNaN = (9UL << 56) | (0UL << 48) | (0UL << 40) | (50UL << 32) | BitConverter.SingleToUInt32Bits(float.NaN);
        SidFontWorkerSubProgress? decodedNaN = SidFontBuilderService.DecodeWorkerSubProgress(packedNaN);
        Assert.NotNull(decodedNaN);
        Assert.Equal("Cross2v", decodedNaN!.Value.SubStage);
        Assert.Null(decodedNaN.Value.BestLoss);
    }

    [Fact]
    public void VelocityTimbreInvariance_HelpersAndEquivalence_Work()
    {
        // 1. Velocity band -> MIDI / VelocityDyn mapping
        Assert.Equal((byte)48, SidFontBuilderService.VelocityBandToMidi("soft"));
        Assert.Equal((byte)96, SidFontBuilderService.VelocityBandToMidi("MID"));
        Assert.Equal((byte)127, SidFontBuilderService.VelocityBandToMidi("hard"));
        Assert.Throws<ArgumentException>(() => SidFontBuilderService.VelocityBandToMidi("unknown"));

        Assert.Equal(0.40f, SidFontBuilderService.VelocityBandToDyn("soft"), 3);
        Assert.Equal(0.80f, SidFontBuilderService.VelocityBandToDyn("mid"), 3);
        Assert.Equal(1.00f, SidFontBuilderService.VelocityBandToDyn("hard"), 3);

        // 2. Purely loudness-scaled identical timbre -> equivalent (true)
        const int sr = 22050;
        const int n = sr; // 1.0 s
        var midWav = new float[n];
        var softSameTimbre = new float[n];
        var hardBrightTimbre = new float[n];
        for (int i = 0; i < n; i++)
        {
            double t = (double)i / sr;
            double env = Math.Exp(-2.2 * t);
            double baseSig = Math.Sin(2.0 * Math.PI * 220.0 * t) + 0.35 * Math.Sin(2.0 * Math.PI * 440.0 * t);
            midWav[i] = (float)(0.75 * env * baseSig);
            softSameTimbre[i] = (float)(0.25 * env * baseSig);

            // Distinct spectral brightness + faster decay envelope
            double fastEnv = Math.Exp(-8.0 * t);
            double brightSig = Math.Sin(2.0 * Math.PI * 220.0 * t)
                             + 0.90 * Math.Sin(2.0 * Math.PI * 1320.0 * t)
                             + 0.75 * Math.Sin(2.0 * Math.PI * 2640.0 * t);
            hardBrightTimbre[i] = (float)(0.65 * fastEnv * brightSig);
        }

        bool same = SidFontBuilderService.AreVelocityTimbresEquivalent(
            softSameTimbre, midWav, sr, out float sameErbDiff, out float sameEnvCorr);
        Assert.True(same, $"Expected pure gain scale to be timbre-equivalent, got dERB={sameErbDiff}, r={sameEnvCorr}");
        Assert.True(sameErbDiff < 1.0f);
        Assert.True(sameEnvCorr >= 0.96f);

        bool diff = SidFontBuilderService.AreVelocityTimbresEquivalent(
            hardBrightTimbre, midWav, sr, out float diffErbDiff, out float diffEnvCorr);
        Assert.False(diff, $"Expected bright/fast-decay waveform to differ, got dERB={diffErbDiff}, r={diffEnvCorr}");
    }

    [Fact]
    public void SelectCrossCellSeed_PriorityOrder_Works()
    {
        static SidFontCell MakeCell(
            string reg,
            string dur,
            string vel,
            byte adMarker,
            bool filteredBest1v = false,
            string articulation = "retrigger")
        {
            var dryG = MakeSampleGenome(adMarker, 0x84, 0x0500, 0x11, 0x00, 0x00, 0x00);
            var dryF = new NativeFilterSpec();
            var dryLayer = SidFontLayer.FromNative(in dryG, in dryF, "8580");
            var tiers = new List<SidFontTier>
            {
                new()
                {
                    Kind = SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = false,
                    Loss = 0.45f,
                    TableCost = dryLayer.ComputeTableCost(),
                    Layers = [dryLayer],
                },
            };

            if (filteredBest1v)
            {
                var filtG = MakeSampleGenome((byte)(adMarker + 1), 0x84, 0x0500, 0x21, 0x00, 0x00, 0x00);
                var filtF = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 1, FiltCutoff = 0x42, FiltRes = 0x30 };
                var filtLayer = SidFontLayer.FromNative(in filtG, in filtF, "8580");
                tiers.Add(new SidFontTier
                {
                    Kind = SidFontTierKinds.Filtered1v,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = true,
                    Loss = 0.30f,
                    TableCost = filtLayer.ComputeTableCost(),
                    Layers = [filtLayer],
                });
            }

            // Add an even-lower-loss 2V tier that must NOT be chosen over best 1V
            var g2v = MakeSampleGenome(0xFE, 0x84, 0x0500, 0x41, 0x00, 0x00, 0x00);
            var f2v = new NativeFilterSpec();
            var l2v = SidFontLayer.FromNative(in g2v, in f2v, "8580");
            tiers.Add(new SidFontTier
            {
                Kind = SidFontTierKinds.SameChip2v,
                Voices = 2,
                Chips = ["8580", "8580"],
                NeedsFilter = false,
                Loss = 0.15f,
                TableCost = l2v.ComputeTableCost(),
                Layers = [l2v],
            });

            return new SidFontCell
            {
                Register = reg,
                Duration = dur,
                VelocityBand = vel,
                Articulation = articulation,
                Tiers = tiers,
            };
        }

        // 0. Empty -> null
        Assert.Null(SidFontBuilderService.SelectCrossCellSeed([], "mid", "short", "mid"));

        // Different register or legato-only cells are ignored -> null
        SidFontCell lowLongMid = MakeCell("low", "long", "mid", 0x10);
        SidFontCell midShortMidLegato = MakeCell("mid", "short", "mid", 0x20, articulation: "legato");
        Assert.Null(SidFontBuilderService.SelectCrossCellSeed([lowLongMid, midShortMidLegato], "mid", "short", "mid"));

        // 1. Fallback to (reg, "long", "mid") when (reg, dur, "mid") is absent; picks best 1V (Filtered1v if better than Dry1v, never 2V)
        SidFontCell midLongMid = MakeCell("mid", "long", "mid", 0x30, filteredBest1v: true);
        var fromLongMid = SidFontBuilderService.SelectCrossCellSeed([lowLongMid, midLongMid], "mid", "short", "mid");
        Assert.NotNull(fromLongMid);
        Assert.Equal((byte)0x31, fromLongMid!.Value.Genome.Ad);
        Assert.Equal((byte)1, fromLongMid.Value.Filter.FiltEnabled);
        Assert.Equal((byte)0x42, fromLongMid.Value.Filter.FiltCutoff);

        // Also falls back to (reg, "long", "mid") for velocity "soft" if (reg, "short", "mid") doesn't exist
        var fallbackForSoft = SidFontBuilderService.SelectCrossCellSeed([midLongMid], "mid", "short", "soft");
        Assert.NotNull(fallbackForSoft);
        Assert.Equal((byte)0x31, fallbackForSoft!.Value.Genome.Ad);

        // 2. (reg, dur, "mid") takes priority over (reg, "long", "mid") for velocity "soft"
        SidFontCell midShortMid = MakeCell("mid", "short", "mid", 0x50, filteredBest1v: false);
        var fromSameDurMid = SidFontBuilderService.SelectCrossCellSeed([midLongMid, midShortMid], "mid", "short", "soft");
        Assert.NotNull(fromSameDurMid);
        Assert.Equal((byte)0x50, fromSameDurMid!.Value.Genome.Ad);
        Assert.Equal((byte)0, fromSameDurMid.Value.Filter.FiltEnabled);

        // 3. Own existing cell (reg, dur, vel) takes top priority over both (reg, dur, "mid") and (reg, "long", "mid")
        SidFontCell ownMidShortSoft = MakeCell("mid", "short", "soft", 0x70, filteredBest1v: false);
        var fromOwn = SidFontBuilderService.SelectCrossCellSeed([midLongMid, midShortMid, ownMidShortSoft], "mid", "short", "soft");
        Assert.NotNull(fromOwn);
        Assert.Equal((byte)0x70, fromOwn!.Value.Genome.Ad);
    }

    [Fact]
    public void PercussiveLegatoCompanionAndMultiHopAliasResolution_Work()
    {
        static SidFontCell MakeDummyCell(string reg, string dur, string vel, string art, float loss)
        {
            var g = MakeSampleGenome(0x11, 0x84, 0x0500, 0x11, 0x00, 0x00, 0x00);
            var f = new NativeFilterSpec();
            var layer = SidFontLayer.FromNative(in g, in f, "8580");
            return new SidFontCell
            {
                Register = reg,
                Duration = dur,
                VelocityBand = vel,
                Articulation = art,
                Tiers =
                [
                    new SidFontTier
                    {
                        Kind = SidFontTierKinds.Dry1v,
                        Voices = 1,
                        Chips = ["8580"],
                        Loss = loss,
                        TableCost = layer.ComputeTableCost(),
                        Layers = [layer],
                    },
                ],
            };
        }

        SidFontCell longMidRetrig = MakeDummyCell("mid", "long", "mid", "retrigger", 0.31f);
        SidFontCell longSoftLegato = MakeDummyCell("mid", "long", "soft", "legato", 0.34f);
        SidFontCell sustHardLegatoReal = MakeDummyCell("mid", "sustained", "hard", "legato", 0.29f);

        var entry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            Category = "Piano",
            GmProgram = 0,
            Cells = [longMidRetrig, longSoftLegato, sustHardLegatoReal],
            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/sustained/mid/retrigger"] = new() { Target = "mid/long/mid/retrigger", Reason = "percussive_decay" },
                ["mid/sustained/soft/retrigger"] = new() { Target = "mid/long/soft/retrigger", Reason = "percussive_decay" },
                ["mid/sustained/hard/retrigger"] = new() { Target = "mid/long/hard/retrigger", Reason = "percussive_decay" },
                ["mid/long/mid/legato"] = new() { Target = "mid/long/mid/retrigger", Reason = "legato_identical", EvalLoss = 0.31f, DeltaLoss = 0f },
                // Cycle + 5-hop overflow test keys
                ["low/sustained/soft/retrigger"] = new() { Target = "low/sustained/soft/legato", Reason = "velocity_invariant" },
                ["low/sustained/soft/legato"] = new() { Target = "low/sustained/soft/retrigger", Reason = "percussive_decay" },
            },
        };

        // 1. EnsureCompanionPercussiveLegatoAliases adds sustained/legato -> long/legato when missing, skips when real cell exists
        SidFontEntry updated = SidFontBuilderService.EnsureCompanionPercussiveLegatoAliases(entry);
        Assert.NotNull(updated.Aliases);

        Assert.True(updated.Aliases!.TryGetValue("mid/sustained/mid/legato", out SidFontCellAlias? sustMidLeg));
        Assert.Equal("mid/long/mid/legato", sustMidLeg!.Target);
        Assert.Equal("percussive_decay", sustMidLeg.Reason);
        Assert.Null(sustMidLeg.EvalLoss);

        Assert.True(updated.Aliases.TryGetValue("mid/sustained/soft/legato", out SidFontCellAlias? sustSoftLeg));
        Assert.Equal("mid/long/soft/legato", sustSoftLeg!.Target);
        Assert.Equal("percussive_decay", sustSoftLeg.Reason);

        // Real sustained/hard/legato cell exists -> companion alias MUST NOT be created
        Assert.False(updated.Aliases.ContainsKey("mid/sustained/hard/legato"));

        // Non-percussive_decay alias (velocity_invariant) does NOT generate a companion alias
        Assert.False(updated.Aliases.ContainsKey("low/sustained/soft/legato") && updated.Aliases["low/sustained/soft/legato"].Target == "low/long/soft/legato");

        // 2. Multi-hop target resolution:
        // Direct target (0 hops)
        Assert.Same(longSoftLegato, SidFontBuilderService.ResolveAliasTargetCell(updated, "mid/long/soft/legato"));
        // 1 hop: sustained/soft/legato -> long/soft/legato
        Assert.Same(longSoftLegato, SidFontBuilderService.ResolveAliasTargetCell(updated, "mid/sustained/soft/legato"));
        // 2 hops: sustained/mid/legato -> long/mid/legato -> long/mid/retrigger
        Assert.Same(longMidRetrig, SidFontBuilderService.ResolveAliasTargetCell(updated, "mid/sustained/mid/legato"));
        // Cycle guard -> null (must not infinite loop)
        Assert.Null(SidFontBuilderService.ResolveAliasTargetCell(updated, "low/sustained/soft/retrigger"));
    }

    [Fact]
    public void PruneAliasZombieCells_PrunesChainedSustainedVelocityZombieAndKeepsDanglingFallback()
    {
        var g = MakeSampleGenome(0x09, 0xF5, 0x0580, 0x41, 0x00, 0x41, 0x00);
        g.WtLen = 1;
        g.FirstWave = 0xFF;
        NativeFilterSpec f = default;
        var layer = SidFontLayer.FromNative(in g, in f, "8580", 0f, 15);
        SidFontCell MakeCell(string reg, string dur, string vel, string art, float loss) => new()
        {
            Register = reg,
            Duration = dur,
            VelocityBand = vel,
            Articulation = art,
            Tiers =
            [
                new SidFontTier
                {
                    Kind = SidFontTierKinds.Dry1v,
                    Voices = 1,
                    Chips = ["8580"],
                    Loss = loss,
                    TableCost = layer.ComputeTableCost(),
                    Layers = [layer],
                },
            ],
        };

        var entry = new SidFontEntry
        {
            Id = "gm:034",
            Name = "Electric Bass (pick)",
            Category = "Bass",
            GmProgram = 34,
            Cells =
            [
                MakeCell("low", "long", "mid", "retrigger", 0.30f),
                // Stale zombie real cells where aliases were later recorded:
                MakeCell("low", "long", "soft", "retrigger", 0.85f),
                MakeCell("low", "sustained", "soft", "retrigger", 1.30f),
                // Real cell whose skip-alias points to a missing/dangling target must NOT be pruned:
                MakeCell("high", "sustained", "hard", "retrigger", 0.90f),
            ],
            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
            {
                ["low/long/soft/retrigger"] = new() { Target = "low/long/mid/retrigger", Reason = "velocity_invariant" },
                ["low/sustained/soft/retrigger"] = new() { Target = "low/long/soft/retrigger", Reason = "percussive_decay" },
                ["high/sustained/hard/retrigger"] = new() { Target = "high/long/hard/retrigger", Reason = "percussive_decay" },
            },
        };

        SidFontEntry pruned = SidFontBuilderService.PruneAliasZombieCells(entry, out bool changed);
        Assert.True(changed);
        Assert.Equal(2, pruned.Cells.Count);
        Assert.Contains(pruned.Cells, c => c.Register == "low" && c.Duration == "long" && c.VelocityBand == "mid");
        Assert.Contains(pruned.Cells, c => c.Register == "high" && c.Duration == "sustained" && c.VelocityBand == "hard");
        Assert.DoesNotContain(pruned.Cells, c => c.Register == "low" && c.Duration == "sustained" && c.VelocityBand == "soft");
        Assert.DoesNotContain(pruned.Cells, c => c.Register == "low" && c.Duration == "long" && c.VelocityBand == "soft");

        SidFontCell? resolved = SidFontBuilderService.ResolveAliasTargetCell(pruned, "low/sustained/soft/retrigger", maxHops: 6);
        Assert.NotNull(resolved);
        Assert.Equal("mid", resolved!.VelocityBand);
        Assert.Equal("long", resolved.Duration);
    }

    [Fact]
    public void RenderTierStereoSequence_RendersChordAndChannelSteal()
    {
        var g = MakeSampleGenome(0x09, 0xF5, 0x0580, 0x41, 0x00, 0x41, 0x00);
        g.WtLen = 1;
        g.FirstWave = 0xFF;
        var f = MakeSampleFilter(0x90, 0x52, 4, 0x07);
        var tier = new SidFontTier
        {
            Kind = SidFontTierKinds.CrossSid2v,
            Voices = 2,
            Chips = ["8580", "8580"],
            NeedsFilter = true,
            Layers =
            [
                SidFontLayer.FromNative(in g, in f, "8580", 0f, 15),
                SidFontLayer.FromNative(in g, in f, "8580", 6f, 15),
            ],
        };

        SidSequenceNoteInput[] chord =
        [
            new(0.0f, 0.35f, 60, 0.9f, Channel: -1),
            new(0.0f, 0.35f, 64, 0.9f, Channel: -1),
            new(0.0f, 0.35f, 67, 0.9f, Channel: -1),
            new(0.38f, 0.25f, 72, 0.9f, Channel: 0),
        ];

        float[] pcm = SidFontRenderer.RenderTierStereoSequence(tier, chord, 0.80f, multispeed: 1, sampleRate: 48000);
        Assert.Equal((int)Math.Round(0.80f * 48000) * 2, pcm.Length);
        float maxAbs = 0f;
        for (int i = 0; i < pcm.Length; i++)
        {
            Assert.True(float.IsFinite(pcm[i]));
            maxAbs = Math.Max(maxAbs, Math.Abs(pcm[i]));
        }
        Assert.InRange(maxAbs, 0.02f, 1.0001f);
    }

    [Fact]
    public void SidFontAutotuneHook_FeatureClassificationAndMultiSidLayering_Work()
    {
        // 1. Classification helpers
        Assert.Equal("low", SidFontAutotuneHook.ClassifyRegister(40));
        Assert.Equal("mid", SidFontAutotuneHook.ClassifyRegister(60));
        Assert.Equal("high", SidFontAutotuneHook.ClassifyRegister(76));

        Assert.Equal("short", SidFontAutotuneHook.ClassifyDuration(0.18));
        Assert.Equal("long", SidFontAutotuneHook.ClassifyDuration(0.90));
        Assert.Equal("sustained", SidFontAutotuneHook.ClassifyDuration(2.20));

        Assert.Equal("soft", SidFontAutotuneHook.ClassifyVelocity(48, 0.40));
        Assert.Equal("mid", SidFontAutotuneHook.ClassifyVelocity(96, 0.80));
        Assert.Equal("hard", SidFontAutotuneHook.ClassifyVelocity(127, 1.00));

        // 2. Build a pack containing 1V, CrossSid2v, CrossSid3v Piano + GM Drum 36
        var gBase = MakeSampleGenome(0x1B, 0xA6, 0x0580, 0x41, 0x00, 0x00, 0x00);
        gBase.WtLen = 1;
        var gLayer2 = MakeSampleGenome(0x2C, 0x95, 0x0640, 0x21, 0x00, 0x00, 0x00);
        gLayer2.WtLen = 1;
        var gLayer3 = MakeSampleGenome(0x3D, 0x84, 0x0720, 0x41, 0x00, 0x00, 0x00);
        gLayer3.WtLen = 1;
        var fFilt = MakeSampleFilter(0x90, 0x58, 3, 0x07);
        var fDry = new NativeFilterSpec();

        var layer1v = SidFontLayer.FromNative(in gBase, in fFilt, "8580");
        var layer2v0 = SidFontLayer.FromNative(in gBase, in fFilt, "8580", 0f, 15);
        var layer2v1 = SidFontLayer.FromNative(in gLayer2, in fDry, "8580", 7f, 12);
        var layer3v2 = SidFontLayer.FromNative(in gLayer3, in fFilt, "8580", -6f, 11);

        var pianoCell = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            VelocityBand = "mid",
            Articulation = "retrigger",
            LoudnessDb = -2.5f,
            Tiers =
            [
                new SidFontTier
                {
                    Kind = SidFontTierKinds.Filtered1v,
                    Voices = 1,
                    Chips = ["8580"],
                    NeedsFilter = true,
                    Loss = 0.25f,
                    LoudnessDb = -2.5f,
                    TableCost = layer1v.ComputeTableCost(),
                    Layers = [layer1v],
                },
                new SidFontTier
                {
                    Kind = SidFontTierKinds.CrossSid2v,
                    Voices = 2,
                    Chips = ["8580", "8580"],
                    NeedsFilter = true,
                    Loss = 0.18f,
                    LoudnessDb = -2.5f,
                    TableCost = layer2v0.ComputeTableCost(),
                    Layers = [layer2v0, layer2v1],
                },
                new SidFontTier
                {
                    Kind = SidFontTierKinds.CrossSid3v,
                    Voices = 3,
                    Chips = ["8580", "8580", "8580"],
                    NeedsFilter = true,
                    Loss = 0.12f,
                    LoudnessDb = -2.5f,
                    TableCost = layer2v0.ComputeTableCost(),
                    Layers = [layer2v0, layer2v1, layer3v2],
                },
            ],
        };

        var gDrum = MakeSampleGenome(0x06, 0x31, 0x0400, 0x81, 0xB8, 0x11, 0x00);
        var drumLayer = SidFontLayer.FromNative(in gDrum, in fDry, "8580");

        var pack = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = 2,
                Id = "test_multi",
                Name = "Test Multi",
                Multispeed = 1,
                PrimaryChip = "8580",
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Test Piano",
                        Category = SidFontCategories.ForGmProgram(0),
                        GmProgram = 0,
                        Cells = [pianoCell],
                    },
                    new SidFontEntry
                    {
                        Id = "perc:36",
                        Name = "Test Kick",
                        Category = SidFontCategories.Drums,
                        GmPercNote = 36,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "any",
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
                                        Loss = 0.20f,
                                        Layers = [drumLayer],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var stack = new SidFontStack([pack]);
        var hook = new SidFontAutotuneHook(stack);

        List<QuantizedEvent> BuildEvents() =>
        [
            new QuantizedEvent
            {
                Id = 0, R0 = 0, R1 = 10, Pitch = 60, Vel = 96, Dyn = 0.80,
                Prog = 0, Progs = [0], Trk = 0,
            },
            new QuantizedEvent
            {
                Id = 1, R0 = 0, R1 = 2, Pitch = 36, Vel = 100, Dyn = 0.85,
                Prog = GmPrograms.PercTimpani, Progs = [GmPrograms.PercTimpani],
                IsDrum = true, RawDrumNote = 36, Trk = 9,
            },
        ];

        // 1-SID picks Filtered1v (NOT CrossSid2v), plus Perc 36
        var res1 = ChannelAllocator.AllocateChannels(
            BuildEvents(), totalRows: 16, autotune: true, secPerRow: 0.08,
            sidModel: "8580", numSids: 1, autotuneHook: hook, layering: true);
        Assert.Contains(res1.Instruments, i => i.Ad == 0x1B && i.IsAutotunedMelodic && i.ExtraLayers is null);
        Assert.Contains(res1.Instruments, i => i.Ad == 0x06 && i.IsAutotunedPerc);

        // 3-SID picks CrossSid3v and places layers across all 3 physical SID chips (ch 0..2, 3..5, 6..8)
        var res3 = ChannelAllocator.AllocateChannels(
            BuildEvents(), totalRows: 16, autotune: true, secPerRow: 0.08,
            sidModel: "8580", numSids: 3, autotuneHook: hook, layering: true);
        Assert.Contains(res3.Instruments, i => i.Ad == 0x1B && i.ExtraLayers is { Count: 2 });
        bool chip0HasPiano = res3.ChRows[0..3].Any(col => col[0].Inst > 0 && res3.Instruments[col[0].Inst - 1].Ad is 0x1B or 0x2C or 0x3D);
        bool chip1HasPiano = res3.ChRows[3..6].Any(col => col[0].Inst > 0 && res3.Instruments[col[0].Inst - 1].Ad is 0x1B or 0x2C or 0x3D);
        bool chip2HasPiano = res3.ChRows[6..9].Any(col => col[0].Inst > 0 && res3.Instruments[col[0].Inst - 1].Ad is 0x1B or 0x2C or 0x3D);
        Assert.True(chip0HasPiano && chip1HasPiano && chip2HasPiano, "Expected Cross-SID 3V tier to span all 3 SID chips");
    }

    [Fact]
    public void ConversionPipeline_WithSidFontPath_ConvertsPianoMidiToSng()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), $"sidfont_conv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var gPiano = MakeSampleGenome(0x1A, 0xB5, 0x0580, 0x41, 0x00, 0x00, 0x00);
            gPiano.WtLen = 1;
            var gSub = MakeSampleGenome(0x2B, 0xA4, 0x0660, 0x21, 0x00, 0x00, 0x00);
            gSub.WtLen = 1;
            var fDry = new NativeFilterSpec();
            var l0 = SidFontLayer.FromNative(in gPiano, in fDry, "8580", 0f, 15);
            var l1 = SidFontLayer.FromNative(in gSub, in fDry, "8580", 5f, 12);

            var sfFile = new SidFontFile
            {
                Manifest = new SidFontManifest
                {
                    FormatVersion = 2,
                    Id = "conv_smoke",
                    Name = "Conv Smoke",
                    Multispeed = 1,
                    PrimaryChip = "8580",
                },
                Bank = new SidFontBank
                {
                    Entries =
                    [
                        new SidFontEntry
                        {
                            Id = "gm:000",
                            Name = "SmokePiano",
                            Category = SidFontCategories.ForGmProgram(0),
                            GmProgram = 0,
                            Cells =
                            [
                                new SidFontCell
                                {
                                    Register = "mid",
                                    Duration = "long",
                                    VelocityBand = "mid",
                                    Articulation = "retrigger",
                                    LoudnessDb = -4.2f,
                                    Tiers =
                                    [
                                        new SidFontTier
                                        {
                                            Kind = SidFontTierKinds.CrossSid2v,
                                            Voices = 2,
                                            Chips = ["8580", "8580"],
                                            Loss = 0.22f,
                                            LoudnessDb = -4.2f,
                                            Layers = [l0, l1],
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            };

            string sfPath = Path.Combine(tmpDir, "piano_pack.sidfont");
            SidFontArchive.Save(sfPath, sfFile);

            // Verify LoadFromPathSpec with semicolon stacking works too
            SidFontStack? loadedStack = SidFontStack.LoadFromPathSpec(sfPath);
            Assert.NotNull(loadedStack);
            Assert.Single(loadedStack!.Packs);

            string midPath = Path.Combine(tmpDir, "piano.mid");
            string sngPath = Path.Combine(tmpDir, "piano.sng");
            WriteMinimalPianoMidi(midPath);

            var logs = new List<string>();
            ConversionResult res = new ConversionPipeline().Convert(
                new ConversionOptions
                {
                    MidiPath = midPath,
                    SngPath = sngPath,
                    SidFontPath = sfPath,
                    NumSids = 2,
                    SidModel = SidChipModel.Mos8580,
                    Accompany = AccompanimentMode.Off,
                },
                log: logs.Add,
                ct: TestContext.Current.CancellationToken);

            Assert.True(File.Exists(res.SngPath));
            var parsedSng = SngReader.ReadFile(res.SngPath);
            Assert.Equal(2, parsedSng.NumSids);
            Assert.Contains(parsedSng.Instruments, ins => ins.Ad == 0x1A && ins.Sr == 0xB5 && ins.Name.Contains("SmokePiano", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(parsedSng.Instruments, ins => ins.Ad == 0x2B && ins.Name.Contains("SmokePiano", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(logs, l => l.Contains("[SidFont] Resolved", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task Reevaluate_UpdatesTierLossesAndCoverage_WithoutIncrementingTotalRestarts()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
        var service = new SidFontBuilderService();
        using var sf2Fixture = TestSf2Fixture.ResolveOrCreate([0], includeDrumBank: true);
        string sf2Path = sf2Fixture.Path;

        // 1. Missing output archive -> FileNotFoundException
        string missingArchive = Path.Combine(_tempDir, "does_not_exist.sidfont");
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            service.RunAsync(
                new SidFontBuildOptions
                {
                    Sf2Path = sf2Path,
                    OutputPath = missingArchive,
                    Reevaluate = true,
                },
                TestContext.Current.CancellationToken));

        // 2. Build archive with stale high losses across melodic (Dry1v + SameChip2v + alias) and drum cells
        var gPiano = MakeSampleGenome(ad: 0x19, sr: 0x94, ptInit: 0x0500, wtWave0: 0x11, wtNote0: 0x00, wtWave1: 0x10, wtNote1: 0x00);
        var gPiano2v = MakeSampleGenome(ad: 0x29, sr: 0xA4, ptInit: 0x0500, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x40, wtNote1: 0x00);
        var gDrum = MakeSampleGenome(ad: 0x06, sr: 0x42, ptInit: 0x0400, wtWave0: 0x81, wtNote0: 0xD0, wtWave1: 0x11, wtNote1: 0x00);
        var fEmpty = new NativeFilterSpec();

        string archivePath = Path.Combine(_tempDir, "reeval_unit.sidfont");
        var staleFont = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "reeval_unit_8580",
                Name = "Reeval Unit Test",
                PrimaryChip = "8580",
                Multispeed = 1,
                Engine = new SidFontEngineInfo { DspVersion = 1, LossVersion = "v8.2", Effort = "exhaustive", SampleRate = 22050, AaDecimation = true },
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Acoustic Grand Piano",
                        Category = SidFontCategories.ForGmProgram(0),
                        GmProgram = 0,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                TotalRestarts = 7,
                                Effort = "exhaustive",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = false,
                                        Loss = 99.0f,
                                        Layers = [SidFontLayer.FromNative(in gPiano, in fEmpty, "8580")],
                                    },
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.SameChip2v,
                                        Voices = 2,
                                        Chips = ["8580"],
                                        NeedsFilter = false,
                                        Loss = 95.0f,
                                        Layers = [SidFontLayer.FromNative(in gPiano2v, in fEmpty, "8580")],
                                    },
                                ],
                            },
                        ],
                        Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["mid/long/soft/retrigger"] = new SidFontCellAlias
                            {
                                Target = "mid/long/mid/retrigger",
                                Reason = "velocity_invariant",
                                EvalLoss = 92.0f,
                                DeltaLoss = 0.0f,
                                TotalRestarts = 2,
                            },
                        },
                    },
                    new SidFontEntry
                    {
                        Id = "perc:36",
                        Name = "Bass Drum 1",
                        Category = SidFontCategories.Drums,
                        GmPercNote = 36,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "any",
                                Duration = "short",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                TotalRestarts = 5,
                                Effort = "thorough",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = false,
                                        Loss = 88.0f,
                                        Layers = [SidFontLayer.FromNative(in gDrum, in fEmpty, "8580")],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };
        SidFontArchive.Save(archivePath, staleFont);

        IReadOnlyList<SidFontClusterSlot>? plannedSlots = null;
        var instrumentEvents = new List<string>();
        service.OnPlanReady += slots => plannedSlots = slots;
        service.OnInstrumentCompleted += (eid, _, _, _, _) => instrumentEvents.Add(eid);

        SidFontBuildSummary summary = await service.RunAsync(
            new SidFontBuildOptions
            {
                Sf2Path = sf2Path,
                OutputPath = archivePath,
                Reevaluate = true,
                Workers = 2,
            },
            TestContext.Current.CancellationToken);

        Assert.False(summary.Cancelled);
        Assert.Equal(2, summary.ComputedCells);
        Assert.NotNull(plannedSlots);
        Assert.Equal(2, plannedSlots!.Count);
        Assert.Contains("gm:000", instrumentEvents);
        Assert.Contains("perc:36", instrumentEvents);

        SidFontFile updated = SidFontArchive.Load(archivePath);
        Assert.Equal("reeval_unit_8580", updated.Manifest.Id);
        Assert.Equal(SidFontBuilderService.CurrentLossVersion, updated.Manifest.Engine?.LossVersion);
        Assert.Equal("exhaustive", updated.Manifest.Engine?.Effort);
        SidFontEntry piano = updated.Bank.Entries.Single(e => e.Id == "gm:000");
        SidFontCell pianoCell = piano.Cells[0];
        SidFontCellAlias alias = piano.Aliases!["mid/long/soft/retrigger"];
        SidFontEntry drum = updated.Bank.Entries.Single(e => e.Id == "perc:36");
        SidFontCell drumCell = drum.Cells[0];

        Assert.NotNull(updated.Manifest.Coverage);
        Assert.InRange(updated.Manifest.Coverage!.MedianLoss1v!.Value, 0.01f, 30.0f);
        Assert.InRange(updated.Manifest.Coverage.MedianLossBest!.Value, 0.01f, 30.0f);
        Assert.True(updated.Manifest.Coverage.MedianLossBest.Value <= updated.Manifest.Coverage.MedianLoss1v.Value,
            $"Expected MedianLossBest ({updated.Manifest.Coverage.MedianLossBest}) <= MedianLoss1v ({updated.Manifest.Coverage.MedianLoss1v})");

        Assert.Equal(7, pianoCell.TotalRestarts);
        Assert.Equal("exhaustive", pianoCell.Effort);
        Assert.True(pianoCell.Tiers.All(t =>
        {
            float staleSeed = t.Kind == SidFontTierKinds.Dry1v ? 99.0f : 95.0f;
            return t.Loss > 0.0f && t.Loss < 36.0f && t.Loss < staleSeed && t.LoudnessDb is { } ldb && float.IsFinite(ldb);
        }), "One or more piano tiers were not re-scored cleanly.");

        Assert.Equal(2, alias.TotalRestarts);
        Assert.True(alias.EvalLoss is { } aliasEval && aliasEval > 0.0f && aliasEval < 35.0f && aliasEval < 92.0f,
            $"Alias was not re-scored: eval={alias.EvalLoss}");
        Assert.True(alias.DeltaLoss is { } aliasDelta && float.IsFinite(aliasDelta),
            $"Expected finite Alias DeltaLoss, got {alias.DeltaLoss}");

        Assert.Equal(5, drumCell.TotalRestarts);
        Assert.Equal("thorough", drumCell.Effort);
        Assert.True(drumCell.Tiers[0].Loss > 0.0f && drumCell.Tiers[0].Loss < 20.0f && drumCell.Tiers[0].Loss < 88.0f
            && drumCell.Tiers[0].LoudnessDb is { } drumLdb && float.IsFinite(drumLdb),
            $"Drum tier was not re-scored cleanly: loss={drumCell.Tiers[0].Loss}, loudness={drumCell.Tiers[0].LoudnessDb}");
    }

    private static void WriteMinimalPianoMidi(string path) =>
        File.WriteAllBytes(path, TestMidiBuilder.BuildSimpleMelody([60, 64, 67, 72], program: 0, velocity: 96, noteDurTicks: 480));

    [Fact]
    public unsafe void CascadeSync_ScaleLayerForMultispeed_ScalesTicksAndPreservesWaveform()
    {
        var g1x = MakeSampleGenome(ad: 0x09, sr: 0xA0, ptInit: 0x0800, wtWave0: 0x81, wtNote0: 0x10, wtWave1: 0x41, wtNote1: 0x00);
        g1x.GateTimer = 0x02;
        g1x.WtLoop = 1;
        g1x.HasVib = 1;
        g1x.VibDelay = 3;
        g1x.VibCmp = 4;
        g1x.VibShift = 3;
        g1x.PtAttTicks = 6;
        g1x.PtAttDelta = 12;

        var f1x = MakeSampleFilter(mode: Gt2Constants.FilterLp, cutoff: 0x60, res: 5, mask: 0x01);
        f1x.FiltEnvTicks = 8;
        f1x.FiltEnvStep = 4;
        f1x.FiltStage2Delay = 3;

        var layer1x = SidFontLayer.FromNative(in g1x, in f1x, "8580");
        var layer2x = SidFontCascadeSync.ScaleLayerForMultispeed(layer1x, sourceMultispeed: 1, targetMultispeed: 2);

        Assert.NotNull(layer2x.Genome);
        Assert.Equal((byte)4, layer2x.Genome!.GateTimer);
        Assert.Equal(4, layer2x.Genome.WtRows.Count);
        Assert.Equal((sbyte)2, layer2x.Genome.WtLoop);
        Assert.Equal((byte)6, layer2x.Genome.VibDelay);
        Assert.Equal((byte)8, layer2x.Genome.VibCmp);
        Assert.Equal((byte)4, layer2x.Genome.VibShift);
        Assert.Equal((byte)12, layer2x.Genome.PtAttTicks);
        Assert.Equal((sbyte)6, layer2x.Genome.PtAttDelta);

        Assert.NotNull(layer2x.Filter);
        Assert.Equal((byte)16, layer2x.Filter!.EnvTicks);
        Assert.Equal((sbyte)2, layer2x.Filter.EnvStep);
        Assert.Equal((byte)6, layer2x.Filter.Stage2Delay);
    }

    [Fact]
    public unsafe void CascadeSync_TracksOriginAndTimestampsAndRespectsNativeBetterWins()
    {
        var g = MakeSampleGenome(ad: 0x09, sr: 0xA0, ptInit: 0x0800, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x40, wtNote1: 0x00);
        var f = default(NativeFilterSpec);
        var layer = SidFontLayer.FromNative(in g, in f, "8580");

        const string t1 = "2026-12-01T10:00:00.0000000Z";
        const string t2 = "2026-12-02T10:00:00.0000000Z";

        var base1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "base1x", Name = "Base 1x", Multispeed = 1, PrimaryChip = "8580", UpdatedUtc = t1 },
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
                        UpdatedUtc = t1,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.25f,
                                        Layers = [layer],
                                    },
                                ],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:001",
                        Name = "Bright Acoustic Piano",
                        Category = "Piano",
                        GmProgram = 1,
                        UpdatedUtc = t1,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.30f,
                                        Layers = [layer],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var target2x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "pack2x", Name = "Pack 2x", Multispeed = 2, PrimaryChip = "8580", UpdatedUtc = t1 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:001",
                        Name = "Bright Acoustic Piano",
                        Category = "Piano",
                        GmProgram = 1,
                        UpdatedUtc = t1,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.18f, // Already natively better than 1x (0.30)
                                        Origin = SidFontTierOrigins.Native,
                                        SourceMultispeed = 2,
                                        Layers = [layer],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        // Pass 1: gm:000 is imported as inherited, gm:001 native (0.18) is preserved over 1x (0.30).
        var res1 = SidFontCascadeSync.SyncFromLowerMultispeed(base1x, target2x);
        Assert.Equal(1, res1.Stats.ImportedNewTiers);
        Assert.Equal(1, res1.Stats.KeptBetterExistingTiers);

        var gm000Tier = res1.File.Bank.Entries.Single(e => e.Id == "gm:000").Cells[0].Tiers[0];
        Assert.True(gm000Tier.IsInherited);
        Assert.Equal(1, gm000Tier.SourceMultispeed);
        Assert.Equal(t1, gm000Tier.SourceUpdatedUtc);

        var gm001Tier = res1.File.Bank.Entries.Single(e => e.Id == "gm:001").Cells[0].Tiers[0];
        Assert.Equal(SidFontTierOrigins.Native, gm001Tier.Origin);
        Assert.Equal(0.18f, gm001Tier.Loss, 3);

        // Pass 2 (same timestamps): unchanged inherited tier is skipped via delta timestamp check.
        var res2 = SidFontCascadeSync.SyncFromLowerMultispeed(base1x, res1.File);
        Assert.Equal(1, res2.Stats.SkippedUnchangedTiers);
        Assert.Equal(0, res2.Stats.ImportedNewTiers);
        Assert.Equal(0, res2.Stats.UpdatedInheritedTiers);

        // Pass 3 (base1x gm:000 improved at t2): inherited tier updates cleanly.
        var base1xUpdated = new SidFontFile
        {
            Manifest = base1x.Manifest with { UpdatedUtc = t2 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    base1x.Bank.Entries[0] with
                    {
                        UpdatedUtc = t2,
                        Cells =
                        [
                            base1x.Bank.Entries[0].Cells[0] with
                            {
                                Tiers = [base1x.Bank.Entries[0].Cells[0].Tiers[0] with { Loss = 0.14f }],
                            },
                        ],
                    },
                    base1x.Bank.Entries[1],
                ],
            },
        };

        var res3 = SidFontCascadeSync.SyncFromLowerMultispeed(base1xUpdated, res2.File);
        Assert.Equal(1, res3.Stats.UpdatedInheritedTiers);
        var gm000After = res3.File.Bank.Entries.Single(e => e.Id == "gm:000").Cells[0].Tiers[0];
        Assert.Equal(0.14f, gm000After.Loss, 3);
        Assert.Equal(t2, gm000After.SourceUpdatedUtc);
        Assert.True(gm000After.IsInherited);

        // Verify JSON archive roundtrip preserves provenance fields and omits null origin on legacy tiers.
        string path = Path.Combine(_tempDir, "cascade_test.sidfont");
        SidFontArchive.Save(path, res3.File);
        var reloaded = SidFontArchive.Load(path);
        var reloadedTier = reloaded.Bank.Entries.Single(e => e.Id == "gm:000").Cells[0].Tiers[0];
        Assert.Equal(SidFontTierOrigins.Inherited, reloadedTier.Origin);
        Assert.Equal(1, reloadedTier.SourceMultispeed);
        Assert.Equal(t2, reloadedTier.SourceUpdatedUtc);
    }

    [Fact]
    public void SidFontLayer_SilentDelayWavetableRoundtrip_PreservesMultiFrameDelay()
    {
        var g = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0x98,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = 0xFF,
            WtLen = 4,
            WtLoop = -1,
            PtInit = 0x0400,
            RingModRatio = 1.498f,
            MaxGateSec = -1f,
            DurRows = -1,
        };
        unsafe
        {
            g.WtWave[0] = 0xE0; g.WtNote[0] = 0x80;
            g.WtWave[1] = 0x0F; g.WtNote[1] = 0x80;
            g.WtWave[2] = 0x00; g.WtNote[2] = 0x80;
            g.WtWave[3] = 0x41; g.WtNote[3] = 0x00;
        }
        var layer = SidFontLayer.FromNative(in g, default, "8580");
        var roundtrip = layer.ResolveGenome();
        Assert.Equal(4, roundtrip.WtLen);
        unsafe
        {
            Assert.Equal(0xE0, roundtrip.WtWave[0]);
            Assert.Equal(0x0F, roundtrip.WtWave[1]);
            Assert.Equal(0x00, roundtrip.WtWave[2]);
            Assert.Equal(0x41, roundtrip.WtWave[3]);
        }
    }

    [Fact]
    public void NeedsCompanionLegatoRepair_TriggersOnZeroLossOrWorseLegato_AndRespectsMaxRestarts()
    {
        var layer = SidFontLayer.FromNative(MakeSampleGenome(0x09, 0x98, 0x0400, 0x41, 0x00, 0x41, 0x00), default, "8580");
        var tc = layer.ComputeTableCost();
        var entry = new SidFontEntry
        {
            Id = "gm:040",
            Name = "Violin",
            Category = "Strings",
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid", Duration = "long", VelocityBand = "mid", Articulation = "legato",
                    TotalRestarts = 2,
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], NeedsFilter = false,
                            Loss = 1.95f, TableCost = tc, Layers = [layer]
                        }
                    ]
                },
                new SidFontCell
                {
                    Register = "mid", Duration = "short", VelocityBand = "hard", Articulation = "legato",
                    TotalRestarts = 4,
                    Tiers =
                    [
                        new SidFontTier
                        {
                            Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], NeedsFilter = false,
                            Loss = 0f, TableCost = tc, Layers = [layer]
                        }
                    ]
                }
            ]
        };

        // Case 1: legato (loss 1.95) is worse than retrigger (0.80) under Improve -> triggers repair
        Assert.True(SidFontBuilderService.NeedsCompanionLegatoRepair(
            entry, "mid", "long", "mid", retriggerLoss: 0.80f,
            improve: true, improveAbove: 0.50f, autoTrainer: false, maxRestarts: 4,
            out _, out float legLoss));
        Assert.Equal(1.95f, legLoss, 3);

        // Case 2: legato hits maxRestarts with normal finite >0 loss -> respects maxRestarts (returns false)
        Assert.False(SidFontBuilderService.NeedsCompanionLegatoRepair(
            entry, "mid", "long", "mid", retriggerLoss: 0.80f,
            improve: true, improveAbove: 0.50f, autoTrainer: false, maxRestarts: 2,
            out _, out _));

        // Case 3: legato hits maxRestarts with corrupt <=0 loss -> bypasses maxRestarts and triggers repair.
        Assert.True(SidFontBuilderService.NeedsCompanionLegatoRepair(
            entry, "mid", "short", "hard", retriggerLoss: 0.90f,
            improve: false, improveAbove: 0f, autoTrainer: false, maxRestarts: 4,
            out _, out float zeroLoss));
        Assert.Equal(0f, zeroLoss, 3);
    }

    [Fact]
    public void ComputeDrumPassBudget_PreservesRemainingCapWithoutDraining()
    {
        Assert.Equal(2, SidFontBuilderService.ComputeDrumPassBudget(requestedRestarts: 2, maxRestarts: 0, prevRestarts: 5));
        Assert.Equal(3, SidFontBuilderService.ComputeDrumPassBudget(requestedRestarts: 4, maxRestarts: 5, prevRestarts: 2));
        Assert.Equal(0, SidFontBuilderService.ComputeDrumPassBudget(requestedRestarts: 4, maxRestarts: 5, prevRestarts: 5));
    }

    private sealed class SynchronousProgress(Action<SidFontProgressSnapshot> onReport) : IProgress<SidFontProgressSnapshot>
    {
        public void Report(SidFontProgressSnapshot value) => onReport(value);
    }

    private static unsafe NativeSidGenome MakeSampleGenome(
        byte ad, byte sr, ushort ptInit, byte wtWave0, byte wtNote0, byte wtWave1, byte wtNote1)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 2,
            WtLoop = -1,
            PtInit = ptInit,
            RingModRatio = 1.498f,
            MaxGateSec = -1f,
            DurRows = -1,
        };
        g.WtWave[0] = wtWave0; g.WtNote[0] = wtNote0;
        g.WtWave[1] = wtWave1; g.WtNote[1] = wtNote1;
        return g;
    }

    private static NativeFilterSpec MakeSampleFilter(byte mode, byte cutoff, byte res, byte mask) => new()
    {
        FiltEnabled = 1,
        FiltMode = mode,
        FiltCutoff = cutoff,
        FiltRes = res,
        FiltVoiceMask = mask,
    };

    [Fact]
    public void MigrateIllegalRingModTiers_StripsModBitsFromMultiLayerSameChip2v()
    {
        var modLayer0 = new SidFontLayer
        {
            Chip = "8580",
            Genome = new SidFontGenomeData
            {
                Ad = 0x09,
                Sr = 0x00,
                FirstWave = 0x09,
                GateTimer = 0x02,
                WtRows = [new SidFontWtRow(0x15, 0x00)],
            },
        };
        var dryLayer1 = new SidFontLayer
        {
            Chip = "8580",
            Genome = new SidFontGenomeData
            {
                Ad = 0x09,
                Sr = 0x00,
                FirstWave = 0x09,
                GateTimer = 0x02,
                WtRows = [new SidFontWtRow(0x41, 0x00)],
            },
        };
        var singleLayerRm = new SidFontLayer
        {
            Chip = "8580",
            Genome = new SidFontGenomeData
            {
                Ad = 0x09,
                Sr = 0x00,
                FirstWave = 0x09,
                GateTimer = 0x02,
                WtRows = [new SidFontWtRow(0x15, 0x00)],
            },
        };

        var font = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                FormatVersion = 2,
                Id = "rm_test",
                Name = "RM Test",
                PrimaryChip = "8580",
                Multispeed = 1,
                SupportedChipProfiles = [["8580"]],
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "drum:36",
                        Name = "Test Drum",
                        Category = "Drums",
                        GmPercNote = 36,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "any",
                                Duration = "short",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.SameChip2v,
                                        Voices = 2,
                                        Chips = ["8580"],
                                        Loss = 0.5f,
                                        Layers = [modLayer0, dryLayer1],
                                    },
                                ],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:0",
                        Name = "Test Piano",
                        Category = "Piano",
                        GmProgram = 0,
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
                                        Kind = SidFontTierKinds.SameChip2v,
                                        Voices = 2,
                                        Chips = ["8580"],
                                        Loss = 0.4f,
                                        Layers = [singleLayerRm],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var (migrated, _, _, stripped) = SidFontArchive.MigrateIllegalRingModTiers(font);
        Assert.Equal(1, stripped);
        var drumTier = migrated.Bank.Entries[0].Cells[0].Tiers[0];
        Assert.False(drumTier.Layers[0].HasModBits());
        Assert.Null(drumTier.LossBreakdown);
        Assert.Null(drumTier.QualityProfile);
        var pianoTier = migrated.Bank.Entries[1].Cells[0].Tiers[0];
        Assert.True(pianoTier.Layers[0].HasModBits());
    }

    [Fact]
    public void HasModBitsAndWithoutModBits_PreserveDelayRows_AndSanitizeSetWaveAndFirstWave()
    {
        var delayGenome = new NativeSidGenome
        {
            Ad = 0x05,
            Sr = 0x05,
            GateTimer = 7,
            FirstWave = 0x09,
            RoleCh = 2,
            WtLoop = -1,
            WtLen = 6,
            RingModRatio = 2.24f,
        };
        unsafe
        {
            delayGenome.WtWave[0] = 0x81; delayGenome.WtNote[0] = 0xD2;
            delayGenome.WtWave[1] = 0x02; delayGenome.WtNote[1] = 0x80; // delay 2 frames
            delayGenome.WtWave[2] = 0x04; delayGenome.WtNote[2] = 0x80; // delay 4 frames
            delayGenome.WtWave[3] = 0x06; delayGenome.WtNote[3] = 0x80; // delay 6 frames
            delayGenome.WtWave[4] = 0x03; delayGenome.WtNote[4] = 0x80; // delay 3 frames
            delayGenome.WtWave[5] = 0x11; delayGenome.WtNote[5] = 0xB8;
        }
        var delayLayer = SidFontLayer.FromNative(in delayGenome, default, "8580");
        Assert.False(delayLayer.HasModBits());
        var unchanged = delayLayer.WithoutModBits();
        var unchangedG = unchanged.ResolveGenome();
        unsafe
        {
            Assert.Equal((byte)0x02, unchangedG.WtWave[1]);
            Assert.Equal((byte)0x04, unchangedG.WtWave[2]);
            Assert.Equal((byte)0x06, unchangedG.WtWave[3]);
            Assert.Equal((byte)0x03, unchangedG.WtWave[4]);
        }

        var setWaveGenome = delayGenome;
        setWaveGenome.FirstWave = 0x15; // RingMod bit in FirstWave
        setWaveGenome.WtLen = 2;
        unsafe
        {
            setWaveGenome.WtWave[0] = 0xF7; setWaveGenome.WtNote[0] = 0x57; // SETWAVE with HardSync+RingMod
            setWaveGenome.WtWave[1] = 0x05; setWaveGenome.WtNote[1] = 0x80; // delay 5 frames (must survive!)
        }
        var setWaveLayer = SidFontLayer.FromNative(in setWaveGenome, default, "8580");
        Assert.True(setWaveLayer.HasModBits());
        var strippedLayer = setWaveLayer.WithoutModBits();
        Assert.False(strippedLayer.HasModBits());
        var strippedG = strippedLayer.ResolveGenome();
        Assert.Equal((byte)0x11, strippedG.FirstWave);
        Assert.Equal(1.498f, strippedG.RingModRatio);
        unsafe
        {
            Assert.Equal((byte)0xF7, strippedG.WtWave[0]);
            Assert.Equal((byte)0x51, strippedG.WtNote[0]);
            Assert.Equal((byte)0x05, strippedG.WtWave[1]);
        }
    }

    [Fact]
    public void MigrateIllegalRingModTiers_SkipsParetoPruningWhenStripped_PreservingCleanSibling()
    {
        var rmG = new NativeSidGenome { Ad = 0x08, Sr = 0x08, GateTimer = 7, FirstWave = 0x09, WtLoop = -1, WtLen = 1, RingModRatio = 2.24f };
        var cleanG = new NativeSidGenome { Ad = 0x08, Sr = 0x08, GateTimer = 7, FirstWave = 0x09, WtLoop = -1, WtLen = 1, RingModRatio = 1.498f };
        unsafe
        {
            rmG.WtWave[0] = 0x55; rmG.WtNote[0] = 0xC4;
            cleanG.WtWave[0] = 0x81; cleanG.WtNote[0] = 0xDF;
        }
        var rmLayer = SidFontLayer.FromNative(in rmG, default, "8580");
        var cleanLayer = SidFontLayer.FromNative(in cleanG, default, "8580");
        var font = new SidFontFile
        {
            Manifest = new SidFontManifest { Name = "Test" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "perc:49",
                        Name = "Crash",
                        Category = "Drums",
                        GmPercNote = 49,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "any",
                                Duration = "short",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                LoudnessDb = -12.0f,
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.2f, // stale RM loss lower than clean 4V sibling
                                        Layers = [rmLayer],
                                        QualityProfile = new SidFontQualityProfile { SustainDropoutFrac = 0.0f },
                                    },
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.CrossSid4v,
                                        Voices = 4,
                                        Chips = ["8580", "8580"],
                                        Loss = 0.35f,
                                        Layers = [cleanLayer, rmLayer],
                                        QualityProfile = new SidFontQualityProfile { SustainDropoutFrac = 0.0f },
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var (migrated, _, _, stripped) = SidFontArchive.MigrateIllegalRingModTiers(font);
        Assert.Equal(1, stripped);
        var cell = migrated.Bank.Entries[0].Cells[0];
        Assert.Equal(2, cell.Tiers.Count);
        Assert.False(cell.Tiers[0].Layers[0].HasModBits());
        Assert.Null(cell.Tiers[0].QualityProfile);
        Assert.Null(cell.Tiers[0].LoudnessDb);
        Assert.True(cell.Tiers[1].Layers[1].HasModBits());
    }

    [Fact]
    public void SidFontMode_NeverPreallocatesClassicSlots_AndWarnsAndSkipsMissingEntries()
    {
        var gPiano = MakeSampleGenome(ad: 0x19, sr: 0x94, ptInit: 0x0500, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x40, wtNote1: 0x00);
        var fEmpty = new NativeFilterSpec();
        var font = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "minimal_piano_only_8580",
                Name = "Minimal Piano Only",
                PrimaryChip = "8580",
                Multispeed = 1,
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "TestPiano",
                        Category = "melodic",
                        GmProgram = 0,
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
                                        Loss = 0.25f,
                                        Layers = [SidFontLayer.FromNative(in gPiano, in fEmpty, "8580")],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var stack = new SidFontStack([font]);
        var logs = new List<string>();
        var hook = new SidFontAutotuneHook(stack, log: logs.Add);

        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 4, Pitch = 60, Vel = 100, Dyn = 0.85, Trk = 1, Prog = 0, Progs = new HashSet<int> { 0 } },
            new() { Id = 2, R0 = 4, R1 = 8, Pitch = 72, Vel = 100, Dyn = 0.85, Trk = 2, Prog = 73, Progs = new HashSet<int> { 73 } },
            new() { Id = 3, R0 = 2, R1 = 3, Pitch = 36, Vel = 110, Dyn = 0.90, Trk = 9, Prog = GmPrograms.PercTimpani, Progs = new HashSet<int> { GmPrograms.PercTimpani }, IsDrum = true, RawDrumNote = 36 },
        };

        var res = ChannelAllocator.AllocateThreeChannels(
            events,
            totalRows: 12,
            autotune: true,
            secPerRow: 0.125,
            sidModel: "8580",
            barRows: 8,
            numSids: 1,
            autotuneHook: hook,
            allowClassicFallback: false);

        // Zero classic slots pre-allocated (only the resolved SidFont instrument at Id=1).
        var only = Assert.Single(res.Instruments);
        Assert.Equal(1, only.Id);
        Assert.Contains("TestPiano", only.Name, StringComparison.Ordinal);
        Assert.DoesNotContain(res.Instruments, i => i.Name.Contains("Holzfloete", StringComparison.OrdinalIgnoreCase));

        // Explicit warning emitted for both missing GM program 73 and missing drum 36.
        Assert.Contains(logs, l => l.Contains("WARN [SidFont]: Missing in loaded pack(s)", StringComparison.Ordinal)
            && l.Contains("GM programs [73]", StringComparison.Ordinal)
            && l.Contains("drums [36]", StringComparison.Ordinal));

        // Only the resolved GM 0 note (at row 0) is written; missing GM 73 (row 4) and drum 36 (row 2) are cleanly skipped.
        int noteOns = 0;
        for (int ch = 0; ch < res.ChRows.Length; ch++)
        {
            for (int r = 0; r < res.ChRows[ch].Length; r++)
            {
                var cell = res.ChRows[ch][r];
                Assert.True(cell.Inst == 0 || cell.Inst == 1, $"Unexpected inst {cell.Inst} at ch={ch} r={r}");
                if (cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                {
                    noteOns++;
                    Assert.Equal(0, r);
                    Assert.Equal((byte)1, cell.Inst);
                }
            }
        }
        Assert.Equal(1, noteOns);
    }

    [Fact]
    public void SidFontMode_SkippedMissingEvent_DoesNotBlockSpilloverForValidEventsOnSameRow_AndWarnsOnUnkeyedPerc()
    {
        var gPiano = MakeSampleGenome(ad: 0x09, sr: 0xA8, ptInit: 0x0500, wtWave0: 0x41, wtNote0: 0x00, wtWave1: 0x40, wtNote1: 0x00);
        var gKick = MakeSampleGenome(ad: 0x06, sr: 0x08, ptInit: 0x0400, wtWave0: 0x81, wtNote0: 0xC0, wtWave1: 0x11, wtNote1: 0x90);
        var fEmpty = new NativeFilterSpec();
        var pack = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "spillover_guard_pack_8580",
                Name = "SpilloverGuardPack",
                PrimaryChip = "8580",
                Multispeed = 1,
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "TestPiano",
                        Category = "melodic",
                        GmProgram = 0,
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
                                        Loss = 0.25f,
                                        Layers = [SidFontLayer.FromNative(in gPiano, in fEmpty, "8580")],
                                    },
                                ],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "perc:36",
                        Name = "TestKick",
                        Category = SidFontCategories.Drums,
                        GmPercNote = 36,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "any",
                                Duration = "short",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.20f,
                                        Layers = [SidFontLayer.FromNative(in gKick, in fEmpty, "8580")],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var logs = new List<string>();
        var stack = new SidFontStack([pack]);
        var hook = new SidFontAutotuneHook(stack, fallbackHook: null, log: logs.Add);

        // Row 0: missing GM 73 prefers ch 1, while two valid GM 0 melody events prefer ch 0 and a
        // valid GM 0 bass event prefers ch 2. Because missing GM 73 is stripped before allocation,
        // the second valid ch 0 event MUST spill onto ch 1 (not be blocked or dropped).
        // Also include an unkeyed percussion event with Pitch == 36 (matches loaded drum 36 by pitch,
        // but RawDrumNote == null) to verify it is still explicitly warned as unkeyed percussion.
        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, R0 = 0, R1 = 6, Pitch = 67, Vel = 100, Dyn = 0.85, Prog = 73, Progs = new HashSet<int> { 73 }, Trk = 1, Prio = 95, PrefCh = 1 },
            new() { Id = 2, R0 = 0, R1 = 6, Pitch = 60, Vel = 100, Dyn = 0.85, Prog = 0, Progs = new HashSet<int> { 0 }, Trk = 0, Prio = 90, PrefCh = 0 },
            new() { Id = 3, R0 = 0, R1 = 6, Pitch = 64, Vel = 100, Dyn = 0.85, Prog = 0, Progs = new HashSet<int> { 0 }, Trk = 0, Prio = 80, PrefCh = 0 },
            new() { Id = 5, R0 = 0, R1 = 6, Pitch = 48, Vel = 100, Dyn = 0.85, Prog = 0, Progs = new HashSet<int> { 0 }, Trk = 3, Prio = 92, PrefCh = 2 },
            new() { Id = 6, R0 = 6, R1 = 7, Pitch = 36, Vel = 100, Dyn = 0.85, Prog = GmPrograms.PercTimpani, Progs = new HashSet<int> { GmPrograms.PercTimpani }, Trk = 9, Prio = 65, PrefCh = 2, IsDrum = true, RawDrumNote = 36 },
            new() { Id = 4, R0 = 4, R1 = 5, Pitch = 36, Vel = 100, Dyn = 0.85, Prog = 47, Progs = new HashSet<int> { 47 }, Trk = 2, Prio = 60, PrefCh = 2, IsDrum = true, RawDrumNote = null },
        };

        var res = ChannelAllocator.AllocateThreeChannels(
            events,
            totalRows: 10,
            autotune: true,
            secPerRow: 0.125,
            sidModel: "8580",
            barRows: 8,
            numSids: 1,
            layering: false,
            autotuneHook: hook,
            allowClassicFallback: false);

        // Zero classic slots pre-allocated; every instrument belongs to the resolved SidFont piano or kick.
        Assert.NotEmpty(res.Instruments);
        Assert.All(res.Instruments, i =>
            Assert.True(
                i.Name.Contains("TestPiano", StringComparison.Ordinal) || i.Name.Contains("TestKick", StringComparison.Ordinal),
                $"Unexpected non-SidFont instrument: {i.Id}:{i.Name}"));

        // All 3 valid GM 0 notes (pitch 60 on ch 0, pitch 64 spilled to ch 1, pitch 48 on ch 2) must be placed at row 0.
        var row0Notes = new Dictionary<int, byte>();
        for (int ch = 0; ch < res.ChRows.Length; ch++)
        {
            if (res.ChRows[ch][0].Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
            {
                row0Notes[ch] = res.ChRows[ch][0].Note;
                int instId = res.ChRows[ch][0].Inst;
                Assert.InRange(instId, 1, res.Instruments.Count);
                Assert.Contains("TestPiano", res.Instruments[instId - 1].Name, StringComparison.Ordinal);
            }
        }
        Assert.Equal(3, row0Notes.Count);
        Assert.Equal((byte)MidiParser.MidiPitchToGt(60, 0), row0Notes[0]);
        Assert.Equal((byte)MidiParser.MidiPitchToGt(64, 0), row0Notes[1]);
        Assert.Equal((byte)MidiParser.MidiPitchToGt(48, 0), row0Notes[2]);

        // Unkeyed percussion event with Pitch == 36 must NOT be silenced by percInstMap[36].
        Assert.Contains(logs, l => l.Contains("WARN [SidFont]: Missing in loaded pack(s)", StringComparison.Ordinal)
            && l.Contains("GM programs [73]", StringComparison.Ordinal)
            && l.Contains("unkeyed percussion (1 events)", StringComparison.Ordinal));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }
}

[Collection("PreviewAudioService")]
public sealed class SidFontPreviewAudioTests
{
    [Fact]
    public void VirtualComboInstrument_ImportCloneAndVariantRouting_WorksEndToEnd()
    {
        PreviewAudioService.ClearSidInstruments();
        try
        {
            var tier = new SidFontTier
            {
                Kind = SidFontTierKinds.Filtered1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = true,
                Loss = 0.14f,
                Layers =
                [
                    new SidFontLayer
                    {
                        Chip = "8580",
                        Genome = new SidFontGenomeData
                        {
                            Ad = 0x1A,
                            Sr = 0x86,
                            FirstWave = 0x09,
                            GateTimer = 0x02,
                            WtRows = [new SidFontWtRow(0x41, 0x00)],
                        },
                        Filter = new SidFontFilterData { Enabled = 1, Mode = 0x90, Cutoff = 0x42, Res = 6 },
                    },
                ],
            };

            var soft = PreviewAudioService.ImportOrReplaceFromSidFontTier(
                tier,
                "Piano",
                variantRule: new InstrumentVariantRule { MinVelocity = 1, MaxVelocity = 63 });
            Assert.NotNull(soft);

            var hard = PreviewAudioService.CloneAsVariant(
                soft!.Id,
                new InstrumentVariantRule { MinVelocity = 100, MaxVelocity = 127 });
            Assert.NotNull(hard);

            var high = PreviewAudioService.ImportOrReplaceFromSidFontTier(
                tier,
                "Piano",
                variantRule: new InstrumentVariantRule { MinPitch = 73, MaxPitch = 127 },
                attachToGroupId: soft.Id);
            Assert.NotNull(high);

            Assert.Equal(soft.Id, PreviewAudioService.ResolveVariantInstrumentId(soft.Id, 60, 40, 0.5f, false));
            Assert.Equal(hard!.Id, PreviewAudioService.ResolveVariantInstrumentId(soft.Id, 60, 115, 0.5f, false));
            Assert.Equal(high!.Id, PreviewAudioService.ResolveVariantInstrumentId(soft.Id, 80, 80, 0.5f, false));

            var snapshot = PreviewAudioService.GetAllVariantRules();
            PreviewAudioService.ClearSidInstruments();
            Assert.Empty(PreviewAudioService.GetAllVariantRules());
            PreviewAudioService.RestoreVariantRules(snapshot);
            Assert.Equal(3, PreviewAudioService.GetAllVariantRules().Count);
        }
        finally
        {
            PreviewAudioService.ClearSidInstruments();
        }
    }
}
