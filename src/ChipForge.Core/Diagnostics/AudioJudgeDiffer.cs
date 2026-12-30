using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Core.Diagnostics;

/// <summary>
/// Persisted <c>.cfj</c> snapshot storing one or more <see cref="AudioJudgeReport"/>s for lossless
/// regression diffs (<c>diff</c> / <c>corpus-diff</c>) and anti-reward-hacking vitality checks.
/// </summary>
public sealed class AudioJudgeSnapshot
{
    public int FormatVersion { get; init; } = 1;
    public required DateTimeOffset CreatedUtc { get; init; }
    public required IReadOnlyList<AudioJudgeReport> Songs { get; init; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AudioJudgeSnapshot FromSingle(AudioJudgeReport report) => new()
    {
        CreatedUtc = DateTimeOffset.UtcNow,
        Songs = [report],
    };

    public static AudioJudgeSnapshot FromCorpus(IReadOnlyList<AudioJudgeReport> reports) => new()
    {
        CreatedUtc = DateTimeOffset.UtcNow,
        Songs = reports,
    };

    public void Save(string path)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, JsonSerializer.Serialize(this, JsonOpts));
    }

    public static AudioJudgeSnapshot Load(string path)
    {
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<AudioJudgeSnapshot>(json, JsonOpts)
            ?? throw new InvalidDataException($"Failed to parse AudioJudge snapshot '{path}'.");
    }
}

public enum DiffClusterStatus
{
    Resolved,
    Improved,
    Unchanged,
    Regressed,
    New,
}

public sealed record DiffClusterDelta(
    string SongId,
    string StableKey,
    DiagFactorCode FactorCode,
    DiffClusterStatus Status,
    double BeforeSpanSec,
    double AfterSpanSec,
    DiagSeverity Severity);

public sealed record VitalityBreach(
    string SongId,
    string Guardrail,
    float BeforeValue,
    float AfterValue,
    double ChangePct);

public sealed class AudioJudgeDiffReport
{
    public required IReadOnlyList<DiffClusterDelta> Deltas { get; init; }
    public required IReadOnlyList<VitalityBreach> VitalityBreaches { get; init; }
    public required int SongsCompared { get; init; }

    public bool VitalityPassed => VitalityBreaches.Count == 0;
    public int ResolvedCount => Deltas.Count(d => d.Status == DiffClusterStatus.Resolved);
    public int ImprovedCount => Deltas.Count(d => d.Status == DiffClusterStatus.Improved);
    public int RegressedCount => Deltas.Count(d => d.Status == DiffClusterStatus.Regressed);
    public int NewCount => Deltas.Count(d => d.Status == DiffClusterStatus.New);

    public int ExitCode => !VitalityPassed ? 3 : (RegressedCount > 0 || NewCount > 0 ? 2 : 0);
}

/// <summary>
/// Compares two <see cref="AudioJudgeSnapshot"/>s by stable cluster key and enforces hard
/// anti-reward-hacking <c>VitalityGuardrails</c> against wool-blanket muffling or note thinning.
/// </summary>
public static class AudioJudgeDiffer
{
    public const double MaxBrightnessDropFraction = 0.25;
    public const double MaxActiveVoiceSecDropFraction = 0.12;
    public const double MaxTransientCrestDropFraction = 0.20;

