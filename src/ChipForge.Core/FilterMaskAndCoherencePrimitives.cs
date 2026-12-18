using System;
using System.Collections.Generic;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

/// <summary>
/// Shared, hardware-accurate primitives for chip-global SID filter voice-mask resolution,
/// dry-instrument classification, filter hardware compatibility, and continuous patch-to-patch
/// timbre seam distance. Single source of truth across <see cref="Stage3Fx"/>,
/// <see cref="SidFontPostOptimizer"/>, <see cref="SidFontAutotuneHook"/>,
/// <see cref="MixOptimization.ArrangementTrellisOptimizer"/>, and
/// <see cref="MixOptimization.SongMixPostOptimizer"/>.
/// </summary>
internal static class FilterMaskAndCoherencePrimitives
{
    /// <summary>
    /// True when <paramref name="ins"/> is an explicitly unfiltered (dry) instrument that must
    /// never inherit another voice's chip-global <c>$D417</c> filter bit.
    /// Always verifies <c>origInstFp == 0</c> so section-lifted filtered instruments are never
    /// misclassified as dry after their <see cref="InstrumentDef.FtPtr"/> is moved to section FX.
    /// </summary>
    internal static bool IsExplicitlyDryInstrument(
        int instId,
        InstrumentDef ins,
        IReadOnlyDictionary<int, int>? origInstFp,
        IReadOnlySet<int>? dryTwinIds = null)
    {
        if (dryTwinIds is not null && dryTwinIds.Contains(instId))
            return true;
        if (string.Equals(ins.SidFontTierKind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase))
            return true;
        return ins.IsExplicitlyDryLayer
            && !ins.IsPerNoteFilter
            && ins.FtPtr == 0
            && (origInstFp is null || origInstFp.GetValueOrDefault(instId, 0) == 0);
    }

    /// <summary>
    /// True when <paramref name="ins"/> has no active filter program either on the instrument
    /// itself or in <paramref name="origInstFp"/> prior to section filter lifting.
    /// </summary>
    internal static bool IsEffectivelyDryInstrument(
        int instId,
        InstrumentDef ins,
        IReadOnlyDictionary<int, int>? origInstFp) =>
        !ins.IsPerNoteFilter
        && ins.FtPtr == 0
        && (origInstFp is null || origInstFp.GetValueOrDefault(instId, 0) == 0);

    /// <summary>
    /// Computes the hardware-legal 3-bit <c>$D417</c> voice routing mask for a single SID chip:
    /// <list type="bullet">
    ///   <item>Exclusive 1-voice owner: <c>1 &lt;&lt; lc</c>.</item>
    ///   <item>2–3 simultaneously filtered compatible voices: bitwise union of their channel bits.</item>
    ///   <item>Explicitly dry / dry-percussion channels are never included in the mask.</item>
    /// </list>
    /// </summary>
    internal static byte ComputeUnionFilterMask(
        ReadOnlySpan<bool> wantsFilterByLc,
        ReadOnlySpan<bool> explicitlyDryByLc)
    {
        int mask = 0;
        int n = Math.Min(3, wantsFilterByLc.Length);
        for (int lc = 0; lc < n; lc++)
        {
            bool isExplicitlyDry = lc < explicitlyDryByLc.Length && explicitlyDryByLc[lc];
            if (wantsFilterByLc[lc] && !isExplicitlyDry)
                mask |= 1 << lc;
        }
        return (byte)mask;
    }

    /// <summary>
    /// Removes channel bits from <paramref name="currentMask"/> that belong exclusively to dry voices
    /// (voices where <c>drySeenByLc[lc] &amp;&amp; !nonDryByLc[lc]</c>).
    /// </summary>
    internal static byte StripDryOnlyBitsFromMask(
        byte currentMask,
        ReadOnlySpan<bool> drySeenByLc,
        ReadOnlySpan<bool> nonDryByLc)
    {
        int mask = currentMask & 0x07;
        for (int lc = 0; lc < 3; lc++)
        {
            if (lc < drySeenByLc.Length && drySeenByLc[lc]
                && !(lc < nonDryByLc.Length && nonDryByLc[lc]))
            {
                mask &= ~(1 << lc);
            }
        }
        return (byte)mask;
    }

