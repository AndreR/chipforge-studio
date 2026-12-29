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
}
