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
    private InstrumentDef? _selectedSidInst;
    private int _selectedStropheIndex;
    private int? _activeAuditionMidi;
    private readonly Dictionary<PhysicalKey, int> _heldPianoNotes = [];

    public event Action<AdvancedStudioWindow>? ArrangementApplied;
    public event Action<string>? MidiSelected;
    public event Action<string>? SoundFontSelected;

    public int? ResultStrophes { get; private set; }
    public bool ResultAutotune { get; private set; }
    public double ResultBrightness { get; private set; }
    public FilterRoutingMode ResultFilterRouting { get; private set; }
    public string? ResultSoundFontPath { get; private set; }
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
        AddHandler(KeyDownEvent, OnStudioKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnStudioKeyUp, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        PianoKeyboard.NoteTriggered += pitch =>
        {
            _activeAuditionMidi = pitch;
            AuditionSelectedInst(pitch, 5.0f);
        };
        PianoKeyboard.NoteReleased += pitch =>
        {
            if (_activeAuditionMidi == pitch)
            {
                _activeAuditionMidi = null;
                PreviewAudioService.ReleaseAudition();
            }
        };
        _baseOptions = baseOptions;
        _strophes = initialStrophes;
        _trackSummaries = [];
        _trackOverrides = [];
        _strophePlan = [];

        LoadMidi(baseOptions.MidiPath, initialTrackOverrides, initialStrophePlan);
        UpdateSf2ButtonLabel();
        PopulateSf2BuilderCombos();

        _isUpdatingUi = true;
        StudioAutotuneCheck.IsChecked = baseOptions.Autotune;
        StudioBrightnessSlider.Value = baseOptions.Brightness;
        StudioBrightnessVal.Text = baseOptions.Brightness.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
        StudioFilterRoutingCombo.SelectedIndex = (int)baseOptions.FilterRouting;
        _isUpdatingUi = false;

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

        PreviewAudioService.EnsureDefaultSidInstrumentsLoaded(
            _baseOptions.SidModel == SidChipModel.Mos6581,
            _baseOptions.Multispeed);

        _mutedPreviewIndices.Clear();
        RebuildTracksUi();
        RebuildSidInstrumentsUi();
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
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "midi", _baseOptions.MidiPath),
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
            SoundFontSelected?.Invoke(path);
        }
    }

    private void UpdateSf2ButtonLabel()
    {
        string? sf2 = _baseOptions.SoundFontPath;
        bool hasSf2 = !string.IsNullOrWhiteSpace(sf2) && File.Exists(sf2);
        string label = hasSf2 ? $"SF2: {Path.GetFileName(sf2)}" : "SF2: Fallback Synth";
        if (StudioSf2Btn is not null)
            StudioSf2Btn.Content = label;
        if (Sf2StatusChipText is not null)
            Sf2StatusChipText.Text = hasSf2 ? $"SF2: {Path.GetFileName(sf2)}" : "SF2: Fallback (kein .sf2)";
    }

    private async void OnBrowseSf2StudioClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select SoundFont (.sf2) for GM MIDI Preview",
            AllowMultiple = false,
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "sf2", _baseOptions.SoundFontPath),
            FileTypeFilter =
            [
                new FilePickerFileType("SoundFont 2") { Patterns = ["*.sf2"] },
                FilePickerFileTypes.All
            ]
        });
        var file = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(file))
            return;
        PickerFolderHelper.Remember("sf2", file);
        _baseOptions.SoundFontPath = file;
        UpdateSf2ButtonLabel();
        SoundFontSelected?.Invoke(file);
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

    private static readonly int[] OctaveOptions = [-2, -1, 0, 1, 2];
    private static readonly string[] OctaveLabels = ["-2 Oct", "-1 Oct", "0 Oct", "+1 Oct", "+2 Oct"];
    private static readonly double[] DynOptions = [0.50, 0.70, 0.85, 0.95, 1.00, 1.10, 1.25];
    private static readonly string[] DynLabels = ["50%", "70%", "85%", "95%", "100%", "110%", "125%"];

    private static int NearestDynIndex(double dyn)
    {
        int best = 4;
        double bestDiff = double.MaxValue;
        for (int i = 0; i < DynOptions.Length; i++)
        {
            double diff = Math.Abs(DynOptions[i] - dyn);
            if (diff < bestDiff) { bestDiff = diff; best = i; }
        }
        return best;
    }

    private void RebuildStropheMatrixUi()
    {
        StropheListPanel.Children.Clear();
        StropheMatrixPanel.Children.Clear();
        if (_strophePlan.Count == 0)
            return;

        if (_selectedStropheIndex >= _strophePlan.Count)
            _selectedStropheIndex = _strophePlan.Count - 1;
        if (_selectedStropheIndex < 0)
            _selectedStropheIndex = 0;

        // Left: Strophe selector list
        for (int sIdx = 0; sIdx < _strophePlan.Count; sIdx++)
        {
            var st = _strophePlan[sIdx];
            st.StropheIndex = sIdx + 1;
            int activeAcc = st.AccompanimentSlots.Count(a => !a.Muted);
            bool isSel = sIdx == _selectedStropheIndex;
            int capIdx = sIdx;

            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brush.Parse(isSel ? "#163254" : "#202632"),
                BorderBrush = Brush.Parse(isSel ? "#3B82F6" : "#313949"),
                Padding = new Thickness(10, 7),
                Content = new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock { Text = $"Strophe {st.StropheIndex}", FontSize = 12.5, FontWeight = FontWeight.SemiBold, Foreground = isSel ? Brushes.White : Brushes.LightGray },
                        new TextBlock { Text = $"Lead + {activeAcc} Begleit.", FontSize = 10.5, Foreground = Brush.Parse("#9CA8BC") }
                    }
                }
            };
            rowBtn.Click += (_, _) =>
            {
                _selectedStropheIndex = capIdx;
                RebuildStropheMatrixUi();
            };
            StropheListPanel.Children.Add(rowBtn);
        }

        // Right: Selected Strophe Inspector
        var entry = _strophePlan[_selectedStropheIndex];

        // Top bar of selected strophe
        var topDock = new DockPanel();
        var titleBlock = new TextBlock
        {
            Text = $"Strophe {entry.StropheIndex} — Arrangement",
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(titleBlock, Dock.Left);
        topDock.Children.Add(titleBlock);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(rightBtns, Dock.Right);
        var addNewInstBtn = new Button { Content = "+ Neues SID-Instr." };
        addNewInstBtn.Click += (_, _) =>
        {
            var created = PreviewAudioService.CreateCustomInstrument($"Custom #{PreviewAudioService.LastSidInstruments.Count + 1}");
            OpenSidInstrumentInEditor(created.Id);
        };
        rightBtns.Children.Add(addNewInstBtn);

        var addSlotBtn = new Button { Content = Loc.Instance["AddSlot"] };
        addSlotBtn.Click += (_, _) =>
        {
            entry.AccompanimentSlots.Add(new StropheAccompanimentSlot { RoleId = "bordun", ProgramOverride = 46, DynamicsScale = 0.95 });
            RebuildStropheMatrixUi();
            RebuildTimelineUi();
        };
        rightBtns.Children.Add(addSlotBtn);

        if (_strophePlan.Count > 1)
        {
            var delBtn = new Button { Content = "✕ Strophe", Padding = new Thickness(10, 4) };
            delBtn.Click += (_, _) =>
            {
                _strophePlan.RemoveAt(_selectedStropheIndex);
                _selectedStropheIndex = Math.Max(0, _selectedStropheIndex - 1);
                RebuildStropheMatrixUi();
                RebuildTimelineUi();
            };
            rightBtns.Children.Add(delBtn);
        }
        topDock.Children.Add(rightBtns);
        StropheMatrixPanel.Children.Add(topDock);

        // Section 1: Lead Melody Settings
        var leadCard = new Border
        {
            Background = Brush.Parse("#171C24"),
            BorderBrush = Brush.Parse("#2B3240"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10)
        };
        var leadStack = new StackPanel { Spacing = 6 };
        leadStack.Children.Add(new TextBlock { Text = "LEAD MELODY", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#38BDF8") });

        var leadGrid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,36,95,88,Auto") };
        var leadGmWrap = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 6, 0) };
        leadGmWrap.Children.Add(new TextBlock { Text = "SID-Instrument", FontSize = 11, Foreground = Brush.Parse("#9CA8BC") });
        var sidInstItems = BuildSidInstrumentDropdownItems();
        var leadSidCombo = new ComboBox
        {
            ItemsSource = sidInstItems,
            SelectedIndex = FindSidInstrumentDropdownIndex(entry.LeadSidInstrumentId),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        leadSidCombo.SelectionChanged += (_, _) =>
        {
            entry.LeadSidInstrumentId = leadSidCombo.SelectedIndex > 0
                ? PreviewAudioService.LastSidInstruments[leadSidCombo.SelectedIndex - 1].Id
                : null;
            RebuildTimelineUi();
        };
        leadGmWrap.Children.Add(leadSidCombo);
        Grid.SetColumn(leadGmWrap, 0);
        leadGrid.Children.Add(leadGmWrap);

        var editLeadSidBtn = new Button
        {
            Content = "✎",
            Padding = new Thickness(0),
            Width = 30,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 0)
        };
        ToolTip.SetTip(editLeadSidBtn, "Edit SID instrument");
        editLeadSidBtn.Click += (_, _) => OpenSidInstrumentInEditor(entry.LeadSidInstrumentId);
        Grid.SetColumn(editLeadSidBtn, 1);
        leadGrid.Children.Add(editLeadSidBtn);

        var leadOctWrap = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 8, 0) };
        leadOctWrap.Children.Add(new TextBlock { Text = "Oktave", FontSize = 11, Foreground = Brush.Parse("#9CA8BC") });
        var leadOct = new ComboBox
        {
            ItemsSource = OctaveLabels,
            SelectedIndex = Math.Clamp(entry.LeadOctaveShift + 2, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        leadOct.SelectionChanged += (_, _) =>
        {
            if (leadOct.SelectedIndex >= 0)
                entry.LeadOctaveShift = OctaveOptions[leadOct.SelectedIndex];
        };
        leadOctWrap.Children.Add(leadOct);
        Grid.SetColumn(leadOctWrap, 2);
        leadGrid.Children.Add(leadOctWrap);

        var leadDynWrap = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 10, 0) };
        leadDynWrap.Children.Add(new TextBlock { Text = "Dynamik", FontSize = 11, Foreground = Brush.Parse("#9CA8BC") });
        var leadDyn = new ComboBox
        {
            ItemsSource = DynLabels,
            SelectedIndex = NearestDynIndex(entry.LeadDynamicsScale),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        leadDyn.SelectionChanged += (_, _) =>
        {
            if (leadDyn.SelectedIndex >= 0)
                entry.LeadDynamicsScale = DynOptions[leadDyn.SelectedIndex];
        };
        leadDynWrap.Children.Add(leadDyn);
        Grid.SetColumn(leadDynWrap, 3);
        leadGrid.Children.Add(leadDynWrap);

        var ornChk = new CheckBox
        {
            Content = "Ornament",
            IsChecked = entry.EnableOrnament,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 4)
        };
        ornChk.IsCheckedChanged += (_, _) => entry.EnableOrnament = ornChk.IsChecked == true;
        Grid.SetColumn(ornChk, 4);
        leadGrid.Children.Add(ornChk);

        leadStack.Children.Add(leadGrid);
        leadCard.Child = leadStack;
        StropheMatrixPanel.Children.Add(leadCard);

        // Section 2: Accompaniment Slots Table
        var accTitle = new TextBlock { Text = "ACCOMPANIMENT SLOTS", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#38BDF8"), Margin = new Thickness(0, 2, 0, 0) };
        StropheMatrixPanel.Children.Add(accTitle);

        if (entry.AccompanimentSlots.Count > 0)
        {
            var hdr = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("34,110,95,*,34,88,80,34"), Margin = new Thickness(6, 0, 6, 0) };
            void AddSlotHdr(string t, int c)
            {
                var tb = new TextBlock { Text = t, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#6E7A8E") };
                Grid.SetColumn(tb, c);
                hdr.Children.Add(tb);
            }
            AddSlotHdr("M", 0);
            AddSlotHdr(Loc.Instance["ColRole"], 1);
            AddSlotHdr("Quelle", 2);
            AddSlotHdr("SID-Instrument", 3);
            AddSlotHdr("Oktave", 5);
            AddSlotHdr("Dynamik", 6);
            StropheMatrixPanel.Children.Add(hdr);
        }

        for (int aIdx = 0; aIdx < entry.AccompanimentSlots.Count; aIdx++)
        {
            var slot = entry.AccompanimentSlots[aIdx];
            var slotRow = new Border
            {
                Background = Brush.Parse(aIdx % 2 == 0 ? "#171C24" : "#1D232D"),
                BorderBrush = Brush.Parse("#2B3240"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 5)
            };
            var sGrid = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("34,110,95,*,34,88,80,34") };

            var muteBtn = new Button
            {
                Content = "M",
                Background = Brush.Parse(slot.Muted ? "#D97706" : "#262C36"),
                Foreground = slot.Muted ? Brushes.White : Brushes.LightGray
            };
            muteBtn.Classes.Add("dawMs");
            muteBtn.Click += (_, _) =>
            {
                slot.Muted = !slot.Muted;
                RebuildStropheMatrixUi();
                RebuildTimelineUi();
            };
            Grid.SetColumn(muteBtn, 0);
            sGrid.Children.Add(muteBtn);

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
            Grid.SetColumn(roleBox, 1);
            sGrid.Children.Add(roleBox);

            var srcItems = new List<string> { "Auto" };
            srcItems.AddRange(_trackSummaries.Select(t => $"{Loc.Instance["ColTrack"]} {t.TrackIndex}"));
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
            Grid.SetColumn(srcBox, 2);
            sGrid.Children.Add(srcBox);

            var slotSidCombo = new ComboBox
            {
                ItemsSource = sidInstItems,
                SelectedIndex = FindSidInstrumentDropdownIndex(slot.SidInstrumentId),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 4, 0)
            };
            slotSidCombo.SelectionChanged += (_, _) =>
            {
                slot.SidInstrumentId = slotSidCombo.SelectedIndex > 0
                    ? PreviewAudioService.LastSidInstruments[slotSidCombo.SelectedIndex - 1].Id
                    : null;
                RebuildTimelineUi();
            };
            Grid.SetColumn(slotSidCombo, 3);
            sGrid.Children.Add(slotSidCombo);

            var editSlotSidBtn = new Button
            {
                Content = "✎",
                Padding = new Thickness(0),
                Width = 28,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
            ToolTip.SetTip(editSlotSidBtn, "Edit SID instrument");
            editSlotSidBtn.Click += (_, _) => OpenSidInstrumentInEditor(slot.SidInstrumentId);
            Grid.SetColumn(editSlotSidBtn, 4);
            sGrid.Children.Add(editSlotSidBtn);

            var sOct = new ComboBox
            {
                ItemsSource = OctaveLabels,
                SelectedIndex = Math.Clamp(slot.OctaveShift + 2, 0, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 6, 0)
            };
            sOct.SelectionChanged += (_, _) =>
            {
                if (sOct.SelectedIndex >= 0)
                    slot.OctaveShift = OctaveOptions[sOct.SelectedIndex];
            };
            Grid.SetColumn(sOct, 5);
            sGrid.Children.Add(sOct);

            var sDyn = new ComboBox
            {
                ItemsSource = DynLabels,
                SelectedIndex = NearestDynIndex(slot.DynamicsScale),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 6, 0)
            };
            sDyn.SelectionChanged += (_, _) =>
            {
                if (sDyn.SelectedIndex >= 0)
                    slot.DynamicsScale = DynOptions[sDyn.SelectedIndex];
            };
            Grid.SetColumn(sDyn, 6);
            sGrid.Children.Add(sDyn);

            int capSlot = aIdx;
            var delSlot = new Button { Content = "✕", Padding = new Thickness(0), Width = 28, HorizontalContentAlignment = HorizontalAlignment.Center };
            delSlot.Click += (_, _) =>
            {
                entry.AccompanimentSlots.RemoveAt(capSlot);
                RebuildStropheMatrixUi();
                RebuildTimelineUi();
            };
            Grid.SetColumn(delSlot, 7);
            sGrid.Children.Add(delSlot);

            slotRow.Child = sGrid;
            StropheMatrixPanel.Children.Add(slotRow);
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
        SetSegmentActive(MatrixViewBtn, true);
        SetSegmentActive(TimelineViewBtn, false);
        MatrixScrollViewer.IsVisible = true;
        TimelineScrollViewer.IsVisible = false;
    }

    private void OnShowTimelineViewClick(object? sender, RoutedEventArgs e)
    {
        SetSegmentActive(MatrixViewBtn, false);
        SetSegmentActive(TimelineViewBtn, true);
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
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "project", _baseOptions.MidiPath),
            FileTypeFilter =
            [
                new FilePickerFileType("Midi2Sid Project") { Patterns = ["*.m2s.json", "*.json"] },
                FilePickerFileTypes.All
            ]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;
        PickerFolderHelper.Remember("project", path);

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
            DefaultExtension = "m2s.json",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "project", _baseOptions.MidiPath)
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;
        PickerFolderHelper.Remember("project", path);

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
        ResultAutotune = _baseOptions.Autotune;
        ResultBrightness = _baseOptions.Brightness;
        ResultFilterRouting = _baseOptions.FilterRouting;
        ResultSoundFontPath = _baseOptions.SoundFontPath;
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

    private void OnStudioAutotuneChanged(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _baseOptions.Autotune = StudioAutotuneCheck.IsChecked == true;
    }

    private void OnStudioBrightnessChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        double val = Math.Round(StudioBrightnessSlider.Value, 2);
        StudioBrightnessVal.Text = val.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
        if (_isUpdatingUi) return;
        _baseOptions.Brightness = val;
    }

    private void OnStudioFilterRoutingChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || StudioFilterRoutingCombo.SelectedIndex < 0) return;
        _baseOptions.FilterRouting = (FilterRoutingMode)StudioFilterRoutingCombo.SelectedIndex;
    }

    private async void OnRefreshSidInstrumentsClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_baseOptions.MidiPath) || !File.Exists(_baseOptions.MidiPath))
            return;
        RunAutotuneBtn.IsEnabled = false;
        try
        {
            var opts = BuildEffectiveOptions();
            await Task.Run(() => PreviewAudioService.LoadSidPreview(opts));
            RebuildSidInstrumentsUi();
        }
        finally
        {
            RunAutotuneBtn.IsEnabled = true;
        }
    }

    private void RebuildSidInstrumentsUi()
    {
        if (SidInstrumentsPanel is null)
            return;
        SidInstrumentsPanel.Children.Clear();
        var insts = PreviewAudioService.LastSidInstruments;
        if (insts.Count == 0)
        {
            SidEditorContent.IsVisible = false;
            SidInstrumentsPanel.Children.Add(new TextBlock
            {
                Text = "Klicke 'Analysieren / Autotune' oder starte die SID-Vorschau.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Gray,
                Margin = new Thickness(6)
            });
            return;
        }

        if (_selectedSidInst is null || !insts.Contains(_selectedSidInst))
            _selectedSidInst = insts[0];

        foreach (var ins in insts)
        {
            bool isSel = ReferenceEquals(ins, _selectedSidInst);
            var btn = new Button
            {
                Content = $"#{ins.Id:D2}  {ins.Name}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = Brush.Parse(isSel ? "#163254" : "#202632"),
                BorderBrush = Brush.Parse(isSel ? "#3B82F6" : "#313949"),
                Foreground = isSel ? Brushes.White : Brushes.LightGray,
                Padding = new Thickness(10, 6)
            };
            btn.Click += (_, _) =>
            {
                _selectedSidInst = ins;
                RebuildSidInstrumentsUi();
            };
            SidInstrumentsPanel.Children.Add(btn);
        }

        LoadSelectedSidInstrumentIntoEditor(_selectedSidInst);
    }

    private List<string> BuildSidInstrumentDropdownItems()
    {
        var items = new List<string> { "Auto (GM)" };
        foreach (var ins in PreviewAudioService.LastSidInstruments)
            items.Add($"#{ins.Id:D2} {ins.Name}");
        return items;
    }

    private int FindSidInstrumentDropdownIndex(int? sidInstId)
    {
        if (sidInstId is not { } id)
            return 0;
        int idx = PreviewAudioService.LastSidInstruments.FindIndex(i => i.Id == id);
        return idx >= 0 ? idx + 1 : 0;
    }

    private void OpenSidInstrumentInEditor(int? sidInstId)
    {
        if (sidInstId is { } id)
        {
            var found = PreviewAudioService.LastSidInstruments.FirstOrDefault(i => i.Id == id);
            if (found is not null)
                _selectedSidInst = found;
        }
        RebuildSidInstrumentsUi();
        StudioTabControl.SelectedIndex = 2;
    }

    private void PopulateSf2BuilderCombos()
    {
        var items = new List<string> { "(None)" };
        items.AddRange(GmNames);
        Sf2Prog1Combo.ItemsSource = GmNames;
        Sf2Prog1Combo.SelectedIndex = 73; // Flute
        Sf2Prog2Combo.ItemsSource = items;
        Sf2Prog2Combo.SelectedIndex = 0;
        Sf2Prog3Combo.ItemsSource = items;
        Sf2Prog3Combo.SelectedIndex = 0;
    }

    private void OnToggleSf2BuilderClick(object? sender, RoutedEventArgs e)
    {
        Sf2BuilderPanel.IsVisible = !Sf2BuilderPanel.IsVisible;
    }

    private void OnNewFreeSidInstClick(object? sender, RoutedEventArgs e)
    {
        var created = PreviewAudioService.CreateCustomInstrument($"Custom #{PreviewAudioService.LastSidInstruments.Count + 1}");
        _selectedSidInst = created;
        RebuildSidInstrumentsUi();
        RebuildStropheMatrixUi();
    }

    private async void OnBuildFromSf2Click(object? sender, RoutedEventArgs e)
    {
        var progs = new List<int>();
        if (Sf2Prog1Combo.SelectedIndex >= 0) progs.Add(Sf2Prog1Combo.SelectedIndex);
        if (Sf2Prog2Combo.SelectedIndex > 0) progs.Add(Sf2Prog2Combo.SelectedIndex - 1);
        if (Sf2Prog3Combo.SelectedIndex > 0) progs.Add(Sf2Prog3Combo.SelectedIndex - 1);
        if (progs.Count == 0) progs.Add(73);

        string name = string.Join("+", progs.Select(p =>
            (p >= 0 && p < GmNames.Length && GmNames[p].Length > 4) ? GmNames[p][4..].Split(' ')[0] : $"P{p}"));

        bool is6581 = _baseOptions.SidModel == SidChipModel.Mos6581;
        int ms = _baseOptions.Multispeed;
        double bright = _baseOptions.Brightness;
        string? sf2 = _baseOptions.SoundFontPath;

        Sf2GenerateBtn.IsEnabled = false;
        Sf2GenerateBtn.Content = "Optimiere SID-Klang...";
        try
        {
            var built = await Task.Run(() =>
                PreviewAudioService.BuildInstrumentFromSf2Progs(sf2, progs.ToArray(), name, is6581, ms, bright));

            Sf2BuilderPanel.IsVisible = false;
            _selectedSidInst = built;
            RebuildSidInstrumentsUi();
            RebuildStropheMatrixUi();
        }
        finally
        {
            Sf2GenerateBtn.Content = "Klang optimieren & erzeugen";
            Sf2GenerateBtn.IsEnabled = true;
        }
    }

    private void LoadSelectedSidInstrumentIntoEditor(InstrumentDef ins)
    {
        _isUpdatingUi = true;
        try
        {
            SidEditorContent.IsVisible = true;
            SidEditorIdText.Text = $"#{ins.Id:D2}";
            InstNameBox.Text = ins.Name;
            int a = (ins.Ad >> 4) & 0x0F;
            int d = ins.Ad & 0x0F;
            int s = (ins.Sr >> 4) & 0x0F;
            int r = ins.Sr & 0x0F;

            AttackSlider.Value = a;
            DecaySlider.Value = d;
            SustainSlider.Value = s;
            ReleaseSlider.Value = r;
            InstFirstWaveBox.Text = $"0x{ins.FirstWave:X2}";
            InstGateTimerBox.Text = $"0x{ins.GateTimer:X2}";
            InstVibDelayBox.Text = $"0x{ins.VibDelay:X2}";
            string? regInfo = PreviewAudioService.GetInstrumentRegressionInfo(ins.Id);
            InstPointersText.Text = regInfo is not null
                ? regInfo
                : $"WtPtr:{ins.WtPtr}  PtPtr:{ins.PtPtr}  FtPtr:{ins.FtPtr}  StPtr:{ins.StPtr}";

            var filt = PreviewAudioService.GetInstrumentFilter(ins.Id);
            InstFilterEnabledCheck.IsChecked = filt.FiltEnabled != 0;
            InstFilterModeCombo.SelectedIndex = filt.FiltMode switch
            {
                Gt2Constants.FilterBp => 1,
                Gt2Constants.FilterHp => 2,
                _ => 0,
            };
            InstCutoffSlider.Value = filt.FiltCutoff;
            InstResonanceSlider.Value = Math.Clamp((int)filt.FiltRes, 0, 15);
            InstCutoffLabel.Text = $"Cutoff: {filt.FiltCutoff}";
            InstResonanceLabel.Text = $"Resonanz: {Math.Clamp((int)filt.FiltRes, 0, 15)}";

            var genome = PreviewAudioService.GetInstrumentGenome(ins.Id, ins);
            int pw = Math.Clamp((int)genome.PtInit, 0, 4095);
            InstPulseWidthSlider.Value = pw;
            InstPulseWidthLabel.Text = $"Pulsbreite: {(int)Math.Round(pw * 100.0 / 4095.0)}%";
            int pLfo = Math.Clamp((int)genome.PtLfoSpeed, 0, 64);
            InstPulseLfoSlider.Value = pLfo;
            InstPulseLfoLabel.Text = $"Puls-LFO: {pLfo}";
            InstVibEnabledCheck.IsChecked = genome.HasVib != 0;
            InstVibDelaySlider.Value = genome.VibDelay;
            InstVibDelayLabel.Text = $"Delay: {genome.VibDelay}";
            int vibDepth = Math.Clamp((int)genome.VibShift, 0, 127);
            InstVibDepthSlider.Value = vibDepth;
            InstVibDepthLabel.Text = $"Tiefe: {vibDepth}";

            UpdateAdsrEditorVisuals(ins);
            RebuildWtStepsEditor(ins);
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private static readonly (string Label, byte Wave)[] WaveChoices =
    [
        ("TRI · Dreieck ($11)", 0x11),
        ("SAW · Sägezahn ($21)", 0x21),
        ("PUL · Puls ($41)", 0x41),
        ("NOI · Rauschen ($81)", 0x81),
        ("T+S · Dreieck+Säge ($31)", 0x31),
        ("T+P · Dreieck+Puls ($51)", 0x51),
        ("S+P · Säge+Puls ($61)", 0x61),
        ("T+S+P · Alle 3 ($71)", 0x71),
        ("RING · Ring-Mod ($15)", 0x15),
        ("SYNC · Hard-Sync ($23)", 0x23),
        ("TRI Release ($10)", 0x10),
        ("SAW Release ($20)", 0x20),
        ("PUL Release ($40)", 0x40),
        ("NOI Release ($80)", 0x80),
        ("Halten: 1 Tick ($01)", 0x01),
        ("Halten: 2 Ticks ($02)", 0x02),
        ("Halten: 3 Ticks ($03)", 0x03),
        ("Halten: 4 Ticks ($04)", 0x04),
        ("Halten: 6 Ticks ($06)", 0x06),
        ("Halten: 8 Ticks ($08)", 0x08),
        ("Halten: 9 Ticks ($09)", 0x09),
        ("Halten: 12 Ticks ($0C)", 0x0C),
        ("Halten: 15 Ticks ($0F)", 0x0F),
    ];

    private static readonly (string Label, byte Note)[] WtNoteChoices = BuildWtNoteChoices();

    private static (string Label, byte Note)[] BuildWtNoteChoices()
    {
        var list = new List<(string, byte)> { ("Unverändert ($80)", 0x80) };
        for (int st = -12; st <= -1; st++)
            list.Add(($"{st} HT", (byte)((128 + st) & 0x7F)));
        list.Add(("±00 HT (Grundton)", 0x00));
        for (int st = 1; st <= 24; st++)
            list.Add(($"+{st:D2} HT", (byte)st));
        string[] noteNames = ["C-", "C#", "D-", "D#", "E-", "F-", "F#", "G-", "G#", "A-", "A#", "B-"];
        for (int midi = 12; midi <= 95; midi++)
        {
            byte gtAbs = (byte)(0x80 + midi);
            string nName = $"{noteNames[midi % 12]}{midi / 12}";
            list.Add(($"Fix {nName} (${gtAbs:X2})", gtAbs));
        }
        return list.ToArray();
    }

    private void RebuildWtStepsEditor(InstrumentDef ins)
    {
        WtStepsEditorPanel.Children.Clear();
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(ins);
        var activeSteps = raw.Where(s => s.Wave != 0xFF).Select(s => (s.Wave, s.Note)).ToList();
        int loopStep = raw.FirstOrDefault(s => s.Wave == 0xFF).Note;

        void CommitSteps()
        {
            var merged = activeSteps.ToList();
            merged.Add((0xFF, (byte)Math.Clamp(loopStep, 0, activeSteps.Count)));
            PreviewAudioService.SetInstrumentWavetableSteps(ins, merged);
        }

        for (int i = 0; i < activeSteps.Count; i++)
        {
            int capIdx = i;
            var (w, n) = activeSteps[i];
            var row = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("30,*,132,76") };

            var lbl = new TextBlock
            {
                Text = $"{i + 1:D2}:",
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Menlo, monospace"),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lbl, 0);
            row.Children.Add(lbl);

            var stepWaves = WaveChoices.ToList();
            int wIdx = stepWaves.FindIndex(wc => wc.Wave == w);
            if (wIdx < 0)
            {
                string customLbl = w is >= 0x01 and <= 0x0F
                    ? $"Halten: {w} Ticks (${w:X2})"
                    : $"Spezial (${w:X2})";
                stepWaves.Add((customLbl, w));
                wIdx = stepWaves.Count - 1;
            }

            var waveCombo = new ComboBox
            {
                ItemsSource = stepWaves.Select(wc => wc.Label).ToList(),
                SelectedIndex = wIdx,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 6, 0)
            };
            waveCombo.SelectionChanged += (_, _) =>
            {
                if (waveCombo.SelectedIndex >= 0)
                {
                    activeSteps[capIdx] = (stepWaves[waveCombo.SelectedIndex].Wave, activeSteps[capIdx].Note);
                    CommitSteps();
                }
            };
            Grid.SetColumn(waveCombo, 1);
            row.Children.Add(waveCombo);

            var stepNotes = WtNoteChoices.ToList();
            int nIdx = stepNotes.FindIndex(nc => nc.Note == n);
            if (nIdx < 0)
            {
                stepNotes.Add(($"Raw (${n:X2})", n));
                nIdx = stepNotes.Count - 1;
            }

            var arpCombo = new ComboBox
            {
                ItemsSource = stepNotes.Select(nc => nc.Label).ToList(),
                SelectedIndex = nIdx,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 6, 0)
            };
            arpCombo.SelectionChanged += (_, _) =>
            {
                if (arpCombo.SelectedIndex >= 0)
                {
                    activeSteps[capIdx] = (activeSteps[capIdx].Wave, stepNotes[arpCombo.SelectedIndex].Note);
                    CommitSteps();
                }
            };
            Grid.SetColumn(arpCombo, 2);
            row.Children.Add(arpCombo);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right };
            var upBtn = new Button { Content = "▲", Padding = new Thickness(0), Width = 23, FontSize = 10, IsEnabled = i > 0, HorizontalContentAlignment = HorizontalAlignment.Center };
            upBtn.Click += (_, _) =>
            {
                if (capIdx > 0)
                {
                    (activeSteps[capIdx - 1], activeSteps[capIdx]) = (activeSteps[capIdx], activeSteps[capIdx - 1]);
                    CommitSteps();
                    RebuildWtStepsEditor(ins);
                }
            };
            var downBtn = new Button { Content = "▼", Padding = new Thickness(0), Width = 23, FontSize = 10, IsEnabled = i + 1 < activeSteps.Count, HorizontalContentAlignment = HorizontalAlignment.Center };
            downBtn.Click += (_, _) =>
            {
                if (capIdx + 1 < activeSteps.Count)
                {
                    (activeSteps[capIdx], activeSteps[capIdx + 1]) = (activeSteps[capIdx + 1], activeSteps[capIdx]);
                    CommitSteps();
                    RebuildWtStepsEditor(ins);
                }
            };
            var delBtn = new Button { Content = "✕", Padding = new Thickness(0), Width = 24, IsEnabled = activeSteps.Count > 1, HorizontalContentAlignment = HorizontalAlignment.Center };
            delBtn.Click += (_, _) =>
            {
                if (activeSteps.Count > 1)
                {
                    activeSteps.RemoveAt(capIdx);
                    if (loopStep > activeSteps.Count) loopStep = activeSteps.Count;
                    CommitSteps();
                    RebuildWtStepsEditor(ins);
                }
            };
            actions.Children.Add(upBtn);
            actions.Children.Add(downBtn);
            actions.Children.Add(delBtn);
            Grid.SetColumn(actions, 3);
            row.Children.Add(actions);

            WtStepsEditorPanel.Children.Add(row);
        }

        _isUpdatingUi = true;
        var loopItems = new List<string> { "0 (Aus)" };
        loopItems.AddRange(Enumerable.Range(1, activeSteps.Count).Select(s => s.ToString()));
        WtLoopStepCombo.ItemsSource = loopItems;
        WtLoopStepCombo.SelectedIndex = Math.Clamp(loopStep, 0, activeSteps.Count);
        _isUpdatingUi = false;
    }

    private void OnAddWtStepClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedSidInst is null) return;
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(_selectedSidInst);
        var active = raw.Where(s => s.Wave != 0xFF).Select(s => (s.Wave, s.Note)).ToList();
        byte loop = raw.FirstOrDefault(s => s.Wave == 0xFF).Note;
        if (active.Count < 15)
            active.Add((0x41, 0x00));
        active.Add((0xFF, loop));
        PreviewAudioService.SetInstrumentWavetableSteps(_selectedSidInst, active);
        RebuildWtStepsEditor(_selectedSidInst);
    }

    private void OnWtLoopChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi || _selectedSidInst is null || WtLoopStepCombo.SelectedIndex < 0)
            return;
        var raw = PreviewAudioService.GetInstrumentWavetableSteps(_selectedSidInst);
        var active = raw.Where(s => s.Wave != 0xFF).Select(s => (s.Wave, s.Note)).ToList();
        active.Add((0xFF, (byte)WtLoopStepCombo.SelectedIndex));
        PreviewAudioService.SetInstrumentWavetableSteps(_selectedSidInst, active);
    }

    private void ApplyWtPreset(params (byte Wave, byte Note)[] steps)
    {
        if (_selectedSidInst is null) return;
        PreviewAudioService.SetInstrumentWavetableSteps(_selectedSidInst, steps);
        RebuildWtStepsEditor(_selectedSidInst);
    }

    private void OnArpMajorClick(object? sender, RoutedEventArgs e) =>
        ApplyWtPreset((0x41, 0), (0x41, 4), (0x41, 7), (0xFF, 1));
    private void OnArpMinorClick(object? sender, RoutedEventArgs e) =>
        ApplyWtPreset((0x41, 0), (0x41, 3), (0x41, 7), (0xFF, 1));
    private void OnArpOctaveClick(object? sender, RoutedEventArgs e) =>
        ApplyWtPreset((0x21, 0), (0x21, 12), (0xFF, 1));
    private void OnArpDrumClick(object? sender, RoutedEventArgs e) =>
        ApplyWtPreset((0x81, 0), (0x11, 0), (0x11, 0), (0xFF, 0));

    private void OnInstNameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _selectedSidInst is null || string.IsNullOrWhiteSpace(InstNameBox.Text))
            return;
        _selectedSidInst.Name = InstNameBox.Text.Trim();
        RebuildSidInstrumentsUi();
        RebuildStropheMatrixUi();
    }

    private void UpdateAdsrEditorVisuals(InstrumentDef ins)
    {
        int a = (ins.Ad >> 4) & 0x0F;
        int d = ins.Ad & 0x0F;
        int s = (ins.Sr >> 4) & 0x0F;
        int r = ins.Sr & 0x0F;
        AttackValLabel.Text = $"Attack: {a}";
        DecayValLabel.Text = $"Decay: {d}";
        SustainValLabel.Text = $"Sustain: {s}";
        ReleaseValLabel.Text = $"Release: {r}";
        SidEditorHexText.Text = $"AD=${ins.Ad:X2}  SR=${ins.Sr:X2}";
        AdsrVisualizer.SetAdsr(ins.Ad, ins.Sr);
    }

    private void OnAdsrSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi || _selectedSidInst is null)
            return;
        int a = Math.Clamp((int)Math.Round(AttackSlider.Value), 0, 15);
        int d = Math.Clamp((int)Math.Round(DecaySlider.Value), 0, 15);
        int s = Math.Clamp((int)Math.Round(SustainSlider.Value), 0, 15);
        int r = Math.Clamp((int)Math.Round(ReleaseSlider.Value), 0, 15);
        _selectedSidInst.Ad = (byte)((a << 4) | d);
        _selectedSidInst.Sr = (byte)((s << 4) | r);
        UpdateAdsrEditorVisuals(_selectedSidInst);
    }

    private void OnInstRegisterLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _selectedSidInst is null)
            return;
        if (TryParseHexByte(InstFirstWaveBox.Text, out byte fw)) _selectedSidInst.FirstWave = fw;
        if (TryParseHexByte(InstGateTimerBox.Text, out byte gt)) _selectedSidInst.GateTimer = gt;
        if (TryParseHexByte(InstVibDelayBox.Text, out byte vd)) _selectedSidInst.VibDelay = vd;
    }

    private void OnInstFilterChanged(object? sender, RoutedEventArgs e) => ApplyFilterEditorChanges();
    private void OnInstFilterModeChanged(object? sender, SelectionChangedEventArgs e) => ApplyFilterEditorChanges();
    private void OnInstFilterSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e) => ApplyFilterEditorChanges();

    private void ApplyFilterEditorChanges()
    {
        if (_isUpdatingUi || _selectedSidInst is null)
            return;
        byte cutoff = (byte)Math.Clamp((int)Math.Round(InstCutoffSlider.Value), 0, 255);
        byte res = (byte)Math.Clamp((int)Math.Round(InstResonanceSlider.Value), 0, 15);
        InstCutoffLabel.Text = $"Cutoff: {cutoff}";
        InstResonanceLabel.Text = $"Resonanz: {res}";

        bool enabled = InstFilterEnabledCheck.IsChecked == true;
        byte mode = InstFilterModeCombo.SelectedIndex switch
        {
            1 => Gt2Constants.FilterBp,
            2 => Gt2Constants.FilterHp,
            _ => Gt2Constants.FilterLp,
        };
        var filt = PreviewAudioService.GetInstrumentFilter(_selectedSidInst.Id);
        filt.FiltEnabled = enabled ? (byte)1 : (byte)0;
        filt.FiltMode = mode;
        filt.FiltCutoff = cutoff;
        filt.FiltRes = res;
        filt.FiltVoiceMask = 0x07;
        PreviewAudioService.SetInstrumentFilter(_selectedSidInst.Id, filt);
        _selectedSidInst.FtPtr = enabled ? Math.Max(1, _selectedSidInst.FtPtr) : 0;
    }

    private void OnInstPulseSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi || _selectedSidInst is null)
            return;
        ushort pw = (ushort)Math.Clamp((int)Math.Round(InstPulseWidthSlider.Value), 0, 4095);
        byte lfo = (byte)Math.Clamp((int)Math.Round(InstPulseLfoSlider.Value), 0, 64);
        InstPulseWidthLabel.Text = $"Pulsbreite: {(int)Math.Round(pw * 100.0 / 4095.0)}%";
        InstPulseLfoLabel.Text = $"Puls-LFO: {lfo}";

        var g = PreviewAudioService.GetInstrumentGenome(_selectedSidInst.Id, _selectedSidInst);
        g.PtInit = pw;
        g.PtLfoSpeed = lfo;
        g.PtLfoTicks = lfo > 0 ? (byte)24 : (byte)0;
        PreviewAudioService.SetInstrumentGenome(_selectedSidInst.Id, g);
        _selectedSidInst.PtPtr = pw > 0 ? Math.Max(1, _selectedSidInst.PtPtr) : 0;
    }

    private void OnInstVibChanged(object? sender, RoutedEventArgs e) => ApplyVibEditorChanges();
    private void OnInstVibSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e) => ApplyVibEditorChanges();

    private void ApplyVibEditorChanges()
    {
        if (_isUpdatingUi || _selectedSidInst is null)
            return;
        bool hasVib = InstVibEnabledCheck.IsChecked == true;
        byte delay = (byte)Math.Clamp((int)Math.Round(InstVibDelaySlider.Value), 0, 255);
        byte depth = (byte)Math.Clamp((int)Math.Round(InstVibDepthSlider.Value), 0, 127);
        InstVibDelayLabel.Text = $"Delay: {delay}";
        InstVibDepthLabel.Text = $"Tiefe: {depth}";

        var g = PreviewAudioService.GetInstrumentGenome(_selectedSidInst.Id, _selectedSidInst);
        g.HasVib = hasVib ? (byte)1 : (byte)0;
        g.VibDelay = delay;
        g.VibShift = depth;
        g.VibCmp = hasVib ? (byte)4 : (byte)0;
        PreviewAudioService.SetInstrumentGenome(_selectedSidInst.Id, g);
        _selectedSidInst.VibDelay = hasVib ? delay : (byte)0;
        InstVibDelayBox.Text = $"0x{_selectedSidInst.VibDelay:X2}";
    }

    private void OnPianoOctaveDownClick(object? sender, RoutedEventArgs e)
    {
        PianoKeyboard.BaseMidi -= 12;
        PianoRangeText.Text = PianoKeyboard.RangeLabel;
    }

    private void OnPianoOctaveUpClick(object? sender, RoutedEventArgs e)
    {
        PianoKeyboard.BaseMidi += 12;
        PianoRangeText.Text = PianoKeyboard.RangeLabel;
    }

    private void OnStudioKeyDown(object? sender, KeyEventArgs e)
    {
        if (SidEditorContent is null || !SidEditorContent.IsVisible || _selectedSidInst is null)
            return;
        if (FocusManager?.GetFocusedElement() is TextBox or ComboBox or NumericUpDown)
            return;

        int? semitoneOffset = e.PhysicalKey switch
        {
            PhysicalKey.Z => 0,     // Y on German QWERTZ, Z on US QWERTY
            PhysicalKey.S => 1,
            PhysicalKey.X => 2,
            PhysicalKey.D => 3,
            PhysicalKey.C => 4,
            PhysicalKey.V => 5,
            PhysicalKey.G => 6,
            PhysicalKey.B => 7,
            PhysicalKey.H => 8,
            PhysicalKey.N => 9,
            PhysicalKey.J => 10,
            PhysicalKey.M => 11,
            PhysicalKey.Q => 12,
            PhysicalKey.Digit2 => 13,
            PhysicalKey.W => 14,
            PhysicalKey.Digit3 => 15,
            PhysicalKey.E => 16,
            PhysicalKey.R => 17,
            PhysicalKey.Digit5 => 18,
            PhysicalKey.T => 19,
            PhysicalKey.Digit6 => 20,
            PhysicalKey.Y => 21,    // Z on German QWERTZ, Y on US QWERTY
            PhysicalKey.Digit7 => 22,
            PhysicalKey.U => 23,
            PhysicalKey.I => 24,
            _ => null
        };

        if (semitoneOffset is int off)
        {
            if (_heldPianoNotes.ContainsKey(e.PhysicalKey))
            {
                e.Handled = true; // Ignore OS key-repeat so held notes don't stutter/cut off
                return;
            }
            int midi = PianoKeyboard.BaseMidi + off;
            _heldPianoNotes[e.PhysicalKey] = midi;
            _activeAuditionMidi = midi;
            PianoKeyboard.HighlightMidi(midi, autoClear: false);
            AuditionSelectedInst(midi, 5.0f);
            e.Handled = true;
        }
    }

    private void OnStudioKeyUp(object? sender, KeyEventArgs e)
    {
        if (_heldPianoNotes.Remove(e.PhysicalKey, out int releasedMidi))
        {
            PianoKeyboard.ClearHighlight(releasedMidi);
            if (_heldPianoNotes.Count == 0 && _activeAuditionMidi == releasedMidi)
            {
                _activeAuditionMidi = null;
                PreviewAudioService.ReleaseAudition();
            }
            e.Handled = true;
        }
    }

    private void AuditionSelectedInst(int pitch, float gateSec = 5.0f)
    {
        if (_selectedSidInst is null) return;
        bool is6581 = _baseOptions.SidModel == SidChipModel.Mos6581;
        PreviewAudioService.AuditionSidInstrument(_selectedSidInst, pitch, is6581, _baseOptions.Multispeed, gateSec);
    }

    private static string DescribeWave(byte w)
    {
        if (w == 0x09) return "HR";
        var parts = new List<string>(4);
        if ((w & 0x80) != 0) parts.Add("NOI");
        if ((w & 0x40) != 0) parts.Add("PUL");
        if ((w & 0x20) != 0) parts.Add("SAW");
        if ((w & 0x10) != 0) parts.Add("TRI");
        return parts.Count > 0 ? string.Join('+', parts) : "GATE";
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
            DefaultExtension = "mp4",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "export", _baseOptions.MidiPath)
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path))
            return;
        PickerFolderHelper.Remember("export", path);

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
            DefaultExtension = "wav",
            SuggestedStartLocation = await PickerFolderHelper.GetStartLocationAsync(StorageProvider, "export", _baseOptions.MidiPath)
        });
        var path = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            PickerFolderHelper.Remember("export", path);
            PreviewAudioService.ExportWav(path);
        }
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
