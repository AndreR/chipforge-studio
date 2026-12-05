using System;
using System.Collections.Generic;
using System.Linq;
using ChipForge.Gui.ViewModels;

namespace ChipForge.Gui.Shell;

public sealed record HelpRow(string Key, string Description);

public sealed record HelpSection(string Heading, string Body, IReadOnlyList<HelpRow>? Rows = null);

public sealed record HelpArticle(
    string Id,
    string Title,
    string Subtitle,
    Workspace? RelatedWorkspace,
    IReadOnlyList<HelpSection> Sections);

/// <summary>Bilingual (DE / EN) offline manual &amp; reference catalog for ChipForge Studio.</summary>
public static class HelpCatalog
{
    public static IReadOnlyList<HelpArticle> GetArticles(string language)
    {
        bool de = !string.Equals(language, "en", StringComparison.OrdinalIgnoreCase);
        return de ? BuildGerman() : BuildEnglish();
    }

    public static int FindDefaultIndexForWorkspace(IReadOnlyList<HelpArticle> articles, Workspace ws)
    {
        for (int i = 0; i < articles.Count; i++)
            if (articles[i].RelatedWorkspace == ws)
                return i;
        return 0;
    }

    private static IReadOnlyList<HelpArticle> BuildGerman() =>
    [
        new(
            "quickstart",
            "Schnellstart",
            "MIDI oder .sng laden, konvertieren und exportieren",
            Workspace.Project,
            [
                new("1. Datei öffnen",
                    "Eine .mid-, .sng-, .chipforge.json- oder .sidfont-Datei per Drag & Drop ins Fenster ziehen oder oben links im Dateimenü öffnen (Strg+O für MIDI, '.sng öffnen' für GoatTracker-2-Songs, 'Zuletzt geöffnet' für letzte Dateien)."),
                new("2. Konvertieren & Probehören",
                    "F5 (oder 'Konvertieren') startet die Konvertierung. In der Transportleiste unten lässt sich zwischen MIDI und reSIDfp-SID-Wiedergabe umschalten, ein A/B-Loop setzen und jede Stimme V1–V9 einzeln stumm- oder soloschalten."),
                new("3. Exportieren & Streamen",
                    "Das Export-Menü oben rechts schreibt C64-PRG (.prg), .sid, .sng (GTS5), Stereo-WAV, Einzelspur-WAV-Stems oder MP4-Oszilloskop-Videos. Mit einem Ultimate 64 im Netzwerk wird der Song direkt über die U64-Funktion gestreamt."),
            ]),
        new(
            "hardware",
            "Hardware & Multi-SID",
            "1/2/3-SID, 6581 vs. 8580, Multispeed & RAM-Budget",
            null,
            [
                new("SID-Chips & Adressen",
                    "Unterstützt werden 1-SID ($D400, 3 Stimmen), 2-SID ($D400/$D420, 6 Stimmen) und 3-SID ($D400/$D420/$D440, 9 Stimmen). Jeder Chip ist einzeln als MOS 8580 (linearer Filter) oder MOS 6581 (nichtlinearer Filter) wählbar."),
                new("TV-Norm & Multispeed",
                    "PAL läuft mit 50 Hz, NTSC mit 60 Hz. Multispeed (2× = 100 Hz, 4× = 200 Hz) erhöht die zeitliche Auflösung für Arpeggios und Hüllkurven, verbraucht auf dem C64 aber entsprechend mehr Rasterzeilen pro Frame."),
                new("VICE Stereo & RAM-Budget",
                    "Bei Multi-SID verteilt 'VICE Stereo' die Chips im Panorama (L / R / C). 'Max. RAM (Bytes)' im Projekt-Tab begrenzt die Größe des relozierten C64-Players (z. B. 5120 Bytes)."),
            ]),
        new(
            "timeline",
            "Arrangement & Timeline",
            "Strophen, Begleitstimmen, Piano Roll & Automation",
            Workspace.Timeline,
            [
                new("Strophen & Begleitung (Arrange-Tab)",
                    "Teilt den Song in Strophen (Intro, Kammer, Tutti, Interlude) und ergänzt Begleitstimmen (Bordun, Discantus, Bass, Percussion) mit eigener Oktave, Dynamik, Aktivität und SID-Instrument."),
                new("Timeline & Piano Roll",
                    "Linksklick auf einen Takt setzt lokale Overrides (Instrument, Oktave, Dynamik, Ornament, Panning). Rechtsklick schaltet Takte stumm, Shift+Klick markiert Bereiche, Doppelklick springt ins Pattern."),
                new("Roll-Edit & Automation",
                    "Im Modus 'Roll-Edit' werden Noten direkt in Tonhöhe und Länge gezogen. Über 'Automation' lassen sich Filter-Cutoff- und Dynamik-Kurven unter der Piano Roll bearbeiten."),
            ]),
        new(
            "tracker",
            "SID Tracker",
            "3/6/9-Kanal Pattern-Editor, Block-Edits, Drums & MIDI-In",
            Workspace.Tracker,
            [
                new("Ansichtsmodi & Hardware-Budget",
                    "Wechsle zwischen 'Patterns', 'Einzel' (Fokus auf ein Pattern) und 'Song-Fluss'. Der Budget-Streifen zeigt live Song-RAM, Pattern-Deduplizierung, Tabellen-Füllstand (WT/PT/FT) und die geschätzte C64-Rasterlast."),
                new("Edit-Modus & Live-Einspielen",
                    "Aktiviere '● Edit' (oder drücke Space), um Noten direkt per PC-Tastatur oder über ein angeschlossenes USB-MIDI-Keyboard ('MIDI-In') einzuspielen. 'Poly' verteilt Akkorde automatisch über freie Stimmen; 'Capture' holt gerade gespielte Noten nachträglich ins Pattern."),
                new("Block-Bearbeitung & Werkzeuge",
                    "Markiere Bereiche mit Shift+Pfeilen oder Maus-Drag:",
                    [
                        new("Strg+C / X / V / I", "Kopieren, Ausschneiden, Einfügen, Misch-Einfügen"),
                        new("Alt+↑ / Alt+↓", "Markierten Block um ±1 Halbton transponieren"),
                        new("Umschalt+Alt+↑ / ↓", "Markierten Block um ±1 Oktave transponieren"),
                        new("Strg+K / Strg+H", "Command Palette / Suchen & Ersetzen öffnen"),
                        new("Drums / Akkord", "16-Step C64 Drum-Sequencer & Akkord-Spur"),
                    ]),
            ]),
        new(
            "gt2fx",
            "GT2 FX-Referenz",
            "Alle GoatTracker-2-Kommandos (0xy–Fxy) im Überblick",
            null,
            [
                new("Effekt-Kommandos in der FX-Spalte",
                    "Jede Tracker-Zelle kann einen 3-stelligen Hex-Befehl (Kommando + 2-stelliger Parameter) tragen:",
                    [
                        new("000", "Kein Effekt (leer)"),
                        new("1xy", "Portamento hoch (Speedtable-Index xy)"),
                        new("2xy", "Portamento runter (Speedtable-Index xy)"),
                        new("3xy", "Tone Portamento zur Zielnote (Speedtable xy)"),
                        new("4xy", "Vibrato (Speedtable-Index xy)"),
                        new("5xy", "Attack/Decay (AD) überschreiben (x=A, y=D)"),
                        new("6xy", "Sustain/Release (SR) überschreiben (x=S, y=R)"),
                        new("7xy", "Wavetable-Zeiger ab Position xy setzen"),
                        new("8xy", "Pulsetable-Zeiger ab Position xy setzen"),
                        new("9xy", "Filtertable-Zeiger ab Position xy setzen"),
                        new("Axy", "Filter-Routing & Resonanz setzen"),
                        new("Bxy", "Filter-Cutoff direkt setzen ($00–$FF)"),
                        new("Dxy", "Globale Master-Lautstärke ($00–$0F)"),
                        new("Exy", "Funktempo aus Speedtable xy (abwechselnd L/R)"),
                        new("F02–F7F", "Globales Song-Tempo in Ticks pro Zeile"),
                        new("F80–FFF", "Kanal-lokales Tempo (F80 = lokales Funktempo)"),
                    ]),
            ]),
        new(
            "synth",
            "Synth-Editor & SID",
            "ADSR-Zeiten, Wellenformen, Filter, Wavetable & SF2-Autotune",
            Workspace.Synth,
            [
                new("ADSR & Wellenformen",
                    "Ziehe die Knoten der ADSR-Hüllkurve direkt mit der Maus oder nutze die Regler. Im Wavetable-Sequencer kombinierst du Dreieck (TRI $11), Sägezahn (SAW $21), Puls (PUL $41) und Rauschen (NOI $81) inklusive Arpeggio-Halbtonschritten."),
                new("SID Hardware-ADSR-Zeiten (PAL)",
                    "Die 16 Stufen ($0–$F) entsprechen festen Hardware-Zeiten des SID-Chips:",
                    [
                        new("Attack $0–$7", "2ms · 8ms · 16ms · 24ms · 38ms · 56ms · 68ms · 80ms"),
                        new("Attack $8–$F", "100ms · 250ms · 500ms · 800ms · 1s · 3s · 5s · 8s"),
                        new("Decay/Rel $0–$7", "6ms · 24ms · 48ms · 72ms · 114ms · 168ms · 204ms · 240ms"),
                        new("Decay/Rel $8–$F", "300ms · 750ms · 1.5s · 2.4s · 3s · 9s · 15s · 24s"),
                    ]),
                new("Song-Autotune (SF2 Match)",
                    "Wähle ein SoundFont (.sf2) und lasse die Rust/CUDA-DSP-Engine alle Instrumente automatisch klanglich an das SF2-Vorbild anpassen."),
            ]),
        new(
            "sidfont",
            "SidFont Visualizer & Forge",
            ".sidfont-Bänke, Speed-A/B, Spektrogramme & Backport",
            Workspace.SidFont,
            [
                new("Packs stapeln, Drag & Drop & Combo-Gruppe",
                    "Öffne eine .sidfont-Datei oder ziehe sie ins Fenster. Mit '+ Pack stapeln' überlagerst du mehrere Bänke (z. B. Default_GM 1×/2× + Medieval_Classics + HVSC_Classics + User) und sortierst sie in der klappbaren Pack-Leiste per Drag & Drop oder ↑/↓. Einträge mit 🔒 (user_locked) sind geschützt; Kombiinstrumente erscheinen in der eigenen Gruppe 'Combo'."),
                new("Speed-A/B (1× / 2× / 4×) & 8 Pareto-Tiers",
                    "Sind für ein Instrument mehrere Geschwindigkeiten geladen, erscheinen die Speed-A/B-Buttons (1×, 2×, 4×) samt Tooltip-Loss; ein Klick auf '⇄' spielt alle Varianten nacheinander (mit Phosphor-Grün-Anzeige) direkt durch die Oszilloskope. Jede Zelle zeigt alle 8 Tiers von 'Minimal' bis 'Cross-SID 3V' inkl. Fallback-Hinweis."),
                new("Detail-Modus, SF2 ↔ SID A/B & Forge-Backport",
                    "Im '🔍 Detail-Modus' werden 128×96 ERB-Spektrogramme (SF2 Ref, Live SID, RdBu_r Diff — ohne GM-Referenz nur Live SID), 24-Band-Profil und Registertabellen angezeigt. In Forge hält die Multispeed-Kopplung bestehende Ziel-Archive konsistent; 'Cascade Sync' (1× → 2×/4×) und 'Backport' (4×/2× → 2×/1× mit SF2-Neubewertung) gleichen Speed-Bänke nach dem Better-Wins-Prinzip ab."),
            ]),
        new(
            "shortcuts",
            "Tastenkürzel",
            "Alle globalen und modulbezogenen Shortcuts",
            null,
            [
                new("Globale Shortcuts",
                    "Funktionieren in jedem Arbeitsbereich:",
                    [
                        new("F1", "Dieses Hilfe-Handbuch öffnen"),
                        new("F5", "Song konvertieren (.sng / .sid)"),
                        new("F11", "Vollbild-Oszilloskop-Bühne ein-/ausschalten"),
                        new("Esc", "Vollbild-Bühne / laufende Konvertierung beenden"),
                        new("Strg+O", "MIDI-Datei öffnen"),
                        new("Strg+Umschalt+O", "Projekt (.chipforge.json) laden"),
                        new("Strg+S", "Projekt (.chipforge.json) speichern"),
                        new("Strg+Leertaste", "Wiedergabe starten / pausieren"),
                        new("Strg+1 .. 8", "Schnellwechsel zwischen Workspaces"),
                        new("Strg+~", "Diagnose-Konsole ein-/ausblenden"),
                    ]),
            ]),
    ];

