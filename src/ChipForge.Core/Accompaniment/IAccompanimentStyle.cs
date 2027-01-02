namespace ChipForge.Core.Accompaniment;

/// <summary>
/// Musical context passed to any <see cref="IAccompanimentStyle"/> implementation.
/// </summary>
public sealed class AccompanimentContext
{
    public required List<QuantizedEvent> Events { get; init; }
    public required int TotalRows { get; init; }
    public required int Division { get; init; }
    public required int Grid { get; init; }
    public required string MidiPath { get; init; }
    public required MidiMetadata Metadata { get; init; }
    public required int NumSids { get; init; }
    public required bool Force { get; init; }

    // Extracted meter & modal analysis
    public int BarRows { get; init; } = 16;
    public int BeatRows { get; init; } = 4;
    public int TsNum { get; init; } = 4;
    public int TsDen { get; init; } = 4;
    public bool IsCompoundTriple { get; init; }
    public string DetectedMode { get; init; } = "dorian";
    public int FinalisPitchClass { get; init; }
    public ArpeggioPolicy ArpeggioPolicy { get; init; } = ArpeggioPolicy.Auto;
    public double SecPerRow { get; init; }
    public int Multispeed { get; init; } = 1;
}

public sealed class AccompanimentResult
{
    public required List<QuantizedEvent> Events { get; init; }
    public required string ResolvedStyleId { get; init; }
    public int TotalRows { get; init; }
    public int? StropheStride { get; init; }
}

/// <summary>
/// Pluggable accompaniment generator contract.
/// Implement this interface and register it with <see cref="IAccompanimentStyleRegistry"/>
/// to add new accompaniment styles without modifying the core allocator or pipeline.
/// </summary>
public interface IAccompanimentStyle
{
    string Id { get; }
    string DisplayName { get; }
    string Description { get; }

    /// <summary>
    /// Suitability score [0.0 .. 1.0] when style="auto" is selected.
    /// Higher wins. Styles that should never be auto-selected return 0.0.
    /// </summary>
    double ScoreSuitability(AccompanimentContext context);

    /// <summary>
    /// Generates accompaniment events (and optionally returns modified/augmented event list).
    /// </summary>
    AccompanimentResult Generate(AccompanimentContext context);
}

public interface IAccompanimentStyleRegistry
{
    IReadOnlyList<IAccompanimentStyle> Styles { get; }
    void Register(IAccompanimentStyle style);
    IAccompanimentStyle? Find(string styleId);
    IAccompanimentStyle Resolve(string requestedStyleId, AccompanimentContext context);
}

public sealed class AccompanimentStyleRegistry : IAccompanimentStyleRegistry
{
    private readonly List<IAccompanimentStyle> _styles = [];

    public IReadOnlyList<IAccompanimentStyle> Styles => _styles;

    public void Register(IAccompanimentStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        var idx = _styles.FindIndex(s => string.Equals(s.Id, style.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            _styles[idx] = style;
        else
            _styles.Add(style);
    }

    public IAccompanimentStyle? Find(string styleId) =>
        _styles.FirstOrDefault(s => string.Equals(s.Id, styleId, StringComparison.OrdinalIgnoreCase));

    public IAccompanimentStyle Resolve(string requestedStyleId, AccompanimentContext context)
    {
        var key = (requestedStyleId ?? "auto").Trim().ToLowerInvariant();
        if (key != "auto")
        {
            return Find(key) ?? throw new ArgumentException($"Unknown accompaniment style '{requestedStyleId}'.", nameof(requestedStyleId));
        }

        IAccompanimentStyle? best = null;
        double bestScore = -1.0;
        foreach (var style in _styles)
        {
            double score = style.ScoreSuitability(context);
            if (score > bestScore)
            {
                bestScore = score;
                best = style;
            }
        }
        return best ?? new PassthroughStyle();
    }

    public static AccompanimentStyleRegistry CreateDefault()
    {
        var reg = new AccompanimentStyleRegistry();
        reg.Register(new PassthroughStyle());
        reg.Register(new BordunStyle());
        reg.Register(new DiscantusStyle());
        reg.Register(new EstampieStyle());
        reg.Register(new OrganumStyle());
        reg.Register(new ArpeggioStyle());
        return reg;
    }
}

public sealed class PassthroughStyle : IAccompanimentStyle
{
    public string Id => "none";
    public string DisplayName => "None (Original MIDI only)";
    public string Description => "Leaves the quantized MIDI events untouched without adding accompaniment voices.";

    public double ScoreSuitability(AccompanimentContext context) => 0.0;

    public AccompanimentResult Generate(AccompanimentContext context) => new()
    {
        Events = [.. context.Events.Select(e => e.Clone())],
        ResolvedStyleId = Id,
        TotalRows = context.TotalRows,
    };
}
