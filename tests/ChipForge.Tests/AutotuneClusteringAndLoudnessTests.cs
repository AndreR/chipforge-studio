using System.Globalization;
using System.Text;
using ChipForge.Core;
using ChipForge.Core.Autotune;

namespace ChipForge.Tests;

public class AutotuneClusteringAndLoudnessTests
{
    private static unsafe NativeSidGenome MakeGenome(byte wave, byte ad = 0x09, byte sr = 0xA6)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = Gt2Constants.DefaultGateTimer,
            FirstWave = Gt2Constants.FirstWaveTestGate,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0600,
            RingModRatio = 1.498f,
            MaxGateSec = 0.35f,
            DurRows = 6,
        };
        g.WtWave[0] = wave;
        g.WtNote[0] = 0x00;
        return g;
    }

    private static unsafe float[] RenderRef(NativeSidGenome g, NativeFilterSpec f, int pitch, float gateSec)
    {
        int cap = (int)Math.Ceiling((gateSec + 0.5) * 22050) + 128;
        var buf = new float[cap];
        fixed (float* pBuf = buf)
        {
            nuint n = NativeDsp.chipforge_synth_genome(
                in g, in f, pitch, gateSec, 1.0f, 1, 22050, 0, 1, 1,
                pBuf, (nuint)buf.Length, out _);
            return buf[..(int)n];
        }
    }

    [Fact]
    public void LoudnessProfiler_MatchesStaticBaseProfileWithinTolerance()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping loudness validation.");

        var build = SidTables.BuildTablesAndInstruments(Array.Empty<ChordSpec>(), "8580", 1);
        var staticJson = MidiParser.GetLoudnessProfile("8580");
        int[] testIds = [1, 3, 6, 8, 14, 17, 21, 28];
        int[] sustainingCheckIds = [1, 3, 6, 8, 14, 17];
        int[] bassIds = [8, 9, 26, 35, 53, 63, 71];

        var sb = new StringBuilder();
        sb.AppendLine("ID | Name             | BaseS | StaticAvg | MeasuredAvg | Diff(Meas-Stat) | RegDiffs");
        var diffs = new List<double>();

        foreach (int id in testIds)
        {
            var ins = build.Instruments[id - 1];
            var (g, f, approx) = GenomeTables.ReadGenome(ins, build.Tables, 1);
            Assert.False(approx);
            int[] pitches = bassIds.Contains(id) ? [36, 48, 60] : [48, 60, 72];
            var measured = LoudnessProfiler.MeasureGenomeProfile(
                in g, in f, is6581: false, multispeed: 1,
                sampleRate: LoudnessProfiler.DefaultSampleRate,
                calibrationOffsetDb: null,
                pitches: pitches);

            Assert.True(staticJson.TryGetValue(id.ToString(), out var statEntry));
            double diff = measured.AvgSustainLufs - statEntry!.AvgSustainLufs;
            diffs.Add(diff);

            if (sustainingCheckIds.Contains(id))
            {
                Assert.True(Math.Abs(diff) <= 1.2,
                    $"Inst #{id} ({ins.Name}) loudness diff {diff:F2} dB exceeds 1.2 dB");
            }

            var regParts = new List<string>();
            if (statEntry.Registers is not null && measured.Registers is not null)
            {
                foreach (var (regKey, statReg) in statEntry.Registers)
                {
                    if (statReg.SustainLufs is { } sVal &&
                        measured.Registers.TryGetValue(regKey, out var mReg) &&
                        mReg.SustainLufs is { } mVal)
                    {
                        regParts.Add($"{regKey}:{mVal - sVal:+0.0;-0.0;0.0}");
                    }
                }
            }

            sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "{0,2} | {1,-16} | {2,5} | {3,9:F1} | {4,11:F1} | {5,15} | {6}",
                id, ins.Name, ins.BaseS, statEntry.AvgSustainLufs, measured.AvgSustainLufs,
                diff.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture),
                string.Join(", ", regParts)));
        }

        double meanDiff = diffs.Average();
        sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "Mean diff (Measured - Static): {0:+0.00;-0.00;0.00} dB", meanDiff));
        Console.WriteLine(sb.ToString());
        Assert.True(Math.Abs(meanDiff) <= 1.2);
    }

    [Fact]
    public void ClusterEntriesAgglomerative_MergesLowestLossPair_AndRespectsThreshold()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping clustering test.");

        var filtOff = new NativeFilterSpec();
        var gTriA = MakeGenome(0x11, ad: 0x09, sr: 0xD6);
        var gTriB = MakeGenome(0x11, ad: 0x09, sr: 0xC6); // very close to gTriA
        var gSawC = MakeGenome(0x21, ad: 0x08, sr: 0xD6); // distinct sawtooth spectrum, self-loss ~0

        var s60 = new NativeNoteSample { MidiPitch = 60, GateSec = 0.35f, VelocityDyn = 1.0f };
        var s64 = new NativeNoteSample { MidiPitch = 64, GateSec = 0.35f, VelocityDyn = 1.0f };
        var s48 = new NativeNoteSample { MidiPitch = 48, GateSec = 0.35f, VelocityDyn = 1.0f };

        var wavA = RenderRef(gTriA, filtOff, s60.MidiPitch, s60.GateSec);
        var wavB = RenderRef(gTriA, filtOff, s64.MidiPitch, s64.GateSec);
        var wavC = RenderRef(gSawC, filtOff, s48.MidiPitch, s48.GateSec);

        List<RustAutotuneHook.OptimizedGroupEntry> MakeEntries() =>
        [
            new()
            {
                ProgKey = "73",
                Progs = [73],
                ShortOrLong = "long",
                BaseProg = 73,
                RefWavs = [wavA],
                Samples = [s60],
                SectionIds = [0],
                FilterUsed = filtOff,
                Genome = gTriA,
            },
            new()
            {
                ProgKey = "74",
                Progs = [74],
                ShortOrLong = "long",
                BaseProg = 74,
                RefWavs = [wavB],
                Samples = [s64],
                SectionIds = [1],
                FilterUsed = filtOff,
                Genome = gTriB,
            },
            new()
            {
                ProgKey = "56",
                Progs = [56],
                ShortOrLong = "short",
                BaseProg = 56,
                RefWavs = [wavC],
                Samples = [s48],
                SectionIds = [2],
                FilterUsed = filtOff,
                Genome = gSawC,
            },
        ];

        // Budget=2: merges the two compatible triangle entries (73 & 74), keeps saw entry (56) separate
        var merged2 = RustAutotuneHook.ClusterEntriesAgglomerative(
            MakeEntries(), maxClusters: 2, sampleRate: 22050, is6581: 0, multispeed: 1, brightness: 0.0f);

        Assert.Equal(2, merged2.Count);
        var triCluster = merged2.Single(e => e.SectionIds.Contains(0));
        Assert.Equal([0, 1], triCluster.SectionIds);
        Assert.Equal(2, triCluster.RefWavs.Count);
        Assert.Equal(2, triCluster.Samples.Length);
        Assert.Equal("73", triCluster.ProgKey); // gTriA fits its own references with lowest summed loss
        Assert.NotNull(triCluster.MemberAliases);
        Assert.Contains(triCluster.MemberAliases!, a => a.ProgKey == "74");

        var sawCluster = merged2.Single(e => e.ProgKey == "56");
        Assert.Equal([2], sawCluster.SectionIds);
        Assert.Single(sawCluster.RefWavs);

        // Budget=1 with threshold=0.05: stops at 2 clusters because merging tri with saw raises loss >> 0.05
        var mergedThreshold = RustAutotuneHook.ClusterEntriesAgglomerative(
            MakeEntries(), maxClusters: 1, sampleRate: 22050, is6581: 0, multispeed: 1, brightness: 0.0f,
            maxMergeLossIncrease: 0.05);
        Assert.Equal(2, mergedThreshold.Count);
    }

    [Fact]
    public void Allocator_MergesAutotunedLufsProfiles_IntoInstrumentsAndSongProfile()
    {
        if (!NativeDsp.IsAvailable())
            Assert.Skip("NativeDsp unavailable; skipping allocator LUFS integration test.");

        var events = new List<QuantizedEvent>
        {
            new() { R0 = 0, R1 = 8, Pitch = 60, Prog = 19, Dyn = 0.90, Progs = [19], Trk = 0 },
            new() { R0 = 8, R1 = 16, Pitch = 64, Prog = 19, Dyn = 0.90, Progs = [19], Trk = 0 },
            new() { R0 = 0, R1 = 4, Pitch = 36, Prog = 128, Dyn = 1.00, RawDrumNote = 36, Progs = [128], Trk = 1, IsDrum = true },
        };

        var hook = new RustAutotuneHook(soundFontPath: null, iterations: 25, seed: 1364);
        var alloc = ChannelAllocator.AllocateThreeChannels(
            events, totalRows: 24, autotune: true, secPerRow: 0.08, sidModel: "8580",
            barRows: 16, autotuneMaxClusters: 4, autotuneHook: hook, multispeed: 1);

        var tunedInsts = alloc.Instruments.Where(i => i.IsAutotunedMelodic || i.IsAutotunedPerc).ToList();
        Assert.NotEmpty(tunedInsts);
        foreach (var ins in tunedInsts)
        {
            Assert.NotNull(ins.LufsProfile);
            Assert.NotNull(ins.LufsProfile!.PitchAnchors);
            Assert.Equal(5, ins.LufsProfile.PitchAnchors!.Count);
            Assert.Equal([36.0, 48.0, 60.0, 72.0, 84.0], ins.LufsProfile.PitchAnchors.Select(p => p[0]).ToArray());
            double lufs60 = MidiParser.GetInstLufs(
                ins.Id, 60, profileDict: new Dictionary<string, LoudnessProfileEntry> { [ins.Id.ToString()] = ins.LufsProfile });
            Assert.Equal(ins.LufsProfile.PitchAnchors[2][1], lufs60, precision: 3);
        }
    }
}
