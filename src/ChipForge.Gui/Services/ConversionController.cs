using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using ChipForge.Core;
using ChipForge.Gui.State;

namespace ChipForge.Gui.Services;

public sealed class BatchResultRow(string midiPath, ConversionResult result) : ObservableObject
{
    public string MidiPath { get; } = midiPath;
    public ConversionResult Result { get; } = result;
    public string FileName => Path.GetFileName(MidiPath);
    public string DurationText => string.Create(Loc.Instance.CurrentCulture, $"{Result.DurationSec:F1} s");
    public string RelocText => $"{Result.RelocatedBytes} B";
    public string Zx02Text => Result.Zx02Bytes > 0 ? $"{Result.Zx02Bytes} B" : "—";
    public double? RetentionValue => Result.FidelityReport is { } f ? f.NoteRetention * 100.0 : null;
    public string RetentionText => Result.FidelityReport is { } f ? f.NoteRetention.ToString("P0", Loc.Instance.CurrentCulture) : "—";

    public void RefreshLocale()
    {
        OnPropertyChanged(nameof(DurationText));
        OnPropertyChanged(nameof(RetentionText));
    }
}

public sealed record RamAdvice(string Title, RamSuggestionAction? Action, bool IsAutoFit);

/// <summary>
/// Runs single-file and batch conversions, tracks the last result (fidelity report, RAM, output files),
/// the RAM-budget assistant and the external player/export actions.
/// </summary>
public sealed partial class ConversionController : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;
    private readonly LogService _log;
    private readonly AppProgressService _appProgress;
    private readonly HashSet<string> _sessionOwnedOutputs = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private ConversionOptions? _advisorOptions;

    public Func<IReadOnlyList<string>, Task<bool>>? ConfirmOverwriteAsync { get; set; }

    public ConversionController(ProjectSession session, LogService log, AppProgressService? progress = null)
    {
        _session = session;
        _log = log;
        _appProgress = progress ?? new AppProgressService();
        _session.PropertyChanged += OnSessionPropertyChanged;
        _session.MidiLoaded += OnSessionMidiLoaded;
        Loc.Instance.PropertyChanged += OnLocaleChanged;
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProjectSession.VsidPath) or nameof(ProjectSession.Gt2ExePath) or nameof(ProjectSession.Ultimate64Host))
            RefreshActionStates();
        else if (e.PropertyName == nameof(ProjectSession.InputPath))
            _sessionOwnedOutputs.Clear();
    }

    private void OnSessionMidiLoaded() => _sessionOwnedOutputs.Clear();

    private void OnLocaleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(Loc.CurrentCulture))
        {
            foreach (var row in BatchResults)
                row.RefreshLocale();
        }
    }

    public void Dispose()
    {
        _session.PropertyChanged -= OnSessionPropertyChanged;
        _session.MidiLoaded -= OnSessionMidiLoaded;
        Loc.Instance.PropertyChanged -= OnLocaleChanged;
    }

    [ObservableProperty] private bool _isConverting;
    [ObservableProperty] private double _progress;
    [ObservableProperty] private double _progressMax = 1;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private ConversionFidelityReport? _lastFidelity;
    [ObservableProperty] private int _lastRelocatedBytes;
    [ObservableProperty] private int? _lastRamLimit;
    [ObservableProperty] private ConversionResult? _lastResult;
    [ObservableProperty] private string? _lastSidPath;
    [ObservableProperty] private string? _lastSngPath;
    [ObservableProperty] private string? _lastOutputDir;
    [ObservableProperty] private bool _showRamAdvisor;
    [ObservableProperty] private bool _isAutoFitting;

    [ObservableProperty] private bool _canPlayVsid;
    [ObservableProperty] private bool _canOpenGt2;
    [ObservableProperty] private bool _canPlayU64;
    [ObservableProperty] private bool _canExportPrg;
    [ObservableProperty] private bool _canOpenFolder;

    public ObservableCollection<BatchResultRow> BatchResults { get; } = [];
    public ObservableCollection<RamAdvice> RamAdvices { get; } = [];

    public bool HasResult => LastResult is not null;
    public bool HasBatchResults => BatchResults.Count > 0;
    public bool CanPlayAny => CanPlayVsid || CanOpenGt2 || CanPlayU64;
    public bool CanExportAny => CanExportPrg || CanOpenFolder;
    public double RamFraction => LastRamLimit is > 0 ? LastRelocatedBytes / (double)LastRamLimit.Value : 0;
    public string RamText => LastRelocatedBytes <= 0
        ? "—"
        : LastRamLimit is > 0
            ? $"{LastRelocatedBytes} / {LastRamLimit} B ({RamFraction * 100:F0} %)"
            : $"{LastRelocatedBytes} B";

    partial void OnLastResultChanged(ConversionResult? value) => OnPropertyChanged(nameof(HasResult));
    partial void OnLastRelocatedBytesChanged(int value) { OnPropertyChanged(nameof(RamText)); OnPropertyChanged(nameof(RamFraction)); }
    partial void OnLastRamLimitChanged(int? value) { OnPropertyChanged(nameof(RamText)); OnPropertyChanged(nameof(RamFraction)); }
    partial void OnCanPlayVsidChanged(bool value) => OnPropertyChanged(nameof(CanPlayAny));
    partial void OnCanOpenGt2Changed(bool value) => OnPropertyChanged(nameof(CanPlayAny));
    partial void OnCanPlayU64Changed(bool value) => OnPropertyChanged(nameof(CanPlayAny));
    partial void OnCanExportPrgChanged(bool value) => OnPropertyChanged(nameof(CanExportAny));
    partial void OnCanOpenFolderChanged(bool value) => OnPropertyChanged(nameof(CanExportAny));

    // ───────────────────────────── Convert ─────────────────────────────

    public async Task ConvertAsync()
    {
        if (IsConverting)
            return;

        var inputPath = _session.InputPath?.Trim() ?? "";
        if (!_session.IsStandaloneMode && string.IsNullOrWhiteSpace(inputPath))
        {
            _log.Append($"ERROR: {Loc.Instance["ConvErrNoInput"]}");
            return;
        }
        if (!_session.TryBuildOptions(out var baseOptions, out var optError) || baseOptions is null)
        {
            _log.Append($"ERROR: {optError}");
            return;
        }

        List<(string MidiPath, string? SngPath)> jobs = [];
        var collisions = new List<string>();
        try
        {
            if (_session.IsStandaloneMode)
            {
                string? outSng = ProjectSession.NullIfBlank(_session.OutputPath);
                if (outSng is null)
                {
                    string safeTitle = string.IsNullOrWhiteSpace(_session.SongTitle) ? "untitled_sid" : _session.SongTitle.Trim().Replace(' ', '_');
                    outSng = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "ChipForge", safeTitle + ".sng");
                }
                jobs.Add(("", outSng));
            }
            else if (Directory.Exists(inputPath))
            {
                var outDir = ProjectSession.NullIfBlank(_session.OutputPath) ?? inputPath;
                var searchOpt = _session.Recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                var midiFiles = Directory.EnumerateFiles(inputPath, "*.mid", searchOpt)
                    .Concat(Directory.EnumerateFiles(inputPath, "*.midi", searchOpt))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (midiFiles.Count == 0)
                {
                    _log.Append($"ERROR: {Loc.Format("ConvErrNoMidiInFolder", inputPath)}");
                    return;
                }
                foreach (var mf in midiFiles)
                {
                    var relDir = Path.GetDirectoryName(Path.GetRelativePath(inputPath, mf)) ?? "";
                    var targetSubDir = string.IsNullOrEmpty(relDir) || relDir == "." ? outDir : Path.Combine(outDir, relDir);
                    jobs.Add((mf, Path.Combine(targetSubDir, Path.GetFileNameWithoutExtension(mf) + ".sng")));
                }
            }
            else if (File.Exists(inputPath))
            {
                jobs.Add((inputPath, ProjectSession.NullIfBlank(_session.OutputPath)));
            }
            else
            {
                _log.Append($"ERROR: {Loc.Format("ConvErrInputNotFound", inputPath)}");
                return;
            }

            bool willWriteSid = baseOptions.NumSids >= 2
                ? DualSid.FindGtUltraReloc() is not null
                : File.Exists(ExternalTools.ResolveExecutable(baseOptions.Gt2RelocPath, "GT2RELOC", "gt2reloc", ExternalTools.DefaultGt2RelocExe));

            var seenCollisions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (midi, sng) in jobs)
            {
                string rawSng = sng ?? Path.ChangeExtension(midi, ".sng");
                if (rawSng.EndsWith(".sid", StringComparison.OrdinalIgnoreCase))
                    rawSng = Path.ChangeExtension(rawSng, ".sng");
                string targetSng = Path.GetFullPath(SidTables.MakeGt2SafeSngPath(rawSng));
                if (File.Exists(targetSng) && !_sessionOwnedOutputs.Contains(targetSng) && seenCollisions.Add(targetSng))
                    collisions.Add(targetSng);
                if (willWriteSid)
                {
                    string targetSid = Path.GetFullPath(Path.ChangeExtension(targetSng, ".sid"));
                    if (File.Exists(targetSid) && !_sessionOwnedOutputs.Contains(targetSid) && seenCollisions.Add(targetSid))
                        collisions.Add(targetSid);
                }
            }
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR: {ex.Message}");
            return;
        }

        if (collisions.Count > 0 && ConfirmOverwriteAsync is not null)
        {
            if (!await ConfirmOverwriteAsync(collisions))
            {
                StatusText = Loc.Instance["StatusCancelled"];
                return;
            }
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        IsConverting = true;
        ProgressMax = jobs.Count;
        Progress = 0;
        IsIndeterminate = jobs.Count == 1;
        StatusText = Loc.Instance["Converting"];
        LastFidelity = null;
        LastResult = null;
        LastRelocatedBytes = 0;
        ShowRamAdvisor = false;
        RamAdvices.Clear();
        BatchResults.Clear();
        OnPropertyChanged(nameof(HasBatchResults));
        LastSidPath = null;
        LastSngPath = null;
        LastOutputDir = null;
        RefreshActionStates();

        _log.Clear();
        _log.Append($"Starting conversion ({jobs.Count} file(s))...");
        using var activity = _appProgress.Begin(
            status: jobs.Count > 1 ? $"{Loc.Instance["Converting"]} 1/{jobs.Count}" : Loc.Instance["Converting"],
            isIndeterminate: jobs.Count == 1,
            animateScope: true,
            showInTaskbar: jobs.Count > 1,
            priority: ActivityPriority.Foreground,
            onCancel: Cancel);

        try
        {
            ConversionResult? lastResult = null;
            int succeeded = 0;
            bool ramBudgetExceeded = false;
            int exceededBytes = 0;
            var batchItems = new List<(string MidiPath, ConversionResult Res)>();
            var writtenOutputs = new List<string>();

            if (jobs.Count == 1 && PreviewAudioService.HasExportableCustomInstruments)
                baseOptions.CustomInstruments = PreviewAudioService.ExportProjectInstruments();

            await Task.Run(() =>
            {
                IAutotuneHook? activeOverlayHook = jobs.Count == 1
                    ? PreviewAudioService.TryCreateActiveMixOverlayHook()
                    : null;
                var pipeline = new ConversionPipeline(autotuneHook: activeOverlayHook);
                for (int i = 0; i < jobs.Count; i++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        _log.Post("[UI] Conversion cancelled by user.");
                        break;
                    }

                    var (midi, sng) = jobs[i];
                    if (jobs.Count > 1)
                    {
                        _log.Post($"=== [{i + 1}/{jobs.Count}] {Path.GetFileName(midi)} ===");
                        int idx = i;
                        string msg = $"{Loc.Instance["Converting"]} {idx + 1}/{jobs.Count}";
                        Dispatcher.UIThread.Post(() => StatusText = msg);
                        activity.Report(status: msg, percent: 100.0 * idx / jobs.Count, isIndeterminate: false);
                    }

                    if (!string.IsNullOrWhiteSpace(sng))
                    {
                        string? sngDir = Path.GetDirectoryName(Path.GetFullPath(sng));
                        if (!string.IsNullOrEmpty(sngDir))
                            Directory.CreateDirectory(sngDir);
                    }

                    var jobOpts = ProjectSession.CloneOptions(baseOptions, midi, sng);
                    try
                    {
                        var res = pipeline.Convert(jobOpts, _log.Post, ct);
                        lastResult = res;
                        succeeded++;
                        batchItems.Add((midi, res));

                        if (!string.IsNullOrWhiteSpace(res.SngPath) && File.Exists(res.SngPath))
                            writtenOutputs.Add(Path.GetFullPath(res.SngPath));
                        if (!string.IsNullOrWhiteSpace(res.SidPath) && File.Exists(res.SidPath))
                            writtenOutputs.Add(Path.GetFullPath(res.SidPath));
                        if (!string.IsNullOrWhiteSpace(res.Zx02Path) && File.Exists(res.Zx02Path))
                            writtenOutputs.Add(Path.GetFullPath(res.Zx02Path));

                        _log.Post($"  -> SNG:  {res.SngPath}");
                        if (res.SidPath is not null)
                            _log.Post($"  -> SID:  {res.SidPath} ({res.RelocatedBytes} B)");
                        if (res.Zx02Path is not null)
                            _log.Post($"  -> ZX02: {res.Zx02Path} ({res.Zx02Bytes} B)");
                        if (res.FidelityReport is { } f)
                        {
                            string ramPart = f.RamBudgetBytes is int budget ? $" (RAM {f.RelocatedBytes} / {budget} B)" : "";
                            _log.Post(FormattableString.Invariant($"  -> Fidelity: notes kept {f.NoteRetention:P1}, ZX02 {f.FootprintBytes} B{ramPart}"));
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.Post($"  -> ERROR converting '{Path.GetFileName(midi)}': {ex.Message}");
                        if (ex.Message.Contains("max-ram-bytes", StringComparison.OrdinalIgnoreCase))
                        {
                            ramBudgetExceeded = true;
                            exceededBytes = (baseOptions.MaxRamBytes ?? 5120) + 512;
                        }
                    }
                    finally
                    {
                        int doneCount = i + 1;
                        Dispatcher.UIThread.Post(() => Progress = doneCount);
                        if (jobs.Count > 1)
                            activity.Report(percent: 100.0 * doneCount / jobs.Count, isIndeterminate: false);
                    }
                }
            }, ct);

            foreach (var wp in writtenOutputs)
                _sessionOwnedOutputs.Add(wp);

            // Let pending log posts flush before summarising.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

            if (jobs.Count > 1)
            {
                _log.Append($"Batch complete: {succeeded}/{jobs.Count} succeeded.");
                foreach (var (m, r) in batchItems.OrderByDescending(x => x.Res.FidelityReport?.NoteRetention ?? 0))
                    BatchResults.Add(new BatchResultRow(m, r));
                OnPropertyChanged(nameof(HasBatchResults));
            }

            if (ramBudgetExceeded && baseOptions.MaxRamBytes.HasValue)
                BuildRamAdvisor(baseOptions, exceededBytes);

            if (lastResult is not null)
                ApplyResult(lastResult, baseOptions);

            if (lastResult is null)
            {
                StatusText = Loc.Instance["StatusFailed"];
            }
            else if (!lastResult.RelocSucceeded)
            {
                StatusText = Loc.Instance["StatusDoneNoSid"];
                _log.Append($"WARN: {Loc.Instance["LogSidRelocHint"]}");
            }
            else
            {
                StatusText = Loc.Instance["StatusDone"];
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = Loc.Instance["StatusCancelled"];
        }
        finally
        {
            IsConverting = false;
            IsIndeterminate = false;
            _cts?.Dispose();
            _cts = null;
            RefreshActionStates();
        }
    }

    public void Cancel()
    {
        if (!IsConverting || _cts is null)
            return;
        _cts.Cancel();
        _log.Append("[UI] Cancellation requested...");
    }

    private void ApplyResult(ConversionResult result, ConversionOptions opts)
    {
        LastResult = result;
        LastOutputDir = Path.GetDirectoryName(result.SngPath);
        LastSngPath = File.Exists(result.SngPath) ? result.SngPath : null;
        LastSidPath = !string.IsNullOrWhiteSpace(result.SidPath) && File.Exists(result.SidPath) ? result.SidPath : null;
        LastFidelity = result.FidelityReport;
        LastRamLimit = opts.MaxRamBytes;
        LastRelocatedBytes = result.RelocatedBytes;
        if (opts.MaxRamBytes is { } lim && result.RelocatedBytes > lim)
            BuildRamAdvisor(opts, result.RelocatedBytes);
        RefreshActionStates();
    }

    // ───────────────────────────── RAM advisor ─────────────────────────────

    private void BuildRamAdvisor(ConversionOptions opts, int relocatedBytes)
    {
        var suggestions = RamBudgetAdvisor.Analyze(opts, relocatedBytes);
        if (suggestions.Count == 0)
            return;
        _advisorOptions = opts;
        RamAdvices.Clear();
        RamAdvices.Add(new RamAdvice(Loc.Instance["AutoFitRam"], null, true));
        foreach (var sug in suggestions)
            RamAdvices.Add(new RamAdvice($"{sug.Title} ({sug.EstimatedSavings})", sug.Action, false));
        ShowRamAdvisor = true;
    }

    public async Task ApplyRamAdviceAsync(RamAdvice advice)
    {
        if (advice.IsAutoFit)
        {
            if (_advisorOptions is null || IsAutoFitting)
                return;
            IsAutoFitting = true;
            try
            {
                var opts = _advisorOptions;
                var activeOverlayHook = PreviewAudioService.TryCreateActiveMixOverlayHook();
                var resTuple = await Task.Run(() => RamBudgetAdvisor.TryAutoFit(opts, _log.Post, activeOverlayHook));
                if (resTuple.Success && resTuple.Result is { } fitted)
                {
                    ShowRamAdvisor = false;
                    LastFidelity = fitted.FidelityReport;
                    LastRamLimit = opts.MaxRamBytes;
                    LastRelocatedBytes = fitted.RelocatedBytes;
                    LastResult = fitted;
                    LastSidPath = fitted.SidPath;
                    LastSngPath = fitted.SngPath;
                    if (!string.IsNullOrWhiteSpace(fitted.SngPath) && File.Exists(fitted.SngPath))
                        _sessionOwnedOutputs.Add(Path.GetFullPath(fitted.SngPath));
                    if (!string.IsNullOrWhiteSpace(fitted.SidPath) && File.Exists(fitted.SidPath))
                        _sessionOwnedOutputs.Add(Path.GetFullPath(fitted.SidPath));
                    if (!string.IsNullOrWhiteSpace(fitted.Zx02Path) && File.Exists(fitted.Zx02Path))
                        _sessionOwnedOutputs.Add(Path.GetFullPath(fitted.Zx02Path));
                    RefreshActionStates();
                }
                else
                {
                    _log.Append("[Auto-Fit] Could not fit within RAM budget with automatic steps.");
                }
            }
            finally
            {
                IsAutoFitting = false;
            }
            return;
        }

        switch (advice.Action)
        {
            case RamSuggestionAction.ReduceStrophesTo2: _session.StrophesIndex = 2; break;
            case RamSuggestionAction.DisableStrophes: _session.StrophesIndex = 1; break;
            case RamSuggestionAction.DisableReverb: _session.ReverbIndex = 2; break;
            case RamSuggestionAction.DisableAccompaniment: _session.AccompanyModeIndex = 2; break;
        }
        ShowRamAdvisor = false;
        await ConvertAsync();
    }

    // ───────────────────────────── External actions ─────────────────────────────

    public void RefreshActionStates()
    {
        var vsid = ProjectSession.NullIfBlank(_session.VsidPath);
        var gt2 = ProjectSession.NullIfBlank(_session.Gt2ExePath);
        var u64 = ProjectSession.NullIfBlank(_session.Ultimate64Host);
        bool hasSid = !IsConverting && !string.IsNullOrWhiteSpace(LastSidPath) && File.Exists(LastSidPath);
        bool hasSng = !IsConverting && !string.IsNullOrWhiteSpace(LastSngPath) && File.Exists(LastSngPath);

        CanExportPrg = hasSid;
        CanPlayU64 = hasSid && u64 is not null;
        CanOpenGt2 = hasSng && gt2 is not null && File.Exists(gt2);
        CanPlayVsid = hasSid && vsid is not null && File.Exists(vsid);
        CanOpenFolder = !IsConverting && !string.IsNullOrWhiteSpace(LastOutputDir) && Directory.Exists(LastOutputDir);
    }

    public void PlayInVsid()
    {
        var vsid = ProjectSession.NullIfBlank(_session.VsidPath);
        if (vsid is null || LastSidPath is null) return;
        StartProcess(vsid, LastSidPath, "vsid");
    }

    public void OpenInGt2()
    {
        var gt2 = ProjectSession.NullIfBlank(_session.Gt2ExePath);
        if (gt2 is null || LastSngPath is null) return;
        StartProcess(gt2, LastSngPath, "GoatTracker2");
    }

    public async Task PlayOnU64Async()
    {
        var host = ProjectSession.NullIfBlank(_session.Ultimate64Host);
        if (host is null || LastSidPath is null) return;
        CanPlayU64 = false;
        try
        {
            await Ultimate64Client.PlaySidOrPrgAsync(host, LastSidPath);
            _log.Append($"[C64] Pushed '{Path.GetFileName(LastSidPath)}' to Ultimate 64 ({host}).");
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR pushing to Ultimate 64: {ex.Message}");
        }
        finally
        {
            RefreshActionStates();
        }
    }

    public PrgExportResult ExportPrg(string targetPath)
    {
        if (LastSidPath is null || !File.Exists(LastSidPath))
            return new PrgExportResult(false, [], "PrgErrInvalidPsid");
        try
        {
            var inspection = SidToPrgExporter.InspectSidForPrg(LastSidPath, _session.Multispeed);
            foreach (var warnKey in inspection.WarningKeys)
                _log.Append($"WARN: [PRG] {ResolvePrgMessage(warnKey)}");
            if (!inspection.IsValidPsid || inspection.IsTooLarge || inspection.ErrorKey is not null)
            {
                string errKey = inspection.ErrorKey ?? "PrgErrInvalidPsid";
                _log.Append($"ERROR exporting PRG: {ResolvePrgMessage(errKey)}");
                return new PrgExportResult(false, inspection.WarningKeys, errKey);
            }
            SidToPrgExporter.ExportPrgFromSid(LastSidPath, targetPath);
            _log.Append($"[PRG] Exported C64 executable: {targetPath}");
            return new PrgExportResult(true, inspection.WarningKeys, null);
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR exporting PRG: {ex.Message}");
            return new PrgExportResult(false, [], ex.Message);
        }
    }

    private static string ResolvePrgMessage(string keyOrMessage)
        => keyOrMessage.StartsWith("Prg", StringComparison.Ordinal)
            ? Loc.Instance[keyOrMessage]
            : keyOrMessage;

    public void OpenOutputFolder()
    {
        if (string.IsNullOrWhiteSpace(LastOutputDir) || !Directory.Exists(LastOutputDir)) return;
        OpenFolder(LastOutputDir, _log);
    }

    public static void OpenFolder(string dir, LogService log)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", dir) { UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("xdg-open", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            log.Append($"ERROR opening folder: {ex.Message}");
        }
    }

    private void StartProcess(string exe, string arg, string label)
    {
        try
        {
            var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false };
            psi.ArgumentList.Add(arg);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            _log.Append($"ERROR launching {label}: {ex.Message}");
        }
    }
}
