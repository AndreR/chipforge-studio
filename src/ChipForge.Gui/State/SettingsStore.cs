using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ChipForge.Core;

namespace ChipForge.Gui.State;

/// <summary>Persisted GUI settings.</summary>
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
    public string? SidModel { get; set; }
    public int? NumSids { get; set; }
    public string? Sid2Model { get; set; }
    public string? Sid3Model { get; set; }
    public int? Multispeed { get; set; }
    public string? VideoStandard { get; set; }
    public bool? Autotune { get; set; }
    public double? Brightness { get; set; }
    public string? FilterRouting { get; set; }
    public string? AccompanyMode { get; set; }
    public string? AccompanyStyleId { get; set; }
    public string? VoiceAlloc { get; set; }
    public string? ArpeggioPolicy { get; set; }
    public bool? NormalizeLufs { get; set; }
    public string? StereoStage { get; set; }
    public string? ViceStereoMode { get; set; }
    public string? Reverb { get; set; }
    public string? Audibility { get; set; }
    public bool? Layering { get; set; }
    public bool? NoMasterVol { get; set; }
    public bool? FidelityReport { get; set; }
    public string? ActivePreset { get; set; }

    // UI layout state
    public string? Workspace { get; set; }
    public bool? ConsoleOpen { get; set; }
    public double? ConsoleHeight { get; set; }
    public bool? MonitorOpen { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool? WindowMaximized { get; set; }
    public List<string>? RecentFiles { get; set; }
    public bool? UseSidFont { get; set; }
    public List<string>? SidFontPaths { get; set; }
    public List<string>? CollapsedSidFontCategories { get; set; }
    public bool? StageHud { get; set; }
    public bool? StageGlow { get; set; }
    public bool? StageVfdMode { get; set; }
    public bool? StageChipBus { get; set; }
    public bool? StageRoll { get; set; }
    public bool? StageSpectrum { get; set; }
    public bool? StageSwapSid23 { get; set; }
    public bool? StageVfdLocalizeFilters { get; set; }
    public bool? StageRegs { get; set; }
    public bool? AutoCheckUpdates { get; set; }
    public bool? AutoCreateBlankSongOnLaunch { get; set; }
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }
    public ForgeToolSettings? Forge { get; set; }
}

internal sealed class ForgeToolSettings
{
    public string? Sf2Path { get; set; }
    public string? OutputPath { get; set; }
    public string? Effort { get; set; }
    public int? Restarts { get; set; }
    public int? MaxRestarts { get; set; }
    public int? Workers { get; set; }
    public string? SelectedWorkerChoice { get; set; }
    public bool? DetectMelodicGhostHits { get; set; }
    public string? Chip { get; set; }
    public int? Multispeed { get; set; }
    public bool? CrossSid { get; set; }
    public bool? SameChipMultiVoice { get; set; }
    public bool? Compact { get; set; }
    public bool? AutoPauseOnPlayback { get; set; }
    public bool? IncludeMelodic { get; set; }
    public bool? IncludeDrums { get; set; }
    public bool? RegLow { get; set; }
    public bool? RegMid { get; set; }
    public bool? RegHigh { get; set; }
    public bool? DurShort { get; set; }
    public bool? DurLong { get; set; }
    public bool? DurSustained { get; set; }
    public bool? VelSoft { get; set; }
    public bool? VelMid { get; set; }
    public bool? VelHard { get; set; }
    public bool? IncludeLegato { get; set; }
    public string? ImproveAboveText { get; set; }
    public string? TargetLossText { get; set; }
    public string? ProgramFilterText { get; set; }
}

