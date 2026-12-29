namespace ChipForge.Core.SidFont;

/// <summary>
/// Central, universal Two-Stage Quality Gate for ranking, Pareto-pruning, inheriting, replacing,
/// and routing <see cref="SidFontTier"/> patches across archival, autotuning, and song optimization.
/// Contains zero instrument-specific rules and never penalizes legitimate pulse duty cycles or GateOff loops.
/// </summary>
public static class SidFontQualityGate
{
    // Critical non-regression tolerances (continuous, physics-grounded).
    public const float AttackSlopeRegressTol = 0.12f;
    public const float SustainDropoutRegressTol = 0.08f;
    public const float RoughnessRegressTol = 0.15f;
    public const float DcDriftRegressTol = 0.10f;
    public const float ErbWindowRegressTol = 0.25f; // +3.0 dB mean ERB regression inside any single phase window
    public const float CrossEvalP90AbsTol = 0.25f;
    public const float CrossEvalP90RelTol = 0.15f;
    public const float CatastrophicLossFloor = 5.0f;
    public const float CatastrophicScoreFloor = 5.5f;
    public const float CatastrophicRatioThreshold = 2.5f;

    /// <summary>
    /// Evaluates a single mono candidate/reference WAV pair via native <c>chipforge_eval_quality_profile</c>.
    /// Returns <c>null</c> when native DSP is unavailable, input is shorter than 64 samples, or evaluation fails.
    /// </summary>
    public static unsafe SidFontQualityProfile? EvaluateProfile(
        ReadOnlySpan<float> candWav,
        ReadOnlySpan<float> refWav,
        uint sampleRate,
        float gateSec,
        SidFontTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        int len = Math.Min(candWav.Length, refWav.Length);
        float maxRes = ExtractMaxFilterResonance(tier);
        if (len < 64 || !NativeDsp.IsAvailable())
            return null;

        NativeQualityProfile np = default;
        fixed (float* pCand = candWav)
        fixed (float* pRef = refWav)
        {
            int rc = NativeDsp.chipforge_eval_quality_profile(
                pCand, pRef, (nuint)len, Math.Max(8_000u, sampleRate), gateSec, &np);
            if (rc != 0)
                return null;
        }

        return new SidFontQualityProfile
        {
            AttackSlopeErr = SanitizeNonNeg(np.AttackSlopeErr),
            SustainDropoutFrac = SanitizeNonNeg(np.SustainDropoutFrac),
            ErbAttack = SanitizeNonNeg(np.ErbAttack),
            ErbEarlySustain = SanitizeNonNeg(np.ErbEarlySustain),
            ErbLateSustain = SanitizeNonNeg(np.ErbLateSustain),
            ErbRelease = SanitizeNonNeg(np.ErbRelease),
            RoughnessExcess = SanitizeNonNeg(np.RoughnessExcess),
            DcDriftExcess = SanitizeNonNeg(np.DcDriftExcess),
            FilterResonance = maxRes,
        };
    }