    public static AudioJudgeDiffReport Compare(AudioJudgeSnapshot before, AudioJudgeSnapshot after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var beforeBySong = before.Songs.ToDictionary(s => s.SourceName, StringComparer.OrdinalIgnoreCase);
        var afterBySong = after.Songs.ToDictionary(s => s.SourceName, StringComparer.OrdinalIgnoreCase);

        var deltas = new List<DiffClusterDelta>();
        var breaches = new List<VitalityBreach>();
        int compared = 0;

        foreach (var (songId, afterRep) in afterBySong)
        {
            if (!beforeBySong.TryGetValue(songId, out var beforeRep))
                continue;
            compared++;

            var bClusters = beforeRep.Clusters.ToDictionary(c => c.StableKey, StringComparer.Ordinal);
            var aClusters = afterRep.Clusters.ToDictionary(c => c.StableKey, StringComparer.Ordinal);

            foreach (var (key, bc) in bClusters)
            {
                if (!aClusters.TryGetValue(key, out var ac))
                {
                    deltas.Add(new DiffClusterDelta(songId, key, bc.FactorCode, DiffClusterStatus.Resolved, bc.TotalSpanSec, 0.0, bc.Severity));
                }
                else
                {
                    double delta = ac.TotalSpanSec - bc.TotalSpanSec;
                    var status = delta < -0.05
                        ? DiffClusterStatus.Improved
                        : (delta > 0.05 ? DiffClusterStatus.Regressed : DiffClusterStatus.Unchanged);
                    deltas.Add(new DiffClusterDelta(songId, key, ac.FactorCode, status, bc.TotalSpanSec, ac.TotalSpanSec, ac.Severity));
                }
            }

            foreach (var (key, ac) in aClusters)
            {
                if (!bClusters.ContainsKey(key))
                    deltas.Add(new DiffClusterDelta(songId, key, ac.FactorCode, DiffClusterStatus.New, 0.0, ac.TotalSpanSec, ac.Severity));
            }

            // Enforce Anti-Reward-Hacking Vitality Diff Gates when A/B metrics are present.
            if (beforeRep.AbMetrics is { } bm && afterRep.AbMetrics is { } am)
            {
                bool hadHarshness = beforeRep.Clusters.Any(c => c.FactorCode == DiagFactorCode.HarshSharpness);
                if (!hadHarshness && bm.SidHighErbShare > 0.02f)
                {
                    double drop = (bm.SidHighErbShare - am.SidHighErbShare) / bm.SidHighErbShare;
                    // Exempt relative drops when an over-bright baseline moves closer to SF2 parity (>= 1.0x).
                    bool stillAtOrAboveSf2Parity = bm.RefHighErbShare > 0.01f
                        && am.RefHighErbShare > 0.01f
                        && (bm.SidHighErbShare / bm.RefHighErbShare) > 1.0
                        && (am.SidHighErbShare / am.RefHighErbShare) >= 1.0
                        && Math.Abs((am.SidHighErbShare / am.RefHighErbShare) - 1.0)
                            <= Math.Abs((bm.SidHighErbShare / bm.RefHighErbShare) - 1.0);
                    if (drop > MaxBrightnessDropFraction && !stillAtOrAboveSf2Parity)
                    {
                        breaches.Add(new VitalityBreach(
                            songId,
                            "BrightnessRetention(>1.5kHz)",
                            bm.SidHighErbShare,
                            am.SidHighErbShare,
                            -drop * 100.0));
                    }
                }

                if (bm.SidActiveVoiceSec > 0.25f)
                {
                    double drop = (bm.SidActiveVoiceSec - am.SidActiveVoiceSec) / bm.SidActiveVoiceSec;
                    // Exempt relative drops when an over-sustained baseline moves closer to 1.0x SF2 parity (>= 0.90x floor).
                    bool closerToSf2DutyParity = bm.RefActiveVoiceSec > 0.05f
                        && am.RefActiveVoiceSec > 0.05f
                        && (bm.SidActiveVoiceSec / bm.RefActiveVoiceSec) > 1.0
                        && (am.SidActiveVoiceSec / am.RefActiveVoiceSec) >= 0.90
                        && Math.Abs((am.SidActiveVoiceSec / am.RefActiveVoiceSec) - 1.0)
                            <= Math.Abs((bm.SidActiveVoiceSec / am.RefActiveVoiceSec) - 1.0);
                    if (drop > MaxActiveVoiceSecDropFraction && !closerToSf2DutyParity)
                    {
                        breaches.Add(new VitalityBreach(
                            songId,
                            "VoicedDutyCycle",
                            bm.SidActiveVoiceSec,
                            am.SidActiveVoiceSec,
                            -drop * 100.0));
                    }
                }

                if (bm.SidTransientCrest > 1.05f)
                {
                    double drop = (bm.SidTransientCrest - am.SidTransientCrest) / bm.SidTransientCrest;
                    // Exempt relative drops when an over-spiky baseline (> 1.0x SF2 crest) moves closer
                    // to 1.0x SF2 parity (>= 0.85x floor, matching DiagVitalityFlags.TransientCrestLost).
                    bool closerToSf2CrestParity = bm.RefTransientCrest > 0.5f
                        && am.RefTransientCrest > 0.5f
                        && (bm.SidTransientCrest / bm.RefTransientCrest) > 1.0
                        && (am.SidTransientCrest / am.RefTransientCrest) >= 0.85
                        && Math.Abs((am.SidTransientCrest / am.RefTransientCrest) - 1.0)
                            <= Math.Abs((bm.SidTransientCrest / am.RefTransientCrest) - 1.0);
                    if (drop > MaxTransientCrestDropFraction && !closerToSf2CrestParity)
                    {
                        breaches.Add(new VitalityBreach(
                            songId,
                            "TransientCrestRatio",
                            bm.SidTransientCrest,
                            am.SidTransientCrest,
                            -drop * 100.0));
                    }
                }
            }
        }

        return new AudioJudgeDiffReport
        {
            Deltas = deltas,
            VitalityBreaches = breaches,
            SongsCompared = compared,
        };
    }

