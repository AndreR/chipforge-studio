using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Core;

namespace ChipForge.Gui.Shell;

/// <summary>About dialog displaying the ChipForge Studio emblem, engine capabilities, and global shortcuts.</summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        var infoVer = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        VersionBadgeText.Text = !string.IsNullOrWhiteSpace(infoVer)
            ? $"v{infoVer.Split('+')[0]}"
            : "v0.1.0-beta";
        bool dsp = NativeDsp.IsAvailable();
        bool cuda = dsp && NativeDsp.chipforge_cuda_available() != 0;
        CudaBadgeText.Text = cuda ? "CUDA GPU Active" : (dsp ? "Rust CPU DSP" : "Managed Fallback");
    }

    private void OnTwitchClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.twitch.tv/von_blankenburg") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
