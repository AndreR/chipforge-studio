using ChipForge.Core;
using ChipForge.Tools.Common;

namespace ChipForge.Tools.Commands;

/// <summary>
/// xUnit-free sanity command that converts representative base instruments and prints
/// their converted native genomes/filters plus quick synthesis RMS/peak checks.
/// </summary>
public static class SelfCheckCommand
{
    public static int Run(string[] args)
    {
        var ap = ArgParser.Parse(args);
        SidChipModel sidModel = OptionEnumExtensions.ParseSidChipModel(ap.GetString("model", "8580"));
        bool is6581 = DualSid.Is6581(sidModel);
        string modelNorm = sidModel.ToCliString();
        uint sampleRate = (uint)ap.GetInt("rate", 22050);
        string? wavDir = ap.GetString("wav-dir");

        Console.WriteLine($"NativeDsp available={NativeDsp.IsAvailable()} SIMD={NativeDsp.ActiveSimdProfile} model={modelNorm} sr={sampleRate}");

        var build = SidTables.BuildTablesAndInstruments(new List<List<int>>(), modelNorm, 1);
        int[] sampleIds = [1, 3, 20, 21, 35];

        Console.WriteLine("=== Representative Instrument Conversions ===");
        foreach (int id in sampleIds)
        {
            var ins = build.Instruments[id - 1];
            var (g, f, approx, notes) = InstrumentGenomes.FromInstrument(ins, build.Tables, 1);
            Console.WriteLine(InstrumentGenomes.FormatGenomeSummary(ins, g, f, approx, notes));

            float[] wav = Synth.Render(g, f, 60, 0.70f, 0.8f, sampleRate, is6581, multispeed: 1);
            var (rms, peak) = WavCodec.ComputeStats(wav);
            Console.WriteLine($"     -> Synth(pitch=60, gate=0.70s, dyn=0.8): len={wav.Length}, rms={rms:F4}, peak={peak:F4}");

            if (!string.IsNullOrWhiteSpace(wavDir))
            {
                string wavPath = Path.Combine(wavDir, $"inst_{id:D2}.wav");
                WavCodec.WriteMonoPcm16(wavPath, sampleRate, wav);
            }
        }

        Console.WriteLine();
        Console.WriteLine("=== All 71 Base Instruments Conversion & Diagonal Check ===");
        int approxCount = 0;
        float maxDiag = 0f;
        var diagIssues = new List<(int Id, string Name, float SelfLoss)>();
        var samples = new[]
        {
            new NativeNoteSample { MidiPitch = 48, GateSec = 0.18f, VelocityDyn = 0.8f },
            new NativeNoteSample { MidiPitch = 48, GateSec = 0.70f, VelocityDyn = 0.8f },
            new NativeNoteSample { MidiPitch = 60, GateSec = 0.18f, VelocityDyn = 0.8f },
            new NativeNoteSample { MidiPitch = 60, GateSec = 0.70f, VelocityDyn = 0.8f },
            new NativeNoteSample { MidiPitch = 72, GateSec = 0.18f, VelocityDyn = 0.8f },
            new NativeNoteSample { MidiPitch = 72, GateSec = 0.70f, VelocityDyn = 0.8f },
        };

        for (int id = 1; id <= GmPrograms.BaseInstCount; id++)
        {
            var ins = build.Instruments[id - 1];
            var (g, f, approx, notes) = InstrumentGenomes.FromInstrument(ins, build.Tables, 1);
            if (approx)
            {
                approxCount++;
                Console.WriteLine($"  APPROX [{id,2}] {ins.Name}: {notes}");
            }

            var refs = new List<float[]>(samples.Length);
            foreach (var s in samples)
                refs.Add(Synth.Render(g, f, s.MidiPitch, s.GateSec, s.VelocityDyn, sampleRate, is6581, 1));

            float selfLoss = NativeDsp.EvalGenomeLoss(
                refs, samples, in g, in f,
                sampleRate, is6581, multispeed: 1, voicesMode: 1, brightness: 0f,
                enableAaDecimation: 0, enableOnsetAlign: 0);
            if (selfLoss > maxDiag)
                maxDiag = selfLoss;
            if (selfLoss > 1e-4f)
                diagIssues.Add((id, ins.Name, selfLoss));
        }

        Console.WriteLine($"Converted {GmPrograms.BaseInstCount} instruments (approximate={approxCount}).");
        Console.WriteLine($"Max diagonal self-loss = {maxDiag:G6}; instruments with self-loss > 1e-4: {diagIssues.Count}");
        foreach (var (id, name, sl) in diagIssues)
            Console.WriteLine($"  SelfLoss [{id,2}] {name,-16}: {sl:F6}");

        return 0;
    }
}
