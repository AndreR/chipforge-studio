using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using ChipForge.Gui.State;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Services;

public enum ToolKind { Gt2Reloc, Zx02, Vsid, Gt2Exe }

/// <summary>
/// UI-level actions that need the window (file pickers, clipboard, drag &amp; drop).
/// Shared by header, views and keyboard shortcuts so every entry point behaves identically.
/// </summary>
public sealed class ShellActions
{
    private readonly TopLevel _top;
    private readonly MainViewModel _vm;

    public ShellActions(TopLevel top, MainViewModel vm)
    {
        _top = top;
        _vm = vm;
    }

    public Func<Task<bool>>? ConfirmDiscardChangesAsync { get; set; }

    private IStorageProvider Storage => _top.StorageProvider;
    private ProjectSession Session => _vm.Session;

    public async Task<bool> ConfirmReplaceActiveAsync() =>
        !Session.HasUnsavedChanges || ConfirmDiscardChangesAsync is null || await ConfirmDiscardChangesAsync();

    // ───────────────────────────── Input / output ─────────────────────────────

    public async Task NewStandaloneSongAsync()
    {
        if (!await ConfirmReplaceActiveAsync()) return;
        _vm.ActiveWorkspace = Workspace.Tracker;
        await _vm.Tracker.CreateNewStandaloneSongAsync();
        _vm.ShowToast(Loc.Instance["ToastNewBlankSong"]);
    }

