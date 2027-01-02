using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ChipForge.Core;

[StructLayout(LayoutKind.Sequential)]
public struct NativeLoudnessReport
{
    public double Lufs;
    public double PeakDb;
    public double GainDb;
    public double DurationSec;
}

public sealed record LoudnessReport(double Lufs, double PeakDb, double GainDb, double DurationSec);

/// <summary>
/// Safe managed wrapper and cache around the shared Rust ITU-R BS.1770-4 loudness analyzer
/// (<c>native/chipforge_sid_core/src/loudness.rs</c>) exposed via <c>chipforge_dsp</c> FFI.
/// </summary>
public static class LoudnessNormalizer
{
    public const double TargetLufs = -14.0;
    public const double PeakCeilingDb = -1.0;
    public const double MaxGainDb = 18.0;

    public const int MaxCacheEntries = 256;
    private static readonly ConcurrentDictionary<string, LoudnessReport> Cache = new(StringComparer.Ordinal);

    private static void CacheReport(string key, LoudnessReport report)
    {
        if (Cache.Count >= MaxCacheEntries)
            Cache.Clear();
        Cache[key] = report;
    }

    public static double GainDbToLinear(double gainDb)
    {
        if (!double.IsFinite(gainDb)) return 1.0;
        double clamped = Math.Clamp(gainDb, -MaxGainDb, MaxGainDb);
        return Math.Pow(10.0, clamped / 20.0);
    }

    public static void ApplyStaticGain(Span<float> samples, double gainDb)
    {
        float lin = (float)GainDbToLinear(gainDb);
        for (int i = 0; i < samples.Length; i++)
            samples[i] = Math.Clamp(samples[i] * lin, -1.0f, 1.0f);
    }

    public static void ApplyStaticGain(Span<short> pcm16, double gainDb)
    {
        double lin = GainDbToLinear(gainDb);
        for (int i = 0; i < pcm16.Length; i++)
        {
            double scaled = Math.Clamp(pcm16[i] * lin, short.MinValue, short.MaxValue);
            pcm16[i] = (short)Math.Round(scaled);
        }
    }

    public static void SetLivePlaybackGainDb(double gainDb)
    {
        if (!NativeDsp.IsAvailable()) return;
        float clamped = double.IsFinite(gainDb)
            ? (float)Math.Clamp(gainDb, -MaxGainDb, MaxGainDb)
            : 0.0f;
        NativeDsp.chipforge_audio_set_gain_db(clamped);
    }

    public static bool ExportCurrentWavNormalized(string path, double gainDb)
    {
        if (!NativeDsp.IsAvailable() || string.IsNullOrWhiteSpace(path)) return false;
        float clamped = double.IsFinite(gainDb)
            ? (float)Math.Clamp(gainDb, -MaxGainDb, MaxGainDb)
            : 0.0f;
        return NativeDsp.chipforge_audio_export_wav_normalized(path, clamped) != 0;
    }

    public static unsafe LoudnessReport? AnalyzeSng(
        ReadOnlySpan<byte> sngBytes,
        int subtune = 0,
        byte chipIs6581Mask = 0,
        int? multispeedOverride = null,
        bool? ntscOverride = null,
        byte stereoMode = 2)
    {
        if (!NativeDsp.IsAvailable() || sngBytes.IsEmpty) return null;
        string key = BuildCacheKey("sng", sngBytes, subtune, chipIs6581Mask, multispeedOverride ?? -1, ntscOverride is bool n ? (n ? 1 : 0) : -1, stereoMode, 0.0);
        if (Cache.TryGetValue(key, out var cached)) return cached;

        NativeLoudnessReport native = default;
        byte ok;
        fixed (byte* ptr = sngBytes)
        {
            ok = NativeDsp.chipforge_analyze_sng_loudness(
                ptr,
                (nuint)sngBytes.Length,
                (nuint)Math.Max(0, subtune),
                chipIs6581Mask,
                multispeedOverride ?? -1,
                ntscOverride is bool nt ? (nt ? 1 : 0) : -1,
                stereoMode,
                &native);
        }
        if (ok == 0 || !double.IsFinite(native.Lufs) || !double.IsFinite(native.PeakDb) || !double.IsFinite(native.GainDb) || !double.IsFinite(native.DurationSec))
            return null;
        var report = new LoudnessReport(native.Lufs, native.PeakDb, native.GainDb, native.DurationSec);
        CacheReport(key, report);
        return report;
    }

    public static unsafe LoudnessReport? AnalyzeSid(
        ReadOnlySpan<byte> sidBytes,
        int subtune = 0,
        byte chipIs6581Mask = 0,
        bool? ntscOverride = null,
        byte stereoMode = 2,
        double durationSec = 90.0)
    {
        if (!NativeDsp.IsAvailable() || sidBytes.IsEmpty) return null;
        double safeDur = double.IsFinite(durationSec) ? Math.Clamp(durationSec, 1.0, 900.0) : 90.0;
        string key = BuildCacheKey("sid", sidBytes, subtune, chipIs6581Mask, -1, ntscOverride is bool n ? (n ? 1 : 0) : -1, stereoMode, safeDur);

        if (Cache.TryGetValue(key, out var cached)) return cached;

        NativeLoudnessReport native = default;
        byte ok;
        fixed (byte* ptr = sidBytes)
        {
            ok = NativeDsp.chipforge_analyze_sid_loudness(
                ptr,
                (nuint)sidBytes.Length,
                (nuint)Math.Max(0, subtune),
                chipIs6581Mask,
                ntscOverride is bool nt ? (nt ? 1 : 0) : -1,
                stereoMode,
                safeDur,
                &native);
        }
        if (ok == 0 || !double.IsFinite(native.Lufs) || !double.IsFinite(native.PeakDb) || !double.IsFinite(native.GainDb) || !double.IsFinite(native.DurationSec))
            return null;
        var report = new LoudnessReport(native.Lufs, native.PeakDb, native.GainDb, native.DurationSec);
        CacheReport(key, report);
        return report;
    }

    public static Task<LoudnessReport?> AnalyzeSngAsync(
        byte[] sngBytes,
        int subtune = 0,
        byte chipIs6581Mask = 0,
        int? multispeedOverride = null,
        bool? ntscOverride = null,
        byte stereoMode = 2,
        CancellationToken ct = default)
        => Task.Run(() => AnalyzeSng(sngBytes, subtune, chipIs6581Mask, multispeedOverride, ntscOverride, stereoMode), ct);

    public static Task<LoudnessReport?> AnalyzeSidAsync(
        byte[] sidBytes,
        int subtune = 0,
        byte chipIs6581Mask = 0,
        bool? ntscOverride = null,
        byte stereoMode = 2,
        double durationSec = 90.0,
        CancellationToken ct = default)
        => Task.Run(() => AnalyzeSid(sidBytes, subtune, chipIs6581Mask, ntscOverride, stereoMode, durationSec), ct);

    private static string BuildCacheKey(
        string kind,
        ReadOnlySpan<byte> bytes,
        int subtune,
        byte chipMask,
        int ms,
        int ntsc,
        byte stereo,
        double dur)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return $"{kind}:{Convert.ToHexString(hash)}:{subtune}:{chipMask}:{ms}:{ntsc}:{stereo}:{dur:F1}";
    }
}
