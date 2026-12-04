using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;

namespace ChipForge.Gui;

internal static class PickerFolderHelper
{
    private static readonly string StorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ChipForge",
        "picker_dirs.json");

    private static Dictionary<string, string>? _cache;

    private static Dictionary<string, string> LoadCache()
    {
        if (_cache is not null)
            return _cache;
        try
        {
            if (File.Exists(StorePath))
            {
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(StorePath));
                if (dict is not null)
                {
                    _cache = new Dictionary<string, string>(dict, StringComparer.OrdinalIgnoreCase);
                    return _cache;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"[PickerFolderHelper] Failed to load cache: {ex.Message}");
        }
        _cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return _cache;
    }

    public static async Task<IStorageFolder?> GetStartLocationAsync(
        IStorageProvider sp,
        string category,
        string? currentPathFallback = null)
    {
        var cache = LoadCache();
        string? dir = cache.TryGetValue(category, out var saved) && Directory.Exists(saved)
            ? saved
            : null;

        if (dir is null && !string.IsNullOrWhiteSpace(currentPathFallback))
        {
            string? candidate = Directory.Exists(currentPathFallback)
                ? currentPathFallback
                : Path.GetDirectoryName(currentPathFallback);
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
                dir = candidate;
        }

        if (string.IsNullOrWhiteSpace(dir))
            return null;

        try
        {
            return await sp.TryGetFolderFromPathAsync(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"[PickerFolderHelper] Failed to resolve folder '{dir}': {ex.Message}");
            return null;
        }
    }

    public static void Remember(string category, string? path, bool isFolder = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        string? dir = isFolder ? path : Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;

        var cache = LoadCache();
        cache[category] = dir;
        try
        {
            var parent = Path.GetDirectoryName(StorePath);
            if (!string.IsNullOrWhiteSpace(parent))
                Directory.CreateDirectory(parent);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine($"[PickerFolderHelper] Failed to save cache: {ex.Message}");
        }
    }
}
