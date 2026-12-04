using ChipForge.Core;

namespace ChipForge.Tools.Common;

/// <summary>
/// Single-note SID synthesis via <see cref="NativeDsp.chipforge_synth_genome"/>.
/// </summary>
public static class Synth
{
    public static unsafe float[] Render(
        NativeSidGenome genome,
        NativeFilterSpec filter,
        int pitch,
        float gateSec,
        float velocityDyn,
        uint sampleRate,
        bool is6581,
        int multispeed = 1,
        int voicesMode = 1,
        bool trimTestF0 = true)
    {
        int cap = Math.Max(512, (int)Math.Ceiling((gateSec + 1.5) * sampleRate) + 256);
        var buf = new float[cap];
        byte chipFlag = is6581 ? (byte)1 : (byte)0;
        byte trimFlag = trimTestF0 ? (byte)1 : (byte)0;

        fixed (float* pBuf = buf)
        {
            nuint written = NativeDsp.chipforge_synth_genome(
                in genome,
                in filter,
                pitch,
                gateSec,
                velocityDyn,
                voicesMode,
                sampleRate,
                chipFlag,
                multispeed,
                trimFlag,
                pBuf,
                (nuint)buf.Length,
                out _);
            int actual = Math.Clamp((int)written, 0, buf.Length);
            if (actual == buf.Length)
            {
                nuint req = NativeDsp.chipforge_synth_genome(
                    in genome,
                    in filter,
                    pitch,
                    gateSec,
                    velocityDyn,
                    voicesMode,
                    sampleRate,
                    chipFlag,
                    multispeed,
                    trimFlag,
                    null,
                    0,
                    out _);
                if ((int)req > buf.Length)
                {
                    buf = new float[(int)req];
                    fixed (float* pBuf2 = buf)
                    {
                        nuint w2 = NativeDsp.chipforge_synth_genome(
                            in genome,
                            in filter,
                            pitch,
                            gateSec,
                            velocityDyn,
                            voicesMode,
                            sampleRate,
                            chipFlag,
                            multispeed,
                            trimFlag,
                            pBuf2,
                            (nuint)buf.Length,
                            out _);
                        int a2 = Math.Clamp((int)w2, 0, buf.Length);
                        return a2 == buf.Length ? buf : buf[..a2];
                    }
                }
            }
            return actual == buf.Length ? buf : buf[..actual];
        }
    }
}
