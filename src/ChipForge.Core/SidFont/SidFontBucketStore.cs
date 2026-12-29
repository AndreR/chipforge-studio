using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace ChipForge.Core.SidFont;

public sealed record DiscoverBucketEntry(
    float Score,
    ulong PatchHash,
    bool IsRingModOrSync,
    byte[] GenomeBytes,
    byte[] FilterBytes,
    bool Consumed = false,
    float TrueLoss = float.NaN)
{
    /// <summary>True when the real multi-pitch loss has been measured (otherwise only the coarse Discover proxy <see cref="Score"/> exists).</summary>
    public bool IsEvaluated => float.IsFinite(TrueLoss);

    /// <summary>Real loss when known, else the proxy score.</summary>
    public float EffectiveScore => IsEvaluated ? TrueLoss : Score;
}

public sealed record DiscoverMultiBucketEntry(
    byte Voices,
    byte Vol2,
    byte Vol3,
    float Score,
    ulong ComboHash,
    byte[] G1Bytes,
    byte[] F1Bytes,
    byte[] G2Bytes,
    byte[] F2Bytes,
    byte[] G3Bytes,
    byte[] F3Bytes,
    bool Consumed = false);

public sealed record DiscoverBucketStats(
    int TotalTargetBuckets,
    int BucketsWithAny,
    int BucketsFull,
    int TotalActiveHits,
    int ConsumedHashCount,
    long FileBytes,
    int Multi2vHits = 0,
    int Multi3vHits = 0);

public sealed record DiscoverInstrumentBucketSummary(
    string EntryId,
    int BucketCount,
    int FullBuckets,
    int ActiveSeeds,
    float BestScore,
    int RingModSeeds,
    int Multi2vSeeds = 0,
    int Multi3vSeeds = 0);

public sealed record DiscoverBucketCellDetail(
    string BucketKey,
    string CellLabel,
    int ActiveCount,
    float BestScore,
    float WorstScore,
    int RingModCount);

public sealed record DiscoverBucketSeedDetail(
    int Rank,
    string CellLabel,
    float Score,
    string WaveText,
    string AdsrText,
    string FilterText,
    string RingModText,
    string HashHex);

public sealed record DiscoverInstrumentDetail(
    string EntryId,
    int TotalBuckets,
    int FullBuckets,
    int TotalSeeds,
    int RingModSeeds,
    float BestScore,
    float MedianScore,
    IReadOnlyList<DiscoverBucketCellDetail> Cells,
    IReadOnlyList<DiscoverBucketSeedDetail> TopSeeds,
    int Multi2vSeeds = 0,
    int Multi3vSeeds = 0);

/// <summary>
/// Persistent, space-saving reverse-discovery bucket store (&lt;pack&gt;.buckets.bin).
/// Active seeds store full NativeSidGenome + NativeFilterSpec bytes; once tried by forward search,
/// entries are compacted to 8-byte ulong PatchHashes in ConsumedHashes (~95% space savings) so
/// neither forward search nor future discover passes re-test the same patch.
/// </summary>
public sealed class SidFontBucketStore
{
    private const uint Magic = 0x4B424643; // "CFBK"
    private const uint FormatVersion = 5;
    private const int MaxElitesPerBucket = 8;
    private const int MaxRecordCount = 1_000_000;
    private const int MaxPayloadBytes = 1_000_000;

    private readonly object _lock = new();
    private readonly Dictionary<string, HashSet<ulong>> _consumedByBucket = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<ulong>> _consumedMultiByBucket = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DiscoverBucketEntry>> _buckets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DiscoverMultiBucketEntry>> _multiBuckets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<DiscoverBucketEntry>> _elites = new(StringComparer.Ordinal);
    private ulong _nextSeedOffset;
    private bool _dirty;

    public static string FormatBucketKey(string entryId, string cellKey)
        => NormalizeBucketKey($"{entryId}|{cellKey}");

