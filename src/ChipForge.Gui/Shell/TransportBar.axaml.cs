using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Global transport: MIDI↔SID A/B, play/pause/stop, LCD, scrubber, speed and A-B loop.</summary>
public partial class TransportBar : UserControl
{
    private MainViewModel? _vm;

    public TransportBar()
    {
        InitializeComponent();
        Scrubber.SeekRequested += sec => _vm?.Preview.Seek(sec);
        Scrubber.LoopChanged += (a, b) => _vm?.Preview.SetLoop(a, b);
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null) _vm.Preview.PropertyChanged -= OnPreviewChanged;
        _vm = DataContext as MainViewModel;
        if (_vm is not null) _vm.Preview.PropertyChanged += OnPreviewChanged;
    }

    private void OnPreviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        if (e.PropertyName == nameof(_vm.Preview.IsPlaying))
        {
            PlayIcon.Data = (Avalonia.Media.Geometry)this.FindResource(_vm.Preview.IsPlaying ? "IconPause" : "IconPlay")!;
            ToolTip.SetTip(PlayButton, Loc.Instance[_vm.Preview.IsPlaying ? "PausePreview" : "PlayPreviewTip"]);
        }
        else if (e.PropertyName == nameof(_vm.Preview.IsRendering))
        {
            RenderLed.Classes.Set("busy", _vm.Preview.IsRendering);
        }
    }

    private async void RunSafe(Func<MainViewModel, System.Threading.Tasks.Task> action, string op)
    {
        if (_vm is null) return;
        try { await action(_vm); }
        catch (Exception ex) { _vm.Log.Append($"[{op}] ERROR: {ex.Message}"); }
    }

    private void OnSourceMidiClick(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Preview.SetSourceAsync(false), "SourceMidi");
    private void OnSourceSidClick(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Preview.SetSourceAsync(true), "SourceSid");
    private void OnPlayClick(object? sender, RoutedEventArgs e) => RunSafe(vm => vm.Preview.TogglePlayAsync(), "Play");
    private void OnStopClick(object? sender, RoutedEventArgs e) => _vm?.Preview.Stop();
    private void OnRewindClick(object? sender, RoutedEventArgs e) => _vm?.Preview.Seek(0);
    private void OnLoopAClick(object? sender, RoutedEventArgs e) => _vm?.Preview.SetLoopA();
    private void OnLoopBClick(object? sender, RoutedEventArgs e) => _vm?.Preview.SetLoopB();
    private void OnLoopClearClick(object? sender, RoutedEventArgs e) => _vm?.Preview.ClearLoop();
}
