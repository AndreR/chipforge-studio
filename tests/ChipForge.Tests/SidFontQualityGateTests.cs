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
            return;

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
        Assert.True(SidFontStack.IsSilentProbeAlias(entry, "high", "short", "mid", "retrigger"));
        Assert.False(SidFontStack.IsSilentProbeAlias(entry, "mid", "short", "mid", "retrigger"));
    }
}
