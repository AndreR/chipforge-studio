using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ChipForge.Core.SidFont;

/// <summary>
/// Fixed-size 36,992-byte SF2 reference visual record stored in <c>visuals.bin</c> (<c>SDFV</c> v3,
/// delta-coded 128-point RMS envelope + Paeth-row-filtered 256x144 log-frequency spectrogram).
/// </summary>
public sealed class SidFontVisualRecord
{
    public const int RmsLength = 128;
    public const int ErbTimeFrames = 256;
    public const int ErbBands = 144;
    public const int ErbLength = ErbTimeFrames * ErbBands; // 36,864
    public const int RecordSize = RmsLength + ErbLength;  // 36,992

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

public readonly record struct SidFontVisualMetrics(float SpecDeltaDb, float SpecCorr2D);

/// <summary>
/// Binary codec and audio feature extractor for <c>visuals.bin</c> (<c>SDFV</c> v3: lossless delta+Paeth prefiltered records).
/// </summary>
public static class SidFontVisuals
{
    public static ReadOnlySpan<byte> Magic => "SDFV"u8;
    public const ushort FormatVersion = 3;
    public const int HeaderSize = 12; // 4 magic + 2 version + 2 recordSize + 4 count
    public const int FftSize = 1024;
    public const double MinFreqHz = 30.0;
    public const double MaxFreqHz = 10800.0;

    // 145 log-spaced frequency edges (144 bands) from 30 Hz to 10800 Hz.
    private static readonly double[] LogBandEdges = BuildLogBandEdges();

    private static double[] BuildLogBandEdges()
    {
        var edges = new double[SidFontVisualRecord.ErbBands + 1];
        double ratio = MaxFreqHz / MinFreqHz;
        for (int i = 0; i <= SidFontVisualRecord.ErbBands; i++)
            edges[i] = MinFreqHz * Math.Pow(ratio, (double)i / SidFontVisualRecord.ErbBands);
        return edges;
    }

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

