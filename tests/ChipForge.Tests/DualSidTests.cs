using ChipForge.Core;

namespace ChipForge.Tests;

public class DualSidTests
{
    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 5)]
    [InlineData(4, 3)]
    [InlineData(5, 4)]
    [InlineData(6, 8)]
    [InlineData(7, 6)]
    [InlineData(8, 7)]
    public void RingmodModulatorOf_IsStrictlyChipLocal(int targetCh, int expectedModCh)
    {
        Assert.Equal(expectedModCh, DualSid.RingmodModulatorOf(targetCh));
        Assert.Equal(DualSid.SidChipOf(targetCh), DualSid.SidChipOf(expectedModCh));
    }

    [Fact]
    public void ResolveSidModels_ExpandsAndValidatesPerChip()
    {
        Assert.Equal(["8580"], DualSid.ResolveSidModels("8580", 1));
        Assert.Equal(["8580", "6581"], DualSid.ResolveSidModels("8580", 2, ["8580", "6581"]));
        Assert.Equal(["6581", "6581", "6581"], DualSid.ResolveSidModels("6581", 3));
    }

    [Fact]
    public void PatchPsidHeaderFlags_SetsModelAndSidAddresses()
    {
        byte[] dummyPsid = new byte[124];
        dummyPsid[0] = (byte)'P';
        dummyPsid[1] = (byte)'S';
        dummyPsid[2] = (byte)'I';
        dummyPsid[3] = (byte)'D';
        dummyPsid[4] = 0x00;
        dummyPsid[5] = 0x02; // PSID v2

        byte[] patched8580 = DualSid.PatchPsidHeaderFlags(dummyPsid, "8580", 1);
        Assert.Equal(0x20, patched8580[0x77] & 0x30);

        byte[] patched6581 = DualSid.PatchPsidHeaderFlags(dummyPsid, "6581", 1);
        Assert.Equal(0x10, patched6581[0x77] & 0x30);
    }

    [Fact]
    public void SerializeSng_ProducesValidGts5ForSingleAndMultiSid()
    {
        var tbl = SidTables.BuildTablesAndInstruments(new List<List<int>>(), "8580", 1);
        var pat = new List<TrackerRow>
        {
            new() { Note = 0x90, Inst = 1, Cmd = 0, Data = 0 },
            new() { Note = 0xBD, Inst = 0, Cmd = 0, Data = 0 },
        };
        var patterns = new List<List<TrackerRow>> { pat };
        var (prunedInsts, prunedPats, prunedTbl) = TablePruner.PruneUnusedInstrumentsAndTables(tbl.Instruments, patterns, tbl.Tables, 1);

        byte[] sng1 = DualSid.SerializeSng("Test", "Auth", "Copy", prunedInsts, prunedPats, [[0, 0xFF, 0], [0, 0xFF, 0], [0, 0xFF, 0]], prunedTbl, numSids: 1);
        Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(sng1, 0, 4));

        var orders6 = Enumerable.Range(0, 6).Select(_ => new byte[] { 0, 0xFF, 0 }).ToList();
        byte[] sng2 = DualSid.SerializeSng("Test2", "Auth", "Copy", prunedInsts, prunedPats, orders6, prunedTbl, numSids: 2);
        Assert.Equal("GTS5", System.Text.Encoding.ASCII.GetString(sng2, 0, 4));
        Assert.True(sng2.Length > sng1.Length);
    }
}
