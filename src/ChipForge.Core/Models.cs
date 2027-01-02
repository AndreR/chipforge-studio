using ChipForge.Core.Audio2Sid;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

public sealed record PitchBendPoint(int DeltaTick, double Semitones);
public sealed record PitchBendRowPoint(double DeltaRow, double Semitones);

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
    int? RawDrumNote = null,
    IReadOnlyList<PitchBendPoint>? PitchBendCurve = null,
    int PortamentoTime = 0,
    int? PortamentoSourceNote = null,
    int DrumKit = 0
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

/// <summary>
/// Raw channel event of the source MIDI file (controller or pitch bend) for faithful SoundFont playback.
/// <see cref="IsPitchBend"/>: <see cref="Value"/> is the raw 14-bit bend (0..16383); otherwise the controller value (0..127).
/// </summary>
public readonly record struct MidiChannelEvent(int Tick, bool IsPitchBend, int Number, int Value);

public sealed class ParsedMidi
{
    public List<List<MidiNoteRaw>> Tracks { get; init; } = [];
    /// <summary>MIDI channel (0..15) of each entry in <see cref="Tracks"/>.</summary>
    public List<int> TrackChannels { get; init; } = [];
    /// <summary>Controller / pitch-bend events of the channel of each entry in <see cref="Tracks"/>, in file order.</summary>
    public List<List<MidiChannelEvent>> TrackChannelEvents { get; init; } = [];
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
    public int Cc7 { get; set; } = 100;
    public int Cc11 { get; set; } = 127;
    public int Pb { get; set; }
    public IReadOnlyList<PitchBendRowPoint>? PbCurve { get; set; }
    public int PortaTime { get; set; }
    public int? PortaSourceNote { get; set; }
    public bool IsAccompaniment { get; set; }
    public bool IsChord { get; set; }
    public bool IsBassRole { get; set; }
    public bool IsMelodyRole { get; set; }
    public bool IsStropheRepeat { get; set; }
    public bool NoTie { get; set; }
    public bool Legato { get; set; }
    public int? RawDrumNote { get; set; }
    public int DrumKit { get; set; }
    public int? OrigInst { get; set; }
    public byte? OrigSr { get; set; }
    public List<int> ChordIntervals { get; set; } = [];
    public List<int>? PadChordIvs { get; set; }
    public HashSet<int> Progs { get; set; } = [];
    public Dictionary<int, int> ProgVels { get; set; } = [];
    public Dictionary<int, double> ProgDyns { get; set; } = [];
    public Dictionary<int, double> ProgWeights { get; set; } = [];
    public bool FromShadow { get; set; }
    public bool HasExplicitPan { get; set; }
    public bool IsCodaSynth { get; set; }
    public bool IsDrum { get; set; }
    public bool IsLayerSecondary { get; set; }
    public int? PrimaryChannel { get; set; }
    public QuantizedEvent? ParentEvent { get; set; }
    public bool IsOuvert { get; set; }
    public bool IsReverbEcho { get; set; }
    public bool IsRingmodMod { get; set; }
    public bool IsStrumOvertone { get; set; }
    public bool IsSynthAccompany { get; set; }
    public bool IsTremPad { get; set; }
    public double? OrigDyn { get; set; }
    public int? OrigVel { get; set; }
    public int? RollStepFrames { get; set; }
    /// <summary>Sub-row frame delay (&gt;= 0) relative to <see cref="R0"/> for off-grid/triplet percussion onsets.</summary>
    public int SubRowDelayFrames { get; set; }
    /// <summary>Number of simultaneous same-program MIDI tracks merged into this event via unison/shadow consolidation.</summary>
    public int UnisonLayerCount { get; set; } = 1;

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
        Cc7 = Cc7,
        Cc11 = Cc11,
        Pb = Pb,
        PbCurve = PbCurve is null ? null : [.. PbCurve],
        PortaTime = PortaTime,
        PortaSourceNote = PortaSourceNote,
        IsAccompaniment = IsAccompaniment,
        IsChord = IsChord,
        IsBassRole = IsBassRole,
        IsMelodyRole = IsMelodyRole,
        IsStropheRepeat = IsStropheRepeat,
        NoTie = NoTie,
        Legato = Legato,
        RawDrumNote = RawDrumNote,
        DrumKit = DrumKit,
        OrigInst = OrigInst,
        OrigSr = OrigSr,
        ChordIntervals = [.. ChordIntervals],
        PadChordIvs = PadChordIvs is null ? null : [.. PadChordIvs],
        Progs = [.. Progs],
        ProgVels = new Dictionary<int, int>(ProgVels),
        ProgDyns = new Dictionary<int, double>(ProgDyns),
        ProgWeights = new Dictionary<int, double>(ProgWeights),
        FromShadow = FromShadow,
        HasExplicitPan = HasExplicitPan,
        IsCodaSynth = IsCodaSynth,
        IsDrum = IsDrum,
        IsLayerSecondary = IsLayerSecondary,
        PrimaryChannel = PrimaryChannel,
        ParentEvent = ParentEvent,
        IsOuvert = IsOuvert,
        IsReverbEcho = IsReverbEcho,
        IsRingmodMod = IsRingmodMod,
        IsStrumOvertone = IsStrumOvertone,
        IsSynthAccompany = IsSynthAccompany,
        IsTremPad = IsTremPad,
        OrigDyn = OrigDyn,
        OrigVel = OrigVel,
        RollStepFrames = RollStepFrames,
        SubRowDelayFrames = SubRowDelayFrames,
        UnisonLayerCount = UnisonLayerCount,
    };
}

public sealed record AutotuneRmVariant(
    byte Wave,
    int ModSemitones,
    int Pw12 = 0,
    double MalletPingSec = 0.0
);

