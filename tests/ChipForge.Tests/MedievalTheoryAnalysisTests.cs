using ChipForge.Core;
using ChipForge.Core.Accompaniment;

namespace ChipForge.Tests;

public sealed class MedievalTheoryAnalysisTests
{
    private static QuantizedEvent MakeEv(int r0, int r1, int pitch, int prog = 73, int trk = 0, double rawStk = -1) => new()
    {
        Id = r0,
        R0 = r0,
        R1 = r1,
        RawStk = rawStk >= 0 ? rawStk : r0 * 120.0,
        Pitch = pitch,
        Vel = 96,
        Dyn = 0.85,
        Prog = prog,
        Progs = [prog],
        Trk = trk,
        Prio = 10,
    };

    [Fact]
    public void ExtractMeterAndKey_DetectsTripleCompoundDupleAndKeySignature()
    {
        var meta34 = new MidiMetadata { TimeSig = (3, 4), HasExplicitTs = true, KeySig = (-1, 1) };
        var m34 = MedievalTheory.ExtractMeterAndKey(meta34, null, [MakeEv(0, 12, 62)], division: 480, grid: 120);
        Assert.Equal(12, m34.BarRows);
        Assert.Equal(4, m34.BeatRows);
        Assert.Equal(3, m34.NumBeats);
        Assert.True(m34.IsTriple);
        Assert.False(m34.IsCompoundDuple);
        Assert.Equal(-1, m34.KsSf);
        Assert.Equal(1, m34.KsMi);

        var meta68 = new MidiMetadata { TimeSig = (6, 8), HasExplicitTs = true, KeySig = (1, 0) };
        var m68 = MedievalTheory.ExtractMeterAndKey(meta68, null, [MakeEv(0, 12, 67)], division: 480, grid: 120);
        Assert.Equal(12, m68.BarRows);
        Assert.Equal(6, m68.BeatRows);
        Assert.Equal(2, m68.NumBeats);
        Assert.False(m68.IsTriple);
        Assert.True(m68.IsCompoundDuple);
        Assert.Equal(1, m68.KsSf);
        Assert.Equal(0, m68.KsMi);
    }

