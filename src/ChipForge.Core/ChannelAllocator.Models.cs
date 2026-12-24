namespace ChipForge.Core;

public sealed class AutotuneResult
{
    public Dictionary<(int? SecId, string ProgKey, int? Ch, int? DurBin, string? ShortOrLong), int> InstMap { get; init; } = [];
    public Dictionary<int, int>? EventInstMap { get; init; }
    public List<(int R0, int R1)> Sections { get; init; } = [];
    public Dictionary<(int SecId, string ProgKey), int>? ChipAffinityMap { get; init; }
    public Dictionary<int, int>? SectionFtPtrs { get; init; }
    public Dictionary<int, Dictionary<int, int>>? SectionFtPtrsByChip { get; init; }
    public Dictionary<int, int>? PercInstMap { get; init; }
    public Dictionary<string, LoudnessProfileEntry>? LufsProfiles { get; init; }
    public Dictionary<int, Stage3Fx.DryTwinFallback>? DryTwinMap { get; init; }
    public Dictionary<(int ChipIdx, int Row), byte>? ChipMasterVolTimeline { get; init; }
    public IReadOnlySet<int>? ResidualAttenInstIds { get; init; }
    public Dictionary<(int ChipIdx, int SecId), HashSet<int>>? PhraseDryTwinTracksByChip { get; init; }
    public object? State { get; set; }
}

public sealed record AutotuneRequest(
    IReadOnlyList<QuantizedEvent> ActiveCleanEvents,
    List<InstrumentDef> Instruments,
    SongTables Tables,
    IReadOnlyDictionary<string, int> FxPtrs,
    Dictionary<string, LoudnessProfileEntry> LoudnessProfileDict,
    double SecPerRow,
    string SidModel,
    int BarRows,
    int Multispeed,
    double Brightness,
    string FilterRouting,
    IReadOnlySet<int> ExtraRingmodProgs,
    IReadOnlyList<QuantizedEvent> PercEvents,
    int NumSids,
    IReadOnlyList<string> SidModels,
    string StereoStage,
    bool Layering,
    int? MaxClustersOverride,
    object? CachedState,
    bool ReturnState,
    bool NoMasterVol = false
);

public interface IAutotuneHook
{
    AutotuneResult AutotuneSongInstruments(AutotuneRequest request);
}

public sealed record SoundingEvent(int R0, int R1, int Ch, double Dyn, int Prog, int Pitch);

public sealed record AllocationResult(
    TrackerRow[][] ChRows,
    List<InstrumentDef> Instruments,
    SongTables Tables,
    IReadOnlyList<SoundingEvent>? SoundingEvents = null,
    Dictionary<(int ChipIdx, int Row), byte>? ChipMasterVolTimeline = null,
    int PlacedSourceMelodicCount = 0,
    int PlacedSourceDrumCount = 0
);
