using System.Runtime.InteropServices;
using Midi2Sid.Core;

namespace Midi2Sid.Tools.Common;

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
