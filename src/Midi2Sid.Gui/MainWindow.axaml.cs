using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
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
    public string? Gt2ExePath { get; set; }
    public string? Ultimate64Host { get; set; }
    public string? Language { get; set; }
    public string? Theme { get; set; }
    public string? SoundFontPath { get; set; }
    public int? SidModelIndex { get; set; }
    public int? NumSidsIndex { get; set; }
    public int? Sid2ModelIndex { get; set; }
    public int? Sid3ModelIndex { get; set; }
    public string? Sid2Address { get; set; }
    public int? Multispeed { get; set; }
    public int? VideoStandardIndex { get; set; }
    public bool? Autotune { get; set; }
    public double? Brightness { get; set; }
    public int? FilterRoutingIndex { get; set; }
    public int? AccompanyModeIndex { get; set; }
    public string? AccompanyStyleId { get; set; }
    public int? VoiceAllocIndex { get; set; }
    public int? StereoStageIndex { get; set; }
    public int? ReverbIndex { get; set; }
    public int? AudibilityIndex { get; set; }
    public bool? Layering { get; set; }
    public bool? NoMasterVol { get; set; }
    public bool? Score { get; set; }
    public string? ActivePreset { get; set; }
}

public partial class MainWindow : Window
{
    private readonly List<AccompanimentStyleOption> _styleOptions = [];
    private readonly List<string> _logLines = [];
    private readonly StringBuilder _logBuilder = new();
    private CancellationTokenSource? _cts;
    private bool _isInitializing = true;
    private bool _applyingPreset;
    private bool _logWarnOnly;
    private string _themeMode = "Dark";
    private string? _activePresetKey = "standard";
    private bool _hasLoadedSettings;
    private bool _isBatchFolder;
    private bool _isConverting;
    private string? _lastOutputDir;
    private string? _lastSidPath;
    private string? _lastSngPath;
    private List<TrackOverride>? _studioTrackOverrides;
    private List<StrophePlanEntry>? _studioStrophePlan;
    private AdvancedStudioWindow? _studioWindow;

