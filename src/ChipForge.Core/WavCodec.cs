using System.Buffers.Binary;

namespace ChipForge.Core;

/// <summary>
/// Shared RIFF/WAVE reader and writer supporting 8/16/24/32-bit PCM, 32/64-bit IEEE float,
/// WAVE_FORMAT_EXTENSIBLE (<c>0xFFFE</c>), mono downmix, stereo extraction, 16-bit PCM mono export,
/// and signal statistics helpers.
/// </summary>
public static class WavCodec
{
    private readonly record struct WavChunkLayout(
        ushort AudioFormat,
        ushort Channels,
        uint SampleRate,
        ushort BitsPerSample,
        int DataOffset,
        int DataSize);

    /// <summary>
    /// Decodes a RIFF/WAVE byte span into a mono float buffer and sample rate.
    /// </summary>
    public static (float[] Samples, int SampleRate) DecodeMono(ReadOnlySpan<byte> bytes)
    {
        var layout = ParseHeader(bytes, sourceLabel: null);
        int bytesPerSample = layout.BitsPerSample / 8;
        int frameBytes = bytesPerSample * layout.Channels;
        int frameCount = layout.DataSize / frameBytes;

        var mono = new float[frameCount];
        var data = bytes.Slice(layout.DataOffset, frameCount * frameBytes);

        for (int f = 0; f < frameCount; f++)
        {
            double sum = 0.0;
            int fBase = f * frameBytes;
            for (int c = 0; c < layout.Channels; c++)
            {
                int sOff = fBase + c * bytesPerSample;
                sum += ReadSample(data.Slice(sOff, bytesPerSample), layout.AudioFormat, layout.BitsPerSample);
            }
            mono[f] = (float)(sum / layout.Channels);
        }

        return (mono, (int)layout.SampleRate);
    }

    /// <summary>
    /// Reads a WAV file from disk into separate Left and Right float buffers (duplicating mono to both channels).
    /// </summary>
    public static (float[] Left, float[] Right, uint SampleRate) ReadStereoFloat(string wavPath)
    {
        byte[] bytes = File.ReadAllBytes(wavPath);
        var layout = ParseHeader(bytes, wavPath);
        int bytesPerSample = layout.BitsPerSample / 8;
        int frameBytes = bytesPerSample * layout.Channels;
        int frames = layout.DataSize / frameBytes;

        var left = new float[frames];
        var right = new float[frames];
        var data = bytes.AsSpan(layout.DataOffset, frames * frameBytes);

        for (int f = 0; f < frames; f++)
        {
            int fBase = f * frameBytes;
            float l = ReadSample(data.Slice(fBase, bytesPerSample), layout.AudioFormat, layout.BitsPerSample);
            float r = layout.Channels >= 2
                ? ReadSample(data.Slice(fBase + bytesPerSample, bytesPerSample), layout.AudioFormat, layout.BitsPerSample)
                : l;
            left[f] = l;
            right[f] = r;
        }

        return (left, right, layout.SampleRate);
    }

    /// <summary>
    /// Writes a mono 16-bit PCM RIFF/WAVE file to <paramref name="path"/>.
    /// </summary>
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

        byte[] buf = new byte[Math.Min(Math.Max(2, dataBytes), 16384)];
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

    private static WavChunkLayout ParseHeader(ReadOnlySpan<byte> bytes, string? sourceLabel)
    {
        string suffix = sourceLabel is null ? string.Empty : $" ({sourceLabel})";
        if (bytes.Length < 12)
            throw new InvalidDataException($"Invalid WAV file: header too short{suffix}.");
        if (!bytes[..4].SequenceEqual("RIFF"u8) || !bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException($"Invalid WAV file: missing RIFF/WAVE signature{suffix}.");

        ushort audioFormat = 0;
        ushort channels = 0;
        uint sampleRate = 0;
        ushort bitsPerSample = 0;
        bool hasFmt = false;
        int dataOffset = -1;
        int dataSize = 0;

        int pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            var chunkId = bytes.Slice(pos, 4);
            uint chunkLenU = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
            pos += 8;
            int chunkLen = (int)Math.Min((ulong)chunkLenU, (ulong)(bytes.Length - pos));

            if (chunkId.SequenceEqual("fmt "u8))
            {
                if (chunkLen < 16)
                    throw new InvalidDataException($"Invalid WAV file: fmt chunk truncated{suffix}.");

                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(pos, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(pos + 2, 2));
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(pos + 14, 2));

                if (audioFormat == 0xFFFE && chunkLen >= 40)
                    audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(pos + 24, 2));

                hasFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = pos;
                dataSize = chunkLen;
                if (hasFmt)
                    break;
            }

            pos += chunkLen + (chunkLen & 1);
        }

        if (!hasFmt || dataOffset < 0)
            throw new InvalidDataException($"Invalid WAV file: missing fmt or data chunk{suffix}.");
        if (channels < 1 || sampleRate == 0)
            throw new InvalidDataException($"Invalid WAV format{suffix}: channels={channels}, sampleRate={sampleRate}.");
        if (audioFormat is not (1 or 3))
            throw new NotSupportedException($"Unsupported WAV audio format {audioFormat}{suffix} (expected PCM=1 or IEEE Float=3).");

        int bytesPerSample = bitsPerSample / 8;
        int frameBytes = bytesPerSample * channels;
        if (bytesPerSample <= 0 || frameBytes <= 0 || (bitsPerSample % 8) != 0)
            throw new InvalidDataException($"Invalid WAV bit depth{suffix}: {bitsPerSample}.");

        return new WavChunkLayout(audioFormat, channels, sampleRate, bitsPerSample, dataOffset, dataSize);
    }

    private static float ReadSample(ReadOnlySpan<byte> slice, ushort audioFormat, ushort bitsPerSample)
    {
        if (audioFormat == 1)
        {
            return bitsPerSample switch
            {
                8 => (slice[0] - 128) / 128.0f,
                16 => BinaryPrimitives.ReadInt16LittleEndian(slice) / 32768.0f,
                24 => ((slice[0] | (slice[1] << 8) | ((sbyte)slice[2] << 16))) / 8_388_608.0f,
                32 => BinaryPrimitives.ReadInt32LittleEndian(slice) / 2_147_483_648.0f,
                _ => throw new NotSupportedException($"Unsupported PCM bit depth: {bitsPerSample}."),
            };
        }

        return bitsPerSample switch
        {
            32 => BinaryPrimitives.ReadSingleLittleEndian(slice),
            64 => (float)BinaryPrimitives.ReadDoubleLittleEndian(slice),
            _ => throw new NotSupportedException($"Unsupported IEEE Float bit depth: {bitsPerSample}."),
        };
    }
}