        byte[] encoded = ArrayPool<byte>.Shared.Rent(SidFontVisualRecord.RecordSize);
        try
        {
            for (int i = 0; i < records.Count; i++)
            {
                EncodeRecordPaeth(records[i], encoded.AsSpan(0, SidFontVisualRecord.RecordSize));
                stream.Write(encoded, 0, SidFontVisualRecord.RecordSize);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(encoded);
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
        ushort recordSize = BinaryPrimitives.ReadUInt16LittleEndian(header[6..8]);
        if (version != FormatVersion || recordSize != SidFontVisualRecord.RecordSize)
            throw new InvalidDataException($"Unsupported visuals.bin version/recordSize ({version}/{recordSize}; expected {FormatVersion}/{SidFontVisualRecord.RecordSize}).");

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            long needed = (long)count * SidFontVisualRecord.RecordSize;
            if (needed > remaining)
                throw new InvalidDataException($"Truncated visuals.bin: header declares {count} records ({needed} bytes), only {remaining} bytes available.");
        }

        var records = new List<SidFontVisualRecord>((int)Math.Min(count, 4096));
        byte[] encoded = ArrayPool<byte>.Shared.Rent(SidFontVisualRecord.RecordSize);
        try
        {
            for (uint i = 0; i < count; i++)
            {
                ReadExact(stream, encoded.AsSpan(0, SidFontVisualRecord.RecordSize), "visuals.bin record");
                records.Add(DecodeRecordPaeth(encoded.AsSpan(0, SidFontVisualRecord.RecordSize)));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(encoded);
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
        ushort recordSize = BinaryPrimitives.ReadUInt16LittleEndian(data[6..8]);
        if (version != FormatVersion || recordSize != SidFontVisualRecord.RecordSize)
            throw new InvalidDataException($"Unsupported visuals.bin version/recordSize ({version}/{recordSize}; expected {FormatVersion}/{SidFontVisualRecord.RecordSize}).");

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[8..12]);
        long needed = HeaderSize + (long)count * SidFontVisualRecord.RecordSize;
        if (data.Length < needed)
            throw new InvalidDataException($"Truncated visuals.bin: expected {needed} bytes for {count} records, got {data.Length}.");

        var records = new List<SidFontVisualRecord>((int)count);
        int pos = HeaderSize;
        for (uint i = 0; i < count; i++)
        {
            records.Add(DecodeRecordPaeth(data.Slice(pos, SidFontVisualRecord.RecordSize)));
            pos += SidFontVisualRecord.RecordSize;
        }
        return records;
    }

    /// <summary>
    /// Computes the canonical SHA-256 hex digest over the raw unfiltered 36,992-byte record bytes
    /// (independent of container compression or row-filtering).
    /// </summary>
    public static string ComputeRecordSha256(SidFontVisualRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(record.RefRmsCurve);
        sha.AppendData(record.RefErbThumb);
        Span<byte> hash = stackalloc byte[32];
        sha.GetHashAndReset(hash);
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Encodes a single visual record using lossless delta coding (RMS) and PNG Paeth row filtering (256x144 spectrogram).
    /// </summary>
    public static void EncodeRecordPaeth(SidFontVisualRecord record, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (destination.Length < SidFontVisualRecord.RecordSize)
            throw new ArgumentException($"Destination must be at least {SidFontVisualRecord.RecordSize} bytes.", nameof(destination));

        ReadOnlySpan<byte> rms = record.RefRmsCurve;
        destination[0] = rms[0];
        for (int i = 1; i < SidFontVisualRecord.RmsLength; i++)
            destination[i] = unchecked((byte)(rms[i] - rms[i - 1]));

        ReadOnlySpan<byte> erb = record.RefErbThumb;
        const int w = SidFontVisualRecord.ErbBands;
        const int h = SidFontVisualRecord.ErbTimeFrames;
        const int baseOff = SidFontVisualRecord.RmsLength;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int a = x > 0 ? erb[row + x - 1] : 0;
                int b = y > 0 ? erb[row + x - w] : 0;
                int c = (x > 0 && y > 0) ? erb[row + x - w - 1] : 0;
                destination[baseOff + row + x] = unchecked((byte)(erb[row + x] - PaethPredictor(a, b, c)));
            }
        }
    }

