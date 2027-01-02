using System.Diagnostics;
using System.Globalization;

namespace ChipForge.Core.SidFont;

/// <summary>
/// Shared CLI argument parser and execution runner for <c>sidfont-sync</c> (<c>ChipForge.Tools</c>)
/// and <c>sidfont-backport</c> (<c>ChipForge.Cli</c>), routing both through <see cref="SidFontCascadeSync"/>.
/// </summary>
public static class SidFontSyncCliRunner
{
    public static int Run(string[] args, bool backportOnly = false)
    {
        string? sourcePath = null;
        string? targetPath = null;
        string? sourceProfile = null;
        string? targetProfile = null;
        string? sf2Path = null;
        string? outPath = null;
        bool force = false;
        bool noEval = false;
        bool upgradeLegacyLoss = false;
        bool preserveExistingCells = false;
        uint rate = 48_000;
        int workers = Math.Max(1, Environment.ProcessorCount);

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"Unknown or incomplete option: {a}");
                return 1;
            }

            string key = a[2..];
            string? inlineVal = null;
            int eq = key.IndexOf('=');
            if (eq >= 0)
            {
                inlineVal = key[(eq + 1)..];
                key = key[..eq];
            }

            string? TakeValue()
            {
                if (inlineVal is not null)
                    return inlineVal;
                return (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    ? args[++i]
                    : null;
            }

            switch (key.ToLowerInvariant())
            {
                case "source":
                case "base":
                    if (TakeValue() is not { } srcVal) { Console.Error.WriteLine($"Unknown or incomplete option: {a}"); return 1; }
                    sourcePath = srcVal;
                    break;
                case "target":
                    if (TakeValue() is not { } tgtVal) { Console.Error.WriteLine($"Unknown or incomplete option: {a}"); return 1; }
                    targetPath = tgtVal;
                    break;
                case "source-profile":
                case "base-profile":
                    if (TakeValue() is not { } spVal) { Console.Error.WriteLine($"Unknown or incomplete option: {a}"); return 1; }
                    sourceProfile = spVal;
                    break;
                case "target-profile":
                    if (TakeValue() is not { } tpVal) { Console.Error.WriteLine($"Unknown or incomplete option: {a}"); return 1; }
                    targetProfile = tpVal;
                    break;
                case "sf2":
                    if (TakeValue() is not { } sf2Val) { Console.Error.WriteLine($"Unknown or incomplete option: {a}"); return 1; }
                    sf2Path = sf2Val;
                    break;
                case "out":
                    if (TakeValue() is not { } outVal) { Console.Error.WriteLine($"Unknown or incomplete option: {a}"); return 1; }
                    outPath = outVal;
                    break;
                case "workers":
                    if (TakeValue() is not { } wVal || !int.TryParse(wVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedW) || parsedW < 1)
                    {
                        Console.Error.WriteLine($"Invalid value for --workers (expected positive integer): {a}");
                        return 1;
                    }
                    workers = Math.Clamp(parsedW, 1, Math.Max(1, Environment.ProcessorCount));
                    break;
                case "rate" when !backportOnly:
                    if (TakeValue() is not { } rVal || !int.TryParse(rVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedRate))
                    {
                        Console.Error.WriteLine($"Unknown or incomplete option: {a}");
                        return 1;
                    }
                    rate = (uint)Math.Max(8000, parsedRate);
                    break;
                case "no-eval" when !backportOnly:
                    noEval = inlineVal is null || !string.Equals(inlineVal, "false", StringComparison.OrdinalIgnoreCase);
                    break;
                case "force":
                    force = inlineVal is null || !string.Equals(inlineVal, "false", StringComparison.OrdinalIgnoreCase);
                    break;
                case "upgrade-legacy-loss":
                    upgradeLegacyLoss = inlineVal is null || !string.Equals(inlineVal, "false", StringComparison.OrdinalIgnoreCase);
                    break;
                case "preserve-existing-cells":
                    preserveExistingCells = inlineVal is null || !string.Equals(inlineVal, "false", StringComparison.OrdinalIgnoreCase);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete option: {a}");
                    return 1;
            }
        }

        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetPath) || (backportOnly && string.IsNullOrWhiteSpace(sf2Path)))
        {
            Console.Error.WriteLine(backportOnly
                ? "Usage: ChipForge.Cli sidfont-backport --source <high.sidfont> --target <low.sidfont> --sf2 <file.sf2> [--source-profile <key>] [--target-profile <key>] [--out <out.sidfont>] [--workers N] [--force]"
                : "Error: --base <source.sidfont> and --target <target.sidfont> are required.");
            return 1;
        }

        if (!File.Exists(sourcePath))
        {
            Console.Error.WriteLine($"Error: Base .sidfont not found: '{sourcePath}'");
            return 1;
        }
        if (!File.Exists(targetPath))
        {
            Console.Error.WriteLine($"Error: Target .sidfont not found: '{targetPath}'");
            return 1;
        }

        outPath ??= targetPath;
        SidFontFile sourceFont = SidFontArchive.Load(sourcePath, profile: sourceProfile, loadAllProfiles: false);
        SidFontFile targetFont = SidFontArchive.Load(targetPath, profile: targetProfile, loadAllProfiles: true);

        int sourceMs = sourceFont.Manifest.Multispeed;
        int targetMs = targetFont.Manifest.Multispeed;
        string resolvedSourceProfile = sourceFont.ResolveActiveProfile();
        string resolvedTargetProfile = targetFont.ResolveActiveProfile();

        if (sourceMs <= 0 || targetMs <= 0 || sourceMs == targetMs)
        {
            Console.Error.WriteLine(
                $"Error: Source profile '{resolvedSourceProfile}' ({sourceMs}x) and target profile '{resolvedTargetProfile}' ({targetMs}x) must be positive and have different multispeed.");
            return 1;
        }

        int maxMs = Math.Max(sourceMs, targetMs);
        int minMs = Math.Min(sourceMs, targetMs);
        if (maxMs % minMs != 0)
        {
            Console.Error.WriteLine(
                $"Error: Multispeed ratio between '{resolvedSourceProfile}' ({sourceMs}x) and '{resolvedTargetProfile}' ({targetMs}x) must be an exact integer multiple.");
            return 1;
        }

        bool isDownscale = sourceMs > targetMs;
        if (backportOnly && !isDownscale)
        {
            Console.Error.WriteLine(
                $"Error: Backport requires source multispeed ({sourceMs}x) > target multispeed ({targetMs}x).");
            return 1;
        }

        if (!backportOnly && string.IsNullOrWhiteSpace(sf2Path) && !noEval)
        {
            string? envSf2 = Environment.GetEnvironmentVariable("CHIPFORGE_DEFAULT_SF2");
            if (!string.IsNullOrWhiteSpace(envSf2) && File.Exists(envSf2))
                sf2Path = envSf2;
        }

        Func<SidFontEntry, SidFontCell, SidFontTier, SidFontCascadeEvalResult?>? reevaluator = null;
        if (!noEval && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            reevaluator = SidFontBuilderService.CreateCascadeReevaluator(
                sf2Path,
                targetFont.Manifest.PrimaryChip,
                targetMs,
                rate);
        }

        if (isDownscale && reevaluator is null)
        {
            Console.Error.WriteLine(
                $"Error: Downscaling {resolvedSourceProfile} ({sourceMs}x) -> {resolvedTargetProfile} ({targetMs}x) requires SF2 re-evaluation (pass --sf2 <path> and do not use --no-eval).");
            return 1;
        }
        if (upgradeLegacyLoss && reevaluator is null)
        {
            Console.Error.WriteLine(
                "Error: --upgrade-legacy-loss requires SF2 re-evaluation (pass --sf2 <path> and do not use --no-eval).");
            return 1;
        }

        Console.WriteLine(
            $"Syncing '{resolvedSourceProfile}' ({sourceMs}x) -> '{resolvedTargetProfile}' ({targetMs}x) " +
            $"[mode={(isDownscale ? "higher->lower" : "lower->higher")}, force={force}, eval={(reevaluator is not null)}, upgradeLegacy={upgradeLegacyLoss}, preserveExisting={preserveExistingCells}, workers={workers}]...");

        Action<int, int, string> onProgress = (done, total, entryName) =>
        {
            if (done == 1 || done == total || done % 25 == 0)
                Console.WriteLine($"  [{done}/{total}] {entryName}");
        };

        var sw = Stopwatch.StartNew();
        SidFontCascadeSyncResult result = isDownscale
            ? SidFontCascadeSync.SyncFromHigherMultispeed(
                sourceFont,
                targetFont,
                reevaluator!,
                forceReimport: force,
                onProgress: onProgress,
                maxDegreeOfParallelism: workers,
                upgradeLegacyLoss: upgradeLegacyLoss,
                preserveExistingCells: preserveExistingCells)
            : SidFontCascadeSync.SyncFromLowerMultispeed(
                sourceFont,
                targetFont,
                reevaluator,
                forceReimport: force,
                onProgress: onProgress,
                maxDegreeOfParallelism: workers,
                upgradeLegacyLoss: upgradeLegacyLoss,
                preserveExistingCells: preserveExistingCells);
        sw.Stop();

        SidFontArchive.Save(outPath, result.File);

        var s = result.Stats;
        Console.WriteLine($"Synced {resolvedSourceProfile} ({s.SourceMultispeed}x) -> {resolvedTargetProfile} ({s.TargetMultispeed}x) in {sw.Elapsed.TotalSeconds:F1}s into '{outPath}':");
        Console.WriteLine($"  Imported new      : {s.ImportedNewTiers}");
        Console.WriteLine($"  Updated inherited : {s.UpdatedInheritedTiers}");
        Console.WriteLine($"  Replaced (better) : {s.ReplacedNativeWithBetterTiers}");
        Console.WriteLine($"  Upgraded legacy   : {s.UpgradedLegacyTiers}");
        Console.WriteLine($"  Skipped unchanged  : {s.SkippedUnchangedTiers}");
        Console.WriteLine($"  Skipped implausible: {s.SkippedImplausibleTiers}");
        Console.WriteLine($"  Kept better target : {s.KeptBetterExistingTiers}");
        Console.WriteLine($"  Skipped locked     : {s.SkippedLockedEntries}");
        Console.WriteLine($"  Skipped locked cell: {s.SkippedLockedCells}");
        Console.WriteLine($"  Skipped preserved  : {s.SkippedPreservedCells}");
        return 0;
    }
}
