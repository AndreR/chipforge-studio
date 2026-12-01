using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Midi2Sid.Core;

namespace Midi2Sid.Gui;

public partial class AdvancedStudioWindow : Window
{
    private static readonly string[] GmNames =
    [
        "000 Acoustic Grand Piano", "001 Bright Acoustic Piano", "002 Electric Grand Piano", "003 Honky-tonk Piano",
        "004 Electric Piano 1", "005 Electric Piano 2", "006 Harpsichord", "007 Clavi",
        "008 Celesta", "009 Glockenspiel", "010 Music Box", "011 Vibraphone",
        "012 Marimba", "013 Xylophone", "014 Tubular Bells", "015 Dulcimer",
        "016 Drawbar Organ", "017 Percussive Organ", "018 Rock Organ", "019 Church Organ",
        "020 Reed Organ", "021 Accordion", "022 Harmonica", "023 Tango Accordion",
        "024 Acoustic Guitar (nylon)", "025 Acoustic Guitar (steel)", "026 Electric Guitar (jazz)", "027 Electric Guitar (clean)",
        "028 Electric Guitar (muted)", "029 Overdriven Guitar", "030 Distortion Guitar", "031 Guitar Harmonics",
        "032 Acoustic Bass", "033 Electric Bass (finger)", "034 Electric Bass (pick)", "035 Fretless Bass",
        "036 Slap Bass 1", "037 Slap Bass 2", "038 Synth Bass 1", "039 Synth Bass 2",
        "040 Violin", "041 Viola", "042 Cello", "043 Contrabass",
        "044 Tremolo Strings", "045 Pizzicato Strings", "046 Orchestral Harp", "047 Timpani",
        "048 String Ensemble 1", "049 String Ensemble 2", "050 SynthStrings 1", "051 SynthStrings 2",
        "052 Choir Aahs", "053 Voice Oohs", "054 Synth Voice", "055 Orchestra Hit",
        "056 Trumpet", "057 Trombone", "058 Tuba", "059 Muted Trumpet",
        "060 French Horn", "061 Brass Section", "062 SynthBrass 1", "063 SynthBrass 2",
        "064 Soprano Sax", "065 Alto Sax", "066 Tenor Sax", "067 Baritone Sax",
        "068 Oboe", "069 English Horn", "070 Bassoon", "071 Clarinet",
        "072 Piccolo", "073 Flute", "074 Recorder", "075 Pan Flute",
        "076 Blown Bottle", "077 Shakuhachi", "078 Whistle", "079 Ocarina",
        "080 Lead 1 (square)", "081 Lead 2 (sawtooth)", "082 Lead 3 (calliope)", "083 Lead 4 (chiff)",
        "084 Lead 5 (charang)", "085 Lead 6 (voice)", "086 Lead 7 (fifths)", "087 Lead 8 (bass+lead)",
        "088 Pad 1 (new age)", "089 Pad 2 (warm)", "090 Pad 3 (polysynth)", "091 Pad 4 (choir)",
        "092 Pad 5 (bowed)", "093 Pad 6 (metallic)", "094 Pad 7 (halo)", "095 Pad 8 (sweep)",
        "096 FX 1 (rain)", "097 FX 2 (soundtrack)", "098 FX 3 (crystal)", "099 FX 4 (atmosphere)",
        "100 FX 5 (brightness)", "101 FX 6 (goblins)", "102 FX 7 (echoes)", "103 FX 8 (sci-fi)",
        "104 Sitar", "105 Banjo", "106 Shamisen", "107 Koto",
        "108 Kalimba", "109 Bag pipe", "110 Fiddle", "111 Shanai",
        "112 Tinkle Bell", "113 Agogo", "114 Steel Drums", "115 Woodblock",
        "116 Taiko Drum", "117 Melodic Tom", "118 Synth Drum", "119 Reverse Cymbal",
        "120 Guitar Fret Noise", "121 Breath Noise", "122 Seashore", "123 Bird Tweet",
        "124 Telephone Ring", "125 Helicopter", "126 Applause", "127 Gunshot"
    ];

    private static readonly string[] AccompRoles =
    [
        "bordun", "organum", "discantus", "arpeggio", "bass", "percussion"
    ];

    private readonly ConversionOptions _baseOptions;
    private List<MidiTrackSummary> _trackSummaries;
    private List<TrackOverride> _trackOverrides;
    private List<StrophePlanEntry> _strophePlan;
    private int? _strophes;
    private readonly DispatcherTimer _statusTimer;
    private bool _isSidPreview;
    private readonly HashSet<int> _mutedPreviewIndices = [];
    private int _previewSidVoiceCount = 3;
    private bool _isUpdatingUi;
    private ulong _loopStartFrame;
    private ulong _loopEndFrame;
    private readonly Dictionary<int, Button> _trackPlayButtons = [];
    private int? _playingTrackIndex;

    public event Action<AdvancedStudioWindow>? ArrangementApplied;
    public event Action<string>? MidiSelected;

    public int? ResultStrophes { get; private set; }
    public List<TrackOverride> ResultTrackOverrides { get; private set; } = [];
    public List<StrophePlanEntry> ResultStrophePlan { get; private set; } = [];
    public bool Applied { get; private set; }

    public AdvancedStudioWindow() : this(new ConversionOptions(), null, null, null) { }

    public AdvancedStudioWindow(
        ConversionOptions baseOptions,
        int? initialStrophes,
        IReadOnlyList<TrackOverride>? initialTrackOverrides,
        IReadOnlyList<StrophePlanEntry>? initialStrophePlan)
    {
        _isUpdatingUi = true;
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        _baseOptions = baseOptions;
        _strophes = initialStrophes;
        _trackSummaries = [];
        _trackOverrides = [];
        _strophePlan = [];

        LoadMidi(baseOptions.MidiPath, initialTrackOverrides, initialStrophePlan);
        UpdateSf2ButtonLabel();

        _isUpdatingUi = true;
        StudioStrophesCombo.SelectedIndex = _strophes switch
        {
            >= 1 and <= 6 => _strophes.Value,
            _ => 0
        };
        _isUpdatingUi = false;

        RebuildTracksUi();
        RebuildStropheMatrixUi();
        RebuildTimelineUi();
        RebuildPreviewMutePills();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _statusTimer.Tick += (_, _) => PollAudioStatus();
        _statusTimer.Start();

        Closing += (_, _) =>
        {
            _statusTimer.Stop();
            PreviewAudioService.Stop();
        };
    }

