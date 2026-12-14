using System.Buffers.Binary;
using System.Text;

namespace ChipForge.Core;

/// <summary>Decoded GoatTracker 2 / GTUltra (.sng) song ready for playback, editing and re-export.</summary>
public sealed class ParsedSngSong
{
    public required string Title { get; init; }
    public required string Author { get; init; }
    public required string Copyright { get; init; }
    public required int NumSids { get; init; }
    public int SubtuneCount { get; init; } = 1;
    public int SubtuneIndex { get; init; }
    public int DetectedMultispeed { get; init; } = 1;
    public bool IsNtsc { get; init; }
    public int InitialTempoTicks { get; init; } = 6;
    public required List<InstrumentDef> Instruments { get; init; }
    public required SongTables Tables { get; init; }
    public required List<List<TrackerRow>> Patterns { get; init; }
    public required List<byte[]> ChannelOrders { get; init; }
    public IReadOnlyList<int> ChannelLoopOrderIndices { get; init; } = [];
    public required TrackerRow[][] ExpandedRows { get; init; }
    public required int TotalRows { get; init; }
    public required double SecPerRow { get; init; }
    public required double EstimatedBpm { get; init; }
    public required int BarRows { get; init; }
}

/// <summary>Reads standard GoatTracker 2 (GTS5 1-SID) and GTUltra (2-SID / 3-SID) .sng files.</summary>
public static class SngReader
{
    public static ParsedSngSong ReadFile(string path, int? multispeedOverride = null, int subtuneIndex = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ReadBytes(File.ReadAllBytes(path), multispeedOverride, subtuneIndex);
    }

    public static ParsedSngSong ReadBytes(byte[] data, int? multispeedOverride = null, int subtuneIndex = 0)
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
        if (numSubtunes < 1 || numSubtunes > Gt2Constants.MaxSubtunes)
            throw new InvalidDataException($"Invalid subtune count {numSubtunes} in .sng.");

        // Try 6-channel (GTUltra 2-SID / paired 3-SID) first if valid, otherwise standard 3-channel GTS5
        if (!TryParseBody(data, numSubtunes, channelsPerSubtune: 6, out var body))
        {
            if (!TryParseBody(data, numSubtunes, channelsPerSubtune: 3, out body))
                throw new InvalidDataException("Could not parse GoatTracker .sng body (orderlists/instruments/tables/patterns).");
        }

        int numSids;
        int logicalSubtunes;
        int activeSub;
        List<byte[]> activeOrders;
        if (body.ChannelsPerSubtune == 6
            && numSubtunes >= 2
            && (numSubtunes % 2 == 0)
            && body.FooterChannels is not 6
            && IsPairedTripleSid(body.AllOrders, body.Patterns))
        {
            numSids = 3;
            logicalSubtunes = numSubtunes / 2;
            activeSub = Math.Clamp(subtuneIndex, 0, logicalSubtunes - 1);
            int baseOrd = activeSub * 12;
            activeOrders = new List<byte[]>(9);
            for (int ch = 0; ch < 9; ch++) activeOrders.Add(body.AllOrders[baseOrd + ch]);
        }
        else if (body.ChannelsPerSubtune == 6)
        {
            numSids = 2;
            logicalSubtunes = numSubtunes;
            activeSub = Math.Clamp(subtuneIndex, 0, logicalSubtunes - 1);
            activeOrders = body.AllOrders.Skip(activeSub * 6).Take(6).ToList();
        }
        else
        {
            numSids = 1;
            logicalSubtunes = numSubtunes;
            activeSub = Math.Clamp(subtuneIndex, 0, logicalSubtunes - 1);
            activeOrders = body.AllOrders.Skip(activeSub * 3).Take(3).ToList();
        }

        var patListRo = body.Patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
        int numCh = numSids * 3;
        var decodedOrders = new List<List<TrackerOrderEntry>>(activeOrders.Count);
        var loopIndices = new List<int>(activeOrders.Count);
        foreach (var ord in activeOrders)
        {
            var (entries, loopIdx) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(ord, patListRo);
            decodedOrders.Add(entries);
            loopIndices.Add(loopIdx);
        }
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

