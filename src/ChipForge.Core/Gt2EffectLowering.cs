namespace ChipForge.Core;

/// <summary>
/// Lowers ChipForge-extended pattern FX (<c>0xy</c> inline arpeggio, <c>Gxx</c> note delay,
/// <c>Sxx</c> note cut) into standard GoatTracker 2 GTS5 opcodes (<c>0x00..0x0F</c>) and
/// deduplicated WTBL/instrument entries prior to <c>.sng</c> / <c>.sid</c> export.
/// Live preview in <c>audio_player.rs</c> executes the raw opcodes natively without lowering.
/// </summary>
public static partial class Gt2EffectLowering
{
    public static (List<InstrumentDef> Instruments, List<List<TrackerRow>> Patterns, SongTables Tables)
        LowerForSngExport(
            IReadOnlyList<InstrumentDef> instruments,
            IReadOnlyList<List<TrackerRow>> patterns,
            SongTables tables,
            IReadOnlyList<IReadOnlyList<byte[]>>? subtuneOrders = null,
            Action<string>? warn = null,
            bool reserveEmptyForTripleSid = false)
    {
        if (!HasExtendedFx(patterns))
            return ([.. instruments], [.. patterns], tables);

        var ctx = new LoweringContext(instruments, patterns, tables, reserveEmptyForTripleSid);

        if (subtuneOrders is { Count: > 0 })
        {
            LowerSubtuneOrders(ctx, subtuneOrders);
        }
        else
        {
            var seqState = new ChannelLowerState(ctx.DefaultInstId, false, 0);
            int curTempoTicks = 6;
            for (int p = 0; p < ctx.OrigPatterns.Count; p++)
                (ctx.OutPatterns[p], seqState) = LowerPattern(ctx, ctx.OrigPatterns[p], p, seqState, ref curTempoTicks, maxTempoByPatRow: null);
        }

        EmitLoweringWarnings(ctx, warn);
        return (ctx.OutInsts, ctx.OutPatterns, ctx.OutTables);
    }

    private static bool HasExtendedFx(IReadOnlyList<List<TrackerRow>> patterns)
    {
        for (int p = 0; p < patterns.Count; p++)
        {
            var pat = patterns[p];
            for (int r = 0; r < pat.Count; r++)
            {
                var cell = pat[r];
                if ((cell.Cmd == Gt2Constants.CmdArpeggio && cell.Data != 0)
                    || cell.Cmd >= Gt2Constants.CmdNoteDelay)
                {
                    return true;
                }
            }
        }
        return false;
    }
}
