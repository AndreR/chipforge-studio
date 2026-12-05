namespace ChipForge.Core.SidFont;

/// <summary>
/// Computes per-cell deviation metrics within a <see cref="SidFontEntry"/> for targeted
/// deviation filtering (Δ &gt; threshold) and adaptive Auto-Trainer prioritization.
/// </summary>
public static class SidFontDeviationHelper
{
    /// <summary>Metric selector: 0 = Max(Alias, Outlier), 1 = Alias Δ only, 2 = Outlier Δ only.</summary>
    public const int MetricMax = 0;
    public const int MetricAliasOnly = 1;
    public const int MetricOutlierOnly = 2;

    public static float? ComputeEntryMedianLoss(SidFontEntry entry)
    {
        if (entry.Cells.Count == 0)
            return null;

        var losses = new List<float>(entry.Cells.Count);
        foreach (var c in entry.Cells)
        {
            if (c.Tiers.Count == 0)
                continue;
            float best = c.Tiers.Min(t => t.Loss);
            if (float.IsFinite(best))
                losses.Add(best);
        }

        if (losses.Count == 0)
            return null;

        losses.Sort();
        int mid = losses.Count / 2;
        return (losses.Count & 1) == 1
            ? losses[mid]
            : 0.5f * (losses[mid - 1] + losses[mid]);
    }

    public static float ComputeAliasDeviation(SidFontEntry entry, SidFontCellAlias? alias)
    {
        if (alias is null)
            return 0f;

        if (alias.DeltaLoss is { } dl && float.IsFinite(dl))
            return Math.Max(0f, dl);

        if (alias.EvalLoss is { } eval && float.IsFinite(eval))
        {
            SidFontCell? targetCell = entry.Cells.FirstOrDefault(c =>
                string.Equals(
                    SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation),
                    alias.Target,
                    StringComparison.OrdinalIgnoreCase)
                && c.Tiers.Count > 0);
            if (targetCell is not null)
            {
                float targetBest = targetCell.Tiers.Min(t => t.Loss);
                if (float.IsFinite(targetBest))
                    return Math.Max(0f, eval - targetBest);
            }
        }

        return 0f;
    }

    public static float ComputeOutlierDeviation(SidFontEntry entry, SidFontCell? cell, float? entryMedian = null)
    {
        if (cell is null || cell.Tiers.Count == 0)
            return 0f;

        float best = cell.Tiers.Min(t => t.Loss);
        if (!float.IsFinite(best))
            return 0f;

        float? median = entryMedian ?? ComputeEntryMedianLoss(entry);
        float medianDelta = median.HasValue ? Math.Max(0f, best - median.Value) : 0f;

        // Also check CrossEvalMatrix discrepancy if available: if an anchor/sibling cell
        // approximates this cell much better or worse, surface the divergence.
        float matrixDelta = 0f;
        string cellKey = SidFontCellKey.Format(cell.Register, cell.Duration, cell.VelocityBand, cell.Articulation);
        if (entry.CrossEvalMatrix is { Count: > 0 } cem)
        {
            float bestCross = float.PositiveInfinity;
            foreach (var kv in cem)
            {
                if (string.Equals(kv.Key, cellKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kv.Value.TryGetValue(cellKey, out float crossLoss) && float.IsFinite(crossLoss))
                    bestCross = Math.Min(bestCross, crossLoss);
            }
            if (float.IsFinite(bestCross))
                matrixDelta = Math.Max(0f, best - bestCross);
        }

        return Math.Max(medianDelta, matrixDelta);
    }

    /// <summary>
    /// Computes how strongly <paramref name="targetCellKey"/> deviates in <c>CrossEvalMatrix</c>
    /// when no native cell exists yet (e.g. a missing or aliased cell). Returns both the best
    /// cross-approximation loss across existing cells and its delta above the entry median/self-loss.
    /// </summary>
    public static (float? BestCrossLoss, float CrossDelta) ComputeCrossMatrixForTarget(
        SidFontEntry entry,
        string targetCellKey,
        float? entryMedian = null)
    {
        float bestCross = float.PositiveInfinity;
        float bestDelta = 0f;

        if (entry.CrossEvalMatrix is { Count: > 0 } cem)
        {
            foreach (var kv in cem)
            {
                if (kv.Value.TryGetValue(targetCellKey, out float crossLoss) && float.IsFinite(crossLoss))
                {
                    if (crossLoss < bestCross)
                        bestCross = crossLoss;
                    if (kv.Value.TryGetValue(kv.Key, out float selfLoss) && float.IsFinite(selfLoss))
                        bestDelta = Math.Max(bestDelta, crossLoss - selfLoss);
                }
            }
        }

        foreach (var c in entry.Cells)
        {
            string srcKey = SidFontCellKey.Format(c.Register, c.Duration, c.VelocityBand, c.Articulation);
            SidFontTier? bt = c.Tiers.OrderBy(t => t.Loss).FirstOrDefault();
            if (bt?.CrossEvalMatrix is { Count: > 0 } tCem
                && tCem.TryGetValue(targetCellKey, out float tLoss)
                && float.IsFinite(tLoss))
            {
                if (tLoss < bestCross)
                    bestCross = tLoss;
                float selfLoss = tCem.TryGetValue(srcKey, out float sl) && float.IsFinite(sl) ? sl : bt.Loss;
                if (float.IsFinite(selfLoss))
                    bestDelta = Math.Max(bestDelta, tLoss - selfLoss);
            }
        }

        if (!float.IsFinite(bestCross))
            return (null, 0f);

        float? med = entryMedian ?? ComputeEntryMedianLoss(entry);
        float medDelta = med.HasValue ? Math.Max(0f, bestCross - med.Value) : bestDelta;
        return (bestCross, Math.Max(medDelta, 0f));
    }

    public static float ComputeCellDeviation(
        SidFontEntry entry,
        SidFontCell? cell,
        SidFontCellAlias? alias,
        int metric = MetricMax,
        float? entryMedian = null,
        string? targetCellKey = null)
    {
        float aliasDelta = ComputeAliasDeviation(entry, alias);
        float outlierDelta = ComputeOutlierDeviation(entry, cell, entryMedian);

        if (cell is null && !string.IsNullOrWhiteSpace(targetCellKey))
        {
            var (_, crossDelta) = ComputeCrossMatrixForTarget(entry, targetCellKey, entryMedian);
            outlierDelta = Math.Max(outlierDelta, crossDelta);
        }

        return metric switch
        {
            MetricAliasOnly => aliasDelta,
            MetricOutlierOnly => outlierDelta,
            _ => Math.Max(aliasDelta, outlierDelta),
        };
    }
}
