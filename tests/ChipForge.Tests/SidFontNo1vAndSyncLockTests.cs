using System.Text.Json;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class SidFontNo1vAndSyncLockTests
{
    private static SidFontLayer MakeValidLayer(byte wave = 0x21) => new()
    {
        Chip = "8580",
        Genome = new SidFontGenomeData
        {
            WtRows = [new SidFontWtRow(wave, 0x00), new SidFontWtRow(0xFF, 0x00)],
            Ad = 0x18,
            Sr = 0xA0,
        },
        Filter = new SidFontFilterData(),
    };

    private static SidFontTier MakeTier(string kind, int voices, float loss, string[]? chips = null, string origin = SidFontTierOrigins.Native, int sourceMs = 4) => new()
    {
        Kind = kind,
        Voices = voices,
        Chips = [.. (chips ?? ["8580"])],
        Loss = loss,
        Origin = origin,
        SourceMultispeed = sourceMs,
        Layers = Enumerable.Range(0, Math.Max(1, Math.Min(voices, (chips?.Length ?? 1)))).Select(_ => MakeValidLayer()).ToList(),
    };

    private static SidFontFile MakePack(int multispeed, params SidFontEntry[] entries) => new()
    {
        Manifest = new SidFontManifest
        {
            Id = $"test_{multispeed}x",
            Name = $"Test {multispeed}x",
            PrimaryChip = "8580",
            Multispeed = multispeed,
            DefaultProfile = $"8580_{multispeed}x",
            Profiles = [$"8580_{multispeed}x"],
        },
        Bank = new SidFontBank
        {
            Entries = [.. entries],
        },
    };

    [Fact]
    public void CellHasSingleVoiceTier_Distinguishes1vFromMultiVoiceAndNoWaveform()
    {
        var only2v = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            Tiers = [MakeTier(SidFontTierKinds.CrossSid2v, voices: 2, loss: 0.12f, chips: ["8580", "8580"])],
        };
        Assert.False(SidFontArchive.CellHasSingleVoiceTier(only2v));

        var noWf1v = new SidFontCell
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
                    Layers = [new SidFontLayer { Chip = "8580", Genome = new SidFontGenomeData { WtRows = [] } }],
                }
            ],
        };
        Assert.False(SidFontArchive.CellHasSingleVoiceTier(noWf1v));

        var valid1v = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            Tiers = [MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.22f)],
        };
        Assert.True(SidFontArchive.CellHasSingleVoiceTier(valid1v));
    }

    [Fact]
    public void SidFontCell_UserLocked_OmitsWhenFalseAndRoundTripsWhenTrue()
    {
        var unlocked = new SidFontCell { Register = "mid", Duration = "long" };
        string jsonUnlocked = JsonSerializer.Serialize(unlocked, SidFontJson.Options);
        Assert.DoesNotContain("user_locked", jsonUnlocked);

        var locked = new SidFontCell { Register = "mid", Duration = "long", UserLocked = true };
        string jsonLocked = JsonSerializer.Serialize(locked, SidFontJson.Options);
        Assert.Contains("\"user_locked\": true", jsonLocked);

        var roundTripped = JsonSerializer.Deserialize<SidFontCell>(jsonLocked, SidFontJson.Options);
        Assert.NotNull(roundTripped);
        Assert.True(roundTripped!.UserLocked);
    }

    [Fact]
    public void CascadeSync_ProtectsUserLockedCellAndPreserveExistingCells()
    {
        var srcEntry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Piano",
            GmProgram = 0,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "long",
                    Tiers = [MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.08f, sourceMs: 4)],
                },
                new SidFontCell
                {
                    Register = "high",
                    Duration = "short",
                    UserLocked = true,
                    Tiers = [MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.09f, sourceMs: 4)],
                },
            ],
        };

        var dstEntry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Piano",
            GmProgram = 0,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "long",
                    UserLocked = true,
                    Tiers = [MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.30f, sourceMs: 1)],
                },
            ],
        };

        var src = MakePack(4, srcEntry);
        var dst = MakePack(1, dstEntry);
        Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?> eval = (SidFontEntry _, SidFontCell _, SidFontTier _) =>
            new SidFontCascadeEvalResult(0.10f, null, new SidFontQualityProfile());

        var res = SidFontCascadeSync.SyncFromHigherMultispeed(src, dst, eval, forceReimport: true);
        Assert.Equal(0, res.Stats.SkippedLockedEntries);
        Assert.Equal(1, res.Stats.SkippedLockedCells);
        Assert.Equal(0, res.Stats.SkippedPreservedCells);
        var syncedEntry = Assert.Single(res.File.Bank.Entries);
        var lockedMid = syncedEntry.Cells.First(c => c.Register == "mid");
        Assert.True(lockedMid.UserLocked);
        Assert.Equal(0.30f, lockedMid.Tiers[0].Loss, 4);
        Assert.Contains(syncedEntry.Cells, c => c.Register == "high");
        Assert.False(syncedEntry.Cells.First(c => c.Register == "high").UserLocked);

        // preserveExistingCells also skips unlocked existing cells while importing missing cells
        var dstUnlocked = MakePack(1, dstEntry with
        {
            Cells = [dstEntry.Cells[0] with { UserLocked = false }],
        });
        var resPreserve = SidFontCascadeSync.SyncFromHigherMultispeed(
            src, dstUnlocked, eval, forceReimport: true, preserveExistingCells: true);
        Assert.Equal(0, resPreserve.Stats.SkippedLockedEntries);
        Assert.Equal(0, resPreserve.Stats.SkippedLockedCells);
        Assert.Equal(1, resPreserve.Stats.SkippedPreservedCells);
        var preservedMid = resPreserve.File.Bank.Entries[0].Cells.First(c => c.Register == "mid");
        Assert.Equal(0.30f, preservedMid.Tiers[0].Loss, 4);
        Assert.Contains(resPreserve.File.Bank.Entries[0].Cells, c => c.Register == "high");

        // Shared entry with a target-only locked cell without QualityProfile must stay untouched under upgradeLegacyLoss
        var dstWithLockedTargetOnly = MakePack(1, dstEntry with
        {
            Cells =
            [
                .. dstEntry.Cells,
                new SidFontCell
                {
                    Register = "low",
                    Duration = "long",
                    UserLocked = true,
                    Tiers = [MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 0.45f, sourceMs: 1)],
                },
            ],
        });
        var resLegacy = SidFontCascadeSync.SyncFromHigherMultispeed(
            src, dstWithLockedTargetOnly, eval, forceReimport: true, upgradeLegacyLoss: true);
        var untouchedLow = resLegacy.File.Bank.Entries[0].Cells.First(c => c.Register == "low");
        Assert.Equal(0.45f, untouchedLow.Tiers[0].Loss, 4);
        Assert.Equal(2, resLegacy.Stats.SkippedLockedCells);
    }

    [Fact]
    public void ParetoPruneTiers_CleanFilteredOr2v_DoesNotPruneNonCatastrophicDry1v()
    {
        var defectiveDry = MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 2.20f) with
        {
            NeedsFilter = false,
            QualityProfile = new SidFontQualityProfile
            {
                AttackSlopeErr = 0.50f, // critical defect, but non-catastrophic loss (2.20 <= max(5.0, 2.5*1.20))
                SustainDropoutFrac = 0.0f,
                RoughnessExcess = 0.02f,
                DcDriftExcess = 0.01f,
            },
        };
        var cleanFiltered = MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 1.20f) with
        {
            NeedsFilter = true,
            Layers =
            [
                MakeValidLayer() with
                {
                    Filter = new SidFontFilterData
                    {
                        Enabled = 1,
                        Mode = Gt2Constants.FilterLp,
                        Cutoff = 0x40,
                        Res = 4,
                        VoiceMask = 1,
                    },
                },
            ],
            QualityProfile = new SidFontQualityProfile
            {
                AttackSlopeErr = 0.05f,
                SustainDropoutFrac = 0.0f,
                RoughnessExcess = 0.02f,
                DcDriftExcess = 0.01f,
            },
        };
        var clean2v = MakeTier(SidFontTierKinds.SameChip2v, voices: 2, loss: 1.00f) with
        {
            NeedsFilter = false,
            Layers =
            [
                MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 1.00f).Layers[0],
                MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 1.00f).Layers[0],
            ],
            QualityProfile = new SidFontQualityProfile
            {
                AttackSlopeErr = 0.04f,
                SustainDropoutFrac = 0.0f,
                RoughnessExcess = 0.02f,
                DcDriftExcess = 0.01f,
            },
        };

        var keptWithFilt = SidFontArchive.ParetoPruneTiers([defectiveDry, cleanFiltered]);
        Assert.Contains(keptWithFilt, t => t.Kind == SidFontTierKinds.Dry1v && !t.NeedsFilter);
        Assert.Contains(keptWithFilt, t => t.Kind == SidFontTierKinds.Filtered1v);

        var keptWith2v = SidFontArchive.ParetoPruneTiers([defectiveDry, clean2v]);
        Assert.Contains(keptWith2v, t => t.Kind == SidFontTierKinds.Dry1v && !t.NeedsFilter);
        Assert.Contains(keptWith2v, t => t.Kind == SidFontTierKinds.SameChip2v);

        // A cleaner dry_1v (same hardware budget class) still replaces the defective dry_1v.
        var cleanDry = MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 2.30f) with
        {
            NeedsFilter = false,
            QualityProfile = new SidFontQualityProfile
            {
                AttackSlopeErr = 0.05f,
                SustainDropoutFrac = 0.0f,
                RoughnessExcess = 0.02f,
                DcDriftExcess = 0.01f,
            },
        };
        var keptWithCleanDry = SidFontArchive.ParetoPruneTiers([defectiveDry, cleanDry]);
        Assert.Single(keptWithCleanDry);
        Assert.Equal(2.30f, keptWithCleanDry[0].Loss, 3);
    }

    [Fact]
    public void MergeLegatoAndRetriggerTiers_PreservesMissing1vBudgetClassesFromRetrigger()
    {
        var defectiveProfile = new SidFontQualityProfile
        {
            AttackSlopeErr = 0.61f,
            SustainDropoutFrac = 0.01f,
            RoughnessExcess = 0.02f,
            DcDriftExcess = 0.01f,
        };
        var cleanProfile = new SidFontQualityProfile
        {
            AttackSlopeErr = 0.37f,
            SustainDropoutFrac = 0.0f,
            RoughnessExcess = 0.02f,
            DcDriftExcess = 0.01f,
        };

        var retrigDry1v = MakeTier(SidFontTierKinds.Dry1v, voices: 1, loss: 1.261f) with
        {
            NeedsFilter = false,
            QualityProfile = defectiveProfile,
        };
        var retrigCompact = MakeTier(SidFontTierKinds.Compact, voices: 1, loss: 0.381f) with
        {
            NeedsFilter = true,
            Layers = [MakeValidLayer() with { Filter = new SidFontFilterData { Enabled = 1, Mode = Gt2Constants.FilterLp, Cutoff = 0x40, Res = 0x0B, VoiceMask = 1 } }],
            QualityProfile = defectiveProfile,
        };
        var clean3v = MakeTier(SidFontTierKinds.CrossSid3v, voices: 3, loss: 0.262f, chips: ["8580", "8580"]) with
        {
            NeedsFilter = true,
            Layers =
            [
                MakeValidLayer() with { Filter = new SidFontFilterData { Enabled = 1, Mode = Gt2Constants.FilterLp, Cutoff = 0x40, Res = 0x0B, VoiceMask = 1 } },
                MakeValidLayer(),
            ],
            QualityProfile = cleanProfile,
        };

        var existingLegato = new SidFontCell
        {
            Register = "low",
            Duration = "long",
            VelocityBand = "mid",
            Articulation = "legato",
            Tiers = [clean3v],
        };

        var merged = SidFontBuilderService.MergeLegatoAndRetriggerTiers(
            legatoTier: null,
            existingLegatoCell: existingLegato,
            prunedRetriggerTiers: [retrigDry1v, retrigCompact, clean3v]);

        Assert.Contains(merged, t => t.Kind == SidFontTierKinds.Dry1v && !t.NeedsFilter);
        Assert.Contains(merged, t => t.Kind == SidFontTierKinds.Compact && t.NeedsFilter);
        Assert.Contains(merged, t => t.Kind == SidFontTierKinds.CrossSid3v);

        // When a clean filtered_1v legato tier already exists, a non-catastrophic defective dry_1v
        // from retrigger must still be preserved because filtered_1v cannot substitute for dry_1v.
        var cleanLegFilt = MakeTier(SidFontTierKinds.Filtered1v, voices: 1, loss: 0.45f) with
        {
            NeedsFilter = true,
            Layers = [MakeValidLayer() with { Filter = new SidFontFilterData { Enabled = 1, Mode = Gt2Constants.FilterLp, Cutoff = 0x40, Res = 0x04, VoiceMask = 1 } }],
            QualityProfile = cleanProfile,
        };
        var mergedWithFiltLeg = SidFontBuilderService.MergeLegatoAndRetriggerTiers(
            legatoTier: cleanLegFilt,
            existingLegatoCell: existingLegato with { Tiers = [cleanLegFilt] },
            prunedRetriggerTiers: [retrigDry1v]);

        Assert.Contains(mergedWithFiltLeg, t => t.Kind == SidFontTierKinds.Dry1v && !t.NeedsFilter);
        Assert.Contains(mergedWithFiltLeg, t => t.Kind == SidFontTierKinds.Filtered1v && t.NeedsFilter);
    }
}