    private static string SettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Midi2Sid",
        "settings.json");

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        PopulateLanguages();
        PopulateAccompanimentStyles();
        LoadToolSettings();
        ApplyTheme(_themeMode);
        _isInitializing = false;
        UpdateNumSidsDependentControls();
        UpdateMultispeedLabel();
        OnAutotuneCheckedChanged(null, new RoutedEventArgs());
        RestoreActivePreset();
        UpdateCliPreview();
        Closing += (_, _) =>
        {
            _cts?.Cancel();
            SaveToolSettings();
        };
    }

    private void PopulateLanguages()
    {
        var langs = Loc.Instance.AvailableLanguages.Select(l => l.ToUpperInvariant()).ToList();
        LanguageCombo.ItemsSource = langs;
        var currentIdx = langs.IndexOf(Loc.Instance.CurrentLanguage.ToUpperInvariant());
        LanguageCombo.SelectedIndex = currentIdx >= 0 ? currentIdx : 0;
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
            if (!_isInitializing)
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
            Gt2ExePathBox.Text = settings.Gt2ExePath ?? "";
            U64IpBox.Text = settings.Ultimate64Host ?? "";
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
            if (!string.IsNullOrWhiteSpace(settings.Theme))
                _themeMode = settings.Theme;

            SoundFontPathBox.Text = settings.SoundFontPath ?? "";
            SetComboIndex(SidModelCombo, settings.SidModelIndex);
            SetComboIndex(NumSidsCombo, settings.NumSidsIndex);
            SetComboIndex(Sid2ModelCombo, settings.Sid2ModelIndex);
            SetComboIndex(Sid3ModelCombo, settings.Sid3ModelIndex);
            if (settings.Sid2Address is not null)
                Sid2AddrBox.Text = settings.Sid2Address;
            if (settings.Multispeed is int ms)
                MultispeedInput.Value = Math.Clamp(ms, 0, 8);
            SetComboIndex(VideoStandardCombo, settings.VideoStandardIndex);
            if (settings.Autotune is bool autotune)
                AutotuneCheck.IsChecked = autotune;
            if (settings.Brightness is double brightness)
                BrightnessSlider.Value = Math.Clamp(brightness, -1.0, 1.0);
            SetComboIndex(FilterRoutingCombo, settings.FilterRoutingIndex);
            SetComboIndex(AccompanyModeCombo, settings.AccompanyModeIndex);
            if (!string.IsNullOrWhiteSpace(settings.AccompanyStyleId))
            {
                int styleIdx = _styleOptions.FindIndex(s => string.Equals(s.Id, settings.AccompanyStyleId, StringComparison.OrdinalIgnoreCase));
                if (styleIdx >= 0) AccompanyStyleCombo.SelectedIndex = styleIdx;
            }
            SetComboIndex(VoiceAllocCombo, settings.VoiceAllocIndex);
            SetComboIndex(StereoStageCombo, settings.StereoStageIndex);
            SetComboIndex(ReverbCombo, settings.ReverbIndex);
            SetComboIndex(AudibilityCombo, settings.AudibilityIndex);
            if (settings.Layering is bool layering)
                LayeringCheck.IsChecked = layering;
            if (settings.NoMasterVol is bool noMasterVol)
                NoMasterVolCheck.IsChecked = noMasterVol;
            if (settings.Score is bool score)
                ScoreCheck.IsChecked = score;
            _activePresetKey = settings.ActivePreset;
            _hasLoadedSettings = true;
        }
        catch
        {
            // Ignore malformed settings file
        }
    }

    private static void SetComboIndex(ComboBox combo, int? index)
    {
        if (index is int idx && idx >= 0 && idx < combo.ItemCount)
            combo.SelectedIndex = idx;
    }

    private void RestoreActivePreset()
    {
        if (!_hasLoadedSettings)
        {
            SetActivePreset(PresetStandard1SidBtn);
            return;
        }

        Button? btn = _activePresetKey switch
        {
            "standard" => PresetStandard1SidBtn,
            "multi2" => PresetMultiSid2Btn,
            "multi3" => PresetMultiSid3Btn,
            "kontor" => PresetKontor1364Btn,
            _ => null
        };
        SetActivePreset(btn);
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
                Gt2ExePath = NullIfBlank(Gt2ExePathBox.Text),
                Ultimate64Host = NullIfBlank(U64IpBox.Text),
                Language = Loc.Instance.CurrentLanguage,
                Theme = _themeMode,
                SoundFontPath = NullIfBlank(SoundFontPathBox.Text),
                SidModelIndex = SidModelCombo.SelectedIndex,
                NumSidsIndex = NumSidsCombo.SelectedIndex,
                Sid2ModelIndex = Sid2ModelCombo.SelectedIndex,
                Sid3ModelIndex = Sid3ModelCombo.SelectedIndex,
                Sid2Address = NullIfBlank(Sid2AddrBox.Text),
                Multispeed = (int)(MultispeedInput.Value ?? 1),
                VideoStandardIndex = VideoStandardCombo.SelectedIndex,
                Autotune = AutotuneCheck.IsChecked == true,
                Brightness = Math.Round(BrightnessSlider.Value, 2),
                FilterRoutingIndex = FilterRoutingCombo.SelectedIndex,
                AccompanyModeIndex = AccompanyModeCombo.SelectedIndex,
                AccompanyStyleId = (AccompanyStyleCombo.SelectedItem as AccompanimentStyleOption)?.Id,
                VoiceAllocIndex = VoiceAllocCombo.SelectedIndex,
                StereoStageIndex = StereoStageCombo.SelectedIndex,
                ReverbIndex = ReverbCombo.SelectedIndex,
                AudibilityIndex = AudibilityCombo.SelectedIndex,
                Layering = LayeringCheck.IsChecked == true,
                NoMasterVol = NoMasterVolCheck.IsChecked == true,
                Score = ScoreCheck.IsChecked == true,
                ActivePreset = _activePresetKey,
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

    private void OnOpenAdvancedStudioClick(object? sender, RoutedEventArgs e)
    {
        if (_studioWindow is not null)
        {
            _studioWindow.Activate();
            return;
        }
        if (!TryBuildBaseOptions(out var baseOpts, out var err) || baseOpts is null)
        {
            AppendLog($"ERROR: {err}");
            return;
        }
        baseOpts.MidiPath = InputPathBox.Text?.Trim() ?? "";
        var studio = new AdvancedStudioWindow(baseOpts, baseOpts.Strophes, _studioTrackOverrides, _studioStrophePlan);
        studio.ArrangementApplied += s =>
        {
            _studioTrackOverrides = s.ResultTrackOverrides;
            _studioStrophePlan = s.ResultStrophePlan;
            _isInitializing = true;
            StrophesCombo.SelectedIndex = s.ResultStrophes is >= 1 and <= 6 ? s.ResultStrophes.Value : 0;
            AutotuneCheck.IsChecked = s.ResultAutotune;
            BrightnessSlider.Value = s.ResultBrightness;
            FilterRoutingCombo.SelectedIndex = (int)s.ResultFilterRouting;
            if (!string.IsNullOrWhiteSpace(s.ResultSoundFontPath))
                SoundFontPathBox.Text = s.ResultSoundFontPath;
            _isInitializing = false;
            OnAutotuneCheckedChanged(null, new RoutedEventArgs());
            UpdateCliPreview();
            SaveToolSettings();
            AppendLog("[Studio] Applied custom tracks, strophes & autotune settings.");
        };
        studio.SoundFontSelected += sf2Path =>
        {
            SoundFontPathBox.Text = sf2Path;
            SaveToolSettings();
            UpdateCliPreview();
        };
        studio.MidiSelected += midiFile =>
        {
            _isBatchFolder = false;
            InputPathBox.Text = midiFile;
            SngPathBox.Text = Path.ChangeExtension(midiFile, ".sng");
        };
        studio.Closed += (_, _) => _studioWindow = null;
        _studioWindow = studio;
        studio.Show(this);
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnThemeToggleClick(object? sender, RoutedEventArgs e)
    {
        _themeMode = _themeMode switch
        {
            "Dark" => "Light",
            "Light" => "System",
            _ => "Dark"
        };
        ApplyTheme(_themeMode);
        SaveToolSettings();
    }

    private void ApplyTheme(string mode)
    {
        ThemeToggleButton.Content = mode;
        if (Application.Current is null)
            return;

        Application.Current.RequestedThemeVariant = mode switch
        {
            "Light" => ThemeVariant.Light,
            "System" => ThemeVariant.Default,
            _ => ThemeVariant.Dark
        };
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            OnBrowseMidiClick(sender, new RoutedEventArgs());
        }
        else if (e.Key == Key.F5)
        {
            e.Handled = true;
            OnConvertClick(sender, new RoutedEventArgs());
        }
        else if (e.Key == Key.Escape && _isConverting)
        {
            e.Handled = true;
            OnCancelClick(sender, new RoutedEventArgs());
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var items = e.DataTransfer.TryGetFiles()?.ToList();
        if (items is null || items.Count == 0)
            return;

        var path = items[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;

        if (Directory.Exists(path))
        {
            _isBatchFolder = true;
            InputPathBox.Text = path;
            SngPathBox.Text = path;
            AppendLog($"[Drop] Batch folder: {path}");
        }
        else if (File.Exists(path))
        {
            var ext = Path.GetExtension(path);
            if (ext.Equals(".sf2", StringComparison.OrdinalIgnoreCase))
            {
                AutotuneCheck.IsChecked = true;
                SoundFontPathBox.Text = path;
                AppendLog($"[Drop] SoundFont: {Path.GetFileName(path)}");
            }
            else if (ext.Equals(".mid", StringComparison.OrdinalIgnoreCase) || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase))
            {
                _isBatchFolder = false;
                InputPathBox.Text = path;
                SngPathBox.Text = Path.ChangeExtension(path, ".sng");
                AppendLog($"[Drop] MIDI: {Path.GetFileName(path)}");
            }
        }
    }

    // --- Presets ---

    private void SetActivePreset(Button? activeBtn)
    {
        _activePresetKey = activeBtn == PresetStandard1SidBtn ? "standard"
            : activeBtn == PresetMultiSid2Btn ? "multi2"
            : activeBtn == PresetMultiSid3Btn ? "multi3"
            : activeBtn == PresetKontor1364Btn ? "kontor"
            : null;
        Button[] all = [PresetStandard1SidBtn, PresetMultiSid2Btn, PresetMultiSid3Btn, PresetKontor1364Btn];
        foreach (var btn in all)
        {
            btn.Classes.Remove("preset");
            btn.Classes.Remove("presetActive");
            btn.Classes.Add(btn == activeBtn ? "presetActive" : "preset");
        }
        PresetCustomBadge.IsVisible = activeBtn is null;
    }

    private void MarkCustomPreset()
    {
        if (_isInitializing || _applyingPreset)
            return;
        SetActivePreset(null);
    }

    private void OnPresetStandard1SidClick(object? sender, RoutedEventArgs e)
    {
        _applyingPreset = true;
        try
        {
            SidModelCombo.SelectedIndex = 0; // 8580
            NumSidsCombo.SelectedIndex = 0;  // 1
            MultispeedInput.Value = 1;
            MaxRamBytesBox.Text = "";
            NoMasterVolCheck.IsChecked = false;
            AccompanyModeCombo.SelectedIndex = 0; // Auto
            AccompanyStyleCombo.SelectedIndex = 0; // Auto
            SetActivePreset(PresetStandard1SidBtn);
        }
        finally { _applyingPreset = false; }
        UpdateNumSidsDependentControls();
        UpdateCliPreview();
        AppendLog("[Preset] Applied: Standard 1-SID (8580)");
    }

    private void OnPresetMultiSid2Click(object? sender, RoutedEventArgs e)
    {
        _applyingPreset = true;
        try
        {
            SidModelCombo.SelectedIndex = 0; // 8580
            Sid2ModelCombo.SelectedIndex = 0;
            NumSidsCombo.SelectedIndex = 1;  // 2 ($D400+$D420)
            Sid2AddrBox.Text = "0xD420";
            MultispeedInput.Value = 1;
            MaxRamBytesBox.Text = "";
            NoMasterVolCheck.IsChecked = false;
            AccompanyModeCombo.SelectedIndex = 0;
            SetActivePreset(PresetMultiSid2Btn);
        }
        finally { _applyingPreset = false; }
        UpdateNumSidsDependentControls();
        UpdateCliPreview();
        AppendLog("[Preset] Applied: Multi-SID 2-Chip ($D400+$D420)");
    }

    private void OnPresetMultiSid3Click(object? sender, RoutedEventArgs e)
    {
        _applyingPreset = true;
        try
        {
            SidModelCombo.SelectedIndex = 0; // 8580
            Sid2ModelCombo.SelectedIndex = 0;
            Sid3ModelCombo.SelectedIndex = 0;
            NumSidsCombo.SelectedIndex = 2;  // 3
            Sid2AddrBox.Text = "0xD420";
            MultispeedInput.Value = 1;
            MaxRamBytesBox.Text = "";
            NoMasterVolCheck.IsChecked = false;
            AccompanyModeCombo.SelectedIndex = 0;
            SetActivePreset(PresetMultiSid3Btn);
        }
        finally { _applyingPreset = false; }
        UpdateNumSidsDependentControls();
        UpdateCliPreview();
        AppendLog("[Preset] Applied: Multi-SID 3-Chip");
    }

    private void OnPresetKontor1364Click(object? sender, RoutedEventArgs e)
    {
        _applyingPreset = true;
        try
        {
            SidModelCombo.SelectedIndex = 0; // 8580
            NumSidsCombo.SelectedIndex = 0;  // 1
            MultispeedInput.Value = 1;
            MaxRamBytesBox.Text = "5120";
            NoMasterVolCheck.IsChecked = true;
            ScoreCheck.IsChecked = true;
            AccompanyModeCombo.SelectedIndex = 0;
            SetActivePreset(PresetKontor1364Btn);
        }
        finally { _applyingPreset = false; }
        UpdateNumSidsDependentControls();
        UpdateCliPreview();
        AppendLog("[Preset] Applied: C64 ROM Budget (5120 B / No Master Vol)");
    }

    // --- Input / Output Pickers ---

    private void OnInputPathChanged(object? sender, TextChangedEventArgs e)
    {
        var path = InputPathBox.Text?.Trim() ?? "";
        _studioTrackOverrides = null;
        _studioStrophePlan = null;
        _isBatchFolder = !string.IsNullOrEmpty(path) && Directory.Exists(path);
        ModeIndicatorText.Text = _isBatchFolder ? Loc.Instance["ModeBatch"] : Loc.Instance["ModeSingle"];
        BrowseSngButton.Content = _isBatchFolder ? "Out Folder..." : Loc.Instance["Browse"];
        UpdateMidiInfoPreview(path);
        UpdateCliPreview();
        if (_studioWindow is not null && File.Exists(path) && !Directory.Exists(path))
            _studioWindow.LoadMidi(path);
    }

    private void UpdateMidiInfoPreview(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path) || !File.Exists(path))
        {
            MidiInfoBorder.IsVisible = false;
            return;
        }

        try
        {
            var parsed = MidiParser.ParseMidiFull(path);
            int nonEmptyTracks = parsed.Tracks.Count(t => t.Count > 0);
            int totalNotes = parsed.Tracks.Sum(t => t.Count);
            int maxTick = parsed.Tracks.SelectMany(t => t).Select(n => n.StartTick + n.DurTick).DefaultIfEmpty(0).Max();
            double bpm = parsed.MainBpm > 0 ? parsed.MainBpm : 120.0;
            double secs = parsed.Division > 0 ? (maxTick / (double)parsed.Division) * (60.0 / bpm) : 0.0;
            var ts = TimeSpan.FromSeconds(secs);
            string durStr = $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
            MidiInfoText.Text = $"MIDI: {nonEmptyTracks} tracks · {totalNotes} notes · {bpm:F1} BPM · {parsed.Metadata.TimeSig.Num}/{parsed.Metadata.TimeSig.Den} · ~{durStr}";
            MidiInfoBorder.IsVisible = true;
        }
        catch
        {
            MidiInfoBorder.IsVisible = false;
        }
    }

    private async void OnBrowseMidiClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select MIDI File",
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "midi", InputPathBox.Text),
            FileTypeFilter =
            [
                new FilePickerFileType("MIDI Files") { Patterns = ["*.mid", "*.midi"] },
                FilePickerFileTypes.All
            ]
        });

        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(file))
            return;

        PickerFolderHelper.Remember("midi", file);

        _isBatchFolder = false;
        InputPathBox.Text = file;
        SngPathBox.Text = Path.ChangeExtension(file, ".sng");
    }

    private async void OnBrowseBatchFolderClick(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Folder Containing MIDI Files",
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "batch", InputPathBox.Text)
        });

        var folder = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(folder))
            return;

        PickerFolderHelper.Remember("batch", folder, isFolder: true);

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
                AllowMultiple = false,
                SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "sng", SngPathBox.Text)
            });
            var folder = folders.FirstOrDefault()?.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(folder))
            {
                PickerFolderHelper.Remember("sng", folder, isFolder: true);
                SngPathBox.Text = folder;
            }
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
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "sng", SngPathBox.Text),
            FileTypeChoices =
            [
                new FilePickerFileType("GoatTracker2 Song") { Patterns = ["*.sng"] }
            ]
        });

        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            PickerFolderHelper.Remember("sng", path);
            SngPathBox.Text = path;
        }
    }

    private void OnAutotuneCheckedChanged(object? sender, RoutedEventArgs e)
    {
        bool enabled = AutotuneCheck.IsChecked == true;
        AutotuneOptionsPanel.IsVisible = enabled;
        AutotuneHintText.IsVisible = !enabled;
        MarkCustomPreset();
        UpdateCliPreview();
    }

    private void OnNumSidsChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateNumSidsDependentControls();
        MarkCustomPreset();
        UpdateCliPreview();
    }

    private void OnAnySelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        MarkCustomPreset();
        UpdateCliPreview();
    }

    private void OnAnyTextOptionChanged(object? sender, TextChangedEventArgs e)
    {
        MarkCustomPreset();
        UpdateCliPreview();
    }

    private void OnAnyOptionChanged(object? sender, RoutedEventArgs e)
    {
        MarkCustomPreset();
        UpdateCliPreview();
    }

    private void OnMultispeedChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        UpdateMultispeedLabel();
        MarkCustomPreset();
        UpdateCliPreview();
    }

    private void UpdateMultispeedLabel()
    {
        int ms = (int)(MultispeedInput.Value ?? 1);
        MultispeedHzText.Text = ms == 0
            ? "0.5× · 25 Hz"
            : $"{ms}× · {ms * 50} Hz";
    }

    private void OnBrightnessChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        string formatted = BrightnessSlider.Value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
        BrightnessValueText.Text = formatted;
        ToolTip.SetTip(BrightnessSlider, formatted);
        MarkCustomPreset();
        UpdateCliPreview();
    }

    private void UpdateNumSidsDependentControls()
    {
        if (_isInitializing)
            return;
        int numSids = int.TryParse((NumSidsCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var ns) ? ns : 1;
        MultiSidPanel.IsVisible = numSids >= 2;
        Sid3ModelPanel.IsVisible = numSids >= 3;
    }

    private async void OnCopyCliClick(object? sender, RoutedEventArgs e)
    {
        var text = CliPreviewBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
            return;

        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
            AppendLog("[UI] CLI command copied to clipboard.");
        }
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        if (!_isConverting || _cts is null)
            return;
        _cts.Cancel();
        CancelButton.IsEnabled = false;
        AppendLog("[UI] Cancellation requested...");
    }

    private async void OnBrowseSoundFontClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select SoundFont (.sf2)",
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "sf2", SoundFontPathBox.Text),
            FileTypeFilter =
            [
                new FilePickerFileType("SoundFont 2") { Patterns = ["*.sf2"] },
                FilePickerFileTypes.All
            ]
        });

        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(file))
        {
            PickerFolderHelper.Remember("sf2", file);
            SoundFontPathBox.Text = file;
            SaveToolSettings();
        }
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

    private async void OnBrowseGt2ExeClick(object? sender, RoutedEventArgs e)
    {
        var path = await PickExecutableAsync("Select GoatTracker2 Executable");
        if (path is not null)
        {
            Gt2ExePathBox.Text = path;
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
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "tools"),
            FileTypeFilter =
            [
                new FilePickerFileType("Executables") { Patterns = OperatingSystem.IsWindows() ? ["*.exe"] : ["*"] },
                FilePickerFileTypes.All
            ]
        });
        var picked = files.FirstOrDefault()?.TryGetLocalPath();
        PickerFolderHelper.Remember("tools", picked);
        return picked;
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

        if (!TryBuildBaseOptions(out var baseOptions, out var optError) || baseOptions is null)
        {
            AppendLog($"ERROR: {optError}");
            return;
        }

        List<(string MidiPath, string? SngPath)> jobs = [];
        if (Directory.Exists(inputPath))
        {
            var outDir = NullIfBlank(SngPathBox.Text) ?? inputPath;
            Directory.CreateDirectory(outDir);
            var searchOpt = RecursiveCheck.IsChecked == true ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var midiFiles = Directory.EnumerateFiles(inputPath, "*.mid", searchOpt)
                .Concat(Directory.EnumerateFiles(inputPath, "*.midi", searchOpt))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (midiFiles.Count == 0)
            {
                AppendLog($"ERROR: No .mid or .midi files found in '{inputPath}'.");
                return;
            }

            foreach (var mf in midiFiles)
            {
                var relDir = Path.GetDirectoryName(Path.GetRelativePath(inputPath, mf)) ?? "";
                var targetSubDir = string.IsNullOrEmpty(relDir) || relDir == "." ? outDir : Path.Combine(outDir, relDir);
                Directory.CreateDirectory(targetSubDir);
                var outSng = Path.Combine(targetSubDir, Path.GetFileNameWithoutExtension(mf) + ".sng");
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

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _isConverting = true;
        ConvertButton.IsEnabled = false;
        ConvertButton.Content = Loc.Instance["Converting"];
        CancelButton.IsEnabled = true;
        ConversionProgressBar.IsVisible = true;
        ConversionProgressBar.Maximum = jobs.Count;
        ConversionProgressBar.Value = 0;
        ConversionProgressBar.IsIndeterminate = jobs.Count == 1;
        OpenOutputFolderButton.IsEnabled = false;
        PlayVsidButton.IsEnabled = false;
        ExportPrgButton.IsEnabled = false;
        PlayMenuButton.IsEnabled = false;
        ExportMenuButton.IsEnabled = false;
        ScoreBadgeBorder.IsVisible = false;
        ScoreBreakdownBorder.IsVisible = false;
        RamBudgetBorder.IsVisible = false;
        RamAdvisorBorder.IsVisible = false;
        BatchResultsBorder.IsVisible = false;
        BatchResultsPanel.Children.Clear();
        _lastSidPath = null;
        _lastSngPath = null;
        _lastOutputDir = null;

        _logLines.Clear();
        _logBuilder.Clear();
        LogTextBox.Text = "";
        AppendLog($"Starting conversion ({jobs.Count} file(s))...");

        try
        {
            ConversionResult? lastResult = null;
            int succeeded = 0;
            bool ramBudgetExceeded = false;
            int exceededBytes = 0;
            var batchItems = new List<(string MidiPath, ConversionResult Res)>();

            await Task.Run(() =>
            {
                var pipeline = new ConversionPipeline();
                for (int i = 0; i < jobs.Count; i++)
                {
                    if (ct.IsCancellationRequested)
                    {
                        PostLog("[UI] Conversion cancelled by user.");
                        break;
                    }

                    var (midi, sng) = jobs[i];
                    if (jobs.Count > 1)
                        PostLog($"\n=== [{i + 1}/{jobs.Count}] {Path.GetFileName(midi)} ===");

                    var jobOpts = CloneOptions(baseOptions, midi, sng);
                    try
                    {
                        var res = pipeline.Convert(jobOpts, PostLog);
                        lastResult = res;
                        succeeded++;
                        batchItems.Add((midi, res));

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
                        if (ex.Message.Contains("max-ram-bytes", StringComparison.OrdinalIgnoreCase))
                        {
                            ramBudgetExceeded = true;
                            exceededBytes = (baseOptions.MaxRamBytes ?? 5120) + 512;
                        }
                    }
                    finally
                    {
                        int doneCount = i + 1;
                        Dispatcher.UIThread.Post(() => ConversionProgressBar.Value = doneCount);
                    }
                }
            }, ct);

            if (jobs.Count > 1)
            {
                AppendLog($"\nBatch complete: {succeeded}/{jobs.Count} succeeded.");
                PopulateBatchResults(batchItems);
            }

            if (ramBudgetExceeded && baseOptions.MaxRamBytes.HasValue)
            {
                ShowRamAdvisor(baseOptions, exceededBytes);
            }

            if (lastResult is not null)
            {
                _lastOutputDir = Path.GetDirectoryName(lastResult.SngPath);
                _lastSngPath = File.Exists(lastResult.SngPath) ? lastResult.SngPath : null;
                _lastSidPath = !string.IsNullOrWhiteSpace(lastResult.SidPath) && File.Exists(lastResult.SidPath)
                    ? lastResult.SidPath
                    : null;

                OpenOutputFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(_lastOutputDir) && Directory.Exists(_lastOutputDir);
                UpdatePlayVsidButtonState();
                UpdateScoreBadge(lastResult.ScoreReport);
                UpdateRamBudgetBadge(lastResult.RelocatedBytes, baseOptions.MaxRamBytes);
                if (baseOptions.MaxRamBytes is { } lim && lastResult.RelocatedBytes > lim)
                    ShowRamAdvisor(baseOptions, lastResult.RelocatedBytes);
            }
        }
        finally
        {
            _isConverting = false;
            ConvertButton.IsEnabled = true;
            ConvertButton.Content = Loc.Instance["Convert"];
            CancelButton.IsEnabled = false;
            ConversionProgressBar.IsVisible = false;
            ConversionProgressBar.IsIndeterminate = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void UpdateScoreBadge(QualityScoreReport? report)
    {
        if (report is null)
        {
            ScoreBadgeBorder.IsVisible = false;
            ScoreBreakdownBorder.IsVisible = false;
            return;
        }

        ScoreBadgeText.Text = $"Score: {report.Total:F1} / 100 — {report.Tier}";
        ScoreBadgeBorder.Background = report.Total switch
        {
            >= 88.0 => Brush.Parse("#14532D"),
            >= 78.0 => Brush.Parse("#1E3A8A"),
            >= 65.0 => Brush.Parse("#713F12"),
            _ => Brush.Parse("#7F1D1D"),
        };
        ScoreBadgeBorder.IsVisible = true;

        ScorePolyBar.Value = report.Breakdown.Polyphony;
        ScorePolyVal.Text = $"{report.Breakdown.Polyphony:F1}/30";
        ScoreHarmBar.Value = report.Breakdown.Harmonic;
        ScoreHarmVal.Text = $"{report.Breakdown.Harmonic:F1}/20";
        ScoreRhyBar.Value = report.Breakdown.RhythmPerc;
        ScoreRhyVal.Text = $"{report.Breakdown.RhythmPerc:F1}/20";
        ScoreDurBar.Value = report.Breakdown.Duration;
        ScoreDurVal.Text = $"{report.Breakdown.Duration:F1}/15";
        ScoreFootBar.Value = report.Breakdown.Footprint;
        ScoreFootVal.Text = $"{report.Breakdown.Footprint:F1}/15";
        ScoreBreakdownBorder.IsVisible = true;
    }

    private void UpdateRamBudgetBadge(int relocatedBytes, int? maxRamBytes)
    {
        if (relocatedBytes <= 0)
        {
            RamBudgetBorder.IsVisible = false;
            return;
        }

        if (maxRamBytes is { } limit && limit > 0)
        {
            double pct = (relocatedBytes * 100.0) / limit;
            RamBudgetText.Text = $"RAM: {relocatedBytes} / {limit} B ({pct:F0}%)";
            RamBudgetBorder.Background = pct switch
            {
                <= 85.0 => Brush.Parse("#14532D"),
                <= 100.0 => Brush.Parse("#713F12"),
                _ => Brush.Parse("#7F1D1D"),
            };
        }
        else
        {
            RamBudgetText.Text = $"RAM: {relocatedBytes} B";
            RamBudgetBorder.Background = Brush.Parse("#1E293B");
        }
        RamBudgetBorder.IsVisible = true;
    }

    private void UpdatePlayVsidButtonState()
    {
        var vsid = NullIfBlank(VsidPathBox.Text);
        var gt2 = NullIfBlank(Gt2ExePathBox.Text);
        var u64 = NullIfBlank(U64IpBox.Text);
        bool hasSid = !_isConverting && !string.IsNullOrWhiteSpace(_lastSidPath) && File.Exists(_lastSidPath);
        bool hasSng = !_isConverting && !string.IsNullOrWhiteSpace(_lastSngPath) && File.Exists(_lastSngPath);

        ExportPrgButton.IsEnabled = hasSid;
        PlayU64Button.IsEnabled = hasSid && !string.IsNullOrWhiteSpace(u64);
        OpenGt2Button.IsEnabled = hasSng && !string.IsNullOrWhiteSpace(gt2) && File.Exists(gt2);
        PlayVsidButton.IsEnabled = hasSid
            && !string.IsNullOrWhiteSpace(vsid)
            && File.Exists(vsid);
        PlayMenuButton.IsEnabled = PlayVsidButton.IsEnabled || OpenGt2Button.IsEnabled || PlayU64Button.IsEnabled;
        ExportMenuButton.IsEnabled = ExportPrgButton.IsEnabled || OpenOutputFolderButton.IsEnabled;
    }

    private void OnOpenGt2Click(object? sender, RoutedEventArgs e)
    {
        var gt2 = NullIfBlank(Gt2ExePathBox.Text);
        if (string.IsNullOrWhiteSpace(gt2) || string.IsNullOrWhiteSpace(_lastSngPath))
            return;
        try
        {
            var psi = new ProcessStartInfo { FileName = gt2, UseShellExecute = false };
            psi.ArgumentList.Add(_lastSngPath);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR launching GoatTracker2: {ex.Message}");
        }
    }

    private async void OnPlayU64Click(object? sender, RoutedEventArgs e)
    {
        var host = NullIfBlank(U64IpBox.Text);
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(_lastSidPath))
            return;

        PlayU64Button.IsEnabled = false;
        try
        {
            await Ultimate64Client.PlaySidOrPrgAsync(host, _lastSidPath);
            AppendLog($"[C64] Pushed '{Path.GetFileName(_lastSidPath)}' to Ultimate 64 ({host}).");
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR pushing to Ultimate 64: {ex.Message}");
        }
        finally
        {
            UpdatePlayVsidButtonState();
        }
    }

    private async void OnExportPrgClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastSidPath) || !File.Exists(_lastSidPath))
            return;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Executable C64 PRG (.prg)",
            SuggestedFileName = Path.GetFileNameWithoutExtension(_lastSidPath) + ".prg",
            DefaultExtension = "prg",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "export", _lastSidPath)
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;
        PickerFolderHelper.Remember("export", path);

        try
        {
            SidToPrgExporter.ExportPrgFromSid(_lastSidPath, path);
            AppendLog($"[PRG] Exported C64 executable: {path}");
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR exporting PRG: {ex.Message}");
        }
    }

    private void ShowRamAdvisor(ConversionOptions opts, int relocatedBytes)
    {
        var suggestions = RamBudgetAdvisor.Analyze(opts, relocatedBytes);
        if (suggestions.Count == 0)
            return;

        RamAdvisorButtonsPanel.Children.Clear();
        var autoFitBtn = new Button
        {
            Content = Loc.Instance["AutoFitRam"],
            Padding = new Avalonia.Thickness(10, 5),
            FontSize = 11,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Margin = new Avalonia.Thickness(0, 0, 8, 4)
        };
        autoFitBtn.Click += async (_, _) =>
        {
            autoFitBtn.IsEnabled = false;
            var resTuple = await Task.Run(() => RamBudgetAdvisor.TryAutoFit(opts, PostLog));
            if (resTuple.Success && resTuple.Result is { } fittedRes)
            {
                RamAdvisorBorder.IsVisible = false;
                UpdateScoreBadge(fittedRes.ScoreReport);
                UpdateRamBudgetBadge(fittedRes.RelocatedBytes, opts.MaxRamBytes);
                _lastSidPath = fittedRes.SidPath;
                _lastSngPath = fittedRes.SngPath;
                UpdatePlayVsidButtonState();
            }
            else
            {
                AppendLog("[Auto-Fit] Could not fit within RAM budget with automatic steps.");
                autoFitBtn.IsEnabled = true;
            }
        };
        RamAdvisorButtonsPanel.Children.Add(autoFitBtn);

        foreach (var sug in suggestions)
        {
            var btn = new Button
            {
                Content = $"{sug.Title} ({sug.EstimatedSavings})",
                Padding = new Avalonia.Thickness(10, 5),
                FontSize = 11,
                Margin = new Avalonia.Thickness(0, 0, 8, 4)
            };
            btn.Click += (_, _) =>
            {
                switch (sug.Action)
                {
                    case RamSuggestionAction.ReduceStrophesTo2:
                        StrophesCombo.SelectedIndex = 2;
                        break;
                    case RamSuggestionAction.DisableStrophes:
                        StrophesCombo.SelectedIndex = 1;
                        break;
                    case RamSuggestionAction.DisableReverb:
                        ReverbCombo.SelectedIndex = 2;
                        break;
                    case RamSuggestionAction.DisableAccompaniment:
                        AccompanyModeCombo.SelectedIndex = 2;
                        break;
                }
                RamAdvisorBorder.IsVisible = false;
                OnConvertClick(null, new RoutedEventArgs());
            };
            RamAdvisorButtonsPanel.Children.Add(btn);
        }
        RamAdvisorBorder.IsVisible = true;
    }

    private void PopulateBatchResults(List<(string MidiPath, ConversionResult Res)> items)
    {
        BatchResultsPanel.Children.Clear();
        if (items.Count == 0)
            return;

        foreach (var (midiPath, res) in items.OrderByDescending(x => x.Res.ScoreReport?.Total ?? 0))
        {
            string scoreStr = res.ScoreReport is { } s ? $"{s.Total:F1} [{s.Tier}]" : "-";
            string line = $"{Path.GetFileName(midiPath),-28}  {res.DurationSec,5:F1}s  |  Reloc: {res.RelocatedBytes,5} B  |  ZX02: {res.Zx02Bytes,4} B  |  Score: {scoreStr}";
            var btn = new Button
            {
                Content = line,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
                FontSize = 11,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Padding = new Avalonia.Thickness(8, 4)
            };
            btn.Click += (_, _) =>
            {
                InputPathBox.Text = midiPath;
                SngPathBox.Text = res.SngPath;
                OnOpenAdvancedStudioClick(null, new RoutedEventArgs());
            };
            BatchResultsPanel.Children.Add(btn);
        }
        BatchResultsBorder.IsVisible = true;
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

    private void OnLogFilterAllClick(object? sender, RoutedEventArgs e)
    {
        _logWarnOnly = false;
        RebuildLogView();
    }

    private void OnLogFilterWarnClick(object? sender, RoutedEventArgs e)
    {
        _logWarnOnly = true;
        RebuildLogView();
    }

    private async void OnCopyLogClick(object? sender, RoutedEventArgs e)
    {
        var text = LogTextBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    private void OnClearLogClick(object? sender, RoutedEventArgs e)
    {
        _logLines.Clear();
        _logBuilder.Clear();
        LogTextBox.Text = "";
    }

    private void PostLog(string line) => Dispatcher.UIThread.Post(() => AppendLog(line));

    private void AppendLog(string line)
    {
        _logLines.Add(line);
        if (!_logWarnOnly || IsWarnOrError(line))
        {
            _logBuilder.AppendLine(line);
            LogTextBox.Text = _logBuilder.ToString();
            LogTextBox.CaretIndex = LogTextBox.Text.Length;
        }
    }

    private void RebuildLogView()
    {
        _logBuilder.Clear();
        foreach (var line in _logLines)
        {
            if (!_logWarnOnly || IsWarnOrError(line))
                _logBuilder.AppendLine(line);
        }
        LogTextBox.Text = _logBuilder.ToString();
        LogTextBox.CaretIndex = LogTextBox.Text.Length;
    }

    private static bool IsWarnOrError(string line) =>
        line.Contains("WARN", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("ERR:", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Score:", StringComparison.OrdinalIgnoreCase);

    private bool TryBuildBaseOptions(out ConversionOptions? options, out string? error)
    {
        options = null;
        error = null;

        int? maxRamBytes = null;
        var maxRamText = MaxRamBytesBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(maxRamText))
        {
            if (!int.TryParse(maxRamText, out int parsedMaxRam) || parsedMaxRam <= 0)
            {
                error = $"Invalid Max RAM Bytes value '{maxRamText}'.";
                return false;
            }
            maxRamBytes = parsedMaxRam;
        }

        int? trackerTempo = null;
        var tempoText = TempoBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(tempoText))
        {
            if (!int.TryParse(tempoText, out int parsedTempo) || parsedTempo <= 0)
            {
                error = $"Invalid Tempo Override value '{tempoText}'.";
                return false;
            }
            trackerTempo = parsedTempo;
        }

        int sid2Addr = 0xD420;
        var sid2AddrText = Sid2AddrBox.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(sid2AddrText))
        {
            if (!TryParseHexOrDec(sid2AddrText, out sid2Addr) || sid2Addr < 0xD400 || sid2Addr > 0xD7E0)
            {
                error = $"Invalid SID 2 Address '{sid2AddrText}' (expected e.g. 0xD420).";
                return false;
            }
        }

        var sid1 = OptionEnumExtensions.ParseSidChipModel((SidModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());
        var sid2 = OptionEnumExtensions.ParseSidChipModel((Sid2ModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());
        var sid3 = OptionEnumExtensions.ParseSidChipModel((Sid3ModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());
        var numSids = int.TryParse((NumSidsCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var ns) ? ns : 1;
        SidChipModel[]? sidModels = numSids switch
        {
            2 => [sid1, sid2],
            3 => [sid1, sid2, sid3],
            _ => null
        };

        var multispeed = (int)(MultispeedInput.Value ?? 1);
        var stereoStage = OptionEnumExtensions.ParseStereoStageMode((StereoStageCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());
        var voiceAlloc = OptionEnumExtensions.ParseVoiceAllocationMode((VoiceAllocCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());
        bool? reverb = ReverbCombo.SelectedIndex switch
        {
            1 => true,
            2 => false,
            _ => null
        };
        var audibility = OptionEnumExtensions.ParseAudibilityMode((AudibilityCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());
        var filterRouting = OptionEnumExtensions.ParseFilterRoutingMode((FilterRoutingCombo.SelectedItem as ComboBoxItem)?.Content?.ToString());

        var accompanyMode = (AccompanyModeCombo.SelectedIndex) switch
        {
            1 => AccompanimentMode.On,
            2 => AccompanimentMode.Off,
            _ => AccompanimentMode.Auto
        };
        var accompanyStyle = (AccompanyStyleCombo.SelectedItem as AccompanimentStyleOption)?.Id ?? "auto";

        options = new ConversionOptions
        {
            SongTitle = NullIfBlank(SongTitleBox.Text),
            Author = NullIfBlank(AuthorBox.Text),
            Copyright = NullIfBlank(CopyrightBox.Text),
            SidModel = sid1,
            SidModels = sidModels,
            NumSids = numSids,
            Sid2Address = sid2Addr,
            StereoStage = stereoStage,
            Multispeed = multispeed,
            TrackerTempo = trackerTempo,
            VoiceAlloc = voiceAlloc,
            Reverb = reverb,
            AudibilityMode = audibility,
            Accompany = accompanyMode,
            AccompanyStyle = accompanyStyle,
            Autotune = AutotuneCheck.IsChecked == true,
            SoundFontPath = NullIfBlank(SoundFontPathBox.Text),
            Brightness = Math.Round(BrightnessSlider.Value, 2),
            FilterRouting = filterRouting,
            Layering = LayeringCheck.IsChecked == true,
            MaxRamBytes = maxRamBytes,
            NoMasterVol = NoMasterVolCheck.IsChecked == true,
            Score = ScoreCheck.IsChecked == true,
            Gt2RelocPath = NullIfBlank(Gt2RelocPathBox.Text),
            Zx02Path = NullIfBlank(Zx02PathBox.Text),
            Strophes = StrophesCombo.SelectedIndex is >= 1 and <= 6 ? StrophesCombo.SelectedIndex : null,
            VideoStandard = VideoStandardCombo.SelectedIndex == 1 ? VideoStandard.Ntsc : VideoStandard.Pal,
            TrackOverrides = _studioTrackOverrides,
            StrophePlan = _studioStrophePlan,
        };
        return true;
    }

    private void UpdateCliPreview()
    {
        if (_isInitializing)
            return;

        var args = new List<string> { "midi2sid" };
        var inputPath = NullIfBlank(InputPathBox.Text) ?? "<input.mid>";
        args.Add(QuoteArg(inputPath));

        var sngPath = NullIfBlank(SngPathBox.Text);
        if (sngPath is not null && !_isBatchFolder)
        {
            args.Add("-o");
            args.Add(QuoteArg(sngPath));
        }
        else if (_isBatchFolder && sngPath is not null)
        {
            args.Add("--out-dir");
            args.Add(QuoteArg(sngPath));
        }

        if (_isBatchFolder && RecursiveCheck.IsChecked == true)
            args.Add("--recursive");

        int numSids = int.TryParse((NumSidsCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var ns) ? ns : 1;
        if (numSids > 1)
            args.Add($"--num-sids {numSids}");

        var sid1 = (SidModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "8580";
        if (numSids > 1)
        {
            var sid2 = (Sid2ModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? sid1;
            var sid3 = (Sid3ModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? sid1;
            args.Add(numSids == 2 ? $"--sid-models {sid1},{sid2}" : $"--sid-models {sid1},{sid2},{sid3}");
            var addr = NullIfBlank(Sid2AddrBox.Text);
            if (addr is not null && !addr.Equals("0xD420", StringComparison.OrdinalIgnoreCase))
                args.Add($"--sid2-addr {addr}");
            var stage = (StereoStageCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();
            if (!string.IsNullOrEmpty(stage) && !stage.Equals("orchestral", StringComparison.OrdinalIgnoreCase))
                args.Add($"--stereo-stage {stage}");
        }
        else if (!sid1.Equals("8580", StringComparison.OrdinalIgnoreCase))
        {
            args.Add($"--sid-model {sid1}");
        }

        int ms = (int)(MultispeedInput.Value ?? 1);
        if (ms != 1)
            args.Add($"--multispeed {ms}");

        if (StrophesCombo.SelectedIndex is >= 1 and <= 6)
            args.Add($"--strophes {StrophesCombo.SelectedIndex}");
        if (VideoStandardCombo.SelectedIndex == 1)
            args.Add("--video-standard ntsc");

        if (NullIfBlank(TempoBox.Text) is { } tempo)
            args.Add($"--tempo {tempo}");

        var voiceAlloc = (VoiceAllocCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();
        if (!string.IsNullOrEmpty(voiceAlloc) && !voiceAlloc.Equals("auto", StringComparison.OrdinalIgnoreCase))
            args.Add($"--voice-alloc {voiceAlloc}");

        if (ReverbCombo.SelectedIndex == 1)
            args.Add("--reverb");
        else if (ReverbCombo.SelectedIndex == 2)
            args.Add("--no-reverb");

        var audibility = (AudibilityCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();
        if (!string.IsNullOrEmpty(audibility) && !audibility.Equals("conservative", StringComparison.OrdinalIgnoreCase))
            args.Add($"--audibility-mode {audibility}");

        if (AccompanyModeCombo.SelectedIndex == 1)
            args.Add("--accompany always");
        else if (AccompanyModeCombo.SelectedIndex == 2)
            args.Add("--accompany off");

        var styleId = (AccompanyStyleCombo.SelectedItem as AccompanimentStyleOption)?.Id;
        if (!string.IsNullOrEmpty(styleId) && !styleId.Equals("auto", StringComparison.OrdinalIgnoreCase))
            args.Add($"--accompany-style {styleId}");

        if (LayeringCheck.IsChecked == false)
            args.Add("--no-layering");
        if (NoMasterVolCheck.IsChecked == true)
            args.Add("--no-master-vol");
        if (ScoreCheck.IsChecked == true)
            args.Add("--score");

        if (NullIfBlank(MaxRamBytesBox.Text) is { } maxRam)
            args.Add($"--max-ram-bytes {maxRam}");

        if (AutotuneCheck.IsChecked == true)
        {
            args.Add("--autotune");
            if (NullIfBlank(SoundFontPathBox.Text) is { } sf2)
                args.Add($"--soundfont {QuoteArg(sf2)}");
            double bright = Math.Round(BrightnessSlider.Value, 2);
            if (Math.Abs(bright) > 0.001)
                args.Add($"--brightness {bright.ToString("0.##", CultureInfo.InvariantCulture)}");
            var fr = (FilterRoutingCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();
            if (!string.IsNullOrEmpty(fr) && !fr.Equals("auto", StringComparison.OrdinalIgnoreCase))
                args.Add($"--filter-routing {fr}");
        }

        if (NullIfBlank(SongTitleBox.Text) is { } title)
            args.Add($"--title {QuoteArg(title)}");
        if (NullIfBlank(AuthorBox.Text) is { } author)
            args.Add($"--author {QuoteArg(author)}");
        if (NullIfBlank(CopyrightBox.Text) is { } copy)
            args.Add($"--copyright {QuoteArg(copy)}");

        CliPreviewBox.Text = string.Join(' ', args);
    }

    private static string QuoteArg(string val) =>
        val.Contains(' ') ? $"\"{val}\"" : val;

    private static bool TryParseHexOrDec(string raw, out int value)
    {
        var s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        if (s.StartsWith('$'))
            return int.TryParse(s[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static ConversionOptions CloneOptions(ConversionOptions src, string midiPath, string? sngPath) => new()
    {
        MidiPath = midiPath,
        SngPath = sngPath,
        SongTitle = src.SongTitle,
        Author = src.Author,
        Copyright = src.Copyright,
        SidModel = src.SidModel,
        SidModels = src.SidModels,
        NumSids = src.NumSids,
        Sid2Address = src.Sid2Address,
        StereoStage = src.StereoStage,
        Multispeed = src.Multispeed,
        TrackerTempo = src.TrackerTempo,
        VoiceAlloc = src.VoiceAlloc,
        Reverb = src.Reverb,
        AudibilityMode = src.AudibilityMode,
        Accompany = src.Accompany,
        AccompanyStyle = src.AccompanyStyle,
        Autotune = src.Autotune,
        SoundFontPath = src.SoundFontPath,
        Brightness = src.Brightness,
        FilterRouting = src.FilterRouting,
        Layering = src.Layering,
        MaxRamBytes = src.MaxRamBytes,
        NoMasterVol = src.NoMasterVol,
        Score = src.Score,
        Gt2RelocPath = src.Gt2RelocPath,
        Zx02Path = src.Zx02Path,
        Strophes = src.Strophes,
        VideoStandard = src.VideoStandard,
        TrackOverrides = src.TrackOverrides,
        StrophePlan = src.StrophePlan,
    };

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
