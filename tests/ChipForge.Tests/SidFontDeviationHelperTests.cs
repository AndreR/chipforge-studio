using ChipForge.Core.SidFont;

namespace ChipForge.Tests;

public sealed class SidFontDeviationHelperTests
{
    private static SidFontCell MakeCell(string reg, string dur, params float[] tierLosses)
    {
        return new SidFontCell
        {
            Register = reg,
            Duration = dur,
            VelocityBand = "mid",
            Articulation = "retrigger",
            Tiers = tierLosses
                .Select((loss, idx) => new SidFontTier
                {
                    Kind = idx == 0 ? SidFontTierKinds.Dry1v : SidFontTierKinds.Filtered1v,
                    Voices = 1,
                    Chips = ["8580"],
                    Loss = loss,
                    Layers = [new SidFontLayer { Chip = "8580" }],
                })
                .ToList(),
        };
    }

    [Fact]
    public void ComputeEntryMedianLoss_HandlesEmptyNonFiniteOddAndEvenCounts()
    {
        var empty = new SidFontEntry { Id = "gm:000", Name = "Empty", Category = "Piano" };
        Assert.Null(SidFontDeviationHelper.ComputeEntryMedianLoss(empty));

        var onlyInvalid = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Invalid",
            Category = "Piano",
            Cells =
            [
                MakeCell("mid", "short"),
                MakeCell("mid", "long", float.NaN, float.PositiveInfinity),
            ],
        };
        Assert.Null(SidFontDeviationHelper.ComputeEntryMedianLoss(onlyInvalid));

