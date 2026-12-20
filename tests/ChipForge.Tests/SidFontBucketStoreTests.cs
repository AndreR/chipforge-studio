using System;
using System.IO;
using System.Runtime.InteropServices;
using ChipForge.Core;
using ChipForge.Core.SidFont;
using Xunit;

namespace ChipForge.Tests;

public class SidFontBucketStoreTests
{
    private static unsafe NativeSidGenome MakeGenome(byte seed)
    {
        NativeSidGenome g = default;
        g.Ad = (byte)(0x10 | (seed & 0x0F));
        g.Sr = (byte)(0xA0 | ((seed + 3) & 0x0F));
        g.GateTimer = (byte)(2 + seed);
        g.FirstWave = (byte)(0x21 + seed);
        g.RoleCh = (byte)(seed % 3);
        g.HasVib = (byte)(seed % 2);
        g.VibDelay = (byte)(4 + seed);
        g.VibCmp = (byte)(8 + seed);
        g.VibShift = (byte)(1 + (seed % 4));
        g.WtLen = 3;
        g.WtLoop = 1;
        g.WtWave[0] = (byte)(0x41 + seed);
        g.WtWave[1] = 0x21;
        g.WtWave[2] = 0x11;
        g.WtNote[0] = (byte)(0x80 + seed);
        g.WtNote[1] = 0x8C;
        g.WtNote[2] = 0x80;
        g.PtInit = (ushort)(0x0400 + seed * 17);
        g.PtAttTicks = (byte)(3 + seed);
        g.PtAttDelta = (sbyte)(-2 - seed);
        g.PtLfoTicks = (byte)(6 + seed);
        g.PtLfoSpeed = (byte)(12 + seed);
        g.RingModRatio = 1.25f + seed * 0.125f;
        g.MaxGateSec = 0.75f + seed * 0.05f;
        g.DurRows = 16 + seed;
        g.PtLen = 2;
        g.PtLoop = 0;
        g.PtL[0] = (byte)(0x11 + seed);
        g.PtL[1] = 0x22;
        g.PtR[0] = (byte)(0x08 + seed);
        g.PtR[1] = 0xF8;
        g.ModRatioEnd = 2.0f + seed * 0.1f;
        g.ModSweepTicks = (byte)(5 + seed);
        return g;
    }

    private static unsafe NativeFilterSpec MakeFilter(byte seed)
    {
        NativeFilterSpec f = default;
        f.FiltEnabled = 1;
        f.FiltMode = (byte)(0x10 * (1 + (seed % 4)));
        f.FiltCutoff = (byte)(0x30 + seed * 7);
        f.FiltRes = (byte)(0x40 + (seed & 0x0F));
        f.FiltVoiceMask = (byte)(0x01 + (seed % 7));
        f.FiltEnvStart = (byte)(0x80 + seed);
        f.FiltEnvTicks = (byte)(4 + seed);
        f.FiltEnvStep = (sbyte)(2 + seed);
        f.FiltEnvDelta = (sbyte)(-3 - seed);
        f.FiltLfoTicks = (byte)(8 + seed);
        f.FiltLfoSpeed = (byte)(3 + seed);
        f.FiltStage2Delay = (byte)(5 + seed);
        f.FiltStage2Mode = 0x20;
        f.FiltStage2Cutoff = (byte)(0x60 + seed);
        f.FiltStage2ResMask = 0x52;
        f.FtLen = 2;
        f.FtLoop = 0;
        f.FtL[0] = (byte)(0x33 + seed);
        f.FtL[1] = 0x44;
        f.FtR[0] = (byte)(0x0A + seed);
        f.FtR[1] = 0xF6;
        return f;
    }

    private static unsafe void AssertGenomeEqual(NativeSidGenome expected, NativeSidGenome actual)
    {
        Assert.Equal(expected.Ad, actual.Ad);
        Assert.Equal(expected.Sr, actual.Sr);
        Assert.Equal(expected.GateTimer, actual.GateTimer);
        Assert.Equal(expected.FirstWave, actual.FirstWave);
        Assert.Equal(expected.RoleCh, actual.RoleCh);
        Assert.Equal(expected.HasVib, actual.HasVib);
        Assert.Equal(expected.VibDelay, actual.VibDelay);
        Assert.Equal(expected.VibCmp, actual.VibCmp);
        Assert.Equal(expected.VibShift, actual.VibShift);
        Assert.Equal(expected.WtLen, actual.WtLen);
        Assert.Equal(expected.WtLoop, actual.WtLoop);
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(expected.WtWave[i], actual.WtWave[i]);
            Assert.Equal(expected.WtNote[i], actual.WtNote[i]);
            Assert.Equal(expected.PtL[i], actual.PtL[i]);
            Assert.Equal(expected.PtR[i], actual.PtR[i]);
        }
        Assert.Equal(expected.PtInit, actual.PtInit);
        Assert.Equal(expected.PtAttTicks, actual.PtAttTicks);
        Assert.Equal(expected.PtAttDelta, actual.PtAttDelta);
        Assert.Equal(expected.PtLfoTicks, actual.PtLfoTicks);
        Assert.Equal(expected.PtLfoSpeed, actual.PtLfoSpeed);
        Assert.Equal(expected.RingModRatio, actual.RingModRatio);
        Assert.Equal(expected.MaxGateSec, actual.MaxGateSec);
        Assert.Equal(expected.DurRows, actual.DurRows);
        Assert.Equal(expected.PtLen, actual.PtLen);
        Assert.Equal(expected.PtLoop, actual.PtLoop);
        Assert.Equal(expected.ModRatioEnd, actual.ModRatioEnd);
        Assert.Equal(expected.ModSweepTicks, actual.ModSweepTicks);

