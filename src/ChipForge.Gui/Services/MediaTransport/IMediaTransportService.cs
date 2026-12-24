using System;
using Avalonia.Controls;

namespace ChipForge.Gui.Services.MediaTransport;

/// <summary>
/// Cross-platform OS media transport integration behind a single <c>net10.0</c> build path:
/// Windows uses COM <c>ITaskbarList3</c> thumbnail toolbar buttons, Linux uses MPRIS v2 over D-Bus,
/// and macOS uses <c>MPNowPlayingInfoCenter</c> / <c>MPRemoteCommandCenter</c> via <c>libobjc</c>.
/// </summary>
public interface IMediaTransportService : IDisposable
{
    event Action? PlayPauseRequested;
    event Action? StopRequested;
    event Action? PreviousRequested;

    void Initialize(Window window);
    void UpdateLabels(string playLabel, string pauseLabel, string stopLabel, string rewindLabel);
    void UpdateState(bool isPlaying, bool hasMedia, string? title, double positionSec, double durationSec);
}

public static class MediaTransportServiceFactory
{
    public static IMediaTransportService CreateDefault()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsMediaTransportService();
        if (OperatingSystem.IsLinux())
            return new LinuxMprisMediaTransportService();
        if (OperatingSystem.IsMacOS())
            return new MacOsMediaTransportService();
        return new NoOpMediaTransportService();
    }
}

internal sealed class NoOpMediaTransportService : IMediaTransportService
{
    public event Action? PlayPauseRequested { add { } remove { } }
    public event Action? StopRequested { add { } remove { } }
    public event Action? PreviousRequested { add { } remove { } }

    public void Initialize(Window window) { }
    public void UpdateLabels(string playLabel, string pauseLabel, string stopLabel, string rewindLabel) { }
    public void UpdateState(bool isPlaying, bool hasMedia, string? title, double positionSec, double durationSec) { }
    public void Dispose() { }
}