    /// <summary>
    /// Evaluates a <see cref="SidFontQualityProfile"/> across all available anchor-pitch WAV pairs
    /// (worst-case max for temporal/perceptual risk axes; mean for ERB spectral windows).
    /// Returns <c>null</c> when no valid anchor pair could be evaluated natively.
    /// </summary>
    public static SidFontQualityProfile? EvaluateProfileForAnchors(
        IReadOnlyList<float[]> candWavs,
        IReadOnlyList<float[]> refWavs,
        uint sampleRate,
        float gateSec,
        SidFontTier tier)
    {
        ArgumentNullException.ThrowIfNull(candWavs);
        ArgumentNullException.ThrowIfNull(refWavs);
        ArgumentNullException.ThrowIfNull(tier);

        int count = Math.Min(candWavs.Count, refWavs.Count);
        float maxRes = ExtractMaxFilterResonance(tier);
        if (count == 0)
            return null;

        float maxAttack = 0f, maxDrop = 0f, maxRough = 0f, maxDc = 0f;
        double sumErbAtt = 0.0, sumErbEarly = 0.0, sumErbLate = 0.0, sumErbRel = 0.0;
        int valid = 0;

        for (int i = 0; i < count; i++)
        {
            var cw = candWavs[i];
            var rw = refWavs[i];
            if (cw.Length < 64 || rw.Length < 64)
                continue;
            var p = EvaluateProfile(cw, rw, sampleRate, gateSec, tier);
            if (p is null)
                continue;
            maxAttack = MathF.Max(maxAttack, p.AttackSlopeErr);
            maxDrop = MathF.Max(maxDrop, p.SustainDropoutFrac);
            maxRough = MathF.Max(maxRough, p.RoughnessExcess);
            maxDc = MathF.Max(maxDc, p.DcDriftExcess);
            sumErbAtt += p.ErbAttack;
            sumErbEarly += p.ErbEarlySustain;
            sumErbLate += p.ErbLateSustain;
            sumErbRel += p.ErbRelease;
            valid++;
        }

        if (valid == 0)
            return null;

        float inv = 1f / valid;
        return new SidFontQualityProfile
        {
            AttackSlopeErr = maxAttack,
            SustainDropoutFrac = maxDrop,
            ErbAttack = (float)sumErbAtt * inv,
            ErbEarlySustain = (float)sumErbEarly * inv,
            ErbLateSustain = (float)sumErbLate * inv,
            ErbRelease = (float)sumErbRel * inv,
            RoughnessExcess = maxRough,
            DcDriftExcess = maxDc,
            FilterResonance = maxRes,
        };
    }

    /// <summary>
    /// Computes the true hardware filter resonance nibble (<c>filt_res &amp; 0x0F</c>) across all filtered layers.
    /// Upper nibble (<c>0xF0</c>) carries keytracking and is explicitly excluded.
    /// </summary>
    public static float ExtractMaxFilterResonance(SidFontTier tier)
    {
        if (!tier.NeedsFilter || tier.Layers.Count == 0)
            return 0f;
        int maxR = 0;
        foreach (var layer in tier.Layers)
        {
            var f = layer.ResolveFilter();
            if (f.FiltEnabled != 0)
                maxR = Math.Max(maxR, f.FiltRes & 0x0F);
        }
        return maxR;
    }

    /// <summary>
    /// Computes <c>CrossEvalMedian</c> and <c>CrossEvalP90</c> strictly across duration- and
    /// articulation-compatible neighbor cells so legitimate specialization (e.g. short staccato vs. sustained)
    /// is never penalized.
    /// </summary>
    public static (float? Median, float? P90) ComputeCompatibleCrossEvalStats(
        SidFontTier tier,
        SidFontCell sourceCell)
    {
        ArgumentNullException.ThrowIfNull(tier);
        ArgumentNullException.ThrowIfNull(sourceCell);

        var matrix = tier.CrossEvalMatrix;
        if (matrix is null || matrix.Count == 0)
            return (null, null);

        string srcReg = (sourceCell.Register ?? string.Empty).Trim();
        string srcDur = (sourceCell.Duration ?? string.Empty).Trim();
        string srcArt = (sourceCell.Articulation ?? string.Empty).Trim();
        bool matchAnyReg = srcReg.Length == 0
            || string.Equals(srcReg, "any", StringComparison.OrdinalIgnoreCase);

        var vals = new List<float>(matrix.Count);
        foreach (var (key, loss) in matrix)
        {
            if (!float.IsFinite(loss) || loss < 0f)
                continue;
            var parts = key.Split('/');
            if (parts.Length < 4)
                continue;
            string tReg = parts[0].Trim();
            string tDur = parts[1].Trim();
            string tArt = parts[3].Trim();
            bool regMatch = matchAnyReg
                || string.Equals(tReg, "any", StringComparison.OrdinalIgnoreCase)
                || string.Equals(tReg, srcReg, StringComparison.OrdinalIgnoreCase);
            bool durMatch = srcDur.Length == 0 || string.Equals(tDur, srcDur, StringComparison.OrdinalIgnoreCase);
            bool artMatch = srcArt.Length == 0 || string.Equals(tArt, srcArt, StringComparison.OrdinalIgnoreCase);
            if (regMatch && durMatch && artMatch)
                vals.Add(loss);
        }

        if (vals.Count == 0)
            return (null, null);

        vals.Sort();
        float median = vals[vals.Count / 2];
        int p90Idx = Math.Clamp((int)MathF.Ceiling(vals.Count * 0.90f) - 1, 0, vals.Count - 1);
        float p90 = vals[p90Idx];
        return (median, p90);
    }

