using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChipForge.Core.SidFont;

namespace ChipForge.Core;

public sealed record ProjectSidFontRef
{
    public string Path { get; init; } = "";
    public string? RelativePath { get; init; }
}

public sealed record ProjectSourceSpec
{
    public string InputKind { get; init; } = "none"; // "midi" | "sng" | "standalone" | "none"
    public string? EmbeddedSourceEntry { get; init; }
    public string? OriginalFileName { get; init; }
    public string? MidiPath { get; init; }
    public string? MidiRelativePath { get; init; }
    public string? MidiSha256 { get; init; }
    public string? OutputPath { get; init; }
    public string? SoundFontPath { get; init; }
    public string? SoundFontRelativePath { get; init; }
    public string? AudioRefMapPath { get; init; }
    public bool UseSidFont { get; init; } = true;
    public bool EmbedSourceMidi { get; init; } = true;
    public List<ProjectSidFontRef> SidFontRefs { get; init; } = [];
}

public sealed record ProjectHardwareSpec
{
    public int NumSids { get; init; } = 1;
    public List<string> SidModels { get; init; } = ["8580"];
    public string Sid2Address { get; init; } = "0xD420";
    public VideoStandard VideoStandard { get; init; } = VideoStandard.Pal;
    public int Multispeed { get; init; } = 1;
    public int ViceStereoPreviewMode { get; init; } = 1;
}

public sealed record ProjectEngineSpec
{
    public AccompanimentMode Accompany { get; init; } = AccompanimentMode.Auto;
    public string AccompanyStyle { get; init; } = "auto";
    public int? Strophes { get; init; }
    public VoiceAllocationMode VoiceAlloc { get; init; } = VoiceAllocationMode.Auto;
    public StereoStageMode StereoStage { get; init; } = StereoStageMode.Orchestral;
    public FilterRoutingMode FilterRouting { get; init; } = FilterRoutingMode.Auto;
    public AudibilityMode AudibilityMode { get; init; } = AudibilityMode.Relaxed;
    public bool Layering { get; init; } = true;
    public bool? Reverb { get; init; }
    public double Brightness { get; init; }
    public bool NoMasterVol { get; init; }
    public bool FidelityReport { get; init; }
    public bool Autotune { get; init; } = true;
    public bool AutotuneAlways { get; init; }
    public int? TrackerTempo { get; init; }
    public int? PatternLen { get; init; }
    public int?[]? ChannelPatternLens { get; init; }
    public int? MaxRamBytes { get; init; }
}

public sealed record ProjectManifest
{
    public int FormatVersion { get; init; } = 1;
    public string CreatedUtc { get; init; } = "";
    public string UpdatedUtc { get; init; } = "";
    public string? SongTitle { get; init; }
    public string? Author { get; init; }
    public string? Copyright { get; init; }
    public int ActiveWorkspace { get; init; }
    public int ActiveSubtuneIndex { get; init; }
    public double LoopStartSec { get; init; }
    public double LoopEndSec { get; init; }
    public ProjectSourceSpec Source { get; init; } = new();
    public ProjectHardwareSpec Hardware { get; init; } = new();
    public ProjectEngineSpec Engine { get; init; } = new();
}

public sealed record ProjectInstrumentProvenance
{
    public string SourceKind { get; init; } = "auto"; // "sidfont" | "autotune" | "sf2" | "custom" | "auto"
    public string? Info { get; init; }
    public string? ImportedUtc { get; init; }
}

public sealed record ProjectInstrumentSnapshot
{
    public InstrumentDef Def { get; init; } = new();
    public List<SidFontWtRow> Wavetable { get; init; } = [];
    public SidFontGenomeData Genome { get; init; } = new();
    public SidFontFilterData Filter { get; init; } = new();
    public List<int>? ExternalWtSteps { get; init; }

    public ProjectInstrumentSnapshot DeepClone() => new()
    {
        Def = Def.Clone(),
        Wavetable = [.. Wavetable],
        Genome = Genome with
        {
            WtRows = [.. Genome.WtRows],
            PtRows = Genome.PtRows is null ? null : [.. Genome.PtRows],
        },
        Filter = Filter with
        {
            FtRows = Filter.FtRows is null ? null : [.. Filter.FtRows],
        },
        ExternalWtSteps = ExternalWtSteps is null ? null : [.. ExternalWtSteps],
    };

