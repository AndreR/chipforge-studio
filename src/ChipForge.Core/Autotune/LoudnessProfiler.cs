namespace ChipForge.Core.Autotune;

/// <summary>
/// Measures K-weighted sustain loudness (ITU-R BS.1770-4 + 20 Hz DC blocker) of
/// synthesized SID instruments using the same windowing and filtering semantics as
/// the static instrument loudness profiler.
/// </summary>
public static class LoudnessProfiler
{
    public const uint DefaultSampleRate = 48000;
    public const float DefaultGateSec = 0.70f;
    public static readonly int[] DefaultProbePitches = [36, 48, 60, 72, 84];

    /// <summary>
    /// Measured headroom offset between single-voice normalized <c>chipforge_synth_genome</c>
    /// (full scale = 2047*255) and VICE <c>vsid</c> 16-bit WAV output used to build
    /// <c>instrument_loudness_profile_*.json</c> (-16.5 dB on 8580, -14.6 dB on 6581).
    /// Applying this gain prior to gating/K-weighting aligns both the -50 dBFS active-window
    /// gate and the resulting LUFS scale with the static JSON profiles.
    /// </summary>
    public const double CalibrationOffset8580Db = -16.5;
    public const double CalibrationOffset6581Db = -14.6;

    public static double DefaultCalibrationOffsetDb(bool is6581) =>
        is6581 ? CalibrationOffset6581Db : CalibrationOffset8580Db;

    /// <summary>
    /// Computes a <see cref="LoudnessProfileEntry"/> for the given genome and filter across
    /// pitches 36, 48, 60, 72, 84 at gate 0.70 s and velocity 1.0.
    /// </summary>
    public static unsafe LoudnessProfileEntry MeasureGenomeProfile(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        bool is6581,
        int multispeed = 1,
        uint sampleRate = DefaultSampleRate,
        double? calibrationOffsetDb = null,
        int[]? pitches = null)
    {
        int[] probePitches = pitches is { Length: > 0 } ? pitches : DefaultProbePitches;
        int baseS = (genome.Sr >> 4) & 0x0F;
        byte chipFlag = is6581 ? (byte)1 : (byte)0;
        double offsetDb = calibrationOffsetDb ?? DefaultCalibrationOffsetDb(is6581);
        double linearGain = Math.Pow(10.0, offsetDb / 20.0);

        var anchors = new List<List<double>>(probePitches.Length);
        var registers = new Dictionary<string, LoudnessRegisterEntry>(StringComparer.Ordinal);
        double sumLufs = 0.0;

        int cap = Math.Max(4096, (int)Math.Ceiling((DefaultGateSec + 0.65) * sampleRate) + 256);
        var buf = new float[cap];

        fixed (float* pBuf = buf)
        {
            foreach (int pitch in probePitches)
            {
                nuint written = NativeDsp.chipforge_synth_genome(
                    in genome,
                    in filter,
                    pitch,
                    DefaultGateSec,
                    1.0f,
                    1,
                    sampleRate,
                    chipFlag,
                    multispeed,
                    1,
                    pBuf,
                    (nuint)buf.Length,
                    out _);

                int len = Math.Clamp((int)written, 0, buf.Length);
                if (Math.Abs(linearGain - 1.0) > 1e-6)
                {
                    float g = (float)linearGain;
                    for (int i = 0; i < len; i++)
                        buf[i] *= g;
                }
                double lufs = MeasureSustainLufs(buf.AsSpan(0, len), baseS, sampleRate);
                double rounded = Math.Round(lufs, 1);

                anchors.Add([pitch, rounded]);
                sumLufs += lufs;

                string? regName = pitch switch
                {
                    36 => "c2",
                    48 => "c3",
                    60 => "c4",
                    72 => "c5",
                    _ => null,
                };
                if (regName is not null)
                {
                    registers[regName] = new LoudnessRegisterEntry { SustainLufs = rounded };
                }
            }
        }

        return new LoudnessProfileEntry
        {
            AvgSustainLufs = Math.Round(sumLufs / probePitches.Length, 1),
            PitchAnchors = anchors,
            Registers = registers,
        };
    }

