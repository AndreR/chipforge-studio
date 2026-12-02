using System.Text;

namespace Midi2Sid.Core;

/// <summary>Decoded GoatTracker 2 / GTUltra (.sng) song ready for playback, editing and re-export.</summary>
public sealed class ParsedSngSong
{
    public required string Title { get; init; }
    public required string Author { get; init; }
    public required string Copyright { get; init; }
    public required int NumSids { get; init; }
    public required List<InstrumentDef> Instruments { get; init; }
    public required SongTables Tables { get; init; }
    public required List<List<TrackerRow>> Patterns { get; init; }
    public required List<byte[]> ChannelOrders { get; init; }
    public required TrackerRow[][] ExpandedRows { get; init; }
    public required int TotalRows { get; init; }
    public required double SecPerRow { get; init; }
    public required double EstimatedBpm { get; init; }
    public required int BarRows { get; init; }
}

/// <summary>Reads standard GoatTracker 2 (GTS5 1-SID) and GTUltra (2-SID / 3-SID) .sng files.</summary>
public static class SngReader
{
    public static ParsedSngSong ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ReadBytes(File.ReadAllBytes(path));
    }

    public static ParsedSngSong ReadBytes(byte[] data, int multispeed = 1)
    {
        if (data.Length < 110)
            throw new InvalidDataException("File is too small to be a valid GoatTracker .sng file.");

        string magic = Encoding.ASCII.GetString(data, 0, 4);
        if (magic != "GTS5" && magic != "GTS4" && magic != "GTS3")
            throw new InvalidDataException($"Unsupported .sng magic '{magic}' (expected GTS5).");

        string title = ReadFixedAscii(data, 4, 32);
        string author = ReadFixedAscii(data, 36, 32);
        string copyright = ReadFixedAscii(data, 68, 32);
        int numSubtunes = data[100];
        if (numSubtunes < 1 || numSubtunes > 32)
            throw new InvalidDataException($"Invalid subtune count {numSubtunes} in .sng.");

        // Try 6-channel (GTUltra 2-SID / paired 3-SID) first if valid, otherwise standard 3-channel GTS5
        if (!TryParseBody(data, numSubtunes, channelsPerSubtune: 6, out var body))
        {
            if (!TryParseBody(data, numSubtunes, channelsPerSubtune: 3, out body))
                throw new InvalidDataException("Could not parse GoatTracker .sng body (orderlists/instruments/tables/patterns).");
        }

        int numSids;
        List<byte[]> activeOrders;
        if (body.ChannelsPerSubtune == 6 && numSubtunes >= 2 && IsPairedTripleSid(body.AllOrders, body.Patterns))
        {
            numSids = 3;
            activeOrders = [];
            for (int ch = 0; ch < 6; ch++) activeOrders.Add(body.AllOrders[ch]);
            for (int ch = 6; ch < 9; ch++) activeOrders.Add(body.AllOrders[ch]);
        }
        else if (body.ChannelsPerSubtune == 6)
        {
            numSids = 2;
            activeOrders = body.AllOrders.Take(6).ToList();
        }
        else
        {
            numSids = 1;
            activeOrders = body.AllOrders.Take(3).ToList();
        }

        var patListRo = body.Patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
        int numCh = numSids * 3;
        var decodedOrders = activeOrders.Select(ord => PreviewTrackerSnapshot.DecodeOrderList(ord, patListRo)).ToList();
        int totalRows = decodedOrders.Select(d => d.Count > 0 ? d[^1].EndRow : 0).DefaultIfEmpty(16).Max();
        totalRows = Math.Clamp(totalRows, 16, 16384);

        var expanded = new TrackerRow[numCh][];
        for (int ch = 0; ch < numCh; ch++)
        {
            var col = new TrackerRow[totalRows];
            for (int r = 0; r < totalRows; r++)
                col[r] = new TrackerRow { Note = Gt2Constants.NoteRest };

            foreach (var entry in decodedOrders[ch])
            {
                if (entry.PatternId < 0 || entry.PatternId >= body.Patterns.Count) continue;
                var pat = body.Patterns[entry.PatternId];
                for (int rep = 0; rep < Math.Max(1, entry.RepeatCount); rep++)
                {
                    int baseR = entry.StartRow + rep * pat.Count;
                    for (int pr = 0; pr < pat.Count; pr++)
                    {
                        int dstR = baseR + pr;
                        if (dstR < 0 || dstR >= totalRows) break;
                        var cell = pat[pr];
                        if (entry.Transpose != 0 && cell.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                            cell.Note = (byte)Math.Clamp(cell.Note + entry.Transpose, Gt2Constants.NoteMin, Gt2Constants.NoteMax);
                        col[dstR] = cell;
                    }
                }
            }
            expanded[ch] = col;
        }

        // Detect tempo from first CmdSetTempo (0x0F) on row 0..15, default 6 ticks/row @ 50Hz PAL
        int tempoTicks = 6;
        bool foundTempo = false;
        for (int r = 0; r < Math.Min(16, totalRows) && !foundTempo; r++)
        {
            for (int ch = 0; ch < numCh; ch++)
            {
                var cell = expanded[ch][r];
                if (cell.Cmd == Gt2Constants.CmdSetTempo && cell.Data >= 3)
                {
                    tempoTicks = cell.Data;
                    foundTempo = true;
                    break;
                }
            }
        }
        double tickHz = 50.0 * (multispeed == 0 ? 0.5 : Math.Max(1, multispeed));
        double secPerRow = Math.Clamp(tempoTicks / tickHz, 0.04, 0.50);
        double estBpm = Math.Clamp(60.0 / (secPerRow * 4.0), 40.0, 240.0);
        int barRows = body.Patterns.Count > 0 && body.Patterns[0].Count is 12 or 24 ? 12 : 16;

        return new ParsedSngSong
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Imported SNG" : title,
            Author = author,
            Copyright = copyright,
            NumSids = numSids,
            Instruments = body.Instruments,
            Tables = body.Tables,
            Patterns = body.Patterns,
            ChannelOrders = activeOrders,
            ExpandedRows = expanded,
            TotalRows = totalRows,
            SecPerRow = secPerRow,
            EstimatedBpm = estBpm,
            BarRows = barRows,
        };
    }

    private sealed record ParsedBody(
        int ChannelsPerSubtune,
        List<byte[]> AllOrders,
        List<InstrumentDef> Instruments,
        SongTables Tables,
        List<List<TrackerRow>> Patterns);

    private static bool TryParseBody(byte[] data, int numSubtunes, int channelsPerSubtune, out ParsedBody body)
    {
        body = null!;
        try
        {
            int pos = 101;
            int totalOrderLists = numSubtunes * channelsPerSubtune;
            var allOrders = new List<byte[]>(totalOrderLists);
            for (int i = 0; i < totalOrderLists; i++)
            {
                if (pos >= data.Length) return false;
                int len = data[pos++] + 1;
                if (len < 1 || len > 256 || pos + len > data.Length) return false;
                var ord = new byte[len];
                Buffer.BlockCopy(data, pos, ord, 0, len);
                // Valid GT2 orderlists end with 0xFF <loopPos>
                if (len < 2 || ord[len - 2] != 0xFF) return false;
                allOrders.Add(ord);
                pos += len;
            }

            if (pos >= data.Length) return false;
            int numInsts = data[pos++];
            if (numInsts > Gt2Constants.MaxInstruments) return false;
            var instruments = new List<InstrumentDef>(numInsts);
            for (int i = 0; i < numInsts; i++)
            {
                if (pos + 25 > data.Length) return false;
                var ins = new InstrumentDef
                {
                    Id = i + 1,
                    Ad = data[pos++],
                    Sr = data[pos++],
                    WtPtr = data[pos++],
                    PtPtr = data[pos++],
                    FtPtr = data[pos++],
                    StPtr = data[pos++],
                    VibDelay = data[pos++],
                    GateTimer = data[pos++],
                    FirstWave = data[pos++],
                    Name = ReadFixedAscii(data, pos, 16),
                };
                if (string.IsNullOrWhiteSpace(ins.Name)) ins.Name = $"Inst {ins.Id:X2}";
                pos += 16;
                instruments.Add(ins);
            }

            var tables = new SongTables();
            (List<byte> L, List<byte> R)[] tbls =
            [
                (tables.WtL, tables.WtR),
                (tables.PtL, tables.PtR),
                (tables.FtL, tables.FtR),
                (tables.StL, tables.StR),
            ];
            foreach (var (l, r) in tbls)
            {
                if (pos >= data.Length) return false;
                int len = data[pos++];
                if (pos + len * 2 > data.Length) return false;
                for (int j = 0; j < len; j++) l.Add(data[pos++]);
                for (int j = 0; j < len; j++) r.Add(data[pos++]);
            }

            if (pos >= data.Length) return false;
            int numPats = data[pos++];
            if (numPats < 1 || numPats > Gt2Constants.MaxPatterns) return false;
            var patterns = new List<List<TrackerRow>>(numPats);
            for (int p = 0; p < numPats; p++)
            {
                if (pos >= data.Length) return false;
                int lenPlus1 = data[pos++];
                if (lenPlus1 < 2 || lenPlus1 > 129) return false;
                int rows = lenPlus1 - 1;
                if (pos + lenPlus1 * 4 > data.Length) return false;
                var pat = new List<TrackerRow>(rows);
                for (int r = 0; r < rows; r++)
                {
                    byte note = data[pos++];
                    byte inst = data[pos++];
                    byte cmd = data[pos++];
                    byte cmdData = data[pos++];
                    pat.Add(new TrackerRow { Note = note, Inst = inst, Cmd = cmd, Data = cmdData });
                }
                byte endMarker = data[pos];
                pos += 4; // 0xFF, 0x00, 0x00, 0x00
                if (endMarker != 0xFF) return false;
                patterns.Add(pat);
            }

            // Remaining bytes may be 0 (standard GTS5) or GTUltra editor metadata (starts with 0x1F)
            if (pos < data.Length && data[pos] != 0x1F && (data.Length - pos) > 64)
                return false;

            body = new ParsedBody(channelsPerSubtune, allOrders, instruments, tables, patterns);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPairedTripleSid(List<byte[]> allOrders, List<List<TrackerRow>> patterns)
    {
        if (allOrders.Count < 12) return false;
        // In Midi2Sid 3-SID GTUltra pairing, subtune 2 channels 3..5 are 3-byte dummy loops [emptyPid, 0xFF, 0x00]
        for (int d = 9; d < 12; d++)
        {
            var ord = allOrders[d];
            if (ord.Length != 3 || ord[1] != 0xFF) return false;
            int pid = ord[0];
            if (pid < 0 || pid >= patterns.Count) return false;
            if (patterns[pid].Any(r => r.Note != Gt2Constants.NoteRest || r.Inst != 0 || r.Cmd != 0))
                return false;
        }
        return true;
    }

    private static string ReadFixedAscii(byte[] data, int offset, int length)
    {
        int end = offset;
        int limit = Math.Min(data.Length, offset + length);
        while (end < limit && data[end] != 0) end++;
        return Encoding.ASCII.GetString(data, offset, end - offset).Trim();
    }
}