public sealed record ExtraVoiceLayerSpec(
    int InstId,
    bool CrossChip,
    int TargetChipOffset = 1,
    float DetuneCents = 0f,
    byte LayerVol = 15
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
    public int BakedFromInstId { get; set; }
    public List<ExtraVoiceLayerSpec>? ExtraLayers { get; set; }
    public InstrumentVariantRule? AutoVariantRule { get; set; }
    public AutotuneRmVariant? AutotuneRmVariant { get; set; }
    public LoudnessProfileEntry? LufsProfile { get; set; }
    public byte PrimaryLayerVol { get; set; } = 15;
    public string? SidFontEntryId { get; set; }
    public string? SidFontCellKey { get; set; }
    public string? SidFontTierKind { get; set; }
    public bool IsExplicitlyDryLayer { get; set; }
    public bool IsSongLocalCombo { get; set; }
    public bool IsPercussionTransient { get; set; }
    public bool IsUnpitchedPerc { get; set; }
    public bool IsNonTransposable { get; set; }
    public bool IsPercussion => IsPercussionTransient || IsAutotunedPerc;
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
        BakedFromInstId = BakedFromInstId,
        ExtraLayers = ExtraLayers is null ? null : [.. ExtraLayers],
        AutotuneRmVariant = AutotuneRmVariant,
        LufsProfile = LufsProfile,
        PrimaryLayerVol = PrimaryLayerVol,
        SidFontEntryId = SidFontEntryId,
        SidFontCellKey = SidFontCellKey,
        SidFontTierKind = SidFontTierKind,
        IsExplicitlyDryLayer = IsExplicitlyDryLayer,
        IsSongLocalCombo = IsSongLocalCombo,
        IsPercussionTransient = IsPercussionTransient,
        IsUnpitchedPerc = IsUnpitchedPerc,
        IsNonTransposable = IsNonTransposable,
        AutoVariantRule = AutoVariantRule is null ? null : AutoVariantRule with { },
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

    /// <summary>
    /// 1-based symbolic jump targets for table rows (e.g. 0xFF / 0xF8) so uncompacted raw tables &gt; 255 rows
    /// never wrap modulo 256 before <see cref="TablePruner"/> compacts them into the 255-row GTS5 limit.
    /// </summary>
    public Dictionary<int, int> WtJumpTargets { get; } = [];
    public Dictionary<int, int> PtJumpTargets { get; } = [];
    public Dictionary<int, int> FtJumpTargets { get; } = [];

    public void AppendWtJump(int targetPtr)
    {
        WtL.Add(Gt2Constants.TableEndJump);
        WtR.Add(targetPtr is > 0 and <= 255 ? (byte)targetPtr : (byte)0x00);
        if (targetPtr > 0)
            WtJumpTargets[WtL.Count] = targetPtr;
    }

    public void AppendPtJump(int targetPtr)
    {
        PtL.Add(Gt2Constants.TableEndJump);
        PtR.Add(targetPtr is > 0 and <= 255 ? (byte)targetPtr : (byte)0x00);
        if (targetPtr > 0)
            PtJumpTargets[PtL.Count] = targetPtr;
    }

    public void AppendFtJump(int targetPtr)
    {
        FtL.Add(Gt2Constants.TableEndJump);
        FtR.Add(targetPtr is > 0 and <= 255 ? (byte)targetPtr : (byte)0x00);
        if (targetPtr > 0)
            FtJumpTargets[FtL.Count] = targetPtr;
    }

    public int GetWtJumpTarget(int row1Based) =>
        WtJumpTargets.TryGetValue(row1Based, out int t)
            ? t
            : (row1Based >= 1 && row1Based <= WtR.Count ? WtR[row1Based - 1] : 0);

    public int GetPtJumpTarget(int row1Based) =>
        PtJumpTargets.TryGetValue(row1Based, out int t)
            ? t
            : (row1Based >= 1 && row1Based <= PtR.Count ? PtR[row1Based - 1] : 0);

    public int GetFtJumpTarget(int row1Based) =>
        FtJumpTargets.TryGetValue(row1Based, out int t)
            ? t
            : (row1Based >= 1 && row1Based <= FtR.Count ? FtR[row1Based - 1] : 0);

    public bool HasJumpTargetAbove255()
    {
        foreach (int v in WtJumpTargets.Values)
            if (v > 255) return true;
        foreach (int v in PtJumpTargets.Values)
            if (v > 255) return true;
        foreach (int v in FtJumpTargets.Values)
            if (v > 255) return true;
        return false;
    }

    public void CopyFrom(SongTables src)
    {
        WtL.Clear(); WtL.AddRange(src.WtL);
        WtR.Clear(); WtR.AddRange(src.WtR);
        PtL.Clear(); PtL.AddRange(src.PtL);
        PtR.Clear(); PtR.AddRange(src.PtR);
        FtL.Clear(); FtL.AddRange(src.FtL);
        FtR.Clear(); FtR.AddRange(src.FtR);
        StL.Clear(); StL.AddRange(src.StL);
        StR.Clear(); StR.AddRange(src.StR);
        WtJumpTargets.Clear();
        foreach (var kv in src.WtJumpTargets) WtJumpTargets[kv.Key] = kv.Value;
        PtJumpTargets.Clear();
        foreach (var kv in src.PtJumpTargets) PtJumpTargets[kv.Key] = kv.Value;
        FtJumpTargets.Clear();
        foreach (var kv in src.FtJumpTargets) FtJumpTargets[kv.Key] = kv.Value;
    }

    public SongTables Clone()
    {
        var copy = new SongTables();
        copy.CopyFrom(this);
        return copy;
    }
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

public enum ArpeggioPolicy
{
    Auto,
    ClassicC64,
    PianoNatural,
    RollOnly,
    Off
}

public static class OptionEnumExtensions
{
    public static string ToCliString(this SidChipModel m) => m == SidChipModel.Mos6581 ? "6581" : "8580";
    public static SidChipModel ParseSidChipModel(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "8580" or "mos8580" => SidChipModel.Mos8580,
        "6581" or "mos6581" => SidChipModel.Mos6581,
        _ => throw new ArgumentException($"Invalid SID chip model '{s}'. Expected '8580' or '6581'.", nameof(s)),
    };

    public static string ToCliString(this StereoStageMode m) => m == StereoStageMode.Spectral ? "spectral" : "orchestral";
    public static StereoStageMode ParseStereoStageMode(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "orchestral" => StereoStageMode.Orchestral,
        "spectral" => StereoStageMode.Spectral,
        _ => throw new ArgumentException($"Invalid stereo stage mode '{s}'. Expected 'orchestral' or 'spectral'.", nameof(s)),
    };

    public static string ToCliString(this VoiceAllocationMode m) => m switch
    {
        VoiceAllocationMode.Fixed => "fixed",
        VoiceAllocationMode.Poly => "poly",
        _ => "auto",
    };
    public static VoiceAllocationMode ParseVoiceAllocationMode(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "auto" => VoiceAllocationMode.Auto,
        "fixed" => VoiceAllocationMode.Fixed,
        "poly" => VoiceAllocationMode.Poly,
        _ => throw new ArgumentException($"Invalid voice allocation mode '{s}'. Expected 'auto', 'fixed', or 'poly'.", nameof(s)),
    };

    public static string ToCliString(this FilterRoutingMode m) => m switch
    {
        FilterRoutingMode.Separate => "separate",
        FilterRoutingMode.All => "all",
        _ => "auto",
    };
    public static FilterRoutingMode ParseFilterRoutingMode(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "auto" => FilterRoutingMode.Auto,
        "separate" => FilterRoutingMode.Separate,
        "all" => FilterRoutingMode.All,
        _ => throw new ArgumentException($"Invalid filter routing mode '{s}'. Expected 'auto', 'separate', or 'all'.", nameof(s)),
    };

    public static string ToCliString(this AudibilityMode m) => m == AudibilityMode.Relaxed ? "relaxed" : "conservative";
    public static AudibilityMode ParseAudibilityMode(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "conservative" => AudibilityMode.Conservative,
        "relaxed" => AudibilityMode.Relaxed,
        _ => throw new ArgumentException($"Invalid audibility mode '{s}'. Expected 'conservative' or 'relaxed'.", nameof(s)),
    };

    public static string ToCliString(this ArpeggioPolicy p) => p switch
    {
        ArpeggioPolicy.ClassicC64 => "classic",
        ArpeggioPolicy.PianoNatural => "piano",
        ArpeggioPolicy.RollOnly => "roll",
        ArpeggioPolicy.Off => "off",
        _ => "auto",
    };
    public static ArpeggioPolicy ParseArpeggioPolicy(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "auto" => ArpeggioPolicy.Auto,
        "classic" or "classic-c64" or "classic_c64" => ArpeggioPolicy.ClassicC64,
        "piano" or "piano-natural" or "piano_natural" or "natural" => ArpeggioPolicy.PianoNatural,
        "roll" or "roll-only" or "roll_only" => ArpeggioPolicy.RollOnly,
        "off" or "none" or "poly-only" => ArpeggioPolicy.Off,
        _ => throw new ArgumentException($"Invalid arpeggio policy '{s}'. Expected 'auto', 'classic', 'piano', 'roll', or 'off'.", nameof(s)),
    };
}

public enum TrackRoleOverride
{
    Auto,
    Lead,
    Bass,
    Accompaniment,
    Percussion
}

public enum VideoStandard
{
    Pal,
    Ntsc
}

public sealed class TrackOverride
{
    public int TrackIndex { get; set; }
    public bool Enabled { get; set; } = true;
    public int? ProgramOverride { get; set; }
    public TrackRoleOverride Role { get; set; } = TrackRoleOverride.Auto;
    public string? SidFontEntryId { get; set; }
    public string? SidFontEntryName { get; set; }
    public string? SidFontTierKind { get; set; }

    public TrackOverride Clone() => new()
    {
        TrackIndex = TrackIndex,
        Enabled = Enabled,
        ProgramOverride = ProgramOverride,
        Role = Role,
        SidFontEntryId = SidFontEntryId,
        SidFontEntryName = SidFontEntryName,
        SidFontTierKind = SidFontTierKind,
    };
}

/// <summary>
/// Optional bar-level override within a strophe (1-based bar indices relative to the strophe, inclusive).
/// Any non-null property overrides the strophe/slot default for events starting inside [StartBar..EndBar].
/// </summary>
public sealed class BarOverride
{
    public int StartBar { get; set; } = 1;
    public int EndBar { get; set; } = 1;
    public bool? Muted { get; set; }
    public int? SidInstrumentId { get; set; }
    public int? OctaveShift { get; set; }
    public double? DynamicsScale { get; set; }
    public double? ActivityScale { get; set; }
    public int? OrnamentLevel { get; set; }
    public int? StereoPan { get; set; }

    public bool HasAnyOverride =>
        Muted.HasValue || SidInstrumentId.HasValue || OctaveShift.HasValue ||
        DynamicsScale.HasValue || ActivityScale.HasValue || OrnamentLevel.HasValue || StereoPan.HasValue;

    public BarOverride Clone() => new()
    {
        StartBar = StartBar,
        EndBar = EndBar,
        Muted = Muted,
        SidInstrumentId = SidInstrumentId,
        OctaveShift = OctaveShift,
        DynamicsScale = DynamicsScale,
        ActivityScale = ActivityScale,
        OrnamentLevel = OrnamentLevel,
        StereoPan = StereoPan
    };

    /// <summary>Merges all overrides covering <paramref name="bar1Based"/> (later entries win per property).</summary>
    public static BarOverride? ResolveForBar(IReadOnlyList<BarOverride>? overrides, int bar1Based)
    {
        if (overrides is not { Count: > 0 })
            return null;
        BarOverride? merged = null;
        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            if (bar1Based < ov.StartBar || bar1Based > ov.EndBar)
                continue;
            merged ??= new BarOverride { StartBar = bar1Based, EndBar = bar1Based };
            if (ov.Muted.HasValue) merged.Muted = ov.Muted;
            if (ov.SidInstrumentId.HasValue) merged.SidInstrumentId = ov.SidInstrumentId;
            if (ov.OctaveShift.HasValue) merged.OctaveShift = ov.OctaveShift;
            if (ov.DynamicsScale.HasValue) merged.DynamicsScale = ov.DynamicsScale;
            if (ov.ActivityScale.HasValue) merged.ActivityScale = ov.ActivityScale;
            if (ov.OrnamentLevel.HasValue) merged.OrnamentLevel = ov.OrnamentLevel;
            if (ov.StereoPan.HasValue) merged.StereoPan = ov.StereoPan;
        }
        return merged is { HasAnyOverride: true } ? merged : null;
    }
}

