using System.Buffers.Binary;
using System.Text;
using ChipForge.Core;

namespace ChipForge.Tests;

/// <summary>
/// Shared IEEE-float WAV fixture writer for Core diagnostic tests.
/// </summary>
internal static class TestWavHelper
{
    public static void WriteFloatWav(string path, float[] samples, uint sampleRate)
    {
        int dataBytes = samples.Length * 4;
        var buf = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(buf.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(buf.AsSpan(8, 4));
        "fmt "u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20, 2), 3); // IEEE float
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22, 2), 1); // mono
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), sampleRate * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(32, 2), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(34, 2), 32);
        "data"u8.CopyTo(buf.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(40, 4), dataBytes);
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(44 + i * 4, 4), samples[i]);
        File.WriteAllBytes(path, buf);
    }
}

/// <summary>
/// Shared <see cref="IAutotuneHook"/> test double supporting static results or custom delegates.
/// </summary>
internal sealed class StubAutotuneHook : IAutotuneHook
{
    private readonly Func<AutotuneRequest, AutotuneResult> _handler;

    public StubAutotuneHook(AutotuneResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _handler = _ => result;
    }

    public StubAutotuneHook(Func<AutotuneRequest, AutotuneResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    public AutotuneResult AutotuneSongInstruments(AutotuneRequest request) => _handler(request);
}

/// <summary>
/// Shared Standard MIDI File (SMF) byte builder for unit and pipeline tests.
/// </summary>
internal static class TestMidiBuilder
{
    public static void WriteVarLen(List<byte> dst, int value)
    {
        uint v = (uint)Math.Max(0, value);
        var buf = new byte[5];
        int count = 0;
        buf[count++] = (byte)(v & 0x7F);
        while ((v >>= 7) > 0)
            buf[count++] = (byte)((v & 0x7F) | 0x80);
        for (int i = count - 1; i >= 0; i--)
            dst.Add(buf[i]);
    }

    public static byte[] MakeChunk(string tag, ReadOnlySpan<byte> payload)
    {
        if (tag.Length != 4)
            throw new ArgumentException("Chunk tag must be exactly 4 ASCII chars.", nameof(tag));

        var chunk = new byte[8 + payload.Length];
        Encoding.ASCII.GetBytes(tag, chunk.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32BigEndian(chunk.AsSpan(4, 4), payload.Length);
        payload.CopyTo(chunk.AsSpan(8));
        return chunk;
    }

    public static byte[] BuildSmf(ushort format, ushort division, params byte[][] trackBodies)
    {
        var header = new byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(0, 2), format);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2, 2), (ushort)trackBodies.Length);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4, 2), division);

        var file = new List<byte>();
        file.AddRange(MakeChunk("MThd", header));
        foreach (byte[] body in trackBodies)
            file.AddRange(MakeChunk("MTrk", body));
        return [.. file];
    }

    public static byte[] BuildSingleTrackSmf(ReadOnlySpan<byte> trackBody, ushort division = 480) =>
        BuildSmf(format: 0, division: division, trackBody.ToArray());

    public static byte[] BuildSimpleMelody(
        IReadOnlyList<int> notes,
        byte program = 73,
        byte channel = 0,
        byte velocity = 96,
        int noteDurTicks = 480,
        byte noteOffVelocity = 0,
        int tempoUs = 500_000,
        ushort division = 480,
        (byte Num, byte DenExp)? timeSig = null)
    {
        var trk = new List<byte>();
        if (timeSig is { } ts)
            trk.AddRange([0x00, 0xFF, 0x58, 0x04, ts.Num, ts.DenExp, 0x18, 0x08]);

        trk.AddRange([
            0x00, 0xFF, 0x51, 0x03,
            (byte)((tempoUs >> 16) & 0xFF),
            (byte)((tempoUs >> 8) & 0xFF),
            (byte)(tempoUs & 0xFF),
        ]);
        trk.AddRange([0x00, (byte)(0xC0 | (channel & 0x0F)), program]);

        foreach (int n in notes)
        {
            WriteVarLen(trk, 0);
            trk.AddRange([(byte)(0x90 | (channel & 0x0F)), (byte)n, velocity]);
            WriteVarLen(trk, noteDurTicks);
            trk.AddRange([(byte)(0x80 | (channel & 0x0F)), (byte)n, noteOffVelocity]);
        }

        trk.AddRange([0x00, 0xFF, 0x2F, 0x00]);
        return BuildSingleTrackSmf(trk.ToArray(), division);
    }

    public static string WriteTempSmf(ReadOnlySpan<byte> trackBody, ushort division = 480, string prefix = "cf_smf")
    {
        string path = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}.mid");
        File.WriteAllBytes(path, BuildSingleTrackSmf(trackBody, division));
        return path;
    }
}
