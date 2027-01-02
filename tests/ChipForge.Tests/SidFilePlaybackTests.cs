using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

[Collection("PreviewAudioService")]
public sealed class SidFilePlaybackTests
{
    /// <summary>
    /// Builds a minimal valid PSID v2 file playing a 1-voice sawtooth note with low-pass filter on $D400-$D418.
    /// Init ($1000): loads A=0x0F, stores vol+LP ($D418), sets filter cutoff ($D416), routing ($D417), freq, AD/SR, gate+saw ($D404).
    /// Play ($1030): RTS.
    /// </summary>
    private static byte[] BuildSyntheticPsidV2(
        string title = "Test Synth",
        string author = "ChipForge",
        string released = "2027",
        ushort songs = 2,
        ushort startSong = 1)
    {
        byte[] code =
        [
            // $1000: Init
            0xA9, 0x1F, 0x8D, 0x18, 0xD4, // LDA #$1F; STA $D418 (LP + vol 15)
            0xA9, 0x60, 0x8D, 0x16, 0xD4, // LDA #$60; STA $D416 (cutoff hi)
            0xA9, 0x41, 0x8D, 0x17, 0xD4, // LDA #$41; STA $D417 (res=4, voice 1 routed)
            0xA9, 0x1C, 0x8D, 0x01, 0xD4, // LDA #$1C; STA $D401 (freq hi)
            0xA9, 0xD6, 0x8D, 0x00, 0xD4, // LDA #$D6; STA $D400 (freq lo)
            0xA9, 0x18, 0x8D, 0x05, 0xD4, // LDA #$18; STA $D405 (AD)
            0xA9, 0xF0, 0x8D, 0x06, 0xD4, // LDA #$F0; STA $D406 (SR)
            0xA9, 0x21, 0x8D, 0x04, 0xD4, // LDA #$21; STA $D404 (saw + gate)
            0x60,                         // RTS
        ];

        byte[] buf = new byte[124 + 2 + code.Length];
        // Magic "PSID"
        buf[0] = (byte)'P'; buf[1] = (byte)'S'; buf[2] = (byte)'I'; buf[3] = (byte)'D';
        // Version = 2
        buf[4] = 0x00; buf[5] = 0x02;
        // Data offset = 0x007C (124)
        buf[6] = 0x00; buf[7] = 0x7C;
        // Load address = 0 (take from first 2 payload bytes LE)
        buf[8] = 0x00; buf[9] = 0x00;
        // Init address = $1000
        buf[10] = 0x10; buf[11] = 0x00;
        // Play address = $1028 (RTS at end of init)
        buf[12] = 0x10; buf[13] = 0x28;
        // Songs
        buf[14] = (byte)(songs >> 8); buf[15] = (byte)(songs & 0xFF);
        // Start song
        buf[16] = (byte)(startSong >> 8); buf[17] = (byte)(startSong & 0xFF);
        // Flags (PAL + MOS8580): bits 2-3 = 01 (PAL), bits 4-5 = 10 (8580)
        buf[0x76] = 0x00;
        buf[0x77] = 0x24;

        WriteAsciiField(buf, 0x16, 32, title);
        WriteAsciiField(buf, 0x36, 32, author);
        WriteAsciiField(buf, 0x56, 32, released);

        // Little-endian load address $1000
        buf[124] = 0x00;
        buf[125] = 0x10;
        Array.Copy(code, 0, buf, 126, code.Length);
        return buf;
    }

    private static void WriteAsciiField(byte[] dst, int offset, int len, string value)
    {
        byte[] b = System.Text.Encoding.ASCII.GetBytes(value);
        Array.Copy(b, 0, dst, offset, Math.Min(len, b.Length));
    }

    [Fact]
    public void InspectSidFile_ReadsMetadataSubtunesAndMd5()
    {
        Assert.True(NativeDsp.IsAvailable());
        byte[] sid = BuildSyntheticPsidV2(songs: 3, startSong: 2);

        SidFileSpec? spec = NativeDsp.InspectSidFile("synthetic.sid", sid, maxScanSec: 10.0);
        Assert.NotNull(spec);
        Assert.Equal("PSID", spec!.Format);
        Assert.Equal(2, spec.Version);
        Assert.Equal("Test Synth", spec.Title);
        Assert.Equal("ChipForge", spec.Author);
        Assert.Equal("2027", spec.Released);
        Assert.Equal(1, spec.NumSids);
        Assert.Equal(3, spec.SubtuneCount);
        Assert.Equal(1, spec.StartSubtune);
        Assert.Equal(1, spec.ActiveSubtune);
        Assert.Equal((ushort)0xD400, spec.SidAddresses[0]);
        Assert.Equal(32, spec.Md5.Length);
        Assert.True(spec.DurationSec >= 1.0);
    }

    [Fact]
    public void LoadSidFileProgressive_PopulatesLiveRegistersAndVoiceCtrl()
    {
        Assert.True(NativeDsp.IsAvailable());
        byte[] sid = BuildSyntheticPsidV2(songs: 1, startSong: 1);

        ulong frames = NativeDsp.LoadSidFileProgressive(
            sid,
            subtune: 0,
            chipIs6581Mask: 0,
            ntscOverride: 0,
            stereoMode: 0,
            durationSec: 2.0,
            sampleRate: 44_100);
        try
        {
            Assert.True(frames >= 44_100UL);
            byte[] regs = new byte[25];
            bool okRegs = PreviewAudioService.TryGetChipRegistersAt(1024, 0, regs);
            Assert.True(okRegs);
            Assert.Equal(0x21, regs[4]);   // saw + gate
            Assert.Equal(0x60, regs[22]);  // cutoff hi
            Assert.Equal(0x41, regs[23]);  // res 4 + voice 1 filter
            Assert.Equal(0x1F, regs[24]);  // LP + vol 15

            bool okCtrl = PreviewAudioService.TryGetVoiceCtrlAt(0, 1024, out byte ctrl);
            Assert.True(okCtrl);
            Assert.Equal(0x21, ctrl);
        }
        finally
        {
            PreviewAudioService.Stop();
        }
    }

    [Fact]
    public void InspectSidFile_RejectsCorruptHeader()
    {
        byte[] junk = [0x01, 0x02, 0x03, 0x04, 0x05];
        Assert.Null(NativeDsp.InspectSidFile("bad.sid", junk));
    }

    [Fact]
    public void LoadSidFilePreview_MissingFile_ClearsTimelineMeta()
    {
        var session = new ChipForge.Core.Preview.ProjectAudioSession();
        var spec = new SidFileSpec { Path = Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.sid"), NumSids = 1 };
        var opts = new ConversionOptions { SidFile = spec };
        var (frames, voices) = session.Playback.LoadSidFilePreview(opts, spec);
        Assert.Equal(0UL, frames);
        Assert.Equal(3, voices);
        Assert.Null(session.Playback.LastTimelineMeta);
        Assert.Equal(0, session.Playback.LastSidPreviewChipCount);
    }
}
