using System.Text;
using ChipForge.Core;
using ChipForge.Core.Autotune;

namespace ChipForge.Tools.Common;

/// <summary>
/// Faithful conversion from GoatTracker 2 <see cref="InstrumentDef"/> + <see cref="SongTables"/>
/// to native <see cref="NativeSidGenome"/> and <see cref="NativeFilterSpec"/>.
/// </summary>
public static class InstrumentGenomes
{
    public static (NativeSidGenome Genome, NativeFilterSpec Filter, bool Approximate, string Notes)
        FromInstrument(InstrumentDef ins, SongTables tables, int multispeed = 1) =>
        GenomeTables.ReadGenomeDetailed(ins, tables, multispeed);

    public static unsafe string FormatGenomeSummary(InstrumentDef ins, NativeSidGenome g, NativeFilterSpec f, bool approx, string notes)
    {
        var sb = new StringBuilder();
        sb.Append($"[{ins.Id,2}] {ins.Name,-16} ");
        sb.Append($"AD=0x{g.Ad:X2} SR=0x{g.Sr:X2} GT=0x{g.GateTimer:X2} FW=0x{g.FirstWave:X2} | ");
        sb.Append("WT=[");
        for (int i = 0; i < g.WtLen; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append($"({g.WtWave[i]:X2}:{g.WtNote[i]:X2})");
        }
        sb.Append($"] loop={g.WtLoop} | ");
        sb.Append($"PT=0x{g.PtInit:X3}");
        if (g.PtAttTicks > 0 && g.PtAttDelta != 0)
            sb.Append($" att=({g.PtAttTicks},{g.PtAttDelta:+#;-#;0})");
        if (g.PtLfoSpeed > 0)
            sb.Append($" lfo=({g.PtLfoTicks},+/-{g.PtLfoSpeed})");
        if (g.HasVib != 0)
            sb.Append($" | VIB(del=0x{g.VibDelay:X2},cmp={g.VibCmp},sh={g.VibShift})");
        if (f.FiltEnabled != 0)
        {
            sb.Append($" | FLT(mode=0x{f.FiltMode:X2},cut=0x{f.FiltCutoff:X2},res={f.FiltRes},mask=0x{f.FiltVoiceMask:X1}");
            if (f.FiltLfoSpeed > 0)
                sb.Append($",lfo=({f.FiltLfoTicks},+/-{f.FiltLfoSpeed})");
            sb.Append(')');
        }
        if (approx)
            sb.Append($" | APPROX: {notes}");
        else if (!string.IsNullOrEmpty(notes))
            sb.Append($" | NOTE: {notes}");
        return sb.ToString();
    }
}
