using Midi2Sid.Core;

namespace Midi2Sid.Tests;

public class NativeDspTests
{
    private static unsafe NativeSidGenome MakeGenome(byte wave, byte ad = 0x09, byte sr = 0xA6)
    {
        var g = new NativeSidGenome
        {
            Ad = ad,
            Sr = sr,
            GateTimer = 0x02,
            FirstWave = 0x09,
            WtLen = 1,
            WtLoop = -1,
            PtInit = 0x0800,
            PtLfoTicks = 28,
            PtLfoSpeed = 10,
            VibCmp = 4,
            VibShift = 4,
            RingModRatio = 1.498f,
            MaxGateSec = 0.5f,
            DurRows = 8,
        };
        g.WtWave[0] = wave;
        g.WtNote[0] = 0x00;
        return g;
    }

    [Theory]
    [InlineData((byte)0x11, (byte)0)] // Tri 8580
    [InlineData((byte)0x21, (byte)0)] // Saw 8580
    [InlineData((byte)0x41, (byte)0)] // Pulse 8580
    [InlineData((byte)0x51, (byte)0)] // Tri+Pulse 8580
    [InlineData((byte)0x61, (byte)1)] // Saw+Pulse 6581
    [InlineData((byte)0x71, (byte)0)] // Tri+Saw+Pulse 8580
    [InlineData((byte)0x81, (byte)0)] // Noise 8580
    public unsafe void SynthGenome_ProducesAudibleSignalAcrossWaveformsAndChips(byte wave, byte is6581)
    {
        Assert.True(NativeDsp.IsAvailable());
        var g = MakeGenome(wave);
        var f = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 0x70, FiltRes = 3, FiltVoiceMask = 0x03 };

        float[] buf = new float[22050];
        fixed (float* pBuf = buf)
        {
            nuint n = NativeDsp.midi2sid_synth_genome(in g, in f, 60, 0.35f, 1.0f, 1, 22050, is6581, 1, 1, pBuf, (nuint)buf.Length, out float peak);
            Assert.True(n > 1000);
            Assert.True(peak > 0.1f);
            Assert.True(buf.Take((int)n).Max(Math.Abs) > 0.02f);
        }
    }

    [Fact]
    public unsafe void EvalLoss_SelfLossNearZero_MismatchedHigher()
    {
        var targetG = MakeGenome(0x21, ad: 0x08, sr: 0xB5);
        var otherG = MakeGenome(0x11, ad: 0x5A, sr: 0x42);
        var f = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 0x60, FiltRes = 2, FiltVoiceMask = 0x03 };

        float[] refWav = new float[22050];
        nuint refLen;
        fixed (float* pRef = refWav)
        {
            refLen = NativeDsp.midi2sid_synth_genome(in targetG, in f, 60, 0.35f, 1.0f, 1, 22050, 0, 1, 1, pRef, (nuint)refWav.Length, out _);
            float*[] ptrs = [pRef];
            nuint[] lens = [refLen];
            var sample = new NativeNoteSample { MidiPitch = 60, GateSec = 0.35f, VelocityDyn = 1.0f };

            fixed (float** ppPtrs = ptrs)
            fixed (nuint* pLens = lens)
            {
                float selfLoss = NativeDsp.midi2sid_eval_loss(ppPtrs, pLens, &sample, 1, in targetG, in f, 22050, 0, 1, 1, 0.0f);
                float diffLoss = NativeDsp.midi2sid_eval_loss(ppPtrs, pLens, &sample, 1, in otherG, in f, 22050, 0, 1, 1, 0.0f);
                Assert.True(selfLoss < 1e-4f, $"Expected self-loss ~0, got {selfLoss}");
                Assert.True(diffLoss > selfLoss + 0.05f, $"Expected mismatched loss > self-loss, got {diffLoss} vs {selfLoss}");
            }
        }
    }

    [Fact]
    public unsafe void OptimizeInstrument_ReducesLossFromMismatchedSeed()
    {
        var targetG = MakeGenome(0x41, ad: 0x06, sr: 0xD4);
        var seedG = MakeGenome(0x11, ad: 0x39, sr: 0x68);
        var f = new NativeFilterSpec { FiltEnabled = 1, FiltMode = 0x90, FiltCutoff = 0x68, FiltRes = 2, FiltVoiceMask = 0x03 };

        float[] refWav = new float[22050];
        fixed (float* pRef = refWav)
        {
            nuint refLen = NativeDsp.midi2sid_synth_genome(in targetG, in f, 60, 0.35f, 1.0f, 1, 22050, 0, 1, 1, pRef, (nuint)refWav.Length, out _);
            float*[] ptrs = [pRef];
            nuint[] lens = [refLen];
            var sample = new NativeNoteSample { MidiPitch = 60, GateSec = 0.35f, VelocityDyn = 1.0f };

            fixed (float** ppPtrs = ptrs)
            fixed (nuint* pLens = lens)
            {
                int rc = NativeDsp.midi2sid_optimize_instrument(
                    ppPtrs, pLens, &sample, 1, in seedG, in f, 45, 1364UL, 1, 22050, 0, 1, 0.0f,
                    out var bestG, out float initLoss, out float bestLoss);
                Assert.Equal(0, rc);
                Assert.True(bestLoss <= initLoss, $"Expected bestLoss <= initLoss ({bestLoss} <= {initLoss})");
                Assert.True(bestG.WtLen >= 1);
            }
        }
    }
}
