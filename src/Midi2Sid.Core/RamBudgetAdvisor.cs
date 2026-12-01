namespace Midi2Sid.Core;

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
}
