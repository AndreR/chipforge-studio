using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Midi2Sid.Core;

public sealed class LoudnessRegisterEntry
{
    [JsonPropertyName("sustain_lufs")]
    public double? SustainLufs { get; set; }
}

public sealed class LoudnessProfileEntry
{
    [JsonPropertyName("avg_sustain_lufs")]
    public double AvgSustainLufs { get; set; } = -26.0;

    [JsonPropertyName("pitch_anchors")]
    public List<List<double>>? PitchAnchors { get; set; }

    [JsonPropertyName("registers")]
    public Dictionary<string, LoudnessRegisterEntry>? Registers { get; set; }
}

public static partial class MidiParser
{
    public static string Gt2RelocExe =>
        Environment.GetEnvironmentVariable("GT2RELOC") is { Length: > 0 } env ? env : "gt2reloc";

    public static string Zx02Exe =>
        Environment.GetEnvironmentVariable("ZX02_EXE") is { Length: > 0 } env ? env : "zx02";

    private static readonly Lazy<Dictionary<string, LoudnessProfileEntry>> LazyLoudnessProfile8580 =
        new(() => LoadLoudnessProfile("8580"));

    private static readonly Lazy<Dictionary<string, LoudnessProfileEntry>> LazyLoudnessProfile6581 =
        new(() => LoadLoudnessProfile("6581"));

    public static Dictionary<string, LoudnessProfileEntry> LoudnessProfile => LazyLoudnessProfile8580.Value;

    public static Dictionary<string, LoudnessProfileEntry> GetLoudnessProfile(string? sidModel = "8580") =>
        string.Equals(sidModel, "6581", StringComparison.Ordinal)
            ? LazyLoudnessProfile6581.Value
            : LazyLoudnessProfile8580.Value;

    public static Dictionary<string, LoudnessProfileEntry> LoadLoudnessProfile(string sidModel = "8580")
    {
        string model = string.Equals(sidModel, "6581", StringComparison.Ordinal) ? "6581" : "8580";
        var result = new Dictionary<string, LoudnessProfileEntry>(StringComparer.Ordinal);
        string fileName = $"instrument_loudness_profile_{model}.json";
        string overridePath = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (!File.Exists(overridePath) && model == "8580")
            overridePath = Path.Combine(AppContext.BaseDirectory, "Assets", "instrument_loudness_profile.json");

        try
        {
            using Stream? stream = File.Exists(overridePath)
                ? File.OpenRead(overridePath)
                : typeof(MidiParser).Assembly.GetManifestResourceStream($"Midi2Sid.Core.Assets.{fileName}");
            if (stream is null)
                return result;

            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return result;

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.StartsWith('_') || prop.Value.ValueKind != JsonValueKind.Object)
                    continue;
                var entry = prop.Value.Deserialize<LoudnessProfileEntry>();
                if (entry is not null)
                    result[prop.Name] = entry;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [WARN] Could not load loudness profile ({model}): {ex.Message}");
            return [];
        }