/// <summary>Loads/saves <see cref="GuiToolSettings"/> and maps them onto a <see cref="ProjectSession"/>.</summary>
internal static class SettingsStore
{
    private static string SettingsFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ChipForge",
        "settings.json");

    private static readonly object s_ioLock = new();

    public static GuiToolSettings? Load()
    {
        lock (s_ioLock)
        {
            try
            {
                if (!File.Exists(SettingsFilePath))
                    return null;
                return JsonSerializer.Deserialize<GuiToolSettings>(File.ReadAllText(SettingsFilePath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                Debug.WriteLine($"[SettingsStore] Failed to load settings from '{SettingsFilePath}': {ex.Message}");
                return null;
            }
        }
    }

    public static void Save(GuiToolSettings settings)
    {
        lock (s_ioLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(SettingsFilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
                string tmpPath = SettingsFilePath + ".tmp";
                File.WriteAllText(tmpPath, json);
                File.Move(tmpPath, SettingsFilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or JsonException)
            {
                Debug.WriteLine($"[SettingsStore] Failed to save settings to '{SettingsFilePath}': {ex.Message}");
            }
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
            if (!string.IsNullOrWhiteSpace(s.SidModel)) p.Sid1ModelIndex = ChipModelToIndex(s.SidModel);
            if (s.NumSids is >= 1 and <= 3) p.NumSidsIndex = s.NumSids.Value - 1;
            if (!string.IsNullOrWhiteSpace(s.Sid2Model)) p.Sid2ModelIndex = ChipModelToIndex(s.Sid2Model);
            if (!string.IsNullOrWhiteSpace(s.Sid3Model)) p.Sid3ModelIndex = ChipModelToIndex(s.Sid3Model);
            if (s.Multispeed is int ms) p.Multispeed = Math.Clamp(ms, 0, 16);
            if (!string.IsNullOrWhiteSpace(s.VideoStandard))
                p.VideoStandardIndex = string.Equals(s.VideoStandard.Trim(), "ntsc", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            if (s.Autotune is bool at) p.Autotune = at;
            if (s.Brightness is double br) p.Brightness = Math.Clamp(br, -1.0, 1.0);
            if (!string.IsNullOrWhiteSpace(s.FilterRouting))
                p.FilterRoutingIndex = (int)OptionEnumExtensions.ParseFilterRoutingMode(s.FilterRouting);
            if (!string.IsNullOrWhiteSpace(s.AccompanyMode))
                p.AccompanyModeIndex = s.AccompanyMode.Trim().ToLowerInvariant() switch { "on" => 1, "off" => 2, _ => 0 };
            p.SelectAccompanyStyleById(s.AccompanyStyleId);
            if (!string.IsNullOrWhiteSpace(s.VoiceAlloc))
                p.VoiceAllocIndex = OptionEnumExtensions.ParseVoiceAllocationMode(s.VoiceAlloc) switch
                {
                    VoiceAllocationMode.Fixed => 1,
                    VoiceAllocationMode.Poly => 2,
                    _ => 0,
                };
            if (!string.IsNullOrWhiteSpace(s.ArpeggioPolicy))
            {
                try { p.ArpeggioPolicyIndex = (int)OptionEnumExtensions.ParseArpeggioPolicy(s.ArpeggioPolicy); }
                catch (ArgumentException) { p.ArpeggioPolicyIndex = 0; }
            }
            if (s.NormalizeLufs is bool nl)
                p.NormalizeLufs = nl;
            if (!string.IsNullOrWhiteSpace(s.StereoStage))
                p.StereoStageIndex = OptionEnumExtensions.ParseStereoStageMode(s.StereoStage) == StereoStageMode.Spectral ? 1 : 0;
            if (!string.IsNullOrWhiteSpace(s.ViceStereoMode))
                p.ViceStereoModeIndex = s.ViceStereoMode.Trim().ToLowerInvariant() switch { "stereo" => 1, "headphone" => 2, _ => 0 };
            if (!string.IsNullOrWhiteSpace(s.Reverb))
                p.ReverbIndex = s.Reverb.Trim().ToLowerInvariant() switch { "on" => 1, "off" => 2, _ => 0 };
            if (!string.IsNullOrWhiteSpace(s.Audibility))
                p.AudibilityIndex = OptionEnumExtensions.ParseAudibilityMode(s.Audibility) == AudibilityMode.Relaxed ? 1 : 0;
            if (s.Layering is bool l) p.Layering = l;
            if (s.NoMasterVol is bool nmv) p.NoMasterVol = nmv;
            if (s.FidelityReport is bool fr) p.FidelityReport = fr;
            if (s.UseSidFont is bool usf) p.UseSidFont = usf;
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
        s.SidModel = ChipModelFromIndex(p.Sid1ModelIndex);
        s.NumSids = p.NumSids;
        s.Sid2Model = ChipModelFromIndex(p.Sid2ModelIndex);
        s.Sid3Model = ChipModelFromIndex(p.Sid3ModelIndex);
        s.Multispeed = p.Multispeed;
        s.VideoStandard = p.VideoStandardIndex == 1 ? "ntsc" : "pal";
        s.Autotune = p.Autotune;
        s.Brightness = Math.Round(p.Brightness, 2);
        s.FilterRouting = ((FilterRoutingMode)Math.Clamp(p.FilterRoutingIndex, 0, 2)).ToCliString();
        s.AccompanyMode = p.AccompanyModeIndex switch { 1 => "on", 2 => "off", _ => "auto" };
        s.AccompanyStyleId = p.AccompanyStyleId;
        s.VoiceAlloc = (p.VoiceAllocIndex switch
        {
            1 => VoiceAllocationMode.Fixed,
            2 => VoiceAllocationMode.Poly,
            _ => VoiceAllocationMode.Auto,
        }).ToCliString();
        s.ArpeggioPolicy = ((ArpeggioPolicy)Math.Clamp(p.ArpeggioPolicyIndex, 0, 4)).ToCliString();
        s.NormalizeLufs = p.NormalizeLufs;
        s.StereoStage = (p.StereoStageIndex == 1 ? StereoStageMode.Spectral : StereoStageMode.Orchestral).ToCliString();
        s.ViceStereoMode = p.ViceStereoModeIndex switch { 1 => "stereo", 2 => "headphone", _ => "mono" };
        s.Reverb = p.ReverbIndex switch { 1 => "on", 2 => "off", _ => "auto" };
        s.Audibility = (p.AudibilityIndex == 1 ? AudibilityMode.Relaxed : AudibilityMode.Conservative).ToCliString();
        s.Layering = p.Layering;
        s.NoMasterVol = p.NoMasterVol;
        s.FidelityReport = p.FidelityReport;
        s.UseSidFont = p.UseSidFont;
        s.ActivePreset = p.ActivePresetKey;
    }

    public static void ApplyTo(ForgeToolSettings? f, ViewModels.ForgeViewModel vm)
    {
        if (f is null) return;
        if (!string.IsNullOrWhiteSpace(f.Sf2Path) && File.Exists(f.Sf2Path)) vm.Sf2Path = f.Sf2Path;
        if (!string.IsNullOrWhiteSpace(f.OutputPath))
        {
            vm.OutputPath = f.OutputPath;
            vm.MarkOutputPathAuto(f.OutputPath);
        }
        if (!string.IsNullOrWhiteSpace(f.Effort))
            vm.EffortIndex = f.Effort.Trim().ToLowerInvariant() switch
            {
                "draft" => 0,
                "normal" => 1,
                "master" => 3,
                _ => 2,
            };
        if (f.Restarts is int rpr and >= 1 and <= 128) vm.Restarts = rpr;
        if (f.MaxRestarts is int mr and >= 0 and <= 256) vm.MaxRestarts = mr;
        if (!string.IsNullOrWhiteSpace(f.SelectedWorkerChoice))
            vm.SelectedWorkerChoice = f.SelectedWorkerChoice!;
        if (f.Workers is int w and >= 1 and <= 24)
            vm.Workers = w;
        if (f.DetectMelodicGhostHits is bool dmgh) vm.DetectMelodicGhostHits = dmgh;
        if (!string.IsNullOrWhiteSpace(f.Chip)) vm.ChipIndex = ChipModelToIndex(f.Chip);
        if (!vm.IsTargetArchiveExisting && f.Multispeed is int fms)
            vm.MultispeedIndex = fms switch { 2 => 1, >= 4 => 2, _ => 0 };
        if (f.CrossSid is bool cs) vm.CrossSid = cs;
        if (f.SameChipMultiVoice is bool tv) vm.SameChipMultiVoice = tv;
        if (f.Compact is bool cmp) vm.Compact = cmp;
        if (f.AutoPauseOnPlayback is bool poa) vm.AutoPauseOnPlayback = poa;
        if (f.IncludeMelodic is bool im) vm.IncludeMelodic = im;
        if (f.IncludeDrums is bool id) vm.IncludeDrums = id;
        if (f.RegLow is bool rl) vm.RegLow = rl;
        if (f.RegMid is bool rm) vm.RegMid = rm;
        if (f.RegHigh is bool rh) vm.RegHigh = rh;
        if (f.DurShort is bool ds) vm.DurShort = ds;
        if (f.DurLong is bool dl) vm.DurLong = dl;
        if (f.DurSustained is bool dsu) vm.DurSustained = dsu;
        if (f.VelSoft is bool vs) vm.VelSoft = vs;
        if (f.VelMid is bool vmi) vm.VelMid = vmi;
        if (f.VelHard is bool vh) vm.VelHard = vh;
        if (f.IncludeLegato is bool il) vm.IncludeLegato = il;
        if (f.ImproveAboveText is not null) vm.ImproveAboveText = f.ImproveAboveText;
        if (f.TargetLossText is not null) vm.TargetLossText = f.TargetLossText;
        if (f.ProgramFilterText is not null) vm.ProgramFilterText = f.ProgramFilterText;
    }

    public static ForgeToolSettings CaptureFrom(ViewModels.ForgeViewModel vm) => new()
    {
        Sf2Path = ProjectSession.NullIfBlank(vm.Sf2Path),
        OutputPath = ProjectSession.NullIfBlank(vm.OutputPath),
        Effort = vm.EffortIndex switch
        {
            0 => "draft",
            1 => "normal",
            3 => "master",
            _ => "studio",
        },
        Restarts = vm.Restarts,
        MaxRestarts = vm.MaxRestarts,
        Workers = vm.Workers,
        SelectedWorkerChoice = vm.SelectedWorkerChoice,
        DetectMelodicGhostHits = vm.DetectMelodicGhostHits,
        Chip = ChipModelFromIndex(vm.ChipIndex),
        Multispeed = vm.MultispeedIndex switch { 1 => 2, >= 2 => 4, _ => 1 },
        CrossSid = vm.CrossSid,
        SameChipMultiVoice = vm.SameChipMultiVoice,
        Compact = vm.Compact,
        AutoPauseOnPlayback = vm.AutoPauseOnPlayback,
        IncludeMelodic = vm.IncludeMelodic,
        IncludeDrums = vm.IncludeDrums,
        RegLow = vm.RegLow,
        RegMid = vm.RegMid,
        RegHigh = vm.RegHigh,
        DurShort = vm.DurShort,
        DurLong = vm.DurLong,
        DurSustained = vm.DurSustained,
        VelSoft = vm.VelSoft,
        VelMid = vm.VelMid,
        VelHard = vm.VelHard,
        IncludeLegato = vm.IncludeLegato,
        ImproveAboveText = vm.ImproveAboveText,
        TargetLossText = vm.TargetLossText,
        ProgramFilterText = vm.ProgramFilterText,
    };

    private static int ChipModelToIndex(string? model) =>
        OptionEnumExtensions.ParseSidChipModel(model) == SidChipModel.Mos6581 ? 1 : 0;

    private static string ChipModelFromIndex(int index) =>
        (index == 1 ? SidChipModel.Mos6581 : SidChipModel.Mos8580).ToCliString();
}