public sealed class StropheAccompanimentSlot
{
    public string RoleId { get; set; } = "bordun";
    public int? SourceTrackIndex { get; set; }
    public int? ProgramOverride { get; set; }
    public int? SidInstrumentId { get; set; }
    public int OctaveShift { get; set; }
    public double DynamicsScale { get; set; } = 1.0;
    public double ActivityScale { get; set; } = 1.0;
    /// <summary>0 = Off, 1 = Subtle (single passing note), 2 = Medium (mordent/turn), 3 = Rich (trill/run).</summary>
    public int OrnamentLevel { get; set; }
    /// <summary>0 = Auto, 1 = Left (SID 1), 2 = Center (SID 3), 3 = Right (SID 2).</summary>
    public int StereoPan { get; set; }
    public bool EnableOrnament
    {
        get => OrnamentLevel > 0;
        set => OrnamentLevel = value ? Math.Max(1, OrnamentLevel) : 0;
    }
    public bool Muted { get; set; }
    public List<BarOverride>? BarOverrides { get; set; }

    public StropheAccompanimentSlot Clone() => new()
    {
        RoleId = RoleId,
        SourceTrackIndex = SourceTrackIndex,
        ProgramOverride = ProgramOverride,
        SidInstrumentId = SidInstrumentId,
        OctaveShift = OctaveShift,
        DynamicsScale = DynamicsScale,
        ActivityScale = ActivityScale,
        OrnamentLevel = OrnamentLevel,
        StereoPan = StereoPan,
        Muted = Muted,
        BarOverrides = BarOverrides?.Select(b => b.Clone()).ToList()
    };
}

