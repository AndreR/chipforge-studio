using ChipForge.Core;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public sealed class SidFontWave8QaFixesTests
{
    private static SidFontLayer MakeLayer(
        byte ad = 0x09,
        byte sr = 0xA2,
        byte firstWave = 0x41,
        (byte Wave, byte Note)[]? wtRows = null,
        sbyte wtLoop = -1,
        (byte L, byte R)[]? ptRows = null,
        sbyte ptLoop = -1,
        byte hasVib = 0,
        byte vibDelay = 0,
        byte vibCmp = 0,
        byte vibShift = 0,
        byte filtEnabled = 0,
        byte filtRes = 0,
        string chip = "8580")
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            FirstWave = firstWave,
            PtInit = 0x0800,
            WtLoop = wtLoop,
            PtLoop = ptLoop,
            HasVib = hasVib,
            VibDelay = vibDelay,
            VibCmp = vibCmp,
            VibShift = vibShift,
        };

        unsafe
        {
            if (wtRows is { Length: > 0 })
            {
                int n = Math.Min(wtRows.Length, 16);
                g.WtLen = (byte)n;
                for (int i = 0; i < n; i++)
                {
                    g.WtWave[i] = wtRows[i].Wave;
                    g.WtNote[i] = wtRows[i].Note;
                }
            }
            if (ptRows is { Length: > 0 })
            {
                int n = Math.Min(ptRows.Length, 16);
                g.PtLen = (byte)n;
                for (int i = 0; i < n; i++)
                {
                    g.PtL[i] = ptRows[i].L;
                    g.PtR[i] = ptRows[i].R;
                }
            }
        }

        var f = new NativeFilterSpec
        {
            FiltEnabled = filtEnabled,
            FiltMode = filtEnabled != 0 ? (byte)0x90 : (byte)0,
            FiltCutoff = filtEnabled != 0 ? (byte)0x60 : (byte)0,
            FiltRes = filtRes,
            FiltVoiceMask = filtEnabled != 0 ? (byte)0x01 : (byte)0,
        };

        return SidFontLayer.FromNative(in g, in f, chip);
    }

    private static SidFontTier MakeTier(
        string kind,
        float loss,
        int voices = 1,
        string[]? chips = null,
        bool needsFilter = false,
        SidFontQualityProfile? profile = null,
        SidFontLayer? layer = null,
        int? sourceMultispeed = 4,
        Dictionary<string, float>? crossEvalMatrix = null)
    {
        var baseLayer = layer ?? MakeLayer(filtEnabled: needsFilter ? (byte)1 : (byte)0, filtRes: needsFilter ? (byte)0x05 : (byte)0);
        return new SidFontTier
        {
            Kind = kind,
            Voices = voices,
            Chips = chips is not null ? [.. chips] : ["8580"],
            NeedsFilter = needsFilter,
            Loss = loss,
            SourceMultispeed = sourceMultispeed,
            QualityProfile = profile,
            CrossEvalMatrix = crossEvalMatrix,
            Layers = [baseLayer],
        };
    }

    [Fact]
    public void Issue94_ParetoPruneTiers_PreservesBest1VFallbackAgainstCleanHigherBudgetTiers()
    {
        var defectiveProfile = new SidFontQualityProfile
        {
            AttackSlopeErr = 0.50f,
            SustainDropoutFrac = 0.01f,
            RoughnessExcess = 0.02f,
            DcDriftExcess = 0.01f,
        };
        var cleanProfile = new SidFontQualityProfile
        {
            AttackSlopeErr = 0.08f,
            SustainDropoutFrac = 0.01f,
            RoughnessExcess = 0.02f,
            DcDriftExcess = 0.01f,
        };

        // Real gm_019/low/long/mid/retrigger scenario: defective 1V + clean CrossSid2v.
        var filt1vDefective = MakeTier(
            SidFontTierKinds.Filtered1v, 1.321f, voices: 1, chips: ["8580"], needsFilter: true, profile: defectiveProfile);
        var crossSid2vClean = MakeTier(
            SidFontTierKinds.CrossSid2v, 1.968f, voices: 2, chips: ["8580", "8580"], needsFilter: false, profile: cleanProfile);

        var keptCross = SidFontArchive.ParetoPruneTiers([filt1vDefective, crossSid2vClean]);
        Assert.Contains(keptCross, t => t.Kind == SidFontTierKinds.Filtered1v && (t.Chips.Count <= 1) && t.Voices == 1);
        Assert.Contains(keptCross, t => t.Kind == SidFontTierKinds.CrossSid2v);

        // Same-chip 3V clean tier must also never evict the only 1V/1-chip fallback.
        var sameChip3vClean = MakeTier(
            SidFontTierKinds.SameChip3v, 1.500f, voices: 3, chips: ["8580"], needsFilter: false, profile: cleanProfile);
        var kept3v = SidFontArchive.ParetoPruneTiers([filt1vDefective, sameChip3vClean]);
        Assert.Contains(kept3v, t => t.Kind == SidFontTierKinds.Filtered1v && t.Voices == 1);
        Assert.Contains(kept3v, t => t.Kind == SidFontTierKinds.SameChip3v);

        // Within the same (1-chip, 1-voice, needsFilter) budget class, a clean 1V tier DOES drop a defective 1V tier.
        // Across filter classes (#136), a clean filtered_1v MUST NOT drop a non-catastrophic defective dry_1v fallback.
        var dry1vDefective = MakeTier(
            SidFontTierKinds.Dry1v, 1.42f, voices: 1, chips: ["8580"], needsFilter: false, profile: defectiveProfile);
        var filt1vClean = MakeTier(
            SidFontTierKinds.Filtered1v, 1.45f, voices: 1, chips: ["8580"], needsFilter: true, profile: cleanProfile);
        var keptAcrossFilter = SidFontArchive.ParetoPruneTiers([dry1vDefective, filt1vClean]);
        Assert.Contains(keptAcrossFilter, t => t.Kind == SidFontTierKinds.Dry1v && !t.NeedsFilter);
        Assert.Contains(keptAcrossFilter, t => t.Kind == SidFontTierKinds.Filtered1v && t.NeedsFilter);

        var dry1vCleanSameClass = MakeTier(
            SidFontTierKinds.Dry1v, 1.45f, voices: 1, chips: ["8580"], needsFilter: false, profile: cleanProfile);
        var keptSameClassDry = SidFontArchive.ParetoPruneTiers([dry1vDefective, dry1vCleanSameClass]);
        var soleSameClassDry = Assert.Single(keptSameClassDry);
        Assert.Equal(SidFontTierKinds.Dry1v, soleSameClassDry.Kind);
        Assert.Equal(1.45f, soleSameClassDry.Loss, 3);

        var filt1vDefectiveSameClass = MakeTier(
            SidFontTierKinds.Filtered1v, 1.42f, voices: 1, chips: ["8580"], needsFilter: true, profile: defectiveProfile);
        var keptSameClassFilt = SidFontArchive.ParetoPruneTiers([filt1vDefectiveSameClass, filt1vClean]);
        var soleSameClassFilt = Assert.Single(keptSameClassFilt);
        Assert.Equal(SidFontTierKinds.Filtered1v, soleSameClassFilt.Kind);
        Assert.Equal(1.45f, soleSameClassFilt.Loss, 3);

        // A clean 1V tier DOES drop a defective higher-budget 2V tier.
        var sameChip2vDefective = MakeTier(
            SidFontTierKinds.SameChip2v, 0.35f, voices: 2, chips: ["8580"], needsFilter: false, profile: defectiveProfile);
        var dry1vClean = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f, voices: 1, chips: ["8580"], needsFilter: false, profile: cleanProfile);
        var keptLowerClean = SidFontArchive.ParetoPruneTiers([dry1vClean, sameChip2vDefective]);
        var soleLowerClean = Assert.Single(keptLowerClean);
        Assert.Equal(SidFontTierKinds.Dry1v, soleLowerClean.Kind);

        // A catastrophically broken defective 1V tier is still dropped when a viable clean tier exists.
        var dry1vCatastrophic = MakeTier(
            SidFontTierKinds.Dry1v, 50.0f, voices: 1, chips: ["8580"], needsFilter: false, profile: defectiveProfile);
        var keptCat = SidFontArchive.ParetoPruneTiers([dry1vCatastrophic, crossSid2vClean]);
        var soleCat = Assert.Single(keptCat);
        Assert.Equal(SidFontTierKinds.CrossSid2v, soleCat.Kind);
    }

    [Fact]
    public void Issue95_CrossDurationLeakHazard_DetectsGateOffLowSustainAndPtLoop_AndBlocksCrossEval()
    {
        var cleanShortTier = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(ad: 0x09, sr: 0xA2, firstWave: 0x41, wtRows: [(0x41, 0x00)], wtLoop: -1, ptLoop: -1));
        var gateOffWtTier = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(ad: 0x09, sr: 0xA2, firstWave: 0x41, wtRows: [(0x41, 0x80), (0x40, 0x80)], wtLoop: -1));
        var loopingGateOffWtTier = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(ad: 0x58, sr: 0x04, firstWave: 0x11, wtRows: [(0x11, 0x80), (0x04, 0x80), (0x10, 0x80), (0x11, 0x80)], wtLoop: 2));
        var setWaveGateOffTier = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(ad: 0x09, sr: 0xA2, firstWave: 0x41, wtRows: [(0x41, 0x80), (0xF7, 0x40)], wtLoop: -1));
        var lowSustainF6ZeroTier = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(ad: 0x09, sr: 0xA2, firstWave: 0x41, wtRows: [(0x41, 0x80), (0xF6, 0x03)], wtLoop: -1));
        var lowSustainF6OneTier = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(ad: 0x09, sr: 0xA2, firstWave: 0x41, wtRows: [(0x41, 0x80), (0xF6, 0x14)], wtLoop: -1));
        var highSustainF6Tier = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(ad: 0x09, sr: 0x22, firstWave: 0x41, wtRows: [(0x41, 0x80), (0xF6, 0xA2)], wtLoop: -1));
        var loopingPtTier = MakeTier(
            SidFontTierKinds.Compact, 0.40f,
            layer: MakeLayer(
                ad: 0x3C, sr: 0x03, firstWave: 0x21,
                wtRows: [(0x21, 0x00)],
                ptRows: [(0x87, 0x09), (0x08, 0x08), (0x8A, 0x70), (0x20, 0xF4)],
                ptLoop: 2));

        Assert.False(cleanShortTier.HasShortToSustainedLeakHazard());
        Assert.False(highSustainF6Tier.HasShortToSustainedLeakHazard());
        Assert.True(gateOffWtTier.HasShortToSustainedLeakHazard());
        Assert.True(loopingGateOffWtTier.HasShortToSustainedLeakHazard());
        Assert.True(setWaveGateOffTier.HasShortToSustainedLeakHazard());
        Assert.True(lowSustainF6ZeroTier.HasShortToSustainedLeakHazard());
        Assert.True(lowSustainF6OneTier.HasShortToSustainedLeakHazard());
        Assert.True(loopingPtTier.HasShortToSustainedLeakHazard());

        // Direction matters: only short -> long/sustained is blocked by IsCrossDurationLeakUnsafe.
        Assert.True(SidFontTier.IsCrossDurationLeakUnsafe("short", "long", gateOffWtTier));
        Assert.True(SidFontTier.IsCrossDurationLeakUnsafe("short", "sustained", setWaveGateOffTier));
        Assert.True(SidFontTier.IsCrossDurationLeakUnsafe("short", "sustained", lowSustainF6ZeroTier));
        Assert.True(SidFontTier.IsCrossDurationLeakUnsafe("short", "sustained", loopingPtTier));
        Assert.False(SidFontTier.IsCrossDurationLeakUnsafe("short", "short", gateOffWtTier));
        Assert.False(SidFontTier.IsCrossDurationLeakUnsafe("long", "sustained", loopingPtTier));
        Assert.False(SidFontTier.IsCrossDurationLeakUnsafe("short", "sustained", cleanShortTier));

        // End-to-end FinalizeEntryAliasesCore verification: hazardous short cells must NEVER alias
        // or fill mid/long/mid/retrigger or mid/sustained/mid/retrigger even with optimistic matrices.
        Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
        using var sf2 = TestSf2Fixture.ResolveOrCreate([0]);

        foreach (var (caseName, badTier) in new (string, SidFontTier)[]
        {
            ("gateoff_40_80", gateOffWtTier),
            ("setwave_f7_40", setWaveGateOffTier),
            ("setsr_f6_03", lowSustainF6ZeroTier),
            ("pt_loop_2", loopingPtTier),
        })
        {
            var matrix = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/long/mid/retrigger"] = 0.01f,
                ["mid/sustained/mid/retrigger"] = 0.01f,
            };
            var entry = new SidFontEntry
            {
                Id = $"gm:000_{caseName}",
                Name = $"LeakTest-{caseName}",
                GmProgram = 0,
                Cells =
                [
                    new SidFontCell
                    {
                        Register = "mid",
                        Duration = "short",
                        VelocityBand = "mid",
                        Articulation = "retrigger",
                        Tiers = [badTier with { CrossEvalMatrix = matrix }],
                    },
                    new SidFontCell
                    {
                        Register = "mid",
                        Duration = "sustained",
                        VelocityBand = "mid",
                        Articulation = "retrigger",
                        Tiers = [cleanShortTier with { Loss = 2.50f }],
                    },
                ],
            };

            var updated = SidFontBuilderService.FinalizeEntryAliasesCore(
                entry,
                sf2Path: sf2.Path,
                sampleRate: 22050u,
                is6581: false,
                multispeed: 4,
                ensureCompanionLegato: false,
                forceReevalAliases: false,
                useExtendedEval: true);

            if (updated?.Aliases is { } al)
            {
                if (al.TryGetValue("mid/long/mid/retrigger", out var longAl))
                {
                    Assert.False(
                        string.Equals(longAl.Target, "mid/short/mid/retrigger", StringComparison.OrdinalIgnoreCase),
                        $"{caseName} leaked short -> long alias ({longAl.Target}, {longAl.Reason})");
                }
                if (al.TryGetValue("mid/sustained/mid/retrigger", out var sustAl))
                {
                    Assert.False(
                        string.Equals(sustAl.Target, "mid/short/mid/retrigger", StringComparison.OrdinalIgnoreCase),
                        $"{caseName} leaked short -> sustained alias ({sustAl.Target}, {sustAl.Reason})");
                }
            }

            if (updated is not null)
            {
                var sustCell = updated.Cells.FirstOrDefault(c =>
                    string.Equals(c.Duration, "sustained", StringComparison.OrdinalIgnoreCase));
                Assert.NotNull(sustCell);
                Assert.DoesNotContain(sustCell!.Tiers, t => t.HasShortToSustainedLeakHazard());
            }
        }

        // Control: clean short tier with a better matrix estimate still participates normally in cross_eval_fill.
        var cleanMatrix = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            ["mid/long/mid/retrigger"] = 0.01f,
        };
        var cleanEntry = new SidFontEntry
        {
            Id = "gm:000_clean",
            Name = "CleanShortControl",
            GmProgram = 0,
            Cells =
            [
                new SidFontCell
                {
                    Register = "mid",
                    Duration = "short",
                    VelocityBand = "mid",
                    Articulation = "retrigger",
                    Tiers = [cleanShortTier with { Loss = 0.50f, CrossEvalMatrix = cleanMatrix }],
                },
            ],
        };
        var cleanUpdated = SidFontBuilderService.FinalizeEntryAliasesCore(
            cleanEntry,
            sf2Path: sf2.Path,
            sampleRate: 22050u,
            is6581: false,
            multispeed: 4,
            ensureCompanionLegato: false,
            forceReevalAliases: false,
            useExtendedEval: true);
        Assert.NotNull(cleanUpdated?.Aliases);
        Assert.True(cleanUpdated!.Aliases!.TryGetValue("mid/long/mid/retrigger", out var filledAlias));
        Assert.Equal("mid/short/mid/retrigger", filledAlias!.Target);
        Assert.Equal("cross_eval_fill", filledAlias.Reason);
    }

    [Fact]
    public void Issue97_HasVibratoDefect_CatchesGhostVibratoAndSlowUnipolarPitchRamp()
    {
        // Issue #97 report: HasVib=0, VibDelay=4, VibCmp=40, VibShift=5 (activates in GenomeTables.cs:831 & live_synth.rs).
        var ghostGm001 = MakeTier(
            SidFontTierKinds.Dry1v, 1.97f,
            layer: MakeLayer(hasVib: 0, vibDelay: 4, vibCmp: 40, vibShift: 5));
        Assert.True(SidFontQualityGate.HasVibratoDefect(ghostGm001));

        // Actual Default_GM_8580.sidfont gm_001/low/sustained/soft/retrigger dry_1v: HasVib=0, vd=20, vc=16, vs=5.
        var ghostLowSust = MakeTier(
            SidFontTierKinds.Dry1v, 3.16f,
            layer: MakeLayer(hasVib: 0, vibDelay: 20, vibCmp: 16, vibShift: 5));
        Assert.True(SidFontQualityGate.HasVibratoDefect(ghostLowSust));

        // Actual Default_GM_8580.sidfont gm_001/mid/sustained/hard/retrigger dry_1v: HasVib=1, vd=4, vc=40, vs=5
        // (21 steps, 65.625 ct, 2.38 Hz @ 4x -> monotonic +65..+74 ct pitch ramp across 120 ms notes).
        var slowRampGm001 = MakeTier(
            SidFontTierKinds.Dry1v, 2.43f,
            layer: MakeLayer(hasVib: 1, vibDelay: 4, vibCmp: 40, vibShift: 5),
            sourceMultispeed: 4);
        Assert.True(SidFontQualityGate.HasVibratoDefect(slowRampGm001));

        // Inert leftover VibDelay with VibCmp=0 & VibShift=0 does NOT activate in GT2/live_synth -> NOT defective.
        var inertLeftover = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(hasVib: 0, vibDelay: 4, vibCmp: 0, vibShift: 0));
        Assert.False(SidFontQualityGate.HasVibratoDefect(inertLeftover));

        // Clean 5.0 Hz / 62.5 ct @ 4x vibrato stays clean.
        var cleanVib = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(hasVib: 1, vibDelay: 2, vibCmp: 18, vibShift: 4),
            sourceMultispeed: 4);
        Assert.False(SidFontQualityGate.HasVibratoDefect(cleanVib));

        // Shift=0 clamps to GT2 shift=2 (37.5 ct fast @ 4x) -> NOT falsely flagged.
        var clampedShift = MakeTier(
            SidFontTierKinds.Dry1v, 0.40f,
            layer: MakeLayer(hasVib: 1, vibDelay: 2, vibCmp: 4, vibShift: 0),
            sourceMultispeed: 4);
        Assert.False(SidFontQualityGate.HasVibratoDefect(clampedShift));

        // ParetoPruneTiers drops the ghost/slow-ramp Dry1v tier when a clean same-class Dry1v tier exists,
        // while keeping it as an unfiltered fallback against a higher-budget Filtered1v tier (#136).
        var prunedSameClass = SidFontArchive.ParetoPruneTiers([ghostGm001, cleanVib with { Kind = SidFontTierKinds.Dry1v, NeedsFilter = false, Loss = 2.05f }]);
        var survivor = Assert.Single(prunedSameClass);
        Assert.False(SidFontQualityGate.HasVibratoDefect(survivor));

        var prunedAcrossFilter = SidFontArchive.ParetoPruneTiers([ghostGm001, cleanVib with { Kind = SidFontTierKinds.Filtered1v, NeedsFilter = true, Loss = 2.05f }]);
        Assert.Contains(prunedAcrossFilter, t => t.Kind == SidFontTierKinds.Dry1v && !t.NeedsFilter);
        Assert.Contains(prunedAcrossFilter, t => t.Kind == SidFontTierKinds.Filtered1v && t.NeedsFilter);
    }
}
