using System.Buffers.Binary;
using System.Text;
using ChipForge.Core;

namespace ChipForge.Tests;

public sealed class SngReaderTests : IDisposable
{
    private readonly string _tempDir;

    public SngReaderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ChipForge_SngReaderTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore transient cleanup issues.
        }
    }

    private static byte[] BuildMinimalSngBytes(
        string magic = "GTS5",
        byte numSubtunes = 1,
        int channelsPerSubtune = 3,
        byte tempoData = 0x06,
        bool appendGtUltraFooter = false,
        bool footerNtsc = false,
        uint footerMultispeed = 1)
    {
        using var ms = new MemoryStream();
        void WriteFixed(string s, int len)
        {
            var buf = new byte[len];
            byte[] src = Encoding.ASCII.GetBytes(s);
            Array.Copy(src, buf, Math.Min(src.Length, len));
            ms.Write(buf);
        }

        ms.Write(Encoding.ASCII.GetBytes(magic));
        WriteFixed("Test Song", 32);
        WriteFixed("Tester", 32);
        WriteFixed("2026", 32);
        ms.WriteByte(numSubtunes);

        // Orderlists: numSubtunes * channelsPerSubtune
        int totalOrders = numSubtunes * channelsPerSubtune;
        for (int i = 0; i < totalOrders; i++)
        {
            // Order length byte is (actual_bytes - 1).
            // [lenMinus1=2, pid, 0xFF, 0x00] => 3 payload bytes
            byte pid = (byte)(i % Math.Max((byte)1, numSubtunes));
            ms.WriteByte(2);
            ms.WriteByte(pid);
            ms.WriteByte(0xFF);
            ms.WriteByte(0x00);
        }

        // Instruments: 1 instrument
        ms.WriteByte(1);
        ms.WriteByte(0x04); // AD
        ms.WriteByte(0xA8); // SR
        ms.WriteByte(1);    // WT ptr
        ms.WriteByte(0);    // PT ptr
        ms.WriteByte(0);    // FT ptr
        ms.WriteByte(0);    // ST ptr
        ms.WriteByte(0);    // VibDelay
        ms.WriteByte(2);    // GateTimer
        ms.WriteByte(0x21); // FirstWave
        WriteFixed("Lead", 16);

        // 4 tables (WT, PT, FT, ST), each 2 rows so FunkTempo has valid speed table entries
        // WT
        ms.WriteByte(2);
        ms.WriteByte(0x21); ms.WriteByte(0xFF);
        ms.WriteByte(0x00); ms.WriteByte(0x00);
        // PT
        ms.WriteByte(0);
        // FT
        ms.WriteByte(0);
        // ST
        ms.WriteByte(1);
        ms.WriteByte(5);
        ms.WriteByte(7);

        // Patterns: numSubtunes distinct patterns (so subtuneIndex test can verify distinct content)
        byte numPats = Math.Max((byte)1, numSubtunes);
        ms.WriteByte(numPats);
        for (byte p = 0; p < numPats; p++)
        {
            const int rows = 16;
            ms.WriteByte(rows + 1); // lenPlus1
            for (int r = 0; r < rows; r++)
            {
                if (r == 0)
                {
                    ms.WriteByte((byte)(Gt2Constants.NoteMin + 12 + p));
                    ms.WriteByte(1);
                    ms.WriteByte(Gt2Constants.CmdSetTempo);
                    ms.WriteByte(tempoData);
                }
                else
                {
                    ms.WriteByte(Gt2Constants.NoteRest);
                    ms.WriteByte(0);
                    ms.WriteByte(0);
                    ms.WriteByte(0);
                }
            }
            ms.Write([0xFF, 0x00, 0x00, 0x00]);
        }

        if (appendGtUltraFooter)
        {
            var footer = new byte[18];
            footer[0] = 0x1F;
            footer[4] = footerNtsc ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(10, 4), footerMultispeed);
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(14, 4), (uint)channelsPerSubtune);
            ms.Write(footer);
        }

        return ms.ToArray();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ReadFile_ThrowsArgumentException_OnNullOrWhitespacePath(string? badPath)
    {
        Assert.ThrowsAny<ArgumentException>(() => SngReader.ReadFile(badPath!));
    }

    [Fact]
    public void ReadFile_ThrowsFileNotFound_WhenMissing()
    {
        string missing = Path.Combine(_tempDir, "does_not_exist.sng");
        Assert.Throws<FileNotFoundException>(() => SngReader.ReadFile(missing));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(109)]
    public void ReadBytes_ThrowsInvalidData_WhenSmallerThan110Bytes(int len)
    {
        var data = new byte[len];
        var ex = Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(data));
        Assert.Contains("too small", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("GTS2")]
    [InlineData("BAD!")]
    [InlineData("PSID")]
    public void ReadBytes_ThrowsInvalidData_OnUnsupportedMagic(string badMagic)
    {
        byte[] data = BuildMinimalSngBytes(magic: badMagic);
        var ex = Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(data));
        Assert.Contains("Unsupported .sng magic", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GTS3")]
    [InlineData("GTS4")]
    [InlineData("GTS5")]
    public void ReadBytes_AcceptsLegacyGts3Gts4AndGts5Headers(string magic)
    {
        byte[] data = BuildMinimalSngBytes(magic: magic);
        ParsedSngSong song = SngReader.ReadBytes(data);

        Assert.Equal("Test Song", song.Title);
        Assert.Equal("Tester", song.Author);
        Assert.Equal("2026", song.Copyright);
        Assert.Equal(1, song.NumSids);
        Assert.Single(song.Instruments);
        Assert.Equal("Lead", song.Instruments[0].Name);
        Assert.Equal(16, song.TotalRows);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33)]
    [InlineData(255)]
    public void ReadBytes_ThrowsInvalidData_OnInvalidSubtuneCount(byte badSubtunes)
    {
        byte[] data = BuildMinimalSngBytes();
        data[100] = badSubtunes;
        var ex = Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(data));
        Assert.Contains("Invalid subtune count", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadBytes_ThrowsInvalidData_OnTruncatedAndMalformedSectionBoundaries()
    {
        byte[] valid = BuildMinimalSngBytes();

        // 1. Orderlist missing 0xFF terminator (byte 103 is 0xFF in orderlist 0)
        byte[] badOrderTerm = (byte[])valid.Clone();
        badOrderTerm[103] = 0x00;
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(badOrderTerm));

        // 2. Orderlist truncated mid-body
        byte[] truncOrder = valid[..104];
        // Pad to >= 110 bytes so it reaches TryParseBody
        var truncOrderPadded = new byte[115];
        Array.Copy(truncOrder, truncOrderPadded, truncOrder.Length);
        truncOrderPadded[101] = 200; // claim huge orderlist length exceeding buffer
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(truncOrderPadded));

        // 3. Instrument count > MaxInstruments (pos = 101 + 3*4 = 113)
        byte[] tooManyInsts = (byte[])valid.Clone();
        tooManyInsts[113] = Gt2Constants.MaxInstruments + 1;
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(tooManyInsts));

        // 4. Truncated instrument data (truncate inside the 25-byte instrument block)
        byte[] truncInst = valid[..125];
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(truncInst));

        // 5. Truncated table section (pos 113 + 1 + 25 = 139 is WT len)
        byte[] truncTable = (byte[])valid.Clone();
        truncTable[139] = 250; // claim 250 WT rows when buffer doesn't have 500 bytes
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(truncTable));

        // 6. Pattern count == 0 (table section ends at 139 + 5 + 1 + 1 + 3 = 149)
        byte[] zeroPats = (byte[])valid.Clone();
        zeroPats[149] = 0;
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(zeroPats));

        // 7. Pattern missing 0xFF end marker (last 4 bytes of valid are 0xFF, 0x00, 0x00, 0x00)
        byte[] badPatEnd = (byte[])valid.Clone();
        badPatEnd[^4] = 0x00;
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(badPatEnd));

        // 8. Truncated inside pattern rows
        byte[] truncPat = valid[..^10];
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(truncPat));

        // 9. Trailing garbage > 64 bytes without 0x1F GTUltra footer
        byte[] trailingGarbage = [.. valid, .. Enumerable.Repeat((byte)0x55, 70)];
        Assert.Throws<InvalidDataException>(() => SngReader.ReadBytes(trailingGarbage));
    }

    [Fact]
    public void ReadBytes_HonorsMultispeedOverride_GtUltraFooter_AndSubtuneIndexClamping()
    {
        byte[] sngNtsc2x = BuildMinimalSngBytes(
            numSubtunes: 2,
            channelsPerSubtune: 3,
            tempoData: 0x06,
            appendGtUltraFooter: true,
            footerNtsc: true,
            footerMultispeed: 2);

        // Subtune 0 vs Subtune 1 vs clamped out-of-range subtuneIndex
        ParsedSngSong sub0 = SngReader.ReadBytes(sngNtsc2x, subtuneIndex: 0);
        ParsedSngSong sub1 = SngReader.ReadBytes(sngNtsc2x, subtuneIndex: 1);
        ParsedSngSong subClampedHi = SngReader.ReadBytes(sngNtsc2x, subtuneIndex: 99);
        ParsedSngSong subClampedLo = SngReader.ReadBytes(sngNtsc2x, subtuneIndex: -5);

        Assert.True(sub0.IsNtsc);
        Assert.Equal(2, sub0.DetectedMultispeed);
        Assert.Equal(2, sub0.SubtuneCount);
        Assert.Equal(0, sub0.SubtuneIndex);
        Assert.Equal(1, sub1.SubtuneIndex);
        Assert.Equal(1, subClampedHi.SubtuneIndex);
        Assert.Equal(0, subClampedLo.SubtuneIndex);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 12), sub0.ExpandedRows[0][0].Note);
        Assert.Equal((byte)(Gt2Constants.NoteMin + 13), sub1.ExpandedRows[0][0].Note);

        // multispeedOverride overrides frame tick divider without changing DetectedMultispeed
        ParsedSngSong subMs1 = SngReader.ReadBytes(sngNtsc2x, multispeedOverride: 1, subtuneIndex: 0);
        ParsedSngSong subMs4 = SngReader.ReadBytes(sngNtsc2x, multispeedOverride: 4, subtuneIndex: 0);
        Assert.Equal(2, subMs1.DetectedMultispeed);
        Assert.Equal(2, subMs4.DetectedMultispeed);
        Assert.True(subMs1.SecPerRow > subMs4.SecPerRow);
        Assert.InRange(subMs1.SecPerRow, 6.0 / GmPrograms.NtscFps - 1e-4, 6.0 / GmPrograms.NtscFps + 1e-4);

        // ReadFile reads valid file from disk
        string path = Path.Combine(_tempDir, "valid_ntsc.sng");
        File.WriteAllBytes(path, sngNtsc2x);
        ParsedSngSong fromFile = SngReader.ReadFile(path, multispeedOverride: 2, subtuneIndex: 1);
        Assert.Equal(1, fromFile.SubtuneIndex);
        Assert.Equal(2, fromFile.DetectedMultispeed);
    }

    [Theory]
    [InlineData(0x0C)] // 12 ticks (previously misdetected as 2x)
    [InlineData(0x18)] // 24 ticks (previously misdetected as 4x)
    public void ReadBytes_FooterlessGts5_AlwaysReturnsMultispeed1_AndRespectsOverride(byte tempoData)
    {
        byte[] sng = BuildMinimalSngBytes(
            magic: "GTS5",
            tempoData: tempoData,
            appendGtUltraFooter: false);

        ParsedSngSong parsed = SngReader.ReadBytes(sng);
        Assert.Equal(1, parsed.DetectedMultispeed);
        Assert.Equal(tempoData, parsed.InitialTempoTicks);
        Assert.InRange(
            parsed.SecPerRow,
            Math.Clamp(tempoData / GmPrograms.PalFps, 0.02, 0.60) - 1e-4,
            Math.Clamp(tempoData / GmPrograms.PalFps, 0.02, 0.60) + 1e-4);

        ParsedSngSong overridden = SngReader.ReadBytes(sng, multispeedOverride: 2);
        Assert.Equal(1, overridden.DetectedMultispeed);
        Assert.InRange(
            overridden.SecPerRow,
            Math.Clamp(tempoData / (GmPrograms.PalFps * 2.0), 0.02, 0.60) - 1e-4,
            Math.Clamp(tempoData / (GmPrograms.PalFps * 2.0), 0.02, 0.60) + 1e-4);
    }

    [Fact]
    public void ComputeRowTimestamps_HandlesGlobalChannelLocalAndFunkTempo()
    {
        var tables = new SongTables();
        tables.StL.Add(4);
        tables.StR.Add(8);

        // Empty / invalid tickHz returns zeroed array
        Assert.Equal([0.0, 0.0], SngReader.ComputeRowTimestamps([], tables, 0, 50.0));
        Assert.Equal([0.0, 0.0, 0.0], SngReader.ComputeRowTimestamps([new TrackerRow[2]], tables, 2, 0.0));

        var ch0 = new TrackerRow[4];
        // Row 0: global tempo 6
        ch0[0] = new TrackerRow { Cmd = Gt2Constants.CmdSetTempo, Data = 6 };
        // Row 1: funk tempo entry 1 (alternates 4 and 8)
        ch0[1] = new TrackerRow { Cmd = Gt2Constants.CmdFunkTempo, Data = 1 };
        // Row 2: stays in funk tempo (uses 8)
        ch0[2] = TrackerRow.Empty;
        // Row 3: channel-local tempo 0x85 -> 5 ticks on ch 0
        ch0[3] = new TrackerRow { Cmd = Gt2Constants.CmdSetTempo, Data = 0x85 };

        double[] times = SngReader.ComputeRowTimestamps([ch0], tables, 4, tickHz: 50.0);
        Assert.Equal(5, times.Length);
        Assert.Equal(0.0, times[0], 6);
        Assert.Equal(6.0 / 50.0, times[1], 6);
        Assert.Equal((6.0 + 4.0) / 50.0, times[2], 6);
        Assert.Equal((6.0 + 4.0 + 8.0) / 50.0, times[3], 6);
        Assert.Equal((6.0 + 4.0 + 8.0 + 5.0) / 50.0, times[4], 6);
    }
}
