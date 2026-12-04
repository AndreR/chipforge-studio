using ChipForge.Core;

namespace ChipForge.Tests;

public class SidTablesAndPrunerTests
{
    [Fact]
    public void BuildTablesAndInstruments_Populates71BasePlusChords()
    {
        var chords = new List<List<int>> { new() { 4, 7 }, new() { 3, 7 } };
        var res = SidTables.BuildTablesAndInstruments(chords, sidModel: "8580", multispeed: 1);

        Assert.True(res.Instruments.Count >= GmPrograms.BaseInstCount + 2);
        Assert.True(res.Tables.WtL.Count <= 255);
        Assert.True(res.Tables.PtL.Count <= 255);
        Assert.True(res.Tables.FtL.Count <= 255);
        Assert.True(res.Tables.StL.Count <= 255);
        Assert.True(res.ChordInstMap.Count >= 2);
    }

    [Theory]
    [InlineData(0x15, 0xA8, false)] // D=5, R=8, A=1 -> R > A -> unsafe
    [InlineData(0x55, 0xA5, true)]  // D=5, R=5, A=5 -> D<=R<=A -> safe
    [InlineData(0x92, 0xC5, true)]  // D=2, R=5, A=9 -> D<=R<=A -> safe
    [InlineData(0x49, 0xA5, false)] // D=9, R=5, A=4 -> D > R -> unsafe
    public void IsNohrLfsrSafe_MatchesMos6581SiliconPhysics(byte ad, byte sr, bool expectedSafe)
    {
        Assert.Equal(expectedSafe, TablePruner.IsNohrLfsrSafe(ad, sr));
    }

    [Fact]
    public void ComputePhysicalGatetimers_ScalesWithMultispeed()
    {
        var (hr1, nohr1) = TablePruner.ComputePhysicalGatetimers(1);
        var (hr2, nohr2) = TablePruner.ComputePhysicalGatetimers(2);
        var (hr4, _) = TablePruner.ComputePhysicalGatetimers(4);

        Assert.Equal(2, hr1);
        Assert.Equal(0x82, nohr1);
        Assert.Equal(4, hr2);
        Assert.Equal(0x84, nohr2);
        Assert.Equal(7, hr4);
    }

    [Fact]
    public void EstimateGt2PackedBytes_StaysWithin255LimitForNormalPatterns()
    {
        var rows = Enumerable.Range(0, 64).Select(i => new TrackerRow
        {
            Note = (byte)(i % 4 == 0 ? 0x90 : 0xBD),
            Inst = (byte)(i == 0 ? 1 : 0),
            Cmd = 0,
            Data = 0,
        }).ToList();

        int packed = PatternOptimizer.EstimateGt2PackedBytes(rows);
        Assert.InRange(packed, 5, 255);
    }
}