    /// <summary>
    /// Computes a song-calibrated <see cref="LoudnessProfileEntry"/> for the given genome and filter
    /// using the actually played <paramref name="sampleNotes"/> (<c>(Pitch, GateSec)</c>),
    /// falling back to the default probe pitches when <paramref name="sampleNotes"/> is empty.
    /// </summary>
    public static unsafe LoudnessProfileEntry MeasureGenomeProfile(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        bool is6581,
        IReadOnlyList<(int Pitch, float GateSec)> sampleNotes,
        int multispeed = 1,
        uint sampleRate = DefaultSampleRate,
        double? calibrationOffsetDb = null)
    {
        if (sampleNotes is null || sampleNotes.Count == 0)
            return MeasureGenomeProfile(in genome, in filter, is6581, multispeed, sampleRate, calibrationOffsetDb, pitches: null);

        int baseS = (genome.Sr >> 4) & 0x0F;
        byte chipFlag = is6581 ? (byte)1 : (byte)0;
        double offsetDb = calibrationOffsetDb ?? DefaultCalibrationOffsetDb(is6581);
        double linearGain = Math.Pow(10.0, offsetDb / 20.0);

        float maxGate = DefaultGateSec;
        for (int i = 0; i < sampleNotes.Count; i++)
        {
            float rawG = sampleNotes[i].GateSec;
            if (float.IsFinite(rawG))
                maxGate = Math.Max(maxGate, Math.Clamp(rawG, 0.04f, 3.0f));
        }

        int cap = Math.Max(4096, (int)Math.Ceiling((maxGate + 0.65) * sampleRate) + 256);
        var buf = new float[cap];
        var byPitch = new SortedDictionary<int, (double Sum, int Count)>();
        double sumLufs = 0.0;

        fixed (float* pBuf = buf)
        {
            foreach (var (rawPitch, rawGate) in sampleNotes)
            {
                int pitch = Math.Clamp(rawPitch, 12, 108);
                float gateSec = float.IsFinite(rawGate) ? Math.Clamp(rawGate, 0.04f, 3.0f) : DefaultGateSec;
                nuint written = NativeDsp.chipforge_synth_genome(
                    in genome,
                    in filter,
                    pitch,
                    gateSec,
                    1.0f,
                    1,
                    sampleRate,
                    chipFlag,
                    multispeed,
                    1,
                    pBuf,
                    (nuint)buf.Length,
                    out _);

                int len = Math.Clamp((int)written, 0, buf.Length);
                if (Math.Abs(linearGain - 1.0) > 1e-6)
                {
                    float g = (float)linearGain;
                    for (int i = 0; i < len; i++)
                        buf[i] *= g;
                }

                double lufs = MeasureSustainLufs(buf.AsSpan(0, len), baseS, sampleRate);
                sumLufs += lufs;
                if (byPitch.TryGetValue(pitch, out var acc))
                    byPitch[pitch] = (acc.Sum + lufs, acc.Count + 1);
                else
                    byPitch[pitch] = (lufs, 1);
            }
        }

        var anchors = new List<List<double>>(byPitch.Count);
        var registers = new Dictionary<string, LoudnessRegisterEntry>(StringComparer.Ordinal);
        foreach (var (pitch, acc) in byPitch)
        {
            double rounded = Math.Round(acc.Sum / acc.Count, 1);
            anchors.Add([pitch, rounded]);
        }

        // Populate standard register entries (c2..c5) by nearest measured anchor
        (int RegPitch, string RegName)[] regTargets = [(36, "c2"), (48, "c3"), (60, "c4"), (72, "c5")];
        foreach (var (regPitch, regName) in regTargets)
        {
            if (anchors.Count == 0)
                continue;
            var nearest = anchors.MinBy(a => Math.Abs(a[0] - regPitch))!;
            registers[regName] = new LoudnessRegisterEntry { SustainLufs = nearest[1] };
        }

        return new LoudnessProfileEntry
        {
            AvgSustainLufs = Math.Round(sumLufs / sampleNotes.Count, 1),
            PitchAnchors = anchors,
            Registers = registers,
        };
    }

