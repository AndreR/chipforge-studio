using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class Stage2CascadeSyncTests
{
    private static SidFontLayer MakeWtLayer(byte firstWave, params (byte Wave, byte Note)[] wtRows)
    {
        var g = new SidFontGenomeData
        {
            Ad = 0x09,
            Sr = 0xA4,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = firstWave,
            WtLoop = -1,
            WtRows = wtRows.Select(r => new SidFontWtRow(r.Wave, r.Note)).ToList(),
            PtInit = 0x0800,
        };
        var nativeG = g.ToNative();
        return SidFontLayer.FromNative(in nativeG, default, "8580");
    }

    [Fact]
    public void DownscaleWavetable_PreservesTonalSustainInNoiseToTonalTransitionAcrossRatio4()
    {
        var src = new List<SidFontWtRow>
        {
            new(0x81, 0x00),
            new(0x41, 0x00),
        };

        var (rows, loop) = SidFontCascadeSync.DownscaleWavetable(src, srcLoop: 1, ratio: 4);

        Assert.Contains(rows, r => r.Wave == 0x41);
        Assert.DoesNotContain(rows, r => r.Wave == 0x81 && rows.Count == 1);
        Assert.Equal([new SidFontWtRow(0x81, 0x00), new SidFontWtRow(0x41, 0x00)], rows);
        Assert.Equal((sbyte)1, loop);
    }

    [Fact]
    public void DownscaleWavetable_PreservesExplicitWaveformAndCommandsAndScalesWaitRowsAcrossRatios()
    {
        var srcWithCommands = new List<SidFontWtRow>
        {
            new(0xF5, 0x5C),
            new(0x81, 0x00),
            new(0xF6, 0xA4),
            new(0x41, 0x00),
        };

        foreach (int ratio in new[] { 2, 4 })
        {
            var (rows, _) = SidFontCascadeSync.DownscaleWavetable(srcWithCommands, srcLoop: -1, ratio: ratio);
            Assert.Contains(rows, r => r.Wave == 0xF5 && r.Note == 0x5C);
            Assert.Contains(rows, r => r.Wave == 0xF6 && r.Note == 0xA4);
            Assert.Contains(rows, r => r.Wave == 0x41);
            Assert.True(rows.Count <= 16);
        }

        var srcWithWait = new List<SidFontWtRow>
        {
            new(0x81, 0x00),
            new(0x08, 0x80),
            new(0xF7, 0x21),
        };

        var (rows2x, loop2x) = SidFontCascadeSync.DownscaleWavetable(srcWithWait, srcLoop: 2, ratio: 2);
        Assert.Equal(
            [new SidFontWtRow(0x81, 0x00), new SidFontWtRow(0x04, 0x80), new SidFontWtRow(0xF7, 0x21)],
            rows2x);
        Assert.Equal((sbyte)2, loop2x);

        var (rows4x, loop4x) = SidFontCascadeSync.DownscaleWavetable(srcWithWait, srcLoop: 2, ratio: 4);
        Assert.Equal(
            [new SidFontWtRow(0x81, 0x00), new SidFontWtRow(0x02, 0x80), new SidFontWtRow(0xF7, 0x21)],
            rows4x);
        Assert.Equal((sbyte)2, loop4x);

        var srcShortWait = new List<SidFontWtRow>
        {
            new(0x02, 0x80),
            new(0x41, 0x00),
        };
        var (rowsShort4x, _) = SidFontCascadeSync.DownscaleWavetable(srcShortWait, srcLoop: -1, ratio: 4);
        Assert.Equal([new SidFontWtRow(0x41, 0x00)], rowsShort4x);
    }

    [Fact]
    public void CountNoWaveformLayers_FlagsNoWfAndAcceptsExplicitWaveformsAndF7()
    {
        var noWfLayer = MakeWtLayer(firstWave: 0xFF, (0xF5, 0x5C));
        var validWtLayer = MakeWtLayer(firstWave: 0xFF, (0x41, 0x00));
        var validF7Layer = MakeWtLayer(firstWave: 0x09, (0xF7, 0x21));
        var validFirstWaveLayer = MakeWtLayer(firstWave: 0x21, (0x00, 0x00));

        var bank = new SidFontBank
        {
            Entries =
            [
                new SidFontEntry
                {
                    Id = "gm:000",
                    Name = "Legacy Broken",
                    Category = "Piano",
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
                                    Loss = 0.5f,
                                    Layers = [noWfLayer, validWtLayer],
                                },
                                new SidFontTier
                                {
                                    Kind = SidFontTierKinds.Filtered1v,
                                    Voices = 1,
                                    Loss = 0.4f,
                                    Layers = [noWfLayer],
                                },
                            ],
                        },
                    ],
                },
                new SidFontEntry
                {
                    Id = "gm:001",
                    Name = "Healthy Entry",
                    Category = "Piano",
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
                                    Loss = 0.3f,
                                    Layers = [validF7Layer, validFirstWaveLayer],
                                },
                            ],
                        },
                    ],
                },
            ],
        };

        var (affectedEntries, affectedLayers) = SidFontArchive.CountNoWaveformLayers(bank);
        Assert.Equal(1, affectedEntries);
        Assert.Equal(2, affectedLayers);
    }

    [Fact]
    public void ParetoPruneTiers_DropsNoWfAndNonFiniteTiersWhenHealthyAlternativesExist()
    {
        var noWfLayer = MakeWtLayer(firstWave: 0xFF, (0xF5, 0x5C));
        var healthyLayer = MakeWtLayer(firstWave: 0x09, (0x41, 0x00));

        var candidates = new List<SidFontTier>
        {
            // Non-finite loss must always be dropped even if cheaper/lower.
            new()
            {
                Kind = SidFontTierKinds.Minimal,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = float.NaN,
                TableCost = new SidFontTableCost { WtRows = 1 },
                Layers = [healthyLayer],
            },
            // NO_WF tier with artificially low loss must neither survive nor dominate healthy Dry1v.
            new()
            {
                Kind = SidFontTierKinds.Compact,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.001f,
                TableCost = new SidFontTableCost { WtRows = 1 },
                Layers = [noWfLayer],
            },
            new()
            {
                Kind = SidFontTierKinds.Dry1v,
                Voices = 1,
                Chips = ["8580"],
                NeedsFilter = false,
                Loss = 0.350f,
                TableCost = new SidFontTableCost { WtRows = 2 },
                Layers = [healthyLayer],
            },
        };

        var pruned = SidFontArchive.ParetoPruneTiers(candidates);
        Assert.Single(pruned);
        Assert.Equal(SidFontTierKinds.Dry1v, pruned[0].Kind);
        Assert.Equal(0.350f, pruned[0].Loss, 3);
    }

    [Fact]
    public void SyncFromHigherMultispeed_RejectsCatastrophicDegradationAndNoWfCandidates()
    {
        var healthy4xLayer = MakeWtLayer(firstWave: 0x09, (0x81, 0x00), (0x41, 0x00));
        var noWf4xLayer = MakeWtLayer(firstWave: 0xFF, (0xF5, 0x5C));

        var source4x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "src4x", Name = "Src 4x", Multispeed = 4, PrimaryChip = "8580" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Melodic Catastrophic",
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
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.40f,
                                        Layers = [healthy4xLayer],
                                    },
                                ],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:001",
                        Name = "Melodic Good Backport",
                        Category = "Piano",
                        GmProgram = 1,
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
                                        Loss = 0.40f,
                                        Layers = [healthy4xLayer],
                                    },
                                ],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:002",
                        Name = "NoWf Backport",
                        Category = "Piano",
                        GmProgram = 2,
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
                                        Loss = 0.20f,
                                        Layers = [noWf4xLayer],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var target1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "dst1x", Name = "Dst 1x", Multispeed = 1, PrimaryChip = "8580" },
            Bank = new SidFontBank { Entries = [] },
        };

        var cleanQp = new SidFontQualityProfile { FilterResonance = 0f };
        var result = SidFontCascadeSync.SyncFromHigherMultispeed(
            source4x,
            target1x,
            (entry, _, _) => entry.Id switch
            {
                // Max allowed for melodic with srcLoss=0.40 is max(0.40*2.5+0.50, 3.5) = 3.5 -> 5.0 is rejected!
                "gm:000" => new SidFontCascadeEvalResult(5.0f, null, cleanQp),
                // Healthy backport -> accepted!
                "gm:001" => new SidFontCascadeEvalResult(0.65f, null, cleanQp),
                // Should never even be accepted because layer is NO_WF.
                "gm:002" => new SidFontCascadeEvalResult(0.10f, null, cleanQp),
                _ => null,
            });

        Assert.Single(result.File.Bank.Entries);
        Assert.Equal("gm:001", result.File.Bank.Entries[0].Id);
        Assert.Equal(1, result.Stats.ImportedNewTiers);
    }

    [Fact]
    public void TierHasNoWaveform_FlagsZeroLayerTiers_AndParetoPruneTiersPreservesNoWfOnlySets()
    {
        var noWfLayer = MakeWtLayer(firstWave: 0xFF, (0xF5, 0x5C));
        var healthyLayer = MakeWtLayer(firstWave: 0x09, (0x41, 0x00));

        var zeroLayerTier = new SidFontTier
        {
            Kind = SidFontTierKinds.Minimal,
            Voices = 1,
            Chips = ["8580"],
            NeedsFilter = false,
            Loss = 0.001f,
            TableCost = new SidFontTableCost { WtRows = 1 },
            Layers = [],
        };

        Assert.True(SidFontArchive.TierHasNoWaveform(zeroLayerTier));

        var healthyTier = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            NeedsFilter = false,
            Loss = 0.350f,
            TableCost = new SidFontTableCost { WtRows = 2 },
            Layers = [healthyLayer],
        };

        var prunedMixed = SidFontArchive.ParetoPruneTiers([zeroLayerTier, healthyTier]);
        Assert.Single(prunedMixed);
        Assert.Equal(SidFontTierKinds.Dry1v, prunedMixed[0].Kind);

        // When only NO_WF tiers exist (no healthy alternative), finite non-dominated NO_WF tiers survive.
        var noWfLayer2 = MakeWtLayer(firstWave: 0xFF, (0xF5, 0x3A), (0xF6, 0xA8));
        var noWfCompact = new SidFontTier
        {
            Kind = SidFontTierKinds.Compact,
            Voices = 1,
            Chips = ["8580"],
            NeedsFilter = false,
            Loss = 0.400f,
            TableCost = new SidFontTableCost { WtRows = 1 },
            Layers = [noWfLayer],
        };
        var noWfDry = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            NeedsFilter = false,
            Loss = 0.300f,
            TableCost = new SidFontTableCost { WtRows = 2 },
            Layers = [noWfLayer2],
        };
        var noWfNan = zeroLayerTier with { Loss = float.NaN };

        var prunedNoWfOnly = SidFontArchive.ParetoPruneTiers([noWfNan, noWfCompact, noWfDry]);
        Assert.Equal(2, prunedNoWfOnly.Count);
        Assert.Equal([SidFontTierKinds.Compact, SidFontTierKinds.Dry1v], prunedNoWfOnly.Select(t => t.Kind).ToArray());
    }

    [Fact]
    public void DownscaleWavetable_PreservesNonConcreteFramesWithCommands_AndPreservesExplicitWaveformsUnderCap()
    {
        var cmdAndFrameSrc = new List<SidFontWtRow>
        {
            new(0xF5, 0x5C),
            new(0x00, 0x80),
            new(0x00, 0x80),
            new(0xE0, 0x81),
            new(0x00, 0x80),
            new(0x41, 0x00),
        };

        var (cmdRows, _) = SidFontCascadeSync.DownscaleWavetable(cmdAndFrameSrc, srcLoop: -1, ratio: 4);
        Assert.Contains(cmdRows, r => r.Wave == 0xF5 && r.Note == 0x5C);
        Assert.Contains(cmdRows, r => r.Wave == 0x00 && r.Note == 0x80);
        Assert.Contains(cmdRows, r => r.Wave == 0x41 && r.Note == 0x00);

        // 15 critical 0xF5 commands + explicit attack 0x41 + wait 0x04 + explicit sustain 0x21 (= 17 rows at 2x before cap).
        var cappedWithCommands = new List<SidFontWtRow>();
        for (int k = 0; k < 15; k++)
            cappedWithCommands.Add(new SidFontWtRow(0xF5, (byte)(0x40 + k)));
        cappedWithCommands.Add(new SidFontWtRow(0x41, 0x00));
        cappedWithCommands.Add(new SidFontWtRow(0x04, 0x80));
        cappedWithCommands.Add(new SidFontWtRow(0x21, 0x00));

        var (cappedRows, _) = SidFontCascadeSync.DownscaleWavetable(cappedWithCommands, srcLoop: -1, ratio: 2);
        Assert.Equal(16, cappedRows.Count);
        Assert.Contains(cappedRows, r => r.Wave == 0x41);
        Assert.Contains(cappedRows, r => r.Wave == 0x21);
        Assert.Equal((byte)0x21, cappedRows[^1].Wave);

        // >16 explicit waveform rows: cap drops redundant interior explicit row and keeps final sustain waveform.
        var manyExplicit = new List<SidFontWtRow>();
        for (int k = 0; k < 17; k++)
        {
            manyExplicit.Add(new SidFontWtRow(0x41, (byte)k));
            manyExplicit.Add(new SidFontWtRow(0x02, 0x80));
        }
        manyExplicit.Add(new SidFontWtRow(0x21, 0x00));

        var (explicitCapped, _) = SidFontCascadeSync.DownscaleWavetable(manyExplicit, srcLoop: -1, ratio: 2);
        Assert.Equal(16, explicitCapped.Count);
        Assert.Equal((byte)0x21, explicitCapped[^1].Wave);
    }

    [Fact]
    public void SyncFromHigherMultispeed_ReplacesBrokenNoWfAndNaNTiers_AndDoesNotCountRejectedNewTiersAsKept()
    {
        const string t1 = "2026-01-01T00:00:00.0000000Z";
        var healthyLayer = MakeWtLayer(firstWave: 0x09, (0x81, 0x00), (0x41, 0x00));
        var noWfLayer = MakeWtLayer(firstWave: 0xFF, (0xF5, 0x5C));

        var source4x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "src4x", Name = "Src 4x", Multispeed = 4, PrimaryChip = "8580", UpdatedUtc = t1 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Heal Broken Existing",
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
                                    new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.40f, Layers = [healthyLayer] },
                                    new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], NeedsFilter = true, Loss = 0.35f, Layers = [healthyLayer with { Filter = new SidFontFilterData { Enabled = 1, Mode = 0x90, Cutoff = 0x60, Res = 4, VoiceMask = 0x07 } }] },
                                ],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:001",
                        Name = "Rejected Brand New",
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
                                    new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.0f, Layers = [healthyLayer] },
                                    new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], Loss = 0.20f, Layers = [noWfLayer] },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var target1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "dst1x", Name = "Dst 1x", Multispeed = 1, PrimaryChip = "8580", UpdatedUtc = t1 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Heal Broken Existing",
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
                                        Loss = 0.001f, // Artificially low legacy NO_WF loss
                                        Origin = SidFontTierOrigins.Native,
                                        Layers = [noWfLayer],
                                    },
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Filtered1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = true,
                                        Loss = float.NaN, // Corrupt NaN loss with matching timestamp
                                        Origin = SidFontTierOrigins.Inherited,
                                        SourceMultispeed = 4,
                                        SourceUpdatedUtc = t1,
                                        Layers = [healthyLayer],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var cleanQp = new SidFontQualityProfile { FilterResonance = 0f };
        var result = SidFontCascadeSync.SyncFromHigherMultispeed(
            source4x,
            target1x,
            (entry, _, tier) => (entry.Id, tier.Kind) switch
            {
                ("gm:000", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(0.55f, null, cleanQp),
                ("gm:000", SidFontTierKinds.Filtered1v) => new SidFontCascadeEvalResult(0.50f, null, cleanQp),
                // srcTier.Loss == 0f -> maxAllowed = 1.0f -> 1.50f must be rejected!
                ("gm:001", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(1.50f, null, cleanQp),
                ("gm:001", SidFontTierKinds.Filtered1v) => new SidFontCascadeEvalResult(0.10f, null, cleanQp),
                _ => null,
            });

        Assert.Single(result.File.Bank.Entries);
        var healedTiers = result.File.Bank.Entries[0].Cells[0].Tiers;
        Assert.Equal(2, healedTiers.Count);
        Assert.Equal(0.55f, healedTiers.Single(t => t.Kind == SidFontTierKinds.Dry1v).Loss, 3);
        Assert.Equal(0.50f, healedTiers.Single(t => t.Kind == SidFontTierKinds.Filtered1v).Loss, 3);
        Assert.Equal(0, result.Stats.ImportedNewTiers);
        Assert.Equal(1, result.Stats.ReplacedNativeWithBetterTiers);
        Assert.Equal(1, result.Stats.UpdatedInheritedTiers);
        Assert.Equal(0, result.Stats.KeptBetterExistingTiers);
        Assert.Equal(1, result.Stats.SkippedImplausibleTiers);
    }

    [Fact]
    public void SyncFromLowerMultispeed_ReplacesBrokenTiersAndRejectsCatastrophicOrNoWfCandidates()
    {
        const string t1 = "2026-01-01T00:00:00.0000000Z";
        var healthyLayer = MakeWtLayer(firstWave: 0x09, (0x81, 0x00), (0x41, 0x00));
        var noWfLayer = MakeWtLayer(firstWave: 0xFF, (0xF5, 0x5C));

        var source1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "src1x", Name = "Src 1x", Multispeed = 1, PrimaryChip = "8580", UpdatedUtc = t1 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:010",
                        Name = "ZeroLoss Catastrophic",
                        Category = "Piano",
                        GmProgram = 10,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.0f, Layers = [healthyLayer] }],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:011",
                        Name = "BrandNew NoWf",
                        Category = "Piano",
                        GmProgram = 11,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.20f, Layers = [noWfLayer] }],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:012",
                        Name = "BrandNew NaN Reeval",
                        Category = "Piano",
                        GmProgram = 12,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.40f, Layers = [healthyLayer] }],
                            },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:013",
                        Name = "Existing Entry Mixed",
                        Category = "Piano",
                        GmProgram = 13,
                        UpdatedUtc = t1,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "low",
                                Duration = "long",
                                Tiers =
                                [
                                    new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.40f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [healthyLayer] },
                                    new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], NeedsFilter = true, Loss = 0.35f, TableCost = new SidFontTableCost { WtRows = 2 }, Layers = [healthyLayer with { Filter = new SidFontFilterData { Enabled = 1, Mode = 0x90, Cutoff = 0x60, Res = 4, VoiceMask = 0x07 } }] },
                                    new SidFontTier { Kind = SidFontTierKinds.Minimal, Voices = 1, Chips = ["8580"], Loss = 0.10f, TableCost = new SidFontTableCost { WtRows = 1 }, Layers = [noWfLayer] },
                                ],
                            },
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers =
                                [
                                    new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.0f, Layers = [healthyLayer] },
                                    new SidFontTier { Kind = SidFontTierKinds.Filtered1v, Voices = 1, Chips = ["8580"], NeedsFilter = true, Loss = 0.30f, Layers = [healthyLayer] },
                                ],
                            },
                            new SidFontCell
                            {
                                Register = "high",
                                Duration = "long",
                                Tiers =
                                [
                                    new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.20f, Layers = [noWfLayer] },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var target4x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "dst4x", Name = "Dst 4x", Multispeed = 4, PrimaryChip = "8580", UpdatedUtc = t1 },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:013",
                        Name = "Existing Entry Mixed",
                        Category = "Piano",
                        GmProgram = 13,
                        UpdatedUtc = t1,
                        Cells =
                        [
                            new SidFontCell
                            {
                                Register = "low",
                                Duration = "long",
                                Tiers =
                                [
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Dry1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.001f,
                                        Origin = SidFontTierOrigins.Native,
                                        Layers = [noWfLayer],
                                    },
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Filtered1v,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        NeedsFilter = true,
                                        Loss = float.NaN,
                                        Origin = SidFontTierOrigins.Inherited,
                                        SourceMultispeed = 1,
                                        SourceUpdatedUtc = t1,
                                        Layers = [healthyLayer],
                                    },
                                    new SidFontTier
                                    {
                                        Kind = SidFontTierKinds.Minimal,
                                        Voices = 1,
                                        Chips = ["8580"],
                                        Loss = 0.65f,
                                        TableCost = new SidFontTableCost { WtRows = 1 },
                                        Origin = SidFontTierOrigins.Native,
                                        Layers = [MakeWtLayer(firstWave: 0x09, (0x21, 0x00))],
                                    },
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var cleanQp = new SidFontQualityProfile { FilterResonance = 0f };
        var result = SidFontCascadeSync.SyncFromLowerMultispeed(
            source1x,
            target4x,
            (entry, cell, tier) => (entry.Id, cell.Register, tier.Kind) switch
            {
                ("gm:010", "mid", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(1.50f, null, cleanQp),
                ("gm:011", "mid", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(0.10f, null, cleanQp),
                ("gm:012", "mid", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(float.NaN, null, cleanQp),
                ("gm:013", "low", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(0.55f, null, cleanQp),
                ("gm:013", "low", SidFontTierKinds.Filtered1v) => new SidFontCascadeEvalResult(0.50f, null, cleanQp),
                ("gm:013", "low", SidFontTierKinds.Minimal) => new SidFontCascadeEvalResult(0.10f, null, cleanQp),
                ("gm:013", "mid", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(1.80f, null, cleanQp),
                ("gm:013", "mid", SidFontTierKinds.Filtered1v) => new SidFontCascadeEvalResult(0.45f, null, cleanQp),
                ("gm:013", "high", SidFontTierKinds.Dry1v) => new SidFontCascadeEvalResult(0.10f, null, cleanQp),
                _ => null,
            });

        Assert.Single(result.File.Bank.Entries);
        var syncedEntry = result.File.Bank.Entries[0];
        Assert.Equal("gm:013", syncedEntry.Id);
        Assert.Equal(2, syncedEntry.Cells.Count);

        var lowCell = syncedEntry.Cells.Single(c => c.Register == "low");
        Assert.Equal(3, lowCell.Tiers.Count);
        Assert.Equal(0.55f, lowCell.Tiers.Single(t => t.Kind == SidFontTierKinds.Dry1v).Loss, 3);
        Assert.Equal(0.50f, lowCell.Tiers.Single(t => t.Kind == SidFontTierKinds.Filtered1v).Loss, 3);
        Assert.Equal(0.65f, lowCell.Tiers.Single(t => t.Kind == SidFontTierKinds.Minimal).Loss, 3);

        var midCell = syncedEntry.Cells.Single(c => c.Register == "mid");
        Assert.Single(midCell.Tiers);
        Assert.Equal(SidFontTierKinds.Filtered1v, midCell.Tiers[0].Kind);
        Assert.Equal(0.45f, midCell.Tiers[0].Loss, 3);

        Assert.Equal(1, result.Stats.ImportedNewTiers);
        Assert.Equal(1, result.Stats.ReplacedNativeWithBetterTiers);
        Assert.Equal(1, result.Stats.UpdatedInheritedTiers);
        Assert.Equal(1, result.Stats.KeptBetterExistingTiers);
        Assert.Equal(2, result.Stats.SkippedImplausibleTiers);
    }

    [Fact]
    public void Sync_ParallelMatchesSequentialDeterministically_ForBothDirections()
    {
        var layerA = MakeWtLayer(firstWave: 0x09, (0x81, 0x00), (0x41, 0x00));

        SidFontEntry MakeEntry(string id, string name, int prog, float loss, string origin = SidFontTierOrigins.Native, bool locked = false) => new()
        {
            Id = id,
            Name = name,
            Category = "Synth",
            GmProgram = prog,
            UserLocked = locked,
            UpdatedUtc = "2026-12-20T00:00:00Z",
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
                            Loss = loss,
                            Origin = origin,
                            Layers = [layerA],
                        },
                    ],
                },
            ],
        };

        var source4x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "src4x", Name = "Src 4x", Multispeed = 4, PrimaryChip = "8580" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    MakeEntry("gm:001", "NewEntry", 1, 0.30f),
                    MakeEntry("gm:002", "ReplaceNative", 2, 0.25f),
                    MakeEntry("gm:003", "KeepBetter", 3, 0.45f),
                    MakeEntry("gm:004", "UpdateInherited", 4, 0.20f),
                    MakeEntry("gm:005", "LockedEntry", 5, 0.15f, locked: false),
                ],
            },
        };

        var target1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "dst1x", Name = "Dst 1x", Multispeed = 1, PrimaryChip = "8580" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    MakeEntry("gm:002", "ReplaceNative", 2, 0.60f, SidFontTierOrigins.Native),
                    MakeEntry("gm:003", "KeepBetter", 3, 0.20f, SidFontTierOrigins.Native),
                    MakeEntry("gm:004", "UpdateInherited", 4, 0.50f, SidFontTierOrigins.Inherited),
                    MakeEntry("gm:005", "LockedEntry", 5, 0.90f, SidFontTierOrigins.Native, locked: true),
                ],
            },
        };

        static SidFontCascadeEvalResult? Eval(SidFontEntry entry, SidFontCell cell, SidFontTier tier) => entry.Id switch
        {
            "gm:001" => new SidFontCascadeEvalResult(0.32f, null, cleanQpStatic),
            "gm:002" => new SidFontCascadeEvalResult(0.28f, null, cleanQpStatic),
            "gm:003" => new SidFontCascadeEvalResult(0.55f, null, cleanQpStatic),
            "gm:004" => new SidFontCascadeEvalResult(0.22f, null, cleanQpStatic),
            "gm:005" => new SidFontCascadeEvalResult(0.18f, null, cleanQpStatic),
            _ => null,
        };

        // Higher -> Lower
        var hiSeq = SidFontCascadeSync.SyncFromHigherMultispeed(source4x, target1x, Eval, maxDegreeOfParallelism: 1);
        var hiPar = SidFontCascadeSync.SyncFromHigherMultispeed(source4x, target1x, Eval, maxDegreeOfParallelism: 4);

        Assert.Equal(hiSeq.Stats, hiPar.Stats);
        Assert.Equal(
            hiSeq.File.Bank.Entries.Select(e => e.Id),
            hiPar.File.Bank.Entries.Select(e => e.Id));
        for (int i = 0; i < hiSeq.File.Bank.Entries.Count; i++)
        {
            var tSeq = hiSeq.File.Bank.Entries[i].Cells[0].Tiers[0];
            var tPar = hiPar.File.Bank.Entries[i].Cells[0].Tiers[0];
            Assert.Equal(tSeq.Loss, tPar.Loss, 5);
            Assert.Equal(tSeq.Origin, tPar.Origin);
            Assert.Equal(tSeq.SourceMultispeed, tPar.SourceMultispeed);
        }

        // Lower -> Higher (swap speeds)
        var source1x = target1x;
        var target4x = new SidFontFile
        {
            Manifest = source4x.Manifest,
            Bank = new SidFontBank
            {
                Entries =
                [
                    MakeEntry("gm:002", "ReplaceNative", 2, 0.80f, SidFontTierOrigins.Native),
                    MakeEntry("gm:003", "KeepBetter", 3, 0.15f, SidFontTierOrigins.Native),
                    MakeEntry("gm:004", "UpdateInherited", 4, 0.70f, SidFontTierOrigins.Inherited),
                    MakeEntry("gm:005", "LockedEntry", 5, 0.90f, SidFontTierOrigins.Native, locked: true),
                ],
            },
        };
        var loSeq = SidFontCascadeSync.SyncFromLowerMultispeed(source1x, target4x, Eval, maxDegreeOfParallelism: 1);
        var loPar = SidFontCascadeSync.SyncFromLowerMultispeed(source1x, target4x, Eval, maxDegreeOfParallelism: 4);

        Assert.Equal(loSeq.Stats, loPar.Stats);
        Assert.Equal(
            loSeq.File.Bank.Entries.Select(e => e.Id),
            loPar.File.Bank.Entries.Select(e => e.Id));
        for (int i = 0; i < loSeq.File.Bank.Entries.Count; i++)
        {
            var tSeq = loSeq.File.Bank.Entries[i].Cells[0].Tiers[0];
            var tPar = loPar.File.Bank.Entries[i].Cells[0].Tiers[0];
            Assert.Equal(tSeq.Loss, tPar.Loss, 5);
            Assert.Equal(tSeq.Origin, tPar.Origin);
            Assert.Equal(tSeq.SourceMultispeed, tPar.SourceMultispeed);
        }
    }

    [Fact]
    public void SyncFromHigherMultispeed_CountsSkippedImplausibleTiersAcrossAllImportPaths()
    {
        var layer = MakeWtLayer(firstWave: 0x09, (0x81, 0x00), (0x41, 0x00));
        SidFontTier MakeTier(string kind, float loss) => new()
        {
            Kind = kind,
            Voices = 1,
            Chips = ["8580"],
            Loss = loss,
            Origin = SidFontTierOrigins.Native,
            Layers = [layer],
        };

        var source4x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "src4x", Name = "Src 4x", Multispeed = 4, PrimaryChip = "8580" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    // 1. Brand new entry whose downscaled loss exceeds 0.20 * 2.5 + 1.0 = 1.50
                    new SidFontEntry
                    {
                        Id = "perc:90",
                        Name = "Implausible New Drum",
                        Category = "Percussion",
                        GmPercNote = 90,
                        Cells = [new SidFontCell { Register = "mid", Duration = "short", Tiers = [MakeTier(SidFontTierKinds.Dry1v, 0.20f)] }],
                    },
                    // 2. Existing entry with missing cell + missing tier + existing tier
                    new SidFontEntry
                    {
                        Id = "gm:020",
                        Name = "Mixed Paths",
                        Category = "Organ",
                        GmProgram = 20,
                        Cells =
                        [
                            new SidFontCell { Register = "low", Duration = "long", Tiers = [MakeTier(SidFontTierKinds.Dry1v, 0.20f)] },
                            new SidFontCell
                            {
                                Register = "mid",
                                Duration = "long",
                                Tiers =
                                [
                                    MakeTier(SidFontTierKinds.Dry1v, 0.20f),
                                    MakeTier(SidFontTierKinds.Filtered1v, 0.20f),
                                ],
                            },
                        ],
                    },
                ],
            },
        };

        var target2x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "dst2x", Name = "Dst 2x", Multispeed = 2, PrimaryChip = "8580" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:020",
                        Name = "Mixed Paths",
                        Category = "Organ",
                        GmProgram = 20,
                        Cells =
                        [
                            new SidFontCell { Register = "mid", Duration = "long", Tiers = [MakeTier(SidFontTierKinds.Dry1v, 0.45f)] },
                        ],
                    },
                ],
            },
        };

        var result = SidFontCascadeSync.SyncFromHigherMultispeed(
            source4x,
            target2x,
            (_, _, _) => new SidFontCascadeEvalResult(2.10f, null, cleanQpStatic));

        Assert.Single(result.File.Bank.Entries);
        Assert.DoesNotContain(result.File.Bank.Entries, e => e.Id == "perc:90");
        Assert.Equal(0, result.Stats.ImportedNewTiers);
        Assert.Equal(1, result.Stats.KeptBetterExistingTiers);
        Assert.Equal(4, result.Stats.SkippedImplausibleTiers);
    }

    private static readonly SidFontQualityProfile cleanQpStatic = new() { FilterResonance = 0f };
}
