using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace Midi2Sid.Gui;

public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    private string _language = "en";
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
            ["OutputSngPath"] = "Output .sng Path",
            ["SngPlaceholder"] = "Auto-derived from input if left blank (or output folder in batch mode)",
            ["Browse"] = "Browse...",
            ["SongTitle"] = "Song Title",
            ["SongTitlePlaceholder"] = "Auto from MIDI / filename",
            ["Author"] = "Author",
            ["AuthorPlaceholder"] = "Auto from MIDI metadata",
            ["Copyright"] = "Copyright",
            ["CopyrightPlaceholder"] = "Auto from MIDI metadata",
            ["SectionHardware"] = "HARDWARE & ENGINE OPTIONS",
            ["SidModel"] = "SID Model",
            ["NumSids"] = "Num SIDs",
            ["Multispeed"] = "Multispeed",
            ["MaxRamBytes"] = "Max RAM (Bytes)",
            ["AccompanyMode"] = "Accompaniment",
            ["AccompanyStyle"] = "Accompaniment Style",
            ["Options"] = "Options",
            ["Autotune"] = "Autotune",
            ["QualityScore"] = "Quality Score",
            ["NoMasterVol"] = "No Master Vol",
            ["SoundFontLabel"] = "SoundFont (.sf2)",
            ["SoundFontPlaceholder"] = "Optional .sf2 path for Autotune (in-memory via rustysynth)",
            ["BrowseSf2"] = "Browse .sf2...",
            ["SectionTools"] = "EXTERNAL TOOLS (PERSISTED IN APPDATA)",
            ["ToolsHint"] = "Leave blank to auto-detect from PATH",
            ["Convert"] = "Convert",
            ["Converting"] = "Converting...",
            ["OpenOutputFolder"] = "Open Output Folder",
            ["PlayInVsid"] = "Play in vsid",
            ["LogPlaceholder"] = "Conversion output and diagnostics will appear here...",
            ["AutoStyleName"] = "Auto (Best Match)",
            ["AutoStyleDesc"] = "Automatically scores all registered styles against the MIDI and picks the best fit.",
            ["LanguageLabel"] = "Language",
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
            ["OutputSngPath"] = "Ziel-.sng-Pfad",
            ["SngPlaceholder"] = "Leer lassen für automatischen Pfad (oder Zielordner im Batch-Modus)",
            ["Browse"] = "Durchsuchen...",
            ["SongTitle"] = "Titel",
            ["SongTitlePlaceholder"] = "Auto aus MIDI / Dateiname",
            ["Author"] = "Autor",
            ["AuthorPlaceholder"] = "Auto aus MIDI-Metadaten",
            ["Copyright"] = "Copyright",
            ["CopyrightPlaceholder"] = "Auto aus MIDI-Metadaten",
            ["SectionHardware"] = "HARDWARE- & ENGINE-OPTIONEN",
            ["SidModel"] = "SID-Modell",
            ["NumSids"] = "Anzahl SIDs",
            ["Multispeed"] = "Multispeed",
            ["MaxRamBytes"] = "Max. RAM (Bytes)",
            ["AccompanyMode"] = "Begleitung",
            ["AccompanyStyle"] = "Begleitstil",
            ["Options"] = "Optionen",
            ["Autotune"] = "Autotune",
            ["QualityScore"] = "Qualitäts-Score",
            ["NoMasterVol"] = "Kein Master-Vol",
            ["SoundFontLabel"] = "SoundFont (.sf2)",
            ["SoundFontPlaceholder"] = "Optionaler .sf2-Pfad für Autotune (direkt im RAM via rustysynth)",
            ["BrowseSf2"] = ".sf2 wählen...",
            ["SectionTools"] = "EXTERNE TOOLS (GESPEICHERT IN APPDATA)",
            ["ToolsHint"] = "Leer lassen für automatische Suche über PATH",
            ["Convert"] = "Konvertieren",
            ["Converting"] = "Konvertiere...",
            ["OpenOutputFolder"] = "Ausgabeordner öffnen",
            ["PlayInVsid"] = "In vsid abspielen",
            ["LogPlaceholder"] = "Konvertierungsausgabe und Diagnose erscheinen hier...",
            ["AutoStyleName"] = "Auto (Beste Übereinstimmung)",
            ["AutoStyleDesc"] = "Bewertet alle registrierten Stile anhand des MIDIs und wählt den passendsten.",
            ["LanguageLabel"] = "Sprache",
        };

        LoadExternalLocales();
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