    private static readonly List<SidFontWtRow> EmptyWtRows = [];

    public bool ValueEquals(ProjectInstrumentSnapshot? other)
    {
        if (other is null) return false;
        if (Def.Id != other.Def.Id
            || !string.Equals(Def.Name, other.Def.Name, StringComparison.Ordinal)
            || Def.Ad != other.Def.Ad
            || Def.Sr != other.Def.Sr
            || Def.GateTimer != other.Def.GateTimer
            || Def.FirstWave != other.Def.FirstWave
            || Def.VibDelay != other.Def.VibDelay
            || Def.MaxWtRel != other.Def.MaxWtRel
            || Def.IsChord != other.Def.IsChord
            || Def.IsRingmodCarrier != other.Def.IsRingmodCarrier
            || Def.IsRingmodModulator != other.Def.IsRingmodModulator
            || Def.IsAutotunedMelodic != other.Def.IsAutotunedMelodic
            || Def.IsAutotunedPerc != other.Def.IsAutotunedPerc
            || Def.IsPercussionTransient != other.Def.IsPercussionTransient
            || Def.IsUnpitchedPerc != other.Def.IsUnpitchedPerc
            || Def.IsNonTransposable != other.Def.IsNonTransposable
            || Def.IsMelodicClone != other.Def.IsMelodicClone
            || Def.IsPerNoteFilter != other.Def.IsPerNoteFilter
            || Def.IsWtScaled != other.Def.IsWtScaled
            || Def.BaseProg != other.Def.BaseProg
            || Def.DrumLayerInstId != other.Def.DrumLayerInstId
            || Def.DualLayerInstId != other.Def.DualLayerInstId
            || Def.AutoVariantRule != other.Def.AutoVariantRule
            || Def.AutotuneRmVariant != other.Def.AutotuneRmVariant
            || Def.LufsProfile != other.Def.LufsProfile
            || Def.PrimaryLayerVol != other.Def.PrimaryLayerVol
            || !string.Equals(Def.SidFontEntryId, other.Def.SidFontEntryId, StringComparison.Ordinal)
            || !string.Equals(Def.SidFontCellKey, other.Def.SidFontCellKey, StringComparison.Ordinal)
            || !string.Equals(Def.SidFontTierKind, other.Def.SidFontTierKind, StringComparison.Ordinal)
            || Def.IsSongLocalCombo != other.Def.IsSongLocalCombo)
            return false;

        int exA = Def.ExtraLayers?.Count ?? 0;
        int exB = other.Def.ExtraLayers?.Count ?? 0;
        if (exA != exB) return false;
        for (int i = 0; i < exA; i++)
        {
            if (Def.ExtraLayers![i] != other.Def.ExtraLayers![i])
                return false;
        }

        if (Wavetable.Count != other.Wavetable.Count) return false;
        for (int i = 0; i < Wavetable.Count; i++)
        {
            if (Wavetable[i] != other.Wavetable[i])
                return false;
        }

        if (!Genome.WtRows.SequenceEqual(other.Genome.WtRows)) return false;
        if ((Genome.PtRows is null) != (other.Genome.PtRows is null)) return false;
        if (Genome.PtRows is not null && !Genome.PtRows.SequenceEqual(other.Genome.PtRows!)) return false;
        if ((Genome with { WtRows = EmptyWtRows, PtRows = null }) != (other.Genome with { WtRows = EmptyWtRows, PtRows = null }))
            return false;

        if ((Filter.FtRows is null) != (other.Filter.FtRows is null)) return false;
        if (Filter.FtRows is not null && !Filter.FtRows.SequenceEqual(other.Filter.FtRows!)) return false;
        if ((Filter with { FtRows = null }) != (other.Filter with { FtRows = null }))
            return false;

        if ((ExternalWtSteps is null) != (other.ExternalWtSteps is null)) return false;
        if (ExternalWtSteps is not null && !ExternalWtSteps.SequenceEqual(other.ExternalWtSteps!)) return false;

        return true;
    }
}

public sealed record ProjectInstrumentEntry
{
    public int Id { get; init; }
    public ProjectInstrumentProvenance? Provenance { get; init; }
    public ProjectInstrumentSnapshot Baseline { get; init; } = new();
    public ProjectInstrumentSnapshot? Current { get; init; }

    [JsonIgnore]
    public ProjectInstrumentSnapshot Effective => Current ?? Baseline;

