using System.Text;

namespace ChipForge.Core;

/// <summary>
/// Exports a <see cref="PreviewTrackerSnapshot"/> (Standalone song, imported .sng, or edited arrangement)
/// to a standard SMF Type-1 (.mid) file with one track per active SID voice.
/// </summary>
public static class MidiExporter
{
    public static void ExportToFile(PreviewTrackerSnapshot snapshot, string path, string? songTitle = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(path, ExportToBytes(snapshot, songTitle));
    }

    public static byte[] ExportToBytes(PreviewTrackerSnapshot snapshot, string? songTitle = null)
    {
        const int ppq = 480;
        int beatRows = Math.Max(1, snapshot.BeatRows);
        int ticksPerRow = Math.Max(1, ppq / beatRows);
        int tempoUs = Math.Clamp((int)Math.Round(snapshot.SecPerRow * beatRows * 1_000_000.0), 200_000, 1_500_000);

        var tracks = new List<byte[]>();

        // Track 0: Tempo & Time Signature meta track
        tracks.Add(BuildMetaTrack(songTitle ?? "SID Export", tempoUs, snapshot.TsNum, snapshot.TsDen));

        // One track per active SID voice (up to 9 voices)
        for (int ch = 0; ch < snapshot.TotalVoices && ch < snapshot.ChannelRows.Length; ch++)
        {
            var col = snapshot.ChannelRows[ch];
            var events = new List<(int Tick, byte[] Data)>();

            string trackName = $"SID {(ch / 3) + 1} V{(ch % 3) + 1}";
            var nameBytes = Encoding.ASCII.GetBytes(trackName);
            var metaName = new byte[3 + nameBytes.Length];
            metaName[0] = 0xFF;
            metaName[1] = 0x03;
            metaName[2] = (byte)Math.Min(127, nameBytes.Length);
            Buffer.BlockCopy(nameBytes, 0, metaName, 3, metaName[2]);
            events.Add((0, metaName));

            byte midiCh = (byte)(ch % 16);
            if (midiCh == 9) midiCh = 10; // avoid GM percussion channel for melodic voices

            // Emit initial General MIDI Program Change mapped from first used SID instrument on this voice
            int firstInstId = 0;
            for (int r = 0; r < snapshot.TotalRows && r < col.Length; r++)
                if (col[r].Inst > 0) { firstInstId = col[r].Inst; break; }
            byte gmProg = MapSidInstrumentToGmProgram(snapshot.FindInstrument(firstInstId));
            events.Add((0, [(byte)(0xC0 | midiCh), gmProg]));

            int activePitch = -1;
            for (int r = 0; r < snapshot.TotalRows && r < col.Length; r++)
            {
                int tick = r * ticksPerRow;
                byte n = col[r].Note;
                if (n == Gt2Constants.NoteKeyOff)
                {
                    if (activePitch >= 0)
                    {
                        events.Add((tick, [(byte)(0x80 | midiCh), (byte)activePitch, 0]));
                        activePitch = -1;
                    }
                }
                else if (n is >= Gt2Constants.NoteMin and <= Gt2Constants.NoteMax)
                {
                    if (activePitch >= 0)
                        events.Add((tick, [(byte)(0x80 | midiCh), (byte)activePitch, 0]));
                    int pitch = Math.Clamp((n - Gt2Constants.NoteMin) + Gt2Constants.MidiNoteOffset, 0, 127);
                    events.Add((tick, [(byte)(0x90 | midiCh), (byte)pitch, 100]));
                    activePitch = pitch;
                }
            }

            if (activePitch >= 0)
                events.Add((snapshot.TotalRows * ticksPerRow, [(byte)(0x80 | midiCh), (byte)activePitch, 0]));

            if (events.Count > 1)
                tracks.Add(SerializeTrack(events));
        }

        using var ms = new MemoryStream();
        // Header MThd
        ms.Write("MThd"u8);
        WriteBE32(ms, 6);
        WriteBE16(ms, 1); // Type 1
        WriteBE16(ms, (ushort)tracks.Count);
        WriteBE16(ms, ppq);

        foreach (var trk in tracks)
            ms.Write(trk);

        return ms.ToArray();
    }

