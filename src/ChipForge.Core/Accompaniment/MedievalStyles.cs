namespace ChipForge.Core.Accompaniment;

public abstract class MedievalStyleBase : IAccompanimentStyle
{
    public abstract string Id { get; }
    public abstract string DisplayName { get; }
    public abstract string Description { get; }

    protected virtual double FallbackSuitability => 0.2;

    public double ScoreSuitability(AccompanimentContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        string autoWinner = MedievalTheory.SelectAutoStyle(context);
        return string.Equals(autoWinner, Id, StringComparison.OrdinalIgnoreCase)
            ? 1.0
            : FallbackSuitability;
    }

    public AccompanimentResult Generate(AccompanimentContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (events, resolved) = MedievalTheory.GenerateMedievalAccompaniment(
            context.Events,
            context.TotalRows,
            context.Division,
            context.Grid,
            context.MidiPath,
            context.Force,
            Id,
            context.Metadata,
            context.NumSids);

        int newTotalRows = events.Count > 0
            ? Math.Max(context.TotalRows, events.Max(e => e.R1))
            : context.TotalRows;

        return new AccompanimentResult
        {
            Events = events,
            ResolvedStyleId = resolved,
            TotalRows = newTotalRows,
        };
    }
}

public sealed class BordunStyle : MedievalStyleBase
{
    public override string Id => "bordun";
    public override string DisplayName => "Bordun (Drone)";
    public override string Description =>
        "Continuous Finalis drone foundation (Drehleier / Dudelsack) with contrapuntal Contratenor.";
}

public sealed class DiscantusStyle : MedievalStyleBase
{
    public override string Id => "discantus";
    public override string DisplayName => "Discantus (Ars Nova)";
    public override string Description =>
        "14th-century Ars Nova chamber consort counterpoint with Landini/Phrygian cadences and rhythmic diminution.";

    protected override double FallbackSuitability => 0.4;
}

public sealed class EstampieStyle : MedievalStyleBase
{
    public override string Id => "estampie";
    public override string DisplayName => "Estampie (Dance)";
    public override string Description =>
        "Lively 14th-century dance consort with articulated root-fifth Tenor bounce and Alta Capella / Bas pairing.";
}

public sealed class OrganumStyle : MedievalStyleBase
{
    public override string Id => "organum";
    public override string DisplayName => "Organum (Sacred)";
    public override string Description =>
        "Stately liturgical Organum with sustained Tenor, Portativ/Choir consort, and pure 1-5-8 cadences.";
}
