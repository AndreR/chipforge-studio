using ChipForge.Core;
using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class SidFontQualityGateTests
{
    private static SidFontTier MakeTier(
        string kind,
        float loss,
        bool needsFilter = false,
        int voices = 1,
        byte filtRes = 0,
        SidFontQualityProfile? profile = null,
        Dictionary<string, float>? crossEval = null)
    {
        var g = new NativeSidGenome
        {
            Ad = 0x09,
            Sr = 0xA6,
            FirstWave = 0x41,
            WtLen = 1,
        };
        var f = needsFilter
            ? new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 0x50, FiltRes = filtRes, FiltVoiceMask = 1 }
            : default;
        var layer = new SidFontLayer
        {
            Chip = "8580",
            Genome = new SidFontGenomeData
            {
                Ad = g.Ad,
                Sr = g.Sr,
                FirstWave = g.FirstWave,
                WtRows = [new SidFontWtRow(0x41, 0x00)],
            },
            Filter = needsFilter ? SidFontFilterData.FromNative(in f) : null,
        };
        return new SidFontTier
        {
            Kind = kind,
            Voices = voices,
            Chips = ["8580"],
            NeedsFilter = needsFilter,
            Loss = loss,
            Layers = [layer],
            QualityProfile = profile,
            CrossEvalMatrix = crossEval,
        };
    }

    [Fact]
    public void ShouldReplaceTier_RejectsLowerScalarLoss_WhenAttackOrDropoutOrCrossEvalRegresses()
    {
        var cleanExisting = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.80f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.08f,
                SustainDropoutFrac = 0.02f,
                RoughnessExcess = 0.05f,
                DcDriftExcess = 0.02f,
                FilterResonance = 4f,
                CrossEvalMedian = 2.0f,
                CrossEvalP90 = 2.4f,
            });

        var fastAttackOverfit = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.50f,
            needsFilter: true,
            filtRes: 0x0D,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.72f,
                SustainDropoutFrac = 0.02f,
                RoughnessExcess = 0.05f,
                DcDriftExcess = 0.02f,
                FilterResonance = 13f,
                CrossEvalMedian = 2.1f,
                CrossEvalP90 = 19.5f,
            });

        var earlyDropout = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 0.35f,
            needsFilter: true,
            filtRes: 0x03,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.08f,
                SustainDropoutFrac = 0.45f,
                RoughnessExcess = 0.04f,
                DcDriftExcess = 0.01f,
                FilterResonance = 3f,
            });

        Assert.False(SidFontQualityGate.ShouldReplaceTier(cleanExisting, fastAttackOverfit));
        Assert.False(SidFontQualityGate.ShouldReplaceTier(cleanExisting, earlyDropout));
    }

    [Fact]
    public void ParetoPruneTiers_Stage1AndStage2_KeepCleanerHigherCostTier()
    {
        var badDry = MakeTier(
            SidFontTierKinds.Dry1v,
            loss: 1.20f,
            needsFilter: false,
            voices: 1,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.65f,
                SustainDropoutFrac = 0.40f,
                RoughnessExcess = 0.10f,
                DcDriftExcess = 0.05f,
            });

        var goodDry = MakeTier(
            SidFontTierKinds.Dry1v,
            loss: 1.40f,
            needsFilter: false,
            voices: 1,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.05f,
                SustainDropoutFrac = 0.01f,
                RoughnessExcess = 0.04f,
                DcDriftExcess = 0.02f,
            });

        // Stage 1: goodDry beats badDry despite higher scalar loss (1.40 vs 1.20).
        var stage1 = SidFontArchive.ParetoPruneTiers([badDry, goodDry]);
        Assert.Single(stage1);
        Assert.Equal(1.40f, stage1[0].Loss);

        // Stage 2: clean filtered_1v (slightly higher scalar loss) survives against defective dry_1v!
        var cleanFilt = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.25f,
            needsFilter: true,
            voices: 1,
            filtRes: 0x45,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.05f,
                SustainDropoutFrac = 0.01f,
                RoughnessExcess = 0.04f,
                DcDriftExcess = 0.02f,
                FilterResonance = 5f,
            });
        var stage2 = SidFontArchive.ParetoPruneTiers([badDry, cleanFilt]);
        Assert.Contains(stage2, t => t.Kind == SidFontTierKinds.Filtered1v);
    }

    [Fact]
    public void ExtractMaxFilterResonance_MasksOutUpperKeytrackingNibble()
    {
        var tier = MakeTier(SidFontTierKinds.Filtered1v, loss: 1.0f, needsFilter: true, filtRes: 0x45);
        Assert.Equal(5f, SidFontQualityGate.ExtractMaxFilterResonance(tier));
    }

    [Fact]
    public void ComputeCompatibleCrossEvalStats_IgnoresIncompatibleRegistersDurationsAndArticulations()
    {
        var srcCell = new SidFontCell
        {
            Register = "low",
            Duration = "short",
            VelocityBand = "soft",
            Articulation = "retrigger",
        };
        var tier = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.5f,
            needsFilter: true,
            crossEval: new Dictionary<string, float>
            {
                ["low/short/soft/retrigger"] = 1.5f,
                ["low/short/mid/retrigger"] = 2.0f,
                ["low/short/hard/retrigger"] = 2.5f,
                // Incompatible registers, durations, and articulations MUST be excluded!
                ["mid/short/hard/retrigger"] = 14.0f,
                ["high/short/mid/retrigger"] = 16.0f,
                ["low/long/soft/legato"] = 18.0f,
                ["high/long/hard/retrigger"] = 22.0f,
            });

        var (med, p90) = SidFontQualityGate.ComputeCompatibleCrossEvalStats(tier, srcCell);
        Assert.NotNull(med);
        Assert.NotNull(p90);
        Assert.Equal(2.0f, med!.Value);
        Assert.Equal(2.5f, p90!.Value);

        // Drum / unspecified register ("any") matches across all registers for the same duration/articulation.
        var anyRegCell = srcCell with { Register = "any" };
        var (anyMed, anyP90) = SidFontQualityGate.ComputeCompatibleCrossEvalStats(tier, anyRegCell);
        Assert.NotNull(anyMed);
        Assert.NotNull(anyP90);
        Assert.Equal(2.5f, anyMed!.Value);
        Assert.Equal(16.0f, anyP90!.Value);

        // Register mismatch alone (same duration/articulation) returns (null, null).
        var missRegCell = srcCell with { Register = "extra" };
        var (missMed, missP90) = SidFontQualityGate.ComputeCompatibleCrossEvalStats(tier, missRegCell);
        Assert.Null(missMed);
        Assert.Null(missP90);

        // Case-insensitive & whitespace-trimmed matching + malformed key skip + AttachCompatibleCrossEvalStats.
        var wsCell = srcCell with { Register = " LOW ", Duration = "SHORT", Articulation = "Retrigger" };
        var malformedTier = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.5f,
            needsFilter: true,
            crossEval: new Dictionary<string, float>
            {
                ["low/short/soft/retrigger"] = 1.5f,
                ["bad/key"] = 99.0f,
            },
            profile: new SidFontQualityProfile());
        var attached = SidFontQualityGate.AttachCompatibleCrossEvalStats(malformedTier, wsCell);
        Assert.Equal(1.5f, attached.QualityProfile!.CrossEvalMedian);
        Assert.Equal(1.5f, attached.QualityProfile!.CrossEvalP90);
    }

    [Fact]
    public void SelectBestTier_UsesUnifiedCompositeScore()
    {
        var badLowScalar = MakeTier(
            SidFontTierKinds.Dry1v,
            loss: 0.90f,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.70f,
                SustainDropoutFrac = 0.45f,
                RoughnessExcess = 0.30f,
                DcDriftExcess = 0.10f,
            });
        var cleanHigherScalar = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.10f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.04f,
                SustainDropoutFrac = 0.01f,
                RoughnessExcess = 0.02f,
                DcDriftExcess = 0.01f,
                FilterResonance = 4f,
            });
        var cell = new SidFontCell
        {
            Register = "mid",
            Duration = "long",
            VelocityBand = "hard",
            Articulation = "retrigger",
            Tiers = [badLowScalar, cleanHigherScalar],
        };

        var sel = SidFontStack.SelectBestTier(cell, availableVoices: 3, availableChips: ["8580"], filterAllowed: true, maxWtRows: 255);
        Assert.NotNull(sel);
        Assert.Equal(SidFontTierKinds.Filtered1v, sel!.Tier.Kind);
    }

    [Fact]
    public void EvaluateProfile_NativeRoundTrip_FlagsSlowAttackDropoutAndIgnoresNarrowPulse()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping native profile round-trip.");

        const uint sr = 24_000;
        const int len = 24_000;
        float[] refSlow = new float[len];
        float[] candFast = new float[len];
        float[] refSus = new float[len];
        float[] candDrop = new float[len];
        float[] pulse125 = new float[len];
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            float s = MathF.Sin(2f * MathF.PI * 220f * t);
            refSlow[i] = 0.5f * (t < 0.5f ? t / 0.5f : 1f) * s;
            candFast[i] = 0.5f * (t < 0.05f ? t / 0.05f : 1f) * s;
            float s2 = MathF.Sin(2f * MathF.PI * 440f * t);
            refSus[i] = 0.5f * s2;
            candDrop[i] = 0.5f * MathF.Exp(-t / 0.06f) * s2;
            float phase = (t * 110f) % 1f;
            pulse125[i] = phase < 0.125f ? 0.875f : -0.125f;
        }

        var dummy = MakeTier(SidFontTierKinds.Filtered1v, 1.0f, needsFilter: true, filtRes: 0x45);
        var pAtt = SidFontQualityGate.EvaluateProfile(candFast, refSlow, sr, 0.85f, dummy);
        Assert.NotNull(pAtt);
        Assert.True(pAtt.AttackSlopeErr > 0.45f, $"Expected AttackSlopeErr > 0.45, got {pAtt.AttackSlopeErr}");
        Assert.Equal(5f, pAtt.FilterResonance);

        var pDrop = SidFontQualityGate.EvaluateProfile(candDrop, refSus, sr, 0.85f, dummy);
        Assert.NotNull(pDrop);
        Assert.True(pDrop.SustainDropoutFrac > 0.35f, $"Expected SustainDropoutFrac > 0.35, got {pDrop.SustainDropoutFrac}");

        var pPulse = SidFontQualityGate.EvaluateProfile(pulse125, refSus, sr, 0.85f, dummy);
        Assert.NotNull(pPulse);
        Assert.True(pPulse.DcDriftExcess < 0.05f, $"12.5% pulse must not trigger DcDriftExcess, got {pPulse.DcDriftExcess}");

        // Steep audible decay staying above the old 0.02 RMS cliff (-24 dB relative sag) must still register.
        float[] candSag = new float[len];
        for (int i = 0; i < len; i++)
        {
            float t = i / (float)sr;
            candSag[i] = 0.5f * MathF.Exp(-t / 0.22f) * MathF.Sin(2f * MathF.PI * 440f * t);
        }
        var pSag = SidFontQualityGate.EvaluateProfile(candSag, refSus, sr, 0.85f, dummy);
        Assert.NotNull(pSag);
        Assert.True(pSag.SustainDropoutFrac > 0.15f, $"Expected mid-level sag SustainDropoutFrac > 0.15, got {pSag.SustainDropoutFrac}");
    }

    [Fact]
    public void ErbWindows_AffectCompositeScoreAndRejectLocalizedPhaseRegression()
    {
        var balanced = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.00f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile
            {
                ErbAttack = 0.20f,
                ErbEarlySustain = 0.20f,
                ErbLateSustain = 0.20f,
                ErbRelease = 0.20f,
                FilterResonance = 4f,
            });

        var brokenLateSustain = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 0.96f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile
            {
                ErbAttack = 0.20f,
                ErbEarlySustain = 0.20f,
                ErbLateSustain = 0.85f, // +0.65 (> ErbWindowRegressTol = 0.25)
                ErbRelease = 0.20f,
                FilterResonance = 4f,
            });

        Assert.True(
            SidFontQualityGate.ComputeCompositeScore(brokenLateSustain) > SidFontQualityGate.ComputeCompositeScore(balanced),
            "Localized late-sustain ERB mismatch must raise composite score above lower scalar loss.");
        Assert.False(SidFontQualityGate.ShouldReplaceTier(balanced, brokenLateSustain));
    }

    [Fact]
    public void ShouldReplaceTier_RejectsNonFiniteProfileAxes_AndEvaluateProfileReturnsNullOnShortInput()
    {
        var validExisting = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.00f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.10f,
                SustainDropoutFrac = 0.02f,
                ErbAttack = 0.20f,
                ErbEarlySustain = 0.20f,
                ErbLateSustain = 0.20f,
                ErbRelease = 0.20f,
                RoughnessExcess = 0.05f,
                DcDriftExcess = 0.02f,
                FilterResonance = 4f,
            });

        var nanErbCandidate = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 0.50f,
            needsFilter: true,
            filtRes: 0x04,
            profile: validExisting.QualityProfile! with { ErbLateSustain = float.NaN });

        var infRiskCandidate = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 0.50f,
            needsFilter: true,
            filtRes: 0x04,
            profile: validExisting.QualityProfile! with { AttackSlopeErr = float.PositiveInfinity });

        var nanP90Candidate = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 0.50f,
            needsFilter: true,
            filtRes: 0x04,
            profile: validExisting.QualityProfile! with { CrossEvalP90 = float.NaN });

        Assert.False(SidFontQualityGate.ShouldReplaceTier(validExisting, nanErbCandidate));
        Assert.False(SidFontQualityGate.ShouldReplaceTier(validExisting, infRiskCandidate));
        Assert.False(SidFontQualityGate.ShouldReplaceTier(validExisting, nanP90Candidate));
        Assert.True(SidFontQualityGate.ShouldReplaceTier(nanErbCandidate, validExisting));

        float[] tooShort = new float[32];
        Assert.Null(SidFontQualityGate.EvaluateProfile(tooShort, tooShort, 24_000, 0.10f, validExisting));
        Assert.Null(SidFontQualityGate.EvaluateProfileForAnchors([tooShort], [tooShort], 24_000, 0.10f, validExisting));
    }

    [Fact]
    public void ShouldReplaceTier_And_DoesCheaperTierDominate_GuardMixedNullProfilesAndNonPositiveLoss()
    {
        var cleanProfile = new SidFontQualityProfile
        {
            AttackSlopeErr = 0.08f,
            SustainDropoutFrac = 0.01f,
            ErbAttack = 0.15f,
            ErbEarlySustain = 0.15f,
            ErbLateSustain = 0.15f,
            ErbRelease = 0.15f,
            RoughnessExcess = 0.03f,
            DcDriftExcess = 0.01f,
            FilterResonance = 4f,
        };
        var defectiveProfile = cleanProfile with { AttackSlopeErr = 0.70f };

        var profiledClean = MakeTier(SidFontTierKinds.Filtered1v, 1.20f, needsFilter: true, filtRes: 0x04, profile: cleanProfile);
        var unprofiledLower = MakeTier(SidFontTierKinds.Dry1v, 0.90f, needsFilter: false, filtRes: 0x00, profile: null);
        var defectiveLower = MakeTier(SidFontTierKinds.Dry1v, 0.80f, needsFilter: false, filtRes: 0x00, profile: defectiveProfile);
        var zeroLoss = MakeTier(SidFontTierKinds.Dry1v, 0.0f, needsFilter: false, filtRes: 0x00, profile: null);
        var negLoss = MakeTier(SidFontTierKinds.Dry1v, -1.0f, needsFilter: false, filtRes: 0x00, profile: null);

        Assert.False(SidFontQualityGate.ShouldReplaceTier(profiledClean, unprofiledLower));
        Assert.False(SidFontQualityGate.ShouldReplaceTier(profiledClean, zeroLoss));
        Assert.False(SidFontQualityGate.ShouldReplaceTier(profiledClean, negLoss));
        var nanP90New = MakeTier(SidFontTierKinds.Dry1v, 0.80f, needsFilter: false, profile: cleanProfile with { CrossEvalP90 = float.NaN });
        Assert.False(SidFontQualityGate.ShouldReplaceTier(unprofiledLower, nanP90New));
        Assert.True(SidFontQualityGate.ShouldReplaceTier(unprofiledLower, MakeTier(SidFontTierKinds.Dry1v, 0.80f, needsFilter: false, profile: cleanProfile)));
        Assert.False(SidFontQualityGate.ShouldReplaceTier(unprofiledLower, defectiveLower));

        var nanAxesLower = MakeTier(SidFontTierKinds.Dry1v, 0.80f, needsFilter: false, profile: cleanProfile with { AttackSlopeErr = float.NaN });
        Assert.False(SidFontQualityGate.DoesCheaperTierDominate(unprofiledLower, profiledClean, minGain: 0.01f));
        Assert.False(SidFontQualityGate.DoesCheaperTierDominate(defectiveLower, unprofiledLower, minGain: 0.01f));
        Assert.False(SidFontQualityGate.DoesCheaperTierDominate(nanAxesLower, profiledClean, minGain: 0.01f));
    }

    [Fact]
    public void ParetoPruneTiers_DropsNonPositiveLoss_And_PreservesDistinctPulseTableSignatures()
    {
        var baseLayer = MakeTier(SidFontTierKinds.Dry1v, 1.0f, needsFilter: false, filtRes: 0x00).Layers[0];
        var lPt1 = baseLayer with { Genome = baseLayer.Genome! with { PtLoop = 1, PtRows = [new SidFontWtRow(0x88, 0x00), new SidFontWtRow(0x10, 0x20)] } };
        var lPt2 = baseLayer with { Genome = baseLayer.Genome! with { PtLoop = 1, PtRows = [new SidFontWtRow(0x88, 0x00), new SidFontWtRow(0x20, 0x40)] } };

        var zeroTier = new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0f, Layers = [lPt1] };
        var negTier = new SidFontTier { Kind = SidFontTierKinds.Compact, Voices = 1, Chips = ["8580"], Loss = -1f, Layers = [lPt1] };
        Assert.Empty(SidFontArchive.ParetoPruneTiers([zeroTier, negTier]));

        var t1 = new SidFontTier { Kind = SidFontTierKinds.Minimal, Voices = 1, Chips = ["8580"], NeedsFilter = false, Loss = 1.10f, TableCost = new SidFontTableCost { WtRows = 2, PtRows = 2 }, Layers = [lPt1] };
        var t2 = new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], NeedsFilter = false, Loss = 0.90f, TableCost = new SidFontTableCost { WtRows = 2, PtRows = 2 }, Layers = [lPt2] };
        var kept = SidFontArchive.ParetoPruneTiers([t1, t2]);
        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void SidFontStack_SilentProbeChain_ReturnsNullAndMatchesHelper_And_SelectBestTierRejectsInvalidLoss()
    {
        var validTier = MakeTier(SidFontTierKinds.Dry1v, 1.2f, needsFilter: false, filtRes: 0x00);
        var noWfLayer = validTier.Layers[0] with { Genome = validTier.Layers[0].Genome! with { FirstWave = 0, WtRows = [new SidFontWtRow(0x00, 0x00)] } };
        var badNoWf = validTier with { Kind = SidFontTierKinds.Minimal, Loss = 0.1f, Layers = [noWfLayer] };
        var badNeg = validTier with { Kind = SidFontTierKinds.Compact, Loss = -1.0f };
        var badZero = validTier with { Kind = SidFontTierKinds.Filtered1v, Loss = 0.0f };

        var cell = new SidFontCell
        {
            Register = "mid",
            Duration = "short",
            VelocityBand = "mid",
            Articulation = "retrigger",
            Tiers = [badNoWf, badNeg, badZero, validTier],
        };
        var sel = SidFontStack.SelectBestTier(cell, availableVoices: 1, availableChips: ["8580"], filterAllowed: true, maxWtRows: 255);
        Assert.NotNull(sel);
        Assert.Equal(SidFontTierKinds.Dry1v, sel!.Tier.Kind);

        var entry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Test",
            Cells = [cell],
            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
            {
                [SidFontCellKey.Format("high", "short", "mid", "retrigger")] = new() { Target = SidFontCellKey.Format("high", "long", "mid", "retrigger") },
                [SidFontCellKey.Format("high", "long", "mid", "retrigger")] = new() { Target = "", Reason = "silent_probe" },
            },
        };
        Assert.Null(SidFontStack.ResolveCell(entry, "high", "short", "mid", "retrigger"));
        Assert.True(SidFontStack.LookupCellStatic(entry, "high", "short", "mid", "retrigger").IsSilentProbe);
        Assert.True(SidFontStack.IsSilentProbeAlias(entry, "high", "short", "mid", "retrigger"));
        Assert.False(SidFontStack.IsSilentProbeAlias(entry, "mid", "short", "mid", "retrigger"));

        // All invalid/empty tiers -> SelectBestTier must return null.
        var emptyLayerTier = validTier with { Layers = [] };
        var onlyInvalidCell = cell with { Tiers = [badNoWf, badNeg, badZero, emptyLayerTier] };
        Assert.Null(SidFontStack.SelectBestTier(onlyInvalidCell, availableVoices: 3, availableChips: ["8580"], filterAllowed: true, maxWtRows: 255));

        // Stack-level LookupGmProgram discriminates silent_probe in a single lookup without falling back.
        var pack = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "sp_test", Name = "SilentProbe", Multispeed = 1, PrimaryChip = "8580" },
            Bank = new SidFontBank { Entries = [entry with { GmProgram = 0 }] },
        };
        var stack = new SidFontStack([pack]);
        var spHit = stack.LookupGmProgram(0, "high", "short", "mid", "retrigger");
        Assert.Null(spHit.Resolved);
        Assert.True(spHit.IsSilentProbe);
        var missHit = stack.LookupGmProgram(99, "high", "short", "mid", "retrigger");
        Assert.Null(missHit.Resolved);
        Assert.False(missHit.IsSilentProbe);
    }

    [Fact]
    public void CascadeSync_EnforcesQualityProfile_RejectsDefectiveLowerLoss_And_AcceptsCleanProfiledBetter()
    {
        var cleanProfile = new SidFontQualityProfile
        {
            AttackSlopeErr = 0.08f,
            SustainDropoutFrac = 0.01f,
            ErbAttack = 0.15f,
            ErbEarlySustain = 0.15f,
            ErbLateSustain = 0.15f,
            ErbRelease = 0.15f,
            RoughnessExcess = 0.03f,
            DcDriftExcess = 0.01f,
            FilterResonance = 0f,
        };
        var defectiveProfile = cleanProfile with { AttackSlopeErr = 0.80f };
        var layer = MakeTier(SidFontTierKinds.Dry1v, 1.0f).Layers[0];

        var src1x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "src1x", Name = "Src1x", Multispeed = 1, PrimaryChip = "8580", UpdatedUtc = "2026-12-20T00:00:00Z" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Piano",
                        GmProgram = 0,
                        Cells =
                        [
                            new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.90f, Layers = [layer] }] },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:001",
                        Name = "Bright",
                        GmProgram = 1,
                        Cells =
                        [
                            new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.90f, Layers = [layer] }] },
                        ],
                    },
                ],
            },
        };
        var dst4x = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "dst4x", Name = "Dst4x", Multispeed = 4, PrimaryChip = "8580" },
            Bank = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Piano",
                        GmProgram = 0,
                        Cells =
                        [
                            new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 1.20f, Origin = SidFontTierOrigins.Native, SourceMultispeed = 4, Layers = [layer], QualityProfile = cleanProfile }] },
                        ],
                    },
                    new SidFontEntry
                    {
                        Id = "gm:001",
                        Name = "Bright",
                        GmProgram = 1,
                        Cells =
                        [
                            new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 1.20f, Origin = SidFontTierOrigins.Native, SourceMultispeed = 4, Layers = [layer], QualityProfile = cleanProfile }] },
                        ],
                    },
                ],
            },
        };

        var synced = SidFontCascadeSync.SyncFromLowerMultispeed(
            src1x,
            dst4x,
            (entry, _, _) => entry.Id == "gm:000"
                ? new SidFontCascadeEvalResult(0.70f, null, defectiveProfile)
                : new SidFontCascadeEvalResult(0.75f, null, cleanProfile));

        var e0 = synced.File.Bank.Entries.Single(e => e.Id == "gm:000").Cells[0].Tiers[0];
        Assert.Equal(1.20f, e0.Loss, 3);
        Assert.Equal(SidFontTierOrigins.Native, e0.Origin);

        var e1 = synced.File.Bank.Entries.Single(e => e.Id == "gm:001").Cells[0].Tiers[0];
        Assert.Equal(0.75f, e1.Loss, 3);
        Assert.Equal(SidFontTierOrigins.Inherited, e1.Origin);
        Assert.Equal(cleanProfile, e1.QualityProfile);
    }

    [Fact]
    public async Task Reevaluate_PreservesSiblingProfiles_WhenActiveProfileIsUpdated()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_reeval_mp_{Guid.NewGuid():N}.sidfont");
        try
        {
            var layer = MakeTier(SidFontTierKinds.Dry1v, 1.0f).Layers[0];
            var bank1x = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:000",
                        Name = "Piano 1x",
                        GmProgram = 0,
                        Cells = [new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 1.0f, Layers = [layer] }] }],
                    },
                ],
            };
            var bank2x = new SidFontBank
            {
                Entries =
                [
                    new SidFontEntry
                    {
                        Id = "gm:005",
                        Name = "EPiano 2x",
                        GmProgram = 5,
                        Cells = [new SidFontCell { Register = "mid", Duration = "short", VelocityBand = "mid", Articulation = "retrigger", Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 0.8f, Layers = [layer] }] }],
                    },
                ],
            };
            var file = new SidFontFile
            {
                Manifest = new SidFontManifest
                {
                    FormatVersion = 2,
                    Id = "mp_reeval",
                    Name = "MP Reeval",
                    PrimaryChip = "8580",
                    Multispeed = 1,
                    Profiles = ["8580_1x", "8580_2x"],
                    DefaultProfile = "8580_1x",
                },
                ActiveProfile = "8580_1x",
                Bank = bank1x,
                ProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase)
                {
                    ["8580_1x"] = bank1x,
                    ["8580_2x"] = bank2x,
                },
            };
            SidFontArchive.Save(tmp, file);

            Assert.SkipWhen(!NativeDsp.IsAvailable(), "NativeDsp unavailable.");
            using var sf2Fixture = TestSf2Fixture.ResolveOrCreate([0, 5]);
            string sf2 = sf2Fixture.Path;

            var svc = new SidFontBuilderService();
            await svc.RunAsync(
                new SidFontBuildOptions { OutputPath = tmp, Sf2Path = sf2, Reevaluate = true, Workers = 1, NoCrossEval = true },
                TestContext.Current.CancellationToken);

            var reloaded = SidFontArchive.Load(tmp, loadAllProfiles: true);
            Assert.NotNull(reloaded.ProfileBanks);
            Assert.True(reloaded.ProfileBanks!.ContainsKey("8580_1x"));
            Assert.True(reloaded.ProfileBanks.ContainsKey("8580_2x"));
            Assert.Equal("gm:005", Assert.Single(reloaded.ProfileBanks["8580_2x"].Entries).Id);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private sealed class RecordingAutotuneHook : IAutotuneHook
    {
        public int CallCount { get; private set; }
        public int LastMelodicCount { get; private set; }
        public int LastPercCount { get; private set; }
        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request)
        {
            CallCount++;
            LastMelodicCount = request.ActiveCleanEvents.Count;
            LastPercCount = request.PercEvents.Count;
            return new AutotuneResult();
        }
    }

    [Fact]
    public void SidFontAutotuneHook_SilentProbe_DoesNotInvokeFallbackHook()
    {
        var layer = MakeTier(SidFontTierKinds.Dry1v, 1.0f).Layers[0];
        var melCell = new SidFontCell
        {
            Register = "mid",
            Duration = "short",
            VelocityBand = "mid",
            Articulation = "retrigger",
            Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 1.0f, Layers = [layer] }],
        };
        var entry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Piano",
            GmProgram = 0,
            Cells = [melCell],
            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
            {
                [SidFontCellKey.Format("high", "short", "mid", "retrigger")] = new() { Target = "", Reason = "silent_probe" },
            },
        };
        var percEntry = new SidFontEntry
        {
            Id = "perc:036",
            Name = "Kick",
            GmPercNote = 36,
            Cells = [new SidFontCell { Register = "any", Duration = "short", VelocityBand = "hard", Articulation = "retrigger", Tiers = [new SidFontTier { Kind = SidFontTierKinds.Dry1v, Voices = 1, Chips = ["8580"], Loss = 1.0f, Layers = [layer] }] }],
            Aliases = new Dictionary<string, SidFontCellAlias>(StringComparer.OrdinalIgnoreCase)
            {
                [SidFontCellKey.Format("any", "short", "mid", "retrigger")] = new() { Target = "", Reason = "silent_probe" },
            },
        };
        var pack = new SidFontFile
        {
            Manifest = new SidFontManifest { Id = "sp_hook", Name = "SpHook", Multispeed = 1, PrimaryChip = "8580" },
            Bank = new SidFontBank { Entries = [entry, percEntry] },
        };
        var stack = new SidFontStack([pack]);
        var fallback = new RecordingAutotuneHook();
        var hook = new SidFontAutotuneHook(stack, fallbackHook: fallback);

        var req = new AutotuneRequest(
            ActiveCleanEvents: [new QuantizedEvent { Id = 1, R0 = 0, R1 = 4, Pitch = 88, Vel = 96, Dyn = 0.7, Prog = 0, Trk = 0 }],
            Instruments: [],
            Tables: new SongTables(),
            FxPtrs: new Dictionary<string, int>(),
            LoudnessProfileDict: new Dictionary<string, LoudnessProfileEntry>(),
            SecPerRow: 0.05,
            SidModel: "8580",
            BarRows: 16,
            Multispeed: 1,
            Brightness: 0.5,
            FilterRouting: "auto",
            ExtraRingmodProgs: new HashSet<int>(),
            PercEvents: [new QuantizedEvent { Id = 2, R0 = 0, R1 = 2, Pitch = 36, RawDrumNote = 36, Vel = 96, Dyn = 0.7, Prog = 0, Trk = 9 }],
            NumSids: 1,
            SidModels: ["8580"],
            StereoStage: "mono",
            Layering: false,
            MaxClustersOverride: null,
            CachedState: null,
            ReturnState: false);

        var res = hook.AutotuneSongInstruments(req);
        Assert.Equal(0, fallback.CallCount);
        Assert.Empty(res.InstMap);
        Assert.Empty(res.EventInstMap ?? new Dictionary<int, int>());
        Assert.Empty(res.PercInstMap ?? new Dictionary<int, int>());
    }

    [Fact]
    public void ParetoPruneTiers_DropsCriticalDefectTierWhenCleanExists_AndRetainsWhenAllDefective()
    {
        var defectiveCompact = MakeTier(
            SidFontTierKinds.Dry1v,
            loss: 160.0f,
            needsFilter: false,
            voices: 1,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.64f,
                SustainDropoutFrac = 0.0f,
                RoughnessExcess = 0.49f,
                DcDriftExcess = 0.02f,
            });
        var defectiveFiltered = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 12.0f,
            needsFilter: true,
            voices: 1,
            filtRes: 0x05,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.50f,
                SustainDropoutFrac = 0.0f,
                RoughnessExcess = 0.05f,
                DcDriftExcess = 0.02f,
            });
        var cleanFiltered = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 2.09f,
            needsFilter: true,
            voices: 1,
            filtRes: 0x05,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.08f,
                SustainDropoutFrac = 0.01f,
                RoughnessExcess = 0.03f,
                DcDriftExcess = 0.01f,
            });

        // Clean higher-cost tier must drop the cheaper critical-defect tier completely.
        var mixed = SidFontArchive.ParetoPruneTiers([defectiveCompact, cleanFiltered]);
        Assert.Single(mixed);
        Assert.Equal(SidFontTierKinds.Filtered1v, mixed[0].Kind);
        Assert.Equal(2.09f, mixed[0].Loss);

        // When every tier is defective, retain the best available fallback instead of returning empty.
        var allBad = SidFontArchive.ParetoPruneTiers([defectiveCompact, defectiveFiltered]);
        Assert.NotEmpty(allBad);
        Assert.Contains(allBad, t => t.Kind == SidFontTierKinds.Filtered1v);
    }

    [Fact]
    public void MarkMutatedInheritedTiersPolished_TagsOnlyMutatedInheritedTiersWithTargetMultispeed()
    {
        var g = new NativeSidGenome { Ad = 0x18, Sr = 0x88, FirstWave = 0x81 };
        var f = default(NativeFilterSpec);
        var layerA = SidFontLayer.FromNative(in g, in f, "8580");
        var layerB = layerA.WithSustain(1);

        var untouchedInherited = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Loss = 2.0f,
            Origin = SidFontTierOrigins.Inherited,
            SourceMultispeed = 4,
            Layers = [layerA],
        };
        var mutatedInherited = untouchedInherited with { Kind = SidFontTierKinds.Compact };
        var mutatedNative = untouchedInherited with
        {
            Kind = SidFontTierKinds.Filtered1v,
            Origin = SidFontTierOrigins.Native,
            SourceMultispeed = 1,
        };

        var candidates = new List<SidFontTier> { untouchedInherited, mutatedInherited, mutatedNative };
        var preLayers = candidates.Select(c => c.Layers).ToArray();

        candidates[1] = mutatedInherited with { Layers = [layerB] };
        candidates[2] = mutatedNative with { Layers = [layerB] };

        SidFontBuilderService.MarkMutatedInheritedTiersPolished(candidates, preLayers, targetMultispeed: 1);

        Assert.Equal(SidFontTierOrigins.Inherited, candidates[0].Origin);
        Assert.Equal(4, candidates[0].SourceMultispeed);
        Assert.Equal(SidFontTierOrigins.InheritedPolished, candidates[1].Origin);
        Assert.Equal(1, candidates[1].SourceMultispeed);
        Assert.Equal(SidFontTierOrigins.Native, candidates[2].Origin);
        Assert.Equal(1, candidates[2].SourceMultispeed);
    }

    [Fact]
    public void ApplyAliasAndPruneZombieCell_RemovesStaleCellOnlyWhenTargetExists()
    {
        var tier = MakeTier(SidFontTierKinds.Dry1v, loss: 66.0f, needsFilter: false);
        var staleSust = new SidFontCell
        {
            Register = "low",
            Duration = "sustained",
            VelocityBand = "hard",
            Articulation = "retrigger",
            Tiers = [tier],
        };
        var longCell = new SidFontCell
        {
            Register = "low",
            Duration = "long",
            VelocityBand = "hard",
            Articulation = "retrigger",
            Tiers = [tier with { Loss = 1.5f }],
        };
        var entry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Acoustic Grand Piano",
            GmProgram = 0,
            Cells = [staleSust, longCell],
        };
        string sustKey = SidFontCellKey.Format("low", "sustained", "hard", "retrigger");
        var alias = new SidFontCellAlias
        {
            Target = SidFontCellKey.Format("low", "long", "hard", "retrigger"),
            Reason = "percussive_decay",
            EvalLoss = 1.9f,
        };

        // Without pruning permission (e.g. target absent), stale real cell stays intact.
        var kept = SidFontBuilderService.ApplyAliasAndPruneZombieCell(
            entry, sustKey, alias,
            pruneExistingCell: false, null, null, "2026-12-24T00:00:00Z");
        Assert.Equal(2, kept.Cells.Count);
        Assert.True(kept.Aliases!.ContainsKey(sustKey));

        // With pruning enabled (target verified present), zombie cell is removed so alias takes effect in LookupCellStatic.
        var pruned = SidFontBuilderService.ApplyAliasAndPruneZombieCell(
            entry, sustKey, alias,
            pruneExistingCell: true, null, null, "2026-12-24T00:00:00Z");
        Assert.Single(pruned.Cells);
        Assert.Equal("long", pruned.Cells[0].Duration);
        var lookup = SidFontStack.LookupCellStatic(pruned, "low", "sustained", "hard", "retrigger");
        Assert.NotNull(lookup.Cell);
        Assert.Equal("long", lookup.Cell!.Duration);
        Assert.Equal("percussive_decay", lookup.ResolvedAlias?.Reason);
    }

    [Fact]
    public void ParetoPruneTiers_CatastrophicExistingTier_NeverLocksOutDramaticallyBetterCandidates()
    {
        // Case 1 (gm_044 Tremolo Strings): catastrophic 133.80 (+19st) tier with attack < 0.45
        // must never prune 0.312..0.585 candidates whose slow-bowed C64 ADSR attack >= 0.45.
        var brokenCross2v = MakeTier(
            SidFontTierKinds.CrossSid2v,
            loss: 133.80f,
            needsFilter: true,
            voices: 2,
            filtRes: 0x03,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.3887f,
                RoughnessExcess = 0.0469f,
            }) with { Chips = ["8580", "8580"], TableCost = new SidFontTableCost { WtRows = 4 } };

        var slowBowProfile = new SidFontQualityProfile
        {
            AttackSlopeErr = 0.50f,
            SustainDropoutFrac = 0.01f,
            RoughnessExcess = 0.04f,
            DcDriftExcess = 0.01f,
        };
        var goodFilter1v = MakeTier(SidFontTierKinds.Filtered1v, loss: 0.585f, needsFilter: true, voices: 1, filtRes: 0x03, profile: slowBowProfile)
            with { TableCost = new SidFontTableCost { WtRows = 4 } };
        var goodCross2v = MakeTier(SidFontTierKinds.CrossSid2v, loss: 0.453f, needsFilter: true, voices: 2, filtRes: 0x03, profile: slowBowProfile)
            with { Chips = ["8580", "8580"], TableCost = new SidFontTableCost { WtRows = 4 } };
        var goodCross3v = MakeTier(SidFontTierKinds.CrossSid3v, loss: 0.312f, needsFilter: true, voices: 3, filtRes: 0x03, profile: slowBowProfile)
            with { Chips = ["8580", "8580", "8580"], TableCost = new SidFontTableCost { WtRows = 4 } };

        var pruned044 = SidFontArchive.ParetoPruneTiers([brokenCross2v, goodFilter1v, goodCross2v, goodCross3v]);
        Assert.Contains(pruned044, t => t.Kind == SidFontTierKinds.Filtered1v && t.Loss < 1.0f);
        Assert.Contains(pruned044, t => t.Kind == SidFontTierKinds.CrossSid2v && t.Loss < 1.0f);
        Assert.Contains(pruned044, t => t.Kind == SidFontTierKinds.CrossSid3v && t.Loss < 1.0f);
        Assert.DoesNotContain(pruned044, t => t.Loss > 10.0f);

        // Even when CrossSid2v itself wasn't regenerated, cheaper Filtered1v (0.585) must dominate
        // and drop the catastrophic 133.80 CrossSid2v tier rather than leaving it protected.
        var prunedDom044 = SidFontArchive.ParetoPruneTiers([brokenCross2v, goodFilter1v, goodCross3v]);
        Assert.DoesNotContain(prunedDom044, t => t.Kind == SidFontTierKinds.CrossSid2v && t.Loss > 10.0f);
        Assert.Contains(prunedDom044, t => t.Kind == SidFontTierKinds.CrossSid3v && t.Loss < 1.0f);

        // Case 2 (gm_110 Fiddle): 98.77..98.90 tiers must not prune 1.104..1.261 replacements.
        var broken110_2v = brokenCross2v with
        {
            Loss = 98.90f,
            QualityProfile = new SidFontQualityProfile { AttackSlopeErr = 0.1836f },
        };
        var broken110_3v = goodCross3v with
        {
            Loss = 98.77f,
            QualityProfile = new SidFontQualityProfile { AttackSlopeErr = 0.2333f },
        };
        var good110_2v = goodCross2v with { Loss = 1.261f };
        var good110_3v = goodCross3v with { Loss = 1.104f };
        var pruned110 = SidFontArchive.ParetoPruneTiers([broken110_2v, broken110_3v, good110_2v, good110_3v]);
        Assert.Equal(2, pruned110.Count);
        Assert.All(pruned110, t => Assert.True(t.Loss < 2.0f));

        // Case 3 (gm_030 Distortion Guitar): minimal (10.33, att=0.4098) must not delete
        // filtered_1v (1.04) and dry_1v (1.69) during reevaluation.
        var baseLayer = MakeTier(SidFontTierKinds.Dry1v, loss: 1.0f).Layers[0];
        var dryAltLayer = baseLayer with
        {
            Genome = baseLayer.Genome! with
            {
                Ad = 0x1A,
                WtRows = [new SidFontWtRow(0x41, 0x00), new SidFontWtRow(0x21, 0x0C)],
            },
        };
        var minimal10 = MakeTier(
            SidFontTierKinds.Minimal,
            loss: 10.33f,
            needsFilter: false,
            voices: 1,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.4098f })
            with { TableCost = new SidFontTableCost { WtRows = 1 } };
        var dry1v = MakeTier(SidFontTierKinds.Dry1v, loss: 1.69f, needsFilter: false, voices: 1, profile: slowBowProfile)
            with { Layers = [dryAltLayer], TableCost = new SidFontTableCost { WtRows = 4 } };
        var filt1v = MakeTier(SidFontTierKinds.Filtered1v, loss: 1.04f, needsFilter: true, voices: 1, filtRes: 0x04, profile: slowBowProfile)
            with { TableCost = new SidFontTableCost { WtRows = 4 } };

        var pruned030 = SidFontArchive.ParetoPruneTiers([minimal10, dry1v, filt1v]);
        Assert.Contains(pruned030, t => t.Kind == SidFontTierKinds.Filtered1v && MathF.Abs(t.Loss - 1.04f) < 1e-3f);
        Assert.Contains(pruned030, t => t.Kind == SidFontTierKinds.Dry1v && MathF.Abs(t.Loss - 1.69f) < 1e-3f);
    }

    [Fact]
    public void ShouldReplaceTier_AllowsCatastrophicRecovery_WhilePreservingNonRegressionOnHealthyTiers()
    {
        // Case 4 (gm_089 Pad 2 warm): broken 64.24 patch with bogus 0.0 ERB window must not block 1.50 recovery.
        var broken089 = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 64.24f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.887f,
                ErbAttack = 0.50f,
                ErbEarlySustain = 0.0f,
                ErbLateSustain = 0.10f,
                ErbRelease = 0.10f,
            });
        var clean089 = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.50f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.15f,
                ErbAttack = 0.35f,
                ErbEarlySustain = 0.40f, // +0.40 over bogus 0.0 (> ErbWindowRegressTol = 0.25)
                ErbLateSustain = 0.25f,
                ErbRelease = 0.20f,
            });
        Assert.True(SidFontQualityGate.ShouldReplaceTier(broken089, clean089));

        // Case 1/5 (gm_044 / gm_047): catastrophic 133.80 with attack < 0.45 replaced by 0.453 with attack 0.55.
        var broken133 = MakeTier(
            SidFontTierKinds.CrossSid2v,
            loss: 133.80f,
            needsFilter: true,
            voices: 2,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.3887f, RoughnessExcess = 0.0469f });
        var clean0453 = MakeTier(
            SidFontTierKinds.CrossSid2v,
            loss: 0.453f,
            needsFilter: true,
            voices: 2,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.55f, RoughnessExcess = 0.04f });
        Assert.True(SidFontQualityGate.ShouldReplaceTier(broken133, clean0453));

        // Unprofiled catastrophic existing tier (64.24) can also be rescued by a dramatically better candidate.
        var unprofiledBroken = MakeTier(SidFontTierKinds.Filtered1v, loss: 64.24f, needsFilter: true, profile: null);
        Assert.True(SidFontQualityGate.ShouldReplaceTier(unprofiledBroken, clean0453));

        // Severe CrossEvalP90 generalization failure (exScore > 6) can be rescued even when anchor loss is 3.0 -> 1.5.
        var badGenExisting = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 3.0f,
            needsFilter: true,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.10f,
                ErbAttack = 0.20f,
                CrossEvalMedian = 8.0f,
                CrossEvalP90 = 50.0f,
            });
        var goodGenCandidate = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.50f,
            needsFilter: true,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.12f,
                ErbAttack = 0.50f, // +0.30 > 0.25, allowed due to dramatic composite recovery
                CrossEvalMedian = 1.6f,
                CrossEvalP90 = 2.0f,
            });
        Assert.True(SidFontQualityGate.ShouldReplaceTier(badGenExisting, goodGenCandidate));

        // Candidate with catastrophic CrossEvalP90 (150.0) must still be rejected even against loss=64.24.
        var brokenGenCandidate = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.50f,
            needsFilter: true,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.15f,
                ErbEarlySustain = 0.40f,
                CrossEvalP90 = 150.0f,
            });
        Assert.False(SidFontQualityGate.ShouldReplaceTier(broken089, brokenGenCandidate));
    }

    [Fact]
    public void EvaluateExistingCellSkip_UsesCompositeScoreForImproveAbove()
    {
        var cleanTier = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.50f,
            needsFilter: true,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.08f,
                SustainDropoutFrac = 0.01f,
                CrossEvalP90 = 1.80f,
            });
        var badGenTier = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.50f,
            needsFilter: true,
            profile: new SidFontQualityProfile
            {
                AttackSlopeErr = 0.08f,
                SustainDropoutFrac = 0.01f,
                CrossEvalP90 = 30.0f, // CompositeScore = 1.50 + 0.045 + 0.20 * 28.5 = 7.245 > 5.0
            });

        var cleanCell = new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Tiers = [cleanTier] };
        var badGenCell = new SidFontCell { Register = "mid", Duration = "long", VelocityBand = "mid", Tiers = [badGenTier] };

        var (_, skipClean) = SidFontBuilderService.EvaluateExistingCellSkip(
            cleanCell, autoTrainer: false, improveAbove: 5.0f,
            deviationFiltered: false, cellDeviation: 0f, deviationMin: 0f,
            improve: true, resume: false, bucketDrainOnly: false, maxRestarts: 24, targetMultispeed: 4);
        var (_, skipBadGen) = SidFontBuilderService.EvaluateExistingCellSkip(
            badGenCell, autoTrainer: false, improveAbove: 5.0f,
            deviationFiltered: false, cellDeviation: 0f, deviationMin: 0f,
            improve: true, resume: false, bucketDrainOnly: false, maxRestarts: 24, targetMultispeed: 4);

        Assert.True(skipClean);
        Assert.False(skipBadGen);
    }

    [Fact]
    public void MergeLegatoAndRetriggerTiers_RescuesCatastrophicLegatoCell_WhileProtectingCleanLegato()
    {
        // Case 5 (gm_047 Timpani, low/sustained/hard/legato): broken 51.03 (+7st held fifth) legato tier
        // with AttackSlopeErr < 0.45 must be rescued by healthy 1.3..3.8 retrigger tiers even when
        // C64 ADSR attack_slope_err >= 0.45.
        var brokenLegatoTier = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 51.03f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.35f, SustainDropoutFrac = 0.02f });
        var existingBrokenCell = new SidFontCell
        {
            Register = "low",
            Duration = "sustained",
            VelocityBand = "hard",
            Articulation = "legato",
            Tiers = [brokenLegatoTier],
        };

        var retrig1v = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 2.20f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.50f, SustainDropoutFrac = 0.02f });
        var retrig2v = MakeTier(
            SidFontTierKinds.CrossSid2v,
            loss: 1.30f,
            needsFilter: true,
            voices: 2,
            filtRes: 0x04,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.52f, SustainDropoutFrac = 0.02f })
            with { Chips = ["8580", "8580"] };

        var rescued = SidFontBuilderService.MergeLegatoAndRetriggerTiers(
            legatoTier: null,
            existingLegatoCell: existingBrokenCell,
            prunedRetriggerTiers: [retrig1v, retrig2v]);
        Assert.Contains(rescued, t => t.Kind == SidFontTierKinds.Filtered1v && t.Loss < 3.0f);
        Assert.Contains(rescued, t => t.Kind == SidFontTierKinds.CrossSid2v && t.Loss < 2.0f);
        Assert.DoesNotContain(rescued, t => t.Loss > 10.0f);

        // Clean existing legato tier (1.80) must still block defective retrigger tiers.
        var cleanLegatoTier = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 1.80f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.12f, SustainDropoutFrac = 0.01f });
        var existingCleanCell = existingBrokenCell with { Tiers = [cleanLegatoTier] };
        var protectedClean = SidFontBuilderService.MergeLegatoAndRetriggerTiers(
            legatoTier: cleanLegatoTier,
            existingLegatoCell: existingCleanCell,
            prunedRetriggerTiers: [retrig2v]);
        Assert.Single(protectedClean);
        Assert.Equal(1.80f, protectedClean[0].Loss);
    }

    [Fact]
    public void MergeLegatoAndRetriggerTiers_AcceptsExtraMultiVoiceLegatoTierWhenBetter()
    {
        var weakLeg1v = MakeTier(
            SidFontTierKinds.Filtered1v,
            loss: 2.20f,
            needsFilter: true,
            filtRes: 0x04,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.25f, SustainDropoutFrac = 0.02f });
        var retrig2v = MakeTier(
            SidFontTierKinds.CrossSid2v,
            loss: 1.50f,
            needsFilter: true,
            voices: 2,
            filtRes: 0x04,
            profile: new SidFontQualityProfile { AttackSlopeErr = 0.20f, SustainDropoutFrac = 0.01f })
            with { Chips = ["8580", "8580"] };
        var refinedLeg2v = retrig2v with
        {
            Loss = 1.10f,
            Origin = SidFontTierOrigins.Native,
            QualityProfile = new SidFontQualityProfile { AttackSlopeErr = 0.12f, SustainDropoutFrac = 0.01f },
        };

        var merged = SidFontBuilderService.MergeLegatoAndRetriggerTiers(
            legatoTier: weakLeg1v,
            existingLegatoCell: null,
            prunedRetriggerTiers: [retrig2v],
            extraLegatoTiers: [refinedLeg2v]);

        Assert.Contains(merged, t => t.Kind == SidFontTierKinds.CrossSid2v && Math.Abs(t.Loss - 1.10f) < 1e-4f && t.Origin == SidFontTierOrigins.Native);
        Assert.DoesNotContain(merged, t => t.Kind == SidFontTierKinds.CrossSid2v && Math.Abs(t.Loss - 1.50f) < 1e-4f);
    }
}