    /// <summary>
    /// Attaches compatible-neighbor cross-evaluation stats to <paramref name="tier"/>'s <see cref="SidFontQualityProfile"/>
    /// (preserving null if the tier has no profile yet).
    /// </summary>
    public static SidFontTier AttachCompatibleCrossEvalStats(SidFontTier tier, SidFontCell sourceCell)
    {
        if (tier.QualityProfile is null)
            return tier;
        var (med, p90) = ComputeCompatibleCrossEvalStats(tier, sourceCell);
        return tier with
        {
            QualityProfile = tier.QualityProfile with
            {
                CrossEvalMedian = med,
                CrossEvalP90 = p90,
            },
        };
    }

    /// <summary>
    /// Unified, fixed, signal-proportional composite score used consistently by <see cref="SidFontArchive"/>,
    /// <see cref="SidFontStack.SelectBestTier"/>, <see cref="SidFontAutotuneHook"/>, and
    /// <c>ArrangementTrellisOptimizer</c>. Falls back deterministically to <see cref="SidFontTier.Loss"/>
    /// when <see cref="SidFontTier.QualityProfile"/> is absent.
    /// </summary>
    public static float ComputeCompositeScore(SidFontTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        float specBase = float.IsFinite(tier.Loss) ? MathF.Max(0f, tier.Loss) : float.PositiveInfinity;
        if (!float.IsFinite(specBase))
            return specBase;
        if (tier.QualityProfile is not { } p)
            return specBase;

        float envRisk = SanitizeNonNeg(p.AttackSlopeErr) + 2.0f * SanitizeNonNeg(p.SustainDropoutFrac);
        float modRisk = SanitizeNonNeg(p.RoughnessExcess) + SanitizeNonNeg(p.DcDriftExcess);
        float erbAtt = SanitizeNonNeg(p.ErbAttack);
        float erbEarly = SanitizeNonNeg(p.ErbEarlySustain);
        float erbLate = SanitizeNonNeg(p.ErbLateSustain);
        float erbRel = SanitizeNonNeg(p.ErbRelease);
        float erbMean = 0.25f * (erbAtt + erbEarly + erbLate + erbRel);
        float erbWorst = MathF.Max(MathF.Max(erbAtt, erbEarly), MathF.Max(erbLate, erbRel));
        float erbSpread = MathF.Max(0f, erbWorst - erbMean);
        float genExcess = p.CrossEvalP90 is { } p90 && float.IsFinite(p90)
            ? MathF.Max(0f, p90 - specBase)
            : 0f;

        return specBase + 0.45f * envRisk + 0.50f * modRisk
            + 0.20f * erbMean + 0.15f * erbSpread + 0.20f * genExcess;
    }

    /// <summary>
    /// True if <paramref name="p"/> exhibits a severe temporal or perceptual artifact.
    /// </summary>
    public static bool HasCriticalDefect(SidFontQualityProfile p) =>
        p.AttackSlopeErr >= 0.45f
        || p.SustainDropoutFrac >= 0.25f
        || p.RoughnessExcess >= 0.35f
        || p.DcDriftExcess >= 0.25f;

    private const double PalFpsExact = 985248.0 / 19656.0;

