using System;
using System.Buffers;
using System.Collections.Generic;

namespace ChipForge.Core;

public static partial class Stage3Fx
{
    /// <summary>
    /// Per-voice state at one timeline segment for global SID filter sovereignty DP.
    /// </summary>
    public readonly record struct FilterVoiceSegment(
        bool IsActive,
        bool IsNoteOn,
        bool NeedsFilter,
        bool HasActiveSweep,
        double FilterDeprivationCost,
        double DurationTicks = 1.0,
        byte FilterMode = 0,
        int FilterCutoff = -1,
        bool GateHeld = false,
        byte FilterRes = 0,
        double? FilteredLoss = null,
        double? DryLoss = null);

    /// <summary>
    /// Optimal filter assignment for one timeline segment.
    /// OwnerVoice: -1 (none), or 0..2 (primary voice owning the single SID SVF filter).
    /// UseDryTwin: per-voice flag indicating the voice should switch to its unfiltered dry_1v twin.
    /// FilterRoutingMask: 3-bit $D417 voice routing mask (bits 0..2).
    /// </summary>
    public readonly record struct FilterTimelineDecision(
        int OwnerVoice,
        bool UseDryTwin0,
        bool UseDryTwin1,
        bool UseDryTwin2,
        byte FilterRoutingMask = 0)
    {
        public bool ShouldUseDryTwin(int voice) => voice switch
        {
            0 => UseDryTwin0,
            1 => UseDryTwin1,
            2 => UseDryTwin2,
            _ => false
        };
    }

    private static double SanitizeNonNegative(double value) =>
        double.IsNaN(value) || double.IsInfinity(value) || value <= 0.0 ? 0.0 : value;

    private static FilterVoiceSegment GetVoice(
        in (FilterVoiceSegment V0, FilterVoiceSegment V1, FilterVoiceSegment V2) seg,
        int voice) => voice switch
    {
        0 => seg.V0,
        1 => seg.V1,
        _ => seg.V2
    };

    private static bool AreFiltersCompatible(in FilterVoiceSegment owner, in FilterVoiceSegment other, bool is6581)
    {
        if (!owner.IsActive || !owner.NeedsFilter || !other.IsActive || !other.NeedsFilter)
            return false;
        return FilterMaskAndCoherencePrimitives.AreFilterHardwarePropsCompatible(
            owner.FilterMode, owner.FilterCutoff, owner.FilterRes, owner.HasActiveSweep,
            other.FilterMode, other.FilterCutoff, other.FilterRes, other.HasActiveSweep,
            maxCutoffOctaves: 0.35, maxResDelta: 3, is6581: is6581);
    }

    private static byte ComputeRoutingMask(
        in (FilterVoiceSegment V0, FilterVoiceSegment V1, FilterVoiceSegment V2) seg,
        int state,
        bool is6581)
    {
        if (state == 0)
            return 0;

        int owner = state - 1;
        var ownerSeg = GetVoice(in seg, owner);
        if (!ownerSeg.IsActive || !ownerSeg.NeedsFilter)
            return 0xFF; // Invalid: dry or inactive voice cannot own the hardware filter.

        int mask = 1 << owner;
        if (owner != 0 && AreFiltersCompatible(in ownerSeg, in seg.V0, is6581))
            mask |= 1 << 0;
        if (owner != 1 && AreFiltersCompatible(in ownerSeg, in seg.V1, is6581))
            mask |= 1 << 1;
        if (owner != 2 && AreFiltersCompatible(in ownerSeg, in seg.V2, is6581))
            mask |= 1 << 2;
        return (byte)mask;
    }

    private static double ComputeDurationWeight(in FilterVoiceSegment vs, double invRefDur)
    {
        if (!vs.IsActive || !vs.NeedsFilter)
            return 0.0;
        double dur = SanitizeNonNegative(vs.DurationTicks);
        if (dur <= 0.0)
            return 0.0;
        double norm = dur * invRefDur;
        if (double.IsNaN(norm) || double.IsInfinity(norm))
            return 1.0;
        return Math.Clamp(norm, 0.01, 8.0);
    }

