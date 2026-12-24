using ChipForge.Core;
using Xunit;

namespace ChipForge.Tests;

public class SustainBalanceTests
{
    [Fact]
    public void ComputeBalancedSustain_SoloLeadAndBassAndPerc_AreUntouched()
    {
        Assert.Equal(11, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 11, curNomLufs: -18.0,
            isLeadVoice: true, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [], leadRefLufs: null));

        Assert.Equal(10, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 12, scaledS: 10, curNomLufs: -12.0,
            isLeadVoice: false, isBassVoice: true, isPercussion: false,
            otherMelodicLufs: [-30.0], leadRefLufs: -28.0));

        Assert.Equal(8, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 12, scaledS: 8, curNomLufs: -10.0,
            isLeadVoice: false, isBassVoice: false, isPercussion: true,
            otherMelodicLufs: [-30.0], leadRefLufs: -28.0));

        Assert.Equal(0, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 0, scaledS: 0, curNomLufs: -18.0,
            isLeadVoice: true, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [-30.0], leadRefLufs: null));
    }

    [Fact]
    public void ComputeBalancedSustain_IsInvariantToUniformSidFontGainShift()
    {
        foreach (double shift in new[] { -18.0, -6.0, 0.0, +6.0, +18.0 })
        {
            int leadRes = ChannelAllocator.ComputeBalancedSustain(
                effBaseS: 14, scaledS: 14, curNomLufs: -20.0 + shift,
                isLeadVoice: true, isBassVoice: false, isPercussion: false,
                otherMelodicLufs: [-29.0 + shift], leadRefLufs: null);
            // Lead is +9 dB above accompaniment (+6 dB over +3 dB headroom) -> 2:1 gives -3 dB -> ~10.
            Assert.Equal(10, leadRes);

            int accRes = ChannelAllocator.ComputeBalancedSustain(
                effBaseS: 14, scaledS: 14, curNomLufs: -18.0 + shift,
                isLeadVoice: false, isBassVoice: false, isPercussion: false,
                otherMelodicLufs: [-24.0 + shift], leadRefLufs: -24.0 + shift);
            // Accompaniment is +6 dB above lead -> 2:1 gives -3 dB -> ~10.
            Assert.Equal(10, accRes);
        }
    }

    [Fact]
    public void ComputeBalancedSustain_QuietCompanionNeverCrushesLeadOverLoudCompanion()
    {
        // One very quiet voice (-45 dB) plus one normal companion (-21 dB) must NOT trigger lead ducking.
        int res = ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 12, curNomLufs: -18.0,
            isLeadVoice: true, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [-45.0, -21.0], leadRefLufs: null);
        // curActLufs = -18 + 20*log10(12/14) = -19.34 dB, maxOther + 3 = -18 dB -> no ducking.
        Assert.Equal(12, res);
    }

    [Fact]
    public void ComputeBalancedSustain_NeverExceedsScaledSOrDropsBelowHardwareFloor()
    {
        // Accompaniment already softer than lead stays untouched (no artificial boost).
        Assert.Equal(6, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 6, curNomLufs: -35.0,
            isLeadVoice: false, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [-20.0], leadRefLufs: -20.0));

        // Extreme +40 dB excess still clamps safely to minSFloor = 1 when effBaseS >= 1.
        Assert.Equal(1, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 14, curNomLufs: +10.0,
            isLeadVoice: false, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [-30.0], leadRefLufs: -30.0));

        // effBaseS == 1, scaledS == 1 must NEVER collapse to 0 even under extreme excess.
        Assert.Equal(1, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 1, scaledS: 1, curNomLufs: +20.0,
            isLeadVoice: false, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [-30.0], leadRefLufs: -30.0));
    }

    [Fact]
    public void ComputeBalancedSustain_IgnoresNonFiniteLoudnessInputs()
    {
        Assert.Equal(12, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 12, curNomLufs: double.NaN,
            isLeadVoice: true, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [-24.0], leadRefLufs: null));

        Assert.Equal(12, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 12, curNomLufs: -18.0,
            isLeadVoice: true, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [double.NaN, double.PositiveInfinity], leadRefLufs: null));

        Assert.Equal(10, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 12, curNomLufs: -18.0,
            isLeadVoice: true, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [double.NaN, -25.0], leadRefLufs: null));

        Assert.Equal(12, ChannelAllocator.ComputeBalancedSustain(
            effBaseS: 14, scaledS: 12, curNomLufs: -18.0,
            isLeadVoice: false, isBassVoice: false, isPercussion: false,
            otherMelodicLufs: [-24.0], leadRefLufs: double.NaN));
    }

    [Fact]
    public void AllocateChannels_MultiSidRoles_KeepSecondaryBassAndLeadProtectedWhilePocketingAccompaniment()
    {
        // Primary lead (PrefCh=0) and secondary lead (PrefCh=3) sit at -28 dB,
        // accompaniment (PrefCh=1) is +12 dB hotter (-16 dB -> MUST be pocketed downward),
        // secondary bass (PrefCh=5) is +16 dB hotter (-12 dB -> MUST remain un-ducked).
        var preseeded = new List<InstrumentDef>
        {
            new() { Id = 1, Name = "LeadP", Ad = 0x09, Sr = 0xE4, BaseProg = 40, LufsProfile = new LoudnessProfileEntry { AvgSustainLufs = -28.0 } },
            new() { Id = 2, Name = "LeadS", Ad = 0x09, Sr = 0xE4, BaseProg = 41, LufsProfile = new LoudnessProfileEntry { AvgSustainLufs = -28.0 } },
            new() { Id = 3, Name = "Acc",   Ad = 0x09, Sr = 0xE4, BaseProg = 48, LufsProfile = new LoudnessProfileEntry { AvgSustainLufs = -16.0 } },
            new() { Id = 4, Name = "BassS", Ad = 0x09, Sr = 0xE4, BaseProg = 33, LufsProfile = new LoudnessProfileEntry { AvgSustainLufs = -12.0 } },
        };
        var preWts = preseeded.ToDictionary(
            i => i.Id,
            _ => (IReadOnlyList<(byte Wave, byte Note)>)[(0x41, 0x00), (0xFF, 0x00)]);

        var events = new List<QuantizedEvent>
        {
            new() { Id = 1, Trk = 0, R0 = 0, R1 = 16, Pitch = 72, Vel = 127, Dyn = 1.0, Prio = 10, PrefCh = 0, Prog = 40, Progs = [40] },
            new() { Id = 2, Trk = 1, R0 = 0, R1 = 16, Pitch = 67, Vel = 127, Dyn = 1.0, Prio = 9,  PrefCh = 3, Prog = 41, Progs = [41] },
            new() { Id = 3, Trk = 2, R0 = 0, R1 = 16, Pitch = 40, Vel = 127, Dyn = 1.0, Prio = 8,  PrefCh = 5, Prog = 33, Progs = [33] },
            new() { Id = 4, Trk = 3, R0 = 4, R1 = 12, Pitch = 60, Vel = 127, Dyn = 1.0, Prio = 4,  PrefCh = 1, Prog = 48, Progs = [48] },
        };
        var autotuneCache = new AutotuneResult
        {
            Sections = [(0, 24)],
            EventInstMap = new Dictionary<int, int>
            {
                [0] = 1, // Primary lead (-28 dB)
                [1] = 2, // Secondary lead (-28 dB)
                [2] = 4, // Secondary bass (-12 dB)
                [3] = 3, // Accompaniment (-16 dB)
            },
            LufsProfiles = new Dictionary<string, LoudnessProfileEntry>(StringComparer.Ordinal)
            {
                ["1"] = new() { AvgSustainLufs = -28.0 },
                ["2"] = new() { AvgSustainLufs = -28.0 },
                ["3"] = new() { AvgSustainLufs = -16.0 },
                ["4"] = new() { AvgSustainLufs = -12.0 },
            },
        };
        var stubHook = new StaticAutotuneHook(autotuneCache);
        var res = ChannelAllocator.AllocateChannels(
            events,
            totalRows: 24,
            autotune: true,
            secPerRow: 0.08,
            sidModel: "8580",
            barRows: 8,
            autotuneHook: stubHook,
            numSids: 2,
            sidModels: ["8580", "8580"],
            allowClassicFallback: false,
            preseededInstruments: preseeded,
            preseededWavetables: preWts);

        Assert.Equal(6, res.ChRows.Length);
        int EffectiveS(int ch)
        {
            var cell = res.ChRows[ch].First(c => c.Note >= Gt2Constants.NoteMin && c.Inst > 0);
            if (cell.Cmd == Gt2Constants.CmdSetSr)
                return (cell.Data >> 4) & 0x0F;
            return res.Instruments[cell.Inst - 1].BaseS;
        }

        // Primary lead (ch0), secondary lead (ch3), and secondary bass (ch5) stay un-ducked;
        // accompaniment (ch1, +12 dB hotter than the leads) pockets down via 2:1 ratio (-6 dB -> 7).
        Assert.Equal(14, EffectiveS(0));
        Assert.Equal(14, EffectiveS(3));
        Assert.Equal(14, EffectiveS(5));
        Assert.Equal(7, EffectiveS(1));
    }

    private sealed class StaticAutotuneHook(AutotuneResult result) : IAutotuneHook
    {
        public AutotuneResult AutotuneSongInstruments(AutotuneRequest request) => result;
    }
}