    /// <summary>
    /// Computes ITU-R BS.1770-4 K-weighted sustain LUFS over a rendered mono waveform:
    /// 20 Hz 2nd-order Butterworth DC-blocker -> ITU-R BS.1770-4 K-weighting ->
    /// ADSR-matched sustain window (0..160/320 ms active-gated at -50 dBFS for baseS &lt;= 6,
    /// 100..440 ms for baseS &gt;= 7) -> -0.691 + 10*log10(mean(k^2)).
    /// </summary>
    public static double MeasureSustainLufs(ReadOnlySpan<float> samples, int baseS, uint sampleRate = DefaultSampleRate)
    {
        if (samples.Length == 0)
            return -35.0;

        double[] clean = ApplyDcBlocker(samples, sampleRate);
        double[] kWeighted = ApplyKWeighting(clean, sampleRate);

        int susStart;
        int susEnd;
        if (baseS <= 6)
        {
            double maxWinSec = baseS <= 1 ? 0.16 : 0.32;
            susStart = 0;
            int candEnd = Math.Min(clean.Length, (int)(sampleRate * maxWinSec));
            double gateThresh = Math.Pow(10.0, -50.0 / 20.0);
            int lastAbove = -1;
            for (int i = susStart; i < candEnd; i++)
            {
                if (Math.Abs(clean[i]) > gateThresh)
                    lastAbove = i;
            }
            if (lastAbove >= 0)
            {
                int minLen = Math.Min(candEnd - susStart, (int)(sampleRate * 0.04));
                int gateOff = Math.Max(minLen, (lastAbove - susStart) + 1);
                susEnd = susStart + gateOff;
            }
            else
            {
                susEnd = candEnd;
            }
        }
        else
        {
            susStart = Math.Min(clean.Length, (int)(sampleRate * 0.10));
            susEnd = Math.Min(clean.Length, (int)(sampleRate * 0.44));
        }

        if (susEnd <= susStart)
            return -35.0;

        double sumSq = 0.0;
        for (int i = susStart; i < susEnd; i++)
        {
            double v = kWeighted[i];
            sumSq += v * v;
        }
        double meanSq = double.IsFinite(sumSq) ? sumSq / (susEnd - susStart) : 0.0;
        return -0.691 + 10.0 * Math.Log10(Math.Max(1e-9, meanSq));
    }

    /// <summary>
    /// Continuous, window-jump-free ITU-R BS.1770-4 K-weighted LUFS over the full active note
    /// (<c>t = 0</c> through the last sample above <c>max(-80 dBFS, -40 dB below peak)</c>, minimum 40 ms).
    /// Identical metric for unnormalized SF2 probes and synthesized SID notes so Attack-Decay plucks
    /// (<c>BaseS == 0</c>), slow pads (<c>D &gt;= 8</c>), and sustained leads are compared apples-to-apples.
    /// </summary>
    public static double MeasureNoteEffectiveLufs(
        ReadOnlySpan<float> samples,
        uint sampleRate = DefaultSampleRate,
        double windowStartSec = 0.0,
        double? windowEndSec = null)
    {
        if (samples.Length == 0)
            return -60.0;

        double[] clean = ApplyDcBlocker(samples, sampleRate);
        double[] kWeighted = ApplyKWeighting(clean, sampleRate);

        bool explicitWindow = windowStartSec != 0.0 || windowEndSec.HasValue;
        if (explicitWindow)
        {
            if (!double.IsFinite(windowStartSec))
                return -60.0;
            double startS = Math.Max(0.0, windowStartSec);
            double endS = windowEndSec is { } reqEnd
                ? reqEnd
                : (clean.Length / (double)sampleRate);
            if (!double.IsFinite(endS) || endS <= startS)
                return -60.0;
            long rawStart = (long)Math.Round(startS * sampleRate);
            long rawEnd = (long)Math.Round(endS * sampleRate);
            if (rawStart >= clean.Length || rawEnd <= 0)
                return -60.0;
            int rangeStart = (int)Math.Clamp(rawStart, 0, clean.Length - 1);
            int rangeEnd = (int)Math.Clamp(rawEnd, 0, clean.Length);
            if (rangeEnd <= rangeStart)
                return -60.0;
            double winSumSq = 0.0;
            for (int i = rangeStart; i < rangeEnd; i++)
            {
                double v = kWeighted[i];
                winSumSq += v * v;
            }
            double winMeanSq = double.IsFinite(winSumSq) ? winSumSq / (rangeEnd - rangeStart) : 0.0;
            return -0.691 + 10.0 * Math.Log10(Math.Max(1e-9, winMeanSq));
        }

        double peakAbs = 0.0;
        for (int i = 0; i < clean.Length; i++)
        {
            double a = Math.Abs(clean[i]);
            if (a > peakAbs)
                peakAbs = a;
        }
        if (peakAbs <= 1e-6)
            return -60.0;

        // Gate relative to signal peak (-40 dB below peak) and absolute floor (-80 dBFS)
        // so both quiet unnormalized SF2 presets and loud SID renders integrate their real audible span.
        double gateThresh = Math.Max(1e-4, peakAbs * 0.01);
        int firstAbove = -1;
        int lastAbove = -1;
        for (int i = 0; i < clean.Length; i++)
        {
            if (Math.Abs(clean[i]) > gateThresh)
            {
                if (firstAbove < 0)
                    firstAbove = i;
                lastAbove = i;
            }
        }
        if (firstAbove < 0 || lastAbove < firstAbove)
            return -60.0;

        int minLen = Math.Min(clean.Length - firstAbove, Math.Max(1, (int)(sampleRate * 0.04)));
        int endIdx = Math.Min(clean.Length, Math.Max(firstAbove + minLen, lastAbove + 1));

        double sumSq = 0.0;
        for (int i = firstAbove; i < endIdx; i++)
        {
            double v = kWeighted[i];
            sumSq += v * v;
        }
        double meanSq = double.IsFinite(sumSq) ? sumSq / (endIdx - firstAbove) : 0.0;
        return -0.691 + 10.0 * Math.Log10(Math.Max(1e-9, meanSq));
    }