    public async Task OpenMidiAsync()
    {
        if (!await ConfirmReplaceActiveAsync()) return;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["DlgSelectMidi"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "midi", Session.InputPath),
            FileTypeFilter =
            [
                new FilePickerFileType("MIDI & Audio") { Patterns = ["*.mid", "*.midi", "*.mp3", "*.ogg", "*.flac", "*.wav"] },
                new FilePickerFileType("MIDI") { Patterns = ["*.mid", "*.midi"] },
                new FilePickerFileType("Audio (Audio2Sid)") { Patterns = ["*.mp3", "*.ogg", "*.flac", "*.wav"] },
                FilePickerFileTypes.All
            ],
        });
        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(file)) return;
        PickerFolderHelper.Remember("midi", file);
        if (ChipForge.Core.Audio2Sid.Audio2SidService.IsSupportedAudioFile(file))
        {
            await ImportAudioAsync(file);
            return;
        }
        Session.SetMidiInput(file);
        Session.ClearDirty();
        _vm.AddRecentFile(file);
        _vm.ShowToast($"MIDI: {Path.GetFileName(file)}");
    }

    public async Task ImportAudioAsync(string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath)) return;
        string name = Path.GetFileName(audioPath);
        using var activity = _vm.Progress.Begin(
            status: $"Audio2Sid: {name}",
            isIndeterminate: true,
            animateScope: true,
            showInTaskbar: false,
            priority: ActivityPriority.Foreground);
        _vm.ShowToast(Loc.Format("ToastAudio2SidSeparating", name));
        _vm.Log.Append($"[Audio2Sid] Import started: {audioPath}");
        try
        {
            var res = await ChipForge.Core.Audio2Sid.Audio2SidService.ExtractMidiAndRefsAsync(
                audioPath,
                onStatus: stage => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    activity.Report($"Audio2Sid: {stage}");
                    _vm.ShowToast($"Audio2Sid: {stage}");
                }),
                onLog: line => Avalonia.Threading.Dispatcher.UIThread.Post(() => _vm.Log.Append(line)));

            Session.SetAudioExtractedInput(audioPath, res.TranscribedMidiPath, res.RefMap, res.AudioRefsPath);
            Session.ClearDirty();
            _vm.AddRecentFile(audioPath);
            int refCount = (res.RefMap?.Melodic?.Count ?? 0) + (res.RefMap?.Drums?.Count ?? 0);
            _vm.ShowToast(Loc.Format("ToastAudio2SidReady", name, refCount));
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"[Audio2Sid] ERROR: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastAudio2SidError", ex.Message));
        }
    }

    public async Task OpenBatchFolderAsync()
    {
        if (!await ConfirmReplaceActiveAsync()) return;
        var folders = await Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.Instance["DlgSelectBatch"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "batch", Session.InputPath),
        });
        var folder = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folder)) return;
        PickerFolderHelper.Remember("batch", folder, isFolder: true);
        Session.SetBatchInput(folder);
        Session.ClearDirty();
    }

    public async Task BrowseOutputAsync()
    {
        if (Session.IsBatch)
        {
            var folders = await Storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Loc.Instance["DlgSelectOutFolder"],
                AllowMultiple = false,
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "sng", Session.OutputPath),
            });
            var folder = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                PickerFolderHelper.Remember("sng", folder, isFolder: true);
                Session.OutputPath = folder;
            }
            return;
        }

        var suggestedName = !string.IsNullOrWhiteSpace(Session.InputPath)
            ? Path.GetFileNameWithoutExtension(Session.InputPath) + ".sng"
            : "output.sng";
        var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["DlgSaveSng"],
            SuggestedFileName = suggestedName,
            DefaultExtension = "sng",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "sng", Session.OutputPath),
            FileTypeChoices = [new FilePickerFileType("GoatTracker2 Song") { Patterns = ["*.sng"] }],
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            PickerFolderHelper.Remember("sng", path);
            Session.OutputPath = path;
        }
    }

    public async Task OpenSidAsync()
    {
        if (!await ConfirmReplaceActiveAsync()) return;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["DlgSelectSid"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "sid", Session.LoadedSidFile?.Path),
            FileTypeFilter =
            [
                new FilePickerFileType("C64 SID File (.sid/.psid/.rsid)") { Patterns = ["*.sid", "*.psid", "*.rsid"] },
                FilePickerFileTypes.All,
            ],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrWhiteSpace(path)) return;

        await LoadAndShowSidFileAsync(path);
    }

    private async Task LoadAndShowSidFileAsync(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                _vm.ShowToast(Loc.Format("ToastFileNotFound", Path.GetFileName(path ?? "")), 4000);
                return;
            }
            var spec = await Task.Run(() =>
            {
                byte[] bytes = File.ReadAllBytes(path);
                return ChipForge.Core.NativeDsp.InspectSidFile(path, bytes);
            });
            if (spec is null)
            {
                string err = Loc.Instance["SidLoadError"];
                _vm.Log.Append($"ERROR loading .sid: {err}");
                _vm.ShowToast(err, 4000);
                return;
            }
            PickerFolderHelper.Remember("sid", path);
            Session.ApplyLoadedSidSpec(spec);
            Session.ClearDirty();
            _vm.AddRecentFile(path);
            _vm.MonitorOpen = true;
            _vm.MonitorStageOpen = true;
            _vm.Preview.ClearLoop();
            await _vm.Preview.SetSourceAsync(isSid: true, triggerRender: false);
            bool ok = await _vm.Preview.RenderAndLoadAsync(0.0, autoPlay: true);
            if (!ok)
            {
                string err = Loc.Instance["SidLoadError"];
                _vm.Log.Append($"ERROR rendering .sid '{Path.GetFileName(path)}'");
                _vm.ShowToast(err, 4000);
                return;
            }
            _vm.ShowToast(Loc.Format("ToastSidLoaded", Session.MidiFileName));
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"ERROR loading .sid: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }

    public async Task OpenSngAsync()
    {
        if (!await ConfirmReplaceActiveAsync()) return;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["TrackerOpenSng"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "sng", Session.OutputPath),
            FileTypeFilter =
            [
                new FilePickerFileType("GoatTracker2 Song (.sng)") { Patterns = ["*.sng"] },
                FilePickerFileTypes.All,
            ],
        });
        var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            PickerFolderHelper.Remember("sng", path);
            await _vm.Tracker.ImportSngFileAsync(path);
            Session.ClearDirty();
            _vm.AddRecentFile(path);
            _vm.ActiveWorkspace = Workspace.Tracker;
            _vm.ShowToast($"SNG: {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"ERROR importing .sng: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }

    public async Task OpenExampleAsync(string path)
    {
        if (!await ConfirmReplaceActiveAsync()) return;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _vm.ShowToast(Loc.Format("ToastFileNotFound", Path.GetFileName(path ?? "")));
            return;
        }
        try
        {
            string ext = Path.GetExtension(path);
            if (ext.Equals(".sng", StringComparison.OrdinalIgnoreCase))
            {
                await _vm.Tracker.ImportSngFileAsync(path);
                Session.ClearDirty();
                _vm.ActiveWorkspace = Workspace.Tracker;
                _vm.ShowToast(Loc.Format("ToastExampleLoaded", ProjectSession.FormatExampleDisplayName(path)));
            }
            else if (IsProjectFile(path))
            {
                Session.LoadProject(path);
                Session.ActiveProjectPath = null;
                Session.ClearDirty();
                _vm.ActiveWorkspace = Workspace.Tracker;
                await _vm.Tracker.EnsureSnapshotAsync();
                _vm.ShowToast(Loc.Format("ToastExampleLoaded", ProjectSession.FormatExampleDisplayName(path)));
            }
            else
            {
                _vm.Log.Append($"ERROR loading example '{path}': unsupported extension '{ext}'");
                _vm.ShowToast(Loc.Format("ToastUnsupportedFile", Path.GetFileName(path)), 4000);
            }
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"ERROR loading example '{path}': {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }

    public async Task OpenRecentFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _vm.ShowToast(Loc.Format("ToastFileNotFound", Path.GetFileName(path)));
            return;
        }
        var ext = Path.GetExtension(path);
        if (ext.Equals(".mid", StringComparison.OrdinalIgnoreCase) || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase))
        {
            if (!await ConfirmReplaceActiveAsync()) return;
            Session.SetMidiInput(path);
            Session.ClearDirty();
            _vm.AddRecentFile(path);
            _vm.ShowToast($"MIDI: {Path.GetFileName(path)}");
        }
        else if (ChipForge.Core.Audio2Sid.Audio2SidService.IsSupportedAudioFile(path))
        {
            if (!await ConfirmReplaceActiveAsync()) return;
            await ImportAudioAsync(path);
        }
        else if (ProjectSession.IsSidFileExtension(path))
        {
            if (!await ConfirmReplaceActiveAsync()) return;
            await LoadAndShowSidFileAsync(path);
        }
        else if (ext.Equals(".sng", StringComparison.OrdinalIgnoreCase))
        {
            if (!await ConfirmReplaceActiveAsync()) return;
            try
            {
                PickerFolderHelper.Remember("sng", path);
                await _vm.Tracker.ImportSngFileAsync(path);
                Session.ClearDirty();
                _vm.AddRecentFile(path);
                _vm.ActiveWorkspace = Workspace.Tracker;
                _vm.ShowToast($"SNG: {Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                _vm.Log.Append($"ERROR importing .sng: {ex.Message}");
                _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
            }
        }
        else if (ext.Equals(".sidfont", StringComparison.OrdinalIgnoreCase))
        {
            _vm.SidFont.LoadPackFile(path, append: false);
            _vm.AddRecentFile(path);
            _vm.ActiveWorkspace = Workspace.SidFont;
            _vm.ShowToast($"SidFont: {Path.GetFileName(path)}");
        }
        else if (IsProjectFile(path))
        {
            if (!await ConfirmReplaceActiveAsync()) return;
            try
            {
                Session.LoadProject(path);
                Session.ClearDirty();
                _vm.AddRecentFile(path);
                ShowProjectLoadedToast(path);
            }
            catch (Exception ex)
            {
                _vm.Log.Append($"ERROR loading project: {ex.Message}");
                _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
            }
        }
    }

    public async Task BrowseSoundFontAsync()
    {
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["DlgSelectSf2"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "sf2", Session.SoundFontPath),
            FileTypeFilter = [new FilePickerFileType("SoundFont 2") { Patterns = ["*.sf2"] }, FilePickerFileTypes.All],
        });
        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(file)) return;
        PickerFolderHelper.Remember("sf2", file);
        Session.SoundFontPath = file;
        _vm.SaveSettings();
    }

    public async Task BrowseToolAsync(ToolKind kind)
    {
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["DlgSelectTool"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "tools"),
            FileTypeFilter =
            [
                new FilePickerFileType("Executables") { Patterns = OperatingSystem.IsWindows() ? ["*.exe"] : ["*"] },
                FilePickerFileTypes.All,
            ],
        });
        var picked = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(picked)) return;
        PickerFolderHelper.Remember("tools", picked);
        switch (kind)
        {
            case ToolKind.Gt2Reloc: Session.Gt2RelocPath = picked; break;
            case ToolKind.Zx02: Session.Zx02Path = picked; break;
            case ToolKind.Vsid: Session.VsidPath = picked; break;
            case ToolKind.Gt2Exe: Session.Gt2ExePath = picked; break;
        }
        _vm.SaveSettings();
        _vm.Conversion.RefreshActionStates();
    }

    // ───────────────────────────── Project files ─────────────────────────────

    public async Task LoadProjectAsync()
    {
        if (!await ConfirmReplaceActiveAsync()) return;
        var files = await Storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Instance["DlgLoadProject"],
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "project", Session.InputPath),
            FileTypeFilter = [new FilePickerFileType("ChipForge Project") { Patterns = ["*.chipforge"] }, FilePickerFileTypes.All],
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        PickerFolderHelper.Remember("project", path);
        try
        {
            Session.LoadProject(path);
            Session.ClearDirty();
            _vm.AddRecentFile(path);
            _vm.Log.Append($"[Project] Loaded: {path}");
            ShowProjectLoadedToast(path);
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"ERROR loading project: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }

    public async Task<bool> SaveProjectAsync()
    {
        if (!string.IsNullOrWhiteSpace(Session.ActiveProjectPath))
        {
            string? dir = Path.GetDirectoryName(Session.ActiveProjectPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                return SaveProjectToPath(Session.ActiveProjectPath);
        }
        return await SaveProjectAsAsync();
    }

    public async Task<bool> SaveProjectAsAsync()
    {
        string suggested;
        if (!string.IsNullOrWhiteSpace(Session.ActiveProjectPath))
            suggested = Path.GetFileName(Session.ActiveProjectPath);
        else if (Session.IsStandaloneMode && !string.IsNullOrWhiteSpace(Session.SongTitle))
            suggested = SanitizeFileName(Session.SongTitle) + ".chipforge";
        else if (!string.IsNullOrWhiteSpace(Session.InputPath))
            suggested = Path.GetFileNameWithoutExtension(Session.InputPath) + ".chipforge";
        else
            suggested = "untitled_sid.chipforge";

        var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["DlgSaveProject"],
            SuggestedFileName = suggested,
            DefaultExtension = "chipforge",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "project", Session.ActiveProjectPath ?? Session.InputPath),
            FileTypeChoices = [new FilePickerFileType("ChipForge Project") { Patterns = ["*.chipforge"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return false;
        return SaveProjectToPath(path);
    }

    private bool SaveProjectToPath(string path)
    {
        PickerFolderHelper.Remember("project", path);
        try
        {
            Session.SaveProject(path);
            Session.ClearDirty();
            _vm.AddRecentFile(path);
            _vm.Log.Append($"[Project] Saved: {path}");
            _vm.ShowToast(Loc.Format("ToastProjectSaved", Path.GetFileName(path)));
            return true;
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"ERROR saving project: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
            return false;
        }
    }

    private void ShowProjectLoadedToast(string path)
    {
        if (!string.IsNullOrWhiteSpace(Session.MissingProjectSourcePath))
            _vm.ShowToast(Loc.Format("ToastMissingProjectSource", Path.GetFileName(Session.MissingProjectSourcePath)), 5000);
        else
            _vm.ShowToast(Loc.Format("ToastProjectLoaded", Path.GetFileName(path)));
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        string cleaned = new string(chars).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "untitled_sid" : cleaned;
    }

    // ───────────────────────────── Export ─────────────────────────────

    public async Task ExportPrgAsync()
    {
        var sid = _vm.Conversion.LastSidPath;
        if (string.IsNullOrWhiteSpace(sid) || !File.Exists(sid)) return;
        var precheck = ChipForge.Core.SidToPrgExporter.InspectSidForPrg(sid, Session.Multispeed);
        if (!precheck.IsValidPsid || precheck.IsTooLarge || precheck.ErrorKey is not null)
        {
            string errKey = precheck.ErrorKey ?? "PrgErrInvalidPsid";
            string msg = Loc.Instance[errKey];
            _vm.Log.Append($"ERROR exporting PRG: {msg}");
            _vm.ShowToast(msg, 5000);
            return;
        }
        var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["DlgExportPrg"],
            SuggestedFileName = Path.GetFileNameWithoutExtension(sid) + ".prg",
            DefaultExtension = "prg",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "export", sid),
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        PickerFolderHelper.Remember("export", path);
        var res = _vm.Conversion.ExportPrg(path);
        if (!res.Ok)
            _vm.ShowToast(Loc.Instance[res.ErrorKey ?? "PrgErrInvalidPsid"], 5000);
        else if (res.WarningKeys.Count > 0)
            _vm.ShowToast(string.Join(" | ", res.WarningKeys.Select(k => Loc.Instance[k])), 5000);
    }

    public async Task ExportWavAsync()
    {
        var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["DlgExportWav"],
            SuggestedFileName = _vm.Preview.SuggestedExportName("wav"),
            DefaultExtension = "wav",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "export", Session.InputPath),
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        PickerFolderHelper.Remember("export", path);
        await _vm.Preview.ExportWavAsync(path);
    }

    public async Task ExportMp4Async()
    {
        var dlg = new Shell.Mp4ExportWindow(_vm);
        if (_top is Window owner)
            await dlg.ShowDialog(owner);
        else
            dlg.Show();
    }

    // ───────────────────────────── Clipboard ─────────────────────────────

    public async Task CopyTextAsync(string? text, string? logMessage = null)
    {
        if (string.IsNullOrWhiteSpace(text) || _top.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(text);
        if (logMessage is not null) _vm.Log.Append(logMessage);
    }

    // ───────────────────────────── Drag & drop ─────────────────────────────

    public static void OnDragOver(DragEventArgs e) =>
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;

    private static bool IsProjectFile(string path) =>
        Path.GetExtension(path).Equals(".chipforge", StringComparison.OrdinalIgnoreCase);

    public async Task OnDropAsync(DragEventArgs e)
    {
        try
        {
            var path = e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;

            if (Directory.Exists(path))
            {
                if (!await ConfirmReplaceActiveAsync()) return;
                Session.SetBatchInput(path);
                Session.ClearDirty();
                _vm.Log.Append($"[Drop] Batch folder: {path}");
                _vm.ActiveWorkspace = Workspace.Project;
                return;
            }
            if (!File.Exists(path)) return;
            var ext = Path.GetExtension(path);
            if (ext.Equals(".sf2", StringComparison.OrdinalIgnoreCase))
            {
                Session.Autotune = true;
                Session.SoundFontPath = path;
                _vm.SaveSettings();
                _vm.Log.Append($"[Drop] SoundFont: {Path.GetFileName(path)}");
                _vm.ShowToast($"SoundFont: {Path.GetFileName(path)}");
            }
            else if (ext.Equals(".mid", StringComparison.OrdinalIgnoreCase) || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase))
            {
                if (!await ConfirmReplaceActiveAsync()) return;
                Session.SetMidiInput(path);
                Session.ClearDirty();
                _vm.AddRecentFile(path);
                _vm.Log.Append($"[Drop] MIDI: {Path.GetFileName(path)}");
                _vm.ShowToast($"MIDI: {Path.GetFileName(path)}");
            }
            else if (ChipForge.Core.Audio2Sid.Audio2SidService.IsSupportedAudioFile(path))
            {
                if (!await ConfirmReplaceActiveAsync()) return;
                PickerFolderHelper.Remember("midi", path);
                _vm.Log.Append($"[Drop] Audio (Audio2Sid): {Path.GetFileName(path)}");
                await ImportAudioAsync(path);
            }
            else if (ext.Equals(".sidfont", StringComparison.OrdinalIgnoreCase))
            {
                _vm.SidFont.LoadPackFile(path, append: false);
                _vm.AddRecentFile(path);
                _vm.Log.Append($"[Drop] SidFont: {Path.GetFileName(path)}");
                _vm.ActiveWorkspace = Workspace.SidFont;
                _vm.ShowToast($"SidFont: {Path.GetFileName(path)}");
            }
            else if (ProjectSession.IsSidFileExtension(path))
            {
                if (!await ConfirmReplaceActiveAsync()) return;
                _vm.Log.Append($"[Drop] C64 SID: {Path.GetFileName(path)}");
                await LoadAndShowSidFileAsync(path);
            }
            else if (ext.Equals(".sng", StringComparison.OrdinalIgnoreCase))
            {
                if (!await ConfirmReplaceActiveAsync()) return;
                PickerFolderHelper.Remember("sng", path);
                _vm.Log.Append($"[Drop] GoatTracker2 Song: {Path.GetFileName(path)}");
                await ImportDroppedSngAsync(path);
            }
            else if (IsProjectFile(path))
            {
                if (!await ConfirmReplaceActiveAsync()) return;
                Session.LoadProject(path);
                Session.ClearDirty();
                _vm.AddRecentFile(path);
                _vm.Log.Append($"[Drop] Project: {Path.GetFileName(path)}");
                ShowProjectLoadedToast(path);
            }
            else
            {
                _vm.ShowToast(Loc.Format("ToastUnsupportedFile", Path.GetFileName(path)));
            }
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"[Drop] ERROR: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }

    private async Task ImportDroppedSngAsync(string path)
    {
        try
        {
            await _vm.Tracker.ImportSngFileAsync(path);
            _vm.AddRecentFile(path);
            Session.ClearDirty();
            _vm.ActiveWorkspace = Workspace.Tracker;
            _vm.ShowToast($"SNG: {Path.GetFileName(path)}");
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"ERROR importing .sng: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }
}
