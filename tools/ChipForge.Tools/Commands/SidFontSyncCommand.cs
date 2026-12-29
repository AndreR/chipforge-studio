using ChipForge.Core.SidFont;

namespace ChipForge.Tools.Commands;

/// <summary>
/// CLI command <c>sidfont-sync</c>: incrementally imports and tick-rescales tiers between
/// multispeed profiles (lower-to-higher via <see cref="SidFontCascadeSync.SyncFromLowerMultispeed"/>
/// or higher-to-lower backport via <see cref="SidFontCascadeSync.SyncFromHigherMultispeed"/>),
/// preserving sibling profiles in multi-profile v2 <c>.sidfont</c> archives.
/// </summary>
public static class SidFontSyncCommand
{
    public static int Run(string[] args) =>
        SidFontSyncCliRunner.Run(args, backportOnly: false);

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
