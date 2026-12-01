using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Midi2Sid.Core;
using Midi2Sid.Core.Accompaniment;

namespace Midi2Sid.Gui;

public sealed record AccompanimentStyleOption(string Id, string DisplayName, string Description);

internal sealed class GuiToolSettings
{
    public string? Gt2RelocPath { get; set; }
    public string? Zx02Path { get; set; }
    public string? VsidPath { get; set; }
    public string? Language { get; set; }
}

public partial class MainWindow : Window
{
    private readonly List<AccompanimentStyleOption> _styleOptions = [];
    private readonly StringBuilder _logBuilder = new();
    private bool _isBatchFolder;
    private bool _isConverting;
    private string? _lastOutputDir;
    private string? _lastSidPath;

    private static string SettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Midi2Sid",
        "settings.json");

    public MainWindow()
    {
        InitializeComponent();
        PopulateLanguages();
        PopulateAccompanimentStyles();
        LoadToolSettings();
        Closing += (_, _) => SaveToolSettings();
    }

    private void PopulateLanguages()
    {
        LanguageCombo.ItemsSource = Loc.Instance.AvailableLanguages.Select(l => l.ToUpperInvariant()).ToList();
        LanguageCombo.SelectedIndex = 0;
    }

    private void OnLanguageSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (LanguageCombo.SelectedItem is string langCode)
        {
            Loc.Instance.SetLanguage(langCode);
            int prevIdx = AccompanyStyleCombo.SelectedIndex;
            PopulateAccompanimentStyles();
            if (prevIdx >= 0 && prevIdx < _styleOptions.Count)
                AccompanyStyleCombo.SelectedIndex = prevIdx;
            ModeIndicatorText.Text = _isBatchFolder ? Loc.Instance["ModeBatch"] : Loc.Instance["ModeSingle"];
            ConvertButton.Content = _isConverting ? Loc.Instance["Converting"] : Loc.Instance["Convert"];
            SaveToolSettings();
        }
    }

    private void PopulateAccompanimentStyles()
    {
        _styleOptions.Clear();
        _styleOptions.Add(new AccompanimentStyleOption(
            "auto",
            Loc.Instance["AutoStyleName"],
            Loc.Instance["AutoStyleDesc"]));

        var registry = AccompanimentStyleRegistry.CreateDefault();
        foreach (var style in registry.Styles)
        {
            _styleOptions.Add(new AccompanimentStyleOption(style.Id, style.DisplayName, style.Description));
        }

        AccompanyStyleCombo.ItemsSource = _styleOptions;
        AccompanyStyleCombo.SelectedIndex = 0;
    }

    private void LoadToolSettings()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return;
            var json = File.ReadAllText(SettingsFilePath);
            var settings = JsonSerializer.Deserialize<GuiToolSettings>(json);
            if (settings is null)
                return;

            Gt2RelocPathBox.Text = settings.Gt2RelocPath ?? "";
            Zx02PathBox.Text = settings.Zx02Path ?? "";
            VsidPathBox.Text = settings.VsidPath ?? "";
            if (!string.IsNullOrWhiteSpace(settings.Language))
            {
                Loc.Instance.SetLanguage(settings.Language);
                string upper = Loc.Instance.CurrentLanguage.ToUpperInvariant();
                if (LanguageCombo.ItemsSource is IList<string> langs)
                {
                    int idx = langs.IndexOf(upper);
                    if (idx >= 0) LanguageCombo.SelectedIndex = idx;
                }
            }
        }
        catch
        {
            // Ignore malformed settings file
        }
    }

    private void SaveToolSettings()
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var settings = new GuiToolSettings
            {
                Gt2RelocPath = NullIfBlank(Gt2RelocPathBox.Text),
                Zx02Path = NullIfBlank(Zx02PathBox.Text),
                VsidPath = NullIfBlank(VsidPathBox.Text),
                Language = Loc.Instance.CurrentLanguage,
            };
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Best-effort persistence
        }
    }

    private void OnToolPathLostFocus(object? sender, RoutedEventArgs e)
    {
        SaveToolSettings();
        UpdatePlayVsidButtonState();
    }

    // --- Presets ---

    private void OnPresetStandard1SidClick(object? sender, RoutedEventArgs e)
    {
        SidModelCombo.SelectedIndex = 0; // 8580
        NumSidsCombo.SelectedIndex = 0;  // 1
        MultispeedInput.Value = 1;
        MaxRamBytesBox.Text = "";
        NoMasterVolCheck.IsChecked = false;
        AccompanyModeCombo.SelectedIndex = 0; // Auto
        AccompanyStyleCombo.SelectedIndex = 0; // Auto
        AppendLog("[Preset] Applied: Standard 1-SID (8580)");
    }

    private void OnPresetMultiSid2Click(object? sender, RoutedEventArgs e)
    {
        SidModelCombo.SelectedIndex = 0; // 8580
        NumSidsCombo.SelectedIndex = 1;  // 2 ($D400+$D420 default in ConversionOptions)
        MultispeedInput.Value = 1;
        MaxRamBytesBox.Text = "";
        NoMasterVolCheck.IsChecked = false;
        AccompanyModeCombo.SelectedIndex = 0;
        AppendLog("[Preset] Applied: Multi-SID 2-Chip ($D400+$D420)");
    }

    private void OnPresetMultiSid3Click(object? sender, RoutedEventArgs e)
    {
        SidModelCombo.SelectedIndex = 0; // 8580
        NumSidsCombo.SelectedIndex = 2;  // 3
        MultispeedInput.Value = 1;
        MaxRamBytesBox.Text = "";
        NoMasterVolCheck.IsChecked = false;
        AccompanyModeCombo.SelectedIndex = 0;
        AppendLog("[Preset] Applied: Multi-SID 3-Chip");
    }

    private void OnPresetKontor1364Click(object? sender, RoutedEventArgs e)
    {
        SidModelCombo.SelectedIndex = 0; // 8580
        NumSidsCombo.SelectedIndex = 0;  // 1
        MultispeedInput.Value = 1;
        MaxRamBytesBox.Text = "5120";
        NoMasterVolCheck.IsChecked = true;
        ScoreCheck.IsChecked = true;
        AccompanyModeCombo.SelectedIndex = 0;
        AppendLog("[Preset] Applied: C64 ROM Budget (5120 B / No Master Vol)");
    }

    // --- Input / Output Pickers ---

    private void OnInputPathChanged(object? sender, TextChangedEventArgs e)
    {
        var path = InputPathBox.Text?.Trim() ?? "";
        _isBatchFolder = !string.IsNullOrEmpty(path) && Directory.Exists(path);
        ModeIndicatorText.Text = _isBatchFolder ? "Batch Folder Mode" : "Single File Mode";
        BrowseSngButton.Content = _isBatchFolder ? "Out Folder..." : "Browse...";
    }

    private async void OnBrowseMidiClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select MIDI File",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("MIDI Files") { Patterns = ["*.mid", "*.midi"] },
                FilePickerFileTypes.All
            ]
        });

        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(file))
            return;

        _isBatchFolder = false;
        InputPathBox.Text = file;
        SngPathBox.Text = Path.ChangeExtension(file, ".sng");
    }

    private async void OnBrowseBatchFolderClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Folder Containing MIDI Files",
            AllowMultiple = false
        });

        var folder = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folder))
            return;

        _isBatchFolder = true;
        InputPathBox.Text = folder;
        SngPathBox.Text = folder;
    }

    private async void OnBrowseSngClick(object? sender, RoutedEventArgs e)
    {
        if (_isBatchFolder)
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select Output Folder for Batch Conversion",
                AllowMultiple = false
            });
            var folder = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(folder))
                SngPathBox.Text = folder;
            return;
        }

        var suggestedName = !string.IsNullOrWhiteSpace(InputPathBox.Text)
            ? Path.GetFileNameWithoutExtension(InputPathBox.Text) + ".sng"
            : "output.sng";

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save GoatTracker2 Song (.sng)",
            SuggestedFileName = suggestedName,
            DefaultExtension = "sng",
            FileTypeChoices =
            [
                new FilePickerFileType("GoatTracker2 Song") { Patterns = ["*.sng"] }
            ]
        });

        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            SngPathBox.Text = path;
    }

    private void OnAutotuneCheckedChanged(object? sender, RoutedEventArgs e)
    {
        bool enabled = AutotuneCheck.IsChecked == true;
        SoundFontPathBox.IsEnabled = enabled;
        BrowseSoundFontBtn.IsEnabled = enabled;
    }

    private async void OnBrowseSoundFontClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select SoundFont (.sf2)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("SoundFont 2") { Patterns = ["*.sf2"] },
                FilePickerFileTypes.All
            ]
        });

        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(file))
            SoundFontPathBox.Text = file;
    }

    private async void OnBrowseGt2RelocClick(object? sender, RoutedEventArgs e)
    {
        var path = await PickExecutableAsync("Select gt2reloc Executable");
        if (path is not null)
        {
            Gt2RelocPathBox.Text = path;
            SaveToolSettings();
        }
    }

    private async void OnBrowseZx02Click(object? sender, RoutedEventArgs e)
    {
        var path = await PickExecutableAsync("Select zx02 Executable");
        if (path is not null)
        {
            Zx02PathBox.Text = path;
            SaveToolSettings();
        }
    }

    private async void OnBrowseVsidClick(object? sender, RoutedEventArgs e)
    {
        var path = await PickExecutableAsync("Select VICE vsid Executable");
        if (path is not null)
        {
            VsidPathBox.Text = path;
            SaveToolSettings();
            UpdatePlayVsidButtonState();
        }
    }

    private async Task<string?> PickExecutableAsync(string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Executables") { Patterns = OperatingSystem.IsWindows() ? ["*.exe"] : ["*"] },
                FilePickerFileTypes.All
            ]
        });
        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    // --- Conversion Execution ---

    private async void OnConvertClick(object? sender, RoutedEventArgs e)
    {
        if (_isConverting)
            return;

        SaveToolSettings();

        var inputPath = InputPathBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            AppendLog("ERROR: Please select a MIDI file or batch folder first.");
            return;
        }

        int? maxRamBytes = null;
        var maxRamText = MaxRamBytesBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(maxRamText))
        {
            if (!int.TryParse(maxRamText, out int parsedMaxRam) || parsedMaxRam <= 0)
            {
                AppendLog($"ERROR: Invalid Max RAM Bytes value '{maxRamText}'.");
                return;
            }
            maxRamBytes = parsedMaxRam;
        }

        var sidModel = OptionEnumExtensions.ParseSidChipModel((SidModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());
        var numSids = int.TryParse((NumSidsCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var ns) ? ns : 1;
        var multispeed = (int)(MultispeedInput.Value ?? 1);
        var accompanyMode = AccompanyModeCombo.SelectedIndex switch
        {
            1 => AccompanimentMode.On,
            2 => AccompanimentMode.Off,
            _ => AccompanimentMode.Auto
        };
        var accompanyStyle = (AccompanyStyleCombo.SelectedItem as AccompanimentStyleOption)?.Id ?? "auto";

        var baseOptions = new ConversionOptions
        {
            SongTitle = NullIfBlank(SongTitleBox.Text),
            Author = NullIfBlank(AuthorBox.Text),
            Copyright = NullIfBlank(CopyrightBox.Text),
            SidModel = sidModel,
            NumSids = numSids,
            Sid2Address = 0xD420,
            Multispeed = multispeed,
            Accompany = accompanyMode,
            AccompanyStyle = accompanyStyle,
            Autotune = AutotuneCheck.IsChecked == true,
            SoundFontPath = NullIfBlank(SoundFontPathBox.Text),
            MaxRamBytes = maxRamBytes,
            NoMasterVol = NoMasterVolCheck.IsChecked == true,
            Score = ScoreCheck.IsChecked == true,
            Gt2RelocPath = NullIfBlank(Gt2RelocPathBox.Text),
            Zx02Path = NullIfBlank(Zx02PathBox.Text),
        };

        List<(string MidiPath, string? SngPath)> jobs = [];
        if (Directory.Exists(inputPath))
        {
            var outDir = NullIfBlank(SngPathBox.Text) ?? inputPath;
            Directory.CreateDirectory(outDir);
            var midiFiles = Directory.EnumerateFiles(inputPath, "*.mid", SearchOption.TopDirectoryOnly)
                .Concat(Directory.EnumerateFiles(inputPath, "*.midi", SearchOption.TopDirectoryOnly))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (midiFiles.Count == 0)
            {
                AppendLog($"ERROR: No .mid or .midi files found in '{inputPath}'.");
                return;
            }

            foreach (var mf in midiFiles)
            {
                var outSng = Path.Combine(outDir, Path.GetFileNameWithoutExtension(mf) + ".sng");
                jobs.Add((mf, outSng));
            }
        }
        else if (File.Exists(inputPath))
        {
            jobs.Add((inputPath, NullIfBlank(SngPathBox.Text)));
        }
        else
        {
            AppendLog($"ERROR: Input path does not exist: '{inputPath}'.");
            return;
        }

        _isConverting = true;
        ConvertButton.IsEnabled = false;
        ConvertButton.Content = "Converting...";
        OpenOutputFolderButton.IsEnabled = false;
        PlayVsidButton.IsEnabled = false;
        ScoreBadgeBorder.IsVisible = false;
        _lastSidPath = null;
        _lastOutputDir = null;

        _logBuilder.Clear();
        LogTextBox.Text = "";
        AppendLog($"Starting conversion ({jobs.Count} file(s))...");

        try
        {
            ConversionResult? lastResult = null;
            int succeeded = 0;

            await Task.Run(() =>
            {
                var pipeline = new ConversionPipeline();
                for (int i = 0; i < jobs.Count; i++)
                {
                    var (midi, sng) = jobs[i];
                    if (jobs.Count > 1)
                        PostLog($"\n=== [{i + 1}/{jobs.Count}] {Path.GetFileName(midi)} ===");

                    var jobOpts = CloneOptions(baseOptions, midi, sng);
                    try
                    {
                        var res = pipeline.Convert(jobOpts, PostLog);
                        lastResult = res;
                        succeeded++;

                        PostLog($"  -> SNG:  {res.SngPath}");
                        if (res.SidPath is not null)
                            PostLog($"  -> SID:  {res.SidPath} ({res.RelocatedBytes} B)");
                        if (res.Zx02Path is not null)
                            PostLog($"  -> ZX02: {res.Zx02Path} ({res.Zx02Bytes} B)");
                        if (res.ScoreReport is not null)
                        {
                            var s = res.ScoreReport;
                            PostLog($"  -> Score: {s.Total:F1}/100.0 [{s.Tier}] (Poly={s.Breakdown.Polyphony:F1}, Harm={s.Breakdown.Harmonic:F1}, Rhy={s.Breakdown.RhythmPerc:F1}, Dur={s.Breakdown.Duration:F1}, Foot={s.Breakdown.Footprint:F1})");
                        }
                    }
                    catch (Exception ex)
                    {
                        PostLog($"  -> ERROR converting '{Path.GetFileName(midi)}': {ex.Message}");
                    }
                }
            });

            if (jobs.Count > 1)
                AppendLog($"\nBatch complete: {succeeded}/{jobs.Count} succeeded.");

            if (lastResult is not null)
            {
                _lastOutputDir = Path.GetDirectoryName(lastResult.SngPath);
                _lastSidPath = !string.IsNullOrWhiteSpace(lastResult.SidPath) && File.Exists(lastResult.SidPath)
                    ? lastResult.SidPath
                    : null;

                OpenOutputFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(_lastOutputDir) && Directory.Exists(_lastOutputDir);
                UpdatePlayVsidButtonState();
                UpdateScoreBadge(lastResult.ScoreReport);
            }
        }
        finally
        {
            _isConverting = false;
            ConvertButton.IsEnabled = true;
            ConvertButton.Content = "Convert";
        }
    }

    private void UpdateScoreBadge(QualityScoreReport? report)
    {
        if (report is null)
        {
            ScoreBadgeBorder.IsVisible = false;
            return;
        }

        ScoreBadgeText.Text = $"Score: {report.Total:F1} / 100 — {report.Tier}";
        ToolTip.SetTip(
            ScoreBadgeBorder,
            $"Polyphony: {report.Breakdown.Polyphony:F1}/30\n" +
            $"Harmonic: {report.Breakdown.Harmonic:F1}/20\n" +
            $"Rhythm/Perc: {report.Breakdown.RhythmPerc:F1}/20\n" +
            $"Duration: {report.Breakdown.Duration:F1}/15\n" +
            $"Footprint: {report.Breakdown.Footprint:F1}/15");

        ScoreBadgeBorder.Background = report.Total switch
        {
            >= 88.0 => Brush.Parse("#14532D"),
            >= 78.0 => Brush.Parse("#1E3A8A"),
            >= 65.0 => Brush.Parse("#713F12"),
            _ => Brush.Parse("#7F1D1D"),
        };
        ScoreBadgeBorder.IsVisible = true;
    }

    private void UpdatePlayVsidButtonState()
    {
        var vsid = NullIfBlank(VsidPathBox.Text);
        PlayVsidButton.IsEnabled = !_isConverting
            && !string.IsNullOrWhiteSpace(_lastSidPath)
            && File.Exists(_lastSidPath)
            && !string.IsNullOrWhiteSpace(vsid)
            && File.Exists(vsid);
    }

    private void OnOpenOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastOutputDir) || !Directory.Exists(_lastOutputDir))
            return;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo("explorer.exe", _lastOutputDir) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start(new ProcessStartInfo("open", _lastOutputDir) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("xdg-open", _lastOutputDir) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR opening folder: {ex.Message}");
        }
    }

    private void OnPlayVsidClick(object? sender, RoutedEventArgs e)
    {
        var vsid = NullIfBlank(VsidPathBox.Text);
        if (string.IsNullOrWhiteSpace(vsid) || string.IsNullOrWhiteSpace(_lastSidPath))
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = vsid,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(_lastSidPath);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR launching vsid: {ex.Message}");
        }
    }

    private void PostLog(string line) => Dispatcher.UIThread.Post(() => AppendLog(line));

    private void AppendLog(string line)
    {
        _logBuilder.AppendLine(line);
        LogTextBox.Text = _logBuilder.ToString();
        LogTextBox.CaretIndex = LogTextBox.Text.Length;
    }

    private static ConversionOptions CloneOptions(ConversionOptions src, string midiPath, string? sngPath) => new()
    {
        MidiPath = midiPath,
        SngPath = sngPath,
        SongTitle = src.SongTitle,
        Author = src.Author,
        Copyright = src.Copyright,
        SidModel = src.SidModel,
        NumSids = src.NumSids,
        Sid2Address = src.Sid2Address,
        Multispeed = src.Multispeed,
        Accompany = src.Accompany,
        AccompanyStyle = src.AccompanyStyle,
        Autotune = src.Autotune,
        SoundFontPath = src.SoundFontPath,
        MaxRamBytes = src.MaxRamBytes,
        NoMasterVol = src.NoMasterVol,
        Score = src.Score,
        Gt2RelocPath = src.Gt2RelocPath,
        Zx02Path = src.Zx02Path,
    };

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