    private static double ComputeDryPenalty(in FilterVoiceSegment vs, double invRefDur)
    {
        if (!vs.IsActive || !vs.NeedsFilter)
            return 0.0;

        double baseCost = vs.DryLoss.HasValue && vs.FilteredLoss.HasValue
            ? Math.Max(0.0, SanitizeNonNegative(vs.DryLoss.Value) - SanitizeNonNegative(vs.FilteredLoss.Value))
            : SanitizeNonNegative(vs.FilterDeprivationCost);

        if (baseCost <= 0.0)
            return 0.0;

        double weight = ComputeDurationWeight(in vs, invRefDur);
        return SanitizeNonNegative(baseCost * weight);
    }

    private static double ComputeEmissionCost(
        in (FilterVoiceSegment V0, FilterVoiceSegment V1, FilterVoiceSegment V2) seg,
        byte mask,
        double invRefDur)
    {
        if (mask == 0xFF)
            return double.PositiveInfinity;

        double cost = 0.0;
        if ((mask & 0x01) == 0)
            cost += ComputeDryPenalty(in seg.V0, invRefDur);
        if ((mask & 0x02) == 0)
            cost += ComputeDryPenalty(in seg.V1, invRefDur);
        if ((mask & 0x04) == 0)
            cost += ComputeDryPenalty(in seg.V2, invRefDur);
        return SanitizeNonNegative(cost);
    }

    private static double ComputeTransitionCost(
        in (FilterVoiceSegment V0, FilterVoiceSegment V1, FilterVoiceSegment V2) prevSeg,
        in (FilterVoiceSegment V0, FilterVoiceSegment V1, FilterVoiceSegment V2) curSeg,
        int prevState,
        int curState,
        byte prevMask,
        byte curMask,
        double midNoteSwitchPenalty,
        double sweepAbortPenalty,
        double noteOnSwitchPenalty,
        double modeJumpPenalty,
        double cutoffJumpPenalty)
    {
        if (prevMask == 0xFF || curMask == 0xFF)
            return double.PositiveInfinity;

        if (prevState == curState && prevMask == curMask)
        {
            if (curMask == 0)
                return 0.0;
            // Same owner across consecutive active frames: only penalize non-sweep mode/cutoff discontinuities.
            var prevOwn = GetVoice(in prevSeg, prevState - 1);
            var curOwn = GetVoice(in curSeg, curState - 1);
            return ComputeActiveFilterJumpPenalty(in prevOwn, in curOwn, sameOwner: true, modeJumpPenalty, cutoffJumpPenalty);
        }

        double cost = 0.0;

        for (int v = 0; v < 3; v++)
        {
            int bit = 1 << v;
            bool wasRouted = (prevMask & bit) != 0;
            bool isRouted = (curMask & bit) != 0;
            if (wasRouted == isRouted)
                continue;

            var prvV = GetVoice(in prevSeg, v);
            var curV = GetVoice(in curSeg, v);

            // A voice that is already dry or no longer active/needing filter incurs no filter-steal/switch penalty.
            if (!curV.IsActive || !curV.NeedsFilter)
                continue;

            bool gateHeld = prvV.IsActive && (curV.GateHeld || !curV.IsNoteOn);

            if (wasRouted)
            {
                // Lost $D417 filter routing while gate remained held from a previously filtered frame.
                if (gateHeld && prvV.NeedsFilter)
                {
                    cost += midNoteSwitchPenalty;
                    if (prvV.HasActiveSweep)
                        cost += sweepAbortPenalty;
                }
            }
            else
            {
                // Gained $D417 filter routing.
                if (gateHeld && prvV.NeedsFilter)
                {
                    cost += midNoteSwitchPenalty;
                }
                else if (curV.IsNoteOn && !curV.GateHeld && prevMask != 0 && prevState != curState)
                {
                    cost += noteOnSwitchPenalty;
                }
            }
        }

        // Cutoff/mode jump penalty applies ONLY when the hardware filter is active in BOTH consecutive frames.
        if (prevMask != 0 && curMask != 0 && prevState > 0 && curState > 0)
        {
            var prevOwn = GetVoice(in prevSeg, prevState - 1);
            var curOwn = GetVoice(in curSeg, curState - 1);
            cost += ComputeActiveFilterJumpPenalty(in prevOwn, in curOwn, sameOwner: prevState == curState, modeJumpPenalty, cutoffJumpPenalty);
        }

        return SanitizeNonNegative(cost);
    }