    public static string FormatCompact(AudioJudgeDiffReport diff)
    {
        ArgumentNullException.ThrowIfNull(diff);
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(512);

        string verdict = !diff.VitalityPassed
            ? "FAIL (VITALITY_GUARDRAIL_BREACH)"
            : (diff.RegressedCount > 0 || diff.NewCount > 0 ? "REGRESSED" : "PASS");
        sb.AppendLine($"# CCF-1-DIFF | SONGS={diff.SongsCompared} | VERDICT={verdict}");
        sb.AppendLine($"# SUMMARY: RESOLVED={diff.ResolvedCount} | IMPROVED={diff.ImprovedCount} | REGRESSED={diff.RegressedCount} | NEW={diff.NewCount}");

        foreach (var b in diff.VitalityBreaches)
            sb.AppendLine($"! VITALITY_BREACH [{b.SongId}] {b.Guardrail}: {b.BeforeValue.ToString("0.000", inv)} -> {b.AfterValue.ToString("0.000", inv)} ({b.ChangePct.ToString("+0.0;-0.0", inv)}%)");

        foreach (var d in diff.Deltas.Where(x => x.Status != DiffClusterStatus.Unchanged).Take(12))
            sb.AppendLine($"  {d.Status.ToString().ToUpperInvariant(),-9} [{d.SongId}] {d.FactorCode} {d.BeforeSpanSec.ToString("0.00", inv)}s -> {d.AfterSpanSec.ToString("0.00", inv)}s ({d.Severity})");

        return sb.ToString();
    }

    public static string FormatCorpusSummary(AudioJudgeSnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(512);
        sb.AppendLine($"# CCF-1-CORPUS | SONGS={snap.Songs.Count}");
        sb.AppendLine("song\tHIGH\tMED\tBRIGHT\tDUTY\tCREST\tChroma");
        foreach (var s in snap.Songs.Take(20))
        {
            int hi = s.Clusters.Count(c => c.Severity == DiagSeverity.High);
            int med = s.Clusters.Count(c => c.Severity == DiagSeverity.Med);
            string b = s.AbMetrics?.BrightnessRetention.ToString("0.00", inv) ?? "-";
            string d = s.AbMetrics?.VoicedDutyCycle.ToString("0.00", inv) ?? "-";
            string c = s.AbMetrics?.TransientCrestRatio.ToString("0.00", inv) ?? "-";
            string ch = s.AbMetrics?.WindowedChromaCosineMean.ToString("0.00", inv) ?? "-";
            sb.AppendLine($"{s.SourceName}\t{hi}\t{med}\t{b}\t{d}\t{c}\t{ch}");
        }
        return sb.ToString();
    }
}
