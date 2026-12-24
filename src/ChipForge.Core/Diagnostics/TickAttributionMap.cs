using System.Globalization;

namespace ChipForge.Core.Diagnostics;

/// <summary>
/// Managed-side attribution table paired with the flat blittable <see cref="NativeTickAttribution"/>
/// matrix (<c>numVoices * totalRows</c>, channel-major). Holds all human-readable strings in managed memory
/// so the Rust/C# FFI boundary carries only POD scalars.
/// </summary>
public sealed class TickAttributionMap
{
    public required int NumVoices { get; init; }
    public required int TotalRows { get; init; }
    public required int BarRows { get; init; }
    public required int BeatRows { get; init; }
    public required int LoopRow { get; init; }
    public required NativeTickAttribution[] Cells { get; init; }
    public required IReadOnlyList<string> PresetNames { get; init; }
    public required IReadOnlyList<string> AccompanimentStyles { get; init; }

    public NativeTickAttribution GetCell(int voiceIndex, int rowIndex)
    {
        if (voiceIndex < 0 || voiceIndex >= NumVoices || rowIndex < 0 || rowIndex >= TotalRows)
            return default;
        return Cells[voiceIndex * TotalRows + rowIndex];
    }

    public string DescribeCell(int voiceIndex, int rowIndex)
    {
        var c = GetCell(voiceIndex, rowIndex);
        string preset = c.PresetId < PresetNames.Count ? PresetNames[c.PresetId] : $"Inst#{c.PresetId}";
        string style = c.AccompanimentStyleId > 0 && c.AccompanimentStyleId < AccompanimentStyles.Count
            ? $" [Accomp:{AccompanimentStyles[c.AccompanimentStyleId]}]"
            : "";
        string beatStr = (c.BeatX100 / 100.0).ToString("0.00", CultureInfo.InvariantCulture);
        string patStr = c.PatternIndex >= 0 ? $"Pat{c.PatternIndex:D2}" : "Pat--";
        string flagsStr = (c.Flags & DiagAttrFlags.ComboDrum) != 0 ? $" combo={c.ComboDrumTicks}t" : "";
        if ((c.Flags & DiagAttrFlags.InlineArp) != 0)
            flagsStr += " arp";
        return $"V{voiceIndex} Bar{c.Bar}.{beatStr} {patStr}:R{c.RowIndex:D2} {preset}{style}{flagsStr}";
    }

