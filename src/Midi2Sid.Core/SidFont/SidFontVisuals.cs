using System.Buffers.Binary;

namespace Midi2Sid.Core.SidFont;

/// <summary>
/// Fixed-size 832-byte SF2 reference visual thumbnail record stored in <c>visuals.bin</c>:
/// 64-point RMS envelope curve + 32x24 ERB-band spectrogram (-60..0 dB quantized to 0..255).
/// </summary>
public sealed class SidFontVisualRecord
{
    public const int RmsLength = 64;
    public const int ErbTimeFrames = 32;
    public const int ErbBands = 24;
    public const int ErbLength = ErbTimeFrames * ErbBands; // 768
    public const int RecordSize = RmsLength + ErbLength;  // 832

    public byte[] RefRmsCurve { get; }
    public byte[] RefErbThumb { get; }

    public SidFontVisualRecord()
    {
        RefRmsCurve = new byte[RmsLength];
        RefErbThumb = new byte[ErbLength];
    }

    public SidFontVisualRecord(byte[] refRmsCurve, byte[] refErbThumb)
    {
        ArgumentNullException.ThrowIfNull(refRmsCurve);
        ArgumentNullException.ThrowIfNull(refErbThumb);
        if (refRmsCurve.Length != RmsLength)
            throw new ArgumentException($"RefRmsCurve must be {RmsLength} bytes, got {refRmsCurve.Length}.", nameof(refRmsCurve));
        if (refErbThumb.Length != ErbLength)
            throw new ArgumentException($"RefErbThumb must be {ErbLength} bytes, got {refErbThumb.Length}.", nameof(refErbThumb));

        RefRmsCurve = refRmsCurve;
        RefErbThumb = refErbThumb;
    }

    public SidFontVisualRecord Clone() =>
        new((byte[])RefRmsCurve.Clone(), (byte[])RefErbThumb.Clone());
}

/// <summary>
/// Binary codec and audio feature extractor for <c>visuals.bin</c> (<c>SDFV</c> v1 format).
/// </summary>
public static class SidFontVisuals
{
    public static ReadOnlySpan<byte> Magic => "SDFV"u8;
    public const ushort FormatVersion = 1;
    public const int HeaderSize = 12; // 4 magic + 2 version + 2 recordSize + 4 count

    // Exact 24-band ERB frequency edges (Hz) matching native midi2sid_dsp loss.rs / sid_model.rs
    private static readonly double[] ErbBandEdges =
    [
        30.0, 95.0, 150.0, 215.0, 290.0, 380.0,
        485.0, 610.0, 755.0, 925.0, 1125.0, 1360.0,
        1635.0, 1955.0, 2325.0, 2755.0, 3255.0, 3835.0,
        4510.0, 5295.0, 6205.0, 7260.0, 8490.0, 9920.0, 10800.0,
    ];