    [Fact]
    public void ExtractMeterAndKey_ScansRawMidiFile_WhenMetadataIsNull()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"cf_mt_{Guid.NewGuid():N}.mid");
        try
        {
            // Embed 3/4 TimeSig (FF 58 04 03 02 18 08) and F major / D minor KeySig (FF 59 02 FF 01)
            byte[] trk =
            [
                0x00, 0xFF, 0x58, 0x04, 0x03, 0x02, 0x18, 0x08,
                0x00, 0xFF, 0x59, 0x02, 0xFF, 0x01,
                0x00, 0x90, 62, 96,
                0x83, 0x60, 0x80, 62, 0,
                0x00, 0xFF, 0x2F, 0x00,
            ];
            File.WriteAllBytes(tmp, TestMidiBuilder.BuildSingleTrackSmf(trk));

            var info = MedievalTheory.ExtractMeterAndKey(null, tmp, [MakeEv(0, 12, 62)], division: 480, grid: 120);
            Assert.Equal(3, info.TsNum);
            Assert.Equal(4, info.TsDen);
            Assert.True(info.IsTriple);
            Assert.Equal(-1, info.KsSf);
            Assert.Equal(1, info.KsMi);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void DetectPickupRows_IdentifiesAnacrusisAndReturnsZeroWhenAligned()
    {
        // Bar length = 1920 ticks (16 rows at grid 120).
        // Case 1: first note starts at tick 1440 (3/4 through bar -> 4 pickup rows before bar 1 at row 4).
        var pickupEvs = new List<QuantizedEvent>
        {
            MakeEv(0, 4, 62, rawStk: 1440),
            MakeEv(4, 12, 69, rawStk: 1920),
            MakeEv(20, 28, 67, rawStk: 3840),
            MakeEv(36, 44, 62, rawStk: 5760),
        };
        var metaPickup = new MidiMetadata { MinTick = 1440, TimeSig = (4, 4), HasExplicitTs = true };
        int pickup = MedievalTheory.DetectPickupRows(pickupEvs, metaPickup, division: 480, grid: 120, barRows: 16, tsNum: 4, tsDen: 4, firstR0: 0);
        Assert.Equal(4, pickup);

        // Case 2: aligned at tick 0 -> 0 pickup rows
        var metaAligned = new MidiMetadata { MinTick = 0, TimeSig = (4, 4), HasExplicitTs = true };
        Assert.Equal(0, MedievalTheory.DetectPickupRows(pickupEvs, metaAligned, division: 480, grid: 120, barRows: 16, tsNum: 4, tsDen: 4, firstR0: 0));
        Assert.Equal(0, MedievalTheory.DetectPickupRows([], metaPickup, division: 480, grid: 120, barRows: 16, tsNum: 4, tsDen: 4, firstR0: 0));
    }

    [Fact]
    public void DetectMedievalMode_DistinguishesDorianPhrygianAndMixolydianWithFicta()
    {
        // D Dorian (D E F G A B C D) with una-nota-supra-la (A -> Bb -> A) ficta
        var dorianEvs = new List<QuantizedEvent>
        {
            MakeEv(0, 4, 62),  // D
            MakeEv(4, 8, 64),  // E
            MakeEv(8, 12, 65), // F
            MakeEv(12, 16, 67),// G
            MakeEv(16, 20, 69),// A
            MakeEv(20, 22, 70),// Bb (una nota supra la between A and A)
            MakeEv(22, 26, 69),// A
            MakeEv(26, 30, 71),// B natural
            MakeEv(30, 34, 72),// C
            MakeEv(34, 42, 62),// D finalis
        };
        var dorian = MedievalTheory.DetectMedievalMode(dorianEvs, dorianEvs, ksSf: 0, ksMi: 1);
        Assert.Equal(2, dorian.Finalis); // D
        Assert.Equal("dorian", dorian.ModeName);
        Assert.True(dorian.Ficta.HasBMolle);

        // E Phrygian (E F G A B C D E)
        var phrygianEvs = new List<QuantizedEvent>
        {
            MakeEv(0, 4, 64),  // E
            MakeEv(4, 8, 65),  // F (b2 characteristic of Phrygian)
            MakeEv(8, 12, 67), // G
            MakeEv(12, 16, 69),// A
            MakeEv(16, 20, 71),// B
            MakeEv(20, 24, 72),// C
            MakeEv(24, 32, 64),// E finalis
        };
        var phrygian = MedievalTheory.DetectMedievalMode(phrygianEvs, phrygianEvs);
        Assert.Equal(4, phrygian.Finalis); // E
        Assert.Equal("phrygian", phrygian.ModeName);
        Assert.True(phrygian.Ficta.HasBMolle);

        // G Mixolydian (G A B C D E F G)
        var mixoEvs = new List<QuantizedEvent>
        {
            MakeEv(0, 4, 67),  // G
            MakeEv(4, 8, 69),  // A
            MakeEv(8, 12, 71), // B
            MakeEv(12, 16, 72),// C
            MakeEv(16, 20, 74),// D
            MakeEv(20, 24, 76),// E
            MakeEv(24, 28, 77),// F natural
            MakeEv(28, 36, 67),// G finalis
        };
        var mixo = MedievalTheory.DetectMedievalMode(mixoEvs, mixoEvs, ksSf: 0, ksMi: 0);
        Assert.Equal(7, mixo.Finalis); // G
        Assert.Equal("mixolydian", mixo.ModeName);
    }

    [Fact]
    public void SelectAutoStyle_MapsProgramKeywordsMeterAndTextureToExpectedStyles()
    {
        static AccompanimentContext MakeCtx(
            List<QuantizedEvent> evs,
            string midiPath = "piece.mid",
            int num = 4,
            int den = 4,
            double bpm = 100.0) => new()
        {
            Events = evs,
            TotalRows = 32,
            Division = 480,
            Grid = 120,
            MidiPath = midiPath,
            Metadata = new MidiMetadata { TimeSig = (num, den), HasExplicitTs = true, Bpm = bpm },
            NumSids = 1,
            Force = false,
        };

        // Bagpipe -> bordun
        Assert.Equal("bordun", MedievalTheory.SelectAutoStyle(MakeCtx([MakeEv(0, 16, 62, prog: 109)])));
        // Church organ -> organum
        Assert.Equal("organum", MedievalTheory.SelectAutoStyle(MakeCtx([MakeEv(0, 16, 62, prog: 19)])));
        // Sacred filename -> organum
        Assert.Equal("organum", MedievalTheory.SelectAutoStyle(MakeCtx([MakeEv(0, 16, 62, prog: 73)], midiPath: "kyrie_eleison.mid")));
        // Compound duple 6/8 -> estampie
        Assert.Equal("estampie", MedievalTheory.SelectAutoStyle(MakeCtx([MakeEv(0, 12, 62, prog: 73)], num: 6, den: 8)));
        // Bowed monophonic -> bordun
        Assert.Equal("bordun", MedievalTheory.SelectAutoStyle(MakeCtx([MakeEv(0, 16, 62, prog: 40), MakeEv(16, 32, 64, prog: 40)])));
        // Polyphonic flute -> discantus
        Assert.Equal("discantus", MedievalTheory.SelectAutoStyle(MakeCtx([MakeEv(0, 16, 62, prog: 73), MakeEv(0, 16, 69, prog: 73)])));
        // Percussion only -> discantus fallback
        Assert.Equal("discantus", MedievalTheory.SelectAutoStyle(MakeCtx([MakeEv(0, 4, 36, prog: GmPrograms.PercTimpani)])));
    }
}
