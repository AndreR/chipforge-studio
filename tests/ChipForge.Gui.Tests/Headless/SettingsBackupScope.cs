using System;
using System.IO;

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