        // Odd count (3 valid cells): picks min tier loss per cell -> [0.20, 0.50, 0.90] => median 0.50.
        var oddEntry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Odd",
            Category = "Piano",
            Cells =
            [
                MakeCell("low", "short", 0.90f, 1.20f),
                MakeCell("mid", "short", 0.35f, 0.20f),
                MakeCell("high", "short", 0.50f),
                MakeCell("high", "long", float.NaN),
            ],
        };
        float? oddMedian = SidFontDeviationHelper.ComputeEntryMedianLoss(oddEntry);
        Assert.NotNull(oddMedian);
        Assert.Equal(0.50f, oddMedian!.Value, 4);

        // Even count (4 valid cells): [0.10, 0.30, 0.70, 1.00] => median 0.50.
        var evenEntry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "Even",
            Category = "Piano",
            Cells =
            [
                MakeCell("low", "short", 1.00f),
                MakeCell("mid", "short", 0.10f),
                MakeCell("high", "short", 0.70f),
                MakeCell("low", "long", 0.30f),
            ],
        };
        float? evenMedian = SidFontDeviationHelper.ComputeEntryMedianLoss(evenEntry);
        Assert.NotNull(evenMedian);
        Assert.Equal(0.50f, evenMedian!.Value, 4);
    }

    [Fact]
    public void ComputeAliasDeviation_UsesDeltaLossOrFallsBackToEvalMinusTargetBest()
    {
        var targetCell = MakeCell("mid", "short", 0.60f, 0.25f);
        var entry = new SidFontEntry
        {
            Id = "gm:000",
            Name = "AliasTest",
            Category = "Piano",
            Cells = [targetCell],
        };

        Assert.Equal(0f, SidFontDeviationHelper.ComputeAliasDeviation(entry, null));

        // Explicit DeltaLoss (positive and clamped negative)
        var posAlias = new SidFontCellAlias
        {
            Target = "mid/short/mid/retrigger",
            DeltaLoss = 0.42f,
            EvalLoss = 0.99f,
        };
        Assert.Equal(0.42f, SidFontDeviationHelper.ComputeAliasDeviation(entry, posAlias), 4);

        var negAlias = new SidFontCellAlias
        {
            Target = "mid/short/mid/retrigger",
            DeltaLoss = -0.15f,
        };
        Assert.Equal(0f, SidFontDeviationHelper.ComputeAliasDeviation(entry, negAlias), 4);

        // Fallback to EvalLoss - targetBest (case-insensitive target key)
        var evalAlias = new SidFontCellAlias
        {
            Target = "MID/SHORT/MID/RETRIGGER",
            DeltaLoss = float.NaN,
            EvalLoss = 0.80f,
        };
        Assert.Equal(0.55f, SidFontDeviationHelper.ComputeAliasDeviation(entry, evalAlias), 4);

        // Missing target cell returns 0
        var missingTarget = new SidFontCellAlias
        {
            Target = "high/long/mid/retrigger",
            EvalLoss = 0.90f,
        };
        Assert.Equal(0f, SidFontDeviationHelper.ComputeAliasDeviation(entry, missingTarget), 4);
    }

    [Fact]
    public void ComputeOutlierDeviation_CombinesMedianDeltaAndCrossEvalMatrixDiscrepancy()
    {
        var cellLow = MakeCell("low", "short", 0.20f);
        var cellMid = MakeCell("mid", "short", 0.30f);
        var cellOutlier = MakeCell("high", "short", 0.85f);

        var entry = new SidFontEntry
        {
            Id = "gm:040",
            Name = "Violin",
            Category = "Strings",
            Cells = [cellLow, cellMid, cellOutlier],
            CrossEvalMatrix = new Dictionary<string, Dictionary<string, float>>(StringComparer.OrdinalIgnoreCase)
            {
                ["high/short/mid/retrigger"] = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
                {
                    ["high/short/mid/retrigger"] = 0.10f, // self-key must be ignored
                },
                ["mid/short/mid/retrigger"] = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
                {
                    ["high/short/mid/retrigger"] = 0.15f, // sibling cross loss = 0.15 -> delta 0.85 - 0.15 = 0.70
                },
            },
        };

        Assert.Equal(0f, SidFontDeviationHelper.ComputeOutlierDeviation(entry, null));
        Assert.Equal(0f, SidFontDeviationHelper.ComputeOutlierDeviation(entry, MakeCell("low", "long")));
        Assert.Equal(0f, SidFontDeviationHelper.ComputeOutlierDeviation(entry, MakeCell("low", "long", float.NaN)));

        // Median is 0.30, so medianDelta = 0.85 - 0.30 = 0.55; matrixDelta = 0.85 - 0.15 = 0.70 => max = 0.70.
        float dev = SidFontDeviationHelper.ComputeOutlierDeviation(entry, cellOutlier);
        Assert.Equal(0.70f, dev, 4);

        // Cell below median (0.20 <= 0.30) with no matrix entry has 0 outlier deviation.
        Assert.Equal(0f, SidFontDeviationHelper.ComputeOutlierDeviation(entry, cellLow), 4);
    }

    [Fact]
    public void ComputeCrossMatrixForTarget_And_ComputeCellDeviation_SelectMetricsAndMissingCells()
    {
        var cellA = MakeCell("low", "short", 0.20f);
        var tierCross = new SidFontTier
        {
            Kind = SidFontTierKinds.Dry1v,
            Voices = 1,
            Chips = ["8580"],
            Loss = 0.40f,
            Layers = [new SidFontLayer { Chip = "8580" }],
            CrossEvalMatrix = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
            {
                ["mid/short/mid/retrigger"] = 0.40f,
                ["high/long/mid/retrigger"] = 0.95f,
            },
        };
        var cellB = new SidFontCell
        {
            Register = "mid",
            Duration = "short",
            VelocityBand = "mid",
            Articulation = "retrigger",
            Tiers = [tierCross],
        };

        var entry = new SidFontEntry
        {
            Id = "gm:073",
            Name = "Flute",
            Category = "Pipe",
            Cells = [cellA, cellB],
        };

        // Missing target key returns (null, 0f)
        var (noneLoss, noneDelta) = SidFontDeviationHelper.ComputeCrossMatrixForTarget(entry, "low/long/mid/retrigger");
        Assert.Null(noneLoss);
        Assert.Equal(0f, noneDelta);

        // Present target key returns bestCross = 0.95 and delta over median (0.30) = 0.65
        var (bestLoss, crossDelta) = SidFontDeviationHelper.ComputeCrossMatrixForTarget(entry, "high/long/mid/retrigger");
        Assert.NotNull(bestLoss);
        Assert.Equal(0.95f, bestLoss!.Value, 4);
        Assert.Equal(0.65f, crossDelta, 4);

        var alias = new SidFontCellAlias
        {
            Target = "mid/short/mid/retrigger",
            DeltaLoss = 0.12f,
        };

        // When cell is null and targetCellKey is given, outlier metric picks up crossDelta (0.65).
        Assert.Equal(0.65f, SidFontDeviationHelper.ComputeCellDeviation(entry, null, alias, SidFontDeviationHelper.MetricMax, targetCellKey: "high/long/mid/retrigger"), 4);
        Assert.Equal(0.12f, SidFontDeviationHelper.ComputeCellDeviation(entry, null, alias, SidFontDeviationHelper.MetricAliasOnly, targetCellKey: "high/long/mid/retrigger"), 4);
        Assert.Equal(0.65f, SidFontDeviationHelper.ComputeCellDeviation(entry, null, alias, SidFontDeviationHelper.MetricOutlierOnly, targetCellKey: "high/long/mid/retrigger"), 4);
    }
}
