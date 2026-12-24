using System.IO.Compression;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class SidFontV2ArchiveTests : IDisposable
{
    private readonly string _tempDir;

    public SidFontV2ArchiveTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"chipforge_sidfont_v2_{Guid.NewGuid():N}");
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
            // Best-effort cleanup.
        }
    }

    private static SidFontVisualRecord MakeVisual(byte seed)
    {
        var rms = new byte[SidFontVisualRecord.RmsLength];
        var erb = new byte[SidFontVisualRecord.ErbLength];
        for (int i = 0; i < rms.Length; i++)
            rms[i] = unchecked((byte)(seed + i * 3));
        for (int i = 0; i < erb.Length; i++)
            erb[i] = unchecked((byte)(seed ^ (i % 97) + (i / 144)));
        return new SidFontVisualRecord(rms, erb);
    }

    private static SidFontEntry MakeEntry(string id, string name, int? gmProg, int? visualId, float loss) => new()
    {
        Id = id,
        Name = name,
        Category = gmProg.HasValue ? "Piano" : "Drums",
        GmProgram = gmProg,
        GmPercNote = gmProg.HasValue ? null : 36,
        Cells =
        [
            new SidFontCell
            {
                Register = gmProg.HasValue ? "mid" : "any",
                Duration = "short",
                VelocityBand = "mid",
                Articulation = "retrigger",
                LoudnessDb = -6f,
                VisualId = visualId,
                Tiers =
                [
                    new SidFontTier
                    {
                        Kind = SidFontTierKinds.Dry1v,
                        Voices = 1,
                        Chips = ["8580"],
                        Loss = loss,
                        Layers = [new SidFontLayer { Chip = "8580" }],
                    }
                ],
            }
        ],
    };

    [Fact]
    public void Save_GarbageCollectsOrphansAndDeduplicatesIdenticalVisuals()
    {
        var visA = MakeVisual(10);
        var visOrphan = MakeVisual(99);
        var visADup = visA.Clone();

        var file = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "gc_test",
                Name = "GC Test",
                PrimaryChip = "8580",
                Multispeed = 1,
                DefaultProfile = "8580_1x",
                Profiles = ["8580_1x"],
            },
            Bank = new SidFontBank
            {
                Entries =
                [
                    MakeEntry("gm:000", "Piano", 0, visualId: 0, loss: 1.5f),
                    MakeEntry("gm:001", "Bright Piano", 1, visualId: 2, loss: 1.7f), // duplicate of visA
                    MakeEntry("perc:36", "Kick", null, visualId: null, loss: 2.0f),
                ],
            },
            Visuals = [visA, visOrphan, visADup], // index 1 is orphan, index 2 duplicates index 0
            ActiveProfile = "8580_1x",
        };

        string path = Path.Combine(_tempDir, "gc.sidfont");
        SidFontArchive.Save(path, file);

        var loaded = SidFontArchive.Load(path);
        Assert.Single(loaded.Visuals); // orphan removed + duplicate merged
        Assert.Equal(visA.RefRmsCurve, loaded.Visuals[0].RefRmsCurve);
        Assert.Equal(visA.RefErbThumb, loaded.Visuals[0].RefErbThumb);
        Assert.Equal(0, loaded.Bank.Entries.Single(e => e.Id == "gm:000").Cells[0].VisualId);
        Assert.Equal(0, loaded.Bank.Entries.Single(e => e.Id == "gm:001").Cells[0].VisualId);
        Assert.Null(loaded.Bank.Entries.Single(e => e.Id == "perc:36").Cells[0].VisualId);
    }

    [Fact]
    public void MultiProfile_ZipAndDirectoryRoundTrip_ShareVisualsAndSupportLazyLoad()
    {
        var visShared = MakeVisual(42);
        var vis4xOnly = MakeVisual(77);

        var bank1x = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, 0, 2.2f)] };
        var bank4x = new SidFontBank
        {
            Entries =
            [
                MakeEntry("gm:000", "Piano", 0, 0, 1.1f),
                MakeEntry("combo:gm_0+48", "Piano+Strings", null, 1, 1.3f),
            ],
        };

        var file = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "multi_gm",
                Name = "Multi GM",
                DefaultProfile = "8580_4x",
                Profiles = ["8580_1x", "8580_4x"],
                PrimaryChip = "8580",
                Multispeed = 4,
            },
            Bank = bank4x,
            Visuals = [visShared, vis4xOnly],
            ActiveProfile = "8580_4x",
            ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
            {
                ["8580_1x"] = bank1x,
                ["8580_4x"] = bank4x,
            },
        };

        string zipPath = Path.Combine(_tempDir, "multi.sidfont");
        SidFontArchive.Save(zipPath, file);

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            Assert.NotNull(zip.GetEntry("manifest.json"));
            Assert.NotNull(zip.GetEntry("entries/gm_000/meta.json"));
            Assert.NotNull(zip.GetEntry("entries/gm_000/8580_1x.json"));
            Assert.NotNull(zip.GetEntry("entries/gm_000/8580_4x.json"));
            Assert.NotNull(zip.GetEntry("entries/combo_gm_0+48/meta.json"));
            Assert.NotNull(zip.GetEntry("entries/combo_gm_0+48/8580_4x.json"));
            Assert.Null(zip.GetEntry("entries/combo_gm_0+48/8580_1x.json"));
        }

        // Lazy single-profile load
        var lazy1x = SidFontArchive.Load(zipPath, profile: "8580_1x", loadAllProfiles: false);
        Assert.Equal("8580_1x", lazy1x.ActiveProfile);
        Assert.Equal(1, lazy1x.Manifest.Multispeed);
        Assert.Single(lazy1x.Bank.Entries);
        Assert.Equal(2.2f, lazy1x.Bank.Entries[0].Cells[0].Tiers[0].Loss);

        // Full multi-profile load + in-memory SwitchProfile
        var full = SidFontArchive.Load(zipPath, loadAllProfiles: true);
        Assert.Equal(2, full.Visuals.Count);
        Assert.Equal("8580_4x", full.ActiveProfile);
        Assert.Equal(2, full.Bank.Entries.Count);
        Assert.True(full.SwitchProfile("8580_1x"));
        Assert.Single(full.Bank.Entries);
        Assert.Equal(1, full.Manifest.Multispeed);

        // Directory 1:1 round-trip + SDFB bundle round-trip
        string srcDir = Path.Combine(_tempDir, "src_pack");
        string storeDir = Path.Combine(_tempDir, "store");
        string storeDir2 = Path.Combine(_tempDir, "store2");
        string bundlePath = Path.Combine(_tempDir, "assets.sdfvb");

        var lockObj = SidFontArchive.SaveDirectory(srcDir, full, storeDir, "sidfont-assets-v1", "assets.sdfvb", null);
        Assert.Equal(2, lockObj.VisualHashes.Count);
        Assert.True(File.Exists(Path.Combine(srcDir, "visuals.lock.json")));
        Assert.True(File.Exists(Path.Combine(srcDir, "entries", "gm_000", "meta.json")));
        Assert.True(File.Exists(Path.Combine(srcDir, "entries", "gm_000", "8580_1x.json")));
        Assert.True(File.Exists(Path.Combine(srcDir, "entries", "gm_000", "8580_4x.json")));

        string bundleSha = SidFontAssetSync.CreateBundle(storeDir, lockObj.VisualHashes, bundlePath);
        Assert.Equal(64, bundleSha.Length);
        int extracted = SidFontAssetSync.ExtractBundle(bundlePath, storeDir2);
        Assert.Equal(2, extracted);

        var reloaded = SidFontArchive.LoadDirectory(srcDir, storeDir2, loadAllProfiles: true);
        Assert.Equal(2, reloaded.Visuals.Count);
        Assert.Equal(visShared.RefErbThumb, reloaded.Visuals[0].RefErbThumb);
        Assert.Equal(vis4xOnly.RefErbThumb, reloaded.Visuals[1].RefErbThumb);
        Assert.Equal(2, reloaded.ProfileBanks.Count);
    }

    [Fact]
    public void PartialLoad_SaveRejected_AndSwitchProfileResetsMissingMetadata()
    {
        var vis = MakeVisual(5);
        var b1 = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, 0, 2.0f)] };
        var b4 = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, 0, 1.0f)] };
        var file = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "partial_test",
                Name = "Partial Test",
                DefaultProfile = "8580_4x",
                Profiles = ["8580_1x", "8580_4x"],
                ProfileEngines = new Dictionary<string, SidFontEngineInfo>(StringComparer.OrdinalIgnoreCase)
                {
                    ["8580_4x"] = new() { LossVersion = "v8.5" },
                },
            },
            Bank = b4,
            Visuals = [vis],
            ActiveProfile = "8580_4x",
            ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
            {
                ["8580_1x"] = b1,
                ["8580_4x"] = b4,
            },
        };

        string zipPath = Path.Combine(_tempDir, "partial.sidfont");
        SidFontArchive.Save(zipPath, file);

        var partial = SidFontArchive.Load(zipPath, profile: "8580_1x", loadAllProfiles: false);
        Assert.True(partial.IsPartialLoad);
        Assert.Throws<InvalidOperationException>(() => SidFontArchive.Save(zipPath, partial));
        Assert.Throws<InvalidOperationException>(() => SidFontArchive.SaveDirectory(Path.Combine(_tempDir, "out_dir"), partial));

        var full = SidFontArchive.Load(zipPath, loadAllProfiles: true);
        Assert.False(full.IsPartialLoad);
        Assert.Equal("v8.5", full.Manifest.Engine?.LossVersion);
        Assert.True(full.SwitchProfile("8580_1X")); // case-insensitive input
        Assert.Equal("8580_1x", full.ActiveProfile); // canonical key casing
        Assert.Null(full.Manifest.Engine); // does NOT leak 8580_4x's v8.5 engine!
    }

    [Fact]
    public void SecurityAndIntegrity_RejectsTraversalCorruptHashOutOfRangeVisualAndV1Archive()
    {
        // 1. Invalid SHA-256 / path traversal rejected
        Assert.Throws<InvalidDataException>(() => SidFontAssetSync.ResolveSafeStoreRecordPath(_tempDir, "../evil"));
        Assert.Throws<InvalidDataException>(() => SidFontAssetSync.ResolveSafeStoreRecordPath(_tempDir, new string('z', 64)));
        Assert.Throws<ArgumentException>(() => SidFontAssetSync.BuildReleaseAssetUrl("v1", "a.sdfvb", "bad/../repo"));

        // 2. Corrupt cached record is replaced by ExtractBundle (and rejected by LoadDirectory)
        var vis = MakeVisual(33);
        string hash = SidFontVisuals.ComputeRecordSha256(vis);
        string storeDir = Path.Combine(_tempDir, "sec_store");
        string bundlePath = Path.Combine(_tempDir, "sec.sdfvb");
        Directory.CreateDirectory(storeDir);
        string recPath = Path.Combine(storeDir, $"{hash}.bin");
        using (var fs = File.Create(recPath))
            SidFontVisuals.WriteRawRecord(fs, vis);

        string bundleSha = SidFontAssetSync.CreateBundle(storeDir, [hash], bundlePath);

        // Corrupt local bundle check
        var badLock = new SidFontVisualLock
        {
            VisualHashes = [hash],
            BundleSha256 = new string('0', 64),
        };
        Assert.Throws<InvalidDataException>(() =>
            SidFontAssetSync.SyncFromLockAsync(badLock, Path.Combine(_tempDir, "empty_store"), localBundleOverridePath: bundlePath, cancellationToken: TestContext.Current.CancellationToken)
                .GetAwaiter().GetResult());

        // Remote download without bundle_sha256 rejected
        var missingShaLock = new SidFontVisualLock
        {
            ReleaseTag = "sidfont-assets-v1",
            BundleFile = "sec.sdfvb",
            VisualHashes = [hash],
        };
        Assert.Throws<InvalidDataException>(() =>
            SidFontAssetSync.SyncFromLockAsync(missingShaLock, Path.Combine(_tempDir, "empty_store2"), cancellationToken: TestContext.Current.CancellationToken)
                .GetAwaiter().GetResult());

        // Corrupt cached record overwritten on ExtractBundle
        File.WriteAllBytes(recPath, new byte[SidFontVisualRecord.RecordSize]);
        int replaced = SidFontAssetSync.ExtractBundle(bundlePath, storeDir);
        Assert.Equal(1, replaced);
        Assert.Equal(bundleSha, SidFontAssetSync.ComputeFileSha256(bundlePath));

        // 3. Out-of-range visual_id rejected on Save
        var badVisFile = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "bad_vis", Name = "Bad Vis", Profiles = ["8580_1x"], DefaultProfile = "8580_1x" },
            Bank = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, visualId: 5, loss: 1f)] },
            Visuals = [],
            ActiveProfile = "8580_1x",
        };
        Assert.Throws<InvalidDataException>(() => SidFontArchive.Save(Path.Combine(_tempDir, "bad_vis.sidfont"), badVisFile));

        // 4. Legacy v1 archive rejected cleanly
        string v1Path = Path.Combine(_tempDir, "legacy_v1.sidfont");
        using (var fs = File.Create(v1Path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            using var sw = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            sw.Write("{\"format_version\":1,\"id\":\"old\",\"name\":\"Old\"}");
        }
        Assert.Throws<InvalidDataException>(() => SidFontArchive.Load(v1Path));
    }

    [Fact]
    public void SidFontStack_ResolvesTargetMultispeedAcrossProfilesInSinglePack()
    {
        var b1 = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, null, 2.5f)] };
        var b4 = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, null, 1.1f)] };
        var multi = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "multi_stack", Name = "Multi", Profiles = ["8580_1x", "8580_4x"], DefaultProfile = "8580_4x", Multispeed = 4 },
            Bank = b4,
            ActiveProfile = "8580_4x",
            ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
            {
                ["8580_1x"] = b1,
                ["8580_4x"] = b4,
            },
        };

        var stack = new SidFontStack([multi]);
        var hit1x = stack.ResolveGmProgram(0, "mid", "short", targetMultispeed: 1);
        var hit4x = stack.ResolveGmProgram(0, "mid", "short", targetMultispeed: 4);
        Assert.NotNull(hit1x);
        Assert.NotNull(hit4x);
        Assert.Equal(2.5f, hit1x!.Cell.Tiers[0].Loss);
        Assert.Equal(1.1f, hit4x!.Cell.Tiers[0].Loss);

        var id1x = stack.ResolveById("gm:000", targetMultispeed: 1);
        Assert.NotNull(id1x);
        Assert.Equal(2.5f, id1x!.Value.Entry.Cells[0].Tiers[0].Loss);
    }

    [Fact]
    public void MergeProfiles_RejectsMismatchedSourceSf2AndDuplicateProfile()
    {
        var pA = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "a", Name = "A", Profiles = ["8580_1x"], DefaultProfile = "8580_1x", Multispeed = 1,
                SourceSf2 = new SidFontSourceSf2Info { FileName = "MuseScore_General.sf2", Sha2561mb = "aaa" },
            },
            Bank = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, null, 2f)] },
            ActiveProfile = "8580_1x",
        };
        var pB = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "b", Name = "B", Profiles = ["8580_2x"], DefaultProfile = "8580_2x", Multispeed = 2,
                SourceSf2 = new SidFontSourceSf2Info { FileName = "FluidR3_GM.sf2", Sha2561mb = "bbb" },
            },
            Bank = new SidFontBank { Entries = [MakeEntry("gm:000", "Piano", 0, null, 1f)] },
            ActiveProfile = "8580_2x",
        };
        string pathA = Path.Combine(_tempDir, "a.sidfont");
        string pathB = Path.Combine(_tempDir, "b.sidfont");
        string outPath = Path.Combine(_tempDir, "merged.sidfont");
        SidFontArchive.Save(pathA, pA);
        SidFontArchive.Save(pathB, pB);

        // Real MergeProfiles checks (no tautology)
        var loadA = SidFontArchive.Load(pathA);
        var loadB = SidFontArchive.Load(pathB);
        Assert.Throws<InvalidOperationException>(() => SidFontArchive.MergeProfiles([loadA, loadB]));

        // Duplicate profile rejection (with matching source_sf2)
        var loadADup = SidFontArchive.Load(pathA);
        Assert.Throws<InvalidOperationException>(() => SidFontArchive.MergeProfiles([loadA, loadADup]));

        // CompactVisuals preserves IsPartialLoad & SourcePath
        var partialCopy = new SidFontFile
        {
            Manifest = loadA.Manifest,
            Bank = loadA.Bank,
            Visuals = loadA.Visuals,
            ActiveProfile = loadA.ActiveProfile,
            ProfileBanks = loadA.ProfileBanks,
            IsPartialLoad = true,
            SourcePath = pathA,
        };
        var compactedPartial = SidFontArchive.CompactVisuals(partialCopy);
        Assert.True(compactedPartial.IsPartialLoad);
        Assert.Equal(pathA, compactedPartial.SourcePath);

        // Out-of-range visual_id in CloneEntryWithRemappedVisuals throws
        Assert.Throws<InvalidDataException>(() =>
            SidFontArchive.CloneEntryWithRemappedVisuals(MakeEntry("gm:001", "Bad", 1, visualId: 9, loss: 1f), [], []));

        // BuildMixAndMatch produces valid FormatVersion 2 multi-profile pack
        var mixed = SidFontStack.BuildMixAndMatch(
            new SidFontManifest { Id = "mix", Name = "Mix", PrimaryChip = "8580", Multispeed = 1 },
            [(loadA, loadA.Bank.Entries[0])]);
        Assert.Equal(SidFontArchive.FormatVersion, mixed.Manifest.FormatVersion);
        Assert.Single(mixed.Manifest.Profiles);
        Assert.Contains("8580_1x", mixed.ProfileBanks.Keys);
        SidFontArchive.Save(outPath, mixed);
        Assert.True(File.Exists(outPath));
    }

    [Fact]
    public void Save_BackfillsMissingOptionalMetadataFromSiblingProfile()
    {
        SidFontComboLayer[] layers =
        [
            new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1f, Transpose = 0 },
            new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.75f, Transpose = 12 },
        ];
        var sparse4x = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano & Strings",
            Category = "Combo",
            ComboLayers = null, // simulates sparse metadata in default profile
            Cells = MakeEntry("combo:gm_0+48", "Piano & Strings", null, null, 1.2f).Cells,
        };
        var rich1x = new SidFontEntry
        {
            Id = "combo:gm_0+48",
            Name = "Piano & Strings",
            Category = "Combo",
            ComboLayers = layers,
            PreviewPattern = "chord_arp",
            RegisterAnchors = [32, 49, 66],
            KeyRange = [24, 74],
            Cells = MakeEntry("combo:gm_0+48", "Piano & Strings", null, null, 2.0f).Cells,
        };
        var file = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "meta_backfill",
                Name = "Meta Backfill",
                DefaultProfile = "8580_4x",
                Profiles = ["8580_1x", "8580_4x"],
                PrimaryChip = "8580",
                Multispeed = 4,
            },
            Bank = new SidFontBank { Entries = [sparse4x] },
            ActiveProfile = "8580_4x",
            ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
            {
                ["8580_1x"] = new SidFontBank { Entries = [rich1x] },
                ["8580_4x"] = new SidFontBank { Entries = [sparse4x] },
            },
        };

        string zipPath = Path.Combine(_tempDir, "meta_backfill.sidfont");
        SidFontArchive.Save(zipPath, file);

        var loaded = SidFontArchive.Load(zipPath, loadAllProfiles: true);
        var entry = loaded.Bank.Entries.Single(e => e.Id == "combo:gm_0+48");
        Assert.NotNull(entry.ComboLayers);
        Assert.Equal(2, entry.ComboLayers!.Count);
        Assert.Equal(48, entry.ComboLayers[1].Program);
        Assert.Equal([32, 49, 66], entry.RegisterAnchors!);
        Assert.Equal([24, 74], entry.KeyRange!);
        Assert.Equal("chord_arp", entry.PreviewPattern);
    }

    [Fact]
    public void CascadeSync_BackfillsOptionalMetadataEvenWithoutTierChanges()
    {
        SidFontComboLayer[] layers =
        [
            new SidFontComboLayer { Bank = 0, Program = 0, Gain = 1f, Transpose = 0 },
            new SidFontComboLayer { Bank = 0, Program = 48, Gain = 0.75f, Transpose = 12 },
        ];
        SidFontCell[] MakeValidCell(float loss) =>
        [
            new SidFontCell
            {
                Register = "mid",
                Duration = "short",
                VelocityBand = "mid",
                Articulation = "retrigger",
                LoudnessDb = -6f,
                Tiers =
                [
                    new SidFontTier
                    {
                        Kind = SidFontTierKinds.Dry1v,
                        Voices = 1,
                        Chips = ["8580"],
                        Loss = loss,
                        Layers =
                        [
                            new SidFontLayer
                            {
                                Chip = "8580",
                                Genome = new SidFontGenomeData
                                {
                                    Ad = 0x09,
                                    Sr = 0xA0,
                                    WtRows = [new SidFontWtRow(0x21, 0)],
                                },
                            },
                        ],
                    },
                ],
            },
        ];
        var base1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "b1", Name = "B1", PrimaryChip = "8580", Multispeed = 1, Profiles = ["8580_1x"], DefaultProfile = "8580_1x" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "combo:gm_0+48",
                        Name = "Piano & Strings",
                        Category = "Combo",
                        ComboLayers = layers,
                        PreviewPattern = "chord_arp",
                        RegisterAnchors = [32, 49, 66],
                        KeyRange = [24, 74],
                        Cells = MakeValidCell(9.0f), // worse than target -> no tier change
                    },
                ],
            },
            ActiveProfile = "8580_1x",
        };
        var target4x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "t4", Name = "T4", PrimaryChip = "8580", Multispeed = 4, Profiles = ["8580_4x"], DefaultProfile = "8580_4x" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "combo:gm_0+48",
                        Name = "Piano & Strings",
                        Category = "Combo",
                        ComboLayers = null,
                        Cells = MakeValidCell(0.5f),
                    },
                ],
            },
            ActiveProfile = "8580_4x",
        };

        var res = SidFontCascadeSync.SyncFromLowerMultispeed(base1x, target4x, reevaluator: null);
        var entry = res.File.Bank.Entries.Single();
        Assert.NotNull(entry.ComboLayers);
        Assert.Equal(2, entry.ComboLayers!.Count);
        Assert.Equal("chord_arp", entry.PreviewPattern);
        Assert.Equal([32, 49, 66], entry.RegisterAnchors!);
        Assert.Equal([24, 74], entry.KeyRange!);
    }
}
