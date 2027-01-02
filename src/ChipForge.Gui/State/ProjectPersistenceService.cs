using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ChipForge.Core;
using ChipForge.Core.Audio2Sid;
using ChipForge.Core.SidFont;

namespace ChipForge.Gui.State;

/// <summary>Handles loading and saving `.chipforge` project archives and auto-save snapshots.</summary>
internal static class ProjectPersistenceService
{
    public static void SaveAutoSaveSnapshot(ProjectSession session)
    {
        if (session.IsSecondaryInstance || session.IsSidFileMode)
            return;
        try
        {
            session.SaveCurrentToActiveSubtune();
            SaveProject(session, ProjectSession.AutoSavePath);
            session.ClearAutoSaveDirty();
        }
        catch
        {
            // Never throw from background auto-save
        }
    }

    public static bool TryRestoreAutoSave(ProjectSession session)
    {
        if (!File.Exists(ProjectSession.AutoSavePath))
            return false;
        try
        {
            LoadProject(session, ProjectSession.AutoSavePath);
            session.UndoHistory.Clear();
            session.ClearAutoSaveDirty();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void LoadProject(ProjectSession session, string path)
    {
        var proj = ProjectArchive.Load(path);
        string? projectDir = Path.GetDirectoryName(Path.GetFullPath(path));
        var m = proj.Manifest;
        var src = m.Source;

        string? resolvedSngPath = null;
        string? resolvedMidiPath = null;
        if (proj.EmbeddedSourceBytes is { Length: > 0 } raw)
        {
            string defaultName = string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase) ? "song.sng" : "song.mid";
            string rawName = !string.IsNullOrWhiteSpace(src.OriginalFileName)
                ? Path.GetFileName(src.OriginalFileName)
                : "";
            string fileName = (string.IsNullOrWhiteSpace(rawName) || rawName is "." or "..") ? defaultName : rawName;
            string hexSha = string.Concat((src.MidiSha256 ?? "").Where(Uri.IsHexDigit));
            string subKey = hexSha.Length >= 8
                ? hexSha[..Math.Min(12, hexSha.Length)].ToLowerInvariant()
                : Guid.NewGuid().ToString("N")[..12];
            string cacheDir = Path.Combine(ProjectSession.ProjectSourceCacheDir, subKey);
            Directory.CreateDirectory(cacheDir);
            string extractedPath = Path.Combine(cacheDir, fileName);
            File.WriteAllBytes(extractedPath, raw);
            if (string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase))
                resolvedSngPath = extractedPath;
            else
                resolvedMidiPath = extractedPath;
        }
        else if (string.Equals(src.InputKind, "midi", StringComparison.OrdinalIgnoreCase)
            || (!string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase)
                && (!string.IsNullOrWhiteSpace(src.MidiPath) || !string.IsNullOrWhiteSpace(src.MidiRelativePath))))
        {
            resolvedMidiPath = ProjectArchive.ResolveExistingPath(projectDir, src.MidiRelativePath, src.MidiPath);
        }
        else if (string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase))
        {
            resolvedSngPath = ProjectArchive.ResolveExistingPath(projectDir, src.MidiRelativePath, proj.Tracker.StandaloneSong?.ImportedSngPath);
        }

        session.RunUnderProjectLoad(
            restoreOptions: () =>
            {
                session.ResetTransientStateForLoad();

                if (!string.IsNullOrWhiteSpace(resolvedSngPath) && File.Exists(resolvedSngPath))
                {
                    session.LoadSngFile(resolvedSngPath);
                }
                else if (!string.IsNullOrWhiteSpace(resolvedMidiPath) && File.Exists(resolvedMidiPath))
                {
                    session.InputPath = resolvedMidiPath;
                }
                else if (proj.EmbeddedSourceBytes is not { Length: > 0 })
                {
                    if (string.Equals(src.InputKind, "midi", StringComparison.OrdinalIgnoreCase))
                    {
                        session.MissingProjectSourcePath = src.OriginalFileName ?? src.MidiRelativePath ?? src.MidiPath ?? "song.mid";
                        session.NotifyMessage($"WARNING: Project source MIDI file not found: {session.MissingProjectSourcePath}");
                    }
                    else if (string.Equals(src.InputKind, "sng", StringComparison.OrdinalIgnoreCase))
                    {
                        session.MissingProjectSourcePath = src.OriginalFileName ?? src.MidiRelativePath ?? proj.Tracker.StandaloneSong?.ImportedSngPath ?? "song.sng";
                        session.NotifyMessage($"WARNING: Project source SNG file not found: {session.MissingProjectSourcePath}");
                    }
                }
                session.BumpPlanRequestId();

                bool isAutoSave = string.Equals(Path.GetFullPath(path), Path.GetFullPath(ProjectSession.AutoSavePath), StringComparison.OrdinalIgnoreCase);
                session.ActiveProjectPath = isAutoSave ? null : Path.GetFullPath(path);
                session.ActiveProjectCreatedUtc = string.IsNullOrWhiteSpace(m.CreatedUtc) ? null : m.CreatedUtc;

                session.NumSidsIndex = Math.Clamp(m.Hardware.NumSids - 1, 0, 2);
                if (m.Hardware.SidModels.Count > 0)
                    session.Sid1ModelIndex = string.Equals(m.Hardware.SidModels[0], "6581", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                if (m.Hardware.SidModels.Count > 1)
                    session.Sid2ModelIndex = string.Equals(m.Hardware.SidModels[1], "6581", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                if (m.Hardware.SidModels.Count > 2)
                    session.Sid3ModelIndex = string.Equals(m.Hardware.SidModels[2], "6581", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                // GTUltra's gt2reloc CLI only assembles SID2BASE=$D420; clamp any legacy address on load.
                session.Sid2Address = $"${DualSid.DefaultSid2Address:X4}";
                session.VideoStandardIndex = m.Hardware.VideoStandard == VideoStandard.Ntsc ? 1 : 0;
                session.Multispeed = Math.Clamp(m.Hardware.Multispeed, 0, 16);
                session.ViceStereoModeIndex = Math.Clamp(m.Hardware.ViceStereoPreviewMode, 0, 2);

                session.StrophesIndex = m.Engine.Strophes is >= 1 and <= 6 ? m.Engine.Strophes.Value : 0;
                session.AccompanyModeIndex = m.Engine.Accompany switch { AccompanimentMode.On => 1, AccompanimentMode.Off => 2, _ => 0 };
                if (!string.IsNullOrWhiteSpace(m.Engine.AccompanyStyle))
                {
                    int styleIdx = session.StyleOptions.ToList().FindIndex(s =>
                        string.Equals(s.Id, m.Engine.AccompanyStyle, StringComparison.OrdinalIgnoreCase));
                    if (styleIdx >= 0) session.AccompanyStyleIndex = styleIdx;
                }
                session.VoiceAllocIndex = m.Engine.VoiceAlloc switch { VoiceAllocationMode.Fixed => 1, VoiceAllocationMode.Poly => 2, _ => 0 };
                session.ArpeggioPolicyIndex = Math.Clamp((int)m.Engine.ArpeggioPolicy, 0, 4);
                session.StereoStageIndex = m.Engine.StereoStage == StereoStageMode.Spectral ? 1 : 0;
                session.FilterRoutingIndex = Math.Clamp((int)m.Engine.FilterRouting, 0, 2);
                session.AudibilityIndex = m.Engine.AudibilityMode == AudibilityMode.Relaxed ? 1 : 0;
                session.Layering = m.Engine.Layering;
                session.ReverbIndex = m.Engine.Reverb switch { true => 1, false => 2, _ => 0 };
                session.Brightness = m.Engine.Brightness;
                session.NoMasterVol = m.Engine.NoMasterVol;
                session.FidelityReport = m.Engine.FidelityReport;
                session.Autotune = m.Engine.Autotune;
                session.AutotuneAlways = m.Engine.AutotuneAlways;
                session.TempoText = m.Engine.TrackerTempo?.ToString() ?? "";
                session.MaxRamBytesText = m.Engine.MaxRamBytes?.ToString() ?? "";
                Array.Clear(session.ChannelPatternLens);
                if (m.Engine.ChannelPatternLens is { Length: > 0 } loadedLens)
                    Array.Copy(loadedLens, session.ChannelPatternLens, Math.Min(loadedLens.Length, session.ChannelPatternLens.Length));

                session.SongTitle = m.SongTitle ?? "";
                session.Author = m.Author ?? "";
                session.Copyright = m.Copyright ?? "";
                if (!string.IsNullOrWhiteSpace(src.OutputPath))
                    session.OutputPath = src.OutputPath;

                if (ProjectArchive.ResolveExistingPath(projectDir, src.SoundFontRelativePath, src.SoundFontPath) is { } sf2Path)
                    session.SoundFontPath = sf2Path;
                if (ProjectArchive.ResolveExistingPath(projectDir, null, src.AudioRefMapPath) is { } refMapPath)
                {
                    session.ActiveAudioRefMapPath = refMapPath;
                    try
                    {
                        session.ActiveAudioRefMap = AudioRefMap.Load(refMapPath);
                    }
                    catch (Exception ex)
                    {
                        session.ActiveAudioRefMap = null;
                        session.NotifyMessage($"WARNING: Failed to load AudioRefMap '{refMapPath}': {ex.Message}");
                    }
                }
                session.UseSidFont = src.UseSidFont;
                session.EmbedSourceMidi = src.EmbedSourceMidi;
                if (src.SidFontRefs.Count > 0)
                {
                    var resolvedPacks = src.SidFontRefs
                        .Select(r => ProjectArchive.ResolveExistingPath(projectDir, r.RelativePath, r.Path))
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .ToList();
                    session.ActiveSidFontPaths = resolvedPacks.Count > 0 ? string.Join(";", resolvedPacks!) : null;
                    session.ActiveSidFontStack = !string.IsNullOrWhiteSpace(session.ActiveSidFontPaths)
                        ? SidFontStack.LoadFromPathSpec(session.ActiveSidFontPaths)
                        : null;
                    if (session.ActiveSidFontStack is { Packs.Count: > 0 } loadedStack)
                    {
                        var affectedPackLabels = new List<string>();
                        int totalAffectedEntries = 0;
                        int totalAffectedLayers = 0;
                        foreach (var pack in loadedStack.Packs)
                        {
                            var (affectedEntries, affectedLayers) = SidFontArchive.CountNoWaveformLayers(pack.Bank);
                            if (affectedLayers > 0)
                            {
                                string packLabel = !string.IsNullOrWhiteSpace(pack.Manifest.Name)
                                    ? pack.Manifest.Name
                                    : (!string.IsNullOrWhiteSpace(pack.Manifest.Id) ? pack.Manifest.Id : "SidFont");
                                affectedPackLabels.Add(packLabel);
                                totalAffectedEntries += affectedEntries;
                                totalAffectedLayers += affectedLayers;
                            }
                        }

                        if (totalAffectedLayers > 0)
                        {
                            session.NotifyStatus(Loc.Format(
                                "SidFontLegacyNoWfWarning",
                                string.Join(", ", affectedPackLabels),
                                totalAffectedLayers,
                                totalAffectedEntries));
                        }
                    }
                }
                else
                {
                    session.ActiveSidFontPaths = null;
                    session.ActiveSidFontStack = null;
                }
            },
            applyArrangementAndTracker: () =>
            {
                var byTrk = proj.Arrangement.Tracks.ToDictionary(t => t.TrackIndex);
                foreach (var ov in session.TrackOverrides)
                {
                    if (byTrk.TryGetValue(ov.TrackIndex, out var loaded))
                    {
                        ov.Enabled = loaded.Enabled;
                        ov.ProgramOverride = loaded.ProgramOverride;
                        ov.Role = loaded.Role;
                        ov.SidFontEntryId = loaded.SidFontEntryId;
                        ov.SidFontEntryName = loaded.SidFontEntryName;
                        ov.SidFontTierKind = loaded.SidFontTierKind;
                    }
                }
                if (session.TrackOverrides.Count == 0 && proj.Arrangement.Tracks.Count > 0)
                    session.TrackOverrides = proj.Arrangement.Tracks.Select(t => t.Clone()).ToList();

                if (proj.Arrangement.StrophePlan.Count > 0)
                {
                    session.BumpPlanRequestId();
                    session.StrophePlan = proj.Arrangement.StrophePlan.Select(s => s.Clone()).ToList();
                    session.SetArrangementEditedFlag(true);
                    session.NotifyStrophePlanReplaced();
                }
                else if (session.TrackSummaries.Count == 0)
                {
                    session.StrophePlan = [];
                    session.NotifyStrophePlanReplaced();
                }

                session.TrackerBookmarks = proj.Arrangement.TrackerBookmarks.Select(b => b.Clone()).ToList();
                session.ChordTrack = proj.Arrangement.ChordTrack.Select(c => c.Clone()).ToList();
                session.Subtunes = proj.Tracker.Subtunes.Count > 0
                    ? proj.Tracker.Subtunes.Select(s => s.Clone()).ToList()
                    : [new SubtuneEntry { Name = "00 Main" }];
                foreach (var sub in session.Subtunes)
                {
                    if (sub.MutableArrangement is not null)
                        session.CacheSubtuneMutableArrangement(sub, sub.MutableArrangement.Clone());
                }
                if (!string.IsNullOrWhiteSpace(resolvedSngPath))
                {
                    foreach (var sub in session.Subtunes)
                    {
                        if (sub.StandaloneSong is not null && !string.IsNullOrWhiteSpace(sub.StandaloneSong.ImportedSngPath))
                            sub.StandaloneSong.ImportedSngPath = resolvedSngPath;
                    }
                }
                session.ActiveSubtuneIndex = Math.Clamp(m.ActiveSubtuneIndex, 0, Math.Max(0, session.Subtunes.Count - 1));
                if (session.ActiveSubtuneIndex < session.Subtunes.Count)
                {
                    var curSub = session.Subtunes[session.ActiveSubtuneIndex];
                    session.TrackerOverrides = curSub.TrackerOverrides.Select(o => o.Clone()).ToList();
                    if (session.Subtunes.Count > 1 || curSub.Bookmarks.Count > 0) session.TrackerBookmarks = curSub.Bookmarks.Select(b => b.Clone()).ToList();
                    if (session.Subtunes.Count > 1 || curSub.Chords.Count > 0) session.ChordTrack = curSub.Chords.Select(c => c.Clone()).ToList();
                    if (curSub.ChannelPatternLens is { Length: > 0 } subLens)
                    {
                        Array.Clear(session.ChannelPatternLens);
                        Array.Copy(subLens, session.ChannelPatternLens, Math.Min(subLens.Length, session.ChannelPatternLens.Length));
                    }
                }
                else
                {
                    session.TrackerOverrides = [];
                }
                session.BypassTrackerEdits = proj.Tracker.BypassTrackerEdits;
                var subMutArr = session.ActiveSubtuneIndex < session.Subtunes.Count
                    ? session.Subtunes[session.ActiveSubtuneIndex].MutableArrangement?.Clone()
                    : null;
                session.MutableArrangement = session.ActiveSubtuneIndex > 0
                    ? (subMutArr ?? proj.Tracker.MutableArrangement?.Clone())
                    : (proj.Tracker.MutableArrangement?.Clone() ?? subMutArr);
                if (session.MutableArrangement is not null && session.ActiveSubtuneIndex < session.Subtunes.Count)
                {
                    session.Subtunes[session.ActiveSubtuneIndex].MutableArrangement = session.MutableArrangement.Clone();
                    session.CacheSubtuneMutableArrangement(session.Subtunes[session.ActiveSubtuneIndex], session.MutableArrangement.Clone());
                }
                if (proj.Tracker.StandaloneSong is not null)
                {
                    session.StandaloneSong = proj.Tracker.StandaloneSong.Clone();
                    if (!string.IsNullOrWhiteSpace(resolvedSngPath))
                        session.StandaloneSong.ImportedSngPath = resolvedSngPath;
                }
                session.NotifyLoadedSubtuneAndMode();

                session.SavedActiveWorkspace = m.ActiveWorkspace;
                session.SavedLoopStartSec = m.LoopStartSec;
                session.SavedLoopEndSec = m.LoopEndSec;

                PreviewAudioService.RestoreProjectInstruments(proj.Instruments);
                PreviewAudioService.SetActiveMixOptimizationLayer(proj.Arrangement.MixOptimization);
                session.RaiseProjectLoadedSignals();
            });
    }

    public static void SaveProject(ProjectSession session, string path)
    {
        session.SaveCurrentToActiveSubtune();
        session.MaterializeCachedSubtuneArrangements();
        string fullPath = Path.GetFullPath(path);
        string? projectDir = Path.GetDirectoryName(fullPath);

        if (session.CaptureUiState is { } capture)
        {
            var (ws, loopStart, loopEnd) = capture();
            session.SavedActiveWorkspace = ws;
            session.SavedLoopStartSec = loopStart;
            session.SavedLoopEndSec = loopEnd;
        }

        bool isAutoSave = string.Equals(fullPath, Path.GetFullPath(ProjectSession.AutoSavePath), StringComparison.OrdinalIgnoreCase);
        string createdUtc = !string.IsNullOrWhiteSpace(session.ActiveProjectCreatedUtc)
            ? session.ActiveProjectCreatedUtc
            : DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        if (!isAutoSave)
        {
            session.ActiveProjectCreatedUtc = createdUtc;
            session.ActiveProjectPath = fullPath;
        }

        string? primarySngPath = session.StandaloneSong?.ImportedSngPath
            ?? session.Subtunes.Select(s => s.StandaloneSong?.ImportedSngPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        string inputKind = session.HasMidi
            ? "midi"
            : (!string.IsNullOrWhiteSpace(primarySngPath)
                ? "sng"
                : (session.IsStandaloneMode || session.Subtunes.Any(s => s.StandaloneSong is not null) ? "standalone" : "none"));

        string? srcFilePath = inputKind switch
        {
            "midi" when !string.IsNullOrWhiteSpace(session.InputPath) && File.Exists(session.InputPath) => session.InputPath,
            "sng" when !string.IsNullOrWhiteSpace(primarySngPath) && File.Exists(primarySngPath) => primarySngPath,
            _ => null,
        };

        byte[]? embeddedBytes = null;
        string? embeddedEntry = null;
        if (session.EmbedSourceMidi && srcFilePath is not null)
        {
            embeddedBytes = File.ReadAllBytes(srcFilePath);
            embeddedEntry = inputKind == "sng" ? "source/song.sng" : "source/song.mid";
        }

        var sidFontRefs = (session.ActiveSidFontPaths ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => new ProjectSidFontRef
            {
                Path = p,
                RelativePath = ProjectArchive.MakeRelativePathSafe(projectDir, p),
            })
            .ToList();

        session.TryBuildOptions(out var opts, out _);
        var proj = new ChipForgeProjectFile
        {
            Manifest = new ProjectManifest
            {
                CreatedUtc = createdUtc,
                SongTitle = ProjectSession.NullIfBlank(session.SongTitle),
                Author = ProjectSession.NullIfBlank(session.Author),
                Copyright = ProjectSession.NullIfBlank(session.Copyright),
                ActiveWorkspace = session.SavedActiveWorkspace,
                ActiveSubtuneIndex = session.ActiveSubtuneIndex,
                LoopStartSec = session.SavedLoopStartSec,
                LoopEndSec = session.SavedLoopEndSec,
                Source = new ProjectSourceSpec
                {
                    InputKind = inputKind,
                    EmbeddedSourceEntry = embeddedEntry,
                    OriginalFileName = srcFilePath is not null ? Path.GetFileName(srcFilePath) : null,
                    MidiPath = ProjectSession.NullIfBlank(srcFilePath ?? session.InputPath),
                    MidiRelativePath = ProjectArchive.MakeRelativePathSafe(projectDir, srcFilePath ?? ProjectSession.NullIfBlank(session.InputPath)),
                    MidiSha256 = ProjectArchive.ComputeFileSha256(srcFilePath),
                    OutputPath = ProjectSession.NullIfBlank(session.OutputPath),
                    SoundFontPath = ProjectSession.NullIfBlank(session.SoundFontPath),
                    SoundFontRelativePath = ProjectArchive.MakeRelativePathSafe(projectDir, ProjectSession.NullIfBlank(session.SoundFontPath)),
                    AudioRefMapPath = ProjectSession.NullIfBlank(session.ActiveAudioRefMapPath),
                    UseSidFont = session.UseSidFont,
                    EmbedSourceMidi = session.EmbedSourceMidi,
                    SidFontRefs = sidFontRefs,
                },
                Hardware = new ProjectHardwareSpec
                {
                    NumSids = session.NumSids,
                    SidModels =
                    [
                        session.Sid1ModelIndex == 1 ? "6581" : "8580",
                        session.Sid2ModelIndex == 1 ? "6581" : "8580",
                        session.Sid3ModelIndex == 1 ? "6581" : "8580",
                    ],
                    Sid2Address = session.Sid2Address,
                    VideoStandard = session.VideoStandardIndex == 1 ? VideoStandard.Ntsc : VideoStandard.Pal,
                    Multispeed = session.Multispeed,
                    ViceStereoPreviewMode = session.ViceStereoModeIndex,
                },
                Engine = new ProjectEngineSpec
                {
                    Accompany = session.AccompanyModeIndex switch { 1 => AccompanimentMode.On, 2 => AccompanimentMode.Off, _ => AccompanimentMode.Auto },
                    AccompanyStyle = session.AccompanyStyleId,
                    Strophes = session.StrophesValue,
                    VoiceAlloc = session.VoiceAllocIndex switch { 1 => VoiceAllocationMode.Fixed, 2 => VoiceAllocationMode.Poly, _ => VoiceAllocationMode.Auto },
                    ArpeggioPolicy = (ArpeggioPolicy)Math.Clamp(session.ArpeggioPolicyIndex, 0, 4),
                    StereoStage = session.StereoStageIndex == 1 ? StereoStageMode.Spectral : StereoStageMode.Orchestral,
                    FilterRouting = (FilterRoutingMode)Math.Clamp(session.FilterRoutingIndex, 0, 2),
                    AudibilityMode = session.AudibilityIndex == 1 ? AudibilityMode.Relaxed : AudibilityMode.Conservative,
                    Layering = session.Layering,
                    Reverb = session.ReverbIndex switch { 1 => true, 2 => false, _ => null },
                    Brightness = Math.Round(session.Brightness, 2),
                    NoMasterVol = session.NoMasterVol,
                    FidelityReport = session.FidelityReport,
                    Autotune = opts?.Autotune ?? session.Autotune,
                    AutotuneAlways = session.AutotuneAlways,
                    TrackerTempo = opts?.TrackerTempo,
                    PatternLen = opts?.PatternLen,
                    ChannelPatternLens = session.SnapshotChannelPatternLens(),
                    MaxRamBytes = opts?.MaxRamBytes,
                },
            },
            Instruments = PreviewAudioService.ExportProjectInstruments(),
            Arrangement = new ProjectArrangementData
            {
                Tracks = session.TrackOverrides.Select(t => t.Clone()).ToList(),
                StrophePlan = session.StrophePlan.Select(s => s.Clone()).ToList(),
                ChordTrack = session.ChordTrack.Select(c => c.Clone()).ToList(),
                TrackerBookmarks = session.TrackerBookmarks.Select(b => b.Clone()).ToList(),
                MixOptimization = PreviewAudioService.GetActiveMixOptimizationLayer(),
            },
            Tracker = new ProjectTrackerData
            {
                Subtunes = session.Subtunes.Select(s => s.Clone()).ToList(),
                BypassTrackerEdits = session.BypassTrackerEdits,
                StandaloneSong = session.StandaloneSong?.Clone(),
                MutableArrangement = session.MutableArrangement?.Clone(),
            },
            EmbeddedSourceBytes = embeddedBytes,
        };
        ProjectArchive.Save(path, proj);
    }
}
