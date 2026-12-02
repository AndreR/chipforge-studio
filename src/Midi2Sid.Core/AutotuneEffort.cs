namespace Midi2Sid.Core;

public enum AutotuneEffort
{
    Fast,
    Normal,
    Thorough,
    Exhaustive,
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
        return new(Iterations: 400, Options: opts, SampleRateHint: 22050);
    }

    public static AutotuneEffortConfig Thorough()
    {
        var opts = NativeSearchOptions.CreateDefault();
        opts.MaxWtRows = 8;
        opts.AllowWtLoop = 1;
        opts.AllowNoiseChiffCrisp = 1;
        opts.EnableCmdSetadSetsr = 1;
        // Portamento (0xF1/0xF2) stays disabled: renderer semantics do not match GT2 STBL/one-shot behavior.
        opts.EnableCmdPorta = 0;
        opts.EnableWaveAlternation = 1;
        opts.WildcardPct = 15;
        opts.Population = 16;
        opts.Restarts = 4;
        opts.ParallelRestarts = 1;
        opts.SweepCountsInBudget = 0;
        opts.EnableOnsetAlign = 1;
        opts.EnableAnalyticalSeeds = 1;
        opts.EnableCoordPolish = 1;
        // resid_fp boxcar decimation has ~3.5 dB HF rolloff divergence at 32/48 kHz vs 22050 Hz until Phase 3 adds
        // anti-aliased decimation; keep Thorough/Exhaustive at 22050 Hz for loss-calibration consistency and ~2.5x speed.
        return new(Iterations: 1200, Options: opts, SampleRateHint: 22050);
    }

    public static AutotuneEffortConfig Exhaustive()
    {
        var opts = NativeSearchOptions.CreateDefault();
        opts.MaxWtRows = 16;
        opts.AllowWtLoop = 1;
        opts.AllowNoiseChiffCrisp = 1;
        opts.EnableCmdSetadSetsr = 1;
        // Portamento (0xF1/0xF2) stays disabled: renderer semantics do not match GT2 STBL/one-shot behavior.
        opts.EnableCmdPorta = 0;
        opts.EnableWaveAlternation = 1;
        opts.WildcardPct = 20;
        opts.Population = 16;
        opts.Restarts = 6;
        opts.ParallelRestarts = 1;
        opts.SweepCountsInBudget = 0;
        opts.EnableOnsetAlign = 1;
        opts.EnableAnalyticalSeeds = 1;
        opts.EnableCoordPolish = 1;
        // See Thorough(): keep SampleRateHint at 22050 Hz until Phase 3 anti-aliased decimation.
        return new(Iterations: 4000, Options: opts, SampleRateHint: 22050);
    }

    public static AutotuneEffort Parse(string name) => name.Trim().ToLowerInvariant() switch
    {
        "fast" => AutotuneEffort.Fast,
        "normal" => AutotuneEffort.Normal,
        "thorough" => AutotuneEffort.Thorough,
        "exhaustive" => AutotuneEffort.Exhaustive,
        _ => throw new ArgumentException($"Invalid effort preset '{name}'. Expected fast|normal|thorough|exhaustive."),
    };
}
