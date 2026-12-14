namespace ChipForge.Core;

/// <summary>
/// Named GoatTracker 2 (GTS5/GTUltra) and MOS 6581/8580 hardware constants.
/// Replaces raw hex/integer literals across the core pipeline.
/// </summary>
public static class Gt2Constants
{
    // Note bytes in GoatTracker 2 pattern rows
    public const byte NoteMin = 0x60;       // C-0 (MIDI 12)
    public const byte NoteMax = 0xBC;       // G#7 (MIDI 104)
    public const byte NoteRest = 0xBD;      // ... (rest / continue)
    public const byte NoteKeyOff = 0xBE;    // === (gate off / release)
    public const byte NoteKeyOn = 0xBF;     // +++ (gate on)
    public const int MidiNoteOffset = 12;   // MIDI 12 == GT2 NoteMin (0x60)
    public const int MaxFreqTableIndex = 95;

    // Pattern FX commands (0x00 .. 0x0F are native GTS5; 0x00 with Data != 0 is inline arpeggio;
    // 0x10..0x11 are ChipForge extended sub-row FX lowered on .sng export)
    public const byte CmdNone = 0x00;
    public const byte CmdArpeggio = 0x00;
    public const byte CmdPortaUp = 0x01;
    public const byte CmdPortaDown = 0x02;
    public const byte CmdTonePorta = 0x03;
    public const byte CmdVibrato = 0x04;
    public const byte CmdSetAd = 0x05;
    public const byte CmdSetSr = 0x06;
    public const byte CmdSetWave = 0x07;
    public const byte CmdSetWavePtr = 0x08;
    public const byte CmdSetPulsePtr = 0x09;
    public const byte CmdSetFilterPtr = 0x0A;
    public const byte CmdStopFilter = 0x0B;
    public const byte CmdSetFilterCutoff = 0x0C;
    public const byte CmdSetMasterVol = 0x0D;
    public const byte CmdFunkTempo = 0x0E;
    public const byte CmdSetTempo = 0x0F;
    public const byte CmdNoteDelay = 0x10;
    public const byte CmdNoteCut = 0x11;

    // Hard GoatTracker 2 / greloc.c limits
    public const int MaxSubtunes = 32;
    public const int MaxPatterns = 208;
    public const int MaxPatternRows = 128;
    public const int MaxPackedPatternBytes = 255;
    public const int MaxInstruments = 63;
    public const int MaxTableRows = 255;
    public const int MaxOrderBytes = 254;
    public const int MaxRelocatedRamForE800 = 6138; // $E800..$FFF9 before $FFFA-$FFFF vectors
    public const int DefaultStandaloneC64RamBytes = 32768; // 32 KB standalone C64 SID tune budget ($1000..$8FFF)

    // SID control register ($D404) waveform/control bits
    public const byte WaveGate = 0x01;
    public const byte WaveSync = 0x02;
    public const byte WaveRingMod = 0x04;
    public const byte WaveTest = 0x08;
    public const byte WaveTri = 0x10;
    public const byte WaveSaw = 0x20;
    public const byte WavePulse = 0x40;
    public const byte WaveNoise = 0x80;
    public const byte FirstWaveTestGate = 0x09;

    // SID filter modes ($D418 upper nibble / FTBL)
    public const byte FilterLp = 0x90;
    public const byte FilterBp = 0xA0;
    public const byte FilterLpBp = 0xB0;
    public const byte FilterHp = 0xC0;
    public const byte FilterLpHp = 0xD0;
    public const byte FilterBpHp = 0xE0;
    public const byte FilterLpBpHp = 0xF0;

    // Table markers
    public const byte TableEndJump = 0xFF;
    public const byte DefaultGateTimer = 0x02;
    public const byte GateTimerNoHardRestart = 0x80;
    public const byte GateTimerNoGateOff = 0x40;

    // PSID v2/v3/v4 header offsets & flag bits
    public const int PsidHeaderMinBytes = 124;
    public const int PsidVersionOffset = 4;
    public const int PsidFlagsHighOffset = 0x76;
    public const int PsidFlagsLowOffset = 0x77;
    public const int PsidSecondSidAddrOffset = 0x7A;
    public const int PsidThirdSidAddrOffset = 0x7B;
    public const byte PsidModel8580Bits = 0x20;
    public const byte PsidModel6581Bits = 0x10;
}
