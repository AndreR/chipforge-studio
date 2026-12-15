using System;
using System.IO;
using System.Text.Json;

namespace ChipForge.Gui.Tests.Headless;

internal sealed class SettingsBackupScope : IDisposable
{
    private readonly string _settingsPath;
    private readonly bool _existed;
    private readonly byte[]? _originalBytes;

    public SettingsBackupScope()
    {
        _settingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ChipForge",
            "settings.json");

        if (File.Exists(_settingsPath))
        {
            _existed = true;
            _originalBytes = File.ReadAllBytes(_settingsPath);
        }

        WriteCleanTestSettings();
    }

    private void WriteCleanTestSettings()
    {
        string? dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string? defaultSidFont = FindDefaultSidFontPath();
        var payload = new
        {
            Language = "en",
            Theme = "Dark",
            SidModelIndex = 0,
            NumSidsIndex = 0,
            Multispeed = 1,
            Autotune = false,
            UseSidFont = true,
            AutoCreateBlankSongOnLaunch = true,
            AutoCheckUpdates = false,
            SidFontPaths = defaultSidFont is not null ? new[] { defaultSidFont } : Array.Empty<string>(),
        };
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(payload));
    }

    private static string? FindDefaultSidFontPath()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string cand = Path.Combine(dir, "sidfonts", "Default_GM_8580_1x.sidfont");
            if (File.Exists(cand))
                return cand;
            string? parent = Path.GetDirectoryName(dir);
            if (parent == dir) break;
            dir = parent;
        }
        return null;
    }

    public void Dispose()
    {
        try
        {
            if (_existed && _originalBytes is not null)
            {
                var dir = Path.GetDirectoryName(_settingsPath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(_settingsPath, _originalBytes);
            }
            else if (!_existed && File.Exists(_settingsPath))
            {
                File.Delete(_settingsPath);
            }
        }
        catch
        {
            // Best-effort cleanup for developer settings file.
        }
    }
}
