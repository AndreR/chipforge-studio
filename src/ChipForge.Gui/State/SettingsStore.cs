using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ChipForge.Gui.State;

/// <summary>Persisted GUI settings (format kept backwards compatible with the pre-redesign settings.json).</summary>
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
    public int? ViceStereoModeIndex { get; set; }
    public int? ReverbIndex { get; set; }
    public int? AudibilityIndex { get; set; }
    public bool? Layering { get; set; }
    public bool? NoMasterVol { get; set; }
    public bool? Score { get; set; }
    public string? ActivePreset { get; set; }

    // UI layout state (new in the workstation redesign)
    public int? Workspace { get; set; }
    public bool? ConsoleOpen { get; set; }
    public double? ConsoleHeight { get; set; }
    public bool? MonitorOpen { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool? WindowMaximized { get; set; }
    public List<string>? RecentFiles { get; set; }
}

/// <summary>Loads/saves <see cref="GuiToolSettings"/> and maps them onto a <see cref="ProjectSession"/>.</summary>
internal static class SettingsStore
{
    private static string SettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ChipForge",
        "settings.json");

    public static GuiToolSettings? Load()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return null;
            return JsonSerializer.Deserialize<GuiToolSettings>(File.ReadAllText(SettingsFilePath));
        }
        catch
        {
            return null; // ignore malformed settings
        }
    }

    public static void Save(GuiToolSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(SettingsFilePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // best effort
        }
    }

    public static void ApplyTo(GuiToolSettings s, ProjectSession p)
    {
        p.Batch(() =>
        {
            p.Gt2RelocPath = s.Gt2RelocPath ?? "";
            p.Zx02Path = s.Zx02Path ?? "";
            p.VsidPath = s.VsidPath ?? "";
            p.Gt2ExePath = s.Gt2ExePath ?? "";
            p.Ultimate64Host = s.Ultimate64Host ?? "";
            p.SoundFontPath = s.SoundFontPath ?? "";
            if (s.SidModelIndex is >= 0 and <= 1) p.Sid1ModelIndex = s.SidModelIndex.Value;
            if (s.NumSidsIndex is >= 0 and <= 2) p.NumSidsIndex = s.NumSidsIndex.Value;
            if (s.Sid2ModelIndex is >= 0 and <= 1) p.Sid2ModelIndex = s.Sid2ModelIndex.Value;
            if (s.Sid3ModelIndex is >= 0 and <= 1) p.Sid3ModelIndex = s.Sid3ModelIndex.Value;
            if (s.Sid2Address is not null) p.Sid2Address = s.Sid2Address;
            if (s.Multispeed is int ms) p.Multispeed = Math.Clamp(ms, 0, 16);
            if (s.VideoStandardIndex is >= 0 and <= 1) p.VideoStandardIndex = s.VideoStandardIndex.Value;
            if (s.Autotune is bool at) p.Autotune = at;
            if (s.Brightness is double br) p.Brightness = Math.Clamp(br, -1.0, 1.0);
            if (s.FilterRoutingIndex is >= 0 and <= 2) p.FilterRoutingIndex = s.FilterRoutingIndex.Value;
            if (s.AccompanyModeIndex is >= 0 and <= 2) p.AccompanyModeIndex = s.AccompanyModeIndex.Value;
            p.SelectAccompanyStyleById(s.AccompanyStyleId);
            if (s.VoiceAllocIndex is >= 0 and <= 2) p.VoiceAllocIndex = s.VoiceAllocIndex.Value;
            if (s.StereoStageIndex is >= 0 and <= 1) p.StereoStageIndex = s.StereoStageIndex.Value;
            if (s.ViceStereoModeIndex is >= 0 and <= 2) p.ViceStereoModeIndex = s.ViceStereoModeIndex.Value;
            if (s.ReverbIndex is >= 0 and <= 2) p.ReverbIndex = s.ReverbIndex.Value;
            if (s.AudibilityIndex is >= 0 and <= 1) p.AudibilityIndex = s.AudibilityIndex.Value;
            if (s.Layering is bool l) p.Layering = l;
            if (s.NoMasterVol is bool nmv) p.NoMasterVol = nmv;
            if (s.Score is bool sc) p.Score = sc;
            p.ActivePresetKey = s.ActivePreset;
        });
    }

    public static void CaptureFrom(ProjectSession p, GuiToolSettings s)
    {
        s.Gt2RelocPath = ProjectSession.NullIfBlank(p.Gt2RelocPath);
        s.Zx02Path = ProjectSession.NullIfBlank(p.Zx02Path);
        s.VsidPath = ProjectSession.NullIfBlank(p.VsidPath);
        s.Gt2ExePath = ProjectSession.NullIfBlank(p.Gt2ExePath);
        s.Ultimate64Host = ProjectSession.NullIfBlank(p.Ultimate64Host);
        s.Language = Loc.Instance.CurrentLanguage;
        s.SoundFontPath = ProjectSession.NullIfBlank(p.SoundFontPath);
        s.SidModelIndex = p.Sid1ModelIndex;
        s.NumSidsIndex = p.NumSidsIndex;
        s.Sid2ModelIndex = p.Sid2ModelIndex;
        s.Sid3ModelIndex = p.Sid3ModelIndex;
        s.Sid2Address = ProjectSession.NullIfBlank(p.Sid2Address);
        s.Multispeed = p.Multispeed;
        s.VideoStandardIndex = p.VideoStandardIndex;
        s.Autotune = p.Autotune;
        s.Brightness = Math.Round(p.Brightness, 2);
        s.FilterRoutingIndex = p.FilterRoutingIndex;
        s.AccompanyModeIndex = p.AccompanyModeIndex;
        s.AccompanyStyleId = p.AccompanyStyleId;
        s.VoiceAllocIndex = p.VoiceAllocIndex;
        s.StereoStageIndex = p.StereoStageIndex;
        s.ViceStereoModeIndex = p.ViceStereoModeIndex;
        s.ReverbIndex = p.ReverbIndex;
        s.AudibilityIndex = p.AudibilityIndex;
        s.Layering = p.Layering;
        s.NoMasterVol = p.NoMasterVol;
        s.Score = p.Score;
        s.ActivePreset = p.ActivePresetKey;
    }
}