    private static double ComputeActiveFilterJumpPenalty(
        in FilterVoiceSegment prevOwn,
        in FilterVoiceSegment curOwn,
        bool sameOwner,
        double modeJumpPenalty,
        double cutoffJumpPenalty)
    {
        double jump = 0.0;
        bool modeChanged = prevOwn.FilterMode != 0 && curOwn.FilterMode != 0 && prevOwn.FilterMode != curOwn.FilterMode;
        if (modeChanged)
            jump += modeJumpPenalty;

        if (prevOwn.FilterCutoff >= 0 && curOwn.FilterCutoff >= 0)
        {
            int pCut = Math.Min(255, prevOwn.FilterCutoff);
            int cCut = Math.Min(255, curOwn.FilterCutoff);
            int diff = Math.Abs(cCut - pCut);
            bool continuingSameSweep = sameOwner && !modeChanged && curOwn.HasActiveSweep && prevOwn.HasActiveSweep && (!curOwn.IsNoteOn || curOwn.GateHeld);
            if (diff > 8 && !continuingSameSweep)
                jump += cutoffJumpPenalty * (diff / 255.0);
        }

        return jump;
    }

    /// <summary>
    /// Solves global single-SID filter ownership across a song timeline via 4-state Viterbi DP
    /// (Owner in {-1, 0, 1, 2}) using precomputed Dry-Twin deprivation costs (DeltaE = Loss_dry - Loss_filt),
    /// duration weighting, and SID hardware $D417 / $D415-$D418 continuity penalties.
    /// </summary>
    public static FilterTimelineDecision[] SolveFilterTimelineViterbi(
        IReadOnlyList<(FilterVoiceSegment V0, FilterVoiceSegment V1, FilterVoiceSegment V2)> segments,
        double midNoteSwitchPenalty = 2.5,
        double sweepAbortPenalty = 1.5,
        double noteOnSwitchPenalty = 0.02,
        double modeJumpPenalty = 0.40,
        double cutoffJumpPenalty = 0.50,
        double shortGapHoldBonus = 0.0,
        double dryFlipPenalty = 0.0,
        bool is6581 = false)
    {
        ArgumentNullException.ThrowIfNull(segments);
        int n = segments.Count;
        if (n == 0)
            return [];

        midNoteSwitchPenalty = SanitizeNonNegative(midNoteSwitchPenalty);
        sweepAbortPenalty = SanitizeNonNegative(sweepAbortPenalty);
        noteOnSwitchPenalty = SanitizeNonNegative(noteOnSwitchPenalty);
        modeJumpPenalty = SanitizeNonNegative(modeJumpPenalty);
        cutoffJumpPenalty = SanitizeNonNegative(cutoffJumpPenalty);
        shortGapHoldBonus = SanitizeNonNegative(shortGapHoldBonus);
        dryFlipPenalty = SanitizeNonNegative(dryFlipPenalty);

        double durSum = 0.0;
        int durCount = 0;
        for (int i = 0; i < n; i++)
        {
            var seg = segments[i];
            if (seg.V0.IsActive && seg.V0.NeedsFilter)
            {
                double d = SanitizeNonNegative(seg.V0.DurationTicks);
                if (d > 0.0) { durSum += d; durCount++; }
            }
            if (seg.V1.IsActive && seg.V1.NeedsFilter)
            {
                double d = SanitizeNonNegative(seg.V1.DurationTicks);
                if (d > 0.0) { durSum += d; durCount++; }
            }
            if (seg.V2.IsActive && seg.V2.NeedsFilter)
            {
                double d = SanitizeNonNegative(seg.V2.DurationTicks);
                if (d > 0.0) { durSum += d; durCount++; }
            }
        }
        double invRefDur = (durCount > 0 && durSum > 0.0) ? (durCount / durSum) : 1.0;

        // States: 0 = no filter owner, 1 = voice 0, 2 = voice 1, 3 = voice 2
        const int S = 4;
        Span<double> prevCost = stackalloc double[S];
        Span<double> currCost = stackalloc double[S];
        Span<byte> prevMasks = stackalloc byte[S];
        Span<byte> currMasks = stackalloc byte[S];
        Span<sbyte> prevVoiceFiltState = stackalloc sbyte[S * 3];
        Span<sbyte> currVoiceFiltState = stackalloc sbyte[S * 3];
        Span<double> prevVoiceGapTicks = stackalloc double[S * 3];
        Span<double> currVoiceGapTicks = stackalloc double[S * 3];
        bool useDryFlip = dryFlipPenalty > 0.0;
        bool useShortGapBonus = shortGapHoldBonus > 0.0;
        if (useDryFlip)
        {
            prevVoiceFiltState.Fill(-1);
            prevVoiceGapTicks.Clear();
        }
        byte[] back = ArrayPool<byte>.Shared.Rent(n * S);
        try
        {

        // Init t = 0
        var seg0 = segments[0];
        for (int s = 0; s < S; s++)
        {
            byte m = ComputeRoutingMask(in seg0, s, is6581);
            prevMasks[s] = m;
            prevCost[s] = ComputeEmissionCost(in seg0, m, invRefDur);
            back[s] = 0;
            if (useDryFlip && m != 0xFF)
            {
                for (int v = 0; v < 3; v++)
                {
                    var vs0 = GetVoice(in seg0, v);
                    if (vs0.IsActive && vs0.NeedsFilter)
                        prevVoiceFiltState[s * 3 + v] = (sbyte)(((m & (1 << v)) != 0) ? 1 : 0);
                }
            }
        }

        // Forward DP
        Span<int> prevLastNonBypass = stackalloc int[S];
        Span<int> currLastNonBypass = stackalloc int[S];
        Span<double> prevGapTicks = stackalloc double[S];
        Span<double> currGapTicks = stackalloc double[S];
        if (useShortGapBonus)
        {
            for (int s = 0; s < S; s++)
                prevLastNonBypass[s] = s > 0 ? s : 0;
        }

        var prevSeg = seg0;
        for (int t = 1; t < n; t++)
        {
            var curSeg = segments[t];
            int rowBase = t * S;
            double segDur = (useShortGapBonus || useDryFlip)
                ? Math.Max(1.0, Math.Max(curSeg.V0.DurationTicks, Math.Max(curSeg.V1.DurationTicks, curSeg.V2.DurationTicks)))
                : 0.0;
            for (int s = 0; s < S; s++)
            {
                byte curMask = ComputeRoutingMask(in curSeg, s, is6581);
                currMasks[s] = curMask;
                if (curMask == 0xFF)
                {
                    currCost[s] = double.PositiveInfinity;
                    back[rowBase + s] = 0;
                    if (useShortGapBonus)
                    {
                        currLastNonBypass[s] = 0;
                        currGapTicks[s] = 0.0;
                    }
                    continue;
                }

                double em = ComputeEmissionCost(in curSeg, curMask, invRefDur);
                double best = double.PositiveInfinity;
                byte bestPrev = 0;
                int bestLastOwner = s > 0 ? s : 0;
                double bestGap = 0.0;
                for (int ps = 0; ps < S; ps++)
                {
                    double pc = prevCost[ps];
                    if (double.IsPositiveInfinity(pc))
                        continue;

                    double tc = ComputeTransitionCost(
                        in prevSeg, in curSeg,
                        ps, s,
                        prevMasks[ps], curMask,
                        midNoteSwitchPenalty,
                        sweepAbortPenalty,
                        noteOnSwitchPenalty,
                        modeJumpPenalty,
                        cutoffJumpPenalty);
                    if (useShortGapBonus && s > 0)
                    {
                        int effPrevOwner = ps > 0 ? ps : prevLastNonBypass[ps];
                        if (effPrevOwner > 0 && effPrevOwner != s)
                        {
                            double gap = ps > 0 ? 0.0 : prevGapTicks[ps];
                            tc += shortGapHoldBonus / (1.0 + gap * 0.25);
                        }
                    }
                    if (useDryFlip)
                    {
                        for (int v = 0; v < 3; v++)
                        {
                            var curV = GetVoice(in curSeg, v);
                            if (!curV.IsActive || !curV.NeedsFilter || curV.GateHeld || !curV.IsNoteOn)
                                continue;
                            sbyte prevFilt = prevVoiceFiltState[ps * 3 + v];
                            if (prevFilt < 0)
                                continue;
                            bool wasFiltered = prevFilt == 1;
                            bool isFiltered = (curMask & (1 << v)) != 0;
                            if (wasFiltered != isFiltered)
                            {
                                double depCost = curV.DryLoss.HasValue && curV.FilteredLoss.HasValue
                                    ? Math.Max(0.0, SanitizeNonNegative(curV.DryLoss.Value) - SanitizeNonNegative(curV.FilteredLoss.Value))
                                    : SanitizeNonNegative(curV.FilterDeprivationCost);
                                double gap = prevVoiceGapTicks[ps * 3 + v];
                                tc += dryFlipPenalty * Math.Clamp(depCost, 0.25, 2.0) / (1.0 + gap * 0.25);
                            }
                        }
                    }
                    double c = pc + tc;
                    if (c < best)
                    {
                        best = c;
                        bestPrev = (byte)ps;
                        if (useShortGapBonus)
                        {
                            if (s > 0)
                            {
                                bestLastOwner = s;
                                bestGap = 0.0;
                            }
                            else
                            {
                                bestLastOwner = ps > 0 ? ps : prevLastNonBypass[ps];
                                bestGap = (ps > 0 ? 0.0 : prevGapTicks[ps]) + segDur;
                            }
                        }
                    }
                }
                currCost[s] = double.IsPositiveInfinity(best) ? best : best + em;
                back[rowBase + s] = bestPrev;
                if (useShortGapBonus)
                {
                    currLastNonBypass[s] = bestLastOwner;
                    currGapTicks[s] = bestGap;
                }
                if (useDryFlip && !double.IsPositiveInfinity(best))
                {
                    for (int v = 0; v < 3; v++)
                    {
                        var curV = GetVoice(in curSeg, v);
                        int idx = s * 3 + v;
                        if (curV.IsActive && curV.NeedsFilter)
                        {
                            currVoiceFiltState[idx] = (sbyte)(((curMask & (1 << v)) != 0) ? 1 : 0);
                            currVoiceGapTicks[idx] = 0.0;
                        }
                        else
                        {
                            sbyte pf = prevVoiceFiltState[bestPrev * 3 + v];
                            currVoiceFiltState[idx] = pf;
                            double vDur = SanitizeNonNegative(curV.DurationTicks);
                            double stepDur = vDur > 0.0 ? vDur : segDur;
                            currVoiceGapTicks[idx] = pf >= 0 ? prevVoiceGapTicks[bestPrev * 3 + v] + stepDur : 0.0;
                        }
                    }
                }
            }
            currCost.CopyTo(prevCost);
            currMasks.CopyTo(prevMasks);
            if (useShortGapBonus)
            {
                currLastNonBypass.CopyTo(prevLastNonBypass);
                currGapTicks.CopyTo(prevGapTicks);
            }
            if (useDryFlip)
            {
                currVoiceFiltState.CopyTo(prevVoiceFiltState);
                currVoiceGapTicks.CopyTo(prevVoiceGapTicks);
            }
            prevSeg = curSeg;
        }

        // Backtrack
        int bestFinal = 0;
        for (int s = 1; s < S; s++)
        {
            if (prevCost[s] < prevCost[bestFinal])
                bestFinal = s;
        }

        var result = new FilterTimelineDecision[n];
        int cur = bestFinal;
        for (int t = n - 1; t >= 0; t--)
        {
            int owner = cur - 1; // -1, 0, 1, 2
            var seg = segments[t];
            byte mask = ComputeRoutingMask(in seg, cur, is6581);
            if (mask == 0xFF)
            {
                owner = -1;
                mask = 0;
            }
            result[t] = new FilterTimelineDecision(
                OwnerVoice: owner,
                UseDryTwin0: seg.V0.IsActive && seg.V0.NeedsFilter && (mask & 0x01) == 0,
                UseDryTwin1: seg.V1.IsActive && seg.V1.NeedsFilter && (mask & 0x02) == 0,
                UseDryTwin2: seg.V2.IsActive && seg.V2.NeedsFilter && (mask & 0x04) == 0,
                FilterRoutingMask: mask);
            cur = back[t * S + cur];
        }

        return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(back);
        }
    }
}
