using ChipForge.Core.SidFont;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// CLI command <c>sidfont-sync</c>: incrementally imports and tick-rescales tiers between
/// multispeed profiles (lower-to-higher via <see cref="SidFontCascadeSync.SyncFromLowerMultispeed"/>
/// or higher-to-lower backport via <see cref="SidFontCascadeSync.SyncFromHigherMultispeed"/>),
/// preserving sibling profiles in multi-profile v2 <c>.sidfont</c> archives.
/// </summary>
public static class SidFontSyncCommand
{
    public static int Run(string[] args)
    {
        var ap = ArgParser.Parse(args, new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "force", "no-eval"
        });

        string? basePath = ap.GetString("base");
        string? targetPath = ap.GetString("target");
        string? baseProfile = ap.GetString("base-profile");
        string? targetProfile = ap.GetString("target-profile");
        string? outPath = ap.GetString("out") ?? targetPath;

        if (string.IsNullOrWhiteSpace(basePath) || string.IsNullOrWhiteSpace(targetPath))
        {
            Console.Error.WriteLine("Error: --base <source.sidfont> and --target <target.sidfont> are required.");
            return 1;
        }
        if (!File.Exists(basePath))
        {
            Console.Error.WriteLine($"Error: Base .sidfont not found: '{basePath}'");
            return 1;
        }
        if (!File.Exists(targetPath))
        {
            Console.Error.WriteLine($"Error: Target .sidfont not found: '{targetPath}'");
            return 1;
        }

        SidFontFile baseFont = SidFontArchive.Load(basePath, profile: baseProfile, loadAllProfiles: true);
        SidFontFile targetFont = SidFontArchive.Load(targetPath, profile: targetProfile, loadAllProfiles: true);

        int sourceMs = baseFont.Manifest.Multispeed;
        int targetMs = targetFont.Manifest.Multispeed;
        string resolvedBaseProfile = baseFont.ResolveActiveProfile();
        string resolvedTargetProfile = targetFont.ResolveActiveProfile();

        if (sourceMs <= 0 || targetMs <= 0 || sourceMs == targetMs)
        {
            Console.Error.WriteLine(
                $"Error: Source profile '{resolvedBaseProfile}' ({sourceMs}x) and target profile '{resolvedTargetProfile}' ({targetMs}x) must be positive and have different multispeed.");
            return 1;
        }
        int maxMs = Math.Max(sourceMs, targetMs);
        int minMs = Math.Min(sourceMs, targetMs);
        if (maxMs % minMs != 0)
        {
            Console.Error.WriteLine(
                $"Error: Multispeed ratio between '{resolvedBaseProfile}' ({sourceMs}x) and '{resolvedTargetProfile}' ({targetMs}x) must be an exact integer multiple.");
            return 1;
        }

        bool isDownscale = sourceMs > targetMs;
        bool noEval = ap.HasFlag("no-eval");
        string? sf2Path = ap.GetString("sf2");
        if (string.IsNullOrWhiteSpace(sf2Path) && !noEval && File.Exists(GmBankCommand.DefaultSf2))
            sf2Path = GmBankCommand.DefaultSf2;

        Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?>? reevaluator = null;
        if (!noEval && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            uint rate = (uint)Math.Max(8000, ap.GetInt("rate", 48000));
            reevaluator = SidFontBuilderService.CreateCascadeReevaluator(
                sf2Path,
                targetFont.Manifest.PrimaryChip,
                targetMs,
                rate);
        }

        if (isDownscale && reevaluator is null)
        {
            Console.Error.WriteLine(
                $"Error: Downscaling {resolvedBaseProfile} ({sourceMs}x) -> {resolvedTargetProfile} ({targetMs}x) requires SF2 re-evaluation (pass --sf2 <path> and do not use --no-eval).");
            return 1;
        }

        Action<int, int, string> onProgress = (done, total, entryName) =>
        {
            if (done == 1 || done == total || done % 50 == 0)
                Console.WriteLine($"  [{done}/{total}] {entryName}");
        };

        bool force = ap.HasFlag("force");
        int workers = Math.Clamp(ap.GetInt("workers", Math.Max(1, Environment.ProcessorCount)), 1, Math.Max(1, Environment.ProcessorCount));
        Console.WriteLine(
            $"Syncing '{resolvedBaseProfile}' ({sourceMs}x) -> '{resolvedTargetProfile}' ({targetMs}x) " +
            $"[mode={(isDownscale ? "higher->lower" : "lower->higher")}, force={force}, eval={(reevaluator is not null)}, workers={workers}]...");

        SidFontCascadeSyncResult result = isDownscale
            ? SidFontCascadeSync.SyncFromHigherMultispeed(
                baseFont,
                targetFont,
                reevaluator!,
                forceReimport: force,
                onProgress: onProgress,
                maxDegreeOfParallelism: workers)
            : SidFontCascadeSync.SyncFromLowerMultispeed(
                baseFont,
                targetFont,
                reevaluator,
                forceReimport: force,
                onProgress: onProgress,
                maxDegreeOfParallelism: workers);

        SidFontArchive.Save(outPath!, result.File);

        var s = result.Stats;
        Console.WriteLine($"Synced {resolvedBaseProfile} ({s.SourceMultispeed}x) -> {resolvedTargetProfile} ({s.TargetMultispeed}x) into '{outPath}':");
        Console.WriteLine($"  Imported new      : {s.ImportedNewTiers}");
        Console.WriteLine($"  Updated inherited : {s.UpdatedInheritedTiers}");
        Console.WriteLine($"  Replaced (better) : {s.ReplacedNativeWithBetterTiers}");
        Console.WriteLine($"  Skipped unchanged : {s.SkippedUnchangedTiers}");
        Console.WriteLine($"  Kept better target: {s.KeptBetterExistingTiers}");
        Console.WriteLine($"  Skipped locked    : {s.SkippedLockedEntries}");
        return 0;
    }

    public static int RunMigrateRm(string[] args)
    {
        if (args.Length == 0 || string.IsNullOrWhiteSpace(args[0]) || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: sidfont-migrate-rm <file.sidfont>");
            return 1;
        }

        string path = args[0];
        SidFontFile font = SidFontArchive.Load(path);
        var (migrated, r4v, r6v, s1v) = SidFontArchive.MigrateIllegalRingModTiers(font);
        SidFontArchive.Save(path, migrated);
        Console.WriteLine($"Migrated '{path}':");
        Console.WriteLine($"  cross_sid_2v -> cross_sid_4v : {r4v}");
        Console.WriteLine($"  cross_sid_3v -> cross_sid_6v : {r6v}");
        Console.WriteLine($"  1V 0x06 stripped             : {s1v}");
        return 0;
    }
}