        var expBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref expected, 1));
        var actBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref actual, 1));
        Assert.True(expBytes.SequenceEqual(actBytes), "NativeSidGenome byte payload mismatch after roundtrip.");
    }

    private static unsafe void AssertFilterEqual(NativeFilterSpec expected, NativeFilterSpec actual)
    {
        Assert.Equal(expected.FiltEnabled, actual.FiltEnabled);
        Assert.Equal(expected.FiltMode, actual.FiltMode);
        Assert.Equal(expected.FiltCutoff, actual.FiltCutoff);
        Assert.Equal(expected.FiltRes, actual.FiltRes);
        Assert.Equal(expected.FiltVoiceMask, actual.FiltVoiceMask);
        Assert.Equal(expected.FiltEnvStart, actual.FiltEnvStart);
        Assert.Equal(expected.FiltEnvTicks, actual.FiltEnvTicks);
        Assert.Equal(expected.FiltEnvStep, actual.FiltEnvStep);
        Assert.Equal(expected.FiltEnvDelta, actual.FiltEnvDelta);
        Assert.Equal(expected.FiltLfoTicks, actual.FiltLfoTicks);
        Assert.Equal(expected.FiltLfoSpeed, actual.FiltLfoSpeed);
        Assert.Equal(expected.FiltStage2Delay, actual.FiltStage2Delay);
        Assert.Equal(expected.FiltStage2Mode, actual.FiltStage2Mode);
        Assert.Equal(expected.FiltStage2Cutoff, actual.FiltStage2Cutoff);
        Assert.Equal(expected.FiltStage2ResMask, actual.FiltStage2ResMask);
        Assert.Equal(expected.FtLen, actual.FtLen);
        Assert.Equal(expected.FtLoop, actual.FtLoop);
        for (int i = 0; i < 16; i++)
        {
            Assert.Equal(expected.FtL[i], actual.FtL[i]);
            Assert.Equal(expected.FtR[i], actual.FtR[i]);
        }

        var expBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref expected, 1));
        var actBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref actual, 1));
        Assert.True(expBytes.SequenceEqual(actBytes), "NativeFilterSpec byte payload mismatch after roundtrip.");
    }

    [Fact]
    public void BucketStore_SortsHits_CompactsConsumedTo8Bytes_AndPersists()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_bucket_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sidfontPath = Path.Combine(tmpDir, "test.sidfont");
            var store = new SidFontBucketStore(sidfontPath, bucketCapacity: 4, fullThreshold: 2);

            var expectedGenomes = new NativeSidGenome[6];
            var expectedFilters = new NativeFilterSpec[6];
            for (int i = 0; i < 6; i++)
            {
                expectedGenomes[i] = MakeGenome((byte)(i + 1));
                expectedFilters[i] = MakeFilter((byte)(i + 1));
                var hit = new NativeDsp.NativeDiscoverHit
                {
                    TargetIdx = 0,
                    Score = 5.0f - i * 0.5f,
                    PatchHash = 0x1000UL + (ulong)i,
                    IsRingModOrSync = (byte)(i % 2),
                    Genome = expectedGenomes[i],
                    Filter = expectedFilters[i],
                };
                store.TryAddHit("gm:016|mid|long|mid|retrigger", in hit);
            }

            var stats1 = store.GetStats(1);
            Assert.Equal(1, stats1.BucketsWithAny);
            Assert.Equal(1, stats1.BucketsFull);
            Assert.Equal(4, stats1.TotalActiveHits);

            var top = store.GetUnconsumedSeeds("gm:016|mid|long|mid|retrigger", 2);
            Assert.Equal(2, top.Count);
            Assert.True(top[0].Score < top[1].Score);

            // Mark first seed consumed with compaction -> payload removed, 8-byte hash kept
            store.MarkConsumed("gm:016|mid|long|mid|retrigger", top[0].PatchHash, compactConsumed: true);
            store.Save();

            var reloaded = SidFontBucketStore.LoadOrCreate(sidfontPath, bucketCapacity: 4, fullThreshold: 2);
            Assert.True(reloaded.IsConsumed("gm:016|mid|long|mid|retrigger", top[0].PatchHash));
            Assert.True(reloaded.IsConsumed("gm:016|mid/long/mid/retrigger", top[0].PatchHash));
            Assert.False(reloaded.IsConsumed("gm:017|mid/long/mid/retrigger", top[0].PatchHash));
            Assert.True(reloaded.IsConsumed(top[0].PatchHash));
            var stats2 = reloaded.GetStats(1);
            Assert.Equal(3, stats2.TotalActiveHits);
            Assert.Equal(1, stats2.ConsumedHashCount);

            // Re-adding consumed hash must be rejected
            var dupHit = new NativeDsp.NativeDiscoverHit
            {
                TargetIdx = 0,
                Score = 0.1f,
                PatchHash = top[0].PatchHash,
            };
            Assert.False(reloaded.TryAddHit("gm:016|mid|long|mid|retrigger", in dupHit));
            // Canonical key lookup must match pipe-delimited cell key gm:016|mid|long|mid|retrigger
            Assert.Equal(3.0f, reloaded.GetBestUnconsumedScore("gm:016|mid/long/mid/retrigger"));
            Assert.Equal(3, reloaded.GetTopSeeds("gm:016|mid/long/mid/retrigger", 10).Count);

            // Byte-for-byte & field-by-field payload roundtrip on surviving unconsumed seeds (i = 4, 3, 2)
            var surviving = reloaded.GetUnconsumedSeeds("gm:016|mid/long/mid/retrigger", 10);
            Assert.Equal(3, surviving.Count);
            int[] expectedIndices = [4, 3, 2];
            for (int k = 0; k < expectedIndices.Length; k++)
            {
                int srcIdx = expectedIndices[k];
                Assert.Equal(0x1000UL + (ulong)srcIdx, surviving[k].PatchHash);
                Assert.Equal(5.0f - srcIdx * 0.5f, surviving[k].Score, 4);
                AssertGenomeEqual(expectedGenomes[srcIdx], surviving[k].Genome);
                AssertFilterEqual(expectedFilters[srcIdx], surviving[k].Filter);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void BucketStore_MultiVoice2v3v_PersistsAndNormalizesKeys()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_bucket_mv_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sidfontPath = Path.Combine(tmpDir, "mv.sidfont");
            var store = new SidFontBucketStore(sidfontPath, bucketCapacity: 8, fullThreshold: 8);

            var g2_1 = MakeGenome(11);
            var f2_1 = MakeFilter(11);
            var g2_2 = MakeGenome(12);
            var f2_2 = MakeFilter(12);
            var hit2 = new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 2,
                Vol2 = 12,
                Score = 0.85f,
                ComboHash = 0x2222_0001UL,
                G1 = g2_1,
                F1 = f2_1,
                G2 = g2_2,
                F2 = f2_2,
            };

            var g3_1 = MakeGenome(21);
            var f3_1 = MakeFilter(21);
            var g3_2 = MakeGenome(22);
            var f3_2 = MakeFilter(22);
            var g3_3 = MakeGenome(23);
            var f3_3 = MakeFilter(23);
            var hit3 = new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 3,
                Vol2 = 11,
                Vol3 = 9,
                Score = 0.55f,
                ComboHash = 0x3333_0001UL,
                G1 = g3_1,
                F1 = f3_1,
                G2 = g3_2,
                F2 = f3_2,
                G3 = g3_3,
                F3 = f3_3,
            };

            Assert.True(store.TryAddMultiHit("gm:000|low/short/mid/retrigger", in hit2));
            Assert.True(store.TryAddMultiHit("gm:000|low|short|mid|retrigger", in hit3));
            store.Save();

            var reloaded = SidFontBucketStore.LoadOrCreate(sidfontPath, bucketCapacity: 8, fullThreshold: 8);
            var stats = reloaded.GetStats(1);
            Assert.Equal(1, stats.Multi2vHits);
            Assert.Equal(1, stats.Multi3vHits);

            // Multi-only (_multiBuckets) cell must still report best score for BucketDrainOnly
            Assert.Equal(0.55f, reloaded.GetBestUnconsumedScore("gm:000|low/short/mid/retrigger"));

            var multi = reloaded.GetTopMultiSeeds("gm:000|low/short/mid/retrigger");
            Assert.Equal(2, multi.Count);
            Assert.Equal((byte)2, multi[0].Voices);
            Assert.Equal((byte)12, multi[0].Vol2);
            AssertGenomeEqual(g2_1, multi[0].G1);
            AssertFilterEqual(f2_1, multi[0].F1);
            AssertGenomeEqual(g2_2, multi[0].G2);
            AssertFilterEqual(f2_2, multi[0].F2);

            Assert.Equal((byte)3, multi[1].Voices);
            Assert.Equal((byte)11, multi[1].Vol2);
            Assert.Equal((byte)9, multi[1].Vol3);
            AssertGenomeEqual(g3_1, multi[1].G1);
            AssertFilterEqual(f3_1, multi[1].F1);
            AssertGenomeEqual(g3_2, multi[1].G2);
            AssertFilterEqual(f3_2, multi[1].F2);
            AssertGenomeEqual(g3_3, multi[1].G3);
            AssertFilterEqual(f3_3, multi[1].F3);

            Assert.Equal(1, stats.BucketsWithAny);
            Assert.True(reloaded.HasAnyBuckets);

            var summaries = reloaded.GetInstrumentSummaries();
            Assert.Single(summaries);
            Assert.Equal("gm:000", summaries[0].EntryId);
            Assert.Equal(1, summaries[0].BucketCount);
            Assert.Equal(1, summaries[0].Multi2vSeeds);
            Assert.Equal(1, summaries[0].Multi3vSeeds);
            Assert.Equal(0.55f, summaries[0].BestScore, 4);

            var detail = reloaded.GetInstrumentDetail("gm:000");
            Assert.Equal("gm:000", detail.EntryId);
            Assert.Equal(1, detail.TotalBuckets);
            Assert.Equal(1, detail.Multi2vSeeds);
            Assert.Equal(1, detail.Multi3vSeeds);
            Assert.Equal(0.55f, detail.BestScore, 4);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void BucketStore_GetBestUnconsumedScore_ConsidersMultiBucketsAlongside1v()
    {
        var store = new SidFontBucketStore("", bucketCapacity: 4, fullThreshold: 2);
        const string multiOnlyKey = "gm:004|mid/short/mid/retrigger";
        const string mixedKey = "gm:005|mid/short/mid/retrigger";
        const string consumed1vPlusMultiKey = "gm:006|mid/short/mid/retrigger";

        // 1. Pure multi-only cell
        Assert.Null(store.GetBestUnconsumedScore(multiOnlyKey));
        Assert.True(store.TryAddMultiHit(multiOnlyKey, new NativeDsp.NativeDiscoverMultiHit
        {
            Voices = 2,
            Vol2 = 12,
            Score = 0.72f,
            ComboHash = 0x101UL,
        }));
        Assert.Equal(0.72f, store.GetBestUnconsumedScore(multiOnlyKey));

        // 2. Mixed 1V + multi cell: lower (better) score wins regardless of whether it's 1V or multi
        Assert.True(store.TryAddHit(mixedKey, new NativeDsp.NativeDiscoverHit
        {
            Score = 0.90f,
            PatchHash = 0x201UL,
        }));
        Assert.Equal(0.90f, store.GetBestUnconsumedScore(mixedKey));
        Assert.True(store.TryAddMultiHit(mixedKey, new NativeDsp.NativeDiscoverMultiHit
        {
            Voices = 3,
            Vol2 = 10,
            Vol3 = 8,
            Score = 0.42f,
            ComboHash = 0x202UL,
        }));
        Assert.Equal(0.42f, store.GetBestUnconsumedScore(mixedKey));
        Assert.True(store.TryAddHit(mixedKey, new NativeDsp.NativeDiscoverHit
        {
            Score = 0.25f,
            PatchHash = 0x203UL,
        }));
        Assert.Equal(0.25f, store.GetBestUnconsumedScore(mixedKey));

        // 3. 1V consumed (no active 1V left), multi still present -> falls back to multi score
        Assert.True(store.TryAddHit(consumed1vPlusMultiKey, new NativeDsp.NativeDiscoverHit
        {
            Score = 0.15f,
            PatchHash = 0x301UL,
        }));
        Assert.True(store.TryAddMultiHit(consumed1vPlusMultiKey, new NativeDsp.NativeDiscoverMultiHit
        {
            Voices = 2,
            Vol2 = 11,
            Score = 0.65f,
            ComboHash = 0x302UL,
        }));
        Assert.Equal(0.15f, store.GetBestUnconsumedScore(consumed1vPlusMultiKey));
        store.MarkConsumed(consumed1vPlusMultiKey, 0x301UL, compactConsumed: false);
        Assert.Equal(0.65f, store.GetBestUnconsumedScore(consumed1vPlusMultiKey));
    }

    [Fact]
    public void BucketStore_PerBucketConsumedIsolation_DirtyFlag_AndEmptyListCleanup()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_bucket_iso_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sidfontPath = Path.Combine(tmpDir, "iso.sidfont");
            var store = new SidFontBucketStore(sidfontPath, bucketCapacity: 4, fullThreshold: 2);

            const string bucketA = "gm:010|mid/short/mid/retrigger";
            const string bucketB = "gm:020|mid/short/mid/retrigger";
            const ulong sharedHash = 0xCAFE_BEEF_0001UL;

            Assert.True(store.TryAddHit(bucketA, new NativeDsp.NativeDiscoverHit
            {
                Score = 1.2f,
                PatchHash = sharedHash,
            }));
            Assert.True(store.TryAddHit(bucketB, new NativeDsp.NativeDiscoverHit
            {
                Score = 1.5f,
                PatchHash = sharedHash,
            }));
            Assert.True(store.HasAnyBuckets);

            // Consume sharedHash in bucketA only -> bucketA is compacted and empty list removed, bucketB stays intact
            store.MarkConsumed(bucketA, sharedHash, compactConsumed: true);

            Assert.True(store.IsConsumed(bucketA, sharedHash));
            Assert.False(store.IsConsumed(bucketB, sharedHash));
            Assert.Null(store.GetBestUnconsumedScore(bucketA));
            Assert.Equal(1.5f, store.GetBestUnconsumedScore(bucketB));
            Assert.Single(store.GetUnconsumedSeeds(bucketB, 4));

            // Empty list in bucketA should have been removed from _buckets
            var statsAfterA = store.GetStats(0);
            Assert.Equal(1, statsAfterA.TotalTargetBuckets);
            Assert.Equal(1, statsAfterA.BucketsWithAny);
            Assert.True(store.HasAnyBuckets);

            // Re-adding sharedHash to bucketA is blocked, while adding a new hit to bucketB works
            Assert.False(store.TryAddHit(bucketA, new NativeDsp.NativeDiscoverHit { Score = 0.1f, PatchHash = sharedHash }));

            store.SaveIfDirty();

            // Mark consumed on a bucket key not in _buckets -> must still set _dirty=true and persist via SaveIfDirty
            const string bucketC = "gm:030|low/long/mid/retrigger";
            const ulong cOnlyHash = 0xDEAD_C0DE_0002UL;
            store.MarkConsumed(bucketC, cOnlyHash, compactConsumed: true);
            store.SaveIfDirty();

            // Consume bucketB -> store has no active buckets remaining
            store.MarkConsumed(bucketB, sharedHash, compactConsumed: true);
            Assert.False(store.HasAnyBuckets);
            Assert.Equal(0, store.GetStats(0).TotalTargetBuckets);
            store.SaveIfDirty();

            var reloaded = SidFontBucketStore.LoadOrCreate(sidfontPath, bucketCapacity: 4, fullThreshold: 2);
            Assert.True(reloaded.IsConsumed(bucketA, sharedHash));
            Assert.True(reloaded.IsConsumed(bucketB, sharedHash));
            Assert.True(reloaded.IsConsumed(bucketC, cOnlyHash));
            Assert.False(reloaded.HasAnyBuckets);

            // Locked NextSeedOffset / GetAndAdvanceSeedOffset
            Assert.Equal(0UL, reloaded.GetAndAdvanceSeedOffset(100UL));
            Assert.Equal(100UL, reloaded.NextSeedOffset);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void BucketStore_TryLoad_CorruptedOrTruncatedFiles_ReturnFalseWithoutClobberingState()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_bucket_corrupt_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // First produce a valid v3 file using a temporary store
            string seedPath = Path.Combine(tmpDir, "valid_src.sidfont");
            var validSrc = new SidFontBucketStore(seedPath, bucketCapacity: 4, fullThreshold: 2);
            validSrc.TryAddHit("gm:001|mid/short/mid/retrigger", new NativeDsp.NativeDiscoverHit { Score = 0.5f, PatchHash = 0x1111UL });
            validSrc.TryAddMultiHit("gm:001|mid/short/mid/retrigger", new NativeDsp.NativeDiscoverMultiHit { Voices = 3, Vol2 = 10, Vol3 = 8, Score = 0.4f, ComboHash = 0x2222UL });
            validSrc.MarkConsumed("gm:002|mid/short/mid/retrigger", 0x3333UL);
            validSrc.NextSeedOffset = 777UL;
            validSrc.Save();
            byte[] validBytes = File.ReadAllBytes(validSrc.FilePath);

            // Prepare a target store with pre-existing state that must NOT be clobbered on failed TryLoad
            string targetSidfont = Path.Combine(tmpDir, "target.sidfont");
            var store = new SidFontBucketStore(targetSidfont, bucketCapacity: 4, fullThreshold: 2);
            store.NextSeedOffset = 999UL;
            store.TryAddHit("gm:050|mid/short/mid/retrigger", new NativeDsp.NativeDiscoverHit { Score = 2.0f, PatchHash = 0x9999UL });
            store.MarkConsumed("gm:051|mid/short/mid/retrigger", 0x8888UL);
            store.TryAddMultiHit("gm:050|mid/short/mid/retrigger", new NativeDsp.NativeDiscoverMultiHit { Voices = 2, Vol2 = 12, Score = 1.1f, ComboHash = 0x7777UL });

            void AssertTryLoadFailsAtomically(byte[] corruptBytes)
            {
                File.WriteAllBytes(store.FilePath, corruptBytes);
                Assert.False(store.TryLoad());
                Assert.Equal(999UL, store.NextSeedOffset);
                Assert.Equal(1.1f, store.GetBestUnconsumedScore("gm:050|mid/short/mid/retrigger"));
                Assert.Equal(2.0f, Assert.Single(store.GetUnconsumedSeeds("gm:050|mid/short/mid/retrigger")).Score);
                Assert.True(store.IsConsumed("gm:051|mid/short/mid/retrigger", 0x8888UL));
                Assert.Single(store.GetTopMultiSeeds("gm:050|mid/short/mid/retrigger"));
            }

            // 1. Truncated in the middle
            AssertTryLoadFailsAtomically(validBytes[..(validBytes.Length / 2)]);

            // 2. Trailing garbage appended
            byte[] withTrailing = new byte[validBytes.Length + 4];
            Array.Copy(validBytes, withTrailing, validBytes.Length);
            AssertTryLoadFailsAtomically(withTrailing);

            // 3. Unsupported versions (including legacy v1/v2) rejected
            byte[] badVersion = (byte[])validBytes.Clone();
            BitConverter.TryWriteBytes(badVersion.AsSpan(4, 4), 99u);
            AssertTryLoadFailsAtomically(badVersion);

            byte[] v2Rejected = (byte[])validBytes.Clone();
            BitConverter.TryWriteBytes(v2Rejected.AsSpan(4, 4), 2u);
            AssertTryLoadFailsAtomically(v2Rejected);

            byte[] v1Rejected = (byte[])validBytes.Clone();
            BitConverter.TryWriteBytes(v1Rejected.AsSpan(4, 4), 1u);
            AssertTryLoadFailsAtomically(v1Rejected);

            // 4. Huge consumedBucketCount (OOM guard)
            byte[] hugeCount = (byte[])validBytes.Clone();
            BitConverter.TryWriteBytes(hugeCount.AsSpan(16, 4), 1_000_001);
            AssertTryLoadFailsAtomically(hugeCount);

            // 5. Invalid 3V entry with empty G3Bytes/F3Bytes
            string bad3vPath = Path.Combine(tmpDir, "bad3v.sidfont");
            string bad3vBucketFile = SidFontBucketStore.GetDefaultBucketPath(bad3vPath);
            using (var fs = new FileStream(bad3vBucketFile, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(0x4B424643u); // Magic
                bw.Write(5u);          // FormatVersion
                bw.Write(0UL);         // NextSeedOffset
                bw.Write(0);           // consumedBucketCount
                bw.Write(0);           // bucketCount
                bw.Write(1);           // multiCount
                bw.Write("gm:001|mid/short/mid/retrigger");
                bw.Write(1);           // mEntries
                bw.Write((byte)3);     // Voices = 3
                bw.Write((byte)10);    // Vol2
                bw.Write((byte)8);     // Vol3
                bw.Write(0.5f);        // Score
                bw.Write(0x4444UL);    // ComboHash
                bw.Write(Marshal.SizeOf<NativeSidGenome>());
                bw.Write(new byte[Marshal.SizeOf<NativeSidGenome>()]);
                bw.Write(Marshal.SizeOf<NativeFilterSpec>());
                bw.Write(new byte[Marshal.SizeOf<NativeFilterSpec>()]);
                bw.Write(Marshal.SizeOf<NativeSidGenome>());
                bw.Write(new byte[Marshal.SizeOf<NativeSidGenome>()]);
                bw.Write(Marshal.SizeOf<NativeFilterSpec>());
                bw.Write(new byte[Marshal.SizeOf<NativeFilterSpec>()]);
                bw.Write(0);           // empty G3Bytes -> invalid for 3V!
                bw.Write(0);           // empty F3Bytes -> invalid for 3V!
            }
            AssertTryLoadFailsAtomically(File.ReadAllBytes(bad3vBucketFile));
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void BucketStore_TryLoad_KeyCollision_DeduplicatesLowestScoreBeforeTruncating()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_bucket_collision_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sidfontPath = Path.Combine(tmpDir, "collision.sidfont");
            var store = new SidFontBucketStore(sidfontPath, bucketCapacity: 4, fullThreshold: 4);

            int gSize = Marshal.SizeOf<NativeSidGenome>();
            int fSize = Marshal.SizeOf<NativeFilterSpec>();

            void WriteEntry(BinaryWriter bw, float score, ulong hash)
            {
                bw.Write(score);
                bw.Write(hash);
                bw.Write(false); // IsRingModOrSync
                bw.Write(false); // Consumed
                bw.Write(float.NaN); // TrueLoss
                bw.Write(gSize);
                bw.Write(new byte[gSize]);
                bw.Write(fSize);
                bw.Write(new byte[fSize]);
            }

            using (var fs = new FileStream(store.FilePath, FileMode.Create, FileAccess.Write))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(0x4B424643u); // Magic
                bw.Write(5u);          // FormatVersion
                bw.Write(42UL);        // NextSeedOffset

                // Two colliding consumed keys -> merged
                bw.Write(2);
                bw.Write("gm:016|mid|long|mid|retrigger");
                bw.Write(1);
                bw.Write(0xFF01UL);
                bw.Write("gm:016|mid/long/mid/retrigger");
                bw.Write(1);
                bw.Write(0xFF02UL);

                // Two colliding bucket keys with duplicate PatchHash 0xAA (scores 3.0f vs 0.25f) and 5 unique hashes total
                bw.Write(2);
                bw.Write("gm:016|mid|long|mid|retrigger");
                bw.Write(3);
                WriteEntry(bw, 3.0f, 0xAAUL);
                WriteEntry(bw, 1.0f, 0xBBUL);
                WriteEntry(bw, 5.0f, 0xEEUL);

                bw.Write("gm:016|mid/long/mid/retrigger");
                bw.Write(3);
                WriteEntry(bw, 0.25f, 0xAAUL); // Lower score for duplicate 0xAA -> must win!
                WriteEntry(bw, 2.0f, 0xCCUL);
                WriteEntry(bw, 4.0f, 0xDDUL);

                bw.Write(0); // multiCount
                bw.Write(0); // consumedMultiBucketCount
                bw.Write(0); // elitesCount
            }

            Assert.True(store.TryLoad());
            Assert.Equal(42UL, store.NextSeedOffset);
            Assert.True(store.IsConsumed("gm:016|mid/long/mid/retrigger", 0xFF01UL));
            Assert.True(store.IsConsumed("gm:016|mid/long/mid/retrigger", 0xFF02UL));

            var seeds = store.GetUnconsumedSeeds("gm:016|mid/long/mid/retrigger", 10);
            Assert.Equal(4, seeds.Count); // Truncated to BucketCapacity=4 AFTER deduplicating 0xAA
            Assert.Equal(0xAAUL, seeds[0].PatchHash);
            Assert.Equal(0.25f, seeds[0].Score, 4);
            Assert.Equal(0xBBUL, seeds[1].PatchHash);
            Assert.Equal(0xCCUL, seeds[2].PatchHash);
            Assert.Equal(0xDDUL, seeds[3].PatchHash);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void BucketStore_MultiBuckets_ConsumedTracking_AndFormatV3Roundtrip()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "chipforge_bucket_multi_consumed_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string sidfontPath = Path.Combine(tmpDir, "multi_consumed.sidfont");
            var store = new SidFontBucketStore(sidfontPath, bucketCapacity: 8, fullThreshold: 4);

            const string bucketA = "gm:010|mid/short/mid/retrigger";
            const string bucketB = "gm:020|mid/short/mid/retrigger";
            const ulong sharedMultiHash = 0xDEAD_BEEF_2001UL;
            const ulong secondMultiHash = 0xDEAD_BEEF_2002UL;
            const ulong threeVoiceHash = 0xDEAD_BEEF_3001UL;

            Assert.True(store.TryAddMultiHit(bucketA, new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 2,
                Vol2 = 12,
                Score = 0.40f,
                ComboHash = sharedMultiHash,
                G1 = MakeGenome(1),
                F1 = MakeFilter(1),
                G2 = MakeGenome(2),
                F2 = MakeFilter(2),
            }));
            Assert.True(store.TryAddMultiHit(bucketA, new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 2,
                Vol2 = 10,
                Score = 0.80f,
                ComboHash = secondMultiHash,
                G1 = MakeGenome(3),
                F1 = MakeFilter(3),
                G2 = MakeGenome(4),
                F2 = MakeFilter(4),
            }));
            Assert.True(store.TryAddMultiHit(bucketA, new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 3,
                Vol2 = 11,
                Vol3 = 9,
                Score = 0.55f,
                ComboHash = threeVoiceHash,
                G1 = MakeGenome(5),
                F1 = MakeFilter(5),
                G2 = MakeGenome(6),
                F2 = MakeFilter(6),
                G3 = MakeGenome(7),
                F3 = MakeFilter(7),
            }));
            Assert.True(store.TryAddMultiHit(bucketB, new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 2,
                Vol2 = 12,
                Score = 0.95f,
                ComboHash = sharedMultiHash,
                G1 = MakeGenome(8),
                F1 = MakeFilter(8),
                G2 = MakeGenome(9),
                F2 = MakeFilter(9),
            }));

            Assert.Equal(0.40f, store.GetBestUnconsumedScore(bucketA));
            Assert.Equal(3, store.GetTopMultiSeeds(bucketA).Count);

            // Consume best 2V multi-seed in bucketA (compactConsumed: true) -> excluded from score & GetTopMultiSeeds, bucketB untouched
            store.MarkMultiConsumed("gm:010|mid|short|mid|retrigger", sharedMultiHash, compactConsumed: true);

            Assert.True(store.IsMultiConsumed(bucketA, sharedMultiHash));
            Assert.False(store.IsMultiConsumed(bucketB, sharedMultiHash));
            Assert.Equal(0.55f, store.GetBestUnconsumedScore(bucketA));
            var remainingA = store.GetTopMultiSeeds(bucketA);
            Assert.Equal(2, remainingA.Count);
            Assert.DoesNotContain(remainingA, m => m.ComboHash == sharedMultiHash);

            // Re-adding consumed multi-seed to bucketA must be rejected
            Assert.False(store.TryAddMultiHit(bucketA, new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 2,
                Vol2 = 12,
                Score = 0.10f,
                ComboHash = sharedMultiHash,
            }));

            // Consume 3V non-compacted -> still excluded from GetBestUnconsumedScore & GetTopMultiSeeds
            store.MarkMultiConsumed(bucketA, threeVoiceHash, compactConsumed: false);
            Assert.Equal(0.80f, store.GetBestUnconsumedScore(bucketA));
            var after3vA = store.GetTopMultiSeeds(bucketA);
            Assert.Single(after3vA);
            Assert.Equal(secondMultiHash, after3vA[0].ComboHash);

            // Save v3 and reload -> consumed multi hashes + remaining unconsumed multi seeds survive roundtrip
            store.SaveIfDirty();
            var reloaded = SidFontBucketStore.LoadOrCreate(sidfontPath, bucketCapacity: 8, fullThreshold: 4);
            Assert.True(reloaded.IsMultiConsumed(bucketA, sharedMultiHash));
            Assert.True(reloaded.IsMultiConsumed(bucketA, threeVoiceHash));
            Assert.False(reloaded.IsMultiConsumed(bucketB, sharedMultiHash));
            Assert.Equal(0.80f, reloaded.GetBestUnconsumedScore(bucketA));
            Assert.Equal(0.95f, reloaded.GetBestUnconsumedScore(bucketB));
            Assert.Single(reloaded.GetTopMultiSeeds(bucketA));
            Assert.Single(reloaded.GetTopMultiSeeds(bucketB));
            Assert.False(reloaded.TryAddMultiHit(bucketA, new NativeDsp.NativeDiscoverMultiHit
            {
                Voices = 3,
                Vol2 = 11,
                Vol3 = 9,
                Score = 0.05f,
                ComboHash = threeVoiceHash,
            }));

            // Drain remaining seeds -> HasAnyBuckets becomes false and GetBestUnconsumedScore returns null
            reloaded.MarkMultiConsumed(bucketA, secondMultiHash, compactConsumed: true);
            reloaded.MarkMultiConsumed(bucketB, sharedMultiHash, compactConsumed: true);
            Assert.Null(reloaded.GetBestUnconsumedScore(bucketA));
            Assert.Null(reloaded.GetBestUnconsumedScore(bucketB));
            Assert.False(reloaded.HasAnyBuckets);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void BucketDrainOnly_OverridesResumeSkip_WhilePreservingNormalResumeAndPercussiveAliases()
    {
        // Normal Build+Resume (without BucketDrainOnly) skips existing cells
        Assert.True(SidFontBuilderService.ShouldSkipExistingCellForMode(
            hasZeroTier: false, autoTrainer: false, hasInheritedTier: false,
            oldBest: 1.5f, improveAbove: 0.5f, deviationFiltered: false, cellDeviation: 0f, deviationMin: 0f,
            improve: false, resume: true, bucketDrainOnly: false, maxRestarts: 0, totalRestarts: 4));

        // Build+Resume WITH BucketDrainOnly lets existing cells flow into the .sidseeds filter
        Assert.False(SidFontBuilderService.ShouldSkipExistingCellForMode(
            hasZeroTier: false, autoTrainer: false, hasInheritedTier: false,
            oldBest: 1.5f, improveAbove: 0.5f, deviationFiltered: false, cellDeviation: 0f, deviationMin: 0f,
            improve: false, resume: true, bucketDrainOnly: true, maxRestarts: 0, totalRestarts: 4));

        // Non-percussive alias retries under Build+Resume+BucketDrainOnly, percussive_decay stays aliased
        Assert.True(SidFontBuilderService.ShouldRetryExistingAliasForMode(
            deviationFiltered: false, cellDeviation: 0f, deviationMin: 0f, autoTrainer: false,
            percussive: false, isAutoFillAlias: false, improve: false, resume: true, bucketDrainOnly: true,
            evalLoss: 1.2f, improveAbove: 0.5f, maxRestarts: 0, totalRestarts: 0));
        Assert.False(SidFontBuilderService.ShouldRetryExistingAliasForMode(
            deviationFiltered: false, cellDeviation: 0f, deviationMin: 0f, autoTrainer: false,
            percussive: true, isAutoFillAlias: false, improve: false, resume: true, bucketDrainOnly: true,
            evalLoss: 1.2f, improveAbove: 0.5f, maxRestarts: 0, totalRestarts: 0));

        // AutoTrainer drum deviation filter remains preserved
        Assert.True(SidFontBuilderService.ShouldSkipExistingCellForMode(
            hasZeroTier: false, autoTrainer: true, hasInheritedTier: false,
            oldBest: 2.0f, improveAbove: 0.5f, deviationFiltered: true, cellDeviation: 2.0f, deviationMin: 2.5f,
            improve: true, resume: false, bucketDrainOnly: false, maxRestarts: 0, totalRestarts: 1));
    }
}
