using System.Collections.Generic;
using System.Text;

namespace ChipForge.Gui.Tests.Headless;

internal static class GuiTestFixtures
{
    /// <summary>Builds a minimal valid SMF Type 0 file (1 track, 480 PPQ, 120 BPM, C4-E4-G4-C5).</summary>
    public static byte[] BuildSmfType0CMajorArp()
    {
        var track = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08, // 4/4 time signature
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,       // 120 BPM (500,000 us/quarter)
            0x00, 0xC0, 0x00,                                // Program 0 (Acoustic Grand Piano)
        };

        byte[] notes = [60, 64, 67, 72]; // C4, E4, G4, C5
        foreach (byte note in notes)
        {
            track.AddRange([0x00, 0x90, note, 0x64]);       // Note On, delta 0, vel 100
            track.AddRange([0x83, 0x60, 0x80, note, 0x40]); // Note Off after 480 ticks (VLQ 0x83 0x60)
        }

        track.AddRange([0x00, 0xFF, 0x2F, 0x00]);           // End of Track
        return WrapSmf(format: 0, trackCount: 1, [track]);
    }

    /// <summary>Builds a minimal valid SMF Type 1 file (2 tracks: Flute C5/D5 + Fingered Bass C3/D3).</summary>
    public static byte[] BuildTwoTrackMidi()
    {
        var t1 = new List<byte>
        {
            0x00, 0xFF, 0x58, 0x04, 0x04, 0x02, 0x18, 0x08,
            0x00, 0xFF, 0x51, 0x03, 0x07, 0xA1, 0x20,
            0x00, 0xC0, 0x49,
            0x00, 0x90, 72, 0x64, 0x83, 0x60, 0x80, 72, 0x40,
            0x00, 0x90, 74, 0x64, 0x83, 0x60, 0x80, 74, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        };
        var t2 = new List<byte>
        {
            0x00, 0xC1, 0x21,
            0x00, 0x91, 48, 0x64, 0x83, 0x60, 0x81, 48, 0x40,
            0x00, 0x91, 50, 0x64, 0x83, 0x60, 0x81, 50, 0x40,
            0x00, 0xFF, 0x2F, 0x00,
        };
        return WrapSmf(format: 1, trackCount: 2, [t1, t2]);
    }

    private static byte[] WrapSmf(int format, int trackCount, IReadOnlyList<List<byte>> tracks)
    {
        var midi = new List<byte>();
        midi.AddRange(Encoding.ASCII.GetBytes("MThd"));
        midi.AddRange([0x00, 0x00, 0x00, 0x06, 0x00, (byte)format, 0x00, (byte)trackCount, 0x01, 0xE0]);
        foreach (var trk in tracks)
        {
            midi.AddRange(Encoding.ASCII.GetBytes("MTrk"));
            int len = trk.Count;
            midi.Add((byte)((len >> 24) & 0xFF));
            midi.Add((byte)((len >> 16) & 0xFF));
            midi.Add((byte)((len >> 8) & 0xFF));
            midi.Add((byte)(len & 0xFF));
            midi.AddRange(trk);
        }
        return midi.ToArray();
    }
}