    /// <summary>
    /// True if an active GT2 vibrato genome exhibits a defect (Issue #60, #97):
    /// <list type="bullet">
    /// <item>Desynced ghost vibrato (<c>HasVib == 0</c> while <c>VibDelay &gt; 0</c>, <c>(VibCmp &amp; 0x7F) &gt; 0</c>,
    /// and <c>VibShift &gt; 0</c>), which still activates in GT2 export (<c>GenomeTables.cs</c>) and <c>live_synth.rs</c>.</item>
    /// <item>Odd <c>VibCmp</c> (monotonic pitch-drift bug).</item>
    /// <item>Depth &gt;= 100 cents (with GT2 <c>VibShift</c> clamped to <c>[2, 7]</c>).</item>
    /// <item>Slow deep unipolar pitch ramp (<c>depth &gt;= 50 ct</c> and <c>rate &lt; 3.0 Hz</c> at
    /// <paramref name="multispeed"/>), which climbs sharply upward across short notes before reversing.</item>
    /// </list>
    /// </summary>
    public static bool HasVibratoDefect(in NativeSidGenome g) =>
        HasVibratoDefect(in g, multispeed: 4);

    /// <inheritdoc cref="HasVibratoDefect(in NativeSidGenome)"/>
    public static bool HasVibratoDefect(in NativeSidGenome g, int multispeed)
    {
        bool hasExplicit = g.HasVib != 0;
        bool hasFallback = g.VibDelay > 0 && (g.VibCmp & 0x7F) > 0 && g.VibShift > 0;
        if (!hasExplicit && !hasFallback)
            return false;
        if (!hasExplicit)
            return true;
        if ((g.VibCmp & 1) != 0)
            return true;
        int steps = Math.Max(1, ((g.VibCmp & 0x7E) / 2) + 1);
        int shift = Math.Clamp((int)g.VibShift, 2, 7);
        float depthCents = steps * 100.0f / (1 << shift);
        if (depthCents >= 100.0f)
            return true;

        double effFps = PalFpsExact * (multispeed <= 0 ? 0.5 : Math.Clamp(multispeed, 1, 16));
        double rateHz = effFps / (4.0 * steps);
        return depthCents >= 50.0f && rateHz < 3.0;
    }

    /// <summary>
    /// True if any layer of <paramref name="tier"/> exhibits a vibrato defect.
    /// </summary>
    public static bool HasVibratoDefect(SidFontTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        int ms = tier.SourceMultispeed ?? 4;
        for (int i = 0; i < tier.Layers.Count; i++)
        {
            var g = tier.Layers[i].ResolveGenome();
            if (HasVibratoDefect(in g, ms))
                return true;
        }
        return false;
    }

    /// <summary>
    /// True if <paramref name="tier"/> exhibits either a <see cref="SidFontQualityProfile"/> critical defect
    /// or a GT2 vibrato defect (odd <c>VibCmp</c> or depth &gt;= 100 cents).
    /// </summary>
    public static bool HasTierQualityOrVibratoDefect(SidFontTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        return (tier.QualityProfile is { } qp && HasCriticalDefect(qp)) || HasVibratoDefect(tier);
    }

    /// <summary>
    /// True when <paramref name="tier"/> is catastrophically worse than a baseline
    /// (<paramref name="baselineLoss"/> / <paramref name="baselineScore"/>) in both absolute terms
    /// and relative ratio, so severely broken patches (e.g. +7..+19st pitch errors with loss 10..133)
    /// never lock out dramatically cleaner candidates.
    /// </summary>
    public static bool IsCatastrophicRelativeTo(SidFontTier tier, float baselineLoss, float baselineScore)
    {
        ArgumentNullException.ThrowIfNull(tier);
        if (!float.IsFinite(tier.Loss) || tier.Loss <= 0f)
            return true;
        float score = ComputeCompositeScore(tier);
        if (!float.IsFinite(score))
            return true;

        bool lossCatastrophic = float.IsFinite(baselineLoss) && baselineLoss > 0f
            && tier.Loss > MathF.Max(CatastrophicLossFloor, CatastrophicRatioThreshold * baselineLoss);
        bool scoreCatastrophic = float.IsFinite(baselineScore) && baselineScore > 0f
            && score > MathF.Max(CatastrophicScoreFloor, CatastrophicRatioThreshold * baselineScore);
        return lossCatastrophic || scoreCatastrophic;
    }