public sealed class StrophePlanEntry
{
    public int StropheIndex { get; set; }
    public int? LeadProgramOverride { get; set; }
    public int? LeadSidInstrumentId { get; set; }
    public int LeadOctaveShift { get; set; }
    public double LeadDynamicsScale { get; set; } = 1.0;
    public bool LeadMuted { get; set; }
    /// <summary>0 = Off, 1 = Subtle (passing/Landini), 2 = Medium (mordent/turn), 3 = Rich (trill/run).</summary>
    public int LeadOrnamentLevel { get; set; } = 1;
    /// <summary>0 = Auto, 1 = Left (SID 1), 2 = Center (SID 3), 3 = Right (SID 2).</summary>
    public int LeadStereoPan { get; set; }
    public bool EnableOrnament
    {
        get => LeadOrnamentLevel > 0;
        set => LeadOrnamentLevel = value ? Math.Max(1, LeadOrnamentLevel) : 0;
    }
    public List<BarOverride>? LeadBarOverrides { get; set; }
    public List<StropheAccompanimentSlot> AccompanimentSlots { get; set; } = [];

    public StrophePlanEntry Clone() => new()
    {
        StropheIndex = StropheIndex,
        LeadProgramOverride = LeadProgramOverride,
        LeadSidInstrumentId = LeadSidInstrumentId,
        LeadOctaveShift = LeadOctaveShift,
        LeadDynamicsScale = LeadDynamicsScale,
        LeadMuted = LeadMuted,
        LeadOrnamentLevel = LeadOrnamentLevel,
        LeadStereoPan = LeadStereoPan,
        LeadBarOverrides = LeadBarOverrides?.Select(b => b.Clone()).ToList(),
        AccompanimentSlots = AccompanimentSlots.Select(s => s.Clone()).ToList()
    };
}

public sealed class TrackerCellOverride
{
    public int Channel { get; set; }
    public int Row { get; set; }
    public byte? Note { get; set; }
    public byte? Inst { get; set; }
    public byte? Cmd { get; set; }
    public byte? Data { get; set; }

    public bool HasAnyChange => Note.HasValue || Inst.HasValue || Cmd.HasValue || Data.HasValue;

    public TrackerCellOverride Clone() => new()
    {
        Channel = Channel,
        Row = Row,
        Note = Note,
        Inst = Inst,
        Cmd = Cmd,
        Data = Data,
    };

    public static void ApplyTo(TrackerRow[][] chRows, IReadOnlyList<TrackerCellOverride>? overrides)
    {
        if (overrides is null || overrides.Count == 0) return;
        for (int i = 0; i < overrides.Count; i++)
        {
            var ov = overrides[i];
            if (ov.Channel < 0 || ov.Channel >= chRows.Length) continue;
            var col = chRows[ov.Channel];
            if (ov.Row < 0 || ov.Row >= col.Length) continue;
            var cell = col[ov.Row];
            if (ov.Note.HasValue) cell.Note = ov.Note.Value;
            if (ov.Inst.HasValue) cell.Inst = ov.Inst.Value;
            if (ov.Cmd.HasValue) cell.Cmd = ov.Cmd.Value;
            if (ov.Data.HasValue) cell.Data = ov.Data.Value;
            col[ov.Row] = cell;
        }
    }
}

public sealed class MutableOrderSlot
{
    public int PatternId { get; set; }
    public int RepeatCount { get; set; } = 1;
    public int Transpose { get; set; }

    public MutableOrderSlot Clone() => new()
    {
        PatternId = PatternId,
        RepeatCount = RepeatCount,
        Transpose = Transpose,
    };
}

public sealed class MutableChannelOrderList
{
    public List<MutableOrderSlot> Slots { get; set; } = [];
    public int LoopOrderIndex { get; set; }

    public MutableChannelOrderList Clone() => new()
    {
        Slots = Slots.Select(s => s.Clone()).ToList(),
        LoopOrderIndex = LoopOrderIndex,
    };
}

public sealed class MutablePatternData
{
    public int RowCount { get; set; }
    public byte[] RowBytes { get; set; } = [];

    public MutablePatternData Clone() => new()
    {
        RowCount = RowCount,
        RowBytes = (byte[])RowBytes.Clone(),
    };

    public List<TrackerRow> ToTrackerRows()
    {
        int count = Math.Clamp(RowCount, 1, Gt2Constants.MaxPatternRows);
        var rows = new List<TrackerRow>(count);
        for (int i = 0; i < count; i++)
        {
            int off = i * 4;
            if (off + 3 < RowBytes.Length)
            {
                rows.Add(new TrackerRow
                {
                    Note = RowBytes[off],
                    Inst = RowBytes[off + 1],
                    Cmd = RowBytes[off + 2],
                    Data = RowBytes[off + 3],
                });
            }
            else
            {
                rows.Add(TrackerRow.Empty);
            }
        }
        return rows;
    }

    public static MutablePatternData FromTrackerRows(IReadOnlyList<TrackerRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        int count = Math.Clamp(rows.Count, 1, Gt2Constants.MaxPatternRows);
        byte[] bytes = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            var r = i < rows.Count ? rows[i] : TrackerRow.Empty;
            int off = i * 4;
            bytes[off] = r.Note;
            bytes[off + 1] = r.Inst;
            bytes[off + 2] = r.Cmd;
            bytes[off + 3] = r.Data;
        }
        return new MutablePatternData
        {
            RowCount = count,
            RowBytes = bytes,
        };
    }
}

public sealed class MutableArrangementData
{
    public List<MutablePatternData> Patterns { get; set; } = [];
    public List<MutableChannelOrderList> ChannelOrders { get; set; } = [];

    public MutableArrangementData Clone() => new()
    {
        Patterns = Patterns.Select(p => p.Clone()).ToList(),
        ChannelOrders = ChannelOrders.Select(o => o.Clone()).ToList(),
    };