    public void LoadMidi(
        string? midiPath,
        IReadOnlyList<TrackOverride>? initialTrackOverrides = null,
        IReadOnlyList<StrophePlanEntry>? initialStrophePlan = null)
    {
        _baseOptions.MidiPath = midiPath?.Trim() ?? "";
        bool hasMidi = !string.IsNullOrWhiteSpace(_baseOptions.MidiPath) && File.Exists(_baseOptions.MidiPath);
        MidiFileTitleText.Text = hasMidi ? Path.GetFileName(_baseOptions.MidiPath) : "(No MIDI)";

        _trackSummaries = hasMidi ? PreviewAudioService.InspectTracks(_baseOptions.MidiPath) : [];
        var existingByTrk = initialTrackOverrides?.ToDictionary(o => o.TrackIndex) ?? [];
        _trackOverrides = _trackSummaries.Select(s =>
            existingByTrk.TryGetValue(s.TrackIndex, out var ov)
                ? ov.Clone()
                : new TrackOverride { TrackIndex = s.TrackIndex, Enabled = true }).ToList();

        _strophePlan = initialStrophePlan is { Count: > 0 }
            ? initialStrophePlan.Select(s => s.Clone()).ToList()
            : (hasMidi ? PreviewAudioService.BuildDefaultStrophePlan(BuildEffectiveOptions()) : []);

        _mutedPreviewIndices.Clear();
        RebuildTracksUi();
        RebuildStropheMatrixUi();
        RebuildTimelineUi();
        RebuildPreviewMutePills();
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private async void OnBrowseMidiStudioClick(object? sender, RoutedEventArgs e)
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
        LoadMidi(file);
        MidiSelected?.Invoke(file);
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
        var path = items?.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return;
        var ext = Path.GetExtension(path);
        if (ext.Equals(".mid", StringComparison.OrdinalIgnoreCase) || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase))
        {
            LoadMidi(path);
            MidiSelected?.Invoke(path);
        }
        else if (ext.Equals(".sf2", StringComparison.OrdinalIgnoreCase))
        {
            _baseOptions.SoundFontPath = path;
            UpdateSf2ButtonLabel();
        }
    }

    private void UpdateSf2ButtonLabel()
    {
        if (StudioSf2Btn is null) return;
        string? sf2 = _baseOptions.SoundFontPath;
        StudioSf2Btn.Content = !string.IsNullOrWhiteSpace(sf2) && File.Exists(sf2)
            ? $"SF2: {Path.GetFileName(sf2)}"
            : "SF2: Fallback Synth";
    }

    private async void OnBrowseSf2StudioClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select SoundFont (.sf2) for GM MIDI Preview",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("SoundFont 2") { Patterns = ["*.sf2"] },
                FilePickerFileTypes.All
            ]
        });
        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(file))
            return;
        _baseOptions.SoundFontPath = file;
        UpdateSf2ButtonLabel();
    }

    private ConversionOptions BuildEffectiveOptions() => new()
    {
        MidiPath = _baseOptions.MidiPath,
        SngPath = _baseOptions.SngPath,
        SongTitle = _baseOptions.SongTitle,
        Author = _baseOptions.Author,
        Copyright = _baseOptions.Copyright,
        SidModel = _baseOptions.SidModel,
        SidModels = _baseOptions.SidModels,
        NumSids = _baseOptions.NumSids,
        Sid2Address = _baseOptions.Sid2Address,
        StereoStage = _baseOptions.StereoStage,
        Multispeed = _baseOptions.Multispeed,
        TrackerTempo = _baseOptions.TrackerTempo,
        VoiceAlloc = _baseOptions.VoiceAlloc,
        Reverb = _baseOptions.Reverb,
        AudibilityMode = _baseOptions.AudibilityMode,
        Accompany = _baseOptions.Accompany,
        AccompanyStyle = _baseOptions.AccompanyStyle,
        Autotune = _baseOptions.Autotune,
        SoundFontPath = _baseOptions.SoundFontPath,
        Brightness = _baseOptions.Brightness,
        FilterRouting = _baseOptions.FilterRouting,
        Layering = _baseOptions.Layering,
        MaxRamBytes = _baseOptions.MaxRamBytes,
        NoMasterVol = _baseOptions.NoMasterVol,
        Score = _baseOptions.Score,
        Gt2RelocPath = _baseOptions.Gt2RelocPath,
        Zx02Path = _baseOptions.Zx02Path,
        Strophes = _strophes,
        TrackOverrides = _trackOverrides.Select(t => t.Clone()).ToList(),
        StrophePlan = _strophePlan.Select(s => s.Clone()).ToList(),
    };

    // --- Tracks Tab ---

    private static readonly string[] TrackColorHex =
    [
        "#38BDF8", "#FBBF24", "#E879F9", "#34D399", "#A78BFA", "#FB7185", "#60A5FA", "#F97316", "#2DD4BF"
    ];

    private void RebuildTracksUi()
    {
        TracksListPanel.Children.Clear();
        _trackPlayButtons.Clear();
        if (_trackSummaries.Count == 0)
        {
            TracksListPanel.Children.Add(new TextBlock
            {
                Text = "No MIDI loaded. Choose a .mid file above or drop one into this window.",
                FontSize = 12,
                Foreground = Brushes.Gray
            });
            return;
        }

        // Localized column header row
        var hdrGrid = new Grid
        {
            ColumnDefinitions = ColumnDefinitions.Parse("10,85,68,210,*,44,140"),
            Margin = new Thickness(8, 0, 8, 4)
        };
        void AddHdr(string txt, int col)
        {
            var tb = new TextBlock { Text = txt, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.Gray };
            Grid.SetColumn(tb, col);
            hdrGrid.Children.Add(tb);
        }
        AddHdr(Loc.Instance["ColTrack"], 1);
        AddHdr(Loc.Instance["ColMs"], 2);
        AddHdr(Loc.Instance["ColDetails"], 3);
        AddHdr(Loc.Instance["ColInstrument"], 4);
        AddHdr(Loc.Instance["ColAudition"], 5);
        AddHdr(Loc.Instance["ColRole"], 6);
        TracksListPanel.Children.Add(hdrGrid);

        for (int i = 0; i < _trackSummaries.Count; i++)
        {
            var sum = _trackSummaries[i];
            var ov = _trackOverrides[i];
            string stripeHex = TrackColorHex[sum.TrackIndex % TrackColorHex.Length];

            var row = new Border
            {
                Background = Brush.Parse(i % 2 == 0 ? "#171C24" : "#1D232D"),
                BorderBrush = Brush.Parse("#2B3240"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 5)
            };
            var grid = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("10,85,68,210,*,44,140")
            };

            var stripe = new Border
            {
                Width = 4,
                CornerRadius = new CornerRadius(2),
                Background = Brush.Parse(ov.Enabled ? stripeHex : "#475569"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 6, 2)
            };
            Grid.SetColumn(stripe, 0);
            grid.Children.Add(stripe);

            var trkLbl = new TextBlock
            {
                Text = $"{Loc.Instance["ColTrack"]} {sum.TrackIndex}",
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                Foreground = ov.Enabled ? Brushes.White : Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(trkLbl, 1);
            grid.Children.Add(trkLbl);

            // DAW M / S buttons
            var msPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var muteBtn = new Button
            {
                Content = "M",
                Background = Brush.Parse(!ov.Enabled ? "#D97706" : "#262C36"),
                Foreground = !ov.Enabled ? Brushes.White : Brushes.LightGray
            };
            muteBtn.Classes.Add("dawMs");
            muteBtn.Click += (_, _) =>
            {
                ov.Enabled = !ov.Enabled;
                RebuildTracksUi();
                RebuildPreviewMutePills();
            };
            msPanel.Children.Add(muteBtn);

            bool isSolo = ov.Enabled && _trackOverrides.Count > 1 && _trackOverrides.Where(o => o.TrackIndex != ov.TrackIndex).All(o => !o.Enabled);
            var soloBtn = new Button
            {
                Content = "S",
                Background = Brush.Parse(isSolo ? "#0284C7" : "#262C36"),
                Foreground = isSolo ? Brushes.White : Brushes.LightGray
            };
            soloBtn.Classes.Add("dawMs");
            soloBtn.Click += (_, _) =>
            {
                bool allOthersDisabled = _trackOverrides.Where(o => o.TrackIndex != ov.TrackIndex).All(o => !o.Enabled);
                foreach (var o in _trackOverrides)
                    o.Enabled = allOthersDisabled || o.TrackIndex == ov.TrackIndex;
                RebuildTracksUi();
                RebuildPreviewMutePills();
            };
            msPanel.Children.Add(soloBtn);
            Grid.SetColumn(msPanel, 2);
            grid.Children.Add(msPanel);

            var info = new TextBlock
            {
                Text = $"{sum.NoteCount} {Loc.Instance["NotesUnit"]} · {Loc.Instance["PitchUnit"]} {sum.MinPitch}–{sum.MaxPitch}" + (sum.IsPercussion ? " [Perc]" : ""),
                FontSize = 11.5,
                Foreground = Brush.Parse("#9CA8BC"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            Grid.SetColumn(info, 3);
            grid.Children.Add(info);

            var gmCombo = new ComboBox
            {
                ItemsSource = BuildGmItemsWithAuto(sum.DefaultProgram),
                SelectedIndex = ov.ProgramOverride.HasValue ? ov.ProgramOverride.Value + 1 : 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 8, 0)
            };
            gmCombo.SelectionChanged += (_, _) =>
            {
                ov.ProgramOverride = gmCombo.SelectedIndex > 0 ? gmCombo.SelectedIndex - 1 : null;
            };
            Grid.SetColumn(gmCombo, 4);
            grid.Children.Add(gmCombo);

            var auditionBtn = new Button
            {
                Content = _playingTrackIndex == sum.TrackIndex ? "■" : "▶",
                Padding = new Thickness(0),
                Width = 34,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                FontSize = 11,
                Margin = new Thickness(0, 0, 8, 0)
            };
            _trackPlayButtons[sum.TrackIndex] = auditionBtn;
            ToolTip.SetTip(auditionBtn, "Play / Stop this track as MIDI instrument");
            auditionBtn.Click += async (_, _) =>
            {
                if (_playingTrackIndex == sum.TrackIndex && PreviewAudioService.GetStatus().IsPlaying)
                {
                    PreviewAudioService.Stop();
                    _playingTrackIndex = null;
                    UpdateTrackPlayButtons();
                    return;
                }
                if (string.IsNullOrWhiteSpace(_baseOptions.MidiPath) || !File.Exists(_baseOptions.MidiPath))
                    return;

                var opts = BuildEffectiveOptions();
                var singleTrack = new HashSet<int> { sum.TrackIndex };
                var overridesForPlay = _trackOverrides.Select(o =>
                {
                    var c = o.Clone();
                    if (c.TrackIndex == sum.TrackIndex) c.Enabled = true;
                    return c;
                }).ToList();

                await SetPreviewSourceAsync(isSid: false, triggerRender: false);

                ulong frames = await Task.Run(() =>
                    PreviewAudioService.LoadMidiPreview(opts.MidiPath, opts.SoundFontPath, overridesForPlay, singleTrack));
                if (frames > 0)
                {
                    PreviewSeekSlider.Maximum = frames;
                    PreviewSeekSlider.Value = 0;
                    _playingTrackIndex = sum.TrackIndex;
                    UpdateTrackPlayButtons();
                    PreviewAudioService.Play();
                }
            };
            Grid.SetColumn(auditionBtn, 5);
            grid.Children.Add(auditionBtn);

            var roleCombo = new ComboBox
            {
                ItemsSource = Enum.GetNames<TrackRoleOverride>(),
                SelectedIndex = (int)ov.Role,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            roleCombo.SelectionChanged += (_, _) =>
            {
                if (roleCombo.SelectedIndex >= 0)
                    ov.Role = (TrackRoleOverride)roleCombo.SelectedIndex;
            };
            Grid.SetColumn(roleCombo, 6);
            grid.Children.Add(roleCombo);

            row.Child = grid;
            TracksListPanel.Children.Add(row);
        }
    }

    private void UpdateTrackPlayButtons()
    {
        foreach (var (trkIdx, btn) in _trackPlayButtons)
            btn.Content = (_playingTrackIndex == trkIdx) ? "■" : "▶";
    }

    private static List<string> BuildGmItemsWithAuto(int defaultProg)
    {
        string defName = (defaultProg >= 0 && defaultProg < GmNames.Length) ? GmNames[defaultProg] : $"{defaultProg:D3}";
        var list = new List<string>(129) { $"Auto ({defName})" };
        list.AddRange(GmNames);
        return list;
    }

    // --- Strophes Matrix & Timeline ---

    private void RebuildStropheMatrixUi()
    {
        StropheMatrixPanel.Children.Clear();
        for (int sIdx = 0; sIdx < _strophePlan.Count; sIdx++)
        {
            var entry = _strophePlan[sIdx];
            entry.StropheIndex = sIdx + 1;

            var card = new Border();
            card.Classes.Add("subcard");
            var stack = new StackPanel { Spacing = 8 };

            // Strophe header
            var hdr = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("90,*,95,95,Auto,Auto,Auto") };
            var lbl = new TextBlock
            {
                Text = $"Strophe {entry.StropheIndex}",
                FontWeight = FontWeight.Bold,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lbl, 0);
            hdr.Children.Add(lbl);

            var leadGm = new ComboBox
            {
                ItemsSource = BuildGmItemsWithAuto(73),
                SelectedIndex = entry.LeadProgramOverride.HasValue ? entry.LeadProgramOverride.Value + 1 : 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 8, 0)
            };
            leadGm.SelectionChanged += (_, _) =>
            {
                entry.LeadProgramOverride = leadGm.SelectedIndex > 0 ? leadGm.SelectedIndex - 1 : null;
                RebuildTimelineUi();
            };
            Grid.SetColumn(leadGm, 1);
            hdr.Children.Add(leadGm);

            var octUpDown = new NumericUpDown
            {
                Minimum = -2,
                Maximum = 2,
                Value = entry.LeadOctaveShift,
                Increment = 1,
                FormatString = "+0;-0;0",
                Margin = new Thickness(0, 0, 8, 0)
            };
            ToolTip.SetTip(octUpDown, "Lead Octave Shift");
            octUpDown.ValueChanged += (_, _) => entry.LeadOctaveShift = (int)(octUpDown.Value ?? 0);
            Grid.SetColumn(octUpDown, 2);
            hdr.Children.Add(octUpDown);

            var dynUpDown = new NumericUpDown
            {
                Minimum = 0.3m,
                Maximum = 1.5m,
                Value = (decimal)entry.LeadDynamicsScale,
                Increment = 0.05m,
                FormatString = "0.00",
                Margin = new Thickness(0, 0, 8, 0)
            };
            ToolTip.SetTip(dynUpDown, "Lead Dynamics Scale");
            dynUpDown.ValueChanged += (_, _) => entry.LeadDynamicsScale = (double)(dynUpDown.Value ?? 1.0m);
            Grid.SetColumn(dynUpDown, 3);
            hdr.Children.Add(dynUpDown);

            var ornChk = new CheckBox
            {
                Content = "Ornament",
                IsChecked = entry.EnableOrnament,
                Margin = new Thickness(0, 0, 8, 0)
            };
            ornChk.IsCheckedChanged += (_, _) => entry.EnableOrnament = ornChk.IsChecked == true;
            Grid.SetColumn(ornChk, 4);
            hdr.Children.Add(ornChk);

            var addSlotBtn = new Button
            {
                Content = Loc.Instance["AddSlot"],
                Margin = new Thickness(0, 0, 6, 0)
            };
            addSlotBtn.Click += (_, _) =>
            {
                entry.AccompanimentSlots.Add(new StropheAccompanimentSlot { RoleId = "bordun", ProgramOverride = 46, DynamicsScale = 0.9 });
                RebuildStropheMatrixUi();
                RebuildTimelineUi();
            };
            Grid.SetColumn(addSlotBtn, 5);
            hdr.Children.Add(addSlotBtn);

            var delStropheBtn = new Button { Content = "✕", Padding = new Thickness(8, 4) };
            int captureIdx = sIdx;
            delStropheBtn.Click += (_, _) =>
            {
                if (_strophePlan.Count > 1)
                {
                    _strophePlan.RemoveAt(captureIdx);
                    RebuildStropheMatrixUi();
                    RebuildTimelineUi();
                }
            };
            Grid.SetColumn(delStropheBtn, 6);
            hdr.Children.Add(delStropheBtn);

            stack.Children.Add(hdr);

            // Accompaniment slots
            for (int aIdx = 0; aIdx < entry.AccompanimentSlots.Count; aIdx++)
            {
                var slot = entry.AccompanimentSlots[aIdx];
                var sGrid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("120,120,*,85,85,Auto,Auto"), Margin = new Thickness(18, 0, 0, 0) };

                var roleBox = new ComboBox
                {
                    ItemsSource = AccompRoles,
                    SelectedIndex = Math.Max(0, Array.IndexOf(AccompRoles, slot.RoleId)),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                roleBox.SelectionChanged += (_, _) =>
                {
                    if (roleBox.SelectedItem is string r)
                    {
                        slot.RoleId = r;
                        RebuildTimelineUi();
                    }
                };
                Grid.SetColumn(roleBox, 0);
                sGrid.Children.Add(roleBox);

                var srcItems = new List<string> { "Auto Src" };
                srcItems.AddRange(_trackSummaries.Select(t => $"Track {t.TrackIndex}"));
                var srcBox = new ComboBox
                {
                    ItemsSource = srcItems,
                    SelectedIndex = slot.SourceTrackIndex is { } st
                        ? Math.Max(0, _trackSummaries.FindIndex(t => t.TrackIndex == st) + 1)
                        : 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                srcBox.SelectionChanged += (_, _) =>
                {
                    slot.SourceTrackIndex = srcBox.SelectedIndex > 0
                        ? _trackSummaries[srcBox.SelectedIndex - 1].TrackIndex
                        : null;
                };
                Grid.SetColumn(srcBox, 1);
                sGrid.Children.Add(srcBox);

                var slotGm = new ComboBox
                {
                    ItemsSource = BuildGmItemsWithAuto(46),
                    SelectedIndex = slot.ProgramOverride.HasValue ? slot.ProgramOverride.Value + 1 : 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                slotGm.SelectionChanged += (_, _) =>
                {
                    slot.ProgramOverride = slotGm.SelectedIndex > 0 ? slotGm.SelectedIndex - 1 : null;
                    RebuildTimelineUi();
                };
                Grid.SetColumn(slotGm, 2);
                sGrid.Children.Add(slotGm);

                var sOct = new NumericUpDown
                {
                    Minimum = -2,
                    Maximum = 2,
                    Value = slot.OctaveShift,
                    Increment = 1,
                    FormatString = "+0;-0;0",
                    Margin = new Thickness(0, 0, 6, 0)
                };
                sOct.ValueChanged += (_, _) => slot.OctaveShift = (int)(sOct.Value ?? 0);
                Grid.SetColumn(sOct, 3);
                sGrid.Children.Add(sOct);

                var sDyn = new NumericUpDown
                {
                    Minimum = 0.2m,
                    Maximum = 1.5m,
                    Value = (decimal)slot.DynamicsScale,
                    Increment = 0.05m,
                    FormatString = "0.00",
                    Margin = new Thickness(0, 0, 6, 0)
                };
                sDyn.ValueChanged += (_, _) => slot.DynamicsScale = (double)(sDyn.Value ?? 1.0m);
                Grid.SetColumn(sDyn, 4);
                sGrid.Children.Add(sDyn);

                var muteChk = new CheckBox
                {
                    Content = "Mute",
                    IsChecked = slot.Muted,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                muteChk.IsCheckedChanged += (_, _) =>
                {
                    slot.Muted = muteChk.IsChecked == true;
                    RebuildTimelineUi();
                };
                Grid.SetColumn(muteChk, 5);
                sGrid.Children.Add(muteChk);

                int capSlot = aIdx;
                var delSlot = new Button { Content = "−", Padding = new Thickness(8, 3) };
                delSlot.Click += (_, _) =>
                {
                    entry.AccompanimentSlots.RemoveAt(capSlot);
                    RebuildStropheMatrixUi();
                    RebuildTimelineUi();
                };
                Grid.SetColumn(delSlot, 6);
                sGrid.Children.Add(delSlot);

                stack.Children.Add(sGrid);
            }

            card.Child = stack;
            StropheMatrixPanel.Children.Add(card);
        }
    }

    private void RebuildTimelineUi()
    {
        TimelinePanel.Children.Clear();
        if (_strophePlan.Count == 0)
            return;

        var cols = new Grid();
        for (int i = 0; i < _strophePlan.Count; i++)
            cols.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        for (int i = 0; i < _strophePlan.Count; i++)
        {
            var st = _strophePlan[i];
            var box = new Border
            {
                Margin = new Thickness(0, 0, i < _strophePlan.Count - 1 ? 8 : 0, 0),
                Padding = new Thickness(10)
            };
            box.Classes.Add("subcard");

            var sp = new StackPanel { Spacing = 6 };
            sp.Children.Add(new TextBlock
            {
                Text = $"Strophe {i + 1}",
                FontWeight = FontWeight.Bold,
                FontSize = 13
            });

            string leadProgName = st.LeadProgramOverride is { } lp && lp < GmNames.Length ? GmNames[lp] : "Lead Auto";
            sp.Children.Add(MakeTimelinePill($"Lead: {leadProgName}", "#1E3A8A"));

            foreach (var slot in st.AccompanimentSlots)
            {
                string gm = slot.ProgramOverride is { } p && p < GmNames.Length ? GmNames[p] : "Auto";
                string color = slot.Muted ? "#374151" : slot.RoleId switch
                {
                    "bass" => "#14532D",
                    "percussion" => "#713F12",
                    "discantus" => "#4C1D95",
                    _ => "#0F766E"
                };
                sp.Children.Add(MakeTimelinePill(
                    slot.Muted ? $"[Muted] {slot.RoleId}" : $"{slot.RoleId}: {gm}",
                    color));
            }

            box.Child = sp;
            Grid.SetColumn(box, i);
            cols.Children.Add(box);
        }
        TimelinePanel.Children.Add(cols);
    }

    private static Border MakeTimelinePill(string text, string hexColor) => new()
    {
        Background = Brush.Parse(hexColor),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(8, 5),
        Child = new TextBlock { Text = text, FontSize = 11, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis }
    };

    private void OnShowMatrixViewClick(object? sender, RoutedEventArgs e)
    {
        MatrixScrollViewer.IsVisible = true;
        TimelineScrollViewer.IsVisible = false;
    }

    private void OnShowTimelineViewClick(object? sender, RoutedEventArgs e)
    {
        RebuildTimelineUi();
        MatrixScrollViewer.IsVisible = false;
        TimelineScrollViewer.IsVisible = true;
    }

    private void OnAddStropheClick(object? sender, RoutedEventArgs e)
    {
        var template = _strophePlan.LastOrDefault()?.Clone() ?? new StrophePlanEntry();
        template.StropheIndex = _strophePlan.Count + 1;
        _strophePlan.Add(template);
        _strophes = _strophePlan.Count;
        RebuildStropheMatrixUi();
        RebuildTimelineUi();
    }

    private void OnStudioStrophesChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || StudioStrophesCombo is null)
            return;
        _strophes = StudioStrophesCombo.SelectedIndex switch
        {
            >= 1 and <= 6 => StudioStrophesCombo.SelectedIndex,
            _ => null
        };
    }

    private void OnRegenerateAutoPlanClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_baseOptions.MidiPath) || !File.Exists(_baseOptions.MidiPath))
            return;
        _strophePlan = PreviewAudioService.BuildDefaultStrophePlan(BuildEffectiveOptions());
        RebuildStropheMatrixUi();
        RebuildTimelineUi();
    }

    // --- Project Persistence ---

    private async void OnLoadProjectClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load Arrangement Project (.m2s.json)",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Midi2Sid Project") { Patterns = ["*.m2s.json", "*.json"] },
                FilePickerFileTypes.All
            ]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;

        var proj = ArrangementProjectSerializer.Load(path);
        _strophes = proj.Strophes;
        _isUpdatingUi = true;
        StudioStrophesCombo.SelectedIndex = _strophes is >= 1 and <= 6 ? _strophes.Value : 0;
        _isUpdatingUi = false;

        var byTrk = proj.Tracks.ToDictionary(t => t.TrackIndex);
        foreach (var ov in _trackOverrides)
        {
            if (byTrk.TryGetValue(ov.TrackIndex, out var loaded))
            {
                ov.Enabled = loaded.Enabled;
                ov.ProgramOverride = loaded.ProgramOverride;
                ov.Role = loaded.Role;
            }
        }
        if (proj.StrophePlan is { Count: > 0 })
            _strophePlan = proj.StrophePlan.Select(s => s.Clone()).ToList();

        RebuildTracksUi();
        RebuildStropheMatrixUi();
        RebuildTimelineUi();
    }

    private async void OnSaveProjectClick(object? sender, RoutedEventArgs e)
    {
        var suggested = !string.IsNullOrWhiteSpace(_baseOptions.MidiPath)
            ? Path.GetFileNameWithoutExtension(_baseOptions.MidiPath) + ".m2s.json"
            : "arrangement.m2s.json";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save Arrangement Project (.m2s.json)",
            SuggestedFileName = suggested,
            DefaultExtension = "m2s.json"
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;

        var proj = new ArrangementProject
        {
            Strophes = _strophes,
            Tracks = _trackOverrides.Select(t => t.Clone()).ToList(),
            StrophePlan = _strophePlan.Select(s => s.Clone()).ToList()
        };
        ArrangementProjectSerializer.Save(path, proj);
    }

    private void OnApplyCloseClick(object? sender, RoutedEventArgs e)
    {
        ResultStrophes = _strophes;
        ResultTrackOverrides = _trackOverrides.Select(t => t.Clone()).ToList();
        ResultStrophePlan = _strophePlan.Select(s => s.Clone()).ToList();
        Applied = true;
        ArrangementApplied?.Invoke(this);
        Close();
    }

    // --- Dual Preview Player (MIDI & SID) ---

    private async void OnSelectMidiSourceClick(object? sender, RoutedEventArgs e) =>
        await SetPreviewSourceAsync(isSid: false, triggerRender: true);

    private async void OnSelectSidSourceClick(object? sender, RoutedEventArgs e) =>
        await SetPreviewSourceAsync(isSid: true, triggerRender: true);

    private async Task SetPreviewSourceAsync(bool isSid, bool triggerRender)
    {
        if (_isSidPreview == isSid)
            return;
        _isSidPreview = isSid;
        SetSegmentActive(SourceMidiBtn, !isSid);
        SetSegmentActive(SourceSidBtn, isSid);

        var st = PreviewAudioService.GetStatus();
        bool wasPlaying = st.IsPlaying;
        double resumeSec = st.TotalFrames > 0 ? st.CurrentSec : 0.0;

        _mutedPreviewIndices.Clear();
        RebuildPreviewMutePills();

        if (triggerRender && st.TotalFrames > 0 && !string.IsNullOrWhiteSpace(_baseOptions.MidiPath) && File.Exists(_baseOptions.MidiPath))
        {
            await RenderAndLoadPreviewAsync(resumeSec, wasPlaying);
        }
    }

    private static void SetSegmentActive(Button btn, bool active)
    {
        btn.Classes.Remove("seg");
        btn.Classes.Remove("segActive");
        btn.Classes.Add(active ? "segActive" : "seg");
    }

    private void RebuildPreviewMutePills()
    {
        if (PreviewVoiceMutePanel is null)
            return;
        PreviewVoiceMutePanel.Children.Clear();
        if (_isSidPreview)
        {
            int count = Math.Clamp(_baseOptions.NumSids, 1, 3) * 3;
            _previewSidVoiceCount = count;
            for (int v = 0; v < count; v++)
            {
                int capV = v;
                var chk = new CheckBox
                {
                    Content = $"Voice {v + 1}",
                    IsChecked = !_mutedPreviewIndices.Contains(v),
                    Margin = new Thickness(0, 0, 10, 0)
                };
                chk.IsCheckedChanged += (_, _) =>
                {
                    if (chk.IsChecked == true) _mutedPreviewIndices.Remove(capV);
                    else _mutedPreviewIndices.Add(capV);
                };
                PreviewVoiceMutePanel.Children.Add(chk);
            }
        }
        else
        {
            foreach (var sum in _trackSummaries)
            {
                var ov = _trackOverrides.FirstOrDefault(o => o.TrackIndex == sum.TrackIndex);
                if (ov is { Enabled: false })
                    continue;
                int capT = sum.TrackIndex;
                var chk = new CheckBox
                {
                    Content = $"Track {capT}",
                    IsChecked = !_mutedPreviewIndices.Contains(capT),
                    Margin = new Thickness(0, 0, 10, 0)
                };
                chk.IsCheckedChanged += (_, _) =>
                {
                    if (chk.IsChecked == true) _mutedPreviewIndices.Remove(capT);
                    else _mutedPreviewIndices.Add(capT);
                };
                PreviewVoiceMutePanel.Children.Add(chk);
            }
        }
    }

    private async void OnPreviewPlayClick(object? sender, RoutedEventArgs e)
    {
        await RenderAndLoadPreviewAsync(0.0, autoPlay: true);
    }

    private async Task RenderAndLoadPreviewAsync(double seekSec, bool autoPlay)
    {
        if (string.IsNullOrWhiteSpace(_baseOptions.MidiPath) || !File.Exists(_baseOptions.MidiPath))
            return;

        PreviewPlayBtn.IsEnabled = false;
        try
        {
            var opts = BuildEffectiveOptions();
            bool sidMode = _isSidPreview;
            var muted = _mutedPreviewIndices.ToHashSet();

            ulong totalFrames = await Task.Run(() =>
            {
                if (sidMode)
                {
                    var activeVoices = Enumerable.Range(0, _previewSidVoiceCount)
                        .Where(v => !muted.Contains(v))
                        .ToHashSet();
                    return PreviewAudioService.LoadSidPreview(opts, activeVoices).TotalFrames;
                }
                else
                {
                    var activeTracks = _trackSummaries
                        .Select(t => t.TrackIndex)
                        .Where(t => !muted.Contains(t))
                        .ToHashSet();
                    return PreviewAudioService.LoadMidiPreview(opts.MidiPath, opts.SoundFontPath, opts.TrackOverrides, activeTracks);
                }
            });

            if (totalFrames > 0)
            {
                PreviewSeekSlider.Maximum = totalFrames;
                ulong seekFrame = (ulong)Math.Clamp(seekSec * PreviewAudioService.DefaultSampleRate, 0, totalFrames);
                PreviewAudioService.Seek(seekFrame);
                PreviewSeekSlider.Value = seekFrame;
                if (autoPlay)
                    PreviewAudioService.Play();
            }
            RebuildSidInstrumentsUi();
        }
        finally
        {
            PreviewPlayBtn.IsEnabled = true;
        }
    }

    private async void OnRefreshSidInstrumentsClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_baseOptions.MidiPath) || !File.Exists(_baseOptions.MidiPath))
            return;
        var opts = BuildEffectiveOptions();
        await Task.Run(() => PreviewAudioService.LoadSidPreview(opts));
        RebuildSidInstrumentsUi();
    }

    private void RebuildSidInstrumentsUi()
    {
        if (SidInstrumentsPanel is null)
            return;
        SidInstrumentsPanel.Children.Clear();
        var insts = PreviewAudioService.LastSidInstruments;
        if (insts.Count == 0)
        {
            SidInstrumentsPanel.Children.Add(new TextBlock
            {
                Text = "Click 'Analyze / Refresh SID Instruments' or play SID Preview to inspect instruments.",
                FontSize = 12,
                Foreground = Brushes.Gray
            });
            return;
        }

        bool is6581 = _baseOptions.SidModel == SidChipModel.Mos6581;
        foreach (var ins in insts)
        {
            var card = new Border();
            card.Classes.Add("subcard");
            var grid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("50,*,120,120,90,90,Auto") };

            var idTxt = new TextBlock { Text = $"#{ins.Id:D2}", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(idTxt, 0);
            grid.Children.Add(idTxt);

            var nameTxt = new TextBlock { Text = ins.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(nameTxt, 1);
            grid.Children.Add(nameTxt);

            var adBox = new TextBox { Text = $"0x{ins.Ad:X2}", Margin = new Thickness(0, 0, 8, 0) };
            ToolTip.SetTip(adBox, "AD (Attack/Decay hex)");
            adBox.LostFocus += (_, _) =>
            {
                if (TryParseHexByte(adBox.Text, out byte b)) ins.Ad = b;
            };
            Grid.SetColumn(adBox, 2);
            grid.Children.Add(adBox);

            var srBox = new TextBox { Text = $"0x{ins.Sr:X2}", Margin = new Thickness(0, 0, 8, 0) };
            ToolTip.SetTip(srBox, "SR (Sustain/Release hex)");
            srBox.LostFocus += (_, _) =>
            {
                if (TryParseHexByte(srBox.Text, out byte b)) ins.Sr = b;
            };
            Grid.SetColumn(srBox, 3);
            grid.Children.Add(srBox);

            var fwTxt = new TextBlock { Text = $"Wave ${ins.FirstWave:X2}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(fwTxt, 4);
            grid.Children.Add(fwTxt);

            var gtTxt = new TextBlock { Text = $"Gate ${ins.GateTimer:X2}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(gtTxt, 5);
            grid.Children.Add(gtTxt);

            var playBtn = new Button { Content = "▶", Padding = new Thickness(10, 4) };
            playBtn.Click += (_, _) => PreviewAudioService.AuditionSidInstrument(ins, 60, is6581, _baseOptions.Multispeed);
            Grid.SetColumn(playBtn, 6);
            grid.Children.Add(playBtn);

            card.Child = grid;
            SidInstrumentsPanel.Children.Add(card);
        }
    }

    private static bool TryParseHexByte(string? text, out byte value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        else if (s.StartsWith('$')) s = s[1..];
        return byte.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    private void OnSpeed50Click(object? sender, RoutedEventArgs e) => ApplyPlaybackSpeed(50, Spd50Btn);
    private void OnSpeed75Click(object? sender, RoutedEventArgs e) => ApplyPlaybackSpeed(75, Spd75Btn);
    private void OnSpeed100Click(object? sender, RoutedEventArgs e) => ApplyPlaybackSpeed(100, Spd100Btn);

    private void ApplyPlaybackSpeed(uint pct, Button activeBtn)
    {
        SetSegmentActive(Spd50Btn, activeBtn == Spd50Btn);
        SetSegmentActive(Spd75Btn, activeBtn == Spd75Btn);
        SetSegmentActive(Spd100Btn, activeBtn == Spd100Btn);
        PreviewAudioService.SetSpeed(pct);
    }

    private void OnSetLoopAClick(object? sender, RoutedEventArgs e)
    {
        _loopStartFrame = PreviewAudioService.GetStatus().CurrentFrame;
        if (_loopEndFrame <= _loopStartFrame) _loopEndFrame = 0;
        PreviewAudioService.SetLoop(_loopStartFrame, _loopEndFrame);
        UpdateLoopLabel();
    }

    private void OnSetLoopBClick(object? sender, RoutedEventArgs e)
    {
        _loopEndFrame = PreviewAudioService.GetStatus().CurrentFrame;
        if (_loopEndFrame > _loopStartFrame)
            PreviewAudioService.SetLoop(_loopStartFrame, _loopEndFrame);
        UpdateLoopLabel();
    }

    private void OnClearLoopClick(object? sender, RoutedEventArgs e)
    {
        _loopStartFrame = 0;
        _loopEndFrame = 0;
        PreviewAudioService.SetLoop(0, 0);
        UpdateLoopLabel();
    }

    private void UpdateLoopLabel()
    {
        if (_loopEndFrame > _loopStartFrame)
        {
            double a = _loopStartFrame / (double)PreviewAudioService.DefaultSampleRate;
            double b = _loopEndFrame / (double)PreviewAudioService.DefaultSampleRate;
            LoopStatusText.Text = $"Loop: {FormatTime(a)}–{FormatTime(b)}";
        }
        else if (_loopStartFrame > 0)
        {
            double a = _loopStartFrame / (double)PreviewAudioService.DefaultSampleRate;
            LoopStatusText.Text = $"A: {FormatTime(a)}";
        }
        else
        {
            LoopStatusText.Text = "";
        }
    }

    private async void OnExportMp4Click(object? sender, RoutedEventArgs e)
    {
        var st = PreviewAudioService.GetStatus();
        if (st.TotalFrames == 0)
            await RenderAndLoadPreviewAsync(0.0, autoPlay: false);

        var suggested = !string.IsNullOrWhiteSpace(_baseOptions.MidiPath)
            ? Path.GetFileNameWithoutExtension(_baseOptions.MidiPath) + "_sid.mp4"
            : "preview.mp4";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Visualizer Video (.mp4)",
            SuggestedFileName = suggested,
            DefaultExtension = "mp4"
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;

        ExportMp4Btn.IsEnabled = false;
        try
        {
            int vCount = _isSidPreview ? _previewSidVoiceCount : Math.Clamp(_trackSummaries.Count, 1, 9);
            var timeline = PreviewAudioService.LastPreviewTimeline.ToList();
            await Task.Run(() => SidVideoExporter.ExportMp4(path, vCount, timeline));
        }
        catch (Exception ex)
        {
            MidiFileTitleText.Text = $"MP4 Error: {ex.Message}";
        }
        finally
        {
            ExportMp4Btn.IsEnabled = true;
        }
    }

    private async void OnExportWavClick(object? sender, RoutedEventArgs e)
    {
        var st = PreviewAudioService.GetStatus();
        if (st.TotalFrames == 0)
        {
            await RenderAndLoadPreviewAsync(0.0, autoPlay: false);
        }
        var suggested = !string.IsNullOrWhiteSpace(_baseOptions.MidiPath)
            ? Path.GetFileNameWithoutExtension(_baseOptions.MidiPath) + (_isSidPreview ? "_sid.wav" : "_midi.wav")
            : "preview.wav";
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Audio Preview (.wav)",
            SuggestedFileName = suggested,
            DefaultExtension = "wav"
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            PreviewAudioService.ExportWav(path);
    }

    private void OnPreviewPauseClick(object? sender, RoutedEventArgs e) => PreviewAudioService.Pause();

    private void OnPreviewStopClick(object? sender, RoutedEventArgs e)
    {
        PreviewAudioService.Stop();
        PreviewSeekSlider.Value = 0;
    }

    private void OnPreviewSeekReleased(object? sender, PointerReleasedEventArgs e)
    {
        PreviewAudioService.Seek((ulong)Math.Max(0, PreviewSeekSlider.Value));
    }

    private void PollAudioStatus()
    {
        var st = PreviewAudioService.GetStatus();
        if (st.TotalFrames > 0)
        {
            PreviewSeekSlider.Maximum = st.TotalFrames;
            PreviewSeekSlider.Value = st.CurrentFrame;
            PreviewTimeText.Text = $"{FormatTime(st.CurrentSec)} / {FormatTime(st.TotalSec)}";
        }
        else
        {
            PreviewTimeText.Text = "00:00 / 00:00";
        }
        if (!st.IsPlaying && _playingTrackIndex.HasValue)
        {
            _playingTrackIndex = null;
            UpdateTrackPlayButtons();
        }
        int vCount = _isSidPreview ? _previewSidVoiceCount : Math.Clamp(_trackSummaries.Count, 1, 9);
        SidVisualizer.UpdateFrame(st.CurrentSec, vCount, PreviewAudioService.LastPreviewTimeline);
    }

    private static string FormatTime(double sec)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        return $"{(int)ts.TotalMinutes:D2}:{ts.Seconds:D2}";
    }
}
