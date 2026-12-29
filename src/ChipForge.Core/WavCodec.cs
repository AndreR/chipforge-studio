using System.Buffers.Binary;

namespace ChipForge.Core;

/// <summary>
/// 16-bit PCM mono WAV writer and signal statistics helpers.
/// </summary>
public static class WavCodec
{
    public static void WriteMonoPcm16(string path, uint sampleRate, ReadOnlySpan<float> samples)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        int dataBytes = samples.Length * 2;
        using var fs = File.Create(path);
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[0..4]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], 1); // mono
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[24..28], sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[28..32], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], 2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], 16);
        "data"u8.CopyTo(hdr[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[40..44], dataBytes);
        fs.Write(hdr);

        byte[] buf = new byte[Math.Min(Math.Max(dataBytes, 2), 16384)];
        int offset = 0;
        while (offset < samples.Length)
        {
            int count = Math.Min(samples.Length - offset, buf.Length / 2);
            for (int i = 0; i < count; i++)
            {
                float s = Math.Clamp(samples[offset + i], -1.0f, 1.0f);
                short pcm = (short)Math.Round(s * 32767.0f);
                BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(i * 2, 2), pcm);
            }
            fs.Write(buf, 0, count * 2);
            offset += count;
        }
    }

    public static (float Rms, float Peak) ComputeStats(ReadOnlySpan<float> mono)
    {
        if (mono.IsEmpty)
            return (0f, 0f);
        double sumSq = 0.0;
        float peak = 0f;
        for (int i = 0; i < mono.Length; i++)
        {
            float v = mono[i];
            sumSq += (double)v * v;
            float av = Math.Abs(v);
            if (av > peak)
                peak = av;
        }
        return ((float)Math.Sqrt(sumSq / mono.Length), peak);
    }
}
