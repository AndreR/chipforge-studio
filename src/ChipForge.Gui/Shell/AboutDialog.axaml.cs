using Avalonia.Controls;
using Avalonia.Interactivity;
using Midi2Sid.Core;

namespace Midi2Sid.Gui.Shell;

/// <summary>About dialog displaying the ChipForge Studio emblem, engine capabilities, and global shortcuts.</summary>
public partial class AboutDialog : Window
{
    public AboutDialog()
    {
        InitializeComponent();
        bool dsp = NativeDsp.IsAvailable();
        bool cuda = dsp && NativeDsp.midi2sid_cuda_available() != 0;
        CudaBadgeText.Text = cuda ? "CUDA GPU Active" : (dsp ? "Rust CPU DSP" : "Managed Fallback");
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