        return result;
    }

    public static double GetInstLufs(
        int instId,
        double? pitch = null,
        bool forDucking = false,
        IReadOnlyDictionary<string, LoudnessProfileEntry>? profileDict = null)
    {
        if (forDucking && GmPrograms.PercussionTransientInsts.Contains(instId))
            return -25.0;

        var prof = profileDict ?? LoudnessProfile;
        string sId = instId.ToString();
        if (!prof.TryGetValue(sId, out var pData))
            return -26.0;

        double avgLufs = pData.AvgSustainLufs;
        if (pitch is not { } pVal)
            return avgLufs;

        var anchors = new List<(double Pitch, double Lufs)>();
        if (pData.PitchAnchors is { Count: > 0 } paList)
        {
            foreach (var pair in paList)
            {
                if (pair.Count >= 2)
                    anchors.Add((pair[0], pair[1]));
            }
            anchors = anchors.OrderBy(a => a.Pitch).ToList();
        }
        else if (pData.Registers is { Count: > 0 } regs)
        {
            ReadOnlySpan<(string Key, double Pitch)> regMap =
            [
                ("c2", 36.0),
                ("c3", 48.0),
                ("c4", 60.0),
                ("c5", 72.0),
            ];
            foreach (var (regK, regP) in regMap)
            {
                if (regs.TryGetValue(regK, out var regEntry) && regEntry.SustainLufs is { } sLufs)
                    anchors.Add((regP, sLufs));
            }
        }

        if (anchors.Count == 0)
            return avgLufs;
        if (anchors.Count == 1)
            return anchors[0].Lufs;

        if (pVal <= anchors[0].Pitch)
        {
            var (p0, l0) = anchors[0];
            var (p1, l1) = anchors[1];
            double t = Math.Max(-1.0, (pVal - p0) / Math.Max(1e-6, p1 - p0));
            return l0 + t * (l1 - l0);
        }

        for (int idxA = 0; idxA < anchors.Count - 1; idxA++)
        {
            var (p0, l0) = anchors[idxA];
            var (p1, l1) = anchors[idxA + 1];
            if (pVal <= p1 || idxA == anchors.Count - 2)
            {
                double t = Math.Min(2.0, (pVal - p0) / Math.Max(1e-6, p1 - p0));
                return l0 + t * (l1 - l0);
            }
        }

        return avgLufs;
    }

    public static int QuantizeDurationToMusicalBin(int durRows, double? secPerRow = null)
    {
        if (secPerRow is not null)
            return 8;
        if (durRows <= 1)
            return 1;

        int bestBin = GmPrograms.StandardDurBins[0];
        double bestErr = double.MaxValue;
        foreach (int b in GmPrograms.StandardDurBins)
        {
            double err = Math.Abs(Math.Log2(b / (double)durRows));
            if (err < bestErr)
            {
                bestErr = err;
                bestBin = b;
            }
        }
        return bestBin;
    }

    public static int MidiPitchToGt(int pitch, int maxWtRel = 0)
    {
        while (pitch >= 24 && (pitch - 12) + maxWtRel > 95)
            pitch -= 12;
        if (pitch < 12)
            pitch = 12;
        if (pitch > 104)
            pitch = 104;
        return 0x60 + (pitch - 12);
    }

    public static ParsedMidi ParseMidiFull(string path) =>
        ParseMidiFull(path, out _);

    public static ParsedMidi ParseMidiFull(
        string path,
        out List<(List<(int Tick, int Pan)> Events, bool HasPan)> trackPan)
    {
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
        trackPan = [];
        var tempos = new List<(int Tick, int SeqIdx, int TempoUs)>();
        int tsNum = 4;
        int tsDen = 4;
        bool hasExplicitTs = false;
        (int Sf, int Mi)? keySig = null;
        int seqIdx = 0;

        var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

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
            var active = new Dictionary<(int Ch, int Note), (int Stk, int Vel, int Cc7, int Cc11, int Prog, int Pitch, int Cc1)>();
            var chNotes = new List<MidiNoteRaw>[16];
            var chExpr = new List<(int Tick, int Cc11)>[16];
            var chProg = new int[16];
            var chProgExplicit = new bool[16];
            var chCc7 = new int[16];
            var chCc10 = new List<(int Tick, int Pan)>[16];
            var chHasPan = new bool[16];
            var chCc11 = new int[16];
            var chCc1 = new int[16];
            var chPedalOn = new int?[16];
            var chPedals = new List<(int On, int Off)>[16];
            var chPbEvents = new List<(int Tick, int Pb)>[16];

            for (int c = 0; c < 16; c++)
            {
                chNotes[c] = [];
                chExpr[c] = [(0, 127)];
                chCc7[c] = 100;
                chCc10[c] = [(0, 64)];
                chCc11[c] = 127;
                chPedals[c] = [];
                chPbEvents[c] = [];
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
                                if (active.Remove((ch, note), out var prev))
                                {
                                    if (prev.Vel > 5 && prev.Cc7 > 8 && prev.Cc11 > 8)
                                        chNotes[ch].Add(new MidiNoteRaw(prev.Stk, Math.Max(1, ticks - prev.Stk), prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note));
                                }
                                active[(ch, note)] = (ticks, vel, chCc7[ch], chCc11[ch], pProg, pPitch, chCc1[ch]);
                            }
                            else if (active.Remove((ch, note), out var prev))
                            {
                                if (prev.Vel > 5 && prev.Cc7 > 8 && prev.Cc11 > 8)
                                    chNotes[ch].Add(new MidiNoteRaw(prev.Stk, Math.Max(1, ticks - prev.Stk), prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note));
                            }
                        }
                        else if (vel > 0)
                        {
                            if (active.Remove((ch, note), out var prev))
                            {
                                if (prev.Vel > 5 && prev.Cc7 > 8 && prev.Cc11 > 8 && ticks > prev.Stk)
                                    chNotes[ch].Add(new MidiNoteRaw(prev.Stk, ticks - prev.Stk, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0));
                            }
                            active[(ch, note)] = (ticks, vel, chCc7[ch], chCc11[ch], chProg[ch], note, chCc1[ch]);
                        }
                        else if (active.Remove((ch, note), out var prev))
                        {
                            if (prev.Vel > 5 && prev.Cc7 > 8 && prev.Cc11 > 8 && ticks > prev.Stk)
                                chNotes[ch].Add(new MidiNoteRaw(prev.Stk, ticks - prev.Stk, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0));
                        }
                    }
                    else if (cmd == 0x80)
                    {
                        if (pos + 2 > tdata.Length)
                            break;
                        int note = tdata[pos];
                        pos += 2;
                        if (active.Remove((ch, note), out var prev))
                        {
                            if (prev.Vel > 5 && prev.Cc7 > 8 && prev.Cc11 > 8 && (ch == 9 || ticks > prev.Stk))
                            {
                                int durN = ch == 9 ? Math.Max(1, ticks - prev.Stk) : (ticks - prev.Stk);
                                chNotes[ch].Add(ch == 9
                                    ? new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note)
                                    : new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0));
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

                        if (cn == 1)
                        {
                            chCc1[ch] = cv;
                            foreach (var key in active.Keys.ToList())
                            {
                                var v = active[key];
                                if (key.Ch == ch && cv > v.Cc1)
                                    active[key] = (v.Stk, v.Vel, v.Cc7, v.Cc11, v.Prog, v.Pitch, cv);
                            }
                        }
                        else if (cn == 7)
                        {
                            chCc7[ch] = cv;
                            foreach (var key in active.Keys.ToList())
                            {
                                var v = active[key];
                                if (key.Ch == ch && cv > v.Cc7)
                                    active[key] = (v.Stk, v.Vel, cv, v.Cc11, v.Prog, v.Pitch, v.Cc1);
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
                            foreach (var key in active.Keys.ToList())
                            {
                                var v = active[key];
                                if (key.Ch == ch && cv > v.Cc11)
                                    active[key] = (v.Stk, v.Vel, v.Cc7, cv, v.Prog, v.Pitch, v.Cc1);
                            }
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
                        else if (cn == 120 || cn == 123)
                        {
                            foreach (var key in active.Keys.Where(k => k.Ch == ch).ToList())
                            {
                                var prev = active[key];
                                active.Remove(key);
                                if (prev.Vel > 5 && prev.Cc7 > 8 && prev.Cc11 > 8 && (ch == 9 || ticks > prev.Stk))
                                {
                                    int durN = ch == 9 ? Math.Max(1, ticks - prev.Stk) : (ticks - prev.Stk);
                                    chNotes[ch].Add(ch == 9
                                        ? new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, key.Note)
                                        : new MidiNoteRaw(prev.Stk, durN, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0));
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
                            chExpr[ch].Add((ticks, 127));
                            chPbEvents[ch].Add((ticks, 0));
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
                        int pbVal = ((msb << 7) | lsb) - 8192;
                        chPbEvents[ch].Add((ticks, pbVal));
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
                if (chPedalOn[chP] is { } pOn && ticks > pOn)
                    chPedals[chP].Add((pOn, ticks));
            }

            foreach (var ((ch, note), prev) in active)
            {
                if (prev.Vel > 5 && prev.Cc7 > 8 && prev.Cc11 > 8)
                {
                    int dur = Math.Max(Math.Max(1, division / 8), ticks - prev.Stk);
                    chNotes[ch].Add(ch == 9
                        ? new MidiNoteRaw(prev.Stk, dur, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0, note)
                        : new MidiNoteRaw(prev.Stk, dur, prev.Pitch, prev.Vel, prev.Prog, prev.Cc7, prev.Cc11, prev.Cc1, 0));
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

                if (ch != 9 && (chPedals[ch].Count > 0 || (chPbEvents[ch].Count >= 1 && chPbEvents[ch].Any(x => x.Pb != 0))))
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
                    bool hasPb = pbList.Count >= 1 && pbList.Any(x => x.Pb != 0);
                    var pbTicks = hasPb ? pbList.Select(x => x.Tick).ToList() : [];

                    var updated = new List<MidiNoteRaw>(chNotes[ch].Count);
                    foreach (var n in chNotes[ch])
                    {
                        int dur = n.DurTick;
                        int sPb = n.PitchBend;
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
                                int idxBefore = BisectRight(pbTicks, n.StartTick) - 1;
                                int p0Pb = idxBefore >= 0 ? pbList[idxBefore].Pb : 0;
                                int idxPb1 = BisectLeft(pbTicks, n.StartTick + dur);
                                int sliceStart = Math.Max(0, idxBefore);
                                int maxPb = p0Pb;
                                int minPb = p0Pb;
                                for (int k = sliceStart; k < idxPb1; k++)
                                {
                                    if (pbList[k].Tick >= n.StartTick)
                                    {
                                        int v = pbList[k].Pb;
                                        if (v > maxPb) maxPb = v;
                                        if (v < minPb) minPb = v;
                                    }
                                }
                                if (maxPb - p0Pb >= 1024)
                                    sPb = 1;
                                else if (minPb - p0Pb <= -1024)
                                    sPb = -1;
                            }
                        }
                        updated.Add(n with { DurTick = dur, PitchBend = sPb });
                    }
                    chNotes[ch] = updated;
                }

                trackNotes.Add(chNotes[ch]);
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
                string lowBase = Path.GetFileName(path).ToLowerInvariant();
                if (domProg is 19 or 20 or 52 or 53 or 54 ||
                    ContainsAny(lowBase, "ave_maria", "arcadelt", "motet", "choral", "missa", "messe"))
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

        if (trackNotes.Count > 0 &&
            !trackProgExplicit.Any(x => x) &&
            trackNotes.SelectMany(tr => tr).All(n => n.Program == 0))
        {
            string lowBase = Path.GetFileName(path).ToLowerInvariant();
            string lowPath = path.ToLowerInvariant();
            int fallbackProg = 0;

            if (ContainsAny(lowBase, "stadtpfeifer", "pezel", "speer", "gefecht", "belagerung", "kampf", "battle", "fanfare", "fight", "cavalry"))
                fallbackProg = 56;
            else if (ContainsAny(lowBase, "praeamb", "choral", "bremen", "neumark", "buxtehude", "scheidemann", "weckmann", "feste_burg", "luther"))
                fallbackProg = 19;
            else if (ContainsAny(lowBase, "liturgie", "kontakion", "vexilla", "polnisch_renaiss", "motet", "ave_maria", "arcadelt"))
                fallbackProg = 52;
            else if (ContainsAny(lowBase, "nordisch", "polska", "halling", "bruralaat", "noring", "lindormen", "irish"))
                fallbackProg = 40;
            else if (ContainsAny(lowBase, "ocean", "daydream", "dreamer", "friend"))
                fallbackProg = 73;
            else if (ContainsAny(lowBase, "emotion", "ending", "credits"))
                fallbackProg = 41;
            else if (lowPath.Contains("biome2_ost", StringComparison.Ordinal) ||
                     ContainsAny(lowBase, "tempus_adest", "kosaken", "cossack", "baltisch"))
                fallbackProg = 15;
            else if (lowPath.Contains("biome3_west", StringComparison.Ordinal) ||
                     ContainsAny(lowBase, "bruegge", "meiskin", "deventer", "groningen", "dowland", "greensleeves", "barleycorn", "ratsmusik", "schop", "intro_theme", "beginning", "menu"))
                fallbackProg = 6;

            if (fallbackProg != 0)
            {
                for (int ti = 0; ti < trackNotes.Count; ti++)
                {
                    trackNotes[ti] = trackNotes[ti]
                        .Select(n => n with { Program = fallbackProg })
                        .ToList();
                }
            }
        }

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
            .Select(n => (int?)n.StartTick)
            .Min() ?? 0;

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
            TrackCc11 = trackCc11,
            Division = division,
            MainBpm = mainBpm,
            Tempos = cleanTempos,
            Metadata = metadata,
        };
    }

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

    public static double DetectOptimalGrid(
        IReadOnlyList<IReadOnlyList<MidiNoteRaw>> tracks,
        int division,
        double mainBpm,
        int multispeed = 1,
        int? maxRows = null) =>
        DetectOptimalGrid(tracks, division, mainBpm, multispeed, maxRows, out _);

    public static double DetectOptimalGrid(
        IReadOnlyList<IReadOnlyList<MidiNoteRaw>> tracks,
        int division,
        double mainBpm,
        int multispeed,
        int? maxRows,
        out bool isFloatGrid)
    {
        int effMaxRows = maxRows is not null ? Math.Max(2800, maxRows.Value) : 2800;
        int grid4th = Math.Max(1, division);
        int grid8th = Math.Max(1, division / 2);
        int gridTriplet = Math.Max(1, division / 6);
        int grid16th = Math.Max(1, division / 4);
        int grid32nd = Math.Max(1, division / 8);

        var allNotes = tracks
            .SelectMany(tr => tr)
            .Where(n => n.Program < 115 && n.DurTick >= 5)
            .ToList();
        var sortedDurs = allNotes.Select(n => n.DurTick).OrderBy(x => x).ToList();
        int p1Dur = sortedDurs.Count > 0 ? sortedDurs[Math.Max(0, (int)(0.01 * (sortedDurs.Count - 1)))] : 0;
        int p5Dur = sortedDurs.Count > 0 ? sortedDurs[Math.Max(0, (int)(0.05 * (sortedDurs.Count - 1)))] : 0;
        int durThresh8thP1 = (int)(grid8th * 0.75);
        int durThresh8thP5 = (int)(grid8th * 0.90);

        int cTriplet = 0;
        int c16th = 0;
        if (division >= 96 && division % 6 == 0)
        {
            int tTrip = division / 3;
            int t16th = division / 4;
            int tol = Math.Max(2, division / 96);
            foreach (var tr in tracks)
            {
                var stks = tr.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
                for (int i = 0; i < stks.Count - 1; i++)
                {
                    int dt = stks[i + 1] - stks[i];
                    if (Math.Abs(dt - tTrip) <= tol)
                        cTriplet++;
                    else if (Math.Abs(dt - t16th) <= tol)
                        c16th++;
                }
            }
        }

        int intCandGrid;
        if (sortedDurs.Count > 0 && mainBpm >= 300.0 && p5Dur >= durThresh8thP5 && p1Dur >= durThresh8thP1)
        {
            intCandGrid = grid4th;
        }
        else if (sortedDurs.Count > 0 && mainBpm >= 165.0 && p5Dur >= durThresh8thP5 && p1Dur >= durThresh8thP1)
        {
            intCandGrid = grid8th;
        }
        else if (cTriplet >= 8 && (c16th <= cTriplet / 4 || (cTriplet >= 24 && cTriplet >= (int)(0.45 * c16th))))
        {
            intCandGrid = gridTriplet;
        }
        else if (mainBpm <= 96.0)
        {
            int min32ndDt = Math.Max(4, division / 16);
            int max32ndDt = (int)(grid16th * 0.65);
            int shortIois = 0;
            foreach (var tr in tracks)
            {
                var stks32 = tr
                    .Where(n => n.Program < 115 && n.DurTick >= 5)
                    .Select(n => n.StartTick)
                    .Distinct()
                    .OrderBy(x => x)
                    .ToList();
                for (int i = 0; i < stks32.Count - 1; i++)
                {
                    int dt = stks32[i + 1] - stks32[i];
                    if (dt >= min32ndDt && dt <= max32ndDt)
                        shortIois++;
                }
            }
            intCandGrid = shortIois >= 5 ? grid32nd : grid16th;
        }
        else
        {
            intCandGrid = grid16th;
        }

        double candGrid = intCandGrid;
        isFloatGrid = false;

        if (allNotes.Count > 0)
        {
            int spanTicks = allNotes.Max(n => n.StartTick + n.DurTick) - allNotes.Min(n => n.StartTick);
            if (intCandGrid == gridTriplet && spanTicks / Math.Max(1, intCandGrid) > effMaxRows)
                intCandGrid = grid16th;
            while (spanTicks / Math.Max(1, intCandGrid) > effMaxRows)
                intCandGrid *= 2;
            candGrid = intCandGrid;

            var iois = new List<int>();
            var secStarts = new List<int>();
            foreach (var tr in tracks)
            {
                if (tr.Count == 0 || tr[0].Program > 119 || GmPrograms.AllPercProgs.Contains(tr[0].Program))
                    continue;
                var stks = tr.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
                for (int i = 0; i < stks.Count - 1; i++)
                {
                    int dt = stks[i + 1] - stks[i];
                    if (dt >= Math.Max(12, division / 8))
                        iois.Add(dt);
                }
                if (stks.Count > 0 && stks[0] >= division * 4)
                    secStarts.Add(stks[0]);
            }

            if (iois.Count >= 20 && candGrid > 5)
            {
                double stdAligned = iois.Count(dt => Math.Abs((dt / candGrid) - Math.Round(dt / candGrid, MidpointRounding.ToEven)) <= 0.12) / (double)iois.Count;
                if (stdAligned < 0.45)
                {
                    var weightedSamples = new List<int>(iois.Count + secStarts.Count * 10);
                    weightedSamples.AddRange(iois);
                    for (int rep = 0; rep < 10; rep++)
                        weightedSamples.AddRange(secStarts);
                    double nWs = weightedSamples.Count;
                    int loG = Math.Max(800, (int)(candGrid * 65));
                    int hiG = (int)(candGrid * 150);
                    double bestG = candGrid;

                    if (loG <= hiG)
                    {
                        int bestGI = loG;
                        double bestSc = 999.0;
                        int stepCoarse = Math.Max(1, (hiG - loG) / 200);

                        double EvalGC(double gC)
                        {
                            double sumE = 0.0;
                            foreach (int dt in weightedSamples)
                                sumE += Math.Abs((dt / gC) - Math.Round(dt / gC, MidpointRounding.ToEven));
                            return (sumE / nWs) + 0.001 * (candGrid / gC);
                        }

                        for (int gI = loG; gI <= hiG; gI += stepCoarse)
                        {
                            double sc = EvalGC(gI / 100.0);
                            if (sc < bestSc)
                            {
                                bestSc = sc;
                                bestGI = gI;
                            }
                        }

                        int fineLo = Math.Max(loG, bestGI - stepCoarse);
                        int fineHi = Math.Min(hiG, bestGI + stepCoarse);
                        bestG = bestGI / 100.0;
                        for (int gI = fineLo; gI <= fineHi; gI++)
                        {
                            double gC = gI / 100.0;
                            double sc = EvalGC(gC);
                            if (sc < bestSc)
                            {
                                bestSc = sc;
                                bestG = gC;
                            }
                        }
                    }

                    var inliers = weightedSamples
                        .Where(dt =>
                        {
                            double r = Math.Round(dt / bestG, MidpointRounding.ToEven);
                            return Math.Abs((dt / bestG) - r) <= 0.18 && r > 0;
                        })
                        .ToList();
                    if (inliers.Count > 0)
                    {
                        double num = 0.0;
                        double den = 0.0;
                        foreach (int dt in inliers)
                        {
                            double r = Math.Round(dt / bestG, MidpointRounding.ToEven);
                            num += dt * r;
                            den += r * r;
                        }
                        if (den > 0)
                            bestG = num / den;
                    }

                    double empAligned = iois.Count(dt => Math.Abs((dt / bestG) - Math.Round(dt / bestG, MidpointRounding.ToEven)) <= 0.12) / (double)iois.Count;
                    if (empAligned >= 0.70 && spanTicks / bestG <= effMaxRows)
                    {
                        candGrid = PyMath.Round(bestG, 5);
                        isFloatGrid = true;
                    }
                }
            }

            var absOnsets = allNotes.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
            if (absOnsets.Count >= 24 && candGrid >= 10)
            {
                const int blkSz = 64;
                var blkRels = new List<int>();
                for (int b0 = 0; b0 < absOnsets.Count; b0 += blkSz)
                {
                    int take = Math.Min(blkSz, absOnsets.Count - b0);
                    if (take >= 8)
                    {
                        int anc = absOnsets[b0];
                        for (int k = 1; k < take; k++)
                            blkRels.Add(absOnsets[b0 + k] - anc);
                    }
                }
                if (blkRels.Count < 16)
                {
                    int tAnchor = absOnsets[0];
                    blkRels = absOnsets.Skip(1).Select(t => t - tAnchor).ToList();
                }

                double nRel = blkRels.Count;
                double absAl0 = blkRels.Count(dt => Math.Abs((dt / candGrid) - Math.Round(dt / candGrid, MidpointRounding.ToEven)) <= 0.15) / nRel;
                if (absAl0 < 0.75)
                {
                    int loA = Math.Max(800, PyMath.RoundToInt(candGrid * 85));
                    int hiA = PyMath.RoundToInt(candGrid * 115);
                    double bestAg = candGrid;
                    double bestAal = absAl0;

                    for (int gi = loA; gi <= hiA; gi += 5)
                    {
                        double gc = gi / 100.0;
                        double al = blkRels.Count(dt => Math.Abs((dt / gc) - Math.Round(dt / gc, MidpointRounding.ToEven)) <= 0.15) / nRel;
                        if (al > bestAal + 1e-6)
                        {
                            bestAal = al;
                            bestAg = gc;
                        }
                    }

                    int fLo = Math.Max(loA, PyMath.RoundToInt(bestAg * 100) - 10);
                    int fHi = Math.Min(hiA, PyMath.RoundToInt(bestAg * 100) + 10);
                    for (int gi = fLo; gi <= fHi; gi++)
                    {
                        double gc = gi / 100.0;
                        double al = blkRels.Count(dt => Math.Abs((dt / gc) - Math.Round(dt / gc, MidpointRounding.ToEven)) <= 0.15) / nRel;
                        if (al > bestAal + 1e-6 ||
                            (Math.Abs(al - bestAal) <= 1e-6 &&
                             Math.Abs(gc - Math.Round(gc, MidpointRounding.ToEven)) < Math.Abs(bestAg - Math.Round(bestAg, MidpointRounding.ToEven))))
                        {
                            bestAal = al;
                            bestAg = gc;
                        }
                    }

                    if (bestAal >= 0.65 && bestAal >= absAl0 + 0.15 && (spanTicks / bestAg) <= effMaxRows)
                    {
                        candGrid = PyMath.Round(bestAg, 5);
                        isFloatGrid = true;
                    }
                }
            }

            double msG = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
            double minSafeRowTicks = Math.Max(3.2, PyMath.RoundToInt(2.0 * msG) + 1);
            int maxHalfSteps = msG >= 4.0 ? 2 : (msG >= 2.0 ? 1 : 0);
            for (int hs = 0; hs < maxHalfSteps; hs++)
            {
                if (candGrid < 8 || spanTicks / (candGrid / 2.0) > Math.Max(5200, effMaxRows))
                    break;
                double secPerHalf = ((candGrid / 2.0) / Math.Max(1, division)) * (60.0 / Math.Max(20.0, mainBpm));
                if ((secPerHalf * GmPrograms.PalFps * msG) < minSafeRowTicks)
                    break;

                bool hasHalfStepRun = false;
                foreach (var tr in tracks)
                {
                    if (tr.Count == 0 || tr[0].Program > 119 || GmPrograms.AllPercProgs.Contains(tr[0].Program))
                        continue;
                    var stks = tr.Select(n => n.StartTick).Distinct().OrderBy(x => x).ToList();
                    int consec = 0;
                    for (int i = 0; i < stks.Count - 1; i++)
                    {
                        double rDt = (stks[i + 1] - stks[i]) / candGrid;
                        if (Math.Abs(rDt - 1.5) <= 0.16 || Math.Abs(rDt - 0.5) <= 0.14)
                        {
                            consec++;
                            if (consec >= 6)
                            {
                                hasHalfStepRun = true;
                                break;
                            }
                        }
                        else
                        {
                            consec = 0;
                        }
                    }
                    if (hasHalfStepRun)
                        break;
                }

                if (hasHalfStepRun)
                {
                    candGrid = PyMath.Round(candGrid / 2.0, 5);
                    isFloatGrid = true;
                }
                else
                {
                    break;
                }
            }
        }

        return candGrid;
    }

    public static (List<QuantizedEvent> Events, int MinTick, int MaxRow) NormalizeAndQuantizeTracks(
        IReadOnlyList<IReadOnlyList<MidiNoteRaw>> tracks,
        double grid = 30.0,
        int division = 480,
        IReadOnlyList<(int Tick, int TempoUs)>? tempos = null,
        int multispeed = 1,
        IReadOnlyList<(List<(int Tick, int Pan)> Events, bool HasPan)>? trackPan = null,
        int numSids = 1,
        bool? isFloatGrid = null)
    {
        bool floatGrid = isFloatGrid ?? (Math.Abs(grid - Math.Truncate(grid)) > 1e-9);
        int intGrid = Math.Max(1, PyMath.RoundToInt(grid));

        double msQ = multispeed == 0 ? 0.5 : Math.Max(1, multispeed);
        double effFps = GmPrograms.PalFps * msQ;

        var allRaw = tracks
            .SelectMany(tr => tr)
            .Where(n => n.Program <= 119 || GmPrograms.AllPercProgs.Contains(n.Program))
            .ToList();
        if (allRaw.Count == 0)
            allRaw = tracks.SelectMany(tr => tr).ToList();
        if (allRaw.Count == 0)
            return ([], 0, 64);

        var tempoTicks = tempos is { Count: > 0 } ? tempos.Select(t => t.Tick).ToList() : [];

        int GetTempoUsAt(double tick)
        {
            if (tempos is null || tempos.Count == 0)
                return 500000;
            int idxT = BisectRight(tempoTicks, tick) - 1;
            return tempos[Math.Max(0, idxT)].TempoUs;
        }

        var trackModes = new List<(int Ti, int ModeRem, double Ratio, int MinStk)>();
        for (int ti = 0; ti < tracks.Count; ti++)
        {
            var tr = tracks[ti];
            if (tr.Count == 0)
                continue;

            var counts = new Dictionary<int, int>();
            var insertionOrder = new List<int>();
            int minStk = int.MaxValue;
            foreach (var n in tr)
            {
                if (n.StartTick < minStk) minStk = n.StartTick;
                int rem = floatGrid
                    ? PyMath.RoundToInt(ModDouble(n.StartTick, grid))
                    : PyMath.Mod(n.StartTick, intGrid);
                if (!counts.TryGetValue(rem, out int c))
                    insertionOrder.Add(rem);
                counts[rem] = c + 1;
            }
            int modeRem = insertionOrder[0];
            int bestCnt = -1;
            foreach (int k in insertionOrder)
            {
                if (counts[k] > bestCnt)
                {
                    bestCnt = counts[k];
                    modeRem = k;
                }
            }
            trackModes.Add((ti, modeRem, bestCnt / (double)tr.Count, minStk));
        }

        int baseRem = 0;
        if (trackModes.Count > 0)
        {
            var bestBase = trackModes
                .OrderByDescending(x => PyMath.Round(x.Ratio, 1))
                .ThenBy(x => x.Ti)
                .First();
            baseRem = bestBase.ModeRem;
        }

        int rawMin = allRaw.Min(n => n.StartTick);
        int minT;
        if (floatGrid)
        {
            double minTd = rawMin - ModDouble(rawMin - baseRem, grid);
            if (minTd > rawMin)
                minTd -= grid;
            minT = (int)minTd;
        }
        else
        {
            minT = rawMin - PyMath.Mod(rawMin - baseRem, intGrid);
            if (minT > rawMin)
                minT -= intGrid;
        }

        var quantizedEvents = new List<QuantizedEvent>();

        var rawExprs = allRaw
            .Select(n =>
            {
                double v = (Math.Max(1.0, n.Velocity) / 127.0) * (Math.Max(1.0, n.Cc7) / 127.0) * (Math.Max(1.0, n.Cc11) / 127.0);
                return Math.Max(1e-4, Math.Pow(v, 1.5));
            })
            .OrderBy(x => x)
            .ToList();
        double p98Expr = rawExprs.Count > 0
            ? rawExprs[Math.Min(rawExprs.Count - 1, (int)(0.98 * rawExprs.Count))]
            : 1.0;
        p98Expr = Math.Max(0.12, Math.Min(1.0, p98Expr));

        const double twoPi = 2.0 * Math.PI;
        for (int ti = 0; ti < tracks.Count; ti++)
        {
            var tr = tracks[ti];
            if (tr.Count == 0)
                continue;

            double sumCos = 0.0;
            double sumSin = 0.0;
            foreach (var n in tr)
            {
                double modVal = floatGrid
                    ? ModDouble(n.StartTick - baseRem, grid)
                    : PyMath.Mod(n.StartTick - baseRem, intGrid);
                double ang = twoPi * (modVal / grid);
                sumCos += Math.Cos(ang);
                sumSin += Math.Sin(ang);
            }
            double rLen = Math.Sqrt(sumCos * sumCos + sumSin * sumSin) / tr.Count;
            double trackOffset = rLen >= 0.75
                ? (Math.Atan2(sumSin, sumCos) / twoPi) * grid
                : 0.0;

            int prog0 = tr[0].Program;
            if (prog0 > 119 && !GmPrograms.AllPercProgs.Contains(prog0))
                continue;

            var byPRaw = new Dictionary<int, List<MidiNoteRaw>>();
            foreach (var n in tr)
            {
                if (!byPRaw.TryGetValue(n.Pitch, out var list))
                {
                    list = [];
                    byPRaw[n.Pitch] = list;
                }
                list.Add(n);
            }

            var coalescedTr = new List<MidiNoteRaw>();
            bool isBowedStr = GmPrograms.Violins.Contains(prog0) ||
                              GmPrograms.Gambas.Contains(prog0) ||
                              GmPrograms.Cellos.Contains(prog0) ||
                              prog0 is 48 or 49 or 50 or 51;
            bool isTimpTrk = prog0 == 47;

            int maxMicroDur = Math.Max(1, (int)(grid * 0.45));
            int maxMicroGap = Math.Max(2, (int)(grid * 0.25));
            int maxTremStep = Math.Min((int)(grid * 1.15), Math.Max(24, division / 6));

            foreach (var pNotesRaw in byPRaw.Values)
            {
                var pNotes = pNotesRaw.OrderBy(x => x.StartTick).ToList();
                var mergedP = new List<MidiNoteRaw>();
                int idxP = 0;
                while (idxP < pNotes.Count)
                {
                    var curN = pNotes[idxP];
                    if (idxP + 1 < pNotes.Count &&
                        curN.DurTick <= maxMicroDur &&
                        (pNotes[idxP + 1].StartTick - (curN.StartTick + curN.DurTick)) is >= 0 and var g && g <= maxMicroGap &&
                        pNotes[idxP + 1].DurTick >= Math.Max((int)(grid * 2.0), curN.DurTick * 3))
                    {
                        var nxtN = pNotes[idxP + 1];
                        int newDur = (nxtN.StartTick + nxtN.DurTick) - curN.StartTick;
                        int? gmDnM = curN.RawDrumNote ?? nxtN.RawDrumNote;
                        pNotes[idxP + 1] = new MidiNoteRaw(
                            curN.StartTick,
                            newDur,
                            curN.Pitch,
                            Math.Max(curN.Velocity, nxtN.Velocity),
                            curN.Program,
                            Math.Max(curN.Cc7, nxtN.Cc7),
                            Math.Max(curN.Cc11, nxtN.Cc11),
                            Math.Max(curN.Cc1, nxtN.Cc1),
                            curN.PitchBend,
                            gmDnM);
                        idxP++;
                        continue;
                    }
                    mergedP.Add(curN);
                    idxP++;
                }

                bool isTimpPitch = isTimpTrk && pNotesRaw.All(n => n.Program == 47);
                if (isBowedStr || isTimpPitch)
                {
                    var finalP = new List<MidiNoteRaw>();
                    idxP = 0;
                    while (idxP < mergedP.Count)
                    {
                        var run = new List<MidiNoteRaw> { mergedP[idxP] };
                        int kP = idxP + 1;
                        while (kP < mergedP.Count)
                        {
                            var prv = run[^1];
                            var nxt = mergedP[kP];
                            int stepTk = nxt.StartTick - prv.StartTick;
                            int gapTk = nxt.StartTick - (prv.StartTick + prv.DurTick);
                            if (prv.DurTick <= maxTremStep &&
                                nxt.DurTick <= maxTremStep &&
                                stepTk > 0 && stepTk <= maxTremStep + Math.Max(2, (int)(grid * 0.35)) &&
                                gapTk >= -5 && gapTk <= Math.Max(2, (int)(grid * 0.5)))
                            {
                                run.Add(nxt);
                                kP++;
                            }
                            else
                            {
                                break;
                            }
                        }

                        if (run.Count >= 4)
                        {
                            if (isBowedStr)
                            {
                                var segStart = run[0];
                                int segMaxV = segStart.Velocity;
                                int segCc7 = segStart.Cc7;
                                int segCc11 = segStart.Cc11;
                                for (int idxRn = 1; idxRn < run.Count; idxRn++)
                                {
                                    var rN = run[idxRn];
                                    var prevRn = run[idxRn - 1];
                                    int spanTk = (prevRn.StartTick + prevRn.DurTick) - segStart.StartTick;
                                    if (spanTk >= (int)(grid * 127.6) ||
                                        (spanTk >= (int)(grid * 8) && Math.Abs(rN.Velocity - segStart.Velocity) >= 15))
                                    {
                                        finalP.Add(new MidiNoteRaw(
                                            segStart.StartTick,
                                            Math.Max((int)grid, spanTk),
                                            segStart.Pitch,
                                            segMaxV,
                                            segStart.Program,
                                            segCc7,
                                            segCc11,
                                            segStart.Cc1,
                                            segStart.PitchBend));
                                        segStart = rN;
                                        segMaxV = rN.Velocity;
                                        segCc7 = rN.Cc7;
                                        segCc11 = rN.Cc11;
                                    }
                                    else
                                    {
                                        segMaxV = Math.Max(segMaxV, rN.Velocity);
                                        segCc7 = Math.Max(segCc7, rN.Cc7);
                                        segCc11 = Math.Max(segCc11, rN.Cc11);
                                    }
                                }
                                var lastN = run[^1];
                                finalP.Add(new MidiNoteRaw(
                                    segStart.StartTick,
                                    Math.Max((int)grid, (lastN.StartTick + lastN.DurTick) - segStart.StartTick),
                                    segStart.Pitch,
                                    segMaxV,
                                    segStart.Program,
                                    segCc7,
                                    segCc11,
                                    segStart.Cc1,
                                    segStart.PitchBend));
                            }
                            else
                            {
                                int lastStrikeTk = -999999;
                                int lastStrikeV = -100;
                                foreach (var rN in run)
                                {
                                    if ((rN.StartTick - lastStrikeTk) >= (int)(grid * 15.6) || (rN.Velocity - lastStrikeV) >= 18)
                                    {
                                        finalP.Add(rN);
                                        lastStrikeTk = rN.StartTick;
                                        lastStrikeV = rN.Velocity;
                                    }
                                }
                            }
                            idxP = kP;
                        }
                        else
                        {
                            finalP.AddRange(run);
                            idxP = kP;
                        }
                    }
                    mergedP = finalP;
                }

                coalescedTr.AddRange(mergedP);
            }

            coalescedTr = coalescedTr
                .OrderBy(x => x.StartTick)
                .ThenByDescending(x => x.Pitch)
                .ToList();
            bool isTremPadTrk = isBowedStr && tr.Count >= 200 && coalescedTr.Count <= 0.30 * tr.Count;
            var curTr = coalescedTr;

            var nextDistinctStk = new int?[curTr.Count];
            int? nxtDStk = null;
            for (int idxB = curTr.Count - 2; idxB >= 0; idxB--)
            {
                if (curTr[idxB + 1].StartTick > curTr[idxB].StartTick)
                    nxtDStk = curTr[idxB + 1].StartTick;
                nextDistinctStk[idxB] = nxtDStk;
            }

            List<(int Tick, int Pan)>? panEvList = null;
            List<int>? panEvTicks = null;
            bool trkHasPan = false;
            if (trackPan is not null && ti < trackPan.Count)
            {
                panEvList = trackPan[ti].Events;
                trkHasPan = trackPan[ti].HasPan;
                if (panEvList.Count > 0)
                    panEvTicks = panEvList.Select(p => p.Tick).ToList();
            }

            var alignedNotes = new List<QuantizedEvent>();
            for (int idxN = 0; idxN < curTr.Count; idxN++)
            {
                var n = curTr[idxN];
                int notePan = 64;
                if (panEvTicks is not null && panEvList is not null)
                {
                    int idxPan = BisectRight(panEvTicks, n.StartTick) - 1;
                    notePan = panEvList[Math.Max(0, idxPan)].Pan;
                }
                if (n.Program > 119 && !GmPrograms.AllPercProgs.Contains(n.Program))
                    continue;

                int prio = GetProgramPriority(n.Program);
                double adjStk = n.StartTick - trackOffset;
                double rem = floatGrid
                    ? ModDouble(adjStk - minT, grid)
                    : ModDouble(adjStk - minT, intGrid);

                double snappedStk;
                if (floatGrid)
                    snappedStk = adjStk;
                else if (rem <= intGrid / 3)
                    snappedStk = adjStk - rem;
                else if (rem >= intGrid - (intGrid / 3))
                    snappedStk = adjStk + (intGrid - rem);
                else
                    snappedStk = adjStk;

                int r0 = (int)(((snappedStk - minT) / grid) + 0.5);
                int durR = Math.Max(1, (int)((n.DurTick / grid) + 0.5));

                if (nextDistinctStk[idxN] is { } nextRawStk)
                {
                    double nextStk = nextRawStk - trackOffset;
                    double stepTicks = nextStk - adjStk;
                    double gapTicks = nextStk - (adjStk + n.DurTick);
                    if (gapTicks >= 0 && gapTicks <= grid && stepTicks > 0)
                    {
                        double gateRatio = n.DurTick / stepTicks;
                        if (gateRatio >= 0.72 || gapTicks <= Math.Max(2, (int)(grid * 0.33)))
                        {
                            int nextR0 = (int)(((nextStk - minT) / grid) + 0.5);
                            if (nextR0 > r0 && (nextR0 - r0) - durR == 1)
                                durR = nextR0 - r0;
                        }
                    }
                }

                double rawExpr = Math.Pow(
                    (Math.Max(1.0, n.Velocity) / 127.0) * (Math.Max(1.0, n.Cc7) / 127.0) * (Math.Max(1.0, n.Cc11) / 127.0),
                    1.5);
                double dyn = Math.Max(0.08, Math.Min(1.00, rawExpr / p98Expr));

                int clampedR0 = Math.Max(0, r0);
                var ev = new QuantizedEvent
                {
                    RawStk = adjStk,
                    RawEnd = adjStk + n.DurTick,
                    R0 = clampedR0,
                    R1 = clampedR0 + durR,
                    Pitch = n.Pitch,
                    Vel = n.Velocity,
                    Prog = n.Program,
                    Progs = [n.Program],
                    ProgVels = new Dictionary<int, int> { [n.Program] = n.Velocity },
                    ProgDyns = new Dictionary<int, double> { [n.Program] = dyn },
                    Trk = ti,
                    Prio = prio,
                    Dyn = dyn,
                    Cc1 = n.Cc1,
                    Pb = n.PitchBend,
                    Pan = notePan,
                    RawDrumNote = n.RawDrumNote,
                    Extra = new Dictionary<string, object?>
                    {
                        ["orig_vel"] = n.Velocity,
                        ["orig_dyn"] = dyn,
                        ["has_explicit_pan"] = trkHasPan,
                        ["is_trem_pad"] = isTremPadTrk,
                    },
                };
                alignedNotes.Add(ev);
            }

            alignedNotes = alignedNotes
                .OrderBy(x => x.RawStk)
                .ThenByDescending(x => x.Pitch)
                .ToList();

            int maxRollStep = Math.Max(8, (int)(grid * 0.90));
            int idxR = 0;
            while (idxR < alignedNotes.Count)
            {
                var rollGrp = new List<QuantizedEvent> { alignedNotes[idxR] };
                int k = idxR + 1;
                while (k < alignedNotes.Count && rollGrp.Count < 6)
                {
                    var prevE = rollGrp[^1];
                    var curE = alignedNotes[k];
                    double dt = curE.RawStk - prevE.RawStk;
                    int tusStep = GetTempoUsAt(prevE.RawStk);
                    double dtFrames = (dt / Math.Max(1, division)) * (tusStep / 1000000.0) * GmPrograms.PalFps;
                    if (dt >= 1 && dt <= maxRollStep &&
                        dtFrames >= 0.45 && dtFrames <= 5.5 &&
                        curE.Pitch >= prevE.Pitch + 2 &&
                        (Math.Abs(curE.RawEnd - rollGrp[0].RawEnd) <= Math.Max(35, (int)grid / 2) ||
                         prevE.RawEnd >= curE.RawStk + (int)(grid * 1.5)))
                    {
                        rollGrp.Add(curE);
                        k++;
                    }
                    else
                    {
                        break;
                    }
                }

                var topEv = rollGrp[^1];
                int beatR0 = rollGrp[0].R0;
                double beatStk = rollGrp[0].RawStk;
                if (rollGrp.Count >= 3 &&
                    (topEv.Pitch - rollGrp[0].Pitch) >= 5 &&
                    (topEv.R1 - beatR0) >= 4 &&
                    rollGrp.Take(rollGrp.Count - 1).All(e => e.RawEnd >= topEv.RawStk + Math.Max(2, (int)(grid * 0.5))))
                {
                    int tusRoll = GetTempoUsAt(beatStk);
                    double avgDtTicks = (topEv.RawStk - beatStk) / (rollGrp.Count - 1);
                    double avgStepFrames = (avgDtTicks / Math.Max(1, division)) * (tusRoll / 1000000.0) * effFps;
                    int maxRollF = Math.Max(2, Math.Min(16, PyMath.RoundToInt(0.030 * effFps)));
                    int rollStepF = Math.Max(1, Math.Min(maxRollF, PyMath.RoundToInt(avgStepFrames)));
                    double halfGrid = floatGrid ? grid / 2.0 : intGrid / 2;
                    bool sharedEnd = rollGrp.Take(rollGrp.Count - 1).All(e => Math.Abs(e.RawEnd - topEv.RawEnd) <= Math.Max(35.0, halfGrid));
                    int maxR1 = rollGrp.Max(e => e.R1);
                    foreach (var e in rollGrp)
                    {
                        e.RawStk = beatStk;
                        e.R0 = beatR0;
                        e.Extra["roll_step_frames"] = rollStepF;
                        e.R1 = sharedEnd ? maxR1 : Math.Max(beatR0 + 2, e.R1);
                    }
                    idxR = k;
                }
                else
                {
                    idxR++;
                }
            }

            alignedNotes = alignedNotes
                .OrderBy(x => x.RawStk)
                .ThenByDescending(x => x.Pitch)
                .ToList();

            int i = 1;
            while (i < alignedNotes.Count)
            {
                var prevEv = alignedNotes[i - 1];
                var curEv = alignedNotes[i];
                double dtTicks = curEv.RawStk - prevEv.RawStk;

                int j = i + 1;
                while (j < alignedNotes.Count && alignedNotes[j].RawStk == curEv.RawStk)
                    j++;

                double pStk = prevEv.RawStk;
                int prevGroupStart = i - 1;
                while (prevGroupStart > 0 && alignedNotes[prevGroupStart - 1].RawStk == pStk)
                    prevGroupStart--;
                int prevPrevIdx = prevGroupStart - 1;

                if (dtTicks >= Math.Max(10.0, grid * 0.45))
                {
                    if (curEv.R0 <= prevEv.R0)
                    {
                        double prevRem = ModDouble(prevEv.RawStk - minT, grid);
                        bool canShiftPrev = prevRem >= grid * 0.5 &&
                                            prevEv.R0 >= 1 &&
                                            (prevPrevIdx < 0 || alignedNotes[prevPrevIdx].R0 < prevEv.R0 - 1);
                        if (canShiftPrev)
                        {
                            for (int kP = prevGroupStart; kP < i; kP++)
                                alignedNotes[kP].R0 -= 1;
                        }
                        else
                        {
                            int newR0 = prevEv.R0 + 1;
                            int curOrigR0 = PyMath.RoundToInt((curEv.RawStk - minT) / grid);
                            int nextOrigR0 = j < alignedNotes.Count
                                ? PyMath.RoundToInt((alignedNotes[j].RawStk - minT) / grid)
                                : (newR0 + 1);
                            if (newR0 <= curOrigR0 + 1 && nextOrigR0 > newR0)
                            {
                                for (int kC = i; kC < j; kC++)
                                {
                                    alignedNotes[kC].R0 = newR0;
                                    alignedNotes[kC].R1 = Math.Max(newR0 + 1, alignedNotes[kC].R1);
                                }
                            }
                        }
                    }
                    else if (prevPrevIdx >= 0 &&
                             dtTicks >= 1.35 * grid && dtTicks <= 1.65 * grid &&
                             (prevEv.RawStk - alignedNotes[prevPrevIdx].RawStk) >= 1.35 * grid &&
                             (prevEv.RawStk - alignedNotes[prevPrevIdx].RawStk) <= 1.65 * grid &&
                             (prevEv.R0 - alignedNotes[prevPrevIdx].R0) == 1 &&
                             (curEv.R0 - prevEv.R0) == 1)
                    {
                        int newR0 = alignedNotes[prevPrevIdx].R0 + 3;
                        for (int kC = i; kC < j; kC++)
                        {
                            alignedNotes[kC].R0 = newR0;
                            alignedNotes[kC].R1 = Math.Max(newR0 + 1, alignedNotes[kC].R1);
                        }
                    }
                }
                i = j;
            }

            int simTol = Math.Max(2, Math.Min(20, (int)(grid * 0.42)));
            var byStart = new Dictionary<int, List<QuantizedEvent>>();
            foreach (var ev in alignedNotes)
            {
                if (!byStart.TryGetValue(ev.R0, out var list))
                {
                    list = [];
                    byStart[ev.R0] = list;
                }
                list.Add(ev);
            }

            var dedupAligned = new List<QuantizedEvent>();
            foreach (int sRow in byStart.Keys.OrderBy(x => x))
            {
                var grpR = byStart[sRow];
                if (grpR.Count <= 1)
                {
                    dedupAligned.AddRange(grpR);
                    continue;
                }

                grpR = grpR
                    .OrderBy(x => x.RawStk)
                    .ThenByDescending(x => x.Vel)
                    .ThenByDescending(x => x.Pitch)
                    .ToList();
                var clusters = new List<List<QuantizedEvent>> { new() { grpR[0] } };
                for (int cIdx = 1; cIdx < grpR.Count; cIdx++)
                {
                    var evC = grpR[cIdx];
                    if (evC.RawStk - clusters[^1][0].RawStk < simTol)
                        clusters[^1].Add(evC);
                    else
                        clusters.Add([evC]);
                }

                if (clusters.Count == 1)
                {
                    dedupAligned.AddRange(clusters[0]);
                }
                else
                {
                    var bestCl = clusters[0];
                    var bestKey = (bestCl.Max(x => x.Vel), bestCl.Max(x => x.Pitch), bestCl[0].RawStk);
                    for (int clIdx = 1; clIdx < clusters.Count; clIdx++)
                    {
                        var cl = clusters[clIdx];
                        var key = (cl.Max(x => x.Vel), cl.Max(x => x.Pitch), cl[0].RawStk);
                        if (key.CompareTo(bestKey) > 0)
                        {
                            bestKey = key;
                            bestCl = cl;
                        }
                    }
                    dedupAligned.AddRange(bestCl);
                }
            }
            alignedNotes = dedupAligned;

            byStart.Clear();
            foreach (var ev in alignedNotes)
            {
                if (!byStart.TryGetValue(ev.R0, out var list))
                {
                    list = [];
                    byStart[ev.R0] = list;
                }
                list.Add(ev);
            }

            var sortedStarts = byStart.Keys.OrderBy(x => x).ToList();
            for (int idxS = 0; idxS < sortedStarts.Count; idxS++)
            {
                int sRow = sortedStarts[idxS];
                var grp = byStart[sRow];
                if (idxS + 1 < sortedStarts.Count)
                {
                    int nextS = sortedStarts[idxS + 1];
                    var nextGrp = byStart[nextS];
                    if (grp.Count == 1 && grp[0].R1 > nextS)
                    {
                        int maxNextR1 = nextGrp.Max(ne => ne.R1);
                        bool isPolySustain =
                            (grp[0].R1 >= nextS + 2 && nextGrp.All(ne => Math.Abs(grp[0].Pitch - ne.Pitch) >= 2)) ||
                            (grp[0].R1 >= maxNextR1 + 2);
                        if (!isPolySustain)
                            grp[0].R1 = nextS;
                    }
                }
                quantizedEvents.AddRange(grp);
            }
        }

        if (quantizedEvents.Count == 0)
            return ([], minT, 64);

        // 0. Consolidate Stereo / Echo / Chorus Shadow-Track Clones
        var byTrkInit = GroupMelodicByTrack(quantizedEvents);
        if (byTrkInit.Count >= 3)
        {
            var shadowTrks = new HashSet<int>();
            var trkKeys = byTrkInit.Keys.OrderBy(x => x).ToList();
            var shadowBuckets = new Dictionary<int, Dictionary<(int Pitch, int R0), List<QuantizedEvent>>>();
            foreach (int tK in trkKeys)
            {
                var bMap = new Dictionary<(int, int), List<QuantizedEvent>>();
                foreach (var ed in byTrkInit[tK])
                {
                    var key = (ed.Pitch, ed.R0);
                    if (!bMap.TryGetValue(key, out var list))
                    {
                        list = [];
                        bMap[key] = list;
                    }
                    list.Add(ed);
                }
                shadowBuckets[tK] = bMap;
            }

            foreach (int tSub in trkKeys)
            {
                if (shadowTrks.Contains(tSub))
                    continue;
                var evsSub = byTrkInit[tSub];
                double avgDynSub = evsSub.Average(e => e.Dyn);
                foreach (int tDom in trkKeys)
                {
                    if (tDom == tSub || shadowTrks.Contains(tDom))
                        continue;
                    var evsDom = byTrkInit[tDom];
                    if (evsSub[0].Prog != evsDom[0].Prog)
                        continue;
                    if (evsSub.Count < 0.70 * evsDom.Count || evsSub.Count > 1.15 * evsDom.Count)
                        continue;
                    double avgDynDom = evsDom.Average(e => e.Dyn);
                    if (avgDynDom < avgDynSub || (avgDynDom == avgDynSub && -tDom < -tSub))
                        continue;

                    var domB = shadowBuckets[tDom];
                    int matchedU = 0;
                    foreach (var es in evsSub)
                    {
                        if (domB.ContainsKey((es.Pitch, es.R0)) ||
                            domB.ContainsKey((es.Pitch, es.R0 - 1)) ||
                            domB.ContainsKey((es.Pitch, es.R0 + 1)))
                        {
                            matchedU++;
                        }
                    }

                    if (matchedU >= 0.80 * evsSub.Count)
                    {
                        shadowTrks.Add(tSub);
                        bool addedToDom = false;
                        foreach (var es in evsSub)
                        {
                            QuantizedEvent? matchedEd = null;
                            foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                            {
                                if (domB.TryGetValue((es.Pitch, es.R0 + rOff), out var candsEd) && candsEd.Count > 0)
                                {
                                    matchedEd = candsEd[0];
                                    break;
                                }
                            }
                            if (matchedEd is not null)
                            {
                                matchedEd.Dyn = Math.Max(matchedEd.Dyn, es.Dyn);
                                foreach (var (pK, vK) in es.ProgVels)
                                    matchedEd.ProgVels[pK] = Math.Max(matchedEd.ProgVels.GetValueOrDefault(pK, 0), vK);
                                foreach (var (pK, dK) in es.ProgDyns)
                                    matchedEd.ProgDyns[pK] = Math.Max(matchedEd.ProgDyns.GetValueOrDefault(pK, 0.0), dK);
                            }
                            else
                            {
                                var esCopy = es.Clone();
                                esCopy.Trk = tDom;
                                esCopy.Extra["_from_shadow"] = true;
                                evsDom.Add(esCopy);
                                quantizedEvents.Add(esCopy);
                                addedToDom = true;
                            }
                        }
                        evsDom.Sort((a, b) =>
                        {
                            int c = a.R0.CompareTo(b.R0);
                            return c != 0 ? c : b.Pitch.CompareTo(a.Pitch);
                        });
                        if (addedToDom)
                        {
                            for (int idxD = 0; idxD < evsDom.Count - 1; idxD++)
                            {
                                if (evsDom[idxD].Extra.TryGetValue("_from_shadow", out var fs) && fs is true &&
                                    evsDom[idxD].R1 > evsDom[idxD + 1].R0 && evsDom[idxD + 1].R0 > evsDom[idxD].R0)
                                {
                                    evsDom[idxD].R1 = evsDom[idxD + 1].R0;
                                }
                            }
                            foreach (var ed in evsDom)
                                ed.Extra.Remove("_from_shadow");
                            var newB = new Dictionary<(int, int), List<QuantizedEvent>>();
                            foreach (var ed in evsDom)
                            {
                                var key = (ed.Pitch, ed.R0);
                                if (!newB.TryGetValue(key, out var list))
                                {
                                    list = [];
                                    newB[key] = list;
                                }
                                list.Add(ed);
                            }
                            shadowBuckets[tDom] = newB;
                        }
                        break;
                    }
                }
            }

            if (shadowTrks.Count > 0)
                quantizedEvents = quantizedEvents.Where(ev => !shadowTrks.Contains(ev.Trk)).ToList();
        }

        // Consolidate homorhythmic unison/octave orchestral section pairs
        var byTrkSec = GroupMelodicByTrack(quantizedEvents);
        if (byTrkSec.Count >= 5)
        {
            var mergedSecShadows = new HashSet<int>();
            var secKeys = byTrkSec.Keys.OrderBy(x => x).ToList();
            var secBuckets = new Dictionary<int, Dictionary<(int Pitch, int R0), List<(int Idx, QuantizedEvent Ev)>>>();
            foreach (int tK in secKeys)
            {
                var bMap = new Dictionary<(int, int), List<(int, QuantizedEvent)>>();
                var listK = byTrkSec[tK];
                for (int idxE = 0; idxE < listK.Count; idxE++)
                {
                    var eS = listK[idxE];
                    var key = (eS.Pitch, eS.R0);
                    if (!bMap.TryGetValue(key, out var list))
                    {
                        list = [];
                        bMap[key] = list;
                    }
                    list.Add((idxE, eS));
                }
                secBuckets[tK] = bMap;
            }

            foreach (int tA in secKeys)
            {
                if (mergedSecShadows.Contains(tA))
                    continue;
                var evsA = byTrkSec[tA];
                double avgA = evsA.Average(e => e.Pitch);
                foreach (int tB in secKeys)
                {
                    if (tB == tA || mergedSecShadows.Contains(tB))
                        continue;
                    var evsB = byTrkSec[tB];
                    if (evsA[0].Prog != evsB[0].Prog)
                        continue;
                    if (evsB.Count < 0.70 * evsA.Count || evsB.Count > 1.35 * evsA.Count)
                        continue;
                    double avgB = evsB.Average(e => e.Pitch);
                    if (avgA < avgB)
                        continue;

                    var bMapB = secBuckets[tB];
                    int matchedAb = 0;
                    int octAb = 0;
                    foreach (var ea in evsA)
                    {
                        int durA = ea.DurRows;
                        QuantizedEvent? foundEb = null;
                        foreach (int sh in (ReadOnlySpan<int>)[0, 12, 24])
                        {
                            foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                            {
                                if (bMapB.TryGetValue((ea.Pitch - sh, ea.R0 + rOff), out var list))
                                {
                                    foreach (var (_, eb) in list)
                                    {
                                        if (Math.Abs(durA - eb.DurRows) <= 2)
                                        {
                                            foundEb = eb;
                                            break;
                                        }
                                    }
                                }
                                if (foundEb is not null) break;
                            }
                            if (foundEb is not null) break;
                        }
                        if (foundEb is not null)
                        {
                            matchedAb++;
                            if ((ea.Pitch - foundEb.Pitch) is 12 or 24)
                                octAb++;
                        }
                    }

                    int minCount = Math.Min(evsA.Count, evsB.Count);
                    if (matchedAb >= 0.78 * minCount && octAb >= 0.20 * minCount)
                    {
                        if ((avgB < 45.0 && avgA <= 56.0) || (avgB >= 58.0 && avgA <= 82.0))
                        {
                            mergedSecShadows.Add(tB);
                            var aMapA = secBuckets[tA];
                            var matchedEaIdxs = new HashSet<int>();
                            foreach (var eb in evsB)
                            {
                                int? matchedIdx = null;
                                QuantizedEvent? matchedEa = null;
                                foreach (int sh in (ReadOnlySpan<int>)[0, 12, 24])
                                {
                                    foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                                    {
                                        if (aMapA.TryGetValue((eb.Pitch + sh, eb.R0 + rOff), out var list))
                                        {
                                            foreach (var (idxEa, ea) in list)
                                            {
                                                if (!matchedEaIdxs.Contains(idxEa))
                                                {
                                                    matchedIdx = idxEa;
                                                    matchedEa = ea;
                                                    break;
                                                }
                                            }
                                        }
                                        if (matchedEa is not null) break;
                                    }
                                    if (matchedEa is not null) break;
                                }
                                if (matchedEa is not null && matchedIdx is { } mIdx)
                                {
                                    matchedEaIdxs.Add(mIdx);
                                    matchedEa.Dyn = Math.Max(matchedEa.Dyn, eb.Dyn);
                                    matchedEa.Vel = Math.Max(matchedEa.Vel, eb.Vel);
                                    matchedEa.Progs.UnionWith(eb.Progs);
                                    foreach (var (pK, vK) in eb.ProgVels)
                                        matchedEa.ProgVels[pK] = Math.Max(matchedEa.ProgVels.GetValueOrDefault(pK, 0), vK);
                                    foreach (var (pK, dK) in eb.ProgDyns)
                                        matchedEa.ProgDyns[pK] = Math.Max(matchedEa.ProgDyns.GetValueOrDefault(pK, 0.0), dK);
                                    if (avgB < 45.0)
                                        matchedEa.Pitch = eb.Pitch;
                                }
                            }
                            foreach (var ea in evsA)
                            {
                                if (ea.Pitch > 89)
                                    ea.Pitch -= 12;
                            }
                            var newAMap = new Dictionary<(int, int), List<(int, QuantizedEvent)>>();
                            for (int idxE = 0; idxE < evsA.Count; idxE++)
                            {
                                var eS = evsA[idxE];
                                var key = (eS.Pitch, eS.R0);
                                if (!newAMap.TryGetValue(key, out var list))
                                {
                                    list = [];
                                    newAMap[key] = list;
                                }
                                list.Add((idxE, eS));
                            }
                            secBuckets[tA] = newAMap;
                            break;
                        }
                    }
                }
            }

            if (mergedSecShadows.Count > 0)
                quantizedEvents = quantizedEvents.Where(ev => !mergedSecShadows.Contains(ev.Trk)).ToList();
        }

        // Consolidate parallel octave-registration doublings
        var byTrkEvs = GroupMelodicByTrack(quantizedEvents);
        var octaveDoubleTrks = new Dictionary<int, int>();
        var octaveDoubleShifts = new Dictionary<int, int>();
        var partialDoubleTrks = new Dictionary<int, (int Partner, int Shift)>();
        var octBuckets = new Dictionary<int, Dictionary<(int Pitch, int R0), List<QuantizedEvent>>>();
        foreach (var (tK, evsK) in byTrkEvs)
        {
            var bMap = new Dictionary<(int, int), List<QuantizedEvent>>();
            foreach (var eK in evsK)
            {
                var key = (eK.Pitch, eK.R0);
                if (!bMap.TryGetValue(key, out var list))
                {
                    list = [];
                    bMap[key] = list;
                }
                list.Add(eK);
            }
            octBuckets[tK] = bMap;
        }

        int maxVoices = Math.Max(3, numSids * 3);
        var polyDiff = new Dictionary<int, int>();
        foreach (var ev in quantizedEvents)
        {
            if (!GmPrograms.AllPercProgs.Contains(ev.Prog))
            {
                int r0 = ev.R0;
                int r1 = Math.Max(r0 + 1, ev.R1);
                polyDiff[r0] = polyDiff.GetValueOrDefault(r0, 0) + 1;
                polyDiff[r1] = polyDiff.GetValueOrDefault(r1, 0) - 1;
            }
        }
        int curP = 0;
        var polyVals = new List<int>();
        foreach (int rk in polyDiff.Keys.OrderBy(x => x))
        {
            curP += polyDiff[rk];
            if (curP > 0)
                polyVals.Add(curP);
        }
        polyVals.Sort();
        int p90Poly = polyVals.Count > 0 ? polyVals[(int)(0.90 * (polyVals.Count - 1))] : 0;
        bool needCrossInstOctFold = p90Poly > maxVoices;

        if (byTrkEvs.Count >= 2)
        {
            var avgPitchByTrk = byTrkEvs.ToDictionary(kv => kv.Key, kv => kv.Value.Average(e => e.Pitch));
            foreach (var (tHi, evsHi) in byTrkEvs)
            {
                double avgHi = avgPitchByTrk[tHi];
                if (avgHi < 74)
                    continue;
                int? bestLo = null;
                int bestCnt = 0;
                int bestShift = 12;
                foreach (int tLo in byTrkEvs.Keys)
                {
                    if (tLo == tHi || avgPitchByTrk[tLo] < 56.0)
                        continue;
                    if (!needCrossInstOctFold && evsHi[0].Prog != byTrkEvs[tLo][0].Prog)
                        continue;

                    var loB = octBuckets[tLo];
                    int cntLo = 0;
                    var shiftsLo = new List<int>();
                    foreach (var eh in evsHi)
                    {
                        int durHi = eh.DurRows;
                        int? matchedSh = null;
                        foreach (int sh in (ReadOnlySpan<int>)[12, 24])
                        {
                            foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1])
                            {
                                if (loB.TryGetValue((eh.Pitch - sh, eh.R0 + rOff), out var list))
                                {
                                    foreach (var el in list)
                                    {
                                        if (Math.Abs(durHi - el.DurRows) <= 2)
                                        {
                                            matchedSh = sh;
                                            break;
                                        }
                                    }
                                }
                                if (matchedSh is not null) break;
                            }
                            if (matchedSh is not null) break;
                        }
                        if (matchedSh is { } mSh)
                        {
                            cntLo++;
                            shiftsLo.Add(mSh);
                        }
                    }

                    if (cntLo > bestCnt && shiftsLo.Count > 0)
                    {
                        bestCnt = cntLo;
                        bestLo = tLo;
                        bestShift = MostCommon(shiftsLo);
                    }
                }

                if (bestLo is { } bLo && bestCnt >= 0.70 * evsHi.Count)
                {
                    octaveDoubleTrks[tHi] = bLo;
                    octaveDoubleShifts[tHi] = bestShift;
                }
                else if (bestLo is { } bLo2 && avgHi >= 80.0 && bestCnt >= 0.45 * evsHi.Count)
                {
                    partialDoubleTrks[tHi] = (bLo2, bestShift);
                }
            }
        }

        if (octaveDoubleTrks.Count > 0)
        {
            var resolvedOctTrks = new Dictionary<int, int>();
            var resolvedOctShifts = new Dictionary<int, int>();
            foreach (int tHi in octaveDoubleTrks.Keys.ToList())
            {
                int cur = octaveDoubleTrks[tHi];
                int accShift = octaveDoubleShifts.GetValueOrDefault(tHi, 12);
                var seen = new HashSet<int> { tHi };
                while (octaveDoubleTrks.TryGetValue(cur, out int nextCur) && !seen.Contains(cur))
                {
                    seen.Add(cur);
                    accShift += octaveDoubleShifts.GetValueOrDefault(cur, 12);
                    cur = nextCur;
                }
                if (!seen.Contains(cur))
                {
                    resolvedOctTrks[tHi] = cur;
                    resolvedOctShifts[tHi] = accShift;
                }
            }
            octaveDoubleTrks = resolvedOctTrks;
            foreach (int tHi in partialDoubleTrks.Keys.ToList())
            {
                var (partnerLo, shiftSemi) = partialDoubleTrks[tHi];
                if (octaveDoubleTrks.TryGetValue(partnerLo, out int finalPartner))
                {
                    partialDoubleTrks[tHi] = (
                        finalPartner,
                        shiftSemi + resolvedOctShifts.GetValueOrDefault(partnerLo, 12));
                }
            }
        }

        if (octaveDoubleTrks.Count > 0 || partialDoubleTrks.Count > 0)
        {
            var nonOctLongByR0 = new HashSet<int>();
            foreach (var cand in quantizedEvents)
            {
                if (!octaveDoubleTrks.ContainsKey(cand.Trk) &&
                    !GmPrograms.AllPercProgs.Contains(cand.Prog) &&
                    cand.DurRows >= 8 &&
                    cand.Pitch >= 60)
                {
                    nonOctLongByR0.Add(cand.R0);
                }
            }

            var foldedEvents = new List<QuantizedEvent>();
            var targetTrkProgs = new Dictionary<int, HashSet<int>>();
            foreach (var evItem in quantizedEvents)
            {
                var ev = evItem;
                if (octaveDoubleTrks.TryGetValue(ev.Trk, out int partnerLo))
                {
                    var loB = octBuckets.GetValueOrDefault(partnerLo);
                    QuantizedEvent? matchedLo = FindOctaveMatch(loB, ev);
                    if (matchedLo is not null)
                    {
                        MergeMatchedOctave(matchedLo, ev, byTrkEvs, targetTrkProgs);
                        continue;
                    }
                    if (ev.DurRows >= 12 && !HasNearbyR0(nonOctLongByR0, ev.R0))
                    {
                        ev = ev.Clone();
                        ev.Pitch -= 12;
                    }
                    else
                    {
                        continue;
                    }
                }
                else if (partialDoubleTrks.TryGetValue(ev.Trk, out var partInfo))
                {
                    var loB = octBuckets.GetValueOrDefault(partInfo.Partner);
                    QuantizedEvent? matchedLo = FindOctaveMatch(loB, ev);
                    if (matchedLo is not null)
                    {
                        MergeMatchedOctave(matchedLo, ev, byTrkEvs, targetTrkProgs);
                        continue;
                    }
                    ev = ev.Clone();
                    ev.Pitch -= partInfo.Shift;
                }
                foldedEvents.Add(ev);
            }

            if (targetTrkProgs.Count > 0)
            {
                foreach (var ev in foldedEvents)
                {
                    if (targetTrkProgs.TryGetValue(ev.Trk, out var progs) && !GmPrograms.AllPercProgs.Contains(ev.Prog))
                        ev.Progs.UnionWith(progs);
                }
            }
            quantizedEvents = foldedEvents;
        }

        // Re-voice bass-program tracks exported in soprano register
        var byTrkPost = GroupMelodicByTrack(quantizedEvents);
        if (byTrkPost.Count >= 2)
        {
            foreach (var (tB, evsB) in byTrkPost)
            {
                if (evsB.All(e => GmPrograms.Cellos.Contains(e.Prog) || GmPrograms.BassLute.Contains(e.Prog) || GmPrograms.Dulzian.Contains(e.Prog)))
                {
                    double avgB = evsB.Average(e => e.Pitch);
                    if (avgB >= 66.0 && byTrkPost.Any(kv => kv.Key != tB && Math.Abs(kv.Value.Average(e => e.Pitch) - avgB) <= 5.0))
                    {
                        foreach (var e in evsB)
                            e.Pitch -= 12;
                    }
                }
            }
        }

        foreach (var ev in quantizedEvents)
        {
            if (!GmPrograms.AllPercProgs.Contains(ev.Prog) && ev.Pitch < 36)
                ev.Pitch += 12;
        }

        var byTrkAvgP = byTrkPost
            .Where(kv => kv.Value.Count > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Average(e => (double)e.Pitch));

        void MergeDedupEv(QuantizedEvent ex, QuantizedEvent ev, bool isP)
        {
            ex.R1 = Math.Max(ex.R1, ev.R1);
            bool evTremPad = ev.Extra.TryGetValue("is_trem_pad", out var evTpObj) && evTpObj is true;
            bool exTremPad = ex.Extra.TryGetValue("is_trem_pad", out var exTpObj) && exTpObj is true;
            bool evHigherVoice = !isP && !evTremPad && ev.Trk != ex.Trk &&
                                 byTrkAvgP.GetValueOrDefault(ev.Trk, 0.0) > byTrkAvgP.GetValueOrDefault(ex.Trk, 0.0) + 1.0;
            bool exHigherVoice = !isP && !exTremPad && ev.Trk != ex.Trk &&
                                 byTrkAvgP.GetValueOrDefault(ex.Trk, 0.0) > byTrkAvgP.GetValueOrDefault(ev.Trk, 0.0) + 1.0;
            bool strictlyHigherPrio = ev.Prio > ex.Prio;
            bool evWins = strictlyHigherPrio ||
                          (ev.Prio == ex.Prio && (evHigherVoice || (ev.Dyn > ex.Dyn && !exHigherVoice)));

            if (evWins)
            {
                ex.Prio = ev.Prio;
                ex.Prog = ev.Prog;
                ex.Trk = ev.Trk;
            }
            if (!isP)
                ex.Progs.UnionWith(ev.Progs);
            ex.Vel = Math.Max(ex.Vel, ev.Vel);
            int evOrigVel = ev.Extra.TryGetValue("orig_vel", out var eov) && eov is int iv ? iv : ev.Vel;
            int exOrigVel = ex.Extra.TryGetValue("orig_vel", out var xov) && xov is int ixv ? ixv : ex.Vel;
            ex.Extra["orig_vel"] = Math.Max(exOrigVel, evOrigVel);

            ex.Dyn = Math.Max(ex.Dyn, ev.Dyn);
            double evOrigDyn = ev.Extra.TryGetValue("orig_dyn", out var eod) && eod is double id ? id : ev.Dyn;
            double exOrigDyn = ex.Extra.TryGetValue("orig_dyn", out var xod) && xod is double ixd ? ixd : ex.Dyn;
            ex.Extra["orig_dyn"] = Math.Max(exOrigDyn, evOrigDyn);

            ex.Cc1 = Math.Max(ex.Cc1, ev.Cc1);
            if (ex.Pb == 0 && ev.Pb != 0)
                ex.Pb = ev.Pb;
            if (ev.Extra.ContainsKey("is_trem_pad") && !evTremPad)
                ex.Extra["is_trem_pad"] = false;

            if (ev.PrefCh is not null && (ex.PrefCh is null || evWins))
                ex.PrefCh = ev.PrefCh;
            if (ev.LockCh is not null && (ex.LockCh is null || evWins))
                ex.LockCh = ev.LockCh;
            if (ev.PadChordIvs is not null && (ex.PadChordIvs is null || evWins))
                ex.PadChordIvs = [.. ev.PadChordIvs];

            foreach (string optK in (ReadOnlySpan<string>)["roll_step_frames", "is_synth_accompany", "is_coda_synth", "is_drum"])
            {
                if (ev.Extra.TryGetValue(optK, out var optV) && (!ex.Extra.ContainsKey(optK) || evWins))
                    ex.Extra[optK] = optV;
            }
            foreach (var (pK, vK) in ev.ProgVels)
                ex.ProgVels[pK] = Math.Max(ex.ProgVels.GetValueOrDefault(pK, 0), vK);
            foreach (var (pK, dK) in ev.ProgDyns)
                ex.ProgDyns[pK] = Math.Max(ex.ProgDyns.GetValueOrDefault(pK, 0.0), dK);
        }

        var dedupDiff = new Dictionary<int, int>();
        foreach (var ev in quantizedEvents)
        {
            if (!GmPrograms.AllPercProgs.Contains(ev.Prog))
            {
                int r0 = ev.R0;
                int r1 = Math.Max(r0 + 1, ev.R1);
                dedupDiff[r0] = dedupDiff.GetValueOrDefault(r0, 0) + 1;
                dedupDiff[r1] = dedupDiff.GetValueOrDefault(r1, 0) - 1;
            }
        }
        var activeMelAtR0 = new Dictionary<int, int>();
        int curDp = 0;
        foreach (int rk in dedupDiff.Keys.OrderBy(x => x))
        {
            curDp += dedupDiff[rk];
            activeMelAtR0[rk] = curDp;
        }

        var earlyDedup = new Dictionary<(int Tier, int R0, int Pitch, int Trk, int Prog, bool IsP), QuantizedEvent>();
        var insertionValues = new List<QuantizedEvent>();
        foreach (var ev in quantizedEvents.OrderBy(x => x.R0).ThenByDescending(x => x.Prio).ThenByDescending(x => x.Pitch))
        {
            bool isP = GmPrograms.AllPercProgs.Contains(ev.Prog);
            bool rowOverCap = !isP && activeMelAtR0.GetValueOrDefault(ev.R0, 0) > maxVoices;
            int progK = (isP || !rowOverCap) ? ev.Prog : 0;
            var k = (0, ev.R0, ev.Pitch, 0, progK, isP);
            var kPrev = (0, ev.R0 - 1, ev.Pitch, 0, progK, isP);

            bool hasK = earlyDedup.TryGetValue(k, out var exK);
            bool hasKPrev = !hasK && !isP && earlyDedup.TryGetValue(kPrev, out var exKPrev);
            bool usePrev = hasKPrev &&
                           ev.DurRows >= 3 &&
                           Math.Abs(ev.R1 - earlyDedup[kPrev].R1) <= 2 &&
                           Math.Abs(ev.RawStk - earlyDedup[kPrev].RawStk) <= grid * 0.6;

            if (!hasK && !usePrev)
            {
                var clone = ev.Clone();
                earlyDedup[k] = clone;
                insertionValues.Add(clone);
            }
            else
            {
                var ex = hasK ? exK! : earlyDedup[kPrev];
                if (Math.Abs(ev.R1 - ex.R1) <= 2 || ev.Trk == ex.Trk)
                {
                    bool keepPure = !isP && numSids >= 2 && !needCrossInstOctFold && ev.Prog != ex.Prog;
                    MergeDedupEv(ex, ev, isP);
                    if (keepPure)
                        ex.Progs = [ex.Prog];
                }
                else
                {
                    var altK = (1, ev.R0, ev.Pitch, 0, progK, isP);
                    if (!earlyDedup.TryGetValue(altK, out var exAlt))
                    {
                        var clone = ev.Clone();
                        earlyDedup[altK] = clone;
                        insertionValues.Add(clone);
                    }
                    else if (Math.Abs(ev.R1 - exAlt.R1) <= 2 || ev.Trk == exAlt.Trk)
                    {
                        bool keepPure = !isP && numSids >= 2 && !needCrossInstOctFold && ev.Prog != exAlt.Prog;
                        MergeDedupEv(exAlt, ev, isP);
                        if (keepPure)
                            exAlt.Progs = [exAlt.Prog];
                    }
                    else
                    {
                        var altTrkK = (2, ev.R0, ev.Pitch, ev.Trk, progK, isP);
                        if (!earlyDedup.ContainsKey(altTrkK))
                        {
                            var clone = ev.Clone();
                            earlyDedup[altTrkK] = clone;
                            insertionValues.Add(clone);
                        }
                        else
                        {
                            var clone = ev.Clone();
                            earlyDedup[altTrkK] = clone;
                            insertionValues.Add(clone);
                        }
                    }
                }
            }
        }

        quantizedEvents = insertionValues
            .OrderBy(x => x.R0)
            .ThenByDescending(x => x.Prio)
            .ThenByDescending(x => x.Pitch)
            .ToList();

        foreach (var ev in quantizedEvents)
        {
            if (GmPrograms.AllPercProgs.Contains(ev.Prog))
            {
                int maxLen = (GmPrograms.Timpani.Contains(ev.Prog) ||
                              GmPrograms.HighBells.Contains(ev.Prog) ||
                              ev.Prog == GmPrograms.PercCymbal) ? 2 : 1;
                ev.R1 = Math.Min(ev.R1, ev.R0 + maxLen);
            }
        }

        int maxRow = quantizedEvents.Max(ev => ev.R1) + 2;
        return (quantizedEvents, minT, maxRow);
    }

    private static int GetProgramPriority(int prog)
    {
        if ((GmPrograms.Flutes.Contains(prog) || GmPrograms.Violins.Contains(prog) ||
             GmPrograms.Shawms.Contains(prog) || GmPrograms.Cornetts.Contains(prog) ||
             GmPrograms.Bagpipes.Contains(prog) || GmPrograms.Choirs.Contains(prog) ||
             GmPrograms.Organs.Contains(prog) || GmPrograms.Krummhorn.Contains(prog) ||
             GmPrograms.Bells.Contains(prog) || GmPrograms.Chalumeau.Contains(prog) ||
             GmPrograms.Accordion.Contains(prog) || GmPrograms.Ocarina.Contains(prog) ||
             GmPrograms.HurdyGurdy.Contains(prog)) &&
            prog is not (48 or 49 or 50 or 51))
            return 10;

        if (GmPrograms.Gambas.Contains(prog) || GmPrograms.Cellos.Contains(prog) ||
            GmPrograms.Dulzian.Contains(prog) || GmPrograms.Sackbuts.Contains(prog) ||
            GmPrograms.Timpani.Contains(prog) || GmPrograms.BassLute.Contains(prog) ||
            prog is 48 or 49 or 50 or 51)
            return 7;

        if (GmPrograms.Lutes.Contains(prog) || GmPrograms.Harps.Contains(prog) ||
            GmPrograms.Virginal.Contains(prog) || GmPrograms.Pianos.Contains(prog) ||
            GmPrograms.Honky.Contains(prog) || GmPrograms.Dulcimer.Contains(prog) ||
            GmPrograms.Psaltery.Contains(prog) || GmPrograms.Pizzicato.Contains(prog))
            return 6;

        if (GmPrograms.Tambourine.Contains(prog) || GmPrograms.Woodblock.Contains(prog) ||
            GmPrograms.Shaker.Contains(prog) || GmPrograms.HighBells.Contains(prog))
            return 5;

        return 4;
    }

    private static Dictionary<int, List<QuantizedEvent>> GroupMelodicByTrack(List<QuantizedEvent> events)
    {
        var dict = new Dictionary<int, List<QuantizedEvent>>();
        foreach (var ev in events)
        {
            if (GmPrograms.AllPercProgs.Contains(ev.Prog))
                continue;
            if (!dict.TryGetValue(ev.Trk, out var list))
            {
                list = [];
                dict[ev.Trk] = list;
            }
            list.Add(ev);
        }
        return dict;
    }

    private static QuantizedEvent? FindOctaveMatch(
        Dictionary<(int Pitch, int R0), List<QuantizedEvent>>? loB,
        QuantizedEvent ev)
    {
        if (loB is null)
            return null;
        foreach (int rOff in (ReadOnlySpan<int>)[0, -1, 1, -2, 2])
        {
            foreach (int sh in (ReadOnlySpan<int>)[0, 12, 24, 36])
            {
                if (loB.TryGetValue((ev.Pitch - sh, ev.R0 + rOff), out var candsLo) && candsLo.Count > 0)
                    return candsLo[0];
            }
        }
        return null;
    }

    private static void MergeMatchedOctave(
        QuantizedEvent matchedLo,
        QuantizedEvent ev,
        Dictionary<int, List<QuantizedEvent>> byTrkEvs,
        Dictionary<int, HashSet<int>> targetTrkProgs)
    {
        matchedLo.Progs.UnionWith(ev.Progs);
        matchedLo.Dyn = Math.Max(matchedLo.Dyn, ev.Dyn);
        foreach (var (pK, vK) in ev.ProgVels)
            matchedLo.ProgVels[pK] = Math.Max(matchedLo.ProgVels.GetValueOrDefault(pK, 0), vK);
        foreach (var (pK, dK) in ev.ProgDyns)
            matchedLo.ProgDyns[pK] = Math.Max(matchedLo.ProgDyns.GetValueOrDefault(pK, 0.0), dK);

        int evCount = byTrkEvs.TryGetValue(ev.Trk, out var evList) ? evList.Count : 0;
        int matchedCount = byTrkEvs.TryGetValue(matchedLo.Trk, out var mList) ? mList.Count : 0;
        if (evCount >= 0.65 * matchedCount)
        {
            if (!targetTrkProgs.TryGetValue(matchedLo.Trk, out var progs))
            {
                progs = [];
                targetTrkProgs[matchedLo.Trk] = progs;
            }
            progs.UnionWith(ev.Progs);
        }
    }

    private static bool HasNearbyR0(HashSet<int> set, int r0)
    {
        for (int rOff = -2; rOff <= 2; rOff++)
        {
            if (set.Contains(r0 + rOff))
                return true;
        }
        return false;
    }

    public static (string? OrigAuthor, string? OrigCopyright, string? OrigYear) ExtractMidiMetadataFromFile(string path)
    {
        string? origAuthor = null;
        string? origCr = null;
        string? origYear = null;

        byte[] data = File.ReadAllBytes(path);
        if (data.Length >= 14 && data[0] == (byte)'M' && data[1] == (byte)'T' && data[2] == (byte)'h' && data[3] == (byte)'d')
        {
            ReadOnlySpan<byte> span = data;
            uint hdrLen = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(4, 4));
            if (hdrLen < 6)
                return (origAuthor, origCr, origYear);

            int pos = 8 + (int)hdrLen;
            var texts = new List<string>();
            var trackNames = new List<string>();
            var crList = new List<string>();

            while (pos + 8 <= data.Length)
            {
                bool isMTrk = data[pos] == (byte)'M' && data[pos + 1] == (byte)'T' && data[pos + 2] == (byte)'r' && data[pos + 3] == (byte)'k';
                pos += 4;
                uint length = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(pos, 4));
                pos += 4;
                int end = (int)Math.Min((long)data.Length, pos + (long)length);
                if (!isMTrk)
                {
                    pos = end;
                    continue;
                }

                int tpos = pos;
                int runningSt = 0;
                while (tpos < end)
                {
                    while (tpos < end)
                    {
                        byte b = data[tpos++];
                        if ((b & 0x80) == 0) break;
                    }
                    if (tpos >= end) break;
                    int st = data[tpos];
                    if (st >= 0x80)
                    {
                        tpos++;
                        if (st < 0xF0)
                            runningSt = st;
                        else if (st < 0xF8)
                            runningSt = 0;
                    }
                    else
                    {
                        if (runningSt == 0)
                        {
                            tpos++;
                            continue;
                        }
                        st = runningSt;
                    }

                    if (st == 0xFF)
                    {
                        if (tpos >= end) break;
                        byte mt = data[tpos++];
                        int ml = 0;
                        while (tpos < end)
                        {
                            byte b = data[tpos++];
                            ml = (ml << 7) | (b & 0x7F);
                            if ((b & 0x80) == 0) break;
                        }
                        int sliceLen = Math.Max(0, Math.Min(end, tpos + ml) - tpos);
                        string txt = Encoding.Latin1.GetString(data, tpos, sliceLen).Trim();
                        tpos += ml;
                        if (txt.Length > 0)
                        {
                            if (mt == 0x02) crList.Add(txt);
                            else if (mt == 0x01) texts.Add(txt);
                            else if (mt == 0x03) trackNames.Add(txt);
                        }
                    }
                    else if (st == 0xF0 || st == 0xF7)
                    {
                        int ml = 0;
                        while (tpos < end)
                        {
                            byte b = data[tpos++];
                            ml = (ml << 7) | (b & 0x7F);
                            if ((b & 0x80) == 0) break;
                        }
                        tpos += ml;
                    }
                    else if (st >= 0xF1 && st <= 0xF6)
                    {
                        tpos += (st == 0xF1 || st == 0xF3) ? 1 : (st == 0xF2 ? 2 : 0);
                    }
                    else if (st >= 0xF8)
                    {
                        // 0 bytes
                    }
                    else
                    {
                        int cmd = st & 0xF0;
                        tpos += (cmd == 0xC0 || cmd == 0xD0) ? 1 : 2;
                    }
                }
                pos = end;
            }

            foreach (string cr in crList)
            {
                string lowerCr = cr.ToLowerInvariant();
                if (lowerCr.Contains("<song author", StringComparison.Ordinal) ||
                    lowerCr.Contains("noteworthy", StringComparison.Ordinal))
                    continue;

                var mYr = YearRegex().Match(cr);
                if (mYr.Success && origYear is null)
                    origYear = mYr.Groups[1].Value;

                string crClean = CopyrightCleanRegex().Replace(cr, "").Trim(' ', ',', ':', '.', '-', '_');
                if (crClean.Length > 2 && origCr is null)
                    origCr = crClean.Split('\n')[0].Trim();
            }

            foreach (string t in texts.Concat(trackNames.Take(2)))
            {
                if (origAuthor is null)
                {
                    var mBy = ComposedByRegex().Match(t);
                    if (mBy.Success)
                    {
                        string cand = mBy.Groups[1].Value.Split(['\r', '\n'], StringSplitOptions.None)[0].Trim();
                        string candLow = cand.ToLowerInvariant();
                        if (cand.Length > 0 && !ContainsAny(candLow, "unregistered", "noteworthy", "converted", "unknown", "rcpconv", "xmi2mid", "software", "exe"))
                            origAuthor = cand;
                    }
                }
                var mYr = YearRegex().Match(t);
                if (mYr.Success && origYear is null)
                    origYear = mYr.Groups[1].Value;
            }
        }

        return (origAuthor, origCr, origYear);
    }

    public static (string Author, string Copyright) ExtractMidiAuthorship(string midiPath)
    {
        string fname = Path.GetFileName(midiPath);
        string lowName = fname.ToLowerInvariant();

        string? metaAuthor = null;
        string? metaCr = null;
        string? metaYear = null;
        if (File.Exists(midiPath))
        {
            try
            {
                (metaAuthor, metaCr, metaYear) = ExtractMidiMetadataFromFile(midiPath);
            }
            catch
            {
                // Ignore metadata parse errors
            }
        }

        string? origAuthor = null;
        string? origCr = null;

        if (ContainsAny(lowName, "country manor", "cavalry", "in the begin", "fight 2", "daydream", "anno 1602", "pitzer"))
        {
            origAuthor = "Markus Pitzer";
            origCr = "1998 Sunflowers";
        }
        else if (ContainsAny(lowName, "som_maintheme", "som_pureland", "som_underworld", "secret of mana", "one_of_them_is_hope"))
        {
            origAuthor = "Hiroki Kikuta";
            origCr = "1993 Square";
        }
        else if (lowName.Contains("settlers", StringComparison.Ordinal) || SettlersRegex().IsMatch(lowName))
        {
            origAuthor = "Haiko Ruttmann";
            origCr = "1996 BlueByte";
        }
        else if (ContainsAny(lowName, "dhalsim", "honda", "street_fighter", "sf2"))
        {
            origAuthor = "Yoko Shimomura";
            origCr = "1991 Capcom";
        }
        else if (lowName.Contains("arcadelt", StringComparison.Ordinal))
        {
            origAuthor = "Jacob Arcadelt";
        }
        else if (lowName.Contains("bruckner", StringComparison.Ordinal))
        {
            origAuthor = "Anton Bruckner";
        }
        else if (lowName.Contains("wolkenstein", StringComparison.Ordinal))
        {
            origAuthor = "O. v. Wolkenstein";
        }
        else if (lowName.Contains("machaut", StringComparison.Ordinal))
        {
            origAuthor = "G. de Machaut";
        }
        else if (lowName.Contains("philippe-de-vitry", StringComparison.Ordinal) || lowName.Contains("vitry", StringComparison.Ordinal))
        {
            origAuthor = "Philippe de Vitry";
        }
        else if (lowName.Contains("isaac", StringComparison.Ordinal))
        {
            origAuthor = "Heinrich Isaac";
            origCr = "Curtis Clark";
        }
        else if (ContainsAny(lowName, "quite noble festivities", "suess") || SssRegex().IsMatch(lowName))
        {
            origAuthor = "Y.Süss & R.Birner";
        }
        else if (ContainsAny(lowName, "rule the world", "glante", "glnte"))
        {
            origAuthor = "Håkan Glänte";
        }
        else if (ContainsAny(lowName, "palaestinalied", "walther"))
        {
            origAuthor = "W. v. d. Vogelweide";
        }
        else if (ContainsAny(lowName, "cantiga", "alfonso") || CantigaRegex().IsMatch(lowName))
        {
            origAuthor = "Alfonso X";
        }
        else
        {
            if (!string.IsNullOrEmpty(metaAuthor))
                origAuthor = metaAuthor;
            if (!string.IsNullOrEmpty(metaCr))
                origCr = (metaYear is not null ? $"{metaYear} " : "") + metaCr;
            else if (!string.IsNullOrEmpty(metaYear))
                origCr = metaYear;
        }

        if (string.IsNullOrEmpty(origAuthor))
        {
            var mArr = ArrangedByRegex().Match(fname);
            if (mArr.Success)
            {
                origAuthor = mArr.Groups[1].Value.Trim();
            }
            else if (fname.Contains(" - ", StringComparison.Ordinal))
            {
                string prefix = fname.Split(" - ", 2)[0].Trim();
                if (prefix.Length is >= 3 and <= 20 &&
                    !DigitsOnlyRegex().IsMatch(prefix) &&
                    !ContainsAny(prefix.ToLowerInvariant(), "anno", "c64", "track"))
                {
                    origAuthor = prefix;
                }
            }
        }

        const string arrSuffix = " / Arr. A. Reichelt";
        const string arrSuffixShort = " / Arr. A.Reichelt";

        string author;
        if (!string.IsNullOrEmpty(origAuthor))
        {
            string full = $"{origAuthor}{arrSuffix}";
            if (full.Length <= 31)
            {
                author = full;
            }
            else
            {
                string full2 = $"{origAuthor}{arrSuffixShort}";
                if (full2.Length <= 31)
                {
                    author = full2;
                }
                else
                {
                    string[] parts = origAuthor.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        string shortOrig = $"{parts[0][0]}. {string.Join(" ", parts.Skip(1))}";
                        string full3 = $"{shortOrig}{arrSuffixShort}";
                        author = full3.Length <= 31 ? full3 : full3[..31];
                    }
                    else
                    {
                        author = full2[..31];
                    }
                }
            }
        }
        else
        {
            author = "Andre Reichelt";
        }

        string copyrightStr;
        if (!string.IsNullOrEmpty(origCr))
        {
            string[] words = origCr.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string cTag;
            if (words.Length >= 2 && words[0].All(char.IsAsciiDigit))
            {
                string compName = words[1].Length > 6 ? words[1][..6] : words[1];
                cTag = $"{words[0]} {compName}" + (words[1].Length > 6 ? "." : "");
            }
            else
            {
                cTag = (origCr.Length > 12 ? origCr[..12] : origCr).Trim();
            }
            string fullCr = $"{cTag} / 2026 Kontor 1364";
            if (fullCr.Length <= 31)
            {
                copyrightStr = fullCr;
            }
            else
            {
                string shortTag = cTag.Length > 6 ? cTag[..6] : cTag;
                string fallbackCr = $"{shortTag} / 2026 Kontor";
                copyrightStr = fallbackCr.Length > 31 ? fallbackCr[..31] : fallbackCr;
            }
        }
        else
        {
            copyrightStr = "2026 Kontor 1364";
        }

        return (author, copyrightStr);
    }

    private static double ModDouble(double a, double m)
    {
        double r = a % m;
        return r < 0 ? r + m : r;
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

    private static int BisectLeft(IReadOnlyList<int> list, int value)
    {
        int lo = 0;
        int hi = list.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (list[mid] < value)
                lo = mid + 1;
            else
                hi = mid;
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

    [GeneratedRegex(@"\b(19\d\d|20\d\d)\b")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"©|\(c\)|copyright|all rights reserved|\b\d{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyrightCleanRegex();

    [GeneratedRegex(@"\b(?:by|composed by|composer:)\s+([A-Za-z0-9_\-\.\s&]{3,25})", RegexOptions.IgnoreCase)]
    private static partial Regex ComposedByRegex();

    [GeneratedRegex(@"(?:^|[^a-z0-9])(?:01-intro|02-settlers|03-settlers|04-settlers|05-settlers)(?:[^a-z0-9]|$)")]
    private static partial Regex SettlersRegex();

    [GeneratedRegex(@"(?:^|[^a-z0-9])sss(?:[^a-z0-9]|$)")]
    private static partial Regex SssRegex();

    [GeneratedRegex(@"(?:^|[^a-z0-9])c(?:10|42|77|100|119|129|166|193|215|332|353|384)(?:[^a-z0-9]|$)")]
    private static partial Regex CantigaRegex();

    [GeneratedRegex(@"arranged by\s+([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ArrangedByRegex();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnlyRegex();
}