    /// <summary>
    /// Synthesizes a single SID genome note UNNORMALIZED (preserving resonant filter boost above 1.0)
    /// at <paramref name="midiPitch"/>, <paramref name="gateSec"/>, and <paramref name="velocityDyn"/>
    /// (with chip calibration offset) and returns its continuous <see cref="MeasureNoteEffectiveLufs"/>.
    /// </summary>
    public static unsafe double MeasureGenomeEffectiveLufs(
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        int midiPitch,
        float gateSec,
        bool is6581,
        int multispeed = 1,
        uint sampleRate = DefaultSampleRate,
        double? calibrationOffsetDb = null,
        float velocityDyn = 1.0f,
        double windowStartSec = 0.0,
        double? windowEndSec = null)
    {
        double offsetDb = calibrationOffsetDb ?? (is6581 ? CalibrationOffset6581Db : CalibrationOffset8580Db);
        double linearGain = Math.Pow(10.0, offsetDb / 20.0);
        float clampedGate = Math.Clamp(gateSec, 0.06f, 2.0f);
        float clampedDyn = Math.Clamp(velocityDyn, 0.08f, 1.0f);
        int cap = Math.Max(4096, (int)Math.Ceiling((clampedGate + 0.65) * sampleRate) + 256);
        var buf = new float[cap];
        byte chipFlag = is6581 ? (byte)1 : (byte)0;

        fixed (float* pBuf = buf)
        {
            nuint written = NativeDsp.chipforge_synth_genome_raw(
                in genome,
                in filter,
                midiPitch,
                clampedGate,
                clampedDyn,
                1,
                sampleRate,
                chipFlag,
                multispeed,
                1,
                pBuf,
                (nuint)buf.Length,
                out _);
            int len = Math.Clamp((int)written, 0, buf.Length);
            if (len <= 0)
                return -60.0;
            if (Math.Abs(linearGain - 1.0) > 1e-6)
            {
                float g = (float)linearGain;
                for (int i = 0; i < len; i++)
                    buf[i] *= g;
            }
            return MeasureNoteEffectiveLufs(buf.AsSpan(0, len), sampleRate, windowStartSec, windowEndSec);
        }
    }

