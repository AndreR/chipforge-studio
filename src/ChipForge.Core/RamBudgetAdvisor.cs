namespace ChipForge.Core;

public enum RamSuggestionAction
{
    ReduceStrophesTo2,
    DisableStrophes,
    DisableReverb,
    DisableAccompaniment,
    SetPatternLen32
}

public sealed record RamBudgetSuggestion(
    string Title,
    string EstimatedSavings,
    RamSuggestionAction Action);

public static class RamBudgetAdvisor
{
    public static List<RamBudgetSuggestion> Analyze(ConversionOptions opts, int relocatedBytes)
    {
        if (opts.MaxRamBytes is not { } limit || limit <= 0 || relocatedBytes <= limit)
            return [];

        int excess = relocatedBytes - limit;
        var list = new List<RamBudgetSuggestion>();

        if (opts.Strophes is null or >= 3)
        {
            list.Add(new RamBudgetSuggestion(
                $"Reduce strophes to 2 (over budget by {excess} B)",
                "~400–900 B",
                RamSuggestionAction.ReduceStrophesTo2));
        }

        if (opts.Strophes != 1)
        {
            list.Add(new RamBudgetSuggestion(
                "Disable strophe expansion (1 strophe)",
                "~600–1400 B",
                RamSuggestionAction.DisableStrophes));
        }

        if (opts.Reverb != false)
        {
            list.Add(new RamBudgetSuggestion(
                "Disable echo/reverb tail events",
                "~200–500 B",
                RamSuggestionAction.DisableReverb));
        }

        if (opts.Accompany != AccompanimentMode.Off)
        {
            list.Add(new RamBudgetSuggestion(
                "Disable generated accompaniment",
                "~350–1000 B",
                RamSuggestionAction.DisableAccompaniment));
        }

        if (opts.PatternLen is null or > 32)
        {
            list.Add(new RamBudgetSuggestion(
                "Limit pattern length to 32 rows",
                "~150–400 B",
                RamSuggestionAction.SetPatternLen32));
        }

        return list;
    }

    public static (bool Success, ConversionOptions FittedOptions, ConversionResult? Result) TryAutoFit(
        ConversionOptions baseOpts,
        Action<string> log,
        IAutotuneHook? autotuneHook = null)
    {
        if (baseOpts.MaxRamBytes is not { } limit || limit <= 0)
            return (false, baseOpts, null);

        var candidates = new List<(string Label, Action<ConversionOptions> Mutate)>
        {
            ("PatternLen = 32", o => o.PatternLen = 32),
            ("Reverb = Off", o => o.Reverb = false),
            ("Strophes = 2", o => o.Strophes = 2),
            ("Strophes = 1 (Off)", o => o.Strophes = 1),
            ("Accompany = Off", o => o.Accompany = AccompanimentMode.Off),
        };

        var current = baseOpts.DeepClone();
        var pipeline = new ConversionPipeline(autotuneHook: autotuneHook);
        foreach (var (label, mutate) in candidates)
        {
            mutate(current);
            log($"[Auto-Fit] Trying: {label} (target <= {limit} B)...");
            try
            {
                var res = pipeline.Convert(current, log);
                if (res.RelocatedBytes > 0 && res.RelocatedBytes <= limit)
                {
                    log($"[Auto-Fit] Success! Relocated {res.RelocatedBytes} B <= {limit} B.");
                    return (true, current, res);
                }
            }
            catch (Exception ex) when (ex.Message.Contains("max-ram-bytes", StringComparison.OrdinalIgnoreCase))
            {
                // Keep tightening
            }
        }
        return (false, current, null);
    }
}
