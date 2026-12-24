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

        // Unterminated programs append an extra TableEndJump(0) stop row when cloned.
        int bodyCount = foundEndJump ? (endIdx - baseFp + 1) : (origCount - baseFp + 1);
        int end1Based = baseFp + bodyCount;
        int neededRows = bodyCount + 1;

        // Reuse an already-existing identical masked program in tables.FtL/FtR before appending,
        // preventing duplicate FTBL bloat ahead of the 1-byte 0x0A pointer limit (<= 255).
        int searchLimit = Math.Min(origCount, maxTableRows) - neededRows;
        for (int candIdx = 0; candIdx <= searchLimit; candIdx++)
        {
            if (tables.FtL[candIdx] != headerL || tables.FtR[candIdx] != (byte)((curResMask & 0xF8) | cleanMask))
                continue;
            int candFp = candIdx + 1;
            bool match = true;
            for (int off = 1; off < neededRows; off++)
            {
                int srcIdx = (baseFp - 1) + off;
                byte expL = srcIdx < origCount ? tables.FtL[srcIdx] : Gt2Constants.TableEndJump;
                byte actL = tables.FtL[candIdx + off];
                if (actL != expL)
                {
                    match = false;
                    break;
                }
                if (expL == Gt2Constants.TableEndJump)
                {
                    int srcSym = srcIdx < origCount ? tables.GetFtJumpTarget(srcIdx + 1) : 0;
                    int expSym = (srcSym >= baseFp && srcSym <= end1Based)
                        ? candFp + (srcSym - baseFp)
                        : srcSym;
                    if (tables.GetFtJumpTarget(candIdx + off + 1) != expSym)
                    {
                        match = false;
                        break;
                    }
                }
                else
                {
                    byte srcR = tables.FtR[srcIdx];
                    byte expR = expL >= 0x80 ? (byte)((srcR & 0xF8) | cleanMask) : srcR;
                    if (tables.FtR[candIdx + off] != expR)
                    {
                        match = false;
                        break;
                    }
                }
            }
            if (match)
            {
                cache[cacheKey] = candFp;
                return candFp;
            }
        }

        if (origCount + neededRows > maxTableRows)
            return baseFp;

        int newFp = origCount + 1;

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
        if (ftPtr < 1 || ftPtr > tables.FtL.Count || ftPtr > tables.FtR.Count)
            return false;
        byte cmd = tables.FtL[ftPtr - 1];
        if (cmd < 0x80 || cmd == Gt2Constants.TableEndJump)
            return false;
        return (tables.FtR[ftPtr - 1] & 0x07) != 0;
    }

    private const float Resid6581Nonlinearity = 0.9613160610660189f;
    private const float Resid6581Caps = 470e-12f;
    private const float Resid6581FcToOsc = 512.0f;
    private const float Resid6581Type3BaseR = 1147036.4394268463f;
    private const float Resid6581Type3Offset = 274228796.97550374f;
    private static readonly float Resid6581Type3Steepness = -MathF.Log(1.0066634233403395f) / Resid6581FcToOsc;
    private const float Resid6581Type3MinFetR = 16125.154840564108f;

    private static readonly (double[] Hz, double[] Log2Hz) CutoffLut8580 = BuildCutoffTables(is6581: false);
    private static readonly (double[] Hz, double[] Log2Hz) CutoffLut6581 = BuildCutoffTables(is6581: true);

    private static (double[] Hz, double[] Log2Hz) BuildCutoffTables(bool is6581)
    {
        var hz = new double[256];
        var log2Hz = new double[256];
        for (int b = 0; b < 256; b++)
        {
            double f = ComputeCutoffByteToHzExact(b, is6581);
            hz[b] = f;
            log2Hz[b] = Math.Log2(Math.Max(1.0, f));
        }
        return (hz, log2Hz);
    }

    private static double ComputeCutoffByteToHzExact(int cutoffByte, bool is6581)
    {
        int fc = cutoffByte * 8;
        if (!is6581)
            return Math.Max(20.0, 5.5 * fc + 20.0);

        float fcKink = KinkedDac11((uint)fc, Resid6581Nonlinearity);
        float fetR = Resid6581Type3Offset * MathF.Exp(fcKink * Resid6581Type3Steepness * Resid6581FcToOsc);
        float dynR = Resid6581Type3MinFetR + fetR;
        float invR = (Resid6581Type3BaseR + dynR) / (Resid6581Type3BaseR * dynR);
        return (double)invR / (2.0 * Math.PI * Resid6581Caps);
    }

    /// <summary>
    /// Exact reSID-fp cutoff frequency in Hz for a GT2 8-bit cutoff byte (11-bit fc = byte * 8),
    /// matching <c>native/chipforge_dsp/src/resid_fp.rs::FilterFp::cutoff_hz_for_fc</c> 1:1.
    /// </summary>
    internal static double CutoffByteToHzExact(int cutoffByte, bool is6581)
    {
        int idx = Math.Clamp(cutoffByte, 0, 255);
        return (is6581 ? CutoffLut6581.Hz : CutoffLut8580.Hz)[idx];
    }

    private static double CutoffByteToLog2Hz(int cutoffByte, bool is6581)
    {
        int idx = Math.Clamp(cutoffByte, 0, 255);
        return (is6581 ? CutoffLut6581.Log2Hz : CutoffLut8580.Log2Hz)[idx];
    }

    private static float KinkedDac11(uint x, float nonlinearity)
    {
        float value = 0.0f;
        uint bit = 1u;
        float weight = 1.0f;
        float dir = 2.0f * nonlinearity;
        for (int i = 0; i < 11; i++)
        {
            if ((x & bit) != 0)
                value += weight;
            bit <<= 1;
            weight *= dir;
        }
        return value / (weight / nonlinearity / nonlinearity) * (1u << 11);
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
        double maxCutoffOctaves = 0.35,
        int maxResDelta = 3,
        bool is6581 = false)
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
        double logA = CutoffByteToLog2Hz(cutoffA, is6581);
        double logB = CutoffByteToLog2Hz(cutoffB, is6581);
        return Math.Abs(logA - logB) <= maxCutoffOctaves;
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

    internal static readonly double[] SidAttackSecTable =
    [
        0.002, 0.008, 0.016, 0.024, 0.038, 0.056, 0.068, 0.080,
        0.100, 0.250, 0.500, 0.800, 1.000, 3.000, 5.000, 8.000
    ];

    /// <summary>
    /// Extracts the effective sustain-phase <c>(AD, SR)</c> registers for a genome, honoring
    /// wavetable <c>0xF5</c> (<c>SETAD</c>) and <c>0xF6</c> (<c>SETSR</c>) overrides while
    /// following <c>0xF8</c> jumps and stopping at <c>0xFF</c> (cycle-safe).
    /// </summary>
    internal static unsafe (byte Ad, byte Sr) ResolveEffectiveAdsr(in NativeSidGenome g)
    {
        byte ad = g.Ad;
        byte sr = g.Sr;
        int len = Math.Clamp((int)g.WtLen, 0, 16);
        ushort visited = 0;
        int idx = 0;
        int steps = 0;
        while (idx >= 0 && idx < len && steps < 32)
        {
            if ((visited & (1 << idx)) != 0)
                break;
            visited |= (ushort)(1 << idx);
            steps++;
            byte w = g.WtWave[idx];
            if (w == Gt2Constants.TableEndJump)
                break;
            if (w == 0xF8)
            {
                int target = g.WtNote[idx];
                if (target <= 0 || target > len)
                    break;
                idx = target - 1;
                continue;
            }
            if (w == 0xF5)
                ad = g.WtNote[idx];
            else if (w == 0xF6)
                sr = g.WtNote[idx];
            idx++;
        }
        return (ad, sr);
    }

    /// <summary>
    /// Extracts the effective sustain-phase <c>(AD, SR)</c> registers for an exported
    /// <see cref="InstrumentDef"/> by walking its GT2 wavetable for <c>0xF5</c>/<c>0xF6</c>
    /// overrides (following <c>0xF8</c> jumps and stopping at <c>0xFF</c>).
    /// </summary>
    internal static (byte Ad, byte Sr) ResolveEffectiveAdsr(InstrumentDef ins, SongTables tables)
    {
        byte ad = ins.Ad;
        byte sr = ins.Sr;
        if (ins.WtPtr < 1 || ins.WtPtr > tables.WtL.Count)
            return (ad, sr);
        var visited = new HashSet<int>();
        int idx = ins.WtPtr - 1;
        int steps = 0;
        while (idx >= 0 && idx < tables.WtL.Count && steps < 32 && visited.Add(idx))
        {
            steps++;
            byte w = tables.WtL[idx];
            if (w == Gt2Constants.TableEndJump)
                break;
            if (w == 0xF8)
            {
                int target = tables.GetWtJumpTarget(idx + 1);
                if (target <= 0 || target > tables.WtL.Count)
                    break;
                idx = target - 1;
                continue;
            }
            byte n = idx < tables.WtR.Count ? tables.WtR[idx] : (byte)0;
            if (w == 0xF5)
                ad = n;
            else if (w == 0xF6)
                sr = n;
            idx++;
        }
        return (ad, sr);
    }

    private static readonly (double Lo, double Mult)[] SidExpSegments =
    [
        (93.0, 1.0),
        (54.0, 2.0),
        (26.0, 4.0),
        (14.0, 8.0),
        (6.0, 16.0),
        (0.0, 30.0),
    ];

    /// <summary>
    /// Exact MOS 6581/8580 reSID exponential-counter weighted step sum:
    /// (255-93)*1 + (93-54)*2 + (54-26)*4 + (26-14)*8 + (14-6)*16 + (6-0)*30 = 756.
    /// </summary>
    private const double SidExpTotalWeightedSteps = 756.0;

    /// <summary>
    /// Predicts the MOS 6581/8580 hardware ADSR envelope level (in <c>[0, 255]</c>) at gate-off
    /// after <paramref name="gateSec"/> seconds of linear attack and 6-segment LFSR exponential decay.
    /// </summary>
    internal static double EstimateSidEnvelopeLevelAtGateOff(int baseA, int baseD, int baseS, double gateSec)
    {
        if (!double.IsFinite(gateSec) || gateSec <= 0.0)
            return 0.0;

        double attackSec = SidAttackSecTable[Math.Clamp(baseA, 0, 15)];
        if (gateSec < attackSec)
            return 255.0 * (gateSec / Math.Max(attackSec, 1e-6));

        double targetLevel = Math.Clamp(baseS, 0, 15) * 17.0;
        if (baseS >= 15)
            return 255.0;

        double decayDur = gateSec - attackSec;
        double totalDecaySec = Stage3Fx.SidRelSecTable[Math.Clamp(baseD, 0, 15)];
        double remainingSteps = (decayDur / Math.Max(totalDecaySec, 1e-6)) * SidExpTotalWeightedSteps;
        double level = 255.0;

        for (int i = 0; i < SidExpSegments.Length && remainingSteps > 0.0 && level > targetLevel; i++)
        {
            double segLo = Math.Max(SidExpSegments[i].Lo, targetLevel);
            double maxDrop = level - segLo;
            if (maxDrop <= 0.0)
                continue;
            double stepsNeeded = maxDrop * SidExpSegments[i].Mult;
            if (remainingSteps >= stepsNeeded)
            {
                level = segLo;
                remainingSteps -= stepsNeeded;
            }
            else
            {
                level -= remainingSteps / SidExpSegments[i].Mult;
                remainingSteps = 0.0;
            }
        }

        return Math.Max(level, targetLevel);
    }

    /// <summary>
    /// Exact MOS 6581/8580 6-segment LFSR exponential decay time (in seconds) from peak (255)
    /// down to the hardware sustain level (<c>17 * baseS</c>). Returns <c>0</c> for <c>baseS &gt;= 15</c>.
    /// </summary>
    internal static double EstimateSidDecayToSustainSec(int baseD, int baseS)
    {
        int clampedS = Math.Clamp(baseS, 0, 15);
        if (clampedS >= 15)
            return 0.0;
        double targetLevel = clampedS * 17.0;
        double totalDecaySec = Stage3Fx.SidRelSecTable[Math.Clamp(baseD, 0, 15)];
        double level = 255.0;
        double steps = 0.0;
        for (int i = 0; i < SidExpSegments.Length && level > targetLevel; i++)
        {
            double segLo = Math.Max(SidExpSegments[i].Lo, targetLevel);
            double maxDrop = level - segLo;
            if (maxDrop <= 0.0)
                continue;
            steps += maxDrop * SidExpSegments[i].Mult;
            level = segLo;
        }
        return totalDecaySec * (steps / SidExpTotalWeightedSteps);
    }

    /// <summary>
    /// Computes the analytical MOS 6581/8580 early-peak-to-body envelope drop (dB) matching the
    /// SF2 reference definition: loudest 15 ms RMS sub-window in <c>[0..min(0.06s, gate)]</c>
    /// minus body RMS in <c>[0.06s..gate]</c>. Returns <c>0.0</c> for <c>gate &lt;= 0.08s</c> or
    /// slow-attack pads still rising past 60 ms.
    /// </summary>
    internal static double EstimateSidPeak15MsToBodyDropDb(int baseA, int baseD, int baseS, double gateSec)
    {
        if (!double.IsFinite(gateSec) || gateSec <= 0.08)
            return 0.0;

        double WindowRms(double t0, double t1, int steps)
        {
            if (t1 <= t0)
                return 0.0;
            double sumSq = 0.0;
            double dt = (t1 - t0) / steps;
            for (int i = 0; i < steps; i++)
            {
                double t = t0 + (i + 0.5) * dt;
                double lvl = EstimateSidEnvelopeLevelAtGateOff(baseA, baseD, baseS, t);
                sumSq += lvl * lvl;
            }
            return Math.Sqrt(sumSq / steps);
        }

        double earlyLimit = Math.Min(0.06, gateSec);
        double earlyPeakRms = 0.0;
        for (double ws = 0.0; ws < earlyLimit - 0.005; ws += 0.015)
        {
            double we = Math.Min(earlyLimit, ws + 0.015);
            double rms = WindowRms(ws, we, 6);
            if (rms > earlyPeakRms)
                earlyPeakRms = rms;
        }
        double bodyRms = WindowRms(0.06, gateSec, 24);
        if (earlyPeakRms <= 1e-6 || bodyRms <= 1e-6)
            return 0.0;
        return Math.Max(0.0, 20.0 * Math.Log10(earlyPeakRms / bodyRms));
    }

    /// <summary>
    /// Predicts the audible MOS 6581/8580 release-tail duration (in seconds) after a gate of
    /// <paramref name="gateSec"/> seconds, walking the exact 6-segment LFSR exponential divider
    /// down to the final segment boundary (<c>level = 6.0</c>, ≈ -32.5 dB).
    /// </summary>
    internal static double EstimateSidReleaseTailSec(int baseA, int baseD, int baseS, int baseR, double gateSec)
    {
        const double audibleFloor = 6.0;
        double level = EstimateSidEnvelopeLevelAtGateOff(baseA, baseD, baseS, gateSec);
        if (level <= audibleFloor)
            return 0.0;

        double steps = 0.0;
        double hi = 255.0;
        for (int i = 0; i < SidExpSegments.Length && level > audibleFloor; i++)
        {
            double lo = SidExpSegments[i].Lo;
            double segHi = Math.Min(hi, level);
            double segLo = Math.Max(lo, audibleFloor);
            if (segHi > segLo)
                steps += (segHi - segLo) * SidExpSegments[i].Mult;
            hi = lo;
        }

        double totalRelSec = Stage3Fx.SidRelSecTable[Math.Clamp(baseR, 0, 15)];
        return (steps / SidExpTotalWeightedSteps) * totalRelSec;
    }

    /// <summary>
    /// Predicts the MOS 6581/8580 hardware ADSR envelope drop in dB over <paramref name="durationSec"/>
    /// after subtracting attack time, using the exact 6-segment LFSR exponential divider weights
    /// (255→93→54→26→14→6→0, period multipliers 1,2,4,8,16,30) scaled to
    /// <see cref="Stage3Fx.SidRelSecTable"/>[baseD], clamped at sustain level <c>17 * baseS</c>.
    /// </summary>
    internal static double EstimateSidDecayDropDb(int baseA, int baseD, int baseS, double durationSec)
    {
        if (durationSec <= 0.0 || baseS >= 15)
            return 0.0;

        double attackSec = SidAttackSecTable[Math.Clamp(baseA, 0, 15)];
        if (durationSec <= attackSec)
            return 0.0;

        double level = Math.Max(EstimateSidEnvelopeLevelAtGateOff(baseA, baseD, baseS, durationSec), 1.0);
        return Math.Max(0.0, 20.0 * Math.Log10(255.0 / level));
    }

    internal static (int MaxSustain, double MinDropDb) EvaluateTierSustainProfile(SidFontTier tier, double durationSec)
    {
        if (tier.Layers.Count == 0)
            return (0, 0.0);

        int maxS = 0;
        double minDropDb = double.MaxValue;
        for (int li = 0; li < tier.Layers.Count; li++)
        {
            var g = tier.Layers[li].ResolveGenome();
            var (ad, sr) = ResolveEffectiveAdsr(in g);
            int baseA = (ad >> 4) & 0x0F;
            int baseD = ad & 0x0F;
            int baseS = (sr >> 4) & 0x0F;
            if (baseS > maxS)
                maxS = baseS;
            double dropDb = EstimateSidDecayDropDb(baseA, baseD, baseS, durationSec);
            if (dropDb < minDropDb)
                minDropDb = dropDb;
        }
        return (maxS, minDropDb == double.MaxValue ? 0.0 : minDropDb);
    }

    /// <summary>
    /// Returns <see langword="true"/> when a phrase-unified tier decays by at least half-amplitude
    /// (6 dB) more than the note's own higher-sustain resolved tier over <paramref name="durationSec"/>
    /// according to MOS 6581/8580 hardware ADSR physics, <b>without</b> jumping across registers or
    /// incompatible waveform/filter timbres.
    /// </summary>
    internal static bool ShouldPreserveSustainedRawCell(
        SidFontCell chosenCell,
        SidFontTier chosenTier,
        SidFontCell rawCell,
        SidFontTier rawTier,
        double durationSec)
    {
        if (!string.Equals(chosenCell.Register, rawCell.Register, StringComparison.OrdinalIgnoreCase))
            return false;

        if (ComputePatchTimbreDistance(chosenTier, rawTier) > 0.45)
            return false;

        var (chosenMaxS, chosenDropDb) = EvaluateTierSustainProfile(chosenTier, durationSec);
        var (rawMaxS, rawDropDb) = EvaluateTierSustainProfile(rawTier, durationSec);
        if (rawMaxS <= chosenMaxS)
            return false;
        return chosenDropDb - rawDropDb >= 6.0;
    }

    /// <summary>
    /// Selects the lowest-loss already-exported <c>(Cell, Tier)</c> slot in the note's
    /// native register (<paramref name="rawCell"/>.<see cref="SidFontCell.Register"/>) when the
    /// current cross-register smoothed tier degrades its measured <see cref="SidFontTier.CrossEvalMatrix"/>
    /// loss by more than the audible timbre-seam cost <see cref="ComputePatchSeamDistance"/>
    /// (zero new instrument slots, zero magic thresholds).
    /// </summary>
    internal static bool TryPickBetterExistingRegisterSlot(
        SidFontEntry entry,
        SidFontCell chosenCell,
        SidFontTier chosenTier,
        SidFontCell rawCell,
        SidFontTier rawTier,
        IEnumerable<(SidFontCell Cell, SidFontTier Tier)> existingSlots,
        out SidFontCell bestCell,
        out SidFontTier bestTier)
    {
        bestCell = chosenCell;
        bestTier = chosenTier;
        if (string.Equals(chosenCell.Register, rawCell.Register, StringComparison.OrdinalIgnoreCase))
            return false;

        string chosenKey = SidFontCellKey.Format(chosenCell.Register, chosenCell.Duration, chosenCell.VelocityBand, chosenCell.Articulation);
        string rawKey = SidFontCellKey.Format(rawCell.Register, rawCell.Duration, rawCell.VelocityBand, rawCell.Articulation);

        if (!TryGetMeasuredCrossEvalLoss(entry, chosenKey, chosenTier, rawKey, out double currentLoss))
            return false;

        bool found = false;
        double bestMargin = 0.0;
        foreach (var (candCell, candTier) in existingSlots)
        {
            if (ReferenceEquals(candCell, chosenCell) && ReferenceEquals(candTier, chosenTier))
                continue;
            if (!string.Equals(candCell.Register, rawCell.Register, StringComparison.OrdinalIgnoreCase))
                continue;

            string candKey = SidFontCellKey.Format(candCell.Register, candCell.Duration, candCell.VelocityBand, candCell.Articulation);
            if (!TryGetMeasuredCrossEvalLoss(entry, candKey, candTier, rawKey, out double candLoss))
                continue;

            double seamCost = ComputePatchSeamDistance(chosenTier, candTier);
            double margin = currentLoss - (candLoss + seamCost);
            if (margin > bestMargin)
            {
                bestMargin = margin;
                bestCell = candCell;
                bestTier = candTier;
                found = true;
            }
        }
        return found;
    }

    private static bool IsBestTierForCellKey(SidFontEntry entry, string cellKey, SidFontTier tier)
    {
        foreach (var cell in entry.Cells)
        {
            string key = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
            if (!string.Equals(key, cellKey, StringComparison.OrdinalIgnoreCase))
                continue;
            SidFontTier? best = null;
            float bestLoss = float.PositiveInfinity;
            foreach (var t in cell.Tiers)
            {
                if (!float.IsFinite(t.Loss) || t.Loss <= 0f)
                    continue;
                if (t.Loss < bestLoss)
                {
                    bestLoss = t.Loss;
                    best = t;
                }
            }
            return ReferenceEquals(best, tier);
        }
        return false;
    }

    private static bool TryGetMeasuredCrossEvalLoss(
        SidFontEntry entry,
        string sourceKey,
        SidFontTier sourceTier,
        string targetKey,
        out double loss)
    {
        if (string.Equals(sourceKey, targetKey, StringComparison.OrdinalIgnoreCase))
        {
            if (float.IsFinite(sourceTier.Loss) && sourceTier.Loss > 0f)
            {
                loss = sourceTier.Loss;
                return true;
            }
            loss = 0.0;
            return false;
        }
        if (sourceTier.CrossEvalMatrix is not null
            && sourceTier.CrossEvalMatrix.TryGetValue(targetKey, out float tierCross)
            && float.IsFinite(tierCross) && tierCross > 0f)
        {
            loss = tierCross;
            return true;
        }
        if (entry.CrossEvalMatrix is not null
            && IsBestTierForCellKey(entry, sourceKey, sourceTier)
            && entry.CrossEvalMatrix.TryGetValue(sourceKey, out var row)
            && row.TryGetValue(targetKey, out float entryCross)
            && float.IsFinite(entryCross) && entryCross > 0f)
        {
            loss = entryCross;
            return true;
        }
        loss = 0.0;
        return false;
    }

    /// <summary>
    /// Computes patch-to-patch timbre distance excluding ADSR sustain/envelope differences,
    /// isolating waveform family, ring-mod/sync bits, duty-cycle symmetry, filter topology/cutoff/res,
    /// and layer count.
    /// </summary>
    internal static double ComputePatchTimbreDistance(SidFontTier tierA, SidFontTier tierB)
    {
        if (ReferenceEquals(tierA, tierB) || tierA.Layers.Count == 0 || tierB.Layers.Count == 0)
            return 0.0;

        int minLayers = Math.Min(tierA.Layers.Count, tierB.Layers.Count);
        int maxLayers = Math.Max(tierA.Layers.Count, tierB.Layers.Count);
        double dist = minLayers != maxLayers ? 0.70 * (maxLayers - minLayers) : 0.0;
        for (int li = 0; li < minLayers; li++)
        {
            double weight = li == 0 ? 1.0 : 0.45;
            dist += weight * ComputeLayerSeamDistance(tierA.Layers[li], tierB.Layers[li], includeEnvelope: false);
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

        var (_, effSrA) = ResolveEffectiveAdsr(in ga);
        var (_, effSrB) = ResolveEffectiveAdsr(in gb);
        int sA = (effSrA >> 4) & 0x0F;
        int sB = (effSrB >> 4) & 0x0F;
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

    internal static unsafe double ComputeLayerSeamDistance(SidFontLayer a, SidFontLayer b, bool includeEnvelope = true)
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

        if (!includeEnvelope)
            return dist;

        var (effAdA, effSrA) = ResolveEffectiveAdsr(in ga);
        var (effAdB, effSrB) = ResolveEffectiveAdsr(in gb);
        int sA = (effSrA >> 4) & 0x0F;
        int sB = (effSrB >> 4) & 0x0F;
        dist += 0.30 * (Math.Abs(sA - sB) / 15.0);
        // Smooth decaying-pluck (s == 0) vs. sustaining-tone (s > 0) mismatch
        if ((sA == 0) != (sB == 0))
        {
            int sNonZero = sA > 0 ? sA : sB;
            int dZero = sA == 0 ? (effAdA & 0x0F) : (effAdB & 0x0F);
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

    /// <summary>
    /// Returns <c>true</c> if the wavetable referenced by <paramref name="wtPtr"/> emits any
    /// broadband SID noise waveform (<c>0x80..0xDF</c> in GT2 wavetables, excluding escaped control bytes <c>0xE0..0xEF</c>).
    /// Cycle-safe across <c>0xF8</c> jumps and stops at <c>0xFF</c>.
    /// </summary>
    internal static bool HasNoiseWaveform(SongTables tables, int wtPtr)
    {
        if (wtPtr < 1 || wtPtr > tables.WtL.Count)
            return false;
        var visited = new HashSet<int>();
        int idx = wtPtr - 1;
        int steps = 0;
        while (idx >= 0 && idx < tables.WtL.Count && steps < 32 && visited.Add(idx))
        {
            steps++;
            byte w = tables.WtL[idx];
            if (w == Gt2Constants.TableEndJump)
                break;
            if (w == 0xF8)
            {
                int target = tables.GetWtJumpTarget(idx + 1);
                if (target <= 0 || target > tables.WtL.Count)
                    break;
                idx = target - 1;
                continue;
            }
            if (w >= Gt2Constants.WaveNoise && w < 0xE0)
                return true;
            if (w == 0xF7 && idx < tables.WtR.Count)
            {
                byte nw = tables.WtR[idx];
                if (nw != Gt2Constants.TableEndJump && (nw & Gt2Constants.WaveNoise) != 0)
                    return true;
            }
            idx++;
        }
        return false;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="g"/> emits any broadband SID noise waveform
    /// (<c>0x80..0x8F</c>) in its initial wave or wavetable sequence.
    /// </summary>
    internal static unsafe bool HasNoiseWaveform(in NativeSidGenome g)
    {
        if (g.FirstWave != Gt2Constants.TableEndJump && (g.FirstWave & Gt2Constants.WaveNoise) != 0)
            return true;
        int len = Math.Clamp((int)g.WtLen, 0, 16);
        for (int i = 0; i < len; i++)
        {
            byte w = g.WtWave[i];
            if (w >= Gt2Constants.WaveNoise && w < 0xE0)
                return true;
            if (w == 0xF7 && g.WtNote[i] != Gt2Constants.TableEndJump && (g.WtNote[i] & Gt2Constants.WaveNoise) != 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Continuous, physically grounded sensitivity multiplier reflecting how severely a voice/layer
    /// degrades if deprived of its SID hardware filter (bypassed to raw spectrum or shifted in cutoff/mode).
    /// Broadband noise (<c>0x80</c>), band-pass/high-pass topologies, low-cutoff LP, and high resonance Q
    /// naturally carry higher deprivation cost than a mild open low-pass tonal voice.
    /// </summary>
    internal static double ComputeLayerFilterSensitivity(
        bool hasNoiseWaveform,
        byte filtMode,
        int filtCutoff,
        byte filtRes,
        bool is6581)
    {
        byte modeBits = (byte)(filtMode & 0x70);
        if (modeBits == 0 || filtCutoff < 0)
            return 0.0;
        byte mode = (byte)(modeBits | 0x80);

        double sens = 1.0;
        if (mode is Gt2Constants.FilterBp or Gt2Constants.FilterHp or (Gt2Constants.FilterBp | Gt2Constants.FilterHp))
        {
            sens += 0.45;
        }
        else if (mode is Gt2Constants.FilterLpBp or Gt2Constants.FilterLpHp or (Gt2Constants.FilterLp | Gt2Constants.FilterBp | Gt2Constants.FilterHp))
        {
            sens += 0.25;
        }
        else if (mode == Gt2Constants.FilterLp)
        {
            double fcHz = CutoffByteToHzExact(filtCutoff, is6581);
            double octBelowTop = Math.Clamp(Math.Log2(10000.0 / Math.Max(40.0, fcHz)), 0.0, 6.0);
            sens += 0.08 * octBelowTop;
        }

        sens += 0.04 * (filtRes & 0x0F);
        if (hasNoiseWaveform)
            sens *= 1.75;

        return sens;
    }

    private static double SanitizeLoss(float loss) =>
        float.IsFinite(loss) && loss >= 0f ? loss : 10.0;
}