    [JsonIgnore]
    public bool IsModified => Current is not null && !Current.ValueEquals(Baseline);
}

public sealed record ProjectInstrumentsData
{
    public bool ManualInstrumentMode { get; init; }
    public bool SuppressAutoAllocation { get; init; }
    public List<int> ManualAllowedIds { get; init; } = [];
    public Dictionary<int, InstrumentVariantRule> VariantRules { get; init; } = [];
    public List<ProjectInstrumentEntry> Entries { get; init; } = [];
    public List<SidFontWtRow>? SpeedTable { get; init; }
    public List<SidFontWtRow>? FilterTable { get; init; }
}

public sealed record ProjectMixPhraseDecision
{
    public int StartRow { get; init; }
    public int EndRow { get; init; }
    public Dictionary<int, string> TrackTiers { get; init; } = [];
    public Dictionary<int, int> ChipFtPtrs { get; init; } = [];
    public Dictionary<int, byte> ChipMasterVols { get; init; } = [];
}

public sealed record ComboInstrumentSuggestion
{
    public string SuggestionId { get; init; } = "";
    public List<int> TrackIndices { get; init; } = [];
    public List<int> GmPrograms { get; init; } = [];
    public string Label { get; init; } = "";
    public string Reason { get; init; } = "";
    public int EstimatedVoiceSavings { get; init; }
    public double EstimatedLossGain { get; init; }
    public bool IsApplied { get; init; }
    public int? BuiltInstrumentId { get; init; }
    public double? OverlapRatio { get; init; }
    public bool IsParallelInterval { get; init; }
    public bool SavesFilterContention { get; init; }
    public string? MatchedSidFontComboId { get; init; }
}

public sealed record MixScoreBreakdown(
    double ChromaLoss,
    double MultiBandSpectralBalanceLoss,
    double Erb2DContrastLoss,
    double LeadAccompSeparationLoss,
    double RefRelativeDcAndPeakPenalty,
    double Total);

public sealed record MixOptimizationReport
{
    public bool RanWithSf2 { get; init; }
    public double ElapsedSeconds { get; init; }
    public int ResolvedFilterConflicts { get; init; }
    public int ChipVolumeAdjustments { get; init; }
    public int TierChanges { get; init; }
    public int UnifiedSubVariants { get; init; }
    public double BeforeMixLoss { get; init; }
    public double AfterMixLoss { get; init; }
    public MixScoreBreakdown? BeforeMixScore { get; init; }
    public MixScoreBreakdown? AfterMixScore { get; init; }
    public List<ComboInstrumentSuggestion> ComboSuggestions { get; init; } = [];
    public List<string> SummaryLines { get; init; } = [];
}

public sealed record ProjectDryTwinEntry(int DryInstId, double FilterDeprivationCost);

public sealed record ProjectChipMasterVolEntry(int ChipIdx, int Row, byte Vol);

public sealed record ProjectChipAffinityEntry(int SecId, string ProgKey, int ChipIdx);

public sealed record ProjectSongTablesSnapshot(
    byte[] WtL,
    byte[] WtR,
    byte[] PtL,
    byte[] PtR,
    byte[] FtL,
    byte[] FtR,
    byte[] StL,
    byte[] StR)
{
    public static ProjectSongTablesSnapshot FromSongTables(SongTables tables)
    {
        ArgumentNullException.ThrowIfNull(tables);
        return new ProjectSongTablesSnapshot(
            [.. tables.WtL],
            [.. tables.WtR],
            [.. tables.PtL],
            [.. tables.PtR],
            [.. tables.FtL],
            [.. tables.FtR],
            [.. tables.StL],
            [.. tables.StR]);
    }

    public SongTables ToSongTables()
    {
        var t = new SongTables();
        if (WtL is { Length: > 0 }) t.WtL.AddRange(WtL);
        if (WtR is { Length: > 0 }) t.WtR.AddRange(WtR);
        if (PtL is { Length: > 0 }) t.PtL.AddRange(PtL);
        if (PtR is { Length: > 0 }) t.PtR.AddRange(PtR);
        if (FtL is { Length: > 0 }) t.FtL.AddRange(FtL);
        if (FtR is { Length: > 0 }) t.FtR.AddRange(FtR);
        if (StL is { Length: > 0 }) t.StL.AddRange(StL);
        if (StR is { Length: > 0 }) t.StR.AddRange(StR);
        return t;
    }
}

