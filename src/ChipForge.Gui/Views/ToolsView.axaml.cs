using System;
using System.ComponentModel;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Gui.Services;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Views;

/// <summary>Autotune/DSP settings, external tool paths with live availability LEDs, appearance and CLI preview.</summary>
public partial class ToolsView : UserControl
{
    private MainViewModel? _vm;

    public ToolsView()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        RefreshBrightnessReadout();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Session.PropertyChanged -= OnSessionChanged;
        _vm = DataContext as MainViewModel;
        if (_vm is null) return;
        _vm.Session.PropertyChanged += OnSessionChanged;
        RefreshLeds();
        RefreshBrightnessReadout();
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or "" or "Item[]"))
            return;
        RefreshBrightnessReadout();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshLeds();
        if (e.PropertyName is null or "" or nameof(State.ProjectSession.Brightness))
            RefreshBrightnessReadout();
    }

    private void RefreshBrightnessReadout()
    {
        if (_vm is null) return;
        BrightnessValueText.Text = _vm.Session.Brightness.ToString("+0.00;-0.00;0.00", Loc.Instance.CurrentCulture);
    }

    private void RefreshLeds()
    {
        if (_vm is null) return;
        var s = _vm.Session;
        SetToolLed(LedGt2Reloc, s.Gt2RelocPath, "gt2reloc");
        SetToolLed(LedZx02, s.Zx02Path, "zx02");
        SetToolLed(LedVsid, s.VsidPath, "vsid");
        SetToolLed(LedGt2, s.Gt2ExePath, "gt2ultra", "goattrk2");
        bool hasU64 = !string.IsNullOrWhiteSpace(s.Ultimate64Host);
        LedU64.Classes.Set("ok", hasU64);
        LedU64.Classes.Set("warn", false);
        LedU64.Classes.Set("error", false);
    }

    private static void SetToolLed(Border led, string? configured, params string[] pathCandidates)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            bool exists = File.Exists(configured.Trim());
            led.Classes.Set("ok", exists);
            led.Classes.Set("error", !exists);
            led.Classes.Set("warn", false);
            return;
        }
        bool onPath = IsOnPath(pathCandidates);
        led.Classes.Set("ok", onPath);
        led.Classes.Set("error", false);
        led.Classes.Set("warn", false);
    }

    private static bool IsOnPath(string[] names)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string ext = OperatingSystem.IsWindows() ? ".exe" : "";
        foreach (var d in dirs)
        {
            foreach (var n in names)
            {
                try
                {
                    if (File.Exists(Path.Combine(d, n + ext)) || File.Exists(Path.Combine(d, n)))
                        return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
                {
                    // Ignore inaccessible PATH entries
                }
            }
        }
        return false;
    }

    private void OnToolLostFocus(object? sender, RoutedEventArgs e)
    {
        _vm?.SaveSettings();
        _vm?.Conversion.RefreshActionStates();
        RefreshLeds();
    }

    private async void RunSafe(Func<ViewModels.MainViewModel, System.Threading.Tasks.Task> action, string op)
    {
        if (_vm is null) return;
        try { await action(_vm); }
        catch (Exception ex) { _vm.Log.Append($"[{op}] ERROR: {ex.Message}"); }
    }

    private void OnBrowseSf2Click(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Actions.BrowseSoundFontAsync(), "BrowseSf2");
    private void OnBrowseGt2RelocClick(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Actions.BrowseToolAsync(ToolKind.Gt2Reloc), "BrowseGt2Reloc");
    private void OnBrowseZx02Click(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Actions.BrowseToolAsync(ToolKind.Zx02), "BrowseZx02");
    private void OnBrowseVsidClick(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Actions.BrowseToolAsync(ToolKind.Vsid), "BrowseVsid");
    private void OnBrowseGt2Click(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Actions.BrowseToolAsync(ToolKind.Gt2Exe), "BrowseGt2");
    private void OnCopyCliClick(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Actions.CopyTextAsync(vm.CliPreview, "[UI] CLI command copied to clipboard."), "CopyCli");
}