    public static void WriteTo(Stream stream, IReadOnlyList<SidFontVisualRecord> records)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);

        Span<byte> header = stackalloc byte[HeaderSize];
        Magic.CopyTo(header[..4]);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..6], FormatVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..8], SidFontVisualRecord.RecordSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..12], (uint)records.Count);
        stream.Write(header);

        for (int i = 0; i < records.Count; i++)
        {
            var rec = records[i];
            stream.Write(rec.RefRmsCurve, 0, SidFontVisualRecord.RmsLength);
            stream.Write(rec.RefErbThumb, 0, SidFontVisualRecord.ErbLength);
        }
    }

    public static byte[] ToBytes(IReadOnlyList<SidFontVisualRecord> records)
    {
        using var ms = new MemoryStream(HeaderSize + records.Count * SidFontVisualRecord.RecordSize);
        WriteTo(ms, records);
        return ms.ToArray();
    }

    public static List<SidFontVisualRecord> ReadFrom(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> header = stackalloc byte[HeaderSize];
        ReadExact(stream, header, "visuals.bin header");

        if (!header[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid visuals.bin magic (expected 'SDFV').");

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(header[4..6]);
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported visuals.bin version {version} (expected {FormatVersion}).");

        ushort recordSize = BinaryPrimitives.ReadUInt16LittleEndian(header[6..8]);
        if (recordSize != SidFontVisualRecord.RecordSize)
            throw new InvalidDataException($"Unsupported visuals.bin record size {recordSize} (expected {SidFontVisualRecord.RecordSize}).");

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            long needed = (long)count * SidFontVisualRecord.RecordSize;
            if (needed > remaining)
                throw new InvalidDataException($"Truncated visuals.bin: header declares {count} records ({needed} bytes), only {remaining} bytes available.");
        }

        var records = new List<SidFontVisualRecord>((int)Math.Min(count, 4096));
        for (uint i = 0; i < count; i++)
        {
            var rms = new byte[SidFontVisualRecord.RmsLength];
            var erb = new byte[SidFontVisualRecord.ErbLength];
            ReadExact(stream, rms, "visuals.bin RMS curve");
            ReadExact(stream, erb, "visuals.bin ERB thumbnail");
            records.Add(new SidFontVisualRecord(rms, erb));
        }
        return records;
    }

    public static List<SidFontVisualRecord> FromBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize)
            throw new InvalidDataException("visuals.bin is shorter than 12-byte SDFV header.");
        if (!data[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid visuals.bin magic (expected 'SDFV').");

        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(data[4..6]);
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported visuals.bin version {version} (expected {FormatVersion}).");

        ushort recordSize = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        if (recordSize != SidFontVisualRecord.RecordSize)
            throw new InvalidDataException($"Unsupported visuals.bin record size {recordSize} (expected {SidFontVisualRecord.RecordSize}).");

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        long needed = HeaderSize + (long)count * SidFontVisualRecord.RecordSize;
        if (data.Length < needed)
            throw new InvalidDataException($"Truncated visuals.bin: expected {needed} bytes for {count} records, got {data.Length}.");

        var records = new List<SidFontVisualRecord>((int)count);
        int pos = HeaderSize;
        for (uint i = 0; i < count; i++)
        {
            byte[] rms = data.Slice(pos, SidFontVisualRecord.RmsLength).ToArray();
            pos += SidFontVisualRecord.RmsLength;
            byte[] erb = data.Slice(pos, SidFontVisualRecord.ErbLength).ToArray();
            pos += SidFontVisualRecord.ErbLength;
            records.Add(new SidFontVisualRecord(rms, erb));
        }
        return records;
    }

    /// <summary>
    /// Computes the 64-point RMS curve (20 ms ticks up to 1.28 s, or spanned if longer)
    /// and 32x24 ERB spectrogram (-60..0 dB quantized to 0..255) from a mono reference WAV buffer.
    /// </summary>
    public static SidFontVisualRecord ComputeVisualRecord(ReadOnlySpan<float> refWav, int sampleRate)
    {
        var rmsCurve = new byte[SidFontVisualRecord.RmsLength];
        var erbThumb = new byte[SidFontVisualRecord.ErbLength];

        if (refWav.IsEmpty || sampleRate <= 0)
            return new SidFontVisualRecord(rmsCurve, erbThumb);

        // 1. 64-point RMS curve (20-ms ticks for <= 1.28 s; stretched evenly if longer)
        int tick20Ms = Math.Max(1, sampleRate / 50);
        int rmsWin = Math.Max(tick20Ms, (refWav.Length + SidFontVisualRecord.RmsLength - 1) / SidFontVisualRecord.RmsLength);
        Span<double> rawRms = stackalloc double[SidFontVisualRecord.RmsLength];
        double maxRms = 0.0;
        for (int i = 0; i < SidFontVisualRecord.RmsLength; i++)
        {
            int start = i * rmsWin;
            if (start >= refWav.Length)
                break;
            int end = Math.Min(refWav.Length, start + rmsWin);
            double sumSq = 0.0;
            for (int s = start; s < end; s++)
            {
                double v = refWav[s];
                sumSq += v * v;
            }
            double rms = Math.Sqrt(sumSq / Math.Max(1, end - start));
            rawRms[i] = rms;
            if (rms > maxRms)
                maxRms = rms;
        }

        if (maxRms > 1e-8)
        {
            for (int i = 0; i < SidFontVisualRecord.RmsLength; i++)
            {
                int q = (int)Math.Round(rawRms[i] / maxRms * 255.0);
                rmsCurve[i] = (byte)Math.Clamp(q, 0, 255);
            }
        }

        // 2. 32 x 24 ERB spectrogram (-60..0 dB quantized to 0..255)
        int fftSize = NextPowerOfTwo(Math.Clamp(sampleRate / 20, 512, 4096));
        int numBins = fftSize / 2 + 1;
        double df = (double)sampleRate / fftSize;

        var hann = new double[fftSize];
        for (int i = 0; i < fftSize; i++)
            hann[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (fftSize - 1));

        var bandStart = new int[SidFontVisualRecord.ErbBands];
        var bandEnd = new int[SidFontVisualRecord.ErbBands];
        for (int b = 0; b < SidFontVisualRecord.ErbBands; b++)
        {
            int lo = Math.Clamp((int)Math.Floor(ErbBandEdges[b] / df), 1, numBins - 1);
            int hi = Math.Clamp((int)Math.Ceiling(ErbBandEdges[b + 1] / df), lo, numBins - 1);
            bandStart[b] = lo;
            bandEnd[b] = hi;
        }

        var re = new double[fftSize];
        var im = new double[fftSize];
        var powerGrid = new double[SidFontVisualRecord.ErbTimeFrames * SidFontVisualRecord.ErbBands];
        double maxBandPower = 0.0;

        for (int t = 0; t < SidFontVisualRecord.ErbTimeFrames; t++)
        {
            int center = (int)Math.Round((t + 0.5) * refWav.Length / SidFontVisualRecord.ErbTimeFrames);
            int frameStart = center - fftSize / 2;

            Array.Clear(re);
            Array.Clear(im);
            for (int i = 0; i < fftSize; i++)
            {
                int idx = frameStart + i;
                if ((uint)idx < (uint)refWav.Length)
                    re[i] = refWav[idx] * hann[i];
            }

            FftInPlace(re, im);

            int rowOff = t * SidFontVisualRecord.ErbBands;
            for (int b = 0; b < SidFontVisualRecord.ErbBands; b++)
            {
                int lo = bandStart[b];
                int hi = bandEnd[b];
                double sum = 0.0;
                for (int bin = lo; bin <= hi; bin++)
                {
                    double p = re[bin] * re[bin] + im[bin] * im[bin];
                    sum += p;
                }
                double meanPower = sum / Math.Max(1, hi - lo + 1);
                powerGrid[rowOff + b] = meanPower;
                if (meanPower > maxBandPower)
                    maxBandPower = meanPower;
            }
        }

        if (maxBandPower > 1e-18)
        {
            for (int i = 0; i < powerGrid.Length; i++)
            {
                double p = powerGrid[i];
                if (p <= 1e-18)
                {
                    erbThumb[i] = 0;
                    continue;
                }
                double db = 10.0 * Math.Log10(p / maxBandPower);
                if (db <= -60.0)
                    erbThumb[i] = 0;
                else if (db >= 0.0)
                    erbThumb[i] = 255;
                else
                    erbThumb[i] = (byte)Math.Clamp((int)Math.Round((db + 60.0) / 60.0 * 255.0), 0, 255);
            }
        }

        return new SidFontVisualRecord(rmsCurve, erbThumb);
    }

    private static void ReadExact(Stream stream, Span<byte> dest, string context)
    {
        int total = 0;
        while (total < dest.Length)
        {
            int n = stream.Read(dest[total..]);
            if (n <= 0)
                throw new EndOfStreamException($"Unexpected end of stream while reading {context}.");
            total += n;
        }
    }

    private static int NextPowerOfTwo(int v)
    {
        int p = 1;
        while (p < v)
            p <<= 1;
        return p;
    }

    private static void FftInPlace(double[] re, double[] im)
    {
        int n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1)
                j ^= bit;
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wLenRe = Math.Cos(ang);
            double wLenIm = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int j = 0; j < half; j++)
                {
                    int uIdx = i + j;
                    int vIdx = uIdx + half;
                    double tRe = re[vIdx] * wRe - im[vIdx] * wIm;
                    double tIm = re[vIdx] * wIm + im[vIdx] * wRe;

                    re[vIdx] = re[uIdx] - tRe;
                    im[vIdx] = im[uIdx] - tIm;
                    re[uIdx] += tRe;
                    im[uIdx] += tIm;

                    double nextWRe = wRe * wLenRe - wIm * wLenIm;
                    wIm = wRe * wLenIm + wIm * wLenRe;
                    wRe = nextWRe;
                }
            }
        }
    }
}