    /// <summary>
    /// Clones an FTBL program starting at 1-based <paramref name="baseFp"/> with all header rows
    /// (<c>FtL &gt;= 0x80</c> and <c>!= 0xFF</c>) patched to the 3-bit voice mask <paramref name="targetMask"/>.
    /// Preserves symbolic <see cref="SongTables.FtJumpTargets"/> and respects <paramref name="maxTableRows"/>
    /// (pass <see cref="Gt2Constants.MaxTableRows"/> when the returned pointer will be written into a
    /// 1-byte <c>0x0A</c> pattern FX operand, or <see cref="int.MaxValue"/> for pre-pruner
    /// <see cref="InstrumentDef.FtPtr"/> assignments).
    /// </summary>
    internal static int CloneMaskedFilterProgram(
        SongTables tables,
        int baseFp,
        byte targetMask,
        Dictionary<(int BaseFp, byte Mask), int> cache,
        int maxTableRows = Gt2Constants.MaxTableRows)
    {
        if (baseFp < 1 || baseFp > tables.FtL.Count)
            return baseFp;
        byte headerL = tables.FtL[baseFp - 1];
        if (headerL < 0x80 || headerL == Gt2Constants.TableEndJump)
            return baseFp;

        byte cleanMask = (byte)(targetMask & 0x07);
        byte curResMask = tables.FtR[baseFp - 1];
        if ((curResMask & 0x07) == cleanMask)
            return baseFp;

        var cacheKey = (baseFp, cleanMask);
        if (cache.TryGetValue(cacheKey, out int cachedFp))
        {
            if (cachedFp <= maxTableRows)
                return cachedFp;
        }

        int origCount = tables.FtL.Count;
        int endIdx = baseFp;
        bool foundEndJump = false;
        while (endIdx < origCount)
        {
            if (tables.FtL[endIdx] == Gt2Constants.TableEndJump)
            {
                foundEndJump = true;
                break;
            }
            endIdx++;
        }

        int neededRows = foundEndJump
            ? (endIdx - (baseFp - 1) + 1)
            : (origCount - (baseFp - 1) + 1);
        if (origCount + neededRows > maxTableRows)
            return baseFp;

        int newFp = origCount + 1;
        int bodyCount = foundEndJump ? (endIdx - baseFp + 1) : (origCount - baseFp);
        int end1Based = baseFp + bodyCount;

        tables.FtL.Add(headerL);
        tables.FtR.Add((byte)((curResMask & 0xF8) | cleanMask));

        int copyEnd = foundEndJump ? endIdx : (origCount - 1);
        for (int nxtI = baseFp; nxtI <= copyEnd; nxtI++)
        {
            byte flC = tables.FtL[nxtI];
            byte frC = tables.FtR[nxtI];
            if (flC == Gt2Constants.TableEndJump)
            {
                int symTarget = tables.GetFtJumpTarget(nxtI + 1);
                if (symTarget >= baseFp && symTarget <= end1Based)
                    symTarget = newFp + (symTarget - baseFp);
                tables.AppendFtJump(symTarget);
                continue;
            }
            if (flC >= 0x80)
                frC = (byte)((frC & 0xF8) | cleanMask);
            tables.FtL.Add(flC);
            tables.FtR.Add(frC);
        }

        if (!foundEndJump)
            tables.AppendFtJump(0);

        cache[cacheKey] = newFp;
        return newFp;
    }

    internal static bool IsActiveFilterPtr(SongTables tables, int ftPtr)
    {
        if (ftPtr < 1 || ftPtr > tables.FtL.Count)
            return false;
        byte cmd = tables.FtL[ftPtr - 1];
        if (cmd < 0x80 || cmd == Gt2Constants.TableEndJump)
            return false;
        return (tables.FtR[ftPtr - 1] & 0x07) != 0;
    }

