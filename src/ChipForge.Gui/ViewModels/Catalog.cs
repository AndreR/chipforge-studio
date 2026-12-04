using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ChipForge.Gui.ViewModels;

/// <summary>Static catalogs shared by several views (GM program names, palettes, option lists).</summary>
public static class Catalog
{
    public static readonly string[] GmNames =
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

    /// <summary>Accompaniment role ids understood by the core (order = combo order).</summary>
    public static readonly string[] AccompRoles = ["bordun", "organum", "discantus", "arpeggio", "bass", "percussion"];

    /// <summary>Trace / track palette (equal luminance, triplets per SID chip). Mirrors Trace1..9 tokens.</summary>
    public static readonly Color[] TraceColors =
    [
        Color.Parse("#3DD6C6"), Color.Parse("#FF7A90"), Color.Parse("#B6E35A"),
        Color.Parse("#8F8CFF"), Color.Parse("#FFB25B"), Color.Parse("#5CC8FF"),
        Color.Parse("#F07CE8"), Color.Parse("#7BE0A0"), Color.Parse("#FFD866"),
    ];

    private static readonly IBrush[] TraceBrushes = TraceColors.Select(c => (IBrush)new ImmutableSolidColorBrush(c)).ToArray();

    public static Color TraceColor(int index) => TraceColors[((index % TraceColors.Length) + TraceColors.Length) % TraceColors.Length];
    public static IBrush TraceBrush(int index) => TraceBrushes[((index % TraceBrushes.Length) + TraceBrushes.Length) % TraceBrushes.Length];

    public static IBrush RoleBrush(string roleId) => roleId switch
    {
        "bass" => TraceBrush(2),
        "percussion" => TraceBrush(4),
        "discantus" => TraceBrush(3),
        "arpeggio" => TraceBrush(6),
        "organum" => TraceBrush(5),
        _ => TraceBrush(0),
    };

    public static List<string> GmItemsWithAuto(int defaultProg)
    {
        string defName = defaultProg >= 0 && defaultProg < GmNames.Length ? GmNames[defaultProg] : $"{defaultProg:D3}";
        var list = new List<string>(129) { $"Auto ({defName})" };
        list.AddRange(GmNames);
        return list;
    }

    public static string GmShortName(int prog) =>
        prog >= 0 && prog < GmNames.Length && GmNames[prog].Length > 4 ? GmNames[prog][4..] : $"P{prog}";

    public static string NoteName(int midi)
    {
        string[] names = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
        int p = Math.Clamp(midi, 0, 127);
        return $"{names[p % 12]}{p / 12 - 1}";
    }

    public static string OctaveLabel(int shift) => shift switch
    {
        0 => "±0 Oct",
        > 0 => $"+{shift} Oct",
        _ => $"−{-shift} Oct",
    };
}