    public static string NormalizeBucketKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return key;
        int sep = key.IndexOf('|');
        if (sep <= 0)
            return key;
        string rest = key[(sep + 1)..];
        if (rest.IndexOf('|') < 0)
            return key;
        return $"{key[..sep]}|{rest.Replace('|', '/')}";
    }

    public string FilePath { get; }
    public int BucketCapacity { get; }
    public int FullThreshold { get; }

    public ulong NextSeedOffset
    {
        get { lock (_lock) return _nextSeedOffset; }
        set { lock (_lock) _nextSeedOffset = value; }
    }

    public ulong GetAndAdvanceSeedOffset(ulong delta)
    {
        lock (_lock)
        {
            ulong current = _nextSeedOffset;
            _nextSeedOffset = current + delta;
            return current;
        }
    }

    public bool HasAnyBuckets
    {
        get
        {
            lock (_lock)
            {
                foreach (var (key, list) in _buckets)
                {
                    foreach (var e in list)
                    {
                        if (!e.Consumed && !IsConsumedLocked(key, e.PatchHash))
                            return true;
                    }
                }
                foreach (var (mKey, mList) in _multiBuckets)
                {
                    foreach (var m in mList)
                    {
                        if (!m.Consumed && !IsMultiConsumedLocked(mKey, m.ComboHash))
                            return true;
                    }
                }
                return false;
            }
        }
    }

    public SidFontBucketStore(string sidfontPath, int bucketCapacity = 128, int fullThreshold = 128)
    {
        FilePath = GetDefaultBucketPath(sidfontPath);
        BucketCapacity = Math.Clamp(bucketCapacity, 4, 256);
        FullThreshold = Math.Clamp(fullThreshold, 1, BucketCapacity);
    }

    public static string GetDefaultBucketPath(string sidfontPath)
    {
        if (string.IsNullOrWhiteSpace(sidfontPath))
            return "";
        return Path.ChangeExtension(sidfontPath, ".sidseeds");
    }

    public static SidFontBucketStore LoadOrCreate(string sidfontPath, int bucketCapacity = 128, int fullThreshold = 128)
    {
        var store = new SidFontBucketStore(sidfontPath, bucketCapacity, fullThreshold);
        if (!string.IsNullOrWhiteSpace(store.FilePath) && File.Exists(store.FilePath))
            store.TryLoad();
        return store;
    }

    public bool IsConsumed(string bucketKey, ulong patchHash)
    {
        string key = NormalizeBucketKey(bucketKey);
        lock (_lock)
            return IsConsumedLocked(key, patchHash);
    }

    public bool IsConsumed(ulong patchHash)
    {
        lock (_lock)
        {
            foreach (var set in _consumedByBucket.Values)
            {
                if (set.Contains(patchHash))
                    return true;
            }
            return false;
        }
    }

    public bool IsMultiConsumed(string bucketKey, ulong comboHash)
    {
        string key = NormalizeBucketKey(bucketKey);
        lock (_lock)
            return IsMultiConsumedLocked(key, comboHash);
    }

    private bool IsConsumedLocked(string normalizedKey, ulong patchHash)
        => _consumedByBucket.TryGetValue(normalizedKey, out var set) && set.Contains(patchHash);

    private bool IsMultiConsumedLocked(string normalizedKey, ulong comboHash)
        => _consumedMultiByBucket.TryGetValue(normalizedKey, out var set) && set.Contains(comboHash);

    public float? GetBestUnconsumedScore(string bucketKey, bool includeMulti = true)
    {
        string key = NormalizeBucketKey(bucketKey);
        lock (_lock)
        {
            float best = float.PositiveInfinity;
            bool any = false;
            if (_buckets.TryGetValue(key, out var list))
            {
                foreach (var e in list)
                {
                    if (e.Consumed || IsConsumedLocked(key, e.PatchHash))
                        continue;
                    if (e.EffectiveScore < best)
                        best = e.EffectiveScore;
                    any = true;
                }
            }
            if (includeMulti && _multiBuckets.TryGetValue(key, out var mList))
            {
                foreach (var m in mList)
                {
                    if (m.Consumed || IsMultiConsumedLocked(key, m.ComboHash))
                        continue;
                    if (m.Score < best)
                        best = m.Score;
                    any = true;
                }
            }
            return any ? best : null;
        }
    }

    /// <summary>Evaluated entries (real loss) first by ascending real loss, then proxy-only entries by proxy score.</summary>
    private static int CompareBucketEntries(DiscoverBucketEntry a, DiscoverBucketEntry b)
    {
        if (a.IsEvaluated != b.IsEvaluated)
            return a.IsEvaluated ? -1 : 1;
        int c = a.EffectiveScore.CompareTo(b.EffectiveScore);
        return c != 0 ? c : a.PatchHash.CompareTo(b.PatchHash);
    }

    /// <summary>Bucket keys that hold at least <paramref name="minUnevaluated"/> entries without a measured real loss.</summary>
    public bool IsBucketFull(string bucketKey)
    {
        string key = NormalizeBucketKey(bucketKey);
        lock (_lock)
            return _buckets.TryGetValue(key, out var list) && list.Count >= BucketCapacity;
    }

    public List<string> GetBucketKeysNeedingEvaluation(int minUnevaluated)
    {
        var keys = new List<string>();
        lock (_lock)
        {
            foreach (var (key, list) in _buckets)
            {
                int n = 0;
                foreach (var e in list)
                {
                    if (!e.IsEvaluated)
                        n++;
                }
                if (n > 0 && n >= minUnevaluated)
                    keys.Add(key);
            }
        }
        return keys;
    }

    public List<(NativeSidGenome Genome, NativeFilterSpec Filter, ulong PatchHash)> GetUnevaluated(string bucketKey)
    {
        string key = NormalizeBucketKey(bucketKey);
        var result = new List<(NativeSidGenome, NativeFilterSpec, ulong)>();
        lock (_lock)
        {
            if (!_buckets.TryGetValue(key, out var list))
                return result;
            foreach (var e in list)
            {
                if (e.IsEvaluated)
                    continue;
                if (BytesToStruct<NativeSidGenome>(e.GenomeBytes, out var g) &&
                    BytesToStruct<NativeFilterSpec>(e.FilterBytes, out var f))
                    result.Add((g, f, e.PatchHash));
            }
        }
        return result;
    }

    /// <summary>
    /// Stores measured real losses, re-sorts the bucket (real loss first) and retires statistically
    /// unpromising entries: everything above the lower quartile (P25) of all measured losses of the bucket
    /// is marked consumed (hash only), so the freed slots can be refilled by new Discover hits.
    /// The best measured entry is always kept. Non-finite measurements retire the entry immediately
    /// (the patch cannot be rendered/evaluated).
    /// </summary>
    public (int Kept, int Retired) ApplyTrueLossesAndPrune(string bucketKey, IReadOnlyList<(ulong PatchHash, float Loss)> measured)
    {
        string key = NormalizeBucketKey(bucketKey);
        lock (_lock)
        {
            if (!_buckets.TryGetValue(key, out var list))
                return (0, 0);

            var byHash = new Dictionary<ulong, float>(measured.Count);
            foreach (var (h, l) in measured)
                byHash[h] = l;

            for (int i = 0; i < list.Count; i++)
            {
                if (byHash.TryGetValue(list[i].PatchHash, out float loss) && float.IsFinite(loss) && loss >= 0f)
                    list[i] = list[i] with { TrueLoss = loss };
            }

            var known = new List<float>(list.Count);
            foreach (var e in list)
            {
                if (e.IsEvaluated)
                    known.Add(e.TrueLoss);
            }

            var retireHashes = new List<ulong>();
            foreach (var (h, l) in measured)
            {
                if (!float.IsFinite(l) || l < 0f)
                    retireHashes.Add(h);
            }

            if (known.Count >= 4)
            {
                known.Sort();
                float p25 = known[(known.Count - 1) / 4];
                foreach (var e in list)
                {
                    if (e.IsEvaluated && e.TrueLoss > p25)
                        retireHashes.Add(e.PatchHash);
                }
            }

            if (!_consumedByBucket.TryGetValue(key, out var consumedSet))
            {
                consumedSet = [];
                _consumedByBucket[key] = consumedSet;
            }
            var retireSet = new HashSet<ulong>(retireHashes);
            int retired = list.RemoveAll(e => retireSet.Contains(e.PatchHash));
            foreach (ulong h in retireSet)
                consumedSet.Add(h);

            list.Sort(CompareBucketEntries);
            int kept = list.Count;
            if (kept == 0)
                _buckets.Remove(key);
            _dirty = true;
            return (kept, retired);
        }
    }
    public bool TryAddHit(string bucketKey, in NativeDsp.NativeDiscoverHit hit)
    {
        if (!float.IsFinite(hit.Score))
            return false;

        string key = NormalizeBucketKey(bucketKey);
        int hitBin = ClassifyQdBin(in hit.Genome, in hit.Filter);
        lock (_lock)
        {
            if (IsConsumedLocked(key, hit.PatchHash))
                return false;

            if (!_buckets.TryGetValue(key, out var list))
            {
                list = new List<DiscoverBucketEntry>(BucketCapacity);
                _buckets[key] = list;
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].PatchHash == hit.PatchHash)
                    return false;
            }

            if (list.Count >= BucketCapacity)
            {
                int perBinCap = Math.Max(4, BucketCapacity / 8);
                Span<int> binCounts = stackalloc int[16];
                var entryBins = new int[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    int b = 15;
                    if (BytesToStruct<NativeSidGenome>(list[i].GenomeBytes, out var eg) &&
                        BytesToStruct<NativeFilterSpec>(list[i].FilterBytes, out var ef))
                    {
                        b = ClassifyQdBin(in eg, in ef);
                    }
                    entryBins[i] = b;
                    binCounts[b]++;
                }

                // Entries with a measured real loss are never displaced by a mere proxy hit.
                int victimIdx = -1;
                if (binCounts[hitBin] >= perBinCap)
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (entryBins[i] == hitBin && !list[i].IsEvaluated)
                        {
                            victimIdx = i;
                            break;
                        }
                    }
                    if (victimIdx < 0 || hit.Score >= list[victimIdx].Score)
                        return false;
                }
                else
                {
                    for (int i = list.Count - 1; i >= 0; i--)
                    {
                        if (binCounts[entryBins[i]] > perBinCap && !list[i].IsEvaluated)
                        {
                            victimIdx = i;
                            break;
                        }
                    }
                    if (victimIdx < 0)
                    {
                        int lastProxy = list.FindLastIndex(e => !e.IsEvaluated);
                        if (lastProxy < 0 || hit.Score >= list[lastProxy].Score)
                            return false;
                        victimIdx = lastProxy;
                    }
                }

                if (victimIdx >= 0)
                    list.RemoveAt(victimIdx);
            }

            var gBytes = StructToBytes(hit.Genome);
            var fBytes = StructToBytes(hit.Filter);
            var entry = new DiscoverBucketEntry(
                hit.Score,
                hit.PatchHash,
                hit.IsRingModOrSync != 0,
                gBytes,
                fBytes,
                Consumed: false);

            // Evaluated entries (real loss) come first, proxy-only entries follow ordered by proxy score.
            float hitScore = hit.Score;
            InsertSortedAndTrim(list, entry, BucketCapacity, e => !e.IsEvaluated && hitScore < e.Score);

            _dirty = true;
            return true;
        }
    }

    private static void InsertSortedAndTrim(
        List<DiscoverBucketEntry> list,
        DiscoverBucketEntry entry,
        int capacity,
        Predicate<DiscoverBucketEntry> insertBefore)
    {
        int ins = list.FindIndex(insertBefore);
        if (ins < 0)
            list.Add(entry);
        else
            list.Insert(ins, entry);

        if (list.Count > capacity)
            list.RemoveRange(capacity, list.Count - capacity);
    }

    public bool AddElite(
        string bucketKey,
        float loss,
        in NativeSidGenome genome,
        in NativeFilterSpec filter,
        bool? isRingModOrSync = null,
        ulong? patchHash = null)
    {
        if (!float.IsFinite(loss) || string.IsNullOrWhiteSpace(bucketKey))
            return false;

        string key = NormalizeBucketKey(bucketKey);
        byte[] gBytes = StructToBytes(in genome);
        byte[] fBytes = StructToBytes(in filter);
        ulong hash = patchHash ?? ComputePatchHash(gBytes, fBytes);
        bool isRm = isRingModOrSync ?? HasRingModOrSync(in genome);

        lock (_lock)
        {
            if (!_elites.TryGetValue(key, out var list))
            {
                list = new List<DiscoverBucketEntry>(MaxElitesPerBucket);
                _elites[key] = list;
            }

            int existingIdx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].PatchHash == hash)
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                if (loss >= list[existingIdx].Score)
                    return false;
                list.RemoveAt(existingIdx);
            }
            else if (list.Count >= MaxElitesPerBucket && loss >= list[^1].Score)
            {
                return false;
            }

            var entry = new DiscoverBucketEntry(loss, hash, isRm, gBytes, fBytes, Consumed: false);
            InsertSortedAndTrim(list, entry, MaxElitesPerBucket, e => loss < e.Score);

            _dirty = true;
            return true;
        }
    }

    public bool AddElite(
        string bucketKey,
        float loss,
        SidFontGenomeData genome,
        SidFontFilterData? filter = null,
        bool? isRingModOrSync = null,
        ulong? patchHash = null)
    {
        if (!float.IsFinite(loss))
            return false;

        var ng = genome.ToNative();
        var nf = filter is not null ? filter.ToNative() : default;
        return AddElite(bucketKey, loss, in ng, in nf, isRingModOrSync, patchHash);
    }

    public List<(NativeSidGenome Genome, NativeFilterSpec Filter, ulong PatchHash, float Score, bool IsRingModOrSync)>
        GetElites(string bucketKey, int maxCount = MaxElitesPerBucket)
    {
        string key = NormalizeBucketKey(bucketKey);
        int cap = Math.Clamp(maxCount, 0, MaxElitesPerBucket);
        var result = new List<(NativeSidGenome, NativeFilterSpec, ulong, float, bool)>(cap);
        if (cap == 0)
            return result;
        lock (_lock)
        {
            if (!_elites.TryGetValue(key, out var list))
                return result;

            foreach (var e in list)
            {
                if (BytesToStruct<NativeSidGenome>(e.GenomeBytes, out var g) &&
                    BytesToStruct<NativeFilterSpec>(e.FilterBytes, out var f))
                {
                    result.Add((g, f, e.PatchHash, e.EffectiveScore, e.IsRingModOrSync));
                    if (result.Count >= cap)
                        break;
                }
            }
        }
        return result;
    }

    private static unsafe int ClassifyQdBin(in NativeSidGenome g, in NativeFilterSpec f)
    {
        byte w = g.WtWave[0];
        int waveClass = (w & 0x06) != 0
            ? 3
            : (w & 0xF0) switch
            {
                0x10 or 0x20 => 0,
                0x40 or 0x50 or 0x60 or 0x70 => 1,
                0x80 => 2,
                _ => 3,
            };
        int filtBit = f.FiltEnabled != 0 ? 1 : 0;
        int vibBit = (g.HasVib != 0 || g.VibDelay > 0) ? 1 : 0;
        return (waveClass << 2) | (filtBit << 1) | vibBit;
    }

    private static unsafe bool HasRingModOrSync(in NativeSidGenome g)
    {
        int len = Math.Clamp((int)g.WtLen, 0, 16);
        for (int i = 0; i < len; i++)
        {
            byte w = g.WtWave[i];
            if (w >= 0x10 && w < 0xF0 && (w & 0x06) != 0)
                return true;
        }
        return false;
    }

    private static ulong ComputePatchHash(ReadOnlySpan<byte> gBytes, ReadOnlySpan<byte> fBytes)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong h = offset;
        foreach (byte b in gBytes)
        {
            h ^= b;
            h *= prime;
        }
        h ^= 0xFF;
        h *= prime;
        foreach (byte b in fBytes)
        {
            h ^= b;
            h *= prime;
        }
        return h;
    }

    public List<(NativeSidGenome Genome, NativeFilterSpec Filter, ulong PatchHash, float Score, bool IsRingModOrSync)>
        GetUnconsumedSeeds(string bucketKey, int maxCount = 8)
    {
        string key = NormalizeBucketKey(bucketKey);
        var result = new List<(NativeSidGenome, NativeFilterSpec, ulong, float, bool)>();
        lock (_lock)
        {
            if (!_buckets.TryGetValue(key, out var list))
                return result;

            foreach (var e in list)
            {
                if (e.Consumed || IsConsumedLocked(key, e.PatchHash))
                    continue;
                if (BytesToStruct<NativeSidGenome>(e.GenomeBytes, out var g) &&
                    BytesToStruct<NativeFilterSpec>(e.FilterBytes, out var f))
                {
                    result.Add((g, f, e.PatchHash, e.EffectiveScore, e.IsRingModOrSync));
                    if (result.Count >= maxCount)
                        break;
                }
            }
        }
        return result;
    }

    public List<(NativeSidGenome Genome, NativeFilterSpec Filter, ulong PatchHash, float Score, bool IsRingModOrSync)>
        GetCrossEntrySeeds(IEnumerable<string> donorBucketKeys, HashSet<ulong> excludeHashes, int maxCount = 8)
    {
        var result = new List<(NativeSidGenome, NativeFilterSpec, ulong, float, bool)>();
        if (donorBucketKeys is null || maxCount <= 0)
            return result;

        var candidates = new List<DiscoverBucketEntry>();
        var seenHashes = excludeHashes is not null ? new HashSet<ulong>(excludeHashes) : new HashSet<ulong>();
        lock (_lock)
        {
            foreach (string rawKey in donorBucketKeys)
            {
                if (string.IsNullOrWhiteSpace(rawKey))
                    continue;
                string key = NormalizeBucketKey(rawKey);
                if (_buckets.TryGetValue(key, out var list))
                {
                    foreach (var e in list)
                    {
                        if (e.Consumed || IsConsumedLocked(key, e.PatchHash) || !seenHashes.Add(e.PatchHash))
                            continue;
                        candidates.Add(e);
                    }
                }
                if (_elites.TryGetValue(key, out var eList))
                {
                    foreach (var e in eList)
                    {
                        if (e.Consumed || !seenHashes.Add(e.PatchHash))
                            continue;
                        candidates.Add(e);
                    }
                }
            }

            candidates.Sort((a, b) => a.EffectiveScore.CompareTo(b.EffectiveScore));
            foreach (var e in candidates)
            {
                if (BytesToStruct<NativeSidGenome>(e.GenomeBytes, out var g) &&
                    BytesToStruct<NativeFilterSpec>(e.FilterBytes, out var f))
                {
                    result.Add((g, f, e.PatchHash, e.EffectiveScore, e.IsRingModOrSync));
                    if (result.Count >= maxCount)
                        break;
                }
            }
        }
        return result;
    }

    public List<(NativeSidGenome Genome, NativeFilterSpec Filter)> GetTopSeeds(string bucketKey, int maxCount = 32)
    {
        string key = NormalizeBucketKey(bucketKey);
        var result = new List<(NativeSidGenome, NativeFilterSpec)>();
        lock (_lock)
        {
            if (!_buckets.TryGetValue(key, out var list))
                return result;
            foreach (var e in list)
            {
                if (BytesToStruct<NativeSidGenome>(e.GenomeBytes, out var g) &&
                    BytesToStruct<NativeFilterSpec>(e.FilterBytes, out var f))
                {
                    result.Add((g, f));
                    if (result.Count >= maxCount)
                        break;
                }
            }
        }
        return result;
    }

    public List<(NativeSidGenome Genome, NativeFilterSpec Filter)> GetSamplePoolSeedsForRegister(
        string register, int maxTotal = 48)
    {
        var result = new List<(NativeSidGenome, NativeFilterSpec)>(maxTotal);
        string marker = $"|{register}/";
        lock (_lock)
        {
            var matching = new List<(string Key, DiscoverBucketEntry Best)>();
            foreach (var (key, list) in _buckets)
            {
                if (list.Count == 0 || !key.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    continue;
                matching.Add((key, list[0]));
            }
            if (matching.Count == 0)
                return result;

            // Sort by key (gm:000..gm:127) and sample evenly so all GM instrument families are represented
            matching.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            int take = Math.Min(maxTotal, matching.Count);
            for (int i = 0; i < take; i++)
            {
                int idx = (i * matching.Count) / take;
                var best = matching[idx].Best;
                if (BytesToStruct<NativeSidGenome>(best.GenomeBytes, out var g) &&
                    BytesToStruct<NativeFilterSpec>(best.FilterBytes, out var f))
                {
                    result.Add((g, f));
                }
            }
        }
        return result;
    }

    public bool TryAddMultiHit(
        string bucketKey,
        in NativeDsp.NativeDiscoverMultiHit hit,
        int cap2v = 12,
        int cap3v = 6)
    {
        if (hit.Voices is not (2 or 3))
            return false;
        string key = NormalizeBucketKey(bucketKey);
        int cap = hit.Voices == 2 ? cap2v : cap3v;
        if (cap <= 0)
            return false;
        lock (_lock)
        {
            if (IsMultiConsumedLocked(key, hit.ComboHash))
                return false;
            if (!_multiBuckets.TryGetValue(key, out var list))
            {
                list = new List<DiscoverMultiBucketEntry>(cap2v + cap3v);
                _multiBuckets[key] = list;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Voices == hit.Voices && list[i].ComboHash == hit.ComboHash)
                    return false;
            }
            int countForV = 0;
            float worstForV = float.NegativeInfinity;
            int worstIdx = -1;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Voices == hit.Voices)
                {
                    countForV++;
                    if (list[i].Score > worstForV)
                    {
                        worstForV = list[i].Score;
                        worstIdx = i;
                    }
                }
            }
            if (countForV >= cap && hit.Score >= worstForV)
                return false;

            var entry = new DiscoverMultiBucketEntry(
                hit.Voices,
                hit.Vol2,
                hit.Vol3,
                hit.Score,
                hit.ComboHash,
                StructToBytes(hit.G1),
                StructToBytes(hit.F1),
                StructToBytes(hit.G2),
                StructToBytes(hit.F2),
                hit.Voices == 3 ? StructToBytes(hit.G3) : [],
                hit.Voices == 3 ? StructToBytes(hit.F3) : []);

            if (countForV >= cap && worstIdx >= 0)
                list.RemoveAt(worstIdx);
            list.Add(entry);
            _dirty = true;
            return true;
        }
    }

    public List<NativeDsp.NativeDiscoverMultiHit> GetTopMultiSeeds(
        string bucketKey, int max2v = 6, int max3v = 4)
    {
        string key = NormalizeBucketKey(bucketKey);
        int cap2 = Math.Max(0, max2v);
        int cap3 = Math.Max(0, max3v);
        var result = new List<NativeDsp.NativeDiscoverMultiHit>(cap2 + cap3);
        lock (_lock)
        {
            if (!_multiBuckets.TryGetValue(key, out var list))
                return result;
            var v2 = list.FindAll(e => e.Voices == 2 && !e.Consumed && !IsMultiConsumedLocked(key, e.ComboHash));
            v2.Sort((a, b) => a.Score.CompareTo(b.Score));
            int added2 = 0;
            foreach (var e in v2)
            {
                if (added2 >= cap2) break;
                if (BytesToStruct<NativeSidGenome>(e.G1Bytes, out var g1) &&
                    BytesToStruct<NativeFilterSpec>(e.F1Bytes, out var f1) &&
                    BytesToStruct<NativeSidGenome>(e.G2Bytes, out var g2) &&
                    BytesToStruct<NativeFilterSpec>(e.F2Bytes, out var f2))
                {
                    result.Add(new NativeDsp.NativeDiscoverMultiHit
                    {
                        Voices = 2,
                        Vol2 = e.Vol2,
                        Score = e.Score,
                        ComboHash = e.ComboHash,
                        G1 = g1,
                        F1 = f1,
                        G2 = g2,
                        F2 = f2,
                    });
                    added2++;
                }
            }
            var v3 = list.FindAll(e => e.Voices == 3 && !e.Consumed && !IsMultiConsumedLocked(key, e.ComboHash));
            v3.Sort((a, b) => a.Score.CompareTo(b.Score));
            int added3 = 0;
            foreach (var e in v3)
            {
                if (added3 >= cap3) break;
                if (BytesToStruct<NativeSidGenome>(e.G1Bytes, out var g1) &&
                    BytesToStruct<NativeFilterSpec>(e.F1Bytes, out var f1) &&
                    BytesToStruct<NativeSidGenome>(e.G2Bytes, out var g2) &&
                    BytesToStruct<NativeFilterSpec>(e.F2Bytes, out var f2) &&
                    BytesToStruct<NativeSidGenome>(e.G3Bytes, out var g3) &&
                    BytesToStruct<NativeFilterSpec>(e.F3Bytes, out var f3))
                {
                    result.Add(new NativeDsp.NativeDiscoverMultiHit
                    {
                        Voices = 3,
                        Vol2 = e.Vol2,
                        Vol3 = e.Vol3,
                        Score = e.Score,
                        ComboHash = e.ComboHash,
                        G1 = g1,
                        F1 = f1,
                        G2 = g2,
                        F2 = f2,
                        G3 = g3,
                        F3 = f3,
                    });
                    added3++;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Marks a seed as tried/done. When compactConsumed=true (default), removes the heavy genome/filter
    /// payload and retains only its 8-byte ulong PatchHash in per-bucket ConsumedHashes.
    /// </summary>
    public void MarkConsumed(string bucketKey, ulong patchHash, bool compactConsumed = true)
    {
        string key = NormalizeBucketKey(bucketKey);
        lock (_lock)
        {
            if (!_consumedByBucket.TryGetValue(key, out var consumedSet))
            {
                consumedSet = [];
                _consumedByBucket[key] = consumedSet;
            }
            bool changed = consumedSet.Add(patchHash);

            if (_buckets.TryGetValue(key, out var list))
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].PatchHash == patchHash)
                    {
                        if (compactConsumed)
                        {
                            list.RemoveAt(i);
                            changed = true;
                        }
                        else if (!list[i].Consumed)
                        {
                            list[i] = list[i] with { Consumed = true };
                            changed = true;
                        }
                    }
                }
                if (list.Count == 0)
                    _buckets.Remove(key);
            }

            if (changed)
                _dirty = true;
        }
    }

    /// <summary>
    /// Marks a multi-voice seed as tried/done. When compactConsumed=true (default), removes the heavy
    /// genome/filter payloads and retains only its 8-byte ulong ComboHash in per-bucket ConsumedMultiHashes.
    /// </summary>
    public void MarkMultiConsumed(string bucketKey, ulong comboHash, bool compactConsumed = true)
    {
        string key = NormalizeBucketKey(bucketKey);
        lock (_lock)
        {
            if (!_consumedMultiByBucket.TryGetValue(key, out var consumedSet))
            {
                consumedSet = [];
                _consumedMultiByBucket[key] = consumedSet;
            }
            bool changed = consumedSet.Add(comboHash);

            if (_multiBuckets.TryGetValue(key, out var list))
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].ComboHash == comboHash)
                    {
                        if (compactConsumed)
                        {
                            list.RemoveAt(i);
                            changed = true;
                        }
                        else if (!list[i].Consumed)
                        {
                            list[i] = list[i] with { Consumed = true };
                            changed = true;
                        }
                    }
                }
                if (list.Count == 0)
                    _multiBuckets.Remove(key);
            }

            if (changed)
                _dirty = true;
        }
    }

    public DiscoverBucketStats GetStats(int totalTargetBuckets)
    {
        lock (_lock)
        {
            int full = 0;
            int activeHits = 0;
            var allKeys = new HashSet<string>(_buckets.Keys, StringComparer.Ordinal);
            var keysWithAny = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (key, list) in _buckets)
            {
                int activeInBucket = 0;
                foreach (var e in list)
                {
                    if (!e.Consumed && !IsConsumedLocked(key, e.PatchHash))
                        activeInBucket++;
                }
                if (activeInBucket > 0)
                    keysWithAny.Add(key);
                if (activeInBucket >= FullThreshold)
                    full++;
                activeHits += activeInBucket;
            }
            int multi2v = 0;
            int multi3v = 0;
            foreach (var (mKey, mList) in _multiBuckets)
            {
                int activeMulti = 0;
                foreach (var m in mList)
                {
                    if (m.Consumed || IsMultiConsumedLocked(mKey, m.ComboHash))
                        continue;
                    activeMulti++;
                    if (m.Voices == 2) multi2v++;
                    else if (m.Voices == 3) multi3v++;
                }
                if (activeMulti > 0)
                {
                    allKeys.Add(mKey);
                    keysWithAny.Add(mKey);
                }
            }
            int consumedCount = 0;
            foreach (var set in _consumedByBucket.Values)
                consumedCount += set.Count;
            foreach (var set in _consumedMultiByBucket.Values)
                consumedCount += set.Count;

            long fileBytes = (!string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath))
                ? new FileInfo(FilePath).Length
                : 0;
            return new DiscoverBucketStats(
                Math.Max(totalTargetBuckets, allKeys.Count),
                keysWithAny.Count,
                full,
                activeHits,
                consumedCount,
                fileBytes,
                multi2v,
                multi3v);
        }
    }

    public int CountFullBuckets(IReadOnlyCollection<string> bucketKeys)
    {
        if (bucketKeys is null || bucketKeys.Count == 0)
            return 0;
        lock (_lock)
        {
            int full = 0;
            foreach (string rawKey in bucketKeys)
            {
                string key = NormalizeBucketKey(rawKey);
                if (_buckets.TryGetValue(key, out var list))
                {
                    int active = 0;
                    foreach (var e in list)
                    {
                        if (!e.Consumed && !IsConsumedLocked(key, e.PatchHash))
                            active++;
                    }
                    if (active >= FullThreshold)
                        full++;
                }
            }
            return full;
        }
    }

    public List<DiscoverInstrumentBucketSummary> GetInstrumentSummaries()
    {
        lock (_lock)
        {
            var entryBuckets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var map = new Dictionary<string, (int Full, int Seeds, float Best, int Rm)>(StringComparer.Ordinal);
            foreach (var (key, list) in _buckets)
            {
                int sep = key.IndexOf('|');
                string entryId = sep > 0 ? key[..sep] : key;
                int active = 0;
                int rm = 0;
                float best = float.PositiveInfinity;
                foreach (var e in list)
                {
                    if (e.Consumed || IsConsumedLocked(key, e.PatchHash))
                        continue;
                    active++;
                    if (e.IsRingModOrSync)
                        rm++;
                    if (e.EffectiveScore < best)
                        best = e.EffectiveScore;
                }
                if (active == 0)
                    continue;
                if (!entryBuckets.TryGetValue(entryId, out var bSet))
                {
                    bSet = new HashSet<string>(StringComparer.Ordinal);
                    entryBuckets[entryId] = bSet;
                }
                bSet.Add(key);

                bool had = map.TryGetValue(entryId, out var cur);
                map[entryId] = (
                    cur.Full + (active >= FullThreshold ? 1 : 0),
                    cur.Seeds + active,
                    had ? Math.Min(cur.Best, best) : best,
                    cur.Rm + rm);
            }

            var multiCountMap = new Dictionary<string, (int M2, int M3, float Best)>(StringComparer.Ordinal);
            foreach (var (mKey, mList) in _multiBuckets)
            {
                if (mList.Count == 0)
                    continue;
                int m2 = 0, m3 = 0;
                float mBest = float.PositiveInfinity;
                foreach (var m in mList)
                {
                    if (m.Consumed || IsMultiConsumedLocked(mKey, m.ComboHash))
                        continue;
                    if (m.Voices == 2) m2++;
                    else if (m.Voices == 3) m3++;
                    if (m.Score < mBest) mBest = m.Score;
                }
                if (m2 == 0 && m3 == 0)
                    continue;
                int sep = mKey.IndexOf('|');
                string eId = sep > 0 ? mKey[..sep] : mKey;
                if (!entryBuckets.TryGetValue(eId, out var bSet))
                {
                    bSet = new HashSet<string>(StringComparer.Ordinal);
                    entryBuckets[eId] = bSet;
                }
                bSet.Add(mKey);

                bool had = multiCountMap.TryGetValue(eId, out var mc);
                multiCountMap[eId] = (mc.M2 + m2, mc.M3 + m3, had ? Math.Min(mc.Best, mBest) : mBest);
            }

            var result = new List<DiscoverInstrumentBucketSummary>(entryBuckets.Count);
            foreach (var (entryId, bSet) in entryBuckets)
            {
                bool has1v = map.TryGetValue(entryId, out var v);
                bool hasMulti = multiCountMap.TryGetValue(entryId, out var mc);
                float bestScore = (has1v, hasMulti) switch
                {
                    (true, true) => Math.Min(v.Best, mc.Best),
                    (true, false) => v.Best,
                    (false, true) => mc.Best,
                    _ => float.NaN,
                };
                result.Add(new DiscoverInstrumentBucketSummary(
                    entryId, bSet.Count, v.Full, v.Seeds, bestScore, v.Rm, mc.M2, mc.M3));
            }
            result.Sort((a, b) => string.CompareOrdinal(a.EntryId, b.EntryId));
            return result;
        }
    }

    public DiscoverInstrumentDetail GetInstrumentDetail(string entryId)
    {
        lock (_lock)
        {
            string prefix = NormalizeBucketKey(entryId + "|");
            string normalizedEntryId = prefix[..^1];
            var cellMap = new Dictionary<string, (string CellLabel, int Active, float Best, float Worst, int Rm)>(StringComparer.Ordinal);
            var allSeeds = new List<(float Score, string CellLabel, DiscoverBucketEntry Entry)>();
            int fullBuckets = 0;
            int totalRm = 0;

            foreach (var (key, list) in _buckets)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                string cellLabel = key[prefix.Length..].Replace('|', '/');
                int active = 0;
                int rm = 0;
                float best = float.PositiveInfinity;
                float worst = float.NegativeInfinity;
                foreach (var e in list)
                {
                    if (e.Consumed || IsConsumedLocked(key, e.PatchHash))
                        continue;
                    active++;
                    if (e.IsRingModOrSync)
                    {
                        rm++;
                        totalRm++;
                    }
                    if (e.Score < best) best = e.Score;
                    if (e.Score > worst) worst = e.Score;
                    allSeeds.Add((e.Score, cellLabel, e));
                }
                if (active == 0)
                    continue;
                if (active >= FullThreshold)
                    fullBuckets++;
                cellMap[key] = (cellLabel, active, best, worst, rm);
            }

            var multiSeeds = new List<(float Score, string CellLabel, DiscoverMultiBucketEntry Entry)>();
            int multi2v = 0;
            int multi3v = 0;
            foreach (var (mKey, mList) in _multiBuckets)
            {
                if (mList.Count == 0 || !mKey.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                string cellLabel = mKey[prefix.Length..].Replace('|', '/');
                int activeMulti = 0;
                float mBest = float.PositiveInfinity;
                float mWorst = float.NegativeInfinity;
                foreach (var m in mList)
                {
                    if (m.Consumed || IsMultiConsumedLocked(mKey, m.ComboHash))
                        continue;
                    activeMulti++;
                    if (m.Voices == 2) multi2v++;
                    else if (m.Voices == 3) multi3v++;
                    if (m.Score < mBest) mBest = m.Score;
                    if (m.Score > mWorst) mWorst = m.Score;
                    multiSeeds.Add((m.Score, cellLabel, m));
                }
                if (activeMulti == 0)
                    continue;
                if (cellMap.TryGetValue(mKey, out var existing))
                {
                    cellMap[mKey] = (
                        existing.CellLabel,
                        existing.Active,
                        Math.Min(existing.Best, mBest),
                        Math.Max(existing.Worst, mWorst),
                        existing.Rm);
                }
                else
                {
                    cellMap[mKey] = (cellLabel, 0, mBest, mWorst, 0);
                }
            }

            var cells = new List<DiscoverBucketCellDetail>(cellMap.Count);
            foreach (var (k, c) in cellMap)
                cells.Add(new DiscoverBucketCellDetail(k, c.CellLabel, c.Active, c.Best, c.Worst, c.Rm));

            cells.Sort((a, b) => a.BestScore.CompareTo(b.BestScore));
            allSeeds.Sort((a, b) => a.Score.CompareTo(b.Score));
            multiSeeds.Sort((a, b) => a.Score.CompareTo(b.Score));

            float bestOverall = (allSeeds.Count > 0, multiSeeds.Count > 0) switch
            {
                (true, true) => Math.Min(allSeeds[0].Score, multiSeeds[0].Score),
                (true, false) => allSeeds[0].Score,
                (false, true) => multiSeeds[0].Score,
                _ => float.NaN,
            };
            float medianOverall = allSeeds.Count > 0
                ? allSeeds[allSeeds.Count / 2].Score
                : (multiSeeds.Count > 0 ? multiSeeds[multiSeeds.Count / 2].Score : float.NaN);

            var combinedRows = new List<(float Score, string CellLabel, string WaveText, string AdsrText, string FiltText, string RmText, string HashHex)>(56);
            for (int i = 0; i < multiSeeds.Count && i < 16; i++)
            {
                var (score, cellLabel, m) = multiSeeds[i];
                string w1 = BytesToStruct<NativeSidGenome>(m.G1Bytes, out var g1) ? DecodeWavetableSummary(in g1) : "?";
                string w2 = BytesToStruct<NativeSidGenome>(m.G2Bytes, out var g2) ? DecodeWavetableSummary(in g2) : "?";
                string waveText = m.Voices == 3
                    ? $"[3V] {w1} + {w2} + {(BytesToStruct<NativeSidGenome>(m.G3Bytes, out var g3) ? DecodeWavetableSummary(in g3) : "?")}"
                    : $"[2V] {w1} + {w2}";
                string adsrText = m.Voices == 3
                    ? $"v=15/{m.Vol2}/{m.Vol3}"
                    : $"v=15/{m.Vol2}";
                bool hasF1 = BytesToStruct<NativeFilterSpec>(m.F1Bytes, out var f1) && f1.FiltEnabled != 0;
                bool hasF2 = BytesToStruct<NativeFilterSpec>(m.F2Bytes, out var f2) && f2.FiltEnabled != 0;
                bool hasF3 = m.Voices == 3 && BytesToStruct<NativeFilterSpec>(m.F3Bytes, out var f3) && f3.FiltEnabled != 0;
                string filtText = (hasF1 || hasF2 || hasF3) ? "Multi-Flt" : "Dry";
                combinedRows.Add((score, $"[{m.Voices}V] {cellLabel}", waveText, adsrText, filtText, $"{m.Voices}V-GF", $"0x{m.ComboHash:X16}"));
            }

            for (int i = 0; i < allSeeds.Count && i < 36; i++)
            {
                var (score, cellLabel, e) = allSeeds[i];
                string waveText = "?";
                string adsrText = "?";
                string filtText = "Dry";
                string rmText = "—";
                if (BytesToStruct<NativeSidGenome>(e.GenomeBytes, out var g))
                {
                    waveText = DecodeWavetableSummary(in g);
                    adsrText = $"AD={g.Ad:X2} SR={g.Sr:X2}";
                    if (e.IsRingModOrSync)
                        rmText = $"r={g.RingModRatio:F3}";
                }
                if (BytesToStruct<NativeFilterSpec>(e.FilterBytes, out var f) && f.FiltEnabled != 0)
                {
                    string mode = (f.FiltMode & 0x70) switch
                    {
                        0x10 => "LP",
                        0x20 => "BP",
                        0x40 => "HP",
                        0x30 => "LP+BP",
                        0x50 => "Notch",
                        0x60 => "BP+HP",
                        _ => "Flt",
                    };
                    filtText = f.FiltStage2Delay > 0
                        ? $"{mode} C={f.FiltCutoff} Q={f.FiltRes} → St2"
                        : $"{mode} C={f.FiltCutoff} Q={f.FiltRes}";
                }
                combinedRows.Add((score, cellLabel, waveText, adsrText, filtText, rmText, $"0x{e.PatchHash:X16}"));
            }

            combinedRows.Sort((a, b) => a.Score.CompareTo(b.Score));
            var topSeeds = new List<DiscoverBucketSeedDetail>(Math.Min(48, combinedRows.Count));
            for (int i = 0; i < combinedRows.Count && i < 48; i++)
            {
                var r = combinedRows[i];
                topSeeds.Add(new DiscoverBucketSeedDetail(
                    i + 1, r.CellLabel, r.Score, r.WaveText, r.AdsrText, r.FiltText, r.RmText, r.HashHex));
            }

            return new DiscoverInstrumentDetail(
                normalizedEntryId,
                cells.Count,
                fullBuckets,
                allSeeds.Count,
                totalRm,
                bestOverall,
                medianOverall,
                cells,
                topSeeds,
                multi2v,
                multi3v);
        }
    }

    private static unsafe string DecodeWavetableSummary(in NativeSidGenome g)
    {
        int len = Math.Clamp((int)g.WtLen, 1, 16);
        var parts = new List<string>(Math.Min(len, 6));
        for (int i = 0; i < len && i < 5; i++)
        {
            byte w = g.WtWave[i];
            byte n = g.WtNote[i];
            if (w is >= 0x01 and <= 0x0F)
            {
                parts.Add($"D{w}");
                continue;
            }
            if (w == 0xF1) { parts.Add(n == 0 ? "Slide0" : $"Slide+{n}"); continue; }
            if (w == 0xF2) { parts.Add($"Slide-{n}"); continue; }
            if (w == 0xF5) { parts.Add("SETAD"); continue; }
            if (w == 0xF6) { parts.Add("SETSR"); continue; }
            string wn = (w & 0xF0) switch
            {
                0x10 => "Tri",
                0x20 => "Saw",
                0x30 => "TriSaw",
                0x40 => "Pul",
                0x50 => "TriPul",
                0x60 => "SawPul",
                0x70 => "TSP",
                0x80 => "Noise",
                _ => $"${w:X2}",
            };
            if ((w & 0x04) != 0) wn += "+RM";
            else if ((w & 0x02) != 0) wn += "+Sync";
            if ((w & 0xF0) != 0x80 && n is > 0 and < 0x80) wn += $"+{n}";
            parts.Add(wn);
        }
        if (len > 5) parts.Add($"…({len})");
        string s = string.Join(" → ", parts);
        if (g.WtLoop >= 0 || g.HasVib != 0)
        {
            var tags = new List<string>(2);
            if (g.WtLoop >= 0) tags.Add($"L@{g.WtLoop}");
            if (g.HasVib != 0) tags.Add("Vib");
            s += $" [{string.Join(",", tags)}]";
        }
        return s;
    }

    public void SaveIfDirty()
    {
        lock (_lock)
        {
            if (!_dirty)
                return;
        }
        Save();
    }

    public void Save()
    {
        if (string.IsNullOrWhiteSpace(FilePath))
            return;

        string dir = Path.GetDirectoryName(FilePath) ?? "";
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmp = $"{FilePath}.{Guid.NewGuid():N}.tmp";
        lock (_lock)
        {
            try
            {
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var bw = new BinaryWriter(fs))
                {
                    bw.Write(Magic);
                    bw.Write(FormatVersion);
                    bw.Write(_nextSeedOffset);

                    WriteConsumedMap(bw, _consumedByBucket);
                    WriteBucketMap(bw, _buckets);

                    bw.Write(_multiBuckets.Count);
                    foreach (var (mKey, mList) in _multiBuckets)
                    {
                        bw.Write(mKey);
                        bw.Write(mList.Count);
                        foreach (var e in mList)
                        {
                            bw.Write(e.Voices);
                            bw.Write(e.Vol2);
                            bw.Write(e.Vol3);
                            bw.Write(e.Score);
                            bw.Write(e.ComboHash);
                            bw.Write(e.G1Bytes.Length);
                            bw.Write(e.G1Bytes);
                            bw.Write(e.F1Bytes.Length);
                            bw.Write(e.F1Bytes);
                            bw.Write(e.G2Bytes.Length);
                            bw.Write(e.G2Bytes);
                            bw.Write(e.F2Bytes.Length);
                            bw.Write(e.F2Bytes);
                            bw.Write(e.G3Bytes.Length);
                            bw.Write(e.G3Bytes);
                            bw.Write(e.F3Bytes.Length);
                            bw.Write(e.F3Bytes);
                        }
                    }

                    WriteConsumedMap(bw, _consumedMultiByBucket);
                    WriteBucketMap(bw, _elites);
                }
                File.Move(tmp, FilePath, overwrite: true);
                _dirty = false;
            }
            catch
            {
                try
                {
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                }
                catch { }
                throw;
            }
        }
    }

    public bool TryLoad()
    {
        if (string.IsNullOrWhiteSpace(FilePath) || !File.Exists(FilePath))
            return false;
        try
        {
            lock (_lock)
            {
                using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var br = new BinaryReader(fs);

                if (fs.Length - fs.Position < 28)
                    return false;
                if (br.ReadUInt32() != Magic)
                    return false;
                uint version = br.ReadUInt32();
                if (version != FormatVersion)
                    return false;

                ulong localNextSeedOffset = br.ReadUInt64();

                if (!TryReadConsumedMap(br, fs, out var localConsumed))
                    return false;

                int expectedGenomeSize = Marshal.SizeOf<NativeSidGenome>();
                int expectedFilterSize = Marshal.SizeOf<NativeFilterSpec>();

                if (!TryReadBucketMap(
                        br, fs, expectedGenomeSize, expectedFilterSize,
                        localConsumed, BucketCapacity, filterConsumed: true,
                        out var localBuckets))
                    return false;

                if (!TryReadCount(br, fs, minBytesPerItem: 5, out int multiCount))
                    return false;

                var localMultiBuckets = new Dictionary<string, List<DiscoverMultiBucketEntry>>(
                    Math.Min(multiCount, 4096), StringComparer.Ordinal);
                for (int i = 0; i < multiCount; i++)
                {
                    if (!TryReadString(br, fs, out string rawMKey))
                        return false;
                    string mKey = NormalizeBucketKey(rawMKey);
                    if (!TryReadCount(br, fs, minBytesPerItem: 39, out int mEntries))
                        return false;

                    if (!localMultiBuckets.TryGetValue(mKey, out var mList))
                    {
                        mList = new List<DiscoverMultiBucketEntry>(Math.Min(mEntries, 32));
                        localMultiBuckets[mKey] = mList;
                    }

                    for (int j = 0; j < mEntries; j++)
                    {
                        if (fs.Length - fs.Position < 39)
                            return false;
                        byte voices = br.ReadByte();
                        byte vol2 = br.ReadByte();
                        byte vol3 = br.ReadByte();
                        float score = br.ReadSingle();
                        ulong comboHash = br.ReadUInt64();
                        if (voices is not (2 or 3) || float.IsNaN(score))
                            return false;

                        if (!TryReadPayload(br, fs, out int g1Len, out byte[] g1) ||
                            !TryReadPayload(br, fs, out int f1Len, out byte[] f1) ||
                            !TryReadPayload(br, fs, out int g2Len, out byte[] g2) ||
                            !TryReadPayload(br, fs, out int f2Len, out byte[] f2) ||
                            !TryReadPayload(br, fs, out int g3Len, out byte[] g3) ||
                            !TryReadPayload(br, fs, out int f3Len, out byte[] f3))
                            return false;

                        if (g1Len != expectedGenomeSize || f1Len != expectedFilterSize ||
                            g2Len != expectedGenomeSize || f2Len != expectedFilterSize)
                            return false;
                        if (voices == 3)
                        {
                            if (g3Len != expectedGenomeSize || f3Len != expectedFilterSize)
                                return false;
                        }
                        else if (g3Len != 0 || f3Len != 0)
                        {
                            return false;
                        }

                        mList.Add(new DiscoverMultiBucketEntry(voices, vol2, vol3, score, comboHash, g1, f1, g2, f2, g3, f3));
                    }
                }

                if (!TryReadConsumedMap(br, fs, out var localConsumedMulti))
                    return false;

                var emptyMultiKeys = new List<string>();
                foreach (var (mKey, mList) in localMultiBuckets)
                {
                    localConsumedMulti.TryGetValue(mKey, out var consumedMultiSet);
                    if (consumedMultiSet is not null)
                        mList.RemoveAll(e => consumedMultiSet.Contains(e.ComboHash));

                    if (mList.Count == 0)
                    {
                        emptyMultiKeys.Add(mKey);
                        continue;
                    }
                    mList.Sort((a, b) =>
                    {
                        int c = a.Score.CompareTo(b.Score);
                        if (c != 0) return c;
                        c = a.Voices.CompareTo(b.Voices);
                        return c != 0 ? c : a.ComboHash.CompareTo(b.ComboHash);
                    });
                    var seenMulti = new HashSet<(byte Voices, ulong ComboHash)>(mList.Count);
                    int writeIdx = 0;
                    for (int i = 0; i < mList.Count; i++)
                    {
                        var entry = mList[i];
                        if (seenMulti.Add((entry.Voices, entry.ComboHash)))
                            mList[writeIdx++] = entry;
                    }
                    if (writeIdx < mList.Count)
                        mList.RemoveRange(writeIdx, mList.Count - writeIdx);
                }
                foreach (string k in emptyMultiKeys)
                    localMultiBuckets.Remove(k);

                if (!TryReadBucketMap(
                        br, fs, expectedGenomeSize, expectedFilterSize,
                        consumedMap: null, MaxElitesPerBucket, filterConsumed: false,
                        out var localElites))
                    return false;

                if (fs.Position != fs.Length)
                    return false;

                _nextSeedOffset = localNextSeedOffset;
                _consumedByBucket.Clear();
                foreach (var (k, v) in localConsumed)
                    _consumedByBucket[k] = v;

                _consumedMultiByBucket.Clear();
                foreach (var (k, v) in localConsumedMulti)
                    _consumedMultiByBucket[k] = v;

                _buckets.Clear();
                foreach (var (k, v) in localBuckets)
                    _buckets[k] = v;

                _multiBuckets.Clear();
                foreach (var (k, v) in localMultiBuckets)
                    _multiBuckets[k] = v;

                _elites.Clear();
                foreach (var (k, v) in localElites)
                    _elites[k] = v;

                _dirty = false;
                return true;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"[SidFontBucketStore] Failed to load '{FilePath}': {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void WriteBucketMap(BinaryWriter bw, Dictionary<string, List<DiscoverBucketEntry>> map)
    {
        bw.Write(map.Count);
        foreach (var (key, list) in map)
        {
            bw.Write(key);
            bw.Write(list.Count);
            foreach (var e in list)
            {
                bw.Write(e.Score);
                bw.Write(e.PatchHash);
                bw.Write(e.IsRingModOrSync);
                bw.Write(e.Consumed);
                bw.Write(e.TrueLoss);
                bw.Write(e.GenomeBytes.Length);
                bw.Write(e.GenomeBytes);
                bw.Write(e.FilterBytes.Length);
                bw.Write(e.FilterBytes);
            }
        }
    }

    private static bool TryReadBucketMap(
        BinaryReader br,
        Stream fs,
        int expectedGenomeSize,
        int expectedFilterSize,
        Dictionary<string, HashSet<ulong>>? consumedMap,
        int maxPerBucket,
        bool filterConsumed,
        out Dictionary<string, List<DiscoverBucketEntry>> map)
    {
        map = new Dictionary<string, List<DiscoverBucketEntry>>(StringComparer.Ordinal);
        if (!TryReadCount(br, fs, minBytesPerItem: 5, out int bucketCount))
            return false;

        map = new Dictionary<string, List<DiscoverBucketEntry>>(
            Math.Min(bucketCount, 4096), StringComparer.Ordinal);

        for (int i = 0; i < bucketCount; i++)
        {
            if (!TryReadString(br, fs, out string rawKey))
                return false;
            string key = NormalizeBucketKey(rawKey);
            if (!TryReadCount(br, fs, minBytesPerItem: 26, out int entryCount))
                return false;

            if (!map.TryGetValue(key, out var list))
            {
                list = new List<DiscoverBucketEntry>(Math.Min(entryCount, maxPerBucket));
                map[key] = list;
            }

            HashSet<ulong>? consumedSet = null;
            if (filterConsumed && consumedMap is not null)
                consumedMap.TryGetValue(key, out consumedSet);

            for (int j = 0; j < entryCount; j++)
            {
                if (fs.Length - fs.Position < 26)
                    return false;
                float score = br.ReadSingle();
                ulong hash = br.ReadUInt64();
                bool isRm = br.ReadBoolean();
                bool consumed = br.ReadBoolean();
                float trueLoss = br.ReadSingle();

                if (!TryReadPayload(br, fs, out int gLen, out byte[] gBytes))
                    return false;
                if (!TryReadPayload(br, fs, out int fLen, out byte[] fBytes))
                    return false;
                if (gLen != expectedGenomeSize || fLen != expectedFilterSize || float.IsNaN(score))
                    return false;

                if (!filterConsumed || (!consumed && (consumedSet is null || !consumedSet.Contains(hash))))
                    list.Add(new DiscoverBucketEntry(score, hash, isRm, gBytes, fBytes, false, trueLoss));
            }
        }

        var emptyKeys = new List<string>();
        foreach (var (key, list) in map)
        {
            if (list.Count == 0)
            {
                emptyKeys.Add(key);
                continue;
            }
            list.Sort(CompareBucketEntries);
            var seenHashes = new HashSet<ulong>(list.Count);
            int writeIdx = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var entry = list[i];
                if (seenHashes.Add(entry.PatchHash))
                    list[writeIdx++] = entry;
            }
            if (writeIdx < list.Count)
                list.RemoveRange(writeIdx, list.Count - writeIdx);
            if (list.Count > maxPerBucket)
                list.RemoveRange(maxPerBucket, list.Count - maxPerBucket);
        }
        foreach (string k in emptyKeys)
            map.Remove(k);

        return true;
    }

    private static void WriteConsumedMap(BinaryWriter bw, Dictionary<string, HashSet<ulong>> map)
    {
        int bucketCount = 0;
        foreach (var set in map.Values)
        {
            if (set.Count > 0)
                bucketCount++;
        }
        bw.Write(bucketCount);
        foreach (var (key, set) in map)
        {
            if (set.Count == 0)
                continue;
            bw.Write(key);
            bw.Write(set.Count);
            foreach (ulong h in set)
                bw.Write(h);
        }
    }

    private static bool TryReadConsumedMap(
        BinaryReader br, Stream fs, out Dictionary<string, HashSet<ulong>> map)
    {
        map = new Dictionary<string, HashSet<ulong>>(StringComparer.Ordinal);
        if (!TryReadCount(br, fs, minBytesPerItem: 5, out int consumedBucketCount))
            return false;

        for (int i = 0; i < consumedBucketCount; i++)
        {
            if (!TryReadString(br, fs, out string rawKey))
                return false;
            string key = NormalizeBucketKey(rawKey);
            if (!TryReadCount(br, fs, minBytesPerItem: sizeof(ulong), out int hashCount))
                return false;

            if (hashCount == 0)
                continue;

            if (!map.TryGetValue(key, out var set))
            {
                set = new HashSet<ulong>(Math.Min(hashCount, 4096));
                map[key] = set;
            }
            for (int j = 0; j < hashCount; j++)
                set.Add(br.ReadUInt64());
        }
        return true;
    }

    private static bool TryReadCount(BinaryReader br, Stream fs, int minBytesPerItem, out int count)
    {
        if (fs.Length - fs.Position < sizeof(int))
        {
            count = 0;
            return false;
        }
        count = br.ReadInt32();
        if (count < 0 || count > MaxRecordCount)
            return false;
        long remaining = fs.Length - fs.Position;
        if ((long)count * minBytesPerItem > remaining)
            return false;
        return true;
    }

    private static bool TryReadPayload(BinaryReader br, Stream fs, out int expectedLen, out byte[] bytes)
    {
        bytes = [];
        if (fs.Length - fs.Position < sizeof(int))
        {
            expectedLen = 0;
            return false;
        }
        expectedLen = br.ReadInt32();
        if (expectedLen < 0 || expectedLen > MaxPayloadBytes || expectedLen > fs.Length - fs.Position)
            return false;
        if (expectedLen == 0)
            return true;
        bytes = br.ReadBytes(expectedLen);
        return bytes.Length == expectedLen;
    }

    private static bool TryReadString(BinaryReader br, Stream fs, out string value)
    {
        value = string.Empty;
        ulong byteLen = 0;
        int shift = 0;
        while (true)
        {
            if (fs.Length - fs.Position < 1 || shift >= 35)
                return false;
            byte b = br.ReadByte();
            if (shift == 28 && (b & 0xF8) != 0)
                return false;
            byteLen |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                break;
            shift += 7;
        }
        if (byteLen > (ulong)MaxPayloadBytes || byteLen > (ulong)(fs.Length - fs.Position))
            return false;
        int len = (int)byteLen;
        if (len == 0)
            return true;
        byte[] raw = br.ReadBytes(len);
        if (raw.Length != len)
            return false;
        value = System.Text.Encoding.UTF8.GetString(raw);
        return true;
    }

    private static byte[] StructToBytes<T>(in T value) where T : unmanaged
    {
        int size = Marshal.SizeOf<T>();
        byte[] bytes = new byte[size];
        MemoryMarshal.Write(bytes, in value);
        return bytes;
    }

    private static bool BytesToStruct<T>(byte[]? bytes, out T value) where T : unmanaged
    {
        int size = Marshal.SizeOf<T>();
        if (bytes is null || bytes.Length != size)
        {
            value = default;
            return false;
        }
        value = MemoryMarshal.Read<T>(bytes);
        return true;
    }
}