    /// <summary>
    /// Builds a complete <see cref="TickAttributionMap"/> directly from a decoded <see cref="ParsedSngSong"/>.
    /// Computes bar/beat/pattern/row coordinates, tracks active GT2 instrument per channel, detects
    /// <c>combo:</c> / drum-prefix wavetable steps (<see cref="NativeTickAttribution.ComboDrumTicks"/>),
    /// inline arpeggio commands, and the loop target row from <see cref="ParsedSngSong.ChannelLoopOrderIndices"/>.
    /// </summary>
    public static TickAttributionMap FromParsedSng(ParsedSngSong sng)
    {
        ArgumentNullException.ThrowIfNull(sng);

        int numVoices = Math.Clamp(sng.NumSids, 1, 3) * 3;
        int totalRows = Math.Max(0, sng.TotalRows);
        int barRows = Math.Max(1, sng.BarRows);
        int beatRows = barRows == 12 ? 3 : 4;

        var presetNames = new List<string>(sng.Instruments.Count + 1) { "(none)" };
        var comboTicksByInst = new byte[sng.Instruments.Count + 1];
        var perNoteFilterByInst = new bool[sng.Instruments.Count + 1];
        var wtArpByInst = new bool[sng.Instruments.Count + 1];

        for (int i = 0; i < sng.Instruments.Count; i++)
        {
            var ins = sng.Instruments[i];
            int slot = i + 1;
            presetNames.Add(string.IsNullOrWhiteSpace(ins.Name) ? $"Inst {slot:D2}" : ins.Name);
            perNoteFilterByInst[slot] = ins.IsPerNoteFilter;
            comboTicksByInst[slot] = DetectComboDrumPrefixTicks(ins, sng.Tables);
            wtArpByInst[slot] = DetectWavetableArp(ins, sng.Tables);
        }

        var patListRo = sng.Patterns.Select(p => (IReadOnlyList<TrackerRow>)p).ToList();
        var patIdPerCell = new short[numVoices * totalRows];
        Array.Fill(patIdPerCell, (short)-1);

        int loopRow = -1;
        for (int ch = 0; ch < numVoices && ch < sng.ChannelOrders.Count; ch++)
        {
            var (entries, loopOrderIdx) = PreviewTrackerSnapshot.DecodeOrderListWithLoop(sng.ChannelOrders[ch], patListRo);
            int effectiveLoopIdx = loopOrderIdx >= 0
                ? loopOrderIdx
                : (ch < sng.ChannelLoopOrderIndices.Count ? sng.ChannelLoopOrderIndices[ch] : -1);
            if (loopRow < 0 && effectiveLoopIdx >= 0 && effectiveLoopIdx < entries.Count)
                loopRow = Math.Clamp(entries[effectiveLoopIdx].StartRow, 0, Math.Max(0, totalRows - 1));

            foreach (var entry in entries)
            {
                if (entry.PatternId < 0 || entry.PatternId >= sng.Patterns.Count)
                    continue;
                int patLen = Math.Max(1, sng.Patterns[entry.PatternId].Count);
                int reps = Math.Max(1, entry.RepeatCount);
                short patId = (short)Math.Clamp(entry.PatternId, 0, short.MaxValue);
                for (int rep = 0; rep < reps; rep++)
                {
                    int baseRow = entry.StartRow + rep * patLen;
                    for (int pr = 0; pr < patLen; pr++)
                    {
                        int r = baseRow + pr;
                        if (r < 0 || r >= totalRows)
                            break;
                        patIdPerCell[ch * totalRows + r] = patId;
                    }
                }
            }
        }

        var cells = new NativeTickAttribution[numVoices * totalRows];
        for (int ch = 0; ch < numVoices; ch++)
        {
            var col = ch < sng.ExpandedRows.Length ? sng.ExpandedRows[ch] : [];
            int activeInst = sng.Instruments.Count > 0 ? 1 : 0;
            int activeNote = -1;
            int chOffset = ch * totalRows;

            for (int r = 0; r < totalRows; r++)
            {
                var tr = r < col.Length ? col[r] : TrackerRow.Empty;
                if (tr.Inst > 0 && tr.Inst <= sng.Instruments.Count)
                    activeInst = tr.Inst;

                if (tr.Note is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                    activeNote = (tr.Note - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset;
                else if (tr.Note == Gt2Constants.NoteKeyOff)
                    activeNote = -1;

                int bar = (r / barRows) + 1;
                int rowInBar = r % barRows;
                int beatX100 = 100 + (int)Math.Round((rowInBar / (double)beatRows) * 100.0);

                ushort flags = 0;
                byte comboTicks = 0;
                if (activeInst > 0 && activeInst < comboTicksByInst.Length)
                {
                    comboTicks = comboTicksByInst[activeInst];
                    if (comboTicks > 0)
                        flags |= DiagAttrFlags.ComboDrum;
                    if (perNoteFilterByInst[activeInst])
                        flags |= DiagAttrFlags.PerNoteFilter;
                    if (activeNote >= 0 && wtArpByInst[activeInst])
                        flags |= DiagAttrFlags.InlineArp;
                }
                if (tr.Cmd == Gt2Constants.CmdArpeggio && tr.Data != 0)
                    flags |= DiagAttrFlags.InlineArp;

                cells[chOffset + r] = new NativeTickAttribution
                {
                    RowIndex = r,
                    Bar = (short)Math.Clamp(bar, 1, short.MaxValue),
                    BeatX100 = (short)Math.Clamp(beatX100, 100, short.MaxValue),
                    PatternIndex = patIdPerCell[chOffset + r],
                    MidiChannel = -1,
                    MidiNote = (sbyte)Math.Clamp(activeNote, -1, 127),
                    PresetId = (ushort)Math.Clamp(activeInst, 0, ushort.MaxValue),
                    TierCellId = 0,
                    Flags = flags,
                    ComboDrumTicks = comboTicks,
                    AccompanimentStyleId = 0,
                };
            }
        }

        return new TickAttributionMap
        {
            NumVoices = numVoices,
            TotalRows = totalRows,
            BarRows = barRows,
            BeatRows = beatRows,
            LoopRow = loopRow,
            Cells = cells,
            PresetNames = presetNames,
            AccompanimentStyles = ["none"],
        };
    }

    /// <summary>
    /// Enriches a <see cref="TickAttributionMap"/> with conversion-level accompaniment style metadata
    /// and MIDI channel hints when available.
    /// </summary>
    public static TickAttributionMap FromConversion(
        ConversionOptions opts,
        ConversionResult result,
        ParsedSngSong? parsedSng = null)
    {
        ArgumentNullException.ThrowIfNull(opts);
        ArgumentNullException.ThrowIfNull(result);

        var sng = parsedSng ?? SngReader.ReadFile(result.SngPath, multispeedOverride: opts.Multispeed);
        var baseMap = FromParsedSng(sng);

        string resolvedStyle = string.IsNullOrWhiteSpace(result.ResolvedAccompanyStyle)
            ? "none"
            : result.ResolvedAccompanyStyle.Trim();
        var styles = string.Equals(resolvedStyle, "none", StringComparison.OrdinalIgnoreCase)
            ? (IReadOnlyList<string>)["none"]
            : ["none", resolvedStyle];
        byte styleId = (byte)(styles.Count > 1 ? 1 : 0);

        var cells = baseMap.Cells;
        if (styleId > 0)
        {
            for (int i = 0; i < cells.Length; i++)
            {
                int presetId = cells[i].PresetId;
                if (presetId > 0 && presetId < baseMap.PresetNames.Count)
                {
                    string name = baseMap.PresetNames[presetId];
                    if (name.Contains("accomp", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("bordun", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("drone", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("organum", StringComparison.OrdinalIgnoreCase))
                    {
                        cells[i].AccompanimentStyleId = styleId;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(opts.MidiPath) && File.Exists(opts.MidiPath))
        {
            var (dryNotes, _) = AudioJudgeCaptureService.ExtractDryMidiEvents(opts.MidiPath, opts.TrackOverrides);
            if (dryNotes.Length > 0 && baseMap.TotalRows > 0)
            {
                bool hasPercCh9 = false;
                for (int i = 0; i < dryNotes.Length; i++)
                {
                    if (dryNotes[i].Channel == 9)
                    {
                        hasPercCh9 = true;
                        break;
                    }
                }

                var purePercInst = new bool[sng.Instruments.Count + 1];
                for (int i = 0; i < sng.Instruments.Count; i++)
                    purePercInst[i + 1] = IsPureUnpitchedPercussion(sng.Instruments[i], sng.Tables);

                int ms = opts.Multispeed > 0 ? opts.Multispeed : sng.DetectedMultispeed;
                double frameHz = sng.IsNtsc ? GmPrograms.NtscFps : GmPrograms.PalFps;
                double tickHz = frameHz * (ms == 0 ? 0.5 : Math.Max(1, ms));
                var rowTimes = SngReader.ComputeRowTimestamps(
                    sng.ExpandedRows,
                    sng.Tables,
                    baseMap.TotalRows,
                    tickHz,
                    sng.InitialTempoTicks);

                int totalRows = baseMap.TotalRows;
                for (int ch = 0; ch < baseMap.NumVoices; ch++)
                {
                    int chOffset = ch * totalRows;
                    sbyte carriedMidiCh = -1;
                    sbyte carriedMidiNote = -1;
                    ushort carriedPresetId = 0;
                    var col = ch < sng.ExpandedRows.Length ? sng.ExpandedRows[ch] : [];

                    for (int r = 0; r < totalRows; r++)
                    {
                        int idx = chOffset + r;
                        if (cells[idx].AccompanimentStyleId > 0)
                        {
                            cells[idx].MidiChannel = -1;
                            carriedMidiCh = -1;
                            carriedMidiNote = -1;
                            carriedPresetId = 0;
                            continue;
                        }

                        var tr = r < col.Length ? col[r] : TrackerRow.Empty;
                        bool isRest = tr.Note == Gt2Constants.NoteRest;
                        bool isKeyOff = tr.Note == Gt2Constants.NoteKeyOff;
                        int midiNote = cells[idx].MidiNote;
                        ushort presetId = cells[idx].PresetId;

                        if (isKeyOff || midiNote < 0)
                        {
                            cells[idx].MidiChannel = -1;
                            carriedMidiCh = -1;
                            carriedMidiNote = -1;
                            carriedPresetId = 0;
                            continue;
                        }

                        if (isRest && carriedMidiCh >= 0 && midiNote == carriedMidiNote && presetId == carriedPresetId)
                        {
                            cells[idx].MidiChannel = carriedMidiCh;
                            continue;
                        }

                        if (hasPercCh9 && presetId > 0 && presetId < purePercInst.Length && purePercInst[presetId])
                        {
                            cells[idx].MidiChannel = 9;
                            carriedMidiCh = 9;
                            carriedMidiNote = (sbyte)midiNote;
                            carriedPresetId = presetId;
                            continue;
                        }

                        double t0 = r < rowTimes.Length ? rowTimes[r] : r * sng.SecPerRow;
                        double t1 = (r + 1) < rowTimes.Length ? rowTimes[r + 1] : t0 + sng.SecPerRow;
                        double tMid = 0.5 * (t0 + t1);
                        sbyte matched = MatchMelodicMidiChannel(dryNotes, tMid, midiNote);
                        cells[idx].MidiChannel = matched;
                        carriedMidiCh = matched;
                        carriedMidiNote = (sbyte)midiNote;
                        carriedPresetId = presetId;
                    }
                }
            }
        }

        return new TickAttributionMap
        {
            NumVoices = baseMap.NumVoices,
            TotalRows = baseMap.TotalRows,
            BarRows = baseMap.BarRows,
            BeatRows = baseMap.BeatRows,
            LoopRow = baseMap.LoopRow,
            Cells = cells,
            PresetNames = baseMap.PresetNames,
            AccompanimentStyles = styles,
        };
    }

    private static sbyte MatchMelodicMidiChannel(NativeMidiPreviewNote[] dryNotes, double tMid, int midiNote)
    {
        sbyte exactCh = -1;
        double exactDist = double.MaxValue;
        sbyte octCh = -1;
        double octDist = double.MaxValue;

        for (int i = 0; i < dryNotes.Length; i++)
        {
            var n = dryNotes[i];
            if (n.Channel == 9)
                continue;
            double start = n.StartSec - 0.04;
            double end = n.StartSec + Math.Max(0.03, n.DurSec) + 0.06;
            if (tMid < start || tMid > end)
                continue;

            double dist = Math.Abs(tMid - n.StartSec);
            if (n.Pitch == midiNote)
            {
                if (dist < exactDist)
                {
                    exactDist = dist;
                    exactCh = (sbyte)Math.Clamp(n.Channel, 0, 15);
                }
            }
            else if (exactCh < 0 && Math.Abs(n.Pitch - midiNote) % 12 == 0)
            {
                if (dist < octDist)
                {
                    octDist = dist;
                    octCh = (sbyte)Math.Clamp(n.Channel, 0, 15);
                }
            }
        }

        return exactCh >= 0 ? exactCh : octCh;
    }

    /// <summary>
    /// Returns true when an instrument is pure unpitched percussion (noise wavetable without tonal sustain,
    /// and not a <c>combo:</c> drum+tonal instrument).
    /// </summary>
    private static bool IsPureUnpitchedPercussion(InstrumentDef ins, SongTables tables)
    {
        bool taggedCombo = ins.IsSongLocalCombo
            || ins.DrumLayerInstId > 0
            || (!string.IsNullOrEmpty(ins.Name) && ins.Name.Contains("combo:", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(ins.SidFontCellKey) && ins.SidFontCellKey.Contains("combo:", StringComparison.OrdinalIgnoreCase));
        if (taggedCombo)
            return false;

        bool sawNoise = false;
        bool sawTonal = false;
        int len = Math.Min(tables.WtL.Count, tables.WtR.Count);
        if (ins.WtPtr > 0 && ins.WtPtr <= len)
        {
            int idx = ins.WtPtr - 1;
            int guard = 0;
            while (idx < len && guard < 32)
            {
                byte w = tables.WtL[idx];
                if (w == Gt2Constants.TableEndJump)
                    break;
                if (w >= 0xF0)
                {
                    idx++;
                    guard++;
                    continue;
                }
                if (w >= 0x10)
                {
                    if ((w & Gt2Constants.WaveNoise) != 0)
                        sawNoise = true;
                    if ((w & (Gt2Constants.WaveTri | Gt2Constants.WaveSaw | Gt2Constants.WavePulse)) != 0)
                        sawTonal = true;
                }
                idx++;
                guard++;
            }
        }
        else if (ins.FirstWave is >= 0x10 and < 0xFE)
        {
            if ((ins.FirstWave & Gt2Constants.WaveNoise) != 0)
                sawNoise = true;
            if ((ins.FirstWave & (Gt2Constants.WaveTri | Gt2Constants.WaveSaw | Gt2Constants.WavePulse)) != 0)
                sawTonal = true;
        }

        return sawNoise && !sawTonal;
    }

    /// <summary>
    /// Detects genuine looping wavetable-arpeggiated chord/octave instruments (explicit
    /// <see cref="InstrumentDef.IsChord"/> or a looping wavetable whose loop slice contains
    /// &gt;= 2 distinct tonal semitone offsets, including 0x00 root steps).
    /// Non-looping one-shot attack-chiff transients are intentionally excluded so pitch/modulation
    /// detectors remain active on the steady body.
    /// </summary>
    private static bool DetectWavetableArp(InstrumentDef ins, SongTables tables)
    {
        if (ins.IsChord)
            return true;
        int len = Math.Min(tables.WtL.Count, tables.WtR.Count);
        if (ins.WtPtr <= 0 || ins.WtPtr > len)
            return false;
        int start = ins.WtPtr - 1;
        int idx = start;
        int endJumpIdx = -1;
        int loopTargetIdx = -1;
        int guard = 0;
        while (idx < len && guard < 32)
        {
            byte w = tables.WtL[idx];
            if (w == Gt2Constants.TableEndJump)
            {
                byte target = tables.WtR[idx];
                if (target > 0)
                {
                    int tIdx = target - 1;
                    if (tIdx >= start && tIdx < idx)
                    {
                        endJumpIdx = idx;
                        loopTargetIdx = tIdx;
                    }
                }
                break;
            }
            idx++;
            guard++;
        }
        if (loopTargetIdx < 0 || endJumpIdx <= loopTargetIdx)
            return false;
        int firstRel = -1;
        for (int i = loopTargetIdx; i < endJumpIdx; i++)
        {
            byte w = tables.WtL[i];
            if (w is >= 0x10 and < 0xF0 && (w & Gt2Constants.WaveNoise) == 0)
            {
                byte r = tables.WtR[i];
                if (r <= 0x5F)
                {
                    if (firstRel < 0)
                        firstRel = r;
                    else if (r != firstRel)
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Counts leading unpitched noise (<c>wave &amp; 0x80 != 0</c>) wavetable ticks before the first
    /// tonal wave step (or returns at least 1 for instruments explicitly tagged <c>combo:</c>).
    /// </summary>
    private static byte DetectComboDrumPrefixTicks(InstrumentDef ins, SongTables tables)
    {
        bool taggedCombo = ins.IsSongLocalCombo
            || ins.DrumLayerInstId > 0
            || (!string.IsNullOrEmpty(ins.Name) && ins.Name.Contains("combo:", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(ins.SidFontCellKey) && ins.SidFontCellKey.Contains("combo:", StringComparison.OrdinalIgnoreCase));

        int wtPtr = ins.WtPtr;
        int len = Math.Min(tables.WtL.Count, tables.WtR.Count);
        int ticks = 0;
        bool sawNoise = false;
        bool sawTonalAfterNoise = false;

        if (wtPtr > 0 && wtPtr <= len)
        {
            int idx = wtPtr - 1;
            int guard = 0;
            while (idx < len && guard < 32)
            {
                byte w = tables.WtL[idx];
                if (w == Gt2Constants.TableEndJump)
                    break;
                if (w >= 0xF0)
                {
                    // FX command step in wavetable does not consume audio ticks.
                    idx++;
                    guard++;
                    continue;
                }
                int stepTicks = w <= 0x0F ? Math.Max(1, (int)w) : 1;
                if (w >= 0x10 && (w & Gt2Constants.WaveNoise) != 0)
                {
                    sawNoise = true;
                    ticks += stepTicks;
                }
                else if (sawNoise && w >= 0x10 && (w & (Gt2Constants.WaveTri | Gt2Constants.WaveSaw | Gt2Constants.WavePulse)) != 0)
                {
                    sawTonalAfterNoise = true;
                    break;
                }
                else if (w <= 0x0F && sawNoise)
                {
                    ticks += stepTicks;
                }
                else
                {
                    break;
                }
                idx++;
                guard++;
            }
        }

        if (sawNoise && (sawTonalAfterNoise || taggedCombo))
            return (byte)Math.Clamp(ticks, 1, 255);
        return taggedCombo ? (byte)1 : (byte)0;
    }
}
