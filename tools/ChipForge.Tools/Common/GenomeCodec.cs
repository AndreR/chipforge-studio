using System.Runtime.InteropServices;
using ChipForge.Core;

namespace ChipForge.Tools.Common;

public sealed record WtRowDto(string Wave, string Note);

public sealed record GenomeDto(
    string Ad,
    string Sr,
    string GateTimer,
    string FirstWave,
    byte RoleCh,
    byte HasVib,
    byte VibDelay,
    byte VibCmp,
    byte VibShift,
    byte WtLen,
    sbyte WtLoop,
    List<WtRowDto> WtRows,
    string PtInit,
    byte PtAttTicks,
    sbyte PtAttDelta,
    byte PtLfoTicks,
    byte PtLfoSpeed,
    float RingModRatio,
    float MaxGateSec,
    int DurRows,
    string Hex);

/// <summary>
/// Serialization helpers for <see cref="NativeSidGenome"/> (raw struct bytes + decoded GT2 fields).
/// </summary>
public static class GenomeCodec
{
    public static unsafe byte[] ToBytes(NativeSidGenome genome)
    {
        var bytes = new byte[sizeof(NativeSidGenome)];
        MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref genome, 1)).CopyTo(bytes);
        return bytes;
    }

    public static string ToHex(NativeSidGenome genome) =>
        Convert.ToHexString(ToBytes(genome)).ToLowerInvariant();

    public static unsafe NativeSidGenome FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != sizeof(NativeSidGenome))
            throw new ArgumentException($"Expected {sizeof(NativeSidGenome)} bytes for NativeSidGenome, got {bytes.Length}.", nameof(bytes));
        NativeSidGenome genome = default;
        bytes.CopyTo(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref genome, 1)));
        return genome;
    }

    public static NativeSidGenome FromHex(string hex) =>
        FromBytes(Convert.FromHexString(hex));

    public static unsafe NativeSidGenome FromDto(GenomeDto dto)
    {
        if (!string.IsNullOrWhiteSpace(dto.Hex))
            return FromHex(dto.Hex);

        var g = new NativeSidGenome
        {
            Ad = ParseHexByte(dto.Ad),
            Sr = ParseHexByte(dto.Sr),
            GateTimer = ParseHexByte(dto.GateTimer),
            FirstWave = ParseHexByte(dto.FirstWave),
            RoleCh = dto.RoleCh,
            HasVib = dto.HasVib,
            VibDelay = dto.VibDelay,
            VibCmp = dto.VibCmp,
            VibShift = dto.VibShift,
            WtLen = (byte)Math.Clamp(dto.WtRows.Count, 0, 16),
            WtLoop = dto.WtLoop,
            PtInit = ParseHexUShort(dto.PtInit),
            PtAttTicks = dto.PtAttTicks,
            PtAttDelta = dto.PtAttDelta,
            PtLfoTicks = dto.PtLfoTicks,
            PtLfoSpeed = dto.PtLfoSpeed,
            RingModRatio = dto.RingModRatio,
            MaxGateSec = dto.MaxGateSec,
            DurRows = dto.DurRows,
        };
        for (int i = 0; i < dto.WtRows.Count && i < 16; i++)
        {
            g.WtWave[i] = ParseHexByte(dto.WtRows[i].Wave);
            g.WtNote[i] = ParseHexByte(dto.WtRows[i].Note);
        }
        return g;
    }

    private static byte ParseHexByte(string s)
    {
        string trimmed = s.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return Convert.ToByte(trimmed[2..], 16);
        return byte.Parse(trimmed);
    }

    private static ushort ParseHexUShort(string s)
    {
        string trimmed = s.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return Convert.ToUInt16(trimmed[2..], 16);
        return ushort.Parse(trimmed);
    }

    public static unsafe GenomeDto ToDto(NativeSidGenome g)
    {
        int wtCount = Math.Clamp((int)g.WtLen, 0, 16);
        var wtRows = new List<WtRowDto>(wtCount);
        for (int i = 0; i < wtCount; i++)
            wtRows.Add(new WtRowDto($"0x{g.WtWave[i]:X2}", $"0x{g.WtNote[i]:X2}"));

        return new GenomeDto(
            Ad: $"0x{g.Ad:X2}",
            Sr: $"0x{g.Sr:X2}",
            GateTimer: $"0x{g.GateTimer:X2}",
            FirstWave: $"0x{g.FirstWave:X2}",
            RoleCh: g.RoleCh,
            HasVib: g.HasVib,
            VibDelay: g.VibDelay,
            VibCmp: g.VibCmp,
            VibShift: g.VibShift,
            WtLen: g.WtLen,
            WtLoop: g.WtLoop,
            WtRows: wtRows,
            PtInit: $"0x{g.PtInit:X3}",
            PtAttTicks: g.PtAttTicks,
            PtAttDelta: g.PtAttDelta,
            PtLfoTicks: g.PtLfoTicks,
            PtLfoSpeed: g.PtLfoSpeed,
            RingModRatio: g.RingModRatio,
            MaxGateSec: g.MaxGateSec,
            DurRows: g.DurRows,
            Hex: ToHex(g));
    }

    public static string FormatWtRowsCompact(GenomeDto dto) =>
        string.Join(";", dto.WtRows.Select(r => $"{r.Wave}:{r.Note}"));
}

public sealed record FilterDto(
    byte FiltEnabled,
    string FiltMode,
    string FiltCutoff,
    byte FiltRes,
    string FiltVoiceMask,
    string FiltEnvStart,
    byte FiltEnvTicks,
    sbyte FiltEnvStep,
    sbyte FiltEnvDelta,
    byte FiltLfoTicks,
    byte FiltLfoSpeed);

public static class FilterCodec
{
    public static FilterDto ToDto(NativeFilterSpec f) => new(
        FiltEnabled: f.FiltEnabled,
        FiltMode: $"0x{f.FiltMode:X2}",
        FiltCutoff: $"0x{f.FiltCutoff:X2}",
        FiltRes: f.FiltRes,
        FiltVoiceMask: $"0x{f.FiltVoiceMask:X2}",
        FiltEnvStart: $"0x{f.FiltEnvStart:X2}",
        FiltEnvTicks: f.FiltEnvTicks,
        FiltEnvStep: f.FiltEnvStep,
        FiltEnvDelta: f.FiltEnvDelta,
        FiltLfoTicks: f.FiltLfoTicks,
        FiltLfoSpeed: f.FiltLfoSpeed);

    public static NativeFilterSpec FromDto(FilterDto dto) => new()
    {
        FiltEnabled = dto.FiltEnabled,
        FiltMode = ParseHexByte(dto.FiltMode),
        FiltCutoff = ParseHexByte(dto.FiltCutoff),
        FiltRes = dto.FiltRes,
        FiltVoiceMask = ParseHexByte(dto.FiltVoiceMask),
        FiltEnvStart = ParseHexByte(dto.FiltEnvStart),
        FiltEnvTicks = dto.FiltEnvTicks,
        FiltEnvStep = dto.FiltEnvStep,
        FiltEnvDelta = dto.FiltEnvDelta,
        FiltLfoTicks = dto.FiltLfoTicks,
        FiltLfoSpeed = dto.FiltLfoSpeed,
    };

    private static byte ParseHexByte(string s)
    {
        string trimmed = s.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return Convert.ToByte(trimmed[2..], 16);
        return byte.Parse(trimmed);
    }
}
