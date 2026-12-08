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

    private async Task<bool> ConfirmReplaceActiveAsync() =>
        !Session.HasUnsavedChanges || ConfirmDiscardChangesAsync is null || await ConfirmDiscardChangesAsync();

    // ───────────────────────────── Input / output ─────────────────────────────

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
        _vm.Preview.IsImportingAudio = true;
        _vm.Preview.AudioImportStatus = $"Audio2Sid: {name}";
        _vm.ShowToast(Loc.Format("ToastAudio2SidSeparating", name));
        _vm.Log.Append($"[Audio2Sid] Import started: {audioPath}");
        try
        {
            var res = await ChipForge.Core.Audio2Sid.Audio2SidService.ExtractMidiAndRefsAsync(
                audioPath,
                onStatus: stage => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _vm.Preview.AudioImportStatus = $"Audio2Sid: {stage}";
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
        finally
        {
            _vm.Preview.IsImportingAudio = false;
            _vm.Preview.AudioImportStatus = "";
        }
    }

    public async Task OpenBatchFolderAsync()
    {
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
                _vm.ShowToast(Loc.Format("ToastProjectLoaded", Path.GetFileName(path)));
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
            _vm.ShowToast(Loc.Format("ToastProjectLoaded", Path.GetFileName(path)));
        }
        catch (Exception ex)
        {
            _vm.Log.Append($"ERROR loading project: {ex.Message}");
            _vm.ShowToast(Loc.Format("ToastError", ex.Message), 4000);
        }
    }

    public async Task<bool> SaveProjectAsync()
    {
        var suggested = Session.HasMidi
            ? Path.GetFileNameWithoutExtension(Session.InputPath) + ".chipforge"
            : "arrangement.chipforge";
        var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["DlgSaveProject"],
            SuggestedFileName = suggested,
            DefaultExtension = "chipforge",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "project", Session.InputPath),
            FileTypeChoices = [new FilePickerFileType("ChipForge Project") { Patterns = ["*.chipforge"] }],
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return false;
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
            return false;
        }
    }

    // ───────────────────────────── Export ─────────────────────────────

    public async Task ExportPrgAsync()
    {
        var sid = _vm.Conversion.LastSidPath;
        if (string.IsNullOrWhiteSpace(sid) || !File.Exists(sid)) return;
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
        _vm.Conversion.ExportPrg(path);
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
        var file = await Storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Loc.Instance["DlgExportMp4"],
            SuggestedFileName = _vm.Preview.SuggestedExportName("mp4"),
            DefaultExtension = "mp4",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(Storage, "export", Session.InputPath),
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        PickerFolderHelper.Remember("export", path);
        await _vm.Preview.ExportMp4Async(path);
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
        Path.GetExtension(path).Equals(".chipforge", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".chipforge.json", StringComparison.OrdinalIgnoreCase);

    public async void OnDrop(DragEventArgs e)
    {
        try
        {
            var path = e.DataTransfer.TryGetFiles()?.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;

            if (Directory.Exists(path))
            {
                if (!await ConfirmReplaceActiveAsync()) return;
                Session.SetBatchInput(path);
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
                _vm.ShowToast(Loc.Format("ToastProjectLoaded", Path.GetFileName(path)));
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
