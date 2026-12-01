namespace Midi2Sid.Core;

public sealed record MidiNoteRaw(
    int StartTick,
    int DurTick,
    int Pitch,
    int Velocity,
    int Program,
    int Cc7,
    int Cc11,
    int Cc1,
    int PitchBend,
    int? RawDrumNote = null
);

public sealed class MidiMetadata
{
    public (int Num, int Den) TimeSig { get; set; } = (4, 4);
    public (int Sf, int Mi)? KeySig { get; set; }
    public bool HasExplicitTs { get; set; }
    public double Bpm { get; set; } = 120.0;
    public List<int> TrackPan { get; set; } = [];
    public int MinTick { get; set; }
    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Copyright { get; set; }
}

public sealed class ParsedMidi
{
    public List<List<MidiNoteRaw>> Tracks { get; init; } = [];
    public List<List<(int Tick, int Cc11)>> TrackCc11 { get; init; } = [];
    public int Division { get; init; } = 480;
    public double MainBpm { get; init; } = 120.0;
    public List<(int Tick, int TempoUs)> Tempos { get; init; } = [];
    public MidiMetadata Metadata { get; init; } = new();
}

public sealed class QuantizedEvent
{
    public int Id { get; set; }
    public int R0 { get; set; }
    public int R1 { get; set; }
    public int DurRows => Math.Max(1, R1 - R0);
    public double RawStk { get; set; }
    public double RawEnd { get; set; }
    public int Pitch { get; set; }
    public int Vel { get; set; } = 96;
    public double Dyn { get; set; } = 1.0;
    public int Prog { get; set; }
    public int Trk { get; set; }
    public int Prio { get; set; }
    public int? PrefCh { get; set; }
    public int? LockCh { get; set; }
    public int? ForcedInst { get; set; }
    public int Pan { get; set; } = 64;
    public int Cc1 { get; set; }
    public int Pb { get; set; }
    public bool IsAccompaniment { get; set; }
    public bool IsChord { get; set; }
    public bool IsBassRole { get; set; }
    public bool IsMelodyRole { get; set; }
    public bool IsStropheRepeat { get; set; }
    public bool NoTie { get; set; }
    public bool Legato { get; set; }
    public int? RawDrumNote { get; set; }
    public int? OrigInst { get; set; }
    public byte? OrigSr { get; set; }
    public List<int> ChordIntervals { get; set; } = [];
    public List<int>? PadChordIvs { get; set; }
    public HashSet<int> Progs { get; set; } = [];
    public Dictionary<int, int> ProgVels { get; set; } = [];
    public Dictionary<int, double> ProgDyns { get; set; } = [];
    public Dictionary<int, double> ProgWeights { get; set; } = [];
    public Dictionary<string, object?> Extra { get; set; } = [];

    public QuantizedEvent Clone() => new()
    {
        Id = Id,
        R0 = R0,
        R1 = R1,
        RawStk = RawStk,
        RawEnd = RawEnd,
        Pitch = Pitch,
        Vel = Vel,
        Dyn = Dyn,
        Prog = Prog,
        Trk = Trk,
        Prio = Prio,
        PrefCh = PrefCh,
        LockCh = LockCh,
        ForcedInst = ForcedInst,
        Pan = Pan,
        Cc1 = Cc1,
        Pb = Pb,
        IsAccompaniment = IsAccompaniment,
        IsChord = IsChord,
        IsBassRole = IsBassRole,
        IsMelodyRole = IsMelodyRole,
        IsStropheRepeat = IsStropheRepeat,
        NoTie = NoTie,
        Legato = Legato,
        RawDrumNote = RawDrumNote,
        OrigInst = OrigInst,
        OrigSr = OrigSr,
        ChordIntervals = [.. ChordIntervals],
        PadChordIvs = PadChordIvs is null ? null : [.. PadChordIvs],
        Progs = [.. Progs],
        ProgVels = new Dictionary<int, int>(ProgVels),
        ProgDyns = new Dictionary<int, double>(ProgDyns),
        ProgWeights = new Dictionary<int, double>(ProgWeights),
        Extra = new Dictionary<string, object?>(Extra),
    };
}

public sealed record AutotuneRmVariant(
    byte Wave,
    int ModSemitones,
    int Pw12 = 0,
    double MalletPingSec = 0.0
);

public sealed class InstrumentDef
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public byte Ad { get; set; }
    public byte Sr { get; set; }
    public int WtPtr { get; set; }
    public int PtPtr { get; set; }
    public int FtPtr { get; set; }
    public int StPtr { get; set; }
    public byte VibDelay { get; set; }
    public byte GateTimer { get; set; } = 0x02;
    public byte FirstWave { get; set; } = 0x09;
    public int MaxWtRel { get; set; }
    public bool IsChord { get; set; }
    public bool IsRingmodCarrier { get; set; }
    public bool IsRingmodModulator { get; set; }
    public bool IsAutotunedMelodic { get; set; }
    public bool IsAutotunedPerc { get; set; }
    public bool IsMelodicClone { get; set; }
    public bool IsPerNoteFilter { get; set; }
    public bool IsWtScaled { get; set; }
    public int? BaseProg { get; set; }
    public int DrumLayerInstId { get; set; }
    public int DualLayerInstId { get; set; }
    public AutotuneRmVariant? AutotuneRmVariant { get; set; }
    public LoudnessProfileEntry? LufsProfile { get; set; }
    public int BaseS => (Sr >> 4) & 0x0F;
    public int BaseR => Sr & 0x0F;

    public InstrumentDef Clone() => new()
    {
        Id = Id,
        Name = Name,
        Ad = Ad,
        Sr = Sr,
        WtPtr = WtPtr,
        PtPtr = PtPtr,
        FtPtr = FtPtr,
        StPtr = StPtr,
        VibDelay = VibDelay,
        GateTimer = GateTimer,
        FirstWave = FirstWave,
        MaxWtRel = MaxWtRel,
        IsChord = IsChord,
        IsRingmodCarrier = IsRingmodCarrier,
        IsRingmodModulator = IsRingmodModulator,
        IsAutotunedMelodic = IsAutotunedMelodic,
        IsAutotunedPerc = IsAutotunedPerc,
        IsMelodicClone = IsMelodicClone,
        IsPerNoteFilter = IsPerNoteFilter,
        IsWtScaled = IsWtScaled,
        BaseProg = BaseProg,
        DrumLayerInstId = DrumLayerInstId,
        DualLayerInstId = DualLayerInstId,
        AutotuneRmVariant = AutotuneRmVariant,
        LufsProfile = LufsProfile,
    };
}