    /// <summary>
    /// Computes un-gated ITU-R BS.1770-4 K-weighted loudness in dB across all samples in
    /// <paramref name="samples"/> (with 20 Hz Butterworth DC blocking).
    /// </summary>
    public static double MeasureKWeightedDb(ReadOnlySpan<float> samples, uint sampleRate = DefaultSampleRate)
    {
        if (samples.IsEmpty)
            return -60.0;

        double[] clean = ApplyDcBlocker(samples, sampleRate);
        double[] kw = ApplyKWeighting(clean, sampleRate);
        double sumSq = 0.0;
        for (int i = 0; i < kw.Length; i++)
        {
            double v = kw[i];
            sumSq += v * v;
        }
        double meanSq = sumSq / Math.Max(1, kw.Length);
        return -0.691 + 10.0 * Math.Log10(Math.Max(1e-9, meanSq));
    }

    public static double[] ApplyDcBlocker(ReadOnlySpan<float> samples, uint sampleRate)
    {
        double fs = Math.Max(8000.0, sampleRate);
        double k = Math.Tan(Math.PI * 20.0 / fs);
        double q = Math.Sqrt(0.5); // 2nd-order Butterworth Q = 1/sqrt(2)
        double a0 = 1.0 + k / q + k * k;
        double b0 = 1.0 / a0;
        double b1 = -2.0 / a0;
        double b2 = 1.0 / a0;
        double a1 = 2.0 * (k * k - 1.0) / a0;
        double a2 = (1.0 - k / q + k * k) / a0;

        var dst = new double[samples.Length];
        ApplyBiquad(samples, dst, b0, b1, b2, a1, a2);
        return dst;
    }

    public static double[] ApplyKWeighting(ReadOnlySpan<double> samples, uint sampleRate)
    {
        double fs = Math.Max(8000.0, sampleRate);

        // Stage 1: ITU-R BS.1770-4 head-effect high-shelf (+3.99984 dB @ 1681.974 Hz, Q=0.707175)
        const double f0 = 1681.974450955533;
        const double gDb = 3.999843853973347;
        const double q = 0.7071752369554196;
        double k = Math.Tan(Math.PI * f0 / fs);
        double vh = Math.Pow(10.0, gDb / 20.0);
        double vb = Math.Pow(vh, 0.4996667741545416);
        double a0 = 1.0 + k / q + k * k;
        double b0 = (vh + vb * k / q + k * k) / a0;
        double b1 = 2.0 * (k * k - vh) / a0;
        double b2 = (vh - vb * k / q + k * k) / a0;
        double a1 = 2.0 * (k * k - 1.0) / a0;
        double a2 = (1.0 - k / q + k * k) / a0;

        var stage1 = new double[samples.Length];
        ApplyBiquad(samples, stage1, b0, b1, b2, a1, a2);

        // Stage 2: RLB 2nd-order high-pass (38.13547 Hz, Q=0.500327)
        const double f0Hp = 38.13547087602444;
        const double qHp = 0.5003270373238773;
        double kHp = Math.Tan(Math.PI * f0Hp / fs);
        double a0Hp = 1.0 + kHp / qHp + kHp * kHp;
        double b0H = 1.0 / a0Hp;
        double b1H = -2.0 / a0Hp;
        double b2H = 1.0 / a0Hp;
        double a1H = 2.0 * (kHp * kHp - 1.0) / a0Hp;
        double a2H = (1.0 - kHp / qHp + kHp * kHp) / a0Hp;

        var stage2 = new double[samples.Length];
        ApplyBiquad(stage1, stage2, b0H, b1H, b2H, a1H, a2H);
        return stage2;
    }

    private static void ApplyBiquad(
        ReadOnlySpan<float> src,
        Span<double> dst,
        double b0, double b1, double b2, double a1, double a2)
    {
        double z1 = 0.0;
        double z2 = 0.0;
        for (int i = 0; i < src.Length; i++)
        {
            double x = float.IsFinite(src[i]) ? src[i] : 0.0;
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            dst[i] = y;
        }
    }

    private static void ApplyBiquad(
        ReadOnlySpan<double> src,
        Span<double> dst,
        double b0, double b1, double b2, double a1, double a2)
    {
        double z1 = 0.0;
        double z2 = 0.0;
        for (int i = 0; i < src.Length; i++)
        {
            double x = double.IsFinite(src[i]) ? src[i] : 0.0;
            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;
            dst[i] = y;
        }
    }
}
