using System.Buffers.Binary;
using System.Security.Cryptography;
using ChipForge.Core;

namespace ChipForge.Tools.Common;

/// <summary>
/// SoundFont probe audio rendering via <see cref="NativeDsp.chipforge_render_sf2_probe"/>.
/// </summary>
public static class Sf2Probe
{
    public static (long SizeBytes, string Sha256First1MbPlusSize) ComputeFingerprint(string sf2Path)
    {
        var fi = new FileInfo(sf2Path);
        if (!fi.Exists)
            throw new FileNotFoundException($"SoundFont file not found: '{sf2Path}'", sf2Path);

        const int OneMb = 1024 * 1024;
        int toRead = (int)Math.Min(OneMb, fi.Length);
        byte[] head = new byte[toRead];
        using (var fs = fi.OpenRead())
        {
            int readTotal = 0;
            while (readTotal < toRead)
            {
                int n = fs.Read(head, readTotal, toRead - readTotal);
                if (n <= 0) break;
                readTotal += n;
            }
            if (readTotal < toRead)
                head = head[..readTotal];
        }

        Span<byte> lenLe = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(lenLe, fi.Length);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(head);
        sha.AppendData(lenLe);
        string hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        return (fi.Length, hex);
    }

    public static unsafe float[] Render(
        string sf2,
        int[] progs,
        int pitch,
        float gateSec,
        float totalSec,
        uint sampleRate,
        bool isPerc,
        int velocity = 96)
    {
        if (string.IsNullOrWhiteSpace(sf2) || !File.Exists(sf2))
            throw new FileNotFoundException($"SoundFont file not found: '{sf2}'", sf2);

        int[] safeProgs = progs.Length > 0 ? progs : [0];
        nuint numProgs = (nuint)progs.Length;
        byte percFlag = isPerc ? (byte)1 : (byte)0;
        byte velClamped = (byte)Math.Clamp(velocity, 1, 127);

        int estCap = Math.Max(256, (int)Math.Ceiling(Math.Max(totalSec, gateSec) * sampleRate) + 128);
        var buf = new float[estCap];
        fixed (int* pProgs = safeProgs)
        fixed (float* pBuf = buf)
        {
            nuint req = NativeDsp.chipforge_render_sf2_probe_vel(
                sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, null, 0);
            int reqLen = Math.Max(1, (int)req);
            if (reqLen > buf.Length)
            {
                buf = new float[reqLen];
                fixed (float* pBuf2 = buf)
                {
                    nuint written = NativeDsp.chipforge_render_sf2_probe_vel(
                        sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf2, (nuint)buf.Length);
                    int actual = Math.Clamp((int)written, 0, buf.Length);
                    return actual == buf.Length ? buf : buf[..actual];
                }
            }
            else
            {
                nuint written = NativeDsp.chipforge_render_sf2_probe_vel(
                    sf2, pProgs, numProgs, pitch, gateSec, totalSec, sampleRate, percFlag, velClamped, pBuf, (nuint)buf.Length);
                int actual = Math.Clamp((int)written, 0, buf.Length);
                return actual == buf.Length ? buf : buf[..actual];
            }
        }
    }
}