public sealed record ProjectMixOptimizationLayer
{
    public bool IsActive { get; init; }
    public string? AppliedUtc { get; init; }
    public string Effort { get; init; } = "";
    public List<ProjectMixPhraseDecision> PhraseDecisions { get; init; } = [];
    public MixOptimizationReport? Report { get; init; }
    public Dictionary<int, int>? EventInstMap { get; init; }
    public Dictionary<int, ProjectDryTwinEntry>? DryTwinMap { get; init; }
    public List<ProjectChipMasterVolEntry>? ChipMasterVolTimeline { get; init; }
    public Dictionary<int, Dictionary<int, int>>? SectionFtPtrsByChip { get; init; }
    public List<int>? MixOptimizedInstIds { get; init; }
    public List<int>? MixCreatedInstIds { get; init; }
    public ProjectSongTablesSnapshot? OverlayTables { get; init; }
    public Dictionary<int, int>? PercInstMap { get; init; }
    public List<ProjectChipAffinityEntry>? ChipAffinityMap { get; init; }
    public Dictionary<string, LoudnessProfileEntry>? LufsProfiles { get; init; }
}

public sealed record ProjectArrangementData
{
    public List<TrackOverride> Tracks { get; init; } = [];
    public List<StrophePlanEntry> StrophePlan { get; init; } = [];
    public List<ChordTrackEntry> ChordTrack { get; init; } = [];
    public List<TrackerBookmark> TrackerBookmarks { get; init; } = [];
    public ProjectMixOptimizationLayer? MixOptimization { get; init; }
}

public sealed record ProjectTrackerData
{
    public List<SubtuneEntry> Subtunes { get; init; } = [];
    public bool BypassTrackerEdits { get; init; }
    public StandaloneSongSpec? StandaloneSong { get; init; }
    public MutableArrangementData? MutableArrangement { get; init; }
}

public sealed record ChipForgeProjectFile
{
    public ProjectManifest Manifest { get; init; } = new();
    public ProjectInstrumentsData Instruments { get; init; } = new();
    public ProjectArrangementData Arrangement { get; init; } = new();
    public ProjectTrackerData Tracker { get; init; } = new();
    public byte[]? EmbeddedSourceBytes { get; init; }
}

/// <summary>
/// ZIP archive persistence for <c>.chipforge</c> v1 project bundles
/// (<c>manifest.json</c>, <c>instruments.json</c>, <c>arrangement.json</c>, <c>tracker.json</c>, optional <c>source/*</c>).
/// </summary>
public static class ProjectArchive
{
    public const string ManifestEntryName = "manifest.json";
    public const string InstrumentsEntryName = "instruments.json";
    public const string ArrangementEntryName = "arrangement.json";
    public const string TrackerEntryName = "tracker.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static void Save(string path, ChipForgeProjectFile file, CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(file);

        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmpPath = $"{fullPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var manifest = file.Manifest with
                {
                    FormatVersion = 1,
                    CreatedUtc = string.IsNullOrWhiteSpace(file.Manifest.CreatedUtc) ? nowUtc : file.Manifest.CreatedUtc,
                    UpdatedUtc = nowUtc,
                };

                WriteJsonEntry(zip, ManifestEntryName, manifest, compressionLevel);
                WriteJsonEntry(zip, InstrumentsEntryName, file.Instruments, compressionLevel);
                WriteJsonEntry(zip, ArrangementEntryName, file.Arrangement, compressionLevel);
                WriteJsonEntry(zip, TrackerEntryName, file.Tracker, compressionLevel);

