using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace ChipForge.Core;

public static partial class MidiParser
{
    public static ParsedMidi ParseMidiFull(string path) =>
        ParseMidiFull(path, out _);

    /// <summary>
    /// Parses the file. By default notes the SID conversion treats as inaudible (velocity &lt;= 5, or channel volume /
    /// expression &lt;= 8 at note-on) are dropped; <paramref name="includeInaudibleNotes"/> keeps every note
    /// (needed for a faithful SoundFont preview, where a player would still play them quietly).
    /// </summary>
    public static ParsedMidi ParseMidiFull(string path, bool includeInaudibleNotes) =>
        ParseMidiFull(path, out _, includeInaudibleNotes);

    public static ParsedMidi ParseMidiFull(
        string path,
        out List<(List<(int Tick, int Pan)> Events, bool HasPan)> trackPan,
        bool includeInaudibleNotes = false)
    {
        bool IsAudible(int vel, int cc7, int cc11) =>
            includeInaudibleNotes || IsNoteAudible(vel, cc7, cc11);

        byte[] data = File.ReadAllBytes(path);
        if (data.Length < 14 || data[0] != (byte)'M' || data[1] != (byte)'T' || data[2] != (byte)'h' || data[3] != (byte)'d')
            throw new InvalidDataException($"Invalid Standard MIDI File header: {path}");

        ReadOnlySpan<byte> span = data;
        uint length = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4));
        ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(8, 2));
        ushort numTracks = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(10, 2));
        short rawDiv = BinaryPrimitives.ReadInt16BigEndian(span.Slice(12, 2));
        _ = fmt;

        if (length < 6 || 8 + (long)length > data.Length)
            throw new InvalidDataException($"Invalid Standard MIDI File header length ({length}): {path}");

        int division = rawDiv <= 0 ? 480 : rawDiv;
        int idx = 8 + (int)length;

        var trackNotes = new List<List<MidiNoteRaw>>();
        var trackProgExplicit = new List<bool>();
        var trackCc11 = new List<List<(int Tick, int Cc11)>>();
        var trackChannels = new List<int>();
        var globalChannelEvents = new List<MidiChannelEvent>[16];
        for (int c = 0; c < 16; c++)
            globalChannelEvents[c] = [];
        trackPan = [];
        var tempos = new List<(int Tick, int SeqIdx, int TempoUs)>();
        int tsNum = 4;
        int tsDen = 4;
        bool hasExplicitTs = false;
        (int Sf, int Mi)? keySig = null;
        int seqIdx = 0;

        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        // Track persistent SMF format-1 program state across tracks (e.g. dedicated setup/init track).
        var fileChProg = new int[16];
        var fileChProgExplicit = new bool[16];

        for (int t = 0; t < numTracks; t++)
        {
            if (idx + 8 > data.Length)
                break;

            bool isMTrk = data[idx] == (byte)'M' && data[idx + 1] == (byte)'T' && data[idx + 2] == (byte)'r' && data[idx + 3] == (byte)'k';
            uint tlenU = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(idx + 4, 4));
            idx += 8;
            int tlen = (int)Math.Min(tlenU, (uint)Math.Max(0, data.Length - idx));
            ReadOnlySpan<byte> tdata = span.Slice(idx, tlen);
            idx += tlen;

            if (!isMTrk)
                continue;

            int pos = 0;
            int ticks = 0;
            var active = new Dictionary<(int Ch, int Note), List<(int Stk, int Vel, int Cc7, int Cc11, int Prog, int Pitch, int Cc1, int PortaTime, int? PortaSrc, int DrumKit)>>();
            var chNotes = new List<MidiNoteRaw>[16];
            var chExpr = new List<(int Tick, int Cc11)>[16];
            var chProg = new int[16];
            var chProgExplicit = new bool[16];
            var chCc7 = new int[16];
            var chCc10 = new List<(int Tick, int Pan)>[16];
            var chHasPan = new bool[16];
            var chCc11 = new int[16];
            var chCc1 = new int[16];
            var chCc5 = new int[16];
            var chCc65 = new bool[16];
            var chCc84 = new int?[16];
            var chRpnMsb = new int[16];
            var chRpnLsb = new int[16];
            var chNrpnActive = new bool[16];
            var chPbRangeSemi = new int[16];
            var chPbRangeCents = new int[16];
            var chPedalOn = new int?[16];
            var chSawNoteOn = new bool[16];
            var chPedals = new List<(int On, int Off)>[16];
            var chPbEvents = new List<(int Tick, double Semitones)>[16];
            var chRawEvents = new List<MidiChannelEvent>[16];

            for (int c = 0; c < 16; c++)
            {
                chNotes[c] = [];
                chExpr[c] = [(0, 127)];
                chProg[c] = fileChProg[c];
                chProgExplicit[c] = fileChProgExplicit[c];
                chCc7[c] = 100;
                chCc10[c] = [(0, 64)];
                chCc11[c] = 127;
                chRpnMsb[c] = 127;
                chRpnLsb[c] = 127;
                chPbRangeSemi[c] = 2; // Standard GM default ±2 semitones
                chPedals[c] = [];
                chPbEvents[c] = [];
                chRawEvents[c] = [];
            }

            int runningStatus = 0;
            var trackMetaText = new List<string>();

            while (pos < tdata.Length)
            {
                int d = 0;
                while (pos < tdata.Length)
                {
                    byte b = tdata[pos++];
                    d = (d << 7) | (b & 0x7F);
                    if ((b & 0x80) == 0)
                        break;
                }
                ticks += d;
                if (pos >= tdata.Length)
                    break;

                int st = tdata[pos];
                if (st >= 0x80)
                {
                    pos++;
                    if (st < 0xF0)
                        runningStatus = st;
                    else if (st < 0xF8)
                        runningStatus = 0;
                }
                else
                {
                    if (runningStatus == 0)
                    {
                        pos++;
                        continue;
                    }
                    st = runningStatus;
                }

                if (st == 0xFF)
                {
                    if (pos >= tdata.Length)
                        break;
                    byte mt = tdata[pos++];
                    int ml = 0;
                    while (pos < tdata.Length)
                    {
                        byte b = tdata[pos++];
                        ml = (ml << 7) | (b & 0x7F);
                        if ((b & 0x80) == 0)
                            break;
                    }
                    if (mt == 0x2F)
                    {
                        pos += ml;
                        break;
                    }
                    if (mt == 0x51 && ml == 3 && pos + 3 <= tdata.Length)
                    {
                        int tus = (tdata[pos] << 16) | (tdata[pos + 1] << 8) | tdata[pos + 2];
                        if (tus > 0)
                        {
                            tempos.Add((ticks, seqIdx, tus));
                            seqIdx++;
                        }
                    }
                    else if (mt == 0x58 && ml >= 2 && pos + 2 <= tdata.Length)
                    {
                        int denExp = Math.Min(6, (int)tdata[pos + 1]);
                        if (!hasExplicitTs && ticks <= division * 4)
                        {
                            tsNum = Math.Max(1, (int)tdata[pos]);
                            tsDen = 1 << denExp;
                            hasExplicitTs = true;
                        }
                    }
                    else if (mt == 0x59 && ml == 2 && pos + 2 <= tdata.Length)
                    {
                        if (keySig is null)
                        {
                            int sf = tdata[pos];
                            if (sf >= 128)
                                sf -= 256;
                            keySig = (sf, tdata[pos + 1]);
                        }
                    }
                    else if ((mt == 0x03 || mt == 0x04) && ml > 0 && pos + ml <= tdata.Length)
                    {
                        ReadOnlySpan<byte> rawMeta = tdata.Slice(pos, ml);
                        string txt;
                        try
                        {
                            txt = utf8Strict.GetString(rawMeta);
                        }
                        catch (DecoderFallbackException)
                        {
                            txt = Encoding.Latin1.GetString(rawMeta);
                        }
                        txt = txt.Trim('\0', ' ', '\t', '\r', '\n').ToLowerInvariant();
                        if (txt.Length > 0)
                            trackMetaText.Add(txt);
                    }
                    pos += ml;
                }
                else if (st == 0xF0 || st == 0xF7)
                {
                    int ml = 0;
                    while (pos < tdata.Length)
                    {
                        byte b = tdata[pos++];
                        ml = (ml << 7) | (b & 0x7F);
                        if ((b & 0x80) == 0)
                            break;
                    }
                    pos += ml;
                }
                else if (st >= 0xF1 && st <= 0xF6)
                {
                    if (st == 0xF1 || st == 0xF3)
                        pos += 1;
                    else if (st == 0xF2)
                        pos += 2;
                }
                else if (st >= 0xF8)
                {
                    // System Real-Time (0 data bytes)
                }
                else
                {
                    int cmd = st & 0xF0;
                    int ch = st & 0x0F;
                    if (cmd == 0x90)
                    {
                        if (pos + 2 > tdata.Length)
                            break;
                        int note = tdata[pos];
                        int vel = tdata[pos + 1];
                        pos += 2;

                        if (ch == 9)
                        {
                            var (pProg, pPitch) = MapPercussionNote(note);
                            if (vel > 0)
                            {
                                chSawNoteOn[ch] = true;
                                if (active.TryGetValue((ch, note), out var pList) && pList.Count > 0)
                                {
                                    var prev = pList[0];
                                    pList.Clear();
                                    if (IsAudible(prev.Vel, prev.Cc7, prev.Cc11))
                                        chNotes[ch].Add(new MidiNoteRaw(prev.Stk, Math.Max(1, ticks - prev.Stk), prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note, null, 0, DrumKit: prev.DrumKit));
                                }
                                else
                                {
                                    pList = [];
                                    active[(ch, note)] = pList;
                                }
                                pList.Add((ticks, vel, chCc7[ch], chCc11[ch], pProg, pPitch, chCc1[ch], 0, null, chProg[ch]));
                            }
                            else if (active.TryGetValue((ch, note), out var pOffList) && pOffList.Count > 0)
                            {
                                var prev = pOffList[0];
                                pOffList.RemoveAt(0);
                                if (pOffList.Count == 0)
                                    active.Remove((ch, note));
                                if (IsAudible(prev.Vel, prev.Cc7, prev.Cc11))
                                    chNotes[ch].Add(new MidiNoteRaw(prev.Stk, Math.Max(1, ticks - prev.Stk), prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note, null, 0, DrumKit: prev.DrumKit));
                            }
                        }
                        else if (vel > 0)
                        {
                            chSawNoteOn[ch] = true;
                            int? portaSrc = chCc84[ch];
                            int portaTime = (chCc65[ch] || portaSrc.HasValue) ? chCc5[ch] : 0;
                            chCc84[ch] = null;
                            if (!active.TryGetValue((ch, note), out var mList))
                            {
                                mList = [];
                                active[(ch, note)] = mList;
                            }
                            else if (mList.Count > 0 && ticks > mList[^1].Stk)
                            {
                                // On a later retrigger (ticks > prev.Stk), close prior active entries so a
                                // single missing Note-Off cannot shift all subsequent pairings or hang to EOF.
                                foreach (var prev in mList)
                                {
                                    if (IsAudible(prev.Vel, prev.Cc7, prev.Cc11))
                                        chNotes[ch].Add(new MidiNoteRaw(prev.Stk, ticks - prev.Stk, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, null, null, prev.PortaTime, prev.PortaSrc));
                                }
                                mList.Clear();
                            }
                            // Preserve same-tick overlapping identical-pitch Note-Ons via FIFO queue so a short
                            // strum at the same tick never drops a concurrent sustained chord note.
                            mList.Add((ticks, vel, chCc7[ch], chCc11[ch], chProg[ch], note, chCc1[ch], portaTime, portaTime > 0 ? portaSrc : null, 0));
                        }
                        else if (active.TryGetValue((ch, note), out var mOffList) && mOffList.Count > 0)
                        {
                            var prev = mOffList[0];
                            mOffList.RemoveAt(0);
                            if (mOffList.Count == 0)
                                active.Remove((ch, note));
                            if (IsAudible(prev.Vel, prev.Cc7, prev.Cc11) && ticks > prev.Stk)
                                chNotes[ch].Add(new MidiNoteRaw(prev.Stk, ticks - prev.Stk, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, null, null, prev.PortaTime, prev.PortaSrc));
                        }
                    }
                    else if (cmd == 0x80)
                    {
                        if (pos + 2 > tdata.Length)
                            break;
                        int note = tdata[pos];
                        pos += 2;
                        if (active.TryGetValue((ch, note), out var offList) && offList.Count > 0)
                        {
                            var prev = offList[0];
                            offList.RemoveAt(0);
                            if (offList.Count == 0)
                                active.Remove((ch, note));
                            if (IsAudible(prev.Vel, prev.Cc7, prev.Cc11) && (ch == 9 || ticks > prev.Stk))
                            {
                                int durN = ch == 9 ? Math.Max(1, ticks - prev.Stk) : (ticks - prev.Stk);
                                chNotes[ch].Add(ch == 9
                                    ? new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note, null, 0, DrumKit: prev.DrumKit)
                                    : new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, null, null, prev.PortaTime, prev.PortaSrc));
                            }
                        }
                    }
                    else if (cmd == 0xB0)
                    {
                        if (pos + 2 > tdata.Length)
                            break;
                        int cn = tdata[pos];
                        int cv = tdata[pos + 1];
                        pos += 2;
                        if (IsPlaybackController(cn))
                            chRawEvents[ch].Add(new MidiChannelEvent(ticks, false, cn, cv & 0x7F));

                        if (cn == 1)
                        {
                            chCc1[ch] = cv;
                            foreach (var (key, list) in active)
                            {
                                if (key.Ch != ch) continue;
                                for (int i = 0; i < list.Count; i++)
                                {
                                    var v = list[i];
                                    if (cv > v.Cc1)
                                        list[i] = (v.Stk, v.Vel, v.Cc7, v.Cc11, v.Prog, v.Pitch, cv, v.PortaTime, v.PortaSrc, v.DrumKit);
                                }
                            }
                        }
                        else if (cn == 5)
                        {
                            chCc5[ch] = cv & 0x7F;
                        }
                        else if (cn == 6)
                        {
                            if (!chNrpnActive[ch] && chRpnMsb[ch] == 0 && chRpnLsb[ch] == 0)
                            {
                                chPbRangeSemi[ch] = Math.Clamp(cv, 0, 24);
                                chPbRangeCents[ch] = 0; // Reset fractional cents when MSB semitones are updated.
                            }
                        }
                        else if (cn == 7)
                        {
                            chCc7[ch] = cv;
                            foreach (var (key, list) in active)
                            {
                                if (key.Ch != ch) continue;
                                for (int i = 0; i < list.Count; i++)
                                {
                                    var v = list[i];
                                    if (cv > v.Cc7)
                                        list[i] = (v.Stk, v.Vel, cv, v.Cc11, v.Prog, v.Pitch, v.Cc1, v.PortaTime, v.PortaSrc, v.DrumKit);
                                }
                            }
                        }
                        else if (cn == 10)
                        {
                            chCc10[ch].Add((ticks, cv & 0x7F));
                            chHasPan[ch] = true;
                        }
                        else if (cn == 11)
                        {
                            chCc11[ch] = cv;
                            chExpr[ch].Add((ticks, cv));
                            foreach (var (key, list) in active)
                            {
                                if (key.Ch != ch) continue;
                                for (int i = 0; i < list.Count; i++)
                                {
                                    var v = list[i];
                                    if (cv > v.Cc11)
                                        list[i] = (v.Stk, v.Vel, v.Cc7, cv, v.Prog, v.Pitch, v.Cc1, v.PortaTime, v.PortaSrc, v.DrumKit);
                                }
                            }
                        }
                        else if (cn == 38)
                        {
                            if (!chNrpnActive[ch] && chRpnMsb[ch] == 0 && chRpnLsb[ch] == 0)
                                chPbRangeCents[ch] = Math.Clamp(cv, 0, 99);
                        }
                        else if (cn == 64)
                        {
                            if (cv >= 64)
                            {
                                chPedalOn[ch] ??= ticks;
                            }
                            else if (chPedalOn[ch] is { } pOn)
                            {
                                if (ticks > pOn)
                                    chPedals[ch].Add((pOn, ticks));
                                chPedalOn[ch] = null;
                            }
                        }
                        else if (cn == 65)
                        {
                            chCc65[ch] = cv >= 64;
                        }
                        else if (cn == 84)
                        {
                            chCc84[ch] = cv & 0x7F;
                        }
                        else if (cn == 98 || cn == 99)
                        {
                            chNrpnActive[ch] = true;
                        }
                        else if (cn == 100)
                        {
                            chRpnLsb[ch] = cv & 0x7F;
                            chNrpnActive[ch] = false;
                        }
                        else if (cn == 101)
                        {
                            chRpnMsb[ch] = cv & 0x7F;
                            chNrpnActive[ch] = false;
                        }
                        else if (cn == 120 || cn == 123)
                        {
                            foreach (var key in active.Keys.Where(k => k.Ch == ch).ToList())
                            {
                                var list = active[key];
                                active.Remove(key);
                                foreach (var prev in list)
                                {
                                    if (IsAudible(prev.Vel, prev.Cc7, prev.Cc11) && (ch == 9 || ticks > prev.Stk))
                                    {
                                        int durN = ch == 9 ? Math.Max(1, ticks - prev.Stk) : (ticks - prev.Stk);
                                        chNotes[ch].Add(ch == 9
                                            ? new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, key.Note, null, 0, DrumKit: prev.DrumKit)
                                            : new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, null, null, prev.PortaTime, prev.PortaSrc));
                                    }
                                }
                            }
                        }
                        else if (cn == 121)
                        {
                            if (chPedalOn[ch] is { } pOn)
                            {
                                if (ticks > pOn)
                                    chPedals[ch].Add((pOn, ticks));
                                chPedalOn[ch] = null;
                            }
                            chCc1[ch] = 0;
                            chCc11[ch] = 127;
                            chCc65[ch] = false;
                            chCc84[ch] = null;
                            chExpr[ch].Add((ticks, 127));
                            chPbEvents[ch].Add((ticks, 0.0));
                        }
                    }
                    else if (cmd == 0xC0)
                    {
                        if (pos + 1 > tdata.Length)
                            break;
                        chProg[ch] = tdata[pos] & 0x7F;
                        chProgExplicit[ch] = true;
                        pos += 1;
                    }
                    else if (cmd == 0xE0)
                    {
                        if (pos + 2 > tdata.Length)
                            break;
                        int lsb = tdata[pos];
                        int msb = tdata[pos + 1];
                        pos += 2;
                        chRawEvents[ch].Add(new MidiChannelEvent(ticks, true, 0, ((msb & 0x7F) << 7) | (lsb & 0x7F)));
                        int pbVal = ((msb << 7) | lsb) - 8192;
                        double pbRangeSt = chPbRangeSemi[ch] + (chPbRangeCents[ch] / 100.0);
                        double pbSt = (pbVal / 8192.0) * pbRangeSt;
                        chPbEvents[ch].Add((ticks, pbSt));
                    }
                    else if (cmd == 0xA0)
                    {
                        pos += 2;
                    }
                    else if (cmd == 0xD0)
                    {
                        pos += 1;
                    }
                }
            }

            for (int chP = 0; chP < 16; chP++)
            {
                globalChannelEvents[chP].AddRange(chRawEvents[chP]);
                // Only persist program state across tracks from note-less setup/init tracks so
                // a mid-song program change in a note-bearing track cannot leak into another track.
                if (chProgExplicit[chP] && !chSawNoteOn[chP])
                {
                    fileChProg[chP] = chProg[chP];
                    fileChProgExplicit[chP] = true;
                }
            }

            for (int chP = 0; chP < 16; chP++)
            {
                if (chPedalOn[chP] is { } pOn && ticks > pOn)
                    chPedals[chP].Add((pOn, ticks));
            }

            foreach (var ((ch, note), list) in active)
            {
                foreach (var prev in list)
                {
                    if (IsAudible(prev.Vel, prev.Cc7, prev.Cc11))
                    {
                        int dur = Math.Max(Math.Max(1, division / 8), ticks - prev.Stk);
                        chNotes[ch].Add(ch == 9
                            ? new MidiNoteRaw(prev.Stk, dur, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note, null, 0, DrumKit: prev.DrumKit)
                            : new MidiNoteRaw(prev.Stk, dur, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, null, null, prev.PortaTime, prev.PortaSrc));
                    }
                }
            }

            string metaStr = string.Join(" ", trackMetaText);
            int inferredTProg = InferTrackProgramFromMeta(metaStr);

            for (int ch = 0; ch < 16; ch++)
            {
                if (chNotes[ch].Count == 0)
                    continue;

                if (inferredTProg != 0 && !chProgExplicit[ch] && chNotes[ch].All(n => n.Program == 0))
                {
                    chNotes[ch] = chNotes[ch]
                        .Select(n => n with { Program = inferredTProg })
                        .ToList();
                }

                chNotes[ch] = chNotes[ch]
                    .OrderBy(n => n.StartTick)
                    .ThenByDescending(n => n.Pitch)
                    .ToList();

                if (ch != 9 && (chPedals[ch].Count > 0 || chPbEvents[ch].Any(x => Math.Abs(x.Semitones) > 1e-4)))
                {
                    var stksByPitch = new Dictionary<int, List<int>>();
                    foreach (var nS in chNotes[ch])
                    {
                        if (!stksByPitch.TryGetValue(nS.Pitch, out var list))
                        {
                            list = [];
                            stksByPitch[nS.Pitch] = list;
                        }
                        list.Add(nS.StartTick);
                    }

                    var pedList = chPedals[ch];
                    var pedOns = pedList.Select(p => p.On).ToList();
                    var pbList = chPbEvents[ch];
                    bool hasPb = pbList.Any(x => Math.Abs(x.Semitones) > 1e-4);
                    var pbTicks = hasPb ? pbList.Select(x => x.Tick).ToList() : [];

                    var updated = new List<MidiNoteRaw>(chNotes[ch].Count);
                    foreach (var n in chNotes[ch])
                    {
                        int dur = n.DurTick;
                        int sPb = n.PitchBend;
                        IReadOnlyList<PitchBendPoint>? pbCurve = n.PitchBendCurve;
                        if (!GmPrograms.AllPercProgs.Contains(n.Program))
                        {
                            if (pedList.Count > 0)
                            {
                                int endT = n.StartTick + dur;
                                int idxPed = BisectRight(pedOns, endT) - 1;
                                if (idxPed >= 0)
                                {
                                    var (pedOn, pedOff) = pedList[idxPed];
                                    if (pedOn <= endT && endT < pedOff && n.StartTick < pedOff)
                                    {
                                        if (stksByPitch.TryGetValue(n.Pitch, out var pStks))
                                        {
                                            int idxNx = BisectRight(pStks, n.StartTick);
                                            int nextStk = idxNx < pStks.Count ? pStks[idxNx] : pedOff;
                                            if (nextStk > endT)
                                                dur = Math.Max(dur, Math.Min(pedOff, nextStk) - n.StartTick);
                                        }
                                        else
                                        {
                                            int nextStk = pedOff;
                                            if (nextStk > endT)
                                                dur = Math.Max(dur, Math.Min(pedOff, nextStk) - n.StartTick);
                                        }
                                    }
                                }
                            }

                            if (hasPb)
                            {
                                int endT = n.StartTick + dur;
                                int idxBefore = BisectRight(pbTicks, n.StartTick) - 1;
                                double p0St = idxBefore >= 0 ? pbList[idxBefore].Semitones : 0.0;
                                int idxPb1 = BisectRight(pbTicks, endT);
                                int sliceStart = Math.Max(0, idxBefore);
                                double maxSt = p0St;
                                double minSt = p0St;
                                var pts = new List<PitchBendPoint> { new(0, p0St) };
                                for (int k = sliceStart; k < idxPb1; k++)
                                {
                                    int tk = pbList[k].Tick;
                                    if (tk >= n.StartTick && tk <= endT)
                                    {
                                        double stV = pbList[k].Semitones;
                                        if (stV > maxSt) maxSt = stV;
                                        if (stV < minSt) minSt = stV;
                                        int dTick = tk - n.StartTick;
                                        if (pts[^1].DeltaTick == dTick)
                                            pts[^1] = new PitchBendPoint(dTick, stV);
                                        else
                                            pts.Add(new PitchBendPoint(dTick, stV));
                                    }
                                }
                                if (maxSt - p0St >= 0.25)
                                    sPb = 1;
                                else if (minSt - p0St <= -0.25)
                                    sPb = -1;
                                if ((maxSt - minSt) >= 0.15 || Math.Abs(p0St) >= 0.15)
                                    pbCurve = pts;
                            }
                        }
                        updated.Add(n with { DurTick = dur, PitchBend = sPb, PitchBendCurve = pbCurve });
                    }
                    chNotes[ch] = updated;
                }

                trackNotes.Add(chNotes[ch]);
                trackChannels.Add(ch);
                trackProgExplicit.Add(ch != 9 && chProgExplicit[ch]);
                trackCc11.Add(chExpr[ch]);
                trackPan.Add((chCc10[ch], chHasPan[ch]));
            }
        }

        if (trackNotes.Count >= 3)
        {
            var nonZeroProgs = trackNotes
                .SelectMany(tr => tr)
                .Where(n => n.Program != 0 && !GmPrograms.AllPercProgs.Contains(n.Program))
                .Select(n => n.Program)
                .ToList();

            if (nonZeroProgs.Count > 0 &&
                trackNotes.Where((tr, ti) => !trackProgExplicit[ti] && tr.All(n => n.Program == 0)).Any())
            {
                int domProg = MostCommon(nonZeroProgs);
                if (domProg is 19 or 20 or 52 or 53 or 54)
                {
                    for (int ti = 0; ti < trackNotes.Count; ti++)
                    {
                        if (!trackProgExplicit[ti])
                        {
                            trackNotes[ti] = trackNotes[ti]
                                .Select(n => n.Program == 0 ? n with { Program = domProg } : n)
                                .ToList();
                        }
                    }
                }
            }
        }

        // Channel state belongs to the channel, not to the file track that happens to carry it (format-1 files
        // often keep volume / bend / pedal in a different track than the notes): every parsed track gets the
        // complete, tick-ordered controller stream of its channel.
        var trackChannelEvents = trackChannels
            .Select(chn => globalChannelEvents[chn].OrderBy(e => e.Tick).ToList())
            .ToList();

        var sortedTempos = tempos
            .OrderBy(x => x.Tick)
            .ThenBy(x => x.SeqIdx)
            .ToList();

        List<(int Tick, int TempoUs)> cleanTempos;
        if (sortedTempos.Count > 0)
        {
            var sortedTus = sortedTempos.Select(x => x.TempoUs).OrderBy(x => x).ToList();
            int medTus = sortedTus[sortedTus.Count / 2];
            if (medTus >= 2000000)
                cleanTempos = sortedTempos.Select(x => (x.Tick, Math.Max(100000, x.TempoUs / 4))).ToList();
            else
                cleanTempos = sortedTempos.Select(x => (x.Tick, Math.Max(100000, x.TempoUs))).ToList();
        }
        else
        {
            cleanTempos = [(0, 500000)];
        }

        int firstNoteTick = trackNotes
            .SelectMany(tr => tr)
            .Where(n => IsNoteAudible(n.Velocity, n.Cc7, n.Cc11))
            .Select(n => (int?)n.StartTick)
            .Min()
            ?? trackNotes
                .SelectMany(tr => tr)
                .Select(n => (int?)n.StartTick)
                .Min()
            ?? 0;

        int initUs = cleanTempos[0].TempoUs;
        foreach (var (tk, tus) in cleanTempos)
        {
            if (tk <= firstNoteTick + 10)
                initUs = tus;
            else
                break;
        }

        double mainBpm = 60000000.0 / Math.Max(1, initUs);

        var metadata = new MidiMetadata
        {
            TimeSig = (tsNum, tsDen),
            KeySig = keySig,
            HasExplicitTs = hasExplicitTs,
            Bpm = mainBpm,
            TrackPan = trackPan.Select(p => p.Events.Count > 0 ? p.Events[0].Pan : 64).ToList(),
            MinTick = firstNoteTick,
        };

        return new ParsedMidi
        {
            Tracks = trackNotes,
            TrackChannels = trackChannels,
            TrackChannelEvents = trackChannelEvents,
            TrackCc11 = trackCc11,
            Division = division,
            MainBpm = mainBpm,
            Tempos = cleanTempos,
            Metadata = metadata,
        };
    }

    /// <summary>
    /// Controllers a SoundFont player must receive to sound like the source file: bank select MSB/LSB,
    /// modulation, portamento time/on/control, data entry (RPN pitch-bend range), volume, pan, expression,
    /// sustain/sostenuto/soft pedals, reverb/chorus sends, RPN/NRPN selectors, all-sound-off,
    /// reset-all-controllers and all-notes-off.
    /// </summary>
    internal static bool IsNoteAudible(int vel, int cc7, int cc11) =>
        vel > 5 && cc7 > 8 && cc11 > 8;

    /// <summary>
    /// Drops notes below the SID audibility threshold while preserving every track slot
    /// so track indices remain aligned with <see cref="ParseMidiFull(string, bool)"/>
    /// (<c>includeInaudibleNotes: true</c>) and <c>TrackOverride.TrackIndex</c>.
    /// </summary>
    internal static List<List<MidiNoteRaw>> FilterAudibleNotes(List<List<MidiNoteRaw>> rawTracks) =>
        rawTracks
            .Select(t => t.Where(n => IsNoteAudible(n.Velocity, n.Cc7, n.Cc11)).ToList())
            .ToList();

    internal static bool IsPlaybackController(int cc) =>
        cc is 0 or 1 or 5 or 6 or 7 or 10 or 11 or 32 or 38 or 64 or 65 or 66 or 67 or 84 or 91 or 93 or 98 or 99 or 100 or 101 or 120 or 121 or 123;

    private static (int Prog, int Pitch) MapPercussionNote(int note) => note switch
    {
        35 or 36 => (GmPrograms.PercTimpani, 36),
        41 or 43 or 64 => (GmPrograms.PercTimpani, 41),
        45 or 47 or 61 or 63 => (GmPrograms.PercTimpani, 46),
        48 or 50 or 60 or 62 or 65 or 66 => (GmPrograms.PercTimpani, 51),
        37 or 38 or 39 or 40 => (GmPrograms.PercSnare, 48),
        46 or 49 or 51 or 52 or 53 or 55 or 57 or 59 => (GmPrograms.PercCymbal, 60),
        80 or 81 => (GmPrograms.PercHighBell, 71),
        54 => (GmPrograms.PercTambourine, 60),
        42 or 44 or 69 or 70 or 82 => (GmPrograms.PercShaker, 60),
        56 or 75 or 76 or 77 => (GmPrograms.PercWoodblock, 59),
        _ => (GmPrograms.PercTambourine, 60),
    };

    private static int InferTrackProgramFromMeta(string metaStr)
    {
        if (string.IsNullOrEmpty(metaStr))
            return 0;

        bool HasWord(params string[] words)
        {
            foreach (string w in words)
            {
                if (Regex.IsMatch(metaStr, @"\b" + Regex.Escape(w) + @"\b"))
                    return true;
            }
            return false;
        }

        if (HasWord("harpsichord", "clavecin", "cembalo", "virginal", "spinet")) return 6;
        if (HasWord("organ", "orgel", "positiv", "portativ")) return 19;
        if (HasWord("choir", "chor", "vocal", "satb")) return 52;
        if (HasWord("trumpet", "cornet", "cornett", "zink", "fanfare")) return 56;
        if (HasWord("trombone", "sackbut", "posaune")) return 57;
        if (HasWord("bagpipe", "sackpfeife", "synbagpipe")) return 109;
        if (HasWord("oboe", "english horn", "shawm", "schalmei")) return 68;
        if (HasWord("flute", "recorder", "floete", "flöte", "blockflöte", "blockfloete")) return 74;
        if (HasWord("violin", "fiddle", "fiedel")) return 40;
        if (HasWord("contrabass", "contrebasse", "kontrabass", "violone", "guitare basse", "bass guitar", "acoustic bass")) return 43;
        if (HasWord("violoncelle", "cello")) return 42;
        if (HasWord("viola", "bratsche", "gamba")) return 41;
        if (HasWord("harp", "harpe", "harfe")) return 46;
        if (HasWord("sitar", "zither", "psalter", "banjo")) return 104;
        if (HasWord("guitar", "lute", "laute", "theorbe", "archlute")) return 24;
        if (HasWord("soprano", "cantus", "altus", "tenor", "bassus")) return 52;
        return 0;
    }

    private static int BisectRight(IReadOnlyList<int> list, double value)
    {
        int lo = 0;
        int hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (value < list[mid])
                hi = mid;
            else
                lo = mid + 1;
        }
        return lo;
    }

    private static int MostCommon(IEnumerable<int> items)
    {
        var counts = new Dictionary<int, int>();
        var order = new List<int>();
        foreach (int item in items)
        {
            if (!counts.TryGetValue(item, out int c))
                order.Add(item);
            counts[item] = c + 1;
        }
        int best = order[0];
        int bestC = -1;
        foreach (int item in order)
        {
            if (counts[item] > bestC)
            {
                bestC = counts[item];
                best = item;
            }
        }
        return best;
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        foreach (string term in terms)
        {
            if (text.Contains(term, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
