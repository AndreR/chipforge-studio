using System.Text;
using ChipForge.Core;

namespace ChipForge.Tools.Common;

/// <summary>
/// Minimal GTS5 (.sng) reader for extracting instruments, orderlists, and patterns.
/// </summary>
public static class SngReader
{
    public sealed record SngInstrument(int Id, string Name, byte Ad, byte Sr, byte WtPtr, byte PtPtr, byte FtPtr, byte StPtr, byte VibDelay, byte GateTimer, byte FirstWave);

    public sealed record SngData(
        string Title,
        List<byte[][]> SubtuneOrders,
        List<SngInstrument> Instruments,
        List<List<TrackerRow>> Patterns);

    public static SngData Read(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 102 || data[0] != 'G' || data[1] != 'T' || data[2] != 'S' || data[3] != '5')
            throw new InvalidDataException($"Not a valid GTS5 .sng file: '{path}'");

        int pos = 4;
        string title = ReadFixedAscii(data, pos, 32); pos += 32;
        pos += 32; // author
        pos += 32; // copyright

        int numSubtunes = data[pos++];
        var subtuneOrders = new List<byte[][]>(numSubtunes);
        for (int s = 0; s < numSubtunes; s++)
        {
            var chOrders = new byte[3][];
            for (int ch = 0; ch < 3; ch++)
            {
                int ordLen = data[pos++] + 1;
                var ord = new byte[ordLen];
                Array.Copy(data, pos, ord, 0, ordLen);
                pos += ordLen;
                chOrders[ch] = ord;
            }
            subtuneOrders.Add(chOrders);
        }

        int numInst = data[pos++];
        var instruments = new List<SngInstrument>(numInst);
        for (int i = 0; i < numInst; i++)
        {
            byte ad = data[pos++];
            byte sr = data[pos++];
            byte wt = data[pos++];
            byte pt = data[pos++];
            byte ft = data[pos++];
            byte st = data[pos++];
            byte vd = data[pos++];
            byte gt = data[pos++];
            byte fw = data[pos++];
            string name = ReadFixedAscii(data, pos, 16);
            pos += 16;
            instruments.Add(new SngInstrument(i + 1, name, ad, sr, wt, pt, ft, st, vd, gt, fw));
        }

        // Skip 4 tables (WTBL, PTBL, FTBL, STBL)
        for (int t = 0; t < 4; t++)
        {
            int tLen = data[pos++];
            pos += tLen * 2;
        }

        int numPatterns = data[pos++];
        var patterns = new List<List<TrackerRow>>(numPatterns);
        for (int p = 0; p < numPatterns; p++)
        {
            int rowCount = data[pos++];
            var rows = new List<TrackerRow>(Math.Max(0, rowCount - 1));
            for (int r = 0; r < rowCount; r++)
            {
                byte note = data[pos++];
                byte inst = data[pos++];
                byte cmd = data[pos++];
                byte dat = data[pos++];
                if (note == 0xFF)
                    continue;
                rows.Add(new TrackerRow { Note = note, Inst = inst, Cmd = cmd, Data = dat });
            }
            patterns.Add(rows);
        }

        return new SngData(title, subtuneOrders, instruments, patterns);
    }

    /// <summary>
    /// Counts instrument usage across subtune 0's 3 channels, weighting each pattern
    /// by its orderlist multiplicity (expanding GT2 0xD0..0xDF repeat bytes).
    /// Tracks running channel instrument for legato rows where Inst == 0.
    /// </summary>
    public static Dictionary<int, int> CountInstrumentUses(SngData sng)
    {
        var counts = new Dictionary<int, int>();
        if (sng.SubtuneOrders.Count == 0)
            return counts;

        var chOrders = sng.SubtuneOrders[0];
        for (int ch = 0; ch < chOrders.Length; ch++)
        {
            byte[] ord = chOrders[ch];
            int repeat = 1;
            int curInst = 0;
            int i = 0;
            while (i < ord.Length)
            {
                byte b = ord[i];
                if (b == 0xFF || b == 0xFE)
                    break;
                if (b is >= 0xD0 and <= 0xDF)
                {
                    repeat = (b - 0xD0) + 1;
                    i++;
                    continue;
                }
                if (b >= 0xE0)
                {
                    i++;
                    continue;
                }

                int pid = b;
                if (pid < sng.Patterns.Count)
                {
                    var pat = sng.Patterns[pid];
                    for (int rep = 0; rep < repeat; rep++)
                    {
                        foreach (var row in pat)
                        {
                            if (row.Inst > 0)
                                curInst = row.Inst;

                            if (row.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                            {
                                int effInst = row.Inst > 0 ? row.Inst : (curInst > 0 ? curInst : 1);
                                counts[effInst] = counts.GetValueOrDefault(effInst) + 1;
                            }
                            else if (row.Inst > 0)
                            {
                                counts[row.Inst] = counts.GetValueOrDefault(row.Inst) + 1;
                            }
                        }
                    }
                }

                repeat = 1;
                i++;
            }
        }
        return counts;
    }

    private static string ReadFixedAscii(byte[] data, int offset, int length)
    {
        int end = offset;
        int limit = Math.Min(data.Length, offset + length);
        while (end < limit && data[end] != 0)
            end++;
        return Encoding.ASCII.GetString(data, offset, end - offset);
    }
}