    /// <summary>
    /// Non-regression + Pareto replacement rule: rejects <paramref name="candidate"/> if any critical
    /// quality axis regresses beyond tolerance, even when its scalar loss is lower, unless
    /// <paramref name="existing"/> itself is catastrophically broken and <paramref name="candidate"/>
    /// delivers a dramatic multi-fold recovery across both loss and composite score.
    /// </summary>
    public static bool ShouldReplaceTier(SidFontTier? existing, SidFontTier candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!float.IsFinite(candidate.Loss) || candidate.Loss <= 0f)
            return false;
        if (existing is null || !float.IsFinite(existing.Loss) || existing.Loss <= 0f)
            return true;

        if (existing.QualityProfile is null && candidate.QualityProfile is null)
            return candidate.Loss < existing.Loss - 1e-4f;
        if (existing.QualityProfile is not null && candidate.QualityProfile is null)
            return false;
        if (existing.QualityProfile is null && candidate.QualityProfile is { } caNew)
        {
            if (!IsProfileAxesFinite(caNew) || (caNew.CrossEvalP90 is { } pNew && !float.IsFinite(pNew)))
                return false;
            if (!HasCriticalDefect(caNew))
                return candidate.Loss < existing.Loss - 1e-4f;
            return IsCatastrophicRecovery(existing, candidate, ComputeCompositeScore(existing), ComputeCompositeScore(candidate));
        }

        SidFontQualityProfile exProf = existing.QualityProfile!;
        SidFontQualityProfile caP = candidate.QualityProfile!;

        if (!IsProfileAxesFinite(caP))
            return false;
        if (!IsProfileAxesFinite(exProf))
            return true;
        if (caP.CrossEvalP90 is { } caP90Check && !float.IsFinite(caP90Check))
            return false;

        if (exProf.CrossEvalP90 is { } exP90 && caP.CrossEvalP90 is { } caP90
            && float.IsFinite(exP90) && exP90 > 0f && float.IsFinite(caP90)
            && caP90 > exP90 + MathF.Max(CrossEvalP90AbsTol, exP90 * CrossEvalP90RelTol))
        {
            return false;
        }

        float exScore = ComputeCompositeScore(existing);
        float caScore = ComputeCompositeScore(candidate);
        if (IsCatastrophicRecovery(existing, candidate, exScore, caScore))
            return true;

        if (caP.AttackSlopeErr > exProf.AttackSlopeErr + AttackSlopeRegressTol)
            return false;
        if (caP.SustainDropoutFrac > exProf.SustainDropoutFrac + SustainDropoutRegressTol)
            return false;
        if (caP.RoughnessExcess > exProf.RoughnessExcess + RoughnessRegressTol)
            return false;
        if (caP.DcDriftExcess > exProf.DcDriftExcess + DcDriftRegressTol)
            return false;
        if (caP.ErbAttack > exProf.ErbAttack + ErbWindowRegressTol)
            return false;
        if (caP.ErbEarlySustain > exProf.ErbEarlySustain + ErbWindowRegressTol)
            return false;
        if (caP.ErbLateSustain > exProf.ErbLateSustain + ErbWindowRegressTol)
            return false;
        if (caP.ErbRelease > exProf.ErbRelease + ErbWindowRegressTol)
            return false;

        if (caScore < exScore - 1e-4f)
            return true;

