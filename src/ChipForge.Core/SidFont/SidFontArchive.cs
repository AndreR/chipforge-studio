using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChipForge.Core.SidFont;

/// <summary>
/// ZIP archive &amp; unpacked directory persistence, visual GC/dedup, manifest inspection,
/// Pareto tier pruning, and merge helpers for <c>.sidfont</c> v2 multi-profile files.
/// </summary>
public static class SidFontArchive
{
    public const int FormatVersion = 2;
    public const string ManifestEntryName = "manifest.json";
    public const string EntriesDirName = "entries";
    public const string MetaFileName = "meta.json";
    public const string VisualsEntryName = "visuals.bin";
    public const string VisualsLockFileName = "visuals.lock.json";

    public static string ToSafeEntryFolderName(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "_empty";

        ReadOnlySpan<char> invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(id.Length);
        foreach (char ch in id)
        {
            if (ch == ':' || ch == '/' || ch == '\\' || invalid.Contains(ch) || char.IsControl(ch))
                sb.Append('_');
            else
                sb.Append(ch);
        }
        string name = sb.ToString().Trim(' ', '.');
        return string.IsNullOrEmpty(name) ? "_empty" : name;
    }

    public static Dictionary<string, string> BuildEntryFolderMap(IEnumerable<string> ids)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in ids.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            string baseName = ToSafeEntryFolderName(id);
            string candidate = baseName;
            if (!used.Add(candidate))
            {
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(id));
                string suffix = Convert.ToHexStringLower(hash.AsSpan(0, 4));
                candidate = $"{baseName}_{suffix}";
                int attempt = 1;
                while (!used.Add(candidate))
                    candidate = $"{baseName}_{suffix}_{attempt++}";
            }
            map[id] = candidate;
        }
        return map;
    }

    /// <summary>
    /// Garbage-collects unreferenced visual records and deduplicates identical records by canonical SHA-256
    /// across every profile bank, returning compacted banks, compacted visuals, and per-index SHA-256 hashes.
    /// </summary>
    public static (Dictionary<string, SidFontBank> Banks, List<SidFontVisualRecord> Visuals, List<string> VisualHashes)
        CompactVisualsMultiProfile(
            IReadOnlyDictionary<string, SidFontBank> profileBanks,
            IReadOnlyList<SidFontVisualRecord> visuals)
    {
        ArgumentNullException.ThrowIfNull(profileBanks);
        ArgumentNullException.ThrowIfNull(visuals);

        var hashToNewId = new Dictionary<string, int>(StringComparer.Ordinal);
        var oldToNewId = new Dictionary<int, int>();
        var compactedVisuals = new List<SidFontVisualRecord>();
        var visualHashes = new List<string>();

        int MapVisualId(int vid, string entryId)
        {
            if (oldToNewId.TryGetValue(vid, out int mapped))
                return mapped;
            if (vid < 0 || vid >= visuals.Count)
                throw new InvalidDataException($"Entry '{entryId}' references out-of-range visual_id {vid} (visuals count={visuals.Count}).");

            SidFontVisualRecord rec = visuals[vid];
            string hash = SidFontVisuals.ComputeRecordSha256(rec);
            if (!hashToNewId.TryGetValue(hash, out int newId))
            {
                newId = compactedVisuals.Count;
                hashToNewId[hash] = newId;
                compactedVisuals.Add(rec);
                visualHashes.Add(hash);
            }
            oldToNewId[vid] = newId;
            return newId;
        }

        var newBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        foreach (string profileKey in profileBanks.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (!SidFontManifest.IsValidProfileKey(profileKey))
                throw new InvalidDataException($"Invalid SidFont profile key '{profileKey}'.");

            SidFontBank srcBank = profileBanks[profileKey];
            var sortedEntries = srcBank.Entries.OrderBy(e => e.Id, StringComparer.Ordinal).ToList();
            var newEntries = new List<SidFontEntry>(sortedEntries.Count);
            foreach (var entry in sortedEntries)
            {
                var newCells = new List<SidFontCell>(entry.Cells.Count);
                bool changed = false;
                foreach (var cell in entry.Cells)
                {
                    if (cell.VisualId is { } vid)
                    {
                        int mapped = MapVisualId(vid, entry.Id);
                        if (mapped != cell.VisualId)
                            changed = true;
                        newCells.Add(mapped == cell.VisualId ? cell : cell with { VisualId = mapped });
                    }
                    else
                    {
                        newCells.Add(cell);
                    }
                }
                newEntries.Add(changed ? entry with { Cells = newCells } : entry);
            }
            newBanks[profileKey] = new SidFontBank { Entries = newEntries };
        }

        return (newBanks, compactedVisuals, visualHashes);
    }

    public static SidFontFile CompactVisuals(SidFontFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var allBanks = file.GetAllProfileBanksSnapshot();
        var (compactedBanks, compactedVisuals, _) = CompactVisualsMultiProfile(allBanks, file.Visuals);
        string active = file.ResolveActiveProfile();
        return new SidFontFile
        {
            Manifest = file.Manifest,
            Bank = compactedBanks.TryGetValue(active, out var ab) ? ab : new SidFontBank(),
            Visuals = compactedVisuals,
            ActiveProfile = active,
            ProfileBanks = compactedBanks,
            IsPartialLoad = file.IsPartialLoad,
            SourcePath = file.SourcePath,
        };
    }

    private static (SidFontManifest Manifest, Dictionary<string, SidFontBank> Banks, List<SidFontVisualRecord> Visuals, List<string> VisualHashes, Dictionary<string, string> FolderMap, List<SidFontEntryMeta> OrderedMetas)
        PrepareNormalizedForWrite(SidFontFile file)
    {
        var allBanks = file.GetAllProfileBanksSnapshot();
        var (compactedBanks, compactedVisuals, visualHashes) = CompactVisualsMultiProfile(allBanks, file.Visuals);
        var orderedProfiles = compactedBanks.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        string defaultProfile = !string.IsNullOrWhiteSpace(file.Manifest.DefaultProfile)
            && compactedBanks.ContainsKey(file.Manifest.DefaultProfile)
                ? file.Manifest.DefaultProfile
                : orderedProfiles.Contains(file.ResolveActiveProfile(), StringComparer.OrdinalIgnoreCase)
                    ? orderedProfiles.First(p => string.Equals(p, file.ResolveActiveProfile(), StringComparison.OrdinalIgnoreCase))
                    : orderedProfiles[0];

        var profileCoverages = new Dictionary<string, SidFontCoverageInfo>(StringComparer.OrdinalIgnoreCase);
        var profileEngines = new Dictionary<string, SidFontEngineInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in orderedProfiles)
        {
            profileCoverages[p] = ComputeCoverage(compactedBanks[p].Entries);
            if (string.Equals(p, file.ResolveActiveProfile(), StringComparison.OrdinalIgnoreCase) && file.Manifest.Engine is not null)
                profileEngines[p] = file.Manifest.Engine;
            else if (file.Manifest.ProfileEngines is not null && file.Manifest.ProfileEngines.TryGetValue(p, out var pe))
                profileEngines[p] = pe;
        }

        var (defChip, defMs) = SidFontManifest.ParseProfileKey(defaultProfile);
        var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var manifest = file.Manifest with
        {
            FormatVersion = FormatVersion,
            CreatedUtc = string.IsNullOrWhiteSpace(file.Manifest.CreatedUtc) ? nowUtc : file.Manifest.CreatedUtc,
            UpdatedUtc = string.IsNullOrWhiteSpace(file.Manifest.UpdatedUtc) ? nowUtc : file.Manifest.UpdatedUtc,
            PrimaryChip = defChip,
            Multispeed = defMs,
            DefaultProfile = defaultProfile,
            Profiles = orderedProfiles,
            Engine = profileEngines.TryGetValue(defaultProfile, out var defEng) ? defEng : file.Manifest.Engine,
            ProfileEngines = profileEngines.Count > 0 ? profileEngines : null,
            Coverage = profileCoverages.TryGetValue(defaultProfile, out var defCov) ? defCov : ComputeCoverage([]),
            ProfileCoverages = profileCoverages,
        };

        // Union of entry metadata across all profiles, preferring defaultProfile then alphabetical profile order,
        // while backfilling missing optional metadata fields from sibling profiles so sparse metadata never shadows complete entries.
        var metaMap = new Dictionary<string, SidFontEntryMeta>(StringComparer.Ordinal);
        static SidFontEntryMeta BackfillMeta(SidFontEntryMeta primary, SidFontEntryMeta fallback) => primary with
        {
            Tags = primary.Tags is { Count: > 0 } ? primary.Tags : fallback.Tags,
            GmProgram = primary.GmProgram ?? fallback.GmProgram,
            GmPercNote = primary.GmPercNote ?? fallback.GmPercNote,
            GmDrumKit = primary.GmPercNote is not null
                ? primary.GmDrumKit
                : (fallback.GmDrumKit is > 0 ? fallback.GmDrumKit : null),
            ComboLayers = primary.ComboLayers is { Count: > 0 } ? primary.ComboLayers : fallback.ComboLayers,
            PreviewPattern = !string.IsNullOrWhiteSpace(primary.PreviewPattern) ? primary.PreviewPattern : fallback.PreviewPattern,
            SimilarIds = primary.SimilarIds is { Count: > 0 } ? primary.SimilarIds : fallback.SimilarIds,
            RegisterAnchors = primary.RegisterAnchors is { Length: > 0 } ? primary.RegisterAnchors : fallback.RegisterAnchors,
            KeyRange = primary.KeyRange is { Length: > 0 } ? primary.KeyRange : fallback.KeyRange,
        };
        if (compactedBanks.TryGetValue(defaultProfile, out var defBank))
        {
            foreach (var e in defBank.Entries)
                metaMap[e.Id] = SidFontEntryMeta.FromEntry(e);
        }
        foreach (string p in orderedProfiles)
        {
            foreach (var e in compactedBanks[p].Entries)
            {
                var candidate = SidFontEntryMeta.FromEntry(e);
                metaMap[e.Id] = metaMap.TryGetValue(e.Id, out var existing)
                    ? BackfillMeta(existing, candidate)
                    : candidate;
            }
        }
        var orderedMetas = metaMap.Values.OrderBy(m => m.Id, StringComparer.Ordinal).ToList();
        var folderMap = BuildEntryFolderMap(orderedMetas.Select(m => m.Id));

        return (manifest, compactedBanks, compactedVisuals, visualHashes, folderMap, orderedMetas);
    }

    public static void Save(string path, SidFontFile file, CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(file);

        if (file.IsPartialLoad)
            throw new InvalidOperationException("Cannot save a partially loaded multi-profile SidFontFile without losing unloaded profiles. Reload with loadAllProfiles: true.");

        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var (manifest, compactedBanks, compactedVisuals, _, folderMap, orderedMetas) = PrepareNormalizedForWrite(file);
        var entryLookups = compactedBanks.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);

        string tmpPath = $"{fullPath}.tmp.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteJsonEntry(zip, ManifestEntryName, manifest, SidFontJson.CompactOptions, compressionLevel);

                foreach (var meta in orderedMetas)
                {
                    string folder = folderMap[meta.Id];
                    WriteJsonEntry(zip, $"{EntriesDirName}/{folder}/{MetaFileName}", meta, SidFontJson.CompactOptions, compressionLevel);

                    foreach (string profile in manifest.Profiles)
                    {
                        if (entryLookups[profile].TryGetValue(meta.Id, out var entry))
                        {
                            var profData = SidFontEntryProfileData.FromEntry(entry);
                            WriteJsonEntry(zip, $"{EntriesDirName}/{folder}/{profile}.json", profData, SidFontJson.CompactOptions, compressionLevel);
                        }
                    }
                }

                var visualsEntry = zip.CreateEntry(VisualsEntryName, compressionLevel);
                using var vs = visualsEntry.Open();
                SidFontVisuals.WriteTo(vs, compactedVisuals);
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

    /// <summary>
    /// Writes an unpacked, git-friendly, 1:1 mirror of the <c>.sidfont</c> v2 layout (pretty-printed UTF-8 LF JSON
    /// plus <c>visuals.lock.json</c>), optionally exporting raw content-addressed visual records to <paramref name="visualStoreDir"/>.
    /// </summary>
    public static SidFontVisualLock SaveDirectory(
        string dirPath,
        SidFontFile file,
        string? visualStoreDir = null,
        string? releaseTag = null,
        string? bundleFile = null,
        string? bundleSha256 = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dirPath);
        ArgumentNullException.ThrowIfNull(file);

        if (file.IsPartialLoad)
            throw new InvalidOperationException("Cannot unpack/save a partially loaded multi-profile SidFontFile without losing unloaded profiles. Reload with loadAllProfiles: true.");

        string fullDir = Path.GetFullPath(dirPath);
        Directory.CreateDirectory(fullDir);

        var (manifest, compactedBanks, compactedVisuals, visualHashes, folderMap, orderedMetas) = PrepareNormalizedForWrite(file);
        var entryLookups = compactedBanks.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal),
            StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(visualStoreDir))
        {
            string fullStore = Path.GetFullPath(visualStoreDir);
            Directory.CreateDirectory(fullStore);
            for (int i = 0; i < compactedVisuals.Count; i++)
            {
                string recPath = SidFontAssetSync.ResolveSafeStoreRecordPath(fullStore, visualHashes[i]);
                if (!File.Exists(recPath))
                {
                    string tmpRec = $"{recPath}.tmp.{Guid.NewGuid():N}";
                    try
                    {
                        using (var rfs = new FileStream(tmpRec, FileMode.Create, FileAccess.Write, FileShare.None))
                            SidFontVisuals.WriteRawRecord(rfs, compactedVisuals[i]);
                        MoveWithRetry(tmpRec, recPath);
                    }
                    catch
                    {
                        TryDeleteFile(tmpRec);
                        throw;
                    }
                }
            }
        }

        string entriesRoot = Path.Combine(fullDir, EntriesDirName);
        Directory.CreateDirectory(entriesRoot);

        // Write all new/updated files atomically BEFORE deleting any stale files/folders.
        var writtenFilesByDir = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var meta in orderedMetas)
        {
            string folder = folderMap[meta.Id];
            string entryDir = Path.Combine(entriesRoot, folder);
            Directory.CreateDirectory(entryDir);

            WriteJsonFileLf(Path.Combine(entryDir, MetaFileName), meta, SidFontJson.Options);

            var validFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MetaFileName };
            foreach (string profile in manifest.Profiles)
            {
                if (!SidFontManifest.IsValidProfileKey(profile))
                    throw new InvalidDataException($"Invalid SidFont profile key '{profile}'.");
                if (entryLookups[profile].TryGetValue(meta.Id, out var entry))
                {
                    string profFile = $"{profile}.json";
                    validFiles.Add(profFile);
                    WriteJsonFileLf(Path.Combine(entryDir, profFile), SidFontEntryProfileData.FromEntry(entry), SidFontJson.Options);
                }
            }
            writtenFilesByDir[entryDir] = validFiles;
        }

        var lockObj = new SidFontVisualLock
        {
            FormatVersion = 1,
            ReleaseTag = releaseTag,
            BundleFile = bundleFile,
            BundleSha256 = bundleSha256,
            VisualHashes = visualHashes,
        };
        WriteJsonFileLf(Path.Combine(fullDir, VisualsLockFileName), lockObj, SidFontJson.Options);
        WriteJsonFileLf(Path.Combine(fullDir, ManifestEntryName), manifest, SidFontJson.Options);

        // Only now prune stale folders and profile JSON files.
        var validFolders = new HashSet<string>(folderMap.Values, StringComparer.OrdinalIgnoreCase);
        foreach (string existingSub in Directory.GetDirectories(entriesRoot))
        {
            if (!validFolders.Contains(Path.GetFileName(existingSub)))
                Directory.Delete(existingSub, recursive: true);
        }
        foreach (var (entryDir, validFiles) in writtenFilesByDir)
        {
            foreach (string oldFile in Directory.GetFiles(entryDir, "*.json"))
            {
                if (!validFiles.Contains(Path.GetFileName(oldFile)))
                    File.Delete(oldFile);
            }
        }
        return lockObj;
    }

    public static SidFontVisualLock ReadVisualLock(string dirPath)
    {
        string lockPath = Path.Combine(Path.GetFullPath(dirPath), VisualsLockFileName);
        if (!File.Exists(lockPath))
            throw new FileNotFoundException($"Visual lock file not found: '{lockPath}'", lockPath);
        using var fs = File.OpenRead(lockPath);
        return JsonSerializer.Deserialize<SidFontVisualLock>(fs, SidFontJson.Options)
            ?? throw new InvalidDataException($"Invalid '{VisualsLockFileName}' in '{dirPath}'.");
    }

    public static SidFontFile LoadDirectory(
        string dirPath,
        string? visualStoreDir = null,
        string? profile = null,
        bool loadAllProfiles = true,
        bool requireVisuals = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dirPath);
        string fullDir = Path.GetFullPath(dirPath);
        if (!Directory.Exists(fullDir))
            throw new DirectoryNotFoundException($"SidFont source directory not found: '{fullDir}'");

        string manifestPath = Path.Combine(fullDir, ManifestEntryName);
        SidFontManifest manifest;
        using (var mfs = File.OpenRead(manifestPath))
            manifest = JsonSerializer.Deserialize<SidFontManifest>(mfs, SidFontJson.Options)
                ?? throw new InvalidDataException($"Directory '{fullDir}' does not contain a valid '{ManifestEntryName}'.");
        if (manifest.FormatVersion != FormatVersion)
            throw new InvalidDataException($"Unsupported .sidfont format_version {manifest.FormatVersion} (expected {FormatVersion}).");

        string activeProfile = ResolveRequestedProfile(manifest, profile);
        var profilesToLoad = loadAllProfiles && manifest.Profiles.Count > 0
            ? manifest.Profiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [activeProfile];

        string entriesRoot = Path.Combine(fullDir, EntriesDirName);
        string[] entryDirs = Directory.Exists(entriesRoot)
            ? Directory.GetDirectories(entriesRoot).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()
            : [];

        foreach (string p in profilesToLoad)
        {
            if (!SidFontManifest.IsValidProfileKey(p))
                throw new InvalidDataException($"Invalid SidFont profile key '{p}' in '{manifestPath}'.");
        }

        var bags = profilesToLoad.ToDictionary(
            p => p,
            _ => new ConcurrentBag<SidFontEntry>(),
            StringComparer.OrdinalIgnoreCase);

        Parallel.ForEach(entryDirs, entryDir =>
        {
            string metaPath = Path.Combine(entryDir, MetaFileName);
            if (!File.Exists(metaPath))
            {
                if (Directory.GetFiles(entryDir, "*.json").Length > 0)
                    throw new InvalidDataException($"Entry directory '{entryDir}' is missing '{MetaFileName}'.");
                return;
            }
            SidFontEntryMeta meta;
            using (var mf = File.OpenRead(metaPath))
                meta = JsonSerializer.Deserialize<SidFontEntryMeta>(mf, SidFontJson.Options)
                    ?? throw new InvalidDataException($"Invalid entry metadata: '{metaPath}'");

            foreach (string p in profilesToLoad)
            {
                string profPath = Path.Combine(entryDir, $"{p}.json");
                if (!File.Exists(profPath))
                    continue;
                using var pf = File.OpenRead(profPath);
                var pData = JsonSerializer.Deserialize<SidFontEntryProfileData>(pf, SidFontJson.Options)
                    ?? throw new InvalidDataException($"Invalid profile entry: '{profPath}'");
                bags[p].Add(meta.ToEntry(pData));
            }
        });

        var profileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in profilesToLoad)
            profileBanks[p] = new SidFontBank { Entries = bags[p].OrderBy(e => e.Id, StringComparer.Ordinal).ToList() };

        List<SidFontVisualRecord> visuals = [];
        string lockPath = Path.Combine(fullDir, VisualsLockFileName);
        if (File.Exists(lockPath) && !string.IsNullOrWhiteSpace(visualStoreDir))
        {
            var lockObj = ReadVisualLock(fullDir);
            string fullStore = Path.GetFullPath(visualStoreDir);
            visuals = new List<SidFontVisualRecord>(lockObj.VisualHashes.Count);
            foreach (string rawHash in lockObj.VisualHashes)
            {
                string expectedHash = (rawHash ?? string.Empty).Trim().ToLowerInvariant();
                string recPath = SidFontAssetSync.ResolveSafeStoreRecordPath(fullStore, expectedHash);
                if (!File.Exists(recPath))
                {
                    if (requireVisuals)
                        throw new FileNotFoundException(
                            $"Missing cached visual '{expectedHash}.bin' in '{fullStore}'. Run 'ChipForge.Tools sidfont-sync-assets' first.",
                            recPath);
                    visuals.Add(new SidFontVisualRecord());
                    continue;
                }
                SidFontVisualRecord rec;
                using (var rfs = File.OpenRead(recPath))
                    rec = SidFontVisuals.ReadRawRecord(rfs);
                string actualHash = SidFontVisuals.ComputeRecordSha256(rec);
                if (!string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
                    throw new InvalidDataException($"Corrupt cached visual '{recPath}': expected SHA-256 {expectedHash}, got {actualHash}.");
                visuals.Add(rec);
            }
        }
        else if (requireVisuals && File.Exists(lockPath))
        {
            var lockObj = ReadVisualLock(fullDir);
            if (lockObj.VisualHashes.Count > 0)
                throw new InvalidOperationException($"visualStoreDir is required to load {lockObj.VisualHashes.Count} visuals referenced by '{lockPath}'.");
        }

        bool isPartial = manifest.Profiles.Count > profilesToLoad.Count;
        var (chip, ms) = SidFontManifest.ParseProfileKey(activeProfile);
        SidFontEngineInfo? eng = manifest.ProfileEngines is not null
            && manifest.ProfileEngines.TryGetValue(activeProfile, out var pe) ? pe : manifest.Engine;
        SidFontCoverageInfo? cov = manifest.ProfileCoverages is not null
            && manifest.ProfileCoverages.TryGetValue(activeProfile, out var pc) ? pc : manifest.Coverage;

        return new SidFontFile
        {
            Manifest = manifest with { PrimaryChip = chip, Multispeed = ms, Engine = eng, Coverage = cov },
            Bank = profileBanks.TryGetValue(activeProfile, out var ab) ? ab : new SidFontBank(),
            Visuals = visuals,
            ActiveProfile = activeProfile,
            ProfileBanks = profileBanks,
            IsPartialLoad = isPartial,
        };
    }

    private static readonly JsonSerializerOptions PrettySourceOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new CompactFloatDictionaryConverter() },
    };

    private sealed class CompactFloatDictionaryConverter : System.Text.Json.Serialization.JsonConverter<Dictionary<string, float>>
    {
        public override Dictionary<string, float>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException("Expected StartObject for float dictionary.");
            var dict = new Dictionary<string, float>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    return dict;
                string key = reader.GetString() ?? throw new JsonException("Expected property name.");
                if (!reader.Read())
                    throw new JsonException("Unexpected end of JSON.");
                dict[key] = reader.GetSingle();
            }
            throw new JsonException("Unterminated object for float dictionary.");
        }

        public override void Write(Utf8JsonWriter writer, Dictionary<string, float> value, JsonSerializerOptions options)
        {
            var sb = new StringBuilder(value.Count * 28 + 2);
            sb.Append('{');
            bool first = true;
            foreach (var (k, v) in value.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append(JsonSerializer.Serialize(k));
                sb.Append(": ");
                if (!float.IsFinite(v))
                    throw new JsonException($"Non-finite float value '{v}' in compact JSON dictionary for key '{k}'.");
                sb.Append(v.ToString("R", CultureInfo.InvariantCulture));
            }
            sb.Append('}');
            writer.WriteRawValue(sb.ToString(), skipInputValidation: true);
        }
    }

    private static void WriteJsonFileLf<T>(string path, T value, JsonSerializerOptions options)
    {
        JsonSerializerOptions effective = ReferenceEquals(options, SidFontJson.Options) ? PrettySourceOptions : options;
        string json = JsonSerializer.Serialize(value, effective).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!json.EndsWith('\n'))
            json += "\n";
        string tmpPath = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            MoveWithRetry(tmpPath, path);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp file.
        }
    }

    private static string ResolveRequestedProfile(SidFontManifest manifest, string? requestedProfile)
    {
        if (!string.IsNullOrWhiteSpace(requestedProfile))
        {
            if (!SidFontManifest.IsValidProfileKey(requestedProfile))
                throw new InvalidDataException($"Invalid SidFont profile key '{requestedProfile}'.");
            if (manifest.Profiles.Count == 0
                || manifest.Profiles.Contains(requestedProfile, StringComparer.OrdinalIgnoreCase))
                return manifest.Profiles.FirstOrDefault(p => string.Equals(p, requestedProfile, StringComparison.OrdinalIgnoreCase)) ?? requestedProfile;
            throw new InvalidDataException($"Profile '{requestedProfile}' not found in '{manifest.Id}' (available: {string.Join(", ", manifest.Profiles)}).");
        }
        string def = manifest.ResolveDefaultProfile();
        if (!SidFontManifest.IsValidProfileKey(def))
            throw new InvalidDataException($"Invalid default profile key '{def}' in '{manifest.Id}'.");
        return def;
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
                Thread.Sleep(Math.Min(100, 20 * attempt));
            }
        }
    }

    private const long MaxJsonEntryBytes = 256L * 1024 * 1024;
    private const long MaxVisualsEntryBytes = 512L * 1024 * 1024;

    private static Stream OpenArchiveReadStream(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return OpenReadSnapshot(path);
        }
    }

    public static SidFontBank LoadProfile(string path, string profile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!SidFontManifest.IsValidProfileKey(profile))
            throw new InvalidDataException($"Invalid SidFont profile key '{profile}'.");
        if (!File.Exists(path))
            throw new FileNotFoundException($"SidFont archive not found: '{path}'", path);

        using var archiveStream = OpenArchiveReadStream(path);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

        var manifest = ReadJsonEntry<SidFontManifest>(zip, ManifestEntryName)
            ?? throw new InvalidDataException($"Archive '{path}' does not contain a valid '{ManifestEntryName}'.");
        if (manifest.FormatVersion != FormatVersion)
            throw new InvalidDataException($"Unsupported .sidfont format_version {manifest.FormatVersion} (expected {FormatVersion}).");

        string resolved = ResolveRequestedProfile(manifest, profile);
        var banks = ReadProfileBanksFromZip(zip, path, [resolved]);
        return banks.TryGetValue(resolved, out var b) ? b : new SidFontBank();
    }

    private static Dictionary<string, SidFontBank> ReadProfileBanksFromZip(
        ZipArchive zip,
        string archivePath,
        List<string> profilesToLoad)
    {
        var profileSet = new HashSet<string>(profilesToLoad, StringComparer.OrdinalIgnoreCase);

        // Pre-read compressed/raw JSON entries sequentially (ZipArchive is single-threaded), then deserialize in parallel.
        var entryBuffers = new Dictionary<string, (byte[] Meta, Dictionary<string, byte[]> Profiles)>(StringComparer.OrdinalIgnoreCase);
        string prefix = $"{EntriesDirName}/";
        foreach (var ze in zip.Entries)
        {
            if (!ze.FullName.StartsWith(prefix, StringComparison.Ordinal) || !ze.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                continue;

            string rel = ze.FullName[prefix.Length..];
            int slash = rel.IndexOf('/');
            if (slash <= 0 || slash >= rel.Length - 1)
                continue;

            string folder = rel[..slash];
            string fileName = rel[(slash + 1)..];
            if (fileName.Contains('/') || fileName.Contains('\\') || folder is "." or "..")
                throw new InvalidDataException($"Archive '{archivePath}' contains unsafe entry path '{ze.FullName}'.");

            bool isMeta = string.Equals(fileName, MetaFileName, StringComparison.OrdinalIgnoreCase);
            string? profName = !isMeta ? Path.GetFileNameWithoutExtension(fileName) : null;
            if (!isMeta && (profName is null || !profileSet.Contains(profName)))
                continue;

            if (!entryBuffers.TryGetValue(folder, out var slot))
            {
                slot = ([], new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));
                entryBuffers[folder] = slot;
            }

            byte[] bytes = ReadZipEntryBytes(ze, MaxJsonEntryBytes, archivePath);
            if (isMeta)
            {
                entryBuffers[folder] = (bytes, slot.Profiles);
            }
            else if (profName is not null)
            {
                slot.Profiles[profName] = bytes;
            }
        }

        var bags = profilesToLoad.ToDictionary(
            p => p,
            _ => new ConcurrentBag<SidFontEntry>(),
            StringComparer.OrdinalIgnoreCase);

        Parallel.ForEach(entryBuffers, kv =>
        {
            var (folder, slot) = kv;
            if (slot.Meta.Length == 0)
            {
                if (slot.Profiles.Count > 0)
                    throw new InvalidDataException($"Archive '{archivePath}' entry '{folder}' is missing '{MetaFileName}'.");
                return;
            }
            var meta = JsonSerializer.Deserialize<SidFontEntryMeta>(slot.Meta, SidFontJson.Options)
                ?? throw new InvalidDataException($"Archive '{archivePath}' contains invalid entry metadata in '{folder}'.");

            foreach (var (pName, profBytes) in slot.Profiles)
            {
                var pData = JsonSerializer.Deserialize<SidFontEntryProfileData>(profBytes, SidFontJson.Options)
                    ?? throw new InvalidDataException($"Archive '{archivePath}' contains invalid profile data for '{meta.Id}/{pName}'.");
                bags[pName].Add(meta.ToEntry(pData));
            }
        });

        var profileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in profilesToLoad)
            profileBanks[p] = new SidFontBank { Entries = bags[p].OrderBy(e => e.Id, StringComparer.Ordinal).ToList() };
        return profileBanks;
    }

    public static SidFontFile Load(string path, string? profile = null, bool loadAllProfiles = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"SidFont archive not found: '{path}'", path);

        string fullPath = Path.GetFullPath(path);
        using var archiveStream = OpenArchiveReadStream(fullPath);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

        var manifest = ReadJsonEntry<SidFontManifest>(zip, ManifestEntryName)
            ?? throw new InvalidDataException($"Archive '{fullPath}' does not contain a valid '{ManifestEntryName}'.");
        if (manifest.FormatVersion != FormatVersion)
            throw new InvalidDataException($"Unsupported .sidfont format_version {manifest.FormatVersion} (expected {FormatVersion}).");

        string activeProfile = ResolveRequestedProfile(manifest, profile);
        var profilesToLoad = loadAllProfiles && manifest.Profiles.Count > 0
            ? manifest.Profiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [activeProfile];
        foreach (string p in profilesToLoad)
        {
            if (!SidFontManifest.IsValidProfileKey(p))
                throw new InvalidDataException($"Invalid SidFont profile key '{p}' in '{fullPath}'.");
        }

        var profileBanks = ReadProfileBanksFromZip(zip, fullPath, profilesToLoad);

        var visualsZipEntry = zip.GetEntry(VisualsEntryName);
        List<SidFontVisualRecord> visuals;
        if (visualsZipEntry is not null)
        {
            if (visualsZipEntry.Length > MaxVisualsEntryBytes)
                throw new InvalidDataException($"Archive '{fullPath}' '{VisualsEntryName}' exceeds maximum allowed size ({visualsZipEntry.Length} bytes).");
            using var vs = visualsZipEntry.Open();
            visuals = SidFontVisuals.ReadFrom(vs);
        }
        else
        {
            visuals = [];
        }

        bool isPartial = manifest.Profiles.Count > profilesToLoad.Count;
        var (chip, msVal) = SidFontManifest.ParseProfileKey(activeProfile);
        SidFontEngineInfo? eng = manifest.ProfileEngines is not null
            && manifest.ProfileEngines.TryGetValue(activeProfile, out var pe) ? pe : manifest.Engine;
        SidFontCoverageInfo? cov = manifest.ProfileCoverages is not null
            && manifest.ProfileCoverages.TryGetValue(activeProfile, out var pc) ? pc : manifest.Coverage;

        return new SidFontFile
        {
            Manifest = manifest with { PrimaryChip = chip, Multispeed = msVal, Engine = eng, Coverage = cov },
            Bank = profileBanks.TryGetValue(activeProfile, out var ab) ? ab : new SidFontBank(),
            Visuals = visuals,
            ActiveProfile = activeProfile,
            ProfileBanks = profileBanks,
            IsPartialLoad = isPartial,
            SourcePath = fullPath,
        };
    }

    private static byte[] ReadZipEntryBytes(ZipArchiveEntry ze, long maxBytes, string archivePath)
    {
        if (ze.Length > maxBytes)
            throw new InvalidDataException($"ZIP entry '{ze.FullName}' in '{archivePath}' exceeds size limit ({ze.Length} > {maxBytes} bytes).");

        using var s = ze.Open();
        using var ms = new MemoryStream(ze.Length > 0 && ze.Length <= int.MaxValue ? (int)ze.Length : 0);
        byte[] buf = new byte[81920];
        long total = 0;
        int read;
        while ((read = s.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"ZIP entry '{ze.FullName}' in '{archivePath}' exceeded decompressed size limit ({maxBytes} bytes).");
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Reads only <c>manifest.json</c> from a <c>.sidfont</c> v2 archive without decompressing entries or <c>visuals.bin</c>.
    /// </summary>
    public static SidFontManifest ReadManifestOnly(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"SidFont archive not found: '{path}'", path);

        using var archiveStream = OpenArchiveReadStream(path);
        using var zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

        var manifest = ReadJsonEntry<SidFontManifest>(zip, ManifestEntryName)
            ?? throw new InvalidDataException($"Archive '{path}' does not contain a valid '{ManifestEntryName}'.");
        if (manifest.FormatVersion != FormatVersion)
            throw new InvalidDataException($"Unsupported .sidfont format_version {manifest.FormatVersion} (expected {FormatVersion}).");

        return manifest;
    }

    /// <summary>
    /// Returns true when <paramref name="layer"/> contains at least one explicit SID waveform byte
    /// (<c>FirstWave</c> in <c>0x10..0xDF</c>, a wavetable row with <c>Wave</c> in <c>0x10..0xDF</c>,
    /// or a <c>0xF7</c> row whose <c>Note</c> byte is in <c>0x10..0xDF</c>).
    /// </summary>
    public static bool LayerHasExplicitWaveform(SidFontLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.Genome is null && string.IsNullOrWhiteSpace(layer.GenomeHex))
            return false;

        var g = layer.ResolveGenome();
        if (g.FirstWave is >= 0x10 and <= 0xDF)
            return true;

        int wtCount = Math.Clamp((int)g.WtLen, 0, 16);
        unsafe
        {
            for (int i = 0; i < wtCount; i++)
            {
                byte w = g.WtWave[i];
                if (w is >= 0x10 and <= 0xDF || (w == 0xF7 && g.WtNote[i] is >= 0x10 and <= 0xDF))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Counts entries and individual layers in <paramref name="bank"/> that lack an explicit SID waveform
    /// (<c>NO_WF</c>), which stay silent under strict GT2 hardware parity.
    /// </summary>
    public static (int AffectedEntries, int AffectedLayers) CountNoWaveformLayers(SidFontBank bank)
    {
        ArgumentNullException.ThrowIfNull(bank);
        int affectedEntries = 0;
        int affectedLayers = 0;
        foreach (var entry in bank.Entries)
        {
            bool entryAffected = false;
            foreach (var cell in entry.Cells)
            {
                foreach (var tier in cell.Tiers)
                {
                    foreach (var layer in tier.Layers)
                    {
                        if (!LayerHasExplicitWaveform(layer))
                        {
                            affectedLayers++;
                            entryAffected = true;
                        }
                    }
                }
            }

            if (entryAffected)
                affectedEntries++;
        }

        return (affectedEntries, affectedLayers);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="tier"/> has zero layers or any layer lacks an explicit SID waveform.
    /// </summary>
    public static bool TierHasNoWaveform(SidFontTier tier)
    {
        ArgumentNullException.ThrowIfNull(tier);
        return tier.Layers.Count == 0 || tier.Layers.Any(l => !LayerHasExplicitWaveform(l));
    }

    /// <summary>
    /// Removes duplicate <c>(genome, filter)</c> tiers and Pareto-dominated tiers so cost -&gt; loss
    /// strictly improves by at least a loss-proportional threshold (capped at <paramref name="minGain"/>,
    /// floored at <c>0.002</c> when <paramref name="minGain"/> &gt; 0) over cheaper-or-equal alternatives.
    /// Invalid (<c>!float.IsFinite(Loss)</c>) tiers are always discarded, and <c>NO_WF</c> tiers never
    /// survive or dominate when at least one valid waveform tier exists in <paramref name="candidates"/>.
    /// </summary>
    public static List<SidFontTier> ParetoPruneTiers(IEnumerable<SidFontTier> candidates, float minGain = 0.010f)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var finiteCandidates = candidates.Where(t => float.IsFinite(t.Loss) && t.Loss > 0f).ToList();
        if (finiteCandidates.Count == 0)
            return [];

        bool hasHealthyWaveformTier = finiteCandidates.Any(t => !TierHasNoWaveform(t));
        var waveformValid = hasHealthyWaveformTier
            ? finiteCandidates.Where(t => !TierHasNoWaveform(t)).ToList()
            : finiteCandidates;

        float minLoss = waveformValid.Min(t => t.Loss);
        float minScore = waveformValid.Min(SidFontQualityGate.ComputeCompositeScore);

        // Drop tiers with a measured critical quality defect only when at least one clean, non-catastrophic
        // (or unprofiled non-catastrophic) tier exists, preventing broken high-loss patches (loss 10..133)
        // from locking out dramatically cleaner candidates.
        static bool IsQualityDefective(SidFontTier t) =>
            t.QualityProfile is { } qp && SidFontQualityGate.HasCriticalDefect(qp);
        bool IsViableCleanTier(SidFontTier t) =>
            !IsQualityDefective(t) && !SidFontQualityGate.IsCatastrophicRelativeTo(t, minLoss, minScore);
        bool hasQualityCleanTier = waveformValid.Any(IsViableCleanTier);
        IEnumerable<SidFontTier> validCandidates = hasQualityCleanTier
            ? waveformValid.Where(t => !IsQualityDefective(t))
            : waveformValid;

        // 1. Keep at most one tier per Kind: lowest composite quality score first, tie-breaking by lower WtRows/Voices.
        var bestByKind = validCandidates
            .Select(c => new TierCandidate(c, GetCost(c), BuildLayerSignature(c)))
            .GroupBy(c => c.Tier.Kind ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderBy(c => SidFontQualityGate.ComputeCompositeScore(c.Tier))
                .ThenBy(c => c.Tier.Loss)
                .ThenBy(c => c.Cost.WtRows)
                .ThenBy(c => c.Cost.Voices)
                .First());

        var ordered = bestByKind
            .OrderBy(c => c.Cost.ChipCount)
            .ThenBy(c => c.Cost.Voices)
            .ThenBy(c => c.Cost.MaxVoicesPerChip)
            .ThenBy(c => c.Cost.NeedsFilter)
            .ThenBy(c => c.Cost.WtRows)
            .ThenBy(c => c.Cost.KindRank)
            .ThenBy(c => SidFontQualityGate.ComputeCompositeScore(c.Tier))
            .ToList();

        // 2. Deduplicate identical (genome, filter, detune, vol, chip) signatures across distinct kinds, keeping cheapest.
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);
        var unique = new List<TierCandidate>(ordered.Count);
        foreach (var item in ordered)
        {
            if (seenSignatures.Add(item.Signature))
                unique.Add(item);
        }

        // 3. Keep only Pareto non-dominated tiers achieving meaningful composite quality gain over cheaper-or-equal tiers.
        var kept = new List<TierCandidate>(unique.Count);
        foreach (var cand in unique)
        {
            bool dominated = false;
            foreach (var prev in kept)
            {
                if (!IsCostLessOrEqual(prev.Cost, cand.Cost))
                    continue;

                if (SidFontQualityGate.DoesCheaperTierDominate(prev.Tier, cand.Tier, minGain))
                {
                    dominated = true;
                    break;
                }
            }

            if (!dominated)
                kept.Add(cand);
        }

        return kept.Select(k => k.Tier).ToList();
    }

    /// <summary>
    /// Merges <paramref name="overlayFont"/> into <paramref name="baseFont"/> by entry ID,
    /// protecting <c>user_locked</c> entries when <paramref name="respectUserLock"/> is true
    /// and compacting/remapping <c>visuals.bin</c> records cleanly.
    /// </summary>
    public static SidFontFile MergeEntries(
        SidFontFile baseFont,
        SidFontFile overlayFont,
        bool respectUserLock = true)
    {
        ArgumentNullException.ThrowIfNull(baseFont);
        ArgumentNullException.ThrowIfNull(overlayFont);

        var mergedMap = new Dictionary<string, (SidFontEntry Entry, SidFontFile Source)>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var entry in baseFont.Bank.Entries)
        {
            if (!mergedMap.ContainsKey(entry.Id))
                order.Add(entry.Id);
            mergedMap[entry.Id] = (entry, baseFont);
        }

        foreach (var entry in overlayFont.Bank.Entries)
        {
            if (mergedMap.TryGetValue(entry.Id, out var existing))
            {
                if (respectUserLock && existing.Entry.UserLocked)
                    continue;
                mergedMap[entry.Id] = (entry, overlayFont);
            }
            else
            {
                order.Add(entry.Id);
                mergedMap[entry.Id] = (entry, overlayFont);
            }
        }

        var mergedEntries = new List<SidFontEntry>(order.Count);
        var mergedVisuals = new List<SidFontVisualRecord>();
        var hashToIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (string id in order)
        {
            var (entry, src) = mergedMap[id];
            mergedEntries.Add(CloneEntryWithRemappedVisuals(entry, src.Visuals, mergedVisuals, hashToIndex));
        }

        var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string activeProfile = baseFont.ResolveActiveProfile();
        var mergedBank = new SidFontBank { Entries = mergedEntries };
        var mergedProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        // Preserve sibling profiles from baseFont, remapping their visuals into mergedVisuals.
        foreach (var (pk, pBank) in baseFont.ProfileBanks)
        {
            if (string.Equals(pk, activeProfile, StringComparison.OrdinalIgnoreCase))
                continue;
            var remappedSibling = pBank.Entries
                .Select(e => CloneEntryWithRemappedVisuals(e, baseFont.Visuals, mergedVisuals, hashToIndex))
                .ToList();
            mergedProfileBanks[pk] = new SidFontBank { Entries = remappedSibling };
        }
        mergedProfileBanks[activeProfile] = mergedBank;

        return new SidFontFile
        {
            Manifest = baseFont.Manifest with
            {
                FormatVersion = FormatVersion,
                UpdatedUtc = nowUtc,
                Coverage = ComputeCoverage(mergedEntries),
            },
            Bank = mergedBank,
            Visuals = mergedVisuals,
            ActiveProfile = activeProfile,
            ProfileBanks = mergedProfileBanks,
            IsPartialLoad = baseFont.IsPartialLoad,
            SourcePath = baseFont.SourcePath,
        };
    }

    /// <summary>
    /// Combines multiple <c>.sidfont</c> v2 packs into one multi-profile pack with shared deduplicated visuals,
    /// enforcing identical <c>source_sf2</c> provenance and rejecting duplicate profile keys unless <paramref name="allowOverride"/> is true.
    /// </summary>
    public static SidFontFile MergeProfiles(
        IReadOnlyList<SidFontFile> packs,
        string? id = null,
        string? name = null,
        string? defaultProfile = null,
        bool allowOverride = false)
    {
        ArgumentNullException.ThrowIfNull(packs);
        if (packs.Count < 2)
            throw new ArgumentException("MergeProfiles requires at least two input packs.", nameof(packs));

        SidFontSourceSf2Info? refSf2 = packs[0].Manifest.SourceSf2;
        for (int i = 1; i < packs.Count; i++)
        {
            var curSf2 = packs[i].Manifest.SourceSf2;
            bool match = (refSf2 is null && curSf2 is null)
                || (refSf2 is not null && curSf2 is not null
                    && string.Equals(refSf2.FileName, curSf2.FileName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(refSf2.Sha2561mb, curSf2.Sha2561mb, StringComparison.OrdinalIgnoreCase));
            if (!match)
            {
                throw new InvalidOperationException(
                    $"Cannot merge packs with different source_sf2: '{packs[0].Manifest.Id}' ({refSf2?.FileName ?? "none"}/{refSf2?.Sha2561mb ?? "-"}) vs '{packs[i].Manifest.Id}' ({curSf2?.FileName ?? "none"}/{curSf2?.Sha2561mb ?? "-"}).");
            }
        }

        var mergedBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        var mergedVisuals = new List<SidFontVisualRecord>();
        var hashToIdx = new Dictionary<string, int>(StringComparer.Ordinal);
        var profileEngines = new Dictionary<string, SidFontEngineInfo>(StringComparer.OrdinalIgnoreCase);
        var supportedChips = new List<List<string>>();
        var seenChips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pack in packs)
        {
            if (pack.IsPartialLoad)
                throw new InvalidOperationException($"Cannot merge partially loaded pack '{pack.Manifest.Id}'.");

            foreach (var cp in pack.Manifest.SupportedChipProfiles)
            {
                string key = string.Join("+", cp);
                if (seenChips.Add(key))
                    supportedChips.Add(cp);
            }

            foreach (var (profileKey, bank) in pack.GetAllProfileBanksSnapshot())
            {
                if (!SidFontManifest.IsValidProfileKey(profileKey))
                    throw new InvalidDataException($"Invalid profile key '{profileKey}' in pack '{pack.Manifest.Id}'.");
                if (mergedBanks.ContainsKey(profileKey) && !allowOverride)
                    throw new InvalidOperationException($"Duplicate profile key '{profileKey}' across input packs. Pass --allow-override to replace.");

                var remappedEntries = bank.Entries
                    .Select(e => CloneEntryWithRemappedVisuals(e, pack.Visuals, mergedVisuals, hashToIdx))
                    .ToList();
                mergedBanks[profileKey] = new SidFontBank { Entries = remappedEntries };
                if (pack.Manifest.ProfileEngines is not null && pack.Manifest.ProfileEngines.TryGetValue(profileKey, out var pe))
                    profileEngines[profileKey] = pe;
                else if (pack.Manifest.Engine is not null)
                    profileEngines[profileKey] = pack.Manifest.Engine;
            }
        }

        var orderedProfiles = mergedBanks.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        string defProf = !string.IsNullOrWhiteSpace(defaultProfile) && mergedBanks.ContainsKey(defaultProfile)
            ? orderedProfiles.First(k => string.Equals(k, defaultProfile, StringComparison.OrdinalIgnoreCase))
            : orderedProfiles
                .OrderByDescending(k => SidFontManifest.ParseProfileKey(k).Multispeed)
                .ThenByDescending(k => string.Equals(SidFontManifest.ParseProfileKey(k).Chip, "8580", StringComparison.OrdinalIgnoreCase))
                .ThenBy(k => k, StringComparer.OrdinalIgnoreCase)
                .First();
        var (defChip, defMs) = SidFontManifest.ParseProfileKey(defProf);
        var baseManifest = packs[^1].Manifest;

        return new SidFontFile
        {
            Manifest = baseManifest with
            {
                FormatVersion = FormatVersion,
                Id = id ?? baseManifest.Id,
                Name = name ?? baseManifest.Name,
                PrimaryChip = defChip,
                Multispeed = defMs,
                DefaultProfile = defProf,
                Profiles = orderedProfiles,
                SupportedChipProfiles = supportedChips,
                ProfileEngines = profileEngines.Count > 0 ? profileEngines : null,
            },
            Bank = mergedBanks[defProf],
            Visuals = mergedVisuals,
            ActiveProfile = defProf,
            ProfileBanks = mergedBanks,
        };
    }

    public static SidFontEntry CloneEntryWithRemappedVisuals(
        SidFontEntry entry,
        IReadOnlyList<SidFontVisualRecord> sourceVisuals,
        List<SidFontVisualRecord> targetVisuals,
        Dictionary<string, int>? hashToIndex = null)
    {
        hashToIndex ??= BuildVisualHashIndex(targetVisuals);
        var remappedCells = new List<SidFontCell>(entry.Cells.Count);
        foreach (var cell in entry.Cells)
        {
            int? newVisualId = null;
            if (cell.VisualId is { } vid)
            {
                if (vid < 0 || vid >= sourceVisuals.Count)
                    throw new InvalidDataException($"Entry '{entry.Id}' references out-of-range visual_id {vid} (visuals count={sourceVisuals.Count}).");
                var rec = sourceVisuals[vid];
                string hash = SidFontVisuals.ComputeRecordSha256(rec);
                if (!hashToIndex.TryGetValue(hash, out int existingIdx))
                {
                    existingIdx = targetVisuals.Count;
                    targetVisuals.Add(rec.Clone());
                    hashToIndex[hash] = existingIdx;
                }
                newVisualId = existingIdx;
            }
            remappedCells.Add(cell with { VisualId = newVisualId });
        }

        return entry with { Cells = remappedCells };
    }

    private static Dictionary<string, int> BuildVisualHashIndex(IReadOnlyList<SidFontVisualRecord> visuals)
    {
        var map = new Dictionary<string, int>(visuals.Count, StringComparer.Ordinal);
        for (int i = 0; i < visuals.Count; i++)
        {
            string h = SidFontVisuals.ComputeRecordSha256(visuals[i]);
            map.TryAdd(h, i);
        }
        return map;
    }

    public static SidFontCoverageInfo ComputeCoverage(IReadOnlyList<SidFontEntry> entries)
    {
        int melodic = 0;
        int perc = 0;
        int custom = 0;
        var losses1v = new List<float>();
        var lossesBest = new List<float>();

        foreach (var e in entries)
        {
            if (e.GmProgram.HasValue)
                melodic++;
            else if (e.GmPercNote.HasValue)
                perc++;
            else
                custom++;

            foreach (var cell in e.Cells)
            {
                if (cell.Tiers.Count == 0)
                    continue;

                float bestAny = float.PositiveInfinity;
                float best1v = float.PositiveInfinity;
                foreach (var tier in cell.Tiers)
                {
                    if (tier.Loss < bestAny)
                        bestAny = tier.Loss;
                    if (tier.Voices == 1 && tier.Loss < best1v)
                        best1v = tier.Loss;
                }

                if (float.IsFinite(bestAny))
                    lossesBest.Add(bestAny);
                if (float.IsFinite(best1v))
                    losses1v.Add(best1v);
            }
        }

        return new SidFontCoverageInfo
        {
            MelodicEntries = melodic,
            PercussionEntries = perc,
            CustomEntries = custom,
            MedianLoss1v = ComputeMedian(losses1v),
            MedianLossBest = ComputeMedian(lossesBest),
        };
    }

    /// <summary>
    /// Reclassifies <c>cross_sid_2v</c>/<c>cross_sid_3v</c> tiers that use Ring-Mod/Sync (<c>0x06</c>)
    /// into <c>cross_sid_4v</c>/<c>cross_sid_6v</c> so existing optimizations are preserved honestly,
    /// and strips no-op <c>0x06</c> bits from <c>1V</c> tiers.
    /// </summary>
    public static (SidFontFile File, int Reclassified4v, int Reclassified6v, int Stripped1v) MigrateIllegalRingModTiers(
        SidFontFile font)
    {
        ArgumentNullException.ThrowIfNull(font);

        int reclassified4v = 0;
        int reclassified6v = 0;
        int stripped1v = 0;
        string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        var allBanks = font.GetAllProfileBanksSnapshot();
        var migratedProfileBanks = new Dictionary<string, SidFontBank>(StringComparer.OrdinalIgnoreCase);
        var profileCoverages = font.Manifest.ProfileCoverages is not null
            ? new Dictionary<string, SidFontCoverageInfo>(font.Manifest.ProfileCoverages, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, SidFontCoverageInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var (profileKey, bank) in allBanks)
        {
            var updatedEntries = new List<SidFontEntry>(bank.Entries.Count);
            foreach (var entry in bank.Entries)
            {
                bool entryChanged = false;
                var updatedCells = new List<SidFontCell>(entry.Cells.Count);
                foreach (var cell in entry.Cells)
                {
                    bool cellChanged = false;
                    bool cellStripped = false;
                    var updatedTiers = new List<SidFontTier>(cell.Tiers.Count);
                    foreach (var tier in cell.Tiers)
                    {
                        if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid2v, StringComparison.OrdinalIgnoreCase)
                            && tier.Layers.Any(l => l.HasModBits()))
                        {
                            updatedTiers.Add(tier with { Kind = SidFontTierKinds.CrossSid4v, Voices = 4 });
                            reclassified4v++;
                            cellChanged = true;
                        }
                        else if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid3v, StringComparison.OrdinalIgnoreCase)
                            && tier.Layers.Any(l => l.HasModBits()))
                        {
                            updatedTiers.Add(tier with { Kind = SidFontTierKinds.CrossSid6v, Voices = 6 });
                            reclassified6v++;
                            cellChanged = true;
                        }
                        else if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid4v, StringComparison.OrdinalIgnoreCase)
                            && !tier.Layers.Any(l => l.HasModBits()))
                        {
                            updatedTiers.Add(tier with
                            {
                                Kind = SidFontTierKinds.CrossSid2v,
                                Voices = 2,
                                Layers = [.. tier.Layers.Select(l => l.WithoutModBits())],
                            });
                            reclassified4v++;
                            cellChanged = true;
                        }
                        else if (string.Equals(tier.Kind, SidFontTierKinds.CrossSid6v, StringComparison.OrdinalIgnoreCase)
                            && !tier.Layers.Any(l => l.HasModBits()))
                        {
                            updatedTiers.Add(tier with
                            {
                                Kind = SidFontTierKinds.CrossSid3v,
                                Voices = 3,
                                Layers = [.. tier.Layers.Select(l => l.WithoutModBits())],
                            });
                            reclassified6v++;
                            cellChanged = true;
                        }
                        else if (string.Equals(tier.Kind, SidFontTierKinds.SameChip3v, StringComparison.OrdinalIgnoreCase)
                            && tier.Layers.Count == 2
                            && tier.Layers[1].HasModBits())
                        {
                            updatedTiers.Add(tier with
                            {
                                Layers = [tier.Layers[0], tier.Layers[1].WithoutModBits()],
                                LossBreakdown = null,
                                LoudnessDb = null,
                                SpecDeltaDb = null,
                                SpecCorr2D = null,
                                CrossEvalMatrix = null,
                                QualityProfile = null,
                            });
                            stripped1v++;
                            cellChanged = true;
                            cellStripped = true;
                        }
                        else if ((string.Equals(tier.Kind, SidFontTierKinds.Minimal, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tier.Kind, SidFontTierKinds.Compact, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tier.Kind, SidFontTierKinds.Dry1v, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(tier.Kind, SidFontTierKinds.Filtered1v, StringComparison.OrdinalIgnoreCase)
                                || (string.Equals(tier.Kind, SidFontTierKinds.SameChip2v, StringComparison.OrdinalIgnoreCase) && tier.Layers.Count >= 2)
                                || (string.Equals(tier.Kind, SidFontTierKinds.SameChip3v, StringComparison.OrdinalIgnoreCase) && tier.Layers.Count >= 3))
                            && tier.Layers.Any(l => l.HasModBits()))
                        {
                            updatedTiers.Add(tier with
                            {
                                Layers = [.. tier.Layers.Select(l => l.WithoutModBits())],
                                LossBreakdown = null,
                                LoudnessDb = null,
                                SpecDeltaDb = null,
                                SpecCorr2D = null,
                                CrossEvalMatrix = null,
                                QualityProfile = null,
                            });
                            stripped1v++;
                            cellChanged = true;
                            cellStripped = true;
                        }
                        else
                        {
                            updatedTiers.Add(tier);
                        }
                    }

                    if (cellChanged)
                    {
                        updatedCells.Add(cellStripped
                            ? cell with { Tiers = updatedTiers }
                            : cell with { Tiers = ParetoPruneTiers(updatedTiers) });
                        entryChanged = true;
                    }
                    else
                    {
                        updatedCells.Add(cell);
                    }
                }

                updatedEntries.Add(entryChanged
                    ? entry with { Cells = updatedCells, UpdatedUtc = nowUtc }
                    : entry);
            }

            migratedProfileBanks[profileKey] = new SidFontBank { Entries = updatedEntries };
            profileCoverages[profileKey] = ComputeCoverage(updatedEntries);
        }

        string activeProfile = font.ResolveActiveProfile();
        var migratedBank = migratedProfileBanks[activeProfile];
        var migrated = new SidFontFile
        {
            Manifest = font.Manifest with
            {
                FormatVersion = FormatVersion,
                UpdatedUtc = nowUtc,
                Coverage = profileCoverages[activeProfile],
                ProfileCoverages = profileCoverages,
            },
            Bank = migratedBank,
            Visuals = font.Visuals,
            ActiveProfile = activeProfile,
            ProfileBanks = migratedProfileBanks,
            IsPartialLoad = font.IsPartialLoad,
            SourcePath = font.SourcePath,
        };
        return (migrated, reclassified4v, reclassified6v, stripped1v);
    }

    private static float? ComputeMedian(List<float> values)
    {
        if (values.Count == 0)
            return null;
        values.Sort();
        int mid = values.Count / 2;
        return (values.Count & 1) == 1
            ? values[mid]
            : (values[mid - 1] + values[mid]) * 0.5f;
    }

    private static void WriteJsonEntry<T>(
        ZipArchive zip,
        string entryName,
        T value,
        JsonSerializerOptions options,
        CompressionLevel compressionLevel = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(entryName, compressionLevel);
        using var stream = entry.Open();
        JsonSerializer.Serialize(stream, value, options);
    }

    private static T? ReadJsonEntry<T>(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName);
        if (entry is null)
            return default;
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<T>(stream, SidFontJson.Options);
    }

    private readonly record struct TierCostKey(int ChipCount, int Voices, int MaxVoicesPerChip, int NeedsFilter, int WtRows, int KindRank);
    private sealed record TierCandidate(SidFontTier Tier, TierCostKey Cost, string Signature);

    private static TierCostKey GetCost(SidFontTier tier)
    {
        int chipCount = tier.Chips is { Count: > 0 } ? tier.Chips.Count : 1;
        int voices = Math.Max(1, tier.Voices);
        int maxVoicesPerChip = SidFontTierKinds.ComputeMaxVoicesPerChip(voices, chipCount);
        int needsFilter = tier.NeedsFilter ? 1 : 0;
        int wtRows = tier.TableCost?.WtRows ?? EstimateWtRows(tier);
        int kindRank = SidFontTierKinds.GetOrderRank(tier.Kind);
        return new TierCostKey(chipCount, voices, maxVoicesPerChip, needsFilter, wtRows, kindRank);
    }

    private static bool IsCostLessOrEqual(TierCostKey a, TierCostKey b) =>
        a.ChipCount <= b.ChipCount
        && a.Voices <= b.Voices
        && a.MaxVoicesPerChip <= b.MaxVoicesPerChip
        && a.NeedsFilter <= b.NeedsFilter
        && a.WtRows <= b.WtRows;

    private static int EstimateWtRows(SidFontTier tier)
    {
        if (tier.Layers.Count == 0)
            return 0;
        int max = 0;
        foreach (var layer in tier.Layers)
        {
            if (layer.Genome is { WtRows: { Count: > 0 } rows })
                max = Math.Max(max, rows.Count);
            else if (!string.IsNullOrWhiteSpace(layer.GenomeHex))
            {
                var g = layer.ResolveGenome();
                max = Math.Max(max, g.WtLen);
            }
        }
        return max;
    }

    private static string BuildLayerSignature(SidFontTier tier)
    {
        if (tier.Layers.Count == 0)
            return $"EMPTY:{tier.Voices}:{tier.Kind}";

        var sb = new StringBuilder(tier.Layers.Count * 96 + 8);
        sb.Append(tier.Voices);
        sb.Append('@');
        for (int i = 0; i < tier.Layers.Count; i++)
        {
            if (i > 0) sb.Append('|');
            var l = tier.Layers[i];
            var g = l.ResolveGenome();
            var f = l.ResolveFilter();
            sb.Append(l.Chip.ToLowerInvariant());
            sb.Append(':');
            AppendGenomeKey(sb, in g);
            sb.Append(':');
            AppendFilterKey(sb, in f);
            sb.Append(':');
            sb.Append(Math.Round(l.DetuneCents, 2).ToString(CultureInfo.InvariantCulture));
            sb.Append(':');
            sb.Append(l.LayerVol);
        }
        return sb.ToString();
    }

    private static unsafe void AppendGenomeKey(StringBuilder sb, in NativeSidGenome g)
    {
        NativeSidGenome copy = g;
        sb.Append($"{copy.Ad:X2}{copy.Sr:X2}{copy.GateTimer:X2}{copy.FirstWave:X2}");
        sb.Append($"{copy.HasVib:X2}{copy.VibDelay:X2}{copy.VibCmp:X2}{copy.VibShift:X2}");
        sb.Append($"{copy.WtLen:X2}{(byte)copy.WtLoop:X2}");
        int wtCount = Math.Clamp((int)copy.WtLen, 0, 16);
        for (int i = 0; i < wtCount; i++)
            sb.Append($"{copy.WtWave[i]:X2}{copy.WtNote[i]:X2}");
        sb.Append($"{copy.PtInit:X4}{copy.PtAttTicks:X2}{(byte)copy.PtAttDelta:X2}{copy.PtLfoTicks:X2}{copy.PtLfoSpeed:X2}");
        sb.Append($"{copy.PtLen:X2}{(byte)copy.PtLoop:X2}");
        int ptCount = Math.Clamp((int)copy.PtLen, 0, 16);
        for (int i = 0; i < ptCount; i++)
            sb.Append($"{copy.PtL[i]:X2}{copy.PtR[i]:X2}");
        sb.Append(copy.RingModRatio.ToString("R", CultureInfo.InvariantCulture));
        sb.Append(':');
        sb.Append(copy.ModRatioEnd.ToString("R", CultureInfo.InvariantCulture));
        sb.Append($":{copy.ModSweepTicks:X2}:{copy.MaxGateSec.ToString("R", CultureInfo.InvariantCulture)}:{copy.DurRows}");
    }

    private static unsafe void AppendFilterKey(StringBuilder sb, in NativeFilterSpec f)
    {
        if (f.FiltEnabled == 0)
        {
            sb.Append("NOFLT");
            return;
        }
        NativeFilterSpec copy = f;
        sb.Append($"{copy.FiltEnabled:X2}{copy.FiltMode:X2}{copy.FiltCutoff:X2}{copy.FiltRes:X2}{copy.FiltVoiceMask:X2}");
        sb.Append($"{copy.FiltEnvStart:X2}{copy.FiltEnvTicks:X2}{(byte)copy.FiltEnvStep:X2}{(byte)copy.FiltEnvDelta:X2}");
        sb.Append($"{copy.FiltLfoTicks:X2}{copy.FiltLfoSpeed:X2}");
        if (copy.FiltStage2Delay > 0)
            sb.Append($"{copy.FiltStage2Delay:X2}{copy.FiltStage2Mode:X2}{copy.FiltStage2Cutoff:X2}{copy.FiltStage2ResMask:X2}");
        sb.Append($"{copy.FtLen:X2}{(byte)copy.FtLoop:X2}");
        int ftCount = Math.Clamp((int)copy.FtLen, 0, 16);
        for (int i = 0; i < ftCount; i++)
            sb.Append($"{copy.FtL[i]:X2}{copy.FtR[i]:X2}");
    }
}
