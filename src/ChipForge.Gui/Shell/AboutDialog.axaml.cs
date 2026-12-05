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
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        VersionBadgeText.Text = ver is not null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v1.0.0";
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