                if (file.EmbeddedSourceBytes is { Length: > 0 } raw && !string.IsNullOrWhiteSpace(manifest.Source.EmbeddedSourceEntry))
                {
                    var entry = zip.CreateEntry(manifest.Source.EmbeddedSourceEntry, compressionLevel);
                    using var es = entry.Open();
                    es.Write(raw, 0, raw.Length);
                }
            }

            MoveWithRetry(tmpPath, fullPath);
        }
        catch
        {
            try
            {
                if (File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch
            {
                // Best-effort cleanup of temp file.
            }
            throw;
        }
    }

    public static ChipForgeProjectFile Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Project archive not found: {path}", path);

        using var ms = OpenReadSnapshot(path);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        var manifest = ReadJsonEntry<ProjectManifest>(zip, ManifestEntryName)
            ?? throw new InvalidDataException($"Missing '{ManifestEntryName}' in project archive '{path}'.");
        if (manifest.FormatVersion != 1)
            throw new InvalidDataException($"Unsupported .chipforge format version {manifest.FormatVersion} in '{path}'.");

        var instruments = ReadJsonEntry<ProjectInstrumentsData>(zip, InstrumentsEntryName) ?? new ProjectInstrumentsData();
        var arrangement = ReadJsonEntry<ProjectArrangementData>(zip, ArrangementEntryName) ?? new ProjectArrangementData();
        var tracker = ReadJsonEntry<ProjectTrackerData>(zip, TrackerEntryName) ?? new ProjectTrackerData();

        byte[]? embeddedBytes = null;
        if (!string.IsNullOrWhiteSpace(manifest.Source.EmbeddedSourceEntry))
        {
            var srcEntry = zip.GetEntry(manifest.Source.EmbeddedSourceEntry)
                ?? throw new InvalidDataException($"Missing embedded source entry '{manifest.Source.EmbeddedSourceEntry}' in '{path}'.");
            using var es = srcEntry.Open();
            using var copy = new MemoryStream();
            es.CopyTo(copy);
            embeddedBytes = copy.ToArray();
        }

        return new ChipForgeProjectFile
        {
            Manifest = manifest,
            Instruments = instruments,
            Arrangement = arrangement,
            Tracker = tracker,
            EmbeddedSourceBytes = embeddedBytes,
        };
    }

    public static void ApplyToOptions(ChipForgeProjectFile project, ConversionOptions options, string? projectDir = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);

        var m = project.Manifest;
        options.SongTitle = m.SongTitle;
        options.Author = m.Author;
        options.Copyright = m.Copyright;
        options.Strophes = m.Engine.Strophes;
        options.Accompany = m.Engine.Accompany;
        if (!string.IsNullOrWhiteSpace(m.Engine.AccompanyStyle))
            options.AccompanyStyle = m.Engine.AccompanyStyle;
        options.VoiceAlloc = m.Engine.VoiceAlloc;
        options.StereoStage = m.Engine.StereoStage;
        options.FilterRouting = m.Engine.FilterRouting;
        options.AudibilityMode = m.Engine.AudibilityMode;
        options.Layering = m.Engine.Layering;
        options.Reverb = m.Engine.Reverb;
        options.Brightness = m.Engine.Brightness;
        options.NoMasterVol = m.Engine.NoMasterVol;
        options.FidelityReport = m.Engine.FidelityReport;
        options.Autotune = m.Engine.Autotune;
        options.AutotuneAlways = m.Engine.AutotuneAlways;
        options.TrackerTempo = m.Engine.TrackerTempo;
        options.PatternLen = m.Engine.PatternLen;
        options.MaxRamBytes = m.Engine.MaxRamBytes;

        options.NumSids = Math.Clamp(m.Hardware.NumSids, 1, 3);
        if (!string.IsNullOrWhiteSpace(m.Hardware.Sid2Address))
        {
            string s2 = m.Hardware.Sid2Address.Trim();
            if (s2.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(s2[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hexAddr))
                options.Sid2Address = hexAddr;
            else if (s2.StartsWith('$')
                && int.TryParse(s2[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int dollarHexAddr))
                options.Sid2Address = dollarHexAddr;
            else if (int.TryParse(s2, NumberStyles.Integer, CultureInfo.InvariantCulture, out int decAddr))
                options.Sid2Address = decAddr;
        }
        options.VideoStandard = m.Hardware.VideoStandard;
        options.Multispeed = m.Hardware.Multispeed;
        options.ViceStereoPreviewMode = m.Hardware.ViceStereoPreviewMode;
        if (m.Hardware.SidModels.Count > 0)
        {
            options.SidModels = m.Hardware.SidModels
                .Select(s => string.Equals(s, "6581", StringComparison.OrdinalIgnoreCase) ? SidChipModel.Mos6581 : SidChipModel.Mos8580)
                .ToArray();
            options.SidModel = options.SidModels[0];
        }

        options.TrackOverrides = project.Arrangement.Tracks.Select(t => t.Clone()).ToList();
        options.StrophePlan = project.Arrangement.StrophePlan.Count > 0
            ? project.Arrangement.StrophePlan.Select(s => s.Clone()).ToList()
            : null;
        var activeSub = project.Tracker.Subtunes.ElementAtOrDefault(m.ActiveSubtuneIndex)
            ?? project.Tracker.Subtunes.FirstOrDefault();
        options.ChannelPatternLens = activeSub?.ChannelPatternLens?.ToArray()
            ?? m.Engine.ChannelPatternLens?.ToArray();
        options.TrackerOverrides = project.Tracker.BypassTrackerEdits
            ? null
            : activeSub?.TrackerOverrides.Select(o => o.Clone()).ToList();
        options.Subtunes = project.Tracker.Subtunes.Count > 1
            ? project.Tracker.Subtunes.Select(s => s.Clone()).ToList()
            : null;
        options.StandaloneSong = project.Tracker.StandaloneSong?.Clone();
        options.MutableArrangement = m.ActiveSubtuneIndex > 0
            ? (activeSub?.MutableArrangement?.Clone() ?? project.Tracker.MutableArrangement?.Clone())
            : (project.Tracker.MutableArrangement?.Clone() ?? activeSub?.MutableArrangement?.Clone());
        options.CustomInstruments = project.Instruments.Entries.Count > 0
            || project.Instruments.ManualInstrumentMode
            || project.Instruments.SpeedTable is { Count: > 0 }
            || project.Instruments.FilterTable is { Count: > 0 }
            ? project.Instruments
            : null;

        var resolvedSf2 = ResolveExistingPath(projectDir, m.Source.SoundFontRelativePath, m.Source.SoundFontPath);
        if (!string.IsNullOrWhiteSpace(resolvedSf2))
            options.SoundFontPath = resolvedSf2;
        var resolvedRef = ResolveExistingPath(projectDir, null, m.Source.AudioRefMapPath);
        if (!string.IsNullOrWhiteSpace(resolvedRef))
            options.AudioRefMapPath = resolvedRef;
        if (m.Source.UseSidFont && m.Source.SidFontRefs.Count > 0)
        {
            var resolvedSf = m.Source.SidFontRefs
                .Select(r => ResolveExistingPath(projectDir, r.RelativePath, r.Path))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();
            if (resolvedSf.Count > 0)
                options.SidFontPath = string.Join(";", resolvedSf!);
        }
    }

    public static string? ComputeFileSha256(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string? MakeRelativePathSafe(string? baseDir, string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(targetPath))
            return null;
        try
        {
            return Path.GetRelativePath(baseDir, targetPath);
        }
        catch
        {
            return null;
        }
    }

    public static string? ResolveExistingPath(string? projectDir, string? relativePath, string? absolutePath)
    {
        if (!string.IsNullOrWhiteSpace(projectDir) && !string.IsNullOrWhiteSpace(relativePath))
        {
            string relFull = Path.GetFullPath(Path.Combine(projectDir, relativePath));
            if (File.Exists(relFull))
                return relFull;
        }
        if (!string.IsNullOrWhiteSpace(absolutePath) && File.Exists(absolutePath))
            return Path.GetFullPath(absolutePath);
        return null;
    }

    private static void WriteJsonEntry<T>(ZipArchive zip, string entryName, T value, CompressionLevel compressionLevel)
    {
        var entry = zip.CreateEntry(entryName, compressionLevel);
        using var s = entry.Open();
        using var writer = new StreamWriter(s, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(JsonSerializer.Serialize(value, JsonOptions));
    }

    private static T? ReadJsonEntry<T>(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        if (entry is null)
            return default;
        using var s = entry.Open();
        using var reader = new StreamReader(s, Encoding.UTF8);
        return JsonSerializer.Deserialize<T>(reader.ReadToEnd(), JsonOptions);
    }

    private static void MoveWithRetry(string sourcePath, string destPath)
    {
        const int maxAttempts = 12;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Min(150, 25 * attempt));
            }
        }
    }

    private static MemoryStream OpenReadSnapshot(string path)
    {
        const int maxAttempts = 8;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var ms = new MemoryStream(fs.CanSeek && fs.Length <= int.MaxValue ? (int)fs.Length : 0);
                try
                {
                    fs.CopyTo(ms);
                    ms.Position = 0;
                    return ms;
                }
                catch
                {
                    ms.Dispose();
                    throw;
                }
            }
            catch (Exception ex) when ((ex is UnauthorizedAccessException or IOException) && attempt < maxAttempts)
            {
                Thread.Sleep(Math.Min(150, 25 * attempt));
            }
        }
    }
}
