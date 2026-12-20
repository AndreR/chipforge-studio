using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Core.Diagnostics;

public enum AnnotationKind
{
    ApprovedStyle,
    UserReportedDefect,
}

public sealed class AudioJudgeAnnotation
{
    [JsonPropertyName("kind")]
    public AnnotationKind Kind { get; init; }

    [JsonPropertyName("start_sec")]
    public double StartSec { get; init; }

    [JsonPropertyName("end_sec")]
    public double EndSec { get; init; }

    [JsonPropertyName("factor_code")]
    public string? FactorCode { get; init; }

    [JsonPropertyName("voice")]
    public int? Voice { get; init; }

    [JsonPropertyName("midi_channel")]
    public int? MidiChannel { get; init; }

    [JsonPropertyName("note")]
    public string Note { get; init; } = "";
}

public sealed class AudioJudgeAnnotationsFile
{
    [JsonPropertyName("annotations")]
    public List<AudioJudgeAnnotation> Annotations { get; init; } = [];

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
    };

    public static string DefaultSidecarPath(string inputPath) => inputPath + ".annotations.json";

    public static AudioJudgeAnnotationsFile? TryLoad(string? explicitPath, string inputPath)
    {
        string path = !string.IsNullOrWhiteSpace(explicitPath)
            ? explicitPath
            : DefaultSidecarPath(inputPath);
        if (!File.Exists(path))
            return null;
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<AudioJudgeAnnotationsFile>(json, JsonOpts);
    }

    public void Save(string path)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, JsonSerializer.Serialize(this, JsonOpts));
    }

    /// <summary>
    /// Applies <c>APPROVED_STYLE</c> suppressions and injects <c>USER_REPORTED_DEFECT</c> HIGH clusters
    /// onto an existing <see cref="AudioJudgeReport"/>.
    /// </summary>
    public AudioJudgeReport ApplyTo(AudioJudgeReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (Annotations.Count == 0)
            return report;

        int approvedSuppressed = 0;
        var kept = new List<DefectCluster>(report.Clusters.Count);

        foreach (var clu in report.Clusters)
        {
            bool suppressed = false;
            foreach (var a in Annotations.Where(x => x.Kind == AnnotationKind.ApprovedStyle))
            {
                if (!FactorMatches(clu.FactorCode, a.FactorCode))
                    continue;
                if (a.Voice.HasValue && clu.TargetVoice >= 0 && clu.TargetVoice != a.Voice.Value)
                    continue;
                bool overlaps = clu.TopExemplars.Count == 0
                    || clu.TopExemplars.Any(ex => ex.EndSec >= a.StartSec && ex.StartSec <= a.EndSec);
                if (overlaps)
                {
                    suppressed = true;
                    break;
                }
            }
            if (suppressed)
                approvedSuppressed++;
            else
                kept.Add(clu);
        }

        double activeDur = Math.Max(0.01, report.ActiveEndSec > report.ActiveStartSec ? report.ActiveEndSec - report.ActiveStartSec : report.DurationSec);
        int userIdx = 0;
        foreach (var a in Annotations.Where(x => x.Kind == AnnotationKind.UserReportedDefect))
        {
            userIdx++;
            double span = Math.Max(0.05, a.EndSec - a.StartSec);
            int tv = a.Voice ?? -1;
            kept.Insert(0, new DefectCluster
            {
                StableKey = $"UserReportedDefect|UnknownExternalWav|V{tv}:U{userIdx}",
                FactorCode = DiagFactorCode.UserReportedDefect,
                Severity = DiagSeverity.High,
                FaultDomain = DiagFaultDomain.UnknownExternalWav,
                TargetVoice = tv,
                AntagonistVoice = -1,
                ChipIdx = tv >= 0 ? tv / 3 : -1,
                TargetPresetId = 0,
                AntagonistPresetId = 0,
                CulpritLabel = tv >= 0 ? $"SID{tv / 3}.V{tv % 3}" : "USER_NOTE",
                OccurrenceCount = 1,
                TotalSpanSec = span,
                AffectedActivePct = Math.Clamp((span / activeDur) * 100.0, 0.0, 100.0),
                PeakValue = 1.0f,
                MedianValue = 1.0f,
                ThresholdValue = 0.0f,
                FreqLoHz = 0.0f,
                FreqHiHz = 0.0f,
                TopExemplars =
                [
                    new DefectExemplar
                    {
                        StartSec = a.StartSec,
                        EndSec = a.EndSec,
                        PeakSec = 0.5 * (a.StartSec + a.EndSec),
                        Value = 1.0f,
                        FreqLoHz = 0.0f,
                        FreqHiHz = 0.0f,
                    }
                ],
                TextGradHint = string.IsNullOrWhiteSpace(a.Note)
                    ? "User-reported defect; inspect with slice --probe."
                    : $"USER: {a.Note}",
            });
        }

        return new AudioJudgeReport
        {
            Mode = report.Mode,
            SourceName = report.SourceName,
            SampleRate = report.SampleRate,
            DurationSec = report.DurationSec,
            ActiveStartSec = report.ActiveStartSec,
            ActiveEndSec = report.ActiveEndSec,
            LufsRaw = report.LufsRaw,
            TruePeakDbtp = report.TruePeakDbtp,
            DcOffset = report.DcOffset,
            SubRumbleDb = report.SubRumbleDb,
            ClippedSamples = report.ClippedSamples,
            NumSids = report.NumSids,
            HardwareLabel = report.HardwareLabel,
            LoopSeamFrame = report.LoopSeamFrame,
            LoopSeamMaxStep = report.LoopSeamMaxStep,
            AbMetrics = report.AbMetrics,
            ApprovedStyleCount = report.ApprovedStyleCount + approvedSuppressed,
            Clusters = kept,
        };
    }

    private static bool FactorMatches(DiagFactorCode code, string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*")
            return true;
        string normalized = pattern.Replace("_", "", StringComparison.Ordinal).ToLowerInvariant();
        return code.ToString().ToLowerInvariant() == normalized;
    }
}