    private static IReadOnlyList<HelpArticle> BuildEnglish() =>
    [
        new(
            "quickstart",
            "Quick Start",
            "From MIDI or .sng to C64 SID in 3 steps",
            Workspace.Project,
            [
                new("1. Open or Drop a File",
                    "Drag & drop any .mid, .sng, .chipforge.json, or .sidfont file onto the window, or use the top-left file menu (Ctrl+O for MIDI, 'Open .sng' for GoatTracker 2 songs, 'Recent Files' for quick reopen)."),
                new("2. Convert & Audition",
                    "Press F5 (or click Convert) to run the conversion pipeline. Use the transport bar at the bottom to toggle between original MIDI and live reSIDfp SID emulation, set A/B loops, or solo/mute voices V1–V9."),
                new("3. Export & Stream",
                    "Use the top-right Export menu to save C64 .prg, .sid, .sng (GTS5), stereo WAV, per-voice WAV stems, or an oscilloscope MP4 video. Stream directly to an Ultimate 64 via 1-click U64 streaming."),
            ]),
        new(
            "hardware",
            "Hardware & Multi-SID",
            "1/2/3-SID, 6581 vs. 8580, Multispeed & C64 RAM Budget",
            null,
            [
                new("SID Chips & Addressing",
                    "ChipForge Studio supports 1-SID ($D400, 3 voices), 2-SID ($D400/$D420, 6 voices), and 3-SID ($D400/$D420/$D440, 9 voices). Each chip can be configured individually as MOS 8580 or MOS 6581."),
                new("Video Standard & Multispeed",
                    "PAL runs at 50 Hz, NTSC at 60 Hz. Multispeed (2× = 100 Hz, 4× = 200 Hz) increases envelope and arpeggio precision at the cost of higher C64 rasterline usage."),
                new("VICE Stereo & RAM Budget",
                    "On Multi-SID setups, VICE Stereo spreads chips across L / R / C. Set 'Max. RAM (Bytes)' in Project view to constrain final relocated player size."),
            ]),
        new(
            "timeline",
            "Arrangement & Timeline",
            "Strophes, Accompaniment, Piano Roll & Automation",
            Workspace.Timeline,
            [
                new("Strophes & Accompaniment",
                    "Structure your song into strophes (Intro, Chamber, Tutti, Interlude) and add generated accompaniment voices (drone, discantus, bass, percussion) with per-strophe octave, dynamics, and SID instrument."),
                new("Timeline & Piano Roll",
                    "Click bars in the playlist to set per-bar overrides. Right-click mutes bars, Shift+Click selects ranges, and double-click focuses directly into the pattern."),
                new("Roll-Edit & Automation",
                    "Enable 'Roll-Edit' to drag notes in pitch or duration. Toggle 'Automation' to draw filter cutoff and dynamics curves directly beneath the Piano Roll."),
            ]),
        new(
            "tracker",
            "SID Tracker",
            "3/6/9-channel pattern editor, block edits, drums & MIDI-In",
            Workspace.Tracker,
            [
                new("View Modes & Hardware Budget",
                    "Switch between Patterns, Single Pattern, and Song Flow. The budget strip displays live Song RAM, pattern deduplication, WT/PT/FT table usage, and estimated C64 rasterlines."),
                new("Edit Mode & Live Input",
                    "Enable '● Edit' to enter notes via PC keyboard or USB MIDI-In. 'Poly' spreads chords across free voices; 'Capture' recovers recently played notes into the pattern."),
                new("Block Editing & Tools",
                    "Select blocks with Shift+Arrows or mouse drag:",
                    [
                        new("Ctrl+C / X / V / I", "Copy, Cut, Paste, Mix-Paste"),
                        new("Alt+Up / Alt+Down", "Transpose selection by ±1 semitone"),
                        new("Shift+Alt+Up / Down", "Transpose selection by ±1 octave"),
                        new("Ctrl+K / Ctrl+H", "Open Command Palette / Find & Replace"),
                        new("Drums / Chords", "16-step C64 Drum Sequencer & Chord Track"),
                    ]),
            ]),
        new(
            "gt2fx",
            "GT2 FX Reference",
            "Complete GoatTracker 2 command reference (0xy–Fxy)",
            null,
            [
                new("FX Column Commands",
                    "Every tracker cell supports a 3-hex-digit command (cmd + 2-digit argument):",
                    [
                        new("000", "No effect"),
                        new("1xy", "Portamento up (speedtable index xy)"),
                        new("2xy", "Portamento down (speedtable index xy)"),
                        new("3xy", "Tone portamento to target note (speedtable xy)"),
                        new("4xy", "Vibrato (speedtable index xy)"),
                        new("5xy", "Override Attack/Decay (AD)"),
                        new("6xy", "Override Sustain/Release (SR)"),
                        new("7xy", "Set Wavetable pointer to xy"),
                        new("8xy", "Set Pulsetable pointer to xy"),
                        new("9xy", "Set Filtertable pointer to xy"),
                        new("Axy", "Set Filter routing & resonance"),
                        new("Bxy", "Set Filter cutoff ($00–$FF)"),
                        new("Dxy", "Global Master Volume ($00–$0F)"),
                        new("Exy", "Funktempo from Speedtable xy (alternating L/R)"),
                        new("F02–F7F", "Global song tempo in ticks per row"),
                        new("F80–FFF", "Channel-local tempo (F80 = local funktempo)"),
                    ]),
            ]),
        new(
            "synth",
            "Synth Editor & SID",
            "ADSR timings, waveforms, filter, wavetable & SF2 Autotune",
            Workspace.Synth,
            [
                new("ADSR & Waveforms",
                    "Drag ADSR envelope nodes directly or adjust rotary knobs. Combine Triangle ($11), Sawtooth ($21), Pulse ($41), and Noise ($81) with arpeggio steps in the Wavetable Sequencer."),
                new("SID Hardware ADSR Timings (PAL)",
                    "The 16 steps ($0–$F) map to fixed SID hardware timings:",
                    [
                        new("Attack $0–$7", "2ms · 8ms · 16ms · 24ms · 38ms · 56ms · 68ms · 80ms"),
                        new("Attack $8–$F", "100ms · 250ms · 500ms · 800ms · 1s · 3s · 5s · 8s"),
                        new("Decay/Rel $0–$7", "6ms · 24ms · 48ms · 72ms · 114ms · 168ms · 204ms · 240ms"),
                        new("Decay/Rel $8–$F", "300ms · 750ms · 1.5s · 2.4s · 3s · 9s · 15s · 24s"),
                    ]),
                new("Song Autotune (SF2 Match)",
                    "Select a SoundFont (.sf2) and let the Rust/CUDA DSP engine optimize SID instruments to match the reference timbre."),
            ]),
        new(
            "sidfont",
            "SidFont Visualizer & Forge",
            ".sidfont banks, Speed A/B, spectrograms & Backport",
            Workspace.SidFont,
            [
                new("Pack Stacking, Drag & Drop & Combo Group",
                    "Open or drop a .sidfont archive. Use '+ Stack Pack' to layer multiple banks (e.g. Default_GM 1x/2x + Medieval_Classics + HVSC_Classics + User) and reorder them via Drag & Drop or ↑/↓ in the collapsible pack bar. Entries marked 🔒 (user_locked) are protected; dual/combo instruments are grouped under 'Combo'."),
                new("Speed A/B (1× / 2× / 4×) & 8 Pareto Tiers",
                    "When multiple speeds are loaded for an instrument, Speed A/B buttons (1×, 2×, 4×) appear with per-variant loss tooltips; clicking '⇄' plays all speeds back-to-back through the live oscilloscopes. Each cell displays all 8 tiers from Minimal to Cross-SID 3V including inherited fallback hints."),
                new("Detail View, SF2 ↔ SID A/B & Forge Backport",
                    "Toggle '🔍 Detail View' for 128×96 ERB spectrograms (SF2 Ref, Live SID, RdBu_r Diff — Live SID only when no GM ref exists), 24-band spectral profile, and register tables. In Forge, existing target archives lock Multispeed automatically; 'Cascade Sync' (1× → 2×/4×) and 'Backport' (4×/2× → 2×/1× with SF2 re-evaluation) sync packs under Better-Wins rules."),
            ]),
        new(
            "shortcuts",
            "Keyboard Shortcuts",
            "Global and workspace keyboard shortcuts",
            null,
            [
                new("Global Shortcuts",
                    "Available from any workspace:",
                    [
                        new("F1", "Open this Help Manual"),
                        new("F5", "Convert song (.sng / .sid)"),
                        new("F11", "Toggle Fullscreen Oscilloscope Stage"),
                        new("Esc", "Exit Oscilloscope Stage / cancel conversion"),
                        new("Ctrl+O", "Open MIDI file"),
                        new("Ctrl+Shift+O", "Load project (.chipforge.json)"),
                        new("Ctrl+S", "Save project (.chipforge.json)"),
                        new("Ctrl+Space", "Play / Pause preview"),
                        new("Ctrl+1 .. 8", "Switch workspaces"),
                        new("Ctrl+~", "Toggle diagnostic console"),
                    ]),
            ]),
    ];
}
