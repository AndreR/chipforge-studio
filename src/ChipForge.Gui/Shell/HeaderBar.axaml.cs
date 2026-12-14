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
        Loc.Instance.PropertyChanged += (_, _) => Refresh();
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
            : s.StandaloneSong?.ImportedSngPath is not null
                ? Loc.Instance["ModeSng"]
                : s.IsStandaloneMode
                    ? Loc.Instance["ModeStandalone"]
                    : Loc.Instance["ModeSingle"];
        ModeBadge.Classes.Set("accent", s.IsBatch);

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

        ConvertButton.IsEnabled = !c.IsConverting;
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
    private async void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner)
            await new AboutDialog(_vm).ShowDialog(owner);
    }

    private async void OnHelpClick(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null && TopLevel.GetTopLevel(this) is Window owner)
            await new HelpWindow(_vm.ActiveWorkspace).ShowDialog(owner);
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
                mi.Click += (_, _) => RunSafe(() => Vm.Actions.OpenRecentFileAsync(p), "OpenRecent");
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
                mi.Click += (_, _) => RunSafe(() => Vm.Actions.OpenExampleAsync(p), "OpenExample");
                ExamplesMenu.Items.Add(mi);
            }
        }
    }

    private async void RunSafe(Func<Task> action, string op)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Vm.Log.Append($"[{op}] ERROR: {ex.Message}");
            Vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }

    private void OnNewSongClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.NewStandaloneSongAsync, "NewSong");
    private void OnOpenMidiClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.OpenMidiAsync, "OpenMidi");
    private void OnOpenBatchClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.OpenBatchFolderAsync, "OpenBatch");
    private void OnOpenSngClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.OpenSngAsync, "OpenSng");
    private void OnLoadProjectClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.LoadProjectAsync, "LoadProject");
    private void OnSaveProjectClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.SaveProjectAsync, "SaveProject");
    private void OnSaveProjectAsClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.SaveProjectAsAsync, "SaveProjectAs");
    private void OnUndoClick(object? sender, RoutedEventArgs e) => Vm.Undo();
    private void OnRedoClick(object? sender, RoutedEventArgs e) => Vm.Redo();
    private void OnConvertClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Conversion.ConvertAsync, "Convert");
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Vm.Conversion.Cancel();
    private void OnPlayVsidClick(object? sender, RoutedEventArgs e) => Vm.Conversion.PlayInVsid();
    private void OnOpenGt2Click(object? sender, RoutedEventArgs e) => Vm.Conversion.OpenInGt2();
    private void OnPlayU64Click(object? sender, RoutedEventArgs e) => RunSafe(Vm.Conversion.PlayOnU64Async, "PlayU64");
    private void OnExportPrgClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.ExportPrgAsync, "ExportPrg");
    private void OnOpenFolderClick(object? sender, RoutedEventArgs e) => Vm.Conversion.OpenOutputFolder();
    private void OnExportWavClick(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.ExportWavAsync, "ExportWav");
    private void OnExportStemsClick(object? sender, RoutedEventArgs e) => RunSafe(async () =>
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.Instance["DlgSelectStemsFolder"],
            AllowMultiple = false,
        });
        var folderPath = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        await Vm.Preview.ExportStemsAsync(folderPath);
    }, "ExportStems");
    private void OnExportMp4Click(object? sender, RoutedEventArgs e) => RunSafe(Vm.Actions.ExportMp4Async, "ExportMp4");
}
