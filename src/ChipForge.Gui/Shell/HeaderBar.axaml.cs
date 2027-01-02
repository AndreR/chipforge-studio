using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

/// <summary>Global header / title bar: project context, hardware summary, presets and primary actions.</summary>
public partial class HeaderBar : UserControl
{
    private MainViewModel? _vm;

    public HeaderBar()
    {
        InitializeComponent();
    }

    private MainViewModel Vm => _vm!;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.Session.PropertyChanged -= OnStateChanged;
            _vm.Conversion.PropertyChanged -= OnStateChanged;
        }
        _vm = DataContext as MainViewModel;
        if (_vm is null) return;
        _vm.Session.PropertyChanged += OnStateChanged;
        _vm.Conversion.PropertyChanged += OnStateChanged;
        Refresh();
    }

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or "Item[]")
            Refresh();
    }

    private void OnStateChanged(object? sender, PropertyChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (_vm is null) return;
        var s = _vm.Session;
        ProjectNameText.Text = s.HasActiveSong
            ? s.MidiFileName
            : (s.IsBatch && !string.IsNullOrWhiteSpace(s.InputPath)
                ? System.IO.Path.GetFileName(s.InputPath.TrimEnd('\\', '/'))
                : Loc.Instance["NoProject"]);

        ModeText.Text = s.IsBatch
            ? Loc.Instance["ModeBatch"]
            : s.IsSidFileMode
                ? Loc.Instance["ModeSid"]
                : s.StandaloneSong?.ImportedSngPath is not null
                    ? Loc.Instance["ModeSng"]
                    : s.IsStandaloneMode
                        ? Loc.Instance["ModeStandalone"]
                        : Loc.Instance["ModeSingle"];
        ModeBadge.Classes.Set("accent", s.IsBatch || s.IsSidFileMode);

        var c = _vm.Conversion;
        int? limit = s.MaxRamBytes;
        if (c.LastRelocatedBytes > 0)
        {
            RamText.Text = limit is > 0 ? $"{c.LastRelocatedBytes}/{limit} B" : $"{c.LastRelocatedBytes} B";
            double frac = limit is > 0 ? c.LastRelocatedBytes / (double)limit.Value : 0;
            RamBadge.Classes.Set("ok", limit is > 0 && frac <= 0.85);
            RamBadge.Classes.Set("warn", limit is > 0 && frac is > 0.85 and <= 1.0);
            RamBadge.Classes.Set("error", limit is > 0 && frac > 1.0);
        }
        else
        {
            RamText.Text = limit is > 0 ? $"≤ {limit} B" : "RAM —";
            RamBadge.Classes.Set("ok", false);
            RamBadge.Classes.Set("warn", false);
            RamBadge.Classes.Set("error", false);
        }

        ConvertButton.IsEnabled = !c.IsConverting && !s.IsSidFileMode;
        ConvertText.Text = c.IsConverting ? Loc.Instance["Converting"] : Loc.Instance["Convert"];
    }

    // ── title bar drag / maximize ──
    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual v && v != HeaderRoot && v.FindAncestorOfType<Button>() is not null)
            return;
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && TopLevel.GetTopLevel(this) is Window w)
            w.BeginMoveDrag(e);
    }

    private void OnHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<Button>() is not null) return;
        if (TopLevel.GetTopLevel(this) is Window w)
            w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    // ── actions ──
    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            TaskExtensions.RunUiSafe(() => new AboutDialog(_vm).ShowDialog(owner), "About", _vm, showToast: true);
    }

    private void OnHelpClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && TopLevel.GetTopLevel(this) is Window owner)
            TaskExtensions.RunUiSafe(() => new HelpWindow(_vm.ActiveWorkspace).ShowDialog(owner), "Help", _vm, showToast: true);
    }

    private void OnProjectMenuOpening(object? sender, System.EventArgs e)
    {
        RecentFilesMenu.Items.Clear();
        if (_vm is null || _vm.RecentFiles.Count == 0)
        {
            RecentFilesMenu.Items.Add(new MenuItem { Header = Loc.Instance["RecentFilesEmpty"], IsEnabled = false });
        }
        else
        {
            foreach (var path in _vm.RecentFiles)
            {
                string p = path;
                var mi = new MenuItem { Header = System.IO.Path.GetFileName(p) };
                ToolTip.SetTip(mi, p);
                mi.Click += (_, _) => _vm.RunSafe(vm => vm.Actions.OpenRecentFileAsync(p), "OpenRecent", showToast: true);
                RecentFilesMenu.Items.Add(mi);
            }
        }

        ExamplesMenu.Items.Clear();
        var examples = State.ProjectSession.GetBundledExamplePaths();
        if (examples.Count == 0)
        {
            ExamplesMenu.Items.Add(new MenuItem { Header = Loc.Instance["RecentFilesEmpty"], IsEnabled = false });
        }
        else
        {
            foreach (var exPath in examples)
            {
                string p = exPath;
                var mi = new MenuItem { Header = State.ProjectSession.FormatExampleDisplayName(p) };
                ToolTip.SetTip(mi, System.IO.Path.GetFileName(p));
                mi.Click += (_, _) => _vm.RunSafe(vm => vm.Actions.OpenExampleAsync(p), "OpenExample", showToast: true);
                ExamplesMenu.Items.Add(mi);
            }
        }
    }

    private void OnNewSongClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.NewStandaloneSongAsync(), "NewSong", showToast: true);
    private void OnOpenMidiClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenMidiAsync(), "OpenMidi", showToast: true);
    private void OnOpenBatchClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenBatchFolderAsync(), "OpenBatch", showToast: true);
    private void OnOpenSngClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenSngAsync(), "OpenSng", showToast: true);
    private void OnOpenSidClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.OpenSidAsync(), "OpenSid", showToast: true);
    private void OnLoadProjectClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.LoadProjectAsync(), "LoadProject", showToast: true);
    private void OnSaveProjectClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.SaveProjectAsync(), "SaveProject", showToast: true);
    private void OnSaveProjectAsClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.SaveProjectAsAsync(), "SaveProjectAs", showToast: true);
    private void OnUndoClick(object? sender, RoutedEventArgs e) => Vm.Undo();
    private void OnRedoClick(object? sender, RoutedEventArgs e) => Vm.Redo();
    private void OnConvertClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Conversion.ConvertAsync(), "Convert", showToast: true);
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Vm.Conversion.Cancel();
    private void OnPlayVsidClick(object? sender, RoutedEventArgs e) => Vm.Conversion.PlayInVsid();
    private void OnOpenGt2Click(object? sender, RoutedEventArgs e) => Vm.Conversion.OpenInGt2();
    private void OnPlayU64Click(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Conversion.PlayOnU64Async(), "PlayU64", showToast: true);
    private void OnExportPrgClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.ExportPrgAsync(), "ExportPrg", showToast: true);
    private void OnOpenFolderClick(object? sender, RoutedEventArgs e) => Vm.Conversion.OpenOutputFolder();
    private void OnExportWavClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.ExportWavAsync(), "ExportWav", showToast: true);
    private void OnExportStemsClick(object? sender, RoutedEventArgs e) => _vm.RunSafe(async vm =>
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.Instance["DlgSelectStemsFolder"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(storage, "export", vm.Session.OutputPath ?? vm.Session.InputPath),
        });
        var folderPath = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        PickerFolderHelper.Remember("export", folderPath, isFolder: true);
        await vm.Preview.ExportStemsAsync(folderPath);
    }, "ExportStems", showToast: true);
    private void OnExportMp4Click(object? sender, RoutedEventArgs e) => _vm.RunSafe(vm => vm.Actions.ExportMp4Async(), "ExportMp4", showToast: true);
}