        // Accept strict Pareto improvement on any risk axis when composite score ties.
        bool anyBetter = caP.AttackSlopeErr < exProf.AttackSlopeErr - 0.02f
            || caP.SustainDropoutFrac < exProf.SustainDropoutFrac - 0.02f
            || caP.RoughnessExcess < exProf.RoughnessExcess - 0.03f
            || caP.DcDriftExcess < exProf.DcDriftExcess - 0.02f
            || caP.ErbAttack < exProf.ErbAttack - 0.04f
            || caP.ErbEarlySustain < exProf.ErbEarlySustain - 0.04f
            || caP.ErbLateSustain < exProf.ErbLateSustain - 0.04f
            || caP.ErbRelease < exProf.ErbRelease - 0.04f;
        return anyBetter && caScore <= exScore + 0.02f;
    }

    /// <summary>
    /// Step-2 Pareto dominance check for <see cref="SidFontArchive.ParetoPruneTiers"/>:
    /// returns <c>true</c> if cheaper-or-equal <paramref name="prev"/> dominates <paramref name="cand"/>
    /// (preventing a cleaner, higher-cost tier from being discarded purely due to scalar loss).
    /// </summary>
    public static bool DoesCheaperTierDominate(SidFontTier prev, SidFontTier cand, float minGain)
    {
        ArgumentNullException.ThrowIfNull(prev);
        ArgumentNullException.ThrowIfNull(cand);

        float prevScore = ComputeCompositeScore(prev);
        float candScore = ComputeCompositeScore(cand);

        // A cheaper tier with a critical temporal/perceptual defect or non-finite profile axes must never prune a clean,
        // non-catastrophic tier, and an unprofiled cheaper tier must never silently prune a clean profiled tier.
        bool prevInvalidOrDefective = HasVibratoDefect(prev)
            || (prev.QualityProfile is { } pPrev
                && (!IsProfileAxesFinite(pPrev)
                    || (pPrev.CrossEvalP90 is { } pPrev90 && !float.IsFinite(pPrev90))
                    || HasCriticalDefect(pPrev)));
        bool candValidAndClean = !IsCatastrophicRelativeTo(cand, prev.Loss, prevScore)
            && !HasVibratoDefect(cand)
            && (cand.QualityProfile is not { } pCand
                || (IsProfileAxesFinite(pCand)
                    && (pCand.CrossEvalP90 is not { } pCand90 || float.IsFinite(pCand90))
                    && !HasCriticalDefect(pCand)));
        if (prevInvalidOrDefective && candValidAndClean)
            return false;
        if (prev.QualityProfile is null && cand.QualityProfile is not null && candValidAndClean)
            return false;

        const float eps = 1e-5f;

        if (minGain <= 0f)
            return candScore >= prevScore - eps;

        float requiredGain = MathF.Min(minGain, MathF.Max(0.002f, prevScore * 0.025f));
        float improvement = prevScore - candScore;
        return improvement + eps < requiredGain;
    }

    private static bool IsCatastrophicRecovery(
        SidFontTier existing,
        SidFontTier candidate,
        float exScore,
        float caScore)
    {
        if (!IsCatastrophicRelativeTo(existing, candidate.Loss, caScore))
            return false;

        return float.IsFinite(exScore)
            && float.IsFinite(caScore)
            && exScore >= CatastrophicRatioThreshold * caScore
            && candidate.Loss <= existing.Loss + 1e-4f;
    }

    private static bool IsProfileAxesFinite(SidFontQualityProfile p) =>
        float.IsFinite(p.AttackSlopeErr)
        && float.IsFinite(p.SustainDropoutFrac)
        && float.IsFinite(p.RoughnessExcess)
        && float.IsFinite(p.DcDriftExcess)
        && float.IsFinite(p.ErbAttack)
        && float.IsFinite(p.ErbEarlySustain)
        && float.IsFinite(p.ErbLateSustain)
        && float.IsFinite(p.ErbRelease);

    private static float SanitizeNonNeg(float v) => float.IsFinite(v) && v > 0f ? v : 0f;
}
