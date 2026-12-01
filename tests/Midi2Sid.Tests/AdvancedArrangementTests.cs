using Midi2Sid.Core;
using Midi2Sid.Core.Accompaniment;
using Xunit;

namespace Midi2Sid.Tests;

public sealed class AdvancedArrangementTests
{
    private static List<QuantizedEvent> MakeShortMelody() =>
    [
        new() { R0 = 0, R1 = 8, Pitch = 60, Vel = 100, Dyn = 0.9, Prog = 73, Trk = 0, PrefCh = 0, IsMelodyRole = true },
        new() { R0 = 8, R1 = 16, Pitch = 62, Vel = 100, Dyn = 0.9, Prog = 73, Trk = 0, PrefCh = 0, IsMelodyRole = true },
        new() { R0 = 16, R1 = 24, Pitch = 64, Vel = 100, Dyn = 0.9, Prog = 73, Trk = 0, PrefCh = 0, IsMelodyRole = true },
        new() { R0 = 24, R1 = 32, Pitch = 60, Vel = 100, Dyn = 0.9, Prog = 73, Trk = 0, PrefCh = 0, IsMelodyRole = true },
    ];

    [Fact]
    public void ExpandShortPieceStrophes_RespectsForcedStrophesOneAndFour()
    {
        var evs = MakeShortMelody();

        var (oneEvs, oneRows, oneStride) = MedievalTheory.ExpandShortPieceStrophes(
            evs, totalRows: 34, forcedStrophes: 1);
        Assert.Null(oneStride);
        Assert.Equal(34, oneRows);
        Assert.Equal(evs.Count, oneEvs.Count);

        var (fourEvs, fourRows, fourStride) = MedievalTheory.ExpandShortPieceStrophes(
            evs, totalRows: 34, forcedStrophes: 4);
        Assert.NotNull(fourStride);
        Assert.True(fourRows > 34 * 3);
        Assert.True(fourEvs.Count >= evs.Count * 4);
    }

    [Fact]
    public void StrophePlan_AppliesLeadProgramAndSlotMute()
    {
        var evs = new List<QuantizedEvent>(MakeShortMelody())
        {
            new() { R0 = 0, R1 = 16, Pitch = 48, Vel = 85, Dyn = 0.8, Prog = 46, Trk = 95, PrefCh = 1, IsAccompaniment = true }
        };

        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadProgramOverride = 56,
                LeadOctaveShift = 1,
                AccompanimentSlots = [new() { RoleId = "bordun", Muted = true }]
            },
            new()
            {
                StropheIndex = 2,
                LeadProgramOverride = 40,
                LeadOctaveShift = 0,
                AccompanimentSlots = [new() { RoleId = "bordun", ProgramOverride = 24, Muted = false }]
            }
        };

        var (outEvs, _, stride) = MedievalTheory.ExpandShortPieceStrophes(
            evs, totalRows: 34, strophePlan: plan);

        Assert.NotNull(stride);
        var s1Lead = outEvs.Where(e => e.R0 < stride!.Value && e.Trk == 0).ToList();
        Assert.All(s1Lead, e =>
        {
            Assert.Equal(56, e.Prog);
            Assert.True(e.Pitch >= 72);
        });
        Assert.DoesNotContain(outEvs, e => e.R0 < stride!.Value && e.Trk == 95);

        var s2Bordun = outEvs.Where(e => e.R0 >= stride!.Value && e.Trk == 95).ToList();
        Assert.NotEmpty(s2Bordun);
        Assert.All(s2Bordun, e => Assert.Equal(24, e.Prog));
    }

    [Fact]
    public void ArrangementProjectSerializer_RoundTripsProjectJson()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"m2s_proj_{Guid.NewGuid():N}.m2s.json");
        try
        {
            var proj = new ArrangementProject
            {
                Strophes = 3,
                Tracks =
                [
                    new() { TrackIndex = 0, Enabled = true, ProgramOverride = 73, Role = TrackRoleOverride.Lead },
                    new() { TrackIndex = 1, Enabled = false, ProgramOverride = 46, Role = TrackRoleOverride.Accompaniment }
                ],
                StrophePlan =
                [
                    new()
                    {
                        StropheIndex = 1,
                        LeadProgramOverride = 74,
                        LeadOctaveShift = 0,
                        LeadDynamicsScale = 0.95,
                        EnableOrnament = false,
                        AccompanimentSlots = [new() { RoleId = "bordun", ProgramOverride = 46, OctaveShift = -1, DynamicsScale = 0.8, Muted = false }]
                    }
                ]
            };

            ArrangementProjectSerializer.Save(tmp, proj);
            var loaded = ArrangementProjectSerializer.Load(tmp);

            Assert.Equal(3, loaded.Strophes);
            Assert.Equal(2, loaded.Tracks.Count);
            Assert.False(loaded.Tracks[1].Enabled);
            Assert.Equal(73, loaded.Tracks[0].ProgramOverride);
            Assert.Equal(TrackRoleOverride.Lead, loaded.Tracks[0].Role);
            Assert.NotNull(loaded.StrophePlan);
            Assert.Single(loaded.StrophePlan!);
            Assert.Equal(74, loaded.StrophePlan![0].LeadProgramOverride);
            Assert.Equal(-1, loaded.StrophePlan![0].AccompanimentSlots[0].OctaveShift);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
