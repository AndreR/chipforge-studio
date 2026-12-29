using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class SidFontWave4FixesTests : IDisposable
{
    private readonly string _tempDir;

    public SidFontWave4FixesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_Wave4Tests_{Guid.NewGuid():N}");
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

    private static NativeSidGenome MakeMelodicGenome(
        byte ad = 0x19,
        byte sr = 0x94,
        byte wtWave0 = 0x21,
        byte wtWave1 = 0x20,
        byte hasVib = 0,
        byte vibDelay = 0,
        byte vibCmp = 0,
        byte vibShift = 0)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = 0x02,
            FirstWave = 0x09,
            HasVib = hasVib,
            VibDelay = vibDelay,
            VibCmp = vibCmp,
            VibShift = vibShift,
            WtLen = 2,
            WtLoop = 1,
            PtInit = 0x0400,
        };
        unsafe
        {
            g.WtWave[0] = wtWave0;
            g.WtNote[0] = 0x00;
            g.WtWave[1] = wtWave1;
            g.WtNote[1] = 0x00;
        }
        return g;
    }

    private static SidFontTier MakeTier(
        string kind,
        float loss,
        SidFontQualityProfile? profile = null,
        byte hasVib = 0,
        byte vibDelay = 0,
        byte vibCmp = 0,
        byte vibShift = 0,
        byte wtWave0 = 0x21,
        byte wtWave1 = 0x20,
        string origin = SidFontTierOrigins.Native,
        int? sourceMultispeed = null)
    {
        var g = MakeMelodicGenome(
            wtWave0: wtWave0,
            wtWave1: wtWave1,
            hasVib: hasVib,
            vibDelay: vibDelay,
            vibCmp: vibCmp,
            vibShift: vibShift);
        var f = new NativeFilterSpec();
        var layer = SidFontLayer.FromNative(in g, in f, "8580");
        return new SidFontTier
        {
            Kind = kind,
            Voices = 1,
            Chips = ["8580"],
            NeedsFilter = false,
            Loss = loss,
            Origin = origin,
            SourceMultispeed = sourceMultispeed,
            QualityProfile = profile,
            TableCost = layer.ComputeTableCost(),
            Layers = [layer],
        };
    }

    private static SidFontEntry MakeProgramEntry(int program, float loss, string register = "mid", string duration = "long")
    {
        var tier = MakeTier(SidFontTierKinds.Dry1v, loss);
        return new SidFontEntry
        {
            Id = $"gm:{program:D3}",
            Name = SidFontGmCatalog.GetMelodicName(program),
            Category = SidFontCategories.ForGmProgram(program),
            GmProgram = program,
            Cells =
            [
                new SidFontCell
                {
                    Register = register,
                    Duration = duration,
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    TotalRestarts = 1,
                    Tiers = [tier],
                },
            ],
        };
    }

    [Fact]
    public async Task Issue58_Reevaluate_TargetsExplicitMultispeedAndCliProfile_PreservingSiblings()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
        using var sf2Fixture = TestSf2Fixture.ResolveOrCreate([0]);
        string sf2Path = sf2Fixture.Path;
        string archivePath = Path.Combine(_tempDir, "mp_reeval_58.sidfont");

        var bank4x = new SidFontBank { Entries = [MakeProgramEntry(0, 99.0f)] };
        var bank2x = new SidFontBank { Entries = [MakeProgramEntry(0, 98.0f)] };
        var bank1x = new SidFontBank { Entries = [MakeProgramEntry(0, 97.0f)] };
        var legacyEng = new SidFontEngineInfo { DspVersion = 1, LossVersion = "v8.4", Effort = "studio", SampleRate = 24000, AaDecimation = true };

        var initialFile = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "mp_reeval_58",
                Name = "MP Reeval 58",
                PrimaryChip = "8580",
                Multispeed = 4,
                DefaultProfile = "8580_4x",
                Profiles = ["8580_1x", "8580_2x", "8580_4x"],
                Engine = legacyEng,
                ProfileEngines = new Dictionary<string, SidFontEngineInfo>(StringComparer.OrdinalIgnoreCase)
                {
                    ["8580_1x"] = legacyEng,
                    ["8580_2x"] = legacyEng,
                    ["8580_4x"] = legacyEng,
                },
            },
            ActiveProfile = "8580_4x",
            Bank = bank4x,
            ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
            {
                ["8580_1x"] = bank1x,
                ["8580_2x"] = bank2x,
                ["8580_4x"] = bank4x,
            },
        };
        SidFontArchive.Save(archivePath, initialFile);

        // 1. Re-evaluate 2x via SidFontBuildOptions { Reevaluate = true, Multispeed = 2 }
        var svc = new SidFontBuilderService();
        var summary2x = await svc.RunAsync(new SidFontBuildOptions
        {
            OutputPath = archivePath,
            Sf2Path = sf2Path,
            Reevaluate = true,
            Multispeed = 2,
            Workers = 1,
            NoCrossEval = true,
        }, TestContext.Current.CancellationToken);

        Assert.False(summary2x.Cancelled);
        Assert.Equal(1, summary2x.ComputedCells);

        var after2x = SidFontArchive.Load(archivePath, loadAllProfiles: true);
        Assert.Equal("8580_4x", after2x.Manifest.DefaultProfile);
        Assert.Equal(SidFontBuilderService.CurrentLossVersion, after2x.Manifest.ProfileEngines!["8580_2x"].LossVersion);
        Assert.Equal("v8.4", after2x.Manifest.ProfileEngines["8580_4x"].LossVersion);
        Assert.Equal("v8.4", after2x.Manifest.ProfileEngines["8580_1x"].LossVersion);

        var tier2x = Assert.Single(after2x.ProfileBanks["8580_2x"].Entries[0].Cells[0].Tiers);
        Assert.True(tier2x.Loss < 98.0f && tier2x.QualityProfile is not null, $"2x tier was not re-evaluated: loss={tier2x.Loss}");
        Assert.Equal(99.0f, after2x.ProfileBanks["8580_4x"].Entries[0].Cells[0].Tiers[0].Loss);
        Assert.Equal(97.0f, after2x.ProfileBanks["8580_1x"].Entries[0].Cells[0].Tiers[0].Loss);

        // 2. Re-evaluate 1x via CLI `sidfont-build --reevaluate --multispeed 1`
        var (rc, stdout, stderr) = TestToolsRunner.RunTools(
            "sidfont-build",
            "--reevaluate",
            "--out", archivePath,
            "--sf2", sf2Path,
            "--multispeed", "1",
            "--workers", "1",
            "--no-crosseval");
        Assert.True(rc == 0, $"sidfont-build --reevaluate --multispeed 1 failed: {stderr}\n{stdout}");

        var after1x = SidFontArchive.Load(archivePath, loadAllProfiles: true);
        Assert.Equal(SidFontBuilderService.CurrentLossVersion, after1x.Manifest.ProfileEngines!["8580_1x"].LossVersion);
        Assert.Equal(SidFontBuilderService.CurrentLossVersion, after1x.Manifest.ProfileEngines["8580_2x"].LossVersion);
        Assert.Equal("v8.4", after1x.Manifest.ProfileEngines["8580_4x"].LossVersion);
        var tier1x = Assert.Single(after1x.ProfileBanks["8580_1x"].Entries[0].Cells[0].Tiers);
        Assert.True(tier1x.Loss < 97.0f && tier1x.QualityProfile is not null, $"1x tier was not re-evaluated: loss={tier1x.Loss}");
        Assert.Equal(99.0f, after1x.ProfileBanks["8580_4x"].Entries[0].Cells[0].Tiers[0].Loss);
    }

    [Fact]
    public void Issue58_CascadeSync_UpgradeLegacyLoss_ReevaluatesUnprofiledTargetTiersBeforeComparison()
    {
        var cleanQp = new SidFontQualityProfile { AttackSlopeErr = 0.08f, SustainDropoutFrac = 0.01f };
        var source4x = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "pack",
                Name = "Pack",
                PrimaryChip = "8580",
                Multispeed = 4,
                Engine = new SidFontEngineInfo { DspVersion = 10, LossVersion = SidFontBuilderService.CurrentLossVersion, SampleRate = 48000, AaDecimation = true },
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
                                Duration = "long",
                                Tiers = [MakeTier(SidFontTierKinds.Dry1v, 1.50f, cleanQp)],
                            },
                        ],
                    },
                ],
            },
        };

        var target2x = new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "pack",
                Name = "Pack",
                PrimaryChip = "8580",
                Multispeed = 2,
                Engine = new SidFontEngineInfo { DspVersion = 9, LossVersion = "v8.4", SampleRate = 48000, AaDecimation = true },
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
                                Duration = "long",
                                Tiers =
                                [
                                    // Legacy v8.4 tier with optimistic stale loss 1.10f (real v8.5 loss is 4.20f)
                                    MakeTier(SidFontTierKinds.Dry1v, 1.10f, profile: null),
                                    // Unmatched legacy tier whose real v8.5 loss is 1.25f (still better than 1.50f, should upgrade in-place)
                                    MakeTier(SidFontTierKinds.Filtered1v, 0.80f, profile: null) with { NeedsFilter = true },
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
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers = [MakeTier(SidFontTierKinds.Dry1v, 0.90f, profile: null)],
                            },
                        ],
                    },
                ],
            },
        };

        SidFontCascadeEvalResult? Eval(SidFontEntry entry, SidFontCell _, SidFontTier tier)
        {
            if (tier.Origin == SidFontTierOrigins.Inherited)
                return new SidFontCascadeEvalResult(1.50f, null, cleanQp);
            if (entry.Id == "gm:000" && tier.Kind == SidFontTierKinds.Dry1v)
                return new SidFontCascadeEvalResult(4.20f, null, cleanQp);
            if (entry.Id == "gm:000" && tier.Kind == SidFontTierKinds.Filtered1v)
                return new SidFontCascadeEvalResult(1.25f, null, cleanQp);
            return new SidFontCascadeEvalResult(1.40f, null, cleanQp);
        }

        // Without upgradeLegacyLoss, 1.50f (v8.5) loses to stale 1.10f (v8.4)
        var legacyResult = SidFontCascadeSync.SyncFromHigherMultispeed(source4x, target2x, Eval, upgradeLegacyLoss: false);
        Assert.Equal(1, legacyResult.Stats.KeptBetterExistingTiers);
        Assert.Equal(0, legacyResult.Stats.ReplacedNativeWithBetterTiers);
        Assert.Equal("v8.4", legacyResult.File.Manifest.Engine?.LossVersion);

        // With upgradeLegacyLoss, target tiers are re-scored on v8.5 before comparison and engine upgrades to CurrentLossVersion
        var upgradedResult = SidFontCascadeSync.SyncFromHigherMultispeed(source4x, target2x, Eval, upgradeLegacyLoss: true);
        Assert.Equal(1, upgradedResult.Stats.ReplacedNativeWithBetterTiers);
        Assert.Equal(3, upgradedResult.Stats.UpgradedLegacyTiers);
        Assert.Equal(SidFontBuilderService.CurrentLossVersion, upgradedResult.File.Manifest.Engine?.LossVersion);
        Assert.Equal(SidFontBuilderService.CurrentLossVersion, upgradedResult.File.Manifest.ProfileEngines!["8580_2x"].LossVersion);

        var gm000Tiers = upgradedResult.File.Bank.Entries.Single(e => e.Id == "gm:000").Cells[0].Tiers;
        var dry = gm000Tiers.Single(t => t.Kind == SidFontTierKinds.Dry1v);
        var filt = gm000Tiers.Single(t => t.Kind == SidFontTierKinds.Filtered1v);
        Assert.Equal(1.50f, dry.Loss, precision: 3);
        Assert.Equal(SidFontTierOrigins.Inherited, dry.Origin);
        Assert.Equal(1.25f, filt.Loss, precision: 3);
        Assert.NotNull(filt.QualityProfile);

        var gm001Dry = upgradedResult.File.Bank.Entries.Single(e => e.Id == "gm:001").Cells[0].Tiers[0];
        Assert.Equal(1.40f, gm001Dry.Loss, precision: 3);
        Assert.NotNull(gm001Dry.QualityProfile);
    }

    [Fact]
    public void Issue58_SidFontSyncCli_UpgradeLegacyLoss_UpdatesTargetProfileEndToEnd()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
        using var sf2Fixture = TestSf2Fixture.ResolveOrCreate([0]);
        string sf2Path = sf2Fixture.Path;
        string packPath = Path.Combine(_tempDir, "sync_upgrade_58.sidfont");

        var bank4x = new SidFontBank { Entries = [MakeProgramEntry(0, 0.50f)] };
        var bank2x = new SidFontBank { Entries = [MakeProgramEntry(0, 0.10f)] }; // artificially low v8.4 loss
        var v85Eng = new SidFontEngineInfo { DspVersion = 10, LossVersion = SidFontBuilderService.CurrentLossVersion, SampleRate = 48000, AaDecimation = true };
        var v84Eng = new SidFontEngineInfo { DspVersion = 9, LossVersion = "v8.4", SampleRate = 48000, AaDecimation = true };

        SidFontArchive.Save(packPath, new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "sync_upgrade_58",
                Name = "Sync Upgrade 58",
                PrimaryChip = "8580",
                Multispeed = 4,
                DefaultProfile = "8580_4x",
                Profiles = ["8580_2x", "8580_4x"],
                Engine = v85Eng,
                ProfileEngines = new Dictionary<string, SidFontEngineInfo>(StringComparer.OrdinalIgnoreCase)
                {
                    ["8580_2x"] = v84Eng,
                    ["8580_4x"] = v85Eng,
                },
            },
            ActiveProfile = "8580_4x",
            Bank = bank4x,
            ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
            {
                ["8580_2x"] = bank2x,
                ["8580_4x"] = bank4x,
            },
        });

        int rc = SidFontSyncCliRunner.Run([
            "--base", packPath,
            "--target", packPath,
            "--base-profile", "8580_4x",
            "--target-profile", "8580_2x",
            "--sf2", sf2Path,
            "--upgrade-legacy-loss",
            "--workers", "1",
        ]);
        Assert.Equal(0, rc);

        var synced = SidFontArchive.Load(packPath, profile: "8580_2x", loadAllProfiles: true);
        Assert.Equal(SidFontBuilderService.CurrentLossVersion, synced.Manifest.ProfileEngines!["8580_2x"].LossVersion);
        var tier2x = Assert.Single(synced.Bank.Entries[0].Cells[0].Tiers);
        Assert.NotNull(tier2x.QualityProfile);
        Assert.True(tier2x.Loss > 0.10f);
    }

    [Fact]
    public void Issue59_IsAliasEvalAcceptable_RejectsObservedSpikesAndPermitsSmallDeltas()
    {
        // Observed Issue #59 spike failures
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(32.2359f, 5.8751f)); // GM055 +26.36
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(15.0884f, 3.6090f)); // GM127 +11.48
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(9.5427f, 2.6321f));  // GM045 +6.91
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(9.2988f, 2.6321f));  // GM045 +6.67
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(6.0339f, 2.8506f));  // GM003 +3.18

        // Non-finite / non-positive guards
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(float.NaN, 1.0f));
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(0f, 1.0f));
        Assert.False(SidFontBuilderService.IsAliasEvalAcceptable(1.0f, float.PositiveInfinity));

        // Healthy small eval deltas remain accepted
        Assert.True(SidFontBuilderService.IsAliasEvalAcceptable(0.85f, 0.40f));
        Assert.True(SidFontBuilderService.IsAliasEvalAcceptable(1.35f, 1.00f));
        Assert.True(SidFontBuilderService.IsAliasEvalAcceptable(13.00f, 10.00f));
    }

    [Fact]
    public async Task Issue59_SkipVel_RejectsAliasWhenEvalLossSpikes_AndOptimizesNatively()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
        using var sf2Fixture = TestSf2Fixture.ResolveOrCreate([0]);
        string sf2Path = sf2Fixture.Path;
        string archivePath = Path.Combine(_tempDir, "skip_vel_59.sidfont");

        // Existing mid cell has an artificially low Loss (0.05f) and a harsh noise waveform (0x81)
        // whose actual SID eval against the tonal SF2 soft probe spikes well above 0.05 + 0.50.
        var badNoiseTier = MakeTier(SidFontTierKinds.Dry1v, loss: 0.05f, wtWave0: 0x81, wtWave1: 0x80);
        SidFontArchive.Save(archivePath, new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "skip_vel_59",
                Name = "SkipVel 59",
                PrimaryChip = "8580",
                Multispeed = 1,
                SourceSf2 = SidFontBuilderService.ComputeSf2Fingerprint(sf2Path) is var fp
                    ? new SidFontSourceSf2Info { FileName = Path.GetFileName(sf2Path), SizeBytes = fp.SizeBytes, Sha2561mb = fp.Sha256First1MbPlusSize }
                    : null,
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
                                Duration = "long",
                                VelocityBand = "mid",
                                Articulation = "retrigger",
                                Tiers = [badNoiseTier],
                            },
                        ],
                    },
                ],
            },
        });

        var logs = new List<string>();
        var svc = new SidFontBuilderService();
        svc.OnLog += msg => logs.Add(msg);

        var summary = await svc.RunAsync(new SidFontBuildOptions
        {
            Sf2Path = sf2Path,
            OutputPath = archivePath,
            Chip = "8580",
            Multispeed = 1,
            Programs = [0],
            IncludeMelodic = true,
            IncludeDrums = false,
            IncludeCombos = false,
            Registers = ["mid"],
            Durations = ["long"],
            Velocities = ["soft"],
            Effort = AutotuneEffort.Draft,
            IterationsOverride = 16,
            Restarts = 1,
            CrossSid = false,
            Workers = 1,
            Resume = true,
            NoCrossEval = true,
        }, TestContext.Current.CancellationToken);

        Assert.False(summary.Cancelled);
        Assert.Contains(logs, l => l.Contains("[skip-vel]", StringComparison.Ordinal) && l.Contains("rejected alias", StringComparison.Ordinal));

        var loaded = SidFontArchive.Load(archivePath);
        var entry = Assert.Single(loaded.Bank.Entries);
        Assert.False(entry.Aliases?.ContainsKey("mid/long/soft/retrigger") ?? false, "Spike velocity_invariant alias must not be committed.");
        Assert.Contains(entry.Cells, c => c.Register == "mid" && c.Duration == "long" && c.VelocityBand == "soft" && c.Articulation == "retrigger");
    }

    [Fact]
    public void Issue60_HasVibratoDefect_And_EvaluateExistingCellSkip_ForceIncludeDefectiveCells()
    {
        // Clean vibrato: 62.5 ct, even vib_cmp=18
        var cleanVibTier = MakeTier(SidFontTierKinds.Dry1v, 0.40f, hasVib: 1, vibDelay: 2, vibCmp: 18, vibShift: 4);
        Assert.False(SidFontQualityGate.HasVibratoDefect(cleanVibTier));

        // Inactive vibrato with stale non-zero vib_cmp must NOT be flagged
        var inactiveVibTier = MakeTier(SidFontTierKinds.Dry1v, 0.40f, hasVib: 0, vibDelay: 0, vibCmp: 33, vibShift: 2);
        Assert.False(SidFontQualityGate.HasVibratoDefect(inactiveVibTier));

        // Issue #60 cases:
        // gm_081: 131.25 ct (vib_cmp=40 -> steps=21, vib_shift=4)
        var vib131Tier = MakeTier(SidFontTierKinds.Dry1v, 0.41f, hasVib: 1, vibDelay: 2, vibCmp: 40, vibShift: 4);
        // gm_086: 625 ct (vib_cmp=48 -> steps=25, vib_shift=2)
        var vib625Tier = MakeTier(SidFontTierKinds.Dry1v, 0.68f, hasVib: 1, vibDelay: 2, vibCmp: 48, vibShift: 2);
        // gm_004 legato: 425 ct (vib_cmp=32 -> steps=17, vib_shift=2)
        var vib425Tier = MakeTier(SidFontTierKinds.Dry1v, 1.42f, hasVib: 1, vibDelay: 2, vibCmp: 32, vibShift: 2);
        // gm_002/048: odd vib_cmp=19 with low depth (62.5 ct)
        var oddVibCmpTier = MakeTier(SidFontTierKinds.Dry1v, 0.22f, hasVib: 1, vibDelay: 2, vibCmp: 19, vibShift: 5);
        // QualityProfile critical defect with low loss
        var critQpTier = MakeTier(
            SidFontTierKinds.Dry1v,
            0.76f,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.50f, SustainDropoutFrac = 0.01f });

        Assert.True(SidFontQualityGate.HasVibratoDefect(vib131Tier));
        Assert.True(SidFontQualityGate.HasVibratoDefect(vib625Tier));
        Assert.True(SidFontQualityGate.HasVibratoDefect(vib425Tier));
        Assert.True(SidFontQualityGate.HasVibratoDefect(oddVibCmpTier));
        Assert.True(SidFontQualityGate.HasTierQualityOrVibratoDefect(critQpTier));

        static bool EvalSkip(params SidFontTier[] tiers)
        {
            var cell = new SidFontCell { Register = "low", Duration = "short", VelocityBand = "mid", Tiers = [.. tiers] };
            return SidFontBuilderService.EvaluateExistingCellSkip(
                cell, autoTrainer: false, improveAbove: 1.5f,
                deviationFiltered: false, cellDeviation: 0f, deviationMin: 0f,
                improve: true, resume: false, bucketDrainOnly: false, maxRestarts: 24, targetMultispeed: 4).Skip;
        }

        Assert.True(EvalSkip(cleanVibTier));
        Assert.False(EvalSkip(vib131Tier));
        Assert.False(EvalSkip(vib625Tier));
        Assert.False(EvalSkip(oddVibCmpTier));
        Assert.False(EvalSkip(critQpTier));
        // Secondary retained tier defect must also force-include the cell even when best tier is clean
        Assert.False(EvalSkip(cleanVibTier, oddVibCmpTier with { Kind = SidFontTierKinds.SameChip2v, Voices = 2, Loss = 0.50f }));

        // Companion legato repair must also trigger when legato cell has <= improveAbove loss but vibrato/critical defect
        var entryWithDefectiveLegato = new SidFontEntry
        {
            Id = "gm:004",
            Name = "Electric Piano 1",
            GmProgram = 4,
            Cells =
            [
                new SidFontCell { Register = "low", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [cleanVibTier] },
                new SidFontCell { Register = "low", Duration = "short", VelocityBand = "mid", Articulation = "legato", Tiers = [vib425Tier] },
            ],
        };
        Assert.True(SidFontBuilderService.NeedsCompanionLegatoRepair(
            entryWithDefectiveLegato, "low", "short", "mid",
            retriggerLoss: 1.40f, improve: true, improveAbove: 1.5f, autoTrainer: false, maxRestarts: 24,
            out _, out _));

        // ParetoPruneTiers must drop vibrato-defective tier when a clean non-catastrophic tier exists
        var pruned = SidFontArchive.ParetoPruneTiers([vib425Tier, cleanVibTier with { Loss = 1.45f }]);
        var survivor = Assert.Single(pruned);
        Assert.False(SidFontQualityGate.HasVibratoDefect(survivor));
    }

    [Fact]
    public void Issue62_CombosJsonSubset_And_ResumeManifestPreservation()
    {
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
        using var sf2Fixture = TestSf2Fixture.ResolveOrCreate([0, 48, 49, 50, 51]);
        string sf2Path = sf2Fixture.Path;
        string archivePath = Path.Combine(_tempDir, "subset_resume_62.sidfont");
        string subsetJsonPath = Path.Combine(_tempDir, "subset_combos.json");

        var fp = SidFontBuilderService.ComputeSf2Fingerprint(sf2Path);
        const string staleUtc = "2025-01-01T00:00:00.0000000Z";
        var existingCombo1 = new SidFontEntry
        {
            Id = "combo:gm_000_048",
            Name = "Piano + Strings",
            Category = SidFontCategories.Combo,
            UpdatedUtc = staleUtc,
            ComboLayers = [new SidFontComboLayer { Program = 0 }, new SidFontComboLayer { Program = 48 }],
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "short",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    TotalRestarts = 3,
                    Tiers = [MakeTier(SidFontTierKinds.Dry1v, 0.80f)],
                },
            ],
        };
        var existingCombo2 = new SidFontEntry
        {
            Id = "combo:gm_048_049",
            Name = "Strings Layer",
            Category = SidFontCategories.Combo,
            UpdatedUtc = staleUtc,
            ComboLayers = [new SidFontComboLayer { Program = 48 }, new SidFontComboLayer { Program = 49 }],
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "short",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    TotalRestarts = 5,
                    Tiers = [MakeTier(SidFontTierKinds.Dry1v, 0.85f)],
                },
            ],
        };

        SidFontArchive.Save(archivePath, new SidFontFile
        {
            Manifest = new SidFontManifest
            {
                Id = "default_gm_8580",
                Name = "Default GM 8580 Pack",
                Author = "ChipForge Studio",
                Version = "2.1.0",
                Description = "Curated full 128 GM + 47 drums",
                License = "Apache-2.0",
                PrimaryChip = "8580",
                Multispeed = 1,
                SourceSf2 = new SidFontSourceSf2Info
                {
                    FileName = Path.GetFileName(sf2Path),
                    SizeBytes = fp.SizeBytes,
                    Sha2561mb = fp.Sha256First1MbPlusSize,
                },
            },
            Bank = new SidFontBank
            {
                Entries = [MakeProgramEntry(0, 0.50f, "mid", "short"), existingCombo1, existingCombo2],
            },
        });

        var subsetCombos = new List<SidFontComboSpec>
        {
            new()
            {
                Id = "combo:gm_050_051",
                Name = "Synth Strings Pair",
                Layers = [new SidFontComboLayer { Program = 50 }, new SidFontComboLayer { Program = 51 }],
            },
        };
        File.WriteAllText(subsetJsonPath, JsonSerializer.Serialize(subsetCombos));

        // 1. --combos-json with --programs none --drums none --resume must NOT run existing archive combos
        //    and must preserve manifest id, name, author, version, description, license.
        var (rc, stdout, stderr) = TestToolsRunner.RunTools(
            "sidfont-build",
            "--out", archivePath,
            "--sf2", sf2Path,
            "--programs", "none",
            "--drums", "none",
            "--combos-json", subsetJsonPath,
            "--regs", "mid",
            "--durs", "short",
            "--velocities", "mid",
            "--effort", "draft",
            "--iters", "16",
            "--restarts", "1",
            "--workers", "1",
            "--no-crosseval",
            "--resume");
        Assert.True(rc == 0, $"sidfont-build --combos-json failed: {stderr}\n{stdout}");

        var afterSubset = SidFontArchive.Load(archivePath);
        Assert.Equal("default_gm_8580", afterSubset.Manifest.Id);
        Assert.Equal("Default GM 8580 Pack", afterSubset.Manifest.Name);
        Assert.Equal("ChipForge Studio", afterSubset.Manifest.Author);
        Assert.Equal("2.1.0", afterSubset.Manifest.Version);
        Assert.Equal("Curated full 128 GM + 47 drums", afterSubset.Manifest.Description);
        Assert.Equal("Apache-2.0", afterSubset.Manifest.License);

        Assert.Contains(afterSubset.Bank.Entries, e => e.Id == "combo:gm_050_051");
        var keptC1 = afterSubset.Bank.Entries.Single(e => e.Id == "combo:gm_000_048");
        var keptC2 = afterSubset.Bank.Entries.Single(e => e.Id == "combo:gm_048_049");
        Assert.Equal(staleUtc, keptC1.UpdatedUtc);
        Assert.Equal(3, keptC1.Cells[0].TotalRestarts);
        Assert.Equal(staleUtc, keptC2.UpdatedUtc);
        Assert.Equal(5, keptC2.Cells[0].TotalRestarts);

        // 2. Explicit --id / --description overrides still work while preserving unspecified --name
        var (rc2, stdout2, stderr2) = TestToolsRunner.RunTools(
            "sidfont-build",
            "--out", archivePath,
            "--sf2", sf2Path,
            "--programs", "0",
            "--drums", "none",
            "--regs", "mid",
            "--durs", "short",
            "--velocities", "mid",
            "--effort", "draft",
            "--iters", "16",
            "--restarts", "1",
            "--workers", "1",
            "--no-crosseval",
            "--improve",
            "--id", "custom_pack_id",
            "--description", "Custom override description");
        Assert.True(rc2 == 0, $"sidfont-build --improve override failed: {stderr2}\n{stdout2}");

        var afterOverride = SidFontArchive.Load(archivePath);
        Assert.Equal("custom_pack_id", afterOverride.Manifest.Id);
        Assert.Equal("Default GM 8580 Pack", afterOverride.Manifest.Name);
        Assert.Equal("Custom override description", afterOverride.Manifest.Description);
    }
}
