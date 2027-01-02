using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ChipForge.Core;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Global transport: MIDI↔SID A/B, play/pause/stop, LCD, scrubber, speed and A-B loop.</summary>
public partial class TransportBar : UserControl
{
    private MainViewModel? _vm;
    private bool _suppressSubtuneSelection;
    private string? _lastSidListPath;
    private int _lastSidListCount;
    private long _subtuneSeq;
    private bool _subscribed;

    public TransportBar()
    {
        InitializeComponent();
        Scrubber.SeekRequested += sec => _vm?.Preview.Seek(sec);
        Scrubber.LoopChanged += (a, b) => _vm?.Preview.SetLoop(a, b);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Subscribe();
        RefreshSidSubtunePicker();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unsubscribe();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        Unsubscribe();
        _vm = DataContext as MainViewModel;
        if (VisualRoot is not null)
            Subscribe();
        RefreshSidSubtunePicker();
    }

    private void Subscribe()
    {
        if (_subscribed || _vm is null) return;
        _vm.Preview.PropertyChanged += OnPreviewChanged;
        _vm.Session.PropertyChanged += OnSessionChanged;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed || _vm is null) return;
        _vm.Preview.PropertyChanged -= OnPreviewChanged;
        _vm.Session.PropertyChanged -= OnSessionChanged;
        _subscribed = false;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectSession.LoadedSidFile)
            or nameof(ProjectSession.IsSidFileMode)
            or nameof(ProjectSession.ActiveSubtuneIndex))
        {
            RefreshSidSubtunePicker();
        }
    }

    private void RefreshSidSubtunePicker()
    {
        if (_vm is null) return;
        var s = _vm.Session;
        bool show = s.IsSidFileMode && s.Subtunes.Count > 1;
        SidSubtuneCombo.IsVisible = show;
        if (!show)
        {
            if (_lastSidListPath is not null || _lastSidListCount != 0)
            {
                _subtuneSeq++;
                _suppressSubtuneSelection = true;
                try
                {
                    SidSubtuneCombo.ItemsSource = null;
                    _lastSidListPath = null;
                    _lastSidListCount = 0;
                }
                finally { _suppressSubtuneSelection = false; }
            }
            return;
        }
        _suppressSubtuneSelection = true;
        try
        {
            string? curPath = s.LoadedSidFile?.Path;
            int curCount = s.Subtunes.Count;
            if (!string.Equals(curPath, _lastSidListPath, StringComparison.OrdinalIgnoreCase) || curCount != _lastSidListCount)
            {
                _subtuneSeq++;
                SidSubtuneCombo.ItemsSource = s.Subtunes.Select(st => st.Name).ToArray();
                _lastSidListPath = curPath;
                _lastSidListCount = curCount;
            }
            SidSubtuneCombo.SelectedIndex = Math.Clamp(s.ActiveSubtuneIndex, 0, Math.Max(0, curCount - 1));
        }
        finally
        {
            _suppressSubtuneSelection = false;
        }
    }

    private void OnSidSubtuneChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSubtuneSelection || _vm is null || SidSubtuneCombo.SelectedIndex < 0)
            return;
        var vm = _vm;
        var sid = vm.Session.LoadedSidFile;
        if (sid is null) return;
        int prev = vm.Session.ActiveSubtuneIndex;
        int idx = Math.Clamp(SidSubtuneCombo.SelectedIndex, 0, Math.Max(0, sid.SubtuneCount - 1));
        if (idx == prev) return;

        bool ntscOverride = vm.Session.VideoStandardIndex == 1;
        string path = sid.Path;
        long seq = ++_subtuneSeq;
        vm.RunSafe(async m =>
        {
            try
            {
                var updated = await Task.Run(() =>
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    return NativeDsp.InspectSidFile(path, bytes, subtune: idx, ntscOverride: ntscOverride);
                });
                if (seq != _subtuneSeq
                    || !m.Session.IsSidFileMode
                    || !string.Equals(m.Session.LoadedSidFile?.Path, path, StringComparison.OrdinalIgnoreCase))
                    return;
                if (updated is null)
                {
                    m.ShowToast(Loc.Instance["SidLoadError"], 4000);
                    Dispatcher.UIThread.Post(RefreshSidSubtunePicker);
                    return;
                }
                m.Session.ApplySidSubtuneSpec(updated, idx);
                await m.Preview.RenderAndLoadAsync(0.0, autoPlay: true);
            }
            catch (Exception ex)
            {
                if (seq != _subtuneSeq) return;
                m.Log.Append($"ERROR switching .sid subtune: {ex.Message}");
                m.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
                Dispatcher.UIThread.Post(RefreshSidSubtunePicker);
            }
        }, "SidSubtune");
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

    private void OnSourceMidiClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Preview.SetSourceAsync(false), "SourceMidi");
    private void OnSourceSidClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Preview.SetSourceAsync(true), "SourceSid");
    private void OnPlayClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Preview.TogglePlayAsync(), "Play");
    private void OnStopClick(object? sender, RoutedEventArgs e) => _vm?.Preview.Stop();
    private void OnRewindClick(object? sender, RoutedEventArgs e) => _vm?.Preview.Seek(0);
    private void OnLoopAClick(object? sender, RoutedEventArgs e) => _vm?.Preview.SetLoopA();
    private void OnLoopBClick(object? sender, RoutedEventArgs e) => _vm?.Preview.SetLoopB();
    private void OnLoopClearClick(object? sender, RoutedEventArgs e) => _vm?.Preview.ClearLoop();
}