        // Detect initial tempo from first CmdSetTempo (0x0F) or CmdFunkTempo (0x0E) on row 0..15, default 6 ticks/row @ 50Hz PAL
        int tempoTicks = 6;
        bool foundTempo = false;
        for (int r = 0; r < Math.Min(16, totalRows) && !foundTempo; r++)
        {
            for (int ch = 0; ch < numCh; ch++)
            {
                var cell = expanded[ch][r];
                if (cell.Cmd == Gt2Constants.CmdSetTempo)
                {
                    int t = cell.Data >= 0x80 ? (cell.Data & 0x7F) : cell.Data;
                    if (t >= 2)
                    {
                        tempoTicks = t;
                        foundTempo = true;
                        break;
                    }
                }
                else if (cell.Cmd == Gt2Constants.CmdFunkTempo && cell.Data > 0)
                {
                    int idx = cell.Data - 1;
                    if (idx < body.Tables.StL.Count && idx < body.Tables.StR.Count)
                    {
                        int avg = (body.Tables.StL[idx] + body.Tables.StR[idx]) / 2;
                        if (avg >= 2)
                        {
                            tempoTicks = avg;
                            foundTempo = true;
                            break;
                        }
                    }
                }
            }
        }
        int detectedMs = body.HasGtUltraFooter
            ? body.DetectedMultispeed
            : (tempoTicks >= 18 ? 4 : tempoTicks >= 9 ? 2 : 1);
        int effectiveMs = multispeedOverride ?? detectedMs;
        double frameHz = body.IsNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
        double tickHz = frameHz * (effectiveMs == 0 ? 0.5 : Math.Max(1, effectiveMs));
        double secPerRow = Math.Clamp(tempoTicks / tickHz, 0.02, 0.60);
        double estBpm = Math.Clamp(60.0 / (secPerRow * 4.0), 40.0, 240.0);
        int firstPid = decodedOrders.SelectMany(d => d).Select(e => e.PatternId)
            .FirstOrDefault(pid => pid >= 0 && pid < body.Patterns.Count, -1);
        int firstPatRows = firstPid >= 0
            ? body.Patterns[firstPid].Count
            : (body.Patterns.Count > 0 ? body.Patterns[0].Count : 16);
        int barRows = firstPatRows is 12 or 24 ? 12 : 16;