    public static MutableArrangementData CreateDefault(int numChannels, int bars, int patternLen)
    {
        int chCount = Math.Max(1, numChannels);
        int barCount = Math.Max(1, bars);
        int pLen = Math.Clamp(patternLen, 1, Gt2Constants.MaxPatternRows);

        var emptyRows = new TrackerRow[pLen];
        Array.Fill(emptyRows, TrackerRow.Empty);

        int totalSlots = barCount * chCount;
        int patCount = Math.Min(180, totalSlots);
        var patterns = new List<MutablePatternData>(patCount);
        for (int p = 0; p < patCount; p++)
            patterns.Add(MutablePatternData.FromTrackerRows(emptyRows));

        var channelOrders = new List<MutableChannelOrderList>(chCount);
        for (int ch = 0; ch < chCount; ch++)
        {
            var slots = new List<MutableOrderSlot>(barCount);
            for (int b = 0; b < barCount; b++)
            {
                int slotPat = b * chCount + ch;
                int pid = slotPat < patCount ? slotPat : 0;
                slots.Add(new MutableOrderSlot
                {
                    PatternId = pid,
                    RepeatCount = 1,
                    Transpose = 0,
                });
            }
            channelOrders.Add(new MutableChannelOrderList
            {
                Slots = slots,
                LoopOrderIndex = 0,
            });
        }

        return new MutableArrangementData
        {
            Patterns = patterns,
            ChannelOrders = channelOrders,
        };
    }

    public static MutableArrangementData FromPatternsAndOrders(
        IReadOnlyList<IReadOnlyList<TrackerRow>> patterns,
        IReadOnlyList<IReadOnlyList<TrackerOrderEntry>> channelOrders,
        IReadOnlyList<int>? loopIndices = null)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        ArgumentNullException.ThrowIfNull(channelOrders);

        var mutPats = new List<MutablePatternData>(patterns.Count);
        for (int i = 0; i < patterns.Count; i++)
            mutPats.Add(MutablePatternData.FromTrackerRows(patterns[i]));

        var mutOrders = new List<MutableChannelOrderList>(channelOrders.Count);
        for (int ch = 0; ch < channelOrders.Count; ch++)
        {
            var srcSlots = channelOrders[ch];
            var dstSlots = new List<MutableOrderSlot>(srcSlots.Count);
            for (int s = 0; s < srcSlots.Count; s++)
            {
                var e = srcSlots[s];
                dstSlots.Add(new MutableOrderSlot
                {
                    PatternId = e.PatternId,
                    RepeatCount = Math.Clamp(e.RepeatCount, 1, 16),
                    Transpose = Math.Clamp(e.Transpose, -16, 14),
                });
            }
            int rawLoop = loopIndices is not null && ch < loopIndices.Count ? loopIndices[ch] : 0;
            mutOrders.Add(new MutableChannelOrderList
            {
                Slots = dstSlots,
                LoopOrderIndex = Math.Clamp(rawLoop, 0, Math.Max(0, dstSlots.Count - 1)),
            });
        }