    /// <summary>
    /// Decodes a single lossless delta+Paeth-filtered visual record back into raw bytes.
    /// </summary>
    public static SidFontVisualRecord DecodeRecordPaeth(ReadOnlySpan<byte> source)
    {
        if (source.Length < SidFontVisualRecord.RecordSize)
            throw new InvalidDataException($"Visual record shorter than {SidFontVisualRecord.RecordSize} bytes.");

        var rms = new byte[SidFontVisualRecord.RmsLength];
        rms[0] = source[0];
        for (int i = 1; i < SidFontVisualRecord.RmsLength; i++)
            rms[i] = unchecked((byte)(rms[i - 1] + source[i]));

        var erb = new byte[SidFontVisualRecord.ErbLength];
        const int w = SidFontVisualRecord.ErbBands;
        const int h = SidFontVisualRecord.ErbTimeFrames;
        const int baseOff = SidFontVisualRecord.RmsLength;
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int a = x > 0 ? erb[row + x - 1] : 0;
                int b = y > 0 ? erb[row + x - w] : 0;
                int c = (x > 0 && y > 0) ? erb[row + x - w - 1] : 0;
                erb[row + x] = unchecked((byte)(source[baseOff + row + x] + PaethPredictor(a, b, c)));
            }
        }
        return new SidFontVisualRecord(rms, erb);
    }

    /// <summary>
    /// Writes a single raw (unfiltered) record file for content-addressed caching.
    /// </summary>
    public static void WriteRawRecord(Stream stream, SidFontVisualRecord record)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(record);
        stream.Write(record.RefRmsCurve, 0, SidFontVisualRecord.RmsLength);
        stream.Write(record.RefErbThumb, 0, SidFontVisualRecord.ErbLength);
    }

    /// <summary>
    /// Reads a single raw (unfiltered) record file from content-addressed caching.
    /// </summary>
    public static SidFontVisualRecord ReadRawRecord(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var rms = new byte[SidFontVisualRecord.RmsLength];
        var erb = new byte[SidFontVisualRecord.ErbLength];
        ReadExact(stream, rms, "cached visual RMS curve");
        ReadExact(stream, erb, "cached visual spectrogram");
        return new SidFontVisualRecord(rms, erb);
    }

    private static int PaethPredictor(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    /// <summary>
    /// Computes active Log-Spectral Distance (in dB) and 2D Pearson structural correlation
    /// between an SF2 reference visual record and a rendered SID visual record.
    /// </summary>
    public static SidFontVisualMetrics ComputeSpectrogramMetrics(SidFontVisualRecord sf2, SidFontVisualRecord sid)
    {
        ArgumentNullException.ThrowIfNull(sf2);
        ArgumentNullException.ThrowIfNull(sid);

        int len = Math.Min(sf2.RefErbThumb.Length, sid.RefErbThumb.Length);
        if (len == 0)
            return new SidFontVisualMetrics(0f, 0f);

        const double dbScale = 60.0 / 255.0;
        double activeSqSum = 0.0;
        int activeCount = 0;

        double sumX = 0.0, sumY = 0.0;
        for (int i = 0; i < len; i++)
        {
            byte a = sf2.RefErbThumb[i];
            byte b = sid.RefErbThumb[i];
            sumX += a;
            sumY += b;
            if (a > 25 || b > 25)
            {
                double diffDb = (b - a) * dbScale;
                activeSqSum += diffDb * diffDb;
                activeCount++;
            }
        }

        float specDeltaDb = activeCount > 0
            ? (float)Math.Clamp(Math.Sqrt(activeSqSum / activeCount), 0.0, 60.0)
            : 0f;

        double meanX = sumX / len;
        double meanY = sumY / len;
        double cov = 0.0, varX = 0.0, varY = 0.0;
        for (int i = 0; i < len; i++)
        {
            double dx = sf2.RefErbThumb[i] - meanX;
            double dy = sid.RefErbThumb[i] - meanY;
            cov += dx * dy;
            varX += dx * dx;
            varY += dy * dy;
        }
        double denom = Math.Sqrt(varX * varY);
        float corr2D = denom > 1e-9 ? (float)Math.Clamp(cov / denom, -1.0, 1.0) : 0f;

        return new SidFontVisualMetrics(specDeltaDb, corr2D);
    }

    /// <summary>
    /// Computes the 128-point RMS curve and 256x144 log-frequency spectrogram (30..10800 Hz, -60..0 dB quantized to 0..255)
    /// from a mono reference WAV buffer.
    /// </summary>
    public static SidFontVisualRecord ComputeVisualRecord(ReadOnlySpan<float> refWav, int sampleRate)
    {
        var rmsCurve = new byte[SidFontVisualRecord.RmsLength];
        var erbThumb = new byte[SidFontVisualRecord.ErbLength];

        if (refWav.IsEmpty || sampleRate <= 0)
            return new SidFontVisualRecord(rmsCurve, erbThumb);

        // 1. 128-point RMS curve (20-ms ticks for <= 2.56 s; stretched evenly if longer)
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

        // 2. 256 x 144 log-spaced spectrogram (-60..0 dB quantized to 0..255) using 1024-pt Hann FFT
        const int fftSize = FftSize;
        int numBins = fftSize / 2 + 1;
        double df = (double)sampleRate / fftSize;

        var hann = new double[fftSize];
        for (int i = 0; i < fftSize; i++)
            hann[i] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * i / (fftSize - 1));

        var re = new double[fftSize];
        var im = new double[fftSize];
        var binPower = new double[numBins];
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

            for (int bin = 0; bin < numBins; bin++)
                binPower[bin] = re[bin] * re[bin] + im[bin] * im[bin];

            int rowOff = t * SidFontVisualRecord.ErbBands;
            for (int b = 0; b < SidFontVisualRecord.ErbBands; b++)
            {
                double fLo = LogBandEdges[b];
                double fHi = LogBandEdges[b + 1];
                double bandEnergy;

                if (fHi - fLo <= df)
                {
                    double centerHz = Math.Sqrt(fLo * fHi);
                    double binPos = centerHz / df;
                    int b0 = Math.Clamp((int)Math.Floor(binPos), 0, numBins - 1);
                    int b1 = Math.Clamp(b0 + 1, 0, numBins - 1);
                    double frac = Math.Clamp(binPos - b0, 0.0, 1.0);
                    bandEnergy = binPower[b0] * (1.0 - frac) + binPower[b1] * frac;
                }
                else
                {
                    int lo = Math.Clamp((int)Math.Ceiling(fLo / df), 1, numBins - 1);
                    int hi = Math.Clamp((int)Math.Floor(fHi / df), lo, numBins - 1);
                    double sum = 0.0;
                    for (int bin = lo; bin <= hi; bin++)
                        sum += binPower[bin];
                    bandEnergy = sum / Math.Max(1, hi - lo + 1);
                }

                powerGrid[rowOff + b] = bandEnergy;
                if (bandEnergy > maxBandPower)
                    maxBandPower = bandEnergy;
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

    /// <summary>
    /// Downsamples the 256x144 spectrogram (groups of 6 frequency bins) across all frames
    /// into 24 normalized <c>[0..1]</c> band levels for compact EQ/bar displays.
    /// </summary>
    public static float[] Compute24BandErbAverage(SidFontVisualRecord rec)
    {
        ArgumentNullException.ThrowIfNull(rec);
        const int outBands = 24;
        const int binsPerGroup = SidFontVisualRecord.ErbBands / outBands; // 6
        var result = new float[outBands];

        if (rec.RefErbThumb.Length < SidFontVisualRecord.ErbLength)
            return result;

        for (int b24 = 0; b24 < outBands; b24++)
        {
            int binStart = b24 * binsPerGroup;
            double sum = 0.0;
            for (int t = 0; t < SidFontVisualRecord.ErbTimeFrames; t++)
            {
                int rowOff = t * SidFontVisualRecord.ErbBands + binStart;
                for (int k = 0; k < binsPerGroup; k++)
                    sum += rec.RefErbThumb[rowOff + k];
            }
            result[b24] = (float)(sum / (SidFontVisualRecord.ErbTimeFrames * binsPerGroup * 255.0));
        }

        return result;
    }

    /// <summary>
    /// Computes the relative makeup gain in dB (<c>20 * log10(sf2Rms / sidRms)</c>, clamped to <c>[-24, +24]</c>
    /// and rounded to 1 decimal place) over active samples (<c>|x| &gt; 1e-4</c>).
    /// Positive values indicate the SID render is quieter than the SF2 reference and needs +dB makeup gain.
    /// </summary>
    public static float ComputeGainDb(ReadOnlySpan<float> sf2Wav, ReadOnlySpan<float> sidWav)
    {
        float sf2Rms = ComputeActiveRms(sf2Wav);
        float sidRms = ComputeActiveRms(sidWav);
        if (sf2Rms < 1e-6f || sidRms < 1e-6f)
            return 0f;

        double db = 20.0 * Math.Log10(sf2Rms / sidRms);
        if (!double.IsFinite(db))
            return 0f;

        double clamped = Math.Clamp(db, -24.0, 24.0);
        return (float)Math.Round(clamped, 1, MidpointRounding.AwayFromZero);
    }

    public static float ComputeActiveRms(ReadOnlySpan<float> wav)
    {
        if (wav.IsEmpty)
            return 0f;

        double activeSumSq = 0.0;
        int activeCount = 0;
        double fullSumSq = 0.0;

        for (int i = 0; i < wav.Length; i++)
        {
            double v = wav[i];
            double sq = v * v;
            fullSumSq += sq;
            if (Math.Abs(v) > 1e-4f)
            {
                activeSumSq += sq;
                activeCount++;
            }
        }

        if (activeCount >= 16)
            return (float)Math.Sqrt(activeSumSq / activeCount);

        return (float)Math.Sqrt(fullSumSq / wav.Length);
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
