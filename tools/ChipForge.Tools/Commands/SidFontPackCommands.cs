using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ChipForge.Core.SidFont;

namespace ChipForge.Tools.Commands;

/// <summary>
/// Implements <c>sidfont-unpack</c>, <c>sidfont-pack</c>, <c>sidfont-sync-assets</c>,
/// <c>sidfont-bundle-assets</c>, and <c>sidfont-merge-profiles</c> for <c>.sidfont</c> v2 workflows.
/// </summary>
public static class SidFontPackCommands
{
    public const string DefaultVisualStore = ".cache/sidfont-visuals";

    private static string ResolveDefaultVisualStore()
    {
        var dir = new DirectoryInfo(Environment.CurrentDirectory);
        for (int i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "sidfonts-src")))
                return Path.Combine(dir.FullName, DefaultVisualStore);
        }
        return DefaultVisualStore;
    }

    public static int RunUnpack(string[] args)
    {
        string? inPath = null;
        string? outDir = null;
        string visualStore = ResolveDefaultVisualStore();
        string? releaseTag = null;
        string? bundleFile = null;
        string? bundleSha = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--in": inPath = RequireValue(args, ref i, "--in"); break;
                case "--out": outDir = RequireValue(args, ref i, "--out"); break;
                case "--visual-store": visualStore = RequireValue(args, ref i, "--visual-store"); break;
                case "--release-tag": releaseTag = RequireValue(args, ref i, "--release-tag"); break;
                case "--bundle-file": bundleFile = RequireValue(args, ref i, "--bundle-file"); break;
                case "--bundle-sha256": bundleSha = RequireValue(args, ref i, "--bundle-sha256"); break;
                default: throw new ArgumentException($"Unknown option '{args[i]}' for sidfont-unpack.");
            }
        }

        if (string.IsNullOrWhiteSpace(inPath) || string.IsNullOrWhiteSpace(outDir))
            throw new ArgumentException("sidfont-unpack requires --in <file.sidfont> and --out <dir>.");

        var file = SidFontArchive.Load(inPath, loadAllProfiles: true);
        var (_, _, nextHashes) = SidFontArchive.CompactVisualsMultiProfile(file.GetAllProfileBanksSnapshot(), file.Visuals);

        // Preserve release_tag/bundle_file/bundle_sha256 ONLY if the visual hash set is unchanged
        // (never overwrite an explicitly supplied --bundle-sha256 CLI flag).
        string lockPath = Path.Combine(outDir, SidFontArchive.VisualsLockFileName);
        if (releaseTag is null && File.Exists(lockPath))
        {
            var prev = SidFontArchive.ReadVisualLock(outDir);
            bool sameVisualSet = prev.VisualHashes.SequenceEqual(nextHashes, StringComparer.OrdinalIgnoreCase);
            releaseTag = prev.ReleaseTag;
            bundleFile ??= prev.BundleFile;
            if (sameVisualSet)
                bundleSha ??= prev.BundleSha256;
        }

        var lockObj = SidFontArchive.SaveDirectory(outDir, file, visualStore, releaseTag, bundleFile, bundleSha);
        Console.WriteLine($"Unpacked '{inPath}' -> '{outDir}' (profiles={string.Join(",", file.Manifest.Profiles)}, visuals={lockObj.VisualHashes.Count}, store='{visualStore}').");
        return 0;
    }

    public static int RunPack(string[] args)
    {
        string? srcDir = null;
        string? outPath = null;
        string visualStore = ResolveDefaultVisualStore();
        string repoSlug = SidFontAssetSync.DefaultRepoSlug;
        string? bundlePath = null;
        bool noSync = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--src": srcDir = RequireValue(args, ref i, "--src"); break;
                case "--out": outPath = RequireValue(args, ref i, "--out"); break;
                case "--visual-store": visualStore = RequireValue(args, ref i, "--visual-store"); break;
                case "--repo": repoSlug = RequireValue(args, ref i, "--repo"); break;
                case "--bundle": bundlePath = RequireValue(args, ref i, "--bundle"); break;
                case "--no-sync": noSync = true; break;
                default: throw new ArgumentException($"Unknown option '{args[i]}' for sidfont-pack.");
            }
        }

        if (string.IsNullOrWhiteSpace(srcDir) || string.IsNullOrWhiteSpace(outPath))
            throw new ArgumentException("sidfont-pack requires --src <dir> and --out <file.sidfont>.");

        string lockPath = Path.Combine(srcDir, SidFontArchive.VisualsLockFileName);
        if (!noSync && File.Exists(lockPath))
        {
            var lockObj = SidFontArchive.ReadVisualLock(srcDir);
            int synced = SidFontAssetSync.SyncFromLockAsync(lockObj, visualStore, repoSlug, bundlePath).GetAwaiter().GetResult();
            if (synced > 0)
                Console.WriteLine($"Synced {synced} visual record(s) into '{visualStore}'.");
        }

        var file = SidFontArchive.LoadDirectory(srcDir, visualStore, loadAllProfiles: true, requireVisuals: true);
        SidFontArchive.Save(outPath, file, CompressionLevel.Optimal);
        long bytes = new FileInfo(outPath).Length;
        Console.WriteLine($"Packed '{srcDir}' -> '{outPath}' ({bytes / (1024.0 * 1024.0):F2} MiB, profiles={string.Join(",", file.Manifest.Profiles)}, visuals={file.Visuals.Count}).");
        return 0;
    }

    public static int RunSyncAssets(string[] args)
    {
        string srcRoot = "sidfonts-src";
        string visualStore = ResolveDefaultVisualStore();
        string repoSlug = SidFontAssetSync.DefaultRepoSlug;
        string? bundlePath = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--src-root": srcRoot = RequireValue(args, ref i, "--src-root"); break;
                case "--visual-store": visualStore = RequireValue(args, ref i, "--visual-store"); break;
                case "--repo": repoSlug = RequireValue(args, ref i, "--repo"); break;
                case "--bundle": bundlePath = RequireValue(args, ref i, "--bundle"); break;
                default: throw new ArgumentException($"Unknown option '{args[i]}' for sidfont-sync-assets.");
            }
        }

        if (!Directory.Exists(srcRoot))
        {
            Console.WriteLine($"No sidfonts-src directory found at '{srcRoot}'.");
            return 0;
        }

        int totalSynced = 0;
        foreach (string dir in Directory.GetDirectories(srcRoot).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string lockPath = Path.Combine(dir, SidFontArchive.VisualsLockFileName);
            if (!File.Exists(lockPath))
                continue;
            var lockObj = SidFontArchive.ReadVisualLock(dir);
            int synced = SidFontAssetSync.SyncFromLockAsync(lockObj, visualStore, repoSlug, bundlePath).GetAwaiter().GetResult();
            totalSynced += synced;
            var missing = SidFontAssetSync.FindMissingHashes(visualStore, lockObj.VisualHashes);
            Console.WriteLine($"  {Path.GetFileName(dir)}: {lockObj.VisualHashes.Count} visuals, synced={synced}, missing={missing.Count}");
        }

        Console.WriteLine($"Total synced visual records: {totalSynced}");
        return 0;
    }

    public static int RunBundleAssets(string[] args)
    {
        string srcRoot = "sidfonts-src";
        string visualStore = ResolveDefaultVisualStore();
        string? outBundle = null;
        string? releaseTag = null;
        string? explicitBundleSha = null;
        bool updateLocks = false;
        bool updateLocksOnly = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--src-root": srcRoot = RequireValue(args, ref i, "--src-root"); break;
                case "--visual-store": visualStore = RequireValue(args, ref i, "--visual-store"); break;
                case "--out": outBundle = RequireValue(args, ref i, "--out"); break;
                case "--release-tag": releaseTag = RequireValue(args, ref i, "--release-tag"); break;
                case "--bundle-sha256": explicitBundleSha = RequireValue(args, ref i, "--bundle-sha256"); break;
                case "--update-locks": updateLocks = true; break;
                case "--update-locks-only": updateLocks = true; updateLocksOnly = true; break;
                default: throw new ArgumentException($"Unknown option '{args[i]}' for sidfont-bundle-assets.");
            }
        }

        if (string.IsNullOrWhiteSpace(outBundle))
            throw new ArgumentException("sidfont-bundle-assets requires --out <bundle.sdfvb>.");
        if (!Directory.Exists(srcRoot))
            throw new DirectoryNotFoundException($"SidFont source root directory not found: '{srcRoot}'.");

        var allHashes = new HashSet<string>(StringComparer.Ordinal);
        var lockDirs = new List<string>();
        foreach (string dir in Directory.GetDirectories(srcRoot).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string lockPath = Path.Combine(dir, SidFontArchive.VisualsLockFileName);
            if (!File.Exists(lockPath))
                continue;
            lockDirs.Add(dir);
            var lockObj = SidFontArchive.ReadVisualLock(dir);
            foreach (string h in lockObj.VisualHashes)
            {
                string norm = (h ?? string.Empty).Trim().ToLowerInvariant();
                if (!SidFontManifest.IsValidSha256Hex(norm))
                    throw new InvalidDataException($"Invalid visual SHA-256 '{h}' in '{lockPath}'.");
                allHashes.Add(norm);
            }
        }

        string bundleSha;
        string bundleFileName = Path.GetFileName(outBundle);
        if (updateLocksOnly)
        {
            bundleSha = !string.IsNullOrWhiteSpace(explicitBundleSha)
                ? explicitBundleSha.Trim().ToLowerInvariant()
                : SidFontAssetSync.ComputeFileSha256(outBundle);
            if (!SidFontManifest.IsValidSha256Hex(bundleSha))
                throw new InvalidDataException($"Invalid bundle SHA-256 '{bundleSha}'.");
        }
        else
        {
            bundleSha = SidFontAssetSync.CreateBundle(visualStore, allHashes, outBundle, CompressionLevel.SmallestSize);
            long bundleBytes = new FileInfo(outBundle).Length;
            Console.WriteLine($"Created visual bundle '{outBundle}' ({allHashes.Count} unique records, {bundleBytes / (1024.0 * 1024.0):F2} MiB, sha256={bundleSha}).");
        }

        if (updateLocks)
        {
            foreach (string dir in lockDirs)
            {
                var lockObj = SidFontArchive.ReadVisualLock(dir);
                var updated = lockObj with
                {
                    ReleaseTag = releaseTag ?? lockObj.ReleaseTag,
                    BundleFile = bundleFileName,
                    BundleSha256 = bundleSha,
                };
                string lockPath = Path.Combine(dir, SidFontArchive.VisualsLockFileName);
                string json = JsonSerializer.Serialize(updated, SidFontJson.Options).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
                WriteFileAtomic(lockPath, json);
            }
            Console.WriteLine($"Updated {lockDirs.Count} visuals.lock.json file(s).");
        }
        return 0;
    }

    public static int RunMergeProfiles(string[] args)
    {
        var inputs = new List<string>();
        string? outPath = null;
        string? id = null;
        string? name = null;
        string? defaultProfile = null;
        bool allowOverride = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--in": inputs.Add(RequireValue(args, ref i, "--in")); break;
                case "--out": outPath = RequireValue(args, ref i, "--out"); break;
                case "--id": id = RequireValue(args, ref i, "--id"); break;
                case "--name": name = RequireValue(args, ref i, "--name"); break;
                case "--default-profile": defaultProfile = RequireValue(args, ref i, "--default-profile"); break;
                case "--allow-override": allowOverride = true; break;
                default: throw new ArgumentException($"Unknown option '{args[i]}' for sidfont-merge-profiles.");
            }
        }

        if (inputs.Count < 2 || string.IsNullOrWhiteSpace(outPath))
            throw new ArgumentException("sidfont-merge-profiles requires at least two --in <pack.sidfont> arguments and --out <merged.sidfont>.");

        var loaded = inputs.Select(p => SidFontArchive.Load(p, loadAllProfiles: true)).ToList();
        var merged = SidFontArchive.MergeProfiles(loaded, id, name, defaultProfile, allowOverride);

        SidFontArchive.Save(outPath, merged, CompressionLevel.Optimal);
        long bytes = new FileInfo(outPath).Length;
        Console.WriteLine($"Merged {inputs.Count} packs -> '{outPath}' ({bytes / (1024.0 * 1024.0):F2} MiB, profiles={string.Join(",", merged.Manifest.Profiles)}, default={merged.Manifest.DefaultProfile}, unique_visuals={merged.Visuals.Count}).");
        return 0;
    }

    private static void WriteFileAtomic(string path, string content)
    {
        string tmp = $"{path}.tmp.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp))
                File.Delete(tmp);
            throw;
        }
    }

    private static string RequireValue(string[] args, ref int idx, string flag)
    {
        if (idx + 1 >= args.Length)
            throw new ArgumentException($"Option '{flag}' requires a value.");
        return args[++idx];
    }
}
