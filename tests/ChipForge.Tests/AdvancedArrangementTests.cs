using ChipForge.Core;
using ChipForge.Core.Accompaniment;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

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
                EnableOrnament = false,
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
        Assert.NotEmpty(s1Lead);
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
    public void ProjectArchive_RoundTripsArrangementAndTracks()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_proj_{Guid.NewGuid():N}.chipforge");
        try
        {
            var proj = new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest
                {
                    Engine = new ProjectEngineSpec { Strophes = 3 },
                },
                Arrangement = new ProjectArrangementData
                {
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
                }
            };

            ProjectArchive.Save(tmp, proj);
            var loaded = ProjectArchive.Load(tmp);

            Assert.Equal(3, loaded.Manifest.Engine.Strophes);
            Assert.Equal(2, loaded.Arrangement.Tracks.Count);
            Assert.False(loaded.Arrangement.Tracks[1].Enabled);
            Assert.Equal(73, loaded.Arrangement.Tracks[0].ProgramOverride);
            Assert.Equal(TrackRoleOverride.Lead, loaded.Arrangement.Tracks[0].Role);
            Assert.Single(loaded.Arrangement.StrophePlan);
            Assert.Equal(74, loaded.Arrangement.StrophePlan[0].LeadProgramOverride);
            Assert.Equal(-1, loaded.Arrangement.StrophePlan[0].AccompanimentSlots[0].OctaveShift);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void RamBudgetAdvisor_SuggestsSavingsWhenOverBudget()
    {
        var opts = new ConversionOptions { MaxRamBytes = 4096, Strophes = 3, Reverb = null, Accompany = AccompanimentMode.Auto };
        var suggestions = RamBudgetAdvisor.Analyze(opts, relocatedBytes: 4800);
        Assert.NotEmpty(suggestions);
        Assert.Contains(suggestions, s => s.Action == RamSuggestionAction.ReduceStrophesTo2);
        Assert.Contains(suggestions, s => s.Action == RamSuggestionAction.DisableReverb);

        Assert.Empty(RamBudgetAdvisor.Analyze(opts, relocatedBytes: 3900));
    }

    [Fact]
    public void SidToPrgExporter_WrapsPsidIntoExecutableC64Prg()
    {
        string tmpSid = Path.Combine(Path.GetTempPath(), $"m2s_{Guid.NewGuid():N}.sid");
        string tmpPrg = Path.Combine(Path.GetTempPath(), $"m2s_{Guid.NewGuid():N}.prg");
        try
        {
            byte[] psid = new byte[0x7C + 16];
            psid[0] = (byte)'P'; psid[1] = (byte)'S'; psid[2] = (byte)'I'; psid[3] = (byte)'D';
            psid[5] = 0x02; // v2
            psid[7] = 0x7C; // dataOffset = 0x7C
            psid[8] = 0x10; psid[9] = 0x00;   // loadAddr = $1000
            psid[10] = 0x10; psid[11] = 0x00; // initAddr = $1000
            psid[12] = 0x10; psid[13] = 0x03; // playAddr = $1003
            byte[] payload = [0x60, 0xEA, 0xEA, 0x60, 0xA9, 0x01, 0x8D, 0x18, 0xD4, 0x60, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
            payload.CopyTo(psid, 0x7C);

            File.WriteAllBytes(tmpSid, psid);
            SidToPrgExporter.ExportPrgFromSid(tmpSid, tmpPrg);

            byte[] prg = File.ReadAllBytes(tmpPrg);
            const int payloadOffsetInPrg = 2 + (0x0880 - 0x0801); // 0x81
            Assert.Equal(payloadOffsetInPrg + payload.Length, prg.Length);

            // BASIC header: $0801 load address + "10 SYS 2061" ($080D)
            byte[] expectedBasicStub =
            [
                0x01, 0x08,
                0x0B, 0x08,
                0x0A, 0x00,
                0x9E,
                (byte)'2', (byte)'0', (byte)'6', (byte)'1',
                0x00, 0x00, 0x00,
            ];
            Assert.Equal(expectedBasicStub, prg[..expectedBasicStub.Length]);

            // Machine-code player stub at $080D starts with SEI (0x78) and invokes JSR $1000 (init) and JSR $1003 (play)
            int stubOffset = 2 + (0x080D - 0x0801);
            Assert.Equal(0x78, prg[stubOffset]);
            byte[] stubSlice = prg[stubOffset..payloadOffsetInPrg];
            Assert.True(stubSlice.AsSpan().IndexOf<byte>([0x20, 0x00, 0x10]) >= 0, "Expected JSR $1000 (initAddr) in player stub.");
            Assert.True(stubSlice.AsSpan().IndexOf<byte>([0x20, 0x03, 0x10]) >= 0, "Expected JSR $1003 (playAddr) in player stub.");

            // Embedded PSID payload placed verbatim at $0880
            Assert.Equal(payload, prg[payloadOffsetInPrg..]);
        }
        finally
        {
            if (File.Exists(tmpSid)) File.Delete(tmpSid);
            if (File.Exists(tmpPrg)) File.Delete(tmpPrg);
        }
    }

    [Fact]
    public void StrophePlan_EnableOrnament_AddsPassingNotesWhenEnabled()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1, R0 = 0,  R1 = 16, Pitch = 62, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 1, R0 = 16, R1 = 32, Pitch = 65, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 1, R0 = 32, R1 = 48, Pitch = 69, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 4, Trk = 1, R0 = 48, R1 = 64, Pitch = 62, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 5, Trk = 99, R0 = 0, R1 = 64, Pitch = 50, Prog = 42, Vel = 80, Dyn = 0.75, Prio = 6,  PrefCh = 2 }
        };

        var planOff = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, EnableOrnament = false, AccompanimentSlots = [new() { RoleId = "bass", Muted = false }] },
            new() { StropheIndex = 2, EnableOrnament = false, AccompanimentSlots = [new() { RoleId = "bass", Muted = false }] }
        };
        var planOn = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, EnableOrnament = true,  AccompanimentSlots = [new() { RoleId = "bass", Muted = false }] },
            new() { StropheIndex = 2, EnableOrnament = true,  AccompanimentSlots = [new() { RoleId = "bass", Muted = false }] }
        };

        var (resOff, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 64, strophePlan: planOff);
        var (resOn, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 64, strophePlan: planOn);

        int leadOff = resOff.Count(e => e.Trk == 1);
        int leadOn = resOn.Count(e => e.Trk == 1);
        Assert.True(leadOn > leadOff, $"Expected ornament toggle to add passing notes (off={leadOff}, on={leadOn}).");
    }

    [Fact]
    public void StrophePlan_LeadMuted_SilencesLeadWhileKeepingAccompaniment()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1,  R0 = 0, R1 = 16, Pitch = 69, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 1,  R0 = 16, R1 = 32, Pitch = 67, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 95, R0 = 0, R1 = 32, Pitch = 50, Prog = 46, Vel = 80, Dyn = 0.75, Prio = 6,  PrefCh = 1 }
        };

        var plan = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, LeadMuted = true,  AccompanimentSlots = [new() { RoleId = "bordun", Muted = false }] },
            new() { StropheIndex = 2, LeadMuted = false, AccompanimentSlots = [new() { RoleId = "bordun", Muted = false }] }
        };

        var (res, _, stride) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, strophePlan: plan);

        Assert.NotNull(stride);
        Assert.DoesNotContain(res, e => e.Trk == 1 && e.R0 < stride!.Value);
        Assert.Contains(res, e => e.Trk == 95 && e.R0 < stride!.Value);
        Assert.Contains(res, e => e.Trk == 1 && e.R0 >= stride!.Value);
    }

    [Fact]
    public void StrophePlan_ActivityScale_ModulatesAccompanimentDensity()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 1,  R0 = 16, R1 = 32, Pitch = 67, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 95, R0 = 0,  R1 = 16, Pitch = 50, Prog = 46, Vel = 80, Dyn = 0.75, Prio = 6,  PrefCh = 1 },
            new() { Id = 4, Trk = 95, R0 = 16, R1 = 32, Pitch = 50, Prog = 46, Vel = 80, Dyn = 0.75, Prio = 6,  PrefCh = 1 }
        };

        var planSparse = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, AccompanimentSlots = [new() { RoleId = "bordun", ActivityScale = 0.40, Muted = false }] },
            new() { StropheIndex = 2, AccompanimentSlots = [new() { RoleId = "bordun", ActivityScale = 0.40, Muted = false }] }
        };
        var planBusy = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, AccompanimentSlots = [new() { RoleId = "bordun", ActivityScale = 1.40, Muted = false }] },
            new() { StropheIndex = 2, AccompanimentSlots = [new() { RoleId = "bordun", ActivityScale = 1.40, Muted = false }] }
        };

        var (resSparse, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, strophePlan: planSparse);
        var (resBusy, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, strophePlan: planBusy);

        int countSparse = resSparse.Count(e => e.Trk == 95);
        int countBusy = resBusy.Count(e => e.Trk == 95);
        Assert.True(countBusy > countSparse, $"Expected higher ActivityScale to generate more bordun notes (sparse={countSparse}, busy={countBusy}).");
    }

    [Fact]
    public void StrophePlan_SlotOrnament_AddsPassingNotesIndependentlyOfActivity()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 1,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 1,  R0 = 16, R1 = 32, Pitch = 67, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 94, R0 = 0,  R1 = 16, Pitch = 62, Prog = 73, Vel = 80, Dyn = 0.75, Prio = 6,  PrefCh = 1 },
            new() { Id = 4, Trk = 94, R0 = 16, R1 = 32, Pitch = 60, Prog = 73, Vel = 80, Dyn = 0.75, Prio = 6,  PrefCh = 1 }
        };

        var planOff = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, EnableOrnament = false, AccompanimentSlots = [new() { RoleId = "discantus", ActivityScale = 1.0, EnableOrnament = false, Muted = false }] },
            new() { StropheIndex = 2, EnableOrnament = false, AccompanimentSlots = [new() { RoleId = "discantus", ActivityScale = 1.0, EnableOrnament = false, Muted = false }] }
        };
        var planOn = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, EnableOrnament = false, AccompanimentSlots = [new() { RoleId = "discantus", ActivityScale = 1.0, EnableOrnament = true,  Muted = false }] },
            new() { StropheIndex = 2, EnableOrnament = false, AccompanimentSlots = [new() { RoleId = "discantus", ActivityScale = 1.0, EnableOrnament = true,  Muted = false }] }
        };

        var (resOff, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, strophePlan: planOff);
        var (resOn, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, strophePlan: planOn);

        int countOff = resOff.Count(e => e.Trk == 94);
        int countOn = resOn.Count(e => e.Trk == 94);
        Assert.True(countOn > countOff, $"Expected slot ornament toggle to add passing notes (off={countOff}, on={countOn}).");
    }

    [Fact]
    public void StrophePlan_ActivePercussionSlotInStrophe1_GeneratesPercussion()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0, R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 0, R0 = 32, R1 = 48, Pitch = 65, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 4, Trk = 0, R0 = 48, R1 = 64, Pitch = 64, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 }
        };

        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadMuted = true,
                AccompanimentSlots =
                [
                    new() { RoleId = "percussion", Muted = false, ActivityScale = 1.0 },
                    new() { RoleId = "percussion", Muted = true,  ActivityScale = 1.0 }
                ]
            },
            new() { StropheIndex = 2, AccompanimentSlots = [new() { RoleId = "percussion", Muted = true }] }
        };

        var (res, _, stride) = MedievalTheory.ExpandShortPieceStrophes(evs, 64, accompanyStyle: "discantus", strophePlan: plan);

        Assert.NotNull(stride);
        Assert.Contains(res, e => e.R0 < stride!.Value && GmPrograms.AllPercProgs.Contains(e.Prog));
    }

    [Fact]
    public void StrophePlan_UnfedBordunSlot_SynthesizesNotesWithoutGhostSilence()
    {
        // Only lead events exist (no Trk 95/96 from generator), yet bordun slot is active.
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0, R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 }
        };
        var plan = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, LeadMuted = true, AccompanimentSlots = [new() { RoleId = "bordun", Muted = false }] }
        };

        var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: plan);

        Assert.NotEmpty(res);
        Assert.Contains(res, e => e.Trk == 95);
    }

    [Fact]
    public void StrophePlan_MultiSlotLayering_EmitsBothOctaveLayersForSameTrack()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 1, R0 = 0, R1 = 16, Pitch = 76, Prog = 74, Vel = 85, Dyn = 0.80, Prio = 8,  PrefCh = 1 }
        };
        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadMuted = true,
                AccompanimentSlots =
                [
                    new() { RoleId = "discantus", SourceTrackIndex = 1, OctaveShift = 0,  Muted = false },
                    new() { RoleId = "discantus", SourceTrackIndex = 1, OctaveShift = -1, Muted = false }
                ]
            }
        };

        var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 16, forcedStrophes: 1, strophePlan: plan);

        Assert.Contains(res, e => e.Trk == 1 && e.Pitch == 76);
        Assert.Contains(res, e => e.Trk == 1 && e.Pitch == 64);
    }

    [Fact]
    public void BuildDefaultStrophePlan_CreatesDedicatedSlotForSecondaryOriginalTrack()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0, R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 1, R0 = 0,  R1 = 16, Pitch = 76, Prog = 74, Vel = 85, Dyn = 0.80, Prio = 8,  PrefCh = 1 }
        };

        var plan = MedievalTheory.BuildDefaultStrophePlan(evs, 32, forcedStrophes: 2);

        Assert.All(plan, sp =>
            Assert.Contains(sp.AccompanimentSlots, sl => sl.SourceTrackIndex == 1 && !sl.Muted && sl.ProgramOverride == 74));
    }

    [Fact]
    public void StrophePlan_UnmatchedAccompanimentRole_IsSilencedInsteadOfFallingThrough()
    {
        // Synthetic bass (Trk 99) exists in input, but Strophe 1 has no bass slot at all (only percussion).
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0,  R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 99, R0 = 0,  R1 = 32, Pitch = 50, Prog = 42, Vel = 80, Dyn = 0.75, Prio = 6,  PrefCh = 2, IsAccompaniment = true }
        };
        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadMuted = true,
                AccompanimentSlots = [new() { RoleId = "percussion", Muted = false }]
            }
        };

        var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: plan);

        Assert.DoesNotContain(res, e => e.Trk == 99);
        Assert.Contains(res, e => GmPrograms.AllPercProgs.Contains(e.Prog));
    }

    [Fact]
    public void StrophePlan_BassActivityLevels_ScaleFromNormalToBeatsToEighths()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0,  R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 99, R0 = 0,  R1 = 16, Pitch = 45, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true },
            new() { Id = 4, Trk = 99, R0 = 16, R1 = 32, Pitch = 43, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true }
        };

        int RunBass(double act)
        {
            var plan = new List<StrophePlanEntry>
            {
                new() { StropheIndex = 1, LeadMuted = true, AccompanimentSlots = [new() { RoleId = "bass", ActivityScale = act, Muted = false }] }
            };
            var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: plan);
            return res.Count(e => e.Trk == 99);
        }

        int cNormal = RunBass(1.00);
        int cLively = RunBass(1.25);
        int cBusy   = RunBass(1.45);
        Assert.True(cLively > cNormal, $"Expected Bewegt > Normal for bass ({cLively} vs {cNormal})");
        Assert.True(cBusy > cLively,   $"Expected Lebendig > Bewegt for bass ({cBusy} vs {cLively})");
    }

    [Fact]
    public void StrophePlan_MultiLevelOrnaments_IncreaseNoteDensityAcrossLevels0To3()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0,  R1 = 16, Pitch = 62, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0, R0 = 16, R1 = 32, Pitch = 65, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 0, R0 = 32, R1 = 48, Pitch = 69, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 4, Trk = 0, R0 = 48, R1 = 64, Pitch = 62, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 }
        };

        int RunLeadOrn(int lvl)
        {
            var plan = new List<StrophePlanEntry>
            {
                new() { StropheIndex = 1, LeadOrnamentLevel = lvl, AccompanimentSlots = [] }
            };
            var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 64, forcedStrophes: 1, strophePlan: plan);
            return res.Count(e => e.Trk == 0);
        }

        int n0 = RunLeadOrn(0);
        int n1 = RunLeadOrn(1);
        int n2 = RunLeadOrn(2);
        int n3 = RunLeadOrn(3);
        Assert.True(n1 > n0, $"Expected Subtle > Off ({n1} vs {n0})");
        Assert.True(n2 > n1, $"Expected Medium > Subtle ({n2} vs {n1})");
        Assert.True(n3 > n2, $"Expected Rich > Medium ({n3} vs {n2})");
    }

    [Fact]
    public void StrophePlan_ActivityLivelyPlusOrnament_CombinesBoth()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0,  R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 99, R0 = 0,  R1 = 16, Pitch = 45, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true },
            new() { Id = 4, Trk = 99, R0 = 16, R1 = 32, Pitch = 43, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true }
        };

        var planLivelyOnly = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, LeadMuted = true, AccompanimentSlots = [new() { RoleId = "bass", ActivityScale = 1.25, OrnamentLevel = 0, Muted = false }] }
        };
        var planLivelyOrn = new List<StrophePlanEntry>
        {
            new() { StropheIndex = 1, LeadMuted = true, AccompanimentSlots = [new() { RoleId = "bass", ActivityScale = 1.25, OrnamentLevel = 2, Muted = false }] }
        };

        var (resOnly, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: planLivelyOnly);
        var (resOrn, _, _)  = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: planLivelyOrn);

        int cOnly = resOnly.Count(e => e.Trk == 99);
        int cOrn  = resOrn.Count(e => e.Trk == 99);
        Assert.True(cOrn > cOnly, $"Expected Bewegt + Ornament to produce more notes than Bewegt alone ({cOrn} vs {cOnly})");
    }

    [Fact]
    public void StrophePlan_LeadKeepsPrefCh0_AndSecondaryHighTrackStaysOnCh1()
    {
        // Mirrors c166.MID: Track 0 (Violin) is continuous lead, Track 1 (Recorder) is higher but only in first half.
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10 },
            new() { Id = 2, Trk = 0, R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10 },
            new() { Id = 3, Trk = 0, R0 = 32, R1 = 48, Pitch = 65, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10 },
            new() { Id = 4, Trk = 1, R0 = 0,  R1 = 16, Pitch = 84, Prog = 74, Vel = 85, Dyn = 0.80, Prio = 8 }
        };
        var plan = MedievalTheory.BuildDefaultStrophePlan(evs, 48, forcedStrophes: 1);
        var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 48, forcedStrophes: 1, strophePlan: plan);

        var trk0 = res.Where(e => e.Trk == 0).ToList();
        var trk1 = res.Where(e => e.Trk == 1).ToList();
        Assert.NotEmpty(trk0);
        Assert.NotEmpty(trk1);
        Assert.All(trk0, e => Assert.Equal(0, e.PrefCh));
        Assert.All(trk1, e => Assert.Equal(1, e.PrefCh));
    }

    [Fact]
    public void StrophePlan_StereoPan_RoutesVoicesToViceHardwareSidChips()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0,  R0 = 0, R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10 },
            new() { Id = 2, Trk = 95, R0 = 0, R1 = 16, Pitch = 50, Prog = 46, Vel = 80, Dyn = 0.75, Prio = 6, IsAccompaniment = true },
            new() { Id = 3, Trk = 99, R0 = 0, R1 = 16, Pitch = 45, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6, IsAccompaniment = true }
        };
        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadStereoPan = 2, // Center -> SID 3 (Ch 6..8)
                AccompanimentSlots =
                [
                    new() { RoleId = "bordun", StereoPan = 3, Muted = false }, // Right -> SID 2 (Ch 3..5)
                    new() { RoleId = "bass",   StereoPan = 1, Muted = false }  // Left  -> SID 1 (Ch 0..2)
                ]
            }
        };

        var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 16, numSids: 3, forcedStrophes: 1, strophePlan: plan);

        var trk0 = res.Where(e => e.Trk == 0).ToList();
        var trk95 = res.Where(e => e.Trk == 95).ToList();
        var trk99 = res.Where(e => e.Trk == 99).ToList();
        Assert.NotEmpty(trk0);
        Assert.NotEmpty(trk95);
        Assert.NotEmpty(trk99);
        Assert.All(trk0,  e => { Assert.Equal(6, e.PrefCh); Assert.Equal(6, e.LockCh); });
        Assert.All(trk95, e => { Assert.Equal(4, e.PrefCh); Assert.Equal(4, e.LockCh); });
        Assert.All(trk99, e => { Assert.Equal(2, e.PrefCh); Assert.Equal(2, e.LockCh); });
    }

    [Fact]
    public void StrophePlan_LowActivityPlusOrnament_AppliesOrnamentsToBassAndPercussion()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0,  R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 99, R0 = 0,  R1 = 16, Pitch = 45, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true },
            new() { Id = 4, Trk = 99, R0 = 16, R1 = 32, Pitch = 43, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true }
        };

        foreach (double lowAct in new[] { 0.40, 0.65 })
        {
            var planOff = new List<StrophePlanEntry>
            {
                new()
                {
                    StropheIndex = 1,
                    LeadMuted = true,
                    AccompanimentSlots =
                    [
                        new() { RoleId = "bass",       ActivityScale = lowAct, OrnamentLevel = 0, Muted = false },
                        new() { RoleId = "percussion", ActivityScale = lowAct, OrnamentLevel = 0, Muted = false }
                    ]
                }
            };
            var planOrn = new List<StrophePlanEntry>
            {
                new()
                {
                    StropheIndex = 1,
                    LeadMuted = true,
                    AccompanimentSlots =
                    [
                        new() { RoleId = "bass",       ActivityScale = lowAct, OrnamentLevel = 2, Muted = false },
                        new() { RoleId = "percussion", ActivityScale = lowAct, OrnamentLevel = 2, Muted = false }
                    ]
                }
            };

            var (resOff, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: planOff);
            var (resOrn, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: planOrn);

            int bassOff = resOff.Count(e => e.Trk == 99);
            int bassOrn = resOrn.Count(e => e.Trk == 99);
            int percOff = resOff.Count(e => GmPrograms.AllPercProgs.Contains(e.Prog));
            int percOrn = resOrn.Count(e => GmPrograms.AllPercProgs.Contains(e.Prog));

            Assert.True(bassOrn > bassOff, $"Expected low activity ({lowAct}) + Ornament II > Off for bass ({bassOrn} vs {bassOff})");
            Assert.True(percOrn > percOff, $"Expected low activity ({lowAct}) + Ornament II > Off for percussion ({percOrn} vs {percOff})");
        }
    }

    [Fact]
    public void StrophePlan_MultiSlotPercussionAndUnfedRoles_SpreadAcrossSidChipsAndApplyOctaveShift()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0, R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 }
        };
        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadMuted = true,
                AccompanimentSlots =
                [
                    new() { RoleId = "percussion", SidInstrumentId = 26, OctaveShift = 0,  Muted = false },
                    new() { RoleId = "percussion", SidInstrumentId = 28, OctaveShift = 1,  Muted = false },
                    new() { RoleId = "organum",    SidInstrumentId = 17, Muted = false },
                    new() { RoleId = "organum",    SidInstrumentId = 19, Muted = false }
                ]
            }
        };

        var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, numSids: 3, forcedStrophes: 1, strophePlan: plan);

        var p1 = res.Where(e => e.ForcedInst == 26).ToList();
        var p2 = res.Where(e => e.ForcedInst == 28).ToList();
        Assert.NotEmpty(p1);
        Assert.NotEmpty(p2);
        Assert.All(p2, e => Assert.Equal(5, e.LockCh)); // SID 2 · V3
        Assert.True(p2.Average(e => e.Pitch) >= p1.Average(e => e.Pitch) + 10, "Expected OctaveShift +1 on second percussion slot");

        var o1 = res.Where(e => e.ForcedInst == 17).ToList();
        var o2 = res.Where(e => e.ForcedInst == 19).ToList();
        Assert.NotEmpty(o1);
        Assert.NotEmpty(o2);
        Assert.All(o1, e => Assert.Equal(1, e.PrefCh)); // SID 1 · V2
        Assert.All(o2, e => Assert.Equal(4, e.LockCh)); // SID 2 · V2
    }

    [Fact]
    public void StrophePlan_LeadOrnamentLevel1_WorksEvenWithRestsBetweenNotes()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0,  R1 = 8,  Pitch = 62, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0, R0 = 16, R1 = 24, Pitch = 65, Prog = 73, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 }
        };
        var planOff = new List<StrophePlanEntry> { new() { StropheIndex = 1, LeadOrnamentLevel = 0, AccompanimentSlots = [] } };
        var planLvl1 = new List<StrophePlanEntry> { new() { StropheIndex = 1, LeadOrnamentLevel = 1, AccompanimentSlots = [] } };

        var (resOff, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: planOff);
        var (resLvl1, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 32, forcedStrophes: 1, strophePlan: planLvl1);

        Assert.True(resLvl1.Count(e => e.Trk == 0) > resOff.Count(e => e.Trk == 0));
    }

    [Fact]
    public void Stage2Percussion_HonorsForcedInstAndLockChForMultiSlotPercussion()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 97, R0 = 0,  R1 = 2,  Pitch = 40, Prog = 47, Vel = 110, Dyn = 0.95, Prio = 7,  ForcedInst = 26, PrefCh = 2, LockCh = 2 },
            new() { Id = 3, Trk = 97, R0 = 0,  R1 = 2,  Pitch = 52, Prog = 47, Vel = 110, Dyn = 0.95, Prio = 7,  ForcedInst = 28, PrefCh = 5, LockCh = 5 }
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(evs, totalRows: 16, numSids: 2, returnSounding: true);

        Assert.Equal(26, alloc.ChRows[2][0].Inst); // SID 1 · V3 uses ForcedInst 26
        Assert.Equal(28, alloc.ChRows[5][0].Inst); // SID 2 · V3 uses ForcedInst 28
    }

    [Fact]
    public void ChannelAllocator_PreservesUnisonLayersWithDifferentForcedInst()
    {
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 99, R0 = 0, R1 = 8, Pitch = 45, Prog = 42, Vel = 110, Dyn = 1.0, Prio = 6, ForcedInst = 8,  PrefCh = 2, IsAccompaniment = true },
            new() { Id = 2, Trk = 99, R0 = 0, R1 = 8, Pitch = 45, Prog = 42, Vel = 110, Dyn = 1.0, Prio = 6, ForcedInst = 63, PrefCh = 2, IsAccompaniment = true }
        };

        var alloc = ChannelAllocator.AllocateThreeChannels(evs, totalRows: 16, numSids: 1, returnSounding: true);
        var instsAtRow0 = Enumerable.Range(0, 3).Select(c => (int)alloc.ChRows[c][0].Inst).Where(i => i > 0).ToHashSet();

        Assert.Contains(8, instsAtRow0);
        Assert.Contains(63, instsAtRow0);
    }

    [Fact]
    public void SanitizePlanForAccompanyMode_OffMutesGeneratedSlotsButKeepsOriginalMidiTracks()
    {
        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadMuted = false,
                AccompanimentSlots =
                [
                    new() { RoleId = "discantus", SourceTrackIndex = 1, Muted = false },
                    new() { RoleId = "bass",      SourceTrackIndex = null, Muted = false },
                    new() { RoleId = "percussion",SourceTrackIndex = null, Muted = false }
                ]
            }
        };

        var sanitized = ConversionPipeline.SanitizePlanForAccompanyMode(plan, AccompanimentMode.Off)!;
        Assert.False(sanitized[0].LeadMuted);
        Assert.False(sanitized[0].AccompanimentSlots[0].Muted); // Original MIDI track stays active
        Assert.True(sanitized[0].AccompanimentSlots[1].Muted);  // Generated bass muted
        Assert.True(sanitized[0].AccompanimentSlots[2].Muted);  // Generated percussion muted
    }

    [Fact]
    public void ProjectArchive_RoundTripsAccompanyAndStyleAndSlotFields()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_proj_{Guid.NewGuid():N}.chipforge");
        try
        {
            var proj = new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest
                {
                    Engine = new ProjectEngineSpec
                    {
                        Strophes = 2,
                        Accompany = AccompanimentMode.On,
                        AccompanyStyle = "estampie",
                    }
                },
                Arrangement = new ProjectArrangementData
                {
                    StrophePlan =
                    [
                        new()
                        {
                            StropheIndex = 1,
                            LeadOrnamentLevel = 2,
                            LeadStereoPan = 2,
                            AccompanimentSlots =
                            [
                                new() { RoleId = "bass", ActivityScale = 0.65, OrnamentLevel = 3, StereoPan = 1 }
                            ]
                        }
                    ]
                }
            };
            ProjectArchive.Save(tmp, proj);
            var loaded = ProjectArchive.Load(tmp);

            Assert.Equal(AccompanimentMode.On, loaded.Manifest.Engine.Accompany);
            Assert.Equal("estampie", loaded.Manifest.Engine.AccompanyStyle);
            Assert.Equal(2, loaded.Arrangement.StrophePlan[0].LeadOrnamentLevel);
            Assert.Equal(2, loaded.Arrangement.StrophePlan[0].LeadStereoPan);
            Assert.Equal(3, loaded.Arrangement.StrophePlan[0].AccompanimentSlots[0].OrnamentLevel);
            Assert.Equal(1, loaded.Arrangement.StrophePlan[0].AccompanimentSlots[0].StereoPan);

            // ApplyToOptions honors BypassTrackerEdits, SoundFontPath, and Hardware/Engine fields
            var optsBypass = new ConversionOptions();
            var bypassProj = loaded with
            {
                Manifest = loaded.Manifest with
                {
                    Hardware = new ProjectHardwareSpec { NumSids = 2, SidModels = ["6581", "8580"], Sid2Address = "0xD440", Multispeed = 4 },
                },
                Tracker = new ProjectTrackerData
                {
                    BypassTrackerEdits = true,
                    Subtunes = [new SubtuneEntry { Name = "00 Main", TrackerOverrides = [new TrackerCellOverride { Channel = 0, Row = 0, Data = 0x11 }] }],
                },
            };
            ProjectArchive.ApplyToOptions(bypassProj, optsBypass);
            Assert.Equal(2, optsBypass.NumSids);
            Assert.Equal(SidChipModel.Mos6581, optsBypass.SidModel);
            Assert.Equal(0xD440, optsBypass.Sid2Address);
            Assert.Equal(4, optsBypass.Multispeed);
            Assert.Null(optsBypass.TrackerOverrides);

            var optsWithTrk = new ConversionOptions();
            ProjectArchive.ApplyToOptions(bypassProj with { Tracker = bypassProj.Tracker with { BypassTrackerEdits = false } }, optsWithTrk);
            Assert.NotNull(optsWithTrk.TrackerOverrides);
            Assert.Single(optsWithTrk.TrackerOverrides!);

            // ResolveExistingPath & ApplyToOptions with projectDir prefer relative paths
            string subDir = Path.Combine(Path.GetTempPath(), $"cf_res_{Guid.NewGuid():N}");
            Directory.CreateDirectory(subDir);
            string relTarget = Path.Combine(subDir, "song.mid");
            string relSf2 = Path.Combine(subDir, "bank.sf2");
            string relSidFont = Path.Combine(subDir, "pack.sidfont");
            File.WriteAllBytes(relTarget, [0x4D, 0x54, 0x68, 0x64]);
            File.WriteAllBytes(relSf2, [0x52, 0x49, 0x46, 0x46]);
            File.WriteAllBytes(relSidFont, [0x50, 0x4B, 0x03, 0x04]);
            try
            {
                Assert.Equal(Path.GetFullPath(relTarget), ProjectArchive.ResolveExistingPath(subDir, "song.mid", @"C:\nonexistent\song.mid"));
                Assert.Null(ProjectArchive.ResolveExistingPath(subDir, "missing.mid", @"C:\nonexistent\missing.mid"));

                var relProj = bypassProj with
                {
                    Manifest = bypassProj.Manifest with
                    {
                        Source = bypassProj.Manifest.Source with
                        {
                            SoundFontPath = @"C:\nonexistent\bank.sf2",
                            SoundFontRelativePath = "bank.sf2",
                            UseSidFont = true,
                            SidFontRefs = [new ProjectSidFontRef { Path = @"C:\nonexistent\pack.sidfont", RelativePath = "pack.sidfont" }],
                        }
                    }
                };
                var optsRel = new ConversionOptions();
                ProjectArchive.ApplyToOptions(relProj, optsRel, subDir);
                Assert.Equal(Path.GetFullPath(relSf2), optsRel.SoundFontPath);
                Assert.Equal(Path.GetFullPath(relSidFont), optsRel.SidFontPath);
            }
            finally
            {
                if (Directory.Exists(subDir)) Directory.Delete(subDir, recursive: true);
            }

            // ValueEquals, DeepClone, and IsModified detect all semantic InstrumentDef & Wavetable changes
            var snapBase = new ProjectInstrumentSnapshot
            {
                Def = new InstrumentDef { Id = 1, Name = "Test", Ad = 0x12, Sr = 0x34, BaseProg = 40, LufsProfile = new LoudnessProfileEntry { AvgSustainLufs = -24.0 } },
                Wavetable = [new SidFontWtRow(0x21, 0x00)],
            };
            var snapClone = snapBase.DeepClone();
            Assert.True(snapBase.ValueEquals(snapClone));
            var entry = new ProjectInstrumentEntry { Id = 1, Baseline = snapBase, Current = snapClone };
            Assert.False(entry.IsModified);

            snapClone.Def.AutoVariantRule = new InstrumentVariantRule { MinPitch = 60 };
            Assert.True(entry.IsModified);
            snapClone.Def.AutoVariantRule = null;
            snapClone.Def.IsPerNoteFilter = true;
            Assert.False(snapBase.ValueEquals(snapClone));
            snapClone.Def.IsPerNoteFilter = false;
            snapClone.Def.DrumLayerInstId = 5;
            Assert.False(snapBase.ValueEquals(snapClone));
            snapClone.Def.DrumLayerInstId = 0;
            snapClone.Def.BaseProg = 41;
            Assert.False(snapBase.ValueEquals(snapClone));
            snapClone.Def.BaseProg = 40;
            snapClone.Def.IsChord = true;
            Assert.False(snapBase.ValueEquals(snapClone));
            snapClone.Def.IsChord = false;
            snapClone.Def.AutotuneRmVariant = new AutotuneRmVariant(0x14, 7, 0, -6.0);
            Assert.False(snapBase.ValueEquals(snapClone));
            snapClone.Def.AutotuneRmVariant = null;
            snapClone.Def.LufsProfile = new LoudnessProfileEntry { AvgSustainLufs = -18.0 };
            Assert.False(snapBase.ValueEquals(snapClone));
            snapClone.Def.LufsProfile = snapBase.Def.LufsProfile;
            snapClone.Wavetable[0] = new SidFontWtRow(0x41, 0x00);
            Assert.False(snapBase.ValueEquals(snapClone));
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void BarOverride_ModulatesMuteInstrumentOctaveAndPercussionPerBar()
    {
        // 4 bars (16 rows each -> 64 rows total)
        var evs = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0,  R0 = 0,  R1 = 16, Pitch = 69, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 2, Trk = 0,  R0 = 16, R1 = 32, Pitch = 67, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 3, Trk = 0,  R0 = 32, R1 = 48, Pitch = 65, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 4, Trk = 0,  R0 = 48, R1 = 64, Pitch = 64, Prog = 40, Vel = 96, Dyn = 0.85, Prio = 10, PrefCh = 0 },
            new() { Id = 5, Trk = 99, R0 = 0,  R1 = 16, Pitch = 45, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true },
            new() { Id = 6, Trk = 99, R0 = 16, R1 = 32, Pitch = 43, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true },
            new() { Id = 7, Trk = 99, R0 = 32, R1 = 48, Pitch = 41, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true },
            new() { Id = 8, Trk = 99, R0 = 48, R1 = 64, Pitch = 40, Prog = 42, Vel = 85, Dyn = 0.80, Prio = 6,  PrefCh = 2, IsAccompaniment = true }
        };

        var plan = new List<StrophePlanEntry>
        {
            new()
            {
                StropheIndex = 1,
                LeadMuted = false,
                LeadOrnamentLevel = 0,
                LeadBarOverrides =
                [
                    new() { StartBar = 2, EndBar = 2, Muted = true },
                    new() { StartBar = 3, EndBar = 3, OctaveShift = 1, SidInstrumentId = 3 }
                ],
                AccompanimentSlots =
                [
                    new()
                    {
                        RoleId = "bass",
                        Muted = false,
                        BarOverrides =
                        [
                            new() { StartBar = 1, EndBar = 1, Muted = true },
                            new() { StartBar = 4, EndBar = 4, SidInstrumentId = 63 }
                        ]
                    },
                    new()
                    {
                        RoleId = "percussion",
                        Muted = true, // Muted by default, unmuted only in bars 3..4!
                        BarOverrides =
                        [
                            new() { StartBar = 3, EndBar = 4, Muted = false, SidInstrumentId = 26 }
                        ]
                    }
                ]
            }
        };

        var (res, _, _) = MedievalTheory.ExpandShortPieceStrophes(evs, 64, forcedStrophes: 1, strophePlan: plan);

        // Lead: bar 2 muted, bar 3 shifted +1 oct & ForcedInst 3
        Assert.DoesNotContain(res, e => e.Trk == 0 && e.R0 >= 16 && e.R0 < 32);
        var leadBar3 = res.Single(e => e.Trk == 0 && e.R0 >= 32 && e.R0 < 48);
        Assert.Equal(65 + 12, leadBar3.Pitch);
        Assert.Equal(3, leadBar3.ForcedInst);

        // Bass: bar 1 muted, bar 4 ForcedInst 63
        Assert.DoesNotContain(res, e => e.Trk == 99 && e.R0 < 16);
        var bassBar4 = res.First(e => e.Trk == 99 && e.R0 >= 48);
        Assert.Equal(63, bassBar4.ForcedInst);

        // Percussion: silent in bars 1..2, active in bars 3..4 with ForcedInst 26
        var perc = res.Where(e => GmPrograms.AllPercProgs.Contains(e.Prog)).ToList();
        Assert.NotEmpty(perc);
        Assert.DoesNotContain(perc, e => e.R0 < 32);
        Assert.All(perc, e => Assert.Equal(26, e.ForcedInst));
    }

    [Fact]
    public void ProjectArchive_PreservesCreatedUtc_ParsesDollarSid2Address_AndUsesActiveSubtuneIndex()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_p16_{Guid.NewGuid():N}.chipforge");
        try
        {
            var proj = new ChipForgeProjectFile
            {
                Manifest = new ProjectManifest
                {
                    CreatedUtc = "2026-01-15T12:34:56.0000000Z",
                    ActiveWorkspace = 4,
                    ActiveSubtuneIndex = 1,
                    LoopStartSec = 2.5,
                    LoopEndSec = 8.75,
                    Hardware = new ProjectHardwareSpec
                    {
                        NumSids = 2,
                        SidModels = ["8580", "6581"],
                        Sid2Address = "$D420",
                    },
                },
                Tracker = new ProjectTrackerData
                {
                    BypassTrackerEdits = false,
                    Subtunes =
                    [
                        new SubtuneEntry
                        {
                            Name = "00 Main",
                            TrackerOverrides = [new TrackerCellOverride { Channel = 0, Row = 0, Data = 0x11 }],
                        },
                        new SubtuneEntry
                        {
                            Name = "01 Boss",
                            TrackerOverrides = [new TrackerCellOverride { Channel = 1, Row = 3, Data = 0x77 }],
                        },
                    ],
                },
            };

            ProjectArchive.Save(tmp, proj);
            var loaded = ProjectArchive.Load(tmp);
            Assert.Equal("2026-01-15T12:34:56.0000000Z", loaded.Manifest.CreatedUtc);
            Assert.Equal(4, loaded.Manifest.ActiveWorkspace);
            Assert.Equal(2.5, loaded.Manifest.LoopStartSec);
            Assert.Equal(8.75, loaded.Manifest.LoopEndSec);

            ProjectArchive.Save(tmp, loaded);
            var reloaded = ProjectArchive.Load(tmp);
            Assert.Equal("2026-01-15T12:34:56.0000000Z", reloaded.Manifest.CreatedUtc);

            var opts = new ConversionOptions();
            ProjectArchive.ApplyToOptions(reloaded, opts);
            Assert.Equal(0xD420, opts.Sid2Address);
            Assert.NotNull(opts.TrackerOverrides);
            var ov = Assert.Single(opts.TrackerOverrides!);
            Assert.Equal(1, ov.Channel);
            Assert.Equal(3, ov.Row);
            Assert.Equal((byte)0x77, ov.Data);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void MidiExporter_UsesBaseProgPerChannelAndInstrument_AndMultiTempoFromRowTimesSec()
    {
        var tables = new SongTables();
        var insts = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "CustomA", BaseProg = 73 }, // Flute
            new() { Id = 2, Name = "CustomB", BaseProg = 40 }, // Violin
            new() { Id = 3, Name = "CustomC", BaseProg = 52 }, // Choir Aahs
        };

        var rows = new TrackerRow[3][];
        for (int ch = 0; ch < 3; ch++)
            rows[ch] = Enumerable.Repeat(TrackerRow.Empty, 16).ToArray();

        rows[0][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 48), Inst = 1 }; // C4 -> MIDI 60
        rows[0][4] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        rows[0][8] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 52), Inst = 2 }; // E4 -> MIDI 64
        rows[0][12] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };
        rows[1][0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 43), Inst = 3 }; // G3 -> MIDI 55
        rows[1][8] = new TrackerRow { Note = Gt2Constants.NoteKeyOff };

        var rowTimes = new double[17];
        for (int r = 0; r <= 8; r++)
            rowTimes[r] = r * 0.125; // 120 BPM (500_000 us/quarter)
        for (int r = 9; r <= 16; r++)
            rowTimes[r] = 1.0 + (r - 8) * 0.250; // 60 BPM (1_000_000 us/quarter)

        var snap = PreviewTrackerSnapshot.Build(
            rows, 16, 0.125, 16, 4, 16, 1, 4, 4, 1, [SidChipModel.Mos8580], insts, tables, rowTimesSec: rowTimes);

        string tmpMid = Path.Combine(Path.GetTempPath(), $"cf_midiexp_{Guid.NewGuid():N}.mid");
        try
        {
            MidiExporter.ExportToFile(snap, tmpMid, "BaseProg TempoMap");
            var parsed = MidiParser.ParseMidiFull(tmpMid);

            Assert.Equal(2, parsed.Tempos.Count);
            Assert.Equal(0, parsed.Tempos[0].Tick);
            Assert.InRange(parsed.Tempos[0].TempoUs, 499_950, 500_050);
            Assert.Equal(960, parsed.Tempos[1].Tick);
            Assert.InRange(parsed.Tempos[1].TempoUs, 999_950, 1_000_050);

            var allNotes = parsed.Tracks.SelectMany(t => t).ToList();
            var noteC4 = Assert.Single(allNotes, n => n.Pitch == 60);
            var noteE4 = Assert.Single(allNotes, n => n.Pitch == 64);
            var noteG3 = Assert.Single(allNotes, n => n.Pitch == 55);
            Assert.Equal(73, noteC4.Program);
            Assert.Equal(40, noteE4.Program);
            Assert.Equal(52, noteG3.Program);
        }
        finally
        {
            if (File.Exists(tmpMid)) File.Delete(tmpMid);
        }
    }

    [Fact]
    public void MutableArrangementData_TryResolveOrExtendRow_ExtendsTrailingPaddedRowAndBlocksAt208Cap()
    {
        var arr = MutableArrangementData.CreateDefault(numChannels: 3, bars: 2, patternLen: 16);
        arr.ChannelOrders[1].Slots.RemoveAt(1); // Ch1: 16 rows; Ch0/Ch2: 32 rows
        arr.ChannelOrders[2].Slots.RemoveAt(1); // Ch2: 16 rows

        Assert.True(arr.TryResolveOrExtendRow(
            channel: 1,
            targetRow: 20,
            fallbackPatternLen: 16,
            out int pid,
            out int patRow,
            out int transpose,
            out bool extended,
            out bool hitPatternCap));
        Assert.True(extended);
        Assert.False(hitPatternCap);
        Assert.Equal(4, patRow);
        Assert.Equal(0, transpose);
        Assert.Equal(2, arr.ChannelOrders[1].Slots.Count);
        Assert.Equal(32, arr.GetChannelRowLength(1));
        Assert.Equal(pid, arr.ChannelOrders[1].Slots[1].PatternId);

        // Fill up to 208 non-empty patterns so Ch2 trailing extension is blocked atomically.
        var nonEmptyRows = Enumerable.Repeat(TrackerRow.Empty, 16).ToArray();
        nonEmptyRows[0] = new TrackerRow { Note = (byte)(Gt2Constants.NoteMin + 36), Inst = 1 };
        while (arr.Patterns.Count < Gt2Constants.MaxPatterns)
            arr.Patterns.Add(MutablePatternData.FromTrackerRows(nonEmptyRows));

        for (int i = 0; i < arr.Patterns.Count; i++)
            arr.SetPatternRow(i, 0, nonEmptyRows[0]);

        Assert.False(arr.TryResolveOrExtendRow(
            channel: 2,
            targetRow: 20,
            fallbackPatternLen: 16,
            out _,
            out _,
            out _,
            out bool extBlocked,
            out bool capBlocked));
        Assert.False(extBlocked);
        Assert.True(capBlocked);
        Assert.Single(arr.ChannelOrders[2].Slots);
    }
}