        return new MutableArrangementData
        {
            Patterns = mutPats,
            ChannelOrders = mutOrders,
        };
    }

    private int GetSlotPatternLength(MutableOrderSlot slot) =>
        slot.PatternId >= 0 && slot.PatternId < Patterns.Count
            ? Math.Clamp(Patterns[slot.PatternId].RowCount, 1, Gt2Constants.MaxPatternRows)
            : 16;

    /// <summary>Returns the total expanded row length of <paramref name="channel"/>'s orderlist.</summary>
    public int GetChannelRowLength(int channel)
    {
        if (channel < 0 || channel >= ChannelOrders.Count)
            return 0;
        int chLen = 0;
        var slots = ChannelOrders[channel].Slots;
        for (int s = 0; s < slots.Count; s++)
        {
            var slot = slots[s];
            chLen += GetSlotPatternLength(slot) * Math.Clamp(slot.RepeatCount, 1, 16);
        }
        return chLen;
    }

    private List<int> FindUnreferencedEmptyPatternIds(int extLen)
    {
        var referenced = new HashSet<int>();
        for (int c = 0; c < ChannelOrders.Count; c++)
        {
            var slots = ChannelOrders[c].Slots;
            for (int s = 0; s < slots.Count; s++)
                referenced.Add(slots[s].PatternId);
        }

        var free = new List<int>();
        for (int pid = 0; pid < Patterns.Count; pid++)
        {
            if (referenced.Contains(pid))
                continue;
            var pat = Patterns[pid];
            if (Math.Clamp(pat.RowCount, 1, Gt2Constants.MaxPatternRows) != extLen)
                continue;
            var rows = pat.ToTrackerRows();
            bool allEmpty = true;
            for (int r = 0; r < rows.Count; r++)
            {
                var cell = rows[r];
                if (cell.Note != Gt2Constants.NoteRest || cell.Inst != 0 || cell.Cmd != 0 || cell.Data != 0)
                {
                    allEmpty = false;
                    break;
                }
            }
            if (allEmpty)
                free.Add(pid);
        }
        return free;
    }

    /// <summary>
    /// Resolves <paramref name="targetRow"/> within <paramref name="channel"/>'s orderlist,
    /// auto-extending its trailing slots when <paramref name="targetRow"/> falls in padded
    /// rows beyond the channel's current orderlist length. Returns <see langword="false"/>
    /// if extension is blocked by the 208-pattern GoatTracker 2 limit or invalid indices.
    /// </summary>
    public bool TryResolveOrExtendRow(
        int channel,
        int targetRow,
        int fallbackPatternLen,
        out int patternId,
        out int patternRow,
        out int transpose,
        out bool extended,
        out bool hitPatternCap)
    {
        patternId = -1;
        patternRow = 0;
        transpose = 0;
        extended = false;
        hitPatternCap = false;

        if (channel < 0 || channel >= ChannelOrders.Count || targetRow < 0)
            return false;

        var slots = ChannelOrders[channel].Slots;
        int cursor = 0;
        for (int s = 0; s < slots.Count; s++)
        {
            var slot = slots[s];
            int patLen = GetSlotPatternLength(slot);
            int rep = Math.Clamp(slot.RepeatCount, 1, 16);
            int span = patLen * rep;
            if (targetRow < cursor + span)
            {
                if (slot.PatternId < 0 || slot.PatternId >= Patterns.Count)
                    return false;
                patternId = slot.PatternId;
                patternRow = (targetRow - cursor) % patLen;
                transpose = Math.Clamp(slot.Transpose, -16, 14);
                return true;
            }
            cursor += span;
        }

        int extLen = slots.Count > 0
            ? GetSlotPatternLength(slots[^1])
            : Math.Clamp(fallbackPatternLen, 1, Gt2Constants.MaxPatternRows);
        int remaining = targetRow - cursor;
        int slotsNeeded = (remaining / extLen) + 1;

        var freeEmptyPids = FindUnreferencedEmptyPatternIds(extLen);
        int patternsToAllocate = slotsNeeded > 1 ? 2 : 1;
        int reusableCount = Math.Min(patternsToAllocate, freeEmptyPids.Count);
        int newNeeded = patternsToAllocate - reusableCount;
        if (Patterns.Count + newNeeded > Gt2Constants.MaxPatterns)
        {
            hitPatternCap = true;
            return false;
        }

        int nextFree = 0;
        int AcquireEmptyPatternId()
        {
            if (nextFree < freeEmptyPids.Count)
                return freeEmptyPids[nextFree++];
            var emptyRows = new TrackerRow[extLen];
            Array.Fill(emptyRows, TrackerRow.Empty);
            int pid = Patterns.Count;
            Patterns.Add(MutablePatternData.FromTrackerRows(emptyRows));
            return pid;
        }

        if (slotsNeeded > 1)
        {
            int padPid = AcquireEmptyPatternId();
            int remIntermediate = slotsNeeded - 1;
            while (remIntermediate > 0)
            {
                int rep = Math.Min(16, remIntermediate);
                slots.Add(new MutableOrderSlot
                {
                    PatternId = padPid,
                    RepeatCount = rep,
                    Transpose = 0,
                });
                remIntermediate -= rep;
            }
        }

        int targetPid = AcquireEmptyPatternId();
        slots.Add(new MutableOrderSlot
        {
            PatternId = targetPid,
            RepeatCount = 1,
            Transpose = 0,
        });

        patternId = targetPid;
        patternRow = remaining % extLen;
        transpose = 0;
        extended = true;
        return true;
    }

    public TrackerRow[][] ExpandToChannelRows(int numChannels, out int totalRows)
    {
        int voices = Math.Max(1, numChannels);
        int maxRows = 0;
        for (int ch = 0; ch < voices; ch++)
        {
            int chLen = GetChannelRowLength(ch);
            if (chLen > maxRows)
                maxRows = chLen;
        }

        totalRows = Math.Max(1, maxRows);
        var result = new TrackerRow[voices][];
        for (int ch = 0; ch < voices; ch++)
        {
            var col = new TrackerRow[totalRows];
            Array.Fill(col, TrackerRow.Empty);

            if (ch < ChannelOrders.Count)
            {
                int dstRow = 0;
                var slots = ChannelOrders[ch].Slots;
                for (int s = 0; s < slots.Count && dstRow < totalRows; s++)
                {
                    var slot = slots[s];
                    List<TrackerRow> patRows = slot.PatternId >= 0 && slot.PatternId < Patterns.Count
                        ? Patterns[slot.PatternId].ToTrackerRows()
                        : [.. Enumerable.Repeat(TrackerRow.Empty, 16)];
                    int rep = Math.Clamp(slot.RepeatCount, 1, 16);
                    int transp = Math.Clamp(slot.Transpose, -16, 14);

                    for (int r = 0; r < rep && dstRow < totalRows; r++)
                    {
                        for (int pr = 0; pr < patRows.Count && dstRow < totalRows; pr++)
                        {
                            var cell = patRows[pr];
                            if (transp != 0 && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                                cell.Note = (byte)Math.Clamp(cell.Note + transp, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                            col[dstRow++] = cell;
                        }
                    }
                }
            }
            result[ch] = col;
        }
        return result;
    }

    public List<TrackerRow> GetPatternRows(int patternId)
    {
        if (patternId < 0 || patternId >= Patterns.Count)
            return [];
        return Patterns[patternId].ToTrackerRows();
    }

    public void SetPatternRow(int patternId, int patRow, TrackerRow row)
    {
        if (patternId < 0 || patternId >= Patterns.Count)
            return;
        var pat = Patterns[patternId];
        int count = Math.Clamp(pat.RowCount, 1, Gt2Constants.MaxPatternRows);
        if (patRow < 0 || patRow >= count)
            return;
        if (pat.RowBytes.Length == count * 4)
        {
            int off = patRow * 4;
            pat.RowBytes[off] = row.Note;
            pat.RowBytes[off + 1] = row.Inst;
            pat.RowBytes[off + 2] = row.Cmd;
            pat.RowBytes[off + 3] = row.Data;
            return;
        }
        var rows = pat.ToTrackerRows();
        rows[patRow] = row;
        Patterns[patternId] = MutablePatternData.FromTrackerRows(rows);
    }

    public void ResizePattern(int patternId, int newLen)
    {
        if (patternId < 0 || patternId >= Patterns.Count)
            return;
        int clamped = Math.Clamp(newLen, 1, Gt2Constants.MaxPatternRows);
        var rows = Patterns[patternId].ToTrackerRows();
        if (rows.Count == clamped)
            return;
        if (rows.Count > clamped)
            rows.RemoveRange(clamped, rows.Count - clamped);
        else
        {
            while (rows.Count < clamped)
                rows.Add(TrackerRow.Empty);
        }
        Patterns[patternId] = MutablePatternData.FromTrackerRows(rows);
    }
}

public sealed class SidFileSpec
{
    public required string Path { get; set; }
    /// <summary><c>PSID</c> or <c>RSID</c>.</summary>
    public string Format { get; set; } = "PSID";
    public int Version { get; set; } = 2;
    public string Title { get; set; } = "";
    public string Author { get; set; } = "";
    public string Released { get; set; } = "";
    public string Md5 { get; set; } = "";
    public int NumSids { get; set; } = 1;
    /// <summary>Per-chip header model: 0=Unknown, 1=MOS6581, 2=MOS8580, 3=Both.</summary>
    public byte[] SidModels { get; set; } = [0, 0, 0];
    public ushort[] SidAddresses { get; set; } = [0xD400, 0, 0];
    /// <summary>0=Unknown, 1=PAL, 2=NTSC, 3=Both.</summary>
    public byte Clock { get; set; } = 1;
    public int SubtuneCount { get; set; } = 1;
    public int StartSubtune { get; set; } = 0;
    public int ActiveSubtune { get; set; } = 0;
    /// <summary>0=Silence, 1=Loop, 2=Fallback.</summary>
    public byte EndKind { get; set; }
    public double DurationSec { get; set; } = 180.0;
    public double LoopStartSec { get; set; }
    public double LoopEndSec { get; set; }

    public SidFileSpec Clone() => new()
    {
        Path = Path,
        Format = Format,
        Version = Version,
        Title = Title,
        Author = Author,
        Released = Released,
        Md5 = Md5,
        NumSids = NumSids,
        SidModels = (byte[])SidModels.Clone(),
        SidAddresses = (ushort[])SidAddresses.Clone(),
        Clock = Clock,
        SubtuneCount = SubtuneCount,
        StartSubtune = StartSubtune,
        ActiveSubtune = ActiveSubtune,
        EndKind = EndKind,
        DurationSec = DurationSec,
        LoopStartSec = LoopStartSec,
        LoopEndSec = LoopEndSec,
    };
}

public sealed class StandaloneSongSpec
{
    public double Bpm { get; set; } = 120.0;
    public int Bars { get; set; } = 16;
    public int TsNum { get; set; } = 4;
    public int TsDen { get; set; } = 4;
    public int RowsPerBeat { get; set; } = 4;
    public string? ImportedSngPath { get; set; }
    public int ImportedSngSubtuneIndex { get; set; }
    public MutableArrangementData? Arrangement { get; set; }

    public int BarRows => Math.Max(4, Math.Clamp(TsNum, 2, 12) * Math.Clamp(RowsPerBeat, 2, 8));
    public int TotalRows => Math.Max(BarRows, Math.Clamp(Bars, 1, 256) * BarRows);
    public double SecPerRow => 60.0 / Math.Clamp(Bpm, 40.0, 240.0) / Math.Clamp(RowsPerBeat, 2, 8);

    public StandaloneSongSpec Clone() => new()
    {
        Bpm = Bpm,
        Bars = Bars,
        TsNum = TsNum,
        TsDen = TsDen,
        RowsPerBeat = RowsPerBeat,
        ImportedSngPath = ImportedSngPath,
        ImportedSngSubtuneIndex = ImportedSngSubtuneIndex,
        Arrangement = Arrangement?.Clone(),
    };
}

public sealed class TrackerBookmark
{
    public int Row { get; set; }
    public string Label { get; set; } = "";

    public TrackerBookmark Clone() => new() { Row = Row, Label = Label };
}

public sealed class ChordTrackEntry
{
    public int Bar { get; set; } = 1;
    public string Symbol { get; set; } = "";

    public ChordTrackEntry Clone() => new() { Bar = Bar, Symbol = Symbol };
}

public sealed class SubtuneEntry
{
    public string Name { get; set; } = "Main";
    public StandaloneSongSpec? StandaloneSong { get; set; }
    public MutableArrangementData? MutableArrangement { get; set; }
    public List<TrackerCellOverride> TrackerOverrides { get; set; } = [];
    public List<TrackerBookmark> Bookmarks { get; set; } = [];
    public List<ChordTrackEntry> Chords { get; set; } = [];
    public int?[]? ChannelPatternLens { get; set; }

    public SubtuneEntry Clone() => new()
    {
        Name = Name,
        StandaloneSong = StandaloneSong?.Clone(),
        MutableArrangement = MutableArrangement?.Clone(),
        TrackerOverrides = TrackerOverrides.Select(o => o.Clone()).ToList(),
        Bookmarks = Bookmarks.Select(b => b.Clone()).ToList(),
        Chords = Chords.Select(c => c.Clone()).ToList(),
        ChannelPatternLens = ChannelPatternLens?.ToArray(),
    };
}

public sealed record ConversionOptions
{
    public string MidiPath { get; set; } = "";
    public string? SngPath { get; set; }
    public string? SongTitle { get; set; }
    public string? Author { get; set; }
    public string? Copyright { get; set; }
    public int? TrackerTempo { get; set; }
    public int? PatternLen { get; set; }
    public int?[]? ChannelPatternLens { get; set; }
    public AccompanimentMode Accompany { get; set; } = AccompanimentMode.Auto;
    public string AccompanyStyle { get; set; } = "auto";
    /// <summary>Print / show the conversion fidelity report after the conversion.</summary>
    public bool FidelityReport { get; set; }
    public bool Autotune { get; set; }
    public bool AutotuneAlways { get; set; }
    public string? SoundFontPath { get; set; }
    public SidFontStack? SidFontStack { get; set; }
    public string? SidFontPath { get; set; }
    public AudioRefMap? AudioRefMap { get; set; }
    public string? AudioRefMapPath { get; set; }
    public SidChipModel SidModel { get; set; } = SidChipModel.Mos8580;
    public SidChipModel[]? SidModels { get; set; }
    public int NumSids { get; set; } = 1;
    public int Sid2Address { get; set; } = 0xD420;
    public StereoStageMode StereoStage { get; set; } = StereoStageMode.Orchestral;
    /// <summary>0 = Mono, 1 = VICE Hardware Stereo (100/0), 2 = Headphone Crossfeed (85/25).</summary>
    public int ViceStereoPreviewMode { get; set; }
    public bool ViceStereoPreview
    {
        get => ViceStereoPreviewMode > 0;
        set => ViceStereoPreviewMode = value ? Math.Max(1, ViceStereoPreviewMode) : 0;
    }
    public int? MaxRamBytes { get; set; }
    public bool NoMasterVol { get; set; }
    public int Multispeed { get; set; } = 1;
    public bool? Reverb { get; set; }
    public VoiceAllocationMode VoiceAlloc { get; set; } = VoiceAllocationMode.Auto;
    public ArpeggioPolicy ArpeggioPolicy { get; set; } = ArpeggioPolicy.Auto;
    public double Brightness { get; set; }
    public FilterRoutingMode FilterRouting { get; set; } = FilterRoutingMode.Auto;
    public AudibilityMode AudibilityMode { get; set; } = AudibilityMode.Conservative;
    public bool Layering { get; set; } = true;
    public AutotuneEffort? AutotuneEffort { get; set; }
    public int AutotuneIterations { get; set; } = 140;
    public int AutotuneSeed { get; set; } = 1364;
    public string? Gt2RelocPath { get; set; }
    public string? Zx02Path { get; set; }
    public int? Strophes { get; set; }
    public VideoStandard VideoStandard { get; set; } = VideoStandard.Pal;
    public IReadOnlyList<TrackOverride>? TrackOverrides { get; set; }
    public IReadOnlyList<StrophePlanEntry>? StrophePlan { get; set; }
    public IReadOnlyList<TrackerCellOverride>? TrackerOverrides { get; set; }
    public IReadOnlyList<SubtuneEntry>? Subtunes { get; set; }
    public StandaloneSongSpec? StandaloneSong { get; set; }
    public SidFileSpec? SidFile { get; set; }
    public MutableArrangementData? MutableArrangement { get; set; }
    public ProjectInstrumentsData? CustomInstruments { get; set; }

    public ConversionOptions DeepClone() => this with
    {
        SidModels = SidModels?.ToArray(),
        ChannelPatternLens = ChannelPatternLens?.ToArray(),
        Subtunes = Subtunes?.Select(s => s.Clone()).ToList(),
        StandaloneSong = StandaloneSong?.Clone(),
        SidFile = SidFile?.Clone(),
        MutableArrangement = MutableArrangement?.Clone(),
    };
}

/// <summary>
/// How faithfully a conversion kept the source material, from quantities the pipeline measures directly:
/// the share of the source's melodic notes that were scored into the song and the size of the result.
/// Audio agreement with the SoundFont rendering is measured separately (see <c>SidAudioVerifier</c>).
/// </summary>
public sealed class ConversionFidelityReport
{
    /// <summary>Share of source MIDI notes placed into the song (melodic notes, or total notes for drum-only MIDIs), in [0, 1].</summary>
    public double NoteRetention { get; init; }

    /// <summary>Uncompressed relocated C64 RAM size in bytes (comparable against <see cref="RamBudgetBytes"/>), or 0 when relocation did not run.</summary>
    public int RelocatedBytes { get; init; }

    /// <summary>ZX02-compressed size of the relocated song in bytes, or 0 when no ZX02 output was produced.</summary>
    public int FootprintBytes { get; init; }

    /// <summary>Configured C64 RAM budget for the song in bytes, if any.</summary>
    public int? RamBudgetBytes { get; init; }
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
    public ConversionFidelityReport? FidelityReport { get; init; }
    public bool RelocSucceeded { get; init; }
}

/// <summary>
/// Routing rule for a virtual combo-instrument variant slot (maps MIDI pitch, velocity,
/// duration, and articulation ranges onto a concrete GT2 <see cref="InstrumentDef"/> slot).
/// </summary>
public sealed record InstrumentVariantRule
{
    public int GroupId { get; init; }
    public string GroupName { get; init; } = "";
    public int MinPitch { get; init; } = 0;
    public int MaxPitch { get; init; } = 127;
    public int MinVelocity { get; init; } = 1;
    public int MaxVelocity { get; init; } = 127;
    public float MinDurationSec { get; init; } = 0f;
    public float MaxDurationSec { get; init; } = 99f;
    public string Articulation { get; init; } = "any"; // "any" | "retrigger" | "legato"

    public string RegisterPreset => (MinPitch, MaxPitch) switch
    {
        (0, 127) => "any",
        (0, 54) => "low",
        (55, 72) => "mid",
        (73, 127) => "high",
        _ => "custom",
    };

    public string VelocityPreset => (MinVelocity, MaxVelocity) switch
    {
        (1, 127) => "any",
        (1, 63) => "soft",
        (64, 99) => "mid",
        (100, 127) => "hard",
        _ => "custom",
    };

    public string DurationPreset
    {
        get
        {
            if (MinDurationSec <= 0.01f && MaxDurationSec >= 90f) return "any";
            if (MinDurationSec <= 0.01f && MathF.Abs(MaxDurationSec - 0.35f) < 0.02f) return "short";
            if (MathF.Abs(MinDurationSec - 0.35f) < 0.02f && MathF.Abs(MaxDurationSec - 1.50f) < 0.02f) return "long";
            if (MathF.Abs(MinDurationSec - 1.50f) < 0.02f && MaxDurationSec >= 90f) return "sustained";
            return "custom";
        }
    }

    public static (int Min, int Max) RegisterBounds(string preset) => preset switch
    {
        "low" => (0, 54),
        "mid" => (55, 72),
        "high" => (73, 127),
        _ => (0, 127),
    };

    public static (int Min, int Max) VelocityBounds(string preset) => preset switch
    {
        "soft" => (1, 63),
        "mid" => (64, 99),
        "hard" => (100, 127),
        _ => (1, 127),
    };

    public static (float Min, float Max) DurationBounds(string preset) => preset switch
    {
        "short" => (0f, 0.35f),
        "long" => (0.35f, 1.50f),
        "sustained" => (1.50f, 99f),
        _ => (0f, 99f),
    };

    public bool Matches(int pitch, int velocity, float durationSec, bool isLegato)
    {
        if (pitch < MinPitch || pitch > MaxPitch) return false;
        if (velocity < MinVelocity || velocity > MaxVelocity) return false;
        if (durationSec < MinDurationSec || durationSec > MaxDurationSec) return false;
        if (string.Equals(Articulation, "legato", StringComparison.OrdinalIgnoreCase) && !isLegato) return false;
        if (string.Equals(Articulation, "retrigger", StringComparison.OrdinalIgnoreCase) && isLegato) return false;
        return true;
    }

    public double SpecificityScore()
    {
        double pSpan = Math.Max(1, MaxPitch - MinPitch + 1) / 128.0;
        double vSpan = Math.Max(1, MaxVelocity - MinVelocity + 1) / 127.0;
        double dSpan = Math.Clamp((MaxDurationSec - MinDurationSec) / 99.0, 0.001, 1.0);
        double aFactor = string.Equals(Articulation, "any", StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.5;
        return pSpan * vSpan * dSpan * aFactor;
    }

    public string FormatBadge()
    {
        var parts = new List<string>(4);
        string rp = RegisterPreset;
        if (rp != "any") parts.Add(rp == "custom" ? $"P{MinPitch}-{MaxPitch}" : rp.ToUpperInvariant());
        string vp = VelocityPreset;
        if (vp != "any") parts.Add(vp == "custom" ? $"V{MinVelocity}-{MaxVelocity}" : vp.ToUpperInvariant());
        string dp = DurationPreset;
        if (dp != "any") parts.Add(dp == "custom" ? $"{MinDurationSec:0.##}-{MaxDurationSec:0.#}s" : dp.ToUpperInvariant());
        if (!string.Equals(Articulation, "any", StringComparison.OrdinalIgnoreCase))
            parts.Add(Articulation == "legato" ? "LEG" : "RTR");
        return parts.Count > 0 ? string.Join(" · ", parts) : "ALL";
    }
}
