using System;
using Avalonia.Controls;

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
}
