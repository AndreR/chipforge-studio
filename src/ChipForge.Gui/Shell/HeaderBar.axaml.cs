using System.ComponentModel;
using System.Linq;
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
        ProjectNameText.Text = string.IsNullOrWhiteSpace(s.InputPath)
            ? Loc.Instance["NoProject"]
            : System.IO.Path.GetFileName(s.InputPath.TrimEnd('\\', '/'));

        ModeText.Text = s.IsBatch ? Loc.Instance["ModeBatch"] : Loc.Instance["ModeSingle"];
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
            await new AboutDialog().ShowDialog(owner);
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
            return;
        }
        foreach (var path in _vm.RecentFiles)
        {
            string p = path;
            var mi = new MenuItem { Header = System.IO.Path.GetFileName(p) };
            ToolTip.SetTip(mi, p);
            mi.Click += async (_, _) => await Vm.Actions.OpenRecentFileAsync(p);
            RecentFilesMenu.Items.Add(mi);
        }
    }

    private async void OnOpenMidiClick(object? sender, RoutedEventArgs e) => await Vm.Actions.OpenMidiAsync();
    private async void OnOpenBatchClick(object? sender, RoutedEventArgs e) => await Vm.Actions.OpenBatchFolderAsync();
    private async void OnOpenSngClick(object? sender, RoutedEventArgs e) => await Vm.Actions.OpenSngAsync();
    private async void OnLoadProjectClick(object? sender, RoutedEventArgs e) => await Vm.Actions.LoadProjectAsync();
    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e) => await Vm.Actions.SaveProjectAsync();
    private async void OnConvertClick(object? sender, RoutedEventArgs e) => await Vm.Conversion.ConvertAsync();
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Vm.Conversion.Cancel();
    private void OnPlayVsidClick(object? sender, RoutedEventArgs e) => Vm.Conversion.PlayInVsid();
    private void OnOpenGt2Click(object? sender, RoutedEventArgs e) => Vm.Conversion.OpenInGt2();
    private async void OnPlayU64Click(object? sender, RoutedEventArgs e) => await Vm.Conversion.PlayOnU64Async();
    private async void OnExportPrgClick(object? sender, RoutedEventArgs e) => await Vm.Actions.ExportPrgAsync();
    private void OnOpenFolderClick(object? sender, RoutedEventArgs e) => Vm.Conversion.OpenOutputFolder();
    private async void OnExportWavClick(object? sender, RoutedEventArgs e) => await Vm.Actions.ExportWavAsync();
    private async void OnExportStemsClick(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Zielordner für SID-Stems (WAV) wählen",
            AllowMultiple = false,
        });
        var folderPath = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        await Vm.Preview.ExportStemsAsync(folderPath);
    }
    private async void OnExportMp4Click(object? sender, RoutedEventArgs e) => await Vm.Actions.ExportMp4Async();
}
