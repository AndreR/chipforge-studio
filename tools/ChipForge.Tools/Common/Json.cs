using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Tools.Common;

/// <summary>
/// Shared JSON serialization helpers.
/// </summary>
public static class Json
{
    public static readonly JsonSerializerOptions DefaultOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static void WriteFile<T>(string path, T value)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        string text = JsonSerializer.Serialize(value, DefaultOptions);
        File.WriteAllText(path, text);
    }

    public static void WriteFileAtomic<T>(string path, T value)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmp = full + ".tmp";
        string text = JsonSerializer.Serialize(value, DefaultOptions);
        File.WriteAllText(tmp, text);
        File.Move(tmp, full, overwrite: true);
    }

    public static T? ReadFile<T>(string path)
    {
        string text = File.ReadAllText(path);
        return JsonSerializer.Deserialize<T>(text, DefaultOptions);
    }
}
