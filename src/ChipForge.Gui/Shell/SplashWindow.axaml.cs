using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;

namespace ChipForge.Gui.Shell;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
    }

    public void SetStatus(string text, double progressPct)
    {
        double clamped = Math.Clamp(progressPct, 0, 100);
        StatusLabel.Text = text;
        PercentLabel.Text = $"{(int)Math.Round(clamped)} %";
        LoadProgress.Value = clamped;
    }

    public async Task SetStatusAndRenderAsync(string text, double progressPct)
    {
        SetStatus(text, progressPct);
        // Flush layout/render before the next synchronous startup step blocks the UI thread.
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
        await Task.Delay(16);
    }
}