public struct TrackerRow
{
    public byte Note;
    public byte Inst;
    public byte Cmd;
    public byte Data;

    public static TrackerRow Empty => new() { Note = 0xBD, Inst = 0, Cmd = 0, Data = 0 };
}

public sealed class SongTables
{
    public List<byte> WtL { get; } = [];
    public List<byte> WtR { get; } = [];
    public List<byte> PtL { get; } = [];
    public List<byte> PtR { get; } = [];
    public List<byte> FtL { get; } = [];
    public List<byte> FtR { get; } = [];
    public List<byte> StL { get; } = [];
    public List<byte> StR { get; } = [];
}

public enum AccompanimentMode
{
    Auto,
    On,
    Off
}

public enum InstrumentFamily
{
    String,
    Organ,
    Pluck,
    Wind,
    Choir
}

public enum SidChipModel
{
    Mos8580,
    Mos6581
}

public enum StereoStageMode
{
    Orchestral,
    Spectral
}

public enum VoiceAllocationMode
{
    Auto,
    Fixed,
    Poly
}

public enum FilterRoutingMode
{
    Auto,
    Separate,
    All
}

public enum AudibilityMode
{
    Conservative,
    Relaxed
}

public static class OptionEnumExtensions
{
    public static string ToCliString(this SidChipModel m) => m == SidChipModel.Mos6581 ? "6581" : "8580";
    public static SidChipModel ParseSidChipModel(string? s) =>
        string.Equals(s?.Trim(), "6581", StringComparison.Ordinal) ? SidChipModel.Mos6581 : SidChipModel.Mos8580;

    public static string ToCliString(this StereoStageMode m) => m == StereoStageMode.Spectral ? "spectral" : "orchestral";
    public static string ToCliString(this VoiceAllocationMode m) => m switch
    {
        VoiceAllocationMode.Fixed => "fixed",
        VoiceAllocationMode.Poly => "poly",
        _ => "auto",
    };
    public static string ToCliString(this FilterRoutingMode m) => m switch
    {
        FilterRoutingMode.Separate => "separate",
        FilterRoutingMode.All => "all",
        _ => "auto",
    };
    public static string ToCliString(this AudibilityMode m) => m == AudibilityMode.Relaxed ? "relaxed" : "conservative";
}

public sealed class ConversionOptions
{
    public string MidiPath { get; set; } = "";
    public string? SngPath { get; set; }
    public string? SongTitle { get; set; }
    public string? Author { get; set; }
    public string? Copyright { get; set; }
    public int? TrackerTempo { get; set; }
    public int? PatternLen { get; set; }
    public AccompanimentMode Accompany { get; set; } = AccompanimentMode.Auto;
    public string AccompanyStyle { get; set; } = "auto";
    public bool Score { get; set; }
    public bool Autotune { get; set; }
    public string? SoundFontPath { get; set; }
    public string SidModel { get; set; } = "8580";
    public string[]? SidModels { get; set; }
    public int NumSids { get; set; } = 1;
    public int Sid2Address { get; set; } = 0xD420;
    public string StereoStage { get; set; } = "orchestral";
    public int? MaxRamBytes { get; set; }
    public bool NoMasterVol { get; set; }
    public int Multispeed { get; set; } = 1;
    public bool? Reverb { get; set; }
    public string VoiceAlloc { get; set; } = "auto";
    public double Brightness { get; set; }
    public string FilterRouting { get; set; } = "auto";
    public string AudibilityMode { get; set; } = "conservative";
    public bool Layering { get; set; } = true;
    public int AutotuneIterations { get; set; } = 140;
    public int AutotuneSeed { get; set; } = 1364;
    public string? Gt2RelocPath { get; set; }
    public string? Zx02Path { get; set; }
}

public sealed class QualityScoreBreakdown
{
    public double Polyphony { get; init; }
    public double Harmonic { get; init; }
    public double RhythmPerc { get; init; }
    public double Duration { get; init; }
    public double Footprint { get; init; }
}

public sealed class QualityScoreReport
{
    public double Total { get; init; }
    public string Tier { get; init; } = "";
    public QualityScoreBreakdown Breakdown { get; init; } = new();
}

public sealed class ConversionResult
{
    public string SngPath { get; init; } = "";
    public string? SidPath { get; init; }
    public string? Zx02Path { get; init; }
    public string ResolvedAccompanyStyle { get; init; } = "none";
    public double DurationSec { get; init; }
    public int RelocatedBytes { get; init; }
    public int Zx02Bytes { get; init; }
    public QualityScoreReport? ScoreReport { get; init; }
}