    internal static bool AreFilterHardwarePropsCompatible(
        byte modeA,
        int cutoffA,
        byte resA,
        bool hasSweepA,
        byte modeB,
        int cutoffB,
        byte resB,
        bool hasSweepB,
        int maxCutoffDelta = 12,
        int maxResDelta = 2)
    {
        if (hasSweepA || hasSweepB)
            return false;
        byte mA = (byte)(modeA & 0x70);
        byte mB = (byte)(modeB & 0x70);
        if (mA == 0 || mB == 0 || cutoffA < 0 || cutoffB < 0)
            return false;
        if (mA != mB)
            return false;
        if (Math.Abs((resA & 0x0F) - (resB & 0x0F)) > maxResDelta)
            return false;
        int cA = Math.Min(255, cutoffA);
        int cB = Math.Min(255, cutoffB);
        return Math.Abs(cA - cB) <= maxCutoffDelta;
    }

    internal static bool AreFilterPtrsCompatible(
        SongTables tables,
        int ptrA,
        int ptrB,
        int maxCutoffDelta = 0x20,
        bool requireMatchingMask = true)
    {
        if (!IsActiveFilterPtr(tables, ptrA) || !IsActiveFilterPtr(tables, ptrB))
            return false;
        byte modeA = (byte)(tables.FtL[ptrA - 1] & 0x70);
        byte modeB = (byte)(tables.FtL[ptrB - 1] & 0x70);
        if (modeA != modeB)
            return false;
        if (requireMatchingMask)
        {
            byte maskA = (byte)(tables.FtR[ptrA - 1] & 0x07);
            byte maskB = (byte)(tables.FtR[ptrB - 1] & 0x07);
            if (maskA != maskB)
                return false;
        }
        if (ptrA < tables.FtL.Count && tables.FtL[ptrA] < 0x80
            && ptrB < tables.FtL.Count && tables.FtL[ptrB] < 0x80)
        {
            if (Math.Abs(tables.FtR[ptrA] - tables.FtR[ptrB]) > maxCutoffDelta)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Returns the absolute Stay-Loss of rendering <paramref name="targetCellKey"/> with
    /// <paramref name="sourceTier"/>, consulting <see cref="SidFontTier.CrossEvalMatrix"/> first
    /// (since <see cref="SidFontEntry.CrossEvalMatrix"/> is typically null in v1 SidFonts).
    /// </summary>
    internal static double ResolveCrossEvalStayLoss(
        SidFontEntry entry,
        string sourceKey,
        SidFontTier sourceTier,
        string targetCellKey,
        SidFontTier? targetTier)
    {
        if (string.Equals(sourceKey, targetCellKey, StringComparison.OrdinalIgnoreCase))
            return SanitizeLoss(sourceTier.Loss);

        if (sourceTier.CrossEvalMatrix is not null
            && sourceTier.CrossEvalMatrix.TryGetValue(targetCellKey, out float tierCrossLoss)
            && float.IsFinite(tierCrossLoss) && tierCrossLoss >= 0f)
        {
            return tierCrossLoss;
        }

        if (entry.CrossEvalMatrix is not null
            && entry.CrossEvalMatrix.TryGetValue(sourceKey, out var row)
            && row.TryGetValue(targetCellKey, out float entryCrossLoss)
            && float.IsFinite(entryCrossLoss) && entryCrossLoss >= 0f)
        {
            return entryCrossLoss;
        }

        double srcLoss = SanitizeLoss(sourceTier.Loss);
        if (targetTier is null)
            return srcLoss;
        double dstLoss = SanitizeLoss(targetTier.Loss);
        // Conservative physical proxy when CrossEvalMatrix lacks an entry:
        // staying on a distant patch incurs at least the higher base loss plus seam mismatch.
        return Math.Max(srcLoss, dstLoss) + 0.25 * ComputePatchSeamDistance(sourceTier, targetTier);
    }

    internal static double ResolveCrossEvalDelta(
        SidFontEntry entry,
        string sourceKey,
        SidFontTier sourceTier,
        string targetCellKey,
        SidFontTier targetTier)
    {
        double stayLoss = ResolveCrossEvalStayLoss(entry, sourceKey, sourceTier, targetCellKey, targetTier);
        return Math.Max(0.0, stayLoss - SanitizeLoss(targetTier.Loss));
    }

    /// <summary>
    /// Continuous, physically grounded patch-to-patch timbre discontinuity distance in <c>[0, ∞)</c>.
    /// Measures sustain waveform family, ring-mod/sync bits, duty-cycle symmetry, filter topology/cutoff/res,
    /// layer count, loudness step, and spectral tilt difference.
    /// </summary>
    internal static double ComputePatchSeamDistance(SidFontTier tierA, SidFontTier tierB)
    {
        if (ReferenceEquals(tierA, tierB))
            return 0.0;
        if (tierA.Layers.Count == 0 || tierB.Layers.Count == 0)
            return 0.0;

        double dist = 0.0;
        int minLayers = Math.Min(tierA.Layers.Count, tierB.Layers.Count);
        int maxLayers = Math.Max(tierA.Layers.Count, tierB.Layers.Count);
        if (minLayers != maxLayers)
            dist += 0.70 * (maxLayers - minLayers);

        double layerDistSum = 0.0;
        for (int li = 0; li < minLayers; li++)
        {
            double weight = li == 0 ? 1.0 : 0.45;
            layerDistSum += weight * ComputeLayerSeamDistance(tierA.Layers[li], tierB.Layers[li]);
        }
        dist += layerDistSum;

        if (tierA.LoudnessDb.HasValue && tierB.LoudnessDb.HasValue
            && float.IsFinite(tierA.LoudnessDb.Value) && float.IsFinite(tierB.LoudnessDb.Value))
        {
            double dbDiff = Math.Abs(tierA.LoudnessDb.Value - tierB.LoudnessDb.Value);
            dist += 0.35 * Math.Min(1.0, dbDiff / 9.0);
        }

        if (tierA.SpecDeltaDb.HasValue && tierB.SpecDeltaDb.HasValue
            && float.IsFinite(tierA.SpecDeltaDb.Value) && float.IsFinite(tierB.SpecDeltaDb.Value))
        {
            double specDiff = Math.Abs(tierA.SpecDeltaDb.Value - tierB.SpecDeltaDb.Value);
            dist += 0.25 * Math.Min(1.0, specDiff / 6.0);
        }

        return dist;
    }

    /// <summary>
    /// Detects severe envelope-class (pluck <c>BaseS == 0</c> vs. sustained <c>BaseS &gt;= 4</c>)
    /// or non-octave wavetable pitch-offset (<c>wtNote % 12 != 0</c>) discontinuities between
    /// two candidate tiers. Used by <c>UnifyToSingleCell</c> without penalizing legitimate
    /// octave attack chiffs in <see cref="ComputeLayerSeamDistance"/>.
    /// </summary>
    internal static unsafe bool HasEnvelopeOrPitchDiscontinuity(SidFontTier tierA, SidFontTier tierB)
    {
        if (ReferenceEquals(tierA, tierB) || tierA.Layers.Count == 0 || tierB.Layers.Count == 0)
            return false;

        var ga = tierA.Layers[0].ResolveGenome();
        var gb = tierB.Layers[0].ResolveGenome();

        int sA = (ga.Sr >> 4) & 0x0F;
        int sB = (gb.Sr >> 4) & 0x0F;
        if ((sA == 0 && sB >= 4) || (sB == 0 && sA >= 4))
            return true;

        static bool HasNonOctaveWtPitchOffset(in NativeSidGenome g)
        {
            int len = Math.Clamp((int)g.WtLen, 0, 16);
            for (int i = 0; i < len; i++)
            {
                byte w = g.WtWave[i];
                byte n = g.WtNote[i];
                if (w is >= 0x10 and < 0xF0 && n > 0 && n < Gt2Constants.NoteMin && (n % 12) != 0)
                    return true;
            }
            return false;
        }

        return HasNonOctaveWtPitchOffset(in ga) != HasNonOctaveWtPitchOffset(in gb);
    }

    internal static unsafe double ComputeLayerSeamDistance(SidFontLayer a, SidFontLayer b)
    {
        var ga = a.ResolveGenome();
        var gb = b.ResolveGenome();

        byte waveA = GetRepresentativeSustainWave(in ga);
        byte waveB = GetRepresentativeSustainWave(in gb);
        byte famA = (byte)(waveA & 0xF0);
        byte famB = (byte)(waveB & 0xF0);

        double dist = 0.0;
        if (famA != famB)
        {
            // Partial overlap (e.g., saw+tri 0x30 vs tri 0x10) is closer than orthogonal families (noise vs tri).
            bool sharesBit = (famA & famB) != 0;
            dist += sharesBit ? 0.45 : 0.85;
        }

        if ((waveA & 0x06) != (waveB & 0x06))
            dist += 0.65;

        if ((famA & 0x40) != 0 && (famB & 0x40) != 0)
        {
            // Duty cycle is symmetric around 2048 (0x800): pw and (4096 - pw) share identical harmonic spectrum.
            int dutyA = Math.Min(ga.PtInit & 0x0FFF, 4096 - (ga.PtInit & 0x0FFF));
            int dutyB = Math.Min(gb.PtInit & 0x0FFF, 4096 - (gb.PtInit & 0x0FFF));
            dist += 0.55 * Math.Min(1.0, Math.Abs(dutyA - dutyB) / 1024.0);
        }

        var fa = a.ResolveFilter();
        var fb = b.ResolveFilter();
        if (fa.FiltEnabled != fb.FiltEnabled)
        {
            dist += 0.70;
        }
        else if (fa.FiltEnabled != 0)
        {
            if ((fa.FiltMode & 0x70) != (fb.FiltMode & 0x70))
            {
                dist += 0.80;
            }
            else
            {
                int cutDiff = Math.Abs(fa.FiltCutoff - fb.FiltCutoff);
                dist += 0.55 * Math.Min(1.0, cutDiff / 48.0);
                int resDiff = Math.Abs((fa.FiltRes & 0x0F) - (fb.FiltRes & 0x0F));
                dist += 0.20 * Math.Min(1.0, resDiff / 8.0);
            }
        }

        int sA = (ga.Sr >> 4) & 0x0F;
        int sB = (gb.Sr >> 4) & 0x0F;
        dist += 0.30 * (Math.Abs(sA - sB) / 15.0);
        // Smooth decaying-pluck (s == 0) vs. sustaining-tone (s > 0) mismatch
        if ((sA == 0) != (sB == 0))
        {
            int sNonZero = sA > 0 ? sA : sB;
            int dZero = sA == 0 ? (ga.Ad & 0x0F) : (gb.Ad & 0x0F);
            // Shorter decay on the S=0 patch amplifies the sustain discontinuity continuously
            double decayFactor = Math.Clamp((13.0 - dZero) / 8.0, 0.25, 1.0);
            dist += 0.50 * (sNonZero / 15.0) * decayFactor;
        }

        return dist;
    }

    private static unsafe byte GetRepresentativeSustainWave(in NativeSidGenome g)
    {
        byte lastWave = 0;
        byte lastTonalWave = 0;
        int len = Math.Clamp((int)g.WtLen, 0, 16);
        for (int i = 0; i < len; i++)
        {
            byte w = g.WtWave[i];
            byte resolved = 0;
            if (w >= 0x10 && w < 0xE0)
                resolved = w;
            else if (w == 0xF7 && g.WtNote[i] >= 0x10 && g.WtNote[i] < 0xE0)
                resolved = g.WtNote[i];

            if (resolved != 0)
            {
                lastWave = resolved;
                if ((resolved & 0x70) != 0)
                    lastTonalWave = resolved;
            }
        }

        if (lastTonalWave != 0)
            return lastTonalWave;
        if (lastWave != 0)
            return lastWave;
        return g.FirstWave;
    }

    private static double SanitizeLoss(float loss) =>
        float.IsFinite(loss) && loss >= 0f ? loss : 10.0;
}
