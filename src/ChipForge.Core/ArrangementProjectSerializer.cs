using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Core;

public static class ArrangementProjectSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    public static void Save(string path, ArrangementProject project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(project);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(project, JsonOptions);
        File.WriteAllText(path, json);
    }

    public static ArrangementProject Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<ArrangementProject>(json, JsonOptions)
            ?? throw new InvalidDataException($"Invalid arrangement project file: {path}");
    }

    public static void ApplyToOptions(ArrangementProject project, ConversionOptions options)
    {
        options.Strophes = project.Strophes;
        if (project.Accompany is { } acc)
            options.Accompany = acc;
        if (!string.IsNullOrWhiteSpace(project.AccompanyStyle))
            options.AccompanyStyle = project.AccompanyStyle;
        options.TrackOverrides = project.Tracks.Select(t => t.Clone()).ToList();
        options.StrophePlan = project.StrophePlan?.Select(s => s.Clone()).ToList();
        options.TrackerOverrides = project.TrackerOverrides?.Select(o => o.Clone()).ToList();
        options.StandaloneSong = project.StandaloneSong?.Clone();
    }
}
