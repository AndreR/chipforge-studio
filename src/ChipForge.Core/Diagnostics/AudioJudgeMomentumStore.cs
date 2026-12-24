using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Core.Diagnostics;

/// <summary>
/// One persisted <c>judge_momentum.jsonl</c> entry addressed strictly by canonical stable tuple key
/// (<c>SongId|FactorCode|FaultDomain|TargetId|PresetId</c>) so rank shifts never break history.
/// </summary>
public sealed record MomentumEntry
{
    public required DateTimeOffset TimestampUtc { get; init; }
    public required string SongId { get; init; }
    public required string Key { get; init; }
    public required string MutationNote { get; init; }
    public required float BeforePeak { get; init; }
    public required float AfterPeak { get; init; }
    public required double BeforeSpanSec { get; init; }
    public required double AfterSpanSec { get; init; }
    public required DiffClusterStatus DeltaStatus { get; init; }
    public required bool VitalityPassed { get; init; }
}

/// <summary>
/// Append-only JSONL history store tracking recent fix attempts and metric deltas per defect key
/// to prevent LLM parameter oscillation across iterations.
/// </summary>
public static class AudioJudgeMomentumStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static string BuildCanonicalKey(string songId, DefectCluster cluster) =>
        $"{songId}|{cluster.FactorCode}|{cluster.FaultDomain}|V{cluster.TargetVoice}|P{cluster.TargetPresetId}";

    public static string BuildCanonicalKey(string songId, string stableClusterKey) =>
        $"{songId}|{stableClusterKey}";

    public static void AppendFromDiff(
        string jsonlPath,
        AudioJudgeDiffReport diff,
        AudioJudgeSnapshot before,
        AudioJudgeSnapshot after,
        string? mutationNote = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonlPath);
        ArgumentNullException.ThrowIfNull(diff);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        string full = Path.GetFullPath(jsonlPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var beforeMap = before.Songs.ToDictionary(s => s.SourceName, StringComparer.OrdinalIgnoreCase);
        var afterMap = after.Songs.ToDictionary(s => s.SourceName, StringComparer.OrdinalIgnoreCase);
        string note = string.IsNullOrWhiteSpace(mutationNote) ? "iteration" : mutationNote.Trim();
        var now = DateTimeOffset.UtcNow;

        using var sw = new StreamWriter(full, append: true);
        foreach (var d in diff.Deltas.Where(x => x.Status != DiffClusterStatus.Unchanged))
        {
            float bPeak = beforeMap.TryGetValue(d.SongId, out var br)
                ? br.Clusters.FirstOrDefault(c => c.StableKey == d.StableKey)?.PeakValue ?? 0f
                : 0f;
            float aPeak = afterMap.TryGetValue(d.SongId, out var ar)
                ? ar.Clusters.FirstOrDefault(c => c.StableKey == d.StableKey)?.PeakValue ?? 0f
                : 0f;

            var bCluster = beforeMap.TryGetValue(d.SongId, out var br2)
                ? br2.Clusters.FirstOrDefault(c => c.StableKey == d.StableKey)
                : null;
            var aCluster = afterMap.TryGetValue(d.SongId, out var ar2)
                ? ar2.Clusters.FirstOrDefault(c => c.StableKey == d.StableKey)
                : null;
            var refCluster = aCluster ?? bCluster;
            string canonicalKey = refCluster is not null
                ? BuildCanonicalKey(d.SongId, refCluster)
                : BuildCanonicalKey(d.SongId, d.StableKey);

            var entry = new MomentumEntry
            {
                TimestampUtc = now,
                SongId = d.SongId,
                Key = canonicalKey,
                MutationNote = note,
                BeforePeak = bPeak,
                AfterPeak = aPeak,
                BeforeSpanSec = d.BeforeSpanSec,
                AfterSpanSec = d.AfterSpanSec,
                DeltaStatus = d.Status,
                VitalityPassed = diff.VitalityPassed,
            };
            sw.WriteLine(JsonSerializer.Serialize(entry, JsonOpts));
        }
    }

    public static List<MomentumEntry> LoadAll(string jsonlPath)
    {
        if (string.IsNullOrWhiteSpace(jsonlPath) || !File.Exists(jsonlPath))
            return [];
        var list = new List<MomentumEntry>();
        foreach (string line in File.ReadLines(jsonlPath))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var e = JsonSerializer.Deserialize<MomentumEntry>(line, JsonOpts);
            if (e is not null)
                list.Add(e);
        }
        return list;
    }

    public static List<string> FormatMomentumLines(
        string? jsonlPath,
        string songId,
        IEnumerable<string>? canonicalKeys = null,
        int maxPerKey = 3)
    {
        if (string.IsNullOrWhiteSpace(jsonlPath) || !File.Exists(jsonlPath))
            return [];

        var all = LoadAll(jsonlPath)
            .Where(e => string.Equals(e.SongId, songId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (all.Count == 0)
            return [];

        HashSet<string>? filter = canonicalKeys is not null
            ? new HashSet<string>(canonicalKeys, StringComparer.OrdinalIgnoreCase)
            : null;

        var inv = CultureInfo.InvariantCulture;
        var lines = new List<string>();
        foreach (var grp in all.GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (filter is not null && filter.Count > 0 && !filter.Contains(grp.Key))
                continue;
            var recent = grp.TakeLast(Math.Max(1, maxPerKey)).ToList();
            string parts = string.Join(" | ", recent.Select((r, i) =>
                $"#{i + 1} '{r.MutationNote}' {r.DeltaStatus} ({r.BeforeSpanSec.ToString("0.00", inv)}->{r.AfterSpanSec.ToString("0.00", inv)}s{(r.VitalityPassed ? "" : " [VIT_FAIL]")})"));
            lines.Add($"# MOMENTUM [{grp.Key}]: {parts}");
        }
        return lines;
    }
}
