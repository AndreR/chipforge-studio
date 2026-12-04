using System.Buffers.Binary;
using System.Text;

namespace ChipForge.Tools.Common;

/// <summary>
/// Minimal 16-bit PCM mono WAV writer and audio signal stats helper.
/// </summary>
public static class Wav
{
    public static void Write16(string path, float[] mono, int sr)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        int dataBytes = mono.Length * 2;
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.ASCII, leaveOpen: false);

        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);           // PCM chunk size
        bw.Write((short)1);     // PCM format
        bw.Write((short)1);     // Mono
        bw.Write(sr);
        bw.Write(sr * 2);       // Byte rate
        bw.Write((short)2);     // Block align
        bw.Write((short)16);    // Bits per sample
        bw.Write("data"u8);
        bw.Write(dataBytes);

        Span<byte> sampleBuf = stackalloc byte[2];
        for (int i = 0; i < mono.Length; i++)
        {
            float clamped = Math.Clamp(mono[i], -1.0f, 1.0f);
            short pcm = (short)Math.Round(clamped * 32767.0f);
            BinaryPrimitives.WriteInt16LittleEndian(sampleBuf, pcm);
            fs.Write(sampleBuf);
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