    private static byte MapSidInstrumentToGmProgram(InstrumentDef? ins)
    {
        if (ins is null || string.IsNullOrWhiteSpace(ins.Name)) return 80; // Lead 1 (Square)
        string n = ins.Name.ToLowerInvariant();
        if (n.Contains("floe") || n.Contains("flut") || n.Contains("block")) return 73; // Flute
        if (n.Contains("fiedel") || n.Contains("viol") && !n.Contains("gamba")) return 40; // Violin
        if (n.Contains("cello") || n.Contains("gamba") || n.Contains("bass")) return 42; // Cello
        if (n.Contains("laute") || n.Contains("gitar") || n.Contains("pizz")) return 24; // Nylon Guitar
        if (n.Contains("harfe") || n.Contains("harp")) return 46; // Orchestral Harp
        if (n.Contains("cembal") || n.Contains("virginal")) return 6; // Harpsichord
        if (n.Contains("orgel") || n.Contains("positiv")) return 19; // Church Organ
        if (n.Contains("tromp") || n.Contains("zink")) return 56; // Trumpet
        if (n.Contains("posaune") || n.Contains("horn")) return 57; // Trombone
        if (n.Contains("schalmei") || n.Contains("oboe") || n.Contains("krumm")) return 68; // Oboe
        if (n.Contains("vokal") || n.Contains("chor") || n.Contains("cantus")) return 52; // Choir Aahs
        if (n.Contains("glock") || n.Contains("bell")) return 14; // Tubular Bells
        if (n.Contains("pauke") || n.Contains("timp")) return 47; // Timpani
        return 80; // Synth Square Lead
    }

    private static byte[] BuildMetaTrack(string title, int tempoUs, int tsNum, int tsDen)
    {
        var events = new List<(int Tick, byte[] Data)>();

        var titleBytes = Encoding.ASCII.GetBytes(title.Length > 60 ? title[..60] : title);
        var metaTitle = new byte[3 + titleBytes.Length];
        metaTitle[0] = 0xFF;
        metaTitle[1] = 0x03;
        metaTitle[2] = (byte)titleBytes.Length;
        Buffer.BlockCopy(titleBytes, 0, metaTitle, 3, titleBytes.Length);
        events.Add((0, metaTitle));

        events.Add((0, [0xFF, 0x51, 0x03, (byte)((tempoUs >> 16) & 0xFF), (byte)((tempoUs >> 8) & 0xFF), (byte)(tempoUs & 0xFF)]));

        byte denPow = tsDen switch { 2 => 1, 8 => 3, 16 => 4, _ => 2 };
        events.Add((0, [0xFF, 0x58, 0x04, (byte)Math.Clamp(tsNum, 1, 16), denPow, 24, 8]));

        return SerializeTrack(events);
    }

    private static byte[] SerializeTrack(List<(int Tick, byte[] Data)> events)
    {
        events.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        using var body = new MemoryStream();
        int lastTick = 0;
        foreach (var (tick, data) in events)
        {
            WriteVlq(body, Math.Max(0, tick - lastTick));
            body.Write(data);
            lastTick = tick;
        }
        // End of Track
        WriteVlq(body, 0);
        body.Write([0xFF, 0x2F, 0x00]);

        byte[] bodyBytes = body.ToArray();
        using var trk = new MemoryStream(8 + bodyBytes.Length);
        trk.Write("MTrk"u8);
        WriteBE32(trk, (uint)bodyBytes.Length);
        trk.Write(bodyBytes);
        return trk.ToArray();
    }

    private static void WriteVlq(Stream s, int value)
    {
        uint v = (uint)Math.Max(0, value);
        uint buf = v & 0x7F;
        while ((v >>= 7) > 0)
        {
            buf <<= 8;
            buf |= (v & 0x7F) | 0x80;
        }
        while (true)
        {
            s.WriteByte((byte)(buf & 0xFF));
            if ((buf & 0x80) != 0) buf >>= 8;
            else break;
        }
    }

    private static void WriteBE16(Stream s, ushort val)
    {
        s.WriteByte((byte)(val >> 8));
        s.WriteByte((byte)(val & 0xFF));
    }

    private static void WriteBE32(Stream s, uint val)
    {
        s.WriteByte((byte)((val >> 24) & 0xFF));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)(val & 0xFF));
    }
}
