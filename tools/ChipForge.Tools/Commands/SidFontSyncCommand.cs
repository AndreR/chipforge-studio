using ChipForge.Core.SidFont;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// CLI command <c>sidfont-sync</c>: incrementally imports and tick-rescales tiers from a lower-multispeed
/// <c>.sidfont</c> pack (e.g. <c>1x</c>) into a higher-multispeed target pack (e.g. <c>2x</c> or <c>4x</c>).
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
        string? outPath = ap.GetString("out") ?? targetPath;

        if (string.IsNullOrWhiteSpace(basePath) || string.IsNullOrWhiteSpace(targetPath))
        {
            Console.Error.WriteLine("Error: --base <lower_ms.sidfont> and --target <higher_ms.sidfont> are required.");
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

        SidFontFile baseFont = SidFontArchive.Load(basePath);
        SidFontFile targetFont = SidFontArchive.Load(targetPath);

        string? sf2Path = ap.GetString("sf2");
        if (string.IsNullOrWhiteSpace(sf2Path) && !ap.HasFlag("no-eval") && File.Exists(GmBankCommand.DefaultSf2))
            sf2Path = GmBankCommand.DefaultSf2;

        Func<SidFontEntry, SidFontCell, SidFontTier, (float Loss, SidFontLossBreakdown? Breakdown)?>? reevaluator = null;
        if (!ap.HasFlag("no-eval") && !string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
        {
            uint rate = (uint)Math.Max(8000, ap.GetInt("rate", 48000));
            reevaluator = SidFontBuilderService.CreateCascadeReevaluator(
                sf2Path,
                targetFont.Manifest.PrimaryChip,
                targetFont.Manifest.Multispeed,
                rate);
        }

        bool force = ap.HasFlag("force");
        SidFontCascadeSyncResult result = SidFontCascadeSync.SyncFromLowerMultispeed(
            baseFont,
            targetFont,
            reevaluator,
            forceReimport: force);

        SidFontArchive.Save(outPath!, result.File);

        var s = result.Stats;
        Console.WriteLine($"Synced {s.SourceMultispeed}x -> {s.TargetMultispeed}x into '{outPath}':");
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
