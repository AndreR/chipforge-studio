namespace ChipForge.Core;

public enum AutotuneEffort
{
    Fast,
    Normal,
    Thorough,
    Exhaustive,
    Draft,
    Studio,
    Master,
}

public readonly record struct AutotuneEffortConfig(
    uint Iterations,
    NativeSearchOptions Options,
    uint SampleRateHint);

public static class SearchOptionsPresets
{
    public static AutotuneEffortConfig Get(AutotuneEffort effort) => effort switch
    {
        AutotuneEffort.Fast => Fast(),
        AutotuneEffort.Normal => Normal(),
        AutotuneEffort.Thorough => Thorough(),
        AutotuneEffort.Exhaustive => Exhaustive(),
        AutotuneEffort.Draft => Draft(),
        AutotuneEffort.Studio => Studio(),
        AutotuneEffort.Master => Master(),
        _ => throw new ArgumentOutOfRangeException(nameof(effort), effort, "Unknown autotune effort preset."),
    };

    public static AutotuneEffortConfig Fast() => new(
        Iterations: 140,
        Options: NativeSearchOptions.CreateDefault(),
        SampleRateHint: 22050);

    public static AutotuneEffortConfig Normal()
    {
        var opts = NativeSearchOptions.CreateDefault();
        opts.MaxWtRows = 5;
        opts.AllowNoiseChiffCrisp = 1;
        opts.WildcardPct = 10;
        opts.Population = 8;
        opts.SweepCountsInBudget = 0;
        opts.EnableOnsetAlign = 1;
        opts.EnableAnalyticalSeeds = 1;
        opts.EnableCoordPolish = 1;
        opts.EnableAaDecimation = 1;
        opts.Enable48kPolish = 0;
        return new(Iterations: 400, Options: opts, SampleRateHint: 22050);
    }

    public static AutotuneEffortConfig Thorough()
    {
        var opts = NativeSearchOptions.CreateDefault();
        opts.MaxWtRows = 8;
        opts.AllowWtLoop = 1;
        opts.AllowNoiseChiffCrisp = 1;
        opts.EnableCmdSetadSetsr = 1;
        opts.EnableCmdPorta = 1;
        opts.EnableWaveAlternation = 1;
        opts.WildcardPct = 15;
        opts.Population = 16;
        opts.Restarts = 4;
        opts.ParallelRestarts = 1;
        opts.SweepCountsInBudget = 0;
        opts.EnableOnsetAlign = 1;
        opts.EnableAnalyticalSeeds = 1;
        opts.EnableCoordPolish = 1;
        opts.EnableAaDecimation = 1;
        opts.Enable48kPolish = 1;
        return new(Iterations: 1200, Options: opts, SampleRateHint: 48000);
    }

    public static AutotuneEffortConfig Exhaustive()
    {
        var opts = NativeSearchOptions.CreateDefault();
        opts.MaxWtRows = 16;
        opts.AllowWtLoop = 1;
        opts.AllowNoiseChiffCrisp = 1;
        opts.EnableCmdSetadSetsr = 1;
        opts.EnableCmdPorta = 1;
        opts.EnableWaveAlternation = 1;
        opts.WildcardPct = 20;
        opts.Population = 16;
        opts.Restarts = 6;
        opts.ParallelRestarts = 1;
        opts.SweepCountsInBudget = 0;
        opts.EnableOnsetAlign = 1;
        opts.EnableAnalyticalSeeds = 1;
        opts.EnableCoordPolish = 1;
        opts.EnableAaDecimation = 1;
        opts.Enable48kPolish = 1;
        return new(Iterations: 4000, Options: opts, SampleRateHint: 48000);
    }

    public static AutotuneEffortConfig Draft()
    {
        var opts = NativeSearchOptions.CreateDefault();
        opts.MaxWtRows = 5;
        opts.AllowNoiseChiffCrisp = 1;
        opts.WildcardPct = 10;
        opts.Population = 8;
        opts.Restarts = 2;
        opts.ParallelRestarts = 1;
        opts.SweepCountsInBudget = 0;
        opts.EnableOnsetAlign = 1;
        opts.EnableAnalyticalSeeds = 1;
        opts.EnableCoordPolish = 1;
        opts.EnableAaDecimation = 1;
        opts.Enable48kPolish = 1;
        return new(Iterations: 200, Options: opts, SampleRateHint: 48000);
    }

    public static AutotuneEffortConfig Studio()
    {
        var opts = NativeSearchOptions.CreateDefault();
        opts.MaxWtRows = 8;
        opts.AllowWtLoop = 1;
        opts.AllowNoiseChiffCrisp = 1;
        opts.EnableCmdSetadSetsr = 1;
        opts.EnableCmdPorta = 1;
        opts.EnableWaveAlternation = 1;
        opts.WildcardPct = 15;
        opts.Population = 16;
        opts.Restarts = 4;
        opts.ParallelRestarts = 1;
        opts.SweepCountsInBudget = 0;
        opts.EnableOnsetAlign = 1;
        opts.EnableAnalyticalSeeds = 1;
        opts.EnableCoordPolish = 1;
        opts.EnableAaDecimation = 1;
        opts.Enable48kPolish = 1;
        return new(Iterations: 900, Options: opts, SampleRateHint: 48000);
    }

    public static AutotuneEffortConfig Master() => Exhaustive();

    public static AutotuneEffort Parse(string name) => name.Trim().ToLowerInvariant() switch
    {
        "fast" => AutotuneEffort.Fast,
        "normal" => AutotuneEffort.Normal,
        "thorough" => AutotuneEffort.Thorough,
        "exhaustive" => AutotuneEffort.Exhaustive,
        "draft" => AutotuneEffort.Draft,
        "studio" => AutotuneEffort.Studio,
        "master" => AutotuneEffort.Master,
        _ => throw new ArgumentException($"Invalid effort preset '{name}'. Expected draft|studio|master|fast|normal|thorough|exhaustive."),
    };
}
