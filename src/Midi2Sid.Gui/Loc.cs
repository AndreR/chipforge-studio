using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Midi2Sid.Gui;

public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _language;
    private readonly Dictionary<string, Dictionary<string, string>> _tables = new(StringComparer.OrdinalIgnoreCase);

    public string CurrentLanguage => _language;

    public string this[string key]
    {
        get
        {
            if (_tables.TryGetValue(_language, out var dict) && dict.TryGetValue(key, out var val))
                return val;
            if (_tables.TryGetValue("en", out var enDict) && enDict.TryGetValue(key, out var enVal))
                return enVal;
            return key;
        }
    }

    private Loc()
    {
        _tables["en"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WindowTitle"] = "Midi2Sid — MIDI to C64 SID Converter",
            ["Subtitle"] = "MIDI → GoatTracker2 (.sng) / C64 SID",
            ["ModeSingle"] = "Single File Mode",
            ["ModeBatch"] = "Batch Folder Mode",
            ["PresetsLabel"] = "Presets:",
            ["PresetStandard1Sid"] = "Standard 1-SID (8580)",
            ["PresetMultiSid2"] = "Multi-SID 2-Chip ($D400+$D420)",
            ["PresetMultiSid3"] = "Multi-SID 3-Chip",
            ["PresetRomBudget"] = "C64 ROM Budget (5120 B / No Master Vol)",
            ["SectionInputOutput"] = "INPUT & OUTPUT",
            ["MidiInputFolder"] = "MIDI Input / Folder",
            ["InputPlaceholder"] = "Select a .mid/.midi file or a batch folder...",
            ["BrowseMidi"] = "Browse MIDI...",
            ["BatchFolder"] = "Batch Folder...",
            ["Recursive"] = "Recursive",
            ["OutputSngPath"] = "Output .sng Path",
            ["SngPlaceholder"] = "Auto-derived from input if left blank (or output folder in batch mode)",
            ["Browse"] = "Browse...",
            ["SongTitle"] = "Song Title",
            ["SongTitlePlaceholder"] = "Auto from MIDI / filename",
            ["Author"] = "Author",
            ["AuthorPlaceholder"] = "Auto from MIDI metadata",
            ["Copyright"] = "Copyright",
            ["CopyrightPlaceholder"] = "Auto from MIDI metadata",
            ["SectionHardware"] = "HARDWARE & ARRANGEMENT",
            ["SidModel"] = "SID 1 Model",
            ["Sid2Model"] = "SID 2 Model",
            ["Sid3Model"] = "SID 3 Model",
            ["Sid2Addr"] = "SID 2 Addr",
            ["StereoStage"] = "Stereo Stage",
            ["NumSids"] = "Num SIDs",
            ["Multispeed"] = "Multispeed",
            ["MaxRamBytes"] = "Max RAM (Bytes)",
            ["TempoOverride"] = "Tempo (3–127)",
            ["VoiceAlloc"] = "Voice Alloc",
            ["Reverb"] = "Reverb",
            ["AudibilityMode"] = "Audibility",
            ["AccompanyMode"] = "Accompaniment",
            ["AccompanyStyle"] = "Accompaniment Style",
            ["Options"] = "Options",
            ["Autotune"] = "Autotune",
            ["Brightness"] = "Brightness",
            ["FilterRouting"] = "Filter Routing",
            ["QualityScore"] = "Quality Score",
            ["NoMasterVol"] = "No Master Vol",
            ["Layering"] = "Multi-SID Layering",
            ["SoundFontLabel"] = "SoundFont (.sf2)",
            ["SoundFontPlaceholder"] = "Optional .sf2 path for Autotune (in-memory via rustysynth)",
            ["BrowseSf2"] = "Browse .sf2...",
            ["SectionTools"] = "EXTERNAL TOOLS & CLI PREVIEW",
            ["ToolsHint"] = "Leave blank to auto-detect from PATH",
            ["CliPreview"] = "CLI Preview",
            ["CopyCli"] = "Copy CLI",
            ["Convert"] = "Convert",
            ["Converting"] = "Converting...",
            ["Cancel"] = "Cancel",
            ["OpenOutputFolder"] = "Open Output Folder",
            ["PlayInVsid"] = "Play in vsid",
            ["LogPlaceholder"] = "Conversion output and diagnostics will appear here...",
            ["AutoStyleName"] = "Auto (Best Match)",
            ["AutoStyleDesc"] = "Automatically scores all registered styles against the MIDI and picks the best fit.",
            ["LanguageLabel"] = "Language",
            ["TabBasic"] = "Basic & Metadata",
            ["TabAudio"] = "Audio & Arrangement",
            ["TabAutotune"] = "Autotune & DSP",
            ["TabTools"] = "Tools & CLI",
            ["PresetCustom"] = "Custom",
            ["PresetStandardDesc"] = "Classic 8580 mono",
            ["PresetMulti2Desc"] = "$D400 + $D420 stereo",
            ["PresetMulti3Desc"] = "9-voice orchestral",
            ["PresetRomDesc"] = "<= 5120 B, no master vol",
            ["DropHint"] = "Drop .mid, folder, or .sf2 anywhere",
            ["MultiSidConfig"] = "Multi-SID Configuration",
            ["AutotuneHint"] = "Enable Autotune to match SoundFont timbres, brightness, and filter routing via Rust DSP.",
            ["LogFilterAll"] = "All",
            ["LogFilterWarn"] = "Warn / Err",
            ["CopyLog"] = "Copy Log",
            ["ClearLog"] = "Clear",
            ["ScorePoly"] = "Polyphony",
            ["ScoreHarm"] = "Harmonic",
            ["ScoreRhy"] = "Rhythm",
            ["ScoreDur"] = "Duration",
            ["ScoreFoot"] = "Footprint",
            ["Strophes"] = "Strophes",
            ["AdvancedStudio"] = "Advanced Studio...",
            ["StudioTitle"] = "Midi2Sid — Advanced Arrangement Studio",
            ["LoadProject"] = "Load .m2s.json",
            ["SaveProject"] = "Save .m2s.json",
            ["RegenerateAutoPlan"] = "Auto-Fill Strophes",
            ["ApplyClose"] = "Apply & Close",
            ["TabTracks"] = "MIDI Tracks",
            ["TabStropheMatrix"] = "Strophes & Accompaniment",
            ["ViewMatrix"] = "Table Matrix",
            ["ViewTimeline"] = "Timeline",
            ["AddStrophe"] = "+ Strophe",
            ["AddSlot"] = "+ Accompaniment",
            ["PreviewMidi"] = "MIDI Preview",
            ["PreviewSid"] = "SID Preview",
            ["PlayPreview"] = "Render & Play",
            ["PausePreview"] = "Pause",
            ["StopPreview"] = "Stop",
            ["ExportWav"] = "Export .wav",
            ["ExportPrg"] = "Export .prg",
            ["VideoStandard"] = "TV Standard",
            ["RamAdvisorTitle"] = "RAM Budget Assistant",
            ["BatchResultsTitle"] = "Batch Results (Click row to open in Studio)",
            ["ExportMp4"] = "Export .mp4",
            ["TabSidInstruments"] = "SID Instruments",
            ["AutoFitRam"] = "Auto-Fit RAM",
            ["OpenInGt2"] = "Open in GT2",
            ["PlayOnU64"] = "Play on C64",
            ["ActionPlayMenu"] = "Play ▾",
            ["ActionExportMenu"] = "Export ▾",
            ["ColTrack"] = "Track",
            ["ColMs"] = "M / S",
            ["ColDetails"] = "Range & Notes",
            ["ColInstrument"] = "GM Instrument Override",
            ["ColAudition"] = "Play",
            ["ColRole"] = "Role",
            ["NotesUnit"] = "notes",
            ["PitchUnit"] = "Pitch",
            ["LoopSetA"] = "[ A",
            ["LoopSetB"] = "B ]",
            ["LoopClear"] = "✕",
        };

        _tables["de"] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["WindowTitle"] = "Midi2Sid — MIDI-zu-C64-SID-Konverter",
            ["Subtitle"] = "MIDI → GoatTracker2 (.sng) / C64 SID",
            ["ModeSingle"] = "Einzeldatei-Modus",
            ["ModeBatch"] = "Batch-Ordner-Modus",
            ["PresetsLabel"] = "Presets:",
            ["PresetStandard1Sid"] = "Standard 1-SID (8580)",
            ["PresetMultiSid2"] = "Multi-SID 2-Chip ($D400+$D420)",
            ["PresetMultiSid3"] = "Multi-SID 3-Chip",
            ["PresetRomBudget"] = "C64 ROM-Budget (5120 B / Kein Master-Vol)",
            ["SectionInputOutput"] = "EINGABE & AUSGABE",
            ["MidiInputFolder"] = "MIDI-Datei / Ordner",
            ["InputPlaceholder"] = ".mid/.midi-Datei oder Batch-Ordner wählen...",
            ["BrowseMidi"] = "MIDI wählen...",
            ["BatchFolder"] = "Batch-Ordner...",
            ["Recursive"] = "Rekursiv",
            ["OutputSngPath"] = "Ziel-.sng-Pfad",
            ["SngPlaceholder"] = "Leer lassen für automatischen Pfad (oder Zielordner im Batch-Modus)",
            ["Browse"] = "Durchsuchen...",
            ["SongTitle"] = "Titel",
            ["SongTitlePlaceholder"] = "Auto aus MIDI / Dateiname",
            ["Author"] = "Autor",
            ["AuthorPlaceholder"] = "Auto aus MIDI-Metadaten",
            ["Copyright"] = "Copyright",
            ["CopyrightPlaceholder"] = "Auto aus MIDI-Metadaten",
            ["SectionHardware"] = "HARDWARE & ARRANGEMENT",
            ["SidModel"] = "SID 1 Modell",
            ["Sid2Model"] = "SID 2 Modell",
            ["Sid3Model"] = "SID 3 Modell",
            ["Sid2Addr"] = "SID 2 Adr.",
            ["StereoStage"] = "Stereo-Bühne",
            ["NumSids"] = "Anzahl SIDs",
            ["Multispeed"] = "Multispeed",
            ["MaxRamBytes"] = "Max. RAM (Bytes)",
            ["TempoOverride"] = "Tempo (3–127)",
            ["VoiceAlloc"] = "Stimmen-Allok.",
            ["Reverb"] = "Hall (Reverb)",
            ["AudibilityMode"] = "Hörbarkeit",
            ["AccompanyMode"] = "Begleitung",
            ["AccompanyStyle"] = "Begleitstil",
            ["Options"] = "Optionen",
            ["Autotune"] = "Autotune",
            ["Brightness"] = "Helligkeit",
            ["FilterRouting"] = "Filter-Routing",
            ["QualityScore"] = "Qualitäts-Score",
            ["NoMasterVol"] = "Kein Master-Vol",
            ["Layering"] = "Multi-SID Layering",
            ["SoundFontLabel"] = "SoundFont (.sf2)",
            ["SoundFontPlaceholder"] = "Optionaler .sf2-Pfad für Autotune (direkt im RAM via rustysynth)",
            ["BrowseSf2"] = ".sf2 wählen...",
            ["SectionTools"] = "EXTERNE TOOLS & CLI-VORSCHAU",
            ["ToolsHint"] = "Leer lassen für automatische Suche über PATH",
            ["CliPreview"] = "CLI-Befehl",
            ["CopyCli"] = "CLI kopieren",
            ["Convert"] = "Konvertieren",
            ["Converting"] = "Konvertiere...",
            ["Cancel"] = "Abbrechen",
            ["OpenOutputFolder"] = "Ausgabeordner öffnen",
            ["PlayInVsid"] = "In vsid abspielen",
            ["LogPlaceholder"] = "Konvertierungsausgabe und Diagnose erscheinen hier...",
            ["AutoStyleName"] = "Auto (Beste Übereinstimmung)",
            ["AutoStyleDesc"] = "Bewertet alle registrierten Stile anhand des MIDIs und wählt den passendsten.",
            ["LanguageLabel"] = "Sprache",
            ["TabBasic"] = "Basis & Metadaten",
            ["TabAudio"] = "Audio & Arrangement",
            ["TabAutotune"] = "Autotune & DSP",
            ["TabTools"] = "Tools & CLI",
            ["PresetCustom"] = "Benutzerdefiniert",
            ["PresetStandardDesc"] = "Klassisch 8580 Mono",
            ["PresetMulti2Desc"] = "$D400 + $D420 Stereo",
            ["PresetMulti3Desc"] = "9 Stimmen orchestral",
            ["PresetRomDesc"] = "<= 5120 B, kein Master-Vol",
            ["DropHint"] = ".mid, Ordner oder .sf2 hierher ziehen",
            ["MultiSidConfig"] = "Multi-SID-Konfiguration",
            ["AutotuneHint"] = "Autotune aktivieren, um SoundFont-Klangfarben, Helligkeit und Filter-Routing per Rust-DSP anzupassen.",
            ["LogFilterAll"] = "Alle",
            ["LogFilterWarn"] = "Warn / Fehler",
            ["CopyLog"] = "Log kopieren",
            ["ClearLog"] = "Leeren",
            ["ScorePoly"] = "Polyphonie",
            ["ScoreHarm"] = "Harmonik",
            ["ScoreRhy"] = "Rhythmus",
            ["ScoreDur"] = "Dauer",
            ["ScoreFoot"] = "Speicher",
            ["Strophes"] = "Strophen",
            ["AdvancedStudio"] = "Advanced Studio...",
            ["StudioTitle"] = "Midi2Sid — Advanced Arrangement Studio",
            ["LoadProject"] = "Laden (.m2s.json)",
            ["SaveProject"] = "Speichern (.m2s.json)",
            ["RegenerateAutoPlan"] = "Auto-Vorschlag",
            ["ApplyClose"] = "Übernehmen",
            ["TabTracks"] = "MIDI-Spuren",
            ["TabStropheMatrix"] = "Strophen & Begleitung",
            ["ViewMatrix"] = "Tabellen-Matrix",
            ["ViewTimeline"] = "Timeline",
            ["AddStrophe"] = "+ Strophe",
            ["AddSlot"] = "+ Begleitung",
            ["PreviewMidi"] = "MIDI-Vorschau",
            ["PreviewSid"] = "SID-Vorschau",
            ["PlayPreview"] = "Rendern & Play",
            ["PausePreview"] = "Pause",
            ["StopPreview"] = "Stop",
            ["ExportWav"] = ".wav exportieren",
            ["ExportPrg"] = ".prg exportieren",
            ["VideoStandard"] = "TV-Norm",
            ["RamAdvisorTitle"] = "RAM-Budget-Assistent",
            ["BatchResultsTitle"] = "Batch-Ergebnisse (Klick öffnet im Studio)",
            ["ExportMp4"] = ".mp4 exportieren",
            ["TabSidInstruments"] = "SID-Instrumente",
            ["AutoFitRam"] = "Auto-Fit RAM",
            ["OpenInGt2"] = "In GT2 öffnen",
            ["PlayOnU64"] = "Auf C64 abspielen",
            ["ActionPlayMenu"] = "Abspielen ▾",
            ["ActionExportMenu"] = "Export ▾",
            ["ColTrack"] = "Spur",
            ["ColMs"] = "M / S",
            ["ColDetails"] = "Noten & Umfang",
            ["ColInstrument"] = "GM-Instrument",
            ["ColAudition"] = "Hören",
            ["ColRole"] = "Rolle",
            ["NotesUnit"] = "Noten",
            ["PitchUnit"] = "Tonhöhe",
            ["LoopSetA"] = "[ A",
            ["LoopSetB"] = "B ]",
            ["LoopClear"] = "✕",
        };

        LoadExternalLocales();

        // Auto-detect OS UI language on startup
        string sysLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLowerInvariant();
        _language = _tables.ContainsKey(sysLang) ? sysLang : "en";
    }

    public IReadOnlyList<string> AvailableLanguages => [.. _tables.Keys];

    public void SetLanguage(string? lang)
    {
        string normalized = string.IsNullOrWhiteSpace(lang) ? "en" : lang.Trim().ToLowerInvariant();
        if (!_tables.ContainsKey(normalized))
            normalized = "en";
        if (string.Equals(_language, normalized, StringComparison.OrdinalIgnoreCase))
            return;

        _language = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
    }

    private void LoadExternalLocales()
    {
        string localesDir = Path.Combine(AppContext.BaseDirectory, "Locales");
        if (!Directory.Exists(localesDir))
            return;
        foreach (string file in Directory.GetFiles(localesDir, "*.json"))
        {
            try
            {
                string code = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
                if (parsed is not null)
                    _tables[code] = new Dictionary<string, string>(parsed, StringComparer.Ordinal);
            }
            catch
            {
                // Ignore malformed external locale file
            }
        }
    }
}