        return new ParsedSngSong
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Imported SNG" : title,
            Author = author,
            Copyright = copyright,
            NumSids = numSids,
            SubtuneCount = logicalSubtunes,
            SubtuneIndex = activeSub,
            DetectedMultispeed = detectedMs,
            IsNtsc = body.IsNtsc,
            InitialTempoTicks = tempoTicks,
            Instruments = body.Instruments,
            Tables = body.Tables,
            Patterns = body.Patterns,
            ChannelOrders = activeOrders,
            ChannelLoopOrderIndices = loopIndices,
            ExpandedRows = expanded,
            TotalRows = totalRows,
            SecPerRow = secPerRow,
            EstimatedBpm = estBpm,
            BarRows = barRows,
        };
    }

    /// <summary>
    /// Computes cumulative playback timestamps (seconds) for every row 0..totalRows,
    /// accurately honoring all GoatTracker 2 tempo commands: global F02..F7F, channel-local F82..FFF,
    /// and Funktempo (Exx / F00..F01 using SpeedTable left/right alternating ticks).
    /// </summary>
    public static double[] ComputeRowTimestamps(
        TrackerRow[][] chRows,
        SongTables tables,
        int totalRows,
        double tickHz,
        int initialTempoTicks = 6)
    {
        var times = new double[Math.Max(1, totalRows) + 1];
        if (totalRows <= 0 || chRows.Length == 0 || tickHz <= 0)
            return times;

        int numCh = chRows.Length;
        int curTicks = Math.Clamp(initialTempoTicks, 2, 127);
        int funkL = 0, funkR = 0;
        bool funkActive = false;
        int funkStep = 0;
        double t = 0.0;

        for (int r = 0; r < totalRows; r++)
        {
            times[r] = t;

            // Scan channels on row r for GT2 tempo commands (0x0F SetTempo / 0x0E FunkTempo)
            for (int ch = 0; ch < numCh; ch++)
            {
                if (r >= chRows[ch].Length) continue;
                var cell = chRows[ch][r];
                if (cell.Cmd == Gt2Constants.CmdFunkTempo && cell.Data > 0)
                {
                    int idx = cell.Data - 1;
                    if (idx < tables.StL.Count && idx < tables.StR.Count && tables.StL[idx] >= 2 && tables.StR[idx] >= 2)
                    {
                        funkL = tables.StL[idx];
                        funkR = tables.StR[idx];
                        funkActive = true;
                        funkStep = 0;
                    }
                }
                else if (cell.Cmd == Gt2Constants.CmdSetTempo)
                {
                    byte d = cell.Data;
                    if (d < 0x80)
                    {
                        if (d >= 2)
                        {
                            curTicks = d;
                            funkActive = false;
                        }
                        else if (tables.StL.Count > 0 && tables.StR.Count > 0 && tables.StL[0] >= 2 && tables.StR[0] >= 2)
                        {
                            funkL = tables.StL[0];
                            funkR = tables.StR[0];
                            funkActive = true;
                            funkStep = 0;
                        }
                    }
                    else
                    {
                        // Channel-local tempo (F82..FFF): only use as global fallback when no global tempo was set
                        int localT = d & 0x7F;
                        if (localT >= 2 && ch == 0)
                        {
                            curTicks = localT;
                            funkActive = false;
                        }
                    }
                }
            }

            int rowTicks = funkActive ? ((funkStep++ & 1) == 0 ? funkL : funkR) : curTicks;
            t += Math.Max(2, rowTicks) / tickHz;
        }
        times[totalRows] = t;
        return times;
    }

    private sealed record ParsedBody(
        int ChannelsPerSubtune,
        int DetectedMultispeed,
        bool HasGtUltraFooter,
        bool IsNtsc,
        int? FooterChannels,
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
                byte ad = data[pos++];
                byte sr = data[pos++];
                byte wtPtr = data[pos++];
                byte ptPtr = data[pos++];
                byte ftPtr = data[pos++];
                byte stPtr = data[pos++];
                byte vibDelay = data[pos++];
                byte gateTimer = data[pos++];
                byte firstWave = data[pos++];
                var ins = new InstrumentDef
                {
                    Id = i + 1,
                    Ad = ad,
                    Sr = sr,
                    WtPtr = wtPtr,
                    PtPtr = ptPtr,
                    FtPtr = ftPtr,
                    StPtr = stPtr,
                    VibDelay = vibDelay,
                    GateTimer = gateTimer,
                    FirstWave = firstWave,
                    IsPerNoteFilter = ftPtr > 0,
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
            int detectedMultispeed = 1;
            bool hasGtUltraFooter = false;
            bool isNtsc = false;
            int? footerChannels = null;
            if (pos < data.Length && data[pos] == 0x1F && pos + 14 <= data.Length)
            {
                hasGtUltraFooter = true;
                isNtsc = data[pos + 4] != 0;
                uint ms = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 10, 4));
                if (ms <= 16) detectedMultispeed = (int)ms;
                if (pos + 18 <= data.Length)
                {
                    uint chCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 14, 4));
                    if (chCount is 3 or 6 or 9)
                        footerChannels = (int)chCount;
                }
            }
            else if (pos < data.Length && data[pos] != 0x1F && (data.Length - pos) > 64)
            {
                return false;
            }

            body = new ParsedBody(channelsPerSubtune, detectedMultispeed, hasGtUltraFooter, isNtsc, footerChannels, allOrders, instruments, tables, patterns);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine($"[SngReader] Parse failed: {ex.Message}");
            return false;
        }
    }

    private static bool IsPairedTripleSid(List<byte[]> allOrders, List<List<TrackerRow>> patterns)
    {
        if (allOrders.Count < 12 || (allOrders.Count % 12) != 0)
            return false;

        // In GTUltra 3-SID pairing, each logical 9-channel subtune occupies 2 consecutive 6-channel subtunes (12 orderlists).
        // Orderlists 9..11 of every 12-orderlist pair are 3-byte dummy loops [emptyPid, 0xFF, 0x00].
        for (int baseOrd = 0; baseOrd < allOrders.Count; baseOrd += 12)
        {
            for (int d = baseOrd + 9; d < baseOrd + 12; d++)
            {
                var ord = allOrders[d];
                if (ord.Length != 3 || ord[1] != 0xFF)
                    return false;
                int pid = ord[0];
                if (pid < 0 || pid >= patterns.Count)
                    return false;
                if (!DualSid.IsPatternEmpty(patterns[pid]))
                    return false;
            }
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
